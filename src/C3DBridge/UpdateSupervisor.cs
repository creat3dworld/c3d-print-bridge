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
            // (A) Dashboard publishes download_path in the
            // permalink-independent /?rest_route= form
            // (class-c3d-bridge.php); accept that exact route
            // as well as the /wp-json/ form. Anything else
            // (absolute URL, other route) still refuses.
            var downloadOk = download.StartsWith(
                    "/wp-json/c3d-shipping/v1/bridge/update/manifest/download", StringComparison.Ordinal)
                || download.StartsWith(
                    "/?rest_route=/c3d-shipping/v1/bridge/update/manifest/download", StringComparison.Ordinal);
            if (!downloadOk) return null;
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
    /// <summary>2026.1212.1030-update-preempts-busy: drain
    /// bound matching Worker.UpdateDrainBound. Past it the
    /// switch proceeds even if slicing/sending/queue busy.</summary>
    internal static readonly TimeSpan DrainBound = TimeSpan.FromMinutes(5);

    public static string? BusyReason(string? healthJson) => BusyReason(healthJson, DateTime.UtcNow);

    public static string? BusyReason(string? healthJson, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(healthJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(healthJson);
            var r = doc.RootElement;
            // Drain expired: install preempts busy work.
            if (r.TryGetProperty("pending_update_since_utc", out var ps)
                && ps.ValueKind == JsonValueKind.String
                && DateTime.TryParse(ps.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var since)
                && nowUtc - since >= DrainBound)
                return null;
            if (r.TryGetProperty("printers", out var printers) && printers.ValueKind == JsonValueKind.Array)
                foreach (var p in printers.EnumerateArray())
                {
                    var state = p.TryGetProperty("state", out var s) ? s.GetString() : null;
                    // Printing/paused never block: printer is
                    // autonomous once file uploaded. Only
                    // preparing (send/start in flight) waits,
                    // and only inside the drain bound above.
                    if (state is "preparing")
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
                    if (running && name is "poll:slice" or "dispatch:farm" or "dispatch:ready")
                        return $"bridge section {name} is running";
                }
            return null;
        }
        catch { return null; }
    }

    /// <summary>Bridge-down judge (2026.1212.0927-bridge-never-down):
    /// down = no bridge process, or health heartbeat older
    /// than 10 minutes, or status stopped. Pure.</summary>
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
            return age > TimeSpan.FromMinutes(10)
                ? $"heartbeat {(int)age.TotalSeconds}s old (>10min; tick sections can sum past 6min)" : null;
        }
        catch (Exception ex) { return $"health file unreadable: {ex.Message}"; }
    }

    // ---- pure: state reconciliation (2026.1212.0938-supervisor-reconcile) ----
    //
    // Live Dec 12 2026 loop: update-state.json said
    // active_version=2026.1212.0758-ab-update-supervisor while
    // app actually ran 2026.1212.0900-orders-priority-shipped-
    // replenish (bridge self-updated IN PLACE via the legacy
    // updater; supervisor state was never reconciled). The
    // supervisor trusted the stale state, so every 5 minutes
    // it downloaded the desired build, built app-b, failed the
    // switch file-in-use, killed the bridge and left it down.
    // Rule from here: update-state.json is a cache, never the
    // truth. The truth is the actually-running app (fresh
    // health file first, then the app exe's own --version,
    // then the running process path). Reconcile BEFORE any
    // decision; running == desired means update the state,
    // no switch, ensure alive.

    public sealed record ReconciledState(string ActiveSlot, string ActiveVersion,
        bool Changed, string Reason);

    /// <summary>Pure reconciliation: actual (health/exe/process)
    /// wins over stored state. A fresh health version outranks
    /// the exe version (it is the running process reporting
    /// itself); a stale health file does not. Empty actual =
    /// keep stored (nothing better to trust).</summary>
    public static ReconciledState Reconcile(string storedSlot, string storedVersion,
        string? actualSlot, string? exeVersion, string? healthVersion, bool healthFresh)
    {
        var actualVersion = healthFresh && !string.IsNullOrWhiteSpace(healthVersion)
            ? healthVersion.Trim()
            : (!string.IsNullOrWhiteSpace(exeVersion) ? exeVersion.Trim() : null);
        var slot = !string.IsNullOrWhiteSpace(actualSlot) ? actualSlot.Trim() : storedSlot;
        if (actualVersion is null)
            return new(storedSlot, storedVersion, slot != storedSlot,
                slot != storedSlot
                    ? $"active slot corrected {storedSlot} -> {slot} from running process path; version unverified, kept {storedVersion}"
                    : "no actual version evidence; stored state kept");
        var changed = slot != storedSlot || !Updater.IsSameVersion(actualVersion, storedVersion);
        return new(slot, actualVersion, changed, changed
            ? $"state reconciled from actual running app: {storedSlot} ({storedVersion}) -> {slot} ({actualVersion})"
            : $"state already matches actual running app {slot} ({actualVersion})");
    }

    /// <summary>Slot name from an exe path under the install
    /// root: slots\app-a|app-b, app, supervisor, else null.</summary>
    public static string? SlotFromExePath(string installRoot, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var root = Path.GetFullPath(installRoot).TrimEnd('\\', '/');
        var full = Path.GetFullPath(exePath);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
        var rel = full[root.Length..].TrimStart('\\', '/');
        var parts = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Equals("slots", StringComparison.OrdinalIgnoreCase)
            && parts[1] is "app-a" or "app-b")
            return parts[1].ToLowerInvariant();
        if (parts.Length >= 1 && parts[0].Equals("app", StringComparison.OrdinalIgnoreCase))
            return "app";
        if (parts.Length >= 1 && parts[0].Equals("supervisor", StringComparison.OrdinalIgnoreCase))
            return "supervisor";
        return null;
    }

    /// <summary>Pure stale-update-script judge: a powershell /
    /// pwsh process whose command line runs the legacy
    /// C3DBridge-update.ps1 and which has been alive longer
    /// than the threshold (30 min; a real update script is
    /// bounded well under that) is stale and safe to kill.
    /// 9 such processes from Dec 11 were still present Dec 12.</summary>
    public static bool IsStaleUpdateScript(string? processName, string? commandLine,
        DateTime startUtc, DateTime nowUtc, TimeSpan? threshold = null)
    {
        var name = (processName ?? "").Trim().ToLowerInvariant();
        if (name.EndsWith(".exe")) name = name[..^4];
        if (name is not ("powershell" or "pwsh")) return false;
        if (string.IsNullOrWhiteSpace(commandLine)
            || !commandLine.Contains("C3DBridge-update.ps1", StringComparison.OrdinalIgnoreCase))
            return false;
        return nowUtc - startUtc > (threshold ?? TimeSpan.FromMinutes(30));
    }

    /// <summary>Pure supervisor-refresh judge: the pinned
    /// supervisor copy must be refreshed whenever its version
    /// marker differs from the active app version. Before
    /// this, the installer copied it only when absent, so the
    /// pinned supervisor never received new code — including
    /// the 2026.1212.0927 restart-on-switch-failure fix, which
    /// is why the live loop still left the bridge down.</summary>
    public static bool SupervisorRefreshNeeded(string? pinnedVersion, string? activeVersion)
        => !string.IsNullOrWhiteSpace(activeVersion)
           && !Updater.IsSameVersion(pinnedVersion, activeVersion);

    /// <summary>Pure failure plan: EVERY supervisor failure
    /// stage ends with the bridge running on the previous /
    /// active slot. There is no stage whose correct outcome
    /// is "bridge down".</summary>
    public static string FailurePlan(string stage) => stage switch
    {
        "switch" or "health-gate" or "rollback" =>
            "restore junction to previous slot, restore state, restart bridge, verify alive",
        _ => "bridge untouched on active slot; ensure alive before reporting",
    };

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
            // Health lives where the running bridge writes
            // it: app\ first (task path), then the slot dir.
            var healthPath = Path.Combine(installRoot, "app", "bridge-health.json");
            if (!File.Exists(healthPath))
                healthPath = Path.Combine(SlotDir(installRoot, state.ActiveSlot), "bridge-health.json");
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

    // ---- actual evidence + reconciliation (2026.1212.0938) ----

    private static (string? Version, bool Fresh) HealthEvidence(string dir)
    {
        try
        {
            var path = Path.Combine(dir, "bridge-health.json");
            if (!File.Exists(path)) return (null, false);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var e)
                && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var fresh = DateTime.TryParse(Str("last_heartbeat_utc"),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal
                    | System.Globalization.DateTimeStyles.AssumeUniversal, out var hb)
                && DateTime.UtcNow - hb < TimeSpan.FromMinutes(3);
            return (Str("version"), fresh);
        }
        catch { return (null, false); }
    }

    /// <summary>Reconcile stored state from the actual running
    /// app BEFORE any decision. Evidence order: fresh health
    /// in app\ (the scheduled-task path), then active slot,
    /// then app exe --version, then running process path for
    /// the slot. Changed state is written back and the ETag
    /// cleared so the next manifest read is fresh. Returns
    /// the reconcile verdict for logging/reporting.</summary>
    internal static ReconciledState ReconcileStateInPlace(string installRoot, SlotState state)
    {
        var appDir = Path.Combine(installRoot, "app");
        var (healthVersion, healthFresh) = HealthEvidence(appDir);
        if (healthVersion is null || !healthFresh)
        {
            var (slotHealth, slotFresh) = HealthEvidence(SlotDir(installRoot, state.ActiveSlot));
            if (slotFresh) { healthVersion = slotHealth; healthFresh = true; }
            else healthVersion ??= slotHealth;
        }
        var exeVersion = ReadExeVersion(Path.Combine(appDir, "C3DBridge.exe"));
        string? actualSlot = null;
        // Junction target is the strongest slot evidence.
        try
        {
            var link = new DirectoryInfo(appDir).LinkTarget;
            if (link is not null)
                actualSlot = SlotFromExePath(installRoot,
                    Path.Combine(Path.GetFullPath(link), "C3DBridge.exe"));
        }
        catch { }
        if (actualSlot is null)
        {
            foreach (var proc in Process.GetProcessesByName("C3DBridge"))
            {
                if (proc.Id == Environment.ProcessId) continue;
                try
                {
                    var slot = SlotFromExePath(installRoot, proc.MainModule?.FileName);
                    if (slot is not null && slot != "supervisor") { actualSlot = slot; break; }
                }
                catch { }
            }
        }
        // A real app directory (no junction) IS slot "app",
        // whatever stale state claims.
        if (actualSlot is null && Directory.Exists(appDir)
            && new DirectoryInfo(appDir).LinkTarget is null)
            actualSlot = "app";
        var verdict = Reconcile(state.ActiveSlot, state.ActiveVersion,
            actualSlot, exeVersion, healthVersion, healthFresh);
        if (verdict.Changed)
        {
            state.ActiveSlot = verdict.ActiveSlot;
            state.ActiveVersion = verdict.ActiveVersion;
            state.ManifestEtag = "";
            state.LastResult = "reconciled";
            state.LastReason = verdict.Reason;
            try { WriteState(installRoot, state); } catch { }
            Log(installRoot, verdict.Reason);
        }
        return verdict;
    }

    public const string SupervisorVersionFileName = "supervisor-version.txt";

    /// <summary>Refresh the pinned supervisor copy from the
    /// active app when versions differ (self-refresh). The
    /// running supervisor exe is renamed aside (allowed for a
    /// running exe) rather than overwritten in place; pin,
    /// log, lock and staging in supervisor\ are preserved.
    /// Never throws; returns a plain reason.</summary>
    internal static string RefreshSupervisorExe(string installRoot, string sourceDir, string sourceVersion)
    {
        try
        {
            var supDir = Path.Combine(installRoot, SupervisorDirName);
            Directory.CreateDirectory(supDir);
            var markerPath = Path.Combine(supDir, SupervisorVersionFileName);
            var pinned = File.Exists(markerPath) ? File.ReadAllText(markerPath).Trim() : null;
            if (!SupervisorRefreshNeeded(pinned, sourceVersion)
                && File.Exists(Path.Combine(supDir, "C3DBridge.exe")))
                return $"supervisor already at {sourceVersion}";
            if (!File.Exists(Path.Combine(sourceDir, "C3DBridge.exe")))
                return $"supervisor refresh skipped: no C3DBridge.exe in {sourceDir}";
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var name = Path.GetFileName(file);
                if (name is "bridge-config.json" or "bridge-key.txt" or "bridge.log"
                    or "bridge-health.json") continue;
                var dest = Path.Combine(supDir, name);
                try { File.Copy(file, dest, overwrite: true); }
                catch (IOException)
                {
                    // Locked (running supervisor): rename aside, copy fresh.
                    try { File.Move(dest, dest + ".aside-" + stamp); } catch { }
                    File.Copy(file, dest, overwrite: true);
                }
            }
            File.WriteAllText(markerPath, sourceVersion + Environment.NewLine);
            Log(installRoot, $"supervisor refreshed {pinned ?? "unmarked"} -> {sourceVersion}");
            return $"supervisor refreshed to {sourceVersion}";
        }
        catch (Exception ex)
        {
            Log(installRoot, $"supervisor refresh failed: {ex.Message}");
            return $"supervisor refresh failed: {ex.Message}";
        }
    }

    /// <summary>Kill stale legacy update-script processes
    /// (powershell running C3DBridge-update.ps1 for >30 min).
    /// Bounded CIM query; never throws; returns kill count.
    /// The query process itself is young, so the age judge
    /// excludes it even though its command line names the
    /// script.</summary>
    internal static async Task<int> CleanupStaleUpdateScriptsAsync(string installRoot)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return 0;
            var (exit, output) = await RunBoundedAsync("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \""
                + "Get-CimInstance Win32_Process -Filter \\\"Name='powershell.exe' OR Name='pwsh.exe'\\\" | "
                + "ForEach-Object { '{0}|{1}|{2}|{3}' -f $_.ProcessId, $_.Name, "
                + "$_.CreationDate.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'), $_.CommandLine }\"",
                TimeSpan.FromSeconds(20));
            if (exit != 0) return 0;
            var killed = 0;
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('|', 4);
                if (parts.Length < 4 || !int.TryParse(parts[0], out var pid)) continue;
                if (pid == Environment.ProcessId) continue;
                if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal
                            | System.Globalization.DateTimeStyles.AssumeUniversal, out var start))
                    continue;
                if (!IsStaleUpdateScript(parts[1], parts[3], start, DateTime.UtcNow)) continue;
                try
                {
                    Process.GetProcessById(pid).Kill(entireProcessTree: true);
                    killed++;
                    Log(installRoot, $"killed stale update-script process {pid} (started {parts[2]})");
                }
                catch (Exception ex) { Log(installRoot, $"stale update-script {pid} kill failed: {ex.Message}"); }
            }
            return killed;
        }
        catch (Exception ex)
        {
            Log(installRoot, $"stale update-script cleanup failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Bridge-startup reconcile (2026.1212.0938):
    /// the running bridge is the truth. On every start it
    /// (1) reconciles update-state.json to its own version /
    /// slot, (2) refreshes the pinned supervisor copy to its
    /// own build, (3) kills stale legacy update scripts.
    /// This is what breaks the Dec 12 loop even when the
    /// pinned supervisor is still old code: the first start
    /// of a self-updated bridge fixes state + supervisor
    /// before the next 5-minute supervisor pass. Bounded,
    /// never throws, never blocks startup on failure.</summary>
    public static void BridgeStartupReconcile()
    {
        try
        {
            var appDir = Config.AppDir;
            var slot = SlotFromExePath(
                Directory.GetParent(appDir)?.FullName ?? appDir,
                Path.Combine(appDir, "C3DBridge.exe"));
            // Install root: parent of app\, or two up from slots\app-x.
            var installRoot = slot is "app-a" or "app-b"
                ? Directory.GetParent(Directory.GetParent(appDir)!.FullName)!.FullName
                : Directory.GetParent(appDir)?.FullName;
            if (installRoot is null) return;
            var state = ReadState(installRoot);
            if (state is null) return; // not migrated yet; installer owns that
            var verdict = Reconcile(state.ActiveSlot, state.ActiveVersion,
                slot, Program.Version, Program.Version, healthFresh: true);
            if (verdict.Changed)
            {
                state.ActiveSlot = verdict.ActiveSlot;
                state.ActiveVersion = verdict.ActiveVersion;
                state.ManifestEtag = "";
                state.LastResult = "reconciled";
                state.LastReason = verdict.Reason + " (bridge startup)";
                WriteState(installRoot, state);
                Program.Log($"[update-supervisor] {verdict.Reason}");
            }
            var refresh = RefreshSupervisorExe(installRoot, appDir, Program.Version);
            if (refresh.Contains("refreshed")) Program.Log($"[update-supervisor] {refresh}");
            _ = Task.Run(() => CleanupStaleUpdateScriptsAsync(installRoot));
        }
        catch (Exception ex)
        {
            try { Program.Log($"[update-supervisor] startup reconcile failed: {ex.Message}"); } catch { }
        }
    }

    // ---- state file ----

    internal sealed class SlotState
    {
        public string ActiveSlot { get; set; } = "app";
        public string ActiveVersion { get; set; } = "";
        public string PreviousSlot { get; set; } = "";
        public string PreviousVersion { get; set; } = "";
        public string ManifestEtag { get; set; } = "";
        public string DesiredVersion { get; set; } = "";
        public string LastResult { get; set; } = "";
        public string LastReason { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
        // Rollback quarantine (2026.1212.1603): a desired
        // version+sha that health-gate-failed / switch-failed
        // is not retried until backoff expires; a changed
        // version or sha bypasses immediately.
        public string QuarantineVersion { get; set; } = "";
        public string QuarantineSha256 { get; set; } = "";
        public int QuarantineFailures { get; set; }
        public string QuarantineUntilUtc { get; set; } = "";
        public string QuarantineReason { get; set; } = "";
    }

    internal static TimeSpan QuarantineBackoff(int failures) =>
        TimeSpan.FromMinutes(Math.Min(360, 15 * (1 << Math.Clamp(failures - 1, 0, 5))));
    internal static bool IsQuarantined(SlotState state, string desired, string sha, DateTime nowUtc, out DateTime untilUtc)
    {
        untilUtc = default;
        if (!string.Equals(state.QuarantineVersion, desired, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(state.QuarantineSha256, sha, StringComparison.OrdinalIgnoreCase))
            return false;
        return DateTime.TryParse(state.QuarantineUntilUtc, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out untilUtc)
            && nowUtc < untilUtc;
    }
    private static void Quarantine(SlotState state, UpdateManifest manifest, string reason)
    {
        var same = string.Equals(state.QuarantineVersion, manifest.DesiredVersion, StringComparison.OrdinalIgnoreCase)
            && string.Equals(state.QuarantineSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase);
        state.QuarantineFailures = same ? state.QuarantineFailures + 1 : 1;
        state.QuarantineVersion = manifest.DesiredVersion;
        state.QuarantineSha256 = manifest.Sha256;
        state.QuarantineReason = reason;
        state.QuarantineUntilUtc = (DateTime.UtcNow + QuarantineBackoff(state.QuarantineFailures))
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    }
    private static void ClearQuarantine(SlotState state)
    {
        state.QuarantineVersion = ""; state.QuarantineSha256 = "";
        state.QuarantineFailures = 0; state.QuarantineUntilUtc = "";
        state.QuarantineReason = "";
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
            try { ReconcileStateInPlace(installRoot, state); } catch { }
            await EnsureBridgeAliveAsync(installRoot, state, "pass failure");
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

    // Permalink-independent REST URL (2026.1212.1045):
    // live manifest/status returned HTTP 404 while routes
    // exist in code — pretty-permalink rewrite is the
    // suspect. ?rest_route= bypasses rewrite rules.
    public static string RestUrl(string baseUrl, string route, string query = "")
        => $"{baseUrl.TrimEnd('/')}/?rest_route=/c3d-shipping/v1/{route.TrimStart('/')}{(query.Length>0?"&"+query.TrimStart('?','&'):"")}";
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
                RestUrl(cfg.DashboardBaseUrl,"bridge/update/status"), content);
            if (!resp.IsSuccessStatusCode)
                Log(installRoot, $"status report HTTP {(int)resp.StatusCode} (update unaffected): {(await resp.Content.ReadAsStringAsync())[..Math.Min(300,(await resp.Content.ReadAsStringAsync()).Length)]}");
        }
        catch (Exception ex)
        {
            Log(installRoot, $"status report failed (update unaffected): {ex.Message}");
        }
    }

    private static async Task<int> RunPassAsync(string installRoot, SlotState state)
    {
        // 0. RECONCILE FIRST (2026.1212.0938-supervisor-reconcile):
        // stored state is a cache; the actual running app is
        // the truth. A bridge that self-updated in place must
        // never look like the old version to this pass — that
        // mismatch looped download/build/failed-switch/kill
        // every 5 minutes on Dec 12 2026.
        ReconcileStateInPlace(installRoot, state);
        await CleanupStaleUpdateScriptsAsync(installRoot);
        var activeDir = SlotDir(installRoot, state.ActiveSlot);
        // Config lives in app\ (junction / real dir) even if
        // the slot dir copy is stale; fall back to slot dir.
        var cfg = ReadLocalConfig(Path.Combine(installRoot, "app"))
                  ?? ReadLocalConfig(activeDir);
        if (cfg is null)
        {
            Log(installRoot, "cannot read bridge-config.json / dashboard URL from active slot");
            await EnsureBridgeAliveAsync(installRoot, state, "config unreadable");
            return 2;
        }
        if (cfg.ApiKey is null)
        {
            await EnsureBridgeAliveAsync(installRoot, state, "no API key");
            await ReportAsync(installRoot, cfg, state, "failed", "",
                "no bridge API key stored; manifest cannot be read");
            return 1;
        }

        await EnsureBridgeAliveAsync(installRoot, state, "pass start");
        // 1. Pull the manifest (read-only, ETag cheap poll).
        UpdateManifest? manifest;
        string? newEtag;
        try
        {
            using var http = Client(cfg, 15);
            using var req = new HttpRequestMessage(HttpMethod.Get,
                RestUrl(cfg.DashboardBaseUrl,"bridge/update/manifest",$"channel={cfg.Channel}"));
            // Never 304-skip while a desired != active is
            // pending (busy-wait built slot): full manifest
            // every pass until the switch lands.
            if (!string.IsNullOrWhiteSpace(state.ManifestEtag)
                && (string.IsNullOrWhiteSpace(state.DesiredVersion)
                    || Updater.IsSameVersion(state.DesiredVersion, state.ActiveVersion)))
                req.Headers.TryAddWithoutValidation("If-None-Match", state.ManifestEtag);
            using var resp = await http.SendAsync(req);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                Log(installRoot, "manifest unchanged (304)");
                RefreshSupervisorExe(installRoot,
                    Path.Combine(installRoot, "app"), state.ActiveVersion);
                await EnsureBridgeAliveAsync(installRoot, state, "manifest 304");
                return 0;
            }
            if (!resp.IsSuccessStatusCode)
            {
                await EnsureBridgeAliveAsync(installRoot, state, "manifest HTTP failure");
                await ReportAsync(installRoot, cfg, state, "failed", "",
                    $"manifest read HTTP {(int)resp.StatusCode}: {(await resp.Content.ReadAsStringAsync())[..Math.Min(300,(await resp.Content.ReadAsStringAsync()).Length)]}");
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
            await EnsureBridgeAliveAsync(installRoot, state, "manifest parse failure");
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
            await EnsureBridgeAliveAsync(installRoot, state, "manifest verify failure");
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
        state.DesiredVersion = manifest.DesiredVersion;
        // 3. Desired-state decision. Quarantine is judged
        // AFTER up-to-date: a desired version already running
        // (rollback republish / manual install) is up_to_date
        // and clears quarantine, never "pending quarantined"
        // forever (2026.1212.1617-reaudit-fixes).
        var healthPath = Path.Combine(activeDir, "bridge-health.json");
        var busy = BusyReason(File.Exists(healthPath) ? File.ReadAllText(healthPath) : null);
        var decision = Decide(manifest.DesiredVersion, state.ActiveVersion,
            manifest.AutoUpdate && cfg.AutoUpdate, busy);
        if (decision.Kind == UpdateDecisionKind.UpToDate)
        {
            // Running == desired (after reconcile): update
            // state only, NO switch, ensure alive, and refresh
            // the pinned supervisor to this build.
            RefreshSupervisorExe(installRoot,
                Path.Combine(installRoot, "app"), state.ActiveVersion);
            ClearQuarantine(state);
            await EnsureBridgeAliveAsync(installRoot, state, "up to date");
            await ReportAsync(installRoot, cfg, state, "up_to_date",
                manifest.DesiredVersion, decision.Reason);
            return 0;
        }
        if (decision.Kind == UpdateDecisionKind.Pending
            && !(manifest.AutoUpdate && cfg.AutoUpdate))
        {
            await EnsureBridgeAliveAsync(installRoot, state, "pending");
            await ReportAsync(installRoot, cfg, state, "pending",
                manifest.DesiredVersion, decision.Reason);
            return 0;
        }
        if (IsQuarantined(state, manifest.DesiredVersion, manifest.Sha256, DateTime.UtcNow, out var quarantineUntil))
        {
            await EnsureBridgeAliveAsync(installRoot, state, "rollback quarantine");
            await ReportAsync(installRoot, cfg, state, "pending", manifest.DesiredVersion,
                $"quarantined after {state.QuarantineFailures} failed install(s) of this exact version+sha ({state.QuarantineReason}); retry at {quarantineUntil:yyyy-MM-dd'T'HH:mm:ss'Z'} — publishing a changed version or sha bypasses quarantine at once");
            return 0;
        }
        if (!string.Equals(state.QuarantineVersion, manifest.DesiredVersion, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(state.QuarantineSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            ClearQuarantine(state);
        if (decision.Kind == UpdateDecisionKind.Pending)
            Log(installRoot, $"busy ({busy}) — downloading/building slot anyway; switch waits at most the {DrainBound.TotalMinutes:0}-min drain bound, then preempts");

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
                cfg.DashboardBaseUrl + manifest.DownloadPath.Replace("/wp-json/c3d-shipping/v1/bridge/update/manifest/download?","/?rest_route=/c3d-shipping/v1/bridge/update/manifest/download&"),
                HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"download HTTP {(int)resp.StatusCode}");
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zipPath);
            await src.CopyToAsync(dst);
        }
        catch (Exception ex)
        {
            await EnsureBridgeAliveAsync(installRoot, state, "download failure");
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
            await EnsureBridgeAliveAsync(installRoot, state, "package verify failure");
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
            await EnsureBridgeAliveAsync(installRoot, state, "slot build failure");
            await ReportAsync(installRoot, cfg, state, "failed",
                manifest.DesiredVersion, $"slot build failed: {ex.Message}");
            return 1;
        }
        LinkSharedState(installRoot, inactiveDir);
        var builtVersion = ReadExeVersion(Path.Combine(inactiveDir, "C3DBridge.exe"));
        if (!Updater.IsSameVersion(builtVersion, manifest.DesiredVersion))
        {
            await EnsureBridgeAliveAsync(installRoot, state, "built version mismatch");
            await ReportAsync(installRoot, cfg, state, "failed", manifest.DesiredVersion,
                $"built slot reports {builtVersion ?? "unknown"}, want {manifest.DesiredVersion}; not switching");
            return 1;
        }

        // 6. Re-check busy right before the switch.
        busy = BusyReason(File.Exists(healthPath) ? File.ReadAllText(healthPath) : null);
        if (busy is not null)
        {
            await EnsureBridgeAliveAsync(installRoot, state, "switch waits busy");
            await ReportAsync(installRoot, cfg, state, "pending", manifest.DesiredVersion,
                $"slot {inactiveSlot} built and verified; switch waits: {busy} (drain bound {DrainBound.TotalMinutes:0} min from pending, then installs even if slice queue non-empty)");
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
                // Restore only what actually changed: if app\
                // is still the real previous directory (stop
                // failed before the junction step), leave it
                // and keep slot "app" — pointing state at a
                // nonexistent app-a was a 0927 gap. If app\
                // became a junction or vanished, point it back
                // at the previous slot (app-a after first move).
                var appPath = Path.Combine(installRoot, "app");
                var appInfo = new DirectoryInfo(appPath);
                string restoreSlot;
                if (appInfo.Exists && appInfo.LinkTarget is null)
                {
                    restoreSlot = "app";
                }
                else
                {
                    restoreSlot = previousSlot == "app" ? "app-a" : previousSlot;
                    if (Directory.Exists(SlotDir(installRoot, restoreSlot)))
                        PointAppJunction(installRoot, restoreSlot, inactiveSlot);
                    else if (Directory.Exists(SlotDir(installRoot, inactiveSlot)))
                        // Previous slot gone: keep bridge up on
                        // the built slot rather than down.
                        restoreSlot = inactiveSlot;
                }
                state.ActiveSlot = restoreSlot;
                state.ActiveVersion = restoreSlot == inactiveSlot
                    ? (builtVersion ?? manifest.DesiredVersion) : previousVersion;
                state.ManifestEtag = "";
                WriteState(installRoot, state);
                await StartBridgeAsync();
                restartNote = $"; junction restored and bridge restarted on {restoreSlot}";
            }
            catch (Exception rex)
            {
                restartNote = $"; restore/restart also failed: {rex.Message}";
            }
            // EVERY switch-failure path ends ensure-alive.
            Quarantine(state, manifest, $"switch failed: {ex.Message}");
            await EnsureBridgeAliveAsync(installRoot, state, "switch failure");
            await ReportAsync(installRoot, cfg, state, "failed", manifest.DesiredVersion,
                $"switch failed: {ex.Message}{restartNote}; quarantined until {state.QuarantineUntilUtc}");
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
                // Self-refresh: pinned supervisor takes the
                // new build's code for the next pass.
                RefreshSupervisorExe(installRoot, inactiveDir,
                    builtVersion ?? manifest.DesiredVersion);
                ClearQuarantine(state);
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
                    // One bounded restore retry, then ensure
                    // alive on whatever app\ points at: up on
                    // the new slot beats down (next pass
                    // reconciles state from actual).
                    try
                    {
                        try { await StopBridgeAsync(); } catch { }
                        if (Directory.Exists(SlotDir(installRoot, state.PreviousSlot)))
                            PointAppJunction(installRoot, state.PreviousSlot, inactiveSlot);
                        state.ActiveSlot = state.PreviousSlot;
                        state.ActiveVersion = previousVersion;
                        state.ManifestEtag = "";
                        WriteState(installRoot, state);
                        await StartBridgeAsync();
                    }
                    catch { }
                    Quarantine(state, manifest, $"health gate failed and rollback failed: {verdict.Reason}");
                    await EnsureBridgeAliveAsync(installRoot, state, "rollback failure");
                    await ReportAsync(installRoot, cfg, state, "failed",
                        manifest.DesiredVersion,
                        $"health gate failed ({verdict.Reason}) and rollback failed: {ex.Message}; restore retried, watchdog restart attempted");
                    return 1;
                }
                RefreshSupervisorExe(installRoot,
                    SlotDir(installRoot, state.ActiveSlot), state.ActiveVersion);
                Quarantine(state, manifest, $"health gate failed: {verdict.Reason}");
                await EnsureBridgeAliveAsync(installRoot, state, "rolled back");
                await ReportAsync(installRoot, cfg, state, "rolled_back",
                    manifest.DesiredVersion,
                    $"health gate failed: {verdict.Reason}; back on {previousVersion}; quarantined until {state.QuarantineUntilUtc} (changed version/sha bypasses)");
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
        // (G) ladder state is SHARED across A/B slots: a
        // switch/rollback must not resurrect a cancelled
        // ladder or lose a pending escalation. FTPS
        // silence/curl-broken ride along for the same reason.
        foreach (var file in new[] { "bridge-config.json", "bridge-key.txt", "bridge.log",
            "reset-ladder-state.json", "ftps-silence.json", "ftps-curl-broken.json" })
        {
            var target = Path.Combine(stateDir, file);
            var link = Path.Combine(slotDir, file);
            // Seed shared JSON state so the link exists from
            // the first slot build, not after first write.
            if (!File.Exists(target) && !File.Exists(link)
                && file.EndsWith(".json", StringComparison.Ordinal)
                && file != "bridge-config.json")
                File.WriteAllText(target, "{}");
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
