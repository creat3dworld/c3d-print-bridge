// C3D Print Bridge — dashboard slice profiles, ALL filament types
// (2026.1214.0441-all-filament-slice-profiles, Marlena Dec 14, 2026:
// "We need to support all filament types"). On top of
// 2026.1214.0435-slice-profiles-silk-support-functional.
//
// Material is detected per filament preset (filament_type, preset
// name/id, file name; expert slice_profile may name a material to
// force it) and drives, in job-local preset copies only:
//   support Top Z / interface spacing / top interface layers,
//   outer-wall speed cap, nozzle bump + clamp to the filament's
//   own range, max-volumetric cap, TPU retraction sanity.
// Base materials: PLA, PETG, PET, ABS, ASA, TPU/TPE, PA (nylon),
// PC, PEEK/PEKK, PEI, PPS, PP, POM, PVDF, HIPS, PVA/BVOH soluble,
// and unknown/generic (safe PLA-like support, no temp/speed change).
// Variants on any base: silk, matte, CF/GF (carbon/glass fibre),
// wood, metal/marble/glow. Multi-filament: support gap = largest
// material gap (soluble support interface wins when present),
// outer-wall cap = slowest material cap.
// File design wins as much as possible: a key the model file
// carries in Metadata/project_settings.config is copied in / never
// tuned; defaults fill gaps only. Expert job key wins per key.
// Functional profile unchanged (5 walls + gyroid, selected only).
// Feature defaults: ironing topmost (suitable materials, not
// functional/fuzzy), elephant-foot per material, adaptive layer
// where the preset supports it, Arachne walls, seam aligned
// (back via slice_profile=seam-back), auto brim (none for
// flexible/soluble), fuzzy skin optional (slice_profile=fuzzy),
// tree(auto) support honouring file enforcer/blocker painting,
// avoid crossing walls, flow/pressure-advance calibration values
// preserved and sanity-clamped. Second list: PA enable from
// calibrated value, retraction, cooling fan per material, first
// layer speed cap, shells (3 walls/5 top, functional 5/4),
// infill-wall overlap, hole/XY compensation gap-fill only,
// bridging speed/flow, overhang speeds, precise wall, tree(auto)
// vs normal(auto) support (functional/explicit normal).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace C3DBridge;

public static class SliceProfiles
{
    public sealed record MaterialProfile(
        string Name, double SupportTopZ, double InterfaceSpacing,
        int TopInterfaceLayers, double? OuterWallCap, int NozzleBumpC,
        double NozzleCeilingC, double? MaxVolumetricCap,
        bool Flexible = false, bool Soluble = false,
        bool Silk = false, bool Matte = false, bool Fibre = false, bool Wood = false);

    // PLA defaults kept for compatibility / generic fallback.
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

    private static MaterialProfile Base(string text)
    {
        // Order matters: soluble/flexible/engineering first, PET
        // before PETG is wrong (PETG contains PET) so PETG first,
        // PEI/PEEK before PET/PE, PA before PLA is safe (word token).
        if (Has(text, "PVA", "BVOH"))
            return new("PVA-soluble", 0.00, 0.20, 3, 50, 0, 240, 8, Soluble: true);
        if (Has(text, "TPU", "TPE"))
            return new("TPU", 0.28, 0.50, 3, 25, 0, 250, 3.5, Flexible: true);
        if (Has(text, "PEEK", "PEKK"))
            return new("PEEK", 0.24, 0.40, 4, 40, 0, 420, 6);
        if (Has(text, "PEI", "ULTEM"))
            return new("PEI", 0.24, 0.40, 4, 40, 0, 400, 6);
        if (Has(text, "PPS"))
            return new("PPS", 0.22, 0.40, 4, 45, 0, 350, 7);
        if (Has(text, "PVDF"))
            return new("PVDF", 0.24, 0.40, 4, 40, 0, 300, 6);
        if (Has(text, "PA6", "PA12", "PA612", "PA", "NYLON"))
            return new("PA", 0.24, 0.40, 4, 50, 0, 320, 8);
        if (Has(text, "PC") || text.Contains("POLYCARBONATE"))
            return new("PC", 0.22, 0.40, 4, 50, 0, 320, 8);
        if (Has(text, "POM", "ACETAL"))
            return new("POM", 0.24, 0.40, 4, 45, 0, 260, 7);
        if (Has(text, "PP") || text.Contains("POLYPROPYLENE"))
            return new("PP", 0.28, 0.50, 3, 45, 0, 260, 7);
        if (Has(text, "HIPS"))
            return new("HIPS", 0.20, 0.35, 4, 60, 0, 270, 10);
        if (Has(text, "PETG"))
            return new("PETG", 0.24, 0.40, 4, null, 0, 280, null);
        if (Has(text, "PET"))
            return new("PET", 0.22, 0.40, 4, 50, 0, 300, 9);
        if (Has(text, "ASA"))
            return new("ASA", 0.20, 0.35, 4, null, 0, 280, null);
        if (Has(text, "ABS"))
            return new("ABS", 0.20, 0.35, 4, null, 0, 280, null);
        if (Has(text, "PLA"))
            return new("PLA", 0.16, 0.35, 5, null, 0, 240, null);
        return new("generic", 0.16, 0.35, 5, null, 0, 300, null);
    }

    private static bool Has(string text, params string[] tokens)
        => tokens.Any(t => Regex.IsMatch(text,
            "(?<![A-Z0-9])" + Regex.Escape(t) + "(?![A-Z0-9])"));

    /// <summary>Classify one filament from its preset text (plus an
    /// optional expert slice_profile that may force material/variant).</summary>
    public static MaterialProfile Classify(string presetText, string? expertProfile = null)
    {
        var text = (presetText + " " + (expertProfile ?? "")).ToUpperInvariant();
        var p = Base(text);
        var bump = 0;
        double? outer = p.OuterWallCap;
        double? vol = p.MaxVolumetricCap;
        var topZ = p.SupportTopZ;
        void CapOuter(double cap) => outer = outer is { } o ? Math.Min(o, cap) : cap;
        void CapVol(double cap) => vol = vol is { } v ? Math.Min(v, cap) : cap;
        var silk = text.Contains("SILK"); var matte = text.Contains("MATTE");
        var fibre = Has(text, "CF", "GF") || text.Contains("CARBON") || text.Contains("GLASS FIB") || text.Contains("GLASSFIB");
        var wood = text.Contains("WOOD");
        if (silk) { CapOuter(35); CapVol(10); bump = Math.Max(bump, SilkNozzleBumpC); }
        if (matte) { CapOuter(45); bump = Math.Max(bump, 5); }
        if (fibre)
        {
            CapOuter(45); CapVol(8); bump = Math.Max(bump, 5);
            if (!p.Soluble) topZ += 0.02;
        }
        if (wood) { CapOuter(40); CapVol(7); if (bump == 0) bump = -5; if (!p.Soluble) topZ += 0.02; }
        if (text.Contains("METAL") || text.Contains("MARBLE") || text.Contains("GLOW")
            || text.Contains("ABRASIVE"))
        { CapOuter(45); CapVol(8); }
        return p with
        {
            SupportTopZ = Math.Round(topZ, 2),
            OuterWallCap = outer,
            MaxVolumetricCap = vol,
            NozzleBumpC = bump, Silk = silk, Matte = matte, Fibre = fibre, Wood = wood,
        };
    }

    public static MaterialProfile ClassifyFilament(string path, string? json = null,
        IReadOnlyDictionary<string, string>? expert = null)
    {
        var text = Path.GetFileName(path);
        try
        {
            json ??= File.ReadAllText(path);
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is not null)
                foreach (var key in new[] { "name", "filament_settings_id", "filament_type", "filament_vendor" })
                    text += " " + TextOf(node[key]);
        }
        catch { }
        var profile = expert is not null && expert.TryGetValue("slice_profile", out var v) ? v : null;
        return Classify(text, profile);
    }

    public static bool WantsFunctional(string? processPresetPath, IReadOnlyDictionary<string, string>? expert)
        => ProfileHas(expert, "functional")
           || (processPresetPath ?? "").Contains("functional", StringComparison.OrdinalIgnoreCase);

    public static bool WantsSilk(IReadOnlyDictionary<string, string>? expert)
        => ProfileHas(expert, "silk");

    private static bool ProfileHas(IReadOnlyDictionary<string, string>? expert, string token)
        => expert is not null
           && expert.TryGetValue("slice_profile", out var v)
           && v.Contains(token, StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Material-aware process defaults: support gap from the
    /// materials in the job, outer-wall cap from the slowest material,
    /// functional when selected. File design / expert win per key;
    /// an outer-wall speed already slower than the cap is kept.</summary>
    public static string ApplyToProcessPresetJson(string json, bool functional,
        IReadOnlyList<MaterialProfile> materials,
        IReadOnlyDictionary<string, string>? expertSettings = null,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
    {
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            var mats = materials.Count > 0 ? materials : new[] { Classify("") };
            // Soluble support interface wins (zero gap is the point);
            // otherwise the stickiest/largest-gap material governs.
            var support = mats.FirstOrDefault(m => m.Soluble)
                          ?? mats.OrderByDescending(m => m.SupportTopZ)
                                 .ThenByDescending(m => m.InterfaceSpacing).First();
            Apply(node, new Dictionary<string, string>
            {
                ["support_top_z_distance"] = Fmt(support.SupportTopZ),
                ["support_interface_pattern"] = "rectilinear_interlaced",
                ["support_top_interface_layers"] = support.TopInterfaceLayers.ToString(CultureInfo.InvariantCulture),
                ["support_interface_spacing"] = Fmt(support.InterfaceSpacing),
            }, expertSettings, fileDesign);
            if (functional) Apply(node, FunctionalDefaults, expertSettings, fileDesign);
            // Full feature defaults (Marlena Dec 14: ironing,
            // elephant foot, adaptive layer, arachne, seam
            // aligned/back, brim auto, fuzzy optional, support
            // enforcer, avoid crossing walls). File/expert win.
            var profileText = expertSettings is not null
                && expertSettings.TryGetValue("slice_profile", out var pv) ? pv : "";
            var fuzzy = profileText.Contains("fuzzy", StringComparison.OrdinalIgnoreCase);
            var anyFlexOrSoluble = mats.Any(m => m.Flexible || m.Soluble);
            var ironingOk = !functional && !fuzzy && mats.All(m =>
                m.Name is "PLA" or "PETG" or "PET" or "ABS" or "ASA" or "generic"
                && !m.Fibre && !m.Wood && !m.Flexible && !m.Soluble);
            var elephant = mats.Max(m => m.Name switch
            {
                "PETG" or "PET" => 0.20, "PLA" or "ABS" or "ASA" or "HIPS" => 0.15,
                "TPU" => 0.10, "PVA-soluble" => 0.0, _ => 0.10,
            });
            var extras = new Dictionary<string, string>
            {
                ["wall_generator"] = "arachne",
                ["seam_position"] = profileText.Contains("seam-back", StringComparison.OrdinalIgnoreCase)
                    || profileText.Contains("back-seam", StringComparison.OrdinalIgnoreCase)
                    ? "back" : "aligned",
                ["avoid_crossing_wall"] = "1",
                ["elephant_foot_compensation"] = Fmt(elephant),
                ["brim_type"] = anyFlexOrSoluble ? "no_brim" : "auto_brim",
                ["brim_object_gap"] = "0.1",
                // Support enforcer/blocker painting in the file is
                // preserved untouched; tree(auto) honours it.
                ["support_type"] = "tree(auto)",
                ["support_threshold_angle"] = "30",
                ["support_remove_small_overhang"] = "1",
            };
            // Fuzzy skin is profile-choice ONLY, never a default:
            // untouched unless slice_profile=fuzzy selects it.
            if (fuzzy)
            {
                extras["fuzzy_skin"] = "external";
                extras["fuzzy_skin_thickness"] = "0.3";
                extras["fuzzy_skin_point_distance"] = "0.8";
                extras["fuzzy_skin_first_layer"] = "0";
            }
            if (ironingOk)
            {
                extras["ironing_type"] = "topmost";
                extras["ironing_flow"] = "10%";
                extras["ironing_spacing"] = "0.15";
                extras["ironing_speed"] = "30";
            }
            // Second feature list (Marlena Dec 14): retraction,
            // first layer, shells, overlap, bridging, overhang,
            // precise wall, tree/normal auto support.
            var rigid = mats.All(m => !m.Flexible && !m.Soluble);
            var firstLayerCap = mats.Min(m => m.Name switch
            {
                "TPU" => 25.0, "PEEK" or "PEI" or "PPS" or "PVDF" => 30.0,
                "PA" or "PC" or "PP" or "POM" => 35.0,
                "PETG" or "PET" or "ABS" or "ASA" or "HIPS" => 40.0, _ => 50.0,
            });
            extras["initial_layer_speed"] = Fmt(firstLayerCap);
            extras["retraction_length"] = Fmt(mats.Max(m => m.Name is "PETG" or "PET" or "PA" ? 1.0 : 0.8));
            extras["retraction_speed"] = anyFlexOrSoluble ? "30" : "35";
            extras["retraction_minimum_travel"] = "1.5";
            extras["wall_loops"] = functional ? "5" : "3";
            extras["top_shell_layers"] = "5";
            extras["bottom_shell_layers"] = functional ? "4" : "3";
            extras["infill_wall_overlap"] = mats.Any(m => m.Name.StartsWith("PET")) ? "20%" : "15%";
            extras["bridge_speed"] = Fmt(mats.Min(m => m.Flexible ? 25.0 : m.Name.StartsWith("PET") ? 40.0 : 50.0));
            extras["bridge_flow"] = mats.Any(m => m.Flexible || m.Name.StartsWith("PET")) ? "0.9" : "0.95";
            extras["thick_bridges"] = "0";
            extras["enable_overhang_speed"] = "1";
            var oh = anyFlexOrSoluble ? 0.5 : 1.0;
            extras["overhang_1_4_speed"] = Fmt(60 * oh);
            extras["overhang_2_4_speed"] = Fmt(50 * oh);
            extras["overhang_3_4_speed"] = Fmt(40 * oh);
            extras["overhang_4_4_speed"] = Fmt(30 * oh);
            extras["precise_wall_height"] = "1";
            // Tree vs normal auto: normal for functional strength
            // or explicit choice; tree(auto) otherwise.
            if (profileText.Contains("support-normal", StringComparison.OrdinalIgnoreCase)
                || (functional && !profileText.Contains("support-tree", StringComparison.OrdinalIgnoreCase)))
            {
                extras["support_type"] = "normal(auto)";
                extras["support_style"] = "default";
            }
            else
            {
                extras["support_style"] = functional ? "tree_strong" : "tree_organic";
            }
            Apply(node, extras, expertSettings, fileDesign);
            // Hole/XY compensation: gap-fill only when the preset
            // itself carries no compensation (never override a
            // calibrated preset/file/expert value).
            foreach (var (key, value) in new[]
            {
                ("xy_hole_compensation", rigid ? "0.05" : "0"),
                ("xy_contour_compensation", "0"),
            })
            {
                if (node.ContainsKey(key) || (expertSettings?.ContainsKey(key) ?? false)) continue;
                node[key] = fileDesign is not null && fileDesign.TryGetValue(key, out var cv) && cv is not null
                    ? cv.DeepClone() : JsonValue.Create(value);
            }
            // Adaptive layer height: only where the preset itself
            // carries the key (slicer supports it); never invent.
            if (node.ContainsKey("adaptive_layer_height")
                && !(expertSettings?.ContainsKey("adaptive_layer_height") ?? false))
            {
                node["adaptive_layer_height"] =
                    fileDesign is not null && fileDesign.TryGetValue("adaptive_layer_height", out var av) && av is not null
                        ? av.DeepClone() : JsonValue.Create("1");
            }
            var caps = mats.Where(m => m.OuterWallCap.HasValue)
                           .Select(m => m.OuterWallCap!.Value).ToList();
            if (caps.Count > 0
                && !(expertSettings?.ContainsKey("outer_wall_speed") ?? false)
                && !(fileDesign?.ContainsKey("outer_wall_speed") ?? false))
            {
                var cap = caps.Min();
                var current = FirstNumber(node["outer_wall_speed"]);
                if (current is null || current > cap)
                    node["outer_wall_speed"] = Fmt(cap);
            }
            else if (fileDesign is not null
                     && fileDesign.TryGetValue("outer_wall_speed", out var fw) && fw is not null
                     && !(expertSettings?.ContainsKey("outer_wall_speed") ?? false))
            {
                node["outer_wall_speed"] = fw.DeepClone();
            }
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }

    // Compatibility overload (silk boolean form).
    public static string ApplyToProcessPresetJson(string json, bool functional, bool silk,
        IReadOnlyDictionary<string, string>? expertSettings = null,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
        => ApplyToProcessPresetJson(json, functional,
            new[] { Classify(silk ? "PLA SILK" : "PLA") }, expertSettings, fileDesign);

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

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
    /// Metadata/project_settings.config (empty for STL/other).</summary>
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

    /// <summary>Material-aware filament copy: nozzle bump for
    /// silk/matte/CF/GF (wood -5), always clamped into the filament's
    /// own nozzle range and material ceiling; max-volumetric cap;
    /// flexible retraction sanity. Expert/file keys win per key.
    /// Array or scalar values keep their shape.</summary>
    public static string ApplyMaterialToFilamentJson(string json, MaterialProfile material,
        IReadOnlyDictionary<string, string>? expertSettings = null,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
    {
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            bool Blocked(string key) =>
                (expertSettings?.ContainsKey(key) ?? false)
                || (fileDesign?.ContainsKey(key) ?? false);
            if (!Blocked("nozzle_temperature"))
            {
                var cap = material.NozzleCeilingC;
                if (FirstNumber(node["nozzle_temperature_range_high"]) is { } high && high > 0)
                    cap = Math.Min(cap, high);
                var floor = FirstNumber(node["nozzle_temperature_range_low"]) is { } low && low > 0
                    ? low : 0;
                foreach (var key in new[] { "nozzle_temperature", "nozzle_temperature_initial_layer" })
                {
                    if (node[key] is null || Blocked(key)) continue;
                    node[key] = Bump(node[key], material.NozzleBumpC, floor, cap);
                }
            }
            if (material.MaxVolumetricCap is { } volCap
                && !Blocked("filament_max_volumetric_speed")
                && FirstNumber(node["filament_max_volumetric_speed"]) is { } vol && vol > volCap)
            {
                node["filament_max_volumetric_speed"] = CapValue(
                    node["filament_max_volumetric_speed"], volCap);
            }
            // Flow/temp calibration: preset calibration values are
            // preserved; only out-of-sane-range values are clamped.
            if (!Blocked("filament_flow_ratio")
                && FirstNumber(node["filament_flow_ratio"]) is { } fr && (fr < 0.85 || fr > 1.15))
                node["filament_flow_ratio"] = SetValue(node["filament_flow_ratio"],
                    Math.Clamp(fr, 0.85, 1.15));
            if (!Blocked("pressure_advance")
                && FirstNumber(node["pressure_advance"]) is { } pa && (pa < 0 || pa > 0.2))
                node["pressure_advance"] = SetValue(node["pressure_advance"],
                    Math.Clamp(pa, 0, 0.2));
            // PA/flow: a calibrated pressure-advance value turns
            // PA on (preset calibration preserved, never invented).
            if (!Blocked("enable_pressure_advance")
                && FirstNumber(node["pressure_advance"]) is { } paOn && paOn > 0)
                node["enable_pressure_advance"] = SetValue(node["enable_pressure_advance"], 1);
            // Cooling per material (fan min/max + overhang fan);
            // generic/unknown keeps its preset cooling untouched.
            var cooling = material.Name switch
            {
                "PLA" or "TPU" => (100.0, 100.0, 100.0),
                "PETG" or "PET" => (40.0, 80.0, 100.0),
                "ABS" or "ASA" or "PC" => (0.0, 30.0, 50.0),
                "PA" or "POM" or "HIPS" => (0.0, 50.0, 50.0),
                "PEEK" or "PEI" or "PPS" or "PVDF" => (0.0, 20.0, 50.0),
                "PP" or "PVA-soluble" => (50.0, 100.0, 100.0),
                _ => (-1.0, -1.0, -1.0),
            };
            if (cooling.Item1 >= 0)
            {
                if (!Blocked("fan_min_speed")) node["fan_min_speed"] = SetValue(node["fan_min_speed"], cooling.Item1);
                if (!Blocked("fan_max_speed")) node["fan_max_speed"] = SetValue(node["fan_max_speed"], cooling.Item2);
                if (!Blocked("overhang_fan_speed")) node["overhang_fan_speed"] = SetValue(node["overhang_fan_speed"], cooling.Item3);
            }
            if (material.Flexible)
            {
                if (!Blocked("filament_retraction_length")
                    && FirstNumber(node["filament_retraction_length"]) is { } rl && rl > 1.0)
                    node["filament_retraction_length"] = CapValue(node["filament_retraction_length"], 0.8);
                if (!Blocked("filament_retraction_speed")
                    && FirstNumber(node["filament_retraction_speed"]) is { } rs && rs > 30)
                    node["filament_retraction_speed"] = CapValue(node["filament_retraction_speed"], 30);
            }
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }

    // Compatibility: silk bump form.
    public static string ApplySilkToFilamentJson(string json,
        IReadOnlyDictionary<string, string>? expertSettings = null)
        => ApplyMaterialToFilamentJson(json, Classify("PLA SILK"), expertSettings);

    private static JsonNode? Bump(JsonNode? value, int bump, double floor, double cap)
    {
        if (value is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(Bump(item, bump, floor, cap));
            return outArr;
        }
        if (FirstNumber(value) is { } n)
            return JsonValue.Create(Math.Clamp(n + bump, floor, cap)
                .ToString("0", CultureInfo.InvariantCulture));
        return value?.DeepClone();
    }

    private static JsonNode? CapValue(JsonNode? value, double cap)
    {
        if (value is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(CapValue(item, cap));
            return outArr;
        }
        if (FirstNumber(value) is { } n)
            return JsonValue.Create(Math.Min(n, cap).ToString("0.##", CultureInfo.InvariantCulture));
        return value?.DeepClone();
    }

    private static JsonNode? SetValue(JsonNode? value, double set)
    {
        if (value is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(SetValue(item, set));
            return outArr;
        }
        return JsonValue.Create(set.ToString("0.##", CultureInfo.InvariantCulture));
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

    /// <summary>Job-local filament preset copies with material tuning
    /// applied per preset. Untuned paths pass through. Returns
    /// (Paths, AnyTuned).</summary>
    public static (IReadOnlyList<string> Paths, bool AnyTuned) PrepareFilamentPresets(
        IReadOnlyList<string> paths, string workDir,
        IReadOnlyDictionary<string, string>? expert,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
    {
        var result = new List<string>();
        var anyTuned = false;
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            try
            {
                var json = File.ReadAllText(path);
                var material = ClassifyFilament(path, json, expert);
                var tuned = ApplyMaterialToFilamentJson(json, material, expert, fileDesign);
                // Compare semantically: reformatting alone is not tuning.
                if (JsonNode.DeepEquals(JsonNode.Parse(tuned), JsonNode.Parse(json)) == false)
                {
                    anyTuned = true;
                    Directory.CreateDirectory(workDir);
                    var copy = Path.Combine(workDir, $"filament-{material.Name.ToLowerInvariant()}-{i}.json");
                    File.WriteAllText(copy, tuned);
                    result.Add(copy);
                    continue;
                }
            }
            catch { /* original preset slices as-is */ }
            result.Add(path);
        }
        return (result, anyTuned);
    }
}
