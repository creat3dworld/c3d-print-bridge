// C3D Print Bridge — slicer profile helpers
// (2026.1128.1774-bridge-slice-service).
//
// Our own code, written from the behavior described in
// ~/workspace/allmyprinters-research/code-analysis-2026-11-29.md
// §2.6–§2.7 — NOT copied from the AllMyPrinters slicer
// (AGPL-3.0) or any other source. What it does: resolve an
// Orca profile by its `inherits` chain into one flat JSON
// object (all profile access goes through this), read bed
// dimensions / nozzles / pause support out of a machine
// profile for the discovery endpoints, validate expert
// settings against the flattened process preset, and fill
// the U1 zero-temperature trap (a missing plate temp filled
// from its PEI sibling, never a plate switch). Pure static,
// fully harness-testable. Never throws on a bad profile:
// a missing or malformed profile reads as empty.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace C3DBridge;

public static class SlicerProfiles
{
    /// <summary>Flatten a preset JSON by its `inherits`
    /// chain into one JSON object: the base first, the child
    /// overriding on top. `inherits` is a file name (or an
    /// array of them), resolved in the preset's own folder,
    /// then the presets root. Cycles stop the chain; depth
    /// is capped at 10. A missing or malformed file flattens
    /// to an empty object, never an exception.</summary>
    public static JsonObject FlattenPreset(string presetJsonPath, string? presetsRoot = null)
    {
        var merged = new JsonObject();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        FlattenInto(presetJsonPath, presetsRoot, merged, visited, 0);
        return merged;
    }

    private static void FlattenInto(string path, string? presetsRoot, JsonObject merged, HashSet<string> visited, int depth)
    {
        if (depth > 10)
            return;
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { return; }
        if (!visited.Add(fullPath))
            return; // cycle — stop the chain here
        JsonObject? obj;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(fullPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;
            obj = JsonNode.Parse(doc.RootElement.GetRawText())?.AsObject();
            if (obj is null)
                return;
        }
        catch
        {
            return;
        }
        // The base first, then this file's own keys on top.
        var inherits = obj["inherits"];
        if (inherits is not null)
        {
            var names = new List<string>();
            if (inherits is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item?.GetValue<string>() is { } s && s.Length > 0)
                        names.Add(s);
            }
            else if (inherits.GetValue<string>() is { } single && single.Length > 0)
            {
                names.Add(single);
            }
            foreach (var name in names)
            {
                var basePath = ResolveInheritsPath(name, fullPath, presetsRoot);
                if (basePath is not null)
                    FlattenInto(basePath, presetsRoot, merged, visited, depth + 1);
            }
        }
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, "inherits", StringComparison.OrdinalIgnoreCase))
                continue;
            merged[kv.Key] = kv.Value?.DeepClone();
        }
    }

    private static string? ResolveInheritsPath(string name, string childPath, string? presetsRoot)
    {
        // A bare file name: same folder as the child, then
        // the presets root. A relative path with folders is
        // resolved against the child's folder. An absolute
        // path is used as-is when it exists.
        var candidates = new List<string>();
        if (Path.IsPathRooted(name))
        {
            candidates.Add(name);
        }
        else
        {
            var childDir = Path.GetDirectoryName(childPath) ?? "";
            candidates.Add(Path.Combine(childDir, name));
            if (presetsRoot is not null)
                candidates.Add(Path.Combine(presetsRoot, name));
        }
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { /* unusable candidate */ }
        }
        return null;
    }

    /// <summary>Bed dimensions [W, D, H] in mm from a
    /// flattened machine profile: `printable_area` polygon
    /// (min/max of the points) and `printable_height`, with
    /// sanity bounds (20–3000 mm). Null when the profile
    /// carries no usable bed.</summary>
    public static (double W, double D, double H)? BedDimensions(JsonObject machineProfile)
    {
        try
        {
            if (machineProfile["printable_area"] is not JsonArray area || area.Count == 0)
                return null;
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            foreach (var point in area)
            {
                if (point is not JsonArray pair || pair.Count < 2)
                    continue;
                if (!TryJsonDouble(pair[0], out var px) || !TryJsonDouble(pair[1], out var py))
                    continue;
                minX = Math.Min(minX, px); maxX = Math.Max(maxX, px);
                minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
            }
            if (minX == double.MaxValue)
                return null;
            var w = maxX - minX;
            var d = maxY - minY;
            double h = 0;
            if (!TryJsonDouble(machineProfile["printable_height"], out h))
                return null;
            if (w is < 20 or > 3000 || d is < 20 or > 3000 || h is < 20 or > 3000)
                return null;
            return (w, d, h);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Nozzle diameters that have a profile for
    /// the same machine: parsed from sibling machine preset
    /// file names ("... (0.4 nozzle)") and from each file's
    /// own `nozzle_diameter` value. Returns the distinct
    /// diameters in mm, ascending.</summary>
    public static IReadOnlyList<double> MachineNozzles(string presetsDir, string machineProfilePath)
    {
        var found = new SortedSet<double>();
        try
        {
            var dir = Path.GetDirectoryName(machineProfilePath) ?? presetsDir;
            var machineName = MachineNameFromFile(machineProfilePath);
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(machineName)
                    && !name.Contains(machineName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var m = System.Text.RegularExpressions.Regex.Match(name, @"\((\d+(?:\.\d+)?)\s*nozzle\)");
                if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var nz))
                    found.Add(nz);
                try
                {
                    var flat = FlattenPreset(file, presetsDir);
                    if (TryJsonDouble(flat["nozzle_diameter"], out var nd) && nd > 0)
                        found.Add(nd);
                }
                catch { /* one bad sibling never fails the list */ }
            }
        }
        catch { /* a missing dir reads as an empty list */ }
        return found.ToList();
    }

    private static string MachineNameFromFile(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        // "Bambu Lab X2D 0.4 nozzle" -> "Bambu Lab X2D";
        // "Snapmaker U1" stays whole.
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*?)\s*\(\d+(?:\.\d+)?\s*nozzle\)\s*$");
        if (m.Success)
            return m.Groups[1].Value.Trim();
        m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*?)\s+\d+(?:\.\d+)?\s*nozzle\s*$");
        return m.Success ? m.Groups[1].Value.Trim() : name;
    }

    /// <summary>Whether the machine profile reports a real
    /// pause G-code: the profile names one (a non-empty
    /// `pause_gcode` / `machine_pause_gcode` value).</summary>
    public static bool HasPauseGcode(JsonObject machineProfile)
    {
        foreach (var key in new[] { "pause_gcode", "machine_pause_gcode" })
        {
            if (machineProfile[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return true;
        }
        return false;
    }

    /// <summary>U1 zero-temperature fill (analysis §2.7):
    /// many vendor profiles define a temperature for only
    /// one PEI plate type; the U1's "Snapmaker PLA @U1" has
    /// `hot_plate_temp` 55 but `textured_plate_temp` 0, and
    /// Orca reads 0 as "plate not supported". Fill a zero
    /// plate temp from its nonzero PEI sibling — never
    /// switching the plate itself, because the U1 start code
    /// sets a Z-offset for the high-temp plate. Operates on
    /// a job-local copy of the process preset (never the
    /// shared preset). Returns (filled, note).</summary>
    public static (bool Filled, string Note) ApplyU1PlateTempFill(string processPresetCopyPath)
    {
        try
        {
            var text = File.ReadAllText(processPresetCopyPath);
            var obj = JsonNode.Parse(text)?.AsObject();
            if (obj is null)
                return (false, "process preset did not parse as JSON.");
            var hot = JsonTemp(obj, "hot_plate_temp");
            var textured = JsonTemp(obj, "textured_plate_temp");
            var filled = false;
            var note = "";
            if (hot is 0 && textured is > 0)
            {
                obj["hot_plate_temp"] = JsonValue.Create(textured.Value);
                filled = true;
                note = $"hot_plate_temp was 0; filled from textured_plate_temp ({textured.Value}).";
            }
            else if (textured is 0 && hot is > 0)
            {
                obj["textured_plate_temp"] = JsonValue.Create(hot.Value);
                filled = true;
                note = $"textured_plate_temp was 0; filled from hot_plate_temp ({hot.Value}).";
            }
            if (filled)
                File.WriteAllText(processPresetCopyPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return (filled, note);
        }
        catch (Exception ex)
        {
            return (false, $"plate-temp fill failed ({ex.Message}); slicing continues with the preset as-is.");
        }
    }

    private static int? JsonTemp(JsonObject obj, string key)
    {
        if (!TryJsonDouble(obj[key], out var v))
            return null;
        return (int)Math.Round(v);
    }

    private static bool TryJsonDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out value)) return true;
            if (v.TryGetValue<string>(out var s))
                return double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }
        return false;
    }

    /// <summary>Validate expert settings (`x_<key>` params)
    /// against the flattened process preset: a key that
    /// exists in the profile is applied; an unknown key is
    /// silently dropped and reported. Returns (applied,
    /// dropped). Values are kept as strings here; the
    /// engine writes them into the job's process-settings
    /// JSON as numbers/bools when they parse, else strings.</summary>
    public static (Dictionary<string, string> Applied, List<string> Dropped) ValidateExpertSettings(
        JsonObject flattenedProcess, IReadOnlyDictionary<string, string> xParams)
    {
        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        var dropped = new List<string>();
        foreach (var kv in xParams)
        {
            if (flattenedProcess.ContainsKey(kv.Key))
                applied[kv.Key] = kv.Value;
            else
                dropped.Add(kv.Key);
        }
        return (applied, dropped);
    }

    /// <summary>Write the applied expert settings into a
    /// job-local process-preset copy (a JSON object read
    /// from that copy). Numbers and bools are written
    /// typed; anything else is written as a string.</summary>
    public static void ApplyExpertSettings(JsonObject processCopy, IReadOnlyDictionary<string, string> applied)
    {
        foreach (var kv in applied)
        {
            if (double.TryParse(kv.Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var num))
                processCopy[kv.Key] = JsonValue.Create(num);
            else if (bool.TryParse(kv.Value, out var b))
                processCopy[kv.Key] = JsonValue.Create(b);
            else
                processCopy[kv.Key] = JsonValue.Create(kv.Value);
        }
    }
}
