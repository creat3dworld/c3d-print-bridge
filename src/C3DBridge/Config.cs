// C3D Print Bridge — local configuration and secret storage.
//
// SECURITY RULES (owner-confirmed, Oct 20, 2026):
// - The bridge API key is NEVER in this repo, NEVER in code, and
//   NEVER in bridge-config.json. It lives in ONE restricted local
//   file on the PC (bridge-key.txt), created by setup, encrypted
//   with Windows DPAPI (current user only) where supported, so the
//   file on disk is ciphertext, not the plain key.
// - Printer LAN access codes live in the DASHBOARD with the
//   printer (2026.1112.2143-printer-access-codes, Marlena Nov 12,
//   2026: "The bridges should always get the code from the
//   dashboard"). The dashboard remains the authority for
//   CHANGES: a fetched code that differs still wins. Since
//   2026.1129.1777-access-code-persist, a code that wins is
//   persisted to this file AFTER it first authenticates (a
//   live MQTT report arrives with it — the printer accepted
//   the login). The disk always holds the last PROVEN code,
//   so a restart or an adapter rebuild never throws a working
//   code away. A fetched code that has never authenticated is
//   kept in memory only and is never written here. The old
//   rule ("a fetched code is never written back") was the
//   root cause of the Nov 29 farm outage (the diagnosis
//   §7 item 1: every move detection rebuilt the adapters
//   from disk and threw the in-memory code away) and is
//   reversed by this build. A code in this file is therefore
//   a proven fallback, not a competing authority: on
//   startup the bridge still fetches the dashboard code,
//   and a fetched code that differs still wins and is then
//   persisted after it proves itself.
// - A dashboard code the printer REFUSED is recorded in
//   rejected_dashboard_codes (serial -> code) and is never
//   re-adopted across restarts; a CHANGED dashboard value is
//   adopted normally. Blocklisted values are DPAPI-protected
//   on save like any other code — a rejected code is still
//   a code and is never stored in plain text on disk.
// - The example config shipped in the repo contains placeholders
//   only and must never be copied over a real config.

using System.Text.Json;

namespace C3DBridge;

public static class Config
{
    public static readonly string AppDir =
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string ConfigPath => Path.Combine(AppDir, "bridge-config.json");
    public static string KeyPath => Path.Combine(AppDir, "bridge-key.txt");
    public static string LogPath => Path.Combine(AppDir, "bridge.log");
    public static string TempDir => Path.Combine(AppDir, "temp");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    /// <summary>Load bridge-config.json. Returns null with a reason
    /// when the file is missing or invalid — the caller reports it,
    /// never invents defaults for printers.</summary>
    public static (BridgeConfig? Config, string? Error) Load()
    {
        if (!File.Exists(ConfigPath))
            return (null, $"Config file not found: {ConfigPath}. Run setup first (see SETUP.md).");

        try
        {
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<BridgeConfig>(json, JsonOptions);
            if (cfg is null) return (null, "Config file parsed to nothing; it is empty or invalid JSON.");
            cfg = cfg with { Printers = cfg.Printers.Select(pr => pr with { AccessCode = SecureStore.Unprotect(pr.AccessCode), PaxxPassword = SecureStore.Unprotect(pr.PaxxPassword), LoginPassword = SecureStore.Unprotect(pr.LoginPassword), FirmwareSshPassword = SecureStore.Unprotect(pr.FirmwareSshPassword) }).ToList() };
            // 2026.1129.1777-access-code-persist — the rejected-dashboard-code
            // blocklist is unprotected on load like any other code (see Save).
            if (cfg.RejectedDashboardCodes is not null && cfg.RejectedDashboardCodes.Count > 0)
                cfg = cfg with { RejectedDashboardCodes = cfg.RejectedDashboardCodes.ToDictionary(kv => kv.Key, kv => SecureStore.Unprotect(kv.Value) ?? "", StringComparer.OrdinalIgnoreCase) };
            // 2026.1213.1740-p2s-identity-serial-merge: merge identity by serial + rename
            // IP-as-name (P2S '10.0.0.125') + purge the stale
            // duplicate from disk, so it cannot re-seed the
            // flip-flop on restart. Access codes preserved
            // (Save re-protects; load already unprotected).
            var canonical = PrinterRegistry.Canonicalize(cfg.Printers, out var identityChanged);
            if (identityChanged)
            {
                cfg = cfg with { Printers = canonical };
                try { Save(cfg); Program.Log("[identity] Canonical printer identity persisted to bridge-config.json."); }
                catch (Exception ex) { Program.Log($"[identity] Could not persist canonical identity: {ex.Message}"); }
            }
            if (string.IsNullOrWhiteSpace(cfg.DashboardBaseUrl)) return (null, "Config is missing dashboard_base_url.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in cfg.Printers)
            {
                if (string.IsNullOrWhiteSpace(p.Name)) return (null, "A printer entry is missing its name.");
                if (!names.Add(p.Name)) return (null, $"Duplicate printer name in config: {p.Name}.");
                if (string.IsNullOrWhiteSpace(p.Type))
                    return (null, $"Printer '{p.Name}' has no type. Pick a brand/firmware in Configure.");
                if (string.IsNullOrWhiteSpace(p.Ip)) return (null, $"Printer '{p.Name}' is missing its IP address.");
            }
            return (cfg, null);
        }
        catch (Exception ex)
        {
            return (null, $"Could not read config file: {ex.Message}");
        }
    }

    /// <summary>Save a full config (used by the tray Configure
    /// window). Writes the whole file, so callers must load first
    /// and keep the fields they are not changing. Never touches
    /// the separate bridge-key file.</summary>
    public static void Save(BridgeConfig cfg)
    {
        // 2026.1129.1777-access-code-persist — the rejected-dashboard-code
        // blocklist is DPAPI-protected on save like a printer's AccessCode:
        // a rejected code is still a code and is never stored in plain
        // text on disk. (On non-Windows, Protect is the identity, the
        // same as for AccessCode — see SecureStore.)
        var blocklist = cfg.RejectedDashboardCodes is null ? null
            : cfg.RejectedDashboardCodes.ToDictionary(kv => kv.Key,
                kv => string.IsNullOrWhiteSpace(kv.Value) || kv.Value.StartsWith("dpapi:", StringComparison.Ordinal) ? kv.Value : SecureStore.Protect(kv.Value),
                StringComparer.OrdinalIgnoreCase);
        var safe = cfg with { RejectedDashboardCodes = blocklist!, Printers = cfg.Printers.Select(pr => pr with { AccessCode = string.IsNullOrWhiteSpace(pr.AccessCode) || pr.AccessCode.StartsWith("dpapi:", StringComparison.Ordinal) ? pr.AccessCode : SecureStore.Protect(pr.AccessCode), PaxxPassword = string.IsNullOrWhiteSpace(pr.PaxxPassword) || pr.PaxxPassword.StartsWith("dpapi:", StringComparison.Ordinal) ? pr.PaxxPassword : SecureStore.Protect(pr.PaxxPassword), LoginPassword = string.IsNullOrWhiteSpace(pr.LoginPassword) || pr.LoginPassword.StartsWith("dpapi:", StringComparison.Ordinal) ? pr.LoginPassword : SecureStore.Protect(pr.LoginPassword), FirmwareSshPassword = string.IsNullOrWhiteSpace(pr.FirmwareSshPassword) || pr.FirmwareSshPassword.StartsWith("dpapi:", StringComparison.Ordinal) ? pr.FirmwareSshPassword : SecureStore.Protect(pr.FirmwareSshPassword) }).ToList() };
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(safe, JsonOptions));
        RestrictFile(ConfigPath);
    }

    /// <summary>Write the example config (placeholders only) if no
    /// real config exists yet. Never overwrites an existing file.</summary>
    public static void WriteExampleIfMissing()
    {
        if (File.Exists(ConfigPath)) return;
        var example = new BridgeConfig
        {
            // NO hardcoded dashboard URL (2026.1207.1648):
            // the URL comes from the dashboard download
            // package (bridge-setup.json) or the Configure
            // window. A blank URL means setup is incomplete.
            DashboardBaseUrl = "",
            BridgeName = "shop-pc",
            Printers = new()
            {
                new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "192.168.1.100", Serial = "YOUR_PRINTER_SERIAL", AccessCode = "YOUR_BAMBU_LAN_ACCESS_CODE", Camera = true },
                new PrinterConfig { Name = "U1", Type = "snapmaker", Ip = "192.168.1.101", Camera = true },
            },
        };
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(example, JsonOptions));
        RestrictFile(ConfigPath);
    }

    /// <summary>Store the dashboard bridge API key in the restricted
    /// local key file. Overwrites any previous key (rotation).</summary>
    public static void StoreKey(string key)
    {
        var k = key.Trim();
        if (!k.StartsWith("dpapi:", StringComparison.Ordinal)) k = SecureStore.Protect(k);
        File.WriteAllText(KeyPath, k + Environment.NewLine);
        RestrictFile(KeyPath);
    }

    /// <summary>Read the stored bridge API key, or null when setup
    /// has not stored one yet.</summary>
    public static string? ReadKey()
    {
        if (!File.Exists(KeyPath)) return null;
        var raw = File.ReadAllText(KeyPath).Trim();
        var key = SecureStore.Unprotect(raw);
        if (!string.IsNullOrEmpty(key) && !raw.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            try { StoreKey(key); } catch { }
        }
        return string.IsNullOrEmpty(key) ? null : key;
    }

    /// <summary>Best-effort restriction. On Windows the key file
    /// lives in the owner's user-profile folder, which Windows
    /// already restricts to that user (plus administrators) — no
    /// extra ACL step is needed or taken. On Unix-like systems the
    /// file is chmod 600. Failures are logged by the caller path,
    /// not fatal: the key file still works, and the operator is
    /// told to keep the install folder private.</summary>
    public static bool RestrictFile(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
