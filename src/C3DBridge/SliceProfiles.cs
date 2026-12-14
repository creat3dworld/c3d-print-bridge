// C3D Print Bridge — dashboard slice profiles
// (2026.1214.0435-slice-profiles-silk-support-functional, Marlena Dec 14, 2026).
// Three profiles forced into job-local preset copies in
// SliceEngine (process copy in PrepareProcessPreset, filament
// copies in Start), like ScarfSeam/BuildPlate. Explicit expert
// key wins per key; unparseable preset slices as-is.
//
// File design wins as much as possible: a key the model file
// carries in Metadata/project_settings.config is copied into
// the process preset and never overridden by a default/profile
// (defaults fill gaps only). Expert job settings win over file.
// 1. Support default (every slice, gap-fill): Top Z 0.16mm, interface
//    rectilinear_interlaced, 5 top interface layers, spacing
//    0.35mm — easier removal, cleaner underside (PLA reel;
//    expert support_top_z_distance wins, e.g. PETG bigger gap).
// 2. Functional (expert slice_profile=functional, or process
//    preset name carries "functional"): 5 wall loops + gyroid
//    infill. Not forced on decorative jobs.
// 3. Silk PLA glossy (auto: filament preset name/type carries
//    "silk", or expert slice_profile=silk): outer wall 35mm/s
//    in process copy; nozzle +10C in filament copy, capped at
//    the preset's nozzle_temperature_range_high (and 240 for
//    PLA) so shine never cooks past the filament's own range.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace C3DBridge;

public static class SliceProfiles
{
    public static readonly IReadOnlyDictionary<string, string> SupportDefaults =
        new Dictionary<string, string>
        {
            ["support_top_z_distance"] = "0.16",
            ["support_interface_pattern"] = "rectilinear_interlaced",
            ["support_top_interface_layers"] = "5",
            ["support_interface_spacing"] = "0.35",
        };

    public static readonly IReadOnlyDictionary<string, string> FunctionalDefaults =
        new Dictionary<string, string>
        {
            ["wall_loops"] = "5",
            ["sparse_infill_pattern"] = "gyroid",
        };

    public static readonly IReadOnlyDictionary<string, string> SilkProcessDefaults =
        new Dictionary<string, string>
        {
            ["outer_wall_speed"] = "35",
        };

    public const int SilkNozzleBumpC = 10;

    public static bool WantsFunctional(string? processPresetPath, IReadOnlyDictionary<string, string>? expert)
        => ProfileHas(expert, "functional")
           || (processPresetPath ?? "").Contains("functional", StringComparison.OrdinalIgnoreCase);

    public static bool WantsSilk(IReadOnlyDictionary<string, string>? expert)
        => ProfileHas(expert, "silk");

    private static bool ProfileHas(IReadOnlyDictionary<string, string>? expert, string token)
        => expert is not null
           && expert.TryGetValue("slice_profile", out var v)
           && v.Contains(token, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a filament preset is silk: file name,
    /// preset name/id, or filament_type carries "silk".</summary>
    public static bool IsSilkFilament(string path, string? json = null)
    {
        if (Path.GetFileName(path).Contains("silk", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            json ??= File.ReadAllText(path);
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return false;
            foreach (var key in new[] { "name", "filament_settings_id", "filament_type", "filament_vendor" })
                if (TextOf(node[key]).Contains("silk", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Force support (+functional/silk-process when
    /// selected) defaults into a job-local process preset JSON.</summary>
    public static string ApplyToProcessPresetJson(string json, bool functional, bool silk,
        IReadOnlyDictionary<string, string>? expertSettings = null,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
    {
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            Apply(node, SupportDefaults, expertSettings, fileDesign);
            if (functional) Apply(node, FunctionalDefaults, expertSettings, fileDesign);
            if (silk) Apply(node, SilkProcessDefaults, expertSettings, fileDesign);
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }

    private static void Apply(JsonObject node, IReadOnlyDictionary<string, string> defaults,
        IReadOnlyDictionary<string, string>? expert,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign)
    {
        foreach (var (key, value) in defaults)
        {
            if (expert is not null && expert.ContainsKey(key)) continue;
            // File design wins: copy the file's own value so
            // --load-settings does not override the designer.
            if (fileDesign is not null && fileDesign.TryGetValue(key, out var fileValue)
                && fileValue is not null)
            {
                node[key] = fileValue.DeepClone();
                continue;
            }
            node[key] = value;
        }
    }

    /// <summary>Model-file design settings from a 3MF's
    /// Metadata/project_settings.config (empty for STL/other).
    /// Only non-empty values count as design intent.</summary>
    public static IReadOnlyDictionary<string, JsonNode?> FileDesignSettings(string inputPath)
    {
        var result = new Dictionary<string, JsonNode?>();
        try
        {
            if (!inputPath.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase)) return result;
            using var zip = System.IO.Compression.ZipFile.OpenRead(inputPath);
            var entry = zip.GetEntry("Metadata/project_settings.config")
                        ?? zip.GetEntry("Metadata\\project_settings.config");
            if (entry is null) return result;
            using var reader = new StreamReader(entry.Open());
            var node = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
            if (node is null) return result;
            foreach (var kv in node)
                if (kv.Value is not null && kv.Value.ToJsonString().Trim('"').Length > 0)
                    result[kv.Key] = kv.Value.DeepClone();
        }
        catch { }
        return result;
    }

    /// <summary>Silk glossy filament copy: nozzle +10C (initial
    /// layer too when present), capped at range-high / 240 PLA.
    /// Expert nozzle_temperature wins (no bump). Array or scalar
    /// values keep their shape.</summary>
    public static string ApplySilkToFilamentJson(string json,
        IReadOnlyDictionary<string, string>? expertSettings = null)
    {
        if (expertSettings is not null && expertSettings.ContainsKey("nozzle_temperature")) return json;
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            var cap = 240.0;
            if (FirstNumber(node["nozzle_temperature_range_high"]) is { } high && high > 0)
                cap = Math.Min(cap, high);
            var isPla = TextOf(node["filament_type"]).Contains("PLA", StringComparison.OrdinalIgnoreCase);
            if (!isPla && FirstNumber(node["nozzle_temperature_range_high"]) is { } h2 && h2 > 0)
                cap = h2;
            foreach (var key in new[] { "nozzle_temperature", "nozzle_temperature_initial_layer" })
            {
                if (node[key] is null) continue;
                node[key] = Bump(node[key], cap);
            }
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }

    private static JsonNode? Bump(JsonNode? value, double cap)
    {
        if (value is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(Bump(item, cap));
            return outArr;
        }
        if (FirstNumber(value) is { } n)
            return JsonValue.Create(Math.Min(n + SilkNozzleBumpC, cap)
                .ToString("0", CultureInfo.InvariantCulture));
        return value?.DeepClone();
    }

    private static double? FirstNumber(JsonNode? value)
    {
        if (value is JsonArray arr)
            return arr.Count > 0 ? FirstNumber(arr[0]) : null;
        var text = TextOf(value);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static string TextOf(JsonNode? value)
    {
        if (value is null) return "";
        if (value is JsonArray arr) return arr.Count > 0 ? TextOf(arr[0]) : "";
        try { return value.GetValue<string>() ?? ""; }
        catch { return value.ToJsonString(); }
    }

    /// <summary>Job-local filament preset copies with silk bump
    /// applied to silk presets (all presets when expert asks
    /// silk). Non-silk paths pass through untouched. Returns
    /// (Paths, AnySilk).</summary>
    public static (IReadOnlyList<string> Paths, bool AnySilk) PrepareFilamentPresets(
        IReadOnlyList<string> paths, string workDir, IReadOnlyDictionary<string, string>? expert)
    {
        var forceSilk = WantsSilk(expert);
        var result = new List<string>();
        var anySilk = false;
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            try
            {
                var json = File.ReadAllText(path);
                if (forceSilk || IsSilkFilament(path, json))
                {
                    anySilk = true;
                    // Silk profile tuning of the filament preset
                    // (not model design): +10C capped at range.
                    var bumped = ApplySilkToFilamentJson(json, expert);
                    if (bumped != json)
                    {
                        Directory.CreateDirectory(workDir);
                        var copy = Path.Combine(workDir, $"filament-silk-{i}.json");
                        File.WriteAllText(copy, bumped);
                        result.Add(copy);
                        continue;
                    }
                }
            }
            catch { /* original preset slices as-is */ }
            result.Add(path);
        }
        return (result, anySilk);
    }
}
