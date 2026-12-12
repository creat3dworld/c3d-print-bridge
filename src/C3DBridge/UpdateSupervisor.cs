// C3D Print Bridge — update supervisor (2026.1212.0758-ab-update-supervisor).
//
// Marlena, Dec 12 2026: updates are READ-ONLY on the bridge
// side. The dashboard publishes a signed release manifest
// (desired version / hash / download path); this supervisor
// — a separate, pinned process that rarely changes — pulls
// it, installs to the inactive A/B slot, health-checks the
// new bridge, switches, and auto-rolls back on failed
// health. "Update now" is publishing a desired version;
// rollback is publishing an older one. There is no update
// command queue in this flow and nothing can command an
// install. The only write is a status report on its own
// endpoint; a failed status write never blocks an update.
// The farm API stays read/write; only updates changed.
//
// Layout under the install root:
//   app\                 junction to the active slot (the
//                        scheduled task path never changes);
//                        before the first switch it is the
//                        real slot-A directory
//   slots\app-a, app-b   the two slots; old slot kept
//   state\               shared config/key/log/failed-slices
//                        (symlinked into each slot)
//   supervisor\          pinned copy of this exe + pin file
//   update-state.json    active/previous slot + versions,
//                        manifest ETag, last result
//
// Every step is bounded and reported with a reason. A
// pending wait (printing/slicing/transfer) is reported as
// pending, distinctly from a wedge; a timeout is a failed
// report with the step named, never silence.

using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace C3DBridge;

public sealed record UpdateManifest(
    int ManifestVersion, string Channel, string DesiredVersion,
    string Sha256, long Size, string DownloadPath, bool AutoUpdate,
    int SupervisorProtocol, long PublishedAt, string Notes,
    string SigningPublicKey, string Signature);

public enum UpdateDecisionKind { UpToDate, Pending, Install }

public sealed record UpdateDecision(UpdateDecisionKind Kind, string Reason);

public enum HealthVerdictKind { Healthy, Waiting, Failed }

public sealed record HealthVerdict(HealthVerdictKind Kind, string Reason);

public static class UpdateSupervisor
{
    public const int Protocol = 1;
    public const string StateFileName = "update-state.json";
    public const string SupervisorDirName = "supervisor";
    public const string PinFileName = "trusted-signing-key.txt";

    // ---- pure: manifest parse / canonical / verify ----

    public static UpdateManifest? ParseManifest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            string? Str(string n) => r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String
                ? (string.IsNullOrWhiteSpace(e.GetString()) ? null : e.GetString()!.Trim()) : null;
            long Num(string n) => r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.Number
                && e.TryGetInt64(out var v) ? v : -1;
            var desired = Str("desired_version");
            var sha = Str("sha256")?.ToLowerInvariant();
            var download = Str("download_path");
            var pub = Str("signing_public_key");
            var sig = Str("signature");
            var channel = Str("channel")?.ToLowerInvariant();
            if (desired is null || download is null || pub is null || sig is null) return null;
            if (channel is not ("stable" or "beta")) return null;
            if (sha is null || sha.Length != 64 || !sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;
            if (!download.StartsWith("/wp-json/", StringComparison.Ordinal)) return null;
            var size = Num("size");
            if (size <= 0) return null;
            var auto = r.TryGetProperty("auto_update", out var au)
                && au.ValueKind is JsonValueKind.True or JsonValueKind.False && au.GetBoolean();
            return new UpdateManifest(
                (int)Num("manifest_version"), channel, desired, sha, size, download,
                auto, (int)Num("supervisor_protocol"), Num("published_at"),
                Str("notes") ?? "", pub, sig);
        }
        catch { return null; }
    }

    /// <summary>Canonical signed string — must match the
    /// dashboard's update_manifest_canonical() exactly.</summary>
    public static string Canonical(UpdateManifest m) => string.Join("\n",
        m.ManifestVersion.ToString(), m.Channel, m.DesiredVersion,
        m.Sha256.ToLowerInvariant(), m.Size.ToString(), m.DownloadPath,
        m.AutoUpdate ? "1" : "0", m.SupervisorProtocol.ToString(),
        m.PublishedAt.ToString());

    /// <summary>Verify ECDSA P-256 signature (DER) and the
    /// TOFU pin. pinnedKey null = first sight: a valid
    /// signature pins the key (returned in PinToStore). A
    /// changed key after pinning is a hard failure.</summary>
    public static (bool Ok, string Reason, string? PinToStore) VerifyManifest(
        UpdateManifest m, string? pinnedKey)
    {
        if (m.ManifestVersion != 1)
            return (false, $"manifest_version {m.ManifestVersion} not understood (want 1)", null);
        if (m.SupervisorProtocol > Protocol)
            return (false, $"manifest needs supervisor protocol {m.SupervisorProtocol}, this supervisor is {Protocol} — supervisor refresh required", null);
        if (!string.IsNullOrWhiteSpace(pinnedKey)
            && !string.Equals(pinnedKey.Trim(), m.SigningPublicKey, StringComparison.Ordinal))
            return (false, "signing key changed since it was pinned — refusing manifest", null);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(m.SigningPublicKey), out _);
            var ok = ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(Canonical(m)),
                Convert.FromBase64String(m.Signature),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
            if (!ok) return (false, "manifest signature does not verify", null);
        }
        catch (Exception ex)
        {
            return (false, $"manifest signature check failed: {ex.Message}", null);
        }
        return (true, "signature verified",
            string.IsNullOrWhiteSpace(pinnedKey) ? m.SigningPublicKey : null);
    }

    // ---- pure: decision + health ----

    /// <summary>Desired-state decision. Any difference from
    /// current installs — newer is an update, older is a
    /// rollback; both are just desired state. Busy (printing
    /// / slicing / transfer) and auto-update off are pending
    /// with the exact reason, never a silent wait.</summary>
    public static UpdateDecision Decide(string desired, string current,
        bool autoUpdate, string? busyReason)
    {
        if (Updater.IsSameVersion(desired, current))
            return new(UpdateDecisionKind.UpToDate, $"already on desired {desired}");
        if (!autoUpdate)
            return new(UpdateDecisionKind.Pending,
                $"desired {desired} differs from current {current} but auto-update is off");
        if (!string.IsNullOrWhiteSpace(busyReason))
            return new(UpdateDecisionKind.Pending,
                $"desired {desired} verified; install waits: {busyReason}");
        return new(UpdateDecisionKind.Install,
            $"desired {desired} differs from current {current}");
    }

    public static string InactiveSlot(string activeSlot)
        => activeSlot == "app-b" ? "app-a" : "app-b";

    /// <summary>Health gate for a freshly switched slot:
    /// healthy = health file names the desired version, a
    /// tick completed after the switch, and a heartbeat
    /// landed after the switch. Past the deadline anything
    /// else is Failed with the missing piece named.</summary>
    public static HealthVerdict JudgeHealth(string? healthJson, string desired,
        DateTime switchedUtc, DateTime nowUtc, TimeSpan deadline)
    {
        var expired = nowUtc - switchedUtc > deadline;
        HealthVerdict Wait(string why) => expired
            ? new(HealthVerdictKind.Failed, $"health gate timed out: {why}")
            : new(HealthVerdictKind.Waiting, why);
        if (string.IsNullOrWhiteSpace(healthJson)) return Wait("no bridge-health.json from new slot yet");
        try
        {
            using var doc = JsonDocument.Parse(healthJson);
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() : null;
            DateTime? Ts(string n) => DateTime.TryParse(Str(n),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal
                    | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            var version = Str("version");
            if (!Updater.IsSameVersion(version, desired))
                return Wait($"health version is {version ?? "unknown"}, want {desired}");
            if (Str("status") == "stopped")
                return new(HealthVerdictKind.Failed, "new bridge reported stopped during health gate");
            var tick = Ts("last_tick_utc");
            if (tick is null || tick < switchedUtc) return Wait("no completed tick since switch yet");
            var heartbeat = Ts("last_heartbeat_utc");
            if (heartbeat is null || heartbeat < switchedUtc) return Wait("no heartbeat since switch yet");
            return new(HealthVerdictKind.Healthy,
                $"{desired} ticking and heartbeating since switch");
        }
        catch (Exception ex) { return Wait($"health file unreadable: {ex.Message}"); }
    }

    /// <summary>Busy reason from the running bridge's health
    /// file, or null when idle. Printing/paused printers and
    /// a running slice section hold the switch; the download
    /// + slot build happen regardless (only the switch
    /// waits), and the wait is reported pending.</summary>
    public static string? BusyReason(string? healthJson)
    {
        if (string.IsNullOrWhiteSpace(healthJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(healthJson);
            var r = doc.RootElement;
            if (r.TryGetProperty("printers", out var printers) && printers.ValueKind == JsonValueKind.Array)
                foreach (var p in printers.EnumerateArray())
                {
                    var state = p.TryGetProperty("state", out var s) ? s.GetString() : null;
                    if (state is "printing" or "paused" or "preparing")
                    {
                        var name = p.TryGetProperty("name", out var n) ? n.GetString() : "printer";
                        return $"{name} is {state}";
                    }
                }
            if (r.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array)
                foreach (var sec in sections.EnumerateArray())
                {
                    var name = sec.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var running = sec.TryGetProperty("running", out var run)
                        && run.ValueKind == JsonValueKind.True;
                    if (running && name is "poll:slice" or "dispatch")
                        return $"bridge section {name} is running";
                }
            return null;
        }
        catch { return null; }
    }

    /// <summary>Bridge-down judge (2026.1212.0927-bridge-never-down):
    /// down = no bridge process, or health heartbeat older
    /// than 3 minutes, or status stopped. Pure.</summary>
    public static string? BridgeDownReason(string? healthJson, bool processRunning, DateTime nowUtc)
    {
        if (!processRunning) return "no C3DBridge process running";
        if (string.IsNullOrWhiteSpace(healthJson)) return "no bridge-health.json";
        try
        {
            using var doc = JsonDocument.Parse(healthJson);
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (Str("status") == "stopped") return "bridge reported stopped";
            var hb = Str("last_heartbeat_utc");
            if (!DateTime.TryParse(hb, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                return "no heartbeat timestamp in health file";
            var age = nowUtc - t;
            return age > TimeSpan.FromMinutes(3)
                ? $"heartbeat {(int)age.TotalSeconds}s old (>3min)" : null;
        }
        catch (Exception ex) { return $"health file unreadable: {ex.Message}"; }
    }

    private static bool BridgeProcessRunning() =>
        Process.GetProcessesByName("C3DBridge").Any(p => p.Id != Environment.ProcessId);

    /// <summary>Watchdog: a supervisor pass NEVER leaves the
    /// bridge down. Runs before the manifest pull, on 304,
    /// and on manifest failure. Restart = scheduled task Run
    /// on the active slot (junction already points there);
    /// if the process is wedged (running but heartbeat dead
    /// >3min) End+kill first, then Run.</summary>
    private static async Task EnsureBridgeAliveAsync(string installRoot, SlotState state, string context)
    {
        try
        {
            var activeDir = SlotDir(installRoot, state.ActiveSlot);
            var healthPath = Path.Combine(activeDir, "bridge-health.json");
            var reason = BridgeDownReason(
                File.Exists(healthPath) ? File.ReadAllText(healthPath) : null,
                BridgeProcessRunning(), DateTime.UtcNow);
            if (reason is null) return;
            Log(installRoot, $"watchdog ({context}): bridge down — {reason}; restarting active slot {state.ActiveSlot} ({state.ActiveVersion})");
            if (BridgeProcessRunning())
            {
                try { await StopBridgeAsync(); } catch (Exception ex) { Log(installRoot, $"watchdog stop: {ex.Message}"); }
            }
            await StartBridgeAsync();
            Log(installRoot, "watchdog: bridge restart issued");
        }
        catch (Exception ex) { Log(installRoot, $"watchdog restart failed ({context}): {ex.Message}"); }
    }

    // ---- state file ----

    internal sealed class SlotState
    {
        public string ActiveSlot { get; set; } = "app";
        public string ActiveVersion { get; set; } = "";
        public string PreviousSlot { get; set; } = "";
        public string PreviousVersion { get; set; } = "";
        public string ManifestEtag { get; set; } = "";
        public string LastResult { get; set; } = "";
        public string LastReason { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
    }

    internal static SlotState? ReadState(string installRoot)
    {
        try
        {
            var path = Path.Combine(installRoot, StateFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<SlotState>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        }
        catch { return null; }
    }

    internal static void WriteState(string installRoot, SlotState state)
    {
        state.UpdatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var path = Path.Combine(installRoot, StateFileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state,
            new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            }));
        File.Move(tmp, path, overwrite: true);
    }

    internal static string SlotDir(string installRoot, string slot)
        => slot == "app"
            ? Path.Combine(installRoot, "app")
            : Path.Combine(installRoot, "slots", slot);

    // ---- the run ----

    private static void Log(string installRoot, string message)
    {
        try
        {
            var dir = Path.Combine(installRoot, SupervisorDirName);
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "supervisor.log"),
                $"{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'} {message}{Environment.NewLine}");
        }
        catch { }
        Console.WriteLine($"[update-supervisor] {message}");
    }

    /// <summary>One supervisor pass. Exit 0 = up to date /
    /// pending / installed healthy; 1 = failed (reported);
    /// 2 = not migrated / cannot run. Never throws.</summary>
    public static async Task<int> RunAsync(string installRoot)
    {
        installRoot = Path.GetFullPath(installRoot);
        var state = ReadState(installRoot);
        if (state is null)
        {
            Log(installRoot, "no update-state.json — A/B migration has not run yet; nothing to do");
            return 2;
        }
        // Single-flight lock, stale after 15 minutes (a hung
        // pass must not wedge every later pass).
        var lockPath = Path.Combine(installRoot, SupervisorDirName, "supervisor.lock");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
            if (File.Exists(lockPath)
                && DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath) < TimeSpan.FromMinutes(15))
            {
                // A hung pass must not block bridge recovery:
                // if the lock is >4min old and the bridge is
                // down, restart it anyway (2026.1212.0927).
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath) > TimeSpan.FromMinutes(4))
                    await EnsureBridgeAliveAsync(installRoot, state, "stale supervisor lock");
                Log(installRoot, "another supervisor pass is running; skipping");
                return 0;
            }
            File.WriteAllText(lockPath, Environment.ProcessId.ToString());
        }
        catch { }
        try
        {
            return await RunPassAsync(installRoot, state);
        }
        catch (Exception ex)
        {
            Log(installRoot, $"pass failed: {ex.Message}");
            state.LastResult = "failed";
            state.LastReason = ex.Message;
            try { WriteState(installRoot, state); } catch { }
            return 1;
        }
        finally
        {
            try { File.Delete(lockPath); } catch { }
        }
    }

    private sealed record LocalConfig(string DashboardBaseUrl, string Channel,
        string MachineId, bool AutoUpdate, string? ApiKey);

    private static LocalConfig? ReadLocalConfig(string activeDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(activeDir, "bridge-config.json")));
            var r = doc.RootElement;
            string Str(string n, string fallback = "") =>
                r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString() ?? fallback : fallback;
            var channel = Str("update_channel", "stable").Trim().ToLowerInvariant();
            if (channel is not ("stable" or "beta")) channel = "stable";
            var auto = !r.TryGetProperty("auto_update", out var au)
                || au.ValueKind != JsonValueKind.False;
            string? key = null;
            var keyPath = Path.Combine(activeDir, "bridge-key.txt");
            if (File.Exists(keyPath))
                key = SecureStore.Unprotect(File.ReadAllText(keyPath).Trim());
            var url = Str("dashboard_base_url").Trim().TrimEnd('/');
            if (url.Length == 0) return null;
            return new LocalConfig(url, channel, Str("machine_id"), auto,
                string.IsNullOrWhiteSpace(key) ? null : key);
        }
        catch { return null; }
    }

    private static HttpClient Client(LocalConfig cfg, int timeoutSeconds)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        if (cfg.ApiKey is not null)
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("C3D-Update-Supervisor/1");
        return http;
    }

    /// <summary>Write-only status. Best effort, 10s cap: a
    /// failed report is logged locally and never blocks or
    /// reverses an update.</summary>
    private static async Task ReportAsync(string installRoot, LocalConfig cfg,
        SlotState state, string status, string desired, string reason)
    {
        state.LastResult = status;
        state.LastReason = reason;
        try { WriteState(installRoot, state); } catch { }
        Log(installRoot, $"{status}: {reason}");
        try
        {
            using var http = Client(cfg, 10);
            var body = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["machine_id"] = cfg.MachineId,
                ["version"] = state.ActiveVersion,
                ["current_version"] = state.ActiveVersion,
                ["desired_version"] = desired,
                ["slot"] = state.ActiveSlot,
                ["status"] = status,
                ["detail"] = reason,
                ["channel"] = cfg.Channel,
            });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(
                $"{cfg.DashboardBaseUrl}/wp-json/c3d-shipping/v1/bridge/update/status", content);
            if (!resp.IsSuccessStatusCode)
                Log(installRoot, $"status report HTTP {(int)resp.StatusCode} (update unaffected)");
        }
        catch (Exception ex)
        {
            Log(installRoot, $"status report failed (update unaffected): {ex.Message}");
        }
    }

    private static async Task<int> RunPassAsync(string installRoot, SlotState state)
    {
        var activeDir = SlotDir(installRoot, state.ActiveSlot);
        var cfg = ReadLocalConfig(activeDir);
        if (cfg is null)
        {
            Log(installRoot, "cannot read bridge-config.json / dashboard URL from active slot");
            return 2;
        }
        if (cfg.ApiKey is null)
        {
            await ReportAsync(installRoot, cfg, state, "failed", "",
                "no bridge API key stored; manifest cannot be read");
            return 1;
        }
        if (string.IsNullOrWhiteSpace(state.ActiveVersion))
            state.ActiveVersion = ReadExeVersion(Path.Combine(activeDir, "C3DBridge.exe")) ?? "";

        await EnsureBridgeAliveAsync(installRoot, state, "pass start");
        // 1. Pull the manifest (read-only, ETag cheap poll).
        UpdateManifest? manifest;
        string? newEtag;
        try
        {
            using var http = Client(cfg, 15);
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{cfg.DashboardBaseUrl}/wp-json/c3d-shipping/v1/bridge/update/manifest?channel={cfg.Channel}");
            if (!string.IsNullOrWhiteSpace(state.ManifestEtag))
                req.Headers.TryAddWithoutValidation("If-None-Match", state.ManifestEtag);
            using var resp = await http.SendAsync(req);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                Log(installRoot, "manifest unchanged (304)");
                await EnsureBridgeAliveAsync(installRoot, state, "manifest 304");
                return 0;
            }
            if (!resp.IsSuccessStatusCode)
            {
                await EnsureBridgeAliveAsync(installRoot, state, "manifest HTTP failure");
                await ReportAsync(installRoot, cfg, state, "failed", "",
                    $"manifest read HTTP {(int)resp.StatusCode}");
                return 1;
            }
            newEtag = resp.Headers.ETag?.ToString();
            manifest = ParseManifest(await resp.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Dashboard down/slow: keep running the current
            // slot, report failed with reason, retry next pass.
            await EnsureBridgeAliveAsync(installRoot, state, "manifest read failure");
            await ReportAsync(installRoot, cfg, state, "failed", "",
                $"manifest read failed: {ex.Message}");
            return 1;
        }
        if (manifest is null)
        {
            await ReportAsync(installRoot, cfg, state, "failed", "",
                "manifest did not parse");
            return 1;
        }

        // 2. Verify signature + pin before trusting anything.
        var pinPath = Path.Combine(installRoot, SupervisorDirName, PinFileName);
        var pinned = File.Exists(pinPath) ? File.ReadAllText(pinPath).Trim() : null;
        var (verified, verifyReason, pinToStore) = VerifyManifest(manifest, pinned);
        if (!verified)
        {
            await ReportAsync(installRoot, cfg, state, "failed",
                manifest.DesiredVersion, verifyReason);
            return 1;
        }
        if (pinToStore is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pinPath)!);
            File.WriteAllText(pinPath, pinToStore + Environment.NewLine);
            Log(installRoot, "signing key pinned on first sight (TOFU)");
        }
        if (!string.IsNullOrWhiteSpace(newEtag)) state.ManifestEtag = newEtag;

        // 3. Desired-state decision.
        var healthPath = Path.Combine(activeDir, "bridge-health.json");
        var busy = BusyReason(File.Exists(healthPath) ? File.ReadAllText(healthPath) : null);
        var decision = Decide(manifest.DesiredVersion, state.ActiveVersion,
            manifest.AutoUpdate && cfg.AutoUpdate, busy);
        if (decision.Kind == UpdateDecisionKind.UpToDate)
        {
            await ReportAsync(installRoot, cfg, state, "up_to_date",
                manifest.DesiredVersion, decision.Reason);
            return 0;
        }
        if (decision.Kind == UpdateDecisionKind.Pending)
        {
            await ReportAsync(installRoot, cfg, state, "pending",
                manifest.DesiredVersion, decision.Reason);
            return 0;
        }

        // 4. Download to staging, verify size + SHA-256.
        var inactiveSlot = InactiveSlot(state.ActiveSlot == "app" ? "app-a" : state.ActiveSlot);
        var inactiveDir = SlotDir(installRoot, inactiveSlot);
        var staging = Path.Combine(installRoot, SupervisorDirName, "staging");
        Directory.CreateDirectory(staging);
        var zipPath = Path.Combine(staging, $"bridge-{manifest.DesiredVersion}.zip");
        await ReportAsync(installRoot, cfg, state, "downloading",
            manifest.DesiredVersion, decision.Reason);
        try
        {
            using var http = Client(cfg, 180);
            using var resp = await http.GetAsync(
                cfg.DashboardBaseUrl + manifest.DownloadPath,
                HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"download HTTP {(int)resp.StatusCode}");
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zipPath);
            await src.CopyToAsync(dst);
        }
        catch (Exception ex)
        {
            await ReportAsync(installRoot, cfg, state, "failed",
                manifest.DesiredVersion, $"download failed: {ex.Message}");
            return 1;
        }
        var zipInfo = new FileInfo(zipPath);
        string actualSha;
        await using (var fs = File.OpenRead(zipPath))
            actualSha = Convert.ToHexString(await SHA256.HashDataAsync(fs)).ToLowerInvariant();
        if (zipInfo.Length != manifest.Size || actualSha != manifest.Sha256)
        {
            await ReportAsync(installRoot, cfg, state, "failed", manifest.DesiredVersion,
                $"package verify failed: size {zipInfo.Length} (want {manifest.Size}), sha256 {(actualSha == manifest.Sha256 ? "ok" : "MISMATCH")}");
            return 1;
        }

        // 5. Build the inactive slot from the verified zip.
        // The running bridge is untouched until the switch.
        await ReportAsync(installRoot, cfg, state, "installing",
            manifest.DesiredVersion, $"building slot {inactiveSlot}");
        var extractDir = Path.Combine(staging, "extract");
        try
        {
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            var sourceDir = Directory.GetDirectories(extractDir).FirstOrDefault() ?? extractDir;
            var installer = Path.Combine(sourceDir, "Install-C3DBridge.ps1");
            if (!File.Exists(installer))
                throw new InvalidOperationException("package has no Install-C3DBridge.ps1");
            var (exit, output) = await RunBoundedAsync("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{installer}' -InstallDir '{installRoot}' -SourceDir '{sourceDir}' -SlotDir '{inactiveDir}' -FromUpdate\"",
                TimeSpan.FromMinutes(8));
            if (exit != 0)
                throw new InvalidOperationException(
                    $"slot build exit {exit}: {Tail(output)}");
        }
        catch (Exception ex)
        {
            await ReportAsync(installRoot, cfg, state, "failed",
                manifest.DesiredVersion, $"slot build failed: {ex.Message}");
            return 1;
        }
        LinkSharedState(installRoot, inactiveDir);
        var builtVersion = ReadExeVersion(Path.Combine(inactiveDir, "C3DBridge.exe"));
        if (!Updater.IsSameVersion(builtVersion, manifest.DesiredVersion))
        {
            await ReportAsync(installRoot, cfg, state, "failed", manifest.DesiredVersion,
                $"built slot reports {builtVersion ?? "unknown"}, want {manifest.DesiredVersion}; not switching");
            return 1;
        }

        // 6. Re-check busy right before the switch.
        busy = BusyReason(File.Exists(healthPath) ? File.ReadAllText(healthPath) : null);
        if (busy is not null)
        {
            await ReportAsync(installRoot, cfg, state, "pending", manifest.DesiredVersion,
                $"slot {inactiveSlot} built and verified; switch waits: {busy}");
            return 0;
        }

        // 7. Switch: stop bridge, point app junction at the
        // new slot, start, health-gate, roll back on failure.
        var previousSlot = state.ActiveSlot;
        var previousVersion = state.ActiveVersion;
        await ReportAsync(installRoot, cfg, state, "restarting", manifest.DesiredVersion,
            $"switching {previousSlot} ({previousVersion}) -> {inactiveSlot}");
        var switchedUtc = DateTime.UtcNow;
        try
        {
            await StopBridgeAsync();
            PointAppJunction(installRoot, inactiveSlot, previousSlot);
            state.PreviousSlot = previousSlot == "app" ? "app-a" : previousSlot;
            state.PreviousVersion = previousVersion;
            state.ActiveSlot = inactiveSlot;
            // Store the program's full slug version, not the
            // manifest label: desired may be YYYY.MMDD.HHMM-main
            // while the exe reports YYYY.MMDD.HHMM-<slug>
            // (same release, canonical core compare).
            state.ActiveVersion = builtVersion ?? manifest.DesiredVersion;
            WriteState(installRoot, state);
            await StartBridgeAsync();
        }
        catch (Exception ex)
        {
            // Never leave the bridge down or half-switched:
            // point the junction back at the previous slot,
            // restore state, then restart (2026.1212.0927).
            var restartNote = "";
            try
            {
                try { await StopBridgeAsync(); } catch { }
                var restoreSlot = previousSlot == "app" ? "app-a" : previousSlot;
                if (Directory.Exists(SlotDir(installRoot, restoreSlot)))
                    PointAppJunction(installRoot, restoreSlot, inactiveSlot);
                state.ActiveSlot = restoreSlot;
                state.ActiveVersion = previousVersion;
                state.ManifestEtag = "";
                WriteState(installRoot, state);
                await StartBridgeAsync();
                restartNote = "; junction restored and bridge restarted on the previous slot";
            }
            catch (Exception rex)
            {
                restartNote = $"; restore/restart also failed: {rex.Message}";
                await EnsureBridgeAliveAsync(installRoot, state, "switch failure");
            }
            await ReportAsync(installRoot, cfg, state, "failed", manifest.DesiredVersion,
                $"switch failed: {ex.Message}{restartNote}");
            return 1;
        }

        var deadline = TimeSpan.FromMinutes(2);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            var newHealth = Path.Combine(inactiveDir, "bridge-health.json");
            var verdict = JudgeHealth(
                File.Exists(newHealth) ? File.ReadAllText(newHealth) : null,
                manifest.DesiredVersion, switchedUtc, DateTime.UtcNow, deadline);
            if (verdict.Kind == HealthVerdictKind.Healthy)
            {
                await ReportAsync(installRoot, cfg, state, "succeeded",
                    manifest.DesiredVersion, verdict.Reason);
                return 0;
            }
            if (verdict.Kind == HealthVerdictKind.Failed)
            {
                Log(installRoot, $"health gate failed, rolling back: {verdict.Reason}");
                try
                {
                    await StopBridgeAsync();
                    PointAppJunction(installRoot, state.PreviousSlot, inactiveSlot);
                    state.ActiveSlot = state.PreviousSlot;
                    state.ActiveVersion = previousVersion;
                    state.PreviousSlot = inactiveSlot;
                    state.PreviousVersion = builtVersion ?? manifest.DesiredVersion;
                    // Force a fresh manifest read next pass so
                    // a republished fix is picked up at once.
                    state.ManifestEtag = "";
                    WriteState(installRoot, state);
                    await StartBridgeAsync();
                }
                catch (Exception ex)
                {
                    await EnsureBridgeAliveAsync(installRoot, state, "rollback failure");
                    await ReportAsync(installRoot, cfg, state, "failed",
                        manifest.DesiredVersion,
                        $"health gate failed ({verdict.Reason}) and rollback failed: {ex.Message}; watchdog restart attempted");
                    return 1;
                }
                await ReportAsync(installRoot, cfg, state, "rolled_back",
                    manifest.DesiredVersion,
                    $"health gate failed: {verdict.Reason}; back on {previousVersion}");
                return 1;
            }
        }
    }

    /// <summary>Symlink shared state into a slot so config,
    /// key, log and failed-slices survive every switch.</summary>
    internal static void LinkSharedState(string installRoot, string slotDir)
    {
        var stateDir = Path.Combine(installRoot, "state");
        Directory.CreateDirectory(stateDir);
        foreach (var file in new[] { "bridge-config.json", "bridge-key.txt", "bridge.log" })
        {
            var target = Path.Combine(stateDir, file);
            var link = Path.Combine(slotDir, file);
            if (!File.Exists(target) && File.Exists(link)
                && new FileInfo(link).LinkTarget is null)
                File.Move(link, target);
            if (File.Exists(link) && new FileInfo(link).LinkTarget is null
                && File.Exists(target))
                File.Delete(link);
            if (!File.Exists(link) && File.Exists(target))
            {
                try { File.CreateSymbolicLink(link, target); }
                catch { File.Copy(target, link, overwrite: true); }
            }
        }
        var failedTarget = Path.Combine(stateDir, "failed-slices");
        var failedLink = Path.Combine(slotDir, "failed-slices");
        Directory.CreateDirectory(failedTarget);
        if (!Directory.Exists(failedLink))
        {
            try { Directory.CreateSymbolicLink(failedLink, failedTarget); }
            catch { Directory.CreateDirectory(failedLink); }
        }
    }

    /// <summary>Point installRoot\app at a slot. First switch:
    /// the real app directory becomes slots\app-a, then app
    /// is created as a junction. Later switches replace the
    /// junction only — the old slot is never deleted.</summary>
    internal static void PointAppJunction(string installRoot, string slot, string fromSlot)
    {
        var appPath = Path.Combine(installRoot, "app");
        var slotPath = SlotDir(installRoot, slot);
        var info = new DirectoryInfo(appPath);
        if (info.Exists && info.LinkTarget is null)
        {
            // Real directory (pre-first-switch slot A).
            // Rename, never delete: an in-use folder can be
            // renamed where recursive delete fails with
            // "app is in use" (Dec 12 2026). A stale app-a
            // is renamed aside, not deleted under a
            // possibly running process.
            var appA = SlotDir(installRoot, "app-a");
            Directory.CreateDirectory(Path.GetDirectoryName(appA)!);
            if (Directory.Exists(appA))
                Directory.Move(appA, appA + ".aside-"
                    + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Move(appPath, appA); break; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 4)
                {
                    System.Threading.Thread.Sleep(1000);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Still in use after bounded retries:
                    // rename aside (a locked folder can often
                    // be renamed where move-to-slot fails),
                    // then junction app at the new slot. The
                    // aside copy is reported, never deleted
                    // under a possibly running process.
                    var aside = appPath + ".aside-"
                        + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    Directory.Move(appPath, aside);
                    break;
                }
            }
        }
        else if (info.Exists)
        {
            // Junction: removing it does not touch the target.
            Directory.Delete(appPath, recursive: false);
        }
        Directory.CreateSymbolicLink(appPath, slotPath);
    }

    private static string? ReadExeVersion(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return null;
            var psi = new ProcessStartInfo(exe, "--version")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(30000)) { try { proc.Kill(true); } catch { } return null; }
            var match = System.Text.RegularExpressions.Regex.Match(output,
                @"(\d+\.\d+\.\d+(?:-[A-Za-z0-9._-]*)?)");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch { return null; }
    }

    private static async Task<(int Exit, string Output)> RunBoundedAsync(
        string file, string args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"{file} could not be started");
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try { await proc.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{file} timed out after {timeout.TotalSeconds:0}s and was killed");
        }
        return (proc.ExitCode, (await stdout) + (await stderr));
    }

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" | ", lines.TakeLast(3)).Trim();
    }

    private static async Task StopBridgeAsync()
    {
        await RunBoundedAsync("schtasks.exe", "/End /TN \"C3D Print Bridge\"",
            TimeSpan.FromSeconds(30));
        // Kill survivors rather than throwing: a rollback
        // that never switches because the failed bridge
        // would not exit is worse than a hard stop (the
        // update lock holds the watchdog off throughout).
        for (var round = 0; round < 3; round++)
        {
            var running = Process.GetProcessesByName("C3DBridge")
                .Where(p => p.Id != Environment.ProcessId).ToArray();
            if (running.Length == 0) return;
            // Kill survivors promptly (Dec 12 file-in-use:
            // waiting 10s before killing left the exe locked
            // and the first switch failed; retry succeeded).
            if (round > 0 || true)
                foreach (var proc in running)
                    try { proc.Kill(entireProcessTree: true); } catch { }
            for (var i = 0; i < 10; i++)
            {
                if (Process.GetProcessesByName("C3DBridge")
                    .All(p => p.Id == Environment.ProcessId)) return;
                await Task.Delay(1000);
            }
        }
        throw new InvalidOperationException("bridge process still running after task End + kill");
    }

    private static async Task StartBridgeAsync()
    {
        var (exit, output) = await RunBoundedAsync("schtasks.exe",
            "/Run /TN \"C3D Print Bridge\"", TimeSpan.FromSeconds(30));
        if (exit != 0)
            throw new InvalidOperationException($"bridge task Run exit {exit}: {Tail(output)}");
    }
}
