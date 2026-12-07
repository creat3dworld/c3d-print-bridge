// C3D Print Bridge — first-run provisioning (2026.1109).
//
// Two ways a new install gets its bridge key with NO typing or
// pasting. The dashboard-prepackaged installer is the PRIMARY
// route; the pairing-code exchange is the FALLBACK for a bridge
// installed from a GitHub file.
//
//  1. PREPACKAGED (primary): the dashboard builds a one-time
//     installer download that drops bridge-setup.json next to
//     the exe: { dashboard_url, machine_id, machine_name,
//     bridge_key }. On first start Apply() stores the key via
//     Config.StoreKey (DPAPI on Windows), writes the dashboard
//     URL + machine identity into bridge-config.json, deletes
//     bridge-setup.json, and logs that provisioning completed.
//     The key value is never logged, never printed, never in
//     an exception message. If a key is already stored, the
//     setup file is IGNORED — a re-install can never overwrite
//     the live key — and deleted when it carries a key, so no
//     plaintext key lies around afterwards.
//  2. PAIRING CODE (fallback): `C3DBridge.exe setup
//     --pairing-code <code> --dashboard <url> --machine <name>`
//     exchanges the single-use code at the dashboard's
//     /bridge/pairing/exchange endpoint and stores the
//     returned bridge_key the same way. On any failure it
//     prints the exact error and exits non-zero; a partial
//     key is never stored.
//
// This class deliberately does NOT call Program.Log: it logs
// with its own Log() (same timestamped format) so it can be
// compiled and tested on its own, without the WinForms entry
// point. The key-format check below mirrors
// DashboardClient.IsValidRotatedKey and the PROTOCOL.md
// contract (dashboard keys are bin2hex(random_bytes(32)):
// exactly 64 lowercase hex chars) — if the dashboard ever
// changes its key format, both places must change together.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public static class FirstRunProvisioning
{
    /// <summary>Prepackaged setup file, written next to the exe by
    /// the dashboard-built installer. Single use: consumed (and
    /// deleted) on first start.</summary>
    public static string SetupPath => Path.Combine(Config.AppDir, "bridge-setup.json");

    // NO hardcoded dashboard URL (2026.1207.1648): the URL
    // comes from the dashboard download package
    // (bridge-setup.json) or the --dashboard argument. A
    // missing/invalid URL is a failed setup, never a silent
    // fallback to any default.
    private const string PairingExchangePath = "/wp-json/c3d-shipping/v1/bridge/pairing/exchange";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The dashboard-prepackaged setup file. All fields
    /// optional except bridge_key and dashboard_url: the
    /// download package carries the dashboard's own URL, so
    /// the buyer never types one — a missing dashboard_url
    /// means the package is incomplete and nothing is
    /// provisioned. A missing machine_id means this PC's
    /// hostname slug, a missing machine_name means the hostname.</summary>
    public sealed record SetupFile
    {
        [JsonPropertyName("dashboard_url")] public string? DashboardUrl { get; init; }
        [JsonPropertyName("machine_id")] public string? MachineId { get; init; }
        [JsonPropertyName("machine_name")] public string? MachineName { get; init; }
        [JsonPropertyName("bridge_key")] public string? BridgeKey { get; init; }
        /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139,
        /// CONTRACT.md §Q.5): the dashboard's slicer
        /// default install locations, keyed by slicer word
        /// to a default install directory. Optional; absent
        /// means the C:\Program Files fallback. Read here
        /// and persisted into bridge-config.json so
        /// SlicerSetup can discover slicers there.</summary>
        [JsonPropertyName("slicer_default_locations")] public Dictionary<string, string>? SlicerDefaultLocations { get; init; }
    }

    private static readonly object LogLock = new();

    private static void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (LogLock)
        {
            Console.WriteLine(line);
            try { File.AppendAllText(Config.LogPath, line + Environment.NewLine); }
            catch { /* logging must never crash the bridge */ }
        }
    }

    /// <summary>Consume bridge-setup.json on first start, if one
    /// is present. No-op when the file is absent. Never throws:
    /// a bad setup file is logged and left in place for the
    /// operator instead of crashing the bridge. The key value
    /// is never logged.</summary>
    public static void Apply()
    {
        if (!File.Exists(SetupPath)) return;

        SetupFile? setup;
        try
        {
            setup = JsonSerializer.Deserialize<SetupFile>(File.ReadAllText(SetupPath), JsonOptions);
        }
        catch (Exception ex)
        {
            Log($"WARNING: bridge-setup.json could not be read ({ex.Message}); leaving it in place — fix it or delete it by hand.");
            return;
        }
        if (setup is null)
        {
            Log("WARNING: bridge-setup.json is empty; leaving it in place.");
            return;
        }

        var hasKey = !string.IsNullOrWhiteSpace(setup.BridgeKey);

        if (Config.ReadKey() is not null)
        {
            // A key is already stored: the packaged file is
            // ignored (a re-install never overwrites the live
            // key) and deleted when it carries a key, so no
            // plaintext key lies around afterwards.
            if (hasKey)
            {
                try
                {
                    File.Delete(SetupPath);
                    Log("bridge-setup.json removed — a bridge key is already stored, so the packaged key was ignored (never logged).");
                }
                catch (Exception ex)
                {
                    Log($"WARNING: bridge-setup.json could not be deleted ({ex.Message}); it still holds a plaintext key — delete it by hand.");
                }
            }
            return;
        }

        if (!hasKey)
        {
            Log("WARNING: bridge-setup.json has no bridge_key; nothing provisioned. Delete it or replace it with a fresh package from the dashboard.");
            return;
        }

        var key = setup.BridgeKey!.Trim();
        if (!IsValidBridgeKey(key))
        {
            Log("ERROR: bridge-setup.json carries a bridge_key that is not a dashboard-issued key (64 hex chars); nothing stored. Get a fresh package from the dashboard.");
            return;
        }

        // NO hardcoded fallback (2026.1207.1648): the package
        // must carry its own dashboard URL. A missing/invalid
        // URL refuses provisioning ENTIRELY — the key is not
        // stored either, because a key without its dashboard
        // is useless and would silently point nowhere.
        var dashboardUrl = NormalizeDashboardUrl(setup.DashboardUrl);
        if (dashboardUrl is null)
        {
            Log("ERROR: bridge-setup.json has no usable dashboard_url; nothing provisioned. Get a fresh download package from YOUR dashboard — the package carries your dashboard's address, and the bridge never assumes one.");
            return;
        }
        var machineName = string.IsNullOrWhiteSpace(setup.MachineName) ? Environment.MachineName : setup.MachineName!.Trim();
        var (machineId, problem) = MachineInfo.NormalizeMachineId(setup.MachineId);
        if (machineId is null)
        {
            if (problem is not null)
                Log($"WARNING: packaged machine_id rejected ({problem}); using this PC's hostname instead.");
            machineId = SlugifyMachineName(machineName);
        }

        try
        {
            Config.StoreKey(key);
        }
        catch (Exception ex)
        {
            Log($"ERROR: bridge key from bridge-setup.json could not be stored ({ex.Message}); setup file left in place.");
            return;
        }

        try
        {
            ApplyIdentityToConfig(dashboardUrl, machineId, machineName, setup.SlicerDefaultLocations);
        }
        catch (Exception ex)
        {
            Log($"ERROR: key stored, but dashboard/machine identity could not be written to bridge-config.json ({ex.Message}); setup file left in place — the bridge runs with the stored key and the existing config.");
            return;
        }

        try
        {
            File.Delete(SetupPath);
        }
        catch (Exception ex)
        {
            Log($"WARNING: provisioning completed, but bridge-setup.json could not be deleted ({ex.Message}); delete it by hand — it still holds the plaintext key.");
            return;
        }

        Log($"First-run provisioning completed: bridge key stored, dashboard {dashboardUrl}, machine {machineId} ({machineName}).");
    }

    /// <summary>Pairing-exchange attempts: the initial attempt
    /// plus two re-prompts for a fresh rotating PIN. Bounded
    /// so a wrong PIN can never loop forever; a wrong/expired
    /// PIN never burns the pairing code, so the retries are
    /// safe.</summary>
    internal const int MaxPairingAttempts = 3;

    /// <summary>Whether a pairing-exchange 401 should prompt
    /// for a fresh PIN and retry: any 401 while attempts
    /// remain. Pure so the harness can pin it. A rotating PIN
    /// that expired between reading and sending is the common
    /// 401 — the retry always prompts for a FRESH PIN, never
    /// resends the expired one.</summary>
    internal static bool ShouldRetryPinAfter401(HttpStatusCode status, int attempt, int maxAttempts)
        => status == HttpStatusCode.Unauthorized && attempt < maxAttempts - 1;

    /// <summary>Read a bind PIN from the operator (masked).
    /// Overridable so the harness can script the retry without
    /// a console; production always uses the masked console
    /// read. The value is never logged or stored.</summary>
    internal static Func<string> PinReader { get; set; } = ReadMaskedLine;

    /// <summary>Pairing-code setup command (fallback route):
    /// exchange a single-use code for the bridge key, store it,
    /// and write the dashboard URL + machine identity into the
    /// config. Returns 0 on success, 1 on any failure — and on
    /// failure nothing is stored, so a bad code can never leave
    /// a partial key behind. The key value is never printed.
    /// AUTHORIZED BRIDGES (2026.1203.1790): when the dashboard
    /// has a bind PIN set, the first attempt (no PIN) fails with
    /// 401 and the exchange is retried with the PIN — passed
    /// with --pin, or prompted on the console (masked) when
    /// none was passed. When no PIN is set, the first attempt
    /// succeeds and no prompt appears. ROTATING BIND PIN
    /// (2026.1203, dashboard 0326): the PIN is a 6-digit code
    /// that changes every 90 seconds. A 401 after a PIN was
    /// tried almost always means the code rotated between
    /// reading and sending — so any 401 with attempts left
    /// re-prompts for a FRESH PIN (never resends the expired
    /// one) and retries, up to MaxPairingAttempts attempts
    /// total. A missing/wrong/expired PIN never burns the
    /// pairing code (dashboard 0326), so the retries are safe.
    /// The PIN is a local variable only — it is never written
    /// to config or disk, never logged, and never printed.
    /// SYSTEM IDENTITY (2026.1203.1790): the exchange carries
    /// this PC's system serial + primary local IPv4 (contract
    /// §K.1) so the dashboard can dedupe a re-register on the
    /// serial instead of adding a "-2" record.</summary>
    public static async Task<int> RunPairingSetupAsync(string code, string? dashboardUrl, string? machineNameArg, string? pin = null)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            Console.WriteLine("No pairing code given. Use: C3DBridge.exe setup --pairing-code <code> [--dashboard <url>] [--machine <name>] [--pin <pin>]");
            return 1;
        }

        // NO hardcoded fallback (2026.1207.1648): the pairing
        // flow prompts for the dashboard URL when --dashboard
        // was not given (or was not usable) and refuses with
        // a blank one. The URL comes from the owner's own
        // dashboard; it is never assumed.
        var dashboard = NormalizeDashboardUrl(dashboardUrl);
        if (dashboard is null)
        {
            Console.Write("Enter your dashboard URL (e.g. https://your-shop.com): ");
            dashboard = NormalizeDashboardUrl(Console.ReadLine());
        }
        if (dashboard is null)
        {
            Console.WriteLine("No usable dashboard URL given; pairing not attempted. Run setup again with --dashboard <your dashboard URL>.");
            return 1;
        }
        var machineName = string.IsNullOrWhiteSpace(machineNameArg) ? Environment.MachineName : machineNameArg!.Trim();
        var machineId = SlugifyMachineName(machineName);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("C3DBridge/1.0");

        HttpResponseMessage? res = null;
        var triedPin = pin;
        for (var attempt = 0; attempt < MaxPairingAttempts; attempt++)
        {
            var body = JsonSerializer.Serialize(new
            {
                code = code.Trim(),
                machine_id = machineId,
                machine_name = machineName,
                pin = string.IsNullOrWhiteSpace(triedPin) ? null : triedPin.Trim(),
                system_serial = SystemIdentity.SystemSerial,
                ip_address = SystemIdentity.LocalIpAddress,
            }, JsonOptions);

            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                res = await http.PostAsync(dashboard + PairingExchangePath, content);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Pairing exchange failed: could not reach the dashboard at {dashboard} ({ex.Message}). Nothing stored.");
                return 1;
            }

            if (res.IsSuccessStatusCode) break;
            // ROTATING BIND PIN (2026.1203, dashboard 0326):
            // the PIN is a 6-digit code that changes every 90
            // seconds. A 401 after a PIN was tried almost
            // always means the code rotated between reading
            // and sending — so any 401 with attempts left
            // re-prompts for a FRESH PIN (never resends the
            // expired one) and retries. Any other failure, or
            // a 401 on the last attempt: fall through to the
            // failure report below (the PIN value is never
            // printed, and the code is not burned by a failed
            // exchange).
            if (!ShouldRetryPinAfter401(res.StatusCode, attempt, MaxPairingAttempts))
                break;
            res.Dispose();
            res = null;
            Console.Write(attempt == 0 && triedPin is null
                ? "The dashboard requires a bind PIN for this bridge. Enter the current bind PIN: "
                : "That PIN was wrong or has expired (the code changes every 90 seconds). Enter the current bind PIN from the dashboard: ");
            var entered = PinReader();
            Console.WriteLine();
            if (string.IsNullOrWhiteSpace(entered))
            {
                Console.WriteLine("No PIN entered. Nothing stored.");
                return 1;
            }
            triedPin = entered.Trim();
        }

        if (res is null)
        {
            // Unreachable in practice (the loop always assigns
            // a response or returns), but the compiler cannot
            // prove it — fail plainly rather than dereference.
            Console.WriteLine("Pairing exchange failed: no response from the dashboard. Nothing stored.");
            return 1;
        }

        using (res!)
        {
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
            {
                Console.WriteLine($"Pairing exchange failed: HTTP {(int)res.StatusCode} {res.ReasonPhrase}. {SafeErrorDetail(text)}");
                Console.WriteLine("Nothing stored. The pairing code may be wrong or expired, or the bind PIN was wrong or has expired (the code changes every 90 seconds — use the code currently shown on the dashboard). Get a fresh pairing code from the dashboard (codes are single-use and expire after 30 minutes).");
                return 1;
            }

            // Parse + validate the reply first: a bad reply stores
            // nothing, even though the HTTP call succeeded.
            var (key, respMachineId, respMachineName) = ParseExchangeResponse(text);
            if (key is null)
            {
                Console.WriteLine("Pairing exchange failed: the dashboard did not return a valid bridge key. Nothing stored.");
                return 1;
            }

            var finalId = respMachineId is not null && MachineInfo.NormalizeMachineId(respMachineId).Id is string rid
                ? rid
                : machineId;
            var finalName = string.IsNullOrWhiteSpace(respMachineName) ? machineName : respMachineName!.Trim();

            try
            {
                Config.StoreKey(key.Trim());
                ApplyIdentityToConfig(dashboard, finalId, finalName);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Pairing exchange succeeded and the key was stored, but the dashboard/machine identity could not be written to bridge-config.json ({ex.Message}). Edit bridge-config.json by hand (dashboard_url, machine_id, machine_name), or delete bridge-key.txt and run setup again with a fresh pairing code.");
                return 1;
            }

            Console.WriteLine($"Bridge key stored for machine {finalId} ({finalName}); dashboard {dashboard}.");
            Console.WriteLine("The key is in the restricted local key file on this PC and was not printed.");
            return 0;
        }
    }

    /// <summary>Parse a pairing-exchange reply: (bridge_key,
    /// machine_id, machine_name), or (null, null, null) when the
    /// reply is unreadable or carries no valid dashboard key.
    /// Extracted so the reply handling is testable without a
    /// live HTTP round-trip; the transport itself follows the
    /// same pattern as DashboardClient.</summary>
    internal static (string? Key, string? MachineId, string? MachineName) ParseExchangeResponse(string body)
    {
        string? key;
        string? respMachineId = null;
        string? respMachineName = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            key = root.TryGetProperty("bridge_key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (root.TryGetProperty("machine_id", out var mi) && mi.ValueKind == JsonValueKind.String) respMachineId = mi.GetString();
            if (root.TryGetProperty("machine_name", out var mn) && mn.ValueKind == JsonValueKind.String) respMachineName = mn.GetString();
        }
        catch
        {
            return (null, null, null);
        }
        if (string.IsNullOrWhiteSpace(key) || !IsValidBridgeKey(key.Trim()))
            return (null, null, null);
        return (key.Trim(), respMachineId, respMachineName);
    }

    /// <summary>Write the dashboard URL + machine identity into
    /// bridge-config.json, preserving everything else (printers,
    /// slicer paths, intervals). Creates a minimal config when
    /// none exists yet. The packaged slicer default locations,
    /// when present, are merged in (non-blank values only) so
    /// SlicerSetup discovers slicers there. Throws when an existing
    /// config file cannot be read — a broken config is never
    /// silently overwritten with a fresh one that would lose printers.</summary>
    private static void ApplyIdentityToConfig(string dashboardUrl, string machineId, string machineName,
        IReadOnlyDictionary<string, string>? slicerDefaultLocations = null)
    {
        BridgeConfig cfg;
        if (!File.Exists(Config.ConfigPath))
        {
            cfg = new BridgeConfig
            {
                DashboardBaseUrl = dashboardUrl,
                BridgeName = machineId,
                MachineId = machineId,
                MachineName = machineName,
                Printers = new(),
            };
        }
        else
        {
            var (existing, error) = Config.Load();
            if (existing is null)
                throw new InvalidOperationException($"bridge-config.json could not be read: {error}");
            cfg = existing with
            {
                DashboardBaseUrl = dashboardUrl,
                MachineId = machineId,
                MachineName = machineName,
            };
        }
        if (slicerDefaultLocations is not null)
        {
            var defaults = new Dictionary<string, string>(cfg.SlicerDefaultLocations, StringComparer.OrdinalIgnoreCase);
            foreach (var (slicer, location) in slicerDefaultLocations)
            {
                if (!string.IsNullOrWhiteSpace(location))
                    defaults[slicer] = location.Trim();
            }
            cfg = cfg with { SlicerDefaultLocations = defaults };
        }
        Config.Save(cfg);
    }

    /// <summary>Dashboard keys are bin2hex(random_bytes(32)):
    /// exactly 64 lowercase hex chars. Anything else is not a
    /// key the dashboard generated — never store it, so a
    /// malformed or hostile reply can never corrupt the key
    /// file. Mirrors DashboardClient.IsValidRotatedKey.</summary>
    private static bool IsValidBridgeKey(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length != 64) return false;
        foreach (var ch in candidate)
        {
            var ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>Turn a PC/hostname into a machine_id slug:
    /// lowercase, [a-z0-9_-] only, anything else becomes "-"
    /// (collapsed, trimmed). "3D1PC" -&gt; "3d1pc". Never empty:
    /// a name with no usable characters becomes "bridge".</summary>
    public static string SlugifyMachineName(string? name)
    {
        var sb = new StringBuilder();
        var lastDash = false;
        foreach (var ch in (name ?? "").Trim().ToLowerInvariant())
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_';
            if (ok)
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var slug = sb.ToString().Trim('-', '_');
        return slug.Length == 0 ? "bridge" : slug;
    }

    /// <summary>Normalize a dashboard URL to its canonical
    /// form (trailing slash trimmed), or null when it is
    /// blank or not an http(s) URL. Null means "no usable
    /// URL" — the caller refuses plainly; there is no
    /// default to fall back to.</summary>
    public static string? NormalizeDashboardUrl(string? raw)
    {
        var url = (raw ?? "").Trim();
        if (url.Length == 0) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return uri.ToString().TrimEnd('/');
    }

    /// <summary>Error detail safe to print: truncated, and
    /// withheld entirely when it mentions a key (a failure
    /// body must never be the channel a key leaks through).</summary>
    private static string SafeErrorDetail(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var detail = text.Trim();
        if (detail.Contains("bridge_key", StringComparison.OrdinalIgnoreCase))
            return "(dashboard error detail withheld — it mentioned a key)";
        if (detail.Length > 300) detail = detail[..300] + "…";
        return detail;
    }

    /// <summary>Masked console read for the bind PIN (same
    /// shape as Program.ReadMaskedLine, local so this class
    /// stays compilable on its own): the PIN is echoed as
    /// "*" and is never printed back.</summary>
    private static string ReadMaskedLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
            {
                sb.Length--;
                Console.Write("\b \b");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write("*");
            }
        }
        return sb.ToString();
    }
}
