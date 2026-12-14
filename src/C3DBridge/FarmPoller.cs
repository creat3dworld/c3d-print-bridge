// C3D Print Bridge — farm job poller (AUTO-START BUILD,
// 2026.1029 farm-auto).
//
// SECOND STAGE: this poller IS the single print starter for
// farm jobs. The dashboard Print Farm tab serves farm/jobs
// with a dispatch map (start / pause / stop) and a file
// reference per job, and the dashboard Start already gates
// on AMS-confirmed + printer connected before it dispatches
// (the bed gate is gone dashboard-side in 0279 and
// bridge-side in 2026.1125.1766). This poller is the bridge side:
//
//  - Poll GET /wp-json/c3d-shipping/v1/farm/jobs.
//  - AMS SAFETY REPORT (2026.1109): for every queued job
//    on a printer this bridge serves, evaluate the AMS
//    match from live telemetry and POST a proven verdict
//    (ams_match true/false) to farm/safety-report, so the
//    dashboard's ams_confirmed flag can clear with no
//    manual AMS confirmation. A verdict is only ever a
//    proven match or a proven contradiction — incomparable
//    values or missing data report nothing, never a guess.
//    bed_vacant is NEVER reported: the bridge cannot see
//    the bed, so the bed check stays manual.
//  - For dispatch=start: resolve the printer by name, then
//    by IP (never a substitute), require it idle right now,
//    require the AMS dashboard safety flag (the bed flag no
//    longer gates — 2026.1125.1766), require a live AMS
//    contradiction check (only when the printer actually
//    reports AMS data), require a sliced G-code file whose
//    recorded model matches the target printer (known
//    mismatch = hold), download it over the authenticated
//    farm/file route with a SHA-256 check, upload it to
//    the printer, and forward the start — then report
//    'started' (the dashboard flips to 'printing' only on
//    that report) or 'failed' with the reason. A started
//    job is then monitored: printing → idle means finished,
//    error means failed, 10 minutes offline means failed,
//    never printing within 2 minutes means failed.
//  - CONTRACT-GAPS BUILD (2026.1201.1783): reconcile
//    unstarted farm jobs every poll. A job this bridge did
//    not start (manual start, another bridge, or a job
//    running across a bridge restart) is adopted while the
//    printer is live-printing — one 'printing' farm job
//    matching the printer by IP or name, exactly one —
//    and then monitored for its finish like a started job.
//    A printer already idle with a finish word (FINISH on
//    Bambu, complete on Snapmaker) and exactly one 'printing'
//    farm job gets a 'finished' report at once; a FAILED word
//    gets a 'failed' report. Anything else reports nothing —
//    the bridge never guesses a finish.
//  - For dispatch=pause/stop: execute via the brand
//    adapter (Moonraker pause/cancel; Bambu MQTT pause/
//    stop) and report 'paused' / 'finished', or
//    'control_failed' with the command named so the
//    dashboard keeps the dispatch pending for retry.
//  - For controls (lights/home/power/reboot): lights
//    execute on Snapmaker (SET_LED) and Bambu (ledctrl);
//    home/power execution is GATED on the bridge's
//    home_power_allowed flag (owner A7 decision, default
//    off) — a gated intent is reported as gated, never
//    executed, never silently dropped. Power has no
//    verified execution path on any brand even when the
//    flag is on. Reboot executes on Bambu (MQTT system
//    reboot) and Snapmaker (Moonraker POST /machine/reboot)
//    behind a live-state gate — only an idle or errored
//    printer is rebooted, never a printing or paused one;
//    generic adapters report not supported.
//
// SINGLE STARTER RULE: this poller is the ONLY farm-job
// starter. GET bridge/jobs stays a read-only mirror whose
// safety_verdict is forced 'held' on purpose, and the
// Worker path never sees a 'ready' farm job — so no job
// can ever start twice. Nothing here emits 'ready'.
//
// What this stage NEVER does:
//  - Never uploads a 3MF, an unsliced file, or a file
//    sliced for another printer model.
//  - Never starts on an unconfirmed gate, a busy printer,
//    or a file that failed its SHA-256 check.
//  - Never substitutes another printer, never guesses a
//    file from a title, never slices anything.

using System.Collections.Concurrent;
using System.Globalization;
using C3DBridge.Printers;

namespace C3DBridge;

public sealed class FarmPoller
{
    private readonly DashboardClient _dashboard;
    private readonly PrinterRegistry _printers;
    private readonly BridgeConfig _config;
    private readonly ErrorReporter _errors;
    private readonly HashSet<string> _loggedHold = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loggedDispatch = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles):
    /// job+gate pairs whose bypass line was already logged
    /// this run. A bypass is logged once per job per gate —
    /// the same once-per-job convention as _loggedHold /
    /// _loggedDispatch: the dispatch loop re-evaluates a queued
    /// job every poll, so logging every skip would spam one
    /// line per gate per poll for a held job. The first skip
    /// is always in the log, so a bypass is never silent.</summary>
    private readonly HashSet<string> _loggedGateBypass = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>AMS SAFETY REPORT (2026.1109): true once the
    /// dashboard has answered the safety-report route with
    /// 404 — the route is not installed on that dashboard —
    /// so the reporter stops posting until restart instead
    /// of spamming a missing endpoint every poll, exactly
    /// like the bed-snapshot rule.</summary>
    private bool _safetyEndpointMissing;
    private readonly ConcurrentDictionary<string, byte> _startedFarm = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FarmActive> _activeFarm = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B12): the persisted active-farm store (farm-active.json)
    /// — active jobs survive a bridge restart, so a completion
    /// is re-sent instead of lost. B10: the last poll problem
    /// + when it was logged, so a failed poll logs once per
    /// outage instead of every tick.</summary>
    private readonly FarmActiveStore _farmActiveStore = FarmActiveStore.ForAppDir(Config.AppDir);
    private string? _lastPollProblem;
    private DateTime _lastPollProblemLoggedUtc = DateTime.MinValue;

    /// <summary>NETWORK DISCOVERY (2026.1207.1648, §F.18):
    /// set by the Worker after construction (the discovery
    /// needs the IpReconciler, built after this poller). Null
    /// means no discovery on this bridge; a scan_now intent
    /// then reports failed plainly instead of being dropped.</summary>
    public NetworkDiscovery? NetworkDiscovery { get; set; }

    /// <summary>DAILY FARM SUMMARY (2026.1207.1648, §F.24):
    /// set by the Worker after construction. Null means the
    /// day's counters are not kept on this bridge.</summary>
    public DailyFarmSummary? DailySummary { get; set; }

    /// <summary>BRIDGE V2a (2026.1207): the Worker-owned
    /// collaborators, set after construction (same pattern
    /// as NetworkDiscovery / DailySummary). Null means the
    /// feature is off on this bridge — every use site
    /// null-checks, so a missing collaborator degrades to
    /// today's behaviour, never a crash.</summary>
    public OfflineQueue? OfflineQueue { get; set; }
    public SpoolTracker? SpoolTracker { get; set; }
    /// <summary>SPOOLMAN (P3, 2026.1208): the Spoolman
    /// client (config-gated, OFF by default). Null =
    /// feature off — every use site null-checks, so a
    /// missing client degrades to today's behaviour,
    /// never a crash.</summary>
    public SpoolmanClient? Spoolman { get; set; }
    public PrintHoursStore? PrintHours { get; set; }
    public BatchPlanStore? BatchPlans { get; set; }
    public PlateCache? PlateCache { get; set; }
    /// <summary>BRIDGE V2b (2026.1207, §F.37/§F.41/§F.45):
    /// first-layer observation, temperature watch, and the
    /// timelapse attach record. Null = feature off.</summary>
    public FirstLayerStore? FirstLayer { get; set; }
    public TemperatureWatchStore? TempWatch { get; set; }
    public TimelapseAttachStore? TimelapseAttaches { get; set; }

    /// <summary>OFFLINE-FIRST QUEUE (V2a, §F.27): when the
    /// farm poll last failed (MinValue = never / currently
    /// reachable). The 60-second grace runs from here.</summary>
    private DateTime _dashboardUnreachableSinceUtc = DateTime.MinValue;
    /// <summary>SHIP-BY WARNING (V2a, §F.31): job ids
    /// warned about, keyed "jobId:yyyy-MM-dd" — one
    /// warning per job per day.</summary>
    private readonly HashSet<string> _shipByWarned = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>RUNOUT SWITCH (V2a, §F.29): job ids whose
    /// current pause episode already got a runout
    /// decision (one decision per pause — the monitor
    /// re-evaluates every tick). Cleared when the print
    /// runs again or the job leaves the active set.</summary>
    private readonly HashSet<string> _runoutDecided = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>RUNOUT SWITCH (V2a): resume attempts per
    /// job id for the current pause episode (a resume
    /// that fails is retried at most 3 times, then the
    /// bridge stops deciding until the state changes).</summary>
    private readonly Dictionary<string, int> _runoutResumeAttempts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>PAUSE SOURCE (2026.1212.1639-pause-source):
    /// one paused job-report per pause episode, whichever
    /// path pauses first (dashboard control, tray,
    /// temperature watch, failure detection, runout hold,
    /// or the monitor observing a printer-initiated
    /// pause). Cleared when the print runs again or ends.</summary>
    private readonly PauseEpisodeGate _pauseEpisodes = new();
    /// <summary>PAUSE AUDIT (2026.1212.1649-pause-audit-
    /// fixes): a paused report that failed WITHOUT being
    /// queued in the outbox (4xx refusal / no outbox) is
    /// kept here with its original source + reason, and
    /// the episode gate is RELEASED — the monitor's next
    /// paused tick re-reports it verbatim instead of the
    /// claim standing over a report that never landed.
    /// Cleared when a paused report lands (or is outboxed)
    /// and when the episode ends.</summary>
    private readonly Dictionary<string, (string Source, string Reason)> _pauseReportRetry = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>BATCH MODE (V2a, §F.33): parent job ids
    /// whose batch plan was already attempted this run
    /// (a 404 / failed plan request is not retried every
    /// poll — the parent proceeds as a single
    /// multi-copy plate).</summary>
    private readonly HashSet<string> _batchPlanAttempted = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>TEMPERATURE WATCH (Bridge V2b, §F.41): job ids
    /// whose current breach episode already fired a pause +
    /// alert (one pause per episode). Cleared when every
    /// channel reads back in band, so a second genuine
    /// breach later in the same print fires again.</summary>
    private readonly HashSet<string> _tempAlerted = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>PRINTER STORAGE (Bridge V2b, §F.40): last
    /// prune attempt + last warn/critical report per printer
    /// name. A prune runs at most once an hour per printer;
    /// a warn/critical report at most once an hour (a
    /// critical prune reports at once regardless).</summary>
    private readonly Dictionary<string, DateTime> _lastStoragePruneUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastStorageReportUtc = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>BED-STILL-OCCUPIED NUDGE (2026.1207.1648,
    /// §F.26): last finished print per printer (job id +
    /// finish time), for the single 30-minute reminder.
    /// _bedNudged keys are printer + finish-tick, so one
    /// finished print nudges exactly once.</summary>
    private readonly Dictionary<string, (string JobId, DateTime FinishedUtc)> _lastFinishedByPrinter = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _bedNudged = new(StringComparer.OrdinalIgnoreCase);
    // A nudge whose delivery failed retries at most every 10
    // minutes (the dashboard endpoint may be in a deploy
    // window) — never per-tick spam, never silently lost.
    private readonly Dictionary<string, DateTime> _bedNudgeFailedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>TRAY STATUS AT A GLANCE (2026.1207.1648,
    /// §F.23): the tracked farm job's title for one printer,
    /// or null when no farm job is tracked on it (a print
    /// started outside the bridge). The tray falls back to
    /// the printer's current-job key then.</summary>
    public string? JobTitleForPrinter(string printerName) =>
        _activeFarm.TryGetValue(printerName, out var active) ? active.Job.Title : null;

    /// <summary>SCAN NOW (2026.1207.1648, §F.18): a scan
    /// already running for a scan_now intent. The intent
    /// stays pending on the dashboard until the running
    /// scan's completion reports it — a re-served intent
    /// while one runs is ignored, never a second scan.</summary>
    private bool _scanNowRunning;
    // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the
    // send (cache check -> upload -> start) runs on a
    // BACKGROUND task so a wedged upload can never stall
    // the poll loop or the health tick — so _startedFarm
    // and _activeFarm are now concurrent (the background
    // task writes them while the poll loop reads them),
    // and _sendingFarm guards against a second send for
    // the same job while one is in flight.
    // Value = send start (UTC). A claim older than the
    // 15-minute send token is stale and expires in
    // TryStartFarmJobAsync instead of blocking forever.
    private readonly ConcurrentDictionary<string, DateTime> _sendingFarm = new(StringComparer.OrdinalIgnoreCase);
    // SEND-ACK BACKGROUND PREP: TryStart prep (download/remap/
    // verify) ran sequentially on 120s dispatch token; two jobs
    // / slow site cancelled prep before launch, no report, loop.
    private readonly ConcurrentDictionary<string, DateTime> _preppingFarm = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _sendAckAt = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1211.2044-failure-recovery-cycle (Marlena Dec 11):
    // a failed send (FTPS upload / start command / background
    // send) NEVER gives up and never reports the job failed.
    // It schedules the next attempt with exponential backoff
    // (30s,60s,120s cap, unlimited — 2026.1212.1135: backoff
    // must never idle a capable printer >2 min; dashboard
    // recovery also capped 120s, double 900s waits compounded) and
    // reports held send-retry so the dashboard runs the
    // recovery sequence: colour checklist (temp-shift to a
    // printer holding the colour, reslice missing, remap),
    // auto-fix checklist, clear latched error, visual bed
    // recheck, then dispatch when backoff expires.
    private readonly ConcurrentDictionary<string, (int Attempt, DateTime NextUtc)> _sendRetry = new(StringComparer.OrdinalIgnoreCase);
    internal static int SendRetryBackoffSeconds(int attempt) =>
        Math.Min(120, 30 << Math.Min(Math.Max(attempt - 1, 0), 2));
    private async Task ScheduleSendRetryAsync(FarmJob job, IPrinterAdapter adapter, string stage, string reason, CancellationToken ct)
    {
        var attempt = _sendRetry.TryGetValue(job.JobId, out var prev) ? prev.Attempt + 1 : 1;
        var wait = SendRetryBackoffSeconds(attempt);
        var nextUtc = DateTime.UtcNow.AddSeconds(wait);
        // FTPS drain fail-fast carries retry_at_utc=<drain
        // end>: schedule the retry AT drain end, never
        // hammering inside the drain, never later than it.
        var mRetry = System.Text.RegularExpressions.Regex.Match(reason ?? "", @"retry_at_utc=([0-9T:\-\.]+Z)");
        if (mRetry.Success && DateTime.TryParse(mRetry.Groups[1].Value, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var retryAt)
            && retryAt > nextUtc)
        { nextUtc = retryAt; wait = (int)Math.Ceiling((nextUtc - DateTime.UtcNow).TotalSeconds); }
        _sendRetry[job.JobId] = (attempt, nextUtc);
        // 2026.1213.0312-send-ack-background-prep: job failure
        // count vs printer health disconnect — FTPS upload
        // failures count inside UploadFileAsync, but start-
        // command / background-send failures only incremented
        // the job attempt while printer health failures stayed
        // 0, so the dashboard FTPS-blocked guard never fired
        // and the job looped x3+. Note those here, keyed by
        // serial/name so the status push aggregate reads them.
        if (adapter is C3DBridge.Printers.BambuAdapter
            && !string.Equals(stage, "FTPS upload", StringComparison.OrdinalIgnoreCase))
            FtpsHealth.NoteFailure(string.IsNullOrWhiteSpace(adapter.SerialKey)
                ? "name:" + adapter.Name : "serial:" + adapter.SerialKey.Trim());
        var msg = $"send-retry: {stage} to '{adapter.Name}' failed (attempt {attempt}): {reason} " +
            $"Recovery cycle: colour checklist (temp-shift to printer holding colour, reslice missing colour/type, remap tray), " +
            $"auto-fix checklist, clear latched error/IP rediscover, visual bed recheck, then dispatch. " +
            $"Next automatic retry in {wait}s; job stays queued, never failed, never manual.";
        Program.Log($"[farm] Job {job.JobId} {msg}");
        try {
            if (ct.IsCancellationRequested) { using var r = new CancellationTokenSource(TimeSpan.FromSeconds(30)); await _dashboard.ReportFarmJobAsync(job.JobId, "held", msg, null, r.Token); }
            else await _dashboard.ReportFarmJobAsync(job.JobId, "held", msg, null, ct);
        } catch { /* outbox/next poll */ }
    }
    private readonly ConcurrentDictionary<string, string> _lightStates = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>BRIDGE-READS BUILD: last streaming G-code parse
    /// per printer name, for the Worker status overlay (same
    /// pattern as LightStateFor). Last-parse semantics: it
    /// describes the most recent file parsed for a job on
    /// that printer, not a live printer state.</summary>
    private readonly Dictionary<string, GcodeDeclaration> _lastParse = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): the per-printer wake throttle lives
    /// here (one attempt per 10 minutes per printer), owned
    /// by the farm poller because only the dispatch gate
    /// wakes a printer.</summary>
    private readonly PrinterWake _wake = new();

    public GcodeDeclaration? ParseFor(string printerName) =>
        _lastParse.TryGetValue(printerName, out var d) ? d : null;

    /// <summary>CONTRACT-GAPS BUILD (2026.1201.1783): the
    /// live farm job key for a printer — the JobId of the
    /// farm job this bridge is currently monitoring on it
    /// (started or adopted), or null when no job is active.
    /// The Worker overlays it onto the status projection as
    /// current_job_key, so the dashboard's
    /// reconcile_for_job can return 'same' instead of
    /// 'unknown': the record the bridge sent is the one
    /// still live on the printer. A null key is never
    /// invented — an unmonitored printer reports no key,
    /// never a guess.</summary>
    public string? CurrentJobKeyFor(string printerName) =>
        _activeFarm.TryGetValue(printerName, out var a) ? a.Job.JobId : null;

    /// <summary>AI FAILURE DETECTION (2026.1206.1807-
    /// failure-detection): the farm jobs this bridge is
    /// currently monitoring whose print has confirmed
    /// started (job + adapter per printer). The Worker's
    /// print-watch path reads this once per tick — it is
    /// the live active-print tracking, the same _activeFarm
    /// the monitor resolves finishes and failures from.
    /// Unconfirmed starts are excluded: a job whose printer
    /// has not yet reported "printing" has no print to
    /// watch, and its first snapshot would become a
    /// baseline of an empty bed.</summary>
    public IReadOnlyList<(FarmJob Job, IPrinterAdapter Adapter)> ActivePrintingJobs()
    {
        var list = new List<(FarmJob, IPrinterAdapter)>();
        foreach (var a in _activeFarm.Values)
            if (a.PrintConfirmed)
                list.Add((a.Job, a.Adapter));
        return list;
    }

    /// <summary>SPEED FIX (2026.1103): true while a farm
    /// job this bridge started has not yet been seen
    /// printing by the monitor. The Worker forces a fresh
    /// status poll on every loop tick while this is true,
    /// so "printing" is confirmed within ~one tick of the
    /// printer actually starting instead of on the next
    /// slow status tick. It goes false as soon as the
    /// monitor sees printing (or the job ends), so normal
    /// status cadence resumes on its own; the 2-minute
    /// no-start failure still bounds it, so a printer
    /// that never starts cannot hold fast polling open.
    /// Read-only: it never starts, stops, or changes a
    /// job.</summary>
    public bool HasUnconfirmedStart() =>
        _activeFarm.Values.Any(a => !a.PrintConfirmed);

    private sealed record FarmActive(
        FarmJob Job,
        IPrinterAdapter Adapter,
        DateTime StartedAt,
        bool PrintConfirmed,
        DateTime LastSeenOnline,
        // BED WATCH BUILD (2026.1109): true while a delegated
        // Bambu job waits for print confirmation — its
        // "started" report is held until printing confirms,
        // so an HMS 0300-8017 bed failure can fail the job
        // without it ever having been reported started.
        bool BedWatchPending = false,
        // 2026.1202.1785-fleet-hub-parity (G1): true when
        // this job's start skipped the upload because the
        // file was already in the printer's cache — carried
        // so the monitor's "started" report can say so.
        bool PrintedFromCache = false,
        // QUEUE-CLEARING (2026.1206.1803, item 8): the
        // remap note for this dispatch ("auto-remap: ...",
        // including the "position N (any M): tray A{n} ..."
        // lines for resolved "any" positions) — carried so
        // the bed-watch monitor's "started" report can say
        // it too. The non-delegated started report already
        // carries the note inline; the monitor's report used
        // a fixed reason with no remap note, so a
        // bed-delegated Bambu job's resolution never reached
        // the dashboard. The same carrying pattern as
        // PrintedFromCache above.
        string StartedNote = "",
        // 2026.1207.1648-farm-discovery-offline: last progress
        // the printer reported while printing + when it last
        // CHANGED (for the stuck-job flag and the interrupted
        // report's "last progress"), and whether the stuck
        // flag was already reported for this job (once only).
        double? LastProgressPercent = null,
        DateTime? LastProgressChangeUtc = null,
        bool StuckReported = false,
        // BRIDGE V2a (2026.1207, §F.28/§F.29): the global
        // tray numbers that feed this job (tool index + 1,
        // one per used filament position) and the slicer's
        // file-total grams for it — carried so the monitor
        // can deduct spool use at the terminal report and
        // name the source tray on a runout, without
        // re-reading files that were cleaned up at send
        // time. Empty / null when the send never recorded
        // them (a job tracked before this build) — the
        // spool deduct then skips, never guesses.
        IReadOnlyList<string>? FeedingSlots = null,
        double? FileTotalGrams = null,
        // BRIDGE V2b (2026.1207, §F.37/§F.40/§F.45): the
        // flags the send used (timelapse on, first-layer
        // inspection on) — recorded per job so the terminal
        // reports say what was enabled at send — and the
        // filename as sent, so the storage prune never
        // deletes the currently printing file.
        bool TimelapseEnabled = false,
        bool LayerInspectEnabled = false,
        string SentFileName = "");

    /// <summary>2026.1202.1785-fleet-hub-parity (G11):
    /// the bed-confirm hold is bounded to 30 minutes:
    /// after that the next start attempt proceeds and the
    /// printer's own start-time foreign-object check
    /// (HMS 0300-8017) is the safety net. A job NEVER
    /// waits on bed confirmation forever. The bound lives
    /// in BedClearRecheck.HoldMinutes (one source of
    /// truth, shared with the re-check cadence).</summary>
    private const int BedCleanHoldMinutes = BedClearRecheck.HoldMinutes;

    /// <summary>2026.1203.1787-bed-clear-recheck: per-Bambu
    /// re-check clock — (last re-check, last finished
    /// signal, the finish the post-finish re-check
    /// already ran for), keyed by printer name. A
    /// printer that leaves awaiting_confirm drops its
    /// entry; a bridge restart drops them all (the
    /// adapter's own bed state resets with it, so there
    /// is no stale clock to resume from).</summary>
    private readonly Dictionary<string, (DateTime LastRecheckUtc, DateTime FinishedUtc, DateTime PostFinishDoneForUtc)> _bedRecheck = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _bedVisualLastUtc = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>2026.1207.2248-bed-clear-printer-complete:
    /// the last native completion word observed per printer
    /// ("FINISH" / "complete" / ...), keyed by printer
    /// name — the FarmPoller's memory for the
    /// Complete-acknowledgement detector
    /// (DetectPrinterCompleteAcks). In-memory only, reset
    /// on an offline gap: a printer that rebooted while
    /// the bridge was away must never look acknowledged,
    /// and a bridge restart loses at most the in-flight
    /// word — the printer stays in complete / FINISH until
    /// the tap, so the next live poll re-observes it and
    /// the tap after that still fires. "" = never observed
    /// (never a signal).</summary>
    private readonly Dictionary<string, string> _lastNativeState = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>2026.1203.1793-bedstate-ip: what the
    /// bed-clean state store last held, keyed by printer
    /// name — (state, finish time). PersistBedCleanStates
    /// writes the store file only when the outstanding
    /// holds differ from this, so a steady state costs no
    /// disk write per poll. The store is the bridge's own
    /// observation (see BedCleanStateStore); the poller
    /// never invents a hold from it.</summary>
    private Dictionary<string, BedCleanHoldRecord> _lastPersistedBedClean = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>INSTALL SLICERS (2026.1203.1790-install-
    /// slicers, contract §F.1): the in-flight install
    /// task, if one is running. One install at a time:
    /// a second `install_slicers` intent while one runs
    /// is logged and left for the running install to
    /// report — two NSIS installers racing over the same
    /// slicers would corrupt both. The task is stored
    /// only so the next poll can tell "already running";
    /// it catches everything itself, so an install
    /// failure can never fault the poller.</summary>
    private Task? _installSlicersTask;
    private readonly object _installSlicersGate = new();

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push,
    /// CONTRACT.md §V): the push service (gates, transports,
    /// reboot poll + version verify, SSH probe + push state).
    /// One instance per bridge; the Worker reads its report
    /// for the status overlay via FirmwarePushReportAsync.</summary>
    private readonly FirmwarePushService _firmwarePush;

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push):
    /// the last polled farm-job list, for the push's
    /// assigned-job gate (see PollAsync).</summary>
    private List<FarmJob> _lastFarmJobs = new();

    public FarmPoller(DashboardClient dashboard, PrinterRegistry printers, BridgeConfig config, ErrorReporter errors)
    {
        _dashboard = dashboard;
        _printers = printers;
        _config = config;
        _errors = errors;
        _firmwarePush = new FirmwarePushService(
            config,
            (ip, status, detail, rollout, ct, controlId) => dashboard.ReportFirmwareControlAsync(ip, status, status != "firmware_failed", detail, rollout, ct, controlId),
            AssignedJobLabel,
            () => Updater.UpdateStarted,
            new SshNetSessionFactory());
    }

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push,
    /// CONTRACT.md §V): the per-printer firmware-push report
    /// for the Worker's status overlay (SSH probe + last push
    /// state). U1 only; any other printer reads (unprobed, "",
    /// "none", ""). Never throws except on cancellation.</summary>
    public async Task<FirmwarePushReport> FirmwarePushReportAsync(string printerName, CancellationToken ct)
    {
        if (_printers.Find(printerName) is not SnapmakerAdapter snap)
            return new FirmwarePushReport(null, "", "none", "");
        return await _firmwarePush.GetReportAsync(snap, ct);
    }

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push):
    /// the job that would auto-send to this printer, or null
    /// when none: a farm job with dispatch "start" naming this
    /// printer (by name or IP) on the last polled list, or a
    /// job this bridge is already mid-start for. The push
    /// would race the start, so the service refuses while one
    /// is assigned.</summary>
    private string? AssignedJobLabel(string printerName, string printerIp)
    {
        foreach (var job in _lastFarmJobs)
        {
            if (!string.Equals((job.Dispatch ?? "").Trim(), "start", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(job.Printer, printerName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(job.PrinterIp) && string.Equals(job.PrinterIp, printerIp, StringComparison.OrdinalIgnoreCase)))
                return $"job '{job.Title}' ({job.JobId})";
        }
        foreach (var a in _activeFarm.Values)
        {
            if (string.Equals(a.Adapter.Name, printerName, StringComparison.OrdinalIgnoreCase))
                return $"job '{a.Job.Title}' ({a.Job.JobId})";
        }
        return null;
    }

    /// <summary>Bridge-known light state for a printer
    /// ("on" / "off" / "unknown"), set only from a lights
    /// control this bridge actually executed AND the printer
    /// confirmed (lights_report) — a publish the printer
    /// never confirms never sets this. The Worker overlays
    /// this onto status pushes so the dashboard card stops
    /// reading "Not reported" after a proven lights
    /// execution. The printer-confirmed mode with its age
    /// also rides on the status push itself (LightVerified).</summary>
    public string LightStateFor(string printerName) =>
        _lightStates.TryGetValue(printerName, out var s) ? s : "unknown";

    /// <summary>2026.1207-calibration-controls: the
    /// per-printer calibration lifecycle, owned here
    /// because FarmPoller is what starts a run (the
    /// `calibrate` control) and what watches it finish.
    /// `calibrating` is true from the moment a run is
    /// accepted until its watcher records success or
    /// failure. `last_calibration_unix` is the UTC
    /// epoch of the last SUCCESSFUL run's completion
    /// (null when never — survives a bridge restart
    /// via CalibrationStateStore). `calibration_error`
    /// is the plain reason the last run failed ("" when
    /// none / when the last run succeeded). The Worker
    /// overlays this onto the status push (same
    /// pattern as LightStateFor); the job-start gates
    /// and the control guard read it directly, because
    /// the printer reports "idle" during a run on
    /// BOTH brands — without this, a job or a
    /// load/home/temp control would collide with the
    /// moving toolhead and hot bed. An in-flight run
    /// is NOT persisted: after a restart the bridge
    /// cannot know whether the printer's run survived,
    /// so calibrating restores as false and the run is
    /// unobserved from then on (the dashboard keeps
    /// its maintenance note because
    /// last_calibration_unix is not fresh).</summary>
    public sealed record CalibrationReport(bool Calibrating, long? LastCalibrationUnix, string CalibrationError);

    private readonly Dictionary<string, CalibrationReport> _calibration = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _calibrationRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _calibrationGate = new();
    private Dictionary<string, CalibrationStateRecord> _lastPersistedCalibration = new(StringComparer.OrdinalIgnoreCase);
    private bool _calibrationRestored;

    public CalibrationReport CalibrationFor(string printerName) =>
        string.IsNullOrWhiteSpace(printerName) ? new CalibrationReport(false, null, "")
        : _calibration.TryGetValue(printerName.Trim(), out var r) ? r : new CalibrationReport(false, null, "");

    public bool IsCalibrating(string printerName) => CalibrationFor(printerName).Calibrating;

    private void RestoreCalibrationStates()
    {
        if (_calibrationRestored) return;
        _calibrationRestored = true;
        foreach (var (name, rec) in CalibrationStateStore.Load())
            _calibration[name] = new CalibrationReport(false, rec.LastCalibrationUnix, rec.CalibrationError);
    }

    private void PersistCalibrationStates()
    {
        var current = new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, report) in _calibration)
        {
            if (report.LastCalibrationUnix is null && string.IsNullOrWhiteSpace(report.CalibrationError)) continue;
            current[name] = new CalibrationStateRecord(report.LastCalibrationUnix, report.CalibrationError);
        }
        if (current.Count == _lastPersistedCalibration.Count &&
            current.All(kv => _lastPersistedCalibration.TryGetValue(kv.Key, out var prev) && prev == kv.Value))
            return;
        CalibrationStateStore.Save(current);
        _lastPersistedCalibration = current;
    }

    private void MarkCalibrationStarted(string printerName)
    {
        var prev = CalibrationFor(printerName);
        _calibration[printerName] = new CalibrationReport(true, prev.LastCalibrationUnix, "");
        Program.Log($"[farm] Calibration started on '{printerName}' — reporting calibrating:true until the run completes.");
    }

    private void MarkCalibrationSucceeded(string printerName)
    {
        var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _calibration[printerName] = new CalibrationReport(false, unix, "");
        Program.Log($"[farm] Calibration complete on '{printerName}' (last_calibration_unix {unix}).");
        PersistCalibrationStates();
    }

    private void MarkCalibrationFailed(string printerName, string reason)
    {
        var prev = CalibrationFor(printerName);
        _calibration[printerName] = new CalibrationReport(false, prev.LastCalibrationUnix, reason);
        Program.Log($"[farm] Calibration failed on '{printerName}': {reason}");
        PersistCalibrationStates();
    }

    /// <summary>2026.1207-calibration-controls: start a
    /// calibration watcher as a background task — never
    /// awaited on a poll tick (a run takes ~12 minutes
    /// on Bambu, up to ~35 on the U1). One run per
    /// printer: a second start while one is in flight
    /// returns false and the caller reports the refusal.
    /// A watcher that throws unexpectedly fails the run
    /// with the plain reason instead of dying silent —
    /// a run that never reports an outcome is worse
    /// than a failed one.</summary>
    private bool TryStartCalibrationRun(string printerName, Func<Task> run)
    {
        lock (_calibrationGate)
        {
            if (_calibrationRuns.TryGetValue(printerName, out var existing) && !existing.IsCompleted)
                return false;
            var task = Task.Run(async () =>
            {
                try { await run(); }
                catch (OperationCanceledException) { MarkCalibrationFailed(printerName, "Calibration was cancelled."); }
                catch (Exception ex) { MarkCalibrationFailed(printerName, $"Calibration watcher failed: {ex.Message}"); }
            });
            _calibrationRuns[printerName] = task;
            return true;
        }
    }

    // 2026.1212.1603: escalation is its own bounded
    // single-flight section — never gated on job-poll
    // success, HandleJobs duration, or the farm token.
    private void StartEscalationTick() =>
        Sections.StartDetached("reset-escalation",
            token => ResetEscalationTickAsync(token),
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90));

    public async Task PollAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (!_dashboard.HasKey)
        {
            StartEscalationTick(); // ladder state is local
            return;
        }
        RestoreCalibrationStates();
        // 2026.1212.1536: poll controls/cancel FIRST, on its
        // OWN bounded token, before HandleJobsAsync — a
        // pending cancel_reset_ladder (auto-reset OFF) clears
        // the ladder before any job handling, and a wedged
        // control cannot eat the dispatch token. Cancel is
        // processed first inside PollControlsAsync; while OFF
        // auto drop/restart in the same batch are acked-
        // ignored there and rechecked in their handlers.
        using (var controlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            controlsCts.CancelAfter(TimeSpan.FromSeconds(45));
            try { await PollControlsAsync(controlsCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { Program.Log("[farm] Control poll timed out after 45s (own token); dispatch continues this tick."); }
        }
        // After controls (a just-received cancel clears the
        // ladder first), independent of everything below.
        StartEscalationTick();
        var (jobs, problem) = await _dashboard.PollFarmJobsAsync(ct);
        if (jobs is null)
        {
            // OFFLINE-FIRST QUEUE (Bridge V2a, §F.27): the
            // poll failed — the dashboard/site is
            // unreachable. Note the outage start (the
            // 60-second grace runs from here) and, once the
            // grace has elapsed, dispatch from the stored
            // jobs instead of returning early. The printers,
            // the slicer and the files are all local; only
            // the dashboard is down. Results go to the
            // outbox (DashboardClient.MaybeOutbox) and flush
            // when the site returns.
            if (_dashboardUnreachableSinceUtc == DateTime.MinValue)
                _dashboardUnreachableSinceUtc = DateTime.UtcNow;
            // B10: log the failure once per outage (same
            // problem text, or 10 minutes since the last log)
            // instead of every tick.
            if (!string.IsNullOrWhiteSpace(problem)
                && (!string.Equals(problem, _lastPollProblem, StringComparison.Ordinal)
                    || DateTime.UtcNow - _lastPollProblemLoggedUtc >= TimeSpan.FromMinutes(10)))
            {
                _lastPollProblem = problem;
                _lastPollProblemLoggedUtc = DateTime.UtcNow;
                Program.Log($"[farm] Poll failed: {problem}");
            }
            await HandleOfflineJobsAsync(statuses, ct);
            return; // controls already polled first, own token
        }
        _dashboardUnreachableSinceUtc = DateTime.MinValue;
        _lastPollProblem = null;
        // B12: reconcile resumed work — a job the dashboard
        // still shows printing on this bridge's printers, whose
        // printer is now idle, gets its finish re-sent (the
        // completion a restart lost). Runs every poll; the
        // store is the source of truth, _activeFarm the live one.
        // Bounded (2026.1213.0325): a slow site must not let
        // finish-reports eat the dispatch section token
        // before HandleJobsAsync acks start dispatches.
        using (var reconcileCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            reconcileCts.CancelAfter(TimeSpan.FromSeconds(20));
            try { await ReconcileResumedFinishedAsync(jobs, statuses, reconcileCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { Program.Log("[farm] Resumed-finish reconcile timed out after 20s (own token); dispatch continues this tick."); }
        }
        PersistActiveFarm();
        // OFFLINE-FIRST QUEUE (V2a): the poll succeeded —
        // persist the fresh jobs (verbatim, re-serialized
        // from the modeled record + extension data) so a
        // later outage dispatches from these, and flush
        // any results the outbox held through the outage.
        if (OfflineQueue is not null)
        {
            try
            {
                OfflineQueue.ReplaceJobs(
                    jobs.Select(j => (j.JobId, System.Text.Json.JsonSerializer.Serialize(j), j.Dispatch ?? "")).ToList(),
                    DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                Program.Log($"[offline-queue] Could not persist the fetched jobs ({ex.Message}); offline dispatch stays on the last good store.");
            }
            var flushed = await _dashboard.FlushOutboxAsync(ct);
            if (flushed > 0)
                Program.Log($"[offline-queue] Dashboard reachable again — flushed {flushed} queued result(s).");
        }
        await HandleJobsAsync(jobs, statuses, ct);
    }

    /// <summary>OFFLINE-FIRST QUEUE (V2a, §F.27): dispatch
    /// from the stored jobs while the dashboard is down.
    /// Only after the 60-second grace, only stored jobs
    /// with dispatch=start, only fresh (< 24 h), never a
    /// job this bridge already started or tracks. A job
    /// the dashboard meanwhile cancelled is the known
    /// residual risk (bounded by the grace + freshness);
    /// the start is logged as a local-queue dispatch so
    /// it is diagnosable.</summary>
    private async Task HandleOfflineJobsAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (OfflineQueue is null) return;
        var started = new HashSet<string>(_startedFarm.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var id in _activeFarm.Values.Select(a => a.Job.JobId)) started.Add(id);
        var dispatchable = OfflineQueue.DispatchableJobs(DateTime.UtcNow, _dashboardUnreachableSinceUtc, started);
        if (dispatchable.Count == 0) return;
        Program.Log($"[offline-queue] Dashboard unreachable for {(DateTime.UtcNow - _dashboardUnreachableSinceUtc).TotalSeconds:0} s — dispatching {dispatchable.Count} stored job(s) from the local queue.");
        var jobs = new List<FarmJob>();
        foreach (var stored in dispatchable)
        {
            FarmJob? job = null;
            try { job = System.Text.Json.JsonSerializer.Deserialize<FarmJob>(stored.PayloadJson); }
            catch (Exception ex)
            {
                Program.Log($"[offline-queue] Stored job {stored.JobId} could not be read ({ex.Message}); skipping it.");
                continue;
            }
            if (job is null || string.IsNullOrWhiteSpace(job.JobId)) continue;
            jobs.Add(job);
        }
        if (jobs.Count == 0) return;
        await HandleJobsAsync(jobs, statuses, ct);
        // A locally-dispatched job leaves the store (it is
        // tracked now — a second offline dispatch of the
        // same job would double-print it).
        foreach (var job in jobs)
            if (_startedFarm.ContainsKey(job.JobId) || _activeFarm.Values.Any(a => string.Equals(a.Job.JobId, job.JobId, StringComparison.OrdinalIgnoreCase)))
                OfflineQueue.RemoveJob(job.JobId);
    }

    /// <summary>The per-tick farm handling for one fetched
    /// job list (live poll or offline-queue fallback):
    /// safety reports, dispatch handling, unstarted
    /// reconciliation, the active monitor, bed re-checks,
    /// the bed-occupied nudge, and the ship-by warnings.
    /// Extracted from PollAsync for the V2a offline path
    /// — the flow is identical whether the jobs came from
    /// the dashboard or the local store.</summary>
    private async Task HandleJobsAsync(List<FarmJob> jobs, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        // FIRMWARE PUSH (2026.1206.1809-firmware-push,
        // CONTRACT.md §V): keep the last polled farm-job list
        // so the push's assigned-job gate can refuse when a job
        // would auto-send to the target printer. One poll old
        // (controls run before the job poll in this tick) — the
        // live idle gate is the primary guard; this is the race
        // guard.
        _lastFarmJobs = jobs;
        // 2026.1213.0325-dispatch-first-ack-retry: DISPATCH
        // FIRST. The AMS safety loop used to run before
        // dispatch handling, sequentially awaiting one HTTP
        // report per queued/pending job (30s client timeout
        // each). On a sick site (504/connection-closed) a
        // handful of differing verdicts ate the whole 120s
        // dispatch section token, cancellation unwound the
        // tick before the dispatch loop, and start dispatches
        // were never picked up — no send-ack, no prep, jobs
        // sat pending_bridge_confirmation (Ryobi x2, Dec 13
        // 03:10-03:22 EST, heartbeat fresh throughout). Ack +
        // background prep launch now run first; the safety
        // reports follow on a bounded budget below. The start
        // gate reads the poll snapshot's ams_confirmed either
        // way (the report never mutated the local job), so a
        // verdict proven this tick clears the flag for the
        // NEXT tick exactly as before.
        foreach (var job in jobs)
        {
            var dispatch = (job.Dispatch ?? "").Trim().ToLowerInvariant();
            if (dispatch == "start")
            {
                // 2026.1213.1557-pending-hms-recovery-resend:
                // prep claim EXPIRES. A prep wedged past its
                // token (an await ignoring cancellation) kept
                // _preppingFarm forever: every poll re-acked
                // (extending dashboard pending) but TryAdd
                // never launched a fresh prep — collar pending
                // 23 min, printer idle. Stale prep (>5 min,
                // prep is download/remap/verify only; the send
                // has its own token/gate) is expired loudly and
                // a fresh prep launches; PrinterSendGate +
                // _sendingFarm still prevent a double send if
                // the wedged prep ever wakes.
                if (_preppingFarm.TryGetValue(job.JobId, out var prepSince)
                    && DateTime.UtcNow - prepSince > TimeSpan.FromMinutes(5))
                {
                    _preppingFarm.TryRemove(new KeyValuePair<string, DateTime>(job.JobId, prepSince));
                    Program.Log($"[farm] Job {job.JobId}: stale prep claim from {prepSince:HH:mm:ss} UTC expired — launching fresh prep (failed send re-sent by software).");
                }
                var prepRunning = _preppingFarm.ContainsKey(job.JobId);
                // Ack pickup immediately (throttled 60s/job), then
                // prep in background on own 15m token per job so
                // 120s dispatch section cannot kill prep silently
                // and printers prep in parallel.
                if (!_sendAckAt.TryGetValue(job.JobId, out var ackAt) || DateTime.UtcNow - ackAt > TimeSpan.FromSeconds(60))
                {
                    // Own 10s token (never the section token),
                    // stamp ONLY on delivery: a failed ack
                    // retries next poll instead of throttling
                    // itself silent for 60s, and the failure is
                    // logged — never catch{}.
                    try
                    {
                        using var ackCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var ackOk = await _dashboard.ReportFarmJobAsync(job.JobId, "held",
                            $"send-ack: bridge picked up start dispatch for '{job.Printer}'; prep/send running in background, outcome will be reported.", null, ackCts.Token);
                        if (ackOk) _sendAckAt[job.JobId] = DateTime.UtcNow;
                        else Program.Log($"[farm] Job {job.JobId}: send-ack report not delivered; retrying next poll (prep still launches).");
                    }
                    catch (Exception ex) { Program.Log($"[farm] Job {job.JobId}: send-ack report failed ({ex.Message}); retrying next poll (prep still launches)."); }
                }
                var prepClaimAt = DateTime.UtcNow;
                if (!prepRunning && _preppingFarm.TryAdd(job.JobId, prepClaimAt))
                {
                    var j = job; var st = statuses; var claimAt = prepClaimAt;
                    _ = Task.Run(async () =>
                    {
                        using var prepCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                        try { await TryStartFarmJobAsync(j, st, prepCts.Token); }
                        catch (OperationCanceledException)
                        {
                            try { using var r = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                                await _dashboard.ReportFarmJobAsync(j.JobId, "held",
                                "send-retry: prep timed out after 15m before launch; recovery cycle retries automatically.", null, r.Token); } catch { }
                        }
                        catch (Exception ex)
                        {
                            Program.Log($"[farm] Job {j.JobId} prep failed: {ex.Message}");
                            try { using var r = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                                await _dashboard.ReportFarmJobAsync(j.JobId, "held",
                                $"send-retry: prep failed before launch: {ex.Message}; recovery cycle retries automatically.", null, r.Token); } catch { }
                        }
                        finally { _preppingFarm.TryRemove(new KeyValuePair<string, DateTime>(j.JobId, claimAt)); }
                    });
                }
            }
            else if (dispatch == "pause")
            {
                await TryPauseFarmJobAsync(job, statuses, ct);
            }
            else if (dispatch == "resume")
            {
                await TryResumeFarmJobAsync(job, statuses, ct);
            }
            else if (dispatch == "stop")
            {
                await TryStopFarmJobAsync(job, statuses, ct);
            }
            else if (!string.IsNullOrWhiteSpace(dispatch))
            {
                // Unknown or informational dispatch: log once
                // per job+dispatch, never every poll.
                if (_loggedDispatch.Add(job.JobId + ":" + dispatch))
                    Program.Log($"[farm] Dispatch '{dispatch}' for job {job.JobId} ('{job.Title}') is not executed by this stage; job left untouched.");
            }
        }
        // AMS SAFETY REPORT (2026.1109), after dispatch (see
        // 2026.1213.0325 note above): report a proven AMS
        // verdict for every queued job on a printer this
        // bridge serves, so the dashboard's ams_confirmed
        // flag can clear with no manual AMS confirmation. A
        // report only fires when the live verdict differs
        // from the dashboard flag, so a confirmed job is
        // never re-reported and a failed report retries on
        // the next poll. Bounded: 20s total budget per tick,
        // remaining jobs defer to the next poll — this loop
        // must never starve dispatch/monitor again.
        using (var safetyCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            safetyCts.CancelAfter(TimeSpan.FromSeconds(20));
            foreach (var job in jobs)
            {
                if (safetyCts.IsCancellationRequested) break;
                try { await ReportAmsSafetyAsync(job, statuses, safetyCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
        await ReconcileUnstartedAsync(jobs, statuses, ct);
        await MonitorFarmActiveAsync(statuses, ct);
        // PRINTER STORAGE (Bridge V2b, §F.40): warn/prune on a
        // critical card. Runs after the monitor so the
        // currently-printing file is known (never pruned).
        await CheckPrinterStorageAsync(statuses, ct);
        // 2026.1203.1793-bedstate-ip: restore bed-clean
        // holds that predate this bridge run (persisted
        // store first, then the live signature) so the
        // re-check below can engage for them. Runs before
        // the cadence so a restored hold is re-checked on
        // this same tick.
        RestoreBedCleanStates(statuses, jobs);
        // 2026.1207.2248-bed-clear-printer-complete: the
        // Complete-acknowledgement detector — the operator
        // tapped Complete on a printer's own screen. Runs
        // after the monitor (this tick's finish / start
        // observations are already in) and before the
        // re-check, so a tap this tick confirms the bed on
        // this same tick's push. Bambu + U1; the re-check
        // below stays Bambu-only.
        DetectPrinterCompleteAcks(statuses);
        // 2026.1203.1787-bed-clear-recheck: the bed-clear
        // re-check cadence — re-evaluate every Bambu
        // printer in awaiting_confirm on Marlena's
        // schedule (5 min waiting / 60 min idle / 15 min
        // after the last finish), even when no dispatch
        // is pending. Runs last so the monitor's
        // finish/start observations this tick are already
        // in. The U1 never enters it (Bambu only).
        if (await RecheckBedsAsync(jobs, ct) > 0) await HandleJobsAsync(jobs, statuses, ct); // 2026.1212.2237: bed cleared -> shift/dispatch same tick
        // 2026.1207.1648 (§F.26): the bed-still-occupied
        // nudge runs last — a finished print that has sat
        // on the bed for 30 minutes gets one reminder
        // event. The finish this tick is already in
        // _lastFinishedByPrinter by now.
        await CheckBedOccupiedNudgeAsync(ct);
        // 2026.1203.1793-bedstate-ip: persist outstanding
        // holds so the next restart restores them with
        // their true finish time. Runs last, after every
        // state change this tick (monitor finishes, the
        // re-check dismissals, the bed_clean control in
        // PollControlsAsync) — a hold set anywhere this
        // tick is on disk before the tick ends. Best
        // effort: a failed write is logged, never fatal.
        PersistBedCleanStates();
        // 2026.1207-calibration-controls: persist
        // calibration outcomes the same way, so a
        // restart keeps last_calibration_unix and the
        // last failure reason instead of reporting
        // "never calibrated".
        PersistCalibrationStates();
        // SHIP-BY WARNING (Bridge V2a, §F.31): a queued
        // job that cannot finish by its ship-by date gets
        // one warning per day — a warning only, never a
        // hold or a reorder.
        await CheckShipByWarningsAsync(jobs, statuses, ct);
    }


    /// <summary>BRIDGE V2a (2026.1207, §F.30/§F.33/§F.34):
    /// the printers that could take this job right now:
    /// idle, the same printer model the file was sliced
    /// for (or the same printer type when the job names
    /// no model), and an AMS tray matching the job's
    /// material + colour by the send-time remap rule
    /// (Safety.MaterialsMatch + AutoRemap
    /// .ColorsMatchForRemap, any tray — the bridge
    /// remaps at send time, so the tray number does not
    /// have to match the job's own slot). A job with no
    /// material and no colour cannot be contradicted by
    /// the AMS, so any idle same-type printer qualifies.
    /// Hours come from PrintHoursStore (wear leveling);
    /// 0 when the store is missing. Excluded names are
    /// never returned (the dead printer, the parent
    /// printer for a batch's extra copies).</summary>
    private List<BatchEligiblePrinter> EligiblePrintersFor(
        FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses,
        params string[] excludeNames)
    {
        var excluded = new HashSet<string>(excludeNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<BatchEligiblePrinter>();
        var namedAdapter = _printers.All.FirstOrDefault(a =>
            string.Equals(a.Name, job.Printer ?? "", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(job.PrinterIp)
                && (string.Equals(a.Ip, job.PrinterIp, StringComparison.OrdinalIgnoreCase)
                    || (a.LiveIp is not null && string.Equals(a.LiveIp, job.PrinterIp, StringComparison.OrdinalIgnoreCase)))));
        foreach (var adapter in _printers.All)
        {
            if (excluded.Contains(adapter.Name)) continue;
            if (!statuses.TryGetValue(adapter.Name, out var live)) continue;
            if (!string.Equals(live.State, "idle", StringComparison.OrdinalIgnoreCase)) continue;
            // 2026.1207-calibration-controls: a calibrating
            // printer reports "idle" on both brands, so the
            // state check above is not enough — a printer
            // mid-calibration is never eligible for a batch
            // copy (live flag from the status overlay, or
            // the tracker's own flag when the overlay has
            // not run yet this tick).
            if (live.Calibrating || IsCalibrating(adapter.Name)) continue;
            var modelMatches = !string.IsNullOrWhiteSpace(job.SlicedFor)
                ? string.Equals(live.Model, job.SlicedFor, StringComparison.OrdinalIgnoreCase)
                : namedAdapter is null || string.Equals(adapter.Type, namedAdapter.Type, StringComparison.OrdinalIgnoreCase);
            if (!modelMatches) continue;
            var hasMaterial = !string.IsNullOrWhiteSpace(job.Material);
            var hasColor = !string.IsNullOrWhiteSpace(job.Color);
            if (hasMaterial || hasColor)
            {
                var matched = live.Ams.Slots.Any(slot =>
                    (!hasMaterial || Safety.MaterialsMatch(job.Material, slot.Material ?? ""))
                    && (!hasColor || AutoRemap.ColorsMatchForRemap(job.Color, slot.Color ?? "")));
                if (!matched) continue;
            }
            var key = PrintKey(live);
            result.Add(new BatchEligiblePrinter
            {
                Name = adapter.Name,
                Ip = adapter.Ip,
                Hours = PrintHours?.Hours(key) ?? 0,
            });
        }
        return result;
    }

    /// <summary>The spool/print-hours key for a printer:
    /// its serial when the printer reports one, else its
    /// name. The same rule is used everywhere (spool
    /// store, hours store, Worker enrichment) so the
    /// keys always agree.</summary>
    internal static string PrintKey(PrinterStatus live) =>
        string.IsNullOrWhiteSpace(live.Serial) ? live.Name : live.Serial;

    /// <summary>BATCH MODE (V2a, §F.33): plan the extra
    /// copies of a batch parent across the other free
    /// eligible printers. Called once per parent (the
    /// plan survives in BatchPlanStore, so a re-served
    /// start dispatch never re-plans). The parent job
    /// itself is copy 1 on its named printer and proceeds
    /// down the normal path below; the child copies are
    /// created by the dashboard from the plan and arrive
    /// later as their own farm jobs (copy_of set). On a
    /// 404 / transport failure the dashboard has no
    /// handler yet — the parent falls back to a single
    /// multi-copy plate and the attempt is not retried
    /// this run.</summary>
    private async Task MaybePlanBatchAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (BatchPlans is null) return;
        if (!job.BatchMode || job.Qty <= 1) return;
        if (!string.IsNullOrWhiteSpace(job.CopyOf)) return; // a child copy never plans its own batch
        if (BatchPlans.Get(job.JobId) is not null) return; // already planned this run or an earlier one
        if (!_batchPlanAttempted.Add(job.JobId)) return;
        var eligible = EligiblePrintersFor(job, statuses, job.Printer ?? "");
        var (placed, unplaced) = BatchMode.Plan(job.JobId, job.Qty, alreadyPlaced: 1, eligible, DateTime.UtcNow);
        if (placed.Count == 0)
        {
            Program.Log($"[farm] Batch job {job.JobId} ({job.Qty} copies): no other eligible printer is free right now, so it prints as a single multi-copy plate on '{job.Printer}'.");
            return;
        }
        var (ok, _, children) = await _dashboard.ReportBatchPlanAsync(job.JobId, placed, ct);
        if (!ok || children.Count == 0)
        {
            Program.Log($"[farm] Batch job {job.JobId}: the dashboard did not create the {placed.Count} child job(s) (endpoint missing or failed) — the parent prints as a single multi-copy plate instead.");
            return;
        }
        var copies = placed.Select(c => c with
        {
            JobId = children.TryGetValue(c.CopyIndex, out var id) ? id : "",
            State = "planned",
        }).ToList();
        copies.Insert(0, new BatchCopyAssignment
        {
            CopyIndex = 1, Printer = job.Printer ?? "", PrinterIp = job.PrinterIp ?? "",
            JobId = job.JobId, State = "planned",
        });
        BatchPlans.SavePlan(new BatchPlan
        {
            ParentJobId = job.JobId, Copies = copies,
            PlannedUnix = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeSeconds(),
            TotalCopies = job.Qty,
        });
        var unplacedNote = unplaced > 0 ? $" {unplaced} copy(ies) unplaced — they wait for a printer to free up." : "";
        Program.Log($"[farm] Batch job {job.JobId}: {copies.Count} of {job.Qty} copies placed ({string.Join(", ", copies.Select(c => $"copy {c.CopyIndex} on '{c.Printer}'"))}).{unplacedNote}");
    }

    /// <summary>SHIP-BY WARNING (V2a, §F.31): after the
    /// dispatch loop, warn once per job per day when a
    /// queued job cannot finish by its ship-by date.
    /// The queue ahead of it is the jobs listed before
    /// it on the same printer; every estimate comes from
    /// the plate cache (a cached plate for the same
    /// library file + model + plate) or the printer's
    /// own remaining seconds. A missing estimate is
    /// cannot_compute — logged, never reported as a
    /// finish time.</summary>
    private async Task CheckShipByWarningsAsync(List<FarmJob> jobs, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (PlateCache is null) return;
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (string.IsNullOrWhiteSpace(job.ShipBy)) continue;
            var status = (job.Status ?? "").Trim();
            if (!string.Equals(status, "queued", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase)) continue;
            if (!_shipByWarned.Add(job.JobId + ":" + today)) continue;
            double? printingRemainder = null;
            if (statuses.TryGetValue(job.Printer ?? "", out var live)
                && string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase)
                && live.RemainingSeconds is not null)
                printingRemainder = live.RemainingSeconds.Value;
            var ahead = new List<ShipByQueueEntry>();
            for (var j = 0; j < i; j++)
            {
                var prior = jobs[j];
                var priorStatus = (prior.Status ?? "").Trim();
                if (!string.Equals(priorStatus, "queued", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(priorStatus, "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(prior.Printer ?? "", job.Printer ?? "", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(prior.PrinterIp ?? "", job.PrinterIp ?? "", StringComparison.OrdinalIgnoreCase)) continue;
                var plate = int.TryParse(prior.Plate ?? "", out var p) ? p : 1;
                var est = PlateCache.FindEstimate(prior.LibraryFileId ?? "", prior.SlicedFor ?? "", plate);
                ahead.Add(new ShipByQueueEntry { JobId = prior.JobId, EstimatedMinutes = est?.EstimatedMinutes });
            }
            var ownPlate = int.TryParse(job.Plate ?? "", out var op) ? op : 1;
            var ownEst = PlateCache.FindEstimate(job.LibraryFileId ?? "", job.SlicedFor ?? "", ownPlate);
            var verdict = ShipByWarning.Evaluate(job.JobId, job.ShipBy, printingRemainder, ahead, ownEst?.EstimatedMinutes, DateTime.UtcNow);
            if (string.Equals(verdict.Outcome, "at_risk", StringComparison.OrdinalIgnoreCase))
            {
                await _dashboard.ReportShipByWarningAsync(verdict, job.Printer ?? "", ct);
                Program.Log($"[farm] SHIP-BY WARNING job {job.JobId} ('{job.Title}'): {verdict.Reason}");
            }
            else if (string.Equals(verdict.Outcome, "cannot_compute", StringComparison.OrdinalIgnoreCase))
            {
                Program.Log($"[farm] Ship-by for job {job.JobId} ('{job.Title}'): {verdict.Reason}");
            }
        }
    }

    /// <summary>SPOOL TRACKING (V2a, §F.28): the
    /// pre-start check. feedingSlots are the global
    /// tray numbers that will feed this job (tool index
    /// + 1, one per used filament position). A known
    /// spool that cannot finish the job holds it with
    /// the spool + shortfall named; an unknown spool
    /// (no starting grams recorded) is logged and never
    /// blocks the start.</summary>
    private async Task<bool> CheckSpoolBeforeStartAsync(FarmJob job, double? needGrams,
        IReadOnlyList<string> feedingSlots, PrinterStatus live, CancellationToken ct)
    {
        if (SpoolTracker is null) return true;
        var serial = PrintKey(live);
        var feeds = new List<(string PrinterSerial, string Slot, string Label)>();
        foreach (var tray in feedingSlots)
        {
            var slot = live.Ams.Slots.FirstOrDefault(s =>
                string.Equals((s.Slot ?? "").Trim(), tray.Trim(), StringComparison.Ordinal));
            var material = (slot?.Material ?? "").Trim();
            var color = (slot?.Color ?? "").Trim();
            var label = $"tray {tray}";
            if (material.Length > 0 || color.Length > 0)
                label += $" ({(material + " " + color).Trim()})";
            else if (!string.IsNullOrWhiteSpace(job.Material) || !string.IsNullOrWhiteSpace(job.Color))
                label += $" ({(job.Material + " " + job.Color).Trim()})";
            feeds.Add((serial, tray, label));
        }
        if (feeds.Count == 0) return true;
        var check = SpoolTracker.CheckStart(feeds, needGrams);
        foreach (var unknown in check.UnknownSpools)
            Program.Log($"[farm] Spool tracking: {unknown} has no recorded starting grams, so its remaining filament is unknown — the job starts anyway (unknown never blocks). Record the spool's starting grams to enable the pre-start check.");
        if (check.CanStart) return true;
        await ReportHoldAsync(job.JobId, "spool_short", check.Reason, ct);
        Program.Log($"[farm] Job {job.JobId} held: {check.Reason}");
        return false;
    }

    /// <summary>SPOOL TRACKING + MAINTENANCE HOURS (V2a,
    /// §F.28/§F.30): at a terminal report (finished or a
    /// confirmed failed print), deduct the filament the
    /// job used from its spool and count the job in the
    /// printer's hours store. Only when the print was
    /// confirmed started (an unconfirmed start used no
    /// filament) and only when exactly one tray fed the
    /// job — a multi-filament job's per-tray split is not
    /// tracked, so its deduct is skipped and logged
    /// rather than guessed across trays. basis is
    /// "measured" (the printer's own counter, U1) or
    /// "file_estimate" (the slicer's file total, Bambu).
    /// SPOOLMAN (P3, 2026.1208): after the local
    /// deduction, the same grams are booked to the bound
    /// spool in Spoolman — but only when Spoolman is
    /// enabled and a spool is bound for that
    /// printer+toolhead, and a booking failure never fails
    /// the local deduction or the job report (see
    /// BookSpoolmanUseAsync).</summary>
    private async Task NoteTerminalUse(FarmActive active, PrinterStatus live, double? grams, string basis, CancellationToken ct)
    {
        if (!active.PrintConfirmed) return;
        var key = PrintKey(live);
        PrintHours?.RecordFinishedJob(key, DateTime.UtcNow);
        if (SpoolTracker is null) return;
        var slots = active.FeedingSlots ?? new List<string>();
        if (slots.Count != 1)
        {
            if (slots.Count > 1)
                Program.Log($"[farm] Spool tracking: job {active.Job.JobId} was fed by {slots.Count} trays, so the per-tray filament split is unknown — no spool was deducted (never guessed across trays).");
            return;
        }
        if (grams is null or <= 0) return;
        SpoolTracker.Deduct(key, slots[0], grams.Value, basis, DateTime.UtcNow);
        Program.Log($"[farm] Spool tracking: deducted {grams.Value:0.#} g ({basis}) from {key}:{slots[0]} for job {active.Job.JobId}.");
        await BookSpoolmanUseAsync(live, active.Adapter, slots[0], grams.Value, ct);
    }

    /// <summary>SPOOLMAN (P3, 2026.1208, Phase 2): book
    /// the grams the local SpoolTracker just deducted to
    /// the spool bound to this printer+toolhead in
    /// Spoolman (location "&lt;printer&gt; T&lt;n&gt;"). The
    /// Moonraker proxy is used when this printer is a
    /// Snapmaker (its adapter reuses its own Moonraker
    /// connection); other printers go direct REST. No
    /// spool bound means nothing is booked — that is
    /// normal, not an error. A booking failure is logged
    /// and swallowed: the local deduction already
    /// happened and the job report must never fail over
    /// Spoolman. Never throws.</summary>
    private async Task BookSpoolmanUseAsync(PrinterStatus live, IPrinterAdapter adapter,
        string slot, double grams, CancellationToken ct)
    {
        try
        {
            if (Spoolman is null || !Spoolman.Enabled) return;
            if (!int.TryParse(slot, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var toolhead)
                || toolhead < 1)
            {
                Program.Log($"[farm] Spoolman: tray '{slot}' is not a toolhead number, so no spool can be bound for it — grams not booked (local deduction already done).");
                return;
            }
            var printerName = live.Name;
            var others = _printers.All
                .Select(a => a.Name)
                .Where(n => !string.Equals(n, printerName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SpoolmanClient.MoonrakerCall? proxy = adapter is SnapmakerAdapter snap
                ? snap.MoonrakerJsonAsync
                : null;
            var spool = await Spoolman.FindBoundSpoolAsync(
                printerName, toolhead, others, proxy, ct);
            if (spool is null)
            {
                Program.Log($"[farm] Spoolman: no spool is bound to '{printerName} T{toolhead}' — {grams:0.#} g not booked (local deduction already done). Bind the spool in Spoolman by setting its location to '{printerName} T{toolhead}'.");
                return;
            }
            var (ok, error) = await Spoolman.BookGramsAsync(spool.Id, grams, proxy, ct);
            if (ok)
                Program.Log($"[farm] Spoolman: booked {grams:0.#} g to spool #{spool.Id} ('{printerName} T{toolhead}').");
            else
                Program.Log($"[farm] Spoolman: could not book {grams:0.#} g to spool #{spool.Id} ('{printerName} T{toolhead}') — {error} (local deduction already done; nothing else failed).");
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Spoolman: booking failed ({ex.Message}) — local deduction already done.");
        }
    }

    /// <summary>SPOOLMAN (P3, 2026.1208, Phase 1): the
    /// read-only inventory snapshot the Worker / dashboard
    /// can ask for — non-archived spools with remaining
    /// weight &gt; 0, with vendor / material / colour hex /
    /// diameter / remaining weight / location. The U1's
    /// Moonraker proxy is used when a Snapmaker adapter
    /// exists; otherwise direct REST. Empty when Spoolman
    /// is disabled or unreachable. Never throws.</summary>
    public async Task<IReadOnlyList<SpoolmanSpool>> GetSpoolmanInventoryAsync(CancellationToken ct)
    {
        try
        {
            if (Spoolman is null || !Spoolman.Enabled)
                return Array.Empty<SpoolmanSpool>();
            var snap = _printers.All.OfType<SnapmakerAdapter>().FirstOrDefault();
            SpoolmanClient.MoonrakerCall? proxy = snap is null
                ? null
                : new SpoolmanClient.MoonrakerCall(snap.MoonrakerJsonAsync);
            return await Spoolman.GetInventorySnapshotAsync(proxy, ct);
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Spoolman: inventory snapshot failed ({ex.Message}).");
            return Array.Empty<SpoolmanSpool>();
        }
    }

    /// <summary>PAUSE SOURCE (2026.1212.1639-pause-source):
    /// report a job paused ONCE per pause episode, from
    /// any pause path, with the contract pause_source,
    /// the plain reason, and the printer's structured
    /// hms_full_codes / print_error attached (the fault
    /// summary also rides in the reason text). Returns
    /// true when this call claimed the episode and sent
    /// the report; false when the episode was already
    /// reported by another path. A report the dashboard
    /// does not receive is queued by the job-report
    /// outbox, so the claim stands either way. When no
    /// live status is handed in (failure detection), the
    /// active adapter's status is read for the fault
    /// fields — a failed read reports without them,
    /// never blocks the paused report. PAUSE AUDIT
    /// (2026.1212.1649-pause-audit-fixes): the claim
    /// stands only when the report landed or was queued
    /// in the outbox; a non-outboxed failure RELEASES
    /// the gate and keeps the source + reason for the
    /// monitor's retry, so the episode is never claimed
    /// by a report the dashboard never saw.</summary>
    public async Task<bool> ReportPausedOnceAsync(string jobId, string pauseSource, string reason,
        PrinterStatus? live, CancellationToken ct)
    {
        if (!PauseSource.IsValid(pauseSource)) return false;
        if (!_pauseEpisodes.TryClaim(jobId)) return false;
        if (live is null)
        {
            var active = _activeFarm.Values.FirstOrDefault(a =>
                string.Equals(a.Job.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (active is not null)
            {
                try { live = await active.Adapter.GetStatusAsync(ct); }
                catch { live = null; }
            }
        }
        var (codes, error) = live is null ? (null, null) : FaultFields(live);
        var text = PauseReason.WithFault(reason, live?.FaultSummary);
        Program.Log($"[farm] Job {jobId} paused ({pauseSource}): {text}");
        var (ok, outboxed) = await _dashboard.ReportFarmJobDeliveredAsync(jobId, "paused", text, null, ct, codes, error,
            pauseSource: pauseSource);
        if (!ok && !outboxed)
        {
            // PAUSE AUDIT: the report neither landed nor
            // queued — release the gate and keep the exact
            // source + reason so the next paused tick (or
            // another pause path) re-reports this episode
            // instead of it staying claimed and silent.
            _pauseEpisodes.Clear(jobId);
            _pauseReportRetry[jobId] = (pauseSource, text);
            Program.Log($"[farm] Job {jobId} paused report ({pauseSource}) did not reach the dashboard and was not outboxed — episode gate released, will re-report while still paused.");
            return false;
        }
        _pauseReportRetry.Remove(jobId);
        return true;
    }

    /// <summary>PAUSE SOURCE: the pause episode is over
    /// (printing again, resumed, stopped, cancelled, or
    /// a fresh start) — the next pause reports again.
    /// Any kept retry report for the episode goes too.</summary>
    internal void ClearPauseEpisode(string jobId)
    {
        _pauseEpisodes.Clear(jobId);
        if (!string.IsNullOrWhiteSpace(jobId)) _pauseReportRetry.Remove(jobId.Trim());
    }

    /// <summary>PAUSE AUDIT: is a paused report standing
    /// for this job's current episode (claimed and
    /// landed/outboxed)? The monitor reads this to tell
    /// a resume-at-the-printer (claimed, now printing —
    /// report 'started' so the dashboard clears the
    /// pause) from an ordinary printing tick.</summary>
    internal bool PauseEpisodeClaimed(string jobId) => _pauseEpisodes.IsClaimed(jobId);

    /// <summary>RUNOUT SWITCH (V2a, §F.29): one decision
    /// per pause episode for a confirmed print that is
    /// paused. The source tray is the first feeding tray
    /// whose live slot no longer reports filament; the
    /// decision (RunoutSwitch.Decide) resumes on a
    /// genuine same material + colour tray (preferably
    /// another AMS unit) or holds with the plain reason.
    /// A failed resume is retried at most 3 times per
    /// episode, then the bridge stops deciding until the
    /// state changes.</summary>
    /// <returns>The episode outcome for the pause
    /// report: "already_decided", "not_runout",
    /// "no_action", "resumed", "resume_retry",
    /// "resume_failed" (attempts exhausted — still
    /// paused), or "hold". The decision reason rides
    /// out for the runout pause report.</returns>
    private async Task<(string Outcome, string Reason)> HandlePausedRunoutAsync(FarmActive active, PrinterStatus live, CancellationToken ct)
    {
        // The decision needs no tracker — it reads the
        // printer's live trays.
        if (!_runoutDecided.Add(active.Job.JobId)) return ("already_decided", "");
        var slots = active.FeedingSlots ?? new List<string>();
        if (slots.Count == 0 && !string.IsNullOrWhiteSpace(active.Job.AmsSlot))
        {
            var idx = GcodeFileParser.SlotToToolIndex(active.Job.AmsSlot);
            if (idx is not null) slots = new List<string> { (idx.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }
        var liveTrays = RunoutSwitch.FromLiveSlots(live.Ams.Slots);
        var sourceSlot = slots.FirstOrDefault(t =>
            liveTrays.FirstOrDefault(s => string.Equals(s.Slot, t, StringComparison.OrdinalIgnoreCase)) is { HasFilament: false });
        if (sourceSlot is null)
        {
            // The pause is not a runout (operator pause,
            // or the source tray still reports filament) —
            // leave the decision marked so the monitor does
            // not re-decide every tick; a new pause episode
            // (print -> pause again) clears it.
            Program.Log($"[farm] Job {active.Job.JobId} is paused on '{active.Adapter.Name}' but no feeding tray reports empty — not a runout; leaving it paused.");
            return ("not_runout", "");
        }
        var decision = RunoutSwitch.Decide(active.PrintConfirmed, sourceSlot,
            active.Job.Material ?? "", active.Job.Color ?? "", liveTrays);
        if (string.Equals(decision.Action, "no_action", StringComparison.OrdinalIgnoreCase))
        {
            Program.Log($"[farm] Runout check for job {active.Job.JobId}: {decision.Reason}");
            return ("no_action", decision.Reason);
        }
        if (string.Equals(decision.Action, "resume", StringComparison.OrdinalIgnoreCase))
        {
            var attempts = _runoutResumeAttempts.TryGetValue(active.Job.JobId, out var n) ? n : 0;
            var (ok, reason) = await ResumeAdapterAsync(active.Adapter, ct);
            if (ok)
            {
                await _dashboard.ReportRunoutSwitchAsync(active.Job.JobId, active.Adapter.Name, "resume",
                    sourceSlot, decision.ToSlot, decision.Reason, ct);
                Program.Log($"[farm] RUNOUT job {active.Job.JobId}: {decision.Reason}");
                _runoutDecided.Remove(active.Job.JobId); // the print runs again — a later pause is a new episode
                _runoutResumeAttempts.Remove(active.Job.JobId);
                return ("resumed", decision.Reason);
            }
            attempts++;
            _runoutResumeAttempts[active.Job.JobId] = attempts;
            if (attempts >= 3)
            {
                Program.Log($"[farm] RUNOUT job {active.Job.JobId}: the resume to {decision.ToLabel} failed {attempts} times ({reason}) — stopping runout decisions for this pause; resume by hand.");
                return ("resume_failed", decision.Reason + $" The automatic resume failed {attempts} times ({reason}); resume by hand.");
            }
            _runoutDecided.Remove(active.Job.JobId); // retry on the next tick
            Program.Log($"[farm] RUNOUT job {active.Job.JobId}: resume to {decision.ToLabel} failed ({reason}) — retrying (attempt {attempts}/3).");
            return ("resume_retry", decision.Reason);
        }
        // "hold": no matching tray — report the hold and
        // the runout decision, and leave the print paused.
        await ReportHoldAsync(active.Job.JobId, "runout", decision.Reason, ct);
        await _dashboard.ReportRunoutSwitchAsync(active.Job.JobId, active.Adapter.Name, "hold",
            sourceSlot, null, decision.Reason, ct);
        Program.Log($"[farm] RUNOUT job {active.Job.JobId}: {decision.Reason}");
        return ("hold", decision.Reason);
    }

    /// <summary>Resume on the concrete adapter (the
    /// pause/resume verbs live on the concrete types,
    /// not the interface — same pattern as
    /// TryPauseFarmJobAsync / TryResumeFarmJobAsync).</summary>
    private static Task<(bool Ok, string Reason)> ResumeAdapterAsync(IPrinterAdapter adapter, CancellationToken ct) => adapter switch
    {
        SnapmakerAdapter snap => snap.ResumePrintAsync(ct),
        BambuAdapter bambu => bambu.ResumePrintAsync(ct),
        _ => Task.FromResult((false, "resume is not supported for this printer type")),
    };

    /// <summary>FAILOVER FOR COPIES (V2a, §F.34): when a
    /// batch copy (or parent) is interrupted because its
    /// printer died, move the unfinished copies on that
    /// printer to other eligible printers. Returns the
    /// reason fragment for the interrupted report ("" when
    /// nothing moved). A finished copy is never moved or
    /// duplicated; a copy with no eligible replacement
    /// stays interrupted and the dashboard re-queues it
    /// when a printer frees up. The plan store is updated
    /// so the moved copy is recorded on its new printer.</summary>
    private async Task<string> PlanBatchFailoverAsync(FarmActive active, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (BatchPlans is null) return "";
        var parentJobId = !string.IsNullOrWhiteSpace(active.Job.CopyOf)
            ? active.Job.CopyOf
            : (active.Job.BatchMode && active.Job.Qty > 1 ? active.Job.JobId : null);
        if (string.IsNullOrWhiteSpace(parentJobId)) return "";
        var plan = BatchPlans.Get(parentJobId);
        if (plan is null) return "";
        var dead = active.Adapter.Name;
        var onDead = plan.Copies.Where(c =>
            string.Equals(c.Printer, dead, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(c.State, "finished", StringComparison.OrdinalIgnoreCase)).ToList();
        if (onDead.Count == 0) return "";
        var eligible = EligiblePrintersFor(active.Job, statuses, dead);
        var decisions = CopyFailover.Decide(parentJobId, onDead, eligible);
        if (decisions.Count == 0) return "";
        var copies = plan.Copies.ToList();
        var fragments = new List<string>();
        foreach (var d in decisions)
        {
            await _dashboard.ReportBatchFailoverAsync(d, parentJobId, ct);
            var idx = copies.FindIndex(c => c.CopyIndex == d.CopyIndex);
            if (idx >= 0)
                copies[idx] = copies[idx] with { Printer = d.ToPrinter, State = "planned" };
            fragments.Add($"copy {d.CopyIndex} moved to '{d.ToPrinter}'");
            Program.Log($"[farm] BATCH FAILOVER: {d.Reason}");
        }
        BatchPlans.SavePlan(plan with { Copies = copies });
        return " " + string.Join("; ", fragments) + " (the finished copies are untouched).";
    }

    /// <summary>BRIDGE V2a (§F.35): the farm job ids
    /// with files on disk right now — started sends +
    /// active prints — so the disk watch never
    /// auto-cleans them.</summary>
    public IReadOnlyList<string> LiveFarmJobIds()
    {
        var ids = new HashSet<string>(_startedFarm.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var a in _activeFarm.Values) ids.Add(a.Job.JobId);
        return ids.ToList();
    }

    /// <summary>2026.1203.1793-bedstate-ip: restore bed-clean
    /// holds that predate this bridge run, so the re-check
    /// can engage for them. Two sources, in order:
    ///
    /// (a) THE PERSISTED STORE (BedCleanStateStore) — the
    /// true finish time the bridge itself observed before
    /// the restart. Only for adapters still "unknown"
    /// (a hold already awaiting keeps its original time).
    /// The re-check clock is seeded from the restored
    /// finish, like NoteBedFinished does for a live
    /// finish, so the post-finish trigger is due at once
    /// for an old finish.
    ///
    /// (b) THE LIVE SIGNATURE (BedCleanRestore) — for
    /// finishes that predate the store (e.g. the X2D's
    /// Dec 1 finish): the printer's own native word is
    /// FINISH/FAILED and a queued/pending job is waiting
    /// for it. The finish time is NOT on the wire
    /// (farm/jobs never serves done jobs or a finished
    /// time), so NoteBedFinished measures the 30-minute
    /// bound from now — conservative, logged plainly —
    /// and the re-check still needs a real signal to
    /// dismiss it. Runs on every tick for unknown
    /// adapters, so a job queued later still triggers
    /// it; once restored the state is awaiting_confirm
    /// and it never re-fires. Deferred printers have no
    /// live row, so they never reach (b).</summary>
    private void RestoreBedCleanStates(IReadOnlyDictionary<string, PrinterStatus> statuses, List<FarmJob> jobs)
    {
        // (a) Persisted holds first — the true finish time.
        var anyUnknown = _printers.All.OfType<BambuAdapter>()
            .Any(b => string.Equals(b.BedCleanState, "unknown", StringComparison.OrdinalIgnoreCase));
        if (anyUnknown)
        {
            var stored = BedCleanStateStore.Load();
            foreach (var bambu in _printers.All.OfType<BambuAdapter>())
            {
                if (!string.Equals(bambu.BedCleanState, "unknown", StringComparison.OrdinalIgnoreCase)) continue;
                if (!stored.TryGetValue(bambu.Name, out var rec)) continue;
                var awaitingSince = DateTimeOffset.FromUnixTimeSeconds(rec.AwaitingSinceUnix).UtcDateTime;
                bambu.RestoreBedCleanState(rec.State, awaitingSince);
                if (!string.Equals(bambu.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase)) continue;
                _bedRecheck.TryGetValue(bambu.Name, out var prev);
                _bedRecheck[bambu.Name] = (prev.LastRecheckUtc, awaitingSince, DateTime.MinValue);
                Program.Log($"[farm] Restored bed-clean hold for '{bambu.Name}' from the persisted store (finish {awaitingSince:u}); the re-check can now engage for it.");
            }
        }
        // (b) Live-signature restore — finishes that predate
        // the store.
        foreach (var bambu in _printers.All.OfType<BambuAdapter>())
        {
            if (!string.Equals(bambu.BedCleanState, "unknown", StringComparison.OrdinalIgnoreCase)) continue;
            if (!statuses.TryGetValue(bambu.Name, out var live)) continue;
            var waiting = jobs.Any(j =>
                (string.Equals((j.Status ?? "").Trim(), "queued", StringComparison.OrdinalIgnoreCase)
                    || string.Equals((j.Status ?? "").Trim(), "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase))
                && (string.Equals((j.Printer ?? "").Trim(), bambu.Name, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals((j.PrinterIp ?? "").Trim(), bambu.Ip, StringComparison.OrdinalIgnoreCase)
                    || (bambu.LiveIp is not null && string.Equals((j.PrinterIp ?? "").Trim(), bambu.LiveIp, StringComparison.OrdinalIgnoreCase)))));
            if (!BedCleanRestore.ShouldRestore(bambu.BedCleanState, live.State, live.NativeState, waiting)) continue;
            NoteBedFinished(bambu);
            Program.Log($"[farm] Restored pre-restart bed-clean hold for '{bambu.Name}': printer reports {live.NativeState} with a job waiting; the finish time is not on the wire (farm/jobs never serves done jobs or a finished time), so the 30-minute bound is measured from now ({DateTime.UtcNow:u}), not the true finish — the re-check still needs a real signal to dismiss it.");
        }
    }

    /// <summary>2026.1203.1793-bedstate-ip: persist the
    /// outstanding bed-clean holds (awaiting_confirm with
    /// their true finish times) so the next restart
    /// restores them. Writes only when the holds differ
    /// from the last write, so a steady state costs no
    /// disk write per poll. A "confirmed" bed writes
    /// nothing (the dashboard already holds the pass);
    /// an empty hold set writes an empty store. Never
    /// throws: the store logs a failed write itself.</summary>
    private void PersistBedCleanStates()
    {
        var current = new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var bambu in _printers.All.OfType<BambuAdapter>())
        {
            if (!string.Equals(bambu.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase)) continue;
            if (bambu.BedCleanAwaitingSinceUtc == DateTime.MinValue) continue;
            current[bambu.Name] = new BedCleanHoldRecord(
                "awaiting_confirm",
                new DateTimeOffset(bambu.BedCleanAwaitingSinceUtc).ToUnixTimeSeconds());
        }
        if (current.Count == _lastPersistedBedClean.Count &&
            current.All(kv => _lastPersistedBedClean.TryGetValue(kv.Key, out var prev) && prev == kv.Value))
            return;
        BedCleanStateStore.Save(current);
        _lastPersistedBedClean = current;
    }

    /// <summary>2026.1203.1787-bed-clear-recheck: the
    /// bed-clear re-check cadence. For every Bambu printer
    /// in awaiting_confirm, when a re-check is due
    /// (BedClearRecheck.DueReasons, from the dashboard's
    /// bed_clear_recheck settings — Marlena's 5 / 60 /
    /// 15 by default), re-read the printer's fresh live
    /// state and apply every real clear signal it proves
    /// (BedClearRecheck.DismissalFor): a print started
    /// (start-time check passed) or the 30-minute bound
    /// elapsed. A dismissal marks the bed confirmed with
    /// its source, clears the in-memory bed-clean hold
    /// for the waiting job(s) on that printer, and is
    /// reported to the dashboard on the next status push
    /// (bed_clean_state + bed_clean_confirmed_unix +
    /// bed_clean_confirmed_by, within 30 seconds) — the
    /// dashboard clears the job's hold and writes the
    /// bed-clear pass from that push. No signal leaves
    /// the hold and waits for the next due re-check; the
    /// re-check itself is silent then (a dismissal is the
    /// only log line). A fresh read that fails or reports
    /// offline proves nothing — the hold stands. The
    /// existing dispatch-time hold (TryStartFarmJobAsync)
    /// is untouched: the cadence is additive, it never
    /// replaces the dispatch gate, and the 30-minute
    /// bound is the same bound in both places.</summary>

    /// <summary>2026.1211.1715-visual-bed-failure-ai: automatic
    /// camera bed check, never asks the user. Two frames,
    /// local vision model, snapshot evidence pushed to the
    /// dashboard. Clear (both frames, >=85) confirms the bed
    /// with source visual_ai; object/uncertain holds.</summary>
    private async Task<BedVisualVerdict> VisualBedCheckAsync(IPrinterAdapter adapter, CancellationToken ct, bool force = false)
    {
        if (adapter is not IBedCleanState bed) return BedVisualCheck.Uncertain("no bed state for this printer");
        var now = DateTime.UtcNow;
        if (!force && _bedVisualLastUtc.TryGetValue(adapter.Name, out var last) && now - last < TimeSpan.FromSeconds(60))
            return new BedVisualVerdict(bed.BedVisualState == "" ? "uncertain" : bed.BedVisualState,
                bed.BedVisualConfidence, bed.BedVisualReason, bed.BedVisualModel);
        _bedVisualLastUtc[adapter.Name] = now;
        BedVisualVerdict verdict;
        byte[]? evidence = null;
        try
        {
            var frame1 = await adapter.TryGetSnapshotAsync(ct);
            if (frame1 is null || frame1.Length == 0)
                verdict = BedVisualCheck.Uncertain("camera snapshot unavailable (" + (adapter.LastSnapshotError ?? "no frame") + ")");
            else
            {
                evidence = frame1;
                // 2026.1212.2237: local detector first (CPU, ms);
                // Qwen vision only when detector is uncertain.
                async Task<BedVisualVerdict> JudgeAsync(byte[] frame)
                {
                    var grid = FailureFrame.FromJpeg(frame);
                    if (grid is not null)
                    {
                        var local = LocalDetector.BedVerdict(grid);
                        if (local.State != "uncertain") return local;
                    }
                    return await OllamaClient.VisionBedAsync(frame, ct);
                }
                var v1 = await JudgeAsync(frame1);
                // 2026.1213.0358: object needs two frames too
                // (was single-frame, asymmetric vs clear).
                {

                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    var frame2 = await adapter.TryGetSnapshotAsync(ct);
                    if (frame2 is null || frame2.Length == 0) verdict = BedVisualCheck.Uncertain("second camera frame unavailable");
                    else { evidence = frame2; verdict = BedVisualCheck.Combine(v1, await JudgeAsync(frame2)); }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { verdict = BedVisualCheck.Uncertain("visual check failed: " + ex.Message); }
        // 2026.1213.0358-bed-object-reconcile: a bed already
        // confirmed clear since the last finish (dashboard
        // BED CLEAR: CONFIRMED) cannot be overturned by the
        // local detector alone — no print ran since, so an
        // object verdict is a detector false positive unless
        // Qwen vision independently confirms object on the
        // evidence frame. Qwen clear/uncertain/unavailable
        // leaves the confirmed clear standing.
        // 2026.1213.0408: Qwen arbitration for EVERY local
        // object verdict, not only confirmed beds — live
        // state was awaiting_confirm (cards: "Bed: awaiting
        // confirmation") while the dashboard job already
        // read BED CLEAR: CONFIRMED, so the 0358 confirmed-
        // only guard never fired and Qwen never judged.
        // Local object + Qwen clear = clear; Qwen uncertain/
        // unavailable = uncertain hold (re-checks); Qwen
        // object = object. Occupancy in the hold reason is
        // the local detector's signature, not Qwen's.
        if (verdict.IsObject && verdict.Model == LocalDetector.ModelName && evidence is not null)
        {
            var qwen = await OllamaClient.VisionBedAsync(evidence, ct);
            if (qwen.IsObject) verdict = qwen;
            else if (qwen.IsClear)
                verdict = new BedVisualVerdict("clear", Math.Max(85, qwen.Confidence),
                    $"local detector object ({verdict.Reason}) overruled by vision clear ({qwen.Reason})", qwen.Model);
            else
                verdict = BedVisualCheck.Uncertain(
                    $"local detector object ({verdict.Reason}) unconfirmed by vision ({qwen.State}: {qwen.Reason})", qwen.Model);
        }
        bed.MarkBedVisual(verdict.State, verdict.Confidence, verdict.Reason, verdict.Model);
        if (evidence is not null)
        {
            try { await _dashboard.PushBedSnapshotAsync(new CameraSnapshot {
                PrinterName = adapter.Name, PrinterIp = adapter.Ip, PrinterType = adapter.Type,
                CapturedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                SnapshotBase64 = Convert.ToBase64String(evidence), SnapshotSource = adapter.SnapshotSource,
                CameraAvailable = true, BedVisualState = verdict.State,
                BedVisualConfidence = verdict.Confidence, BedVisualReason = verdict.Reason,
                BedVisualModel = verdict.Model }, ct); } catch { }
        }
        Program.Log($"[bed-visual] '{adapter.Name}': {verdict.State} {verdict.Confidence}% — {verdict.Reason}");
        if (verdict.IsClear) bed.MarkBedCleanConfirmed(BedVisualCheck.Source);
        return verdict;
    }

    private async Task<int> RecheckBedsAsync(List<FarmJob> jobs, CancellationToken ct)
    {
        int cleared = 0;
        // 2026.1211.1715: visual check first, ALL camera printers (P2S/X2D/U1) awaiting bed clear.
        foreach (var adapter in _printers.All)
        {
            if (adapter is IBedCleanState vb && string.Equals(vb.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase))
            {
                // 2026.1213.0408: dashboard already confirmed
                // this bed for a waiting job (bed_confirmed,
                // printer-matched on the wire) — reconcile the
                // bridge state instead of re-litigating it with
                // the camera detector every recheck.
                var dashConfirmed = jobs.Any(j => j.BedConfirmed
                    && (string.Equals((j.Printer ?? "").Trim(), adapter.Name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals((j.PrinterIp ?? "").Trim(), adapter.Ip, StringComparison.OrdinalIgnoreCase)));
                if (dashConfirmed)
                {
                    vb.MarkBedCleanConfirmed("bed_clean_control");
                    cleared++;
                    foreach (var job in jobs.Where(j => string.Equals((j.Printer ?? "").Trim(), adapter.Name, StringComparison.OrdinalIgnoreCase) || string.Equals((j.PrinterIp ?? "").Trim(), adapter.Ip, StringComparison.OrdinalIgnoreCase))) ClearHold(job.JobId, "bed-clean");
                    Program.Log($"[bed-visual] '{adapter.Name}': dashboard bed_confirmed reconciled — bridge bed state confirmed, camera recheck skipped.");
                    continue;
                }
                var verdict = await VisualBedCheckAsync(adapter, ct);
                if (verdict.IsClear) { cleared++; foreach (var job in jobs.Where(j => string.Equals((j.Printer ?? "").Trim(), adapter.Name, StringComparison.OrdinalIgnoreCase) || string.Equals((j.PrinterIp ?? "").Trim(), adapter.Ip, StringComparison.OrdinalIgnoreCase))) ClearHold(job.JobId, "bed-clean"); }
            }
        }
        var settings = jobs.Count > 0 ? jobs[0].BedClearRecheckEffective : BedClearRecheckSettings.Defaults;
        var now = DateTime.UtcNow;
        foreach (var bambu in _printers.All.OfType<BambuAdapter>())
        {
            if (!string.Equals(bambu.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase))
            {
                _bedRecheck.Remove(bambu.Name);
                continue;
            }
            _bedRecheck.TryGetValue(bambu.Name, out var state);
            var waiting = jobs.Any(j =>
                (string.Equals((j.Status ?? "").Trim(), "queued", StringComparison.OrdinalIgnoreCase)
                    || string.Equals((j.Status ?? "").Trim(), "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase))
                && (string.Equals((j.Printer ?? "").Trim(), bambu.Name, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals((j.PrinterIp ?? "").Trim(), bambu.Ip, StringComparison.OrdinalIgnoreCase)
                    || (bambu.LiveIp is not null && string.Equals((j.PrinterIp ?? "").Trim(), bambu.LiveIp, StringComparison.OrdinalIgnoreCase)))));
            var (waitingDue, idleDue, postFinishDue) = BedClearRecheck.DueReasons(
                now, state.LastRecheckUtc, waiting, state.FinishedUtc, state.PostFinishDoneForUtc, settings);
            if (!waitingDue && !idleDue && !postFinishDue)
                continue;
            _bedRecheck[bambu.Name] = (
                now,
                state.FinishedUtc,
                postFinishDue ? state.FinishedUtc : state.PostFinishDoneForUtc);
            PrinterStatus fresh;
            try
            {
                fresh = await bambu.GetStatusAsync(ct);
            }
            catch (Exception ex)
            {
                Program.Log($"[farm] Bed re-check on '{bambu.Name}': fresh read failed ({ex.Message}); hold stands until the next due re-check.");
                continue;
            }
            var (source, reason) = BedClearRecheck.DismissalFor(fresh, bambu.BedCleanAwaitingSinceUtc, now);
            if (source is null)
                continue;
            bambu.MarkBedCleanConfirmed(source);
            Program.Log($"[farm] Bed re-check on '{bambu.Name}': {reason}; bed-clean hold dismissed (source: {source}).");
            foreach (var job in jobs)
            {
                var isWaiting = (string.Equals((job.Status ?? "").Trim(), "queued", StringComparison.OrdinalIgnoreCase)
                        || string.Equals((job.Status ?? "").Trim(), "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase))
                    && (string.Equals((job.Printer ?? "").Trim(), bambu.Name, StringComparison.OrdinalIgnoreCase)
                        || (string.Equals((job.PrinterIp ?? "").Trim(), bambu.Ip, StringComparison.OrdinalIgnoreCase)
                        || (bambu.LiveIp is not null && string.Equals((job.PrinterIp ?? "").Trim(), bambu.LiveIp, StringComparison.OrdinalIgnoreCase))));
                if (isWaiting)
                    ClearHold(job.JobId, "bed-clean");
            }
        }
        return cleared;
    }

    /// <summary>2026.1203.1787-bed-clear-recheck: a print
    /// finished or failed on this Bambu printer — the bed
    /// now awaits confirmation (MarkPrintFinished), and
    /// the re-check clock starts here: the 15-minute
    /// post-finish re-check is due 15 minutes after THIS
    /// finish. Idempotent like MarkPrintFinished itself:
    /// a re-mark while already awaiting keeps the
    /// ORIGINAL finish time, so the bound and the
    /// post-finish re-check are both measured from the
    /// first finish, never reset by a re-mark.</summary>
    private void NoteBedFinished(BambuAdapter bambu)
    {
        var alreadyAwaiting = string.Equals(bambu.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase);
        bambu.MarkPrintFinished();
        if (alreadyAwaiting)
            return;
        _bedRecheck.TryGetValue(bambu.Name, out var prev);
        _bedRecheck[bambu.Name] = (prev.LastRecheckUtc, DateTime.UtcNow, DateTime.MinValue);
    }

    /// <summary>2026.1207.2248-bed-clear-printer-complete:
    /// the U1 twin of NoteBedFinished — a print finished,
    /// failed, or was stopped on this U1 printer, so the
    /// bed now awaits confirmation (MarkPrintFinished).
    /// No re-check clock: the U1 never enters the re-check
    /// cadence (its bed state is transition-driven —
    /// DetectPrinterCompleteAcks — not re-checked), and no
    /// persist/restore: a restart loses at most the
    /// in-flight awaiting flag, and the printer stays in
    /// "complete" until the tap, so the next live poll
    /// re-observes it.</summary>
    private void NoteU1BedFinished(SnapmakerAdapter snap)
    {
        snap.MarkPrintFinished();
    }

    /// <summary>2026.1207.2248-bed-clear-printer-complete:
    /// the operator tapped Complete on a printer's own
    /// screen (Marlena, Dec 7, 2026 — that tap must mark
    /// the job done AND clear the bed; most jobs are never
    /// marked Collected, and no dashboard step can be
    /// required). Watches each printer's native completion
    /// word across live polls (PrinterCompleteAck): a
    /// complete / FINISH -> standby / IDLE transition is
    /// the printer's own acknowledgement — the bed is
    /// confirmed clear with source "printer_complete". A
    /// complete / FINISH -> printing / RUNNING transition
    /// is a new print starting ("print_started"). Runs
    /// every tick, after the monitor (so this tick's
    /// finish / start observations are already in) and
    /// before the re-check: a dict lookup + string compare
    /// per printer, so the bed clears within one poll of
    /// the tap. Only an OBSERVED transition fires — a bare
    /// idle / standby word with no observed finish before
    /// it proves nothing, and an offline gap resets the
    /// previous word (a rebooted printer must never look
    /// acknowledged). The re-check cadence below stays
    /// Bambu-only and unchanged; this detector is the
    /// only bed-clear path that runs for the U1.</summary>
    private void DetectPrinterCompleteAcks(IReadOnlyDictionary<string, PrinterStatus> statuses)
    {
        foreach (var adapter in _printers.All)
        {
            var kind = adapter switch
            {
                BambuAdapter => "bambu",
                SnapmakerAdapter => "snapmaker",
                _ => "",
            };
            if (kind == "") continue;
            if (!statuses.TryGetValue(adapter.Name, out var live))
            {
                _lastNativeState.Remove(adapter.Name);
                continue;
            }
            var state = (live.State ?? "").Trim().ToLowerInvariant();
            if (state == "offline")
            {
                // An offline gap breaks the chain: a printer
                // that rebooted resets its completion word,
                // so a post-reboot standby must never read as
                // an acknowledgement of a pre-reboot finish.
                _lastNativeState.Remove(adapter.Name);
                continue;
            }
            if (adapter is not IBedCleanState bed) continue;
            var prev = _lastNativeState.TryGetValue(adapter.Name, out var p) ? p : "";
            var cur = (live.NativeState ?? "").Trim();
            var (source, reason) = PrinterCompleteAck.Detect(prev, cur, kind);
            if (source == "printer_complete")
            {
                bed.MarkBedCleanConfirmed(source);
                Program.Log($"[farm] Bed on '{adapter.Name}' confirmed clear: {reason} (source: printer_complete).");
            }
            else if (source == "print_started")
            {
                bed.MarkPrintStarted();
                Program.Log($"[farm] Bed on '{adapter.Name}' confirmed clear: {reason} (source: print_started).");
            }
            _lastNativeState[adapter.Name] = cur;
        }
    }

    /// <summary>CONTRACT-GAPS BUILD (2026.1201.1783): reconcile
    /// farm jobs this bridge did not start, every poll — so a
    /// finished job is reported even when the bridge missed
    /// its finish moment (manual start, another bridge, or a
    /// job running across a bridge restart). Two halves, both
    /// gated on exactly one 'printing' farm job matching the
    /// printer by IP or name — the dashboard's own
    /// one-print-at-a-time rule, mirrored here, so a finish
    /// is never attributed to the wrong job:
    ///
    /// (a) ADOPT WHILE PRINTING — a printer live-printing
    /// with no active entry and exactly one matching
    /// 'printing' job is adopted into _activeFarm with
    /// PrintConfirmed=true (the print is already live, so
    /// there is nothing to confirm and no 2-minute no-start
    /// clock) and added to _startedFarm (so a later
    /// dispatch=start for the same job cannot start it
    /// twice). No 'started' report is sent — the dashboard
    /// already has the job printing. The existing monitor
    /// then reports the finish live. BedWatchPending=false:
    /// adoption is not a delegated start, so no bed-watch
    /// report is held.
    ///
    /// (b) FINISH ALREADY-IDLE — a printer idle with no
    /// active entry and exactly one matching 'printing' job
    /// gets its finish from the printer's own finish word:
    /// NativeState FINISH (Bambu) or complete (Snapmaker)
    /// reports 'finished'; FAILED reports 'failed' with the
    /// fault detail; cancelled, a bare idle word, or any
    /// other word reports nothing — the bridge never
    /// guesses a finish. This half exists because the
    /// finish word survives in bare MQTT fragments that
    /// lack mc_percent, where the dashboard's
    /// progress-based sweep cannot fire. A failed report
    /// retries on the next poll (the job stays 'printing'
    /// dashboard-side); a successful one ends the job, so
    /// the next poll has no candidate. The dashboard's
    /// 'finished' handler is idempotent (already-done
    /// stamps only, already-failed+cancelled never
    /// resurrects), so a duplicate or late report is safe.
    ///
    /// Jobs with a pause/stop dispatch in flight this tick
    /// are skipped — the dispatch path owns them right now
    /// and the reconcile picks them up on the next tick once
    /// the outcome is known. A start dispatch on a
    /// 'printing' job is a no-op in the dispatch path (the
    /// start gate only fires for queued jobs), so it does
    /// not block adoption. Deferred printers never reach
    /// here: the Worker never polls their status, so no
    /// live row exists to reconcile against — adoption is
    /// inherently ownership-scoped.</summary>
    private async Task ReconcileUnstartedAsync(List<FarmJob> jobs, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        foreach (var (name, live) in statuses)
        {
            if (_activeFarm.ContainsKey(name))
                continue;
            var state = (live.State ?? "").Trim().ToLowerInvariant();
            if (state != "printing" && state != "idle")
                continue;
            var candidates = jobs.Where(j =>
            {
                var js = (j.Status ?? "").Trim().ToLowerInvariant();
                if (js != "printing")
                    return false;
                var dispatch = (j.Dispatch ?? "").Trim().ToLowerInvariant();
                if (dispatch is "pause" or "stop")
                    return false;
                var ipMatch = !string.IsNullOrWhiteSpace(j.PrinterIp) &&
                    string.Equals(j.PrinterIp.Trim(), (live.Ip ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                var nameMatch = string.Equals((j.Printer ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase);
                return ipMatch || nameMatch;
            }).ToList();
            if (candidates.Count != 1)
                continue;
            var job = candidates[0];

            if (state == "printing")
            {
                var adapter = _printers.Find(name);
                if (adapter is null)
                    continue;
                _activeFarm[name] = new FarmActive(job, adapter, DateTime.UtcNow, true, DateTime.UtcNow, false);
                _startedFarm.TryAdd(job.JobId, 0);
                Program.Log($"[farm] Adopted unstarted job {job.JobId} ('{job.Title}') on '{name}' — printer already printing; monitoring for finish.");
                continue;
            }

            // Idle, no active entry: finish from the printer's
            // own finish word, or nothing.
            var native = (live.NativeState ?? "").Trim().ToUpperInvariant();
            if (native == "FINISH" || native == "COMPLETE")
            {
                var (recGrams, recBasis) = MeasuredGrams(live, job, true);
                var ok = await _dashboard.ReportFarmJobAsync(job.JobId, "finished",
                    "Print finished (printer idle after printing; finish confirmed on reconcile).", recGrams, ct, filamentUsedGBasis: recBasis);
                if (ok)
                    Program.Log($"[farm] Job {job.JobId} on '{name}': finished — printer idle with finish word (reconciled unstarted job).");
                else
                    Program.Log($"[farm] Job {job.JobId} on '{name}': finish report failed; will retry on the next poll.");
            }
            else if (native == "FAILED" && BambuAdapter.IsTerminalCancelled(live))
            {
                var (cCodes, cError) = FaultFields(live);
                var (cGrams, cBasis) = MeasuredGrams(live, job, true);
                var ok = await _dashboard.ReportFarmJobAsync(job.JobId, "cancelled",
                    "Task cancelled on the printer (FAILED, 0x0300400C in print_error and fail_reason) — terminal; printer ready for the next job.",
                    cGrams, ct, cCodes, cError, filamentUsedGBasis: cBasis);
                Program.Log(ok
                    ? $"[farm] Job {job.JobId} on '{name}': cancelled — terminal 0x0300400C (reconciled unstarted job); no clear/reboot."
                    : $"[farm] Job {job.JobId} on '{name}': cancelled report failed; will retry on the next poll.");
            }
            else if (native == "FAILED")
            {
                // FARM REWRITE (2026.1117.2136, B3) — same
                // fault detail as the monitor's error branch:
                // the full fault detail, never the bare
                // "Printer reports a failed print."
                var fault = (live.FaultSummary ?? "").Trim();
                var reason = $"Printer '{name}' reports a failed print" +
                    (string.IsNullOrWhiteSpace(live.Detail) ? "." : $": {live.Detail}") +
                    (fault.Length > 0 && !(live.Detail ?? "").Contains(fault, StringComparison.Ordinal) ? $" Fault: {fault}." : "");
                var (faultCodes, faultError) = FaultFields(live);
                var (recFailGrams, recFailBasis) = MeasuredGrams(live, job, true);
                var ok = await _dashboard.ReportFarmJobAsync(job.JobId, "failed", reason, recFailGrams, ct, faultCodes, faultError, filamentUsedGBasis: recFailBasis);
                if (ok)
                    Program.Log($"[farm] Job {job.JobId} on '{name}': failed — printer reports a failed print (reconciled unstarted job).");
                else
                {
                    Program.Log($"[farm] Job {job.JobId} on '{name}': failed report failed; will retry on the next poll.");
                    await _errors.ReportAsync("farm.reconcile_failed_report", "error", "farm",
                        $"Reconciled 'failed' report for job {job.JobId} on '{name}' was not accepted by the dashboard.",
                        reason, job.JobId, "", ct);
                }
            }
            // Any other finish word (IDLE, CANCELLED, blank):
            // no proof of a finish — report nothing.
        }
    }

    /// <summary>AMS SAFETY REPORT (2026.1109): for one queued
    /// farm job, evaluate the AMS match from live printer
    /// telemetry and report a proven verdict to the
    /// dashboard's farm/safety-report route, so the job's
    /// ams_confirmed flag can clear with no manual AMS
    /// confirmation. Only jobs on a printer this bridge
    /// serves are evaluated (adapter resolved by name, then
    /// IP — never a substitute), and only while that printer
    /// is idle: a busy printer's AMS state is mid-use, not a
    /// verdict. A report fires only when the live verdict
    /// differs from the dashboard's current flag — a
    /// confirmed job is never re-reported, a failed report
    /// retries on the next poll, and a re-queued job (whose
    /// flags the dashboard reset) is re-reported on the
    /// next poll because the flag disagrees again. A job
    /// whose verdict cannot be proven reports nothing, and
    /// bed_vacant is never sent: this bridge cannot see the
    /// bed, so the bed check stays manual until a bed
    /// solution exists.</summary>
    private async Task ReportAmsSafetyAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (_safetyEndpointMissing)
            return;
        var status = (job.Status ?? "").Trim().ToLowerInvariant();
        if (status != "queued" && status != "pending_bridge_confirmation")
            return;
        // 2026.1212.1030-update-preempts-busy: no NEW sends
        // while a verified update drains (in-flight sends
        // above finish; install then proceeds bounded).
        if (Worker.UpdatePreempting)
        {
            await ReportHoldAsync(job.JobId, "update-preempting",
                $"[farm] Job {job.JobId}: held — verified bridge update {BridgeUpdateNotifier.PendingVersion} is preempting; new sends pause, in-flight work drains (max {Worker.UpdateDrainBound.TotalMinutes:0} min), then it installs and dispatch resumes.", ct);
            return;
        }
        ClearHold(job.JobId, "update-preempting");
        // GATE TOGGLE (2026.1126.1770-gate-toggles): with the
        // job's `ams` toggle OFF the bridge reports no AMS
        // verdict for this job — the dashboard's flag stands
        // as-is — and the bypass is logged (once per job, via
        // LogGateBypass). The verdict evaluation itself
        // (EvaluateAmsMatch) is unchanged: with the toggle ON
        // it still proves or contradicts exactly as in 1769.
        if (!job.Gates.Ams)
        {
            LogGateBypass(job.JobId, "ams");
            return;
        }
        var adapter = _printers.Find(job.Printer);
        // IP AUTO-FIX (2026.1130.1780, §F.17): a job queued
        // against the stale address still finds its printer —
        // the IP fallback matches the configured address OR
        // the live-verified one (a move that has not promoted
        // the local config yet must not orphan the job).
        adapter ??= _printers.All.FirstOrDefault(a =>
            string.Equals(a.Ip, job.PrinterIp, StringComparison.OrdinalIgnoreCase) ||
            (a.LiveIp is not null && string.Equals(a.LiveIp, job.PrinterIp, StringComparison.OrdinalIgnoreCase)));
        if (adapter is null)
            return;
        if (!statuses.TryGetValue(adapter.Name, out var live) ||
            !string.Equals(live.State, "idle", StringComparison.OrdinalIgnoreCase))
            return;
        var verdict = EvaluateAmsMatch(job, live);
        if (verdict is null || verdict.Value == job.AmsConfirmed)
            return;
        var (ok, code) = await _dashboard.ReportSafetyAsync(job.JobId, verdict.Value, ct);
        if (!ok)
        {
            if (code == System.Net.HttpStatusCode.NotFound)
            {
                _safetyEndpointMissing = true;
                Program.Log("[farm] AMS safety report: the dashboard has no farm/safety-report route yet — AMS auto-confirm is off until the dashboard is updated. No further safety reports will be sent this run.");
            }
            else
            {
                Program.Log($"[farm] AMS safety report for job {job.JobId} did not reach the dashboard ({(int)code}); it will retry on the next poll.");
            }
            return;
        }
        Program.Log(verdict.Value
            ? $"[farm] Job {job.JobId}: live AMS matches the job ({job.Material} {job.Color}) on '{adapter.Name}' — AMS confirmed to the dashboard.{AmsLog.SlotsSuffix(live)}"
            : $"[farm] Job {job.JobId}: live AMS contradicts the job ({job.Material} {job.Color}) on '{adapter.Name}' — AMS unconfirmed to the dashboard.{AmsLog.SlotsSuffix(live)}");
    }

    /// <summary>AMS SAFETY REPORT (2026.1109): the live AMS
    /// verdict for a job, from the printer's own telemetry.
    /// Returns true only on a PROVEN match, false only on a
    /// PROVEN contradiction, and null whenever the verdict
    /// cannot be told — never a guess. Source: the job's own
    /// slot when it maps to a live tray (the same
    /// SlotToToolIndex mapping and tray-id comparison as the
    /// start-time per-slot gate); when the job names no
    /// mappable slot, the single-tray aggregate — but only
    /// when the printer reports exactly one populated tray
    /// (Ams.Known). A job slot that maps but whose tray the
    /// printer does not report is unknowable, not the
    /// aggregate's tray: it returns null instead of
    /// comparing against a different tray. Material compares on
    /// the normalized base (Safety.MaterialsMatch, mirroring the
    /// dashboard's ams_material_base in 0285 — "PLA SnapSpeed"
    /// matches a job asking for "PLA", "PLA-CF" stays distinct);
    /// color uses the same three-way
    /// split as Safety (ColorsMatch = match, ColorsContradict
    /// = contradiction, neither = incomparable, e.g. a name
    /// versus a hex value — null). A blank job material or
    /// color is no requirement on that side; a blank live
    /// value where the job requires one is missing data
    /// (null); a job with no material AND no color
    /// requirement reports nothing. The U1 always returns
    /// null: its adapter reports no AMS data at all
    /// ("unverifiable"), so U1 jobs keep needing a manual
    /// AMS confirmation.</summary>
    private static bool? EvaluateAmsMatch(FarmJob job, PrinterStatus live)
    {
        (string Material, string Color) source;
        var slotIdx = GcodeFileParser.SlotToToolIndex(job.AmsSlot);
        if (slotIdx is not null)
        {
            var slot = live.Ams.Slots.FirstOrDefault(s =>
                string.Equals(s.Slot.Trim(), slotIdx.Value.ToString(), StringComparison.Ordinal));
            if (slot is null)
                return null;
            source = (slot.Material, slot.Color);
        }
        else if (live.Ams.Known)
        {
            source = (live.Ams.Material, live.Ams.Color);
        }
        else
        {
            return null;
        }
        var checkedAny = false;
        if (!string.IsNullOrWhiteSpace(job.Material))
        {
            if (string.IsNullOrWhiteSpace(source.Material))
                return null;
            if (!Safety.MaterialsMatch(job.Material, source.Material))
                return false;
            checkedAny = true;
        }
        if (!string.IsNullOrWhiteSpace(job.Color))
        {
            if (string.IsNullOrWhiteSpace(source.Color))
                return null;
            if (Safety.ColorsMatch(job.Color, source.Color))
                checkedAny = true;
            else if (Safety.ColorsContradict(job.Color, source.Color))
                return false;
            else
                return null;
        }
        return checkedAny ? true : (bool?)null;
    }

    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles):
    /// log the exact bypass line for one skipped gate, once
    /// per job+gate per bridge run (see _loggedGateBypass).
    /// The line is the contract wording, nothing appended:
    /// `gate bypassed by dashboard toggle: &lt;gate&gt;` — the
    /// job is named by the adjacent hold/start lines. Every
    /// gate site that skips because its toggle is OFF calls
    /// this; a bypass is never silent.</summary>
    private void LogGateBypass(string jobId, string gate)
    {
        if (_loggedGateBypass.Add(jobId + ":" + gate))
            Program.Log($"gate bypassed by dashboard toggle: {gate}");
    }

    /// <summary>START GATE (2026.1125.1766-remove-bed-check):
    /// the only dashboard-flag gate on a farm-job start is
    /// AMS. The automatic empty-bed gate is gone on ALL
    /// printers (Marlena, Nov 25 2026 — it kept failing on
    /// verified-clear beds; the dashboard half is 0279):
    /// bed_confirmed / bed_check are still read (no
    /// contract change) but never gate a start. Bambu
    /// delegation ("printer") is harmless — it only selects
    /// the post-dispatch bed-watch monitor (the printer's
    /// own HMS 0300-8017 detection), never a hold. GATE
    /// TOGGLE (2026.1126.1770-gate-toggles): with the job's
    /// `ams` toggle OFF this returns null — the unconfirmed
    /// flag never holds the job. The caller logs the bypass
    /// line. Returns null when the job may proceed, or the
    /// hold reason when AMS is unconfirmed.</summary>
    internal static string? StartGateHoldReason(FarmJob job) =>
        !job.Gates.Ams || job.AmsConfirmed
            ? null
            : $"[farm] Job {job.JobId} dispatch=start, but AMS is not confirmed (ams={job.AmsConfirmed}). Job left queued; bridge never starts on an unconfirmed gate.";

    /// <summary>NEVER MIX TYPES (2026.1206.1803, Marlena Dec 6
    /// 10:11): the refusal for an override that changes a
    /// model position's filament TYPE, or null when no
    /// override does. Compared on the material base via
    /// Safety.MaterialsMatch, per USED position only, and
    /// only where the file declares a material — a blank
    /// file material cannot prove a change. Positions the
    /// plate does not use, and overrides beyond the file's
    /// declared filaments, are ignored (ApplyOverrides
    /// ignores them too). The position in the reason is
    /// 1-based: it is human hold text (contract numbering
    /// rule — wire tokens stay 0-based, human labels are
    /// 1-based on both sides). Pure static, harness-pinned.</summary>
    internal static string? CrossTypeOverrideRefusal(
        IReadOnlyList<AutoRemap.PlateFilament> declaredFile,
        IReadOnlyCollection<int> usedPositions,
        IReadOnlyDictionary<int, AutoRemap.FilamentOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return null;
        foreach (var pos in usedPositions.Distinct().OrderBy(p => p))
        {
            if (pos < 0 || pos >= declaredFile.Count)
                continue;
            if (!overrides.TryGetValue(pos, out var ov))
                continue;
            var fileMaterial = declaredFile[pos].Material;
            if (string.IsNullOrWhiteSpace(fileMaterial))
                continue;
            if (Safety.MaterialsMatch(fileMaterial, ov.Material))
                continue;
            return $"filament position {pos + 1} — your colour override says {ov.Material} {AutoRemap.DisplayColor(ov.Colour)} but the file declares {fileMaterial} {AutoRemap.DisplayColor(declaredFile[pos].Color)} — an override changes colour only, never the filament type (change the plate's type by re-slicing the whole plate instead); job left queued";
        }
        return null;
    }

    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles):
    /// the sliced-file gates, as one testable decision: the
    /// unsliced-kind gate, the not-a-G-code gate, and the
    /// sliced-for-model gate, in dispatch order. Returns the
    /// hold key + reason for the first gate that refuses, or
    /// null when the file passes all three. The caller wraps
    /// this in the `slice` toggle: OFF skips the call (and
    /// logs the bypass line) instead of holding. NOT in here:
    /// the no-file gate (nothing to send without a file — it
    /// is not a slice check), the download/SHA check, the
    /// G-code readability parse, the file-tool gate (below —
    /// it needs the parsed declaration, which only exists
    /// after the download), plate packaging (which builds the
    /// sendable artifact), and the pre-send plate verification
    /// (a separate call site, also skipped when `slice` is
    /// OFF). fileName is the post-hyphenation, post-repair
    /// name; isBambuPlate is true only for a real Bambu plate
    /// name on a Bambu adapter.</summary>
    internal static (string Key, string Reason)? SliceFileGateHoldReason(FarmJob job, string fileName, bool isBambuPlate, string printerModel)
    {
        if (job.FileNeedsSlicing || !string.Equals(job.FileKind, "sliced", StringComparison.OrdinalIgnoreCase))
            return ("unsliced",
                $"[farm] Job {job.JobId} ('{job.Title}') carries an unsliced file (kind '{job.FileKind}'). Slice it for the target printer first; job left queued.");
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!isBambuPlate && ext != ".gcode" && ext != ".gco")
            return ("not-gcode",
                $"[farm] Job {job.JobId} ('{job.Title}') resolves to '{fileName}', not a G-code file. A 3MF is never uploaded as a print file; job left queued.");
        // 2026.1213.2018: per-printer slice map wins — legacy
        // sliced_for alone missed map-only slices (sliced P2S,
        // targeted X2D sailed through to pending HMS) and could
        // false-hold when an X2D slice existed in the map.
        var effectiveSlicedFor = !string.IsNullOrWhiteSpace(job.SlicedForTarget) ? job.SlicedForTarget : job.SlicedFor;
        var sfModel = NormPrinterModel(effectiveSlicedFor);
        var printerNorm = NormPrinterModel(printerModel);
        if (sfModel != "" && printerNorm != "" &&
            !printerNorm.Contains(sfModel) && !sfModel.Contains(printerNorm))
            return ("sliced-for",
                $"[farm] Job {job.JobId} ('{job.Title}') was sliced for '{effectiveSlicedFor}', but the target printer is '{printerModel}'. A sliced file is only sent to a matching printer; reslice queued dashboard-side, job left queued.");
        if (sfModel == "" && printerNorm != "" && job.SlicedForModels is { Count: > 0 } &&
            !job.SlicedForModels.Any(m => { var mm = NormPrinterModel(m); return mm != "" && (printerNorm.Contains(mm) || mm.Contains(printerNorm)); }))
            return ("sliced-for",
                $"[farm] Job {job.JobId} ('{job.Title}') has slices only for '{string.Join(", ", job.SlicedForModels)}', but the target printer is '{printerModel}'. A sliced file is only sent to a matching printer; reslice queued dashboard-side, job left queued.");
        return null;
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 6): the
    /// unknown-sliced_for gate. SliceFileGateHoldReason above
    /// only fires when sliced_for is RECORDED and mismatches —
    /// a blank sliced_for sailed through, so a U1-only
    /// Snapmaker .gcode file was sent to a Bambu printer (and
    /// vice versa) with no hold at all. When sliced_for is
    /// blank but the file itself names its origin brand (the
    /// G-code `generated by` slicer line, or the
    /// `printer_model` footer line — see
    /// InferSlicedFileBrand), a cross-brand file HOLDS here
    /// with the inferred origin named, instead of being sent.
    /// A recorded sliced_for rules instead (the gate above
    /// compares it); an uninferable origin (plain OrcaSlicer
    /// with no printer_model line) means no hold — the file
    /// cannot be proven cross-brand, so it is never refused
    /// on a guess. A same-brand file never holds. Runs only
    /// for plain G-code (a Bambu plate is Bambu-only by
    /// construction) and only with the `slice` gate ON, the
    /// same wrapping as the other slice gates. Internal static
    /// so the harness pins it; the caller reports the hold and
    /// returns, exactly like the file-tool gate.</summary>
    internal static (string Key, string Reason)? UnknownSlicedForHoldReason(FarmJob job, GcodeDeclaration decl, string printerType)
    {
        if (!string.IsNullOrWhiteSpace(job.SlicedFor))
            return null;
        var origin = InferSlicedFileBrand(decl);
        if (origin is null)
            return null;
        var target = (printerType ?? "").Trim().ToLowerInvariant();
        if (target != "bambu" && target != "snapmaker")
            return null;
        if (string.Equals(origin, target, StringComparison.OrdinalIgnoreCase))
            return null;
        var originWords = origin == "bambu" ? "a Bambu printer" : "a Snapmaker printer";
        var targetWords = target == "bambu" ? "a Bambu printer" : "a Snapmaker printer";
        var modelNote = string.IsNullOrWhiteSpace(decl.PrinterModel) ? "" : $", printer_model '{decl.PrinterModel}'";
        return ("sliced-for-unknown",
            $"[farm] Job {job.JobId} ('{job.Title}') was sliced for {originWords} (the file itself names its origin — slicer '{decl.Slicer}'{modelNote}), but no sliced_for is recorded and the target printer is {targetWords}. A file sliced for one brand is never sent to another; slice it for the target printer first. Job left queued.");
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 6): the
    /// brand a sliced file was made for, inferred from the
    /// file itself — the `generated by` slicer line first
    /// ("Snapmaker Orca" / "Bambu Studio"), then the
    /// `printer_model` footer line (a brand word, or a model
    /// token matched whole — "U1", "P2S" — never a substring,
    /// so "A1" cannot match inside another word). Plain
    /// OrcaSlicer names no brand and carries no model line
    /// here, so it reads null: uninferable, never guessed.
    /// "bambu" / "snapmaker" / null. Internal static so the
    /// harness pins it.</summary>
    internal static string? InferSlicedFileBrand(GcodeDeclaration decl)
    {
        var slicer = (decl.Slicer ?? "").ToLowerInvariant();
        if (slicer.Contains("snapmaker", StringComparison.Ordinal))
            return "snapmaker";
        if (slicer.Contains("bambu", StringComparison.Ordinal))
            return "bambu";
        var model = (decl.PrinterModel ?? "").Trim();
        if (model.Length > 0)
        {
            var lower = model.ToLowerInvariant();
            if (lower.Contains("snapmaker", StringComparison.Ordinal))
                return "snapmaker";
            if (lower.Contains("bambu", StringComparison.Ordinal))
                return "bambu";
            var tokens = lower.Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Contains("u1") || tokens.Contains("j1") || tokens.Contains("a250") || tokens.Contains("a350") || tokens.Contains("a150"))
                return "snapmaker";
            if (tokens.Contains("p2s") || tokens.Contains("x2d") || tokens.Contains("x1c") || tokens.Contains("x1") ||
                tokens.Contains("p1s") || tokens.Contains("p1p") || tokens.Contains("a1") || tokens.Contains("a1mini"))
                return "bambu";
        }
        return null;
    }

    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles):
    /// the file-tool gate, as one testable decision: the
    /// parsed file's declared tool known AND the job's slot
    /// known AND they differ — hold. Either side unknown
    /// means no hold. The caller wraps this in the `slice`
    /// toggle the same way as SliceFileGateHoldReason. The
    /// signature is exactly the 1770 one (three arguments):
    /// older harnesses call it by reflection with three
    /// arguments, so a fourth parameter — even an optional
    /// one — would break them. The live-head diagnosis rides
    /// the separate LiveHeadNoteForFileTool below.</summary>
    internal static (string Key, string Reason)? SliceToolGateHoldReason(FarmJob job, int? declaredToolIdx, int? slotIdx)
    {
        if (declaredToolIdx is not null && slotIdx is not null && declaredToolIdx.Value != slotIdx.Value)
            return ("file-tool",
                $"[farm] Job {job.JobId} ('{job.Title}') file declares tool T{declaredToolIdx.Value}, but the job's slot maps to tool T{slotIdx.Value}. A file is never sent to a mismatched tool; re-slice for the loaded tool or correct the slot. Job left queued.");
        return null;
    }

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): the live-head sentence appended to a
    /// file-tool hold reason, or "" when there is nothing to
    /// add. `liveHeadIdx` is the head the job's material+color
    /// lives on RIGHT NOW (Safety.LiveHeadForJob, from the
    /// printer's live slots), or null when the diagnosis does
    /// not apply (a printing / bridge-confirmation-pending job
    /// — see LiveResliceDiagnosisApplies — or no live slot
    /// holds the filament). It never changes the hold itself —
    /// a mismatch still holds — it only names the fix: a third
    /// head means re-slice for that head; the live head
    /// equalling the declared tool means the file is already
    /// right and the job's slot is stale; the live head
    /// equalling the slot means the slot is right and the file
    /// needs the re-slice. Null, an unknown side, or no
    /// mismatch returns "" (the exact 1770 reason stands: a
    /// color on NO head is left alone, never sliced for a
    /// wrong head).</summary>
    internal static string LiveHeadNoteForFileTool(FarmJob job, int? declaredToolIdx, int? slotIdx, int? liveHeadIdx)
    {
        if (liveHeadIdx is null || declaredToolIdx is null || slotIdx is null ||
            declaredToolIdx.Value == slotIdx.Value)
            return "";
        if (liveHeadIdx.Value == declaredToolIdx.Value)
            return $" Live slots hold {job.Material} {job.Color} on T{liveHeadIdx.Value} right now — the file already declares the right head; the job's slot is stale, correct the slot (no re-slice needed).";
        if (liveHeadIdx.Value == slotIdx.Value)
            return $" Live slots hold {job.Material} {job.Color} on T{liveHeadIdx.Value} right now — the job's slot already points at the right head; re-slice for T{liveHeadIdx.Value}.";
        return $" Live slots hold {job.Material} {job.Color} on T{liveHeadIdx.Value} right now — re-slice for T{liveHeadIdx.Value}.";
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 4): the
    /// file-tool hold reason as ONE composition — the gate
    /// reason, plus the live-head note for queued jobs, plus
    /// the tool-remap refusal when the dispatch remap refused
    /// first ("Tool remap refused: ..." — the prefix already
    /// rides planReason; before this build it was only ever
    /// logged, so the dashboard's hold never said the remap
    /// had refused and the operator could not tell a refused
    /// remap from a plain mismatch). A blank refusal appends
    /// nothing. Internal static so the harness pins the
    /// composition; the caller reports the hold and returns,
    /// exactly as before.</summary>
    internal static string ComposeFileToolHoldReason(FarmJob job, int? declaredToolIdx, int? slotIdx, int? liveHeadIdx, string toolRemapRefusal)
    {
        var reason = SliceToolGateHoldReason(job, declaredToolIdx, slotIdx)?.Reason ?? "";
        if (LiveResliceDiagnosisApplies(job))
            reason += LiveHeadNoteForFileTool(job, declaredToolIdx, slotIdx, liveHeadIdx);
        if (!string.IsNullOrWhiteSpace(toolRemapRefusal))
            reason += " " + toolRemapRefusal.Trim();
        return reason;
    }

    /// <summary>MULTI-TRAY (2026.1203.1790-multi-tray): resolve
    /// a job's per-position tray map from its ams_slots — entry i
    /// is the tray (0-based tool index) for filament position i,
    /// null when that entry is blank or unmappable. Returns null
    /// for a single-tray job (ams_slots absent, empty, or all
    /// blank): the single ams_slot then applies to every used
    /// position, exactly as today. A position beyond the array
    /// has no tray. Internal static so the harness can call it
    /// directly, like SliceToolGateHoldReason.</summary>
    internal static int?[]? ResolveTrayMap(FarmJob job)
    {
        if (job.AmsSlots is null || job.AmsSlots.Length == 0)
            return null;
        if (job.AmsSlots.All(s => string.IsNullOrWhiteSpace(s)))
            return null;
        return GcodeFileParser.SlotsToToolIndexes(job.AmsSlots);
    }

    /// <summary>"ANY" PICK STABILITY CACHE (2026.1206.1803-
    /// queue-clearing, item 8): the resolved tray per "any"
    /// position, per job id, in memory only. A pick must be
    /// STABLE once made for a dispatch — never re-randomised
    /// every poll — so TryAutoRemap reads the cached pick for
    /// the job and passes it to AutoRemap.Remap, which honours
    /// it while it is still eligible (live, same material,
    /// colour still unclaimed) and re-resolves randomly only
    /// when it is not. A cached pick is never trusted blind:
    /// eligibility is re-checked against the live AMS on
    /// every use. Capped at 128 jobs (a clear on overflow —
    /// the next poll re-randomises once, and a bridge restart
    /// clears it anyway); entries for finished jobs linger
    /// harmlessly until then, validated on use. Guarded by
    /// AnyTrayCacheLock: the farm poll is single-threaded
    /// today, but a static cache must never corrupt if that
    /// changes.</summary>
    private static readonly Dictionary<string, Dictionary<int, int>> AnyTrayCache = new(StringComparer.Ordinal);
    private static readonly object AnyTrayCacheLock = new();

    /// <summary>AUTO-REMAP (2026.1203.1792-auto-remap): derive
    /// the tray map for a Bambu job from the packaged plate +
    /// live AMS state. Returns (Ok, TrayIndex, TrayMap, Note,
    /// HoldReason). TrayIndex/TrayMap are the map to use from
    /// here: the single tray index when exactly one position
    /// is used (the single-tray verifier path), the
    /// per-position map when the job is multi-tray or the
    /// remap derived one for a multi-position plate, else the
    /// caller's map unchanged. Note is the remap detail when
    /// a tray actually changed, "" otherwise. Ok false
    /// carries HoldReason naming the missing filament. Never
    /// throws: a plate that cannot be read keeps the claimed
    /// map (the verifier decides) or, with no claim, fails
    /// with the ams-slot-unknown reason. Internal static so
    /// the harness can call it directly, like
    /// ResolveTrayMap.</summary>
    internal static (bool Ok, int? TrayIndex, int?[]? TrayMap, string Note, string? HoldReason) TryAutoRemap(
        FarmJob job, string platePath, PrinterStatus live, int? trayIdx, int?[]? trayMap)
    {
        var (filaments, usedPositions) = BambuPlatePackager.ReadPlateFilaments(platePath);
        var liveTrays = AutoRemap.LiveTraysFromSlots(live.Ams?.Slots ?? new List<AmsSlot>());
        // The claimed map: the job's per-position map when it
        // has one, else the single tray expanded to every used
        // position, else all-null.
        int?[]? claimed = trayMap;
        if (claimed is null && trayIdx is not null)
        {
            var size = Math.Max(filaments.Count, 1);
            foreach (var p in usedPositions)
                if (p >= 0) size = Math.Max(size, p + 1);
            claimed = new int?[size];
            foreach (var p in usedPositions)
                if (p >= 0 && p < claimed.Length) claimed[p] = trayIdx.Value;
        }
        var hasClaim = claimed is not null && claimed.Any(t => t is not null);
        // No live AMS state at all: nothing can be derived.
        // A claimed map stands (the verifier decides); with
        // no claim the deferred hold is due.
        if (liveTrays.Count == 0)
        {
            if (!hasClaim)
                return (false, trayIdx, trayMap, "",
                    "no live AMS trays are reported, so the trays cannot be derived — set the job's AMS slot (e.g. A3) and retry once the printer reports its AMS state");
            return (true, trayIdx, trayMap, "", null);
        }
        // The plate header declares no filaments: nothing to
        // match against. Same rule as above.
        if (filaments.Count == 0)
        {
            if (!hasClaim)
                return (false, trayIdx, trayMap, "",
                    "the plate declares no filament material+color, so the trays cannot be derived — set the job's AMS slot (e.g. A3) and retry");
            return (true, trayIdx, trayMap, "", null);
        }
        var file = filaments
            .Select(f => new AutoRemap.PlateFilament(f.Material, f.Color))
            .ToList();
        // Single-filament fallback: exactly one used position
        // and the header does not declare its filament — the
        // job's own material+color stand in for it (the
        // dashboard's job material+color IS the filament for a
        // 1-filament job).
        if (usedPositions.Length == 1)
        {
            var p = usedPositions[0];
            // JOB COLOUR IS AUTHORITATIVE (2026.1213.0925-colour-spaghetti-u1-dispatch):
            // live Dec 13 collar job PETG Black, slice declared
            // green, remap matched file green -> green tray ->
            // printed green. For a single-filament job the job's
            // material+colour IS the filament; file declaration
            // is only the slice preset. Explicit per-position
            // overrides below still win over this.
            if (p >= 0 && p < file.Count &&
                !string.IsNullOrWhiteSpace(job.Material) && !string.IsNullOrWhiteSpace(job.Color) &&
                !AutoRemap.IsAnyColour(job.Color))
                file[p] = new AutoRemap.PlateFilament(job.Material, job.Color);
        }
        // FILAMENT OVERRIDE (2026.1206.1802-filament-override,
        // Route B — Marlena Dec 6, 2026): a per-job colour
        // override from the dashboard replaces the file's
        // declared filament for that position, IN MEMORY ONLY —
        // the file is never rewritten and the override never
        // applies to another job. The override wins over the
        // file's declaration (and over the single-filament
        // fallback above) and is matched against live AMS trays
        // with the same tiered matching as the remap itself, so
        // "the file says PETG Red, print PETG White" sends the
        // position to a live tray holding PETG White. A job
        // with no override gets the file's list back unchanged
        // (today's behaviour). A field that is present but
        // unparseable logs a warning and proceeds on the file's
        // filaments — never a guessed tray, never a silent
        // wrong colour the dashboard can diagnose from the log.
        var declaredFile = file;
        var overrides = job.FilamentOverrides;
        if (job.HasFilamentOverrideField && overrides.Count == 0)
            Program.Log($"[farm] Job {job.JobId} carries a filament_override the bridge could not parse — proceeding with the file's declared filaments.");
        // NEVER MIX TYPES (2026.1206.1803, Marlena Dec 6
        // 10:11): an override to a different filament type
        // is REFUSED here — the bridge is the last gate
        // before plastic and never remaps a model position
        // across types. The dashboard enforces it at save;
        // this is the enforcement at send. A "different
        // type" is judged on the material BASE (so "PLA
        // SnapSpeed" vs "PLA" is the same type), and only
        // for positions the file actually declares — a blank
        // file material cannot prove a change, so it is not
        // refused here (the remap's own type filter still
        // applies). Route A (a file change, whole-plate
        // uniform) is the only path to change a plate's
        // type. "Any" overrides are checked too: an "any"
        // whose material differs from the file's is a type
        // change, not a colour pick, and is refused with
        // the same reason instead of failing later as "no
        // free tray" (which would misname the problem).
        if (CrossTypeOverrideRefusal(declaredFile, usedPositions, overrides) is { } typeRefusal)
            return (false, trayIdx, trayMap, "", typeRefusal);
        var applied = AutoRemap.ApplyOverrides(file, usedPositions, overrides);
        file = applied.Effective.ToList();
        // "ANY" stability (2026.1206.1803, item 8): the last
        // dispatch's picks for this job, copied out under the
        // lock so the remap cannot be raced by another poll.
        IReadOnlyDictionary<int, int>? cachedAnyPicks = null;
        lock (AnyTrayCacheLock)
        {
            if (AnyTrayCache.TryGetValue(job.JobId, out var cached))
                cachedAnyPicks = new Dictionary<int, int>(cached);
        }
        // SUPPORT EXCEPTION (2026.1211.0103): the plate's own
        // support positions (from its embedded header) ride
        // into the remap, so the no-mix gate exempts exactly
        // the positions the file defines as support. A plate
        // that carries no support info passes none — the gate
        // is strict for it.
        var supportPositions = BambuPlatePackager.ReadPlateSupportPositions(platePath);
        var result = AutoRemap.Remap(file, usedPositions, claimed, liveTrays, cachedAnyPicks, supportPositions);
        if (!result.Ok)
        {
            // Name the override when the failing position
            // carries one: the hold must say it is the user's
            // override that has no tray, and what the file
            // says — never just the override's colour, which
            // would read as if the file wanted it. An "any"
            // override instead names the missing MATERIAL
            // plainly, never a colour — the remap's
            // MissingDetail already says so ("position 0
            // (any PETG) has no free PETG tray").
            var holdReason = result.MissingDetail;
            if (result.FailedPosition is int failedAnyPos &&
                overrides.TryGetValue(failedAnyPos, out var failedAnyOverride) &&
                AutoRemap.IsAnyColour(failedAnyOverride.Colour))
            {
                holdReason = result.MissingDetail ??
                    $"filament position {failedAnyPos + 1} (any {failedAnyOverride.Material}) has no free {failedAnyOverride.Material} tray";
            }
            else if (result.FailedPosition is int failedPos && applied.Overridden.Contains(failedPos) &&
                overrides.TryGetValue(failedPos, out var failedOverride))
            {
                var declared = failedPos >= 0 && failedPos < declaredFile.Count ? declaredFile[failedPos] : null;
                var fileSays = declared is null ? "not declared by the file"
                    : $"{declared.Material} {AutoRemap.DisplayColor(declared.Color)}";
                // Human hold text: 1-based positions (numbering
                // rule). Both sources are named explicitly
                // (override says X, file says Y) — never a
                // mixed "PETG Red" that reads as one source.
                holdReason = $"filament position {failedPos + 1} — your colour override says {failedOverride.Material} {AutoRemap.DisplayColor(failedOverride.Colour)} (file says {fileSays}) — has no live AMS tray holding it. Load {failedOverride.Material} {AutoRemap.DisplayColor(failedOverride.Colour)} or change the override; job left queued";
            }
            return (false, trayIdx, trayMap, "", holdReason);
        }
        // "ANY" stability (2026.1206.1803, item 8): record
        // this dispatch's picks for the job, so the next poll
        // reuses them instead of re-randomising. Only "any"
        // positions are cached (named picks are deterministic
        // already); a pick that came from the operator's
        // claim is cached too — the claim wins again next
        // time anyway, so the cache changes nothing for it.
        if (result.TrayMap is not null)
        {
            Dictionary<int, int>? picks = null;
            foreach (var pos in applied.Overridden)
            {
                if (pos < 0 || pos >= result.TrayMap.Length)
                    continue;
                if (!overrides.TryGetValue(pos, out var ov) || !AutoRemap.IsAnyColour(ov.Colour))
                    continue;
                if (result.TrayMap[pos] is not int tray)
                    continue;
                picks ??= new Dictionary<int, int>();
                picks[pos] = tray;
            }
            if (picks is not null)
            {
                lock (AnyTrayCacheLock)
                {
                    if (AnyTrayCache.Count >= 128)
                        AnyTrayCache.Clear();
                    AnyTrayCache[job.JobId] = picks;
                }
            }
        }
        var note = result.Changed ? result.Detail : "";
        if (applied.Note.Length > 0)
            note = applied.Note + (note.Length > 0 ? "; " + note : "");
        if (trayMap is not null)
            return (true, trayIdx, result.TrayMap, note, null);
        if (usedPositions.Length == 1)
        {
            var p = usedPositions[0];
            var single = p >= 0 && p < result.TrayMap.Length ? result.TrayMap[p] : trayIdx;
            return (true, single, null, note, null);
        }
        return (true, null, result.TrayMap, note, null);
    }

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): true only for a QUEUED farm job — the only
    /// status a live-color re-slice diagnosis may be computed
    /// for. A printing job is never re-sliced (its print is
    /// already running on the head it started on), and a
    /// bridge-confirmation-pending job is never re-sliced
    /// either (its start is already forwarded and awaiting
    /// print confirmation — re-slicing under it would strand
    /// the confirmation). The dispatch guard in
    /// TryStartFarmJobAsync already returns early for any
    /// other status; this is the explicit, testable form of
    /// that guard for the new diagnosis call sites, so a
    /// future caller cannot compute a re-slice target for a
    /// job that must not be re-sliced.</summary>
    internal static bool LiveResliceDiagnosisApplies(FarmJob job) =>
        string.Equals((job.Status ?? "").Trim(), "queued", StringComparison.OrdinalIgnoreCase);

    /// <summary>TOOL-HEAD REMATCH (2026.1211.0103-tool-remap-
    /// autoslice-queue-filament, Marlena Dec 11, 2026, 00:57):
    /// true for a QUEUED or a bridge-confirmation-PENDING job —
    /// the two statuses a dispatch-to-start may run for. The
    /// dispatch-time tool remap (plain G-code + Bambu plate)
    /// rewrites tool numbers in a TEMP file at send time,
    /// BEFORE the start command is sent, so a pending job's
    /// start has not been forwarded yet and the remap cannot
    /// strand a confirmation. Deliberately wider than
    /// LiveResliceDiagnosisApplies (queued only): a re-slice
    /// diagnosis for a pending job WOULD strand the
    /// confirmation, so that stays queued-only — but the remap
    /// is not a re-slice, it is the fix that lets the pending
    /// job start instead of re-parsing and holding forever
    /// (the Concave Arches case: file T0, slot T1,
    /// pending_bridge_confirmation, remap never fired because
    /// this gate read queued-only). A printing job never
    /// reaches a remap (the dispatch guard already returns
    /// early for any other status).</summary>
    internal static bool DispatchToolRemapApplies(FarmJob job) =>
        string.Equals((job.Status ?? "").Trim(), "queued", StringComparison.OrdinalIgnoreCase)
        || string.Equals((job.Status ?? "").Trim(), "pending_bridge_confirmation", StringComparison.OrdinalIgnoreCase);

    private async Task TryStartFarmJobAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        // (B) Update preempt blocks farm sends HERE, at the
        // send entry — not only in the AMS safety report.
        // A job already sending is in _sendingFarm and its
        // background task drains; no NEW send launches.
        if (Worker.UpdatePreempting && !_sendingFarm.ContainsKey(job.JobId))
        {
            await ReportHoldAsync(job.JobId, "update-preempting",
                $"[farm] Job {job.JobId}: held — verified bridge update {BridgeUpdateNotifier.PendingVersion} is preempting; new sends pause, in-flight work drains (max {Worker.UpdateDrainBound.TotalMinutes:0} min), then it installs and dispatch resumes.", ct);
            return;
        }
        ClearHold(job.JobId, "update-preempting");
        // A job already handed to a printer (this run) is
        // monitored, never re-started — even if its
        // 'started' report POST failed on the last poll.
        if (_startedFarm.ContainsKey(job.JobId))
        {
            // Surface it: a queued job this bridge believes
            // it already started must not wait silently.
            await ReportHoldAsync(job.JobId, "already-started",
                $"[farm] Job {job.JobId}: this bridge already handed it to a printer this run and is monitoring it; not re-starting. If the printer is idle and nothing is printing, the start did not take — software recovery re-dispatches.", ct);
            return;
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a send already in flight
        // for this job (background task) — the poll loop
        // must not prep or launch a second one. Silent:
        // the launch logged when the send started, and a
        // per-poll log line would spam every tick while
        // an upload is in flight.
        if (_sendingFarm.TryGetValue(job.JobId, out var sendStartedUtc))
        {
            if (DateTime.UtcNow - sendStartedUtc < TimeSpan.FromMinutes(17))
            {
                await ReportHoldAsync(job.JobId, "send-in-flight",
                    $"[farm] Job {job.JobId}: send already in flight since {sendStartedUtc:HH:mm:ss} UTC; waiting for it to finish or expire.", ct);
                return;
            }
            // Stale send claim (2026.1212.0830): the send
            // token caps at 15 minutes, so a claim older
            // than that is a wedged background send, not a
            // live upload. Expire it and fall through to a
            // fresh attempt instead of waiting forever.
            _sendingFarm.TryRemove(job.JobId, out _);
            ClearHold(job.JobId, "send-in-flight");
            Program.Log($"[farm] Job {job.JobId}: stale send claim from {sendStartedUtc:HH:mm:ss} UTC expired — retrying the send.");
        }
        // FAILURE RECOVERY backoff gate: not yet due = wait
        // (other ready jobs proceed); due = fall through the
        // full gate sequence again (AMS/remap/reslice/bed
        // visual/clear-error all re-run before dispatch).
        if (_sendRetry.TryGetValue(job.JobId, out var retry) && retry.NextUtc > DateTime.UtcNow)
        {
            await ReportHoldAsync(job.JobId, "send-retry-backoff",
                $"[farm] Job {job.JobId}: send-retry attempt {retry.Attempt} backing off until {retry.NextUtc:HH:mm:ss} UTC; dispatch resumes automatically then.", ct);
            return;
        }
        ClearHold(job.JobId, "send-retry-backoff");
        // Only queued / pending jobs start. A printing job
        // still carries its start dispatch until its
        // 'finished' report clears it, so the status guard
        // is what keeps a running print from re-starting.
        var status = (job.Status ?? "").Trim().ToLowerInvariant();
        if (status != "queued" && status != "pending_bridge_confirmation")
            return;

        var adapter = _printers.Find(job.Printer);
        // 2026.1213.1646-live-ip-authoritative: serial, then ANY known address
        // (configured/live/recorded/second) — a job
        // carrying stale .125 finds the printer whose
        // config primary is now live .127, and a job
        // carrying .127 finds it before promotion.
        adapter ??= _printers.FindByAddress(job.PrinterIp);
        if (adapter is null)
        {
            await ReportHoldAsync(job.JobId, "no-printer",
                $"[farm] Job {job.JobId} dispatch=start, but no printer '{job.Printer}' / {job.PrinterIp} is configured on this bridge. No substitution, job left queued.", ct);
            return;
        }
        ClearHold(job.JobId, "no-printer");
        // 2026.1213.1646-live-ip-authoritative: fresh status address is live
        // proof — adopt/promote it before any gate, wake,
        // upload, or command reads the configured IP.
        if (adapter is BambuAdapter bambuLive && statuses.TryGetValue(adapter.Name, out var liveRow)
            && !string.IsNullOrWhiteSpace(liveRow.Ip)
            && !string.Equals(liveRow.Ip, adapter.Ip, StringComparison.OrdinalIgnoreCase))
            bambuLive.AdoptLiveAddress(liveRow.Ip);
        // SEND SERIALIZE (2026.1212.1006-x2d-send-serialize-
        // ftps-stall): one in-flight send per PRINTER. Dec 12
        // collar+Revolution both launched to the same X2D and
        // raced its single FTPS pool to a flat 15-min cancel.
        // A second job for a busy-sending printer waits QUEUED
        // with this exact hold; it is never launched. The
        // atomic claim happens at launch below (prep between
        // here and there can take minutes).
        var sendHolder = C3DBridge.Printers.PrinterSendGate.Holder(adapter.Name);
        if (sendHolder is not null && !string.Equals(sendHolder, job.JobId, StringComparison.OrdinalIgnoreCase))
        {
            await ReportHoldAsync(job.JobId, "printer-send-busy",
                $"[farm] Job {job.JobId}: printer '{adapter.Name}' already has a send in flight (job {sendHolder}); this job waits queued — one send per printer, dispatch resumes automatically when it finishes.", ct);
            return;
        }
        ClearHold(job.JobId, "printer-send-busy");
        // GATE TOGGLES (2026.1126.1770-gate-toggles): this
        // job's toggles, read once here and used by every gate
        // below. All true when the dashboard serves no
        // gate_toggles field (FarmJob.Gates coalesces null).
        var gates = job.Gates;
        // 2026.1213.1557-pending-hms-recovery-resend: idle
        // WITH an HMS/print_error fault is a latched error,
        // not a clear printer (PrinterWake.IsIdleClear).
        // This gate read State only, so an idle faulted P2S
        // took the dispatch, never started, and the job sat
        // pending. Route idle+fault through the wake path:
        // latch-clear an unchanged fault, proceed only on a
        // fresh idle-clear report, else hold naming the HMS
        // (dashboard recovery then shifts/re-sends).
        var idleWithFault = statuses.TryGetValue(adapter.Name, out var live0)
            && string.Equals(live0.State, "idle", StringComparison.OrdinalIgnoreCase)
            && PrinterWake.HasFault(live0)
            && !(adapter is BambuAdapter && BambuAdapter.IsTerminalCancelled(live0));
        if (!statuses.TryGetValue(adapter.Name, out var live) ||
            !string.Equals(live.State, "idle", StringComparison.OrdinalIgnoreCase)
            || idleWithFault)
        {
            // GATE TOGGLES (2026.1126.1770-gate-toggles,
            // Marlena Nov 26 2026): `printer_live` OFF skips
            // the live-idle start-time check entirely — the job
            // proceeds on the last-known status (or a synthesized
            // idle status when the bridge has no status at all:
            // no live data means no live contradiction for the
            // AMS checks below either). The operator asked for
            // this bypass explicitly; starting on a printer the
            // bridge cannot see is the operator's call, and the
            // bypass line is in the log. `wake` OFF skips the
            // wake attempt below (no light toggle, no bed jog,
            // no latch clear) and the job holds, with the bypass
            // line — it never proceeds on a stale status it did
            // not try to refresh.
            if (!gates.PrinterLive)
            {
                LogGateBypass(job.JobId, "printer_live");
                live ??= new PrinterStatus { Name = adapter.Name, Type = adapter.Type, Ip = adapter.Ip, State = "idle" };
                ClearHold(job.JobId, "wake");
            }
            else if (!gates.Wake)
            {
                LogGateBypass(job.JobId, "wake");
                await ReportHoldAsync(job.JobId, "wake",
                    $"[farm] Job {job.JobId}: printer '{adapter.Name}' is not live-idle and the wake gate is bypassed by dashboard toggle — no wake attempted (no light toggle, no bed jog, no latch clear). Job left queued.", ct);
                return;
            }
            else
            {
                // WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
                // stale-recovery, Marlena Nov 26 2026): the printer
                // is not live-idle — it may be asleep with a stale
                // error latch (the P2S, Nov 26: feed silent, old HMS
                // from a cancelled print, AMS already confirmed).
                // Try once to wake it (light first, bed jog only if
                // confirmed idle and the light drew no fresh report,
                // latch clear only for an unchanged fault) and
                // re-check; a fresh idle report lets the dispatch
                // carry on below on that fresh status. Throttled to
                // one attempt per 10 minutes per printer, so a held
                // job never hammers the printer. A real error (or no
                // answer at all) keeps the job queued, with the wake
                // attempt + outcome in the log and on the job's
                // "wake" hold key — never silent, never forced.
                // A printer that is PRINTING or PAUSED is never
                // woken at all (guard in PrinterWake,
                // 2026.1204-light-wake): it is provably alive and
                // busy, and the light wake would turn its chamber
                // light off mid-print.
                // 2026.1213.1620-wake-live-ip-latch-clear:
                // adopt the fresh status address before waking
                // so latch-clear goes to live 10.0.0.127, never
                // stale configured/job 10.0.0.125.
                if (adapter is BambuAdapter bambuWake && live is not null
                    && !string.IsNullOrWhiteSpace(live.Ip)
                    && !string.Equals(live.Ip, adapter.Ip, StringComparison.OrdinalIgnoreCase))
                    bambuWake.AdoptLiveAddress(live.Ip);
                var wake = await _wake.TryWakeForDispatchAsync(adapter, live, _activeFarm.TryGetValue(adapter.Name, out var wakeActive) && wakeActive.PrintConfirmed, ct); // 1940: unconfirmed pending must not block latch-clear
                if (!wake.Dispatchable)
                {
                    await ReportHoldAsync(job.JobId, "wake", wake.HoldReason, ct);
                    return;
                }
                ClearHold(job.JobId, "wake");
                live = wake.FreshStatus!;
            }
        }
        // 2026.1207-calibration-controls: a calibrating
        // printer reports "idle" on both brands, so the
        // idle check above is not enough — a job must
        // never start under a calibration run (the run
        // moves the toolhead and heats the bed). The
        // tracker's own flag is checked as well as the
        // status overlay, because the `printer_live`
        // bypass above can synthesize an idle status
        // that carries no calibrating flag. The job
        // holds with the plain reason and starts on the
        // next tick after the run completes; the hold
        // clears the tick the run is no longer active.
        if (live.Calibrating || IsCalibrating(adapter.Name))
        {
            await ReportHoldAsync(job.JobId, "calibrating",
                $"[farm] Job {job.JobId}: printer '{adapter.Name}' is calibrating — the job waits for the run to finish.", ct);
            return;
        }
        ClearHold(job.JobId, "calibrating");
        // BATCH MODE (Bridge V2a, §F.33): plan the extra
        // copies across the other free eligible printers.
        // The parent job itself is copy 1 on this printer
        // and continues down the normal path; a failed or
        // impossible plan falls back to a single
        // multi-copy plate, never a hold.
        await MaybePlanBatchAsync(job, statuses, ct);

        // BED CHECK REMOVED (2026.1125.1766-remove-bed-check,
        // Marlena Nov 25 2026): the automatic empty-bed gate
        // is gone on ALL printers — the dashboard half is
        // 0279. bedDelegated below no longer gates a start:
        // it only selects the post-dispatch bed-watch monitor
        // (the printer's own start-time foreign-object
        // detection, HMS 0300-8017), which fails a job the
        // printer itself refuses to start and never holds
        // one. A delegated marker on a non-Bambu printer is
        // still not a bed-watch (the U1 has no printer-side
        // bed detection) — it simply means nothing now.
        var bedDelegated = job.BedCheckDelegatedToPrinter && adapter is BambuAdapter;
        // 2026.1202.1785-fleet-hub-parity (G11): bed-confirm
        // hold. A print finished or failed on this Bambu
        // printer and the bed has not been confirmed clear
        // since — the next job HOLDS with a clear reason
        // and a bounded path forward, never forever: the
        // operator taps "Confirm bed clear" on the
        // dashboard (farm control `bed_clean`), waits for
        // the 30-minute auto-release, or moves the job to
        // another printer. This hold is Marlena's rule
        // (Dec 2, 2026 — the bed check revoked, reimplemented
        // as a confirm step), NOT a debug gate: it is
        // independent of the gate toggles and of the removed
        // snapshot-comparison bed check — there is no
        // snapshot comparison anywhere in this build. The
        // automatic, fast detection of a clear bed is the
        // printer's own start-time foreign-object check
        // (HMS 0300-8017): a print that confirms started
        // passed it, so MarkPrintStarted clears the state.
        // The U1 has no bed-clean dispatch hold — it never
        // enters this hold (Bambu only), and its bed state
        // is transition-driven instead
        // (DetectPrinterCompleteAcks): the operator tapping
        // Complete on its screen (complete -> standby) or a
        // new print starting (complete -> printing) clears
        // it, so the dashboard's "Awaiting bed clear" count
        // drops from the U1's confirmed push.
        // 2026.1211.1715-visual-bed-failure-ai: BEFORE every
        // print, automatic camera check (P2S/X2D/U1). Recent
        // clear (<10 min, no finish since) skips re-check;
        // object/uncertain holds with snapshot evidence.
        // Never asks the user, no time auto-release.
        if (adapter is IBedCleanState bedHold)
        {
            // 2026.1213.0408: dashboard-confirmed bed for THIS
            // job/printer skips the camera gate and reconciles
            // bridge state (was: bridge awaiting_confirm held
            // a BED CLEAR: CONFIRMED job on detector object).
            if (job.BedConfirmed && !string.Equals(bedHold.BedCleanState, "confirmed", StringComparison.OrdinalIgnoreCase))
                bedHold.MarkBedCleanConfirmed("bed_clean_control");
            var recentClear = job.BedConfirmed
                || string.Equals(bedHold.BedCleanState, "confirmed", StringComparison.OrdinalIgnoreCase)
                || bedHold.BedVisualState == "clear" && bedHold.BedVisualUnix is long vu
                && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - vu < 600
                && !string.Equals(bedHold.BedCleanState, "awaiting_confirm", StringComparison.OrdinalIgnoreCase);
            if (!recentClear)
            {
                var verdict = await VisualBedCheckAsync(adapter, ct);
                if (!verdict.IsClear)
                {
                    await ReportHoldAsync(job.JobId, "bed-clean",
                        $"[farm] Job {job.JobId}: automatic camera bed check on '{adapter.Name}' = {verdict.State} ({verdict.Confidence}%) — {verdict.Reason}. Held; snapshot evidence on the dashboard. It re-checks automatically.", ct);
                    return;
                }
            }
            ClearHold(job.JobId, "bed-clean");
        }
        // GATE TOGGLE (2026.1126.1770-gate-toggles): with the
        // job's `ams` toggle OFF the unconfirmed-AMS flag never
        // holds the job (StartGateHoldReason returns null) and
        // the bypass is logged.
        // QUEUE-CLEARING (2026.1206.1803, item 1 — LEFT ALONE):
        // the first 1803 draft deferred this hold to the
        // auto-remap step for Bambu jobs, on the diagnosis
        // that a genuinely-mismatched job can never be
        // AMS-confirmed and so never reaches the remap that
        // could fix it. The Dec 6 10:05 live evidence
        // contradicts that diagnosis: the alphabet job (file
        // PETG Red, no live Red tray) reached the remap step
        // 9+ times in 1802 (every auto-remap refusal is AFTER
        // this gate), and setting the White override cleared
        // the hold and dispatch was attempted at 09:57:58 —
        // the override path already works through this gate.
        // The dashboard confirms AMS from its own live-slots
        // verdict (ams_confirmed_by 'live_slots'), and a
        // confirmation once made stands on later pushes even
        // when the match later breaks — so a mismatched job
        // is not gated here. The hard-return stands exactly
        // as in 1802; nothing is deferred.
        if (!gates.Ams)
        {
            LogGateBypass(job.JobId, "ams");
        }
        else if (StartGateHoldReason(job) is { } gateReason)
        {
            await ReportHoldAsync(job.JobId, "gates", gateReason, ct);
            return;
        }
        ClearHold(job.JobId, "gates");
        // Live AMS contradiction check (mirror of Safety):
        // only when the printer actually reports AMS data.
        // A name-vs-hex color pair is incomparable, not a
        // contradiction — the dashboard's verdict stands.
        // GATE TOGGLE (2026.1126.1770-gate-toggles): with the
        // job's `ams` toggle OFF this aggregate check is
        // skipped (bypass logged) instead of holding.
        if (!gates.Ams)
        {
            LogGateBypass(job.JobId, "ams");
        }
        else if (live.Ams.Known)
        {
            if (!string.IsNullOrWhiteSpace(job.Material) && !string.IsNullOrWhiteSpace(live.Ams.Material) &&
                !Safety.MaterialsMatch(job.Material, live.Ams.Material))
            {
                await ReportHoldAsync(job.JobId, "ams-material",
                    $"[farm] Job {job.JobId}: live AMS material changed since dispatch (printer reports '{live.Ams.Material}', job needs '{job.Material}'). Job left queued.{AmsLog.SlotsSuffix(live)}", ct);
                return;
            }
            if (!string.IsNullOrWhiteSpace(job.Color) && !string.IsNullOrWhiteSpace(live.Ams.Color) &&
                Safety.ColorsContradict(job.Color, live.Ams.Color))
            {
                await ReportHoldAsync(job.JobId, "ams-color",
                    $"[farm] Job {job.JobId}: live AMS color changed since dispatch (printer reports '{live.Ams.Color}', job needs '{job.Color}'). Job left queued.{AmsLog.SlotsSuffix(live)}", ct);
                return;
            }
        }
        ClearHold(job.JobId, "ams-material");
        ClearHold(job.JobId, "ams-color");
        // FARM REWRITE (2026.1117.2136, B1): the job's AMS tray,
        // mapped once here and reused by the per-slot gate, the
        // file-tool gate, the pre-send verifier, and the start
        // payload — never recomputed per call site. A Bambu job
        // whose slot cannot be mapped refuses NOW, before any
        // download: an unknown tray never defaults to tray 0
        // (the Nov 17 P2S incident: job said A3, the bridge
        // sent tray 0). MULTI-TRAY (2026.1203.1790-multi-tray):
        // a job that specifies ams_slots carries a tray per
        // filament position (trayMap); it is tray-specified
        // when at least one of those entries maps, even when
        // the single ams_slot is blank — the per-position
        // verification happens in the pre-send verifier, which
        // is the only gate that knows the plate's used positions.
        var trayIdx = GcodeFileParser.SlotToToolIndex(job.AmsSlot);
        var trayMap = ResolveTrayMap(job);
        var hasMultiTray = trayMap is not null && trayMap.Any(t => t is not null);
        // AUTO-REMAP (2026.1203.1792-auto-remap): a deferred
        // early hold — set when an AMS hold below is deferred
        // to the remap step after packaging (which derives
        // the trays from the plate + live AMS). The remap
        // step clears these keys on success or replaces them
        // with the auto-remap-missing hold on failure.
        var remapPending = false;
        if (adapter is BambuAdapter && trayIdx is null && !hasMultiTray)
        {
            // GATE TOGGLE (2026.1126.1770-gate-toggles): with
            // the job's `ams` toggle OFF an unmappable slot
            // does not hold the job — trayIdx stays null, the
            // pre-send AMS/tray checks below are skipped the
            // same way, and the start carries a null tray (the
            // printer's default tray). The bypass is logged.
            if (!gates.Ams)
            {
                LogGateBypass(job.JobId, "ams");
            }
            else
            {
                // AUTO-REMAP (2026.1203.1792-auto-remap): the
                // job names no mappable tray — do NOT hold
                // here. The remap step after packaging derives
                // the trays from the plate's filament list +
                // the live AMS; it holds there
                // (auto-remap-missing) when a needed filament
                // is genuinely not loaded. The bridge never
                // defaults to tray 0, before or after.
                remapPending = true;
                Program.Log($"[farm] Job {job.JobId} names no AMS tray — auto-remap will derive trays from the plate after packaging.");
            }
        }
        ClearHold(job.JobId, "ams-slot-unknown");
        // GATE-AMS BUILD (2026.1105): live per-slot check. The
        // single-filament check above only runs when exactly
        // one tray is populated — with a full 4-slot AMS it
        // never runs at all, so a job could start on a slot
        // whose live filament contradicts the job. Check the
        // job's own slot against the live per-slot rows: the
        // job's ams_slot maps to a tool index (SlotToToolIndex),
        // and the live slot is the tray whose id equals that
        // index — live slot ids ARE the tool index on every
        // printer (contract §F.3, bridge 1765: Bambu tray ids
        // are 0-based, and the U1 adapter reports 0-based tool
        // indices). A material or color contradiction on THAT
        // slot holds the job; an unmappable slot, a missing
        // live slot, or incomparable values mean no hold — the
        // dashboard's verdict stands. MULTI-TRAY (2026.1203.1790-
        // multi-tray): this single-slot check is skipped for a
        // multi-tray job — the job carries one color for a
        // multi-color plate, so comparing it against any one
        // tray would false-refuse. The pre-send verifier does
        // the per-position checks instead (every used position's
        // tray exists + material matches), which is the
        // authoritative gate for a multi-tray job.
        var liveSlotIdx = trayIdx;
        if (!gates.Ams)
        {
            // GATE TOGGLE (2026.1126.1770-gate-toggles): with
            // the job's `ams` toggle OFF the per-slot check is
            // skipped (bypass logged) instead of holding on a
            // live slot that contradicts the job.
            LogGateBypass(job.JobId, "ams");
        }
        else if (trayMap is not null)
        {
            Program.Log($"[farm] Job {job.JobId} multi-tray job (trays [{string.Join(",", trayMap.Select(t => t is null ? "?" : t.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))}]) — per-slot live check deferred to the pre-send verifier.");
        }
        else if (liveSlotIdx is not null)
        {
            var liveSlot = live.Ams.Slots.FirstOrDefault(s =>
                string.Equals(s.Slot.Trim(), liveSlotIdx.Value.ToString(), StringComparison.Ordinal));
            if (liveSlot is not null)
            {
                // LIVE-COLOR RESLICE (2026.1126.1771-live-color-
                // reslice): when the job's own slot contradicts
                // the job, say where the filament actually lives
                // right now — the slot is stale, not the filament
                // missing. Queued jobs only (never a printing or
                // bridge-confirmation-pending one). The hold is
                // unchanged; only the reason gains the live head.
                var liveHeadNote = "";
                if (LiveResliceDiagnosisApplies(job))
                {
                    var liveHead = Safety.LiveHeadForJob(job.Material, job.Color, live);
                    if (liveHead is not null && liveHead.Value != liveSlotIdx.Value)
                        liveHeadNote = $" Live slots hold {job.Material} {job.Color} on T{liveHead.Value} — the job's slot looks stale; correct the slot or re-slice for T{liveHead.Value}.";
                }
                if (!string.IsNullOrWhiteSpace(job.Material) && !string.IsNullOrWhiteSpace(liveSlot.Material) &&
                    !Safety.MaterialsMatch(job.Material, liveSlot.Material))
                {
                    // AUTO-REMAP (2026.1203.1792-auto-remap):
                    // the job's single claimed tray contradicts
                    // the live tray — a stale slot, not a
                    // missing filament. For a Bambu job with
                    // the `ams` gate ON, defer: the remap step
                    // after packaging re-derives the tray from
                    // the live AMS (or holds there naming the
                    // missing filament). Every other case holds
                    // here, as today.
                    if (adapter is BambuAdapter && gates.Ams)
                    {
                        remapPending = true;
                        Program.Log($"[farm] Job {job.JobId} claimed tray {job.AmsSlot} contradicts the live tray (material '{liveSlot.Material}' vs job '{job.Material}') — auto-remap will re-derive the tray from the plate after packaging.");
                    }
                    else
                    {
                        await ReportHoldAsync(job.JobId, "ams-slot-material",
                            $"[farm] Job {job.JobId}: live AMS slot {job.AmsSlot} reports material '{liveSlot.Material}', job needs '{job.Material}'. Job left queued.{liveHeadNote}{AmsLog.SlotsSuffix(live)}", ct);
                        return;
                    }
                }
                if (!string.IsNullOrWhiteSpace(job.Color) && !string.IsNullOrWhiteSpace(liveSlot.Color) &&
                    Safety.ColorsContradict(job.Color, liveSlot.Color))
                {
                    // AUTO-REMAP (2026.1203.1792-auto-remap):
                    // same deferral as the material
                    // contradiction above — a stale color on the
                    // claimed tray is re-derived from the live
                    // AMS by the remap step, not held here.
                    if (adapter is BambuAdapter && gates.Ams)
                    {
                        remapPending = true;
                        Program.Log($"[farm] Job {job.JobId} claimed tray {job.AmsSlot} contradicts the live tray (color '{liveSlot.Color}' vs job '{job.Color}') — auto-remap will re-derive the tray from the plate after packaging.");
                    }
                    else
                    {
                        await ReportHoldAsync(job.JobId, "ams-slot-color",
                            $"[farm] Job {job.JobId}: live AMS slot {job.AmsSlot} reports color '{liveSlot.Color}', job needs '{job.Color}'. Job left queued.{liveHeadNote}{AmsLog.SlotsSuffix(live)}", ct);
                        return;
                    }
                }
            }
        }
        ClearHold(job.JobId, "ams-slot-material");
        ClearHold(job.JobId, "ams-slot-color");
        // 2026.1202.1785-fleet-hub-parity (G10): print from
        // a dashboard-supplied URL — SAFE FORM ONLY. When the
        // job carries no `file_url` but does carry
        // `source_url` + `source_sha256` (CONTRACT.md §A),
        // the file is downloaded from the source URL and
        // SHA-256-verified exactly like a dashboard download
        // (DownloadFileAsync) before anything is printed.
        // The Bearer key is never sent to an external host
        // (see DownloadFileAsync). A source_url WITHOUT a
        // source_sha256 is HELD — never printed unverified.
        // `file_url` present wins: the existing path below
        // is unchanged.
        var downloadUrl = job.FileUrl ?? "";
        var expectedHash = job.FileSha256;
        var fromSourceUrl = false;
        if (string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(job.SourceUrl))
        {
            if (string.IsNullOrWhiteSpace(job.SourceSha256))
            {
                await ReportHoldAsync(job.JobId, "unverified-source",
                    $"[farm] Job {job.JobId} ('{job.Title}') carries a source URL but no expected SHA-256 — the file cannot be verified, so it is never printed. Job left queued.", ct);
                return;
            }
            downloadUrl = job.SourceUrl;
            expectedHash = job.SourceSha256;
            fromSourceUrl = true;
            Program.Log($"[farm] Job {job.JobId} ('{job.Title}') will download its file from the dashboard-supplied source URL (SHA-256 verified before printing).");
        }
        else if (job.FileMissing || string.IsNullOrWhiteSpace(job.FileUrl))
        {
            await ReportHoldAsync(job.JobId, "no-file",
                $"[farm] Job {job.JobId} ('{job.Title}') is dispatched and its printer is idle, but the farm job carries no print file yet. Job left queued; never guessed.", ct);
            return;
        }
        ClearHold(job.JobId, "no-file");
        ClearHold(job.JobId, "unverified-source");
        var fileName = SanitizeFileName(job.FileName ?? "");
        if (string.IsNullOrWhiteSpace(fileName) && fromSourceUrl)
        {
            // G10: no dashboard file name — take the last URL
            // segment (sanitized, never trusted raw: no path
            // separators survive SanitizeFileName).
            var last = downloadUrl.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            fileName = SanitizeFileName(Uri.UnescapeDataString(last));
        }
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = job.JobId + ".gcode";
        // The pre-repair name, for the Drive fallback below:
        // the WordPress dedup suffix never survives into the
        // local Drive folders, but the file may have been
        // uploaded there under either spelling. It is also the
        // pre-hyphenation name: a file stored on Drive under
        // its old underscore spelling is still found.
        var originalFileName = fileName;
        // FARM REWRITE (2026.1117.2136, B5): the dispatch
        // naming path hyphenates — an underscore in the
        // dashboard file name never reaches a temp file, an
        // FTPS destination, or a subtask_name.
        fileName = FileNames.Hyphenate(fileName);
        // WordPress/Media dedup renames a stored Bambu plate to
        // ".gcode-<digits>.3mf" (and defensively ".gcode_<digits>.3mf");
        // repair it to the canonical ".gcode.3mf" before the plate
        // gate, so the job is not refused as "not a G-code file". The
        // repaired name is then used for the temp file, the FTPS
        // destination, the StartPrint URL, and file/subtask_name.
        if (adapter is BambuAdapter)
        {
            var repairedFileName = BambuAdapter.RepairPlateFileName(fileName);
            if (!string.Equals(repairedFileName, fileName, StringComparison.Ordinal))
            {
                Program.Log($"[farm] Plate filename repaired '{fileName}' -> '{repairedFileName}' for job {job.JobId}.");
                fileName = repairedFileName;
            }
        }
        // 2026.1102.2214-send-fallback — Bambu plates: a
        // .gcode.3mf plate is the Bambu-native sliced file
        // (FTPS upload to /cache + project_file), so it
        // passes this gate for Bambu adapters only.
        // Moonraker print/start cannot print a 3MF, so the
        // refusal below stands for every other adapter.
        // SKU sliced filename sent to printer; no SKU ->
        // source filename; underscores -> hyphens.
        fileName = FileNames.SkuFileName(job.Sku, job.SourceFileName, fileName);
        var isBambuPlate = adapter is BambuAdapter &&
            (fileName.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".gcode_.3mf", StringComparison.OrdinalIgnoreCase));
        // GATE TOGGLE (2026.1126.1770-gate-toggles): with the
        // job's `slice` toggle OFF the sliced-file gates
        // (unsliced / not-gcode / sliced-for — see
        // SliceFileGateHoldReason) are skipped and the bypass
        // is logged, so the file is sent as-is. The no-file
        // gate above still holds: a bypass cannot conjure a
        // file. Stale hold keys clear on a pass or a bypass,
        // exactly as they did when each gate passed in turn.
        if (!gates.Slice)
        {
            LogGateBypass(job.JobId, "slice");
            ClearHold(job.JobId, "unsliced");
            ClearHold(job.JobId, "not-gcode");
            ClearHold(job.JobId, "sliced-for");
        }
        else if (SliceFileGateHoldReason(job, fileName, isBambuPlate, adapter.Name) is { } sliceHold)
        {
            await ReportHoldAsync(job.JobId, sliceHold.Key, sliceHold.Reason, ct);
            return;
        }
        else
        {
            ClearHold(job.JobId, "unsliced");
            ClearHold(job.JobId, "not-gcode");
            ClearHold(job.JobId, "sliced-for");
        }

        // Carry the job out: download (verified) → upload → start.
        var tempPath = Path.Combine(Config.TempDir, FileNames.DispatchTempName(job.JobId, fileName));
        var (dlOk, dlReason) = await _dashboard.DownloadFileAsync(downloadUrl, tempPath, expectedHash, ct);
        if (!dlOk)
        {
            // G: FALLBACK (2026.1105): the dashboard download
            // failed — try the local Drive for Desktop sync
            // copy before holding the job. A found copy is
            // streamed to the same temp path and SHA-checked
            // exactly like a download; the job then carries on
            // below as if the download had succeeded. No local
            // copy (or a bad one) keeps the existing download
            // hold: leave queued and retry on a later poll,
            // never report a failed print for a file problem.
            var (localOk, _) = await DriveDesktopClient.TryUseLocalCopyAsync(
                fileName, originalFileName, expectedHash, tempPath, _config, ct);
            if (localOk)
            {
                Program.Log($"[farm] Job {job.JobId} file download failed ({dlReason}); used the local Drive for Desktop copy instead.");
            }
            else
            {
                // Transient (network/dashboard): leave queued
                // and retry on a later poll, never report a
                // failed print for a download problem.
                await ReportHoldAsync(job.JobId, "download",
                    $"[farm] Job {job.JobId} file download failed ({dlReason}). Job left queued for retry.", ct);
                Cleanup(tempPath);
                return;
            }
        }
        ClearHold(job.JobId, "download");
        // BRIDGE-READS BUILD: streaming parse of the verified
        // download, BEFORE upload. The parse never alters the
        // file and never starts a print. Parse failure is a
        // HOLD with reason ("file unreadable"), never a failed
        // print and never a guessed declaration. The parse is
        // reported to the dashboard best-effort first, so the
        // dashboard stores the declaration even when a gate
        // below holds the job; a failed report never holds
        // or fails the job (an older dashboard simply rejects
        // the unknown status and stores nothing).
        // 2026.1102.2214-send-fallback — a Bambu plate is a
        // ZIP, not G-code text, so there is no G-code
        // declaration to parse from it; its tool/nozzle
        // gates do not apply. The parse runs for
        // .gcode/.gco only, and a plate keeps an empty
        // declaration (FirstTool "" maps to no tool, so
        // the tool gate below cannot hold it).
        var decl = new GcodeDeclaration { ParseOk = true };
        if (!isBambuPlate)
        {
            decl = await GcodeFileParser.ParseAsync(tempPath, ct);
            if (decl.ParseOk)
            {
                _lastParse[adapter.Name] = decl;
                // 2026.1119.0710-resume-filament: the file
                // totals ride the same report (CONTRACT.md
                // §C.1) — grams (header or E-sum) + minutes
                // (header). Slicer estimates, never measured
                // use; the dashboard stores only a positive
                // figure and never clears the dispatch for it.
                // AUX-REACH (2026.1204.1798-aux-reach): the
                // same report carries the file's extrusion
                // extents + used tools (no nozzle map: a plain
                // G-code file carries no config maps to read
                // one from — the dashboard gate fails closed
                // on the missing datum, never on a guess).
                var (gMinX, gMaxX, gMinY, gMaxY, gMaxZ) = AuxReach.ReadFileExtentsUnion(tempPath);
                var usedIds = decl.ToolsInOrder
                    .Select(t => (t ?? "").Trim().TrimStart('T', 't'))
                    .Where(s => int.TryParse(s, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var n)
                        && GcodeFileParser.IsRealToolIndex(n))
                    .Select(int.Parse)
                    .Distinct().OrderBy(n => n)
                    .Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await _dashboard.ReportFileParseAsync(job.JobId, decl, ct,
                    decl.TotalGrams, decl.TotalGramsBasis, decl.TotalMinutes, decl.TotalMinutesBasis,
                    gMinX, gMaxX, gMinY, gMaxY, gMaxZ, null, string.Join(",", usedIds));
            }
            if (!decl.ParseOk)
            {
                await ReportHoldAsync(job.JobId, "file-unreadable",
                    $"[farm] Job {job.JobId} ('{job.Title}') file downloaded and SHA-verified, but the G-code could not be read ({decl.ParseError}). Job left queued; never guessed.", ct);
                Cleanup(tempPath);
                return;
            }
        }
        ClearHold(job.JobId, "file-unreadable");
        // GATE MIRROR (same hold pattern as the live AMS-color
        // hold): parsed declared tool known AND printer-side
        // tool known AND they differ -> hold with reason.
        // Printer-side tool comes from the job's ams_slot via
        // SlotToToolIndex; unmappable slot labels and tool-less
        // files mean unknown -> no hold. The mapping is
        // SlotToToolIndex (see it): A-form and T-form are
        // exact, a bare integer is a legacy 1-based slot
        // number. A wrong mapping can only hold a job, never
        // mis-start one.
        var declaredIdx = GcodeFileParser.ToolToIndex(decl.FirstTool);
        var slotIdx = trayIdx;
        // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-remap):
        // at dispatch, instead of holding a single-tool U1 job
        // on a file-tool mismatch (and waiting for a re-slice
        // that stores a new plate), rewrite the downloaded
        // G-code's tool numbers to the live head — on a temp
        // file only, never stored — verify the remapped file
        // declares the live head, and send it. One stored slice
        // serves any head; that is the storage saving. The
        // remap runs AFTER the parse and BEFORE the file-tool
        // gate, for non-Bambu plates only, with the `slice`
        // gate ON only (OFF sends the file as-is — no remap),
        // and for a QUEUED or bridge-confirmation-PENDING job
        // (DispatchToolRemapApplies — the remap rewrites a temp
        // file before the start is sent, so a pending job's
        // start has not been forwarded yet; a printing job never
        // reaches a remap, and this is the dispatch-to-start
        // method only).
        // Bambu plates never remap (isBambuPlate → skip). A
        // failed plan or a failed verification falls through
        // to the existing file-tool gate unchanged (it holds
        // with the file-tool reason + live-head note; the
        // dashboard re-slices per 0288). A successful remap
        // satisfies the file-tool gate (single-tool + material
        // + nozzle + live head already proved, remapped file
        // verified), so the gate is not run for this dispatch.
        string? remappedPath = null;
        var remapSatisfiedGate = false;
        var remapNote = "";
        // QUEUE-CLEARING (2026.1206.1803, item 4): the tool
        // remap's refusal, when it refused (never "already
        // correct" — that is not a refusal). Captured here so
        // the file-tool hold reason below can carry it to the
        // dashboard instead of leaving it in the log only.
        var toolRemapRefusal = "";
        if (!isBambuPlate && gates.Slice && DispatchToolRemapApplies(job))
        {
            var liveHead = Safety.LiveHeadForJob(job.Material, job.Color, live);
            if (liveHead is not null && declaredIdx is not null && liveHead.Value != declaredIdx.Value)
            {
                double? liveNozzleMm = null;
                if (live.NozzleDiameters.TryGetValue(
                        liveHead.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), out var headNozzle))
                    liveNozzleMm = headNozzle;
                if (GcodeToolRemap.TryPlan(decl, job.Material, job.Color, liveHead, liveNozzleMm,
                        out var mapping, out var planReason))
                {
                    var fromTool = declaredIdx.Value;
                    var candidatePath = tempPath + ".remap";
                    var rewritten = await GcodeToolRemap.RemapFileAsync(tempPath, candidatePath, mapping, ct);
                    if (rewritten > 0 && await GcodeToolRemap.VerifyRemappedAsync(candidatePath, liveHead.Value, ct))
                    {
                        remappedPath = candidatePath;
                        decl = await GcodeFileParser.ParseAsync(candidatePath, ct);
                        _lastParse[adapter.Name] = decl;
                        remapSatisfiedGate = true;
                        remapNote = $"Remapped T{fromTool}->T{liveHead.Value} at dispatch (live {job.Material} {job.Color} on T{liveHead.Value}); no new slice stored.";
                        Program.Log($"[farm] Job {job.JobId} tool remap: T{fromTool} -> T{liveHead.Value} (live {job.Material} {job.Color} on T{liveHead.Value}); no new slice stored");
                    }
                    else
                    {
                        Cleanup(candidatePath);
                        Program.Log($"[farm] Job {job.JobId} tool remap verification failed for T{fromTool} -> T{liveHead.Value}; falling through to the file-tool gate (re-slice path).");
                    }
                }
                else if (!string.Equals(planReason, GcodeToolRemap.AlreadyCorrectReason, StringComparison.Ordinal))
                {
                    toolRemapRefusal = planReason;
                    Program.Log($"[farm] Job {job.JobId} {planReason}");
                }
            }
        }
        // GATE TOGGLE (2026.1126.1770-gate-toggles): with the
        // job's `slice` toggle OFF the file-tool gate is
        // skipped (bypass logged) instead of holding on a
        // declared-tool / job-slot mismatch. LIVE-COLOR
        // RESLICE (2026.1126.1771-live-color-reslice): when
        // the gate fires, the hold reason names the live head
        // — see the branch below.
        if (!gates.Slice)
        {
            LogGateBypass(job.JobId, "slice");
            ClearHold(job.JobId, "file-tool");
        }
        else if (remapSatisfiedGate)
        {
            // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
            // remap): the remap already proved single-tool +
            // material + nozzle + live head, and the remapped
            // file was verified to declare the live head — the
            // file-tool gate is satisfied by the remap and is
            // not run for this dispatch.
            ClearHold(job.JobId, "file-tool");
            Program.Log($"[farm] Job {job.JobId} file-tool gate satisfied by the tool remap; gate not run.");
        }
        else if (SliceToolGateHoldReason(job, declaredIdx, slotIdx) is { } toolHold)
        {
            // LIVE-COLOR RESLICE (2026.1126.1771-live-color-
            // reslice): the hold itself is unchanged — the job
            // still waits, it has no slice for the live head yet
            // — but the reason names the head the job's
            // material+color lives on RIGHT NOW (live slots;
            // queued jobs only, never a printing or
            // bridge-confirmation-pending one), so the
            // dashboard/operator can see that a re-slice for
            // T<live> (or a slot correction, when the file
            // already declares the live head) is the fix,
            // instead of a bare mismatch. The bridge never
            // queues that re-slice itself: slice jobs come from
            // the dashboard (farm/slice-jobs), which resolves
            // target_tool from the same live slots — the bridge
            // slices for the head the dashboard asks for and
            // verifies the output declares it (SlicePoller).
            // QUEUE-CLEARING (2026.1206.1803, item 4): the
            // composition also appends the tool-remap refusal
            // when the dispatch remap refused first — before
            // this build the refusal ("Tool remap refused:
            // ...") was only ever logged, so the dashboard's
            // hold never said the remap had refused.
            var reason = ComposeFileToolHoldReason(job, declaredIdx, slotIdx,
                LiveResliceDiagnosisApplies(job)
                    ? Safety.LiveHeadForJob(job.Material, job.Color, live)
                    : null, toolRemapRefusal);
            await ReportHoldAsync(job.JobId, toolHold.Key, reason, ct);
            Cleanup(tempPath);
            return;
        }
        else
        {
            ClearHold(job.JobId, "file-tool");
        }
        // QUEUE-CLEARING (2026.1206.1803, item 6): the
        // unknown-sliced_for gate — plain G-code only (a Bambu
        // plate is Bambu-only by construction), `slice` gate
        // ON only (OFF sends the file as-is). A blank
        // sliced_for used to sail through, so a U1-only
        // Snapmaker .gcode file was sent to a Bambu printer
        // with no hold at all; when the file itself names its
        // origin brand (slicer line or printer_model footer)
        // and it is not the target's brand, the job HOLDS
        // here with the inferred origin named, instead of
        // being sent. Runs after the file-tool gate, mirroring
        // its cleanup (report + return, temp file removed).
        if (!isBambuPlate && gates.Slice &&
            UnknownSlicedForHoldReason(job, decl, adapter.Type) is { } unknownHold)
        {
            await ReportHoldAsync(job.JobId, unknownHold.Key, unknownHold.Reason, ct);
            Cleanup(tempPath);
            return;
        }
        else
        {
            ClearHold(job.JobId, "sliced-for-unknown");
        }
        // BAMBU PLATE PACKAGING (2026.1117.1920-gcode3mf-package):
        // Bambu Studio slices produce plain G-code, and the
        // dashboard stores plain G-code slices (its slice-report
        // endpoint rejects anything that does not read as
        // G-code, so packaging at slice time is impossible).
        // A plain G-code file renamed to .gcode.3mf is NOT a
        // plate: BambuAdapter.ReadNozzleMapping opens the plate
        // as a ZIP, finds no project_settings.config, and
        // StartPrint is refused on the dual-nozzle X2D — that
        // was the Blink failure and the farm's 11.5% success
        // rate. So, for Bambu printers only, the downloaded
        // file is packaged into a REAL .gcode.3mf ZIP here,
        // after every file gate and before upload; the packaged
        // file is what gets uploaded and started, under the
        // same file NAME (RepairPlateFileName already gave it
        // the .gcode.3mf name). An already-packaged plate is
        // used as-is; a packaging failure HOLDS the job
        // ("plate-package") and files an error report — the
        // job stays queued for retry, and a print is NEVER
        // started from an unpackaged or bad file.
        var startPath = remappedPath ?? tempPath;
        string? packagedPath = null;
        string? plateRemappedPath = null;
        string? normalizedPath = null;
        string? recoloredPath = null;
        void CleanupStartFiles()
        {
            Cleanup(tempPath);
            if (remappedPath is not null) Cleanup(remappedPath);
            if (packagedPath is not null) Cleanup(packagedPath);
            if (plateRemappedPath is not null) Cleanup(plateRemappedPath);
            if (normalizedPath is not null) Cleanup(normalizedPath);
            if (recoloredPath is not null) Cleanup(recoloredPath);
        }
        if (adapter is BambuAdapter bambuAdapter)
        {
            var plateNumber = int.TryParse(job.Plate, out var pn) && pn > 0 ? pn : 1;
            var (packOk, packPath, alreadyPackaged, packError) = BambuPlatePackager.PackageForPrint(
                startPath, tempPath + ".plate", plateNumber, bambuAdapter.Name, bambuAdapter.IsDualNozzle, job.Material, job.Title);
            if (!packOk)
            {
                Cleanup(tempPath);
                if (remappedPath is not null) Cleanup(remappedPath);
                Program.Log($"[farm] Job {job.JobId} plate packaging failed: {packError}");
                await ReportHoldAsync(job.JobId, "plate-package",
                    $"[farm] Job {job.JobId} ('{job.Title}') sliced file could not be packaged into a .gcode.3mf plate ({packError}). Job left queued.", ct);
                await _errors.ReportAsync("plate_package_failed", "error", "farm",
                    $"Packaging of farm job {job.JobId} failed.", packError ?? "", job.JobId, "", ct);
                return;
            }
            if (!alreadyPackaged && packPath is not null)
            {
                packagedPath = packPath;
                startPath = packPath;
                Program.Log($"[farm] Job {job.JobId} sliced G-code packaged into a real .gcode.3mf plate ({new FileInfo(packPath).Length} bytes).");
            }
        }
        // BAMBU PLATE CONFIG NORMALIZATION (2026.1129.1779-
        // slice-config-complete): an already-packaged plate is
        // used as-is by PackageForPrint — including one whose
        // project_settings.config filament_map is SHORTER than
        // the project filament count (the CLI export's Echo
        // Spot plate: 4 entries for a 5-filament project).
        // That plate remaps fine and passes pre-send
        // verification (both only check USED positions), then
        // FAILS at StartPrint, which validates every position.
        // So the config is completed HERE, from the plate's own
        // embedded G-code header, through the ONE shared
        // routine the slice service uses too — the
        // ALREADY-STORED plate works on retry without a
        // re-slice. Runs unconditionally (it is a repair, like
        // packaging — not a policy gate, so the `slice` toggle
        // does not skip it). A plate that cannot be normalized
        // is NOT held here: it continues on the original plate
        // and the remap / verifier / StartPrint still refuse a
        // mapping that cannot be determined, with their own
        // reasons. On success the normalized plate is what
        // gets remapped, verified, uploaded and started.
        if (adapter is BambuAdapter bambuNormalize)
        {
            var (normOk, normPath, alreadyComplete, normError, normDetail) =
                BambuPlatePackager.TryNormalizePlateConfig(startPath, tempPath + ".normalized-plate", bambuNormalize.IsDualNozzle);
            if (!alreadyComplete && normOk && normPath is not null)
            {
                normalizedPath = normPath;
                startPath = normPath;
                Program.Log($"[farm] Job {job.JobId} plate config normalized at dispatch: {normDetail}");
            }
            else if (!alreadyComplete && !normOk)
            {
                Program.Log($"[farm] Job {job.JobId} plate config normalization failed ({normError}); continuing with the original plate — the remap, pre-send verifier and StartPrint still refuse a mapping that cannot be determined.");
            }
        }
        // AUTO-REMAP (2026.1203.1792-auto-remap, Marlena Dec 3
        // 2026): at send time the bridge matches each filament
        // position in the sliced file to the live AMS tray that
        // actually holds that material+color, and sends with
        // that mapping — the file still says A1,A2; the send
        // remaps to A3,A4. No re-slice, no manual tray picking.
        // Runs for Bambu jobs with the `ams` gate ON, after
        // packaging + normalization (startPath is the exact
        // plate about to be sent) and before the 1778 plate
        // remap + pre-send verifier, so both see the remapped
        // trays. A claimed tray that still matches live is
        // kept (explicit wins when correct); a stale claim is
        // re-derived from the live AMS; a needed filament on
        // NO live tray HOLDS (auto-remap-missing), naming the
        // material+color. `ams` OFF keeps today's bypass (no
        // remap). A non-Bambu job never reaches this step.
        string autoRemapNote = "";
        if (adapter is BambuAdapter && gates.Ams)
        {
            var (remapOk, remapTrayIdx, remapTrayMap, remapDetail, remapHoldReason) =
                TryAutoRemap(job, startPath, live, trayIdx, trayMap);
            if (!remapOk)
            {
                CleanupStartFiles();
                Program.Log($"[farm] Job {job.JobId} auto-remap refused the send: {remapHoldReason}");
                await ReportHoldAsync(job.JobId, "auto-remap-missing",
                    $"[farm] Job {job.JobId} ('{job.Title}') auto-remap refused the send: {remapHoldReason} Job left queued; nothing was uploaded.", ct);
                await _errors.ReportAsync("auto_remap_missing_filament", "error", "farm",
                    $"Auto-remap refused farm job {job.JobId}.", remapHoldReason ?? "", job.JobId, "", ct);
                return;
            }
            trayIdx = remapTrayIdx;
            trayMap = remapTrayMap;
            // The remap step resolved any deferred early hold:
            // the trays are now derived from the plate + live
            // AMS, so a stale-slot contradiction no longer
            // stands. Clearing a key that was never set is a
            // no-op.
            ClearHold(job.JobId, "ams-slot-unknown");
            ClearHold(job.JobId, "ams-slot-material");
            ClearHold(job.JobId, "ams-slot-color");
            if (remapDetail.Length > 0)
            {
                autoRemapNote = remapDetail;
                Program.Log($"[farm] Job {job.JobId} {remapDetail}");
            }
            else if (remapPending)
            {
                Program.Log($"[farm] Job {job.JobId} auto-remap verified the claimed trays against the plate + live AMS; no change.");
            }
        }
        // PREVIEW RECOLOUR (2026.1213.0925, completed
        // 2026.1213.1030-preview-thumb-sku-lookup): job
        // colour authoritative in the printer preview too —
        // filament_colour AND the rendered plate_1.png /
        // embedded thumbnail pixels (a black collar
        // previewed green when only the header was
        // rewritten). Every outcome is logged, including
        // every skip — the old condition chain skipped
        // silently on a blank/Any/unmapped colour or a
        // multi-position plate, so a green preview had no
        // log line explaining itself. previewNote rides the
        // started reason to the dashboard (free-text field,
        // no new wire field) with the dashboard-thumbnail
        // note: that image is the slice-time thumbnail in
        // the declared colour and does not change at
        // dispatch; only the printer preview is recoloured.
        string previewNote = "";
        if (adapter is BambuAdapter)
        {
            string? skip = null;
            if (string.IsNullOrWhiteSpace(job.Color))
                skip = "job carries no colour";
            else if (AutoRemap.IsAnyColour(job.Color))
                skip = "job colour is Any (the tray decides; preview stays the declared colour)";
            else if (BambuPlatePackager.HexForColourName(job.Color) is not { } jobHex)
                skip = $"job colour '{job.Color}' has no preview hex (exact + shade fallback both missed)";
            else
            {
                var (_, usedPos) = BambuPlatePackager.ReadPlateFilaments(startPath);
                if (usedPos.Length != 1)
                    skip = $"plate uses {usedPos.Length} filament positions [{string.Join(",", usedPos)}], single-colour job recolour needs exactly 1";
                else
                {
                    var (rcOk, rcPath, rcDetail) = BambuPlatePackager.TryRecolorPlateColours(
                        startPath, tempPath + ".recolor-plate", new Dictionary<int,string>{{usedPos[0], jobHex}});
                    if (rcOk && rcPath is not null)
                    {
                        recoloredPath = rcPath;
                        startPath = rcPath;
                        Program.Log($"[farm] Job {job.JobId} {rcDetail} ({job.Color}).");
                        previewNote = $"Printer preview recoloured to job colour {job.Color}: {rcDetail}. " +
                            "Dashboard thumbnail is the slice-time image in the slice's declared colour and does not change at dispatch.";
                    }
                    else if (rcOk)
                    {
                        Program.Log($"[farm] Job {job.JobId} preview recolour no change ({job.Color}): {rcDetail}.");
                        previewNote = $"Printer preview recolour made no change for job colour {job.Color}: {rcDetail}. " +
                            "Dashboard thumbnail is the slice-time image in the slice's declared colour.";
                    }
                    else
                    {
                        Program.Log($"[farm] Job {job.JobId} {rcDetail}; continuing, tray mapping still job colour ({job.Color}).");
                        previewNote = $"{rcDetail}; tray mapping still job colour {job.Color}. " +
                            "Dashboard thumbnail is the slice-time image in the slice's declared colour.";
                    }
                }
            }
            if (skip is not null)
            {
                Program.Log($"[farm] Job {job.JobId} preview recolour skipped: {skip}; printer preview and dashboard thumbnail stay the slice's declared colour, tray mapping still job colour.");
                previewNote = $"Printer preview recolour skipped: {skip}; preview and dashboard thumbnail stay the slice's declared colour, tray mapping still job colour.";
            }
        }
        // BAMBU PLATE TOOL REMAP (2026.1129.1778-remap-before-
        // verify): the 1772 remap excluded Bambu plates
        // ("Bambu plates never remap"), so an aux-sliced plate
        // reached the pre-send verifier unchanged — and the
        // verifier refused it, six times for the Echo Spot job
        // (plate1.gcode-241.3mf, filament position 2 on nozzle
        // 2/aux). The remap runs HERE — AFTER packaging
        // (startPath is the real plate) and BEFORE pre-send
        // verification — so the verifier checks the REMAPPED
        // plate, never the original. Conditions, all required:
        // a Bambu plate on a DUAL-nozzle printer (a P2S has no
        // aux nozzle to remap away from), the `slice` gate ON
        // (OFF sends the file as-is — no remap), a QUEUED or
        // bridge-confirmation-PENDING job
        // (DispatchToolRemapApplies — the remap rewrites a temp
        // plate before the start is sent, so a pending job's
        // start has not been forwarded yet), and the live head
        // for the job's
        // material+color IS the job's own tray (Safety.
        // LiveHeadForJob — table-aware for named colors — must
        // equal trayIdx: a stale slot means the dashboard
        // corrects the slot or re-slices, and this dispatch
        // does not rewrite a plate for the wrong tray). The
        // plate remap itself (BambuPlatePackager.
        // TryRemapPlateToMainNozzleAsync) proves the plate is
        // single-tool, material-matching, and nozzle-matching,
        // rewrites every plate record that names the nozzle
        // (G-code, config filament_map, md5, first_extruder,
        // slice_info, filament_sequence), and verifies the
        // remapped plate before returning it — on a TEMP file
        // only, never the stored slice. A refused remap falls
        // through to the verifier on the ORIGINAL plate (the
        // re-slice path); a missing live head holds the same
        // way — the job NEVER prints from the aux nozzle and
        // never loads an external spool. On success the
        // remapped declaration replaces `decl` for the
        // file_parsed totals report below (the 1772 pattern:
        // the report describes the bytes about to be sent),
        // and the started reason carries the remap note.
        if (isBambuPlate && adapter is BambuAdapter bambuRemap && bambuRemap.IsDualNozzle && gates.Slice && DispatchToolRemapApplies(job))
        {
            double? liveNozzleMm = null;
            if (live.NozzleDiameters.TryGetValue(
                    GcodeToolRemap.BambuMainTool.ToString(System.Globalization.CultureInfo.InvariantCulture), out var mainNozzle))
                liveNozzleMm = mainNozzle;
            var liveHead = Safety.LiveHeadForJob(job.Material, job.Color, live);
            if (liveHead is null)
            {
                Program.Log($"[farm] Job {job.JobId} Bambu plate remap skipped: no live head holds {job.Material} {job.Color}; the plate stays as sliced and the pre-send verifier decides (an aux-sliced plate holds, never prints from the aux nozzle).");
            }
            else if (trayIdx is null || liveHead.Value != trayIdx.Value)
            {
                Program.Log($"[farm] Job {job.JobId} Bambu plate remap skipped: live {job.Material} {job.Color} is on T{liveHead.Value} but the job's slot maps to tray {(trayIdx is null ? "?" : trayIdx.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}; the slot is stale — correct the slot or re-slice, no remap. The pre-send verifier decides from here.");
            }
            else
            {
                var remapResult = await BambuPlatePackager.TryRemapPlateToMainNozzleAsync(
                    startPath, tempPath + ".remap-plate", job.Material, job.Color, liveNozzleMm, ct);
                if (remapResult.AlreadyCorrect)
                {
                    Program.Log($"[farm] Job {job.JobId} Bambu plate already declares the main nozzle; no remap needed.");
                }
                else if (remapResult.Ok && remapResult.RemappedPath is not null)
                {
                    plateRemappedPath = remapResult.RemappedPath;
                    startPath = remapResult.RemappedPath;
                    if (remapResult.RemappedDecl is not null)
                    {
                        decl = remapResult.RemappedDecl;
                        _lastParse[adapter.Name] = decl;
                    }
                    remapSatisfiedGate = true;
                    remapNote = remapResult.Detail;
                    Program.Log($"[farm] Job {job.JobId} Bambu plate remapped to the main nozzle: {remapResult.Detail}");
                }
                else
                {
                    Program.Log($"[farm] Job {job.JobId} Bambu plate remap refused ({remapResult.Error}); falling through to pre-send verification on the original plate (re-slice path).");
                }
            }
        }
        // FILE TOTALS (2026.1119.0710-resume-filament,
        // CONTRACT.md §C.1): a Bambu plate is a ZIP, so there
        // is no G-code declaration to parse from it — but its
        // slice_info.config carries the slicer's own weight
        // (grams) and prediction (seconds). Read them from
        // the packaged plate (freshly packaged or already-
        // packaged) and report them on the same file_parsed
        // report the plain-G-code path uses. A missing /
        // unreadable total is simply not reported (nulls);
        // the report is informational only and never holds
        // the job. AUX-REACH (2026.1204.1798-aux-reach):
        // the same report carries the plate geometry the
        // dashboard's aux-reach gate reads (union extrusion
        // extents, nozzle per project filament position,
        // used filament positions — PreSendVerifier.
        // ReadPlateGeometry, from the exact bytes about to
        // be sent). The report goes out when totals OR
        // geometry exist; a plate with neither reports
        // nothing, exactly as before.
        double? plateGrams = null;
        if (adapter is BambuAdapter)
        {
            var (pg, plateMinutes) = BambuPlatePackager.TryReadPlateTotals(startPath);
            plateGrams = pg;
            var geo = PreSendVerifier.ReadPlateGeometry(startPath, 1);
            var hasGeo = geo.MinX.HasValue || geo.NozzleMapCsv is not null || geo.UsedIdsCsv is not null;
            if (plateGrams is not null || plateMinutes is not null || hasGeo)
            {
                await _dashboard.ReportFileParseAsync(job.JobId, decl, ct,
                    plateGrams, plateGrams is not null ? "header" : null,
                    plateMinutes, plateMinutes is not null ? "header" : null,
                    geo.MinX, geo.MaxX, geo.MinY, geo.MaxY, geo.MaxZ, geo.NozzleMapCsv, geo.UsedIdsCsv);
            }
        }
        // PRE-SEND VERIFICATION (2026.1117.2136-farm-rewrite,
        // B2): an artifact-integrity gate on the exact bytes
        // about to be sent — the packaged plate, the job's
        // tray, and the printer's live status. It does NOT
        // override dashboard assignment or confirmations (the
        // dashboard remains the authority for those); it
        // refuses only when the artifact itself is wrong (not
        // a real plate, nozzle unfed, mapping length wrong,
        // tray unverified). Any failure HOLDS the job with the
        // specific reason code and files an error report — the
        // job stays queued, nothing is uploaded, nothing
        // starts. Bambu plates only: a plain-G-code adapter
        // has no plate to verify.
        if (adapter is BambuAdapter bambuVerify)
        {
            // GATE TOGGLES (2026.1126.1770-gate-toggles):
            // `slice` OFF skips the whole pre-send plate
            // verification (bypass logged) — the plate is sent
            // as-is. `ams` OFF keeps the verification but with
            // its AMS/tray checks skipped (enforceAms: false —
            // see PreSendVerifier): the plate-integrity checks
            // still run. The bypass line for `ams` here is the
            // same once-per-job line the earlier AMS sites
            // already logged, so this site does not log again.
            if (!gates.Slice)
            {
                LogGateBypass(job.JobId, "slice");
            }
            else
            {
                // AUX-REACH (2026.1204.1798-aux-reach): the
                // routing check reads the job's own map when
                // the dashboard served one (the freshest map —
                // a plumbing change needs no bridge restart),
                // else the adapter's map (machine-config, or
                // the X2D default).
                var jobMap = AuxReach.ParseServedMap(job.AmsNozzleMap);
                var verifyMap = jobMap.Count > 0
                    ? (IReadOnlyDictionary<int, int>)jobMap
                    : bambuVerify.AmsNozzleMap;
                var verdict = PreSendVerifier.Verify(startPath, bambuVerify.IsDualNozzle, trayIdx, job.Material, job.Color, live, enforceAms: gates.Ams, trayMap: trayMap, amsNozzleMap: verifyMap);
                if (!verdict.Ok)
                {
                    CleanupStartFiles();
                    Program.Log($"[farm] Job {job.JobId} pre-send verification refused the send ({verdict.ReasonCode}): {verdict.Reason}");
                    await ReportHoldAsync(job.JobId, verdict.ReasonCode,
                        $"[farm] Job {job.JobId} ('{job.Title}') pre-send verification refused the send: {verdict.Reason} Job left queued; nothing was uploaded.", ct);
                    await _errors.ReportAsync("pre_send_verification_failed", "error", "farm",
                        $"Pre-send verification refused farm job {job.JobId}.", verdict.Reason, job.JobId, "", ct);
                    return;
                }
                Program.Log($"[farm] Job {job.JobId} pre-send verification passed ({verdict.Detail}).");
            }
        }
        // BUILD-PLATE GATE: sliced plate must match
        // detected (live MQTT, if reported) else configured
        // else safe default. Mismatch/unreadable holds for
        // re-slice; warning never ignored, metadata alone
        // never rewritten to bypass a wrong-plate slice.
        var buildPlateType = "";
        if (adapter is BambuAdapter)
        {
            var configuredPlate = BuildPlate.Normalize(job.ConfiguredBuildPlateType);
            if (configuredPlate.Length == 0) configuredPlate = BuildPlate.DefaultBambu;
            var detectedPlate = BuildPlate.Normalize(live.DetectedBuildPlateType);
            if (detectedPlate.Length == 0) detectedPlate = BuildPlate.Normalize(job.DetectedBuildPlateType);
            if (detectedPlate.Length > 0 && detectedPlate != configuredPlate)
            {
                CleanupStartFiles();
                var reason = $"build-plate mismatch: printer detected {BuildPlate.Label(detectedPlate)} ({detectedPlate}) but dashboard configured {BuildPlate.Label(configuredPlate)} ({configuredPlate}); job held, nothing uploaded. Update the printer build-plate setting or swap the plate; software will re-slice for the actual plate.";
                Program.Log($"[farm] Job {job.JobId} {reason}");
                await ReportHoldAsync(job.JobId, "build-plate-mismatch", $"[farm] Job {job.JobId} ('{job.Title}') {reason}", ct);
                await _errors.ReportAsync("build_plate_mismatch", "error", "farm", $"Build-plate mismatch on farm job {job.JobId}.", reason, job.JobId, "", ct);
                return;
            }
            buildPlateType = detectedPlate.Length > 0 ? detectedPlate : configuredPlate;
            if (isBambuPlate)
            {
                var slicedPlate = BuildPlate.ReadFromPlate(startPath);
                if (slicedPlate != buildPlateType)
                {
                    CleanupStartFiles();
                    var reason = $"build-plate mismatch: sliced for {(slicedPlate.Length>0?BuildPlate.Label(slicedPlate)+" ("+slicedPlate+")":"unknown curr_bed_type")}, printer configured/detected {BuildPlate.Label(buildPlateType)} ({buildPlateType}); re-slice required, job held, nothing uploaded, warning not ignored.";
                    Program.Log($"[farm] Job {job.JobId} {reason}");
                    await ReportHoldAsync(job.JobId, "build-plate-mismatch", $"[farm] Job {job.JobId} ('{job.Title}') {reason}", ct);
                    await _errors.ReportAsync("build_plate_mismatch", "error", "farm", $"Build-plate mismatch on farm job {job.JobId}.", reason, job.JobId, "", ct);
                    return;
                }
                ClearHold(job.JobId, "build-plate-mismatch");
                Program.Log($"[farm] Job {job.JobId} build-plate verified {buildPlateType}; start bed_type={buildPlateType} (never auto).");
            }
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking):
        // the cache-check -> upload -> start region runs on
        // a BACKGROUND task, not the poll loop. A wedged
        // FTPS upload (Dec 7: the christmas-bell upload
        // logged its args and then nothing for 10-12 min —
        // no upload result, no health tick) burned the
        // watchdog's whole 3-restart/hour budget and left
        // the farm down with no automatic recovery
        // (NEEDS-HUMAN). The poll loop must keep polling
        // and the health tick must keep stamping while a
        // send is in flight — so the send is launched here
        // and this method returns at once. The background
        // task owns the cache check, the upload, the start,
        // the cleanup and the started bookkeeping, and it
        // re-validates the job against the dashboard just
        // before StartPrint, so a pause/cancel that lands
        // mid-send is honoured. _sendingFarm (checked at
        // the top of this method) stops a second send for
        // the same job.
        // SPOOL TRACKING (Bridge V2a, §F.28): the
        // pre-start check — the job's file total (the
        // slicer's grams for a plain G-code file, the
        // plate totals for a Bambu plate) against the
        // feeding spools' recorded remaining grams. The
        // feeding trays are the final tool indexes + 1
        // (global tray numbers, after any remap). A known
        // shortfall holds the job with the spool and the
        // shortfall named; an unknown spool never blocks
        // the start.
        var feedingSlots = new List<string>();
        if (trayMap is not null)
            feedingSlots.AddRange(trayMap.Where(t => t is not null)
                .Select(t => (t!.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        else if (trayIdx is not null)
            feedingSlots.Add((trayIdx.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        double? needGrams = isBambuPlate ? plateGrams : (decl.ParseOk ? decl.TotalGrams : null);
        if (!await CheckSpoolBeforeStartAsync(job, needGrams, feedingSlots, live, ct))
            return;
        // CHAMBER CHECK (Bridge V2b, §F.46): ABS/ASA with a
        // cold chamber warns only — never blocks. The file's
        // M141 chamber target is the threshold; no M141 or no
        // live chamber temperature means no warning (never a
        // guessed number). The warning is reported once per
        // start attempt, then the print proceeds.
        var (chamberWarn, chamberReason) = ChamberCheck.Evaluate(decl.FilamentTypes, decl.ChamberTemp, live.ChamberTemp);
        if (chamberWarn)
        {
            var trickyMaterial = decl.FilamentTypes.FirstOrDefault(m => ChamberCheck.IsTrickyMaterial(m)) ?? "";
            Program.Log($"[farm] Job {job.JobId} chamber check: {chamberReason} Print proceeds (warn only).");
            await _dashboard.ReportChamberWarningAsync(job.JobId, adapter.Name, trickyMaterial,
                live.ChamberTemp!.Value, decl.ChamberTemp!.Value, chamberReason, ct);
        }
        // (B) recheck preempt at launch: prep above can
        // take minutes and a verified update may have
        // started preempting during it.
        if (Worker.UpdatePreempting)
        {
            CleanupStartFiles();
            await ReportHoldAsync(job.JobId, "update-preempting",
                $"[farm] Job {job.JobId}: held at launch — verified bridge update {BridgeUpdateNotifier.PendingVersion} is preempting; dispatch resumes after install.", ct);
            return;
        }
        // SEND SERIALIZE: atomic per-printer claim at launch.
        // Losing the race here (another job claimed during
        // prep) leaves this job queued with the exact hold —
        // never a second concurrent send to one printer.
        if (!C3DBridge.Printers.PrinterSendGate.TryClaimNew(adapter.Name, job.JobId, out var claimHolder))
        {
            CleanupStartFiles();
            await ReportHoldAsync(job.JobId, "printer-send-busy",
                $"[farm] Job {job.JobId}: printer '{adapter.Name}' already has a send in flight (job {claimHolder}); this job waits queued — one send per printer, dispatch resumes automatically when it finishes.", ct);
            return;
        }
        ClearHold(job.JobId, "printer-send-busy");
        // (F) TryAdd honored: the send gate returns true
        // for the SAME job, so a duplicate launch could
        // pass the gate; if this job already has a send
        // registered, release the gate and do not launch
        // a second background send.
        if (!_sendingFarm.TryAdd(job.JobId, DateTime.UtcNow))
        {
            // TryClaimNew already refused a same-job duplicate
            // claim; reaching here means the marker exists
            // without our claim — releasing would free the
            // in-flight send's gate. Release only if we are
            // provably the holder AND no send is registered.
            if (SendRegistry.InFlight(adapter.Name) == 0
                && string.Equals(C3DBridge.Printers.PrinterSendGate.Holder(adapter.Name), job.JobId, StringComparison.OrdinalIgnoreCase))
                C3DBridge.Printers.PrinterSendGate.Release(adapter.Name, job.JobId);
            CleanupStartFiles();
            await ReportHoldAsync(job.JobId, "send-in-flight",
                $"[farm] Job {job.JobId}: send already in flight; duplicate launch refused.", ct);
            return;
        }
        Program.Log($"[farm] Job {job.JobId} ('{job.Title}') send launched in the background to '{adapter.Name}' (poll loop continues).");
        try
        {
        // SEND-TOKEN FIX (2026.1212): the background send must NOT
        // inherit the dispatch section's 120s cancellation token.
        // A slow/congested FTPS upload (bounded at ~10 min inside
        // the adapter) was cancelled at 120s, caught as
        // "shutdown", no retry scheduled, and re-launched from
        // zero every poll — the Revolution ornament shape: start
        // sent, waiting bridge pickup, never printing. The send
        // gets its own file-sized token (upload budget +
        // 4 min, never a flat 15); every step inside stays
        // individually bounded, and _sendingFarm still prevents
        // a duplicate send for the same job.
        long sendBytes = 0;
        try { sendBytes = new FileInfo(startPath).Length; } catch { /* budget floor applies */ }
        var sendCts = new CancellationTokenSource(
            C3DBridge.Printers.UploadBudget.SendTokenForBytes(sendBytes));
        // Drop-all & reset: register so dashboard command can
        // cancel this send (and its FTPS sockets) at once.
        SendRegistry.Register(adapter.Name, job.JobId, sendCts);
        _ = Task.Run(async () =>
        {
            try
            {
                await SendFarmJobInBackgroundAsync(job, adapter, startPath, fileName,
                    trayIdx, trayMap, bedDelegated, remapSatisfiedGate, remapNote,
                    autoRemapNote, previewNote, CleanupStartFiles, sendCts.Token, fileTotalGrams: needGrams, feedingSlots: feedingSlots, buildPlateType: buildPlateType);
            }
            finally { SendRegistry.Unregister(job.JobId); sendCts.Dispose(); }
        });
        }
        catch (Exception ex)
        {
            // Launch itself failed after the claim: never leak
            // the gate/marker (printer wedged until stale-steal).
            _sendingFarm.TryRemove(job.JobId, out _);
            SendRegistry.Unregister(job.JobId);
            C3DBridge.Printers.PrinterSendGate.Release(adapter.Name, job.JobId);
            CleanupStartFiles();
            Program.Log($"[farm] Job {job.JobId} send launch failed after claim ({ex.Message}) — gate released, job stays queued.");
            await ReportHoldAsync(job.JobId, "send-launch-failed",
                $"[farm] Job {job.JobId}: send launch failed ({ex.Message}); gate released, dispatch retries automatically.", ct);
        }
    }

    // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the
    // send, off the poll loop. Owns the cache check, the
    // upload, the start, the cleanup and the started
    // bookkeeping. Never throws: every failure is logged
    // and reported, and the in-flight marker is always
    // cleared in the finally so a failed send can be
    // re-dispatched on a later poll. The upload itself is
    // also bounded (CurlFtps 240 s + built-in 240 s per
    // host, 10 min overall), so even a wedged upload
    // fails instead of hanging this task forever.
    private async Task SendFarmJobInBackgroundAsync(
        FarmJob job, IPrinterAdapter adapter, string startPath, string fileName,
        int? trayIdx, int?[]? trayMap, bool bedDelegated,
        bool remapSatisfiedGate, string remapNote, string autoRemapNote, string previewNote,
        Action cleanupStartFiles, CancellationToken ct,
        double? fileTotalGrams = null, IReadOnlyList<string>? feedingSlots = null, string? buildPlateType = null)
    {
        // UPDATE-WHILE-PRINTING (2026.1206.1806): this
        // cache-check -> upload -> start region IS the send
        // — mark it (same gate as Worker.ExecuteReadyJobsAsync)
        // so an update install waits it out instead of
        // restarting mid-transfer. printedFromCache is
        // declared outside the try: it is read after the
        // send region ends (FarmActive + bed watch).
        var printedFromCache = false;
        var sendSucceeded = false;
        Worker.BeginSend($"upload of farm job {job.JobId} to '{adapter.Name}'");
        try
        {
            try
            {
                // 2026.1202.1785-fleet-hub-parity (G1):
                // cached-file reprint — the printer may
                // already hold this exact file, so skip the
                // upload. The check is EXACT, not name+size:
                // a fresh live listing must still show the
                // repaired name at the exact byte size AND
                // the upload journal must hold this bridge's
                // own upload of the same bytes (full-file
                // MD5 match — see CachedFileReprint). It runs
                // AFTER the pre-send verification (done on the
                // poll loop before launch), so a skipped
                // upload is still a verified plate. Any doubt
                // uploads exactly as today. The skip is
                // logged and reported with the started report
                // (printed_from_cache).
                var (cacheHit, cacheDetail) = await C3DBridge.Printers.CachedFileReprint.TrySkipUploadAsync(adapter, startPath, fileName, ct);
                Program.Log($"[farm] Job {job.JobId} {cacheDetail}");
                printedFromCache = cacheHit;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // (C) cancelled send must not proceed to upload
            }
            catch (Exception ex)
            {
                Program.Log($"[farm] Job {job.JobId} cache check failed ({ex.Message}) — upload proceeds.");
                printedFromCache = false;
            }
            ct.ThrowIfCancellationRequested();
            var upOk = printedFromCache;
            var upReason = "";
            if (!printedFromCache)
            {
                (upOk, upReason) = await adapter.UploadFileAsync(startPath, fileName, ct);
            }
            if (!upOk && C3DBridge.Printers.CachedFileReprint.JournalExactMatch(adapter, startPath, fileName))
            {
                // 2026.1213.2004: upload congestion-blocked but exact
                // bytes already on this printer (journal MD5) — start
                // via MQTT, FTPS slot irrelevant.
                Program.Log($"[farm] Job {job.JobId}: FTPS upload blocked ({upReason}) but exact file already cached on '{adapter.Name}' — starting cached file via MQTT.");
                printedFromCache = true; upOk = true;
            }
            if (!upOk)
            {
                cleanupStartFiles();
                await ScheduleSendRetryAsync(job, adapter, "FTPS upload", upReason, ct);
                // BRIDGE-CONFIG HEALTH (2026.1109.2139): an
                // FTPS upload failure is an error report too
                // (upload_failed, source upload, with job_id) —
                // alongside the farm job report, not instead.
                await _errors.ReportAsync("upload_failed", "error", "upload",
                    $"Upload of farm job {job.JobId} to '{adapter.Name}' failed.", upReason, job.JobId, "", ct);
                return;
            }
            // WEDGE (2026.1207.0137-ftps-upload-nonblocking): re-validate against
            // the dashboard JUST before StartPrint — the
            // job may have been paused, cancelled or moved
            // on while the upload was in flight, and a
            // start must never outrun the dashboard's
            // current dispatch. A re-validation that cannot
            // confirm (dashboard unreachable, job gone)
            // aborts the start without a failure report —
            // the job stays queued and the next poll retries.
            if (!await RevalidateJobForStartAsync(job, ct))
            {
                cleanupStartFiles();
                Program.Log($"[farm] Job {job.JobId} start aborted after upload: the dashboard no longer shows it queued with dispatch=start (paused, cancelled or moved on). Upload already on the printer; job left queued.");
                await ScheduleSendRetryAsync(job, adapter, "revalidate after upload", "dashboard dispatch changed/cleared during upload; upload on printer, start not sent", ct);
                return;
            }
            // 1940: dismiss warning-HMS latch before project_file;
            // printer silently ignores start while warning stands.
            if (adapter is BambuAdapter bambuWarn)
            {
                var preStart = await bambuWarn.GetStatusAsync(ct);
                if (PrinterWake.HasWarningHms(preStart) && string.Equals(preStart.State, "idle", StringComparison.OrdinalIgnoreCase))
                {
                    var (clrOk, clrReason) = await bambuWarn.ClearLatchedErrorAsync(ct);
                    Program.Log($"[farm] Job {job.JobId}: pre-start warning-HMS clear on '{adapter.Name}' ok={clrOk} {clrReason}");
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            var (startOk, startReason) = await adapter.StartPrintAsync(fileName, job.JobId, ct, startPath, trayIdx, trayMap, buildPlateType);
            // 2026.1213.2004-send-probe-start-verify: MQTT publish ok
            // != printer started (warning HMS silently ignores start).
            // Verify within 25s; still idle = clear latch + republish
            // once, instead of monitor failing it 2 min later into
            // another shift/retry cycle.
            if (startOk && adapter is BambuAdapter bambuVerify)
            {
                for (int i = 0; i < 5; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    var vs = await bambuVerify.GetStatusAsync(ct);
                    if (!string.Equals(vs.State, "idle", StringComparison.OrdinalIgnoreCase)) break;
                    if (i == 4)
                    {
                        Program.Log($"[farm] Job {job.JobId}: printer '{adapter.Name}' still idle 25s after start — clearing latch and re-sending start once.");
                        await bambuVerify.ClearLatchedErrorAsync(ct);
                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                        (startOk, startReason) = await adapter.StartPrintAsync(fileName, job.JobId, ct, startPath, trayIdx, trayMap, buildPlateType);
                    }
                }
            }
            if (startOk) { _sendRetry.TryRemove(job.JobId, out _); sendSucceeded = true; }
            if (!startOk)
            {
                cleanupStartFiles();
                await ScheduleSendRetryAsync(job, adapter, "start command", startReason, ct);
                await _errors.ReportAsync("start_failed", "error", "farm",
                    $"Start of farm job {job.JobId} on '{adapter.Name}' failed; recovery cycle scheduled.", startReason, job.JobId, "", ct);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Drop-all & reset cancel (or shutdown): job stays
            // queued, never failed; dashboard already reverted
            // it with 'dropped by dashboard reset — will retry
            // automatically'. Clear retry backoff so software
            // redispatches after the reset drain.
            _sendRetry.TryRemove(job.JobId, out _);
            Program.Log($"[farm] Job {job.JobId} background send dropped (dashboard reset or shutdown) — job stays queued, will retry automatically.");
            return;
        }
        catch (Exception ex)
        {
            // A send must never die silently: log it, report
            // the job failed, and let the finally clear the
            // in-flight marker so the next poll can retry.
            cleanupStartFiles();
            Program.Log($"[farm] Job {job.JobId} background send failed unexpectedly: {ex.Message}");
            try { await ScheduleSendRetryAsync(job, adapter, "background send", ex.Message, ct); } catch { /* best effort */ }
            try { await _errors.ReportAsync("background_send_failed", "error", "farm", $"Background send of farm job {job.JobId} failed.", ex.Message, job.JobId, "", ct); } catch { /* best effort */ }
            return;
        }
        finally
        {
            Worker.EndSend();
            // (F) on success the gate + sending marker are
            // released only AFTER _activeFarm is set below;
            // releasing here opened a window where another
            // job claimed the printer before this job was
            // tracked active. Failure paths release now.
            if (!sendSucceeded)
            {
                _sendingFarm.TryRemove(job.JobId, out _);
                C3DBridge.Printers.PrinterSendGate.Release(adapter.Name, job.JobId);
            }
        }
        try
        {
        cleanupStartFiles();
        _startedFarm.TryAdd(job.JobId, 0);
        // QUEUE-CLEARING (2026.1206.1803, item 8): the
        // dispatch's remap note rides FarmActive.StartedNote
        // so the bed-watch monitor's "started" report can
        // carry it too (a bed-delegated Bambu job's resolution
        // never reached the dashboard before — the monitor's
        // report used a fixed reason with no remap note).
        var startedNote = (remapSatisfiedGate ? remapNote + " " : "")
            + (autoRemapNote.Length > 0 ? autoRemapNote + " " : "")
            + previewNote;
        // BRIDGE V2b (§F.37/§F.45): record the flags the send
        // used (timelapse on, first-layer inspection on) and
        // the filename as sent, so the terminal reports say
        // what was enabled and the storage prune never deletes
        // the currently printing file.
        var bambuSend = adapter as BambuAdapter;
        _activeFarm[adapter.Name] = new FarmActive(job, adapter, DateTime.UtcNow, false, DateTime.UtcNow, bedDelegated, printedFromCache, startedNote,
            FeedingSlots: feedingSlots, FileTotalGrams: fileTotalGrams,
            TimelapseEnabled: bambuSend?.LastSendTimelapseEnabled ?? false,
            LayerInspectEnabled: bambuSend?.LastSendLayerInspectEnabled ?? false,
            SentFileName: fileName);
        }
        finally
        {
            // (F) _activeFarm now tracks this job (or the tail
            // threw): either way the gate + marker release —
            // never leaked by a success-tail exception.
            _sendingFarm.TryRemove(job.JobId, out _);
            C3DBridge.Printers.PrinterSendGate.Release(adapter.Name, job.JobId);
        }
        if (bedDelegated)
        {
            // BED WATCH: the "started" report waits until the
            // print is confirmed started. If the printer's
            // start-time bed check fires first (HMS 0300-8017),
            // the monitor fails the job with the bed reason
            // and it is NEVER reported started. The monitor
            // owns the outcome from here; fast polling stays
            // on while the start is unconfirmed
            // (HasUnconfirmedStart), so the verdict lands
            // within ~one tick.
            Program.Log($"[farm] Job {job.JobId} ('{job.Title}') start command sent to '{adapter.Name}' (bed check delegated to printer); 'started' waits for print confirmation.");
        }
        else
        {
            // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
            // remap): when the dispatch remapped the file, the
            // started reason records the actual remap in job
            // history ("Remapped T<from>->T<to> at dispatch
            // (live <material> <color> on T<to>); no new slice
            // stored."), riding the existing free-text `reason`
            // field — no new wire field. A bed-delegated
            // (Bambu) start reports "started" later from the
            // monitor, so it carries no remap note here; the
            // remap itself is already in the bridge log.
            // AUTO-REMAP (2026.1203.1792-auto-remap): the same
            // pattern — when the dispatch remapped the trays,
            // the started reason records the actual remap
            // ("auto-remap: position 0 (PETG White) tray 0 ->
            // tray 2 ...; file still declares its original
            // trays"), riding the existing free-text `reason`
            // field — no new wire field. A bed-delegated
            // (Bambu) start reports "started" later from the
            // monitor, so it carries no remap note here either.
            var startedReason = (remapSatisfiedGate ? remapNote + " " : "")
                + (autoRemapNote.Length > 0 ? autoRemapNote + " " : "")
                + (previewNote.Length > 0 ? previewNote + " " : "")
                + $"Start command forwarded to '{adapter.Name}'. Printing is confirmed by later status polls.";
            // 2026.1202.1785-fleet-hub-parity (G1): say when
            // the start skipped the upload (printed_from_cache).
            ClearPauseEpisode(job.JobId); // a fresh start is a new attempt — no stale pause claim
            var reported = await _dashboard.ReportFarmJobAsync(job.JobId, "started",
                startedReason, null, ct, printedFromCache: printedFromCache ? true : null);
            Program.Log(reported
                ? $"[farm] Job {job.JobId} ('{job.Title}') started on '{adapter.Name}'."
                : $"[farm] Job {job.JobId} ('{job.Title}') start command sent to '{adapter.Name}', but the 'started' report did not reach the dashboard — the job is monitored here and its finish will still be reported.");
        }
    }

    // WEDGE (2026.1207.0137-ftps-upload-nonblocking): re-read the job from the
    // dashboard just before StartPrint. True only when
    // the job is still queued / pending_bridge_confirmation
    // with dispatch=start. False when the dashboard moved
    // on (paused, cancelled, re-queued to another printer)
    // or when the re-read itself fails (dashboard
    // unreachable) — both abort the start without a
    // failure report, so the next poll retries cleanly.
    private async Task<bool> RevalidateJobForStartAsync(FarmJob job, CancellationToken ct)
    {
        try
        {
            var (jobs, _) = await _dashboard.PollFarmJobsAsync(ct);
            if (jobs is null) return false;
            foreach (var fresh in jobs)
            {
                if (!string.Equals(fresh.JobId, job.JobId, StringComparison.Ordinal)) continue;
                var status = (fresh.Status ?? "").Trim().ToLowerInvariant();
                if (status != "queued" && status != "pending_bridge_confirmation") return false;
                // 2026.1213.2004: shifted to another printer = abort;
                // same printer with dispatch cleared (dashboard pending
                // timeout mid-upload) = start anyway, file is uploaded.
                if (!string.IsNullOrWhiteSpace(fresh.Printer) && !string.IsNullOrWhiteSpace(job.Printer)
                    && !string.Equals(fresh.Printer.Trim(), job.Printer.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
                var dispatch = (fresh.Dispatch ?? "").Trim().ToLowerInvariant();
                if (dispatch == "start") return true;
                Program.Log($"[farm] Job {job.JobId}: dispatch record cleared during upload but job still {status} on '{job.Printer}' — starting uploaded file (timeout artifact, not a cancel/shift).");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[farm] Job {job.JobId} re-validation before start failed ({ex.Message}) — start aborted.");
            return false;
        }
    }

    private async Task TryPauseFarmJobAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        // The dashboard dispatches pause only for printing
        // jobs; anything else means the state already moved
        // on, so there is nothing to pause.
        if (!string.Equals((job.Status ?? "").Trim(), "printing", StringComparison.OrdinalIgnoreCase))
            return;
        var adapter = ResolveAdapter(job);
        if (adapter is null)
        {
            Program.Log($"[farm] Pause for job {job.JobId}: no printer '{job.Printer}' / {job.PrinterIp} on this bridge. No substitution.");
            return;
        }
        if (!statuses.TryGetValue(adapter.Name, out var live) ||
            !string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase))
        {
            // Not printing right now: leave the dispatch for
            // a later poll (or for the monitor to resolve).
            return;
        }
        var (ok, reason) = adapter switch
        {
            SnapmakerAdapter snap => await snap.PausePrintAsync(ct),
            BambuAdapter bambu => await bambu.PausePrintAsync(ct),
            _ => (false, $"Pause is not supported for printer type '{adapter.Type}'."),
        };
        if (ok)
        {
            Program.Log($"[farm] Job {job.JobId} paused on '{adapter.Name}'.");
            await ReportPausedOnceAsync(job.JobId, PauseSource.DashboardControl,
                "Paused from the dashboard by the operator. Bridge confirmed the printer paused.", live, ct);
        }
        else
        {
            Program.Log($"[farm] Job {job.JobId} pause on '{adapter.Name}' failed: {reason}");
            await _dashboard.ReportFarmControlAsync(job.JobId, "control_failed", reason, "pause", ct);
        }
    }

    private async Task TryResumeFarmJobAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        // RESUME (2026.1119.0710-resume-filament, CONTRACT.md
        // §D.1): the mirror of TryPauseFarmJobAsync. The
        // dashboard dispatches resume only for paused jobs;
        // anything else means the state already moved on, so
        // there is nothing to resume. The live state must be
        // paused too — a job the dashboard thinks is paused
        // while the printer already finished or cancelled is
        // left alone (the monitor resolves it).
        if (!string.Equals((job.Status ?? "").Trim(), "paused", StringComparison.OrdinalIgnoreCase))
            return;
        var adapter = ResolveAdapter(job);
        if (adapter is null)
        {
            Program.Log($"[farm] Resume for job {job.JobId}: no printer '{job.Printer}' / {job.PrinterIp} on this bridge. No substitution.");
            return;
        }
        if (!statuses.TryGetValue(adapter.Name, out var live) ||
            !string.Equals(live.State, "paused", StringComparison.OrdinalIgnoreCase))
        {
            // Not paused right now: leave the dispatch for
            // a later poll (or for the monitor to resolve).
            return;
        }
        var (ok, reason) = adapter switch
        {
            SnapmakerAdapter snap => await snap.ResumePrintAsync(ct),
            BambuAdapter bambu => await bambu.ResumePrintAsync(ct),
            _ => (false, $"Resume is not supported for printer type '{adapter.Type}'."),
        };
        if (ok)
        {
            Program.Log($"[farm] Job {job.JobId} resumed on '{adapter.Name}'.");
            ClearPauseEpisode(job.JobId);
            await _dashboard.ReportFarmJobAsync(job.JobId, "started", "Bridge confirmed the printer resumed.", null, ct);
        }
        else
        {
            Program.Log($"[farm] Job {job.JobId} resume on '{adapter.Name}' failed: {reason}");
            await _dashboard.ReportFarmControlAsync(job.JobId, "control_failed", reason, "resume", ct);
        }
    }

    private async Task TryStopFarmJobAsync(FarmJob job, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        // The dashboard dispatches stop only for printing or
        // paused jobs; anything else means the state already
        // moved on.
        var st = (job.Status ?? "").Trim().ToLowerInvariant();
        if (st != "printing" && st != "paused")
            return;
        var adapter = ResolveAdapter(job);
        if (adapter is null)
        {
            Program.Log($"[farm] Stop for job {job.JobId}: no printer '{job.Printer}' / {job.PrinterIp} on this bridge. No substitution.");
            return;
        }
        if (!statuses.TryGetValue(adapter.Name, out var live) ||
            (!string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(live.State, "paused", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        var (ok, reason) = adapter switch
        {
            SnapmakerAdapter snap => await snap.CancelPrintAsync(ct),
            BambuAdapter bambu => await bambu.CancelPrintAsync(ct),
            _ => (false, $"Stop is not supported for printer type '{adapter.Type}'."),
        };
        if (ok)
        {
            // The print is stopped by bridge command: drop
            // the monitor entry now, so the monitor does not
            // report a second 'finished' when the printer
            // goes idle. A re-dispatched start for this job
            // id is also unblocked (the status guard still
            // blocks any start while the job reads printing).
            _activeFarm.TryRemove(adapter.Name, out _);
            _startedFarm.TryRemove(job.JobId, out _);
            ClearPauseEpisode(job.JobId);
            Program.Log($"[farm] Job {job.JobId} stopped on '{adapter.Name}'.");
            // 2026.1202.1785-fleet-hub-parity (G11): the print
            // was stopped by bridge command — the bed may hold
            // its remains, so it awaits confirmation before
            // the next Bambu job.
            if (adapter is BambuAdapter bambuStop)
                NoteBedFinished(bambuStop);
            else if (adapter is SnapmakerAdapter snapStop)
                NoteU1BedFinished(snapStop);
            // 2026.1202.0319-watchtower-phase2: the stop
            // landed on a printing/paused job, so the live
            // extruded figure is this job's — attach it.
            var (stopGrams, stopBasis) = MeasuredGrams(live, job, true);
            await _dashboard.ReportFarmJobAsync(job.JobId, "finished", "Bridge confirmed the print stopped.", stopGrams, ct, filamentUsedGBasis: stopBasis);
        }
        else
        {
            Program.Log($"[farm] Job {job.JobId} stop on '{adapter.Name}' failed: {reason}");
            await _dashboard.ReportFarmControlAsync(job.JobId, "control_failed", reason, "stop", ct);
        }
    }

    /// <summary>TEMPERATURE WATCH (Bridge V2b, §F.41): one
    /// monitor tick's evaluation for a printing job. A channel
    /// outside its band (target ±15%, ±10 °C floor) for 2
    /// minutes pauses the print and alerts, once per breach
    /// episode. The episode gate clears when every channel
    /// reads back in band, so a second genuine breach later in
    /// the same print fires again. A failed pause still alerts
    /// (action "pause_failed") — the dashboard must know the
    /// print is running hot even when the pause did not land.
    /// Never throws: a failure here never faults the monitor.</summary>
    private async Task CheckTemperatureWatchAsync(FarmActive active, PrinterStatus live, CancellationToken ct)
    {
        if (TempWatch is null) return;
        try
        {
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var channels = new[]
            {
                new TempChannel("nozzle", live.NozzleTemp, live.NozzleTargetTemp),
                new TempChannel("bed", live.BedTemp, live.BedTargetTemp),
                new TempChannel("chamber", live.ChamberTemp, live.ChamberTargetTemp),
            };
            var (verdict, breached, _) = TempWatch.Evaluate(active.Job.JobId, channels, nowUnix);
            if (verdict == "ok")
            {
                _tempAlerted.Remove(active.Job.JobId);
                return;
            }
            if (verdict != "breach") return;
            if (!_tempAlerted.Add(active.Job.JobId)) return;
            var liveTemps = breached.Select(c => c == "nozzle" ? live.NozzleTemp : c == "bed" ? live.BedTemp : live.ChamberTemp).ToList();
            var targetTemps = breached.Select(c => c == "nozzle" ? live.NozzleTargetTemp : c == "bed" ? live.BedTargetTemp : live.ChamberTargetTemp).ToList();
            var bands = breached.Select(c =>
            {
                var t = c == "nozzle" ? live.NozzleTargetTemp : c == "bed" ? live.BedTargetTemp : live.ChamberTargetTemp;
                return t is double tv ? TemperatureWatch.BandFor(tv) : 0;
            }).ToList();
            var detail = string.Join("; ", breached.Select((c, i) =>
                $"{c} {(liveTemps[i] is double lv ? $"{lv} °C" : "unknown")} vs target {(targetTemps[i] is double tv ? $"{tv} °C" : "unknown")} (band ±{bands[i]:0} °C)"));
            var (ok, pauseReason) = active.Adapter switch
            {
                SnapmakerAdapter snap => await snap.PausePrintAsync(ct),
                BambuAdapter bambu => await bambu.PausePrintAsync(ct),
                _ => (false, $"Pause is not supported for printer type '{active.Adapter.Type}'."),
            };
            var action = ok ? "paused" : "pause_failed";
            Program.Log(ok
                ? $"[farm] Job {active.Job.JobId} on '{active.Adapter.Name}': temperature watch paused the print — {detail} (held 2 min)."
                : $"[farm] Job {active.Job.JobId} on '{active.Adapter.Name}': temperature watch breach — {detail} (held 2 min) — pause FAILED ({pauseReason}); print still running.");
            await _dashboard.ReportTemperatureAlertAsync(active.Job.JobId, active.Adapter.Name, breached,
                liveTemps, targetTemps, bands, TemperatureWatch.SustainSeconds, action, ct);
            if (ok)
                await ReportPausedOnceAsync(active.Job.JobId, PauseSource.TemperatureWatch,
                    $"Temperature watch paused the print: {detail} (held 2 min). Check the heater / thermistor before resuming.", live, ct);
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Temperature watch failed for job {active.Job.JobId} ({ex.Message}); the monitor continues.");
        }
    }

    /// <summary>FIRST-LAYER (Bridge V2b, §F.37): the terminal
    /// first-layer report for a job — capability (lidar or
    /// not, model-derived), whether inspection was enabled at
    /// send, whether the inspection HMS code was observed (and
    /// when), and the result, which is always "not_reported"
    /// (the printer reports no pass/fail field). Reported once
    /// per job, at the terminal state. Never throws.</summary>
    private async Task ReportFirstLayerAsync(FarmActive active, PrinterStatus live, CancellationToken ct)
    {
        if (FirstLayer is null) return;
        try
        {
            var report = FirstLayer.Evaluate(active.Job.JobId, live.Model, active.LayerInspectEnabled,
                live.HmsFullCodes, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await _dashboard.ReportFirstLayerAsync(report, active.Adapter.Name, ct);
            Program.Log($"[farm] Job {active.Job.JobId} first-layer report: lidar={(report.HasLidar is bool h ? (h ? "yes" : "no") : "unknown")}, " +
                $"inspect_enabled={report.LayerInspectEnabled}, observed={report.InspectionObserved}, result={report.FirstLayerResult}.");
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] First-layer report failed for job {active.Job.JobId} ({ex.Message}).");
        }
        finally
        {
            FirstLayer.Forget(active.Job.JobId);
        }
    }

    /// <summary>PHOTO PER PRINT (Bridge V2b, §F.38): one
    /// snapshot attempt at the terminal state (finished or
    /// failed), reusing the adapter's snapshot path. The photo
    /// status is honest — "attached", "no_camera" (no feed
    /// configured, no attempt), or "failed" (a camera exists
    /// but the call returned nothing). Never throws.</summary>
    private async Task AttachJobPhotoAsync(FarmActive active, PrinterStatus live, string jobStatus, CancellationToken ct)
    {
        try
        {
            var cameraAvailable = live.CameraAvailable;
            byte[]? bytes = null;
            if (cameraAvailable)
            {
                try { bytes = await active.Adapter.TryGetSnapshotAsync(ct); }
                catch (Exception ex)
                {
                    Program.Log($"[farm] Job {active.Job.JobId} photo snapshot failed ({ex.Message}).");
                }
            }
            var status = JobPhoto.Resolve(bytes, cameraAvailable);
            var capturedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var base64 = bytes is { Length: > 0 } ? Convert.ToBase64String(bytes) : null;
            await _dashboard.ReportJobPhotoAsync(active.Job.JobId, jobStatus, active.Adapter.Name, status, base64, capturedUnix, ct);
            Program.Log($"[farm] Job {active.Job.JobId} photo: {status}" +
                (status == JobPhoto.Attached ? $" ({bytes!.Length} bytes)." : "."));
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Job photo failed for job {active.Job.JobId} ({ex.Message}).");
        }
    }

    /// <summary>TIMELAPSE (Bridge V2b, §F.45): fetch the
    /// printer's own timelapse for a FINISHED print and attach
    /// it to the job record. Bambu only (a U1 has no timelapse
    /// source — it reports "not_produced"). The candidate is
    /// the largest /timelapse/ file not already attached to an
    /// earlier job; the download is capped at 25 MiB for the
    /// base64 upload (over the cap the report is metadata-only,
    /// status "too_large"). A finished print whose printer made
    /// no timelapse reports "not_produced" (with the printer's
    /// own ipcam setting as a diagnostic hint in the log).
    /// Never throws.</summary>
    private async Task AttachJobTimelapseAsync(FarmActive active, CancellationToken ct)
    {
        try
        {
            if (TimelapseAttaches is null) return;
            if (active.Adapter is not BambuAdapter bambu)
            {
                await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                    TimelapseStore.NotProduced, null, null, null, null, ct);
                return;
            }
            if (!active.TimelapseEnabled)
            {
                Program.Log($"[farm] Job {active.Job.JobId} timelapse: not produced — timelapse was not enabled at send.");
                await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                    TimelapseStore.NotProduced, null, null, null, null, ct);
                return;
            }
            var files = await bambu.ListPrinterFilesAsync("timelapse", ct);
            var attached = TimelapseAttaches.AttachedNames(active.Adapter.Name);
            var candidate = TimelapseStore.PickCandidate(files, attached);
            if (candidate is null)
            {
                Program.Log($"[farm] Job {active.Job.JobId} timelapse: not produced — no unattached file on the printer's /timelapse/ " +
                    $"(printer ipcam timelapse: {(bambu.IpcamTimelapseEnabled is bool ipcam ? (ipcam ? "enable" : "disable") : "not reported")}).");
                await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                    TimelapseStore.NotProduced, null, null, null, null, ct);
                return;
            }
            var localDir = Path.Combine(Config.TempDir, "timelapses");
            Directory.CreateDirectory(localDir);
            var localPath = Path.Combine(localDir, candidate.Name);
            var (ok, reason) = await bambu.DownloadPrinterFileAsync("/timelapse/" + candidate.Name, localPath, ct, candidate.SizeBytes);
            if (!ok)
            {
                Program.Log($"[farm] Job {active.Job.JobId} timelapse: download of '{candidate.Name}' failed ({reason}).");
                await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                    TimelapseStore.Failed, candidate.Name, candidate.SizeBytes, null, null, ct);
                return;
            }
            var bytes = await File.ReadAllBytesAsync(localPath, ct);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            TimelapseAttaches.MarkAttached(active.Adapter.Name, candidate.Name, active.Job.JobId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            EnforceTimelapseRetention(localDir);
            if (bytes.LongLength > TimelapseStore.MaxUploadBytes)
            {
                Program.Log($"[farm] Job {active.Job.JobId} timelapse: '{candidate.Name}' is {bytes.LongLength} bytes — over the 25 MiB upload cap; metadata-only report, file kept in the local cache.");
                await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                    TimelapseStore.TooLarge, candidate.Name, bytes.LongLength, sha, null, ct);
                return;
            }
            await _dashboard.ReportJobMediaAsync(active.Job.JobId, active.Adapter.Name, "timelapse",
                TimelapseStore.Attached, candidate.Name, bytes.LongLength, sha, Convert.ToBase64String(bytes), ct);
            Program.Log($"[farm] Job {active.Job.JobId} timelapse: '{candidate.Name}' attached ({bytes.Length} bytes).");
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Job timelapse failed for job {active.Job.JobId} ({ex.Message}).");
        }
    }

    /// <summary>TIMELAPSE (Bridge V2b, §F.45): enforce the local
    /// timelapse retention — last 5 files / 500 MB total, LRU
    /// oldest-first. Never throws.</summary>
    private static void EnforceTimelapseRetention(string localDir)
    {
        try
        {
            if (!Directory.Exists(localDir)) return;
            var files = Directory.GetFiles(localDir)
                .Select(p => new FileInfo(p))
                .Select(f => (f.Name, f.Length, f.LastWriteTimeUtc))
                .ToList();
            foreach (var victim in TimelapseStore.PickEvictions(files, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            {
                try { File.Delete(Path.Combine(localDir, victim)); } catch { /* best effort */ }
            }
        }
        catch { /* best effort — retention never faults a finish */ }
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, §F.40): warn /
    /// prune per printer. A "warn" state is reported at most
    /// once an hour per printer. A "critical" state prunes old
    /// plates (oldest first, never the currently printing
    /// file, newest 5 timelapses always kept) at most once an
    /// hour per printer, then reports the prune. Never throws:
    /// a failure here never faults the poll.</summary>
    private async Task CheckPrinterStorageAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        foreach (var (printerName, live) in statuses)
        {
            try
            {
                var state = (live.StorageState ?? "unknown").Trim().ToLowerInvariant();
                if (state is not ("warn" or "critical")) continue;
                var now = DateTime.UtcNow;
                var reportDue = !_lastStorageReportUtc.TryGetValue(printerName, out var lastReport) ||
                    now - lastReport >= TimeSpan.FromHours(1);
                if (state == "warn")
                {
                    if (!reportDue) continue;
                    _lastStorageReportUtc[printerName] = now;
                    await _dashboard.ReportPrinterStorageAsync(printerName, live.StorageFreeBytes, live.StorageTotalBytes, state,
                        Array.Empty<string>(), 0, ct);
                    Program.Log($"[farm] Printer '{printerName}' storage {state}: {live.StorageFreeBytes?.ToString() ?? "?"} free of {live.StorageTotalBytes?.ToString() ?? "?"} bytes.");
                    continue;
                }
                // 2026.1212.1603: prune never competes with a
                // send — FTPS list/delete would queue behind
                // (or ahead of) the upload on the printer's
                // single slot. Defer ~10 min, hourly cap for
                // actual prunes unchanged.
                if (C3DBridge.Printers.PrinterSendGate.Holder(printerName) is not null
                    || SendRegistry.InFlight(printerName) > 0)
                {
                    _lastStoragePruneUtc[printerName] = now - TimeSpan.FromMinutes(50);
                    Program.Log($"[farm] Printer '{printerName}' storage critical but a send is in flight — prune deferred until the send finishes (no FTPS competition).");
                    if (reportDue)
                    {
                        _lastStorageReportUtc[printerName] = now;
                        await _dashboard.ReportPrinterStorageAsync(printerName, live.StorageFreeBytes, live.StorageTotalBytes, state,
                            Array.Empty<string>(), 0, ct);
                    }
                    continue;
                }
                // Critical: prune at most once an hour, then report.
                if (_lastStoragePruneUtc.TryGetValue(printerName, out var lastPrune) && now - lastPrune < TimeSpan.FromHours(1))
                {
                    if (reportDue)
                    {
                        _lastStorageReportUtc[printerName] = now;
                        await _dashboard.ReportPrinterStorageAsync(printerName, live.StorageFreeBytes, live.StorageTotalBytes, state,
                            Array.Empty<string>(), 0, ct);
                    }
                    continue;
                }
                _lastStoragePruneUtc[printerName] = now;
                _lastStorageReportUtc[printerName] = now;
                var pruned = new List<string>();
                long freed = 0;
                var adapter = _printers.All.FirstOrDefault(a =>
                    string.Equals(a.Name, printerName, StringComparison.OrdinalIgnoreCase));
                if (adapter is null)
                {
                    Program.Log($"[farm] Printer '{printerName}' storage critical, but no adapter is configured for it — prune skipped.");
                }
                else
                {
                    var printingFile = _activeFarm.TryGetValue(printerName, out var act) ? act.SentFileName : null;
                    List<StorageFile>? files = null;
                    if (adapter is BambuAdapter bambuPrune)
                    {
                        var cache = await bambuPrune.ListPrinterFilesAsync("cache", ct) ?? new List<StorageFile>();
                        var lapses = await bambuPrune.ListPrinterFilesAsync("timelapse", ct) ?? new List<StorageFile>();
                        files = cache.Concat(lapses).ToList();
                    }
                    else if (adapter is SnapmakerAdapter snapPrune)
                    {
                        files = await snapPrune.ListGcodeFilesAsync(ct);
                    }
                    if (files is null)
                    {
                        Program.Log($"[farm] Printer '{printerName}' storage critical, but the file list could not be read — prune skipped.");
                    }
                    else
                    {
                        var targetFree = live.StorageTotalBytes is long total && total > 0
                            ? (long)(total * PrinterStorage.WarnFreeFraction)
                            : PrinterStorage.WarnFreeBytes;
                        var (victims, _) = PrinterStorage.PickPruneVictims(files, printingFile, targetFree, live.StorageFreeBytes ?? 0);
                        foreach (var victim in victims)
                        {
                            if (C3DBridge.Printers.PrinterSendGate.Holder(printerName) is not null
                                || SendRegistry.InFlight(printerName) > 0)
                            {
                                _lastStoragePruneUtc[printerName] = DateTime.UtcNow - TimeSpan.FromMinutes(50);
                                Program.Log($"[farm] Printer '{printerName}' storage prune paused mid-run: a send started — remaining deletes deferred (no FTPS competition).");
                                break;
                            }
                            var (ok, reason) = adapter switch
                            {
                                BambuAdapter b => await b.DeletePrinterFileAsync(
                                    (victim.IsTimelapse ? "/timelapse/" : "/cache/") + victim.Name, ct),
                                SnapmakerAdapter s => await s.DeleteGcodeFileAsync(victim.Name, ct),
                                _ => (false, $"Prune is not supported for printer type '{adapter.Type}'."),
                            };
                            if (ok)
                            {
                                pruned.Add(victim.Name);
                                freed += victim.SizeBytes ?? 0;
                            }
                            else
                            {
                                Program.Log($"[farm] Printer '{printerName}' storage prune: delete of '{victim.Name}' failed ({reason}); continuing with the rest.");
                            }
                        }
                    }
                }
                await _dashboard.ReportPrinterStorageAsync(printerName, live.StorageFreeBytes, live.StorageTotalBytes, state,
                    pruned, freed, ct);
                Program.Log($"[farm] Printer '{printerName}' storage {state}: pruned {pruned.Count} file(s), freed {freed} bytes.");
            }
            catch (Exception ex)
            {
                Program.Log($"[farm] Printer storage check failed for '{printerName}' ({ex.Message}).");
            }
        }
    }

    /// <summary>TRAY QUICK ACTIONS (Bridge V2b, §F.43): pause
    /// the current print on a printer, from the tray menu. The
    /// live state is re-read from the adapter first — a print
    /// that is not printing right now is left alone (the tray
    /// menu disables the item in that case; this is the guard
    /// for a stale menu). On success the job report says
    /// "paused" with the tray reason. Returns (ok, reason) for
    /// the tray's confirmation box. Never throws.</summary>
    public async Task<(bool Ok, string Reason)> PauseCurrentPrintAsync(string printerName, CancellationToken ct)
    {
        try
        {
            if (!_activeFarm.TryGetValue(printerName, out var active) || !active.PrintConfirmed)
                return (false, $"No confirmed print is running on '{printerName}'.");
            PrinterStatus live;
            try { live = await active.Adapter.GetStatusAsync(ct); }
            catch (Exception ex) { return (false, $"Could not read '{printerName}' ({ex.Message})."); }
            if (!string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase))
                return (false, $"'{printerName}' is {live.State}, not printing — nothing to pause.");
            var (ok, reason) = active.Adapter switch
            {
                SnapmakerAdapter snap => await snap.PausePrintAsync(ct),
                BambuAdapter bambu => await bambu.PausePrintAsync(ct),
                _ => (false, $"Pause is not supported for printer type '{active.Adapter.Type}'."),
            };
            if (!ok) return (false, reason);
            Program.Log($"[farm] Job {active.Job.JobId} paused on '{printerName}' from the tray.");
            await ReportPausedOnceAsync(active.Job.JobId, PauseSource.Tray,
                "Paused from the tray by the operator.", live, ct);
            return (true, $"Print '{active.Job.Title}' paused on '{printerName}'.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>TRAY QUICK ACTIONS (Bridge V2b, §F.43): resume
    /// the current print on a printer, from the tray menu. The
    /// live state is re-read first — a print that is not paused
    /// right now is left alone. On success the job report says
    /// "started" with the tray reason. Never throws.</summary>
    public async Task<(bool Ok, string Reason)> ResumeCurrentPrintAsync(string printerName, CancellationToken ct)
    {
        try
        {
            if (!_activeFarm.TryGetValue(printerName, out var active) || !active.PrintConfirmed)
                return (false, $"No confirmed print is paused on '{printerName}'.");
            PrinterStatus live;
            try { live = await active.Adapter.GetStatusAsync(ct); }
            catch (Exception ex) { return (false, $"Could not read '{printerName}' ({ex.Message})."); }
            if (!string.Equals(live.State, "paused", StringComparison.OrdinalIgnoreCase))
                return (false, $"'{printerName}' is {live.State}, not paused — nothing to resume.");
            var (ok, reason) = active.Adapter switch
            {
                SnapmakerAdapter snap => await snap.ResumePrintAsync(ct),
                BambuAdapter bambu => await bambu.ResumePrintAsync(ct),
                _ => (false, $"Resume is not supported for printer type '{active.Adapter.Type}'."),
            };
            if (!ok) return (false, reason);
            Program.Log($"[farm] Job {active.Job.JobId} resumed on '{printerName}' from the tray.");
            ClearPauseEpisode(active.Job.JobId);
            await _dashboard.ReportFarmJobAsync(active.Job.JobId, "started", "Resumed from the tray by the operator.", null, ct);
            return (true, $"Print '{active.Job.Title}' resumed on '{printerName}'.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>TRAY QUICK ACTIONS (Bridge V2b, §F.43): cancel
    /// the current print on a printer, from the tray menu. The
    /// live state is re-read first — a print that is neither
    /// printing nor paused is left alone. On success the
    /// monitor entry is dropped (so the monitor does not
    /// report a second 'finished' when the printer goes idle),
    /// the bed is marked for confirmation on a Bambu (a
    /// cancelled print may leave remains), and the job report
    /// says "cancelled" with the operator's reason — the
    /// record is never deleted. Never throws.</summary>
    public async Task<(bool Ok, string Reason)> CancelCurrentPrintAsync(string printerName, string reason, CancellationToken ct)
    {
        try
        {
            if (!_activeFarm.TryGetValue(printerName, out var active) || !active.PrintConfirmed)
                return (false, $"No confirmed print is running on '{printerName}'.");
            PrinterStatus live;
            try { live = await active.Adapter.GetStatusAsync(ct); }
            catch (Exception ex) { return (false, $"Could not read '{printerName}' ({ex.Message})."); }
            if (!string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(live.State, "paused", StringComparison.OrdinalIgnoreCase))
                return (false, $"'{printerName}' is {live.State} — nothing to cancel.");
            var (ok, cancelReason) = active.Adapter switch
            {
                SnapmakerAdapter snap => await snap.CancelPrintAsync(ct),
                BambuAdapter bambu => await bambu.CancelPrintAsync(ct),
                _ => (false, $"Cancel is not supported for printer type '{active.Adapter.Type}'."),
            };
            if (!ok) return (false, cancelReason);
            _activeFarm.TryRemove(printerName, out _);
            _startedFarm.TryRemove(active.Job.JobId, out _);
            ClearPauseEpisode(active.Job.JobId);
            FirstLayer?.Forget(active.Job.JobId);
            TempWatch?.Forget(active.Job.JobId);
            if (active.Adapter is BambuAdapter bambuStop)
                NoteBedFinished(bambuStop);
            else if (active.Adapter is SnapmakerAdapter snapStop)
                NoteU1BedFinished(snapStop);
            var (grams, basis) = MeasuredGrams(live, active.Job, true);
            var cancelText = string.IsNullOrWhiteSpace(reason) ? "Cancelled from the tray by the operator." : reason.Trim();
            Program.Log($"[farm] Job {active.Job.JobId} cancelled on '{printerName}' from the tray: {cancelText}");
            await _dashboard.ReportFarmJobAsync(active.Job.JobId, "cancelled", cancelText, grams, ct, filamentUsedGBasis: basis);
            return (true, $"Print '{active.Job.Title}' cancelled on '{printerName}'.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>BED WATCH BUILD (2026.1109): true when the live
    /// status carries HMS 0300-8017 (foreign objects on the
    /// build plate), canonical "XXXX-XXXX" form. Codes are
    /// matched exactly; an absent or empty list is no
    /// failure, never a guess.</summary>
    private static bool HasForeignObjectHms(PrinterStatus live) =>
        live.HmsCodes is not null && live.HmsCodes.Any(c =>
            string.Equals((c ?? "").Trim(), "0300-8017", StringComparison.OrdinalIgnoreCase));

    /// <summary>FARM REWRITE (2026.1117.2136, B3 follow-up):
    /// the structured fault fields for a failed farm-job
    /// report — the printer's full 16-digit HMS codes +
    /// print_error, null when the live status reports no
    /// fault (empty code list / print_error 0). The dashboard
    /// reads these as structured fields on failed reports
    /// (with a parse_fault_from_reason() fallback on the
    /// FaultSummary carried in the reason text).</summary>
    private static (IReadOnlyList<string>? Codes, uint? Error) FaultFields(PrinterStatus live) =>
        ((live.HmsFullCodes is { Count: > 0 } ? live.HmsFullCodes : null),
         live.PrintError != 0 ? live.PrintError : (uint?)null);

    /// <summary>2026.1202.0319-watchtower-phase2 (gap #10,
    /// CONTRACT.md §C.2): measured grams for a terminal
    /// report, from the printer's own live reading — the
    /// U1's Moonraker print_stats.filament_used (mm) via
    /// SnapmakerAdapter.FilamentGramsFromMm, basis
    /// "moonraker_mm". Bambu never reports a reading, so
    /// Bambu always yields (null, null) here. Only for a
    /// print confirmed started: a job that never started
    /// (upload/start failure, bed-watch failure, no-start)
    /// would otherwise inherit the PREVIOUS print's
    /// filament_used figure, which is stale, not this
    /// job's. An unknown material also yields null — never
    /// a converted guess. Callers pass printConfirmed =
    /// active.PrintConfirmed on monitor paths, true on the
    /// reconcile paths (the dashboard record says the job
    /// was printing and the printer just finished/failed
    /// it).</summary>
    private static (double? Grams, string? Basis) MeasuredGrams(PrinterStatus live, FarmJob job, bool printConfirmed)
    {
        if (!printConfirmed) return (null, null);
        // 2026.1207.1648: a confirmed print with no reading
        // (Bambu never reports one) is "not_reported" — the
        // dashboard must know the usage was NOT measured,
        // never silently treat it as zero or an estimate.
        if (live.FilamentUsedMm is not double mm) return (null, "not_reported");
        var grams = SnapmakerAdapter.FilamentGramsFromMm(mm, job.Material);
        return grams is null ? (null, "not_reported") : (grams, "moonraker_mm");
    }

    /// <summary>POWER-LOSS / VANISH (2026.1207.1648): when a
    /// printer has been silent for 10 minutes during a print
    /// — reported offline OR missing from the status set —
    /// report the job INTERRUPTED (not failed) with the
    /// exact percent reached and the last-seen time, toast
    /// it, and count it in the daily summary. Returns true
    /// when it reported (and removed the job from tracking).
    /// Before the 10-minute grace the job stays tracked:
    /// a printer that comes back resumes normally. Never
    /// throws.</summary>
    private async Task<bool> ReportInterruptedIfSilentAsync(FarmActive active, string printerName, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (DateTime.UtcNow - active.LastSeenOnline < TimeSpan.FromMinutes(10)) return false;
        _activeFarm.TryRemove(printerName, out _);
        _startedFarm.TryRemove(active.Job.JobId, out _);
        ClearPauseEpisode(active.Job.JobId);
        // FAILOVER FOR COPIES (V2a, §F.34): before the
        // interrupted report goes out, move the unfinished
        // copies on the dead printer to other eligible
        // printers — the report names the move.
        var failoverNote = await PlanBatchFailoverAsync(active, statuses, ct);
        var percent = active.LastProgressPercent is double pct
            ? $"{pct:0.#}% complete"
            : "at an unknown point (no progress was ever reported)";
        var lastSeen = active.LastSeenOnline.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var reason = $"Printer '{printerName}' stopped responding during the print — last seen {lastSeen} at {percent}. The print was interrupted, not finished; re-queue it from that point or restart it.{failoverNote}";
        Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': interrupted — {reason}");
        await _dashboard.ReportFarmJobAsync(active.Job.JobId, "interrupted", reason, null, ct);
        DailySummary?.RecordInterrupted();
        BridgePrintNotifier.PrintInterrupted(printerName, active.Job.Title, reason);
        return true;
    }

    private async Task MonitorFarmActiveAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        foreach (var printerName in _activeFarm.Keys.ToList())
        {
            var active = _activeFarm[printerName];
            // 2026.1207.1648-farm-discovery-offline: a printer
            // MISSING from the statuses dict is offline by the
            // same rule as a reported-offline printer — the old
            // code skipped it forever, so a job whose printer
            // vanished from the status set sat PRINTING STALE.
            // The 10-minute silence clock runs on
            // LastSeenOnline either way.
            if (!statuses.TryGetValue(printerName, out var live))
            {
                await ReportInterruptedIfSilentAsync(active, printerName, statuses, ct);
                continue;
            }
            // BED WATCH BUILD (2026.1109): a delegated Bambu
            // job whose printer reports HMS 0300-8017 before
            // the print is confirmed started has failed the
            // printer's own bed check. Report FAILED with the
            // bed reason — and never report it started (no
            // "started" report was sent for a bed-watch job).
            // Only while the print is unconfirmed and the
            // printer is not printing: once printing, the
            // detection passed and a lingering code is stale,
            // never a failure. No auto-retry: the job ends
            // here; a fresh start needs a fresh dispatch.
            if (active.BedWatchPending && !active.PrintConfirmed &&
                !string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase) &&
                HasForeignObjectHms(live))
            {
                _activeFarm.TryRemove(printerName, out _);
                _startedFarm.TryRemove(active.Job.JobId, out _);
                ClearPauseEpisode(active.Job.JobId);
                var bedReason = $"Printer '{printerName}' reports foreign objects on the build plate (HMS 0300-8017) — the printer's own start-time bed check found the bed occupied. Job failed; the bed was never confirmed empty.";
                Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': failed — {bedReason}");
                var (bedCodes, bedError) = FaultFields(live);
                await _dashboard.ReportFarmJobAsync(active.Job.JobId, "failed", bedReason, null, ct, bedCodes, bedError);
                // FIRST-LAYER + PHOTO (Bridge V2b, §F.37/§F.38):
                // the job never printed, but the record still
                // gets its (empty) first-layer report and a
                // photo of the occupied bed.
                await ReportFirstLayerAsync(active, live, ct);
                await AttachJobPhotoAsync(active, live, "failed", ct);
                TempWatch?.Forget(active.Job.JobId);
                DailySummary?.RecordFailed();
                BridgePrintNotifier.PrintFailed(printerName, active.Job.Title, bedReason);
                await _errors.ReportAsync("printer_fault", "error", "printer",
                    $"Farm job {active.Job.JobId} failed: printer '{printerName}' reports foreign objects on the build plate (HMS 0300-8017).",
                    bedReason, active.Job.JobId, "", ct);
                // 2026.1202.1785-fleet-hub-parity (G11): the
                // bed is occupied — the next Bambu job holds
                // on `bed-clean` until confirmed or the
                // 30-minute auto-release.
                if (active.Adapter is BambuAdapter bambuBed)
                    NoteBedFinished(bambuBed);
                continue;
            }
            if (live.State == "printing")
            {
                var wasBedWatch = active.BedWatchPending;
                // 2026.1207.1648-farm-discovery-offline:
                // track the last reported progress + when it
                // last CHANGED (feeds the interrupted report's
                // "last progress" and the stuck flag). A null
                // progress is "unknown", never 0.
                var updated = active with { PrintConfirmed = true, BedWatchPending = false, LastSeenOnline = DateTime.UtcNow };
                if (live.ProgressPercent is double pct)
                {
                    if (updated.LastProgressPercent is not double lastPct || Math.Abs(pct - lastPct) > 0.001)
                        updated = updated with { LastProgressPercent = pct, LastProgressChangeUtc = DateTime.UtcNow };
                }
                // STUCK-JOB FLAG (2026.1207.1648): still at 0%
                // five minutes after a successful send gets
                // flagged STUCK once (with how long it has
                // been stuck), not left looking fine. Null
                // progress never flags — it cannot be told
                // from a printer that does not report one.
                if (!updated.StuckReported && live.ProgressPercent is 0 &&
                    DateTime.UtcNow - active.StartedAt >= TimeSpan.FromMinutes(5))
                {
                    updated = updated with { StuckReported = true };
                    var stuckReason = $"Print '{active.Job.Title}' on '{printerName}' is stuck at 0% — {Math.Round((DateTime.UtcNow - active.StartedAt).TotalMinutes)} minutes since the send with no progress reported.";
                    Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': stuck — {stuckReason}");
                    await _dashboard.ReportFarmJobAsync(active.Job.JobId, "stuck", stuckReason, null, ct);
                }
                _activeFarm[printerName] = updated;
                // FIRST-LAYER (Bridge V2b, §F.37): note this
                // tick's HMS codes — the first tick the
                // inspection code appears is recorded; the
                // report itself goes at the terminal state.
                FirstLayer?.Note(active.Job.JobId, live.HmsFullCodes, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                // RUNOUT SWITCH (V2a, §F.29): the print runs
                // again — a later pause is a new episode,
                // with a fresh resume-attempt budget.
                _runoutDecided.Remove(active.Job.JobId);
                _runoutResumeAttempts.Remove(active.Job.JobId);
                // 2026.1202.1785-fleet-hub-parity (G11): the
                // print confirmed started — the printer's own
                // start-time foreign-object check passed, so
                // the bed was clear at start. This IS the
                // automatic, fast detection of a clear bed;
                // it clears any awaiting-confirm state.
                if (active.Adapter is BambuAdapter bambuStart)
                    bambuStart.MarkPrintStarted();
                else if (active.Adapter is SnapmakerAdapter snapStart)
                    snapStart.MarkPrintStarted();
                // PAUSE AUDIT (2026.1212.1649-pause-audit-
                // fixes): ORDER. The 'started' report and the
                // pause-episode clear run BEFORE the
                // temperature watch. Before this build the
                // clear ran after the watch, so a temperature
                // pause claimed the episode and the same tick
                // cleared it — the next paused tick then
                // re-reported the episode as printer-initiated
                // / runout. And a bed-watch 'started' sent
                // after a temperature pause flipped the
                // dashboard back to printing over a standing
                // pause. Started first, clear, THEN the watch
                // may pause and claim the new episode.
                //
                // RESUME AT THE PRINTER: a claimed pause
                // episode + printing again, with no dashboard
                // / tray resume (those clear the gate before
                // their own 'started'), means the print was
                // resumed at the printer itself (or by the
                // printer). Report 'started' so the dashboard
                // leaves paused and clears pause_source /
                // pause_reason — before this build only the
                // bridge gate cleared and the dashboard job
                // stayed paused with its old reason forever.
                var pauseClaimed = PauseEpisodeClaimed(active.Job.JobId);
                if (wasBedWatch || pauseClaimed)
                {
                    // The print confirmed started with no
                    // 0300-8017: the printer's bed check
                    // passed, so report started normally —
                    // this is the first "started" report for
                    // this job (none was sent at dispatch).
                    // QUEUE-CLEARING (2026.1206.1803, item 8):
                    // the dispatch's remap note (StartedNote —
                    // including the "position N (any M): tray
                    // A{n} ..." lines for resolved "any"
                    // positions) is prepended here, so the
                    // dashboard's remap_resolved_from_reason
                    // reads it and the job card shows the
                    // resolved colour. Before this build the
                    // monitor's started reason was fixed text
                    // with no remap note, so a bed-delegated
                    // Bambu job's resolution never reached the
                    // dashboard.
                    var monitorStartedReason = wasBedWatch
                        ? (string.IsNullOrWhiteSpace(active.StartedNote) ? "" : active.StartedNote.TrimEnd() + " ")
                            + $"Printing confirmed on '{printerName}' — the printer's start-time bed check passed (no foreign objects reported)."
                        : $"Printing again on '{printerName}' — the print was resumed at the printer. Bridge confirmed the printer resumed.";
                    var (startedOk, startedOutboxed) = await _dashboard.ReportFarmJobDeliveredAsync(active.Job.JobId, "started",
                        monitorStartedReason, null, ct, printedFromCache: wasBedWatch && active.PrintedFromCache ? true : null);
                    if (startedOk || startedOutboxed)
                    {
                        // The dashboard leaves paused (or the
                        // outbox will take it there): the pause
                        // episode is over, next pause reports.
                        ClearPauseEpisode(active.Job.JobId);
                        Program.Log(wasBedWatch
                            ? $"[farm] Job {active.Job.JobId} ('{active.Job.Title}') printing confirmed on '{printerName}' (bed check delegated to printer; passed)."
                            : $"[farm] Job {active.Job.JobId} ('{active.Job.Title}') resumed at '{printerName}' — 'started' reported, dashboard pause cleared.");
                    }
                    else
                    {
                        // Non-outboxed failure: keep (or arm)
                        // the claim so the next printing tick
                        // retries the 'started' report instead
                        // of the dashboard staying paused. A
                        // kept paused-report retry is obsolete
                        // now the print runs again.
                        _pauseReportRetry.Remove(active.Job.JobId);
                        _pauseEpisodes.TryClaim(active.Job.JobId);
                        Program.Log($"[farm] Job {active.Job.JobId} ('{active.Job.Title}') printing on '{printerName}', but the 'started' report did not reach the dashboard and was not outboxed — will retry while printing; the job is monitored here and its finish will still be reported.");
                    }
                }
                else
                {
                    // Ordinary printing tick: no standing
                    // pause episode. Clear any stale retry
                    // BEFORE the temperature watch, so a
                    // temperature pause this tick claims the
                    // new episode and keeps it.
                    ClearPauseEpisode(active.Job.JobId);
                }
                // TEMPERATURE WATCH (Bridge V2b, §F.41): live
                // temps against their live targets. A sustained
                // breach pauses the print + alerts, once per
                // episode — the helper owns the episode gate
                // (cleared when every channel reads back in
                // band), so a print running again after a pause
                // is a new episode. Runs LAST in the tick
                // (PAUSE AUDIT order above): its pause claim
                // is never cleared by the tick that made it.
                await CheckTemperatureWatchAsync(updated, live, ct);
                continue;
            }
            if (live.State == "paused")
            {
                // RUNOUT SWITCH (V2a, §F.29): a confirmed
                // print that pauses gets one runout decision
                // per pause episode — resume on a genuine
                // same material + colour tray, or hold with
                // the plain reason. Any other pause (an
                // operator pause, a tray that still reports
                // filament) is left alone. LastSeenOnline is
                // refreshed so a paused print is never
                // reported interrupted while it still talks
                // to the bridge.
                _activeFarm[printerName] = active with { LastSeenOnline = DateTime.UtcNow };
                var (pauseOutcome, pauseReason) = await HandlePausedRunoutAsync(active, live, ct);
                // PAUSE SOURCE (2026.1212.1639-pause-source):
                // every observed pause reports the job
                // paused once per episode. Before this
                // build a non-runout pause was dropped
                // here with no report and no HMS — the
                // Dec 12 P2S/X2D pauses showed no reason.
                // A runout hold / exhausted resume reports
                // as runout; anything else the printer did
                // on its own is printer_initiated with its
                // detail + HMS / print_error attached. A
                // pause another path already reported
                // (dashboard/tray/temperature/failure) is
                // claimed in the gate and not re-reported;
                // a resumed/retrying runout is not a
                // standing pause yet.
                if (pauseOutcome is "hold" or "resume_failed")
                    await ReportPausedOnceAsync(active.Job.JobId, PauseSource.Runout, pauseReason, live, ct);
                else if (pauseOutcome is "not_runout" or "no_action")
                    await ReportPausedOnceAsync(active.Job.JobId, PauseSource.PrinterInitiated,
                        PauseReason.PrinterInitiated(printerName, live.Detail, live.FaultSummary), live, ct);
                else if (pauseOutcome is "already_decided" && !PauseEpisodeClaimed(active.Job.JobId))
                {
                    // PAUSE AUDIT: still paused, runout already
                    // decided, but NO paused report is standing
                    // — the first report failed without being
                    // outboxed and the gate was released (or a
                    // dashboard/tray resume cleared the gate
                    // and the printer is paused again). Re-report
                    // the kept source + reason verbatim when
                    // there is one; otherwise this standing
                    // pause is printer-initiated as far as any
                    // landed report knows. Without this the
                    // released gate had no path back and the
                    // dashboard never saw the pause at all.
                    if (_pauseReportRetry.TryGetValue(active.Job.JobId, out var retry))
                        await ReportPausedOnceAsync(active.Job.JobId, retry.Source, retry.Reason, live, ct);
                    else
                        await ReportPausedOnceAsync(active.Job.JobId, PauseSource.PrinterInitiated,
                            PauseReason.PrinterInitiated(printerName, live.Detail, live.FaultSummary), live, ct);
                }
                continue;
            }
            if (live.State == "idle" && BambuAdapter.IsTerminalCancelled(live))
            {
                _activeFarm.TryRemove(printerName, out _);
                _startedFarm.TryRemove(active.Job.JobId, out _);
                ClearPauseEpisode(active.Job.JobId);
                Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': cancelled — terminal 0x0300400C; printer ready, no clear/reboot.");
                var (canGrams, canBasis) = MeasuredGrams(live, active.Job, active.PrintConfirmed);
                var (canCodes, canError) = FaultFields(live);
                await _dashboard.ReportFarmJobAsync(active.Job.JobId, "cancelled",
                    "Task cancelled on the printer (FAILED, 0x0300400C in print_error and fail_reason) — terminal; printer ready for the next job.",
                    canGrams, ct, canCodes, canError, filamentUsedGBasis: canBasis);
                await NoteTerminalUse(active, live, canGrams ?? active.FileTotalGrams,
                    canGrams is not null ? (canBasis ?? "measured") : "file_estimate", ct);
                await ReportFirstLayerAsync(active, live, ct);
                await AttachJobPhotoAsync(active, live, "cancelled", ct);
                TempWatch?.Forget(active.Job.JobId);
                if (active.Adapter is BambuAdapter bambuCan)
                    NoteBedFinished(bambuCan);
                continue;
            }
            if (live.State == "idle" && active.PrintConfirmed)
            {
                _activeFarm.TryRemove(printerName, out _);
                _startedFarm.TryRemove(active.Job.JobId, out _);
                ClearPauseEpisode(active.Job.JobId);
                Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': finished — printer idle after printing.");
                var (finGrams, finBasis) = MeasuredGrams(live, active.Job, active.PrintConfirmed);
                var finishedOk = await _dashboard.ReportFarmJobAsync(active.Job.JobId, "finished", "Print finished (printer idle after printing).", finGrams, ct, filamentUsedGBasis: finBasis);
                if (!finishedOk)
                    Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': the finished report did not reach the dashboard — it is queued in the outbox, not lost.");
                _farmActiveStore.Remove(printerName);
                // BRIDGE V2a (§F.28/§F.30): deduct the used
                // filament from the feeding spool (single
                // tray only) and count the job in the
                // printer's hours store. A batch copy marks
                // itself finished in the plan, so failover
                // never moves or duplicates it.
                await NoteTerminalUse(active, live, finGrams ?? active.FileTotalGrams,
                    finGrams is not null ? (finBasis ?? "measured") : "file_estimate", ct);
                var batchParent = !string.IsNullOrWhiteSpace(active.Job.CopyOf) ? active.Job.CopyOf
                    : (active.Job.BatchMode && active.Job.Qty > 1 ? active.Job.JobId : null);
                if (BatchPlans is not null && batchParent is not null)
                    BatchPlans.SetCopyState(batchParent, active.Job.CopyIndex ?? 1, "finished");
                // FIRST-LAYER + PHOTO + TIMELAPSE (Bridge V2b,
                // §F.37/§F.38/§F.45): the terminal reports for
                // a finished print.
                await ReportFirstLayerAsync(active, live, ct);
                await AttachJobPhotoAsync(active, live, "finished", ct);
                await AttachJobTimelapseAsync(active, ct);
                TempWatch?.Forget(active.Job.JobId);
                // 2026.1207.1648: the finish feeds the daily
                // summary (measured grams only), the print-done
                // toast, and the bed-occupied nudge clock.
                DailySummary?.RecordFinished(finGrams);
                BridgePrintNotifier.PrintFinished(printerName, active.Job.Title);
                _lastFinishedByPrinter[printerName] = (active.Job.JobId, DateTime.UtcNow);
                // 2026.1202.1785-fleet-hub-parity (G11): a
                // print finished — the bed now awaits
                // confirmation before the next Bambu job.
                if (active.Adapter is BambuAdapter bambuFin)
                    NoteBedFinished(bambuFin);
                else if (active.Adapter is SnapmakerAdapter snapFin)
                    NoteU1BedFinished(snapFin);
                continue;
            }
            if (live.State == "error")
            {
                _activeFarm.TryRemove(printerName, out _);
                _startedFarm.TryRemove(active.Job.JobId, out _);
                ClearPauseEpisode(active.Job.JobId);
                // FARM REWRITE (2026.1117.2136, B3): the monitor
                // reports the full fault detail — print_error +
                // full 16-digit HMS codes — never the bare
                // "Printer reports a failed print." On FAILED the
                // Detail already carries it; the structured
                // FaultSummary covers every other error state.
                var fault = (live.FaultSummary ?? "").Trim();
                var reason = $"Printer '{printerName}' reports an error" +
                    (string.IsNullOrWhiteSpace(live.Detail) ? "." : $": {live.Detail}") +
                    (fault.Length > 0 && !(live.Detail ?? "").Contains(fault, StringComparison.Ordinal) ? $" Fault: {fault}." : "");
                Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': failed — {reason}");
                var (faultCodes, faultError) = FaultFields(live);
                // 2026.1202.0319-watchtower-phase2: measured
                // grams only when the print confirmed started;
                // an error before confirmation would inherit
                // the previous print's figure.
                var (errGrams, errBasis) = MeasuredGrams(live, active.Job, active.PrintConfirmed);
                await _dashboard.ReportFarmJobAsync(active.Job.JobId, "failed", reason, errGrams, ct, faultCodes, faultError, filamentUsedGBasis: errBasis);
                // BRIDGE V2a (§F.28/§F.30): a confirmed
                // failed print still used filament — deduct
                // it and count the job, exactly as a finish.
                await NoteTerminalUse(active, live, errGrams ?? active.FileTotalGrams,
                    errGrams is not null ? (errBasis ?? "measured") : "file_estimate", ct);
                // FIRST-LAYER + PHOTO (Bridge V2b, §F.37/§F.38):
                // the terminal reports for a failed print (no
                // timelapse — timelapses attach to finished
                // prints only).
                await ReportFirstLayerAsync(active, live, ct);
                await AttachJobPhotoAsync(active, live, "failed", ct);
                TempWatch?.Forget(active.Job.JobId);
                DailySummary?.RecordFailed();
                BridgePrintNotifier.PrintFailed(printerName, active.Job.Title, reason);
                // 2026.1202.1785-fleet-hub-parity (G11): a
                // print failed — the bed may hold its remains,
                // so it awaits confirmation before the next
                // Bambu job (a failure before the print
                // confirmed started still leaves whatever was
                // on the bed; the state is set, never guessed
                // away).
                if (active.Adapter is BambuAdapter bambuErr)
                    NoteBedFinished(bambuErr);
                else if (active.Adapter is SnapmakerAdapter snapErr)
                    NoteU1BedFinished(snapErr);
                // BRIDGE-CONFIG HEALTH (2026.1109.2139):
                // a printer-reported error on a farm job is
                // a printer_fault error report (with job_id),
                // alongside the farm job report.
                await _errors.ReportAsync("printer_fault", "error", "printer",
                    $"Farm job {active.Job.JobId} failed: printer '{printerName}' reports an error.",
                    reason, active.Job.JobId, "", ct);
                continue;
            }
            if (live.State == "offline")
            {
                // POWER-LOSS / VANISH (2026.1207.1648): the old
                // code reported "failed" after 10 minutes — a
                // printer that LOST POWER mid-print is not a
                // failed print, it is an INTERRUPTED one, and
                // the report names the exact percent reached
                // and the last-seen time, so the dashboard can
                // re-queue it from that point (or restart it).
                // The same rule applies when the printer is
                // missing from the status set entirely.
                await ReportInterruptedIfSilentAsync(active, printerName, statuses, ct);
                continue;
            }
            if (live.State == "idle" && !active.PrintConfirmed &&
                DateTime.UtcNow - active.StartedAt >= TimeSpan.FromMinutes(2))
            {
                _activeFarm.TryRemove(printerName, out _);
                _startedFarm.TryRemove(active.Job.JobId, out _);
                Program.Log($"[farm] Job {active.Job.JobId} on '{printerName}': failed — printer did not start printing within 2 minutes of the start command.");
                var (noStartCodes, noStartError) = FaultFields(live);
                await _dashboard.ReportFarmJobAsync(active.Job.JobId, "failed", $"Printer '{printerName}' did not start printing within 2 minutes of the start command.", null, ct, noStartCodes, noStartError);
                // FIRST-LAYER + PHOTO (Bridge V2b, §F.37/§F.38):
                // the job never printed; the record still gets
                // its (empty) first-layer report and a photo.
                await ReportFirstLayerAsync(active, live, ct);
                await AttachJobPhotoAsync(active, live, "failed", ct);
                TempWatch?.Forget(active.Job.JobId);
                DailySummary?.RecordFailed();
                BridgePrintNotifier.PrintFailed(printerName, active.Job.Title, $"Printer '{printerName}' did not start printing within 2 minutes of the start command.");
                continue;
            }
            if (live.State != "offline")
                _activeFarm[printerName] = active with { LastSeenOnline = DateTime.UtcNow };
        }
    }

    /// <summary>Farm controls: lights execute (Snapmaker
    /// SET_LED, Bambu ledctrl); home executes behind the
    /// bridge's home_power_allowed flag — owner A7 decision
    /// APPROVED Nov 22, 2026 19:58 EST, flag default ON
    /// from 2026.1122.1759 (a stored config carrying false
    /// still wins for that install). Power has no verified
    /// execution path on any brand even when the flag is on
    /// and is reported as not supported, never executed.
    /// 2026.1122.1759-printer-controls adds lights_off,
    /// set_temp, set_fan, set_speed, set_flow, skip_object,
    /// exclude_object, clear_error, calibrate,
    /// emergency_stop, restart, firmware_restart,
    /// set_z_offset, motors_off, set_filament_record — each
    /// with its live-state gate in its Exec helper, in the
    /// same shape as ExecBambuRebootAsync /
    /// ExecSnapmakerLoadUnloadAsync (read live state →
    /// refuse with a reason → execute → report). Unknown
    /// commands report unsupported, never execute. Every
    /// outcome is reported back so the dashboard can clear
    /// the intent and show the result — nothing is silently
    /// dropped, nothing is executed on a guess.</summary>
    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B12): persist the in-memory active farm (job id +
    /// print-confirmed per printer) so a restart resumes it.
    /// Called every successful poll; the store writes only
    /// when the set changed. Printers that left _activeFarm
    /// are removed here too (the finish/fail paths remove
    /// their own entry as well).</summary>
    private void PersistActiveFarm()
    {
        foreach (var (printerName, active) in _activeFarm)
            _farmActiveStore.Record(printerName, active.Job.JobId, active.Job.Title, active.PrintConfirmed);
        foreach (var printerName in _farmActiveStore.All.Keys.ToList())
            if (!_activeFarm.ContainsKey(printerName))
                _farmActiveStore.Remove(printerName);
    }

    /// <summary>B12: for every persisted active job that is
    /// NOT in the live _activeFarm (a restart dropped it),
    /// compare the dashboard's view with live printer state:
    /// when the dashboard still shows the job printing and
    /// the printer is idle, re-send "finished" and clear the
    /// persisted entry (the same _lastFinishedByPrinter record
    /// drives the bed-occupied nudge, so the nudge still
    /// fires once). A printer still printing, or a job the
    /// dashboard no longer shows printing, is left alone.</summary>
    private async Task ReconcileResumedFinishedAsync(List<FarmJob> jobs, IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        foreach (var entry in _farmActiveStore.All.Values.ToList())
        {
            if (_activeFarm.ContainsKey(entry.Printer)) continue;
            var dashJob = jobs.FirstOrDefault(j => string.Equals(j.JobId, entry.JobId, StringComparison.OrdinalIgnoreCase));
            if (dashJob is null) continue;
            if (!string.Equals((dashJob.Status ?? "").Trim(), "printing", StringComparison.OrdinalIgnoreCase)
                && !string.Equals((dashJob.Status ?? "").Trim(), "started", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!statuses.TryGetValue(entry.Printer, out var live)) continue;
            if (!string.Equals((live.State ?? "").Trim(), "idle", StringComparison.OrdinalIgnoreCase)) continue;
            Program.Log($"[farm] Job {entry.JobId} on '{entry.Printer}': dashboard still shows it printing but the printer is idle after a bridge restart — re-sending finished.");
            var ok = await _dashboard.ReportFarmJobAsync(entry.JobId, "finished",
                "Print finished (printer idle after printing) — re-sent after a bridge restart; the completion was lost when the bridge restarted mid-finish.",
                null, ct);
            if (!ok)
                Program.Log($"[farm] Job {entry.JobId} on '{entry.Printer}': the re-sent finished report did not reach the dashboard — it is queued in the outbox, not lost.");
            _farmActiveStore.Remove(entry.Printer);
            _lastFinishedByPrinter[entry.Printer] = (entry.JobId, DateTime.UtcNow);
        }
    }

    private async Task PollControlsAsync(CancellationToken ct)
    {
        var (controls, problem) = await _dashboard.PollFarmControlsAsync(ct);
        if (controls is null)
        {
            if (!string.IsNullOrWhiteSpace(problem))
                Program.Log($"[farm] Control poll failed: {problem}");
            return;
        }
        // PER-PRINTER COMMAND QUEUE (2026.1207.2213-per-printer-command-queue, Marlena's rule
        // Dec 7, 2026 22:02 EST): the system must queue
        // requests that have to wait for each other, never
        // silently drop one. Within one poll tick the bridge
        // used to run every control SEQUENTIALLY in a single
        // foreach, so a slow command to one printer delayed
        // a command to a different printer in the same tick
        // (and, at the poll cadence, a slow first command
        // could push a second printer's command to the next
        // tick entirely). Now the tick groups the controls
        // by their RESOLVED printer — serial first, then
        // name, then IP, the same identity order
        // ResolveControlAdapter uses — and runs ONE task per
        // printer group, awaiting all groups. Same-printer
        // commands still serialize IN ORDER inside their
        // group; different-printer commands proceed in
        // parallel and are never blocked by each other.
        // Machine-level commands (install_slicers, scan_now)
        // keep their existing handling below: background
        // tasks, before adapter resolution, unchanged.
        // Controls naming no printer this bridge serves are
        // still logged AND reported as failed right here
        // (no printer I/O, so nothing waits on them).
        // 2026.1212.1527: cancel first, whatever the queue
        // order; it clears queued auto/stale resets in the
        // same batch (set at/before the cancel, or auto
        // source). While OFF is known, auto resets are
        // acked-ignored, never executed.
        var cancel = controls.FirstOrDefault(c => string.Equals(c.Command.Trim(), "cancel_reset_ladder", StringComparison.OrdinalIgnoreCase));
        if (cancel is not null)
        {
            var (pend0, states0) = ResetLadderState.ClearAll(cancel.SetUnix, ResetLadderState.CancelledSeq);
            var msg0 = $"Reset ladder cancelled {DateTime.UtcNow:HH:mm:ss} UTC: auto-reset OFF — cleared {pend0} pending escalation(s) + {states0} reset state(s), no ladder step will fire; dispatch resumes";
            Program.Log($"[reset] {msg0}");
            await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), cancel), cancel.Command, true, msg0, ct, cancel.ControlId);
            var kept = new List<FarmControl>();
            foreach (var c in controls)
            {
                var cc = c.Command.Trim().ToLowerInvariant();
                if (cc == "cancel_reset_ladder") continue;
                if ((cc == "drop_all_reset" || cc == "restart_bridge")
                    && (string.Equals(c.ResetSource, "auto_reset", StringComparison.OrdinalIgnoreCase)
                        || (c.ResetReason ?? "").StartsWith("auto:", StringComparison.OrdinalIgnoreCase)
                        || !(string.Equals(c.ResetSource, "manual_explicit", StringComparison.OrdinalIgnoreCase)
                             && ResetLadderState.IsFreshManual(c.ControlSeq, c.SetUnix))
                           && (cancel.SetUnix > 0 && c.SetUnix <= cancel.SetUnix
                               || (c.ControlSeq > 0 && ResetLadderState.CancelledSeq > 0 && c.ControlSeq <= ResetLadderState.CancelledSeq))))
                {
                    Program.Log($"[reset] Queued {cc} ignored — auto-reset OFF cancel clears queued resets (source '{c.ResetSource}', set_unix {c.SetUnix}).");
                    await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), c), c.Command, true,
                        "Ignored: auto-reset OFF — queued reset cleared by cancel_reset_ladder; no ladder step will fire.", ct, c.ControlId);
                    continue;
                }
                kept.Add(c);
            }
            controls = kept;
        }
        else if (ResetLadderState.AutoResetOff)
        {
            var kept = new List<FarmControl>();
            foreach (var c in controls)
            {
                var cc = c.Command.Trim().ToLowerInvariant();
                if ((cc == "drop_all_reset" || cc == "restart_bridge")
                    && (string.Equals(c.ResetSource, "auto_reset", StringComparison.OrdinalIgnoreCase)
                        || (c.ResetReason ?? "").StartsWith("auto:", StringComparison.OrdinalIgnoreCase)
                        || !(string.Equals(c.ResetSource, "manual_explicit", StringComparison.OrdinalIgnoreCase)
                             && ResetLadderState.IsFreshManual(c.ControlSeq, c.SetUnix))
                           && (ResetLadderState.CancelledAtUnix > 0 && c.SetUnix <= ResetLadderState.CancelledAtUnix
                               || (c.ControlSeq > 0 && ResetLadderState.CancelledSeq > 0 && c.ControlSeq <= ResetLadderState.CancelledSeq))))
                {
                    Program.Log($"[reset] Queued {cc} ignored — auto-reset OFF is known on this bridge (source '{c.ResetSource}', set_unix {c.SetUnix}).");
                    await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), c), c.Command, true,
                        "Ignored: auto-reset OFF — automatic resets (incl. stale heartbeat) are blocked; no ladder step will fire.", ct, c.ControlId);
                    continue;
                }
                kept.Add(c);
            }
            controls = kept;
        }
        var groups = new Dictionary<IPrinterAdapter, List<(FarmControl Control, bool ByIdentity)>>();
        foreach (var control in controls)
        {
            var command = control.Command.Trim().ToLowerInvariant();
            if (command == "install_slicers")
            {
                // INSTALL SLICERS (2026.1203.1790-install-
                // slicers, contract §F.1): machine-level,
                // no printer — handled BEFORE adapter
                // resolution (there is no printer to resolve
                // for a slicer install, and an intent naming
                // no printer must still run). Runs on a
                // background task so a large download never
                // stalls the poll loop; the task reports the
                // per-slicer outcome when it finishes.
                HandleInstallSlicersControl(control);
                continue;
            }
            if (command == "cancel_reset_ladder")
            {
                // 2026.1212.1503: auto-reset OFF cancels the
                // persisted ladder immediately, all printers.
                var (pend, states) = ResetLadderState.ClearAll(control.SetUnix, ResetLadderState.CancelledSeq);
                var msg = $"Reset ladder cancelled {DateTime.UtcNow:HH:mm:ss} UTC: auto-reset OFF — cleared {pend} pending escalation(s) + {states} reset state(s), no ladder step will fire; dispatch resumes";
                Program.Log($"[reset] {msg}");
                await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), control), control.Command, true, msg, ct, control.ControlId);
                continue;
            }
            if (command == "restart_bridge")
            {
                // RESTART BRIDGE (2026.1212.1101): machine-level,
                // separate scope from printer reset. Ack first,
                // then detached schtasks End+Run of the bridge
                // task (Admin context preserved by the task).
                await HandleRestartBridgeControlAsync(control, ct);
                continue;
            }
            if (command == "drop_all_reset"
                && (string.Equals(control.ResetScope, "all", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(control.PrinterName)))
            {
                await HandleDropAllResetAsync(control, null, ct);
                continue;
            }
            if (command == "scan_now")
            {
                // NETWORK DISCOVERY (2026.1207.1648, §F.18):
                // machine-level, no printer — handled BEFORE
                // adapter resolution, like install_slicers.
                // Runs on a background task so the ~10 s scan
                // never stalls the poll loop; the task reports
                // the control outcome when the scan finishes,
                // and the discovery findings travel on their
                // own report (farm/printer-discovery).
                HandleScanNowControl(control);
                continue;
            }

            // 2026.1122.1760-heater-real-state, extended
            // 2026.1206.1811-serial-matching: resolve by
            // SERIAL first (the dashboard's serial-key for
            // the printer), then by NAME (the farm list),
            // IP only as a fallback — and the legacy
            // `lights` branch below refuses an IP-only
            // match (see ResolveControlAdapter). A serial
            // match counts as identity exactly like a name
            // match. Every other command keeps the
            // fallback, unchanged.
            var (adapter, byIdentity) = ResolveControlAdapter(_printers, control.PrinterName, control.PrinterIp, control.PrinterSerial);
            if (adapter is null)
            {
                // 2026.1213.2044-debug-dedupe-slice-quarantine:
                // machine-level controls name no printer by
                // design — route them to their handlers, never
                // fail them as 'no matching printer' with an
                // empty printer name (restart_bridge () bug).
                if (command is "restart_bridge" or "drop_all_reset" or "scan_now" or "install_slicers" or "cancel_reset_ladder")
                {
                    Program.Log($"[farm] Machine-level control '{control.Command}' reached adapter resolution; routing to its machine handler (no printer needed).");
                    if (command == "restart_bridge") await HandleRestartBridgeControlAsync(control, ct);
                    else if (command == "drop_all_reset") await HandleDropAllResetAsync(control, null, ct);
                    else if (command == "scan_now") HandleScanNowControl(control);
                    else if (command == "install_slicers") HandleInstallSlicersControl(control);
                    else await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), control), control.Command, true,
                        "Ignored: cancel_reset_ladder already applied.", ct, control.ControlId);
                    continue;
                }
                Program.Log($"[farm] Control '{control.Command}' for '{control.PrinterName}' / {control.PrinterIp} has no matching printer on this bridge. No substitution; reported as failed.");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, "No matching printer configured on this bridge.", ct, control.ControlId);
                continue;
            }
            if (!groups.TryGetValue(adapter, out var group))
            {
                group = new List<(FarmControl Control, bool ByIdentity)>();
                groups[adapter] = group;
            }
            group.Add((control, byIdentity));
        }
        // One task per printer; each task runs its printer's
        // commands in poll order (see ExecuteControlGroupAsync).
        // Task.WhenAll waits for every group even if one faults
        // — but a group never faults out: a control that throws
        // unexpectedly is caught per control inside the group
        // runner, logged, and reported as failed, so one
        // printer's bad command can never swallow another
        // printer's commands or abort the tick.
        await Task.WhenAll(groups.Select(g => ExecuteControlGroupAsync(g.Key, g.Value, ct)));
    }

    /// <summary>PER-PRINTER COMMAND QUEUE (2026.1207.2213-per-printer-command-queue):
    /// run ONE printer's controls from a single poll tick,
    /// IN POLL ORDER, sequentially. A control that throws
    /// unexpectedly (the Exec helpers return (ok, reason)
    /// tuples and are not expected to throw) is logged AND
    /// reported as failed with the reason, and the group's
    /// remaining controls still run — a failure is never
    /// silent and never stops the queue behind it.
    /// Cancellation still propagates: a cancelled tick
    /// aborts the group at once.</summary>
    private async Task ExecuteControlGroupAsync(IPrinterAdapter adapter, List<(FarmControl Control, bool ByIdentity)> controls, CancellationToken ct)
    {
        foreach (var (control, byIdentity) in controls)
        {
            try
            {
                await ExecuteControlAsync(control, adapter, byIdentity, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Program.Log($"[farm] Control '{control.Command}' for '{adapter.Name}' failed unexpectedly: {ex.Message}");
                try
                {
                    await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, $"Control failed unexpectedly: {ex.Message}", ct, control.ControlId);
                }
                catch (Exception reportEx)
                {
                    Program.Log($"[farm] Control report for '{control.Command}' to {adapter.Name} also failed: {reportEx.Message}");
                }
            }
        }
    }

    /// <summary>PER-PRINTER COMMAND QUEUE (2026.1207.2213-per-printer-command-queue):
    /// execute ONE printer-bound control from a poll tick.
    /// This is the body PollControlsAsync used to run inline
    /// in a single sequential foreach, moved verbatim except
    /// that each branch now `return`s instead of
    /// `continue`ing the loop, and adapter resolution (plus
    /// the no-matching-printer refusal) now happens in
    /// PollControlsAsync before grouping. Every branch keeps
    /// its logging, its live-state gates, its refusal paths,
    /// and its per-command ReportControlAsync with ok/detail
    /// — the wire (CONTRACT.md §F.1) is unchanged.</summary>
    private async Task ExecuteControlAsync(FarmControl control, IPrinterAdapter adapter, bool byIdentity, CancellationToken ct)
    {
        var command = control.Command.Trim().ToLowerInvariant();
        // CALIBRATION GUARD (2026.1207-calibration-
        // controls): while a calibration run this bridge
        // started is in flight on this printer, NO other
        // control runs on it — the printer reports
        // "idle" during a run on both brands, so the
        // live-state gates alone would let a load / home
        // / temp control collide with the moving toolhead
        // and hot bed. Emergency stop is the one
        // exception: it has no state gate by design (a
        // hung controller is exactly when it is needed).
        if (IsCalibrating(adapter.Name) && command != "emergency_stop")
        {
            var calReason = command == "calibrate"
                ? $"Calibration refused: printer '{adapter.Name}' is already calibrating."
                : $"Control '{command}' refused: printer '{adapter.Name}' is calibrating — wait for the run to finish.";
            Program.Log($"[farm] Control '{control.Command}' for {adapter.Name} not executed: {calReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, calReason, ct, control.ControlId);
            return;
        }
        if (command == "drop_all_reset")
        {
            await HandleDropAllResetAsync(control, adapter, ct);
            return;
        }
        if (command == "lights")
        {
            // LEGACY LIGHTS FARM-LIST CHECK
            // (2026.1122.1760-heater-real-state, extended
            // 2026.1206.1811-serial-matching): `lights`
            // is the oldest control and the only one that
            // ever resolved by IP alone — an intent naming
            // a printer that is NOT in this bridge's farm
            // list would still fire when its IP happened
            // to match a configured printer. Every newer
            // command refuses an unknown printer, and
            // `lights` now does the same: the printer
            // must resolve BY NAME or BY SERIAL. A stale
            // dashboard name (or an empty one) with no
            // matching serial is refused with a reason,
            // never executed on the IP match.
            if (!byIdentity)
            {
                var unknownName = $"Lights refused: printer '{control.PrinterName}' is not in this bridge's farm list — the IP alone does not identify a farm printer.";
                Program.Log($"[farm] Control 'lights' for '{control.PrinterName}' / {control.PrinterIp} not executed: {unknownName}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, unknownName, ct, control.ControlId);
                return;
            }
            var (ledOk, ledReason, ledDetail) = adapter switch
            {
                SnapmakerAdapter snap => await ExecLightsAsync(snap, ct),
                BambuAdapter bambu => await ExecBambuLightsAsync(bambu, ct),
                _ => (false, $"Light control is not supported for printer type '{adapter.Type}'.", ""),
            };
            if (ledOk)
                _lightStates[adapter.Name] = "on";
            Program.Log(ledOk
                ? $"[farm] Lights ON sent to {adapter.Name}."
                : $"[farm] Lights ON to {adapter.Name} failed: {ledReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, ledOk,
                ledOk ? ledDetail : ledReason, ct, control.ControlId);
            return;
        }
        if (command == "reboot")
        {
            // REBOOT (2026.1105): remote printer restart, so
            // an errored printer can be cleared without
            // walking to it. Bambu via MQTT system reboot;
            // Snapmaker via Moonraker POST /machine/reboot;
            // generic adapters report not supported. The
            // live-state gate in ExecBambuRebootAsync /
            // ExecSnapmakerRebootAsync is the safety: only
            // idle/error proceed, so a stale dashboard page
            // cannot reboot a printer that has since started.
            var (rebootOk, rebootReason, rebootDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuRebootAsync(bambu, ct),
                SnapmakerAdapter snapmaker => await ExecSnapmakerRebootAsync(snapmaker, ct),
                _ => (false, $"Reboot is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(rebootOk
                ? $"[farm] Reboot sent to {adapter.Name}."
                : $"[farm] Reboot to {adapter.Name} failed: {rebootReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, rebootOk,
                rebootOk ? rebootDetail : rebootReason, ct, control.ControlId);
            return;
        }
        if (command == "firmware_push")
        {
            // FIRMWARE PUSH (2026.1206.1809-firmware-push,
            // CONTRACT.md §V): U1-on-Paxx only — a Bambu or
            // generic printer is refused at once (Bambu is
            // OTA-managed; there is no remote push for it).
            // Runs on a background task: a push takes
            // minutes (download + install + reboot + version
            // verify) and must never stall the poll loop.
            // The service owns the gates (idle, assigned
            // job, eligibility, bridge mid-update, already
            // running) and reports every transition itself.
            if (adapter is not SnapmakerAdapter snap)
            {
                const string notU1 = "Firmware push is only for a Snapmaker U1 running Paxx firmware — this printer is not a U1 (Bambu printers update through Bambu OTA).";
                Program.Log($"[farm] Control 'firmware_push' for '{adapter.Name}' not executed: {notU1}");
                await _dashboard.ReportFirmwareControlAsync(control.PrinterIp, "firmware_failed", false, notU1, control.RolloutId, ct, control.ControlId);
                return;
            }
            HandleFirmwarePushControl(control, snap);
            return;
        }
        if (command == "load_filament" || command == "unload_filament")
        {
            // LOAD / UNLOAD (2026.1119.0710-resume-filament,
            // corrected 2026.1122.1759-printer-controls,
            // CONTRACT.md §F.1): physical filament change
            // on an idle printer. Bambu via MQTT
            // ams_change_filament; Snapmaker via the native
            // AUTO_FEEDING EXTRUDER=<n> LOAD=1 / UNLOAD=1
            // (tray_index names the toolhead). The
            // live-state gate in the Exec helpers is the
            // safety: idle ONLY (not error — an errored
            // printer may have a jammed nozzle), so a stale
            // dashboard page cannot load a printer that
            // has since started. A load also needs a
            // material + color (the dashboard requires
            // them); an unload does not.
            var isLoad = command == "load_filament";
            if (isLoad && (string.IsNullOrWhiteSpace(control.Material) || string.IsNullOrWhiteSpace(control.Color)))
            {
                const string noMaterial = "Load refused: no material and color were supplied with the load request.";
                Program.Log($"[farm] Control 'load_filament' for {adapter.Name} not executed: {noMaterial}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, noMaterial, ct, control.ControlId);
                return;
            }
            var (loadOk, loadReason, loadDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuLoadUnloadAsync(bambu, isLoad, control, ct),
                SnapmakerAdapter snapmaker => await ExecSnapmakerLoadUnloadAsync(snapmaker, isLoad, control, ct),
                _ => (false, $"{(isLoad ? "Load" : "Unload")} is not supported for printer type '{adapter.Type}'.", ""),
            };
            var verb = isLoad ? "Load" : "Unload";
            Program.Log(loadOk
                ? $"[farm] {verb} filament sent to {adapter.Name} (tray {(control.TrayIndex?.ToString() ?? "default")}, {control.Material} {control.Color})."
                : $"[farm] {verb} filament to {adapter.Name} failed: {loadReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, loadOk,
                loadOk ? loadDetail : loadReason, ct, control.ControlId);
            return;
        }
        if (command == "ams_dry_start" || command == "ams_dry_stop")
        {
            // AMS DRYING (2026.1120.1758-ams-drying,
            // CONTRACT.md §F.1): heated-AMS drying on a
            // Bambu printer (AMS 2 Pro / AMS HT). Bambu
            // only — a Snapmaker or generic adapter
            // reports not supported, never executed. The
            // live-state gate in ExecBambuAmsDryAsync is
            // the safety: a start runs only on an idle
            // printer (heating the whole AMS chamber under
            // a running print risks softening the feeding
            // filament); a stop runs in any live state
            // (turning the heater OFF can never hurt a
            // print). A start also needs a material and a
            // loaded tray carrying it; a stop needs a
            // populated tray to name. Every outcome is
            // reported back so the dashboard can clear the
            // intent and show the result — nothing is
            // silently dropped.
            if (adapter is not BambuAdapter bambu)
            {
                const string notBambu = "AMS drying is only supported on Bambu printers with a heated AMS.";
                Program.Log($"[farm] Control '{command}' for {adapter.Name} not executed: {notBambu}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notBambu, ct, control.ControlId);
                return;
            }
            var isStart = command == "ams_dry_start";
            var (dryOk, dryReason, dryDetail) = await ExecBambuAmsDryAsync(bambu, isStart, control, ct);
            var dryVerb = isStart ? "Start AMS drying" : "Stop AMS drying";
            Program.Log(dryOk
                ? $"[farm] {dryVerb} sent to {adapter.Name}."
                : $"[farm] {dryVerb} to {adapter.Name} failed: {dryReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, dryOk,
                dryOk ? dryDetail : dryReason, ct, control.ControlId);
            return;
        }
        if (command == "lights_off")
        {
            // LIGHTS OFF (2026.1122.1759-printer-controls,
            // CONTRACT.md §F.1): the missing half of
            // lights. Bambu: ledctrl off + lights_report
            // verification (mirror of the ON path — a
            // publish the printer never confirms is
            // reported as failed). U1: SET_LED off; no
            // printer-reported LED state exists, so OFF
            // is "sent" and the next snapshot shows
            // whether the chamber is dark. Any state.
            var (offOk, offReason, offDetail) = adapter switch
            {
                SnapmakerAdapter snap => await ExecSnapmakerLightsOffAsync(snap, ct),
                BambuAdapter bambu => await ExecBambuLightsOffAsync(bambu, ct),
                _ => (false, $"Light control is not supported for printer type '{adapter.Type}'.", ""),
            };
            if (offOk)
                _lightStates[adapter.Name] = "off";
            Program.Log(offOk
                ? $"[farm] Lights OFF sent to {adapter.Name}."
                : $"[farm] Lights OFF to {adapter.Name} failed: {offReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, offOk,
                offOk ? offDetail : offReason, ct, control.ControlId);
            return;
        }
        if (command == "set_temp")
        {
            // TEMP SET (2026.1122.1759-printer-controls,
            // CONTRACT.md §F.1): heater + target_temp.
            // Bambu: gcode_line M104/M140/M141, clamped
            // 300/120/65 (chamber X2D only — the bridge
            // carries no model field, so that gate is
            // dashboard-side). U1: SET_HEATER_TEMPERATURE,
            // clamped to the heater's own max_temp from
            // configfile. Idle or printing. No-wait only.
            var (tempOk, tempReason, tempDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuTempAsync(bambu, control, ct),
                SnapmakerAdapter snap => await ExecSnapmakerTempAsync(snap, control, ct),
                _ => (false, $"Temperature set is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(tempOk
                ? $"[farm] Temp set sent to {adapter.Name} ({control.Heater} {control.TargetTemp}°C)."
                : $"[farm] Temp set to {adapter.Name} failed: {tempReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, tempOk,
                tempOk ? tempDetail : tempReason, ct, control.ControlId);
            return;
        }
        if (command == "set_fan")
        {
            // FAN SET (2026.1122.1759-printer-controls):
            // fan_percent 0–100, converted to 0–255 in
            // the bridge (M106 S / M107). Primary fan
            // only. Printing, or idle (test).
            var (fanOk, fanReason, fanDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuFanAsync(bambu, control, ct),
                SnapmakerAdapter snap => await ExecSnapmakerFanAsync(snap, control, ct),
                _ => (false, $"Fan set is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(fanOk
                ? $"[farm] Fan set sent to {adapter.Name} ({control.FanPercent}%)."
                : $"[farm] Fan set to {adapter.Name} failed: {fanReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, fanOk,
                fanOk ? fanDetail : fanReason, ct, control.ControlId);
            return;
        }
        if (command == "set_speed")
        {
            // SPEED (2026.1122.1759-printer-controls):
            // Bambu preset 1–4 (print_speed), U1 percent
            // 50–150 (M220 S, owner-approved clamp).
            // Printing only. Bambu has no verified speed
            // readback, so its report is "sent,
            // unconfirmed"; the U1 verifies against
            // gcode_move.speed_factor on the next tick.
            var (speedOk, speedReason, speedDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuSpeedAsync(bambu, control, ct),
                SnapmakerAdapter snap => await ExecSnapmakerSpeedAsync(snap, control, ct),
                _ => (false, $"Speed set is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(speedOk
                ? $"[farm] Speed set sent to {adapter.Name}."
                : $"[farm] Speed set to {adapter.Name} failed: {speedReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, speedOk,
                speedOk ? speedDetail : speedReason, ct, control.ControlId);
            return;
        }
        if (command == "set_flow")
        {
            // FLOW (2026.1122.1759-printer-controls, U1
            // only): flow_percent 50–150 (M221 S).
            // Printing only. Bambu reports not supported
            // — there is no verified Bambu flow command.
            if (adapter is not SnapmakerAdapter snapFlow)
            {
                const string notU1 = "Flow set is only supported on the U1 (M221).";
                Program.Log($"[farm] Control 'set_flow' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (flowOk, flowReason, flowDetail) = await ExecSnapmakerFlowAsync(snapFlow, control, ct);
            Program.Log(flowOk
                ? $"[farm] Flow set sent to {adapter.Name} ({control.FlowPercent}%)."
                : $"[farm] Flow set to {adapter.Name} failed: {flowReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, flowOk,
                flowOk ? flowDetail : flowReason, ct, control.ControlId);
            return;
        }
        if (command == "skip_object")
        {
            // SKIP OBJECT (2026.1122.1759-printer-controls,
            // Bambu only): obj_list from the plate.
            // Printing only.
            if (adapter is not BambuAdapter bambuSkip)
            {
                const string notBambu = "Skip object is only supported on Bambu printers (skip_objects).";
                Program.Log($"[farm] Control 'skip_object' for {adapter.Name} not executed: {notBambu}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notBambu, ct, control.ControlId);
                return;
            }
            var (skipOk, skipReason, skipDetail) = await ExecBambuSkipObjectAsync(bambuSkip, control, ct);
            Program.Log(skipOk
                ? $"[farm] Skip object sent to {adapter.Name}."
                : $"[farm] Skip object to {adapter.Name} failed: {skipReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, skipOk,
                skipOk ? skipDetail : skipReason, ct, control.ControlId);
            return;
        }
        if (command == "exclude_object")
        {
            // EXCLUDE OBJECT (2026.1122.1759-printer-
            // controls, U1 only): object_name from the
            // plate. Printing only; runs only when
            // [exclude_object] is configured (the
            // gcode-help probe decides).
            if (adapter is not SnapmakerAdapter snapEx)
            {
                const string notU1 = "Exclude object is only supported on the U1 (EXCLUDE_OBJECT).";
                Program.Log($"[farm] Control 'exclude_object' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (exOk, exReason, exDetail) = await ExecSnapmakerExcludeObjectAsync(snapEx, control, ct);
            Program.Log(exOk
                ? $"[farm] Exclude object sent to {adapter.Name}."
                : $"[farm] Exclude object to {adapter.Name} failed: {exReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, exOk,
                exOk ? exDetail : exReason, ct, control.ControlId);
            return;
        }
        if (command == "clear_error")
        {
            // CLEAR ERROR (2026.1122.1759-printer-controls,
            // Bambu only): clean_print_error. Error state
            // only. Clears the printer's error latch; it
            // does not clear the job's failed state and
            // does not restart a failed print.
            if (adapter is not BambuAdapter bambuErr)
            {
                const string notBambu = "Clear error is only supported on Bambu printers (clean_print_error).";
                Program.Log($"[farm] Control 'clear_error' for {adapter.Name} not executed: {notBambu}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notBambu, ct, control.ControlId);
                return;
            }
            var (errOk, errReason, errDetail) = await ExecBambuClearErrorAsync(bambuErr, ct);
            Program.Log(errOk
                ? $"[farm] Clear error sent to {adapter.Name}."
                : $"[farm] Clear error to {adapter.Name} failed: {errReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, errOk,
                errOk ? errDetail : errReason, ct, control.ControlId);
            return;
        }
        if (command == "calibrate")
        {
            // CALIBRATION (2026.1122.1759-printer-controls,
            // extended 2026.1207-calibration-controls):
            // Bambu (calibration_option bitmask 2 bed /
            // 4 vibration / 8 motor noise, null = full
            // run 14) AND U1 (bed mesh + input shaping,
            // both saved). Idle only — a calibration run
            // moves the toolhead and heats the bed. The
            // control report says ok when the printer
            // ACCEPTED / STARTED the run; completion is
            // observed by the background watcher and
            // reported on the status push (calibrating /
            // last_calibration_unix / calibration_error),
            // never claimed at send time.
            var (calOk, calReason, calDetail) = adapter switch
            {
                BambuAdapter bambuCal => await ExecBambuCalibrateAsync(bambuCal, control, ct),
                SnapmakerAdapter snapCal => await ExecSnapmakerCalibrateAsync(snapCal, ct),
                _ => (false, $"Calibration is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(calOk
                ? $"[farm] Calibration started on {adapter.Name}."
                : $"[farm] Calibration to {adapter.Name} failed: {calReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, calOk,
                calOk ? calDetail : calReason, ct, control.ControlId);
            return;
        }
        if (command == "emergency_stop")
        {
            // EMERGENCY STOP (2026.1122.1759-printer-
            // controls, U1 only): POST
            // /printer/emergency_stop — immediate, never
            // M112. The ONE control with no state gate:
            // a hung controller is exactly when it is
            // needed. It kills the print; the dashboard
            // marks the job failed from this report.
            // Bambu has no equivalent (stop/Cancel is
            // the abort) and reports not supported.
            if (adapter is not SnapmakerAdapter snapEstop)
            {
                const string notU1 = "Emergency stop is only supported on the U1. On a Bambu printer, Cancel (stop) is the abort.";
                Program.Log($"[farm] Control 'emergency_stop' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (estopOk, estopReason) = await snapEstop.EmergencyStopAsync(ct);
            var estopDetail = estopOk
                ? $"Emergency stop sent to {adapter.Name} — the print was killed. Treat the running job as failed (emergency stop)."
                : "";
            Program.Log(estopOk
                ? $"[farm] Emergency stop sent to {adapter.Name}."
                : $"[farm] Emergency stop to {adapter.Name} failed: {estopReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, estopOk,
                estopOk ? estopDetail : $"Emergency stop to {adapter.Name} failed: {estopReason}", ct, control.ControlId);
            return;
        }
        if (command == "restart" || command == "firmware_restart")
        {
            // RESTART / FIRMWARE RESTART
            // (2026.1122.1759-printer-controls, U1 only):
            // POST /printer/restart (Klippy only) or
            // /printer/firmware_restart (Klippy + MCUs).
            // Idle or error only.
            if (adapter is not SnapmakerAdapter snapRestart)
            {
                const string notU1 = "Restart is only supported on the U1. On a Bambu printer, Reboot is the restart.";
                Program.Log($"[farm] Control '{command}' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (restartOk, restartReason, restartDetail) = await ExecSnapmakerRestartAsync(snapRestart, command == "firmware_restart", ct);
            var restartVerb = command == "firmware_restart" ? "Firmware restart" : "Restart";
            Program.Log(restartOk
                ? $"[farm] {restartVerb} sent to {adapter.Name}."
                : $"[farm] {restartVerb} to {adapter.Name} failed: {restartReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, restartOk,
                restartOk ? restartDetail : restartReason, ct, control.ControlId);
            return;
        }
        if (command == "set_z_offset")
        {
            // Z OFFSET (2026.1122.1759-printer-controls,
            // U1 only): z_adjust ±0.2 mm per click
            // (SET_GCODE_OFFSET Z_ADJUST=… MOVE=1).
            // Printing only.
            if (adapter is not SnapmakerAdapter snapZ)
            {
                const string notU1 = "Z offset is only supported on the U1.";
                Program.Log($"[farm] Control 'set_z_offset' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (zOk, zReason, zDetail) = await ExecSnapmakerZOffsetAsync(snapZ, control, ct);
            Program.Log(zOk
                ? $"[farm] Z offset sent to {adapter.Name} ({control.ZAdjust} mm)."
                : $"[farm] Z offset to {adapter.Name} failed: {zReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, zOk,
                zOk ? zDetail : zReason, ct, control.ControlId);
            return;
        }
        if (command == "motors_off")
        {
            // MOTORS OFF (2026.1122.1759-printer-controls,
            // U1 only): M84. Idle only — turning the
            // steppers off under a print drops the
            // toolhead.
            if (adapter is not SnapmakerAdapter snapM)
            {
                const string notU1 = "Motors off is only supported on the U1 (M84).";
                Program.Log($"[farm] Control 'motors_off' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            var (mOk, mReason, mDetail) = await ExecSnapmakerMotorsOffAsync(snapM, ct);
            Program.Log(mOk
                ? $"[farm] Motors off sent to {adapter.Name}."
                : $"[farm] Motors off to {adapter.Name} failed: {mReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, mOk,
                mOk ? mDetail : mReason, ct, control.ControlId);
            return;
        }
        if (command == "set_filament_record")
        {
            // FILAMENT RECORD (2026.1122.1759-printer-
            // controls, U1 only, owner-approved Nov 22):
            // SET_PRINT_FILAMENT_CONFIG for tray 0–3.
            // Idle only, after a physical load the
            // operator confirms. Writes what the operator
            // says is loaded into the printer's own
            // record; the card shows "record set by
            // operator" until the next RFID read or print
            // overwrites it.
            if (adapter is not SnapmakerAdapter snapRec)
            {
                const string notU1 = "Set filament record is only supported on the U1.";
                Program.Log($"[farm] Control 'set_filament_record' for {adapter.Name} not executed: {notU1}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notU1, ct, control.ControlId);
                return;
            }
            if (string.IsNullOrWhiteSpace(control.Material) || string.IsNullOrWhiteSpace(control.Color))
            {
                const string noMaterial = "Filament record refused: no material and color were supplied with the record request.";
                Program.Log($"[farm] Control 'set_filament_record' for {adapter.Name} not executed: {noMaterial}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, noMaterial, ct, control.ControlId);
                return;
            }
            var (recOk, recReason, recDetail) = await ExecSnapmakerFilamentRecordAsync(snapRec, control, ct);
            Program.Log(recOk
                ? $"[farm] Filament record set on {adapter.Name} (tray {control.TrayIndex}, {control.Material} {control.Color})."
                : $"[farm] Filament record to {adapter.Name} failed: {recReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, recOk,
                recOk ? recDetail : recReason, ct, control.ControlId);
            return;
        }
        if (command == "raw_gcode")
        {
            // RAW G-CODE CONSOLE (2026.1123.1761-u1-raw-
            // gcode-nozzle-detect, CONTRACT.md §F.1): one
            // owner-typed G-code line. Both brands: Bambu
            // via MQTT gcode_line (the verified form the
            // typed temp/fan/home sends already use),
            // U1 via Moonraker POST /printer/gcode/script
            // (the verified form the typed SET_LED /
            // AUTO_FEEDING sends already use). The line
            // arrives as `gcode_line` on the control
            // record (dashboard half lands next build;
            // until then no intent can carry one, so
            // this branch can only refuse "no line").
            // Safety is ValidateRawGcode's: idle or
            // printing only, print-starting / motion-
            // into-a-print / over-max-temp / M112 / M999
            // refused with a plain reason, never
            // executed. Neither printer gives an
            // execution readback for a raw line, so a
            // send is reported honestly as "sent,
            // unconfirmed" — the next status push shows
            // the effect. It never touches a job's gates.
            var (rawOk, rawReason, rawDetail) = adapter switch
            {
                BambuAdapter bambu => await ExecBambuRawGcodeAsync(bambu, control, _config.HomePowerAllowed, ct),
                SnapmakerAdapter snap => await ExecSnapmakerRawGcodeAsync(snap, control, _config.HomePowerAllowed, ct),
                _ => (false, $"Raw G-code is not supported for printer type '{adapter.Type}'.", ""),
            };
            Program.Log(rawOk
                ? $"[farm] Raw G-code sent to {adapter.Name}."
                : $"[farm] Raw G-code to {adapter.Name} failed: {rawReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, rawOk,
                rawOk ? rawDetail : rawReason, ct, control.ControlId);
            return;
        }
        if (command == "set_filament")
        {
            // 2026.1202.1785-fleet-hub-parity (G2/G3):
            // set a Bambu AMS tray's filament — or the
            // external spool's — on the printer itself
            // (CONTRACT.md §F.1). `tray_index` 0–3 = the
            // AMS slot, 254 = the external spool. The
            // live slot is resolved from a FRESH status
            // read (never a stale or assumed tray): its
            // `ams_id` goes on the wire and its live
            // `tag_uid` feeds the RFID guard — an
            // RFID-tagged tray is refused by
            // SetFilamentAsync, in code, not just docs.
            // 2026.1202.1786-manual-filament-sync: a tray
            // the printer reports NOTHING for is still
            // settable when the printer is live and
            // reports the AMS unit that tray belongs to
            // (ResolveSetFilamentTray) — a generic spool
            // just swapped in, no RFID, no type/color
            // yet. Still refused: printer offline, no
            // live AMS unit for the tray, unknown
            // material, non-hex color — each with a plain
            // reason. Bambu only.
            if (adapter is not BambuAdapter bambuSet)
            {
                const string notBambu = "Set filament is only supported on Bambu printers (AMS / external spool).";
                Program.Log($"[farm] Control 'set_filament' for {adapter.Name} not executed: {notBambu}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notBambu, ct, control.ControlId);
                return;
            }
            if (control.TrayIndex is null || string.IsNullOrWhiteSpace(control.Material) || string.IsNullOrWhiteSpace(control.Color))
            {
                const string noArgs = "Set filament refused: the control needs a tray (tray_index 0–3, or 254 for the external spool), a material, and a hex color.";
                Program.Log($"[farm] Control 'set_filament' for {adapter.Name} not executed: {noArgs}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, noArgs, ct, control.ControlId);
                return;
            }
            var tray = control.TrayIndex.Value;
            (bool Ok, string Reason) setResult;
            if (tray == 254)
            {
                setResult = await bambuSet.SetExternalFilamentAsync(control.Material, control.Color, ct);
            }
            else if (tray is >= 0 and <= 3)
            {
                var liveSet = await bambuSet.GetStatusAsync(ct);
                var (trayOk, trayAmsId, trayTagUid, trayRefusal) = BambuAdapter.ResolveSetFilamentTray(liveSet, tray);
                if (!trayOk)
                {
                    var noTray = trayRefusal == "offline"
                        ? $"Set filament refused: tray {tray} is not reported live on '{adapter.Name}' right now — the printer may be offline or the tray empty. No tray was changed."
                        : $"Set filament refused: tray {tray} is not reported live on '{adapter.Name}' right now — the printer is live but reports no AMS unit for that tray. No tray was changed.";
                    Program.Log($"[farm] Control 'set_filament' for {adapter.Name} not executed: {noTray}");
                    await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, noTray, ct, control.ControlId);
                    return;
                }
                setResult = await bambuSet.SetFilamentAsync(trayAmsId, tray, tray, control.Material, control.Color, trayTagUid, ct);
            }
            else
            {
                var badTray = $"Set filament refused: tray_index {tray} is not a valid tray (0–3 for AMS slots, 254 for the external spool).";
                Program.Log($"[farm] Control 'set_filament' for {adapter.Name} not executed: {badTray}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, badTray, ct, control.ControlId);
                return;
            }
            Program.Log(setResult.Ok
                ? $"[farm] Filament set on {adapter.Name} (tray {tray}, {control.Material} {control.Color})."
                : $"[farm] Filament set on {adapter.Name} failed: {setResult.Reason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, setResult.Ok,
                setResult.Ok ? $"Filament set on {adapter.Name} (tray {tray}, {control.Material} {control.Color}) — sent; the next status push shows the new tray." : setResult.Reason, ct, control.ControlId);
            return;
        }
        if (command == "bed_clean")
        {
            // 2026.1202.1785-fleet-hub-parity (G11):
            // confirm the bed is clear after a print
            // (CONTRACT.md §F.1). Bambu only. The
            // adapter gates on a FRESH status read
            // (FINISHED or FAILED only) and reports the
            // printer's answer honestly; on success the
            // bed-confirm state becomes "confirmed" and
            // the next job's `bed-clean` hold clears.
            if (adapter is not BambuAdapter bambuClean)
            {
                const string notBambu = "Bed clean is only supported on Bambu printers.";
                Program.Log($"[farm] Control 'bed_clean' for {adapter.Name} not executed: {notBambu}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, notBambu, ct, control.ControlId);
                return;
            }
            var (cleanOk, cleanReason) = await bambuClean.BedCleanAsync(ct);
            Program.Log(cleanOk
                ? $"[farm] Bed clean confirmed on {adapter.Name}."
                : $"[farm] Bed clean on {adapter.Name} failed: {cleanReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, cleanOk,
                cleanOk ? $"Bed confirmed clear on {adapter.Name}." : cleanReason, ct, control.ControlId);
            return;
        }
        if (command == "home" || command == "power")
        {
            if (!_config.HomePowerAllowed)
            {
                // A7 was APPROVED Nov 22, 2026 19:58 EST
                // and the flag defaults ON from
                // 2026.1122.1759 — reaching this branch
                // means the stored bridge config on this
                // machine still carries
                // home_power_allowed:false (a stored false
                // wins over the default), so the deploy
                // must flip it. This is a gate, not a
                // missing feature.
                var gated = $"{char.ToUpper(command[0]) + command[1..]} execution is gated: this bridge's stored config has home_power_allowed off (owner A7 was approved Nov 22 — flip the stored flag on this machine). This is a gate, not a missing feature.";
                Program.Log($"[farm] Control '{command}' for {adapter.Name} not executed: {gated}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, gated, ct, control.ControlId);
                return;
            }
            if (command == "power")
            {
                const string noPower = "Power has no verified execution path on any brand: powering a printer needs a smart-plug decision that has not been made. Not executed.";
                Program.Log($"[farm] Control 'power' for {adapter.Name} not executed: {noPower}");
                await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, noPower, ct, control.ControlId);
                return;
            }
            // Home, flag on: verified paths only.
            var (homeOk, homeReason) = adapter switch
            {
                SnapmakerAdapter snap => await snap.HomeAsync(ct),
                BambuAdapter bambu => await bambu.HomeAsync(ct),
                _ => (false, $"Home is not supported for printer type '{adapter.Type}'."),
            };
            Program.Log(homeOk
                ? $"[farm] Home sent to {adapter.Name}."
                : $"[farm] Home to {adapter.Name} failed: {homeReason}");
            await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, homeOk,
                homeOk ? $"Home command sent to {adapter.Name}." : homeReason, ct, control.ControlId);
            return;
        }
        var detail = $"Unknown control command '{control.Command}' — never executed.";
        Program.Log($"[farm] Control '{control.Command}' for {adapter.Name} not executed: {detail}");
        await _dashboard.ReportControlAsync(AckIp(adapter, control), control.Command, false, detail, ct, control.ControlId);
    }

    /// <summary>INSTALL SLICERS (2026.1203.1790-install-
    /// slicers, contract §F.1): start the install for one
    /// `install_slicers` control intent, or log that one
    /// is already running. Fire-and-forget by design: the
    /// download + install of three slicers can take
    /// minutes, and the poll loop must keep starting jobs
    /// while it runs. The background task reports the
    /// per-slicer outcome through the control-report path
    /// when it finishes, which is what clears the intent
    /// on the dashboard — nothing is reported until the
    /// install is done, so the dashboard never shows
    /// "installed" for a slicer still downloading.</summary>
    private void HandleInstallSlicersControl(FarmControl control)
    {
        lock (_installSlicersGate)
        {
            if (_installSlicersTask is { IsCompleted: false })
            {
                Program.Log("[farm] Install Slicers is already running; the new intent waits for the running install to report.");
                return;
            }
            _installSlicersTask = RunInstallSlicersAndReportAsync(control);
        }
    }

    /// <summary>NETWORK DISCOVERY (2026.1207.1648, §F.18):
    /// run a scan_now intent on a background task. A scan
    /// already running swallows the new intent (the running
    /// scan's completion reports it). The scan reports its
    /// findings to farm/printer-discovery (the dashboard
    /// adds discovered printers) and the control outcome to
    /// farm/controls/report (done when the scan ran, failed
    /// when it could not). A scan NEVER interrupts a running
    /// print: the scan only probes ports/SSDP and never
    /// touches a printer's MQTT session.</summary>
    private void HandleScanNowControl(FarmControl control)
    {
        if (_scanNowRunning)
        {
            Program.Log("[farm] A network scan is already running; the new scan_now intent waits for it.");
            return;
        }
        _scanNowRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var discovery = NetworkDiscovery;
                if (discovery is null)
                {
                    Program.Log("[farm] scan_now failed: network discovery is not available on this bridge.");
                    await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, false, "network discovery is not available on this bridge", CancellationToken.None, control.ControlId);
                    return;
                }
                var (scanResult, throttled) = await discovery.ScanNowAsync(CancellationToken.None);
                if (throttled is not null)
                {
                    Program.Log($"[farm] scan_now not run: {throttled}");
                    await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, false, throttled, CancellationToken.None, control.ControlId);
                    return;
                }
                if (scanResult is null)
                {
                    await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, false, "scan did not run", CancellationToken.None, control.ControlId);
                    return;
                }
                if (scanResult.Discovered.Count > 0)
                    Program.Log($"[farm] Scan now finished: {scanResult.Discovered.Count} printer(s) found on {string.Join(", ", scanResult.Subnets)}.");
                else
                    Program.Log("[farm] Scan now finished: no new printers found.");
                await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, true,
                    scanResult.Discovered.Count == 0
                        ? "scan finished — no new printers found"
                        : $"scan finished — {scanResult.Discovered.Count} new printer(s) found", CancellationToken.None, control.ControlId);
            }
            catch (OperationCanceledException)
            {
                await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, false, "scan was cancelled", CancellationToken.None, control.ControlId);
            }
            catch (Exception ex)
            {
                Program.Log($"[farm] scan_now failed: {ex.Message}");
                await _dashboard.ReportControlAsync(control.PrinterIp, control.Command, false, $"scan failed: {ex.Message}", CancellationToken.None, control.ControlId);
            }
            finally
            {
                _scanNowRunning = false;
            }
        });
    }

    /// <summary>BED-STILL-OCCUPIED NUDGE (2026.1207.1648,
    /// §F.26): when a finished print has sat on the bed for
    /// 30 minutes, report ONE "bed_occupied" alert (printer
    /// + job + finished-at). Called from the poll loop after
    /// the bed re-check. Once per finished print — a nudge
    /// that fired is recorded and never repeats. A restart
    /// resets the clock (only finishes seen this run nudge);
    /// the dashboard also knows the finish time from the job
    /// record and may nudge itself. Never throws.</summary>
    private async Task CheckBedOccupiedNudgeAsync(CancellationToken ct)
    {
        try
        {
            foreach (var (printerName, finished) in _lastFinishedByPrinter.ToList())
            {
                var key = printerName + "|" + finished.FinishedUtc.Ticks;
                if (_bedNudged.Contains(key)) continue;
                if (_bedNudgeFailedAt.TryGetValue(key, out var failedAt) &&
                    DateTime.UtcNow - failedAt < TimeSpan.FromMinutes(10)) continue;
                if (DateTime.UtcNow - finished.FinishedUtc < TimeSpan.FromMinutes(30)) continue;
                var status = _printers.All.FirstOrDefault(a =>
                    string.Equals(a.Name, printerName, StringComparison.OrdinalIgnoreCase));
                var serial = status?.SerialKey ?? "";
                var type = status?.Type ?? "";
                var alert = new PrinterAlert(serial, printerName, type, "bed_occupied",
                    new DateTimeOffset(finished.FinishedUtc).ToUnixTimeSeconds(),
                    (int)(DateTime.UtcNow - finished.FinishedUtc).TotalMinutes,
                    finished.JobId);
                if (!await _dashboard.ReportPrinterAlertAsync(alert, ct))
                {
                    _bedNudgeFailedAt[key] = DateTime.UtcNow;
                    Program.Log($"[farm] Bed-occupied nudge for '{printerName}' could not be delivered (dashboard endpoint not implemented yet, or unreachable); it will be retried within 10 minutes.");
                }
                else
                {
                    _bedNudged.Add(key);
                    Program.Log($"[farm] Bed still occupied: '{finished.JobId}' finished on '{printerName}' {alert.SilenceMinutes} minutes ago.");
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[farm] Bed-occupied nudge check failed ({ex.Message}); skipped this tick.");
        }
    }

    /// <summary>FIRMWARE PUSH (2026.1206.1809-firmware-push,
    /// CONTRACT.md §V): start one push on a background task
    /// (a push takes minutes: download + install + reboot +
    /// version verify). 45-minute bound: the download (25-min
    /// curl cap on the SSH path) + install + 10-min reboot
    /// poll. The service never throws — every failure is a
    /// firmware_failed report — and the wrapper catch is
    /// belt-and-braces so a push can never fault the poller.
    /// The profile defaults to extended; the channel and
    /// rollout id ride along for the report detail only.</summary>
    private void HandleFirmwarePushControl(FarmControl control, SnapmakerAdapter snap)
    {
        var request = new FirmwarePushRequest(
            control.PrinterIp, control.PrinterName,
            control.FirmwareUrl, control.FirmwareVersion, control.FirmwareSha256,
            control.FirmwareSize,
            string.IsNullOrWhiteSpace(control.FirmwareProfile) ? "extended" : control.FirmwareProfile.Trim().ToLowerInvariant(),
            control.FirmwareChannel ?? "",
            control.RolloutId ?? "",
            // 2026.1206.1810-firmware-compat-gate — the
            // target model, re-verified by the service
            // against the file name at execution.
            control.FirmwareModel ?? "",
            control.ControlId);
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        _ = Task.Run(async () =>
        {
            try
            {
                await _firmwarePush.ExecutePushAsync(request, snap, cts.Token);
            }
            catch (Exception ex)
            {
                Program.Log($"[farm] Firmware push task for '{snap.Name}' failed unexpectedly: {ex.Message}");
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    /// <summary>INSTALL SLICERS (2026.1203.1790): run the
    /// install, then report one line per slicer through
    /// the control-report path. Runs on
    /// CancellationToken.None, not the poll token: the
    /// install is a machine operation, and a worker
    /// restart mid-download must not kill it halfway
    /// through an NSIS install (the installer itself is
    /// a child process either way; the bridge just stops
    /// reporting if it exits first). Catches everything:
    /// an install failure is a failed control-report,
    /// never a poller fault. The report needs a
    /// printer_ip (the dashboard 400s without one), so
    /// the intent's IP is used first, else the first
    /// configured printer's live-or-configured IP — the
    /// install is recorded against the machine's first
    /// printer. With no printer at all on this bridge,
    /// the outcome goes to the error report only.</summary>
    private async Task RunInstallSlicersAndReportAsync(FarmControl control)
    {
        try
        {
            Program.Log("[farm] Install Slicers started (dashboard control).");
            var results = await SlicerInstaller.InstallSlicersAsync(_errors, CancellationToken.None);
            var allOk = results.All(r => r.Outcome != "failed");
            var detail = string.Join(Environment.NewLine,
                results.Select(r => $"{r.Slicer}: {r.Outcome.Replace('_', ' ')} — {r.Detail}"));
            Program.Log(allOk
                ? $"[farm] Install Slicers finished: {string.Join("; ", results.Select(r => $"{r.Slicer} {r.Outcome}"))}."
                : $"[farm] Install Slicers finished with failures: {string.Join("; ", results.Select(r => $"{r.Slicer} {r.Outcome}"))}.");
            var reportIp = (control.PrinterIp ?? "").Trim();
            if (reportIp.Length == 0)
            {
                var first = _printers.All.FirstOrDefault();
                reportIp = (first?.LiveIp ?? first?.Ip ?? "").Trim();
            }
            if (reportIp.Length == 0)
            {
                Program.Log("[farm] Install Slicers: no printer IP to report against (this bridge has no printers configured) — the per-slicer outcome is in the log and the error report only.");
                await _errors.ReportAsync("install_failed", "error", "install",
                    "Install Slicers finished but could not be reported: no printer IP to report against.",
                    detail, "", "", CancellationToken.None);
                return;
            }
            var reported = await _dashboard.ReportControlAsync(
                reportIp, "install_slicers", allOk, detail, CancellationToken.None, control.ControlId);
            if (!reported)
                Program.Log("[farm] Install Slicers: the control-report did not reach the dashboard; the intent stays pending and the install will be re-reported on the next install run. The per-slicer outcome is in the log.");
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Install Slicers failed unexpectedly ({ex.Message}); reported as an error, never as a poller fault.");
            try
            {
                await _errors.ReportAsync("install_failed", "error", "install",
                    "Install Slicers failed unexpectedly.", ex.Message, "", "", CancellationToken.None);
            }
            catch { /* error reporting must never crash the poller */ }
        }
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecLightsAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        var (ok, reason) = await snap.SetCavityLedAsync(true, ct);
        return ok
            ? (true, "", "U1 cavity LED turned on (sent — Moonraker reports no LED state, so the next snapshot shows whether the chamber is lit).")
            : (false, $"U1 cavity LED call failed: {reason}", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuLightsAsync(BambuAdapter bambu, CancellationToken ct)
    {
        // GATE-LIGHT BUILD (2026.1105): "on" is claimed only
        // when the printer confirms it in lights_report. A
        // publish the printer never confirms is reported as
        // failed — the control stays pending for retry
        // instead of the dashboard showing Light: On for a
        // light that never turned on.
        var (verified, observed, reason) = await bambu.VerifyChamberLightOnAsync(ct);
        return verified
            ? (true, "", "Chamber light turned on (Bambu ledctrl, printer-confirmed in lights_report).")
            : (false, $"Chamber light not confirmed on: {reason} (last printer-reported mode: '{observed}').", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuRebootAsync(BambuAdapter bambu, CancellationToken ct)
    {
        // Safety: read the LIVE state at execution time and
        // proceed only for idle/error. The dashboard disables
        // the Reboot button while printing/paused, but the page
        // can be stale, so the bridge is the final gate. A
        // printing/paused printer is refused (rebooting kills
        // the print); offline/unknown is refused too (the state
        // cannot be confirmed, and the publish would fail
        // anyway). Error is the target case: an errored printer
        // is idle for practical purposes and the reboot is what
        // clears it.
        var live = await bambu.GetStatusAsync(ct);
        var state = (live.State ?? "").Trim().ToLowerInvariant();
        if (state is "printing" or "paused")
            return (false, $"Reboot refused: printer '{bambu.Name}' is {state} — rebooting would stop the print.", "");
        if (state is not ("idle" or "error"))
            return (false, $"Reboot refused: printer '{bambu.Name}' is {state} — the reboot is only sent when the live state is idle or error, so the printer is not rebooted on an unconfirmed state.", "");
        var (ok, reason) = await bambu.RebootAsync(ct);
        return ok
            ? (true, "", $"Reboot command sent to {bambu.Name} (was {state}). The printer restarts and its MQTT connection drops; allow ~30-60 s before treating it as down. The bridge will report its state on the next poll.")
            : (false, $"Reboot command to {bambu.Name} failed: {reason}", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerRebootAsync(SnapmakerAdapter snapmaker, CancellationToken ct)
    {
        // Safety: read the LIVE state at execution time and
        // proceed only for idle/error — the same gate as
        // ExecBambuRebootAsync. The dashboard disables the
        // Reboot button while printing/paused, but the page
        // can be stale, so the bridge is the final gate. A
        // printing/paused printer is refused (rebooting kills
        // the print); offline/unknown is refused too (the state
        // cannot be confirmed, and the POST would fail
        // anyway). Error is the target case: an errored printer
        // is idle for practical purposes and the reboot is what
        // clears it.
        var live = await snapmaker.GetStatusAsync(ct);
        var state = (live.State ?? "").Trim().ToLowerInvariant();
        if (state is "printing" or "paused")
            return (false, $"Reboot refused: printer '{snapmaker.Name}' is {state} — rebooting would stop the print.", "");
        if (state is not ("idle" or "error"))
            return (false, $"Reboot refused: printer '{snapmaker.Name}' is {state} — the reboot is only sent when the live state is idle or error, so the printer is not rebooted on an unconfirmed state.", "");
        var (ok, reason) = await snapmaker.RebootAsync(ct);
        return ok
            ? (true, "", $"Reboot command sent to {snapmaker.Name} (was {state}). The printer's host restarts and Moonraker goes down; allow ~60-90 s before treating it as down. The bridge will report its state on the next poll.")
            : (false, $"Reboot command to {snapmaker.Name} failed: {reason}", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuLoadUnloadAsync(BambuAdapter bambu, bool isLoad, FarmControl control, CancellationToken ct)
    {
        // LOAD / UNLOAD (2026.1119.0710-resume-filament,
        // CONTRACT.md §F.1): read the LIVE state at execution
        // time and proceed only for idle — the same gate shape
        // as ExecBambuRebootAsync, stricter: an errored
        // printer is refused too (a jammed nozzle must not be
        // loaded into). The dashboard disables load/unload
        // while printing/paused, but the page can be stale,
        // so the bridge is the final gate.
        var live = await bambu.GetStatusAsync(ct);
        var state = (live.State ?? "").Trim().ToLowerInvariant();
        var verb = isLoad ? "Load" : "Unload";
        if (state != "idle")
            return (false, $"{verb} refused: printer '{bambu.Name}' is {state} — filament is only changed on an idle printer.", "");
        var (ok, reason) = isLoad
            ? await bambu.LoadFilamentAsync(control.TrayIndex, control.Material, control.Color, ct)
            : await bambu.UnloadFilamentAsync(control.TrayIndex, control.Material, ct);
        return ok
            ? (true, "", $"{verb} command sent to {bambu.Name} (tray {(control.TrayIndex?.ToString() ?? "default")}, {control.Material} {control.Color}). The printer runs the change; the bridge reports its AMS state on the next poll.")
            : (false, $"{verb} command to {bambu.Name} failed: {reason}", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuAmsDryAsync(BambuAdapter bambu, bool isStart, FarmControl control, CancellationToken ct)
    {
        // AMS DRYING (2026.1120.1758-ams-drying,
        // CONTRACT.md §F.1): a start needs a material (the
        // dashboard requires it) and a duration inside
        // 1-24 h (12 when the record carries none or an
        // out-of-range value — an older dashboard record
        // deserializes DryDurationHours as 0). A stop
        // carries no payload. The per-unit gate and the
        // live tray resolution live in the adapter methods
        // (2026.1204.1797: DryStartGate refuses only when
        // the print feeds from the target unit; DryAmsId
        // names that unit, null = the bridge picks by
        // material alone); this helper only validates the
        // record and shapes the dashboard-facing detail.
        if (isStart)
        {
            if (string.IsNullOrWhiteSpace(control.DryMaterial))
            {
                const string noMaterial = "Drying refused: no material was supplied with the dry request.";
                Program.Log($"[farm] Control 'ams_dry_start' for {bambu.Name} not executed: {noMaterial}");
                return (false, noMaterial, "");
            }
            var hours = control.DryDurationHours is >= 1 and <= 24 ? control.DryDurationHours : 12;
            var (ok, reason) = await bambu.StartAmsDryingAsync(control.DryMaterial, hours, control.DryRotate, control.DryAmsId, ct);
            return ok
                ? (true, "", $"AMS drying started on {bambu.Name} ({control.DryMaterial.Trim()} at {BambuAdapter.DryTempForMaterial(control.DryMaterial)}°C, {hours}h, spool rotation {(control.DryRotate ? "on" : "off")}{(control.DryAmsId is not null ? $", AMS {control.DryAmsId.Value}" : "")}). The printer runs the dry; the dashboard session counts the time down.")
                : (false, $"AMS drying start to {bambu.Name} failed: {reason}", "");
        }
        var (stopOk, stopReason) = await bambu.StopAmsDryingAsync(control.DryAmsId, ct);
        return stopOk
            ? (true, "", $"AMS drying stopped on {bambu.Name}{(control.DryAmsId is not null ? $" (AMS {control.DryAmsId.Value})" : "")}.")
            : (false, $"AMS drying stop to {bambu.Name} failed: {stopReason}", "");
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerLoadUnloadAsync(SnapmakerAdapter snapmaker, bool isLoad, FarmControl control, CancellationToken ct)
    {
        // LOAD / UNLOAD (2026.1119.0710-resume-filament,
        // corrected 2026.1122.1759-printer-controls): the U1
        // mirror of ExecBambuLoadUnloadAsync — idle only,
        // same gate. The native path is now AUTO_FEEDING
        // EXTRUDER=<n> LOAD=1 / UNLOAD=1 (see
        // SnapmakerAdapter); the old LOAD_FILAMENT /
        // UNLOAD_FILAMENT macros are deleted.
        var live = await snapmaker.GetStatusAsync(ct);
        var state = (live.State ?? "").Trim().ToLowerInvariant();
        var verb = isLoad ? "Load" : "Unload";
        if (state != "idle")
            return (false, $"{verb} refused: printer '{snapmaker.Name}' is {state} — filament is only changed on an idle printer.", "");
        var (ok, reason) = isLoad
            ? await snapmaker.LoadFilamentAsync(control.TrayIndex, control.Material, control.Color, ct)
            : await snapmaker.UnloadFilamentAsync(control.TrayIndex, control.Material, ct);
        return ok
            ? (true, "", $"{verb} command sent to {snapmaker.Name} ({control.Material} {control.Color}). The printer runs the change; the bridge reports its state on the next poll.")
            : (false, $"{verb} command to {snapmaker.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: read the
    /// LIVE state at execution time and allow only the
    /// listed states. Returns (allowed, state, refusal).
    /// The dashboard hides/disables a control with a reason
    /// when the last known state forbids it, but the page
    /// can be stale, so the bridge is the final gate — the
    /// same shape as the inline gates in
    /// ExecBambuRebootAsync, factored out so the twelve
    /// new executors share one gate instead of twelve
    /// copies. A state the bridge cannot confirm
    /// (offline/unknown) is never in the allowed list, so
    /// it is refused with the reason.</summary>
    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect:
    /// the raw G-code console validator — pure, no printer
    /// contact, so the harness pins it without a printer.
    /// The 0257 design said "no raw G-code console"; this
    /// build adds one under the design's own safety pattern
    /// (three-layer gating + never claimed until confirmed
    /// + the bridge clamps, the dashboard clamps), with the
    /// validator as the second layer: the dashboard console
    /// is layer one, this is layer two, and the printer's
    /// own answer (or its absence) is layer three. A line
    /// that passes here is ONE line, already checked
    /// against the printer's live state (`state`) and the
    /// printer's own temperature limits — it can never
    /// start a print, pause/cancel one, home or move axes
    /// into a print, change the toolhead or the extrusion
    /// mode, load/unload filament, write config, restart
    /// firmware, or heat past the config max. Refusals
    /// carry a plain reason; nothing is clamped silently.
    /// `brand` is `bambu` / `snapmaker`; `u1HeaterMaxTemps`
    /// is the U1's configfile max_temp map (heater name →
    /// °C) and `u1ActiveExtruder` the active toolhead name
    /// (e.g. `extruder1`) — both ignored on Bambu, both
    /// required for a U1 nozzle-temp line. Returns the
    /// comment-stripped line to send (`CleanLine`).</summary>
    internal static (bool Ok, string Reason, string CleanLine) ValidateRawGcode(
        string? line, string brand, string state, bool homeAllowed,
        IReadOnlyDictionary<string, double>? u1HeaterMaxTemps, string? u1ActiveExtruder)
    {
        var st = (state ?? "").Trim().ToLowerInvariant();
        if (st is not ("idle" or "printing"))
            return (false, $"Raw G-code refused: printer is {st} — the console runs only when the printer is idle or printing.", "");
        if (string.IsNullOrWhiteSpace(line))
            return (false, "Raw G-code refused: no G-code line was supplied with the raw_gcode request.", "");
        if (line.Contains('\n') || line.Contains('\r'))
            return (false, "Raw G-code refused: one line only — a multi-line block is never sent.", "");
        if (line.Length > 200)
            return (false, "Raw G-code refused: the line is over 200 characters.", "");
        // A ';' starts a G-code comment: validate (and send)
        // the code before it. A comment can never hide a
        // second command — everything after ';' is inert.
        var code = line.Split(';')[0].Trim();
        if (code.Length == 0)
            return (false, "Raw G-code refused: the line is only a comment.", "");
        var tokens = code.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var firstRaw = tokens[0];
        var first = firstRaw.ToUpperInvariant();
        // Word commands (no M/G number): refused by raw
        // spelling — the command word is the first token,
        // so a typed-command name can never smuggle past
        // the M-code check below.
        if (first is "AUTO_FEEDING" or "LOAD_FILAMENT" or "UNLOAD_FILAMENT" or
            "SET_PRINT_FILAMENT_CONFIG" or "SAVE_CONFIG" or "RESTART" or
            "FIRMWARE_RESTART" or "BED_MESH_CALIBRATE")
            return (false, $"Raw G-code refused: '{firstRaw}' is a printer command with its own typed control — use that control, never the raw console.", "");
        if (first.StartsWith("SET_", StringComparison.Ordinal))
            return (false, "Raw G-code refused: Klipper SET_* commands are refused in the raw console — every one of them has a typed control (set_temp, set_filament_record, lights, set_z_offset).", "");
        // Split the first token into its command word
        // (letters + digits, e.g. M104) and any attached
        // parameters (e.g. M104S200 -> S200): a temperature
        // set must never dodge the max check by omitting
        // the space.
        var cmdEnd = 0;
        while (cmdEnd < first.Length && char.IsLetter(first[cmdEnd])) cmdEnd++;
        while (cmdEnd < first.Length && char.IsDigit(first[cmdEnd])) cmdEnd++;
        var cmd = first[..cmdEnd];
        var attached = first[cmdEnd..];
        var attachedParams = new List<(char Letter, double Value)>();
        for (var i = 0; i < attached.Length;)
        {
            if (!char.IsLetter(attached[i]))
                return (false, $"Raw G-code refused: could not parse '{line.Trim()}' — the first token is malformed.", "");
            var letter = attached[i];
            var j = i + 1;
            if (j < attached.Length && (attached[j] == '-' || attached[j] == '+')) j++;
            var numStart = j;
            while (j < attached.Length && (char.IsDigit(attached[j]) || attached[j] == '.')) j++;
            if (j == numStart || !double.TryParse(attached[numStart..j], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                return (false, $"Raw G-code refused: could not parse '{line.Trim()}' — the first token is malformed.", "");
            attachedParams.Add((letter, v));
            i = j;
        }
        double? Param(char letter)
        {
            foreach (var (l, v) in attachedParams)
                if (l == letter) return v;
            foreach (var t in tokens.Skip(1))
            {
                if (t.Length < 2 || char.ToUpperInvariant(t[0]) != letter) continue;
                if (double.TryParse(t[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
            }
            return null;
        }
        // Print-starting / print-affecting / dangerous codes.
        // Each refusal names the hazard in plain words.
        var denyReason = cmd switch
        {
            "M0" or "M1" or "M25" => "a pause is a job action — pause the job from the queue, never from the raw console",
            "M21" or "M22" or "M23" or "M26" => "SD/file selection is a print-starting action",
            "M24" or "M32" => "starting a print from a file is refused — the console never starts a print",
            "M30" => "ending a program is a print action",
            "M108" => "breaking out of a heat wait would abort a load/unload heat sequence",
            "M109" or "M190" or "M191" => "the blocking-wait heat form is refused — use the no-wait form (M104 / M140 / M141) or the set_temp control",
            "M112" => "M112 emergency stop is refused in the raw console — use the emergency_stop control on the U1, or Cancel/stop on a Bambu printer",
            "M999" => "M999 firmware restart is refused in the raw console — use the restart / firmware_restart control",
            "M997" => "a firmware update is refused in the raw console",
            "M302" => "allowing cold extrusion bypasses the printer's own extrusion safety",
            "M303" => "PID autotune heats aggressively and moves nothing — it is refused in the raw console",
            "M500" or "M502" => "writing or resetting stored config is refused in the raw console",
            "M600" or "M701" or "M702" => "a filament change is a load/unload action — use the load/unload control, never the raw console",
            "M82" or "M83" => "changing the extrusion mode would corrupt a running print",
            "G92" => "setting positions would corrupt a running print's coordinates",
            _ => "",
        };
        if (denyReason.Length > 0)
            return (false, $"Raw G-code refused: '{cmd}' — {denyReason}.", "");
        // Tool change (bare T0–T3): the toolhead is chosen
        // by the print and the set_filament_record path,
        // never by a typed line.
        if (cmd.Length > 1 && cmd[0] == 'T' && cmd[1..].All(char.IsDigit))
            return (false, "Raw G-code refused: a tool change (T0–T3) is refused in the raw console — the toolhead is chosen by the print, never by a typed line.", "");
        var printing = st == "printing";
        if (cmd == "G28")
        {
            if (printing)
                return (false, "Raw G-code refused: G28 homing into a print is refused — home only while the printer is idle.", "");
            if (!homeAllowed)
                return (false, "Raw G-code refused: homing is gated off — this bridge's stored config has home_power_allowed off (owner A7 was approved Nov 22 — flip the stored flag on this machine).", "");
            return (true, "", code);
        }
        if (cmd is "G0" or "G1" or "G2" or "G3")
        {
            if (printing)
                return (false, $"Raw G-code refused: {cmd} motion into a print is refused — move axes only while the printer is idle.", "");
            return (true, "", code);
        }
        if (cmd == "M84")
        {
            if (printing)
                return (false, "Raw G-code refused: M84 motors-off under a print would drop the toolhead — use it only while the printer is idle.", "");
            return (true, "", code);
        }
        if (cmd is "M104" or "M140" or "M141" or "M106")
        {
            if (cmd == "M106")
            {
                var s = Param('S');
                if (s is not null && (s.Value < 0 || s.Value > 255))
                    return (false, $"Raw G-code refused: fan S value {s.Value:0} is outside 0–255.", "");
                return (true, "", code);
            }
            var temp = Param('S');
            if (temp is null)
                return (false, $"Raw G-code refused: {cmd} carries no temperature (S value).", "");
            var isBambu = brand.Trim().Equals("bambu", StringComparison.OrdinalIgnoreCase);
            double max;
            string heaterName;
            if (isBambu)
            {
                if (Param('T') is not null)
                    return (false, "Raw G-code refused: tool selection (T) is not part of the raw console on a Bambu printer — the printer has one nozzle.", "");
                (heaterName, max) = cmd switch
                {
                    "M104" => ("nozzle", 300),
                    "M140" => ("bed", 120),
                    _ => ("chamber", 65),
                };
            }
            else
            {
                if (cmd == "M141")
                    return (false, "Raw G-code refused: M141 chamber heat on the U1 is refused — the chamber heater's config name is unknown until probed (HELD).", "");
                string heaterKey;
                if (cmd == "M140")
                {
                    heaterKey = "heater_bed";
                }
                else
                {
                    var tool = Param('T');
                    if (tool is null)
                    {
                        heaterKey = string.IsNullOrWhiteSpace(u1ActiveExtruder) ? "" : u1ActiveExtruder.Trim().ToLowerInvariant();
                        if (heaterKey.Length == 0)
                            return (false, "Raw G-code refused: the U1's active toolhead is unknown, so no safe nozzle limit is known — refused, never guessed.", "");
                    }
                    else
                    {
                        if (tool.Value < 0 || tool.Value > 3 || tool.Value != Math.Truncate(tool.Value))
                            return (false, $"Raw G-code refused: tool T{tool.Value:0} is outside T0–T3 on the U1.", "");
                        heaterKey = tool.Value == 0 ? "extruder" : $"extruder{tool.Value:0}";
                    }
                }
                heaterName = heaterKey;
                if (u1HeaterMaxTemps is null || !u1HeaterMaxTemps.TryGetValue(heaterKey, out max))
                    return (false, $"Raw G-code refused: the U1 reports no max_temp for heater '{heaterKey}', so no safe limit is known — refused, never guessed.", "");
            }
            if (temp.Value < 0 || temp.Value > max)
                return (false, $"Raw G-code refused: temperature {temp.Value:0}°C for the {heaterName} heater is outside 0–{max:0}°C — refused, not clamped.", "");
            return (true, "", code);
        }
        if (cmd is "M220" or "M221")
        {
            var s = Param('S');
            if (s is null)
                return (false, $"Raw G-code refused: {cmd} carries no percent (S value).", "");
            if (s.Value < 50 || s.Value > 150)
                return (false, $"Raw G-code refused: {cmd} S{s.Value:0}% is outside the owner-approved 50–150% clamp — refused, not clamped.", "");
            return (true, "", code);
        }
        return (true, "", code);
    }

    private static async Task<(bool Allowed, string State, string Refusal)> RequireStateAsync(
        IPrinterAdapter adapter, string verb, string[] allowed, CancellationToken ct)
    {
        var live = await adapter.GetStatusAsync(ct);
        var state = (live.State ?? "").Trim().ToLowerInvariant();
        if (allowed.Contains(state, StringComparer.OrdinalIgnoreCase))
            return (true, state, "");
        var allowedText = allowed.Length == 1 ? allowed[0] : string.Join(" or ", allowed);
        return (false, state, $"{verb} refused: printer '{adapter.Name}' is {state} — this control runs only when the printer is {allowedText}.");
    }

    /// <summary>2026.1122.1759-printer-controls: lights OFF
    /// on Bambu — ledctrl off, claimed only when the
    /// printer confirms mode "off" in lights_report (the
    /// mirror of ExecBambuLightsAsync).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuLightsOffAsync(BambuAdapter bambu, CancellationToken ct)
    {
        var (verified, observed, reason) = await bambu.VerifyChamberLightOffAsync(ct);
        return verified
            ? (true, "", "Chamber light turned off (Bambu ledctrl, printer-confirmed in lights_report).")
            : (false, $"Chamber light not confirmed off: {reason} (last printer-reported mode: '{observed}').", "");
    }

    /// <summary>2026.1122.1759-printer-controls: lights OFF
    /// on the U1 — SET_LED off. Moonraker reports no LED
    /// state, so this is "sent", honestly: the next
    /// snapshot shows whether the chamber is dark.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerLightsOffAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        var (ok, reason) = await snap.SetCavityLedAsync(false, ct);
        return ok
            ? (true, "", "U1 cavity LED turned off (sent — Moonraker reports no LED state, so the next snapshot shows whether the chamber is dark).")
            : (false, $"U1 cavity LED call failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: Bambu temp
    /// set — idle or printing. The heater clamp/refusal
    /// lives in BambuAdapter.TryBuildTempGcode; this helper
    /// only gates the live state.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuTempAsync(BambuAdapter bambu, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Temperature set", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await bambu.SetTempAsync(control.Heater, control.TargetTemp, ct);
        return ok
            ? (true, "", $"Temperature set sent to {bambu.Name} ({control.Heater} {control.TargetTemp}°C, no-wait). The next status push shows the new target.")
            : (false, $"Temperature set to {bambu.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 temp set
    /// — idle or printing. The heater clamp/refusal lives
    /// in SnapmakerAdapter.SetTempAsync (max_temp from the
    /// printer's own configfile); this helper only gates
    /// the live state.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerTempAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Temperature set", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetTempAsync(control.Heater, control.TargetTemp, ct);
        return ok
            ? (true, "", $"Temperature set sent to {snap.Name} ({control.Heater} {control.TargetTemp}°C, no-wait). The next status push shows the new target.")
            : (false, $"Temperature set to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect:
    /// U1 raw G-code — idle or printing. The U1 limits
    /// (configfile max_temp map + active toolhead) are
    /// read live here and handed to ValidateRawGcode; the
    /// validator refuses anything unsafe before the line
    /// is sent. Moonraker accepts the script with a 2xx
    /// and gives no execution readback, so the report is
    /// honestly "sent, unconfirmed". Only FarmPoller may
    /// call this (state gate + validation).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerRawGcodeAsync(SnapmakerAdapter snap, FarmControl control, bool homeAllowed, CancellationToken ct)
    {
        var (allowed, state, refusal) = await RequireStateAsync(snap, "Raw G-code", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var maxTemps = await snap.QueryHeaterMaxTempsAsync(ct);
        var motion = await snap.QueryMotionAsync(ct);
        var (ok, reason, clean) = ValidateRawGcode(control.RawGcodeLine, "snapmaker", state, homeAllowed, maxTemps, motion.ActiveExtruder);
        if (!ok) return (false, reason, "");
        var (sent, sendReason) = await snap.SendRawGcodeAsync(clean, ct);
        return sent
            ? (true, "", $"Raw G-code '{clean}' sent to {snap.Name} (sent — Moonraker accepted the script but gives no execution readback, so the next status push shows the effect).")
            : (false, $"Raw G-code to {snap.Name} failed: {sendReason}", "");
    }

    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect:
    /// Bambu raw G-code — idle or printing. The Bambu
    /// maxima (nozzle 300 / bed 120 / chamber 65) are the
    /// same ones TryBuildTempGcode enforces for the typed
    /// temp set. MQTT gcode_line gives no readback, so the
    /// report is honestly "sent, unconfirmed". Only
    /// FarmPoller may call this (state gate + validation).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuRawGcodeAsync(BambuAdapter bambu, FarmControl control, bool homeAllowed, CancellationToken ct)
    {
        var (allowed, state, refusal) = await RequireStateAsync(bambu, "Raw G-code", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason, clean) = ValidateRawGcode(control.RawGcodeLine, "bambu", state, homeAllowed, null, null);
        if (!ok) return (false, reason, "");
        var (sent, sendReason) = await bambu.SendRawGcodeAsync(clean, ct);
        return sent
            ? (true, "", $"Raw G-code '{clean}' sent to {bambu.Name} (sent — the printer gives no readback for a gcode_line, so the next status push shows the effect).")
            : (false, $"Raw G-code to {bambu.Name} failed: {sendReason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: Bambu fan
    /// set — printing, or idle (test).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuFanAsync(BambuAdapter bambu, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Fan set", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await bambu.SetFanAsync(control.FanPercent, ct);
        return ok
            ? (true, "", $"Fan set sent to {bambu.Name} ({control.FanPercent}% — sent, unconfirmed: the next status push shows the fan speed the printer reports).")
            : (false, $"Fan set to {bambu.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 fan set
    /// — printing, or idle (test).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerFanAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Fan set", new[] { "idle", "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetFanAsync(control.FanPercent, ct);
        return ok
            ? (true, "", $"Fan set sent to {snap.Name} ({control.FanPercent}%). The next status push shows the fan speed the printer reports.")
            : (false, $"Fan set to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: Bambu speed
    /// preset — printing only. The publish only proves the
    /// command was sent; the live preset is confirmed from
    /// the next push report (`spd_lvl` / `spd_mag`, wired
    /// 2026.1122.1760-heater-real-state — the 0257 "sent,
    /// unconfirmed" wording is superseded: the card
    /// confirms the set when the reported preset matches
    /// the requested one).</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuSpeedAsync(BambuAdapter bambu, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Speed set", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await bambu.SetPrintSpeedAsync(control.SpeedPreset, ct);
        return ok
            ? (true, "", $"Speed preset {control.SpeedPreset} sent to {bambu.Name} (the next status push reports the printer's live speed preset — the card confirms it when the reported preset matches the requested one).")
            : (false, $"Speed set to {bambu.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 speed
    /// factor — printing only. Readback:
    /// gcode_move.speed_factor on the next tick.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerSpeedAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Speed set", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetSpeedFactorAsync(control.SpeedPercent, ct);
        return ok
            ? (true, "", $"Speed {control.SpeedPercent}% sent to {snap.Name} (M220, clamped 50–150%). The next status push shows the speed factor the printer reports.")
            : (false, $"Speed set to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 flow
    /// factor — printing only. Readback:
    /// gcode_move.extrude_factor on the next tick.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerFlowAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Flow set", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetFlowAsync(control.FlowPercent, ct);
        return ok
            ? (true, "", $"Flow {control.FlowPercent}% sent to {snap.Name} (M221, clamped 50–150%). The next status push shows the extrude factor the printer reports.")
            : (false, $"Flow set to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: Bambu skip
    /// object — printing only.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuSkipObjectAsync(BambuAdapter bambu, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Skip object", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await bambu.SkipObjectsAsync(control.ObjList, ct);
        return ok
            ? (true, "", $"Skip object sent to {bambu.Name} (objects {string.Join(",", control.ObjList ?? new List<int>())}). The printer skips them; the print continues.")
            : (false, $"Skip object to {bambu.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 exclude
    /// object — printing only. The [exclude_object]
    /// configuration probe lives in
    /// SnapmakerAdapter.ExcludeObjectAsync.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerExcludeObjectAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Exclude object", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.ExcludeObjectAsync(control.ObjectName, ct);
        return ok
            ? (true, "", $"Exclude object sent to {snap.Name} (object '{control.ObjectName}'). The printer excludes it; the print continues.")
            : (false, $"Exclude object to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: Bambu clear
    /// error — error state only.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _clearRebootLastUtc = new(StringComparer.OrdinalIgnoreCase);
    private static bool TryClaimClearReboot(string printerName)
    {
        var now = DateTime.UtcNow;
        if (_clearRebootLastUtc.TryGetValue(printerName, out var last) && now - last < TimeSpan.FromMinutes(30))
            return false;
        _clearRebootLastUtc[printerName] = now;
        return true;
    }

    private static async Task<(bool Ok, string Reason, string Detail)> ExecBambuClearErrorAsync(BambuAdapter bambu, CancellationToken ct)
    {
        // 2026.1212.1714: terminal cancel needs no clear/reboot.
        try
        {
            var pre = await bambu.GetStatusAsync(ct);
            if (BambuAdapter.IsTerminalCancelled(pre))
                return (true, "", $"No clear needed on {bambu.Name}: previous task cancelled (0x0300400C in print_error and fail_reason) — terminal, printer ready for the next job. No reboot.");
        }
        catch { /* fall through to gated clear */ }
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Clear error", new[] { "error" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await bambu.ClearPrintErrorAsync(ct);
        if (!ok) return (false, $"Clear error to {bambu.Name} failed: {reason}", "");
        // STALE-ERROR FIX (2026.1130): a clean_print_error
        // publish that the printer ignores must not report
        // as a clear — re-read the printer's live state and
        // report ok only if it actually left error. A
        // publish-only success used to be recorded as a
        // successful clear while the printer stayed in
        // error, so the dashboard stopped retrying and the
        // printer sat idle on a false error. The re-read
        // uses the fault-aware state mapping, so a cleared
        // fault reads idle even while gcode_state is still
        // FAILED.
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        var live = await bambu.GetStatusAsync(ct);
        // 2026.1211.1958: P2S .127 clear ladder - retry clean once
        // (live IP via PublishCommand ladder) before reporting failure.
        if ((live.State ?? "").Trim().ToLowerInvariant() == "error")
        {
            await bambu.ClearPrintErrorAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            live = await bambu.GetStatusAsync(ct);
        }
        var liveState = (live.State ?? "").Trim().ToLowerInvariant();
        if (liveState == "error")
        {
            // CLEAR-ESCALATION (2026.1212): two verified clears
            // ignored = latched fault clean_print_error cannot
            // drop (P2S 0x0300400C, 83x). Escalate in software:
            // reboot the errored printer (never printing/paused —
            // state just verified error), wait for it to return,
            // clear once more. Throttled to one reboot per
            // printer per 30 min so a real physical fault (cover
            // off / HMS) is named, not reboot-looped.
            if (TryClaimClearReboot(bambu.Name))
            {
                Program.Log($"[farm] Clear error ignored twice on '{bambu.Name}' ({live.NativeState} / {live.FaultSummary}) — escalating to a printer reboot, then re-clear.");
                var (rebootOk, rebootReason) = await bambu.RebootAsync(ct);
                if (rebootOk)
                {
                    for (var i = 0; i < 6; i++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                        live = await bambu.GetStatusAsync(ct);
                        liveState = (live.State ?? "").Trim().ToLowerInvariant();
                        if (liveState == "idle") break;
                        if (liveState == "error" && i >= 3)
                        {
                            await bambu.ClearPrintErrorAsync(ct);
                            await Task.Delay(TimeSpan.FromSeconds(3), ct);
                            live = await bambu.GetStatusAsync(ct);
                            liveState = (live.State ?? "").Trim().ToLowerInvariant();
                            break;
                        }
                    }
                    if (liveState == "idle")
                        return (true, "", $"Clear error was ignored on {bambu.Name}, so the bridge rebooted the printer and re-cleared; it now reports idle. The job's failed state is unchanged and the print does not restart.");
                    return (false, $"Clear error ignored on {bambu.Name}; bridge rebooted the printer and re-cleared, but it still reports {liveState} ({live.NativeState} / {live.FaultSummary}). Physical latch check needed on the printer screen (cover/HMS).", "");
                }
                return (false, $"Clear error sent to {bambu.Name} but still error, and the escalation reboot failed: {rebootReason}", "");
            }
            return (false, $"Clear error sent to {bambu.Name} but the printer still reports error ({live.NativeState} / {live.FaultSummary}). The clear did not take effect; reboot escalation already used within 30 min — physical latch check needed (cover/HMS).", "");
        }
        if (liveState == "offline")
            return (false, $"Clear error sent to {bambu.Name} but the printer did not answer the verification read — the clear is unverified.", "");
        return (true, "", $"Clear error sent to {bambu.Name}. The printer's error latch is cleared; the job's failed state in the dashboard is unchanged and the print does not restart.");
    }

    /// <summary>2026.1122.1759-printer-controls, extended
    /// 2026.1207-calibration-controls: Bambu calibration
    /// — idle only. A null option runs the FULL run
    /// (14: bed leveling + vibration + motor noise).
    /// Ok here means the printer ACCEPTED the command:
    /// the run itself is watched by
    /// WatchBambuCalibrationAsync on a background task
    /// (never awaited on the poll tick), which records
    /// success / failure on the tracker for the status
    /// push. This method is an instance method (not
    /// static) because the watcher writes the tracker.</summary>
    private async Task<(bool Ok, string Reason, string Detail)> ExecBambuCalibrateAsync(BambuAdapter bambu, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(bambu, "Calibration", new[] { "idle" }, ct);
        if (!allowed) return (false, refusal, "");
        var (resolved, value, resolveReason) = BambuAdapter.ResolveCalibrationOption(control.CalibrationOption);
        if (!resolved) return (false, resolveReason, "");
        var (ok, reason) = await bambu.CalibrateAsync(control.CalibrationOption, ct);
        if (!ok) return (false, $"Calibration to {bambu.Name} failed: {reason}", "");
        var routines = value == BambuAdapter.FullCalibrationOption
            ? "full calibration (bed leveling + vibration compensation + motor noise cancellation, option 14)"
            : $"calibration (option {value}: {BambuAdapter.DescribeCalibrationOption(value)})";
        MarkCalibrationStarted(bambu.Name);
        if (!TryStartCalibrationRun(bambu.Name, () => WatchBambuCalibrationAsync(bambu)))
            Program.Log($"[farm] Calibration on '{bambu.Name}' was already being watched; the new run is observed by the existing watcher.");
        return (true, "", $"Calibration started on {bambu.Name} ({routines}). The printer runs it now; the bridge reports calibrating:true on the status push until the printer returns to idle, then records the completion.");
    }

    /// <summary>2026.1207-calibration-controls: U1
    /// calibration — idle only. The support probe runs
    /// synchronously first: a definitive absence of
    /// BED_MESH_CALIBRATE / SHAPER_CALIBRATE refuses
    /// the control NOW (failed report) instead of
    /// reporting "started" for a run that can never
    /// run. Ok means the run STARTED; completion is
    /// watched by WatchSnapmakerCalibrationAsync on a
    /// background task (never awaited on the poll
    /// tick). Instance method — the watcher writes the
    /// tracker.</summary>
    private async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerCalibrateAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Calibration", new[] { "idle" }, ct);
        if (!allowed) return (false, refusal, "");
        var (bedMesh, shaper) = await snap.ProbeCalibrationSupportAsync(ct);
        if (bedMesh == false)
            return (false, "Calibration refused: this U1's Moonraker command list has no BED_MESH_CALIBRATE — the bed-mesh path is absent on this firmware.", "");
        if (shaper == false)
            return (false, "Calibration refused: this U1's Moonraker command list has no SHAPER_CALIBRATE — the input-shaping path is absent on this firmware.", "");
        MarkCalibrationStarted(snap.Name);
        if (!TryStartCalibrationRun(snap.Name, () => WatchSnapmakerCalibrationAsync(snap)))
            Program.Log($"[farm] Calibration on '{snap.Name}' was already being watched; the new run is observed by the existing watcher.");
        return (true, "", $"Calibration started on {snap.Name} (bed mesh + input shaping, each saved with SAVE_CONFIG). The printer runs it now; the bridge reports calibrating:true on the status push until the run completes, then records the completion.");
    }

    /// <summary>2026.1207-calibration-controls: watch a
    /// Bambu calibration run to completion from the live
    /// state. The printer gives NO explicit "calibration
    /// finished" signal on MQTT, so the watch is the
    /// honest approximation the contract names: the run
    /// has started once the printer leaves idle, and has
    /// finished once it returns to idle. A run that
    /// never leaves idle within 10 minutes failed to
    /// start; a run that never returns within 45 minutes
    /// timed out; an error state fails at once with the
    /// printer's own fault summary. Polls every 15
    /// seconds; an offline read is skipped, never
    /// treated as idle or busy.</summary>
    private async Task WatchBambuCalibrationAsync(BambuAdapter bambu)
    {
        var name = bambu.Name;
        var startedUtc = DateTime.UtcNow;
        var sawBusy = false;
        try
        {
            while (DateTime.UtcNow - startedUtc < TimeSpan.FromMinutes(45))
            {
                await Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None);
                PrinterStatus live;
                try { live = await bambu.GetStatusAsync(CancellationToken.None); }
                catch (Exception ex)
                {
                    Program.Log($"[farm] Calibration watch for '{name}': status read failed ({ex.Message}); continuing to watch.");
                    continue;
                }
                var state = (live.State ?? "").Trim().ToLowerInvariant();
                if (state == "error")
                {
                    var reason = !string.IsNullOrWhiteSpace(live.FaultSummary) ? live.FaultSummary
                        : !string.IsNullOrWhiteSpace(live.Detail) ? live.Detail
                        : "the printer reports an error.";
                    MarkCalibrationFailed(name, $"Calibration failed: {reason}");
                    return;
                }
                if (state == "idle")
                {
                    if (sawBusy)
                    {
                        MarkCalibrationSucceeded(name);
                        return;
                    }
                    if (DateTime.UtcNow - startedUtc > TimeSpan.FromMinutes(10))
                    {
                        MarkCalibrationFailed(name, "Calibration did not start: the printer stayed idle for 10 minutes after the command was accepted.");
                        return;
                    }
                }
                else if (state != "offline")
                {
                    sawBusy = true;
                }
            }
            MarkCalibrationFailed(name, "Calibration timed out after 45 minutes without the printer returning to idle.");
        }
        catch (Exception ex)
        {
            MarkCalibrationFailed(name, $"Calibration watch failed: {ex.Message}");
        }
    }

    /// <summary>2026.1207-calibration-controls: watch a
    /// U1 calibration run to completion — the adapter's
    /// CalibrateAsync runs the steps and observes each
    /// one's completion from the gcode store, so this
    /// watcher just awaits it and records the outcome.</summary>
    private async Task WatchSnapmakerCalibrationAsync(SnapmakerAdapter snap)
    {
        var name = snap.Name;
        try
        {
            var (ok, reason) = await snap.CalibrateAsync(CancellationToken.None);
            if (ok) MarkCalibrationSucceeded(name);
            else MarkCalibrationFailed(name, reason);
        }
        catch (Exception ex)
        {
            MarkCalibrationFailed(name, $"Calibration run failed: {ex.Message}");
        }
    }

    /// <summary>2026.1122.1759-printer-controls: U1 Klippy /
    /// firmware restart — idle or error only.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerRestartAsync(SnapmakerAdapter snap, bool firmware, CancellationToken ct)
    {
        var verb = firmware ? "Firmware restart" : "Restart";
        var (allowed, state, refusal) = await RequireStateAsync(snap, verb, new[] { "idle", "error" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = firmware
            ? await snap.FirmwareRestartAsync(ct)
            : await snap.RestartAsync(ct);
        return ok
            ? (true, "", $"{verb} command sent to {snap.Name} (was {state}). {(firmware ? "Klippy and the MCUs reset" : "Klippy restarts")}; the bridge reports unreachable until it is back, and the dashboard shows restarting until the next successful status poll.")
            : (false, $"{verb} to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 Z offset
    /// — printing only. The ±0.2 mm clamp lives in
    /// SnapmakerAdapter.SetZOffsetAsync.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerZOffsetAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Z offset", new[] { "printing" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetZOffsetAsync(control.ZAdjust, ct);
        return ok
            ? (true, "", $"Z offset {control.ZAdjust} mm sent to {snap.Name} (SET_GCODE_OFFSET, clamped to ±0.2 mm per click).")
            : (false, $"Z offset to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 motors
    /// off — idle only.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerMotorsOffAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Motors off", new[] { "idle" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.MotorsOffAsync(ct);
        return ok
            ? (true, "", $"Motors off sent to {snap.Name} (M84). The toolhead can be moved by hand now.")
            : (false, $"Motors off to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1759-printer-controls: U1 filament
    /// record write — idle only. The hex-color and
    /// toolhead validation lives in
    /// SnapmakerAdapter.SetFilamentRecordAsync.</summary>
    private static async Task<(bool Ok, string Reason, string Detail)> ExecSnapmakerFilamentRecordAsync(SnapmakerAdapter snap, FarmControl control, CancellationToken ct)
    {
        var (allowed, _, refusal) = await RequireStateAsync(snap, "Set filament record", new[] { "idle" }, ct);
        if (!allowed) return (false, refusal, "");
        var (ok, reason) = await snap.SetFilamentRecordAsync(control.TrayIndex, control.Material, control.Color, ct);
        return ok
            ? (true, "", $"Filament record set on {snap.Name} (toolhead T{control.TrayIndex}: {control.Material} {control.Color}, by operator). The touchscreen and the dashboard now agree until the next RFID read or print overwrites it.")
            : (false, $"Set filament record to {snap.Name} failed: {reason}", "");
    }

    /// <summary>2026.1122.1760-heater-real-state, extended
    /// 2026.1206.1811-serial-matching: resolve a control
    /// intent to an adapter — by SERIAL first (the
    /// adapter's SerialKey, normalized the same way
    /// Worker matches access-code-verify requests; an
    /// empty serial never matches), then by NAME (the
    /// farm list), then by IP / live-IP only as a
    /// fallback. Returns whether the match came from an
    /// identity key (name OR serial): the legacy `lights`
    /// branch refuses an IP-only match (an intent naming
    /// a printer that is not in the farm list must never
    /// fire on an IP coincidence), while every other
    /// command keeps the fallback. Internal static so the
    /// harness can pin the resolution without a dashboard.</summary>
    internal static (IPrinterAdapter? Adapter, bool ByIdentity) ResolveControlAdapter(PrinterRegistry printers, string name, string ip, string serial)
    {
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var bySerial = printers.FindBySerial(serial);
            if (bySerial is not null) return (bySerial, true);
        }
        var byName = printers.Find(name);
        if (byName is not null) return (byName, true);
        // IP AUTO-FIX (2026.1130.1780, §F.17): the IP fallback
        // matches the configured address or the live-verified
        // one, so a control naming a moved printer by its live
        // address still resolves.
        return (printers.FindByAddress(ip), false);
    }

    private IPrinterAdapter? ResolveAdapter(FarmJob job)
    {
        var adapter = _printers.Find(job.Printer);
        adapter ??= _printers.FindByAddress(job.PrinterIp);
        return adapter;
    }

    /// <summary>Log a start refusal locally, once per hold key
    /// per bridge run. Returns true only when the key is newly
    /// added (i.e. this is the first log for it).</summary>
    private bool LogHold(string jobId, string key, string message)
    {
        if (_loggedHold.Add(jobId + ":" + key))
        {
            Program.Log(message);
            return true;
        }
        return false;
    }

    /// <summary>Log a start refusal locally AND report it to
    /// the dashboard as status "held" with the same reason,
    /// once per hold key per bridge run (mirrors LogHold's
    /// dedup). The dashboard shows "Held: &lt;reason&gt;" on
    /// the job and leaves it queued; the bridge retries on its
    /// next poll once the problem is cleared. Returns true
    /// when this is the first report for the key.</summary>
    private async Task<bool> ReportHoldAsync(string jobId, string key, string message, CancellationToken ct)
    {
        if (!LogHold(jobId, key, message))
            return false;
        await _dashboard.ReportFarmJobAsync(jobId, "held", message, null, ct);
        return true;
    }

    /// <summary>Clear one hold key for a job, so a re-occurring
    /// hold reports again. Called as each gate passes: reaching
    /// a gate means the hold condition behind it has cleared.</summary>
    private void ClearHold(string jobId, string key) => _loggedHold.Remove(jobId + ":" + key);

    /// <summary>Dashboard norm_printer_model, mirrored
    /// exactly: lowercase, strip brand words, strip
    /// non-alphanumerics; a bare IP (or blank) is unknown
    /// (""). Unknown on either side means no gate.</summary>
    private static string NormPrinterModel(string name)
    {
        var s = (name ?? "").Trim().ToLowerInvariant();
        if (s == "") return "";
        var parts = s.Split('.');
        if (parts.Length == 4 && parts.All(p => p.Length > 0 && p.All(char.IsDigit))) return "";
        s = s.Replace("bambu lab", "").Replace("bambu", "").Replace("snapmaker", "");
        var kept = new System.Text.StringBuilder();
        foreach (var c in s)
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                kept.Append(c);
        return kept.ToString();
    }

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static string SanitizeFileName(string name)
    {
        // No-underscore rule (Nov 7, 2026): invalid filename
        // characters are replaced with a hyphen, never an
        // underscore, so a sanitized name can never carry "_"
        // into a printer-bound filename. FARM REWRITE
        // (2026.1117.2136, B5): underscores already in the
        // name are hyphenated too, at this same boundary.
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '-');
        name = FileNames.Hyphenate(name);
        return string.IsNullOrWhiteSpace(name) ? "print-file" : name;
    }

    // ---- Drop-all & reset ladder (2026.1212.1101) ----
    private static bool IsPrintingOrPaused(string? state)
    {
        var st = (state ?? "").ToLowerInvariant();
        return st.Contains("print") || st.Contains("paus");
    }

    // 2026.1212.1412-ftps-explicit-curl-shift ACK KEYING: every
    // control ack is keyed to the printer's LIVE ip (then the
    // dashboard-recorded ip, then configured), NEVER to
    // control.PrinterIp — the dashboard-sent address is the
    // stale record (P2S 10.0.0.125 while live at .127), so acks
    // keyed to it landed on a dead card row Dec 12. The reset
    // ladder acks were fixed in 2026.1212.1243; the generic
    // control acks + restart-bridge ack still used
    // control.PrinterIp — this helper is now the only ack key.
    private static string LiveHost(IPrinterAdapter adapter) =>
        adapter.LiveIp ?? (adapter as BambuAdapter)?.RecordedIp ?? adapter.Ip;
    private static string AckIp(IPrinterAdapter? adapter, FarmControl control) =>
        adapter is null ? control.PrinterIp : LiveHost(adapter);

    // Execution-time recheck: a control queued before OFF
    // (or grouped/delayed past the cancel) must not execute
    // while auto-reset is OFF. Only a FRESH manual_explicit
    // tap (set after the cancel) may run while OFF.
    private static bool ResetBlockedByOff(FarmControl control) =>
        ResetLadderState.AutoResetOff
        && !(string.Equals(control.ResetSource, "manual_explicit", StringComparison.OrdinalIgnoreCase)
             && ResetLadderState.IsFreshManual(control.ControlSeq, control.SetUnix));

    private async Task HandleDropAllResetAsync(FarmControl control, IPrinterAdapter? only, CancellationToken ct)
    {
        if (ResetBlockedByOff(control))
        {
            Program.Log($"[reset] drop_all_reset ignored at execution — auto-reset OFF (source '{control.ResetSource}', set_unix {control.SetUnix}).");
            await _dashboard.ReportControlAsync(AckIp(only ?? _printers.All.FirstOrDefault(), control), control.Command, true,
                "Ignored: auto-reset OFF — automatic resets are blocked; no ladder step will fire.", ct, control.ControlId);
            return;
        }
        var reason = string.IsNullOrWhiteSpace(control.ResetReason)
            ? "dashboard drop all & reset" : control.ResetReason.Trim();
        var ladderGeneration = ResetLadderState.Generation;
        var targets = only is not null
            ? new List<IPrinterAdapter> { only }
            : _printers.All.ToList();
        var results = new List<string>();
        foreach (var adapter in targets)
        {
            var live = await adapter.GetStatusAsync(ct);
            if (IsPrintingOrPaused(live.State))
            {
                // Never drop printing/paused — skip with reason.
                var skip = $"{adapter.Name}: skipped — printer is {live.State}; printing/paused jobs are never dropped";
                results.Add(skip);
                ResetLadderState.Record(adapter.Name, 0, reason, skip, TimeSpan.Zero);
                Program.Log($"[reset] {skip}");
                continue;
            }
            // 2026.1212.1243 OUTCOME ladder: if a ladder is
            // already pending for this printer, a re-trigger
            // must NOT repeat step 1 or reset escalation —
            // ack success is not outcome. Ladder continues
            // to its next step until FTPS success/printing.
            if (ResetLadderState.PendingFor(adapter.Name) is { } active)
            {
                var cont = $"{adapter.Name}: reset ladder already active — next step {active.NextStep} due {active.DueUtc:HH:mm:ss} UTC; step 1 not repeated, escalation by outcome (421 persisting advances to reconnect, bridge restart, printer reboot idle-only)";
                results.Add(cont);
                Program.Log($"[reset] {cont}");
                await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                    $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {cont}", ct, "");
                continue;
            }
            var step1 = await ResetStep1Async(adapter, reason, ct);
            results.Add(step1);
            // Generation-checked: a cancel landing during
            // step 1 must not have its ladder resurrected.
            ResetLadderState.ScheduleEscalationIfCurrent(ladderGeneration, adapter.Name, 2, reason);
            // 2026.1212.1151: ack PER PRINTER at its LIVE ip —
            // the single ack at control.PrinterIp (stale/empty
            // for scope=all) was invisible on the card Dec 12.
            await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {step1}", ct, "");
        }
        var detail = $"Drop all & reset ack {DateTime.UtcNow:HH:mm:ss} UTC: " + string.Join("; ", results)
            + ". Jobs return to queued (dropped by dashboard reset — will retry automatically); software redispatches after drain. Ladder auto-escalates in 3 min if not cleared (MQTT reconnect, bridge restart, printer reboot only if idle).";
        // Per-printer acks above carry live IPs; a final ack
        // at control.PrinterIp re-keyed P2S ack to stale
        // 10.0.0.125 Dec 12 — only ack scope=all summary to
        // first target live IP.
        var summaryIp = targets.FirstOrDefault() is { } firstTarget ? LiveHost(firstTarget) : control.PrinterIp;
        await _dashboard.ReportControlAsync(summaryIp, control.Command, true, detail, ct, control.ControlId);
    }

    private async Task<string> ResetStep1Async(IPrinterAdapter adapter, string reason, CancellationToken ct)
    {
        var dropped = SendRegistry.DropAll(adapter.Name);
        foreach (var jobId in dropped) _sendingFarm.TryRemove(jobId, out _);
        C3DBridge.Printers.PrinterSendGate.ForceClear(adapter.Name);
        var host = LiveHost(adapter);
        var drainUntil = C3DBridge.Printers.FtpsPool.ResetHost(host, ResetLadderState.DrainAfterReset);
        var result = $"{adapter.Name}: step 1 drop sends + FTPS reset — dropped {dropped.Count} in-flight send(s)"
            + (dropped.Count > 0 ? $" ({string.Join(", ", dropped)})" : "")
            + $", FTPS pool cleared, drain until {drainUntil:HH:mm:ss} UTC";
        ResetLadderState.Record(adapter.Name, 1, reason, result, ResetLadderState.DrainAfterReset);
        Program.Log($"[reset] {result} (reason: {reason})");
        await Task.CompletedTask;
        return result;
    }

    private async Task ResetEscalationTickAsync(CancellationToken ct)
    {
        if (ResetLadderState.AutoResetOff) return; // OFF: no ladder step fires, ever
        foreach (var entry in ResetLadderState.DueEscalations())
        {
            // Generation rechecked at every destructive step:
            // a cancel landing while this entry was in flight
            // (status fetch awaited) stops it cold.
            bool Current() => ResetLadderState.IsCurrent(entry.Generation);
            if (!Current()) return;
            var (printer, step, reason) = (entry.Printer, entry.NextStep, entry.Reason);
            try
            {
            var adapter = _printers.All.FirstOrDefault(a =>
                string.Equals(a.Name, printer, StringComparison.OrdinalIgnoreCase));
            // 2026.1213.2200: a deferred (non-owner) printer is
            // never reset/rebooted by this bridge — the owner
            // bridge's ladder owns it; two ladders rebooting
            // one printer is how sessions multiply.
            if (adapter is BambuAdapter { Deferred: true })
            {
                Program.Log($"[reset] {printer}: ladder skipped — deferred to dashboard-assigned owner on this bridge.");
                continue;
            }
            if (adapter is null)
            {
                // StartedUtc is preserved by the reschedule,
                // so this 2h bound actually fires.
                if (DateTime.UtcNow - entry.StartedUtc < TimeSpan.FromHours(2))
                    ResetLadderState.ScheduleEscalationIfCurrent(entry, step, reason, DateTime.UtcNow + TimeSpan.FromMinutes(5));
                else
                    Program.Log($"[reset] {printer}: escalation step {step} dropped — printer not configured on this bridge for 2h.");
                continue;
            }
            // Cleared? No in-flight send and printer idle/error
            // with no FTPS failure since reset = ladder done.
            var live = await adapter.GetStatusAsync(ct);
            if (IsPrintingOrPaused(live.State))
            {
                ResetLadderState.RecordIfCurrent(printer, step, reason,
                    $"{printer}: ladder stopped at step {step} — printer is {live.State}; never drop printing/paused", TimeSpan.Zero, entry.Generation);
                continue;
            }
            var host = LiveHost(adapter);
            var (fails, _) = FtpsHealth.Counts(host);
            var lastReset = ResetLadderState.For(printer);
            var lastFail = FtpsHealth.LastFailureUtc(host);
            // OUTCOME only: idle + no-new-failure during
            // silence is NOT cleared (probe hasn't run).
            var cleared = ResetLadderState.OutcomeCleared(host, entry.StartedUtc, live.State);
            if (cleared && step > 1)
            {
                ResetLadderState.RecordIfCurrent(printer, step - 1, reason,
                    $"{printer}: reset cleared at step {step - 1} — outcome proven (FTPS success or printing after ladder start), printer {live.State}", TimeSpan.Zero, entry.Generation);
                Program.Log($"[reset] {printer}: ladder cleared before step {step}.");
                continue;
            }
            string result;
            if (step == 2)
            {
                var fresh = await adapter.GetStatusAsync(ct);
                if (!Current()) continue; // cancelled during fetch: no record/schedule/ack
                var sil = C3DBridge.Printers.FtpsPool.SilenceUntilUtc(host);
                result = $"{printer}: step 2 connection reconnect — live state {fresh.State}"
                    + (sil is { } su ? $"; FTPS 421 silence until {su:HH:mm:ss} UTC (no FTPS connect), ladder continues to bridge restart then printer reboot if 421 persists" : "");
                ResetLadderState.RecordIfCurrent(printer, 2, reason, result,
                    sil is { } su2 ? su2 - DateTime.UtcNow : TimeSpan.Zero, entry.Generation);
                // Step 3 due after silence ends + 2-min probe
                // window: if probe still 421, outcome advances.
                var due3 = sil is { } su3 && su3 + TimeSpan.FromMinutes(2) > DateTime.UtcNow + ResetLadderState.EscalateAfter
                    ? su3 + TimeSpan.FromMinutes(2) : (DateTime?)null;
                if (!ResetLadderState.ScheduleEscalationIfCurrent(entry, 3, reason, due3)) continue;
            }
            else if (step == 3)
            {
                // 2026.1212.1503: never restart while a send is
                // in flight / pending-ready, and at most once
                // per hour (persisted claim). Defer, don't drop.
                if (SendRegistry.InFlight(null) > 0 || _sendingFarm.Count > 0
                    || !C3DBridge.Printers.PrinterSendGate.TryBlockDispatch(TimeSpan.FromMinutes(2)))
                {
                    result = $"{printer}: step 3 bridge restart deferred — send in flight/pending-ready ({SendRegistry.InFlight(null)} in flight), retry in 5 min; dispatch wins";
                    ResetLadderState.RecordIfCurrent(printer, 3, reason, result, TimeSpan.Zero, entry.Generation);
                    if (!ResetLadderState.ScheduleEscalationIfCurrent(entry, 3, reason, DateTime.UtcNow + TimeSpan.FromMinutes(5))) continue;
                    Program.Log($"[reset] {result}");
                    if (Current())
                        await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                            $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {result}", ct, "");
                    continue;
                }
                if (!ResetLadderState.TryClaimBridgeRestart(out var nextOk, out var claimedUtc, out var previousClaimUtc))
                {
                    C3DBridge.Printers.PrinterSendGate.UnblockDispatch();
                    result = $"{printer}: step 3 bridge restart deferred — ladder already restarted the bridge within the hour, next allowed {nextOk:HH:mm:ss} UTC";
                    ResetLadderState.RecordIfCurrent(printer, 3, reason, result, TimeSpan.Zero, entry.Generation);
                    if (!ResetLadderState.ScheduleEscalationIfCurrent(entry, 3, reason, nextOk)) continue;
                    Program.Log($"[reset] {result}");
                    if (Current())
                        await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                            $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {result}", ct, "");
                    continue;
                }
                // Dispatch is blocked + no claim existed at
                // block time; recheck the registries and the
                // cancel generation before the restart fires.
                if (SendRegistry.InFlight(null) > 0 || _sendingFarm.Count > 0 || !Current())
                {
                    C3DBridge.Printers.PrinterSendGate.UnblockDispatch();
                    // Restart never fired: give the hourly
                    // claim back instead of burning it.
                    ResetLadderState.ReleaseBridgeRestartClaim(claimedUtc, previousClaimUtc);
                    ResetLadderState.ScheduleEscalationIfCurrent(entry, 3, reason, DateTime.UtcNow + TimeSpan.FromMinutes(5));
                    Program.Log($"[reset] {printer}: step 3 bridge restart aborted at fire time — send appeared or ladder was cancelled; dispatch unblocked, restart claim released.");
                    continue;
                }
                result = $"{printer}: step 3 bridge restart — restarting bridge process via its scheduled task";
                ResetLadderState.RecordIfCurrent(printer, 3, reason, result, TimeSpan.Zero, entry.Generation);
                if (!ResetLadderState.ScheduleEscalationIfCurrent(entry, 4, reason))
                {
                    C3DBridge.Printers.PrinterSendGate.UnblockDispatch();
                    ResetLadderState.ReleaseBridgeRestartClaim(claimedUtc, previousClaimUtc);
                    Program.Log($"[reset] {printer}: step 3 cancelled before ack — bridge NOT restarted, dispatch unblocked, restart claim released.");
                    continue;
                }
                if (!Current())
                {
                    C3DBridge.Printers.PrinterSendGate.UnblockDispatch();
                    ResetLadderState.ReleaseBridgeRestartClaim(claimedUtc, previousClaimUtc);
                    continue;
                }
                await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                    $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {result}", ct, "");
                if (!Current())
                {
                    C3DBridge.Printers.PrinterSendGate.UnblockDispatch();
                    ResetLadderState.ReleaseBridgeRestartClaim(claimedUtc, previousClaimUtc);
                    Program.Log($"[reset] {printer}: step 3 cancelled after ack — bridge NOT restarted, dispatch unblocked, restart claim released.");
                    return;
                }
                RestartBridgeProcess();
                return; // process is going away
            }
            else
            {
                // Step 4: printer reboot only if idle.
                if (live.State != "idle" && live.State != "error")
                {
                    result = $"{printer}: step 4 skipped — printer is {live.State}, reboot only if idle/error";
                    ResetLadderState.RecordIfCurrent(printer, 4, reason, result, TimeSpan.Zero, entry.Generation);
                }
                else if (!C3DBridge.Printers.PrinterSendGate.TryClaimNew(printer, "reset-escalation-step4", out var sendHolder))
                {
                    result = $"{printer}: step 4 printer reboot deferred — send in flight (job {sendHolder}), retry in 5 min; dispatch wins";
                    ResetLadderState.RecordIfCurrent(printer, 4, reason, result, TimeSpan.Zero, entry.Generation);
                    ResetLadderState.ScheduleEscalationIfCurrent(entry, 4, reason, DateTime.UtcNow + TimeSpan.FromMinutes(5));
                }
                else
                {
                    try
                    {
                        var freshLive = await adapter.GetStatusAsync(ct);
                        if (!Current() || IsPrintingOrPaused(freshLive.State)
                            || (freshLive.State != "idle" && freshLive.State != "error"))
                        {
                            result = $"{printer}: step 4 skipped at fire time — printer is {freshLive.State} or ladder cancelled; reboot only if idle/error";
                            ResetLadderState.RecordIfCurrent(printer, 4, reason, result, TimeSpan.Zero, entry.Generation);
                        }
                        else
                        {
                            var (ok, why, det) = adapter switch
                            {
                                BambuAdapter b => await ExecBambuRebootAsync(b, ct),
                                SnapmakerAdapter sn => await ExecSnapmakerRebootAsync(sn, ct),
                                _ => (false, $"Reboot not supported for '{adapter.Type}'.", ""),
                            };
                            result = $"{printer}: step 4 printer reboot {(ok ? "sent" : "failed")}: {(ok ? det : why)}"
                                + (ok ? "" : " Bambu MQTT system/reboot is unproven on X2D/P2S; FTPS 421 silence window (10 min, no connect) remains the fallback — single probe after, countdown on card.");
                            ResetLadderState.RecordIfCurrent(printer, 4, reason, result, TimeSpan.Zero, entry.Generation);
                        }
                    }
                    finally { C3DBridge.Printers.PrinterSendGate.Release(printer, "reset-escalation-step4"); }
                }
            }
            if (!Current()) continue;
            Program.Log($"[reset] {result} (reason: {reason})");
            await _dashboard.ReportControlAsync(LiveHost(adapter), "drop_all_reset", true,
                $"Reset ladder ack {DateTime.UtcNow:HH:mm:ss} UTC: {result}", ct, "");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Program.Log($"[reset] {entry.Printer}: escalation step {entry.NextStep} failed ({ex.Message}) — rescheduled in 5 min, not dropped.");
                ResetLadderState.ScheduleEscalationIfCurrent(entry, entry.NextStep, entry.Reason, DateTime.UtcNow + TimeSpan.FromMinutes(5));
            }
        }
    }

    private async Task HandleRestartBridgeControlAsync(FarmControl control, CancellationToken ct)
    {
        if (ResetBlockedByOff(control))
        {
            Program.Log($"[reset] restart_bridge ignored at execution — auto-reset OFF (source '{control.ResetSource}', set_unix {control.SetUnix}).");
            await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), control), control.Command, true,
                "Ignored: auto-reset OFF — automatic bridge restart is blocked.", ct, control.ControlId);
            return;
        }
        // 2026.1213.2044: verify the restart scheduled task
        // exists BEFORE acking success — a missing task used
        // to ack ok, restart nothing, and surface later as
        // an unexplained failed/empty restart_bridge.
        var taskCheck = RestartTaskExists();
        if (taskCheck is not null)
        {
            Program.Log($"[reset] restart_bridge FAILED: {taskCheck}");
            await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), control), control.Command, false,
                $"Restart bridge failed (bridge): {taskCheck} Bridge was not restarted.", ct, control.ControlId);
            return;
        }
        var reason = string.IsNullOrWhiteSpace(control.ResetReason)
            ? "dashboard restart bridge" : control.ResetReason.Trim();
        foreach (var adapter in _printers.All)
            ResetLadderState.Record(adapter.Name, 3, reason,
                $"{adapter.Name}: bridge restart requested from dashboard", TimeSpan.Zero);
        await _dashboard.ReportControlAsync(AckIp(_printers.All.FirstOrDefault(), control), control.Command, true,
            $"Restart bridge ack {DateTime.UtcNow:HH:mm:ss} UTC: restarting bridge process via its scheduled task (Admin context). Queue preserved; software redispatches after restart.", ct, control.ControlId);
        RestartBridgeProcess();
    }

    /// <summary>Null when the 'C3D Print Bridge' scheduled
    /// task exists; otherwise the plain failure reason.</summary>
    private static string? RestartTaskExists()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                "/Query /TN \"C3D Print Bridge\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return "could not run schtasks to verify the restart task.";
            if (!proc.WaitForExit(5000)) { try { proc.Kill(); } catch { } return "schtasks query timed out verifying the restart task."; }
            return proc.ExitCode == 0 ? null
                : $"scheduled task 'C3D Print Bridge' not found (schtasks exit {proc.ExitCode}).";
        }
        catch (Exception ex)
        {
            return $"could not verify restart scheduled task: {ex.Message}";
        }
    }

    /// <summary>Detached restart via the bridge's own scheduled
    /// task (End, zero-check, Run) so the new process keeps the
    /// Admin/Highest context and DPAPI key access. Never SYSTEM.</summary>
    private static void RestartBridgeProcess()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"Start-Sleep -Seconds 2; schtasks /End /TN 'C3D Print Bridge'; Start-Sleep -Seconds 3; schtasks /Run /TN 'C3D Print Bridge'\"")
            { CreateNoWindow = true, UseShellExecute = false };
            System.Diagnostics.Process.Start(psi);
            Program.Log("[reset] Bridge restart issued via scheduled task 'C3D Print Bridge' (detached).");
        }
        catch (Exception ex)
        {
            Program.Log($"[reset] Bridge restart could not be issued: {ex.Message}");
        }
    }

}
