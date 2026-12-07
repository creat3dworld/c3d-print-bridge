// C3D Print Bridge — dashboard-driven update notification
// (2026.1206.1805-update-notify, Marlena Dec 6, 2026).
//
// THE PROBLEM: the bridge only checked for updates at startup
// (+60s) and then every 24 hours, and the check was skipped
// entirely while a print was running — so bridge 1803, pushed
// to GitHub at 11:10 Dec 6, was still undetected at 11:41
// (bridge.log: "1803" 0 times; the only post-push check was
// skipped because the U1 was printing). The bridge had no way
// to learn about an update without a restart or a manual Get
// updates click.
//
// THE FIX: the dashboard now advertises its latest known bridge
// version on EVERY heartbeat/status response
// (bridge_version_latest + bridge_update_available). The Worker
// loop calls CheckAsync once per status cycle and this
// notifier:
//   1. CHECK — never skipped while printing: a version read is
//      harmless mid-print. The GitHub verification
//      (Updater.CheckForUpdateAsync) is throttled (once per
//      candidate version, at most once per 15 min) so a poll
//      cycle never hammers GitHub.
//   2. NOTIFY — when an update is verified available: tray
//      balloon + log + pending version in bridge-health.json.
//      Never a modal dialog: a background check must never
//      block the tray UI on an unseen display (same rule as
//      the Action1 auto-check).
//   3. INSTALL — only through the existing auto-update path
//      (Updater.StartUpdate + tray exit), only when no file
//      transfer or slice is in progress, and only with the
//      install completing without a fresh elevation prompt
//      when the bridge already runs elevated (2026.1206.1806).
//      A print already running on a printer does NOT block
//      the install: the printer prints autonomously once the
//      file is uploaded (proven Dec 6, 11:22 — the bridge
//      restarted mid-print and the U1 job continued). While
//      a transfer runs, the update stays pending; the next
//      poll cycle after the transfer ends fires InstallReady.
//      When auto-update is OFF, nothing installs — the
//      balloon + pending state are the whole notification
//      and the operator uses manual Get updates.
// Detection and notification only: this class never installs
// anything itself and never closes the bridge — TrayApp owns
// both, via the callbacks it registers at startup.

namespace C3DBridge;

public static class BridgeUpdateNotifier
{
    /// <summary>Version with a verified update pending (null =
    /// none). Set once GitHub confirms the dashboard hint;
    /// cleared when the dashboard stops advertising a newer
    /// version. The Worker stamps it into bridge-health.json.</summary>
    public static string? PendingVersion { get; private set; }

    /// <summary>2026.1207.1648 (§Y): how the pending update
    /// was verified — the download URL when the dashboard
    /// answered, else null (GitHub path); and the source
    /// ("dashboard" | "github"). The install path downloads
    /// from PendingDownloadUrl when set.</summary>
    public static string? PendingDownloadUrl { get; private set; }
    public static string PendingSource { get; private set; } = "github";

    public static DateTime? PendingSinceUtc { get; private set; }

    /// <summary>Last version the balloon was shown for (null =
    /// none yet). One balloon per version, never one per poll.</summary>
    public static string? LastNotifiedVersion { get; private set; }

    public static DateTime? LastVerifyUtc { get; private set; }
    public static string? LastVerifiedVersion { get; private set; }

    /// <summary>Tray-registered callbacks (TrayApp sets these
    /// at startup; null = headless/self-test, no UI). The
    /// balloon is non-modal by design; InstallReady runs the
    /// existing StartUpdate + ExitApp path.</summary>
    public static Action<string>? OnUpdateAvailable { get; set; }
    public static Action<string>? OnInstallReady { get; set; }

    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly TimeSpan VerifyThrottle = TimeSpan.FromMinutes(15);

    /// <summary>Harness seam: the update verification,
    /// injectable. Defaults to the dashboard-first check
    /// (§Y: dashboard, GitHub fallback) with the
    /// configured update channel.</summary>
    internal static Func<DashboardClient, Task<UpdateCheckResult>> VerifyFunc = (dashboard) =>
        Updater.CheckForUpdateWithDashboardAsync(dashboard.DashboardBaseUrl, dashboard.ApiKey,
            Config.Load().Item1?.UpdateChannel ?? "stable");

    /// <summary>Harness seam: when set, overrides the config
    /// read for auto-update. Defaults to the real config.</summary>
    internal static Func<bool>? AutoUpdateEnabledOverride;

    private static string? _installReadyFiredVersion;

    /// <summary>Check the dashboard-advertised latest version
    /// once per status cycle. Never throws and never blocks
    /// the poll loop: any failure is logged and the next
    /// cycle retries.</summary>
    public static async Task CheckAsync(DashboardClient dashboard)
    {
        try { await CheckCoreAsync(dashboard); }
        catch (Exception ex) { Program.Log($"[update-notify] check failed (continuing): {ex.Message}"); }
    }

    private static async Task CheckCoreAsync(DashboardClient dashboard)
    {
        var latest = (dashboard.DashboardLatestBridgeVersion ?? "").Trim();
        if (string.IsNullOrEmpty(latest)) return;
        if (!Updater.IsUpdateAvailable(latest))
        {
            // The dashboard says nothing newer — clear a stale
            // pending (e.g. the bridge was updated another way).
            if (PendingVersion is not null)
            {
                PendingVersion = null;
                PendingDownloadUrl = null;
                PendingSource = "github";
                PendingSinceUtc = null;
            }
            return;
        }
        // Already pending this version: only the install gate
        // can still be waiting (a print may have ended since
        // the last cycle). No re-verify needed. Core
        // comparison: the dashboard advertises the full
        // slugged version while the pending version is the
        // GitHub-verified core — the two compare equal.
        if (Updater.IsSameVersion(PendingVersion, latest))
        {
            MaybeFireInstallReady();
            return;
        }
        // Throttle the GitHub verify: once per candidate
        // version, at most once per 15 min. A dashboard hint
        // is never trusted on its own — GitHub is the
        // verification, exactly as the updater does it. The
        // install gate may still have opened since the
        // verify, so check it even on the throttled path.
        if (Updater.IsSameVersion(LastVerifiedVersion, latest)
            && LastVerifyUtc is not null
            && DateTime.UtcNow - LastVerifyUtc.Value < VerifyThrottle)
        {
            MaybeFireInstallReady();
            return;
        }
        if (!await _gate.WaitAsync(0)) return; // a verify is already running; next cycle picks it up
        try
        {
            LastVerifiedVersion = latest;
            LastVerifyUtc = DateTime.UtcNow;
            var result = await VerifyFunc(dashboard);
            if (result.Kind != UpdateCheckResultKind.Available || string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                // The dashboard-first check (GitHub fallback)
                // is the verification: if it does not confirm
                // an update, there is none (a stale dashboard
                // cache, a same-minute re-push, or an
                // unreadable version). Log and move on.
                Program.Log($"[update-notify] dashboard advertised {latest} but the update check says {result.Kind}; no update pending.");
                return;
            }
            var confirmed = result.LatestVersion!.Trim();
            PendingVersion = confirmed;
            // 2026.1207.1648 (§Y): remember how the update
            // was verified — the install path downloads from
            // the dashboard URL when the dashboard answered.
            PendingDownloadUrl = result.DownloadUrl;
            PendingSource = result.Source;
            PendingSinceUtc ??= DateTime.UtcNow;
            if (!string.Equals(LastNotifiedVersion, confirmed, StringComparison.Ordinal))
            {
                LastNotifiedVersion = confirmed;
                Program.Log($"[update-notify] Bridge update {confirmed} is available (dashboard notified the bridge; verified against GitHub). It installs once no file upload or slice is running — a print already running does not block it.");
                try { OnUpdateAvailable?.Invoke(confirmed); }
                catch (Exception ex) { Program.Log($"[update-notify] balloon failed (continuing): {ex.Message}"); }
            }
            MaybeFireInstallReady();
        }
        finally { _gate.Release(); }
    }

    private static string? _lastBlockReason;

    private static void MaybeFireInstallReady()
    {
        if (PendingVersion is null) return;
        if (string.Equals(_installReadyFiredVersion, PendingVersion, StringComparison.Ordinal)) return;
        // UPDATE-WHILE-PRINTING (2026.1206.1806): the install
        // waits ONLY for a file transfer or a slice — never
        // for a print already running. The check above already
        // ran while printing; this gate re-evaluates every
        // status cycle, so the install fires on the first
        // cycle after the transfer ends (that per-cycle
        // re-evaluation IS the bounded wait — no blocking
        // sleep in the poll loop). A transfer held past the
        // staleness bound opens the gate (Worker logs it).
        if (Worker.UpdateInstallBlocked(out var blockReason))
        {
            if (!string.Equals(_lastBlockReason, blockReason, StringComparison.Ordinal))
            {
                _lastBlockReason = blockReason;
                Program.Log($"[update-notify] Update {PendingVersion} is ready but {blockReason}; install waits for the transfer to finish.");
            }
            return;
        }
        _lastBlockReason = null;
        if (!AutoUpdateEnabled()) return; // manual Get updates only
        _installReadyFiredVersion = PendingVersion;
        try { OnInstallReady?.Invoke(PendingVersion); }
        catch (Exception ex) { Program.Log($"[update-notify] install-ready callback failed (continuing): {ex.Message}"); }
    }

    private static bool AutoUpdateEnabled()
    {
        if (AutoUpdateEnabledOverride is not null) return AutoUpdateEnabledOverride();
        var (cfg, _) = Config.Load();
        return cfg is not null && cfg.AutoUpdate;
    }

    /// <summary>Harness-only reset. Clears all state including
    /// the install-ready fire guard and both seams.</summary>
    internal static void ResetForTest()
    {
        PendingVersion = null;
        PendingDownloadUrl = null;
        PendingSource = "github";
        PendingSinceUtc = null;
        LastNotifiedVersion = null;
        LastVerifyUtc = null;
        LastVerifiedVersion = null;
        OnUpdateAvailable = null;
        OnInstallReady = null;
        VerifyFunc = (dashboard) =>
            Updater.CheckForUpdateWithDashboardAsync(dashboard.DashboardBaseUrl, dashboard.ApiKey,
                Config.Load().Item1?.UpdateChannel ?? "stable");
        AutoUpdateEnabledOverride = null;
        _installReadyFiredVersion = null;
        _lastBlockReason = null;
    }
}
