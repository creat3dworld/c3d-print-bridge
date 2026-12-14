// C3D Print Bridge — scarf seam slice default
// (2026.1214.0427-scarf-seam-default, Marlena Dec 14, 2026).
// Every dashboard slice gets scarf seam: Contour and Hole,
// start height 30%, steps 40, length 2mm — forced into the
// job-local process-preset copy in SliceEngine.PrepareProcessPreset,
// like BuildPlate curr_bed_type. Keys are the shared
// Bambu Studio / OrcaSlicer / Snapmaker Orca process keys
// (seam_slope_*; enum none/external/all, all = contour+hole).
// Bambu Studio keeps scarf in the filament profile unless
// override_filament_scarf_seam_setting=1, so that is forced
// too (unknown keys are ignored by Orca-family slicers).
// Expert wins; model-file design (project_settings.config)
// wins over the default — defaults fill gaps only
// (Marlena Dec 14, 2026).
using System.Text.Json;
using System.Text.Json.Nodes;

namespace C3DBridge;

public static class ScarfSeam
{
    public static readonly IReadOnlyDictionary<string, string> Defaults =
        new Dictionary<string, string>
        {
            ["override_filament_scarf_seam_setting"] = "1",
            ["seam_slope_type"] = "all",            // Contour and Hole
            ["seam_slope_start_height"] = "30%",
            ["seam_slope_steps"] = "40",
            ["seam_slope_min_length"] = "2",        // mm
        };

    /// <summary>Force the scarf-seam defaults into a job-local
    /// preset JSON copy. Keys present in expertSettings are
    /// left alone. Returns rewritten text, or original when
    /// unparseable (slice continues; never fail on this).</summary>
    public static string ApplyToPresetJson(string json, IReadOnlyDictionary<string, string>? expertSettings = null,
        IReadOnlyDictionary<string, JsonNode?>? fileDesign = null)
    {
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            if (node is null) return json;
            foreach (var (key, value) in Defaults)
            {
                if (expertSettings is not null && expertSettings.ContainsKey(key)) continue;
                // File design wins: copy file value, never override.
                if (fileDesign is not null && fileDesign.TryGetValue(key, out var fileValue)
                    && fileValue is not null)
                {
                    node[key] = fileValue.DeepClone();
                    continue;
                }
                node[key] = value;
            }
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return json; }
    }
}
