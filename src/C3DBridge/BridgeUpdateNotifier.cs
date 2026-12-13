// C3D Print Bridge — dashboard-driven update notification
// (2026.1206.1805-update-notify, Marlena Dec 6, 2026;
// 2026.1211.1540-bridge-updates-dashboard).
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
//      harmless mid-print. The verification
//      (Updater.CheckForUpdateWithDashboardAsync — dashboard
//      first, it is the delivery path; GitHub fallback only
//      when the dashboard has no release or is unreachable)
//      is throttled (once per candidate version, at most once
//      per 15 min) so a poll cycle never hammers anything.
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
//
// 2026.1211.1540-bridge-updates-dashboard adds the dashboard
// as the update controller:
//   - bridge_auto_update on the heartbeat/status response
//     overrides the local auto-update toggle when present
//     (the check response's auto_update does the same for
//     that check).
//   - bridge_update_command "update_now" triggers a check +
//     install when idle (the transfer/slice gate above still
//     applies; the auto-update toggle does not — an explicit
//     dashboard command is the operator's instruction).
//     Commands dedupe by command_id so one the dashboard
//     keeps serving fires once.
//   - Status reports (POST bridge/update/report): checking
//     here, downloading/installing from the tray before it
//     exits, and the outcome from the update script's marker
//     file — terminal marker statuses on the next status
//     cycle, a still-installing marker resolved on the next
//     startup (succeeded when the running version is the
//     marker's target, failed/rolled_back otherwise). The
//     script itself never reports: it has no bridge key and
//     must never get one.

namespace C3DBridge;

public static class BridgeUpdateNotifier
{
    /// <summary>Version with a verified update pending (null =
    /// none). Set once the dashboard-first check confirms the
    /// dashboard hint; cleared when the dashboard stops
    /// advertising a newer version. The Worker stamps it into
    /// bridge-health.json.</summary>
    public static string? PendingVersion { get; private set; }

    /// <summary>2026.1207.1648 (§Y): how the pending update
    /// was verified — the download URL when the dashboard
    /// answered, else null (GitHub fallback); and the source
    /// ("dashboard" | "github"). The install path downloads
    /// from PendingDownloadUrl when set.</summary>
    public static string? PendingDownloadUrl { get; private set; }
    public static string PendingSource { get; private set; } = "github";

    /// <summary>2026.1211.1540: the dashboard zip pin for the
    /// pending update (verified in the update script before
    /// the bridge is stopped) and the dashboard command id
    /// that asked for it, when one did. The tray passes both
    /// to Updater.StartUpdate.</summary>
    public static string? PendingSha256 { get; private set; }
    public static long? PendingSize { get; private set; }
    public static string? PendingCommandId { get; private set; }

    public static DateTime? PendingSinceUtc { get; private set; }

    /// <summary>2026.1212.1030-update-preempts-busy: true
    /// when the pending verified update will actually
    /// install (auto-update on or explicit update_now) —
    /// only then does it preempt new slice claims/sends.
    /// Auto-update off = notify only, work never pauses.</summary>
    public static bool InstallWanted { get; private set; }

    /// <summary>2026.1212.1603: drain clock starts when the
    /// install becomes WANTED (false->true for a pending
    /// version), not when first verified — an update pending
    /// unwated for hours must still get its drain period.</summary>
    public static DateTime? InstallWantedSinceUtc { get; private set; }
    private static string? _installWantedVersion;
    internal static void NoteInstallWanted(bool wanted)
    {
        if (!wanted || PendingVersion is null)
        {
            InstallWanted = false;
            InstallWantedSinceUtc = null;
            _installWantedVersion = null;
            return;
        }
        if (!InstallWanted || InstallWantedSinceUtc is null
            || !string.Equals(_installWantedVersion, PendingVersion, StringComparison.Ordinal))
        {
            InstallWantedSinceUtc = DateTime.UtcNow;
            _installWantedVersion = PendingVersion;
        }
        InstallWanted = true;
    }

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
    private static readonly TimeSpan MarkerReportThrottle = TimeSpan.FromMinutes(15);

    /// <summary>When this process started — a marker written
    /// before it belongs to a previous bridge process (the
    /// update that replaced it, or failed to), while one
    /// written after it is this process's own update still
    /// in flight and must not be resolved yet.</summary>
    internal static readonly DateTime ProcessStartedUtc = ReadProcessStartUtc();

    private static DateTime ReadProcessStartUtc()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
        catch { return DateTime.UtcNow; }
    }

    /// <summary>Harness seam: the update verification,
    /// injectable. Defaults to the dashboard-first check
    /// (§Y: dashboard delivery, GitHub fallback only) with
    /// the configured update channel.</summary>
    internal static Func<DashboardClient, Task<UpdateCheckResult>> VerifyFunc = (dashboard) =>
        Updater.CheckForUpdateWithDashboardAsync(dashboard.DashboardBaseUrl, dashboard.ApiKey,
            // A queued command's channel wins for its check;
            // otherwise the config channel stands.
            dashboard.BridgeUpdateCommandChannel
                ?? Config.Load().Item1?.UpdateChannel ?? "stable",
            default, dashboard.MachineId);

    /// <summary>Harness seam: the dashboard status report,
    /// injectable. (dashboard, status, version, detail,
    /// commandId) -> accepted.</summary>
    internal static Func<DashboardClient, string, string?, string?, string?, Task<bool>> ReportFunc =
        (dashboard, status, version, detail, commandId) =>
            dashboard.ReportBridgeUpdateAsync(status, version, detail, commandId);

    /// <summary>Harness seam: when set, overrides the config
    /// read for the LOCAL auto-update toggle. A dashboard
    /// bridge_auto_update still overrides it, exactly as it
    /// overrides the real local toggle.</summary>
    internal static Func<bool>? AutoUpdateEnabledOverride;

    /// <summary>Harness seam: install root the marker is read
    /// from / deleted in. Null = the real install root.</summary>
    internal static string? MarkerInstallRootOverride;

    private static string? _installReadyFiredVersion;
    private static bool? _pendingDashboardAutoUpdate;
    private static bool _commandInstallRequested;
    private static readonly HashSet<string> _handledCommandKeys = new(StringComparer.Ordinal);
    private static DateTime? _lastFailedVerifyUtc;
    private static string? _lastPendingReportDetail;
    private static DateTime? _lastPendingReportUtc;
    private static string? _lastMarkerReportSignature;
    private static DateTime? _lastMarkerReportAttemptUtc;

    /// <summary>Program startup: log a leftover update marker
    /// so the outcome of the last update is visible in the
    /// log from the first line, before the first status cycle
    /// reports it to the dashboard. Never throws.</summary>
    public static void LogPendingMarkerOnStartup()
    {
        try
        {
            var marker = Updater.ReadUpdateMarker(MarkerInstallRootOverride);
            if (marker is null) return;
            Program.Log($"[update] Update marker from the previous run: status '{marker.Status}', " +
                $"target {marker.TargetVersion ?? "(latest)"}, from {marker.FromVersion ?? "unknown"}" +
                $"{(string.IsNullOrWhiteSpace(marker.Detail) ? "" : $" — {marker.Detail}")} " +
                "It will be reported to the dashboard on the first status cycle.");
        }
        catch { /* a marker problem must never block startup */ }
    }

    /// <summary>2026.1211.1540: the status a marker resolves
    /// to for the bridge now running, or null when it must
    /// not be reported yet. Terminal marker statuses report
    /// as themselves. A still-installing marker from a
    /// PREVIOUS process resolves on startup: succeeded when
    /// the running version is the target, failed when it is
    /// not (the update never landed). A marker written by
    /// THIS process's own in-flight update resolves to null
    /// — the old bridge is still running and the script has
    /// not finished. Pure, so the harness pins it.</summary>
    internal static string? ResolveMarkerStatus(UpdateMarker marker, string currentVersion, DateTime processStartedUtc)
    {
        var status = (marker.Status ?? "").Trim().ToLowerInvariant();
        if (status is "succeeded" or "failed" or "rolled_back")
            return status;
        if (status is not ("installing" or "downloading" or "checking" or "pending"))
            return null;
        if (marker.StartedUtc is { } started && started >= processStartedUtc.AddSeconds(-2))
            return null; // this process's own update, still in flight
        if (!string.IsNullOrWhiteSpace(marker.TargetVersion))
            return Updater.IsSameVersion(currentVersion, marker.TargetVersion) ? "succeeded" : "failed";
        // Reinstall-latest marker (no target): landed when the
        // running version moved off the from-version.
        return Updater.IsSameVersion(currentVersion, marker.FromVersion) ? "failed" : "succeeded";
    }

    /// <summary>Report one update status to the dashboard.
    /// Best-effort: never throws, returns whether the
    /// dashboard accepted it.</summary>
    public static async Task<bool> ReportStatusAsync(DashboardClient dashboard, string status,
        string? version, string? detail, string? commandId)
    {
        try { return await ReportFunc(dashboard, status, version, detail, commandId); }
        catch (Exception ex)
        {
            Program.Log($"[update] status report '{status}' failed (continuing): {ex.Message}");
            return false;
        }
    }

    private static async Task ReportMarkerAsync(DashboardClient dashboard)
    {
        var marker = Updater.ReadUpdateMarker(MarkerInstallRootOverride);
        if (marker is null) return;
        var resolved = ResolveMarkerStatus(marker, Program.Version, ProcessStartedUtc);
        if (resolved is null) return;
        // A dashboard that will not accept the report (old
        // plugin, unreachable) must not be hammered every
        // status cycle: retry the same marker at most every
        // 15 minutes, and keep it until accepted.
        var signature = $"{marker.Status}|{marker.TargetVersion}|{marker.CommandId}|{marker.StartedUtc:o}";
        if (string.Equals(signature, _lastMarkerReportSignature, StringComparison.Ordinal)
            && _lastMarkerReportAttemptUtc is { } lastAttempt
            && DateTime.UtcNow - lastAttempt < MarkerReportThrottle)
            return;
        _lastMarkerReportSignature = signature;
        _lastMarkerReportAttemptUtc = DateTime.UtcNow;
        var detail = marker.Detail ?? "";
        if (resolved == "failed" && marker.Status == "installing")
            detail = $"Update to {marker.TargetVersion ?? "the latest version"} did not land; " +
                     $"the bridge restarted on {Program.Version}. {detail}".Trim();
        // Version semantics (§Y): the dashboard stores the
        // report version as the bridge's version on
        // succeeded/rolled_back — so rolled_back reports the
        // version rolled BACK TO, never the failed target.
        var reportVersion = resolved switch
        {
            "succeeded" => Program.Version,
            "rolled_back" => marker.FromVersion ?? Program.Version,
            _ => marker.TargetVersion ?? Program.Version,
        };
        if (!await ReportStatusAsync(dashboard, resolved, reportVersion, detail, marker.CommandId))
            return; // marker kept; retried after the throttle
        Program.Log($"[update] Reported update outcome '{resolved}' (target {marker.TargetVersion ?? "(latest)"}) to the dashboard.");
        try { File.Delete(Updater.UpdateMarkerPath(MarkerInstallRootOverride)); }
        catch { /* a leftover marker re-reports once; harmless */ }
        _lastMarkerReportSignature = null;
        _lastMarkerReportAttemptUtc = null;
    }

    /// <summary>Check the dashboard-advertised latest version
    /// (and any dashboard update command) once per status
    /// cycle. Never throws and never blocks the poll loop:
    /// any failure is logged and the next cycle retries.</summary>
    public static async Task CheckAsync(DashboardClient dashboard)
    {
        try { await CheckCoreAsync(dashboard); }
        catch (Exception ex) { Program.Log($"[update-notify] check failed (continuing): {ex.Message}"); }
    }

    private static string CommandKey(DashboardClient dashboard)
        => !string.IsNullOrWhiteSpace(dashboard.BridgeUpdateCommandId)
            ? $"id:{dashboard.BridgeUpdateCommandId!.Trim()}"
            : $"cmd:{dashboard.BridgeUpdateCommand}:{dashboard.DashboardLatestBridgeVersion}";

    private static async Task CheckCoreAsync(DashboardClient dashboard)
    {
        // Outcome of the last update first: a terminal marker
        // (including a pre-stop abort while this bridge kept
        // running) or a previous process's installing marker
        // resolved by this startup.
        await ReportMarkerAsync(dashboard);

        var command = (dashboard.BridgeUpdateCommand ?? "").Trim().ToLowerInvariant();
        var updateNow = command == "update_now" && !_handledCommandKeys.Contains(CommandKey(dashboard));

        var latest = (dashboard.DashboardLatestBridgeVersion ?? "").Trim();
        if (!updateNow && (string.IsNullOrEmpty(latest) || !Updater.IsUpdateAvailable(latest)))
        {
            // The dashboard says nothing newer — clear a stale
            // pending (e.g. the bridge was updated another way).
            if (PendingVersion is not null)
            {
                PendingVersion = null;
                PendingDownloadUrl = null;
                PendingSource = "github";
                PendingSha256 = null;
                PendingSize = null;
                PendingCommandId = null;
                PendingSinceUtc = null;
                NoteInstallWanted(false);
                _pendingDashboardAutoUpdate = null;
                _commandInstallRequested = false;
            }
            return;
        }
        // Already pending this version: only the install gate
        // can still be waiting (a transfer may have ended
        // since the last cycle). No re-verify needed — unless
        // a fresh update_now command just arrived, which gets
        // a fresh check below so it installs the dashboard's
        // current release, not a stale pending one. Core
        // comparison: the dashboard advertises the full
        // slugged version while the pending version is the
        // verified core — the two compare equal.
        if ((!updateNow && Updater.IsSameVersion(PendingVersion, latest))
            || (updateNow && _commandInstallRequested && PendingVersion is not null))
        {
            // Second arm: this command already verified and
            // is only waiting at the install gate — re-check
            // the gate, do not re-verify every cycle.
            if (MaybeFireInstallReady(dashboard) && updateNow)
                _handledCommandKeys.Add(CommandKey(dashboard));
            else
                await ReportPendingIfBlockedAsync(dashboard);
            return;
        }
        // Throttle the verification: once per candidate
        // version, at most once per 15 min. A dashboard hint
        // is never trusted on its own — the dashboard-first
        // check (GitHub fallback only) is the verification.
        // An explicit update_now command bypasses the
        // throttle: the operator just asked. The install gate
        // may still have opened since the verify, so check it
        // even on the throttled path.
        if (!updateNow
            && Updater.IsSameVersion(LastVerifiedVersion, latest)
            && LastVerifyUtc is not null
            && DateTime.UtcNow - LastVerifyUtc.Value < VerifyThrottle)
        {
            MaybeFireInstallReady(dashboard);
            return;
        }
        // 2026.1212.0752-update-check-unwedge: a failed verify
        // under update_now retries, but not every status cycle
        // (30s hammer + a fresh 'checking' report each time
        // hid the failure). Floor: one retry per 2 minutes;
        // the failed report already told the dashboard why.
        if (updateNow && _lastFailedVerifyUtc is { } failedAt
            && DateTime.UtcNow - failedAt < TimeSpan.FromMinutes(2))
            return;
        if (!await _gate.WaitAsync(0)) return; // a verify is already running; next cycle picks it up
        try
        {
            LastVerifiedVersion = string.IsNullOrEmpty(latest) ? LastVerifiedVersion : latest;
            LastVerifyUtc = DateTime.UtcNow;
            await ReportStatusAsync(dashboard, "checking",
                string.IsNullOrEmpty(latest) ? Program.Version : latest,
                updateNow ? "Dashboard update_now command received; checking for the update."
                          : "Checking the dashboard for the advertised bridge update.",
                updateNow ? dashboard.BridgeUpdateCommandId : null);
            // 2026.1212.0752-update-check-unwedge: bound the
            // WHOLE verify (dashboard 15s + GitHub 20s + gh
            // 15s x2 can stack past the 70s section abandon,
            // and abandoned work held the section gate for
            // the process life on 2026.1211.2319). On timeout:
            // report failed, release the gate, retry after
            // the floor above — never sit on 'checking'.
            UpdateCheckResult result;
            try
            {
                result = await VerifyFunc(dashboard).WaitAsync(TimeSpan.FromSeconds(50));
            }
            catch (TimeoutException)
            {
                _lastFailedVerifyUtc = DateTime.UtcNow;
                Program.Log("[update-notify] update check timed out after 50s; reporting failed, will retry.");
                await ReportStatusAsync(dashboard, "failed", Program.Version,
                    "Update check timed out after 50s; the bridge will retry automatically.",
                    updateNow ? dashboard.BridgeUpdateCommandId : null);
                return;
            }
            catch (Exception ex)
            {
                _lastFailedVerifyUtc = DateTime.UtcNow;
                Program.Log($"[update-notify] update check threw ({ex.Message}); reporting failed, will retry.");
                await ReportStatusAsync(dashboard, "failed", Program.Version,
                    $"Update check failed: {ex.Message}; the bridge will retry automatically.",
                    updateNow ? dashboard.BridgeUpdateCommandId : null);
                return;
            }
            if (result.Kind == UpdateCheckResultKind.UpToDate)
            {
                if (updateNow)
                {
                    _handledCommandKeys.Add(CommandKey(dashboard));
                    await ReportStatusAsync(dashboard, "succeeded", Program.Version,
                        $"Already up to date (v{Program.Version}); nothing to install.",
                        dashboard.BridgeUpdateCommandId);
                }
                return;
            }
            if (result.Kind != UpdateCheckResultKind.Available || string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                // The dashboard-first check (GitHub fallback
                // only) is the verification: if it does not
                // confirm an update, there is none (a stale
                // dashboard cache, a same-minute re-push, or
                // an unreadable version). Log and move on. A
                // failed check under update_now is reported
                // but NOT marked handled — the throttle above
                // bounds the retry, and a transient failure
                // must not eat the operator's command.
                _lastFailedVerifyUtc = DateTime.UtcNow;
                Program.Log($"[update-notify] dashboard advertised {(string.IsNullOrEmpty(latest) ? "(no version)" : latest)} but the update check says {result.Kind}; no update pending.");
                if (updateNow)
                    await ReportStatusAsync(dashboard, "failed", Program.Version,
                        $"Update check did not confirm an update: {result.Detail}",
                        dashboard.BridgeUpdateCommandId);
                return;
            }
            _lastFailedVerifyUtc = null;
            var confirmed = result.LatestVersion!.Trim();
            var previousPending = PendingVersion;
            PendingVersion = confirmed;
            // 2026.1207.1648 (§Y): remember how the update
            // was verified — the install path downloads from
            // the dashboard URL when the dashboard answered.
            // 2026.1211.1540: plus its sha256/size pin and the
            // command that asked for it.
            PendingDownloadUrl = result.DownloadUrl;
            PendingSource = result.Source;
            PendingSha256 = result.Sha256;
            PendingSize = result.Size;
            PendingCommandId = result.CommandId
                ?? (updateNow ? dashboard.BridgeUpdateCommandId : null);
            _pendingDashboardAutoUpdate = result.DashboardAutoUpdate;
            if (updateNow)
            {
                _commandInstallRequested = true;
                // A fresh command may retry a version whose
                // earlier install start failed; the command-id
                // dedupe is what prevents a retry loop.
                _installReadyFiredVersion = null;
            }
            if (!Updater.IsSameVersion(previousPending, confirmed) || PendingSinceUtc is null)
                PendingSinceUtc = DateTime.UtcNow;
            NoteInstallWanted(_commandInstallRequested || AutoUpdateEnabled(dashboard));
            if (!string.Equals(LastNotifiedVersion, confirmed, StringComparison.Ordinal))
            {
                LastNotifiedVersion = confirmed;
                Program.Log($"[update-notify] Bridge update {confirmed} is available (dashboard notified the bridge; verified against the dashboard{(result.Source == "github" ? ", GitHub fallback" : "")}). It installs once no file upload or slice is running — a print already running does not block it.");
                try { OnUpdateAvailable?.Invoke(confirmed); }
                catch (Exception ex) { Program.Log($"[update-notify] balloon failed (continuing): {ex.Message}"); }
            }
            if (MaybeFireInstallReady(dashboard) && updateNow)
                _handledCommandKeys.Add(CommandKey(dashboard));
            else
                await ReportPendingIfBlockedAsync(dashboard);
        }
        finally { _gate.Release(); }
    }

    private static string? _lastBlockReason;

    /// <summary>2026.1212.0752-update-check-unwedge: when a
    /// verified update is waiting at the install gate
    /// (slice/transfer running), say so on the dashboard as
    /// 'pending' instead of leaving the last report at
    /// 'checking' forever — Dec 12 2026 the Revolution/
    /// slicer backlog made 'checking' look wedged for 16+
    /// minutes with no reason shown. Throttled: on detail
    /// change, at most every 5 minutes.</summary>
    private static async Task ReportPendingIfBlockedAsync(DashboardClient dashboard)
    {
        if (PendingVersion is null) return;
        if (!Worker.UpdateInstallBlocked(out var reason)) return;
        var detail = $"Update {PendingVersion} verified and preempting: new slice claims and sends are paused, in-flight work drains for at most {Worker.UpdateDrainBound.TotalMinutes:0} minutes, then it installs even if the slice queue is non-empty. Waiting on: {reason}.";
        if (string.Equals(detail, _lastPendingReportDetail, StringComparison.Ordinal)
            && _lastPendingReportUtc is { } last
            && DateTime.UtcNow - last < TimeSpan.FromMinutes(5))
            return;
        _lastPendingReportDetail = detail;
        _lastPendingReportUtc = DateTime.UtcNow;
        await ReportStatusAsync(dashboard, "pending", PendingVersion, detail, PendingCommandId);
    }

    /// <summary>Fire InstallReady when the pending update may
    /// install now. Returns whether it fired.</summary>
    private static bool MaybeFireInstallReady(DashboardClient dashboard)
    {
        if (PendingVersion is null) return false;
        NoteInstallWanted(_commandInstallRequested || AutoUpdateEnabled(dashboard));
        if (string.Equals(_installReadyFiredVersion, PendingVersion, StringComparison.Ordinal)) return false;
        // UPDATE-WHILE-PRINTING (2026.1206.1806): the install
        // waits ONLY for a file transfer or a slice — never
        // for a print already running. The check above already
        // ran while printing; this gate re-evaluates every
        // status cycle, so the install fires on the first
        // cycle after the transfer ends (that per-cycle
        // re-evaluation IS the bounded wait — no blocking
        // sleep in the poll loop). A transfer held past the
        // staleness bound opens the gate (Worker logs it).
        // An update_now command waits at this same gate: when
        // idle is when it installs.
        // 2026.1212.0758-ab-update-supervisor: once the A/B
        // supervisor is migrated in (update-state.json in the
        // install root), it owns installs via the read-only
        // manifest. The legacy in-process installer must
        // never race it.
        // Supervisor owns installs only while actually running:
        // state file stale >15m (task disabled/dead) must not
        // block legacy install forever.
        var statePath = Path.Combine(
            Directory.GetParent(Config.AppDir)?.FullName ?? Config.AppDir,
            UpdateSupervisor.StateFileName);
        if (File.Exists(statePath)
            && DateTime.UtcNow - File.GetLastWriteTimeUtc(statePath) < TimeSpan.FromMinutes(15))
            return false;
        if (Worker.UpdateInstallBlocked(out var blockReason))
        {
            if (!string.Equals(_lastBlockReason, blockReason, StringComparison.Ordinal))
            {
                _lastBlockReason = blockReason;
                Program.Log($"[update-notify] Update {PendingVersion} is ready but {blockReason}; install waits for the transfer to finish.");
            }
            return false;
        }
        _lastBlockReason = null;
        // An explicit dashboard update_now command installs
        // regardless of the auto-update toggle; otherwise the
        // dashboard's bridge_auto_update overrides the local
        // toggle when present.
        if (!_commandInstallRequested && !AutoUpdateEnabled(dashboard)) return false;
        if (OnInstallReady is null) return false; // declined: no handler, guard stays clear
        _installReadyFiredVersion = PendingVersion;
        try { OnInstallReady.Invoke(PendingVersion); }
        catch (Exception ex)
        {
            // (G) failed callback resets the guard so the
            // next cycle retries instead of never firing.
            _installReadyFiredVersion = null;
            Program.Log($"[update-notify] install-ready callback failed (continuing): {ex.Message}");
            return false;
        }
        return true;
    }

    /// <summary>(G) The install handler declined or the
    /// install start failed: clear the fired guard so the
    /// next cycle can fire InstallReady again.</summary>
    public static void ResetInstallReadyGuard(string? version = null)
    {
        if (version is null || string.Equals(_installReadyFiredVersion, version, StringComparison.Ordinal))
            _installReadyFiredVersion = null;
    }

    private static bool AutoUpdateEnabled(DashboardClient dashboard)
    {
        if (dashboard.DashboardAutoUpdate is { } fromHeartbeat) return fromHeartbeat;
        if (_pendingDashboardAutoUpdate is { } fromCheck) return fromCheck;
        if (AutoUpdateEnabledOverride is not null) return AutoUpdateEnabledOverride();
        var (cfg, _) = Config.Load();
        return cfg is not null && cfg.AutoUpdate;
    }

    /// <summary>Harness-only reset. Clears all state including
    /// the install-ready fire guard, handled commands, and
    /// the seams.</summary>
    internal static void ResetForTest()
    {
        PendingVersion = null;
        PendingDownloadUrl = null;
        PendingSource = "github";
        PendingSha256 = null;
        PendingSize = null;
        PendingCommandId = null;
        PendingSinceUtc = null;
        NoteInstallWanted(false);
        LastNotifiedVersion = null;
        LastVerifyUtc = null;
        LastVerifiedVersion = null;
        OnUpdateAvailable = null;
        OnInstallReady = null;
        VerifyFunc = (dashboard) =>
            Updater.CheckForUpdateWithDashboardAsync(dashboard.DashboardBaseUrl, dashboard.ApiKey,
                dashboard.BridgeUpdateCommandChannel
                    ?? Config.Load().Item1?.UpdateChannel ?? "stable",
                default, dashboard.MachineId);
        ReportFunc = (dashboard, status, version, detail, commandId) =>
            dashboard.ReportBridgeUpdateAsync(status, version, detail, commandId);
        AutoUpdateEnabledOverride = null;
        MarkerInstallRootOverride = null;
        _installReadyFiredVersion = null;
        _pendingDashboardAutoUpdate = null;
        _commandInstallRequested = false;
        _handledCommandKeys.Clear();
        _lastMarkerReportSignature = null;
        _lastMarkerReportAttemptUtc = null;
        _lastBlockReason = null;
        _lastFailedVerifyUtc = null;
        _lastPendingReportDetail = null;
        _lastPendingReportUtc = null;
    }
}
