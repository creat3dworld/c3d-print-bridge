// C3D Print Bridge — worker loop (the thin relay itself).
//
// Every tick the bridge does, all outbound:
//   1. Ask each configured printer for its live state.
//   2. Push that state (and the queue length) to the dashboard.
//   3. Ask the dashboard for jobs it assigned to this bridge, and
//      carry out the ones the dashboard marked "ready".
//   4. On the job-poll tick, also poll slice jobs
//      (dashboard-requested slicing, run locally) and
//      reconcile offline printers against LAN candidates
//      for IP-change detection. Farm jobs are NOT on
//      this tick: SPEED FIX (2026.1103) polls them on
//      EVERY loop tick (~5 s), so a Send/Start dispatch
//      is picked up within ~one tick instead of up to a
//      full job-poll interval later; while a farm start
//      is unconfirmed, the status poll is likewise
//      forced every tick until the printer shows
//      printing, then normal cadence resumes.
//   5. BRIDGE PRIORITY (2026.1111.2142): machine-config
//      is re-checked every 2 minutes for ownership
//      changes (owned_printers), so a bridge takes over
//      a newly-owned printer — or stands aside from one
//      it no longer owns — without a restart.
//
// What it NEVER does (thin-relay scope, owner-confirmed):
// - It never picks a printer for a job: the dashboard assigns by
//   name, and an unknown name is an error, not a substitution.
// - It never orders, prioritizes, or reschedules jobs: per printer
//   it runs at most one job, in dashboard poll order, because a
//   printer can physically print only one thing at a time.
// - It never inspects or modifies model geometry: a slice job
//   hands a file to the slicer CLI and forwards the verified
//   G-code byte-for-byte; a print job forwards the dashboard's
//   file byte-for-byte.
// - It keeps no database: state is in-memory only, plus a plain
//   log file. A restart forgets in-flight jobs (the printer keeps
//   printing; the dashboard still shows the job until it is
//   re-reported — see README limits). The only local UI is the
//   owner-approved tray icon + Configure window (v1.1.0), which
//   edits config and checks for updates; it makes no relay
//   decisions and opens no port.
// - It never logs secrets: no API keys, no access codes, no full
//   URLs (file names and job keys only).

using C3DBridge.Printers;

namespace C3DBridge;

public sealed class Worker
{
    /// <summary>Auto-update guard (2273): true while the bridge
    /// itself knows a print is running — either a printer it
    /// polled reported "printing", or it is executing/monitoring
    /// a dashboard job. Updated every worker tick from the last
    /// known statuses. It does NOT cover prints started outside
    /// the bridge (e.g. directly from a printer app) that the
    /// bridge has not polled yet — that limit is stated in the
    /// 2273 changes file, not hidden.</summary>
    public static bool AnyPrinting { get; private set; }

    /// <summary>TRAY STATUS AT A GLANCE (2026.1207.1648,
    /// §F.23): the current job for the tray tooltip —
    /// "printer · file · 42%" for the first printing/paused
    /// printer, "" when nothing is printing. Updated every
    /// status tick from the live statuses + the farm
    /// poller's tracked job titles; truncated by the tray
    /// to fit the 63-char tooltip cap.</summary>
    public static string CurrentJobSummary { get; private set; } = "";

    /// <summary>UPDATE-WHILE-PRINTING (2026.1206.1806,
    /// Marlena Dec 6, 2026): the install gate is NO LONGER
    /// "no printer running" — on a farm that prints around
    /// the clock there may never be an idle moment, so that
    /// gate could block an update forever. The install is
    /// blocked ONLY while a file transfer to a printer (an
    /// upload + start) or a slice is in progress — the
    /// operations a bridge restart would actually interrupt.
    /// A print already running on a printer does NOT block
    /// the install: the printer prints autonomously once the
    /// file is uploaded (proven Dec 6, 11:22, when the
    /// bridge restarted mid-print and the U1 job continued
    /// with tracking recovered). AnyTransferring is refreshed
    /// every worker tick (slices) and synchronously around
    /// each send (BeginSend/EndSend); TransferSinceUtc is
    /// when the oldest still-active transfer started, for
    /// the staleness bound in UpdateInstallBlocked.</summary>
    public static bool AnyTransferring { get; private set; }
    public static DateTime? TransferSinceUtc { get; private set; }
    public static string? TransferDetail { get; private set; }

    /// <summary>How long a single transfer may block an
    /// install before it is treated as stuck. Real transfers
    /// (file uploads, slices) finish in minutes; a flag held
    /// longer than this means the transfer is wedged, and
    /// holding the update forever for a wedged flag is the
    /// exact failure 1806 fixes. The gate opens past this
    /// bound and logs a loud warning instead of installing
    /// mid-transfer for any real transfer.</summary>
    internal static readonly TimeSpan StaleTransferAfter = TimeSpan.FromMinutes(20);

    /// <summary>2026.1212.1030-update-preempts-busy
    /// (deadlock Dec 12 2026: bridge 0900 update pending
    /// forever behind a hung upload + an always-busy slice
    /// queue — every finished slice/send was replaced by a
    /// new one, so the install gate never opened). A
    /// verified pending update that will install PREEMPTS:
    /// no new slice claims, no new sends; in-flight work
    /// drains for at most this bound; then the install
    /// proceeds even if the slice queue is non-empty
    /// (slicing resumes after the switch; queued slices
    /// are dashboard-held, nothing is lost). A hung upload
    /// is stall-aborted by the FTPS layer (2026.1212.1006)
    /// and in any case cannot hold the gate past this
    /// bound. Printing never blocks (autonomous).</summary>
    internal static readonly TimeSpan UpdateDrainBound = TimeSpan.FromMinutes(5);

    public static bool UpdatePreempting =>
        BridgeUpdateNotifier.PendingVersion is not null && BridgeUpdateNotifier.InstallWanted
        && !Updater.IsSameVersion(BridgeUpdateNotifier.PendingVersion, Program.Version);

    /// <summary>Pure drain verdict, harness-tested: install
    /// may proceed when nothing is in flight, or when the
    /// pending update has waited the full drain bound —
    /// busy slice queue / hung upload notwithstanding.</summary>
    internal static bool DrainExpired(DateTime? pendingSinceUtc, DateTime nowUtc)
        => pendingSinceUtc is { } since && nowUtc - since >= UpdateDrainBound;

    private static int _sendActiveCount;
    private static DateTime _sendActiveSinceUtc = DateTime.MinValue;
    private static string? _sendDetail;
    private static bool _slicingSnapshot;
    internal static Func<bool>? SliceAliveProbe;
    private static DateTime _slicingSinceUtc = DateTime.MinValue;
    private static DateTime? _staleTransferWarnedForSince;
    private static string? _drainExpiredWarnedFor;

    /// <summary>Mark the start of a send (upload + start) to
    /// a printer. Called synchronously by both send paths
    /// (Worker.ExecuteReadyJobsAsync and FarmPoller) around
    /// the cache-check → upload → start region, so the flag
    /// is set the moment the transfer starts — the worker
    /// tick is busy awaiting the upload and cannot refresh
    /// it. Always paired with EndSend in a finally.</summary>
    internal static void BeginSend(string detail)
    {
        if (System.Threading.Interlocked.Increment(ref _sendActiveCount) == 1)
            _sendActiveSinceUtc = DateTime.UtcNow;
        _sendDetail = detail;
        RefreshTransferState();
    }

    internal static void EndSend()
    {
        if (System.Threading.Interlocked.Decrement(ref _sendActiveCount) <= 0)
        {
            _sendActiveCount = 0;
            _sendDetail = null;
        }
        RefreshTransferState();
    }

    private static void RefreshTransferState()
    {
        var send = _sendActiveCount > 0;
        var slicing = _slicingSnapshot;
        AnyTransferring = send || slicing;
        DateTime? since = null;
        if (send) since = _sendActiveSinceUtc;
        if (slicing && (since is null || _slicingSinceUtc < since.Value)) since = _slicingSinceUtc;
        TransferSinceUtc = since;
        TransferDetail = !AnyTransferring ? null
            : send && slicing ? _sendDetail + " and a slice is running"
            : send ? _sendDetail
            : "a slice is running";
    }

    /// <summary>Shared install gate (1806): true while a
    /// file transfer to a printer or a slice is in progress.
    /// A print already running does NOT block. A transfer
    /// held past StaleTransferAfter is treated as stuck: the
    /// gate opens and a loud warning is logged (once per
    /// transfer) instead of blocking the update forever.</summary>
    public static bool UpdateInstallBlocked(out string? reason)
    {
        reason = null;
        // Live re-probe: tick snapshot can go stale if tick wedged/abandoned.
        if (SliceAliveProbe is not null)
        {
            bool alive; try { alive = SliceAliveProbe(); } catch { alive = _slicingSnapshot; }
            if (alive != _slicingSnapshot)
            {
                _slicingSnapshot = alive;
                _slicingSinceUtc = alive ? DateTime.UtcNow : DateTime.MinValue;
                RefreshTransferState();
            }
        }
        if (!AnyTransferring) return false;
        if (UpdatePreempting && DrainExpired(BridgeUpdateNotifier.InstallWantedSinceUtc, DateTime.UtcNow))
        {
            if (_drainExpiredWarnedFor != BridgeUpdateNotifier.PendingVersion)
            {
                _drainExpiredWarnedFor = BridgeUpdateNotifier.PendingVersion;
                Program.Log($"[update] Drain bound ({UpdateDrainBound.TotalMinutes:0} min) reached with {TransferDetail ?? "work"} still in flight — installing anyway; slice queue resumes after the switch.");
            }
            return false;
        }
        if (TransferBlocksInstall(_sendActiveCount > 0, _slicingSnapshot, TransferSinceUtc, DateTime.UtcNow, out reason))
            return true;
        // Not blocked only because the transfer is stale —
        // say so loudly, once per transfer, so a wedged
        // flag is visible in the log instead of silent.
        if (_staleTransferWarnedForSince != TransferSinceUtc)
        {
            _staleTransferWarnedForSince = TransferSinceUtc;
            Program.Log($"[update] Transfer has been active since {TransferSinceUtc:O} (over {StaleTransferAfter.TotalMinutes} min) — treating it as stuck; the update will proceed.");
        }
        return false;
    }

    /// <summary>Pure core of the install gate, harness-tested:
    /// blocked while a send or a slice is active and fresh;
    /// open when nothing is active, or when the active
    /// transfer is older than StaleTransferAfter (stuck).</summary>
    internal static bool TransferBlocksInstall(bool sendActive, bool slicingActive, DateTime? activeSinceUtc, DateTime nowUtc, out string? reason)
    {
        reason = null;
        if (!sendActive && !slicingActive) return false;
        if (activeSinceUtc is not null && nowUtc - activeSinceUtc.Value > StaleTransferAfter) return false;
        reason = sendActive && slicingActive ? "a file upload to a printer and a slice are in progress"
            : sendActive ? "a file upload to a printer is in progress"
            : "a slice is running";
        return true;
    }

    /// <summary>Bounded wait for the transfer gate to clear.
    /// Polls every pollInterval until clear or maxWait
    /// elapses. The auto-update timer path uses this (its
    /// next fire is 24h away, so returning at once would
    /// defer the install a day); the per-cycle notifier
    /// instead re-evaluates every status cycle and never
    /// blocks the poll loop. Never throws.</summary>
    internal static async Task<bool> WaitForTransferClearAsync(TimeSpan maxWait, TimeSpan pollInterval)
    {
        try
        {
            var deadline = DateTime.UtcNow + maxWait;
            while (UpdateInstallBlocked(out _))
            {
                if (DateTime.UtcNow >= deadline) return false;
                await Task.Delay(pollInterval);
            }
            return true;
        }
        catch (Exception ex)
        {
            Program.Log($"[update] Transfer wait failed ({ex.Message}); proceeding without waiting.");
            return true;
        }
    }

    private BridgeConfig _cfg;
    private readonly PrinterRegistry _printers;
    private readonly DashboardClient _dashboard;
    private readonly FarmPoller _farmPoller;
    private readonly IpReconciler _ipReconciler;
    private readonly NetworkDiscovery _networkDiscovery;
    private readonly LastKnownStateStore _lastKnownStore;
    private readonly OfflineAlertTracker _offlineAlertTracker;
    private readonly OfflineReasonClassifier _offlineReasonClassifier;
    private readonly DailyFarmSummary _dailySummary;
    // NETWORK DISCOVERY (2026.1207.1648, §F.18): cadence
    // state for the listener tick (every 5 min) and the
    // classifier tick (every 5 min), plus the startup scan
    // (once, fire-and-forget, on the first tick).
    private DateTime _lastListenerTickUtc = DateTime.MinValue;
    private DateTime _lastReasonTickUtc = DateTime.MinValue;
    // BRIDGE V2a (2026.1207): the offline-first queue, the
    // spool tracker, the print-hours store, the batch plan
    // store, the plate cache, and the targeted-recovery
    // state. Built in the ctor and wired into the pollers
    // below. _lastDiskSnapshot rides every status push;
    // _everLivePrinters is the recovery gate (a printer
    // that was never live this run has no connection to
    // restart).
    private readonly OfflineQueue _offlineQueue;
    private readonly SpoolTracker _spoolTracker;
    private readonly SpoolmanClient _spoolman;
    private readonly PrintHoursStore _printHours;
    private readonly BatchPlanStore _batchPlans;
    private readonly PlateCache _plateCache;
    private readonly TargetedRecovery _targetedRecovery;
    private readonly HashSet<string> _everLivePrinters = new(StringComparer.OrdinalIgnoreCase);
    // BRIDGE V2b (§F.42/§F.45/§F.44): Wi-Fi signal observations
    // (SSDP DevSignal, noted per tick), the timelapse attach
    // record (which files were already attached, per printer),
    // and the last maintenance-report time per printer (once a
    // day each).
    private readonly WifiSignalStore _wifiSignals = new();
    private readonly TimelapseAttachStore _timelapseAttaches;
    private readonly Dictionary<string, DateTime> _lastMaintenanceReportUtc = new(StringComparer.OrdinalIgnoreCase);
    private DiskSnapshot? _lastDiskSnapshot;
    private DateTime _lastDiskWatchUtc = DateTime.MinValue;
    private DateTime _lastDiskCleanUtc = DateTime.MinValue;
    private DateTime _lastDiskReportUtc = DateTime.MinValue;
    private bool _startupScanDone;
    // NETWORK DISCOVERY (2026.1207.1648, §F.18): the latest
    // status set, for the discovery's StatusesProvider (the
    // scan checks it before probing or moving a printer).
    private IReadOnlyDictionary<string, PrinterStatus> _lastStatuses = new Dictionary<string, PrinterStatus>();
    /// <summary>DIAGNOSTICS BUNDLE (2026.1207.1648, §F.22):
    /// the last tick's printer statuses, for the tray's
    /// diagnostics bundle (the tray holds no Worker
    /// reference). Updated whenever _lastStatuses is.</summary>
    public static IReadOnlyList<PrinterStatus> LastStatusesSnapshot { get; private set; } = Array.Empty<PrinterStatus>();

    /// <summary>TRAY QUICK ACTIONS (Bridge V2b, §F.43): the
    /// tray's route to the current prints and their
    /// pause/resume/cancel — thin pass-throughs to the
    /// FarmPoller, which owns the live-state guards and the
    /// job reports. The tray confirms each action first; the
    /// methods themselves never throw.</summary>
    public IReadOnlyList<(FarmJob Job, IPrinterAdapter Adapter)> ActivePrintingJobs() => _farmPoller.ActivePrintingJobs();
    public Task<(bool Ok, string Reason)> PauseCurrentPrintAsync(string printerName, CancellationToken ct) =>
        _farmPoller.PauseCurrentPrintAsync(printerName, ct);
    public Task<(bool Ok, string Reason)> ResumeCurrentPrintAsync(string printerName, CancellationToken ct) =>
        _farmPoller.ResumeCurrentPrintAsync(printerName, ct);
    public Task<(bool Ok, string Reason)> CancelCurrentPrintAsync(string printerName, string reason, CancellationToken ct) =>
        _farmPoller.CancelCurrentPrintAsync(printerName, reason, ct);
    private SlicePoller _slicePoller;
    private SliceService? _sliceService;
    private bool _sliceServiceStarted;
    // LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
    // §LIVE-FEED): the per-printer MJPEG relay served by the
    // slice-service listener (port 8092). Sources resolve from
    // the live adapter set by normalized serial key; the relay
    // never sees a URL or credential in a log line. Owned by
    // the Worker, not the listener, so a config reload that
    // rebuilds the listener keeps in-flight live views running.
    private readonly CameraRelay _cameraRelay;
    private ThermalPrintPoller _thermalPrintPoller;
    private readonly BlenderPoller _blenderPoller;
    private readonly LithophanePoller _lithophanePoller;
    private readonly OcrPoller _ocrPoller;
    private readonly AiChatPoller _aiChatPoller;
    private readonly DevRunScriptPoller _devRunScriptPoller;
    // BRIDGE-CONFIG HEALTH (2026.1109.2139): error
    // reporting, machine-config sync, and self-test.
    private readonly ErrorReporter _errorReporter;
    private readonly MachineConfigSync _machineConfigSync;
    private readonly BridgeScriptsSync _bridgeScriptsSync;
    private readonly SelfTestRunner _selfTest;
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    // 2026.1112.2143-printer-access-codes — when this bridge
    // last asked the dashboard for a printer's LAN access
    // code, per serial. One ask per printer per 15 minutes:
    // a missing code is a dashboard-field edit away, not a
    // reason to hammer the endpoint on every 30-second tick.
    private readonly Dictionary<string, DateTime> _lastAccessCodeRequest = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1129.1777-access-code-persist — adopted codes
    // awaiting their first proof, by normalized serial. An
    // adopted code is persisted to the DPAPI-protected local
    // config ONLY after it authenticates (a live MQTT report
    // arrives with it); until then it lives in memory only,
    // so a never-proven code can never overwrite the last
    // proven disk code.
    private readonly HashSet<string> _pendingCodePersist = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1129.1777 STALL RESILIENCE (Nov 29 17:39 timeline:
    // the bridge stayed alive on heartbeat for 87 minutes
    // while the printer poll loop went quiet) — last status
    // attempt per printer, by name. Stamped when a printer's
    // GetStatusAsync attempt STARTS, so a cycle that never
    // attempts a printer is visible instead of silent. The
    // heartbeat is a different section of the same tick and
    // is NOT proof polling is running.
    private readonly Dictionary<string, DateTime> _lastPollAttemptUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastStallWarningUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pollAttemptGate = new();
    // 2026.1204.1795-watchdog — poll-loop health tracking.
    // The Worker stamps one snapshot per completed tick into
    // bridge-health.json (BridgeHealth), so the external
    // watchdog can tell "loop alive but no work" from "loop
    // dead" from "bridge down". Each section stamps ONLY when
    // it completes: a section that throws leaves its stamp
    // stale, which is exactly the signal the watchdog reads.
    private readonly BridgeHealthSnapshot _health = new();
    // Last seen print progress per printer, by name: the
    // progress value + when it last CHANGED. A printing
    // printer whose progress moved recently is actively
    // progressing, and the watchdog is more patient then.
    private readonly Dictionary<string, (double Progress, DateTime ChangedUtc)> _lastProgressByPrinter = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1129.1777 STALL RESILIENCE — whether the
    // all-Bambu-deferred warning below has already fired for
    // the current episode, so standing aside logs once per
    // episode instead of once per machine-config fetch.
    private bool _allDeferredWarned;
    // 2026.1129.1777-access-code-persist — dashboard codes
    // this bridge PROVED wrong (the printer refused one with
    // NotAuthorized while the local config code worked), by
    // normalized serial. A blocklisted value is never
    // re-adopted, across restarts; a CHANGED dashboard value
    // is adopted normally. Loaded from bridge-config.json at
    // construction; every addition is saved back at once.
    private readonly Dictionary<string, string> _rejectedDashboardCodes = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1129.1777-access-code-persist — the registry
    // Reload generation the access-code tick last saw. A
    // Reload since then (move / re-scan / second-address
    // sync) makes the next tick force-eligible, bypassing
    // the 15-minute throttle for that tick.
    private long _lastSeenReloadGeneration;
    // 2026.1129.1777-access-code-persist — verify ids already
    // tested this run. A request is tested ONCE per run: a failed
    // report POST is logged, never retried by re-testing the
    // same candidate — the dashboard expires the request after
    // 15 minutes, and a fresh verify_id is queued when the
    // owner re-saves the form (the dashboard re-queues, the
    // bridge never does). Codes may ROTATE on the printer
    // (Marlena, Nov 29 17:32: codes look like they regenerate),
    // so the bridge must never hammer a printer with a
    // rejected candidate in a loop.
    private readonly HashSet<string> _verifyConsumedIds = new(StringComparer.Ordinal);
    // 2026.1129.1777-access-code-persist — local-code fallback
    // attempts already made, keyed "serial|dashboard-code|
    // disk-code". A failed fallback is never re-tested for the
    // same triple: the printer already answered, and retrying
    // the same rejected code in a loop is exactly what a
    // rotating-code printer must never be subjected to. A
    // CHANGED dashboard value (or disk code) is a new triple
    // and is tested normally.
    private readonly HashSet<string> _localFallbackAttempted = new(StringComparer.Ordinal);
    // 2026.1129.1777-access-code-persist — the last
    // access_code_rejected report per serial, by the code
    // value refused. One rejection report per EPISODE
    // (serial + code value): the 15-minute error-report
    // throttle is the ceiling, not the floor, and a printer
    // that stays broken on the same code is not re-reported
    // every 15 minutes. A changed code is a new episode and
    // is reported; adopting a new code clears the entry.
    private readonly Dictionary<string, string> _lastRejectedReport = new(StringComparer.OrdinalIgnoreCase);
    // AMS SLOT LOGGING (2026.1127.1773-optimizations): the last
    // per-printer AMS slot summary logged, so the 30-second status
    // tick logs a line only when a printer's slots CHANGE (a spool
    // swapped, a tray emptied, a printer going silent) instead of
    // repeating the same line every tick.
    private readonly Dictionary<string, string> _lastAmsSummary = new(StringComparer.OrdinalIgnoreCase);
    private bool _firstHeartbeatDone;
    // Phase 2 tick isolation: heartbeat runs on its OWN loop,
    // so these cross threads (heartbeat loop writes, tick reads).
    private volatile bool _heartbeatFailed;
    private volatile bool _heartbeatPostPending;
    // BRIDGE PRIORITY (2026.1111.2142): ownership re-check
    // timer + last applied owned-IP snapshot. The dashboard
    // reassigns ownership when the primary bridge goes
    // offline; the bridge re-fetches machine-config every
    // 2 minutes even when no heartbeat carried a newer
    // machine_config_version, so a takeover is picked up
    // without a restart and without waiting on a heartbeat.
    private DateTime _lastOwnershipRecheckUtc = DateTime.UtcNow;
    private HashSet<string> _ownedSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasOwnedSnapshot;
    // SECOND-ADDRESS FALLBACK (2026.1129.1775): the runtime
    // device-config sync (DeviceConfigSync) and its timer. A
    // second address edited on the dashboard reaches the bridge
    // within 30 minutes, or at once after the first heartbeat
    // (ApplyConfigChangeAsync). Initialized to now so the first
    // sync is the first-heartbeat one, not a loop-tick fetch
    // before the bridge has even said hello.
    private readonly DeviceConfigSync _deviceConfigSync;
    private DateTime _lastDeviceConfigSyncUtc = DateTime.UtcNow;
    // PROMPT RE-SCAN ON MOVE (2026.1206.1801,
    // serial-camera-fix): the last time a forced online
    // re-scan ran because a live report arrived from a new
    // address. The 2-minute floor bounds retries when the
    // move keeps failing verification.
    private DateTime _lastPromptRescanUtc = DateTime.MinValue;
    // MQTT-PUSH WATCHDOG (2026.1109.2140): detects a silent
    // Bambu push feed and actively recovers it (longer-wait
    // pushall, with backoff). Owns the mqtt_push_silent
    // episode state — the 2139 silence watch lives in it
    // now, not here.
    private readonly MqttPushWatchdog _mqttWatchdog;
    private readonly Dictionary<string, ActiveJob> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _terminalReported = new(StringComparer.OrdinalIgnoreCase);
    private List<DashboardJob> _lastPollJobs = new();
    private string _lastPollProblem = "";
    private DateTime _lastPollProblemLog = DateTime.MinValue;
    private DateTime _lastKeyWarning = DateTime.MinValue;

    private sealed record ActiveJob(
        DashboardJob Job,
        IPrinterAdapter Adapter,
        string TempPath,
        DateTime StartedAt,
        bool PrintConfirmed,
        double LastReportedPercent,
        DateTime LastProgressReport,
        DateTime LastSeenOnline);

    public Worker(BridgeConfig cfg, PrinterRegistry printers, DashboardClient dashboard)
    {
        _cfg = cfg;
        _printers = printers;
        _dashboard = dashboard;
        // AUTO-START BUILD: FarmPoller is now the single
        // starter for farm jobs (the bridge/jobs mirror stays
        // forced 'held' and emits no 'ready' — see
        // ExecuteReadyJobsAsync, which is deliberately NOT
        // the farm path). IpReconciler and SlicePoller are
        // the IP-change detection and in-dashboard slicing
        // stages from the same build.
        _errorReporter = new ErrorReporter(dashboard);
        _mqttWatchdog = new MqttPushWatchdog(_errorReporter);
        _farmPoller = new FarmPoller(dashboard, printers, cfg, _errorReporter);
        _ipReconciler = new IpReconciler(dashboard, printers);
        // NETWORK DISCOVERY (2026.1207.1648, §F.18/§F.19/
        // §F.20/§F.21/§F.24): the subnet scan + new-device
        // listener, the offline-alert tracker, the offline-
        // reason classifier, the last-known store, and the
        // daily farm summary. Built here (after the
        // reconciler, which the discovery needs) and wired
        // into the farm poller below.
        _networkDiscovery = new NetworkDiscovery(dashboard, printers, _ipReconciler);
        _lastKnownStore = LastKnownStateStore.ForAppDir(Config.AppDir);
        _offlineAlertTracker = new OfflineAlertTracker();
        _offlineAlertTracker.Seed(_lastKnownStore.LastSeenBySerial());
        _offlineReasonClassifier = new OfflineReasonClassifier();
        _dailySummary = DailyFarmSummary.ForAppDir(Config.AppDir);
        _networkDiscovery.StatusesProvider = () => _lastStatuses;
        _farmPoller.NetworkDiscovery = _networkDiscovery;
        _farmPoller.DailySummary = _dailySummary;
        _bridgeScriptsSync = new BridgeScriptsSync(dashboard);
        // SCRIPT VERSIONS (2026.1116.0211, contract §T.3):
        // the heartbeat slice_machine block reports the
        // scripts version this bridge has applied.
        dashboard.ScriptsVersionProvider = () => _bridgeScriptsSync.LastAppliedScriptsVersion;
        _slicePoller = new SlicePoller(dashboard, cfg, _errorReporter, _bridgeScriptsSync);
        SliceAliveProbe = () => _slicePoller.IsSlicing || (_sliceService?.IsSlicing == true);
        // BRIDGE V2a (2026.1207): the offline-first queue
        // (also the dashboard client's outbox), the spool
        // tracker, the print-hours store, the batch plan
        // store, the plate cache, and the targeted-recovery
        // state. All four stores live beside
        // bridge-config.json; the plate cache lives under
        // the temp dir. The operator-entered starting grams
        // (bridge-config.json spool_start_grams, key
        // "serial:slot") seed the spool tracker — a spool
        // with no recorded starting amount stays unknown,
        // never invented.
        _offlineQueue = OfflineQueue.ForAppDir(Config.AppDir);
        _spoolTracker = SpoolTracker.ForAppDir(Config.AppDir);
        // SPOOLMAN (P3, 2026.1208): config-gated, OFF by
        // default (spoolman_enabled). Built once in the
        // ctor like the spool tracker — a config update
        // does not rebuild it; a restart picks up a
        // changed spoolman_enabled / spoolman_url.
        _spoolman = new SpoolmanClient(cfg.SpoolmanEnabled, cfg.SpoolmanUrl);
        _printHours = PrintHoursStore.ForAppDir(Config.AppDir);
        _batchPlans = BatchPlanStore.ForAppDir(Config.AppDir);
        _plateCache = new PlateCache(Config.TempDir);
        _targetedRecovery = new TargetedRecovery();
        _timelapseAttaches = TimelapseAttachStore.ForAppDir(Config.AppDir);
        _farmPoller.OfflineQueue = _offlineQueue;
        _farmPoller.SpoolTracker = _spoolTracker;
        _farmPoller.Spoolman = _spoolman;
        _farmPoller.PrintHours = _printHours;
        _farmPoller.BatchPlans = _batchPlans;
        _farmPoller.PlateCache = _plateCache;
        _farmPoller.FirstLayer = new FirstLayerStore();
        _farmPoller.TempWatch = new TemperatureWatchStore();
        _farmPoller.TimelapseAttaches = _timelapseAttaches;
        _slicePoller.PlateCache = _plateCache;
        dashboard.Outbox = _offlineQueue;
        foreach (var (key, grams) in cfg.SpoolStartGrams)
        {
            var k = key ?? "";
            var split = k.IndexOf(':');
            if (split <= 0 || grams < 0) continue;
            _spoolTracker.SetStartingGrams(k[..split], k[(split + 1)..], "", "", "", grams, "operator_config", DateTime.UtcNow);
        }
        // LIVE CAMERA FEED (2026.1206.2219-live-feed): the per-printer
        // MJPEG relay served by the slice-service listener (port 8092).
        // Constructed here with the bridge's API key and a source
        // resolver over the live adapter set; the relay starts lazily
        // on the first viewer and stops when the last one leaves.
        _cameraRelay = new CameraRelay(() => _cfg, () => Config.ReadKey(), ResolveCameraSource);
        // BRIDGE SLICE SERVICE (2026.1128.1774): the LAN
        // slice-service listener. Constructed here with the
        // bridge's API key and a live-AMS lookup from the
        // last status poll; started on the worker loop's
        // first tick (below), never in the ctor — the
        // listener binds only once the worker is running.
        _sliceService = new SliceService(cfg, () => Config.ReadKey(), GetLiveAms, _bridgeScriptsSync, _cameraRelay);
        _thermalPrintPoller = new ThermalPrintPoller(dashboard, cfg, _errorReporter);
        // AI FAILURE DETECTION (2026.1206.1807-failure-
        // detection): the watch's collaborators. The decode
        // is System.Drawing JPEG -> luminance grid; the
        // report is the dashboard failure-detection route
        // (a 404 latches the route-missing flag above, like
        // the bed-snapshot route); the pause is the adapters'
        // existing PausePrintAsync (Bambu MQTT, Snapmaker
        // Moonraker — the same switch TryPauseFarmJobAsync
        // uses). The pause delegate is ONLY invoked by
        // FailureWatch when the job payload's
        // failure_detection_auto_pause is true — alerts-only
        // mode never reaches it.
        _failureWatch = new FailureWatch(
            FailureFrame.FromJpeg,
            async (evt, ct2) =>
            {
                var (ok, status) = await _dashboard.ReportFailureDetectionAsync(
                    evt.JobId, evt.PrinterName, evt.PrinterIp, evt.PrinterType,
                    evt.FailureType, evt.Confidence, evt.DetectedUnix, evt.ProgressPercent,
                    evt.SnapshotBase64, evt.SnapshotSource, evt.AutoPaused, ct2);
                if (!ok && status == System.Net.HttpStatusCode.NotFound)
                {
                    _failureDetectionEndpointMissing = true;
                    _failureDetectionEndpointMissingSince = DateTime.UtcNow;
                    Program.Log("Failure detection: dashboard failure-detection route missing (usually a deploy window). Detection reports paused; retry in 10 minutes.");
                }
                return (ok, status);
            },
            async (adapter, ct2) => await FailureWatch.PauseAdapterAsync(adapter, ct2),
            // PAUSE SOURCE (2026.1212.1639-pause-source):
            // the landed auto-pause also reports the job
            // paused, once per episode, with the live
            // HMS / print_error attached by the poller.
            async (jobId, reason, ct2) => await _farmPoller.ReportPausedOnceAsync(
                jobId, PauseSource.FailureDetection, reason, null, ct2),
            async (jpeg, ct2) => await OllamaClient.VisionFailureAsync(jpeg, ct2));
        _machineConfigSync = new MachineConfigSync(dashboard);
        _deviceConfigSync = new DeviceConfigSync(dashboard, printers);
        _selfTest = new SelfTestRunner(dashboard, _errorReporter);
        _blenderPoller = new BlenderPoller(dashboard, cfg, _bridgeScriptsSync);
        _lithophanePoller = new LithophanePoller(dashboard, cfg, _bridgeScriptsSync);
        _ocrPoller = new OcrPoller(dashboard);
        _aiChatPoller = new AiChatPoller(dashboard);
        _devRunScriptPoller = new DevRunScriptPoller(dashboard);
        // 2026.1129.1777-access-code-persist — the rejected-dashboard-code
        // blocklist survives restarts in bridge-config.json; load it now
        // so the first startup fetch already refuses to re-adopt a code
        // the printer proved wrong last run.
        if (cfg.RejectedDashboardCodes is not null)
            foreach (var kv in cfg.RejectedDashboardCodes)
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    _rejectedDashboardCodes[NormSerial(kv.Key)] = kv.Value;
        _lastSeenReloadGeneration = _printers.ReloadGeneration;
    }

    /// <summary>DISK WATCH (Bridge V2a, §F.35): delete
    /// the auto-clean victims under the bridge temp dir —
    /// oldest first, never the plate cache (it manages
    /// itself by LRU), never a file for a live or queued
    /// job (a file whose path names a live farm or slice
    /// job id), never anything written in the last 10
    /// minutes. Returns the deleted paths for the report.
    /// Never throws: a failed enumeration or a file that
    /// cannot be deleted is logged, and the clean simply
    /// deletes less.</summary>
    private List<string> CleanDiskTempFiles(DiskSnapshot snap)
    {
        var deleted = new List<string>();
        try
        {
            var liveIds = new HashSet<string>(_farmPoller.LiveFarmJobIds(), StringComparer.OrdinalIgnoreCase);
            foreach (var id in _slicePoller.RunningSliceJobIds()) liveIds.Add(id);
            var cacheDir = PlateCache.DirForTempDir(Config.TempDir);
            var manifest = PlateCache.ManifestPathForTempDir(Config.TempDir);
            var candidates = new List<(string Path, long Bytes, DateTime ModifiedUtc)>();
            var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(Config.TempDir, "*", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(file);
                if (full.StartsWith(cacheDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full, manifest, StringComparison.OrdinalIgnoreCase))
                    continue; // the plate cache manages itself
                var info = new FileInfo(full);
                var modified = info.LastWriteTimeUtc;
                candidates.Add((full, info.Length, modified));
                if (modified >= DateTime.UtcNow - TimeSpan.FromMinutes(10)
                    || liveIds.Any(id => full.Contains(id, StringComparison.OrdinalIgnoreCase)))
                    protectedPaths.Add(full);
            }
            foreach (var (path, _) in DiskWatch.PickCleanVictims(candidates, protectedPaths, snap.FreeBytes))
            {
                try { File.Delete(path); deleted.Add(path); }
                catch { /* a file that cannot be deleted stays; the next clean retries */ }
            }
        }
        catch (Exception ex)
        {
            Program.Log($"[disk] Auto-clean failed ({ex.Message}); nothing was deleted by this pass.");
        }
        return deleted;
    }


    /// <summary>2026.1129.1777-access-code-persist — the
    /// dashboard's serial key form (CONTRACT.md §R / diagnosis
    /// §1: norm_serial is lowercase + trimmed). Blocklist and
    /// pending-persist sets are keyed by this form.</summary>
    private static string NormSerial(string? serial) => (serial ?? "").Trim().ToLowerInvariant();

    /// <summary>MULTI-BRIDGE (2026.1108): the live slice state
    /// the heartbeat/status slice_machine block reports —
    /// "busy" while either front-end has a slice running
    /// (the dashboard poller or the LAN slice service),
    /// else "idle" — so the dashboard knows this machine
    /// is free to take the next slice job.</summary>
    private string SliceStatus() => _slicePoller.IsSlicing || (_sliceService?.IsSlicing == true) ? "busy" : "idle";

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): the
    /// live AMS state for a printer by name, from the last
    /// status poll — the slice service's suggest-map
    /// endpoint reads it. Null when the printer has never
    /// reported (or the name is unknown); the caller then
    /// says so instead of guessing.</summary>
    private AmsState? GetLiveAms(string printerName)
    {
        foreach (var status in _lastStatuses.Values)
            if (string.Equals(status.Name, printerName, StringComparison.OrdinalIgnoreCase))
                return status.Ams;
        return null;
    }

    // Phase 2 tick isolation helpers: every tick section goes
    // through Sections (single-flight, cancel+abandon budget).
    // 2026.1212.1536: stamp LastTickUtc per section (start
    // and finish) so a long status block never reads as a
    // dead tick / stale watchdog stamp.
    private async Task<bool> Sec(string name, Func<CancellationToken, Task> work,
        int cancelSec, int abandonSec, CancellationToken ct)
    {
        // (G) LastTickUtc stamps ONLY on section success.
        // Stamping at start/finally masked a wedged or
        // abandoned section as a healthy tick forever.
        var ok = await Sections.RunAsync(name, work, TimeSpan.FromSeconds(cancelSec),
            TimeSpan.FromSeconds(abandonSec), ct);
        if (ok) _health.LastTickUtc = DateTime.UtcNow;
        return ok;
    }

    private async Task<T> Sec<T>(string name, Func<CancellationToken, Task<T>> work,
        int cancelSec, int abandonSec, CancellationToken ct, T fallback)
    {
        var r = await Sections.RunAsync(name, work, TimeSpan.FromSeconds(cancelSec),
            TimeSpan.FromSeconds(abandonSec), ct, fallback);
        if (r.Ok) _health.LastTickUtc = DateTime.UtcNow;
        return r.Value ?? fallback;
    }

    /// <summary>Heartbeat on its own loop (Phase 2): a wedged
    /// tick section can never again freeze the heartbeat (the
    /// Dec 11 shape: heartbeat succeeded once, post-steps never
    /// ran, _heartbeatPostPending blocked every later heartbeat).
    /// Post-steps (self-test/config) still run in the tick when
    /// _heartbeatPostPending is set; only the heartbeat itself
    /// is independent. Bounded 10s/12s per send.</summary>
    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var lastSent = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_dashboard.HasKey &&
                    DateTime.UtcNow - lastSent >= TimeSpan.FromSeconds(Math.Max(10, _cfg.HeartbeatIntervalSeconds)))
                {
                    lastSent = DateTime.UtcNow;
                    var ok = await Sec("heartbeat",
                        token => _dashboard.HeartbeatAsync(token, SliceStatus()),
                        10, 12, ct, false);
                    if (ok) { _health.LastHeartbeatUtc = DateTime.UtcNow; _heartbeatPostPending = true; try { BridgeHealth.Write(_health); } catch { } } // health file must not wait for tick end (tick can exceed 6min)
                    else _heartbeatFailed = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _heartbeatFailed = true; Program.Log($"[heartbeat] loop error ({ex.Message}); retrying."); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// fetch + apply the dashboard-held machine config,
    /// auto-configure slicers from it, then self-test.
    /// Runs on startup (after the first successful
    /// heartbeat) and when the machine config version
    /// changes. Each step logs and never throws — a
    /// failed fetch leaves the local config in place.</summary>
    private async Task ApplyConfigChangeAsync(CancellationToken ct)
    {
        // BRIDGE SCRIPT PULL (2026.1116.0210, contract §T):
        // fetch the dashboard-hosted helper scripts first,
        // so a wiped tools/ folder is healed before the
        // self-test and before any slice/blender/lithophane
        // job needs them. A failed fetch keeps the local
        // scripts and logs the reason; it never blocks the
        // config sync below.
        await _bridgeScriptsSync.SyncAsync(ct);
        var updated = await _machineConfigSync.FetchAndApplyAsync(ct);
        if (updated is not null) ApplyUpdatedConfig(updated);
        // SECOND-ADDRESS FALLBACK (2026.1129.1775): the first
        // heartbeat (and every machine-config version bump)
        // also pulls the device config for second addresses —
        // a fresh second address arrives at startup instead of
        // waiting for the 30-minute timer below.
        await Sec("config:second-addresses", token => _deviceConfigSync.SyncSecondAddressesAsync(token), 20, 25, ct);
        // BRIDGE PRIORITY (2026.1111.2142): apply ownership
        // BEFORE the self-test, so a newly deferred printer
        // already reports its checks as "skip" in this run.
        ApplyOwnership();
        var afterSetup = await SlicerSetup.EnsureSlicersConfiguredAsync(_errorReporter, ct);
        if (afterSetup is not null) ApplyUpdatedConfig(afterSetup);
        await _selfTest.RunAsync(_cfg, _printers.All, _startedUtc, ct, _sliceService, _machineConfigSync.RecordedPrinters, _networkDiscovery);
    }

    /// <summary>BRIDGE PRIORITY (2026.1111.2142): push the
    /// dashboard-assigned ownership (MachineConfigSync,
    /// from owned_printers) onto the Bambu adapters'
    /// Deferred flags. Flipping a flag takes effect on
    /// the next status poll with no restart: a printer
    /// that becomes owned connects normally; one that
    /// stops being owned stops connecting. Returns true
    /// when any printer's ownership flipped, so the
    /// caller can re-run the self-test (deferred checks
    /// change from pass/fail to skip, or back). Only
    /// ownership flips are logged — a steady state costs
    /// no log line per fetch. Non-Bambu adapters have no
    /// MQTT session to defer, so they are untouched.</summary>
    private bool ApplyOwnership()
    {
        var changed = false;
        foreach (var adapter in _printers.All)
        {
            if (adapter is not C3DBridge.Printers.BambuAdapter bambu) continue;
            // IP AUTO-FIX (2026.1130.1780, §F.17): a printer is
            // owned when EITHER its configured address or its
            // live-verified address is in the owned set. The
            // dashboard's owned list comes from the live farm
            // merge, so it converges on the new address first —
            // checking the configured address only would defer
            // a moved printer (no MQTT, no live reports) for
            // exactly the outage this build fixes. The live
            // address is serial-verified, so it never owns a
            // stranger.
            var owned = _machineConfigSync.IsOwned(bambu.Ip) ||
                (bambu.LiveIp is not null && _machineConfigSync.IsOwned(bambu.LiveIp));
            var wasDeferred = bambu.Deferred;
            bambu.Deferred = !owned;
            if (wasDeferred == bambu.Deferred) continue;
            changed = true;
            Program.Log(owned
                ? $"[machine-config] Printer '{bambu.Name}' ({bambu.Ip}) is now owned by this bridge — MQTT connects normally."
                : $"[machine-config] Printer '{bambu.Name}' ({bambu.Ip}) is deferred to the dashboard-assigned owner — this bridge will not connect to its MQTT broker.");
        }
        // Snapshot the owned set so a later fetch can tell
        // whether ownership moved even when no adapter flag
        // flipped (e.g. a printer was added to the config).
        var current = _machineConfigSync.HasOwnedList
            ? new HashSet<string>(_machineConfigSync.OwnedPrinterIps, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_hasOwnedSnapshot || !current.SetEquals(_ownedSnapshot))
        {
            if (_hasOwnedSnapshot && !changed)
                Program.Log("[machine-config] Owned-printer list changed (no adapter flag flipped).");
            _ownedSnapshot = current;
            _hasOwnedSnapshot = true;
        }
        // 2026.1129.1777 STALL RESILIENCE — a bridge with ALL
        // Bambu printers deferred is standing aside entirely:
        // no MQTT attempts, no code adoption, no watchdog
        // recovery — while the heartbeat keeps going, so the
        // process looks alive. Log that once per episode so
        // the silence is visible instead of silent. (Nov 29
        // 17:39 timeline: 87 minutes with zero pushes or
        // adoptions and a live heartbeat fits this state.)
        var bambus = _printers.All.OfType<C3DBridge.Printers.BambuAdapter>().ToList();
        if (bambus.Count > 0 && bambus.All(b => b.Deferred))
        {
            if (!_allDeferredWarned)
            {
                _allDeferredWarned = true;
                Program.Log("[machine-config] WARNING: all Bambu printers are deferred to the dashboard-assigned owner — this bridge is standing aside: no MQTT, no code adoption, no watchdog recovery for any Bambu printer. If this is wrong, check Settings > LAN bridge priority / owned_printers on the dashboard.");
            }
        }
        else
        {
            _allDeferredWarned = false;
        }
        return changed;
    }

    /// <summary>BRIDGE PRIORITY (2026.1111.2142): the
    /// timer re-check — re-fetch machine-config on the
    /// ownership timer, apply any new ownership, and
    /// re-run the self-test ONLY when ownership flipped
    /// (a self-test every 2 minutes would keep spawning
    /// slicer exes). A version bump still flows through
    /// CheckMachineConfigVersionAsync's full path; this
    /// is the backstop for an ownership change that
    /// arrives with no heartbeat to carry the new
    /// version. Never throws: a failed fetch keeps the
    /// last known ownership, and the next tick retries.</summary>
    private async Task RefreshOwnershipAsync(CancellationToken ct)
    {
        var updated = await _machineConfigSync.FetchAndApplyAsync(ct);
        if (updated is not null) ApplyUpdatedConfig(updated);
        if (ApplyOwnership())
        {
            Program.Log("[machine-config] Printer ownership changed; running the bridge self-test.");
            await _selfTest.RunAsync(_cfg, _printers.All, _startedUtc, ct, _sliceService, _machineConfigSync.RecordedPrinters, _networkDiscovery);
        }
        // SCRIPT VERSIONS (2026.1116.0211, contract §T.3):
        // the 2-minute recheck is the backstop for a
        // scripts version that arrived with no heartbeat
        // to carry it — the fetch above already recorded
        // the version, so this syncs when it is newer.
        await Sec("config:scripts-version", token => CheckScriptsVersionAsync(token), 20, 25, ct);
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// swap in a config that MachineConfigSync or
    /// SlicerSetup changed on disk: the dashboard client
    /// (heartbeat slice_machine block), a fresh SlicePoller
    /// (slicer paths are read at slice start), and — when
    /// the local printer list was empty and the fetched
    /// config supplied printers — the registry. A slice
    /// already running keeps its poller (and its paths)
    /// until it finishes; the new paths apply to the next
    /// slice.</summary>
    private void ApplyUpdatedConfig(BridgeConfig cfg)
    {
        _cfg = cfg;
        _dashboard.UpdateConfig(cfg);
        if (!_slicePoller.IsSlicing)
            _slicePoller = new SlicePoller(_dashboard, cfg, _errorReporter, _bridgeScriptsSync);
        else
            Program.Log("Slicer paths updated on disk while a slice is running; the running slice keeps its configuration and the new paths apply to the next slice.");
        // BRIDGE SLICE SERVICE (2026.1128.1774): the same
        // rule as the poller — rebuild the service only
        // when it is not slicing. A rebuild stops the old
        // listener and starts a fresh one on the new
        // config (port/bind/enabled); a running service
        // slice keeps its configuration until it finishes.
        if (_sliceService is not null && !_sliceService.IsSlicing)
        {
            _sliceService.Stop();
            _sliceService = new SliceService(cfg, () => Config.ReadKey(), GetLiveAms, _bridgeScriptsSync, _cameraRelay);
            if (_sliceServiceStarted)
                _sliceService.Start();
        }
        else if (_sliceService is not null)
            Program.Log("Slice service config updated while a service slice is running; the running slice keeps its configuration and the new settings apply to the next slice.");
        // THERMAL LABEL PRINTING (2026.1114.2145): the thermal
        // printer name comes from this config, so a fresh
        // poller picks it up. No in-flight print is lost by
        // the swap: PollAsync awaits each print before it
        // returns, so there is never a print running across
        // a config change.
        _thermalPrintPoller = new ThermalPrintPoller(_dashboard, cfg, _errorReporter);
        if (_printers.All.Count == 0 && cfg.Printers.Count > 0)
        {
            _printers.Reload(cfg.Printers);
            Program.Log($"Machine config supplied {cfg.Printers.Count} printer(s); the registry was rebuilt from the fetched config.");
        }
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// when a heartbeat/status response carried a
    /// machine_config_version higher than the version
    /// last applied, fetch and apply the new config
    /// (plus slicer auto-configure + self-test). A
    /// no-op when nothing new was seen.</summary>
    private async Task CheckMachineConfigVersionAsync(CancellationToken ct)
    {
        if (!_dashboard.HasMachineId) return;
        var seen = _dashboard.MachineConfigVersionSeen;
        if (seen <= 0 || seen <= _machineConfigSync.LastAppliedVersion) return;
        Program.Log($"[machine-config] Dashboard reports machine_config_version {seen} (last applied {_machineConfigSync.LastAppliedVersion}); fetching the new config.");
        await Sec("config:apply-change", token => ApplyConfigChangeAsync(token), 90, 100, ct);
    }

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): when a heartbeat/status response carried a
    /// scripts_version higher than the version last
    /// applied, sync the helper scripts now — the bridge
    /// picks a script update up within about a minute of
    /// the dashboard change, with no restart and no job
    /// needed. Lightweight on purpose: a scripts sync
    /// only, never a config apply or a self-test. A
    /// no-op when nothing new was seen.</summary>
    private async Task CheckScriptsVersionAsync(CancellationToken ct)
    {
        if (!_dashboard.HasMachineId) return;
        var seen = _dashboard.ScriptsVersionSeen;
        if (seen <= 0 || seen <= _bridgeScriptsSync.LastAppliedScriptsVersion) return;
        Program.Log($"[bridge-scripts] Dashboard reports scripts_version {seen} (applied {_bridgeScriptsSync.LastAppliedScriptsVersion}); fetching the update.");
        await _bridgeScriptsSync.SyncAsync(ct);
    }

    // 2026.1112.2143-printer-access-codes — ask the dashboard
    // for one Bambu printer's LAN access code and adopt it in
    // memory when the dashboard has one that differs from the
    // adapter's current code. Returns (adopted, hasCode,
    // asked, blocked): asked is false when the 15-minute throttle
    // skipped the fetch entirely, so the caller reports
    // nothing on a throttled tick — a missing code is
    // reported once per fetch, not once per 30-second tick;
    // blocked is true when the dashboard served a code this
    // printer already proved wrong (2026.1129.1777 blocklist)
    // and it was refused without adopting.
    // A fetched code is NEVER logged. Since
    // 2026.1129.1777-access-code-persist it IS written to the
    // local config — but only after it first authenticates
    // (PersistProvenAdoptedCodes, on the status tick); until
    // then it lives in the adapter's memory only, and an
    // adoption marks its serial pending-persist. When force is
    // false, at most one ask per printer per 15 minutes (the
    // startup sync forces the first ask; a Reload since the
    // last tick forces the next one — see
    // RequestAccessCodesAsync). A failed fetch returns (false,
    // false, true, false) and logs only the reason, never a
    // code value.
    private async Task<(bool Adopted, bool HasCode, bool Asked, bool Blocked)> FetchAndAdoptAccessCodeAsync(C3DBridge.Printers.BambuAdapter bambu, bool force, CancellationToken ct)
    {
        var serial = bambu.SerialKey;
        if (string.IsNullOrWhiteSpace(serial)) return (false, false, false, false);
        if (!force)
        {
            if (_lastAccessCodeRequest.TryGetValue(serial, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(15))
                return (false, false, false, false);
        }
        _lastAccessCodeRequest[serial] = DateTime.UtcNow;
        var (ok, _, hasCode, code, problem) = await _dashboard.GetPrinterAccessCodeAsync(serial, ct);
        if (!ok)
        {
            Program.Log($"[access-code] Could not fetch the dashboard code for '{bambu.Name}' (serial {serial}): {problem}");
            return (false, false, true, false);
        }
        if (!hasCode) return (false, false, true, false);
        if (string.Equals(code, bambu.CurrentAccessCode, StringComparison.Ordinal)) return (false, true, true, false);
        // 2026.1129.1777-access-code-persist — the dashboard
        // served the exact value this printer already refused
        // while the local code worked: never re-adopt it, across
        // restarts. A CHANGED value (different from the mapped
        // one) falls through and is adopted normally.
        if (_rejectedDashboardCodes.TryGetValue(NormSerial(serial), out var blockedCode)
            && string.Equals(code, blockedCode, StringComparison.Ordinal))
        {
            Program.Log($"[access-code] The dashboard code for '{bambu.Name}' (serial {serial}) was already proved wrong by this printer and is blocklisted; not re-adopting it. The bridge keeps using its local code.");
            return (false, true, true, true);
        }
        bambu.UpdateAccessCode(code);
        _pendingCodePersist.Add(NormSerial(serial));
        // A new code is a new episode: a rejection of the old
        // code must not suppress the report for this one.
        _lastRejectedReport.Remove(NormSerial(serial));
        Program.Log($"[access-code] Adopted the dashboard-stored LAN access code for '{bambu.Name}' (serial {serial}); the bridge will connect with it on the next poll. The code is kept in memory until it first authenticates, then persisted to the local config as the last proven code.");
        return (true, true, true, false);
    }

    /// <summary>2026.1129.1777-access-code-persist (+ Nov 29
    /// 17:32 rotation note) — report access_code_rejected at
    /// most ONCE per episode, where an episode is (serial,
    /// refused code value). A printer that stays broken on
    /// the same code is not re-reported every 15 minutes: the
    /// 15-minute error-report throttle is the ceiling, not
    /// the floor. A changed code is a new episode and is
    /// reported (FetchAndAdopt clears the entry when it
    /// adopts a new value). Never logs a code value.</summary>
    private async Task ReportAccessCodeRejectedOnceAsync(C3DBridge.Printers.BambuAdapter bambu, string message, string detail, CancellationToken ct)
    {
        var serial = NormSerial(bambu.SerialKey);
        var code = bambu.CurrentAccessCode;
        if (_lastRejectedReport.TryGetValue(serial, out var lastCode)
            && string.Equals(lastCode, code, StringComparison.Ordinal))
            return;
        _lastRejectedReport[serial] = code;
        await _errorReporter.ReportAsync("access_code_rejected", "error", "printer", message, detail, "", "", ct);
    }

    /// <summary>2026.1129.1777-access-code-persist — persist
    /// every adopted code that has now PROVEN itself, to the
    /// DPAPI-protected local config via the existing
    /// Config.Save() path (which DPAPI-protects non-empty
    /// codes on save; Config.Load unprotects on load). Proof
    /// is a live MQTT report with the adopted code: a status
    /// other than offline with verdict "ok" means
    /// GetStatusAsync returned a live report, which requires
    /// the MQTT login with the current code to have
    /// succeeded. An offline printer has proven nothing —
    /// its adopted code stays in memory only, so it can never
    /// overwrite the last proven disk code. A code already on
    /// disk (equal to the adapter's) clears its pending mark
    /// without a write. Runs on the status tick, after
    /// RequestAccessCodesAsync. Never throws: a save failure
    /// is logged and the serial stays pending for the next
    /// tick. Never logs a code value.</summary>
    private void PersistProvenAdoptedCodes(Dictionary<string, PrinterStatus> statuses)
    {
        if (_pendingCodePersist.Count == 0) return;
        foreach (var adapter in _printers.All)
        {
            if (adapter is not C3DBridge.Printers.BambuAdapter bambu) continue;
            var serial = NormSerial(bambu.SerialKey);
            if (!_pendingCodePersist.Contains(serial)) continue;
            if (!statuses.TryGetValue(bambu.Name, out var st)) continue;
            if (string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(st.AccessCodeStatus, "ok", StringComparison.OrdinalIgnoreCase)) continue;
            var code = bambu.CurrentAccessCode;
            if (string.IsNullOrEmpty(code)) { _pendingCodePersist.Remove(serial); continue; }
            try
            {
                var (loaded, error) = Config.Load();
                if (loaded is null)
                {
                    Program.Log($"[access-code] Could not persist the proven code for '{bambu.Name}': {error}");
                    continue;
                }
                var printers = loaded.Printers.ToList();
                var idx = printers.FindIndex(p => string.Equals(p.Name, bambu.Name, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) idx = printers.FindIndex(p => string.Equals(NormSerial(p.Serial), serial, StringComparison.Ordinal));
                if (idx < 0) continue;
                if (string.Equals(printers[idx].AccessCode, code, StringComparison.Ordinal))
                {
                    _pendingCodePersist.Remove(serial);
                    continue;
                }
                printers[idx] = printers[idx] with { AccessCode = code };
                Config.Save(loaded with { Printers = printers });
                _pendingCodePersist.Remove(serial);
                Program.Log($"[access-code] The adopted code for '{bambu.Name}' authenticated, so it is now persisted to the local config as the last proven code.");
            }
            catch (Exception ex)
            {
                Program.Log($"[access-code] Could not persist the proven code for '{bambu.Name}': {ex.Message}");
            }
        }
    }

    /// <summary>2026.1129.1777-access-code-persist — break the
    /// one-way-adoption brick loop (diagnosis §7 item 5 /
    /// contract §R.3): when the printer refused the dashboard
    /// code (verdict "rejected") and the LOCAL config still
    /// holds a different code, try the local code ONCE with
    /// BambuAdapter.TryIdentifyAsync. When it works, keep
    /// using it, report error_code access_code_local_works
    /// (source printer) so the dashboard flags its stored
    /// value as wrong, and blocklist the rejected dashboard
    /// value (serial -&gt; code in bridge-config.json) so the
    /// same value is never re-adopted across restarts. A
    /// CHANGED dashboard value is adopted normally on the
    /// next fetch. Returns true when the fallback happened.
    /// Never throws (a test failure is a plain false) and
    /// never logs a code value.</summary>
    private async Task<bool> TryLocalCodeFallbackAsync(C3DBridge.Printers.BambuAdapter bambu, CancellationToken ct)
    {
        var serial = NormSerial(bambu.SerialKey);
        if (string.IsNullOrWhiteSpace(serial)) return false;
        var dashboardCode = bambu.CurrentAccessCode;
        if (string.IsNullOrEmpty(dashboardCode)) return false;
        string? diskCode;
        try
        {
            var (loaded, _) = Config.Load();
            var row = loaded?.Printers.FirstOrDefault(p => string.Equals(p.Name, bambu.Name, StringComparison.OrdinalIgnoreCase))
                ?? loaded?.Printers.FirstOrDefault(p => string.Equals(NormSerial(p.Serial), serial, StringComparison.Ordinal));
            diskCode = row?.AccessCode;
        }
        catch (Exception ex)
        {
            Program.Log($"[access-code] Local-code fallback for '{bambu.Name}' could not read the local config: {ex.Message}");
            return false;
        }
        if (string.IsNullOrWhiteSpace(diskCode)) return false;
        if (string.Equals(diskCode, dashboardCode, StringComparison.Ordinal)) return false;
        // 2026.1129.1777-access-code-persist (+ Nov 29 17:32
        // rotation note) — a failed fallback is never re-tested
        // for the same (serial, dashboard code, disk code)
        // triple. The printer already answered; retrying the
        // same rejected code every 15 minutes is a loop, and a
        // rotating code makes it worse. A changed dashboard
        // value is a new triple and is tested normally.
        var attemptKey = serial + "|" + dashboardCode + "|" + diskCode;
        if (_localFallbackAttempted.Contains(attemptKey)) return false;
        bool works;
        try
        {
            works = await C3DBridge.Printers.BambuAdapter.TryIdentifyAsync(bambu.Ip, bambu.MqttPort, bambu.SerialKey, diskCode, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Program.Log($"[access-code] Local-code fallback test for '{bambu.Name}' failed: {ex.Message}");
            return false;
        }
        // The test answered (works or not) — record the triple
        // so this exact (serial, dashboard code, disk code) is
        // never tested again. A test that threw above is NOT
        // recorded: the printer never answered, so retrying it
        // is not retrying a rejection.
        _localFallbackAttempted.Add(attemptKey);
        if (!works) return false;
        bambu.UpdateAccessCode(diskCode);
        _rejectedDashboardCodes[serial] = dashboardCode;
        try
        {
            var (loaded, error) = Config.Load();
            if (loaded is null)
            {
                Program.Log($"[access-code] Could not blocklist the rejected dashboard code for '{bambu.Name}': {error}");
            }
            else
            {
                var map = new Dictionary<string, string>(loaded.RejectedDashboardCodes ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
                map[serial] = dashboardCode;
                Config.Save(loaded with { RejectedDashboardCodes = map });
            }
        }
        catch (Exception ex)
        {
            Program.Log($"[access-code] Could not blocklist the rejected dashboard code for '{bambu.Name}': {ex.Message}");
        }
        // The rejected dashboard code never proved itself, so
        // it is no longer pending persist; the local code it
        // was replaced with is already on disk.
        _pendingCodePersist.Remove(serial);
        await _errorReporter.ReportAsync("access_code_local_works", "error", "printer",
            $"Printer '{bambu.Name}' (serial {bambu.SerialKey}) refused the dashboard-stored LAN access code, but the local config code works.",
            "The dashboard code was rejected and the local code works — the dashboard stored value is wrong. Read the CURRENT code off the printer's screen and re-enter it through the dashboard's guided flow, which verifies the new code before serving it. The bridge keeps using the local code and will not re-adopt the rejected dashboard value.", "", "", ct);
        Program.Log($"[access-code] Printer '{bambu.Name}': the dashboard code was rejected; the local config code works, so the bridge keeps using it and blocklists the rejected dashboard value.");
        return true;
    }

    /// <summary>2026.1129.1777-access-code-persist — poll the
    /// dashboard's access-code verify queue (CONTRACT.md
    /// §R.4) on the status tick (every
    /// status_interval_seconds, default 30 s) and test each
    /// pending candidate against its printer at printer_ip
    /// with BambuAdapter.TryIdentifyDetailedAsync WITHOUT
    /// adopting it — a failed test must not change the
    /// adapter's adopted code, and a passed test must not
    /// adopt it either (adoption happens only through the
    /// normal §R.1 path after the dashboard marks the code
    /// verified). Each outcome is reported via POST
    /// access-code-verify-report with verify_id, serial, ok,
    /// result (verified / rejected / unreachable / error) and
    /// detail; ok is true exactly when result is verified. A
    /// request for a printer this bridge defers (owned by
    /// another bridge) is skipped, never tested. Never logs
    /// a candidate code value.</summary>
    private async Task PollAccessCodeVerifyRequestsAsync(CancellationToken ct)
    {
        if (!_dashboard.HasKey || !_dashboard.HasMachineId) return;
        var (requests, problem) = await _dashboard.GetAccessCodeVerifyRequestsAsync(ct);
        if (requests is null)
        {
            Program.Log($"[access-code] Could not poll verify requests: {problem}");
            return;
        }
        foreach (var req in requests)
        {
            if (string.IsNullOrWhiteSpace(req.VerifyId) || string.IsNullOrWhiteSpace(req.Serial)) continue;
            if (_verifyConsumedIds.Contains(req.VerifyId)) continue;
            var owned = _printers.All.OfType<C3DBridge.Printers.BambuAdapter>()
                .FirstOrDefault(a => string.Equals(NormSerial(a.SerialKey), NormSerial(req.Serial), StringComparison.Ordinal));
            if (owned is not null && owned.Deferred) continue;
            var codeBefore = owned?.CurrentAccessCode ?? "";
            var port = owned?.MqttPort ?? 8883;
            string outcome;
            string detail;
            try
            {
                var (identified, o, d) = await C3DBridge.Printers.BambuAdapter.TryIdentifyDetailedAsync(req.PrinterIp, port, req.Serial, req.AccessCode, ct);
                outcome = o;
                detail = d;
                _ = identified;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome = "error";
                detail = $"Verify test failed: {ex.Message}";
            }
            var ok = string.Equals(outcome, "verified", StringComparison.Ordinal);
            // 2026.1129.1777-access-code-persist (+ Nov 29 17:32
            // rotation note) — the request is consumed by the
            // test, whether or not the report POST lands. A
            // failed POST is logged, never retried by re-testing
            // the same candidate: the dashboard expires the
            // request after 15 minutes, and the owner re-saving
            // the form queues a FRESH verify_id. The bridge
            // never re-queues a failed verify itself.
            _verifyConsumedIds.Add(req.VerifyId);
            var sent = await _dashboard.ReportAccessCodeVerifyAsync(req.VerifyId, req.Serial, ok, outcome, detail, ct);
            if (!sent)
                Program.Log($"[access-code] Verify {req.VerifyId} for serial {req.Serial} was tested ({outcome}) but the report did not reach the dashboard; the request will expire and is not re-tested.");
            // The test must never adopt: TryIdentifyDetailedAsync
            // is static and touches no adapter — assert it here,
            // so a future refactor that breaks that shows up in
            // the log instead of silently adopting a candidate.
            var codeAfter = owned?.CurrentAccessCode ?? "";
            if (!string.Equals(codeBefore, codeAfter, StringComparison.Ordinal))
                Program.Log($"[access-code] WARNING: verify test for serial {req.Serial} changed the adapter code — this must never happen.");
            Program.Log($"[access-code] Verify {req.VerifyId} for serial {req.Serial}: {outcome}.");
        }
    }

    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
    /// §LIVE-FEED) — resolve a printer's relay source by its normalized
    /// serial key (the {key} in /cam/{key}/live.mjpeg). Bambu: ffmpeg
    /// against the RTSPS URL at each camera host in turn (the same
    /// ladder the snapshot grab uses), built from the live-verified /
    /// recorded / configured hosts and the proven LAN access code — the
    /// URL embeds the code and is built in memory only, never logged.
    /// U1 / MJPEG: the go2rtc (or plain MJPEG) HTTP stream URL,
    /// derived from the adapter's feed URL. Null when the printer is
    /// unknown, has no usable feed, or (Bambu) has no access code —
    /// the relay then 503s honestly instead of streaming nothing.</summary>
    private CameraRelaySource? ResolveCameraSource(string key)
    {
        var adapter = _printers.FindBySerial(key);
        if (adapter is null) return null;
        if (adapter is C3DBridge.Printers.BambuAdapter bambu)
        {
            var code = bambu.CurrentAccessCode;
            if (string.IsNullOrWhiteSpace(code)) return null;
            var hosts = bambu.CameraHosts();
            if (hosts.Count == 0) return null;
            return new CameraRelaySource
            {
                Kind = "ffmpeg-rtsp",
                RtspUrls = hosts.Select(h => C3DBridge.Printers.BambuAdapter.BuildRtspStreamUrl(h, code)).ToList(),
            };
        }
        if (adapter is C3DBridge.Printers.SnapmakerAdapter snap)
        {
            var feedUrl = snap.FeedUrl;
            if (string.IsNullOrWhiteSpace(feedUrl)) return null;
            var feedType = snap.FeedType;
            if (string.Equals(feedType, "webrtc", StringComparison.OrdinalIgnoreCase))
            {
                var (mjpegUrl, _, _) = CameraRelay.DeriveGo2rtcMjpeg(feedUrl);
                if (string.IsNullOrWhiteSpace(mjpegUrl)) return null;
                return new CameraRelaySource { Kind = "mjpeg-http", MjpegUrl = mjpegUrl };
            }
            if (string.Equals(feedType, "mjpeg", StringComparison.OrdinalIgnoreCase))
                return new CameraRelaySource { Kind = "mjpeg-http", MjpegUrl = feedUrl };
            return null;
        }
        return null;
    }

    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
    /// §LIVE-FEED) — build one printer's live_feed advertisement for
    /// the status push. relay_path is set only when this bridge can
    /// actually stream the printer: Bambu needs a LAN access code AND
    /// an ffmpeg binary; the U1 needs its go2rtc MJPEG URL to PROBE
    /// as a real multipart MJPEG stream first (cached 10 minutes on
    /// success, 2 on failure) — a failed probe advertises no relay,
    /// and the dashboard shows the honest still fallback. webrtc_src
    /// is the go2rtc stream name parsed from the discovered stream
    /// URL; it rides even when the MJPEG probe fails, because the
    /// WebRTC player path is independent of the MJPEG relay. Nothing
    /// here logs a URL.</summary>
    private async Task<LiveFeedInfo> BuildLiveFeedAsync(IPrinterAdapter adapter, CancellationToken ct)
    {
        var key = NormSerial(adapter.SerialKey);
        var tunnelBase = (_cfg.CameraTunnelBaseUrl ?? "").Trim().TrimEnd('/');
        var webrtcBase = (_cfg.CameraGo2rtcTunnelBaseUrl ?? "").Trim().TrimEnd('/');
        if (key.Length == 0)
            return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase };
        if (adapter is C3DBridge.Printers.BambuAdapter bambu)
        {
            if (string.IsNullOrWhiteSpace(bambu.CurrentAccessCode))
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = "none" };
            if (!C3DBridge.Printers.BambuAdapter.FfmpegAvailable())
            {
                Program.Log($"[camera-relay] No ffmpeg on this PC, so no live relay is advertised for '{adapter.Name}' (snapshots still work from the HTTP JPEG path where one exists).");
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = "rtsp" };
            }
            return new LiveFeedInfo { RelayPath = $"/cam/{key}/live.mjpeg", TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = "rtsp" };
        }
        if (adapter is C3DBridge.Printers.SnapmakerAdapter snap)
        {
            var mapped = snap.FeedType switch
            {
                "webrtc" => "webrtc",
                "mjpeg" => "mjpeg",
                "rtsp" => "rtsp",
                _ => "none",
            };
            if (mapped == "none")
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = "none" };
            var feedUrl = snap.FeedUrl;
            if (string.IsNullOrWhiteSpace(feedUrl))
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = mapped };
            string? mjpegUrl;
            var webrtcSrc = "";
            if (mapped == "webrtc")
            {
                var derived = CameraRelay.DeriveGo2rtcMjpeg(feedUrl);
                mjpegUrl = derived.MjpegUrl;
                webrtcSrc = derived.StreamName ?? "";
            }
            else
            {
                mjpegUrl = feedUrl;
            }
            if (string.IsNullOrWhiteSpace(mjpegUrl))
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = mapped, WebrtcSrc = webrtcSrc };
            var probeOk = await _cameraRelay.ProbeMjpegAsync(mjpegUrl, ct);
            if (!probeOk)
            {
                Program.Log($"[camera-relay] MJPEG probe failed for '{adapter.Name}' (feed {mapped}); no live relay is advertised for this printer — the dashboard shows the still fallback.");
                return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = mapped, WebrtcSrc = webrtcSrc };
            }
            return new LiveFeedInfo { RelayPath = $"/cam/{key}/live.mjpeg", TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = mapped, WebrtcSrc = webrtcSrc };
        }
        return new LiveFeedInfo { TunnelBase = tunnelBase, WebrtcUrl = webrtcBase, FeedType = "none" };
    }

    /// <summary>2026.1129.1777 STALL RESILIENCE (Nov 29 17:39
    /// timeline: the bridge stayed alive on heartbeat for 87
    /// minutes while the printer poll loop went quiet) — fan
    /// out one status attempt per printer. Each printer is
    /// isolated: a fault in one printer's attempt (throw) is
    /// caught per printer and reported as that printer
    /// offline, and never stops the other printers' attempts
    /// or the next cycle. The attempt is stamped per printer
    /// BEFORE its GetStatusAsync runs, so a cycle that never
    /// attempts a printer is visible to CheckPollStall below.
    /// A HANG in one printer's attempt still blocks the
    /// WhenAll (no bridge-side connect timeout exists on the
    /// MQTT path) — the stall warning, not this method, is
    /// what makes a hung attempt visible.</summary>
    private async Task<Dictionary<string, PrinterStatus>> PollPrinterStatusesAsync(CancellationToken ct)
    {
        var attemptUtc = DateTime.UtcNow;
        var tasks = _printers.All.Select(async a =>
        {
            lock (_pollAttemptGate) { _lastPollAttemptUtc[a.Name] = attemptUtc; }
            PrinterStatus Offline(string detail) => new()
            { Name = a.Name, Type = a.Type, Ip = a.Ip, Serial = a.SerialKey, State = "offline", Detail = detail };
            // SUPERVISOR (2026.1211.2208, Phase 1): per-printer
            // circuit breaker + bounded execution. A wedged
            // printer (Moonraker 7125 accepting TCP, never
            // answering) is backed off after 3 failures and
            // probed once per cooldown instead of eating a full
            // 10s poll timeout every tick; other printers and the
            // heartbeat are never held by it. Cancel 8s, abandon
            // 10s even if the adapter ignores cancellation.
            var circuit = Supervisor.For($"printer:{a.Name}");
            if (!circuit.TryAcquire())
            {
                var retryIn = Math.Max(0, (circuit.OpenUntilUtc - DateTime.UtcNow).TotalSeconds);
                return Offline($"Printer poll backed off (circuit open after {circuit.ConsecutiveFailures} failures: {circuit.LastError}); probe in {retryIn:F0}s.");
            }
            var result = await Bounded.RunAsync($"poll:{a.Name}",
                token => a.GetStatusAsync(token),
                TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10), ct);
            if (result.Ok && result.Value is not null)
            {
                // A returned status (even offline-by-report) proves
                // the dependency answered; only timeouts/exceptions
                // count toward opening the circuit.
                circuit.RecordSuccess();
                return result.Value;
            }
            circuit.RecordFailure(result.Error);
            return Offline($"Printer status poll failed: {result.Error}");
        });
        var statuses = new Dictionary<string, PrinterStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in await Task.WhenAll(tasks))
            statuses[st.Name] = st;
        return statuses;
    }

    /// <summary>2026.1129.1777 STALL RESILIENCE — warn when a
    /// full poll cycle completes with no attempt for a
    /// printer. Runs every loop tick (~5 s), so it fires even
    /// when the status block itself is skipped or throws: the
    /// check does not depend on the block it watches. A
    /// printer is stalled when the gap since its last stamped
    /// attempt exceeds twice the status interval (60 s at the
    /// 30 s default — one slow cycle must not false-positive).
    /// At most one warning per printer per 5 minutes while
    /// stalled; a fresh attempt does not clear the throttle,
    /// it just stops the gap growing, so a re-stall warns
    /// again within 5 minutes. An empty registry warns the
    /// same way: a bridge with no printers to poll is a stall
    /// of a different shape. The heartbeat is deliberately
    /// NOT consulted here — a live heartbeat does not prove
    /// polling is running.</summary>
    private void CheckPollStall(DateTime now)
    {
        var intervalSeconds = _cfg.StatusIntervalSeconds;
        var threshold = TimeSpan.FromSeconds(Math.Max(intervalSeconds * 2, 60));
        if (_printers.All.Count == 0)
        {
            WarnStallOnce("", now, "no printers are configured in this bridge — nothing to poll");
            return;
        }
        foreach (var adapter in _printers.All)
        {
            DateTime last;
            lock (_pollAttemptGate) { _lastPollAttemptUtc.TryGetValue(adapter.Name, out last); }
            if (last == DateTime.MinValue)
            {
                if (now - _startedUtc >= threshold)
                    WarnStallOnce(adapter.Name, now, $"no status attempt for printer '{adapter.Name}' since startup ({(now - _startedUtc).TotalSeconds:F0}s, expected every {intervalSeconds}s)");
                continue;
            }
            var gap = now - last;
            if (gap > threshold)
                WarnStallOnce(adapter.Name, now, $"no status attempt for printer '{adapter.Name}' in {gap.TotalSeconds:F0}s (expected every {intervalSeconds}s)");
        }
    }

    private void WarnStallOnce(string key, DateTime now, string detail)
    {
        lock (_pollAttemptGate)
        {
            if (_lastStallWarningUtc.TryGetValue(key, out var warned) && now - warned < TimeSpan.FromMinutes(5)) return;
            _lastStallWarningUtc[key] = now;
        }
        Program.Log($"[stall] WARNING: {detail} — the printer poll loop may be stalled; a live heartbeat does NOT prove polling is running.");
    }

    /// <summary>2026.1204.1795-watchdog — per-printer health
    /// rows for the health file: the last known state, the
    /// last seen progress, and when that progress last
    /// MOVED. A printer with no status yet reads "unknown";
    /// a printer that stopped printing keeps its last
    /// progress value with its last change time, so the
    /// watchdog can tell a finished print from a frozen one
    /// by the state, not by a missing row.</summary>
    private List<BridgeHealthPrinter> BuildHealthPrinters(IReadOnlyDictionary<string, PrinterStatus> statuses)
    {
        var list = new List<BridgeHealthPrinter>();
        foreach (var adapter in _printers.All)
        {
            var state = statuses.TryGetValue(adapter.Name, out var st) ? st.State : "unknown";
            double? progress = null;
            DateTime? changed = null;
            if (_lastProgressByPrinter.TryGetValue(adapter.Name, out var prev))
            {
                progress = prev.Progress;
                changed = prev.ChangedUtc;
            }
            else if (st is not null)
                progress = st.ProgressPercent;
            list.Add(new BridgeHealthPrinter { Name = adapter.Name, State = state, ProgressPercent = progress, LastProgressChangeUtc = changed });
        }
        return list;
    }

    // 2026.1112.2143-printer-access-codes — fetch the
    // dashboard-stored LAN code for each Bambu printer once
    // at startup, so a fresh bridge with no code in its local
    // config comes up, fetches the code, and connects, and so
    // the first self-test runs with the dashboard's code. The
    // dashboard is the authority — its code wins over a local
    // one. A printer with no serial is skipped; a failed fetch
    // is silent here (the per-tick pass retries).
    private async Task SyncAccessCodesFromDashboardAsync(CancellationToken ct)
    {
        foreach (var adapter in _printers.All)
        {
            if (adapter is not C3DBridge.Printers.BambuAdapter bambu) continue;
            if (bambu.Deferred) continue;
            await FetchAndAdoptAccessCodeAsync(bambu, force: true, ct);
        }
    }

    // 2026.1112.2143-printer-access-codes — after every status
    // push, ask the dashboard for the LAN code of each Bambu
    // printer that is offline. The dashboard is the ONLY place
    // codes live: a fresh bridge with no local code fetches one
    // here and connects on the next tick, and a stale local
    // code is replaced by the dashboard's current one. The
    // fetch runs for ANY offline Bambu, not only ones whose
    // verdict is missing/rejected — a refusal that surfaces
    // as a dropped connection instead of a clean NotAuthorized
    // still heals this way. One ask per printer per 15
    // minutes. Deferred printers are skipped (they do not
    // connect), and so is a printer with no serial. When the
    // dashboard has no code and the bridge has none either (or
    // the tried code was refused), the failure is reported so
    // the dashboard can name the printer at the top of the
    // page — the error reporter throttles repeats to one per
    // 15 minutes.
    /// <summary>2026.1122.1759-printer-controls: top-level
    /// temps for the card's Live console line, derived from
    /// the Moonraker thermals list + the active toolhead
    /// (QueryMotionAsync). Nozzle = the ACTIVE extruder's
    /// reading (toolhead.extruder, e.g. "extruder1" → the
    /// "Extruder1" thermal); bed = Heater Bed; chamber =
    /// the first sensor whose name mentions chamber or
    /// cavity. Null when the source is absent — never
    /// guessed, never the max or the first extruder.</summary>
    private static double? U1NozzleTemp(List<ThermalReading> thermals, string activeExtruder)
    {
        if (string.IsNullOrWhiteSpace(activeExtruder)) return null;
        var want = char.ToUpperInvariant(activeExtruder[0]) + activeExtruder[1..];
        foreach (var t in thermals)
            if (string.Equals(t.Name, want, StringComparison.OrdinalIgnoreCase))
                return t.Actual;
        return null;
    }

    // 2026.1202.1785-fleet-hub-parity (G5): the TARGET
    // mirrors of the U1 temp helpers above — the target
    // the same heater reports, null when it reports none.
    // Never guessed: a heater with no target reads null.
    private static double? U1NozzleTargetTemp(List<ThermalReading> thermals, string activeExtruder)
    {
        if (string.IsNullOrWhiteSpace(activeExtruder)) return null;
        var want = char.ToUpperInvariant(activeExtruder[0]) + activeExtruder[1..];
        foreach (var t in thermals)
            if (string.Equals(t.Name, want, StringComparison.OrdinalIgnoreCase))
                return t.Target;
        return null;
    }

    private static double? U1NamedTargetTemp(List<ThermalReading> thermals, string name)
    {
        foreach (var t in thermals)
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
                return t.Target;
        return null;
    }

    private static double? U1ChamberTargetTemp(List<ThermalReading> thermals)
    {
        foreach (var t in thermals)
        {
            var n = t.Name.ToLowerInvariant();
            if (n.Contains("chamber") || n.Contains("cavity"))
                return t.Target;
        }
        return null;
    }

    private static double? U1NamedTemp(List<ThermalReading> thermals, string name)
    {
        foreach (var t in thermals)
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
                return t.Actual;
        return null;
    }

    private static double? U1ChamberTemp(List<ThermalReading> thermals)
    {
        foreach (var t in thermals)
        {
            var n = t.Name.ToLowerInvariant();
            if (n.Contains("chamber") || n.Contains("cavity"))
                return t.Actual;
        }
        return null;
    }

    /// <summary>OFFLINE REASON (2026.1207.1648, §F.20):
    /// classify every offline printer this tick (the
    /// classifier caches per serial for 5 minutes, so a
    /// re-classify is a cheap cache hit until the window
    /// passes). Fire-and-forget from the tick — the probes
    /// run on the thread pool, never on the poll path.
    /// Never throws.</summary>
    private async Task ClassifyOfflineReasonsAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        try
        {
            foreach (var st in statuses.Values)
            {
                if (!string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase)) continue;
                var adapter = _printers.All.FirstOrDefault(a =>
                    string.Equals(a.Name, st.Name, StringComparison.OrdinalIgnoreCase));
                var cfg = _cfg.Printers.FirstOrDefault(p =>
                    string.Equals(p.Name, st.Name, StringComparison.OrdinalIgnoreCase));
                var code = adapter is not null && cfg is not null
                    ? IpReconciler.EffectiveAccessCode(adapter, cfg)
                    : null;
                var key = string.IsNullOrWhiteSpace(st.Serial) ? st.Name : st.Serial;
                var known = _lastKnownStore.Get(key);
                await _offlineReasonClassifier.ClassifyAsync(st.Ip, st.Type, st.Serial, code, known?.Ip ?? st.Ip, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[status] Offline-reason classification failed ({ex.Message}); the tick continues.");
        }
    }

    private async Task RequestAccessCodesAsync(Dictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (!_dashboard.HasKey) return;
        // 2026.1129.1777-access-code-persist — a Reload since
        // the last tick (move / re-scan / second-address sync,
        // or a machine-config apply) makes this tick
        // force-eligible: the 15-minute throttle exists to
        // avoid spamming the dashboard, not to leave a printer
        // dark for 15 minutes after the bridge itself rebuilt
        // its adapters. The generation is consumed here, so
        // exactly one tick after each Reload is forced.
        var reloadHappened = _printers.ReloadGeneration != _lastSeenReloadGeneration;
        _lastSeenReloadGeneration = _printers.ReloadGeneration;
        foreach (var adapter in _printers.All)
        {
            if (adapter is not C3DBridge.Printers.BambuAdapter bambu) continue;
            if (bambu.Deferred) continue;
            if (!statuses.TryGetValue(bambu.Name, out var st)) continue;
            if (!string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase)) continue;
            var (adopted, hasCode, asked, blocked) = await FetchAndAdoptAccessCodeAsync(bambu, force: reloadHappened, ct);
            if (!asked) continue;
            if (!hasCode)
            {
                if (string.Equals(st.AccessCodeStatus, "missing", StringComparison.OrdinalIgnoreCase))
                    await _errorReporter.ReportAsync("access_code_missing", "error", "printer",
                        $"Printer '{bambu.Name}' (serial {bambu.SerialKey}) has no LAN access code the bridge can use.",
                        "Enter the code from the printer's screen in Printers on the Farm tab; the bridge fetches it from the dashboard.", "", "", ct);
                else if (string.Equals(st.AccessCodeStatus, "rejected", StringComparison.OrdinalIgnoreCase))
                    await ReportAccessCodeRejectedOnceAsync(bambu,
                        $"Printer '{bambu.Name}' (serial {bambu.SerialKey}) refused the LAN access code the bridge tried.",
                        "Read the new code off the printer's screen and update it in Printers on the Farm tab; the bridge fetches it from the dashboard.", ct);
            }
            else if (!adopted && string.Equals(st.AccessCodeStatus, "rejected", StringComparison.OrdinalIgnoreCase))
            {
                // 2026.1129.1777-access-code-persist — the
                // dashboard code was refused. A blocklisted
                // code means the fallback already happened and
                // the local code is in use: the dashboard was
                // already told (access_code_local_works), so
                // there is nothing new to report. Otherwise
                // try the local config code once; only when
                // that also fails (or there is none) report
                // the dashboard code as stale — once per
                // episode (serial + refused code value).
                if (blocked) continue;
                if (await TryLocalCodeFallbackAsync(bambu, ct)) continue;
                await ReportAccessCodeRejectedOnceAsync(bambu,
                    $"Printer '{bambu.Name}' (serial {bambu.SerialKey}) refused the LAN access code the dashboard has stored.",
                    "The dashboard code is stale — read the new code off the printer's screen and update it in Printers on the Farm tab.", ct);
            }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Program.Log($"Bridge '{_cfg.BridgeName}' running: {_printers.All.Count} printer(s) configured, dashboard {_cfg.DashboardBaseUrl}.");
        // 2026.1204.1795-watchdog — the health file starts now
        // (status "starting"), and the watchdog scheduled task
        // is ensured (fire-and-forget: it never blocks startup
        // and never throws).
        _health.Status = "starting";
        _health.StartedUtc = _startedUtc;
        _health.HasApiKey = _dashboard.HasKey;
        _health.LastKeyRejectedUtc = _dashboard.KeyRejected ? DateTime.UtcNow : null;
        _health.Printers = BuildHealthPrinters(_lastStatuses);
        BridgeHealth.Write(_health);
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking):
        // state the health file's exact path once at startup,
        // so a "bridge-health.json does not exist" check can
        // be answered from the log alone: the bridge writes
        // Config.AppDir (the exe's own folder) and the
        // watchdog reads <InstallDir>\app (the same folder
        // when the watchdog task points at this install).
        // A missing file with this line present means the
        // write itself failed — grep "[health] WARNING".
        Program.Log($"[health] bridge-health.json at {BridgeHealth.HealthPath} (written at startup and on every completed tick; the watchdog reads last_tick_utc from it).");
        _ = BridgeWatchdog.EnsureAsync();
        // Non-3D printers (Oct 24, 2026): logged only. They are
        // not in _printers, so no 3D job path can ever pick one.
        if (_cfg.Non3DPrinters.Count > 0)
            Program.Log($"Non-3D printers configured (label/document only, never 3D jobs): {string.Join(", ", _cfg.Non3DPrinters)}.");
        // Camera auto-discovery (2275): once per Worker startup.
        // This is also the "when a printer is added" trigger:
        // Configure saves restart the Worker (TrayApp
        // RestartWorker), so a newly added printer is discovered
        // on its first run. It never runs on every status tick,
        // never overwrites a set URL, and never sends config or
        // credentials anywhere — see DiscoverCameraUrlsAsync.
        // HEARTBEAT LOOP (Phase 2): independent task, first send
        // immediate, before any printer/camera/access-code work;
        // no tick section can ever block it again.
        _ = Task.Run(() => HeartbeatLoopAsync(ct), CancellationToken.None);
        // 2026.1212.1030-update-preempts-busy: check for a
        // pending verified update at STARTUP, before the
        // first dispatch/slice tick — a bridge restarted
        // into a busy queue must preempt from tick one, not
        // discover the update after claiming new work.
        // Bounded; failure just defers to the per-cycle check.
        if (_dashboard.HasKey)
            await Bounded.RunAsync("startup:update-check",
                async token =>
                {
                    await _dashboard.HeartbeatAsync(token, SliceStatus());
                    await BridgeUpdateNotifier.CheckAsync(_dashboard);
                    if (UpdatePreempting)
                        Program.Log($"[update] Pending verified update {BridgeUpdateNotifier.PendingVersion} found at startup — new slice claims/sends paused, drain bound {UpdateDrainBound.TotalMinutes:0} min, then install.");
                },
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70), ct);
        // SUPERVISOR: startup sections are bounded — neither may
        // delay the loop/heartbeat (a hung camera probe at startup
        // is the same shape as tonight's Moonraker wedge).
        Sections.StartDetached("startup:camera-discovery",
            token => DiscoverCameraUrlsAsync(token),
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(25));
        // 2026.1112.2143-printer-access-codes — fetch the
        // dashboard-stored LAN code for each Bambu printer at
        // startup, so a fresh bridge with no code in its local
        // config comes up, fetches the code, and connects, and
        // so the first self-test runs with the dashboard's code
        // (the dashboard is the authority — its code wins over
        // a local one). A failed fetch is silent here; the
        // per-tick pass retries.
        if (_dashboard.HasKey)
            Sections.StartDetached("startup:access-code-sync",
                token => SyncAccessCodesFromDashboardAsync(token),
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(35));
        if (!_dashboard.HasKey)
            Program.Log("WARNING: no bridge API key stored. Dashboard reporting is disabled until setup stores a key (see SETUP.md). Local printer polling continues.");

        var lastStatus = DateTime.MinValue;
        var lastPoll = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            // BRIDGE SLICE SERVICE (2026.1128.1774): start
            // the LAN slice-service listener on the first
            // loop tick. Start() never throws — a disabled
            // service, a missing API key, or a bind failure
            // logs and leaves the bridge running without it.
            if (!_sliceServiceStarted)
            {
                _sliceServiceStarted = true;
                try { _sliceService?.Start(); }
                catch (Exception ex) { Program.Log($"[slice-service] Start failed ({ex.Message}); the bridge keeps running without it."); }
            }
            try
            {
                var now = DateTime.UtcNow;
                // Heartbeat: own loop (Phase 2), never in the tick.
                // 2026.1212.1536 DISPATCH INDEPENDENT: farm
                // dispatch runs at tick TOP, before the status
                // block, on the last known statuses — a slow/
                // wedged status overlay (cache FTPS list etc.)
                // can never again starve the collar dispatch
                // for a whole tick. Fresh statuses land in
                // _lastStatuses at tick end and dispatch uses
                // them next tick (~5s).
                if (_dashboard.HasKey && !_dashboard.KeyRejected)
                {
                    var farmOk = await Sec("dispatch:farm", token => _farmPoller.PollAsync(
                        new Dictionary<string, PrinterStatus>(_lastStatuses, StringComparer.OrdinalIgnoreCase), token), 120, 135, ct);
                    if (farmOk)
                    {
                        _health.LastFarmPollUtc = DateTime.UtcNow;
                        _health.LastTickUtc = DateTime.UtcNow;
                    }
                }

                // SPEED FIX (2026.1103): while a farm job
                // this bridge started has not yet been seen
                // printing, force a fresh status poll on
                // this iteration instead of waiting for the
                // next status-interval tick, so the
                // dashboard learns "printing" within ~one
                // loop tick of the printer actually
                // starting. Once printing is confirmed (or
                // the job ends), HasUnconfirmedStart goes
                // false and normal cadence resumes on its
                // own; the monitor's 2-minute no-start
                // failure still bounds it, so a printer
                // that never starts cannot hold fast
                // polling open.
                if (_farmPoller.HasUnconfirmedStart())
                    lastStatus = DateTime.MinValue;

                // 1. Live printer state (each printer isolated: one
                //    printer's failure never stops the others).
                Dictionary<string, PrinterStatus> statuses = new(StringComparer.OrdinalIgnoreCase);
                if (now - lastStatus >= TimeSpan.FromSeconds(_cfg.StatusIntervalSeconds))
                {
                    // 2026.1129.1777 STALL RESILIENCE — the
                    // interval clock advances ONLY on a completed
                    // cycle (see the assignment at the end of this
                    // block): a tick that throws mid-cycle retries
                    // on the next loop iteration (~5 s) instead of
                    // going quiet for a full interval.
                    statuses = await Sec("status:poll-printers", token => PollPrinterStatusesAsync(token), 20, 25, ct, statuses);

                    var queueLength = _lastPollJobs.Count(j =>
                        string.Equals(j.SafetyVerdict, "ready", StringComparison.OrdinalIgnoreCase) &&
                        !_active.ContainsKey(j.PrinterName) &&
                        !_terminalReported.Contains(j.JobKey)) + _active.Count;
                    // AUTO-START BUILD: overlay the bridge-known
                    // light state (recorded when a lights control
                    // executes) onto the status push, so the Farm
                    // card's Light field reflects a proven
                    // execution instead of staying "Not reported".
                    // A printer with no executed lights control
                    // keeps whatever its adapter reported.
                    foreach (var name in statuses.Keys.ToList())
                    {
                        var light = _farmPoller.LightStateFor(name);
                        if (!string.IsNullOrWhiteSpace(light))
                            statuses[name] = statuses[name] with { LightState = light };
                    }
                    // BRIDGE-READS BUILD: overlay the last
                    // G-code parse per printer (same pattern as
                    // the light overlay) and the Snapmaker
                    // nozzle diameters (10-minute cached inside
                    // the adapter) onto the status push, so the
                    // dashboard card can show them with no
                    // endpoint change: PushStatusAsync already
                    // serializes the whole printer list.
                    // A printer with no parse yet keeps "" /
                    // null (unknown); a printer with no nozzle
                    // data keeps an empty map (unknown).
                    foreach (var name in statuses.Keys.ToList())
                    {
                        var parse = _farmPoller.ParseFor(name);
                        if (parse is not null && parse.ParseOk)
                        {
                            statuses[name] = statuses[name] with
                            {
                                DeclaredFileTool = parse.FirstTool,
                                DeclaredToolSequence = string.Join(",", parse.ToolsInOrder),
                                FileProfile = parse.Profile,
                                FileNozzleMm = parse.SlicedNozzleMm,
                            };
                        }
                    }
                    // CONTRACT-GAPS BUILD (2026.1201.1783): overlay
                    // the live farm job key per printer, so the
                    // dashboard's reconcile_for_job can return
                    // 'same' instead of 'unknown' (same pattern as
                    // the light/parse overlays above). The key is
                    // the JobId of the farm job this bridge is
                    // currently monitoring on that printer — started
                    // or adopted; null when no job is active, so a
                    // stale key never survives a finished job.
                    foreach (var name in statuses.Keys.ToList())
                    {
                        statuses[name] = statuses[name] with { CurrentJobKey = _farmPoller.CurrentJobKeyFor(name) };
                    }
                    // 2026.1207-calibration-controls: overlay
                    // the calibration lifecycle onto the status
                    // push (same pattern as the light/parse
                    // overlays above), so the dashboard sees
                    // calibrating / last_calibration_unix /
                    // calibration_error on every push — and so
                    // FarmPoller.PollAsync below, which receives
                    // this same dict, can read live.Calibrating
                    // in its job-start gates. A printer with no
                    // calibration history reports calibrating
                    // false, null, "" (unknown, never invented).
                    foreach (var name in statuses.Keys.ToList())
                    {
                        var cal = _farmPoller.CalibrationFor(name);
                        statuses[name] = statuses[name] with
                        {
                            Calibrating = cal.Calibrating,
                            LastCalibrationUnix = cal.LastCalibrationUnix,
                            CalibrationError = cal.CalibrationError,
                        };
                    }
                    // U1 STALE-RFID CORRECTION (2026.1206.1808-
                    // u1-rfid-hardening, CONTRACT.md §F.3):
                    // keep the RAW (pre-correction) statuses:
                    // the write-through below compares the
                    // printer's own report against the
                    // correction, so it needs the raw values
                    // the overlay is about to replace.
                    var rawStatuses = statuses.ToDictionary(
                        kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    // U1 STALE-RFID CORRECTION (2026.1206.1808-
                    // u1-rfid-hardening, CONTRACT.md §F.3):
                    // apply the operator's per-toolhead
                    // corrections (MachineConfigSync, replaced
                    // wholesale on every machine-config fetch)
                    // to each polled status, before the push.
                    // This is the ONE application point: the
                    // same corrected status feeds the status
                    // push (with the corrected flag, so the
                    // dashboard sees the slot as corrected)
                    // AND the farm poll below (FarmPoller /
                    // PreSendVerifier / LiveHeadForJob /
                    // AutoRemap all read this dict), so
                    // match/send time and display can never
                    // disagree. A cleared correction stops
                    // applying on the next fetch + tick.
                    // Guarded like the other overlays: a
                    // fault here must not abort the tick.
                    // (ApplyCorrections itself never throws;
                    // the guard covers the residual paths.)
                    foreach (var name in statuses.Keys.ToList())
                    {
                        try
                        {
                            statuses[name] = ToolheadCorrections.ApplyCorrections(
                                statuses[name], _machineConfigSync.ToolheadCorrections);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Toolhead-correction overlay for '{name}' failed ({ex.Message}); the tick continues with the printer's own report.");
                        }
                    }
                    // U1 STALE-RFID CORRECTION WRITE-THROUGH
                    // (2026.1206.1808-u1-rfid-hardening,
                    // CONTRACT.md §F.3, Refinement 1): when an
                    // active correction exists AND the printer
                    // is IDLE AND the printer's own (raw)
                    // report still disagrees with the
                    // correction, write the correction into
                    // the printer's own record
                    // (SET_PRINT_FILAMENT_CONFIG … FORCE=1 —
                    // the Paxx UI shape, bypassing the sticky
                    // guard that ignores empty/unofficial
                    // re-reads). HARD BOUNDS: idle only,
                    // never while printing or paused; only
                    // when the raw report disagrees; only
                    // ONCE per disagreement episode
                    // (CorrectionWriteThrough tracks the last
                    // raw value re-asserted against — a
                    // re-send happens only when the raw
                    // report changes to a disagreeing value
                    // again, never on every poll). A failed
                    // write NEVER blocks the correction — the
                    // overlay above + the matching override
                    // are the durable fix; the printer-side
                    // write is best-effort. EXPECTED: if the
                    // antenna keeps cross-reading, the printer
                    // will re-assert white after the write —
                    // the correction keeps winning at
                    // match/send time via the machine-config
                    // override, and the next disagreement
                    // episode re-asserts again. Guarded like
                    // the other overlays: a fault here must
                    // not abort the tick.
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is not C3DBridge.Printers.SnapmakerAdapter snap) continue;
                        if (!statuses.TryGetValue(adapter.Name, out var correctedStatus)) continue;
                        if (!rawStatuses.TryGetValue(adapter.Name, out var rawStatus)) continue;
                        if (!string.Equals(rawStatus.State, "idle", StringComparison.OrdinalIgnoreCase)) continue;
                        var activeCorrections = _machineConfigSync.ToolheadCorrections;
                        if (activeCorrections is null || activeCorrections.Count == 0) continue;
                        var printerKey = CorrectionWriteThrough.PrinterKey(rawStatus.Serial, rawStatus.Ip);
                        if (string.IsNullOrWhiteSpace(printerKey)) continue;
                        foreach (var rawSlot in rawStatus.Ams?.Slots ?? new List<AmsSlot>())
                        {
                            var correction = ToolheadCorrections.FindCorrection(
                                activeCorrections, rawStatus.Serial, rawStatus.Ip, rawSlot.Slot);
                            if (correction is null) continue;
                            if (!int.TryParse((rawSlot.Slot ?? "").Trim(), System.Globalization.NumberStyles.Integer,
                                    System.Globalization.CultureInfo.InvariantCulture, out var slotIdx)) continue;
                            if (!CorrectionWriteThrough.ShouldWrite(printerKey, rawSlot.Slot, rawSlot.Material, rawSlot.Color, correction)) continue;
                            try
                            {
                                var (writeOk, writeReason) = await Sec($"status:toolhead-correction:{snap.Name}", token => snap.WriteToolheadCorrectionAsync(slotIdx, correction, token), 8, 10, ct, (false, "section timed out"));
                                CorrectionWriteThrough.RecordWrite(printerKey, rawSlot.Slot, rawSlot.Material, rawSlot.Color);
                                Program.Log(writeOk
                                    ? $"[toolhead-correction] Printer '{snap.Name}': correction written to the printer record (T{slotIdx}: {correction.Material} {correction.Color}) — Moonraker accepted the write (no execution readback). The printer may re-assert its own read; the correction still wins at match/send time via the machine-config override."
                                    : $"[toolhead-correction] Printer '{snap.Name}': correction write for T{slotIdx} failed ({writeReason}) — the correction still wins at match/send time via the machine-config override.");
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[toolhead-correction] Printer '{snap.Name}': correction write for T{slotIdx} failed ({ex.Message}) — the correction still wins at match/send time via the machine-config override.");
                            }
                        }
                    }
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.SnapmakerAdapter snap &&
                            statuses.TryGetValue(adapter.Name, out var st))
                        {
                            // 2026.1129.1777 STALL RESILIENCE — one
                            // adapter's overlay fault must not abort
                            // the tick (which would skip the push,
                            // the code adoption, the heartbeat, the
                            // farm poll and the watchdog for that
                            // cycle). The Moonraker queries already
                            // swallow their own faults; this guards
                            // the residual paths (keepalive, cache
                            // reads) the same way.
                            try
                            {
                                // U1 STOCK-CAMERA KEEPALIVE
                                // (2026.1119.0710-resume-filament): the
                                // stock `unisrv` camera sleeps when
                                // idle, so the bridge holds a Moonraker
                                // WebSocket per Snapmaker printer and
                                // re-sends camera.start_monitor every
                                // 10 s while running. Idempotent — a
                                // second call is a no-op. Best-effort
                                // and off the critical path: a camera
                                // failure never stalls this tick.
                                snap.StartCameraKeepalive();
                                var diameters = await Sec($"status:nozzle-diameters:{adapter.Name}", token => snap.QueryNozzleDiametersAsync(token), 8, 10, ct, new Dictionary<string, double>());
                                if (diameters.Count > 0)
                                {
                                    // QUEUE-CLEARING
                                    // (2026.1206.1803, item 5):
                                    // per-toolhead merge, not a
                                    // wholesale replace — a partial
                                    // tick (only the heads the
                                    // printer answered for) must
                                    // never wipe the diameters the
                                    // last full tick knew for the
                                    // heads it did not answer for.
                                    var merged = SnapmakerAdapter.MergeNozzleDiameters(st.NozzleDiameters, diameters);
                                    statuses[adapter.Name] = st with { NozzleDiameters = merged };
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Nozzle-diameter overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // FLUIDD SLICE 1: overlay Moonraker thermals
                    // (every status tick), printer files + job
                    // history (5-minute cached inside the
                    // adapter) onto the status push, same
                    // pattern as the nozzle overlay. A failed
                    // fetch keeps the last good files/history
                    // (or null = never fetched) and an empty
                    // thermals list; the dashboard renders
                    // those as Not reported / Not available,
                    // never a guessed value.
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.SnapmakerAdapter snap &&
                            statuses.TryGetValue(adapter.Name, out var st))
                        {
                            // 2026.1129.1777 STALL RESILIENCE — same
                            // per-adapter guard as the nozzle overlay
                            // above: one adapter's thermals/files/
                            // history/motion fault must not abort the
                            // tick for every printer.
                            try
                            {
                                var thermals = await Sec($"status:thermals:{adapter.Name}", token => snap.QueryThermalsAsync(token), 8, 10, ct, new List<ThermalReading>());
                                var files = await Sec<List<PrinterFile>?>($"status:printer-files:{adapter.Name}", token => snap.QueryPrinterFilesAsync(token), 8, 10, ct, null);
                                var history = await Sec<List<JobHistoryEntry>?>($"status:job-history:{adapter.Name}", token => snap.QueryJobHistoryAsync(token), 8, 10, ct, null);
                            // 2026.1122.1759-printer-controls:
                            // motion readback (gcode_move speed /
                            // extrude factors, active toolhead,
                            // part-fan speed) + the top-level
                            // temps for the card's Live console
                            // line, derived from the thermals list
                            // + the active toolhead — never
                            // guessed (null when the source is
                            // absent). Bambu temps/fan ride on
                            // the adapter's own status instead.
                                var motion = await Sec($"status:motion:{adapter.Name}", async token => await snap.QueryMotionAsync(token), 8, 10, ct, new C3DBridge.Printers.SnapmakerAdapter.U1Motion(null, null, null, ""));
                                statuses[adapter.Name] = st with
                                {
                                    Thermals = thermals,
                                    PrinterFiles = files,
                                    JobHistory = history,
                                    SpeedFactor = motion.SpeedFactor,
                                    ExtrudeFactor = motion.ExtrudeFactor,
                                    FanSpeed = motion.FanPercent,
                                    NozzleTemp = U1NozzleTemp(thermals, motion.ActiveExtruder),
                                    BedTemp = U1NamedTemp(thermals, "Heater Bed"),
                                    ChamberTemp = U1ChamberTemp(thermals),
                                    // 2026.1202.1785-fleet-hub-
                                    // parity (G5): the same
                                    // heaters' targets, from the
                                    // same thermals list — null
                                    // when a heater reports none.
                                    NozzleTargetTemp = U1NozzleTargetTemp(thermals, motion.ActiveExtruder),
                                    BedTargetTemp = U1NamedTargetTemp(thermals, "Heater Bed"),
                                    ChamberTargetTemp = U1ChamberTargetTemp(thermals),
                                    // 2026.1202.1785-fleet-hub-
                                    // parity (G8): the U1's gcode
                                    // store in the same cache_files
                                    // shape as Bambu /cache (md5
                                    // null — Moonraker lists no
                                    // hash). Null = never fetched.
                                    CacheFiles = files?.Select(f => new CacheFile { FileName = f.Filename, Md5 = null, SizeBytes = f.Size }).ToList(),
                                };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Thermals/files/history overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // 2026.1202.1785-fleet-hub-parity (G8):
                    // Bambu /cache overlay — same shape as the
                    // U1 overlay above, same per-adapter guard:
                    // one printer's failed FTPS listing must
                    // not abort the tick for every printer.
                    // ListCacheFilesAsync is 5-minute cached
                    // inside the adapter; a failure keeps the
                    // last good list (or null when never
                    // fetched), so the status keeps flowing.
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.BambuAdapter bambu &&
                            statuses.TryGetValue(adapter.Name, out var bst))
                        {
                            try
                            {
                                var cache = await Sec<List<CacheFile>?>($"status:cache-files:{adapter.Name}", token => bambu.ListCacheFilesAsync(token), 15, 18, ct, null);
                                statuses[adapter.Name] = bst with { CacheFiles = cache };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Cache-files overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // 2026.1205-farm-firmware: Bambu
                    // installed-firmware version overlay —
                    // same pattern as the nozzle / cache
                    // overlays above, same per-adapter guard.
                    // QueryFirmwareVersionAsync is cached
                    // inside the adapter (60 min when known,
                    // 10 min retry when unknown) and refuses
                    // to re-query mid-print, so the tick
                    // never pays for a second MQTT connect
                    // and the heartbeat never blocks on it.
                    // 2026.1205-0359-mixed-fleet-versions:
                    // the RAW info.module[] array rides
                    // alongside the parsed version — the
                    // dashboard prefers the raw array and
                    // extracts ota.sw_ver itself. The bridge
                    // NO LONGER assigns a family here (the
                    // old `FirmwareFamily = "official"`
                    // hard-assign is REMOVED — cleanly, one
                    // line): family is dashboard-derived
                    // (Bambu is always "official" there).
                    // The U1 reports "" here (its live
                    // version arrives via the Snapmaker
                    // overlay below) and gets no query.
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.BambuAdapter bambu &&
                            statuses.TryGetValue(adapter.Name, out var bst))
                        {
                            try
                            {
                                var fw = await Sec($"status:firmware:{adapter.Name}", token => bambu.QueryFirmwareVersionAsync(token, bst.State), 8, 10, ct, "");
                                if (!string.IsNullOrEmpty(fw))
                                    statuses[adapter.Name] = bst with { FirmwareVersion = fw, FirmwareModules = bambu.FirmwareModules };
                                else if (bambu.FirmwareModules.Count > 0)
                                    statuses[adapter.Name] = bst with { FirmwareModules = bambu.FirmwareModules };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Firmware-version overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // 2026.1205-0359-mixed-fleet-versions: U1
                    // installed-firmware version overlay —
                    // same pattern and per-adapter guard as
                    // the Bambu overlay above. The adapter
                    // reads Moonraker /printer/info
                    // (software_version = running base
                    // firmware version) + the firmware-config
                    // Status block (Paxx only) and caches
                    // both (60 min when known, 10 min retry
                    // when unknown); the dashboard parses
                    // the base version and infers the track.
                    // The bridge forwards the RAW strings
                    // and never maps them to a version or a
                    // family itself. An empty read leaves
                    // the last-known values alone.
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.SnapmakerAdapter snap &&
                            statuses.TryGetValue(adapter.Name, out var ust))
                        {
                            try
                            {
                                var (sw, host, cfg) = await Sec($"status:u1-firmware:{adapter.Name}", token => snap.QueryU1FirmwareAsync(token), 8, 10, ct, ("", "", (IReadOnlyDictionary<string, string>)new Dictionary<string, string>()));
                                if (!string.IsNullOrEmpty(sw) || !string.IsNullOrEmpty(host) || cfg.Count > 0)
                                    statuses[adapter.Name] = ust with { U1SoftwareVersion = sw, U1Hostname = host, U1FirmwareConfig = cfg };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] U1 firmware-version overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // 2026.1206.1809-firmware-push: U1 SSH
                    // reachability + last push state overlay —
                    // same pattern and per-adapter guard as the
                    // firmware-version overlays above. The probe
                    // is cached 10 minutes inside the service
                    // (5 s timeout), so the tick never pays for
                    // an SSH connect per cycle, and a probe
                    // failure never fails the tick — the last
                    // known values ride on. Bambu / Generic
                    // printers get no overlay (the fields are
                    // meaningless there: Bambu is OTA-managed).
                    foreach (var adapter in _printers.All)
                    {
                        if (adapter is C3DBridge.Printers.SnapmakerAdapter &&
                            statuses.TryGetValue(adapter.Name, out var fst))
                        {
                            try
                            {
                                var rep = await Sec($"status:firmware-push:{adapter.Name}", async token => await _farmPoller.FirmwarePushReportAsync(adapter.Name, token), 8, 10, ct, new FirmwarePushReport(null, "", "", ""));
                                statuses[adapter.Name] = fst with
                                {
                                    FirmwareSshReachable = rep.SshReachable ?? false,
                                    FirmwareSshError = rep.SshError,
                                    FirmwarePushState = rep.PushState,
                                    FirmwarePushDetail = rep.PushDetail,
                                };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Firmware-push overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues with the last-known values.");
                            }
                        }
                    }
                    // LIVE CAMERA FEED (2026.1206.2219-live-feed,
                    // CONTRACT.md §LIVE-FEED): one live_feed block per
                    // printer on the status push. Same pattern and
                    // per-adapter guard as the firmware overlays
                    // above: a probe or build failure never fails the
                    // tick — the printer rides without a relay_path
                    // and the dashboard shows the still fallback.
                    foreach (var adapter in _printers.All)
                    {
                        if (statuses.TryGetValue(adapter.Name, out var lfs))
                        {
                            try
                            {
                                var lf = await Sec($"status:live-feed:{adapter.Name}", async token => await BuildLiveFeedAsync(adapter, token), 8, 10, ct, new LiveFeedInfo());
                                statuses[adapter.Name] = lfs with { LiveFeed = lf };
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                Program.Log($"[status] Live-feed overlay for '{adapter.Name}' failed ({ex.Message}); the tick continues without it.");
                            }
                        }
                    }
                    // NETWORK DISCOVERY (2026.1207.1648,
                    // §F.18/§F.19/§F.20/§F.21/§F.24): enrich the
                    // statuses before the push — feed the
                    // last-known store from live observations,
                    // attach last-known + offline reason +
                    // last-seen to each printer — then run the
                    // discovery cadence (startup scan once,
                    // listener + classifier every 5 min, alert
                    // tick, daily summary tick). Every step is
                    // guarded: a failure here never faults the
                    // tick or delays the push.
                    _lastStatuses = statuses;
                    LastStatusesSnapshot = statuses.Values.ToList();
                    try
                    {
                        foreach (var st in statuses.Values)
                            _lastKnownStore.Feed(st, DateTime.UtcNow);
                    }
                    catch (Exception ex)
                    {
                        Program.Log($"[status] Last-known feed failed ({ex.Message}); the tick continues.");
                    }
                    var printingKeys = new List<string>();
                    // BRIDGE V2b (§F.42): note this tick's heard
                    // SSDP signals once (the discovery listener
                    // refreshes LastHeardSsdp every 5 min; the
                    // store itself expires observations after
                    // 24 h, so a stale signal never rides the
                    // push as if it were live).
                    try
                    {
                        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        foreach (var heard in _networkDiscovery.LastHeardSsdp)
                            if (heard.SignalDbm is int heardDbm)
                                _wifiSignals.Note(heard.Serial, heard.Ip, heardDbm, nowUnix);
                    }
                    catch (Exception ex)
                    {
                        Program.Log($"[status] Wi-Fi signal note failed ({ex.Message}); the tick continues.");
                    }
                    foreach (var adapter in _printers.All)
                    {
                        if (!statuses.TryGetValue(adapter.Name, out var st)) continue;
                        var key = string.IsNullOrWhiteSpace(st.Serial) ? st.Name : st.Serial;
                        var known = _lastKnownStore.Get(key);
                        var reason = _offlineReasonClassifier.Cached(key) ?? _offlineReasonClassifier.Cached(st.Ip);
                        var isLive = !string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase);
                        statuses[adapter.Name] = st with
                        {
                            LastKnown = known,
                            OfflineReason = reason?.Reason ?? "",
                            OfflineReasonUnix = reason?.ClassifiedUnix ?? 0,
                            LastSeenIp = isLive ? st.Ip : (known?.Ip ?? st.Ip),
                            LastSeenUnix = isLive
                                ? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                                : (known?.LastSeenUnix ?? 0),
                        };
                        // BRIDGE V2a (§F.28/§F.30): spool + hours.
                        // NoteTray first (a swapped spool resets
                        // to unknown), then enrich the status
                        // with the remaining grams per tray and
                        // the printer's accumulated hours. A
                        // failure here never breaks the tick.
                        if (isLive) _everLivePrinters.Add(adapter.Name);
                        if (string.Equals(st.State, "printing", StringComparison.OrdinalIgnoreCase))
                            printingKeys.Add(key);
                        try
                        {
                            foreach (var slot in st.Ams.Slots)
                                _spoolTracker.NoteTray(key, slot.Slot ?? "", slot.TagUid ?? "", slot.Material ?? "", slot.Color ?? "", DateTime.UtcNow);
                            var hours = _printHours.Get(key);
                            var enrichedSlots = st.Ams.Slots.Select(slot =>
                            {
                                var spool = _spoolTracker.Get(key, slot.Slot ?? "");
                                return slot with { RemainingG = spool?.RemainingG, RemainingKnown = spool?.RemainingG is not null };
                            }).ToList();
                            var enriched = statuses[adapter.Name];
                            statuses[adapter.Name] = enriched with
                            {
                                Ams = enriched.Ams with { Slots = enrichedSlots },
                                PrintHours = hours.Hours,
                                PrintHoursBasis = hours.Basis,
                            };
                        }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Spool/hours enrichment failed for '{adapter.Name}' ({ex.Message}); the tick continues.");
                        }
                        // BRIDGE V2b (§F.42/§F.40/§F.44): Wi-Fi
                        // signal + U1 storage/history. Overlay the
                        // latest heard SSDP signal for this printer
                        // (null = never heard — a U1 has no Wi-Fi
                        // signal API). For a U1, overlay the
                        // Moonraker disk usage (cached 5 min inside
                        // the adapter) and feed the lifetime print
                        // time into the hours store (cached 1 h;
                        // basis "printer_total"). A failure here
                        // never breaks the tick.
                        try
                        {
                            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                            var (wifiDbm, wifiUnix) = _wifiSignals.Get(st.Serial, st.Ip, nowUnix);
                            var wifiCur = statuses[adapter.Name];
                            statuses[adapter.Name] = wifiCur with { WifiSignalDbm = wifiDbm, WifiSignalObservedUnix = wifiUnix };
                            if (adapter is SnapmakerAdapter snap)
                            {
                                var (free, total) = await Sec<(long?, long?)>($"status:disk-usage:{adapter.Name}", token => snap.QueryDiskUsageAsync(token), 8, 10, ct, (null, null));
                                if (free is not null || total is not null)
                                {
                                    var diskCur = statuses[adapter.Name];
                                    statuses[adapter.Name] = diskCur with
                                    {
                                        StorageFreeBytes = free,
                                        StorageTotalBytes = total,
                                        StorageState = PrinterStorage.Evaluate(free, total),
                                    };
                                }
                                var (totalSecs, totalJobs) = await Sec<(double?, int?)>($"status:history-totals:{adapter.Name}", token => snap.QueryHistoryTotalsAsync(token), 8, 10, ct, (null, null));
                                if (totalSecs is double secs)
                                    _printHours.SetPrinterTotal(key, secs / 3600.0, totalJobs ?? 0, DateTime.UtcNow);
                            }
                        }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Wi-Fi/storage enrichment failed for '{adapter.Name}' ({ex.Message}); the tick continues.");
                        }
                    }
                    try { _printHours.Tick(printingKeys, DateTime.UtcNow); }
                    catch (Exception ex)
                    {
                        Program.Log($"[status] Print-hours tick failed ({ex.Message}); the tick continues.");
                    }
                    // TARGETED RECOVERY (Bridge V2a, §F.36): a
                    // printer whose connection died gets only
                    // ITS connection restarted — never the whole
                    // bridge. Only for a printer that was live
                    // this run, only for a transport reason
                    // (no_ping / port_closed / no_messages),
                    // and only when the backoff says an attempt
                    // is due (60 s, then 5 min, then 15 min,
                    // max 3 per episode). A live report resets
                    // the episode.
                    foreach (var adapter in _printers.All)
                    {
                        if (!statuses.TryGetValue(adapter.Name, out var st)) continue;
                        var isLive = !string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase);
                        if (isLive)
                        {
                            _targetedRecovery.Reset(adapter.Name);
                            continue;
                        }
                        if (!_everLivePrinters.Contains(adapter.Name)) continue;
                        var printKey = string.IsNullOrWhiteSpace(st.Serial) ? st.Name : st.Serial;
                        var offlineReason = _offlineReasonClassifier.Cached(printKey)?.Reason
                            ?? _offlineReasonClassifier.Cached(st.Ip)?.Reason ?? "";
                        var decision = _targetedRecovery.Decide(adapter.Name, true, offlineReason, DateTime.UtcNow);
                        if (!string.Equals(decision.Action, "recover", StringComparison.OrdinalIgnoreCase)) continue;
                        Program.Log($"[recovery] {decision.Reason}");
                        var (ok, recReason) = await Sec($"status:recover-connection:{adapter.Name}", token => adapter.RecoverConnectionAsync(token), 15, 18, ct, (false, "section timed out"));
                        _targetedRecovery.NoteAttempt(adapter.Name, DateTime.UtcNow);
                        Program.Log(ok
                            ? $"[recovery] '{adapter.Name}' connection restarted ({recReason})."
                            : $"[recovery] '{adapter.Name}' connection restart failed ({recReason}); the next attempt waits for the backoff.");
                    }
                    // DISK WATCH (Bridge V2a, §F.35): every 5
                    // minutes, read the drive the bridge works
                    // on. The snapshot rides every status push
                    // (disk_free_bytes / disk_total_bytes /
                    // disk_state). A critical drive auto-cleans
                    // old sliced plates/temp files (oldest
                    // first, never a live or queued job's
                    // files, never the plate cache) at most
                    // once per 10 minutes, and the clean is
                    // reported to the dashboard. A warn is
                    // reported at most every 30 minutes; a
                    // critical state or a clean is reported at
                    // once.
                    if (DateTime.UtcNow - _lastDiskWatchUtc >= TimeSpan.FromMinutes(5))
                    {
                        _lastDiskWatchUtc = DateTime.UtcNow;
                        try
                        {
                            var snap = DiskWatch.ReadForDirectory(Config.TempDir);
                            if (snap is not null)
                            {
                                _lastDiskSnapshot = snap;
                                var cleaned = new List<string>();
                                if (string.Equals(snap.State, "critical", StringComparison.OrdinalIgnoreCase)
                                    && DateTime.UtcNow - _lastDiskCleanUtc >= TimeSpan.FromMinutes(10))
                                {
                                    _lastDiskCleanUtc = DateTime.UtcNow;
                                    cleaned = CleanDiskTempFiles(snap);
                                    if (cleaned.Count > 0)
                                        Program.Log($"[disk] Auto-clean deleted {cleaned.Count} file(s) to reclaim space on {snap.Drive}.");
                                }
                                var isCritical = string.Equals(snap.State, "critical", StringComparison.OrdinalIgnoreCase);
                                var shouldReport = isCritical || cleaned.Count > 0
                                    || (!string.Equals(snap.State, "ok", StringComparison.OrdinalIgnoreCase)
                                        && DateTime.UtcNow - _lastDiskReportUtc >= TimeSpan.FromMinutes(30));
                                if (shouldReport)
                                {
                                    _lastDiskReportUtc = DateTime.UtcNow;
                                    await Sec("status:disk-watch-report", token => _dashboard.ReportDiskWatchAsync(snap, cleaned, token), 15, 18, ct);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Disk watch failed ({ex.Message}); the tick continues.");
                        }
                    }
                    if (!_startupScanDone)
                    {
                        _startupScanDone = true;
                        Sections.StartDetached("discovery:startup-scan", token => _networkDiscovery.ScanAsync("startup", token), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70));
                    }
                    if (DateTime.UtcNow - _lastListenerTickUtc >= TimeSpan.FromMinutes(5))
                    {
                        _lastListenerTickUtc = DateTime.UtcNow;
                        Sections.StartDetached("discovery:listener", token => _networkDiscovery.ListenerTickAsync(token), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(35));
                    }
                    if (DateTime.UtcNow - _lastReasonTickUtc >= TimeSpan.FromMinutes(5))
                    {
                        _lastReasonTickUtc = DateTime.UtcNow;
                        Sections.StartDetached("discovery:offline-reasons", token => ClassifyOfflineReasonsAsync(statuses, token), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(35));
                    }
                    try { _dailySummary.Tick(statuses, DateTime.UtcNow); }
                    catch (Exception ex)
                    {
                        Program.Log($"[status] Daily summary tick failed ({ex.Message}); the tick continues.");
                    }
                    // TRAY STATUS AT A GLANCE (2026.1207.1648,
                    // §F.23): the first printing/paused printer's
                    // job for the tray tooltip.
                    var printing = statuses.Values.FirstOrDefault(s =>
                        string.Equals(s.State, "printing", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.State, "paused", StringComparison.OrdinalIgnoreCase));
                    CurrentJobSummary = printing is null ? "" :
                        $"{printing.Name} · {_farmPoller.JobTitleForPrinter(printing.Name) ?? printing.CurrentJobKey ?? "print"} · " +
                        (printing.ProgressPercent is double p ? $"{p:0}%" : "?");
                    if (_dashboard.HasKey)
                    {
                        await Sec("status:push", token => _dashboard.PushStatusAsync(statuses.Values.OrderBy(st => st.Name, StringComparer.OrdinalIgnoreCase).ToList(), queueLength, token, SliceStatus(), disk: _lastDiskSnapshot), 15, 18, ct);
                        // NETWORK DISCOVERY (2026.1207.1648,
                        // §F.19): report this tick's offline
                        // alerts; a successful delivery is
                        // confirmed with the tracker (an
                        // unconfirmed alert is re-emitted at
                        // most every 10 minutes — see the
                        // tracker — never lost, never spammed).
                        try
                        {
                            foreach (var alert in _offlineAlertTracker.Tick(statuses, DateTime.UtcNow))
                            {
                                if (await Sec("status:offline-alert", token => _dashboard.ReportPrinterAlertAsync(alert, token), 10, 12, ct, false))
                                    _offlineAlertTracker.Confirm(alert);
                                else
                                    Program.Log($"[status] Offline alert '{alert.Event}' for '{alert.PrinterName}' could not be delivered (dashboard endpoint not implemented yet, or unreachable); it will be retried within 10 minutes.");
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Offline alert tick failed ({ex.Message}); the tick continues.");
                        }
                        // DAILY FARM SUMMARY (2026.1207.1648,
                        // §F.24): once a day after 06:00 local,
                        // report yesterday's summary. Marked
                        // reported only after a successful send.
                        try
                        {
                            if (_dailySummary.DueForReport(DateTime.Now) &&
                                await Sec("status:daily-summary", token => _dashboard.ReportDailySummaryAsync(_dailySummary.BuildReport(DateTime.Now), token), 10, 12, ct, false))
                                _dailySummary.MarkReported(DateTime.Now);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Daily summary report failed ({ex.Message}); it will be retried tomorrow.");
                        }
                        // MAINTENANCE HOURS (Bridge V2b, §F.44):
                        // once a day per printer, report the
                        // hours + basis. The due list is empty —
                        // no printer reports a maintenance
                        // interval, so the dashboard decides
                        // due-ness from these hours. A failed
                        // send is retried tomorrow (the 23 h
                        // throttle is per printer, in memory).
                        try
                        {
                            foreach (var mst in statuses.Values)
                            {
                                var mkey = string.IsNullOrWhiteSpace(mst.Serial) ? mst.Name : mst.Serial;
                                if (_lastMaintenanceReportUtc.TryGetValue(mkey, out var mlast) &&
                                    DateTime.UtcNow - mlast < TimeSpan.FromHours(23))
                                    continue;
                                var mhours = _printHours.Get(mkey);
                                if (await Sec("status:maintenance", token => _dashboard.ReportMaintenanceAsync(
                                        MaintenanceHours.Evaluate(mst.Name, mhours.Hours, mhours.Basis), token), 10, 12, ct, false))
                                    _lastMaintenanceReportUtc[mkey] = DateTime.UtcNow;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Program.Log($"[status] Maintenance report failed ({ex.Message}); it will be retried tomorrow.");
                        }
                        // 2026.1206.1805-update-notify — the dashboard advertises its latest
                        // bridge version on every status response; check it once per status
                        // cycle. Fire-and-forget: the notifier never throws and never blocks
                        // the tick (its GitHub verify is throttled; the install waits for idle).
                        Sections.StartDetached("update-notify", _ => BridgeUpdateNotifier.CheckAsync(_dashboard), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70));
                        // 2026.1112.2143-printer-access-codes —
                        // fetch the dashboard code for any Bambu
                        // printer that is offline, before a
                        // config-change self-test runs, so the
                        // self-test sees the adopted code.
                        await Sec("access-codes:request", token => RequestAccessCodesAsync(statuses, token), 30, 35, ct);
                        // 2026.1129.1777-access-code-persist —
                        // persist any adopted code that has now
                        // proven itself (a live report with it),
                        // and poll the dashboard's access-code
                        // verify queue (§R.4) on this same
                        // status tick (every
                        // status_interval_seconds, default 30 s).
                        PersistProvenAdoptedCodes(statuses);
                        await Sec("access-codes:verify", token => PollAccessCodeVerifyRequestsAsync(token), 20, 25, ct);
                        // BRIDGE-CONFIG HEALTH (2026.1109.2139):
                        // status responses carry
                        // machine_config_version too.
                        await Sec("config:machine-version", token => CheckMachineConfigVersionAsync(token), 20, 25, ct);
                        // SCRIPT VERSIONS (2026.1116.0211,
                        // contract §T.3): status responses
                        // carry scripts_version too.
                        await Sec("config:scripts-version", token => CheckScriptsVersionAsync(token), 20, 25, ct);
                    }
                    else
                        foreach (var st in statuses.Values)
                            Program.Log($"[local] {st.Name}: {st.State} {st.Detail}");
                    // AMS SLOT LOGGING (2026.1127.1773-optimizations):
                    // log every slot's material+color on each status
                    // refresh — change-only, so a steady AMS does
                    // not repeat the same line every 30 seconds.
                    // A printer that reports no AMS data logs its
                    // "not reported" transition once, the same way.
                    foreach (var st in statuses.Values)
                    {
                        var summary = AmsLog.FormatSlots(st.Ams);
                        if (AmsLog.ShouldLogRefresh(st.Name, summary, _lastAmsSummary))
                            Program.Log(AmsLog.FormatLine(st));
                    }
                    // AUTO-START BUILD: learn Moonraker
                    // hostnames for IP-change matching (local
                    // config only; once per run per printer).
                    // 2026.1129.1777 STALL RESILIENCE — guarded
                    // like the overlays: a hostname-learning fault
                    // must not abort the tick (it is the last line
                    // of the status block, and a throw here would
                    // also skip _lastStatuses = statuses).
                    try { await Sec("discovery:learn-hostnames", token => _ipReconciler.LearnHostnamesAsync(statuses, token), 15, 18, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Program.Log($"[status] LearnHostnames failed ({ex.Message}); the tick continues."); }
                    // 2026.1129.1777 STALL RESILIENCE — the
                    // interval clock advances only now, on a
                    // completed cycle: a tick that throws
                    // mid-block retries on the next loop
                    // iteration (~5 s) instead of going quiet
                    // for a full interval.
                    lastStatus = DateTime.UtcNow;
                    // 2026.1204.1795-watchdog — the status
                    // poll completed: stamp it, and record
                    // per-printer progress movement (a printing
                    // printer whose progress moved is actively
                    // progressing; the watchdog is more patient
                    // then).
                    _health.LastStatusPollUtc = DateTime.UtcNow;
                    foreach (var st in statuses.Values)
                    {
                        if (string.Equals(st.State, "printing", StringComparison.OrdinalIgnoreCase) && st.ProgressPercent.HasValue)
                        {
                            if (!_lastProgressByPrinter.TryGetValue(st.Name, out var prev) || prev.Progress != st.ProgressPercent.Value)
                                _lastProgressByPrinter[st.Name] = (st.ProgressPercent.Value, DateTime.UtcNow);
                        }
                        else
                            _lastProgressByPrinter.Remove(st.Name);
                    }
                }
                else
                {
                    // Reuse the last known state between status ticks.
                    statuses = new Dictionary<string, PrinterStatus>(_lastStatuses, StringComparer.OrdinalIgnoreCase);
                }
                // 2026.1129.1777 STALL RESILIENCE — runs every
                // tick, outside the interval gate above, so it
                // fires even when the status block is skipped
                // or throws: a live heartbeat does NOT prove
                // polling is running.
                CheckPollStall(now);

                // 2026.1212.1527-off-blocks-resets-jobs-first:
                // farm job poll + dispatch runs FIRST after
                // live status — before discovery rescans,
                // config, self-test, slice/blender/thermal
                // pollers. Discovery never gates dispatch;
                // a reset ladder restarting the bridge every
                // ~2 min starved the collar because dispatch
                // sat at the END of a long tick (Dec 12).
                // Farm dispatch already ran at tick top
                // (dispatch:farm, last statuses) — not repeated
                // here, so it is independent of this status
                // block's duration.

                // AUTO-RESCAN ON OFFLINE (2026.1130.1782,
                // CONTRACT.md §F.4 — Marlena, Nov 30, 2026:
                // "When a printer goes offline it needs to
                // trigger a auto rescan for it"): a printer
                // first seen offline gets an immediate LAN
                // re-scan for its serial/hostname — it does
                // not wait for the 10-minute offline-
                // reconciler cycle — so a power-cycled
                // printer that moved IP comes home to the
                // dashboard on its own. Runs every tick; a
                // cheap no-op when nothing is due. Guarded
                // like LearnHostnamesAsync: a fault here
                // must not abort the tick.
                try { await Sec("discovery:rescan-offline", token => _ipReconciler.RescanOfflineAsync(statuses, token), 30, 35, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Program.Log($"[discovery] Offline auto-rescan failed ({ex.Message}); the tick continues."); }

                // PROMPT RE-SCAN ON MOVE (2026.1206.1801,
                // serial-camera-fix — the Dec 5 P2S case: the
                // printer moved 10.0.0.125 -> 10.0.0.127 and
                // stayed live, so the offline rescan never
                // fired and the 10-minute online re-scan
                // throttle + the job-poll tick decided when
                // the config caught up — while the camera
                // kept grabbing at the dead old address): a
                // printer whose live reports arrive from an
                // address other than its configured primary
                // has moved. Do not wait for the throttle:
                // run the online re-scan forced on THIS tick
                // so the config promotes onto the verified
                // live address the same poll cycle the move
                // is noticed. RescanOnlineAsync itself
                // decides whether a move is warranted (serial
                // verification + dashboard record); the
                // 2-minute floor bounds retries when
                // verification keeps failing. Guarded like
                // the offline rescan: a fault here must not
                // abort the tick.
                // STORED-CONFIG IP RECONCILE (2026.1211.1929):
                // refresh every Bambu adapter's dashboard-recorded
                // address (serial-matched) EVERY tick, not only at
                // snapshot time. Clear-error/FTPS/status ladders
                // read RecordedIp; when it was snapshot-only, a
                // printer live at .127 with stored config .125 got
                // clear-error sent to dead .125 (Dec 11 collar).
                foreach (var a in _printers.All) SetRecordedIp(a);
                try
                {
                    if (_dashboard.HasKey && now - _lastPromptRescanUtc >= TimeSpan.FromMinutes(2) &&
                        _printers.All.Any(a => (a.LiveIp is not null &&
                            !string.Equals(a.LiveIp, a.Ip, StringComparison.OrdinalIgnoreCase)) ||
                            (a is C3DBridge.Printers.BambuAdapter ba && !string.IsNullOrWhiteSpace(ba.RecordedIp) &&
                            !string.Equals(ba.RecordedIp, a.Ip, StringComparison.OrdinalIgnoreCase))))
                    {
                        _lastPromptRescanUtc = now;
                        await Sec("discovery:rescan-online-prompt", token => _ipReconciler.RescanOnlineAsync(statuses, _machineConfigSync.RecordedPrinters, token, force: true), 30, 35, ct);
                        await Sec("discovery:flush-move-reports", token => _ipReconciler.FlushMoveReportsAsync(token), 15, 18, ct);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Program.Log($"[discovery] Prompt re-scan on move failed ({ex.Message}); the tick continues."); }

                // Auto-update guard: refresh from whatever state
                // this tick knows, so the tray never has to guess.
                AnyPrinting = _active.Count > 0 ||
                    statuses.Values.Any(s => string.Equals(s.State, "printing", StringComparison.OrdinalIgnoreCase));

                // UPDATE-WHILE-PRINTING (2026.1206.1806): the
                // slice half of the transfer gate. Slices run
                // in the background (SlicePoller/SliceService
                // hold them as running jobs), so unlike a send
                // the tick is NOT busy during a slice and this
                // snapshot stays fresh. The send half is set
                // synchronously by BeginSend/EndSend instead.
                var slicingNow = _slicePoller.IsSlicing || (_sliceService?.IsSlicing == true);
                if (slicingNow && !_slicingSnapshot) _slicingSinceUtc = now;
                if (!slicingNow) _slicingSinceUtc = DateTime.MinValue;
                _slicingSnapshot = slicingNow;
                RefreshTransferState();

                // 2. Heartbeat post-steps (heartbeat itself is on
                // its own loop, Phase 2; a stuck post-step can no
                // longer block later heartbeats).
                if (_dashboard.HasKey && _heartbeatPostPending)
                {
                    _heartbeatPostPending = false;
                    {

                        // 2026.1204.1795-watchdog — the
                        // heartbeat completed: stamp it. (The
                        // heartbeat is recorded here for
                        // diagnosis, but it is NOT a health
                        // signal: a live heartbeat does not
                        // prove work is happening.)
                        _health.LastHeartbeatUtc = DateTime.UtcNow;
                        // BRIDGE-CONFIG HEALTH (2026.1109.2139):
                        // a heartbeat re-established after a
                        // failure triggers a fresh self-test.
                        if (_heartbeatFailed)
                        {
                            _heartbeatFailed = false;
                            Program.Log("Heartbeat re-established after a failure; running the bridge self-test.");
                            await Sec("heartbeat:self-test", token => _selfTest.RunAsync(_cfg, _printers.All, _startedUtc, token, _sliceService, _machineConfigSync.RecordedPrinters, _networkDiscovery), 60, 70, ct);
                        }
                        // First successful heartbeat: fetch the
                        // dashboard-held machine config, auto-
                        // configure slicers, then self-test.
                        if (!_firstHeartbeatDone)
                        {
                            _firstHeartbeatDone = true;
                            await Sec("config:apply-change", token => ApplyConfigChangeAsync(token), 90, 100, ct);
                        }
                        await Sec("config:machine-version", token => CheckMachineConfigVersionAsync(token), 20, 25, ct);
                        await Sec("config:scripts-version", token => CheckScriptsVersionAsync(token), 20, 25, ct);
                    }
                }

                // BRIDGE PRIORITY (2026.1111.2142): re-check
                // machine-config on a 2-minute timer, even
                // when no heartbeat carried a newer
                // machine_config_version. If the primary
                // bridge goes offline, the dashboard
                // reassigns ownership, and this bridge must
                // take over (connect to the newly-owned
                // printer) without a restart and without
                // waiting for a heartbeat to notice. A fetch
                // that changes nothing costs one GET and no
                // self-test; only an ownership flip re-runs
                // the self-test (see RefreshOwnershipAsync).
                if (_dashboard.HasKey && now - _lastOwnershipRecheckUtc >= TimeSpan.FromMinutes(2))
                {
                    _lastOwnershipRecheckUtc = now;
                    await Sec("config:ownership", token => RefreshOwnershipAsync(token), 30, 35, ct);
                }

                // SECOND-ADDRESS FALLBACK (2026.1129.1775): the
                // device-config pull has no version signal (unlike
                // machine-config), so second addresses are re-pulled
                // on a 30-minute timer. A second address edited on
                // the dashboard reaches the bridge within 30
                // minutes; a bridge restart (or a Configure pull)
                // brings it in at once. The sync merges ONLY
                // second_address and never touches anything else.
                if (_dashboard.HasKey && now - _lastDeviceConfigSyncUtc >= TimeSpan.FromMinutes(30))
                {
                    _lastDeviceConfigSyncUtc = now;
                    await Sec("config:second-addresses", token => _deviceConfigSync.SyncSecondAddressesAsync(token), 20, 25, ct);
                }

                // 3. Job poll + execution + monitoring.
                if (_dashboard.HasKey && !_dashboard.KeyRejected &&
                    now - lastPoll >= TimeSpan.FromSeconds(_cfg.JobPollIntervalSeconds))
                {
                    lastPoll = now;
                    var (jobs, problem) = await Sec("jobs:poll", token => _dashboard.PollJobsAsync(token), 15, 18, ct, ((List<DashboardJob>?)null, (string?)"section timed out"));
                    if (jobs is not null)
                    {
                        _lastPollJobs = jobs;
                        if (_lastPollProblem != "")
                        {
                            _lastPollProblem = "";
                            Program.Log("Dashboard job poll recovered.");
                        }
                        await Sec("dispatch:ready", token => ExecuteReadyJobsAsync(statuses, token), 120, 135, ct);
                        // AUTO-START BUILD: FarmPoller is still
                        // the SINGLE starter for farm jobs
                        // (same gates as before: dispatch=
                        // 'start' AND queued or pending_bridge_
                        // confirmation AND live idle AND bed +
                        // AMS confirmed AND verified sliced
                        // file for that printer model), but it
                        // no longer runs here: SPEED FIX
                        // (2026.1103) runs it on EVERY loop
                        // tick below, so a dispatch is picked
                        // up within ~one tick. The bridge/jobs
                        // mirror stays forced 'held' and
                        // nothing here emits 'ready' for a
                        // farm job, so a farm job can never
                        // be started twice by two paths.
                        // AUTO-START BUILD: IP-change
                        // reconciliation (throttled inside) and
                        // pending move-report retries, on the
                        // same job-poll tick.
                        await Sec("discovery:reconcile", token => _ipReconciler.ReconcileAsync(statuses, token), 30, 35, ct);
                        // §F.4 PROACTIVE RE-SCAN (2026.1129.1775):
                        // the offline reconciler above never fires
                        // for a printer that is ONLINE at a new
                        // address while the dashboard record is
                        // stale (the P2S case) — this scan compares
                        // the dashboard-recorded address per serial
                        // against the live address and reports the
                        // move when the printer verifies by serial
                        // at the live address. Same tick, same
                        // pending-report flush below.
                        await Sec("discovery:rescan-online", token => _ipReconciler.RescanOnlineAsync(statuses, _machineConfigSync.RecordedPrinters, token), 30, 35, ct);
                        await Sec("discovery:flush-move-reports", token => _ipReconciler.FlushMoveReportsAsync(token), 15, 18, ct);
                        // AUTO-START BUILD: in-dashboard slicing
                        // (dashboard Slice action → bridge slicer
                        // CLI → verified G-code back). One slice
                        // at a time, in the background; it never
                        // blocks status polls or heartbeats.
                        await Sec("poll:slice", token => _slicePoller.PollAsync(token), 90, 100, ct); // 2026.1212: starting a slice downloads the input file; 30s cancelled it mid-download
                        // BLENDER MESH TOOL (2026.1109.0163):
                        // mesh check / mesh fix jobs from the
                        // library rows, run by Blender headless
                        // on this PC. One job at a time, in the
                        // background; it never blocks status
                        // polls or heartbeats, and never starts
                        // a print.
                        await Sec("poll:blender", token => _blenderPoller.PollAsync(token), 30, 35, ct);
                        // LITHOPHANE (2026.1107): print-file
                        // generation for lithophane orders, on
                        // the same job-poll tick. One generation
                        // at a time, in the background; it never
                        // blocks status polls or heartbeats, and
                        // never starts a print.
                        await Sec("poll:lithophane", token => _lithophanePoller.PollAsync(token), 30, 35, ct);
                        // Bridge OCR stage: poll bridge/ocr-jobs
                        // too, on the same job-poll tick as the
                        // farm poller. OcrPoller never starts a
                        // print, never touches a printer, and
                        // only posts extracted text back — OCR
                        // jobs are paperwork only.
                        await Sec("poll:ocr", token => _ocrPoller.PollAsync(token), 30, 35, ct);
                        // SHOP AI CHAT RELAY (2026.1210-ai-chat-bridge-relay,
                        // CONTRACT.md §Z): one queued chat turn at a time,
                        // asked of local Ollama on this PC and reported back.
                        // Same job-poll tick as the other pollers; one turn
                        // at a time, in the background, so a slow model never
                        // blocks status polls or heartbeats, and never starts
                        // a print.
                        await Sec("poll:ai-chat", token => _aiChatPoller.PollAsync(token), 30, 35, ct);
                        // THERMAL LABEL PRINTING (2026.1114.2145,
                        // contract §S): shipping-label + packing-
                        // sheet print jobs from the dashboard,
                        // printed on the Y43BT Label thermal printer
                        // at 4x6 only. Same job-poll tick as the
                        // other pollers; one job at a time, in
                        // the order served. It never starts a
                        // 3D print and never decides whether a
                        // label should print — it only prints
                        // jobs the dashboard queued.
                        await Sec("poll:thermal", token => _thermalPrintPoller.PollAsync(token), 30, 35, ct);
                        // 2026.1204.1795-watchdog — the whole
                        // job-poll block completed, thermal
                        // poller included: stamp both. A throw
                        // anywhere above leaves these stale,
                        // which is the watchdog's signal.
                        _health.LastJobPollUtc = DateTime.UtcNow;
                        _health.LastThermalPollUtc = DateTime.UtcNow;
                        _health.LastThermalPoll = "ok";
                    }
                    else if (problem is not null && ShouldLogProblem(problem))
                    {
                        Program.Log($"Job poll problem: {problem}");
                    }
                }
                else if (_dashboard.KeyRejected && now - _lastKeyWarning >= TimeSpan.FromMinutes(10))
                {
                    _lastKeyWarning = now;
                    Program.Log("WARNING: dashboard rejected the bridge API key (revoked or rotated). Job polling paused. Re-copy the key from the dashboard settings and run setup again (see SETUP.md).");
                }

                // SPEED FIX (2026.1103): farm jobs poll on
                // EVERY loop tick (~5 s + work time), not
                // only on the job-poll tick (default 30 s):
                // a Send/Start dispatch is picked up within
                // ~one tick instead of up to a full job-poll
                // interval later. Every start gate inside
                // FarmPoller is unchanged; only the cadence
                // moved. Farm controls ride in the same
                // PollAsync call, so a lights/home/power
                // intent is likewise picked up within ~one
                // tick. The rejected-key guard matches the
                // job-poll gate: with a rejected key, farm
                // polling stays paused (and the 10-minute
                // warning above still fires). This also
                // decouples farm starts from the bridge/jobs
                // mirror poll: a mirror failure no longer
                // blocks a farm start, since farm/jobs has
                // its own failure handling inside PollAsync.

                // DEV RUN SCRIPT (2026.1212.2045-dev-run-script,
                // contract §Z.6): developer-mode queued PowerShell
                // runs. Deliberately OUTSIDE the job-poll block —
                // a script queued to fix this PC must not wait on
                // the farm jobs endpoint being healthy. The poller
                // itself is the gate: it does not even poll unless
                // the dashboard has reported developer_mode = true
                // recently, throttles to 15 s, runs one script at
                // a time in the background, and never blocks the
                // tick (PollAsync only fetches + spawns).
                await Sec("poll:dev-run-script", token => _devRunScriptPoller.PollAsync(token), 30, 35, ct);

                // MQTT-PUSH WATCHDOG (2026.1109.2140): a
                // Bambu printer whose push feed has gone
                // silent is recovered, not just reported —
                // longer-wait pushall with backoff, printing
                // printers from 5 minutes, idle from 10.
                // The mqtt_push_silent report still fires
                // at 10 minutes, once per episode.
                await Sec("mqtt-watchdog", token => _mqttWatchdog.CheckAsync(_printers.All, statuses, _startedUtc, token), 15, 18, ct);

                await Sec("monitor:active-jobs", token => MonitorActiveJobsAsync(statuses, token), 30, 35, ct);
                // Snapshot-route latch expires after 10 minutes
                // (Oct 30, 2026: a deploy window's 404 latched it
                // forever until a bridge restart). After cooldown,
                // retry once; a fresh 404 re-latches from now.
                if (_bedSnapshotEndpointMissing && DateTime.UtcNow - _bedSnapshotEndpointMissingSince >= TimeSpan.FromMinutes(10))
                    _bedSnapshotEndpointMissing = false;
                if (_dashboard.HasKey && !_dashboard.KeyRejected && !_bedSnapshotEndpointMissing)
                    await Sec("camera:bed-snapshots", token => CaptureBedSnapshotsAsync(statuses, token), 30, 35, ct);
                // AI FAILURE DETECTION (2026.1206.1807-failure-
                // detection): the print-watch path — snapshots
                // DURING prints, analysed on this PC. Separate
                // from the bed path above: the bed path stays
                // idle-only, this one is printing-only, at most
                // once every 2 minutes per printer.
                if (_failureDetectionEndpointMissing && DateTime.UtcNow - _failureDetectionEndpointMissingSince >= TimeSpan.FromMinutes(10))
                    _failureDetectionEndpointMissing = false;
                if (_dashboard.HasKey && !_dashboard.KeyRejected && !_failureDetectionEndpointMissing)
                    await Sec("camera:print-snapshots", token => CapturePrintSnapshotsAsync(statuses, token), 30, 35, ct);
                _lastStatuses = statuses;
                LastStatusesSnapshot = statuses.Values.ToList();
                // 2026.1204.1795-watchdog — one health stamp
                // per completed tick. A tick that throws never
                // reaches this line, so its last_tick_utc goes
                // stale while the error is recorded below.
                _health.Status = "running";
                _health.LastTickUtc = DateTime.UtcNow;
                _health.LastTickMs = (long)(DateTime.UtcNow - now).TotalMilliseconds;
                _health.TickCount++;
                _health.HasApiKey = _dashboard.HasKey;
                _health.LastKeyRejectedUtc = _dashboard.KeyRejected ? DateTime.UtcNow : null;
                _health.PendingUpdateVersion = BridgeUpdateNotifier.PendingVersion;
                _health.PendingUpdateSinceUtc = BridgeUpdateNotifier.InstallWantedSinceUtc;
                _health.UpdatePreempting = UpdatePreempting;
                _health.Printers = BuildHealthPrinters(statuses);
                _health.Circuits = Supervisor.Snapshot();
                _health.Sections = Sections.Snapshot();
                BridgeHealth.Write(_health);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Program.Log($"Worker loop error (continuing): {ex.Message}");
                // 2026.1204.1795-watchdog — the loop is alive
                // (it continues) but this tick errored: record
                // the error and stamp the tick, so the watchdog
                // sees "alive but erroring" instead of silence.
                // The section stamps above stay stale, which
                // is what the watchdog restarts on.
                _health.LastLoopError = ex.Message.Length <= 300 ? ex.Message : ex.Message[..300];
                _health.LastLoopErrorUtc = DateTime.UtcNow;
                _health.LastTickUtc = DateTime.UtcNow;
                _health.TickCount++;
                _health.HasApiKey = _dashboard.HasKey;
                _health.LastKeyRejectedUtc = _dashboard.KeyRejected ? DateTime.UtcNow : null;
                _health.PendingUpdateVersion = BridgeUpdateNotifier.PendingVersion;
                _health.PendingUpdateSinceUtc = BridgeUpdateNotifier.InstallWantedSinceUtc;
                _health.UpdatePreempting = UpdatePreempting;
                _health.Printers = BuildHealthPrinters(_lastStatuses);
                _health.Circuits = Supervisor.Snapshot();
                _health.Sections = Sections.Snapshot();
                BridgeHealth.Write(_health);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { break; }
        }
        // 2026.1204.1795-watchdog — a CLEAN stop is the
        // owner's intent: the watchdog must never restart a
        // bridge the owner stopped on purpose (tray Exit /
        // Ctrl+C). A kill (schtasks /End, crash, power loss)
        // never reaches this line, so a restarted or crashed
        // bridge still reads "running".
        _health.Status = "stopped";
        _health.LastTickUtc = DateTime.UtcNow;
        BridgeHealth.Write(_health);
    }

    // Bed View (2274): last bed-snapshot attempt per printer, and
    // whether the dashboard Bed View route is missing (404).
    // The AUTOMATIC snapshot cadence is idle-printers only,
    // at most once a minute per printer: a bed picture is
    // only useful as bed-vacant evidence when the printer is
    // idle, and a printing printer's bed is occupied by
    // definition. An EXPLICIT admin refresh request is the
    // exception (2026.1207.0741-snapshot-while-printing): it
    // is served in any state, because the admin asked for a
    // current picture to watch the print — the picture is a
    // view, never bed evidence (confirm_bed_from_view still
    // requires the printer idle).
    private readonly Dictionary<string, DateTime> _lastBedSnapshotAttempt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _cameraRefreshServed = new(StringComparer.OrdinalIgnoreCase);
    // U1 CONTROL P4 (unchanged-frame dedup): SHA-256 of the
    // last bed snapshot pushed per printer. An identical
    // frame is not re-uploaded/reported — the dashboard
    // already shows it, and re-sending it every tick
    // wastes bandwidth and cycles the same picture. A
    // refresh request still forces a push (the operator
    // asked for a fresh picture), and a changed frame
    // always pushes.
    private readonly Dictionary<string, string> _lastBedSnapshotHash = new(StringComparer.OrdinalIgnoreCase);
    // AUTO BED CHECK (2026.1118.2137, B3): last camera-discovery
    // attempt per printer (startup run seeds it), so a snapshot
    // request with no known URL re-runs discovery at most once
    // per 10 minutes per printer.
    private readonly Dictionary<string, DateTime> _lastCameraDiscoveryUtc = new(StringComparer.OrdinalIgnoreCase);
    // AUTO BED CHECK (2026.1118.2137, B2): last snapshot-failure
    // reason reported to the dashboard per printer, so a repeat
    // of the same failure is reported only when a refresh was
    // requested or the reason changed.
    private readonly Dictionary<string, string> _lastSnapshotFailureReported = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _staleSnapshotSkipLogged = new(StringComparer.OrdinalIgnoreCase);
    private bool _bedSnapshotEndpointMissing;
    private DateTime _bedSnapshotEndpointMissingSince = DateTime.MinValue;
    // AI FAILURE DETECTION (2026.1206.1807-failure-detection):
    // last print-watch snapshot attempt per printer (at most
    // once every 2 minutes per printing printer), and whether
    // the dashboard failure-detection route is missing (404
    // — same latch shape as the bed-snapshot route: pause
    // reporting for 10 minutes, then retry once). The watch
    // itself lives in FailureWatch; this is only its cadence
    // and the route latch.
    private readonly Dictionary<string, DateTime> _lastPrintSnapshotAttempt = new(StringComparer.OrdinalIgnoreCase);
    private bool _failureDetectionEndpointMissing;
    private DateTime _failureDetectionEndpointMissingSince = DateTime.MinValue;
    private readonly FailureWatch _failureWatch;

    private bool ShouldLogProblem(string problem)
    {
        if (problem != _lastPollProblem || DateTime.UtcNow - _lastPollProblemLog >= TimeSpan.FromMinutes(30))
        {
            _lastPollProblem = problem;
            _lastPollProblemLog = DateTime.UtcNow;
            return true;
        }
        return false;
    }

    private async Task ExecuteReadyJobsAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (UpdatePreempting) return; // no new sends while a verified update drains
        foreach (var job in _lastPollJobs)
        {
            // (B) per-job recheck: one ready job's download
            // can take minutes; preempt starting mid-loop
            // must stop the NEXT job's send.
            if (UpdatePreempting) return;
            if (!string.Equals(job.SafetyVerdict, "ready", StringComparison.OrdinalIgnoreCase)) continue;
            if (_terminalReported.Contains(job.JobKey)) continue;
            if (_active.ContainsKey(job.PrinterName)) continue;

            var adapter = _printers.Find(job.PrinterName);
            if (adapter is null)
            {
                await ReportTerminalAsync(new JobReport
                {
                    JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                    Status = "failed",
                    Reason = $"Unknown printer '{job.PrinterName}': no printer by that name is configured on this bridge. The bridge never substitutes another printer.",
                }, ct);
                continue;
            }

            if (string.IsNullOrWhiteSpace(job.FileUrl))
            {
                await ReportTerminalAsync(new JobReport
                {
                    JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                    Status = "failed",
                    Reason = "No print file supplied with this job. Digital products are never printed.",
                }, ct);
                continue;
            }

            if (!statuses.TryGetValue(job.PrinterName, out var live) ||
                !string.Equals(live.State, "idle", StringComparison.OrdinalIgnoreCase))
            {
                // Printer busy, offline, or state unknown: leave the
                // job queued. It stays "ready" on the dashboard and
                // is picked up on a later poll. No report, no spam.
                continue;
            }

            var refusal = Safety.InterlockRefusal(job, live);
            if (refusal is not null)
            {
                await ReportTerminalAsync(new JobReport
                {
                    JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                    Status = "refused_unsafe", Reason = refusal,
                }, ct);
                continue;
            }

            // Carry the job out: download (verified) → upload → start.
            var tempPath = Path.Combine(Config.TempDir,
                FileNames.DispatchTempName(job.JobKey, SanitizeFileName(Path.GetFileName(job.FileName))));
            var (dlOk, dlReason) = await _dashboard.DownloadFileAsync(job.FileUrl, tempPath, job.FileSha256, ct);
            if (!dlOk)
            {
                await ReportTerminalAsync(new JobReport
                {
                    JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                    Status = "failed", Reason = dlReason,
                }, ct);
                continue;
            }

            // (B) download done: if preempt started during
            // it, do not launch the send region.
            if (UpdatePreempting) { Cleanup(tempPath); return; }
            var fileName = Path.GetFileName(tempPath);
            // UPDATE-WHILE-PRINTING (2026.1206.1806): this
            // cache-check → upload → start region IS the send
            // — mark it so an update install waits it out
            // instead of restarting mid-transfer. The download
            // above is deliberately OUTSIDE the marker: a
            // restart mid-download is harmless (SHA-verified
            // re-download), and only the printer-bound half
            // may block an install.
            // SEND SERIALIZE (2026.1212.1006): one in-flight
            // send per printer across BOTH send paths. Held by
            // another job = stays queued for a later poll,
            // never a second concurrent send to one printer.
            if (!C3DBridge.Printers.PrinterSendGate.TryClaimNew(job.PrinterName, job.JobKey, out var sendHolder))
            {
                Program.Log($"Job {job.JobKey}: printer '{job.PrinterName}' already has a send in flight (job {sendHolder}); waiting queued.");
                Cleanup(tempPath);
                continue;
            }
            var readySendSucceeded = false;
            try
            {
            BeginSend($"upload of job {job.JobKey} to '{job.PrinterName}'");
            // Drop-all & reset: linked token registered per job.
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            SendRegistry.Register(job.PrinterName, job.JobKey, sendCts);
            var sendCt = sendCts.Token;
            try
            {
            // G1 CACHED-FILE REPRINT (2026.1202.1785-fleet-
            // hub-parity): the download above was SHA-256-
            // verified — this check runs AFTER that and never
            // skips it. When the exact file is already on the
            // printer (fresh listing + journal MD5 match), the
            // upload is skipped and the start below still runs
            // for the cached file. Any doubt uploads exactly
            // as before.
            var (cacheHit, cacheDetail) = await CachedFileReprint.TrySkipUploadAsync(adapter, tempPath, fileName, sendCt);
            if (cacheHit)
            {
                Program.Log($"Job {job.JobKey} upload skipped: {cacheDetail}");
            }
            else
            {
                Program.Log($"Job {job.JobKey} {cacheDetail}");
                var (upOk, upReason) = await adapter.UploadFileAsync(tempPath, fileName, sendCt);
                // 2026.1213.2200: journal-exact cached start parity
                // with FarmPoller — FTPS 421 must not fail a job
                // whose exact bytes are already on the printer.
                if (!upOk && CachedFileReprint.JournalExactMatch(adapter, tempPath, fileName))
                {
                    Program.Log($"Job {job.JobKey}: FTPS upload blocked ({upReason}) but exact file cached on '{adapter.Name}' — starting cached file via MQTT.");
                    upOk = true;
                }
                if (!upOk)
                {
                    Cleanup(tempPath);
                    await ReportTerminalAsync(new JobReport
                    {
                        JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                        Status = "failed", Reason = upReason,
                    }, ct);
                    // BRIDGE-CONFIG HEALTH (2026.1109.2139): an
                    // FTPS upload failure is an error report too
                    // (upload_failed, source upload, with job_id).
                    await _errorReporter.ReportAsync("upload_failed", "error", "upload",
                        $"Upload of job {job.JobKey} to '{job.PrinterName}' failed.", upReason, job.JobKey, "", ct);
                    continue;
                }
            }

            // FARM REWRITE (2026.1117.2136, B1): DashboardJob
            // carries no AMS slot, so the tray is null — a
            // Bambu start refuses that rather than defaulting
            // to tray 0. The dashboard forces the bridge/jobs
            // mirror's safety_verdict to 'held', so this path
            // never starts a farm job; the refusal is the safe
            // behaviour if a ready non-farm job ever arrives
            // here without a slot.
            var plateTok = BuildPlate.ReadFromPlate(tempPath);
            var (startOk, startReason) = await adapter.StartPrintAsync(fileName, job.JobKey, sendCt, tempPath, trayIndex: null, buildPlateType: plateTok.Length > 0 ? plateTok : BuildPlate.DefaultBambu);
            if (startOk) readySendSucceeded = true;
            if (!startOk)
            {
                Cleanup(tempPath);
                await ReportTerminalAsync(new JobReport
                {
                    JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                    Status = "failed", Reason = startReason,
                }, ct);
                continue;
            }
            }
            finally
            {
                SendRegistry.Unregister(job.JobKey);
                EndSend();
                // (F) success: gate released after _active
                // is set below, never before.
                if (!readySendSucceeded)
                    C3DBridge.Printers.PrinterSendGate.Release(job.PrinterName, job.JobKey);
            }
            }
            catch
            {
                // BeginSend/Register threw before the inner
                // finally existed: release, never leak the gate.
                SendRegistry.Unregister(job.JobKey);
                if (!readySendSucceeded)
                    C3DBridge.Printers.PrinterSendGate.Release(job.PrinterName, job.JobKey);
                throw;
            }
            try
            {
                _active[job.PrinterName] = new ActiveJob(job, adapter, tempPath,
                    DateTime.UtcNow, false, -1, DateTime.MinValue, DateTime.UtcNow);
            }
            finally
            {
                C3DBridge.Printers.PrinterSendGate.Release(job.PrinterName, job.JobKey);
            }
            await _dashboard.ReportJobAsync(new JobReport
            {
                JobKey = job.JobKey, OrderId = job.OrderId, PrinterName = job.PrinterName,
                Status = "started", Reason = $"Start command forwarded to '{job.PrinterName}'. Printing is confirmed by later status polls.",
            }, ct);
            Program.Log($"Job {job.JobKey} (order {job.OrderId}) started on '{job.PrinterName}'.");
        }
    }

    private async Task MonitorActiveJobsAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        foreach (var printerName in _active.Keys.ToList())
        {
            var active = _active[printerName];
            if (!statuses.TryGetValue(printerName, out var live))
                continue;

            if (live.State == "printing")
            {
                active = active with { PrintConfirmed = true, LastSeenOnline = DateTime.UtcNow };
                _active[printerName] = active;
                var pct = live.ProgressPercent ?? -1;
                if (pct >= 0 && (Math.Abs(pct - active.LastReportedPercent) >= 5 ||
                    DateTime.UtcNow - active.LastProgressReport >= TimeSpan.FromMinutes(5)))
                {
                    _active[printerName] = active with { LastReportedPercent = pct, LastProgressReport = DateTime.UtcNow };
                    await _dashboard.ReportJobAsync(new JobReport
                    {
                        JobKey = active.Job.JobKey, OrderId = active.Job.OrderId, PrinterName = printerName,
                        Status = "progress", ProgressPercent = pct,
                    }, ct);
                }
                continue;
            }

            if (live.State == "idle" && active.PrintConfirmed)
            {
                // Printer went idle after printing: the print finished.
                await FinishActiveAsync(printerName, active, "completed", "Print finished (printer idle after printing).", null, ct);
                continue;
            }

            if (live.State == "error")
            {
                var snapshot = await TrySnapshotAsync(active.Adapter, ct);
                await FinishActiveAsync(printerName, active, "failed",
                    $"Printer '{printerName}' reports an error: {live.Detail}", snapshot, ct);
                continue;
            }

            if (live.State == "offline")
            {
                if (DateTime.UtcNow - active.LastSeenOnline >= TimeSpan.FromMinutes(10))
                {
                    await FinishActiveAsync(printerName, active, "failed",
                        $"Lost contact with printer '{printerName}' for over 10 minutes during a print.", null, ct);
                }
                continue;
            }

            if (live.State == "idle" && !active.PrintConfirmed &&
                DateTime.UtcNow - active.StartedAt >= TimeSpan.FromMinutes(2))
            {
                await FinishActiveAsync(printerName, active, "failed",
                    $"Printer '{printerName}' did not start printing within 2 minutes of the start command.", null, ct);
                continue;
            }

            if (live.State != "offline")
            {
                _active[printerName] = active with { LastSeenOnline = DateTime.UtcNow };
            }
        }
    }

    /// <summary>Camera auto-discovery (2275 snapshot,
    /// 2276 feed). For each adapter, once per Worker
    /// startup, ask it for a discovered snapshot URL and
    /// a discovered feed URL. A returned URL is persisted ONLY to the
    /// local bridge-config.json on this PC (as that printer's
    /// snapshot_url, with snapshot_auto_discovered=true), and
    /// only when the freshly loaded config still has no URL
    /// for that printer — an owner-set URL is never
    /// overwritten, including by a race with a Configure save.
    /// No config, credential, or URL is sent to the dashboard
    /// or logged: only the snapshot JPEG itself (with its
    /// source label) goes to the dashboard, as in 2274, and
    /// only the printer name and source label are logged.
    /// A discovery miss leaves the URL blank, so no snapshot
    /// is sent — never a fake image. AUTO BED CHECK
    /// (2026.1118.2137, B3): the startup run seeds the
    /// per-printer discovery clock; a snapshot request with
    /// no known URL re-runs discovery for that printer only
    /// (DiscoverCameraUrlsForAsync, via CaptureBedSnapshotsAsync),
    /// at most once per 10 minutes per printer.</summary>
    private async Task DiscoverCameraUrlsAsync(CancellationToken ct)
    {
        foreach (var adapter in _printers.All)
        {
            await DiscoverCameraUrlsForAsync(adapter, ct);
            _lastCameraDiscoveryUtc[adapter.Name] = DateTime.UtcNow;
        }
    }

    /// <summary>One printer's camera discovery pass (snapshot +
    /// feed), shared by the startup run above and the B3 retry
    /// in CaptureBedSnapshotsAsync. Same rules in both cases:
    /// never overwrite an owner-set URL, persist a discovered
    /// URL to the LOCAL bridge config only, log the outcome
    /// with the source label only, never a URL or credential.</summary>
    private async Task DiscoverCameraUrlsForAsync(IPrinterAdapter adapter, CancellationToken ct)
    {
        // Snapshot (2275). A miss here must NOT skip
        // feed discovery below: a printer can have a
        // feed even when its snapshot check missed, and
        // an owner-set snapshot must not block feed
        // discovery either.
        string? url = null;
        try { url = await adapter.TryAutoDiscoverSnapshotUrlAsync(ct); }
        catch { url = null; }
        if (!string.IsNullOrWhiteSpace(url))
        {
            var (loaded, error) = Config.Load();
            if (loaded is null)
            {
                Program.Log($"Camera auto-discovery for '{adapter.Name}': discovered a snapshot URL but could not reload the local config to save it ({error}). It will be used for this run only.");
            }
            else
            {
                var idx = loaded.Printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && string.IsNullOrWhiteSpace(loaded.Printers[idx].SnapshotUrl))
                {
                    var printers = loaded.Printers.ToList();
                    printers[idx] = printers[idx] with { SnapshotUrl = url, SnapshotAutoDiscovered = true };
                    try
                    {
                        Config.Save(loaded with { Printers = printers });
                        Program.Log($"Camera auto-discovery for '{adapter.Name}': snapshot URL saved to the local bridge config only (source: {adapter.SnapshotSource}).");
                    }
                    catch (Exception ex)
                    {
                        Program.Log($"Camera auto-discovery for '{adapter.Name}': discovered a snapshot URL but could not save it locally ({ex.Message}). It will be used for this run only.");
                    }
                }
            }
        }

        // Feed (2276): same once-per-startup rule, same
        // local-only persistence, same never-overwrite
        // rule. Only the feed TYPE is ever logged —
        // never a URL, never a credential. An RTSP/other
        // feed returns no URL (FeedUrl is null) but still
        // reports its type, so Bed View knows to keep
        // showing snapshots instead of a broken feed.
        // For Snapmaker, snapshot discovery above already
        // ran the shared webcam-list pass, so this call
        // simply returns the feed found there.
        string? feedUrl = null;
        try { feedUrl = await adapter.TryAutoDiscoverFeedAsync(ct); }
        catch { feedUrl = null; }
        if (!string.IsNullOrWhiteSpace(feedUrl))
        {
            var (loaded2, error2) = Config.Load();
            if (loaded2 is null)
            {
                Program.Log($"Camera feed discovery for '{adapter.Name}': discovered a feed but could not reload the local config to save it ({error2}). It will be used for this run only.");
            }
            else
            {
                var idx2 = loaded2.Printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
                if (idx2 >= 0 && string.IsNullOrWhiteSpace(loaded2.Printers[idx2].StreamUrl))
                {
                    var printers2 = loaded2.Printers.ToList();
                    printers2[idx2] = printers2[idx2] with { StreamUrl = feedUrl, StreamAutoDiscovered = true };
                    try
                    {
                        Config.Save(loaded2 with { Printers = printers2 });
                        Program.Log($"Camera feed discovery for '{adapter.Name}': feed saved to the local bridge config only (type: {adapter.FeedType}).");
                    }
                    catch (Exception ex)
                    {
                        Program.Log($"Camera feed discovery for '{adapter.Name}': discovered a feed but could not save it locally ({ex.Message}). It will be used for this run only.");
                    }
                }
            }
        }
        else if (adapter.FeedUrl is null && adapter.FeedType != "none")
        {
            Program.Log($"Camera feed discovery for '{adapter.Name}': feed type is {adapter.FeedType}; no embeddable feed URL, snapshots remain the fallback.");
        }
    }

    /// <summary>2026.1207.0741-snapshot-while-printing: the
    /// bed-snapshot attempt gate, public so the harness
    /// tests the real decision (no InternalsVisibleTo in
    /// this repo; harnesses use public members only). An
    /// explicit admin refresh request is served in ANY
    /// printer state (idle, printing, paused, or no live
    /// status at all) — the admin asked for a current
    /// picture, and the grab works in any state (the
    /// print-watch path already grabs frames from printing
    /// printers). The automatic once-a-minute cadence stays
    /// idle-only: with no unserved request, only an idle
    /// printer past its 1-minute throttle is attempted. A
    /// refresh request bypasses the throttle exactly once,
    /// as before.
    /// Bed safety is unchanged: a snapshot arriving at the
    /// dashboard NEVER confirms a bed on its own, and the
    /// dashboard's confirm_bed_from_view still requires the
    /// printer idle, the job queued/paused, a fresh snapshot,
    /// and the admin attesting from the image itself — so a
    /// printing snapshot (which shows the print on the bed)
    /// can never be misread as vacant-bed proof.</summary>
    public static bool ShouldAttemptBedSnapshot(string? state, bool refreshRequested, DateTime? lastAttempt, DateTime now)
    {
        if (refreshRequested) return true;
        if (!string.Equals(state, "idle", StringComparison.OrdinalIgnoreCase)) return false;
        if (lastAttempt.HasValue && now - lastAttempt.Value < TimeSpan.FromMinutes(1)) return false;
        return true;
    }

    /// <summary>Bed View capture (2274, source labels 2275). For each adapter
    /// — at most once a minute while its printer is idle, or at
    /// once on an explicit admin refresh request, in any state
    /// (2026.1207.0741-snapshot-while-printing) — try the
    /// adapter's snapshot URL (owner-set, or auto-discovered
    /// in 2275) and push the
    /// JPEG to the dashboard bed-snapshot route. An explicit
    /// admin refresh request is served in ANY state, not just
    /// idle — the admin asked for a current picture to watch
    /// the print, and the grab works while printing. A null return
    /// (no snapshot URL, unreachable URL, non-JPEG, too large)
    /// means no snapshot is sent — never a placeholder. A
    /// snapshot arriving at the dashboard NEVER confirms a bed
    /// on its own; a human must confirm from the image, and
    /// only a fresh snapshot on an idle printer counts there.
    /// No credentials are in the payload. AUTO BED CHECK
    /// (2026.1118.2137): B1 — the U1 gets the same chamber-light
    /// ensure as Bambu (Moonraker SET_LED, same 10-minute
    /// throttle); B2 — a null return is reported to the dashboard
    /// as snapshot_failed with the adapter's reason code (only on
    /// a refresh request or a reason change; 15-minute throttle
    /// underneath); B3 — a snapshot request with no known URL
    /// re-runs camera discovery, at most once per 10 minutes
    /// per printer. The bridge NEVER sends bed_vacant here or
    /// anywhere else.</summary>
    private async Task CaptureBedSnapshotsAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // 0.9.6: pending admin Refresh requests (best effort;
        // null on any failure means normal cadence only).
        Dictionary<string, long>? refreshRequests = null;
        try { refreshRequests = await _dashboard.GetCameraRefreshRequestsAsync(ct); } catch { refreshRequests = null; }
        foreach (var adapter in _printers.All)
        {
            // 2026.1207.0741-snapshot-while-printing: an explicit
            // admin refresh request is checked BEFORE the idle
            // gate and is served in ANY printer state — the
            // admin asked for a current picture (to watch the
            // print), and the grab works in any state (the
            // print-watch path already grabs frames from
            // printing printers every 2 minutes). The automatic
            // once-a-minute cadence stays idle-only. A fresh
            // (unserved) refresh request bypasses the
            // once-a-minute throttle exactly once; normal
            // cadence applies otherwise.
            var refreshRequested = false;
            if (refreshRequests is not null &&
                refreshRequests.TryGetValue(adapter.Ip.ToLowerInvariant(), out var reqUnix) &&
                (!_cameraRefreshServed.TryGetValue(adapter.Ip.ToLowerInvariant(), out var servedUnix) || reqUnix > servedUnix))
            {
                refreshRequested = true;
                _cameraRefreshServed[adapter.Ip.ToLowerInvariant()] = reqUnix;
            }
            statuses.TryGetValue(adapter.Name, out var live);
            DateTime? lastAttempt = _lastBedSnapshotAttempt.TryGetValue(adapter.Name, out var last) ? last : null;
            if (!ShouldAttemptBedSnapshot(live?.State, refreshRequested, lastAttempt, now))
                continue;
            _lastBedSnapshotAttempt[adapter.Name] = now;
            // AUTO BED CHECK (2026.1118.2137, B3): a snapshot
            // request with no known snapshot URL re-runs camera
            // discovery for this printer, at most once per 10
            // minutes (seeded by the startup run). Never
            // overwrites an owner-set URL; the outcome is logged
            // the same way as the startup run.
            // QUEUE-CLEARING (2026.1206.1803, item 9): refresh
            // the dashboard-recorded address rung for the
            // camera ladder before the grab, so a printer that
            // moved gets its recorded address tried.
            SetRecordedIp(adapter);
            if (!adapter.HasKnownSnapshotUrl &&
                (!_lastCameraDiscoveryUtc.TryGetValue(adapter.Name, out var lastDiscovery) ||
                 now - lastDiscovery >= TimeSpan.FromMinutes(10)))
            {
                _lastCameraDiscoveryUtc[adapter.Name] = now;
                await DiscoverCameraUrlsForAsync(adapter, ct);
            }
            // GATE-LIGHT BUILD (2026.1105): for Bambu printers,
            // make sure the chamber light is verified on before
            // grabbing the frame — a dark frame is not bed
            // evidence. The ensure is throttled inside the
            // adapter (at most once per 10 minutes while not
            // verified on). A failed ensure logs inside the
            // adapter and the grab still runs, so a dark frame
            // is visible in the log instead of no frame at all.
            // AUTO BED CHECK (2026.1118.2137, B1): the U1 gets
            // the same ensure via its Moonraker SET_LED cavity
            // light (EnsureCavityLightOnAsync, same throttle);
            // a failed U1 ensure likewise logs and the grab
            // still runs.
            var lightVerified = true;
            if (adapter is BambuAdapter bambu)
            {
                var lit = await bambu.EnsureChamberLightOnAsync(ct);
                if (!lit)
                {
                    lightVerified = false;
                    Program.Log($"Bed View: chamber light on '{adapter.Name}' is not verified on; grabbing the snapshot anyway (frame may be dark).");
                }
            }
            else if (adapter is SnapmakerAdapter snapmaker)
            {
                var lit = await snapmaker.EnsureCavityLightOnAsync(ct);
                if (!lit)
                {
                    lightVerified = false;
                    Program.Log($"Bed View: cavity light on '{adapter.Name}' is not verified on; grabbing the snapshot anyway (frame may be dark).");
                }
            }
            byte[]? bytes;
            try { bytes = await adapter.TryGetSnapshotAsync(ct); }
            catch
            {
                // Adapters return null on failure rather than
                // throwing; a throw here is unexpected (or a
                // shutdown cancellation, which rethrows inside
                // the adapter). Report only when the adapter
                // recorded a reason and this is not a shutdown.
                if (!ct.IsCancellationRequested)
                    await ReportSnapshotFailureAsync(adapter, refreshRequested, lightVerified, ct);
                continue;
            }
            if (bytes is null)
            {
                await ReportSnapshotFailureAsync(adapter, refreshRequested, lightVerified, ct);
                continue;
            }
            // U1 CONTROL P4 (unchanged-frame dedup): do
            // not re-upload an identical bed picture. The
            // dashboard already shows this frame; pushing
            // it again every tick wastes bandwidth and
            // cycles the same picture. A refresh request
            // still forces a push (the operator asked for
            // a fresh picture), and a changed frame always
            // pushes. A skipped push is silent — it is not
            // a failure, so nothing is reported.
            var snapshotHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!refreshRequested &&
                _lastBedSnapshotHash.TryGetValue(adapter.Name, out var lastHash) &&
                string.Equals(lastHash, snapshotHash, StringComparison.Ordinal))
            {
                continue;
            }
            _lastBedSnapshotHash[adapter.Name] = snapshotHash;
            var (ok, status) = await _dashboard.PushBedSnapshotAsync(new CameraSnapshot
            {
                PrinterName = adapter.Name,
                PrinterIp = adapter.Ip,
                PrinterType = adapter.Type,
                CapturedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                SnapshotBase64 = Convert.ToBase64String(bytes),
                SnapshotSource = adapter.SnapshotSource,
                FeedType = adapter.FeedType,
                FeedUrl = adapter.FeedUrl,
                CameraAvailable = live?.CameraAvailable ?? false,
            }, ct);
            if (!ok && status == System.Net.HttpStatusCode.NotFound)
            {
                _bedSnapshotEndpointMissing = true;
                _bedSnapshotEndpointMissingSince = DateTime.UtcNow;
                Program.Log("Bed View: dashboard bed-snapshot route missing (usually a deploy window). Snapshots paused; retry in 10 minutes.");
            }
        }
    }

    /// <summary>AUTO BED CHECK (2026.1118.2137, B2): report a
    /// failed bed snapshot to the dashboard (error_code
    /// snapshot_failed, source = printer name, detail = the
    /// SnapshotRules reason code, with ";light_not_verified"
    /// appended when the light ensure failed — a secondary note
    /// only, never the reason). Reported only when a fetch was
    /// actually attempted and returned null AND a refresh was
    /// requested for this printer OR the reason changed since
    /// the last report for this printer; the ErrorReporter
    /// underneath throttles repeats of the same
    /// error_code+source within 15 minutes, so a stuck camera
    /// cannot flood the dashboard. KNOWN INTERACTION: a reason
    /// change inside that 15-minute window is recorded here as
    /// reported but may be dropped by the ErrorReporter's
    /// throttle — the dashboard already holds a fresh
    /// snapshot_failed alert for that printer in that window,
    /// with the earlier reason. The bridge NEVER sends
    /// bed_vacant — ReportSafetyAsync is untouched (job_id +
    /// ams_match only).</summary>
    /// <summary>AI FAILURE DETECTION (2026.1206.1807-failure-
    /// detection): the print-watch path. For each farm job
    /// whose print has confirmed started and whose printer
    /// is live-printing, at most once every 2 minutes per
    /// printer, grab a snapshot and feed it to the
    /// FailureWatch (baseline + two-frame confirmation +
    /// ignore + dedupe + auto-pause gate all live there).
    /// The chamber/cavity light ensure is the same pattern
    /// as the bed path — a dark frame is not failure
    /// evidence — and a failed ensure logs and the grab
    /// still runs. A null / non-JPEG / oversize snapshot is
    /// skipped silently: no frame, no verdict, no false
    /// alarm. The bed-snapshot path is untouched by this
    /// one — its AUTOMATIC cadence stays idle-only (an
    /// explicit admin refresh request is the only exception,
    /// served in any state since
    /// 2026.1207.0741-snapshot-while-printing). A confirmed
    /// detection is logged by the watch itself.</summary>
    private async Task CapturePrintSnapshotsAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var active = _farmPoller.ActivePrintingJobs();
        var activeJobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (job, adapter) in active)
        {
            activeJobIds.Add(job.JobId);
            if (!statuses.TryGetValue(adapter.Name, out var live) ||
                !string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase))
                continue;
            if (_lastPrintSnapshotAttempt.TryGetValue(adapter.Name, out var last) &&
                now - last < TimeSpan.FromMinutes(2))
                continue;
            _lastPrintSnapshotAttempt[adapter.Name] = now;
            // QUEUE-CLEARING (2026.1206.1803, item 9): refresh
            // the dashboard-recorded address rung for the
            // camera ladder before the grab, same as the bed
            // path — a printer that moved gets its recorded
            // address tried.
            SetRecordedIp(adapter);
            // GATE-LIGHT BUILD (2026.1105) + AUTO BED CHECK
            // (2026.1118.2137, B1): same light ensure as the
            // bed path (Bambu chamber light, U1 cavity light,
            // throttled inside the adapter). A failed ensure
            // logs inside the adapter and the grab still runs.
            if (adapter is BambuAdapter bambu)
            {
                if (!await bambu.EnsureChamberLightOnAsync(ct))
                    Program.Log($"Print watch: chamber light on '{adapter.Name}' is not verified on; grabbing the snapshot anyway (frame may be dark).");
            }
            else if (adapter is SnapmakerAdapter snapmaker)
            {
                if (!await snapmaker.EnsureCavityLightOnAsync(ct))
                    Program.Log($"Print watch: cavity light on '{adapter.Name}' is not verified on; grabbing the snapshot anyway (frame may be dark).");
            }
            byte[]? bytes;
            try { bytes = await adapter.TryGetSnapshotAsync(ct); }
            catch { continue; }
            // Same snapshot validity as the bed path and the
            // dashboard route (CONTRACT.md §U.1): a JPEG of
            // 100 bytes–2 MB, SOI marker. Anything else is
            // no frame, not a verdict.
            if (bytes is null || bytes.Length < 100 || bytes.Length > 2_000_000 ||
                bytes[0] != 0xFF || bytes[1] != 0xD8)
                continue;
            var progress = live.ProgressPercent is double p
                ? (int)Math.Clamp(Math.Round(p), 0, 100)
                : 0;
            await _failureWatch.ProcessAsync(job, adapter, bytes, progress, DateTimeOffset.UtcNow, ct);
        }
        _failureWatch.Prune(activeJobIds);
    }

    private async Task ReportSnapshotFailureAsync(IPrinterAdapter adapter,
        bool refreshRequested, bool lightVerified, CancellationToken ct)
    {
        var reason = adapter.LastSnapshotError ?? SnapshotRules.NoSnapshotSource;
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B9):
        // do NOT report the P4 freshness guard as
        // snapshot_failed — skip reporting when the reason is
        // "stale" (SnapmakerAdapter: the stock camera's
        // monitor.jpg can be hours old right after the monitor
        // session (re)connects, so the bridge correctly refuses
        // a stale picture). The 19 occurrences are the monitor
        // session restarting, not failed grabs. STILL OWED from
        // the PC: the keepalive-restart investigation (why the
        // monitor session restarts that often).
        if (string.Equals(reason, "stale", StringComparison.OrdinalIgnoreCase))
        {
            if (_staleSnapshotSkipLogged.Add(adapter.Name))
                Program.Log($"[snapshot] Printer '{adapter.Name}': stale monitor picture refused (freshness guard) — not reported as snapshot_failed.");
            return;
        }
        if (!refreshRequested &&
            _lastSnapshotFailureReported.TryGetValue(adapter.Name, out var lastReported) &&
            string.Equals(reason, lastReported, StringComparison.Ordinal))
            return;
        _lastSnapshotFailureReported[adapter.Name] = reason;
        var detail = lightVerified ? reason : reason + ";" + SnapshotRules.LightNotVerified;
        var message = $"Snapshot failed for printer '{adapter.Name}': {SnapshotRules.DescribeReason(reason)}.";
        if (!lightVerified)
            message += " The printer light was not verified on before the grab, so the frame may have been dark.";
        await _errorReporter.ReportAsync("snapshot_failed", "error", adapter.Name, message, detail, "", "", ct);
    }

    private async Task<byte[]?> TrySnapshotAsync(IPrinterAdapter adapter, CancellationToken ct)
    {
        // QUEUE-CLEARING (2026.1206.1803, item 9): refresh
        // the dashboard-recorded address rung for the camera
        // ladder before the grab, same as the Bed View path.
        SetRecordedIp(adapter);
        try
        {
            var bytes = await adapter.TryGetSnapshotAsync(ct);
            if (bytes is null || bytes.Length > 2_000_000) return null;
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 9):
    /// refresh a Bambu adapter's dashboard-recorded address
    /// (machine-config printer_ip, serial-matched) so its
    /// camera ladder tries that rung. The recorded address
    /// is read fresh from MachineConfigSync.RecordedPrinters
    /// on every snapshot attempt — a printer that moved is
    /// picked up within a minute, and a printer with no
    /// recorded address keeps a null rung (the ladder
    /// behaves exactly as before). Never throws; a
    /// non-Bambu adapter is untouched.</summary>
    private void SetRecordedIp(IPrinterAdapter adapter)
    {
        try
        {
            if (adapter is BambuAdapter bambu)
                bambu.RecordedIp = SelfTestRunner.ResolveRecordedIp(adapter, _machineConfigSync.RecordedPrinters);
        }
        catch
        {
            // A recorded-address lookup must never break a
            // snapshot attempt; the ladder runs without it.
        }
    }

    private async Task FinishActiveAsync(string printerName, ActiveJob active,
        string status, string reason, byte[]? snapshot, CancellationToken ct)
    {
        _active.Remove(printerName);
        Cleanup(active.TempPath);
        await ReportTerminalAsync(new JobReport
        {
            JobKey = active.Job.JobKey, OrderId = active.Job.OrderId, PrinterName = printerName,
            Status = status, Reason = reason,
            SnapshotBase64 = snapshot is null ? null : Convert.ToBase64String(snapshot),
        }, ct);
        Program.Log($"Job {active.Job.JobKey} on '{printerName}': {status} — {reason}");
    }

    private async Task ReportTerminalAsync(JobReport report, CancellationToken ct)
    {
        _terminalReported.Add(report.JobKey);
        if (_dashboard.HasKey)
            await _dashboard.ReportJobAsync(report, ct);
        else
            Program.Log($"[local] Job {report.JobKey}: {report.Status} — {report.Reason}");
    }

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static string SanitizeFileName(string name)
    {
        // FARM REWRITE (2026.1117.2136, B5): invalid filename
        // characters are replaced with a hyphen, never an
        // underscore (the old '_' replacement could itself
        // introduce an underscore into a printer-bound name),
        // and underscores already in the name are hyphenated
        // too — mirroring FarmPoller's rule.
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '-');
        name = FileNames.Hyphenate(name);
        return string.IsNullOrWhiteSpace(name) ? "print-file" : name;
    }
}
