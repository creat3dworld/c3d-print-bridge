// C3D Print Bridge — build-plate type (2026.1213.0948-plate-type-p2s-idle-u1-thumb).
// Dashboard owns the wire names: configured_build_plate_type,
// detected_build_plate_type, sliced_build_plate_type. Canonical
// tokens are the Bambu MQTT bed_type tokens. curr_bed_type in a
// preset / sliced plate carries the Studio display name.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace C3DBridge;

public static class BuildPlate
{
    public const string Textured = "textured_plate";
    public const string DefaultBambu = Textured;

    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant()
            .Replace('-', ' ').Replace('_', ' ');
        v = Regex.Replace(v, @"\s+", " ").Trim();
        return v switch
        {
            "textured plate" or "textured pei plate" or "textured pei" or "pei textured plate" => Textured,
            "cool plate" or "bambu cool plate" => "cool_plate",
            "eng plate" or "engineering plate" or "bambu engineering plate" => "eng_plate",
            "hot plate" or "high temp plate" or "smooth pei plate" or "smooth pei" or "bambu high temp plate" => "hot_plate",
            "supertack plate" or "cool plate supertack" or "bambu cool plate supertack" or "supertack" => "supertack_plate",
            _ => "",
        };
    }

    public static string CurrBedType(string? token) => Normalize(token) switch
    {
        Textured => "Textured PEI Plate",
        "cool_plate" => "Cool Plate",
        "eng_plate" => "Engineering Plate",
        "hot_plate" => "High Temp Plate",
        "supertack_plate" => "Supertack Plate",
        _ => "",
    };

    public static string Label(string? token) => CurrBedType(token);

    public static bool IsBambuModel(string? model, string? type = null)
    {
        var s = ((model ?? "") + " " + (type ?? "")).ToLowerInvariant();
        if (s.Contains("snapmaker") || s.Contains("u1")) return false;
        return s.Contains("bambu") || s.Contains("x2d") || s.Contains("p2s")
            || s.Contains("x1") || s.Contains("p1") || s.Contains("a1") || s.Contains("h2");
    }

    public static string DefaultFor(string? model, string? type = null)
        => IsBambuModel(model, type) ? DefaultBambu : "";

    /// <summary>Force curr_bed_type (+ optional U1 thumbnails)
    /// into a job-local preset JSON copy. Returns rewritten
    /// text, or original when nothing to apply / unparseable.</summary>
    public static string ApplyToPresetJson(string json, string? token, bool u1Thumbnails = false)
    {
        var curr = CurrBedType(token);
        if (curr.Length == 0 && !u1Thumbnails) return json;
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            if (curr.Length > 0) node["curr_bed_type"] = curr;
            if (u1Thumbnails)
            {
                node["thumbnails"] = "32x32/PNG,48x48/PNG,300x300/PNG";
                node["thumbnails_format"] = "PNG";
            }
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }

    /// <summary>Opportunistic detected plate from a Bambu MQTT
    /// print object. No documented field exists on all
    /// firmware; absent/unrecognized = "" (unknown, never
    /// guessed). Scans exact key names, bounded depth.</summary>
    public static string ParseDetected(JsonElement el, int depth = 0)
    {
        if (depth > 4) return "";
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "detected_build_plate_type", "build_plate_type", "curr_bed_type", "bed_type", "plate_type" })
            {
                if (el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    var t = Normalize(v.GetString());
                    if (t.Length > 0) return t;
                }
            }
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var t = ParseDetected(prop.Value, depth + 1);
                    if (t.Length > 0) return t;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                var t = ParseDetected(item, depth + 1);
                if (t.Length > 0) return t;
            }
        }
        return "";
    }

    /// <summary>Read sliced plate build-plate token from
    /// project_settings.config curr_bed_type, then
    /// plate_1.json bed_type, then gcode header comment.</summary>
    public static string ReadFromPlate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var name in new[] { "Metadata/project_settings.config", "Metadata/plate_1.json" })
            {
                var e = zip.GetEntry(name);
                if (e is null) continue;
                using var r = new StreamReader(e.Open());
                var text = r.ReadToEnd();
                var m = Regex.Match(text, @"""(?:curr_bed_type|bed_type)""\s*:\s*""([^""]+)""");
                if (m.Success)
                {
                    var t = Normalize(m.Groups[1].Value);
                    if (t.Length > 0) return t;
                }
            }
            var g = zip.GetEntry("Metadata/plate_1.gcode");
            if (g is not null)
            {
                using var r = new StreamReader(g.Open());
                for (var i = 0; i < 400 && r.ReadLine() is { } line; i++)
                {
                    var m = Regex.Match(line, @"curr_bed_type\s*[:=]\s*(.+)$", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var t = Normalize(m.Groups[1].Value.Trim().Trim('"'));
                        if (t.Length > 0) return t;
                    }
                }
            }
        }
        catch { /* unreadable = unknown */ }
        return "";
    }

    /// <summary>Rewrite plate metadata curr_bed_type/bed_type
    /// + gcode header comment + md5 to token, verify readback.
    /// ONLY valid when the slice itself was produced with that
    /// plate in the preset (metadata alignment); never a
    /// substitute for re-slicing a wrong-plate slice.</summary>
    public static (bool Ok, string Detail) RewritePlate(string src, string dst, string token)
    {
        var curr = CurrBedType(token);
        if (curr.Length == 0) return (false, "unknown build-plate type '" + token + "'");
        try
        {
            using var inZip = ZipFile.OpenRead(src);
            using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write);
            using var outZip = new ZipArchive(outFs, ZipArchiveMode.Create);
            string? newGcodeMd5 = null;
            // First pass gcode to compute md5.
            var entries = inZip.Entries.ToList();
            foreach (var e in entries)
            {
                byte[] bytes;
                using (var ms = new MemoryStream()) { e.Open().CopyTo(ms); bytes = ms.ToArray(); }
                var name = e.FullName.Replace('\\', '/');
                if (name.Equals("Metadata/project_settings.config", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Metadata/plate_1.json", StringComparison.OrdinalIgnoreCase))
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    try
                    {
                        var node = JsonNode.Parse(text) as JsonObject;
                        if (node is not null)
                        {
                            if (name.EndsWith("project_settings.config", StringComparison.OrdinalIgnoreCase))
                                node["curr_bed_type"] = curr;
                            else
                                node["bed_type"] = Normalize(token);
                            text = node.ToJsonString();
                        }
                    }
                    catch { /* keep original text */ }
                    bytes = Encoding.UTF8.GetBytes(text);
                }
                else if (name.Equals("Metadata/plate_1.gcode", StringComparison.OrdinalIgnoreCase))
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    if (Regex.IsMatch(text, @"curr_bed_type\s*[:=]", RegexOptions.IgnoreCase))
                        text = Regex.Replace(text, @"(?im)^([;\s]*curr_bed_type\s*[:=]\s*).*$", "$1" + curr, RegexOptions.None, TimeSpan.FromSeconds(5));
                    else
                        text = "; curr_bed_type = " + curr + "\n" + text;
                    bytes = Encoding.UTF8.GetBytes(text);
                    newGcodeMd5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
                }
                else if (name.Equals("Metadata/plate_1.gcode.md5", StringComparison.OrdinalIgnoreCase) && newGcodeMd5 is not null)
                {
                    bytes = Encoding.UTF8.GetBytes(newGcodeMd5);
                }
                var ne = outZip.CreateEntry(e.FullName, CompressionLevel.Optimal);
                using var s = ne.Open();
                s.Write(bytes, 0, bytes.Length);
            }
            outZip.Dispose(); outFs.Dispose();
            var back = ReadFromPlate(dst);
            return back == Normalize(token)
                ? (true, "curr_bed_type rewritten to " + curr + " and verified")
                : (false, "plate rewrite verify failed: read back '" + back + "'");
        }
        catch (Exception ex) { return (false, "plate rewrite failed: " + ex.Message); }
    }
}
