// C3D Print Bridge — setup export / import (2026.1207.1648,
// CONTRACT.md §F.22).
//
// A new PC is set up from an exported setup file: the scrubbed
// config (ConfigScrub — no key, no code, no password, ever)
// written to a file the owner picks, and read back by Import.
// Import validates the shape (dashboard URL present and
// http(s); printers a list) and refuses anything else in plain
// words — it never guesses a missing URL and never accepts a
// file carrying secrets (a dpapi: blob or a key field is
// refused outright, not silently stripped). The API key is
// NEVER in an export; a fresh PC pairs its own key after
// import (pairing code or dashboard download package).
// Never throws: every failure returns a reason.

using System.Text.Json;

namespace C3DBridge;

public static class ConfigBackup
{
    /// <summary>Write the scrubbed config to path. Returns
    /// (ok, detail).</summary>
    public static (bool Ok, string Detail) Export(BridgeConfig cfg, string path)
    {
        try
        {
            File.WriteAllText(path, ConfigScrub.ToScrubbedJson(cfg));
            return (true, $"Setup exported to {path} (no secrets included — pair a fresh API key on the new PC).");
        }
        catch (Exception ex)
        {
            return (false, $"Setup export failed: {ex.Message}");
        }
    }

    /// <summary>Read a setup file back into a BridgeConfig.
    /// Refuses files with secrets, with no dashboard URL, or
    /// with an unreadable shape. Printers keep only the
    /// scrubbed fields; everything else reads as empty and
    /// is filled in by Configure / the dashboard pull.</summary>
    public static (BridgeConfig? Config, string? Problem) Import(string path)
    {
        try
        {
            if (!File.Exists(path)) return (null, $"Setup file not found: {path}");
            var text = File.ReadAllText(path);
            if (text.Contains("dpapi:", StringComparison.Ordinal) ||
                text.Contains("bridge_key", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("access_code", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("password", StringComparison.OrdinalIgnoreCase))
                return (null, "Setup file refused: it contains secrets (a key, code, or password). Export a fresh setup file from the bridge — exports never include secrets.");
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("dashboard_base_url", out var urlEl) ||
                urlEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(urlEl.GetString()) ||
                DashboardLink.BuildDashboardUrl(urlEl.GetString()) is null)
                return (null, "Setup file refused: no usable dashboard URL in it. The URL comes from the dashboard download package or the Configure window — it is never guessed.");
            var cfg = new BridgeConfig
            {
                DashboardBaseUrl = urlEl.GetString()!.Trim(),
                BridgeName = root.TryGetProperty("bridge_name", out var bn) && bn.ValueKind == JsonValueKind.String
                    ? bn.GetString()! : "shop-pc",
                MachineId = root.TryGetProperty("machine_id", out var mid) && mid.ValueKind == JsonValueKind.String
                    ? mid.GetString()! : "",
                MachineName = root.TryGetProperty("machine_name", out var mn) && mn.ValueKind == JsonValueKind.String
                    ? mn.GetString()! : "",
                AutoUpdate = root.TryGetProperty("auto_update", out var au) && au.ValueKind == JsonValueKind.True,
            };
            var printers = new List<PrinterConfig>();
            if (root.TryGetProperty("printers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    string Get(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var ip = Get("ip");
                    if (string.IsNullOrWhiteSpace(ip)) continue;
                    printers.Add(new PrinterConfig
                    {
                        Name = string.IsNullOrWhiteSpace(Get("name")) ? ip : Get("name"),
                        Type = Get("type"),
                        Ip = ip,
                        Serial = Get("serial"),
                        Camera = el.TryGetProperty("camera", out var cam) && cam.ValueKind == JsonValueKind.True,
                        Mac = Get("mac"),
                    });
                }
            }
            return (cfg with { Printers = printers }, null);
        }
        catch (JsonException ex)
        {
            return (null, $"Setup file refused: it is not a readable setup file ({ex.Message}).");
        }
        catch (Exception ex)
        {
            return (null, $"Setup import failed: {ex.Message}");
        }
    }
}
