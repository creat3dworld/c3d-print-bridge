// C3D Print Bridge — config scrubbing (2026.1207.1648).
//
// One allow-list for every place the bridge writes its config
// OUT (diagnostics bundle, setup export): only these fields
// ever leave the PC. Everything else — API key, access codes,
// passwords, rejected-code blocklist — is dropped by
// construction, never by filtering after the fact. If a new
// secret field is ever added to BridgeConfig, it is excluded
// here until someone deliberately allow-lists it.

using System.Text.Json;

namespace C3DBridge;

public static class ConfigScrub
{
    /// <summary>Scrubbed config as a plain object (safe to
    /// serialize anywhere): dashboard URL, bridge/machine
    /// identity, slicer paths, and per-printer name/type/IP/
    /// serial/camera/MAC only. No key, no code, no password,
    /// no dpapi: blob — ever.</summary>
    public static Dictionary<string, object?> ToScrubbedObject(BridgeConfig cfg)
    {
        return new Dictionary<string, object?>
        {
            ["dashboard_base_url"] = cfg.DashboardBaseUrl,
            ["bridge_name"] = cfg.BridgeName,
            ["machine_id"] = cfg.MachineId,
            ["machine_name"] = cfg.MachineName,
            ["auto_update"] = cfg.AutoUpdate,
            ["printers"] = cfg.Printers.Select(p => new Dictionary<string, object?>
            {
                ["name"] = p.Name,
                ["type"] = p.Type,
                ["ip"] = p.Ip,
                ["serial"] = p.Serial,
                ["camera"] = p.Camera,
                ["mac"] = p.Mac,
            }).ToList(),
        };
    }

    public static string ToScrubbedJson(BridgeConfig cfg) =>
        JsonSerializer.Serialize(ToScrubbedObject(cfg), new JsonSerializerOptions { WriteIndented = true });

    /// <summary>True when a text contains no secret marker:
    /// no dpapi: blob, no bridge-key value, no access code.
    /// The harness asserts this over every exported byte.</summary>
    public static bool LooksClean(string text, string? bridgeKey, BridgeConfig cfg)
    {
        if (text.Contains("dpapi:", StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(bridgeKey) && text.Contains(bridgeKey, StringComparison.Ordinal)) return false;
        foreach (var p in cfg.Printers)
        {
            foreach (var secret in new[] { p.AccessCode, p.PaxxPassword, p.LoginPassword, p.FirmwareSshPassword })
            {
                if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 8 &&
                    text.Contains(secret, StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }
}
