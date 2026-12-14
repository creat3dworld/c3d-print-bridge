// C3D Print Bridge — Bambu Lab adapter (local LAN mode).
//
// PROTOCOL (community-documented; see README sources):
//   MQTT: printer IP, port 8883, TLS, username "bblp", password =
//     the printer's LAN access code from its own screen. The printer
//     certificate is self-signed, so validation is skipped — this
//     connection is LAN-only and gated by the access code.
//   Topics: subscribe device/{serial}/report, publish
//     device/{serial}/request. A "pushall" request asks the printer
//     for a full status report.
//   FTPS: implicit TLS on port 990, same credentials. Uploads land
//     in /cache on the printer's storage.
//   Report JSON (defensively parsed — missing fields mean
//     "unverifiable", never a guess):
//     print.gcode_state: RUNNING / PREPARE / PAUSE / IDLE / FINISH / FAILED
//     print.mc_percent, print.mc_remaining_time
//     print.ams.ams[].tray[]: tray_type, tray_color (hex, RGB or
//       RRGGBBAA — alpha LAST). With exactly one populated tray, that tray is the
//       loaded filament. With several populated trays, the active
//       tray cannot be determined from this data, so AMS is
//       reported as unknown rather than guessed.
//
// KNOWN LIMITS (honest, by design):
// - FTPS uploads go through curl.exe (session reuse + PBSZ/PROT),
//   because Bambu printers on current firmware refuse the fresh
//   data-channel TLS session the built-in SslStream uploader opens
//   (proven live Nov 3, 2026: 90MB via curl succeeded where the
//   built-in uploader failed on the same printer). The built-in
//   uploader remains only as a fallback when curl.exe is absent.
//   A refused upload fails the job with that reason and never
//   pretends success.
// - The "project_file" start command shape follows community
//   integrations; the first real print through the bridge must
//   verify it (see SETUP.md "first-print check"). If the printer
//   rejects the command, the job fails with the reason.
// - Still images (2275, best-effort, + RTSP grab Oct 30,
//   2026): P2S/X2D do NOT serve the P1/A1-style HTTP JPEG
//   endpoint, so auto-discovery of that URL always fails for
//   them (proven live: HTTP JPEG unreachable on both). Their
//   camera is an RTSPS stream on port 322, and a single frame
//   is grabbed with the ffmpeg executable installed beside
//   the bridge (C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe,
//   else ffmpeg on PATH) using the printer's LAN access code
//   (the same code MQTT already uses; the stream URL embeds
//   it, so it is NEVER logged). A grabbed frame must look
//   like a JPEG (SOI marker, 100 bytes - 2 MB) or it is
//   discarded, never forwarded. Snapshots otherwise come from
//   an owner-set snapshot_url, if one is configured.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MQTTnet;
using MQTTnet.Client;

namespace C3DBridge.Printers;

public sealed class BambuAdapter : IPrinterAdapter, IBedCleanState
{
    private PrinterConfig _cfg;
    private readonly int _mqttPort;
    // 2026.1112.2143-printer-access-codes — whether the last
    // MQTT connect attempt was refused as unauthorized (login
    // denied on a stale access code). Set only by a definitive
    // NotAuthorized answer; cleared on any successful report
    // or when a new code is adopted. Feeds AccessCodeStatus,
    // the verdict the dashboard alerts on — a timeout or a
    // dropped connection leaves the previous verdict alone.
    private bool _lastAuthDenied;
    /// <summary>SECOND-ADDRESS FALLBACK (2026.1129.1775):
    /// the "host:port" live reports last came from, so a
    /// switch to (or back from) the second address is logged
    /// once per change instead of once per status tick.</summary>
    private string? _lastReportAddress;
    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// when the last Bambu MQTT push report arrived
    /// (DateTime.MinValue = none yet). Set on every
    /// successful pushall answer in FetchReportAsync —
    /// ANY message on the report topic, whether or not
    /// it parses into a usable report. It is the
    /// transport clock, not the live-state clock: a feed
    /// delivering only bare fragments keeps this fresh
    /// while the dashboard starves (see
    /// LastLivePushUtc).</summary>
    public DateTime LastPushUtc { get; private set; } = DateTime.MinValue;
    /// <summary>MQTT-PUSH RECOVERY (2026.1119.1748):
    /// when the last LIVE report arrived — a fetched
    /// message that parsed into a report carrying
    /// actual printer telemetry (see HasLiveTelemetry).
    /// A bare fragment (gcode_state + subtask_id only)
    /// updates LastPushUtc but never this: the P2S
    /// answered every poll with one on Nov 19, 2026,
    /// so LastPushUtc stayed fresh, the watchdog stayed
    /// quiet, and the dashboard got no live AMS or
    /// state. The watchdog and the self-test's mqtt_push
    /// check read this, not LastPushUtc — a feed that
    /// delivers messages but no usable state counts as
    /// silent.</summary>
    public DateTime LastLivePushUtc { get; private set; } = DateTime.MinValue;
    /// <summary>TIMELAPSE (Bridge V2b, §F.45): the printer's
    /// own timelapse setting from its last push report
    /// (`print.ipcam.timelapse`: enable/disable). Null when
    /// never reported. Informational only — the send flag is
    /// what decides whether a bridge-started print produces
    /// a timelapse.</summary>
    public bool? IpcamTimelapseEnabled { get; private set; }
    /// <summary>TIMELAPSE + FIRST-LAYER (Bridge V2b, §F.37/
    /// §F.45): the flags the last StartPrintAsync sent, so the
    /// FarmPoller can record per job what was enabled at send.
    /// Null before the first send.</summary>
    public bool? LastSendTimelapseEnabled { get; private set; }
    public bool? LastSendLayerInspectEnabled { get; private set; }
    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery):
    /// the adapter's last live report, for the wake
    /// orchestrator — the live MQTT push clock above.</summary>
    public DateTime LastLiveReportUtc => LastLivePushUtc;
    /// <summary>BRIDGE PRIORITY (2026.1111.2142): true
    /// when the dashboard's machine-config owned_printers
    /// does NOT list this printer's IP — the dashboard
    /// assigned it to another bridge, so this bridge
    /// defers: no MQTT connection of any kind to this
    /// printer (status poll, push recovery, start/pause/
    /// cancel/lights/home/reboot publish). Set by the
    /// Worker from MachineConfigSync whenever ownership
    /// is (re-)fetched; flipping it takes effect on the
    /// next poll with no restart. False before the first
    /// machine-config fetch (fail-open: ownership unknown
    /// yet, so the bridge behaves as before).</summary>
    public bool Deferred { get; set; }
    /// <summary>BRIDGE PRIORITY (2026.1111.2142): the
    /// reason a deferred printer reports offline / refuses
    /// a command. Deliberately generic about WHO owns it:
    /// machine-config serves owned_printers only, never a
    /// per-printer owner map, so this bridge was never told
    /// which bridge owns it.</summary>
    public string DeferredDetail => $"Printer '{Name}' ({Ip}) is deferred to the dashboard-assigned owner — this bridge does not own it (machine-config owned_printers), so it does not connect to its MQTT broker.";
    // 2026.1105-push-log: last push summary written to the log, so each
    // printer answer is recorded once per change (and once on the first
    // push) instead of once per status poll.
    private string? _lastPushSummary;
    // 2026.1105-gate-light: last printer-confirmed chamber-light
    // mode ("on" / "off") and when it was observed, read from
    // the push report's lights_report — never from a command
    // this bridge sent. "unknown" until a report actually
    // carries lights_report. The pre-snapshot light ensure
    // below is throttled on these two fields.
    private string _verifiedLightMode = "unknown";
    private DateTime _verifiedLightUtc = DateTime.MinValue;
    private DateTime _lastLightEnsureUtc = DateTime.MinValue;
    private bool _lastLightEnsureOk;
    // 2026.1205-farm-firmware: installed firmware
    // version, live-read via MQTT get_version (see
    // QueryFirmwareVersionAsync). Cached like the U1
    // nozzle-diameter cache: a version never changes
    // mid-print, so the status tick never pays for a
    // second MQTT connect. _firmwareVersionAt stamps
    // the last SUCCESSFUL read (refresh at most every
    // 60 min); _firmwareVersionAttemptAt stamps the
    // last ATTEMPT (retry an unknown version at most
    // every 10 min). "" = never reported — never
    // guessed, never defaulted.
    private string _firmwareVersion = "";
    private DateTime _firmwareVersionAt = DateTime.MinValue;
    private DateTime _firmwareVersionAttemptAt = DateTime.MinValue;
    /// <summary>Last live-read installed firmware
    /// version (ota sw_ver), "" when never reported.</summary>
    public string FirmwareVersion => _firmwareVersion;
    // 2026.1205-0359-mixed-fleet-versions: the RAW
    // info.module[] array from the last successful
    // get_version reply, forwarded verbatim so the
    // dashboard can extract ota.sw_ver itself. Cached
    // with the same timestamps as _firmwareVersion (a
    // version never changes mid-print): populated only
    // on a successful read, never guessed. The dashboard
    // prefers this array and falls back to the parsed
    // FirmwareVersion string.
    private IReadOnlyList<FirmwareModule> _firmwareModules = Array.Empty<FirmwareModule>();
    /// <summary>The raw info.module[] entries from the
    /// last successful get_version reply (name + sw_ver
    /// per module), empty when never reported.</summary>
    public IReadOnlyList<FirmwareModule> FirmwareModules => _firmwareModules;
    /// <summary>Chamber-light mode the printer itself last
    /// reported (lights_report): "on" / "off" / "unknown".</summary>
    public string VerifiedLightMode => _verifiedLightMode;
    /// <summary>Unix time the verified light mode was last
    /// observed; 0 = never observed.</summary>
    public long VerifiedLightUnix => _verifiedLightUtc == DateTime.MinValue
        ? 0 : new DateTimeOffset(_verifiedLightUtc).ToUnixTimeSeconds();
    // 2026.1202.1785-fleet-hub-parity (G11): bed-confirm
    // state, owned by this adapter and surfaced on the
    // status push (CONTRACT.md §D.2 / §F.1). "unknown" =
    // no finished print seen since bridge start;
    // "awaiting_confirm" = a print finished or failed and
    // the bed has not been confirmed clear since (the
    // FarmPoller holds the next Bambu job on `bed-clean`
    // until confirmed or the 30-minute auto-release);
    // "confirmed" = confirmed clear — by the bed_clean
    // control, by the auto-release, or by a new print's
    // native start-time foreign-object check passing
    // (that check IS the automatic, fast detection of a
    // clear bed; there is no snapshot comparison
    // anywhere in this build). _bedCleanAwaitingSinceUtc
    // stamps when the print finished, so the poller can
    // bound the hold; _bedCleanConfirmedUtc stamps the
    // last confirmation (MinValue = never).
    private string _bedCleanState = "unknown";
    private DateTime _bedCleanAwaitingSinceUtc = DateTime.MinValue;
    private DateTime _bedCleanConfirmedUtc = DateTime.MinValue;
    // 2026.1203.1787-bed-clear-recheck: WHICH real signal
    // confirmed the bed clear — exactly one of
    // "bed_clean_control" / "print_started" /
    // "auto_release_30min" / "printer_complete" (see
    // MarkBedCleanConfirmed); "" when never confirmed.
    // Sent on the status push so the dashboard can name
    // the signal as the provenance of the bed-clear pass
    // it writes; a confirmation with no named signal
    // never becomes a pass there.
    private string _bedCleanConfirmedBy = "";
    private string _bedVisualState = ""; private int _bedVisualConfidence; private string _bedVisualReason = ""; private long? _bedVisualUnix; private string _bedVisualModel = "";
    public string BedVisualState => _bedVisualState; public int BedVisualConfidence => _bedVisualConfidence; public string BedVisualReason => _bedVisualReason; public long? BedVisualUnix => _bedVisualUnix; public string BedVisualModel => _bedVisualModel;
    public void MarkBedVisual(string state, int confidence, string reason, string model) { _bedVisualState = state; _bedVisualConfidence = confidence; _bedVisualReason = reason; _bedVisualModel = model; _bedVisualUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
    /// <summary>G11: current bed-confirm state —
    /// "unknown" / "awaiting_confirm" / "confirmed".</summary>
    public string BedCleanState => _bedCleanState;
    /// <summary>2026.1203.1787-bed-clear-recheck: the
    /// signal that confirmed the bed clear —
    /// "bed_clean_control" / "print_started" /
    /// "auto_release_30min" / "printer_complete", "" when
    /// never confirmed.</summary>
    public string BedCleanConfirmedBy => _bedCleanConfirmedBy;
    /// <summary>G11: when the print that left the bed
    /// awaiting confirmation finished; MinValue when the
    /// state is not awaiting_confirm.</summary>
    public DateTime BedCleanAwaitingSinceUtc => _bedCleanAwaitingSinceUtc;
    /// <summary>G11: Unix seconds the bed was last
    /// confirmed clear; null when never confirmed.</summary>
    public long? BedCleanConfirmedUnix => _bedCleanConfirmedUtc == DateTime.MinValue
        ? null : new DateTimeOffset(_bedCleanConfirmedUtc).ToUnixTimeSeconds();
    /// <summary>G11: a print finished or failed on this
    /// printer — the bed now awaits confirmation. Called
    /// by the FarmPoller at the terminal transitions it
    /// already observes. Idempotent: re-marking while
    /// already awaiting keeps the ORIGINAL finish time,
    /// so the 30-minute auto-release is measured from
    /// the first finish, never reset by a re-mark.</summary>
    public void MarkPrintFinished()
    {
        if (_bedCleanState == "awaiting_confirm") return;
        _bedCleanState = "awaiting_confirm";
        _bedCleanAwaitingSinceUtc = DateTime.UtcNow;
    }
    /// <summary>G11: the bed is confirmed clear — by the
    /// bed_clean control, by the 30-minute auto-release,
    /// by a print confirming started (the printer's own
    /// start-time foreign-object check passed, which is
    /// the automatic detection of a clear bed), or by the
    /// operator tapping Complete on the printer's own
    /// screen (2026.1207.2248-bed-clear-printer-complete:
    /// the native word went FINISH -> IDLE, source
    /// "printer_complete").
    /// 2026.1203.1787-bed-clear-recheck: `source` names
    /// the real signal — exactly "bed_clean_control",
    /// "print_started", "auto_release_30min", or
    /// "printer_complete". Any other word stores ""
    /// (never an invented signal): the dashboard writes
    /// its bed-clear pass only from one of the four
    /// words.</summary>
    public void MarkBedCleanConfirmed(string source = "")
    {
        _bedCleanState = "confirmed";
        _bedCleanConfirmedUtc = DateTime.UtcNow;
        _bedCleanAwaitingSinceUtc = DateTime.MinValue;
        _bedCleanConfirmedBy = source is "bed_clean_control" or "print_started" or "auto_release_30min" or "printer_complete" or "visual_ai" ? source : "";
    }
    /// <summary>G11: a print on this printer confirmed
    /// started — the native start-time check passed, so
    /// the bed was clear at start. Same effect as a
    /// confirm; called by the FarmPoller when the monitor
    /// first sees printing.</summary>
    public void MarkPrintStarted() => MarkBedCleanConfirmed("print_started");
    /// <summary>2026.1203.1793-bedstate-ip: restore the
    /// bed-clean hold from the persisted store
    /// (BedCleanStateStore) after a bridge restart — the
    /// finish time IS the observed finish time the store
    /// recorded before the restart, never invented. Only
    /// "awaiting_confirm" with a real finish time is
    /// accepted; anything else (including a MinValue time)
    /// leaves the state untouched. A hold already
    /// awaiting keeps its ORIGINAL finish time, so a
    /// re-restore can never push the 30-minute bound
    /// later. "confirmed" is never restored: the dashboard
    /// already holds the pass from the confirmed push,
    /// and the next finish re-marks awaiting_confirm.</summary>
    public void RestoreBedCleanState(string state, DateTime awaitingSinceUtc)
    {
        if (!string.Equals((state ?? "").Trim(), "awaiting_confirm", StringComparison.OrdinalIgnoreCase)) return;
        if (awaitingSinceUtc == DateTime.MinValue) return;
        if (_bedCleanState == "awaiting_confirm") return;
        _bedCleanState = "awaiting_confirm";
        _bedCleanAwaitingSinceUtc = awaitingSinceUtc;
        _bedCleanConfirmedUtc = DateTime.MinValue;
        _bedCleanConfirmedBy = "";
    }
    // Camera auto-discovery (2275, retry 2026.1118.2137 B3):
    // last attempt time — a re-run is allowed at most once per
    // 10 minutes per printer (SnapshotRules.DiscoveryDue), never
    // on every snapshot tick. See TryAutoDiscoverSnapshotUrlAsync.
    private string? _discoveredSnapshotUrl;
    private bool _logged6000Skip;
    private DateTime _lastAutoDiscoveryUtc = DateTime.MinValue;
    private bool _rtspGrabWorks;
    private DateTime _lastRtspGrabFailure = DateTime.MinValue;
    // AUTO BED CHECK (2026.1118.2137, B2): reason the last
    // snapshot attempt returned null (SnapshotRules code), or
    // null when the last attempt succeeded. Set on EVERY null
    // return from TryGetSnapshotAsync / TryGrabRtspFrameAsync.
    private string? _lastSnapshotError;
    /// <summary>Reason the last snapshot attempt returned null
    /// (SnapshotRules code); null when the last attempt
    /// succeeded or none has been attempted.</summary>
    public string? LastSnapshotError => _lastSnapshotError;
    /// <summary>True when a snapshot URL is known for this
    /// printer: owner-set or auto-discovered in this run.</summary>
    public bool HasKnownSnapshotUrl =>
        !string.IsNullOrWhiteSpace(_cfg.SnapshotUrl) ||
        !string.IsNullOrWhiteSpace(_discoveredSnapshotUrl);
    public string SnapshotSource => _discoveredSnapshotUrl is not null || _cfg.SnapshotAutoDiscovered
        ? "auto_discovered_bambu_http" : _rtspGrabWorks
        ? "bambu_rtsp_grab" : "owner_snapshot_url";
    // Feed (2276): no live feed is reported here - still
    // snapshots only. Still snapshots now come from the RTSP
    // frame grab (see TryGetSnapshotAsync) when no HTTP JPEG
    // URL exists; the grab is a still, not a stream.
    public string FeedType => "none";
    public string? FeedUrl => null;
    public Task<string?> TryAutoDiscoverFeedAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    public string Name => _cfg.Name;
    public string Type => _cfg.Type;
    public string Ip => _cfg.Ip;
    public string? SecondAddress => _cfg.SecondAddress;
    /// <summary>IP AUTO-FIX (2026.1130.1780, §F.17): the host
    /// live MQTT reports last came from (NoteReportAddress) —
    /// the address the printer verified by serial at. Null
    /// until the first live report this run; the configured
    /// Ip is never substituted for it, so callers can tell
    /// "no live proof yet" from "live at the configured
    /// address".</summary>
    public string? LiveIp => string.IsNullOrWhiteSpace(_lastReportAddress)
        ? null
        : PrinterAddressFallback.HostPart(_lastReportAddress);
    /// <summary>Camera hosts for this printer, in try order
    /// (2026.1206.1801, serial-camera-fix): the live-verified
    /// address first when one is known, then the
    /// dashboard-recorded address (2026.1206.1803,
    /// queue-clearing item 9 — the recorded rung MQTT/FTPS/
    /// self-test already had; the camera ladder was the only
    /// one without it), then the configured primary, then the
    /// recorded second address — the same ladder MQTT/FTPS
    /// use (PrinterAddressFallback.CameraHosts).</summary>
    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 9): the
    /// dashboard-recorded address for this printer
    /// (machine-config printer_ip, serial-matched — set by
    /// the Worker from MachineConfigSync.RecordedPrinters via
    /// SelfTest.ResolveRecordedIp at the snapshot entry
    /// points). Null until the Worker sets it; CameraHosts
    /// skips a null rung, so a printer with no recorded
    /// address behaves exactly as before.</summary>
    private string? _recordedIp;
    public string? RecordedIp
    {
        get => _recordedIp;
        set { _recordedIp = value; BindFtpsPool(); }
    }
    internal string FtpsCanonicalKey =>
        !string.IsNullOrWhiteSpace(SerialKey) ? "serial:" + SerialKey.Trim() : "name:" + Name;
    internal void BindFtpsPool() =>
        FtpsPool.BindPrinter(FtpsCanonicalKey, Name, "name:" + Name, "Bambu " + Name, "Bambu Lab " + Name, Ip, _cfg.SecondAddress, LiveIp, _recordedIp, SerialKey, string.IsNullOrWhiteSpace(SerialKey) ? null : "serial:" + SerialKey.Trim());
    public IReadOnlyList<string> CameraHosts() =>
        PrinterAddressFallback.CameraHosts(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp);
    /// <summary>RTSP stream URL for one camera host
    /// (2026.1206.1801, serial-camera-fix): the URL is built
    /// per host now, never once from the configured IP — the
    /// grab tries each camera host in turn. Pure string
    /// building, so the harness pins the shape without a
    /// printer. The URL embeds the LAN access code, so it is
    /// NEVER logged — callers build it in memory only.</summary>
    public static string BuildRtspStreamUrl(string host, string accessCode) =>
        $"rtsps://bblp:{accessCode}@{host}:322/streaming/live/1";
    /// <summary>HTTP JPEG probe URL for one camera host
    /// (2026.1206.1801, serial-camera-fix): the P1/A1-style
    /// endpoint, tried at each camera host in turn. Pure
    /// string building, so the harness pins the shape without
    /// a printer.</summary>
    public static string BuildJpegSnapshotUrl(string host) =>
        $"http://{host}:6000/recording/JPG/snapshot.jpg";
    // 2026.1030.1511-farm-dedupe: Bambu identity is the factory serial.
    public string SerialKey => _cfg.Serial ?? "";

    public BambuAdapter(PrinterConfig cfg)
    {
        _cfg = cfg;
        _mqttPort = cfg.Port ?? 8883;
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B8a):
        // seed the live-report address from the persisted
        // last-known store (printer-last-known.json, written
        // by NoteReportAddress on every live-address change):
        // a bridge restart must not revert to the stale
        // configured primary when the printer has moved
        // (P2S .125 -> .127 — the ladder never tried .127
        // when LiveIp was null on a fresh start).
        try
        {
            var known = LastKnownStateStore.ForAppDir(Config.AppDir).Get(cfg.Serial ?? "");
            if (known is not null && !string.IsNullOrWhiteSpace(known.Ip)
                && !string.Equals(known.Ip, cfg.Ip, StringComparison.OrdinalIgnoreCase))
                _lastReportAddress = known.Ip + ":" + _mqttPort;
        }
        catch { /* a corrupt store never blocks construction */ }
        // 2026.1129.1777-access-code-persist — the code this
        // adapter was BUILT with (the disk value at build
        // time), kept apart from the runtime code: PrinterRegistry
        // .Reload() re-applies an adopted code only when the
        // rebuilt disk code is unchanged from this value (or
        // empty) — a deliberately changed disk code stands.
        _configAccessCode = cfg.AccessCode ?? "";
        BindFtpsPool();
    }

    /// <summary>2026.1129.1777-access-code-persist — the LAN
    /// code this adapter was built with (its disk-config value
    /// at construction), before any dashboard adoption. See
    /// PrinterRegistry.Reload.</summary>
    public string ConfigAccessCode => _configAccessCode;
    private readonly string _configAccessCode;

    /// <summary>2026.1129.1777-access-code-persist — whether
    /// the last MQTT connect attempt was refused as
    /// unauthorized (the _lastAuthDenied flag). Read by
    /// PrinterRegistry.Reload so a rebuild preserves the
    /// rejection verdict along with the code.</summary>
    public bool LastAuthDenied => _lastAuthDenied;

    /// <summary>2026.1129.1777-access-code-persist — the MQTT
    /// port this adapter connects on (the config port, or
    /// 8883). Read by the Worker's local-code fallback and
    /// verify tests so they test at the same port the
    /// adapter itself uses.</summary>
    public int MqttPort => _mqttPort;

    // 2026.1112.2143-printer-access-codes — the LAN code this
    // adapter currently has in memory (local config, or a
    // dashboard code adopted by UpdateAccessCode). Never
    // logged. Since 2026.1129.1777-access-code-persist it IS
    // written to the local config — but only after it first
    // authenticates (Worker persist-on-proof); an adopted
    // code that has never authenticated stays in memory only.
    public string CurrentAccessCode => _cfg.AccessCode ?? "";

    // 2026.1112.2143-printer-access-codes — adopt a code the
    // dashboard served (Worker.RequestAccessCodesAsync). The
    // code is kept in memory until it first authenticates;
    // the Worker then persists it to the local config as the
    // last proven code (2026.1129.1777-access-code-persist).
    // It is never logged. Whitespace is
    // stripped here as well as in the dashboard, so a pasted
    // code with a space or line break can never reach the
    // printer (a stray line break in a Bambu access code can
    // inject FTP commands). The previous denial (if any) was
    // about the old code, so it clears with the adoption.
    public void UpdateAccessCode(string code)
    {
        var clean = string.Concat((code ?? "").Where(c => !char.IsWhiteSpace(c)));
        _cfg = _cfg with { AccessCode = clean };
        _lastAuthDenied = false;
    }

    /// <summary>2026.1129.1777-access-code-persist — restore
    /// a runtime-adopted code (with its denial flag) onto a
    /// freshly rebuilt adapter. Used ONLY by
    /// PrinterRegistry.Reload: the code + verdict the old
    /// adapter held are carried across the rebuild instead
    /// of being thrown away with it. Unlike
    /// UpdateAccessCode, this does NOT clear the denial —
    /// a code the printer refused before the rebuild is
    /// still a refused code after it.</summary>
    /// <summary>2026.1213.1540-shipping-api-menu-ftps-live-ip:
    /// carry the live-verified + dashboard-recorded address
    /// across a PrinterRegistry.Reload rebuild, like the
    /// adopted access code. Reload dropped both, so a rebuilt
    /// P2S adapter lost LiveIp 10.0.0.127 (the last-known seed
    /// needs a config serial, and RecordedIp only refreshes on
    /// snapshot attempts) and FTPS fell back to the stale
    /// configured 10.0.0.125. Only fills blanks / replaces a
    /// stale seed: a live address this adapter already proved
    /// itself is never overwritten by the carried one.</summary>
    public void RestoreLiveAddress(string? liveIp, string? recordedIp)
    {
        if (string.IsNullOrWhiteSpace(_lastReportAddress) && !string.IsNullOrWhiteSpace(liveIp))
            _lastReportAddress = PrinterAddressFallback.HostPart(liveIp) + ":" + _mqttPort;
        if (string.IsNullOrWhiteSpace(_recordedIp) && !string.IsNullOrWhiteSpace(recordedIp))
            _recordedIp = recordedIp;
        BindFtpsPool();
    }

    /// <summary>2026.1213.1620-wake-live-ip-latch-clear:
    /// adopt a live-proved address from a fresh status
    /// report before a wake/command. RestoreLiveAddress only
    /// fills blanks, so a stale last-known seed (P2S
    /// 10.0.0.125) survived while live reports came from
    /// 10.0.0.127 and wake commands tried the stale host.
    /// The status Ip is LiveIp ?? configured, so a differing
    /// status Ip is live proof; adopt it and persist.</summary>
    public void AdoptLiveAddress(string? ip)
    {
        var host = PrinterAddressFallback.HostPart(ip);
        if (string.IsNullOrWhiteSpace(host)) return;
        var oldConfigured = _cfg.Ip;
        _lastReportAddress = host + ":" + _mqttPort;
        // 2026.1213.1646-live-ip-authoritative: live-proved address becomes the
        // config PRIMARY (old primary kept as second
        // address), in memory and persisted — preserving
        // serial/access code/every other field (record
        // `with`, Config.Load/Save re-protects secrets).
        // Before this, configured stayed stale .125 and
        // every config-keyed lookup (ownership, dispatch
        // by IP, device-config push) kept serving it.
        if (!string.Equals(host, oldConfigured, StringComparison.OrdinalIgnoreCase))
        {
            _cfg = _cfg with { Ip = host, SecondAddress = PrinterAddressFallback.NormalizeSecondAddress(oldConfigured, host) ?? _cfg.SecondAddress };
            try
            {
                var (loaded, _) = Config.Load();
                if (loaded is not null)
                {
                    var printers = loaded.Printers.ToList();
                    var idx = printers.FindIndex(p => !string.IsNullOrWhiteSpace(p.Serial) && !string.IsNullOrWhiteSpace(_cfg.Serial)
                        && string.Equals(p.Serial!.Trim(), _cfg.Serial!.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (idx < 0) idx = printers.FindIndex(p => string.Equals(p.Name, Name, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0 && !string.Equals(printers[idx].Ip, host, StringComparison.OrdinalIgnoreCase))
                    {
                        printers[idx] = printers[idx] with { Ip = host, SecondAddress = PrinterAddressFallback.NormalizeSecondAddress(printers[idx].Ip, host) ?? printers[idx].SecondAddress };
                        Config.Save(loaded with { Printers = printers });
                        Program.Log($"[Bambu] Printer '{Name}': stored config IP promoted {oldConfigured} -> {host} (access code preserved, old kept as second address).");
                    }
                }
            }
            catch (Exception ex) { Program.Log($"[Bambu] Printer '{Name}': live address {host} adopted in memory; config persist failed ({ex.Message})."); }
        }
        BindFtpsPool();
        try { LastKnownStateStore.ForAppDir(Config.AppDir).RecordLiveIp(_cfg.Serial, host, DateTime.UtcNow); } catch { }
        Program.Log($"[Bambu] Printer '{Name}': adopted live address {host} for wake/commands (configured {_cfg.Ip}).");
    }

    public void RestoreAdoptedCode(string code, bool authDenied)
    {
        var clean = string.Concat((code ?? "").Where(c => !char.IsWhiteSpace(c)));
        _cfg = _cfg with { AccessCode = clean };
        _lastAuthDenied = authDenied;
    }

    // 2026.1112.2143-printer-access-codes — the LAN-code
    // verdict for this printer (contract §D.2): "" when this
    // bridge is deferred (it does not connect, so it has no
    // verdict); "missing" when no code is configured;
    // "rejected" when the configured code was refused;
    // "ok" otherwise.
    public string AccessCodeStatus => Deferred ? ""
        : string.IsNullOrWhiteSpace(_cfg.AccessCode) ? "missing"
        : _lastAuthDenied ? "rejected" : "ok";

    private (bool Ok, string Reason) CheckIdentity()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Serial))
            return (false, $"Printer '{Name}': no serial number in config — MQTT topics need the printer serial.");
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
            return (false, $"Printer '{Name}': no LAN access code in config — read it from the printer's screen (see SETUP.md).");
        return (true, "");
    }

    // 2026.1105-push-log: record a printer push answer once per change
    // (and once on the first push). Logging only: no state, gate, or
    // status value changes here.
    private void LogPushSummary(string summary)
    {
        if (string.Equals(summary, _lastPushSummary, StringComparison.Ordinal)) return;
        _lastPushSummary = summary;
        Program.Log($"[Bambu] Push {Name} ({Ip}): {summary}");
    }

    // HARD TIMEOUT (2026.1211.2205): every status poll, any
    // caller, capped 8s cancel / 10s abandon.
    public async Task<PrinterStatus> GetStatusAsync(CancellationToken ct)
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(TimeSpan.FromSeconds(8));
        var poll = GetStatusInnerAsync(pollCts.Token);
        try { return await poll.WaitAsync(TimeSpan.FromSeconds(10), ct); }
        catch (TimeoutException) { _ = poll.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted); return Offline($"Printer '{Name}' status poll timed out after 10s (hard cap)."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Offline($"Printer '{Name}' status poll timed out after 8s."); }
    }

    private async Task<PrinterStatus> GetStatusInnerAsync(CancellationToken ct)
    {
        // BRIDGE PRIORITY (2026.1111.2142): deferred — do
        // not connect. A Bambu MQTT broker allows one
        // client per printer, so connecting here would
        // fight the owning bridge for the session. The
        // status is "offline" with the deferral as the
        // detail (never a guessed state), so the dashboard
        // shows this bridge standing aside and the owning
        // bridge's live report is the one that counts.
        if (Deferred) return Offline(DeferredDetail);

        var (ok, reason) = CheckIdentity();
        if (!ok) return Offline(reason);

        var report = await FetchReportAsync(ct);
        if (report is null) LogPushSummary("no report (printer did not answer the push request)");
        if (report is null)
            return Offline($"Could not reach printer '{Name}' at {_cfg.Ip}:{_mqttPort} (MQTT). Check the IP, Developer/LAN mode, and the access code.");

        try
        {
            using var doc = JsonDocument.Parse(report);
            var root = doc.RootElement;
            if (!root.TryGetProperty("print", out var print))
                return Offline($"Printer '{Name}' returned a report without print state.");

            // MQTT-PUSH RECOVERY (2026.1119.1748): a message
            // that parses into a live report refreshes the
            // live clock; a bare fragment does not, so the
            // watchdog can see a feed that delivers messages
            // but no usable state.
            if (HasLiveTelemetry(print))
                LastLivePushUtc = DateTime.UtcNow;

            var gcodeState = print.TryGetProperty("gcode_state", out var gs) ? gs.GetString() ?? "" : "";
        // 2026.1105-push-log: record what the printer actually answered
        // (logging only). print_error is logged when nonzero; HMS entries
        // are logged as code:attr; subtask_id and gcode_state always.
        var subtaskId = print.TryGetProperty("subtask_id", out var st)
            ? (st.ValueKind == JsonValueKind.String ? st.GetString() ?? "" : st.GetRawText())
            : "";
        var printError = 0u;
        if (print.TryGetProperty("print_error", out var pe))
            {
                if (pe.ValueKind == JsonValueKind.Number && pe.TryGetUInt32(out var peNum)) printError = peNum;
                else if (pe.ValueKind == JsonValueKind.String) TryParsePrintError(pe.GetString(), out printError);
            }
        var failReason = 0u;
        if (print.TryGetProperty("fail_reason", out var fr))
            {
                if (fr.ValueKind == JsonValueKind.Number && fr.TryGetUInt32(out var frNum)) failReason = frNum;
                else if (fr.ValueKind == JsonValueKind.String) TryParsePrintError(fr.GetString(), out failReason);
            }
        var hmsText = "";
        // FARM REWRITE (2026.1117.2136, B3): the full 16-digit
        // HMS code is attr (8 hex) + code (8 hex). The old
        // code canonicalized the CODE half, so the bed watch
        // could never match 0300-8017 — that value lives in
        // the ATTR half. Canonicalize attr for the 8-digit
        // HmsCodes (the bed watch reads those), and attr+code
        // for the full HmsFullCodes. A half that cannot be
        // canonicalized is dropped, never guessed. Never
        // diagnose from an 8-digit prefix alone: the Nov 17
        // readings were wrong (0500_0400 = download/file
        // errors not AMS; 0C00_0100 on the P2S = toolhead
        // camera not lidar).
        var hmsCodes = new List<string>();
        var hmsFullCodes = new List<string>();
        if (print.TryGetProperty("hms", out var hms) && hms.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in hms.EnumerateArray())
                    {
                        var code = entry.TryGetProperty("code", out var hc) ? hc.GetRawText() : "?";
                        var attr = entry.TryGetProperty("attr", out var ha) ? ha.GetRawText() : "?";
                        hmsText += (hmsText.Length == 0 ? "" : ",") + code + ":" + attr;
                        var canon = CanonicalHmsCodeAttr(attr);
                        if (canon is not null && !hmsCodes.Contains(canon, StringComparer.OrdinalIgnoreCase))
                            hmsCodes.Add(canon);
                        var full = CanonicalHmsFullCode(attr, code);
                        if (full is not null && !hmsFullCodes.Contains(full, StringComparer.OrdinalIgnoreCase))
                            hmsFullCodes.Add(full);
                    }
                }
        // FARM REWRITE (2026.1117.2136, B2/B3) as extended by
        // 2026.1204.1798-aux-reach: the aux-nozzle feed — the
        // external spool (print.vt_tray, tray 254) OR a
        // populated AMS tray on the unit plumbed to the aux
        // nozzle (AMS2 on the shop X2D, per ams_nozzle_map).
        // The X2D's aux nozzle has no AMS by default, so the
        // pre-send verifier refuses a nozzle-2 job unless
        // this reports a loaded spool. ParseAms runs first
        // here so the same parsed AMS state feeds both this
        // verdict and the status record below (one traversal,
        // never two).
        var amsState = ParseAms(print);
        var (auxVerified, auxMaterial, auxColor) = ParseAuxFeed(print, AuxFeedAmsUnit(), amsState);
        var pushSummary = $"gcode_state={gcodeState} subtask_id={subtaskId}"
            + (printError != 0 ? $" print_error={printError}" : "")
            + (hmsText.Length > 0 ? $" hms=[{hmsText}]" : "");
        LogPushSummary(pushSummary);
        // 2026.1105-gate-light: record the printer-confirmed
        // chamber-light mode from this same fresh report, so
        // the status push carries the light as the printer
        // reports it (with its age), not as a command this
        // bridge once sent. A report without lights_report
        // leaves the previous observation untouched — its
        // timestamp then shows how stale it is.
        var lightMode = ParseLightsReport(root);
        if (lightMode is not null)
        {
            _verifiedLightMode = lightMode;
            _verifiedLightUtc = DateTime.UtcNow;
        }
            // 2026.1122.1759-printer-controls: live temps /
            // fan from this same report (see ParseTelemetry).
            var telemetry = ParseTelemetry(print);
            // PRINTER STORAGE (Bridge V2b, §F.40): free/total
            // from the same report's `print.storage` block
            // when the firmware reports it; absent = unknown.
            var storage = ParseStorage(print);
            // TIMELAPSE (Bridge V2b, §F.45): the printer's own
            // timelapse setting, for the finish-time diagnostic
            // when no timelapse file appears.
            var ipcamTimelapse = ParseIpcamTimelapse(print);
            if (ipcamTimelapse is bool ipcam)
                IpcamTimelapseEnabled = ipcam;
            // 2026.1202.1785-fleet-hub-parity (G5): upgrade
            // state, verbatim, from the same report.
            var upgrade = ParseUpgradeState(print);
            var state = MapBambuState(gcodeState, printError, failReason);
            var faultSummary = BuildFaultSummary(printError, hmsFullCodes);
            var detail = IsTerminalCancelled(gcodeState, printError, failReason)
                ? "Previous task cancelled (0x0300400C in print_error and fail_reason) — terminal, printer ready for the next job."
                : state == "printing" && (gcodeState == "PREPARE" || gcodeState == "PREPARING")
                ? "Preparing to print (heating / levelling)."
                : state == "error" && gcodeState != "FAILED"
                ? $"Unrecognized printer state '{gcodeState}'."
                : gcodeState == "FAILED" && state == "error"
                ? (faultSummary.Length > 0
                    ? $"Printer reports a failed print. Fault: {faultSummary}."
                    : "Printer reports a failed print. (No print_error or HMS code was reported.)")
                : "";

            double? percent = print.TryGetProperty("mc_percent", out var mc) && mc.ValueKind == JsonValueKind.Number
                ? mc.GetDouble() : null;
            long? remaining = print.TryGetProperty("mc_remaining_time", out var mrt) && mrt.ValueKind == JsonValueKind.Number
                ? (long)mrt.GetDouble() : null;

            return new PrinterStatus
            {
                Name = Name,
                Type = Type,
                // 2026.1211.1646: report the live-verified
                // address, not the stale configured one
                // (P2S cfg 10.0.0.125, live 10.0.0.127).
                Ip = LiveIp ?? Ip,
                Serial = SerialKey,
                Model = ModelFromSerial(_cfg.Serial),
                DetectedBuildPlateType = BuildPlate.ParseDetected(print),
                State = state,
                // AUTO-START BUILD: the raw gcode_state word
                // survives beside the mapped state, so FINISH
                // is visible as a finish instead of flat "idle".
                NativeState = gcodeState,
                ProgressPercent = percent,
                RemainingSeconds = remaining,
                Detail = detail,
                // 2026.1112.2143-printer-access-codes — this
                // adapter's LAN-code verdict (contract §D.2).
                AccessCodeStatus = AccessCodeStatus,
                // BED WATCH BUILD (2026.1109): canonical HMS
                // codes from this same fresh report.
                HmsCodes = hmsCodes,
                // FARM REWRITE (2026.1117.2136, B3): full
                // 16-digit HMS codes, print_error, and the
                // fault summary — the dashboard surfaces
                // these on the job row instead of the bare
                // "Printer reports a failed print."
                HmsFullCodes = hmsFullCodes,
                PrintError = printError,
                FailReason = failReason,
                FaultSummary = faultSummary,
                // FLEET-HUB PARITY GAP G4 (2026.1202.1785):
                // plain-language descriptions for the fault
                // above, from the Bambu Lab Wiki — parallel to
                // HmsFullCodes (same order) and null when no
                // print_error was reported.
                HmsDescriptions = ErrorDescriptions.DescribeHmsFullCodes(hmsFullCodes),
                PrintErrorDescription = ErrorDescriptions.DescribePrintErrorOrNull(printError),
                // FARM REWRITE (2026.1117.2136, B2): the
                // aux-nozzle feed from this same report.
                AuxFeedVerified = auxVerified,
                AuxFeedMaterial = auxMaterial,
                AuxFeedColor = auxColor,
                Ams = amsState,
                CameraAvailable = _cfg.Camera, // camera_available means the printer HAS a camera, not that a still URL is configured; snapshot fetching still needs SnapshotUrl separately
                // 2026.1105-gate-light: printer-confirmed light
                // mode + observation time (see fields above).
                LightVerified = _verifiedLightMode,
                LightVerifiedUnix = VerifiedLightUnix,
                // 2026.1122.1759-printer-controls: live temps /
                // part-cooling fan from this same report, for
                // the card's Live console line (CONTRACT.md
                // §D.2). Absent keys stay null (Not reported),
                // never guessed.
                NozzleTemp = telemetry.Nozzle,
                BedTemp = telemetry.Bed,
                ChamberTemp = telemetry.Chamber,
                FanSpeed = telemetry.FanPercent,
                // 2026.1122.1760-heater-real-state: Bambu
                // speed readback (spd_lvl / spd_mag) — the
                // next status push confirms a set_speed.
                SpeedPreset = telemetry.SpeedPreset,
                SpeedPercent = telemetry.SpeedPercent,
                // 2026.1202.1785-fleet-hub-parity (G5): live
                // temp targets + upgrade state, same report.
                // No chamber target exists in the report —
                // ChamberTargetTemp stays null on Bambu
                // (never invented); the Worker fills it for
                // Moonraker heaters on the U1 overlay.
                NozzleTargetTemp = telemetry.NozzleTarget,
                BedTargetTemp = telemetry.BedTarget,
                UpgradeNewVersionState = upgrade.State,
                UpgradeNewVersion = upgrade.Version,
                UpgradeForce = upgrade.Force,
                // 2026.1202.1785-fleet-hub-parity (G11):
                // bed-confirm state, owned by this adapter
                // (see MarkPrintFinished / BedCleanAsync).
                BedCleanState = _bedCleanState,
                BedCleanConfirmedUnix = BedCleanConfirmedUnix,
                // 2026.1203.1787-bed-clear-recheck: which
                // real signal confirmed the bed (see
                // MarkBedCleanConfirmed) — the dashboard
                // names it as the provenance of its
                // bed-clear pass.
                BedCleanConfirmedBy = _bedCleanConfirmedBy, BedVisualState = _bedVisualState, BedVisualConfidence = _bedVisualConfidence, BedVisualReason = _bedVisualReason, BedVisualUnix = _bedVisualUnix, BedVisualModel = _bedVisualModel,
                // 2026.1123.1762-nozzle-sizes-live: live
                // nozzle diameters from this same report
                // (see ParseNozzleDiameters). Absent keys
                // stay an empty map (unknown), never guessed.
                NozzleDiameters = ParseNozzleDiameters(print, IsDualNozzle),
                // PRINTER STORAGE (Bridge V2b, §F.40): the
                // printer's own free/total, when reported.
                // Absent = unknown (null), never invented.
                StorageFreeBytes = storage.Free,
                StorageTotalBytes = storage.Total,
                StorageState = PrinterStorage.Evaluate(storage.Free, storage.Total),
                // FIRST-LAYER LIDAR (Bridge V2b, §F.37):
                // model-derived capability (X2D has lidar,
                // P2S has a toolhead camera, not lidar).
                FirstLayerLidar = FirstLayerTracker.HasLidar(ModelFromSerial(_cfg.Serial)),
            };
        }
        catch (Exception ex)
        {
            return Offline($"Printer '{Name}' returned a report the bridge could not read: {ex.Message}");
        }
    }

    /// <summary>2026.1122.1759-printer-controls: live
    /// telemetry from one push report's `print` object, for
    /// the card's Live console line. Keys (community
    /// protocol, Bambu MQTT): `nozzle_temper` / `bed_temper`
    /// / `chamber_temper` in °C (numbers; a string that
    /// parses as a number is accepted, anything else is
    /// absent). Fan speeds ride the printer's native 0–15
    /// scale (`cooling_fan_speed`, string or number — the
    /// part-cooling fan) and are converted to percent
    /// (value / 15 × 100, rounded, clamped 0–100), the
    /// same conversion the Home Assistant Bambu integration
    /// uses. `chamber_temper` exactly 5 is a firmware
    /// sentinel for "no chamber sensor" (bambu-printer-
    /// manager telemetry pipeline), not a real 5 °C
    /// chamber, so it reads as absent. SPEED READBACK
    /// (2026.1122.1760-heater-real-state): the push
    /// report DOES carry the active speed preset —
    /// `spd_lvl` (1 silent · 2 standard · 3 sport · 4
    /// ludicrous) and `spd_mag` (multiplier percent,
    /// 100 = standard) — verified in three independent
    /// protocol sources (HA X1/X1C MQTT thread verbatim
    /// printer traffic, Bambu-Lab-Cloud-API MQTT protocol
    /// doc, desktop-bambulab live consumer). The 0257
    /// "no verified speed readback" claim is superseded:
    /// a Bambu speed set now verifies on the next status
    /// tick. A value outside its range (preset not 1–4,
    /// magnitude negative) reads as absent, never
    /// clamped into a preset. A partial fragment that
    /// omits the speed keys reads as absent — the last
    /// reported preset is NOT carried forward here (the
    /// status object is built fresh per report).
    /// Never throws: an unreadable element is absent.</summary>
    internal static (double? Nozzle, double? Bed, double? Chamber, double? FanPercent, int? SpeedPreset, int? SpeedPercent, double? NozzleTarget, double? BedTarget) ParseTelemetry(JsonElement print)
    {
        try
        {
            double? Num(string field)
            {
                if (!print.TryGetProperty(field, out var v)) return null;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                if (v.ValueKind == JsonValueKind.String &&
                    double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd))
                    return sd;
                return null;
            }
            int? Int(string field)
            {
                if (!print.TryGetProperty(field, out var v)) return null;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var d)) return d;
                if (v.ValueKind == JsonValueKind.String &&
                    int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sd))
                    return sd;
                return null;
            }
            var nozzle = Num("nozzle_temper");
            var bed = Num("bed_temper");
            var chamber = Num("chamber_temper");
            if (chamber is 5) chamber = null;
            // 2026.1202.1785-fleet-hub-parity (G5): live
            // TARGET temperatures from the same `print`
            // object — `nozzle_target_temper` /
            // `bed_target_temper`, verified in verbatim
            // printer traffic (Home Assistant Bambu Lab
            // MQTT thread, post #165) and the
            // bambu-mqtt-protocol field table
            // (heyixuan2/bambu-studio-ai). 0 = not heating,
            // reported as-is, never mapped to null. There
            // is NO chamber target field in the report —
            // no `chamber_target_temper` exists in any
            // source the bridge read — so no chamber
            // target is invented here.
            var nozzleTarget = Num("nozzle_target_temper");
            var bedTarget = Num("bed_target_temper");
            double? fan = null;
            var rawFan = Num("cooling_fan_speed");
            if (rawFan is not null)
                fan = Math.Clamp(Math.Round(rawFan.Value / 15.0 * 100.0), 0, 100);
            var speedPreset = Int("spd_lvl");
            if (speedPreset is < 1 or > 4) speedPreset = null;
            var speedPercent = Int("spd_mag");
            if (speedPercent is < 0) speedPercent = null;
            return (nozzle, bed, chamber, fan, speedPreset, speedPercent, nozzleTarget, bedTarget);
        }
        catch
        {
            return (null, null, null, null, null, null, null, null);
        }
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, 2026.1207, §F.40):
    /// free / total bytes on the printer's own storage, from
    /// the push report's `print.storage` block — newer Bambu
    /// firmwares (H2D, X1C) report `{free, total}` there
    /// (public protocol docs; the P2S/X2D shop printers were
    /// offline when this was written, so the block is parsed
    /// when present and absent otherwise). A P1S/A1 with no SD
    /// card reports no block at all. Numbers, or strings that
    /// parse as numbers; anything else is absent. Never throws:
    /// an unreadable block is (null, null) — unknown, never a
    /// guessed total.</summary>
    internal static (long? Free, long? Total) ParseStorage(JsonElement print)
    {
        try
        {
            if (!print.TryGetProperty("storage", out var st) || st.ValueKind != JsonValueKind.Object)
                return (null, null);
            long? Long(string field)
            {
                if (!st.TryGetProperty(field, out var v)) return null;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var d)) return d;
                if (v.ValueKind == JsonValueKind.String &&
                    long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sd))
                    return sd;
                return null;
            }
            return (Long("free"), Long("total"));
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>PRINTER STORAGE / TIMELAPSE (Bridge V2b,
    /// 2026.1207, §F.45): the printer's own timelapse setting
    /// from the push report's `print.ipcam.timelapse` field
    /// ("enable" / "disable"). True = enable, false =
    /// disable, null = not reported. Informational only — the
    /// send flag is what decides whether a bridge-started
    /// print produces a timelapse; this says what the printer
    /// would do for a Studio-sent print. Never throws.</summary>
    internal static bool? ParseIpcamTimelapse(JsonElement print)
    {
        try
        {
            if (!print.TryGetProperty("ipcam", out var ipcam) || ipcam.ValueKind != JsonValueKind.Object)
                return null;
            if (!ipcam.TryGetProperty("timelapse", out var t) || t.ValueKind != JsonValueKind.String)
                return null;
            return t.GetString() switch
            {
                "enable" => true,
                "disable" => false,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G5):
    /// firmware-upgrade state from the push report's
    /// `print.upgrade_state` block, verbatim. The block
    /// exists in verbatim printer traffic (Home Assistant
    /// Bambu Lab MQTT thread, P1P dump, page 12) with
    /// fields `new_version_state`, `ota_new_version_number`
    /// and `force_upgrade`; `force_upgrade` also appears
    /// at the top level of `print` when no upgrade_state
    /// object is present. The MEANINGS of the
    /// `new_version_state` values are NOT established
    /// from any source the bridge read, so the number is
    /// reported as-is and never mapped to "update
    /// available" — the dashboard displays it raw.
    /// Returns (state, version, force), each null / ""
    /// when the report carries no upgrade information.
    /// Never throws: an unreadable element is absent.</summary>
    private static (int? State, string Version, bool? Force) ParseUpgradeState(JsonElement print)
    {
        try
        {
            int? state = null;
            var version = "";
            bool? force = null;
            if (print.TryGetProperty("upgrade_state", out var up)
                && up.ValueKind == JsonValueKind.Object)
            {
                if (up.TryGetProperty("new_version_state", out var s)
                    && s.ValueKind == JsonValueKind.Number
                    && s.TryGetInt32(out var n))
                    state = n;
                if (up.TryGetProperty("ota_new_version_number", out var v)
                    && v.ValueKind == JsonValueKind.String)
                    version = v.GetString() ?? "";
                if (up.TryGetProperty("force_upgrade", out var f)
                    && (f.ValueKind == JsonValueKind.True || f.ValueKind == JsonValueKind.False))
                    force = f.GetBoolean();
            }
            // The top-level force_upgrade is the fallback
            // when no upgrade_state block carries it.
            if (force is null
                && print.TryGetProperty("force_upgrade", out var top)
                && (top.ValueKind == JsonValueKind.True || top.ValueKind == JsonValueKind.False))
                force = top.GetBoolean();
            return (state, version, force);
        }
        catch
        {
            return (null, "", null);
        }
    }

    /// <summary>2026.1205-farm-firmware: installed
    /// firmware version from a get_version reply's
    /// `info.module[]` list — the entry with `name ==
    /// "ota"` carries the version in `sw_ver`. Shape is
    /// X1/P1-era community documentation only (Home
    /// Assistant Bambu MQTT thread, bambulabs_api) —
    /// first-use verification on the real P2S/X2D is
    /// still owed, so this parses defensively: a missing
    /// `info` / `module` / `ota` entry, a non-string
    /// `sw_ver`, or any malformed element reads as ""
    /// (unknown), never a guess. Never throws.</summary>
    private static string ParseFirmwareVersion(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("info", out var info)
                || info.ValueKind != JsonValueKind.Object)
                return "";
            if (!info.TryGetProperty("module", out var modules)
                || modules.ValueKind != JsonValueKind.Array)
                return "";
            foreach (var m in modules.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                if (m.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && string.Equals(name.GetString(), "ota", StringComparison.Ordinal)
                    && m.TryGetProperty("sw_ver", out var ver)
                    && ver.ValueKind == JsonValueKind.String)
                    return ver.GetString() ?? "";
            }
            return "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>2026.1205-farm-firmware: is this MQTT
    /// payload a get_version reply (as opposed to a
    /// routine `print` push)? A version reply carries
    /// a top-level `info` object with a `module` array.
    /// Never throws: an unparsable payload is not a
    /// version reply.</summary>
    private static bool IsVersionReply(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            return root.TryGetProperty("info", out var info)
                && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("module", out var modules)
                && modules.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// RAW `info.module[]` array from a get_version reply,
    /// verbatim (name + sw_ver per module, string values
    /// only). The dashboard extracts ota.sw_ver from this
    /// array itself and owns the comparison — the bridge
    /// forwards the array and never maps a module to a
    /// meaning. A missing `info` / `module`, a non-array,
    /// or an element without string name/sw_ver reads as
    /// an empty list (unknown), never a guess. Never
    /// throws. Pure (harness-pinnable) like
    /// ParseFirmwareVersion.</summary>
    internal static IReadOnlyList<FirmwareModule> ExtractModules(JsonElement root)
    {
        var list = new List<FirmwareModule>();
        try
        {
            if (!root.TryGetProperty("info", out var info)
                || info.ValueKind != JsonValueKind.Object)
                return list;
            if (!info.TryGetProperty("module", out var modules)
                || modules.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var m in modules.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                if (m.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && m.TryGetProperty("sw_ver", out var ver)
                    && ver.ValueKind == JsonValueKind.String)
                    list.Add(new FirmwareModule
                    {
                        Name = name.GetString() ?? "",
                        SwVer = ver.GetString() ?? "",
                    });
            }
        }
        catch
        {
            return list;
        }
        return list;
    }

    /// <summary>2026.1123.1762-nozzle-sizes-live: live
    /// nozzle diameters from one push report's `print`
    /// object, keyed by tool index ("0" = first nozzle).
    /// Sources (Bambu MQTT, verified against the
    /// reference parsers ha-bambulab pybambu
    /// Info.print_update and the bambu-printer-manager
    /// data dictionary, both validated against
    /// BambuStudio): single-nozzle printers (P2S) carry
    /// `print.nozzle_diameter` (a string, e.g. "0.4");
    /// dual-nozzle printers (X2D) carry
    /// `print.device.nozzle.info[]`, one entry per
    /// nozzle with an `id` (0 = right/main, 1 = left/aux)
    /// and a `diameter` (a string, e.g. "0.4"). The
    /// top-level `nozzle_diameter` is NEVER read on a
    /// dual-nozzle printer: on those machines it reports
    /// whichever nozzle is currently active, so applying
    /// it to index 0 would stomp the wrong nozzle
    /// (pybambu's temperature code states the same rule
    /// for the top-level temp keys). A number or a
    /// numeric string parses; only positive diameters
    /// are kept. A missing key, a missing entry, or a
    /// non-positive value leaves that nozzle out — an
    /// empty map means unknown, never a guessed value.
    /// CAVEAT, from the Home Assistant Bambu MQTT
    /// thread: the printer reports its CONFIGURED nozzle
    /// size (it defaults to 0.4 and does not detect a
    /// swap — the size must be changed on the printer
    /// when the nozzle is changed). This is the
    /// printer's own live report, not a bridge guess,
    /// but it is only as current as the printer's
    /// setting; the first-use check after deploy reads
    /// what P2S/X2D actually report. Never throws: an
    /// unreadable element is absent.</summary>
    internal static Dictionary<string, double> ParseNozzleDiameters(JsonElement print, bool isDualNozzle)
    {
        var found = new Dictionary<string, double>();
        try
        {
            if (isDualNozzle)
            {
                if (!print.TryGetProperty("device", out var device) ||
                    device.ValueKind != JsonValueKind.Object ||
                    !device.TryGetProperty("nozzle", out var nozzle) ||
                    nozzle.ValueKind != JsonValueKind.Object ||
                    !nozzle.TryGetProperty("info", out var info) ||
                    info.ValueKind != JsonValueKind.Array)
                    return found;
                foreach (var entry in info.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!entry.TryGetProperty("id", out var idEl))
                        continue;
                    int id;
                    if (idEl.ValueKind == JsonValueKind.Number)
                    {
                        if (!idEl.TryGetInt32(out id)) continue;
                    }
                    else if (idEl.ValueKind == JsonValueKind.String &&
                        !int.TryParse(idEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                    {
                        continue;
                    }
                    else continue;
                    if (id is not (0 or 1))
                        continue;
                    if (entry.TryGetProperty("diameter", out var dia) &&
                        TryParseDiameter(dia, out var mm))
                        found[id.ToString(CultureInfo.InvariantCulture)] = mm;
                }
                return found;
            }
            if (print.TryGetProperty("nozzle_diameter", out var single) &&
                TryParseDiameter(single, out var singleMm))
                found["0"] = singleMm;
        }
        catch
        {
            // An unreadable element is absent, never a
            // reason to fail the status push.
        }
        return found;
    }

    /// <summary>2026.1123.1762-nozzle-sizes-live: one
    /// diameter value, either wire form. A JSON number
    /// parses directly; a string parses when it is a
    /// plain number (Bambu MQTT diameters are strings —
    /// "0.4" — and Klipper configfile values are strings
    /// too). Only a POSITIVE value counts; zero,
    /// negative, non-numeric, and any other kind read as
    /// absent. Never throws.</summary>
    internal static bool TryParseDiameter(JsonElement value, out double mm)
    {
        mm = 0;
        try
        {
            if (value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var d) && d > 0)
            {
                mm = d;
                return true;
            }
            if (value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && sd > 0)
            {
                mm = sd;
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    /// <summary>MQTT-PUSH RECOVERY (2026.1119.1748, bar
    /// tightened 2026.1119.1750, corrected 2026.1119.1751,
    /// narrowed 2026.1119.1752): is this parsed `print`
    /// object a LIVE report — one carrying AMS data the
    /// dashboard can use — or only a bare state word?
    /// The bar is AMS DATA, nothing else. 1751 counted
    /// a verified external spool (vt_tray with a type or
    /// color) as live — and the 1751 watch proved that
    /// still passes: the fragment passes the 1751 bar
    /// (the 21:01:26 self-test passed mqtt_push with 0
    /// skips, which is only possible if the first poll
    /// stamped the live clock) while the dashboard shows
    /// no AMS data (its gate reads the status's AMS via
    /// auto_confirm_ams_from_live_slots, so populated
    /// trays would have confirmed it). The only branch
    /// left is vt_tray — the P2S's virtual tray carries
    /// a STALE type/color from a past external-spool use
    /// (Bambu does not clear it when the spool is
    /// removed), so "vt_tray has a type" is not evidence
    /// of a loaded spool. The AMS gate and the AMS
    /// display consume ONLY AMS data; the aux feed
    /// serves no dashboard consumer (a job maps to AMS
    /// trays, never to the virtual tray). So a report is
    /// live only when it carries at least one populated
    /// AMS tray (the same rule ParseAms uses). An empty
    /// ams section, temperatures, progress, HMS entries,
    /// and vt_tray — verified or not — do NOT count.
    /// The watchdog keys silence off live reports, so a
    /// feed delivering only fragments counts as silent.
    /// Never throws: a malformed element simply has no
    /// AMS data.</summary>
    private static bool HasLiveTelemetry(JsonElement print)
    {
        // AMS data: at least one populated tray.
        if (print.TryGetProperty("ams", out var ams) &&
            ams.TryGetProperty("ams", out var units) &&
            units.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in units.EnumerateArray())
            {
                if (!unit.TryGetProperty("tray", out var trayArr) ||
                    trayArr.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var tray in trayArr.EnumerateArray())
                {
                    var type = tray.TryGetProperty("tray_type", out var t) ? t.GetString() ?? "" : "";
                    var color = tray.TryGetProperty("tray_color", out var c) ? c.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(type) || !string.IsNullOrWhiteSpace(color))
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>MQTT-PUSH RECOVERY (2026.1119.1748): does
    /// this raw MQTT payload parse into a LIVE report — a
    /// `print` object carrying actual printer telemetry?
    /// Used by the recovery fetch so a bare fragment
    /// never counts as a recovered feed. Never throws.</summary>
    private static bool IsLiveReport(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("print", out var print)) return false;
            return HasLiveTelemetry(print);
        }
        catch
        {
            return false;
        }
    }

    private static AmsState ParseAms(JsonElement print)
    {
        // GATE-AMS BUILD (2026.1105): stamp every AMS reading
        // with the time it was observed from the printer's own
        // report, so the dashboard can show the age instead of
        // presenting a stale value as current.
        var observedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Collect populated trays across all AMS units. A tray
        // reporting either a type or a color is a populated
        // slot (a tray with neither is empty and stays
        // excluded) — a half-reported tray still carries the
        // half the printer did report, instead of vanishing.
        // AMS DRYING (2026.1120.1758): each tray also carries
        // its Bambu filament code (tray_info_idx) and the id
        // of the AMS unit it belongs to, so a drying start can
        // resolve the live tray's code without guessing; and
        // each unit's drying datum is kept PER UNIT (1797:
        // DryUnits — one decoded block per unit reporting
        // one), with the flat dry_* fields still carrying
        // the first unit with data for old-dashboard compat.
        var trays = new List<(string Type, string Color, string Id, string TrayInfoIdx, int AmsId, string TagUid)>();
        // 2026.1202.1786-manual-filament-sync: the live AMS
        // unit ids in this push, so a set_filament for a tray
        // the printer reports nothing for can resolve its
        // ams_id from the units instead of from a populated
        // tray (see ResolveSetFilamentTray). Collected for
        // every unit block, populated or not.
        var unitIds = new List<int>();
        var dryStatus = "";
        // 2026.1122.1760-heater-real-state: the decoded
        // drying block, from the first unit reporting ANY
        // drying datum (info / temp / humidity / dry_time /
        // refusal list). dry_status above stays verbatim
        // (first non-empty info); the decoded flat fields
        // come from the same first-with-data unit.
        // 2026.1204.1797-per-unit-dryer: the SAME decode,
        // kept per unit — DryUnits carries one entry per
        // unit reporting a datum, in printer order, so a
        // dry on one unit no longer hides or blocks the
        // other unit's state. The flat fields are
        // old-dashboard compat only.
        (string State, string SubStatus, double? Temp, int? Humidity, int? RemainingMinutes, List<int>? Refusals)? dryBlock = null;
        var dryUnits = new List<AmsDryUnit>();
        // 2026.1204.1797-per-unit-dryer: the tray feeding
        // the print, from `print.ams.tray_now` (Bambu
        // numbers it `ams_id * 4 + slot` on a regular AMS;
        // 254/255 = external spool / none; an AMS-HT unit
        // id, 128+, on an AMS-HT). The per-unit dry-start
        // gate (DryStartGate) reads it to tell which unit
        // a running print feeds from. Null when the report
        // carries none — never guessed.
        int? activeTrayNow = null;
        if (print.TryGetProperty("ams", out var ams) && ams.TryGetProperty("ams", out var units) &&
            units.ValueKind == JsonValueKind.Array)
        {
            if (ams.TryGetProperty("tray_now", out var tn))
            {
                if (tn.ValueKind == JsonValueKind.Number && tn.TryGetInt32(out var tnNum))
                    activeTrayNow = tnNum;
                else if (tn.ValueKind == JsonValueKind.String && int.TryParse(tn.GetString(), out var tnStr))
                    activeTrayNow = tnStr;
            }
            var unitIndex = 0;
            foreach (var unit in units.EnumerateArray())
            {
                var amsId = AmsUnitId(unit, unitIndex);
                unitIds.Add(amsId);
                if (dryStatus.Length == 0)
                    dryStatus = ReadAmsInfo(unit);
                var unitDry = ParseDryBlock(unit);
                if (dryBlock is null)
                    dryBlock = unitDry;
                if (unitDry is not null)
                    dryUnits.Add(new AmsDryUnit
                    {
                        AmsId = amsId,
                        State = unitDry.Value.State,
                        SubStatus = unitDry.Value.SubStatus,
                        Temp = unitDry.Value.Temp,
                        Humidity = unitDry.Value.Humidity,
                        RemainingMinutes = unitDry.Value.RemainingMinutes,
                        Refusals = unitDry.Value.Refusals,
                    });
                if (!unit.TryGetProperty("tray", out var trayArr) || trayArr.ValueKind != JsonValueKind.Array)
                {
                    unitIndex++;
                    continue;
                }
                foreach (var tray in trayArr.EnumerateArray())
                {
                    var type = (tray.TryGetProperty("tray_type", out var t) ? t.GetString() ?? "" : "").Trim();
                    var color = (tray.TryGetProperty("tray_color", out var c) ? c.GetString() ?? "" : "").Trim();
                    var id = IdText(tray, "id").Trim();
                    var infoIdx = (tray.TryGetProperty("tray_info_idx", out var ti) ? ti.GetString() ?? "" : "").Trim();
                    // 2026.1202.1785-fleet-hub-parity (G2):
                    // the tray's RFID tag UID, verbatim
                    // (`ams.ams[].tray.tag_uid`).
                    // "0000000000000000" (or "") = no tag.
                    // A non-zero tag means the spool is
                    // RFID-authenticated and the bridge must
                    // REFUSE any tray edit for it (enforced
                    // in SetFilamentAsync).
                    var tagUid = (tray.TryGetProperty("tag_uid", out var tu) ? tu.GetString() ?? "" : "").Trim();
                    if (!string.IsNullOrWhiteSpace(type) || !string.IsNullOrWhiteSpace(color))
                        trays.Add((type, color, id, infoIdx, amsId, tagUid));
                }
                unitIndex++;
            }
        }

        // AUTO-START BUILD: every populated tray is reported
        // as a slot, even when no single loaded filament can
        // be picked — the dashboard shows per-slot rows from
        // these instead of guessing an active tray.
        var slots = trays.Select(t => new AmsSlot
        {
            Slot = t.Id,
            Material = t.Type,
            Color = NormalizeColor(t.Color),
            TrayInfoIdx = t.TrayInfoIdx,
            AmsId = t.AmsId,
            TagUid = t.TagUid,
        }).ToList();
        if (trays.Count == 0)
            return new AmsState { Known = false, Detail = "No populated AMS tray reported by the printer.", Slots = slots, DryStatus = dryStatus, DryState = dryBlock?.State ?? "", DrySubStatus = dryBlock?.SubStatus ?? "", DryTemp = dryBlock?.Temp, DryHumidity = dryBlock?.Humidity, DryRemainingMinutes = dryBlock?.RemainingMinutes, DryRefusals = dryBlock?.Refusals, DryUnits = dryUnits, ActiveTrayNow = activeTrayNow, AmsObservedUnix = observedUnix, UnitIds = unitIds };
        if (trays.Count > 1)
            return new AmsState { Known = false, Detail = $"Multiple AMS trays populated ({trays.Count}); the active tray cannot be determined from this data, so AMS is reported as unknown rather than guessed.", Slots = slots, DryStatus = dryStatus, DryState = dryBlock?.State ?? "", DrySubStatus = dryBlock?.SubStatus ?? "", DryTemp = dryBlock?.Temp, DryHumidity = dryBlock?.Humidity, DryRemainingMinutes = dryBlock?.RemainingMinutes, DryRefusals = dryBlock?.Refusals, DryUnits = dryUnits, ActiveTrayNow = activeTrayNow, AmsObservedUnix = observedUnix, UnitIds = unitIds };
        var only = trays[0];
        return new AmsState { Known = true, Material = only.Type, Color = NormalizeColor(only.Color), Detail = $"AMS tray {only.Id}.", Slots = slots, DryStatus = dryStatus, DryState = dryBlock?.State ?? "", DrySubStatus = dryBlock?.SubStatus ?? "", DryTemp = dryBlock?.Temp, DryHumidity = dryBlock?.Humidity, DryRemainingMinutes = dryBlock?.RemainingMinutes, DryRefusals = dryBlock?.Refusals, DryUnits = dryUnits, ActiveTrayNow = activeTrayNow, AmsObservedUnix = observedUnix, UnitIds = unitIds };
    }

    /// <summary>An id field as text, whatever JSON kind the
    /// printer used: a string as-is, a number as its raw
    /// digits, anything else "". BUG FOUND BY THE 1758
    /// HARNESS (Nov 20, 2026): the old tray-id read called
    /// GetString() directly, which THROWS on a number —
    /// and the harness's real-shape fixture (like the
    /// existing FullReport fixture) carries numeric tray
    /// ids, so ParseAms threw and GetStatusAsync reported
    /// the printer offline ("could not read") on any
    /// report with a populated tray. Live printers
    /// evidently report string ids today (AMS data flows),
    /// but a firmware that reports numeric ids must never
    /// take the whole status down — so every id read goes
    /// through here now. Never throws.</summary>
    private static string IdText(JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }

    /// <summary>AMS DRYING (2026.1120.1758): the AMS unit id
    /// for one `ams.ams[]` element. Bambu reports it as a
    /// number (0 = first unit); a string id is parsed when
    /// it reads as one. Anything else falls back to the
    /// element's position in the array — never guessed
    /// from a tray id. Never throws.</summary>
    private static int AmsUnitId(JsonElement unit, int fallbackIndex)
    {
        return int.TryParse(IdText(unit, "id"), out var parsed) ? parsed : fallbackIndex;
    }

    /// <summary>AMS DRYING (2026.1120.1758): the live drying
    /// state one AMS unit reports in its `info` field,
    /// verbatim — the bridge does NOT decode it. A string
    /// is used as-is; a number/boolean as its raw text; an
    /// object/array as its raw JSON (capped at 256 chars,
    /// so a verbose block cannot flood the status push).
    /// "" when the unit reports no info. Never throws.</summary>
    private static string ReadAmsInfo(JsonElement unit)
    {
        try
        {
            if (!unit.TryGetProperty("info", out var info)) return "";
            var raw = info.ValueKind switch
            {
                JsonValueKind.String => info.GetString() ?? "",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => info.GetRawText(),
            };
            raw = raw.Trim();
            return raw.Length > 256 ? raw[..256] : raw;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>AMS DRYING, DECODED (2026.1122.1760-heater-
    /// real-state): decode one AMS unit's drying datum
    /// from its `ams.ams[n]` block — the fields the heater
    /// card renders (Idle/Drying + temp + humidity + time
    /// remaining), which the verbatim `info` string alone
    /// cannot give it. Sources (agreeing): BambuStudio
    /// `DevFilaSystem.cpp ParseAmsInfo()` and the
    /// bambu-printer-manager data dictionary
    /// (`AMSDryerState`, telemetry root
    /// `print.ams.ams[id]`):
    ///   - `info` is a 32-bit bitfield, hex string.
    ///     Bits 4–7 = heater state (BambuStudio
    ///     `DryStatus`): 0 OFF, 1 CHECKING, 2 DRYING,
    ///     3 COOLING, 4 STOPPING, 5 ERROR,
    ///     6 CANNOT_STOP_HEAT_OOC, 7 PRODUCT_TEST.
    ///     Bits 22–25 = sub-status (`DrySubStatus`):
    ///     0 OFF, 1 HEATING, 2 DEHUMIDIFY.
    ///   - `temp` = measured AMS temperature (°C).
    ///   - `humidity_raw` = raw humidity percent (the
    ///     `humidity` 1–5 index is never a percent).
    ///   - `dry_time` = remaining drying minutes.
    ///   - `dry_sf_reason` = why a dry cannot start now
    ///     (BambuStudio `CannotDryReason`): 0 TASK_OCCUPIED,
    ///     1 INSUFFICIENT_POWER, 2 AMS_BUSY,
    ///     3 FILAMENT_AT_OUTLET, 4 INITIATING_DRYING,
    ///     5 NOT_SUPPORTED_IN_2D_MODE, 6 DRYING_IN_PROGRESS,
    ///     7 UPGRADING, 8 INSUFFICIENT_POWER_PLUG_IN,
    ///     10 FILAMENT_AT_OUTLET_MANUAL_UNLOAD. [] = a dry
    ///     can start; [6] alone = one is running.
    /// Returns null when the unit reports NO drying datum
    /// at all (no info, temp, humidity, dry_time, or
    /// refusal list) — the caller then tries the next unit.
    /// An unmapped state/sub-status value reads as ""
    /// (never invented); an absent field reads as null.
    /// VERIFICATION STATUS, HONEST: the bit layout is
    /// protocol-verified from the two sources above, but
    /// no drying command has ever run from this bridge, so
    /// the decode is not yet live-verified on Marlena's
    /// AMS 2 Pro — the first real heater start/stop is
    /// still first-use verification. Never throws.</summary>
    internal static (string State, string SubStatus, double? Temp, int? Humidity, int? RemainingMinutes, List<int>? Refusals)? ParseDryBlock(JsonElement unit)
    {
        try
        {
            double? Num(string field)
            {
                if (!unit.TryGetProperty(field, out var v)) return null;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                if (v.ValueKind == JsonValueKind.String &&
                    double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd))
                    return sd;
                return null;
            }
            int? Int(string field)
            {
                var n = Num(field);
                if (n is null) return null;
                var rounded = Math.Round(n.Value);
                if (rounded < int.MinValue || rounded > int.MaxValue) return null;
                return (int)rounded;
            }
            var infoBits = TryParseInfoBits(unit);
            var state = infoBits is null ? "" : ((infoBits.Value >> 4) & 0xF) switch
            {
                0 => "off",
                1 => "checking",
                2 => "drying",
                3 => "cooling",
                4 => "stopping",
                5 => "error",
                6 => "heat_ooc",
                7 => "product_test",
                _ => "",
            };
            var subStatus = infoBits is null ? "" : ((infoBits.Value >> 22) & 0xF) switch
            {
                0 => "off",
                1 => "heating",
                2 => "dehumidify",
                _ => "",
            };
            var temp = Num("temp");
            if (temp is < -50 or > 200) temp = null;
            var humidity = Int("humidity_raw");
            if (humidity is < 0 or > 100) humidity = null;
            var remaining = Int("dry_time");
            if (remaining is < 0) remaining = null;
            List<int>? refusals = null;
            if (unit.TryGetProperty("dry_sf_reason", out var rf) && rf.ValueKind == JsonValueKind.Array)
            {
                refusals = new List<int>();
                foreach (var item in rf.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var code))
                        refusals.Add(code);
            }
            if (infoBits is null && state.Length == 0 && subStatus.Length == 0 &&
                temp is null && humidity is null && remaining is null && refusals is null)
                return null;
            return (state, subStatus, temp, humidity, remaining, refusals);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse one AMS unit's `info` bitfield as a
    /// 32-bit value: a hex string (with or without a `0x`
    /// prefix — the data dictionary calls it a hex string),
    /// a decimal string, or a JSON number. Anything else
    /// (absent, wrong kind, unparsable) is null — never
    /// guessed, never thrown.</summary>
    internal static uint? TryParseInfoBits(JsonElement unit)
    {
        try
        {
            if (!unit.TryGetProperty("info", out var info)) return null;
            if (info.ValueKind == JsonValueKind.Number && info.TryGetUInt32(out var num)) return num;
            if (info.ValueKind != JsonValueKind.String) return null;
            var raw = (info.GetString() ?? "").Trim();
            if (raw.Length == 0) return null;
            if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) raw = raw[2..];
            if (raw.Length == 0) return null;
            if (uint.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) return hex;
            if (uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec)) return dec;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeColor(string raw)
    {
        var v = raw.Trim().TrimStart('#');
        // Bambu reports RRGGBBAA (8 hex digits, alpha LAST); strip
        // the alpha suffix to get RRGGBB. The old code stripped the
        // alpha PREFIX (ARGB assumption), which dropped the red byte
        // and shifted every color toward blue — black "161616FF"
        // read as vivid blue "1616FF", red "FF4343FF" as "4343FF".
        if (v.Length == 8 && v.All(Uri.IsHexDigit)) return v[..6].ToUpperInvariant();
        return v.ToUpperInvariant();
    }

    /// <summary>Connect, ask for a full report, wait briefly, disconnect.
    /// Short-lived connections keep the bridge light; a missed report
    /// is "unreachable", never a stale or invented state. The routine
    /// status poll uses the 6-second wait; the MQTT push watchdog's
    /// recovery fetch uses a 20-second wait (see
    /// AttemptPushRecoveryAsync).</summary>
    private Task<string?> FetchReportAsync(CancellationToken ct)
        => FetchReportWithWaitAsync(TimeSpan.FromSeconds(6), ct);

    /// <summary>MQTT-PUSH WATCHDOG (2026.1109.2140, live
    /// bar 2026.1119.1748): a recovery fetch — the same
    /// connect / subscribe / pushall cycle as the routine
    /// status poll, but with a 20-second wait instead of
    /// 6, and it waits for a LIVE report (see
    /// HasLiveTelemetry), not just any message. Called
    /// ONLY by MqttPushWatchdog when a printer's push
    /// feed has gone silent: a printer waking from
    /// standby, or a broker busy with the second
    /// bridge's session, may answer slowly, and the
    /// routine 6-second wait gives up too early — and a
    /// feed answering with bare fragments would
    /// otherwise "recover" on the first fragment while
    /// the dashboard still starves. Returns true only
    /// when a live report arrived (LastLivePushUtc is
    /// updated by the shared fetch, so the next
    /// watchdog tick sees a live feed). Never throws; a
    /// failed attempt returns false and the watchdog
    /// backs off before trying again. No new contract
    /// field: recovery is visible on the dashboard
    /// through the resumed status push, and in the bridge
    /// log (every attempt + outcome).</summary>
    public async Task<bool> AttemptPushRecoveryAsync(CancellationToken ct)
    {
        // BRIDGE PRIORITY (2026.1111.2142): a deferred
        // printer has no feed to recover — never connect.
        if (Deferred) return false;
        if (!HasMqttIdentity) return false;
        var report = await FetchLiveReportWithWaitAsync(TimeSpan.FromSeconds(20), ct);
        return report is not null;
    }

    /// <summary>MQTT-PUSH RECOVERY (2026.1119.1748): one
    /// connect / subscribe / pushall cycle that waits for
    /// a LIVE report (see IsLiveReport) instead of
    /// taking the first message. The first message after
    /// subscribe may be a stale/retained fragment, and
    /// the live pushall answer can arrive behind it —
    /// a fragment re-arms the wait instead of ending
    /// it, until the wait expires. Any message stamps
    /// LastPushUtc (transport); only a live report
    /// stamps LastLivePushUtc. Never throws; a failed
    /// attempt returns null.</summary>
    private Task<string?> FetchLiveReportWithWaitAsync(TimeSpan wait, CancellationToken ct)
        // LIVE-FEED FIX (2026.1119.1750): one fetch — the
        // routine fetch now waits for a live report too,
        // so the recovery fetch is the same call with a
        // longer wait. Two fetches with different liveness
        // bars is the drift that starved the dashboard.
        => FetchReportWithWaitAsync(wait, ct);

    /// <summary>Whether this printer has the identity (serial
    /// + access code) an MQTT session needs. CheckIdentity
    /// logs nothing — it only returns the verdict — so this
    /// is cheap to ask every tick. A printer without it can
    /// never push, so the watchdog never spends a recovery
    /// attempt on it: the dashboard already says so ("no
    /// serial number in config"), and an attempt would only
    /// waste the 20-second wait.</summary>
    public bool HasMqttIdentity => CheckIdentity().Ok;

    /// <summary>SECOND-ADDRESS FALLBACK (2026.1129.1775,
    /// CONTRACT.md §F.12): one connect / subscribe /
    /// pushall cycle, tried on each address in order — the
    /// configured primary first, then the recorded second
    /// address when the primary does not answer — before
    /// the printer is declared offline. The first live
    /// report wins; the address it came from is logged
    /// once per change (NoteReportAddress). A second
    /// address never creates a second printer: the report
    /// is still proven by this printer's serial topic, and
    /// an open port alone is never an identity. The wait
    /// is the same on every address — a live printer
    /// answers pushall well within it on either path.</summary>
    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B6c): does this raw payload carry a lights_report?
    /// A printer with empty AMS / external-spool-only never
    /// yields a "live" report (HasLiveTelemetry needs a
    /// populated AMS tray), but its lights_report is still a
    /// valid light verification. Scoped to the verify fetch
    /// ONLY — global IsLiveReport is unchanged (the MQTT
    /// watchdog's AMS bar is deliberate Nov 19 history).</summary>
    public static bool HasLightsReport(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return ParseLightsReport(doc.RootElement) is not null;
        }
        catch { return false; }
    }

    /// <summary>B6: the lights-report fetch — same connect /
    /// subscribe / pushall cycle as the status fetch, but it
    /// accepts a report carrying lights_report (see
    /// HasLightsReport) and drops the first message after
    /// subscribe (the broker's retained pre-command report)
    /// so the verify can never read the old "on" mode and
    /// fail even though the LED just turned off.</summary>
    private Task<string?> FetchLightReportWithWaitAsync(TimeSpan wait, CancellationToken ct)
        => FetchReportWithWaitAsync(wait, ct, accept: HasLightsReport, skipRetainedFirst: true);

    private async Task<string?> FetchReportWithWaitAsync(TimeSpan wait, CancellationToken ct,
        Func<string, bool>? accept = null, bool skipRetainedFirst = false)
    {
        // BRIDGE PRIORITY (2026.1111.2142): defense in
        // depth — every MQTT connect in this adapter goes
        // through here, so a deferred printer can never
        // reach the broker even if a caller forgot to
        // check Deferred first. No report, no error: the
        // caller reports the printer offline/deferred.
        if (Deferred) return null;

        // IP AUTO-FIX (2026.1130.1780, §F.17): the live-verified
        // host is tried first — a printer that moved answers
        // there at once instead of burning the wait on a dead
        // configured address first. The dashboard-recorded
        // address (2026.1207, Dec 7 live case) is second:
        // on a fresh restart with no live report yet, the
        // recorded rung is what reaches a printer whose
        // local config is still stale — without it MQTT
        // never learns the live address and LiveIp stays
        // null, which is what orphaned the FTPS upload.
        foreach (var attempt in PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _mqttPort, _cfg.SecondAddress, LiveIp, RecordedIp))
        {
            var payload = await FetchReportFromAsync(attempt.Host, attempt.Port, wait, ct, accept, skipRetainedFirst);
            if (payload is null) continue;
            NoteReportAddress(attempt);
            return payload;
        }
        return null;
    }

    /// <summary>Log the live-report address only when it
    /// changes: a switch to the second address, and the
    /// switch back to the primary. The first report of a
    /// run (no previous address) logs nothing on the
    /// primary — a normal start is not an event.</summary>
    private void NoteReportAddress(AttemptAddress attempt)
    {
        var key = attempt.Host + ":" + attempt.Port;
        if (string.Equals(key, _lastReportAddress, StringComparison.OrdinalIgnoreCase)) return;
        var was = _lastReportAddress;
        _lastReportAddress = key;
        BindFtpsPool();
        // B8a: persist the learned LiveIp so a bridge restart
        // keeps it (same store the Worker feeds; only the IP
        // changes here — firmware/filaments are preserved).
        try
        {
            LastKnownStateStore.ForAppDir(Config.AppDir).RecordLiveIp(_cfg.Serial, attempt.Host, DateTime.UtcNow);
        }
        catch { /* persistence never blocks the report */ }
        if (attempt.IsSecond)
            Program.Log($"[Bambu] Printer '{Name}': primary {_cfg.Ip}:{_mqttPort} did not answer; live reports are coming via second address {attempt.Host}:{attempt.Port}.");
        else if (was is not null)
            Program.Log($"[Bambu] Printer '{Name}': live reports are back on the primary address {_cfg.Ip}:{_mqttPort}.");
    }

    private async Task<string?> FetchReportFromAsync(string host, int port, TimeSpan wait, CancellationToken ct,
        Func<string, bool>? accept = null, bool skipRetainedFirst = false)
    {
        // BRIDGE PRIORITY (2026.1111.2142): defense in
        // depth — every MQTT connect in this adapter goes
        // through here, so a deferred printer can never
        // reach the broker even if a caller forgot to
        // check Deferred first. No report, no error: the
        // caller reports the printer offline/deferred.
        if (Deferred) return null;

        var factory = new MqttFactory();
        using var client = factory.CreateMqttClient();
        // LIVE-FEED FIX (2026.1119.1750): one slot per
        // message — the handler completes the current slot,
        // the loop validates it, and a non-live message
        // re-arms a fresh slot. The first message after
        // subscribe is the broker's retained fragment (a
        // bare FINISH/IDLE state word), and the live
        // pushall answer arrives behind it — taking the
        // first message starved the dashboard while the
        // watchdog stayed quiet (P2S, Nov 19, 2026).
        // A message arriving in the re-arm gap is dropped;
        // the loop keeps waiting for the next one until
        // the deadline, so nothing is lost but a little
        // time.
        var current = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += e =>
        {
            var payload = Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment);
            // DEBUG MODE (2026.1119.1754): every message the
            // printer sends is captured while a window runs.
            DebugCapture.LogInbound(Name, Ip, payload);
            current.TrySetResult(payload);
            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithCredentials("bblp", _cfg.AccessCode)
            .WithClientId($"c3d-bridge-{Guid.NewGuid():N}"[..24])
            .WithCleanSession()
            .WithTlsOptions(o => o
                .WithCertificateValidationHandler(_ => true)
                .WithSslProtocols(SslProtocols.Tls12))
            .Build();

        try
        {
            await client.ConnectAsync(options, ct);
            await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic($"device/{_cfg.Serial}/report"))
                .Build(), ct);
            var request = JsonSerializer.Serialize(new
            {
                pushing = new { sequence_id = "1", command = "pushall" },
            });
            await client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"device/{_cfg.Serial}/request")
                .WithPayload(request)
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);

            var deadline = DateTime.UtcNow + wait;
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;
                var completed = await Task.WhenAny(current.Task, Task.Delay(remaining, ct));
                if (completed != current.Task) return null;
                var payload = await current.Task;
                // BRIDGE-CONFIG HEALTH (2026.1109.2139): a push
                // arrived — record when, for the mqtt_push
                // self-test check and the silence watch. The
                // broker accepted the login, so a stale code
                // denial is cleared too.
                LastPushUtc = DateTime.UtcNow;
                // 2026.1112.2143-printer-access-codes — a report
                // arrived, so the configured code works: clear any
                // earlier denial.
                _lastAuthDenied = false;
                if (skipRetainedFirst)
                {
                    // B6a: the first message after subscribe is
                    // the broker's retained pre-command report —
                    // drop it, whatever it carries, and wait for
                    // the pushall answer behind it.
                    skipRetainedFirst = false;
                    current = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    continue;
                }
                if ((accept ?? IsLiveReport)(payload))
                    return payload;
                // A fragment, not a live report: keep waiting
                // for the pushall answer behind it.
                current = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException ex) when (ex.ResultCode == MqttClientConnectResultCode.NotAuthorized)
        {
            // 2026.1112.2143-printer-access-codes — the
            // printer refused the login: the configured code
            // is stale. Remember it, so the status verdict
            // reports "rejected" and the bridge asks the
            // dashboard for the current code.
            _lastAuthDenied = true;
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { await client.DisconnectAsync(); } catch { /* best effort */ }
        }
    }

    /// <summary>2026.1205-farm-firmware: one MQTT
    /// get_version cycle on one address — the
    /// FetchReportFromAsync shape, but publishing
    /// {"info":{"command":"get_version"}} and awaiting
    /// an `info`-module reply instead of a `print`
    /// push. Read-only: no motion, no setting, no
    /// print interference — the same class as pushall.
    /// Returns the raw reply payload, or null when no
    /// version reply arrives within the wait. Never
    /// throws: a failed connect / refused login /
    /// malformed reply is a null, and the caller keeps
    /// the last-known version. The `ota` / `sw_ver`
    /// shape is X1/P1-era community docs only —
    /// first-use verification on the real P2S/X2D is
    /// still owed after this bridge ships.</summary>
    private async Task<string?> FetchVersionFromAsync(string host, int port, TimeSpan wait, CancellationToken ct)
    {
        // BRIDGE PRIORITY (2026.1111.2142): defense in
        // depth — same as FetchReportFromAsync: a
        // deferred printer is never connected to.
        if (Deferred) return null;

        var factory = new MqttFactory();
        using var client = factory.CreateMqttClient();
        // One slot per message, same as the status fetch:
        // the first message after subscribe is the
        // broker's retained fragment, and the live
        // get_version answer arrives behind it — taking
        // the first message would starve the query.
        var current = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += e =>
        {
            var payload = Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment);
            DebugCapture.LogInbound(Name, Ip, payload);
            current.TrySetResult(payload);
            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithCredentials("bblp", _cfg.AccessCode)
            .WithClientId($"c3d-bridge-{Guid.NewGuid():N}"[..24])
            .WithCleanSession()
            .WithTlsOptions(o => o
                .WithCertificateValidationHandler(_ => true)
                .WithSslProtocols(SslProtocols.Tls12))
            .Build();

        try
        {
            await client.ConnectAsync(options, ct);
            await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic($"device/{_cfg.Serial}/report"))
                .Build(), ct);
            var request = JsonSerializer.Serialize(new
            {
                info = new { command = "get_version" },
            });
            await client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"device/{_cfg.Serial}/request")
                .WithPayload(request)
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);

            var deadline = DateTime.UtcNow + wait;
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;
                var completed = await Task.WhenAny(current.Task, Task.Delay(remaining, ct));
                if (completed != current.Task) return null;
                var payload = await current.Task;
                // The broker accepted the login, so a
                // stale code denial is cleared — same as
                // the status fetch. This is NOT a live
                // push report, so LastPushUtc /
                // LastLivePushUtc are untouched: a version
                // reply must never reset the push-silence
                // watch.
                _lastAuthDenied = false;
                if (IsVersionReply(payload))
                    return payload;
                // A routine print push or fragment, not a
                // version reply: keep waiting for the
                // get_version answer behind it.
                current = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException ex) when (ex.ResultCode == MqttClientConnectResultCode.NotAuthorized)
        {
            _lastAuthDenied = true;
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { await client.DisconnectAsync(); } catch { /* best effort */ }
        }
    }

    /// <summary>2026.1205-farm-firmware: the
    /// get_version query across the address fallback
    /// (live host first, then the dashboard-recorded address,
    /// then configured primary, then second address) — the
    /// FetchReportWithWaitAsync shape, calling
    /// FetchVersionFromAsync instead.
    /// Returns the raw version reply, or null.</summary>
    private async Task<string?> FetchVersionWithWaitAsync(TimeSpan wait, CancellationToken ct)
    {
        if (Deferred) return null;
        foreach (var attempt in PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _mqttPort, _cfg.SecondAddress, LiveIp, RecordedIp))
        {
            var payload = await FetchVersionFromAsync(attempt.Host, attempt.Port, wait, ct);
            if (payload is null) continue;
            NoteReportAddress(attempt);
            return payload;
        }
        return null;
    }

    /// <summary>2026.1205-farm-firmware: the installed
    /// firmware version for this printer, cached like
    /// the U1 nozzle-diameter cache. Refresh at most
    /// every 60 min once a version is known; retry an
    /// unknown version at most every 10 min. `state`
    /// is the printer's live state word from this
    /// tick's status read ("" when the caller does not
    /// know it, e.g. the self-test startup probe): while
    /// printing/paused with a known version, the cached
    /// value is returned and NO query runs — a version
    /// never changes mid-print, so a re-query then is
    /// pure risk (an extra MQTT connect competing with
    /// the status feed). A first-ever query (startup,
    /// version unknown) runs in any state. Returns the
    /// cached version, "" when never reported. Never
    /// throws except on cancellation: a failed query
    /// keeps the last-known value.</summary>
    public async Task<string> QueryFirmwareVersionAsync(CancellationToken ct, string state = "")
    {
        var now = DateTime.UtcNow;
        if (_firmwareVersion.Length > 0 && now - _firmwareVersionAt < TimeSpan.FromMinutes(60))
            return _firmwareVersion;
        if (_firmwareVersion.Length == 0 && _firmwareVersionAttemptAt != DateTime.MinValue
            && now - _firmwareVersionAttemptAt < TimeSpan.FromMinutes(10))
            return _firmwareVersion;
        if (_firmwareVersion.Length > 0
            && (string.Equals(state, "printing", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "paused", StringComparison.OrdinalIgnoreCase)))
            return _firmwareVersion;
        if (Deferred) return _firmwareVersion;
        var (ok, _) = CheckIdentity();
        if (!ok) return _firmwareVersion;
        _firmwareVersionAttemptAt = now;
        try
        {
            var payload = await FetchVersionWithWaitAsync(TimeSpan.FromSeconds(6), ct);
            if (payload is null) return _firmwareVersion;
            string version;
            try
            {
                using var doc = JsonDocument.Parse(payload);
                version = ParseFirmwareVersion(doc.RootElement);
                // 2026.1205-0359-mixed-fleet-versions: keep
                // the raw module array beside the parsed
                // version — the dashboard prefers it. A reply
                // with no modules leaves the previous array
                // alone (a failed/partial read never wipes a
                // good one); only a reply that HAS modules
                // replaces it.
                var modules = ExtractModules(doc.RootElement);
                if (modules.Count > 0)
                    _firmwareModules = modules;
            }
            catch
            {
                return _firmwareVersion;
            }
            if (version.Length == 0) return _firmwareVersion;
            if (!string.Equals(version, _firmwareVersion, StringComparison.Ordinal))
            {
                if (_firmwareVersion.Length > 0)
                    Program.Log($"[firmware] Printer '{Name}': installed version {_firmwareVersion} -> {version} (ota sw_ver).");
                _firmwareVersion = version;
            }
            _firmwareVersionAt = now;
            return _firmwareVersion;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return _firmwareVersion;
        }
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// does the printer's FTP root list a `cache`
    /// directory? FTP LIST the root and look for it —
    /// this check NEVER creates it (that is the
    /// uploader's job via curl --ftp-create-dirs). A
    /// missing /cache fails: uploads to /cache fail
    /// with curl exit 9 until it is restored. Returns
    /// (exists, detail).</summary>
    public async Task<(bool Exists, string Detail)> FtpCacheExistsAsync(CancellationToken ct)
    {
        // 2026.1213.2200-ftps-one-session-cached-start: Deferred
        // gated MQTT only — a non-owner bridge (stale Mac) still
        // opened FTPS list/upload/delete to both Bambus, stealing
        // the single FTPS slot the owner probes. FTPS defers too.
        if (Deferred) return (false, DeferredDetail);
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
            return (false, $"Printer '{Name}': no LAN access code in config — FTP /cache cannot be checked.");
        // IP AUTO-FIX (2026.1130.1780, §F.17): list the FTP root
        // at the first upload address (live host first, then
        // the dashboard-recorded address), not the
        // configured address only — a moved printer's /cache is
        // at the live address.
        // STORED-CONFIG IP RECONCILE (2026.1211.1929): try
        // EVERY upload address (live, recorded, stored,
        // second), not only [0] — X2D at .214 / P2S live .127
        // vs stored .125 must not fail ftp_cache on a dead
        // first rung. First host that answers decides.
        // 1243: self-test is an FTPS op — during 421 silence
        // it must not connect at all, and never walk stale
        // addresses (.125) multiplying connects. Live host only.
        var liveHost = LiveIp ?? RecordedIp ?? _cfg.Ip;
        if (FtpsPool.SilenceUntilUtc(liveHost) is { } silUntil)
            return (false, $"Printer '{Name}': FTP /cache check skipped — FTPS 421 silence until {silUntil:HH:mm:ss} UTC, no FTPS connect at all.");
        string? lastReason = null;
        foreach (var attempt in new[] { new AttemptAddress(liveHost, 990, false) })
        {
            var (ok, entries, reason) = await CurlFtps.ListAsync(attempt.Host, "bblp", _cfg.AccessCode, ct);
            if (!ok) { lastReason = $"{attempt.Host}: {reason}"; continue; }
            var found = entries.Any(e => string.Equals(e.Name.Trim(), "cache", StringComparison.OrdinalIgnoreCase));
            return found
                ? (true, $"Printer '{Name}': FTP /cache exists at {attempt.Host}.")
                : (false, $"Printer '{Name}': FTP root at {attempt.Host} lists {entries.Count} entr(ies) but no 'cache' directory — uploads to /cache will fail until it is restored.");
        }
        return (false, $"Printer '{Name}': FTP root listing failed on every address ({lastReason}).");
    }

    // 2026.1202.1785-fleet-hub-parity (G8): the /cache
    // inventory, 5-minute cached like the U1 file list
    // (SnapmakerAdapter.QueryPrinterFilesAsync). Null =
    // never successfully fetched (dashboard renders "Not
    // available"); on a fetch failure the last good list
    // is kept and returned, so a transient FTPS blip
    // never wipes the inventory.
    private List<CacheFile>? _cacheFiles;
    private DateTime _cacheFilesAt = DateTime.MinValue;
    private DateTime _cacheFilesFailAt = DateTime.MinValue;
    private static readonly TimeSpan CacheFilesTtl = TimeSpan.FromMinutes(5);

    /// <summary>G8: list the printer's /cache over FTPS
    /// (file name + size; md5 is always null — no hash
    /// command exists over Bambu FTPS, so the field is
    /// present-but-null, never invented). Cached 5
    /// minutes; forceRefresh re-lists immediately (the
    /// G1 start-time check uses it). Returns null when
    /// the list has never been fetched successfully, and
    /// also when a FORCED refresh fails — the G1 check
    /// must never skip an upload on a stale list. An
    /// unforced call keeps the last good list on failure.</summary>
    public async Task<List<CacheFile>?> ListCacheFilesAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if (Deferred) return forceRefresh ? null : _cacheFiles; // 2026.1213.2200: no FTPS when deferred
        if (!forceRefresh && _cacheFiles is not null
            && DateTime.UtcNow - _cacheFilesAt < CacheFilesTtl)
            return _cacheFiles;
        // 2026.1212.1536 STATUS CACHE-LIST: negative-cache a
        // failed status list for >=5 min — a failing FTPS list
        // must not re-connect every status tick and burn the
        // printer's single FTPS slot ahead of a send.
        if (!forceRefresh && DateTime.UtcNow - _cacheFilesFailAt < CacheFilesTtl)
            return _cacheFiles;
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
        {
            Program.Log($"[Bambu] Printer '{Name}': no LAN access code in config — /cache cannot be listed.");
            if (!forceRefresh) _cacheFilesFailAt = DateTime.UtcNow;
            return forceRefresh ? null : _cacheFiles;
        }
        var host = PrinterAddressFallback.UploadAddresses(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp)[0].Host;
        if (!forceRefresh)
        {
            // Skip the status FTPS list entirely while the
            // host is in 421 silence / congestion drain, or a
            // send is queued/in-flight for this printer —
            // the send owns the single FTPS slot.
            if (FtpsPool.SilenceUntilUtc(host) is not null
                || FtpsPool.CongestionActive(host, out _)
                || PrinterSendGate.Holder(Name) is not null
                || SendRegistry.InFlight(Name) > 0)
                return _cacheFiles;
        }
        var (ok, entries, reason) = await CurlFtps.ListAsync(host, "bblp", _cfg.AccessCode, ct, "/cache");
        if (!ok)
        {
            if (!forceRefresh) _cacheFilesFailAt = DateTime.UtcNow;
            Program.Log($"[Bambu] Printer '{Name}': /cache listing failed ({reason}) — {(forceRefresh ? "forced refresh, returning null" : "keeping last good list, negative-cached 5 min")}.");
            return forceRefresh ? null : _cacheFiles;
        }
        _cacheFilesFailAt = DateTime.MinValue;
        _cacheFiles = entries
            .Where(e => !e.IsDirectory)
            .Select(e => new CacheFile { FileName = e.Name, Md5 = null, SizeBytes = e.Size })
            .ToList();
        _cacheFilesAt = DateTime.UtcNow;
        return _cacheFiles;
    }

    /// <summary>TIMELAPSE + PRINTER STORAGE (Bridge V2b, §F.40/
    /// §F.45): list one directory on the printer over FTPS,
    /// fresh every call (no cache — a finish-time list must see
    /// the file the print just wrote). Returns the files as
    /// StorageFiles (name, size, modified when the listing
    /// carried a date, timelapse flag by directory), or null
    /// when the listing fails / no access code is configured.
    /// The caller decides what the list means (prune victims,
    /// timelapse candidate); this method never deletes.</summary>
    public async Task<List<StorageFile>?> ListPrinterFilesAsync(string directory, CancellationToken ct)
    {
        if (Deferred) return null; // 2026.1213.2200: no FTPS when deferred
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
        {
            Program.Log($"[Bambu] Printer '{Name}': no LAN access code in config — {directory} cannot be listed.");
            return null;
        }
        var host = PrinterAddressFallback.UploadAddresses(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp)[0].Host;
        var dir = "/" + directory.Trim('/').ToLowerInvariant();
        var (ok, entries, reason) = await CurlFtps.ListAsync(host, "bblp", _cfg.AccessCode, ct, dir);
        if (!ok)
        {
            Program.Log($"[Bambu] Printer '{Name}': {dir} listing failed ({reason}).");
            return null;
        }
        var isTimelapse = dir == "/timelapse";
        return entries
            .Where(e => !e.IsDirectory)
            .Select(e => new StorageFile(e.Name, e.Size, e.Modified, isTimelapse))
            .ToList();
    }

    /// <summary>TIMELAPSE (Bridge V2b, §F.45): download one
    /// file from the printer over FTPS to a local path.
    /// Returns (ok, reason). The local file is left in place
    /// on failure for the caller to delete.</summary>
    public async Task<(bool Ok, string Reason)> DownloadPrinterFileAsync(string remotePath, string localPath, CancellationToken ct, long? expectedBytes = null)
    {
        if (Deferred) return (false, DeferredDetail); // 2026.1213.2200
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
            return (false, $"Printer '{Name}': no LAN access code in config — FTPS download is not possible.");
        var host = PrinterAddressFallback.UploadAddresses(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp)[0].Host;
        var (ok, reason, _) = await CurlFtps.DownloadAsync(host, "bblp", _cfg.AccessCode, remotePath, localPath, ct,
            expectedBytes is > 0 ? UploadBudget.ForBytes(expectedBytes.Value) : null, expectedBytes);
        if (!ok) Program.Log($"[Bambu] Printer '{Name}': FTPS download of '{remotePath}' failed ({reason}).");
        return (ok, reason);
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, §F.40): delete one
    /// file on the printer over FTPS. Returns (ok, reason).
    /// The caller picks the victims (oldest first, never the
    /// currently printing file); this method only deletes.</summary>
    public async Task<(bool Ok, string Reason)> DeletePrinterFileAsync(string remotePath, CancellationToken ct)
    {
        if (Deferred) return (false, DeferredDetail); // 2026.1213.2200
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
            return (false, $"Printer '{Name}': no LAN access code in config — FTPS delete is not possible.");
        var host = PrinterAddressFallback.UploadAddresses(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp)[0].Host;
        var (ok, reason, _) = await CurlFtps.DeleteAsync(host, "bblp", _cfg.AccessCode, remotePath, ct);
        if (!ok) Program.Log($"[Bambu] Printer '{Name}': FTPS delete of '{remotePath}' failed ({reason}).");
        return (ok, reason);
    }

    /// <summary>AUTO-START BUILD — identify a Bambu MQTT
    /// candidate by serial: connect to the candidate IP
    /// with the known printer's serial + access code,
    /// subscribe to device/{serial}/report, send pushall,
    /// and return true ONLY if a report arrives on that
    /// serial's topic. A report on that topic proves the
    /// candidate IS that printer — no other printer
    /// answers for its serial. Used ONLY by IP-change
    /// auto-detection. Mirrors FetchReportAsync, but
    /// parameterized by candidate IP so a moved printer
    /// can be found before its config is updated.</summary>
    public static async Task<bool> TryIdentifyAsync(string ip, int mqttPort, string serial, string accessCode, CancellationToken ct)
    {
        // 2026.1129.1777-access-code-persist — thin wrapper
        // over the outcome-discriminating core below. The
        // catch-all preserves this method's original contract
        // (any failure, including cancellation, is false);
        // callers that need to tell a refusal from an
        // unreachable printer use TryIdentifyDetailedAsync.
        try
        {
            var (identified, _, _) = await TryIdentifyDetailedAsync(ip, mqttPort, serial, accessCode, ct);
            return identified;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>2026.1129.1777-access-code-persist — the
    /// outcome-discriminating form of TryIdentifyAsync, for
    /// the access-code verify flow (CONTRACT.md §R.4) and the
    /// local-code fallback: connect with the candidate code
    /// and tell the caller WHY it did or did not identify.
    /// Outcome is "verified" (a report arrived on the
    /// serial's topic — the code authenticated), "rejected"
    /// (the printer answered NotAuthorized — login denied),
    /// "unreachable" (the printer could not be reached at
    /// the address — connect failed or no report within 6 s)
    /// or "error" (the test itself failed; the reason travels
    /// in Detail). The method is static and touches NO
    /// adapter state: a verify test never adopts a code, on
    /// pass or on fail. Cancellation (ct) propagates instead
    /// of being reported as an outcome.</summary>
    public static async Task<(bool Identified, string Outcome, string Detail)> TryIdentifyDetailedAsync(string ip, int mqttPort, string serial, string accessCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(accessCode))
            return (false, "error", "Verify test needs a serial and a candidate code.");
        var factory = new MqttFactory();
        using var client = factory.CreateMqttClient();
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += e =>
        {
            received.TrySetResult(true);
            return Task.CompletedTask;
        };
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(ip, mqttPort)
            .WithCredentials("bblp", accessCode)
            .WithClientId($"c3d-bridge-{Guid.NewGuid():N}"[..24])
            .WithCleanSession()
            .WithTlsOptions(o => o
                .WithCertificateValidationHandler(_ => true)
                .WithSslProtocols(SslProtocols.Tls12))
            .Build();
        try
        {
            await client.ConnectAsync(options, ct);
            await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic($"device/{serial}/report"))
                .Build(), ct);
            var request = JsonSerializer.Serialize(new
            {
                pushing = new { sequence_id = "1", command = "pushall" },
            });
            await client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"device/{serial}/request")
                .WithPayload(request)
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);
            var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(6), ct));
            if (completed == received.Task && await received.Task)
                return (true, "verified", "The candidate code authenticated against the printer (MQTT identify proof).");
            return (false, "unreachable", $"The printer did not answer at {ip}:{mqttPort} within 6 seconds.");
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException ex) when (ex.ResultCode == MqttClientConnectResultCode.NotAuthorized)
        {
            return (false, "rejected", "The printer refused the candidate code (login denied).");
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException)
        {
            return (false, "unreachable", $"The printer could not be reached at {ip}:{mqttPort}.");
        }
        catch (MQTTnet.Exceptions.MqttCommunicationException)
        {
            // MQTTnet 4.x wraps a refused/reset TCP connect in
            // this, not in MqttConnectingFailedException: the
            // printer could not be reached, which is
            // "unreachable", not an indeterminate error.
            return (false, "unreachable", $"The printer could not be reached at {ip}:{mqttPort}.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A refused/reset connection can also surface as
            // a bare SocketException/IOException (or wrapped
            // in one) on this MQTTnet version: same verdict.
            if (ex is System.Net.Sockets.SocketException or System.IO.IOException
                || ex.InnerException is System.Net.Sockets.SocketException or System.IO.IOException)
                return (false, "unreachable", $"The printer could not be reached at {ip}:{mqttPort}.");
            return (false, "error", $"Verify test failed: {ex.Message}");
        }
        finally
        {
            try { await client.DisconnectAsync(); } catch { /* best effort */ }
        }
    }

    private async Task<(bool Ok, string Reason)> PublishCommandAsync(object command, CancellationToken ct)
    {
        // BRIDGE PRIORITY (2026.1111.2142): a deferred
        // printer takes no commands from this bridge —
        // start, pause, cancel, lights, home and reboot
        // all publish here, so one gate covers them all.
        // Refused with the reason, never sent: sending
        // would fight the owning bridge for the session.
        if (Deferred) return (false, DeferredDetail);

        var (ok, reason) = CheckIdentity();
        if (!ok) return (false, reason);

        // SECOND-ADDRESS FALLBACK (2026.1129.1775,
        // CONTRACT.md §F.12): a command goes to the
        // primary first, then to the recorded second
        // address when the primary does not answer — the
        // same address order as the status fetch. A command
        // carried by the second address is logged (commands
        // are operator actions, not a 30-second tick). When
        // every address fails, the PRIMARY's reason is
        // returned — it names the configured address, the
        // one the operator checks first.
        string? firstReason = null;
        // 2026.1213.1620: name the ladder, like FTPS upload.
        Program.Log($"[Bambu] Command to '{Name}': trying {string.Join(" -> ", PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _mqttPort, _cfg.SecondAddress, LiveIp, RecordedIp).Select(a => a.Host))} (live {LiveIp ?? "none"}, recorded {RecordedIp ?? "none"}, configured {_cfg.Ip})");
        // IP AUTO-FIX (2026.1130.1780, §F.17): a command goes
        // to the live-verified host first, then the
        // dashboard-recorded address, then the primary,
        // then the recorded second address — same order as
        // the status fetch.
        foreach (var attempt in PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _mqttPort, _cfg.SecondAddress, LiveIp, RecordedIp))
        {
            // (C) cancelled = stop: never republish the
            // command to the next address.
            ct.ThrowIfCancellationRequested();
            var (attemptOk, attemptReason) = await PublishCommandToAsync(command, attempt.Host, attempt.Port, ct);
            if (attemptOk)
            {
                if (!string.Equals(attempt.Host, _cfg.Ip, StringComparison.OrdinalIgnoreCase))
                    Program.Log($"[Bambu] Command to '{Name}' went via live/recorded address {attempt.Host}:{attempt.Port} (stored primary {_cfg.Ip} is stale).");
                return (true, "");
            }
            firstReason ??= attemptReason;
        }
        return (false, firstReason ?? $"Could not send command to printer '{Name}'.");
    }

    private async Task<(bool Ok, string Reason)> PublishCommandToAsync(object command, string host, int port, CancellationToken ct)
    {
        var factory = new MqttFactory();
        using var client = factory.CreateMqttClient();
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithCredentials("bblp", _cfg.AccessCode)
            .WithClientId($"c3d-bridge-{Guid.NewGuid():N}"[..24])
            .WithCleanSession()
            .WithTlsOptions(o => o
                .WithCertificateValidationHandler(_ => true)
                .WithSslProtocols(SslProtocols.Tls12))
            .Build();
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B7):
        // a per-attempt connect timeout (10 s): a black-holed
        // address used to stall the per-printer command queue
        // unboundedly (only the poll-loop token bounded it).
        // The publish itself still rides the caller's token.
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(options, connectTimeout.Token);
            await client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"device/{_cfg.Serial}/request")
                .WithPayload(JsonSerializer.Serialize(command))
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // (C) caller cancellation propagates; the
            // connect-timeout token alone (ct live) still
            // reports as a plain failure below.
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"Could not send command to printer '{Name}': {ex.Message}");
        }
        finally
        {
            try { await client.DisconnectAsync(); } catch { /* best effort */ }
        }
    }

    // Plate-filename repair (follow-up to 9d04e61): the dashboard
    // sanitizes ".gcode.3mf" to ".gcode_.3mf", and WordPress / Media
    // dedup renames a stored plate to ".gcode-<digits>.3mf"
    // (defensively also ".gcode_<digits>.3mf"). All three resolve to
    // the canonical Bambu plate name ".gcode.3mf"; anything else is
    // returned unchanged.
    // Bare ".gcode" (Nov 10, 2026): a plate record can also lose
    // its ".3mf" entirely ("plate1-19.gcode") - then the printer
    // receives a 3MF archive named as plain G-code and fails the
    // print with HMS 0500040000010003 ("The content of print file
    // is unreadable"). In the BambuAdapter context a ".gcode" name
    // is always such a plate (the dashboard only serves sliced
    // .gcode.3mf plates to Bambus; plain G-code is never a valid
    // Bambu print file), so appending ".3mf" here is safe.
    // No-underscore rule (Nov 7, 2026): Bambu/printer file names
    // must not contain "_". After the plate-extension repair above,
    // any remaining underscore is replaced with a hyphen, so the
    // name the printer receives is always clean. The repair runs
    // first, so the repaired ".gcode.3mf" suffix (which has no
    // underscore) is unaffected. Both UploadFileAsync and
    // StartPrintAsync call this, so the upload name and the start
    // command name are always the same sanitized value.
    public static string RepairPlateFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return fileName;
        var repaired = fileName;
        if (repaired.EndsWith(".gcode_.3mf", StringComparison.OrdinalIgnoreCase))
            repaired = repaired.Substring(0, repaired.Length - ".gcode_.3mf".Length) + ".gcode.3mf";
        else
        {
            var dedup = Regex.Match(repaired, @"\.gcode[-_]\d+\.3mf$", RegexOptions.IgnoreCase);
            if (dedup.Success)
                repaired = repaired.Substring(0, dedup.Index) + ".gcode.3mf";
        }
        if (repaired.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
            repaired += ".3mf";
        return SanitizePrinterFileName(repaired);
    }

    // Printer-bound filename sanitizer (Nov 7, 2026): Bambu/printer
    // file names must not contain "_". Replace every underscore with
    // a hyphen; the extension and the rest of the name are unchanged.
    // Used by RepairPlateFileName (Bambu) and by the Snapmaker
    // adapter, so every printer receives a clean name no matter
    // what the dashboard or Bambu Studio named the file.
    public static string SanitizePrinterFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return fileName;
        return fileName.Replace("_", "-", StringComparison.Ordinal);
    }
    /// <summary>FTPS HANDSHAKE (2026.1206.2307-ftps-handshake):
    /// the printers' port-990 server sends a PLAINTEXT FTP
    /// greeting ("220 ...") before TLS — it behaves like
    /// explicit FTPS on the implicit port. Both upload rungs
    /// used to start TLS immediately on connect, so both
    /// choked on the greeting bytes: curl/schannel
    /// SEC_E_INVALID_TOKEN (0x80090308, exit 35) and the
    /// built-in SslStream "Cannot determine the frame size
    /// or a corrupted frame was received"
    /// (AuthenticationException). THE EVIDENCE (Dec 6,
    /// fetched before the 2112 update wiped bridge.log):
    /// all three Dec 6 P2S failures (09:57:56
    /// farm_1796524934_4081, 10:45:16 farm_1796571042_7751,
    /// 11:14:11 farm_4081) show BOTH rungs failing at the
    /// CONTROL-channel TLS handshake, before any FTP
    /// command. That refutes the old "fault is in curl's
    /// Schannel backend" claim — the .NET SslStream fails
    /// identically, and the same SslStream stack with the
    /// same TLS 1.2 pin works live to the same printers'
    /// MQTT port 8883 (live AMS data). The fault is the
    /// server's FIRST BYTES on 990, not any client stack.
    /// A TLS version/cipher/SNI refusal would arrive as a
    /// parseable TLS alert record — a different error than
    /// a corrupted frame — so (b) older TLS, (c) SNI, and
    /// (d) session reuse are refuted by the error strings
    /// themselves; only (a) non-TLS bytes first fits both.
    /// CORRECTION to the 1803 comment this replaces: its
    /// "listing works, upload fails" premise never held —
    /// the LIST failed too (self-test ftp_cache 8/11 on
    /// BOTH Bambus all day Dec 4). Both paths do the same
    /// control handshake and both fail at it; there is no
    /// upload-vs-list discriminator at the handshake. What
    /// changed: FTPS worked Dec 3 ~23:40 with the
    /// identical binary and config and broke Dec 4
    /// daytime — a printer-side (firmware) change to the
    /// 990 server, not a bridge change. THE FIX, both
    /// rungs adaptive so EITHER server behaviour works:
    /// built-in rung probes for the greeting before TLS
    /// (ImplicitFtps.ConnectAndLoginAsync: consume it,
    /// send AUTH TLS, then TLS; a pure-implicit server
    /// that sends nothing is untouched); curl rung tries
    /// implicit first and, on exit 35 only, retries once
    /// as explicit FTPS (ftp:// + ssl-reqd reads the
    /// greeting and sends AUTH TLS itself). If the live
    /// printer turns out to be something else entirely
    /// (no greeting, a real TLS break), both rungs now
    /// fail with a reason naming the exact stage, and
    /// nothing here regresses the pure-implicit path —
    /// the harness proves both server shapes.</summary>
    public async Task<(bool Ok, string Reason)> UploadFileAsync(string localPath, string fileName, CancellationToken ct)
    {
        if (Deferred) return (false, DeferredDetail); // 2026.1213.2200: non-owner never uploads
        var (ok, reason) = CheckIdentity();
        // 2026.1213.0312-send-ack-background-prep: an identity
        // refusal is a failed dispatch too — it returned before
        // the failure snapshot, so the job looped while printer
        // health failures read 0.
        if (!ok) { FtpsHealth.NoteFailure(FtpsCanonicalKey); return (false, reason); }
        // Repair dashboard-mangled plate filenames (see
        // RepairPlateFileName): the dashboard sanitizes ".gcode.3mf"
        // to ".gcode_.3mf", and WordPress/Media dedup renames it to
        // ".gcode-<digits>.3mf"; Bambu printers reject both forms.
        var uploadFileName = RepairPlateFileName(fileName);
        if (!string.Equals(uploadFileName, fileName, StringComparison.Ordinal))
            Program.Log($"[Bambu] Repaired mangled plate filename '{fileName}' -> '{uploadFileName}' for upload");
        // IP AUTO-FIX (2026.1130.1780, CONTRACT.md §F.17): the
        // upload used to try the configured address ONLY — the
        // Nov 29 P2S outage: the printer had moved 10.0.0.125
        // -> 10.0.0.127 and every FTPS upload timed out (curl
        // exit 28) against the stale address while the printer
        // sat live and idle at the new one. The upload now tries
        // the addresses in order — the live-verified host first
        // (where the printer's serial-proven MQTT reports come
        // from), then the dashboard-recorded address (the
        // machine-config printer_ip, serial-matched — 2026.1207,
        // Dec 7 live case: the P2S's local config still held
        // the stale 10.0.0.125, the fresh bridge had no live
        // report yet, and the upload timed out against the dead
        // .125 without ever trying the dashboard-known .127;
        // the recorded rung closes that window), then the
        // configured primary, then the recorded second address
        // (§F.12) — all on FTPS port 990. A host that answers
        // takes the file; a host that fails falls through to
        // the next instead of failing the job. The curl retry
        // (3 attempts, 1767) still runs per host, so a dead
        // primary costs its bounded retries before the next
        // host is tried; with a live host known — the normal
        // running case — the first host answers at once.
        // When every host fails, the FIRST host's reason is
        // returned: it names the live/configured address the
        // operator checks first.
        string? firstReason = null;
        // 2026.1213.0220: snapshot before the ladder; a failed
        // dispatch whose wrappers counted nothing (non-
        // congestion, suppressed/exception exit, or the 0155
        // congestion exemption when no wrapper marked it)
        // gets exactly one NoteFailure at the exit. Wrappers
        // that already counted are never double-counted.
        int ftpsFailuresBefore = FtpsHealth.CountsFor(FtpsCanonicalKey, Name, Ip, LiveIp, SerialKey).Failures;
        void CountFtpsFailureOnce()
        {
            if (FtpsHealth.CountsFor(FtpsCanonicalKey, Name, Ip, LiveIp, SerialKey).Failures <= ftpsFailuresBefore)
                FtpsHealth.NoteFailure(FtpsCanonicalKey);
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the whole upload — all
        // hosts, both rungs — is bounded (10 min). Each
        // host's ladder is already bounded (curl 240 s +
        // built-in 240 s), but without an overall bound a
        // multi-host failure spirals past the watchdog's
        // grace. Stop before a host once 9 min have passed;
        // the job fails with the first host's reason and
        // can be re-dispatched on the next poll.
        var uploadStarted = DateTime.UtcNow;
        long uploadBytes = 0;
        try { uploadBytes = new FileInfo(localPath).Length; } catch { /* floor */ }
        // FILE-SIZED overall bound (2026.1212.1006): upload
        // budget + 2 min for host ladder/drains, replacing
        // the flat 9-min stop.
        var overallBudget = UploadBudget.ForBytes(uploadBytes) + TimeSpan.FromMinutes(2);
        try
        {
            var targets = PrinterAddressFallback.UploadAddresses(_cfg.Ip, _cfg.SecondAddress, LiveIp, RecordedIp);
            // 2026.1213.1540: name the ladder tried, so a
            // stale-first upload is diagnosable from the log
            // alone (live first, recorded, configured, second).
            Program.Log($"[Bambu] FTPS upload to '{Name}': trying {string.Join(" -> ", targets.Select(t => t.Host))} (live {LiveIp ?? "none"}, recorded {RecordedIp ?? "none"}, configured {_cfg.Ip})");
            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested(); // (C) no next-address upload on cancel
                if (DateTime.UtcNow - uploadStarted >= overallBudget)
                {
                    Program.Log($"[Bambu] FTPS upload to printer '{Name}' stopped: overall {overallBudget.TotalSeconds:F0}s budget reached after {i} host(s); job fails instead of spiralling.");
                    break;
                }
                var attempt = targets[i];
                var hasNext = i + 1 < targets.Count;
                // Primary path: curl reuses the control channel TLS session
                // for the data channel, which Bambu printers on current
                // firmware require (proven live Nov 3, 2026: 90MB via curl
                // succeeded where the built-in uploader failed).
                // 2026.1212.1412-ftps-explicit-curl-shift: no
                // CurlBroken built-in-only branch — explicit curl
                // is always probed first (CurlFtps.UploadAsync),
                // implicit curl fallback, built-in last.
                // One deadline for the whole ladder: pool
                // wait + curl + drain + built-in all draw
                // from the same remaining budget.
                TimeSpan Remaining() => overallBudget - (DateTime.UtcNow - uploadStarted);
                if (Remaining() <= TimeSpan.Zero) break;
                var curl = await CurlFtps.UploadAsync(attempt.Host, "bblp", _cfg.AccessCode!, localPath, "/cache/" + uploadFileName, ct, Remaining());
                if (curl.Ok)
                {
                    LogUploadTarget(attempt.Host);
                    Program.Log($"[Bambu] Uploaded '{uploadFileName}' to '/cache/{uploadFileName}' ({new System.IO.FileInfo(localPath).Length} bytes)");
                    RecordCacheUpload(uploadFileName, localPath);
                    return (true, "");
                }
                // FTPS LADDER, SECOND RUNG (2026.1204.1800-ftps-fix):
                // the curl rung failed (or curl.exe is missing) —
                // try the built-in SslStream uploader once for this
                // host before moving to the next address. This
                // reverses the 1767 rule that forbade ImplicitFtps
                // as a fallback on curl failure: that rule assumed
                // curl worked, and curl now fails 100% at the TLS
                // handshake (Dec 4, SEC_E_INVALID_TOKEN, both
                // Bambus), while the built-in uploader's Nov 3
                // defects (no PBSZ/PROT, STOR-before-handshake,
                // single giant write) are fixed in this build.
                // 2026.1213.2200-ftps-one-session-cached-start:
                // 421/congestion = the single slot is held. The
                // old ladder drained 60s then opened built-in,
                // stall-retried, then walked the next address —
                // up to five fresh sessions per probe dispatch,
                // each re-arming 421 on both Bambus (probe
                // cycling). One session per probe: stop here.
                // Silence is already armed by the curl wrapper;
                // next probe is the dashboard probe-due dispatch.
                if (FtpsPool.IsCongestion(curl.Reason))
                {
                    CountFtpsFailureOnce();
                    Program.Log($"[Bambu] FTPS upload to '{Name}' at {attempt.Host}: 421/congestion ({CurlFtps.OneLine(curl.Reason)}) — ladder stopped, ONE session this probe; no built-in/next-address session into the held slot.");
                    return (false, $"FTPS upload to printer '{Name}' failed: {CurlFtps.OneLine(curl.Reason)}");
                }
                // Drain between rungs: curl session must clear
                // printer's single slot before built-in connects.
                var drainWait = FtpsPool.Drain;
                if (drainWait > Remaining()) drainWait = Remaining() > TimeSpan.Zero ? Remaining() : TimeSpan.Zero;
                if (drainWait > TimeSpan.Zero) await Task.Delay(drainWait, ct);
                var builtInBudget = Remaining();
                var builtInCap = CurlFtps.RungTimeout(builtInBudget, 0.7);
                var fileFloor = UploadBudget.ForBytes(uploadBytes);
                if (builtInCap < fileFloor) builtInCap = builtInBudget < fileFloor ? builtInBudget : fileFloor;
                (bool Ok, string Reason) implicitResult = Remaining() <= TimeSpan.Zero
                    ? (false, $"FTPS upload deadline exhausted after curl rung ({overallBudget.TotalSeconds:F0}s file-sized budget); built-in rung not started")
                    : await ImplicitFtps.UploadAsync(attempt.Host, 990, "bblp", _cfg.AccessCode!, localPath, "/cache/" + uploadFileName, ct, builtInCap);
                // STALL RETRY (2026.1212.1006, kept from the old
                // CurlBroken branch): a stall abort freed the
                // session; drain, then ONE built-in retry.
                if (!implicitResult.Ok && implicitResult.Reason.Contains("stalled", StringComparison.OrdinalIgnoreCase)
                    && !FtpsPool.Is421(implicitResult.Reason)
                    && DateTime.UtcNow - uploadStarted < overallBudget)
                {
                    FtpsHealth.NoteStall(attempt.Host);
                    Program.Log($"[Bambu] FTPS upload to '{Name}' at {attempt.Host} stalled ({CurlFtps.OneLine(implicitResult.Reason)}); draining {FtpsPool.CongestionDrain.TotalMinutes:F0} min and retrying built-in once (single probe).");
                    FtpsPool.MarkCongested(attempt.Host, implicitResult.Reason);
                    var stallDrain = FtpsPool.CongestionDrain;
                    if (stallDrain > Remaining()) stallDrain = Remaining();
                    if (stallDrain > TimeSpan.Zero) await Task.Delay(stallDrain, ct);
                    implicitResult = Remaining() <= TimeSpan.Zero
                        ? (false, implicitResult.Reason + "; stall retry not started: file-sized deadline exhausted")
                        : await ImplicitFtps.UploadAsync(attempt.Host, 990, "bblp", _cfg.AccessCode!, localPath, "/cache/" + uploadFileName, ct, Remaining());
                }
                if (implicitResult.Ok)
                {
                    LogUploadTarget(attempt.Host);
                    Program.Log($"[Bambu] Uploaded '{uploadFileName}' to '/cache/{uploadFileName}' ({new System.IO.FileInfo(localPath).Length} bytes) via built-in uploader");
                    RecordCacheUpload(uploadFileName, localPath);
                    return implicitResult;
                }
                // 2026.1213.2200: built-in 421/congestion also
                // ends the ladder — next address is the same
                // printer/slot, another session only re-arms it.
                if (FtpsPool.IsCongestion(implicitResult.Reason))
                {
                    CountFtpsFailureOnce();
                    Program.Log($"[Bambu] FTPS upload to '{Name}' at {attempt.Host}: built-in 421/congestion ({CurlFtps.OneLine(implicitResult.Reason)}) — ladder stopped, no next-address session.");
                    return (false, $"FTPS upload to printer '{Name}' failed: {CurlFtps.OneLine(curl.Reason + "; built-in uploader: " + implicitResult.Reason)}");
                }
                firstReason ??= curl.CurlMissing
                    ? CurlFtps.OneLine(implicitResult.Reason)
                    // QUEUE-CLEARING (2026.1206.1803, item B7):
                    // the returned reason names BOTH rungs — the
                    // curl reason first (the existing shape,
                    // unchanged as a prefix) plus the built-in
                    // rung's staged reason. Until this build only
                    // the curl reason reached the dashboard, so
                    // the job's failure read "curl FTPS upload
                    // failed (exit 35)" and the built-in
                    // rung's verdict (which stage it reached,
                    // what the server answered) stayed in the
                    // bridge log only. The per-host log line
                    // below still carries both reasons in full.
                    // FTPS CAPTURE (2026.1206.2112-ftps-capture):
                    // the combined reason is flattened (OneLine)
                    // so the returned reason and the log line
                    // below are single-line — the built-in
                    // reason can carry newlines from an
                    // exception message, and the Dec 6 both-rung
                    // line proved a multi-line entry is only
                    // half-retrieved by a pattern grep.
                    : CurlFtps.OneLine(curl.Reason + "; built-in uploader: " + implicitResult.Reason);
                Program.Log(hasNext
                    ? $"[Bambu] FTPS upload to '{Name}' at {attempt.Host}:990 failed via curl ({curl.Reason}) and via built-in uploader ({CurlFtps.OneLine(implicitResult.Reason)}); trying the next address."
                    : $"[Bambu] FTPS upload to '{Name}' at {attempt.Host}:990 failed via curl ({curl.Reason}) and via built-in uploader ({CurlFtps.OneLine(implicitResult.Reason)}); no more addresses to try.");
            }
            // 2026.1213.0155-ftps-health-count-all-upload-failures:
            // FtpsHealth only counted congestion-class reasons
            // (421/EOF/reset via MarkCongested). TLS handshake
            // timeouts / exit 35 / auth failures never counted,
            // so ftps_failures_hour stayed under the dashboard
            // FTPS-blocked threshold and both Bambus looped
            // job_sent -> upload_failed -> job_sent. Count every
            // failed dispatch once (congestion rungs already did).
            CountFtpsFailureOnce();
            return (false, $"FTPS upload to printer '{Name}' failed: {firstReason ?? "no address answered"}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // (C) drop-all/shutdown cancel propagates
        }
        catch (Exception ex)
        {
            CountFtpsFailureOnce(); // suppressed/exception exits count too (0220)
            return (false, $"FTPS upload to printer '{Name}' failed: {ex.Message}");
        }
    }

    /// <summary>IP AUTO-FIX (2026.1130.1780, §F.17): log the
    /// upload's host once per change, like NoteReportAddress
    /// does for live reports — a switch to (or back from) a
    /// moved address is one line, not one per upload.</summary>
    private string? _lastUploadHost;

    /// <summary>G1 UPLOAD JOURNAL (2026.1202.1785-fleet-hub-
    /// parity): after a successful upload, record the exact
    /// bytes this bridge put on this printer (full-file MD5
    /// + size, under the repaired name) so a later identical
    /// print can skip its upload. Best-effort, never throws:
    /// a missed record only means the next identical print
    /// uploads again. The plate-gcode MD5 rides along as
    /// informational context (the skip decision uses the
    /// full-file MD5).</summary>
    private void RecordCacheUpload(string uploadFileName, string localPath)
    {
        try
        {
            long size;
            try { size = new FileInfo(localPath).Length; }
            catch { return; }
            var fullMd5 = CachedFileReprint.ComputeFileMd5(localPath);
            if (string.IsNullOrEmpty(fullMd5))
                return;
            string? plateMd5 = null;
            if (uploadFileName.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase) ||
                uploadFileName.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase))
            {
                var md5 = ReadPlateMetadata(localPath).Md5;
                plateMd5 = string.IsNullOrEmpty(md5) ? null : md5;
            }
            CachedFileReprint.RecordUpload(SerialKey, uploadFileName, size, fullMd5, plateMd5);
        }
        catch
        {
            // Journal is an optimization record, never a gate.
        }
    }
    private void LogUploadTarget(string host)
    {
        if (string.Equals(host, _lastUploadHost, StringComparison.OrdinalIgnoreCase)) return;
        var was = _lastUploadHost;
        _lastUploadHost = host;
        if (!string.Equals(host, _cfg.Ip, StringComparison.OrdinalIgnoreCase))
            Program.Log($"[Bambu] Upload to '{Name}' went to {host}:990 (configured primary {_cfg.Ip} did not answer or is stale).");
        else if (was is not null)
            Program.Log($"[Bambu] Upload to '{Name}' is back on the configured primary {_cfg.Ip}:990.");
    }
    // H2-ONLY (2026.1108, Marlena's decision): EVERY Bambu
    // start uses the H2-style project_file payload — the legacy
    // P1-style payload (url file:///sdcard/cache/<name>, md5 "",
    // boolean flags, project_id/task_id/subtask_id "0", fixed
    // ams_mapping [0,-1,-1,-1,-1]) is DELETED, so the old command
    // can never be sent again. History: the P2S rejected the
    // legacy payload with 0500-4002 (five identical failures)
    // until it was moved to the H2 form Nov 5, 2026
    // (bambu-printer-mcp PR #15, verified on a real P2S running
    // firmware 01.02.00.00); the X2D's Nov 7 clean-filename
    // retry (fresh hyphen-only plate, SHA-256 verified) still
    // answered 0500-4002, fresh 8 s after print_started
    // (print_error 83902466 = 0x05004002), so the X2D takes the
    // same H2 route with the dual-nozzle mapping work below.
    // The UsesH2ProjectFile gate is deleted with the legacy
    // path. The fleet is P2S + X2D only, both H2-family — if a
    // P1-series printer is ever added, its own start path must
    // be re-introduced; the legacy form is gone, not preserved.
    // Dual-nozzle differences live in IsDualNozzle /
    // ReadNozzleMapping / the dual-nozzle form of
    // H2Mapping2Entry below.

    // Dual-nozzle Bambu (X2D): the H2 project_file carries the
    // extra nozzle_mapping field and dual-nozzle mapping
    // semantics. The serial prefix is the load-bearing check
    // (the shop config's Type value for the X2D was not
    // re-verified when this was written — "x2d" mirrors the
    // P2S "p2s" pattern and LithophanePoller's "x2d" slug).
    // PUBLIC (2026.1117.1920-gcode3mf-package): FarmPoller
    // reads it to choose the physical_extruder_map when
    // packaging a plain G-code slice into a real .gcode.3mf
    // plate at dispatch.
    public bool IsDualNozzle =>
        (_cfg.Serial ?? "").StartsWith("20P", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(_cfg.Type, "x2d", StringComparison.OrdinalIgnoreCase);

    /// <summary>X2D AUX-REACH PLUMBING (2026.1204.1798-aux-
    /// reach, CONTRACT.md Sec. Q.1): the effective AMS-unit
    /// -> nozzle map for this printer — the served
    /// `ams_nozzle_map` from the local config when it has
    /// any usable entry, else the X2D default (AMS 0 ->
    /// nozzle 1, AMS 1 -> nozzle 2) on a dual-nozzle
    /// printer, else empty. Construction-time: the config
    /// record is read at adapter build, and a map the
    /// dashboard publishes later takes effect at the next
    /// bridge restart (the registry only rebuilds on an
    /// empty list). The FarmPoller passes this to the
    /// pre-send verifier's routing check.</summary>
    public IReadOnlyDictionary<int, int> AmsNozzleMap =>
        AuxReach.EffectiveMap(_cfg.AmsNozzleMap, IsDualNozzle);

    /// <summary>The AMS unit feeding the aux nozzle (2)
    /// per the effective map, or null when no unit feeds
    /// it (single-nozzle printer, or a map that names no
    /// aux unit) — then only the external spool can feed
    /// the aux, as before.</summary>
    public int? AuxFeedAmsUnit() => AuxReach.UnitForNozzle(AmsNozzleMap, AuxReach.AuxLogicalExtruder);

    /// <summary>2026.1202.0319-watchtower-phase2 (gap #21):
    /// printer model from the factory serial prefix — the
    /// only printer-derived model signal the bridge
    /// receives (the MQTT print object carries no model
    /// field, and the config Type is the dashboard's own
    /// record, so it must never round-trip as bridge data).
    /// "20P…" → X2D, "22E…" → P2S: the two verified fleet
    /// serials (20P9AJ611600877, 22E8AJ5C0900458), the same
    /// prefix check IsDualNozzle already bets dual-nozzle
    /// behavior on. Any other prefix reads "" — unknown,
    /// never guessed; a future Bambu model needs a prefix
    /// entry here before the bridge names it. The serial
    /// itself is printer-proven: MQTT login uses it as the
    /// username, so a wrong serial cannot connect.</summary>
    public static string ModelFromSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return "";
        if (serial.StartsWith("20P", StringComparison.OrdinalIgnoreCase)) return "X2D";
        if (serial.StartsWith("22E", StringComparison.OrdinalIgnoreCase)) return "P2S";
        return "";
    }

    // Plate metadata for the H2 start payload, read from the
    // downloaded .3mf at localPath. Returns (filamentCount,
    // usedPositions, md5). Never throws: any unreadable piece
    // falls back (count 1, used [0], md5 "") and the failure is
    // logged — a metadata failure must not block the start.
    // filamentCount follows bambu-printer-mcp's
    // resolveProjectFileMetadata: the authoritative source is
    // the gcode header "; filament_colour = ..." (count of
    // ;-separated colours), falling back to "; filament_ids = ...".
    // usedPositions come from Metadata/plate_1.json filament_ids.
    // md5 is the MD5 of Metadata/plate_1.gcode — read from the
    // slicer's Metadata/plate_1.gcode.md5 entry when present,
    // else computed over the entry bytes.
    // PUBLIC (2026.1129.1779-slice-config-complete): the
    // regression harness reads the exact filament count
    // StartPrint derives — the count ReadNozzleMapping is
    // validated against — so the reproduction uses the real
    // number, never a hand-counted one.
    public static (int FilamentCount, int[] UsedPositions, string Md5) ReadPlateMetadata(string? localPath)
    {
        var fallback = (1, new[] { 0 }, "");
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            return fallback;
        try
        {
            using var zip = new ZipArchive(File.OpenRead(localPath), ZipArchiveMode.Read);
            var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null)
                return fallback;
            var filamentCount = 1;
            var usedPositions = new[] { 0 };
            var md5 = "";
            var md5Entry = zip.GetEntry("Metadata/plate_1.gcode.md5");
            if (md5Entry is not null)
            {
                using var md5Reader = new StreamReader(md5Entry.Open());
                var text = md5Reader.ReadToEnd().Trim().ToLowerInvariant();
                if (text.Length == 32 && Regex.IsMatch(text, "^[0-9a-f]{32}$"))
                    md5 = text;
            }
            using (var gcodeStream = gcodeEntry.Open())
            {
                var head = new byte[32 * 1024];
                var read = 0;
                while (read < head.Length)
                {
                    var n = gcodeStream.Read(head, read, head.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                var headText = Encoding.UTF8.GetString(head, 0, read);
                var colour = Regex.Match(headText, @";\s*filament_colour\s*=\s*([^\r\n]+)", RegexOptions.IgnoreCase);
                if (colour.Success)
                {
                    filamentCount = Math.Max(1, colour.Groups[1].Value.Split(';').Count(s => !string.IsNullOrWhiteSpace(s)));
                }
                else
                {
                    var ids = Regex.Match(headText, @";\s*filament_ids\s*=\s*([^\r\n]+)", RegexOptions.IgnoreCase);
                    if (ids.Success)
                        filamentCount = Math.Max(1, ids.Groups[1].Value.Split(';').Count(s => !string.IsNullOrWhiteSpace(s)));
                }
            }
            if (string.IsNullOrEmpty(md5))
            {
                // No usable .md5 entry: compute over the gcode bytes.
                using var fullStream = gcodeEntry.Open();
                using var md5Hash = MD5.Create();
                md5 = Convert.ToHexString(md5Hash.ComputeHash(fullStream)).ToLowerInvariant();
            }
            var jsonEntry = zip.GetEntry("Metadata/plate_1.json");
            if (jsonEntry is not null)
            {
                try
                {
                    using var jsonReader = new StreamReader(jsonEntry.Open());
                    using var doc = JsonDocument.Parse(jsonReader.ReadToEnd());
                    if (doc.RootElement.TryGetProperty("filament_ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                    {
                        var ids = idsEl.EnumerateArray()
                            .Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out _))
                            .Select(e => e.GetInt32())
                            .Where(i => i >= 0)
                            .ToArray();
                        if (ids.Length > 0)
                            usedPositions = ids;
                    }
                }
                catch { /* malformed plate_1.json: keep [0] */ }
            }
            filamentCount = Math.Max(Math.Max(filamentCount, usedPositions.Max() + 1), 1);
            return (filamentCount, usedPositions, md5);
        }
        catch (Exception ex)
        {
            Program.Log($"[Bambu] Plate metadata read failed ({ex.GetType().Name}: {ex.Message}); using single-filament defaults.");
            return fallback;
        }
    }

    // H2 ams_mapping2 entry (bambu-printer-mcp ams-mapping.ts,
    // bridgeAmsMapping2Entry, single-nozzle form): tray values
    // 0..n map to ams_id = tray / 4, slot_id = tray % 4; -1 (and
    // the 255 virtual tray) mean unused.
    // Dual-nozzle form (same function, dualNozzle = true):
    // virtual trays carry slot_id 0 instead of echoing the
    // virtual id ({254,0} / {255,0}), and AMS-HT trays
    // (>= 128) carry {ams_id: value, slot_id: 0}. For real
    // AMS trays (0..n) both forms agree ({ams_id: 0,
    // slot_id: 0} for tray 0), so today's single-slot tray-0
    // jobs are unaffected — the difference only matters for
    // external-spool / AMS-HT jobs.
    private static object H2Mapping2Entry(int v, bool dualNozzle = false)
    {
        if (v < 0) return new { ams_id = 255, slot_id = 255 };
        if (dualNozzle)
        {
            if (v == 255) return new { ams_id = 255, slot_id = 0 };
            if (v == 254) return new { ams_id = 254, slot_id = 0 };
            if (v >= 128) return new { ams_id = v, slot_id = 0 };
        }
        else
        {
            if (v == 255) return new { ams_id = 255, slot_id = 255 };
            if (v == 254) return new { ams_id = 254, slot_id = 254 };
            if (v >= 128) return new { ams_id = 128, slot_id = v - 128 };
        }
        return new { ams_id = v / 4, slot_id = v % 4 };
    }

    // X2D nozzle_mapping (2026.1108): the raw MQTT
    // project_file command on multi-extruder printers carries
    // nozzle_mapping, a flat int array, 3MF filament slot ->
    // physical nozzle (ChestnutLabs printer-protocol-orchard,
    // protocols/bambu.md, "Print-time routing": "nozzle_mapping
    // (flat int array, 3MF-slot -> physical nozzle) on
    // multi-extruder / H2D only"). bambu-printer-mcp never
    // constructs this value — it is a caller-supplied raw JSON
    // string for FULU PrintParams / the native helper — so it
    // is composed here from the plate's own slicer metadata.
    // Composition (bambu-printer-mcp index.ts:3378 — "the gcode
    // header's filament_map (1=left, 2=right) says which nozzle
    // each filament was sliced for"; CHANGELOG 1.1.29 — "Bind
    // each selected spool to the inspected plate's composed
    // filament_map and physical_extruder_map"):
    //   physical nozzle for slot i =
    //     physical_extruder_map[filament_map[i] - 1]
    // filament_map is 1-based (1 = left, 2 = right);
    // physical_extruder_map is indexed by 1-based logical
    // extruder minus 1 and holds 0-based physical nozzle ids.
    // Verified against the real X2D collar plate
    // (Ryobi-Stick-Collar-1x-Support.gcode.3mf):
    //   filament_map = [1,1,1,1],
    //   physical_extruder_map = [1,0]
    //   -> nozzle_mapping = [1,1,1,1] (every slot -> physical
    //   nozzle 1, the left/deputy nozzle; cross-checked by the
    //   plate's start G-code, which heats T1:
    //   M104 ... T{filament_map[0] % 2} = T1).
    // The array is project-length, parallel to ams_mapping.
    // Returns null when the maps cannot be read or fail
    // validation — the caller must NOT guess a value.
    // Never throws.
    // PUBLIC (2026.1129.1779-slice-config-complete): the
    // regression harness calls the exact StartPrint derivation
    // — a private method cannot be the proof that the 22:08
    // failure reproduces and that the fix unblocks it.
    public static int[]? ReadNozzleMapping(string? localPath, int filamentCount)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath) || filamentCount < 1)
            return null;
        try
        {
            using var zip = new ZipArchive(File.OpenRead(localPath), ZipArchiveMode.Read);
            var (configMap, configPhys) = ReadConfigMapsFromZip(zip);
            // (1) The config maps, when they compose — the
            // normal path, and the only path before 1779.
            if (configMap is not null && configPhys is not null)
            {
                var fromConfig = ComposeNozzleMapping(configMap, configPhys, filamentCount);
                if (fromConfig is not null)
                    return fromConfig;
            }
            // (2) HEADER FALLBACK (2026.1129.1779-slice-config-
            // complete): when the config cannot compose (short
            // map, bad value, unreadable), derive the mapping
            // from the plate's own embedded G-code header
            // filament_map + physical map — but ONLY when the
            // header map is COMPLETE (covers filamentCount)
            // and CONSISTENT with whatever the config says
            // (same value at every position the config covers;
            // same physical map when both sources carry one).
            // A short or inconsistent header still returns
            // null (HOLD) — never a guessed nozzle. This is
            // defense-in-depth only: dispatch and the slice
            // service normalize the config first, so a plate
            // that reaches StartPrint with a short config has
            // already been repaired; this fallback covers a
            // plate that bypassed both.
            var (headerMap, headerPhys) = TryReadHeaderMaps(zip);
            if (headerMap is not null && headerMap.Count >= filamentCount)
            {
                IReadOnlyList<int>? physical = headerPhys is not null && headerPhys.Count >= 2
                    ? headerPhys
                    : configPhys;
                if (physical is not null)
                {
                    var consistent = true;
                    if (configMap is not null)
                    {
                        for (var i = 0; i < Math.Min(configMap.Length, filamentCount); i++)
                        {
                            if (configMap[i] != headerMap[i])
                            {
                                consistent = false;
                                break;
                            }
                        }
                    }
                    if (consistent && configPhys is not null && configPhys.Length >= 2 &&
                        headerPhys is not null && headerPhys.Count >= 2 &&
                        (configPhys[0] != headerPhys[0] || configPhys[1] != headerPhys[1]))
                        consistent = false;
                    if (consistent)
                    {
                        var fromHeader = ComposeNozzleMapping(headerMap, physical, filamentCount);
                        if (fromHeader is not null)
                        {
                            Program.Log("[Bambu] nozzle_mapping derived from the plate G-code header (project_settings.config incomplete); the config is normalized at dispatch/slice time — this fallback is defense-in-depth only.");
                            return fromHeader;
                        }
                    }
                }
            }
            return null;
        }
        catch (Exception ex)
        {
            Program.Log($"[Bambu] Nozzle mapping read failed ({ex.GetType().Name}: {ex.Message}); no nozzle_mapping will be sent.");
            return null;
        }
    }

    /// <summary>SLICE CONFIG COMPLETE (2026.1129.1779-slice-
    /// config-complete): the config-only nozzle_mapping
    /// derivation — the exact 1778 code path (config maps
    /// composed, nothing else). Returns null when the config
    /// maps cannot compose (missing, unreadable, short, bad
    /// value). The regression harness calls this to prove the
    /// 22:08 failure reproduces on the short-config plate;
    /// production StartPrint goes through ReadNozzleMapping,
    /// which falls back to the header when this returns null.
    /// Never throws.</summary>
    public static int[]? TryReadNozzleMappingFromConfig(string? localPath, int filamentCount)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath) || filamentCount < 1)
            return null;
        try
        {
            using var zip = new ZipArchive(File.OpenRead(localPath), ZipArchiveMode.Read);
            var (configMap, configPhys) = ReadConfigMapsFromZip(zip);
            if (configMap is null || configPhys is null) return null;
            return ComposeNozzleMapping(configMap, configPhys, filamentCount);
        }
        catch (Exception ex)
        {
            Program.Log($"[Bambu] Nozzle mapping (config) read failed ({ex.GetType().Name}: {ex.Message}); no nozzle_mapping will be sent.");
            return null;
        }
    }

    /// <summary>Read the filament_map + physical_extruder_map
    /// out of a plate's project_settings.config entry in an
    /// already-open ZIP. Each side is null when the config is
    /// missing, unparseable, or carries that map unreadably —
    /// the caller treats that as "cannot derive", never a
    /// guess. Bambu Studio writes the project settings at
    /// Metadata/project_settings.config (the reference's
    /// 3mf_parser.ts reads that path); the archive root is
    /// the fallback for plates written otherwise. Never
    /// throws.</summary>
    private static (int[]? FilamentMap, int[]? PhysicalMap) ReadConfigMapsFromZip(ZipArchive zip)
    {
        try
        {
            var configEntry = zip.GetEntry("Metadata/project_settings.config")
                ?? zip.GetEntry("project_settings.config");
            if (configEntry is null) return (null, null);
            using var configReader = new StreamReader(configEntry.Open());
            using var doc = JsonDocument.Parse(configReader.ReadToEnd());
            int[]? configMap = null;
            int[]? configPhys = null;
            if (doc.RootElement.TryGetProperty("filament_map", out var mapEl) && mapEl.ValueKind == JsonValueKind.Array)
                configMap = ParseIntArray(mapEl);
            if (doc.RootElement.TryGetProperty("physical_extruder_map", out var physEl) && physEl.ValueKind == JsonValueKind.Array)
                configPhys = ParseIntArray(physEl);
            return (configMap, configPhys);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>Compose the flat nozzle_mapping array from a
    /// filament_map (1-based logical extruders) and a
    /// physical_extruder_map (0-based physical nozzles):
    /// physical nozzle for slot i =
    /// physical_extruder_map[filament_map[i] - 1]. Returns
    /// null when the maps cannot compose — a map shorter
    /// than the filament count, a physical map shorter than
    /// 2, a logical extruder outside [1,2], or a physical
    /// nozzle outside [0,1]. The caller must NOT guess a
    /// value. Never throws.</summary>
    private static int[]? ComposeNozzleMapping(IReadOnlyList<int> filamentMap, IReadOnlyList<int> physMap, int filamentCount)
    {
        if (filamentMap.Count < filamentCount) return null;
        if (physMap.Count < 2) return null;
        var result = new int[filamentCount];
        for (var i = 0; i < filamentCount; i++)
        {
            var logical = filamentMap[i]; // 1-based: 1 = left, 2 = right
            if (logical < 1 || logical > 2) return null;
            if (logical - 1 >= physMap.Count) return null;
            var physical = physMap[logical - 1];
            if (physical < 0 || physical > 1) return null;
            result[i] = physical;
        }
        return result;
    }

    /// <summary>Read the embedded plate G-code header's
    /// filament_map + physical_extruder_map (the header
    /// region only, up to EXECUTABLE_BLOCK_START, capped at
    /// 32 KB like ReadPlateMetadata). Returns (null, null)
    /// when the plate carries no readable header map — the
    /// caller treats that as "cannot derive", never a guess.
    /// Values outside the printer's ranges are dropped by
    /// the parse, exactly like the packager's header read —
    /// a header map that lost an entry to a bad value reads
    /// SHORT, which is itself the refusal. Never throws.</summary>
    private static (List<int>? HeaderMap, List<int>? HeaderPhys) TryReadHeaderMaps(ZipArchive zip)
    {
        try
        {
            var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null) return (null, null);
            using var gcodeStream = gcodeEntry.Open();
            var head = new byte[32 * 1024];
            var read = 0;
            while (read < head.Length)
            {
                var n = gcodeStream.Read(head, read, head.Length - read);
                if (n == 0) break;
                read += n;
            }
            var headText = Encoding.UTF8.GetString(head, 0, read);
            var mapMatch = Regex.Match(headText, @";\s*filament_map\s*=\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var physMatch = Regex.Match(headText, @";\s*physical_extruder_map\s*=\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            if (!mapMatch.Success) return (null, null);
            var headerMap = new List<int>();
            foreach (var part in mapMatch.Groups[1].Value.Split(',', ';'))
            {
                if (int.TryParse(part.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
                    && n >= 1 && n <= 2)
                    headerMap.Add(n);
            }
            if (headerMap.Count == 0) return (null, null);
            List<int>? headerPhys = null;
            if (physMatch.Success)
            {
                headerPhys = new List<int>();
                foreach (var part in physMatch.Groups[1].Value.Split(',', ';'))
                {
                    if (int.TryParse(part.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
                        && n >= 0 && n <= 1)
                        headerPhys.Add(n);
                }
            }
            return (headerMap, headerPhys);
        }
        catch
        {
            return (null, null);
        }
    }

    // Parse a JSON array whose elements are ints or int-valued
    // strings (Bambu Studio writes filament_map /
    // physical_extruder_map as string arrays, e.g. ["1","1"]).
    // Returns null if any element is neither.
    private static int[]? ParseIntArray(JsonElement el)
    {
        var list = new List<int>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n))
            {
                list.Add(n);
                continue;
            }
            if (item.ValueKind == JsonValueKind.String &&
                int.TryParse(item.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var s))
            {
                list.Add(s);
                continue;
            }
            return null;
        }
        return list.ToArray();
    }

    // H2 mapping (bambu-printer-mcp PR #15 / current main):
    // projLen = max(projectFilamentCount, baseMapping.length, 1);
    // baseMapping is the project-length array with the plate's
    // used positions set to the job's tray and the rest -1.
    // FARM REWRITE (2026.1117.2136, B1): the tray is the job's
    // own AMS tray (0-based tool index, from
    // GcodeFileParser.SlotToToolIndex) — the Nov 17 P2S job
    // specified A3 and the bridge sent tray 0, because the
    // tray used to be hardcoded to 0 here. That hardcode is
    // deleted: a null tray REFUSES (Ok false, with the
    // reason), never defaults to 0. The bridge only ever
    // sends single-tray jobs (the farm rule today); a
    // multi-filament plate with one tray is refused upstream
    // by the pre-send verifier, so this builder never has to
    // invent a second tray. PUBLIC so the replica tests and
    // the pre-send verifier can build the exact mapping the
    // start payload will carry.
    // MULTI-TRAY (2026.1203.1790-multi-tray): BuildH2MappingMulti
    // below is the per-position form — mapping[position] is the
    // tray for that filament position. The single-tray form here
    // validates (null / out-of-range, with the exact errors the
    // harness pins) and delegates to it with every used position
    // on the one tray, so the projection logic lives in exactly
    // one place.
    public static (bool Ok, int[] Mapping, object[] Mapping2, string? Error) BuildH2Mapping(
        int filamentCount, int[] usedPositions, int? tray, bool dualNozzle = false)
    {
        if (tray is null)
            return (false, Array.Empty<int>(), Array.Empty<object>(),
                "No AMS tray was supplied for this job — the job names no AMS slot, so the bridge cannot map the plate's filaments to a tray. Set the job's AMS slot (e.g. A3) instead of letting the bridge guess tray 0.");
        if (tray.Value < 0 || tray.Value > 255)
            return (false, Array.Empty<int>(), Array.Empty<object>(),
                $"AMS tray {tray.Value} is out of range (0-255); the start is refused rather than sending an impossible tray.");
        var map = new int?[Math.Max(filamentCount, 1)];
        foreach (var pos in usedPositions)
        {
            if (pos >= 0 && pos < map.Length) map[pos] = tray.Value;
        }
        return BuildH2MappingMulti(filamentCount, usedPositions, map, dualNozzle);
    }

    /// <summary>MULTI-TRAY (2026.1203.1790-multi-tray): build
    /// ams_mapping / ams_mapping2 from a per-position tray map —
    /// mapping[position] is the tray for that filament position,
    /// -1 for unused positions. Every used position must carry a
    /// tray; a missing one refuses naming the positions (never
    /// defaults), and an out-of-range tray refuses too. PUBLIC so
    /// the replica tests and the pre-send verifier build the exact
    /// mapping the start payload will carry.</summary>
    public static (bool Ok, int[] Mapping, object[] Mapping2, string? Error) BuildH2MappingMulti(
        int filamentCount, int[] usedPositions, int?[] trayMap, bool dualNozzle = false)
    {
        var missing = usedPositions
            .Where(p => p < 0 || p >= trayMap.Length || trayMap[p] is null)
            .ToArray();
        if (missing.Length > 0)
            return (false, Array.Empty<int>(), Array.Empty<object>(),
                // Human refusal text: 1-based positions
                // (numbering rule — wire positions stay
                // 0-based only in machine tokens).
                $"Filament position(s) {string.Join(", ", missing.Select(p => p + 1))} have no AMS tray — the job specifies a tray for only {trayMap.Count(t => t is not null)} of the plate's {usedPositions.Length} used filament position(s). Set one tray per filament position (ams_slots) and retry.");
        foreach (var pos in usedPositions)
        {
            var t = trayMap[pos]!.Value;
            if (t < 0 || t > 255)
                return (false, Array.Empty<int>(), Array.Empty<object>(),
                    $"AMS tray {t} for filament position {pos + 1} is out of range (0-255); the start is refused rather than sending an impossible tray.");
        }
        var baseMapping = new int[Math.Max(filamentCount, 1)];
        for (var i = 0; i < baseMapping.Length; i++) baseMapping[i] = -1;
        foreach (var pos in usedPositions)
        {
            if (pos >= 0 && pos < baseMapping.Length) baseMapping[pos] = trayMap[pos]!.Value;
        }
        return ProjectH2Mapping(baseMapping, dualNozzle);
    }

    /// <summary>Project a project-length base mapping (used
    /// positions set to their tray, the rest -1) into the
    /// flat ams_mapping + ams_mapping2 pair the start payload
    /// carries. Shared by the single-tray and multi-tray
    /// builders so the projection lives in exactly one place.</summary>
    private static (bool Ok, int[] Mapping, object[] Mapping2, string? Error) ProjectH2Mapping(
        int[] baseMapping, bool dualNozzle)
    {
        var projLen = Math.Max(baseMapping.Length, 1);
        var mapping = new int[projLen];
        for (var i = 0; i < projLen; i++)
        {
            var v = i < baseMapping.Length ? baseMapping[i] : -1;
            // Dual-nozzle flat form (bambu-printer-mcp
            // amsMappingDualNozzle / bridgeAmsMappingValue):
            // virtual trays 254/255 are -1 here — their real
            // routing lives in ams_mapping2 only. Reachable
            // when the job's tray is a virtual tray (external
            // spool 254 / nothing 255); the guard keeps the
            // dual form right for those.
            mapping[i] = (dualNozzle && (v == 254 || v == 255)) ? -1 : v;
        }
        // mapping2 is built from the PRE-rewrite tray values —
        // the reference's nativeAmsMapping2(mapping, dualNozzle)
        // takes the raw mapping, not the flat -1 form — so a
        // virtual tray still reaches {254,0} / {255,0} here
        // instead of collapsing to {255,255}.
        var mapping2 = new object[projLen];
        for (var i = 0; i < projLen; i++)
        {
            var v = i < baseMapping.Length ? baseMapping[i] : -1;
            mapping2[i] = H2Mapping2Entry(v, dualNozzle);
        }
        return (true, mapping, mapping2, null);
    }

    public async Task<(bool Ok, string Reason)> StartPrintAsync(string fileName, string jobKey, CancellationToken ct, string? localPath = null, int? trayIndex = null, int?[]? trayMap = null, string? buildPlateType = null)
    {
        // Repair dashboard-mangled plate filenames (see
        // RepairPlateFileName): the dashboard sanitizes ".gcode.3mf"
        // to ".gcode_.3mf", and WordPress/Media dedup renames it to
        // ".gcode-<digits>.3mf"; Bambu printers reject both forms.
        var startFileName = RepairPlateFileName(fileName);
        if (!string.Equals(startFileName, fileName, StringComparison.Ordinal))
            Program.Log($"[Bambu] Repaired mangled plate filename '{fileName}' -> '{startFileName}' for start");
        // Community-documented start shape; the Worker verifies via
        // status polls that printing actually began, and fails the
        // job if it did not within two minutes.
        var isPlateFile = startFileName.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase) || startFileName.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase);
        var startParam = isPlateFile ? "Metadata/plate_1.gcode" : startFileName;
        // Every Bambu start uses the H2-style project_file
        // payload (see the H2-ONLY note above) — there is no
        // legacy path anymore. The Worker verifies via status
        // polls that printing actually began, and fails the job
        // if it did not within two minutes.
        var isDualNozzle = IsDualNozzle;
        var print = new Dictionary<string, object>
        {
            ["sequence_id"] = "1",
            ["command"] = "project_file",
            ["param"] = startParam,
            ["file"] = startFileName,
            // Never "auto": auto made the printer identify
            // the plate and warn mismatch vs slicer settings.
            // Configured/detected plate verified before send;
            // safe default textured when caller gave none.
            ["bed_type"] = BuildPlate.Normalize(buildPlateType) is { Length: > 0 } bp ? bp : BuildPlate.DefaultBambu,
            ["use_ams"] = true,
        };
        // Submission id: bambu-printer-mcp's exactly —
        // String(Date.now() & 0x7fffffff), the same value for
        // project_id, task_id and subtask_id. Guard the
        // (vanishingly unlikely) zero so the ids are never "0".
        var rawId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() & 0x7fffffff;
        var submissionId = (rawId == 0 ? 1 : rawId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (filamentCount, usedPositions, md5) = isPlateFile
            ? ReadPlateMetadata(localPath)
            : (1, new[] { 0 }, "");
        // FARM REWRITE (2026.1117.2136, B1): the mapping is
        // built from the JOB's tray — never a hardcoded 0.
        // A null tray refuses here as the last line of
        // defence (FarmPoller holds it earlier with the same
        // reason); the refusal names the missing slot so the
        // operator can set it. MULTI-TRAY (2026.1203.1790-
        // multi-tray): when the job specifies a tray per
        // filament position (trayMap), the mapping is built
        // per position instead — a missing tray for a used
        // position refuses here too, with the positions named.
        var (mapOk, mapping, mapping2, mapError) = trayMap is not null
            ? BuildH2MappingMulti(filamentCount, usedPositions, trayMap, isDualNozzle)
            : BuildH2Mapping(filamentCount, usedPositions, trayIndex, isDualNozzle);
        if (!mapOk)
        {
            Program.Log($"[Bambu] StartPrint refused: {mapError}");
            return (false, mapError ?? "No AMS tray was supplied for this job.");
        }
        // nozzle_mapping is logged below when present; the
        // log line reads it.
        var nozzleLog = "";
        if (isDualNozzle)
        {
            // Dual-nozzle printers (X2D) need nozzle_mapping:
            // a flat int array, 3MF filament slot -> physical
            // nozzle, derived from the plate's own slicer
            // metadata (see ReadNozzleMapping). If it cannot
            // be derived, REFUSE the dispatch instead of
            // sending a payload the printer is likely to
            // reject with 0500-4002 — and never guess a value.
            // A non-plate file has no plate metadata to
            // derive from; Bambu prints only go as packaged
            // .gcode.3mf plates, so that case is refused too.
            int[]? nozzleMapping = null;
            if (isPlateFile)
                nozzleMapping = ReadNozzleMapping(localPath, filamentCount);
            if (nozzleMapping is null)
            {
                var reason = isPlateFile
                    ? $"Cannot determine nozzle_mapping for dual-nozzle printer '{Name}' from plate '{startFileName}': project_settings.config is missing or its filament_map / physical_extruder_map are unreadable. Re-slice the plate in Bambu Studio and retry."
                    : $"Cannot determine nozzle_mapping for dual-nozzle printer '{Name}': '{startFileName}' is not a packaged .gcode.3mf plate. Send a packaged plate instead.";
                Program.Log($"[Bambu] StartPrint refused: {reason}");
                return (false, reason);
            }
            print["nozzle_mapping"] = nozzleMapping;
            nozzleLog = $" nozzle_mapping=[{string.Join(",", nozzleMapping)}]";
        }
        print["url"] = "ftp:///cache/" + startFileName;
        print["md5"] = md5;
        // 0/1 int flags here (the driver sends ints,
        // not booleans). bed_leveling 1 + auto_bed_leveling 1
        // preserve the bridge's existing always-level intent as
        // a coherent pair; Studio's own default is (0, 2)
        // ("auto") if the owner ever wants that instead.
        // nozzle_offset_cali 2 is Studio's "auto" default for a
        // single-nozzle P2S. subtask_name drops the ".3mf", as
        // the driver does.
        // TIMELAPSE + FIRST-LAYER INSPECTION (Bridge V2b,
        // §F.37/§F.45): both were 0 before this build, so no
        // bridge-started print ever produced a timelapse or a
        // first-layer inspection — the V2b features would have
        // had nothing to report. timelapse is now 1 on every
        // Bambu send (all shop Bambus have cameras; the file
        // lands on the SD card under /timelapse/ and is
        // fetched at finish, §F.45). layer_inspect is 1 ONLY
        // on lidar models (X2D — the X1 class; Bambu Studio's
        // own default there) and stays 0 on the P2S (toolhead
        // camera, not lidar — inspection needs lidar, and
        // sending it to a camera-only printer is a guess
        // about what the firmware would do with it). The
        // flags are recorded per job (LastSend*) so the
        // first-layer + timelapse reports say what was
        // enabled at send, never what was assumed.
        var sendTimelapse = true;
        var sendLayerInspect = FirstLayerTracker.HasLidar(ModelFromSerial(_cfg.Serial)) == true;
        print["timelapse"] = sendTimelapse ? 1 : 0;
        LastSendTimelapseEnabled = sendTimelapse;
        print["bed_leveling"] = 1;
        print["auto_bed_leveling"] = 1;
        print["flow_cali"] = 0;
        print["vibration_cali"] = 0;
        print["layer_inspect"] = sendLayerInspect ? 1 : 0;
        LastSendLayerInspectEnabled = sendLayerInspect;
        print["cfg"] = "0";
        print["extrude_cali_flag"] = 0;
        print["extrude_cali_manual_mode"] = 0;
        print["nozzle_offset_cali"] = 2;
        print["subtask_name"] = Regex.Replace(startFileName, @"\.3mf$", "", RegexOptions.IgnoreCase);
        print["profile_id"] = "0";
        print["project_id"] = submissionId;
        print["task_id"] = submissionId;
        print["subtask_id"] = submissionId;
        print["ams_mapping"] = mapping;
        print["ams_mapping2"] = mapping2;
        var h2Label = isDualNozzle ? "X2D" : "P2S";
        Program.Log($"[Bambu] StartPrint H2-style ({h2Label}) submissionId={submissionId} filaments={filamentCount} mapping=[{string.Join(",", mapping)}]{nozzleLog} md5={(string.IsNullOrEmpty(md5) ? "(empty)" : "set")}");
        var command = new { print };
        // 2026.1105-push-log: concise StartPrint record (file / subtask_name / param).
        Program.Log($"[Bambu] StartPrint publish: file={startFileName} subtask_name={print["subtask_name"]} param={startParam}");
        Program.Log($"[Bambu] StartPrint payload: {JsonSerializer.Serialize(command)}");
        var startResult = await PublishCommandAsync(command, ct);
        Program.Log($"[Bambu] StartPrint publish result: ok={startResult.Ok} reason={startResult.Reason}");
        return startResult;
    }

    /// <summary>AUTO-START BUILD — pause / cancel / chamber
    /// light / home, all via the same MQTT request topic as
    /// StartPrintAsync. Command shapes are community-
    /// documented Bambu MQTT (Bambu Lab forum "MQTT for A1"
    /// thread; Home Assistant X1/X1C MQTT thread, which also
    /// shows lights_report confirming ledctrl node/mode):
    /// print pause / stop / resume, system ledctrl
    /// chamber_light, print gcode_line for G28, and
    /// print ams_change_filament for load / unload.
    /// Command shapes are community-documented Bambu MQTT
    /// (Bambu Lab forum "MQTT for A1" thread; Home
    /// Assistant X1/X1C MQTT thread, which also shows
    /// lights_report confirming ledctrl node/mode):
    /// print pause / stop / resume, system ledctrl
    /// chamber_light, print gcode_line for G28. These
    /// shapes are NOT yet proven on P2S/X2D specifically
    /// — the first real use on each model is a first-use
    /// verification (the bridge reports the printer's
    /// answer honestly either way; a rejected command
    /// fails the control, never claims success). Resume +
    /// load/unload arrive with
    /// 2026.1119.0710-resume-filament (CONTRACT.md
    /// §D.1 / §F.1); the unload target-255 form is the
    /// least-proven of the three — see
    /// UnloadFilamentAsync.</summary>
    public Task<(bool Ok, string Reason)> PausePrintAsync(CancellationToken ct)
    {
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "pause",
            },
        };
        return PublishCommandAsync(command, ct);
    }

    /// <summary>2026.1119.0710-resume-filament: resume a
    /// paused print (CONTRACT.md §D.1). Same shape as
    /// PausePrintAsync with command "resume" (community-
    /// documented Bambu MQTT — the pause/resume pair; the
    /// first real use on P2S/X2D is a first-use
    /// verification, as with pause). Only FarmPoller may
    /// call this — it checks the job is paused AND the
    /// live state is paused first.</summary>
    public Task<(bool Ok, string Reason)> ResumePrintAsync(CancellationToken ct)
    {
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "resume",
            },
        };
        return PublishCommandAsync(command, ct);
    }

    public Task<(bool Ok, string Reason)> CancelPrintAsync(CancellationToken ct)
    {
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "stop",
                param = "",
            },
        };
        return PublishCommandAsync(command, ct);
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G2/G3):
    /// the verified `tray_info_idx` + nozzle-temperature
    /// range for a material, from intercepted Bambu Handy
    /// traffic (Home Assistant Bambu Lab X1/X1C MQTT
    /// thread) and the pybambu filament constants (RFID
    /// Tag Guide issue #42). These are GENERIC codes,
    /// correct for third-party Sunlu / Creality spools.
    /// ONLY the materials below are settable: a material
    /// with no verified range — notably TPU, whose code
    /// GFU99 is known but whose temp range was never
    /// verified in any source read — is REFUSED, never
    /// guessed. CanonicalName is the `tray_type` value
    /// sent on the wire.</summary>
    private static (string Code, int Min, int Max, string CanonicalName)? FilamentSettingForMaterial(string? material)
    {
        var m = (material ?? "").Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "");
        return m switch
        {
            "PLA" => ("GFL99", 190, 250, "PLA"),
            "PLACF" => ("GFL98", 190, 250, "PLA-CF"),
            "PETG" => ("GFG99", 220, 260, "PETG"),
            "ABS" => ("GFB99", 240, 270, "ABS"),
            "ASA" => ("GFB98", 240, 270, "ASA"),
            "PC" => ("GFC99", 260, 280, "PC"),
            "PA" => ("GFN99", 270, 300, "PA"),
            "PACF" => ("GFN98", 270, 300, "PA-CF"),
            _ => null,
        };
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G2/G3):
    /// normalize a dashboard color to the RRGGBBAA hex
    /// the MQTT command needs. Accepts RRGGBB or
    /// RRGGBBAA, optional leading '#'; 6-digit hex gains
    /// an opaque "FF" alpha. A color NAME is refused
    /// (null) — the bridge must not guess name→hex
    /// (Bambu black is 161616FF, not 000000FF).</summary>
    internal static string? NormalizeFilamentColorHex(string? color)
    {
        var c = (color ?? "").Trim().TrimStart('#');
        if (c.Length != 6 && c.Length != 8) return null;
        if (!c.All(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
            return null;
        var upper = c.ToUpperInvariant();
        return upper.Length == 6 ? upper + "FF" : upper;
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G2):
    /// does this tag_uid mean an RFID-authenticated
    /// spool? The Fleet Hub API doc (§4.1.4) and the
    /// Bambuddy docs agree: a value with no hex digits,
    /// or only zeros ("0000000000000000"), counts as NO
    /// tag. Anything else is a tag, and the tray edit
    /// must be refused — the printer's own record wins.</summary>
    internal static bool HasRfidTag(string? tagUid)
    {
        if (string.IsNullOrWhiteSpace(tagUid)) return false;
        var hex = new string(tagUid.Where(ch =>
            (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')).ToArray());
        return hex.Length > 0 && hex.Any(ch => ch != '0');
    }

    /// <summary>2026.1202.1786-manual-filament-sync:
    /// resolve the (ams_id, tag_uid) a set_filament for
    /// `tray` must send, from a FRESH live status (the
    /// caller passes GetStatusAsync's result — never a
    /// stale or assumed tray). A tray the printer reports
    /// (a populated slot) resolves from its own slot,
    /// exactly as before — its live tag_uid feeds the RFID
    /// guard in SetFilamentAsync. A tray the printer
    /// reports NOTHING for is still settable when the
    /// printer is live and reports the AMS unit that tray
    /// belongs to: tray 0–3 = the first unit, 4–7 = the
    /// second, and so on — the ams_id comes from the live
    /// unit ids (AmsState.UnitIds, from the printer's own
    /// `ams.ams[]` blocks), and the tag is null, because a
    /// tray with nothing reported has no live tag to
    /// refuse on. (An RFID spool always reports a type and
    /// a color, so it is never an unreported tray.) Refuses
    /// (Ok=false) when the printer is offline, or when no
    /// live AMS unit covers the tray — never a guessed
    /// ams_id. Refusal is "offline" or "no-ams-unit"; the
    /// caller words it for the operator. Pure: no MQTT, no
    /// network — the harness pins it.</summary>
    internal static (bool Ok, int AmsId, string? TagUid, string Refusal) ResolveSetFilamentTray(PrinterStatus live, int tray)
    {
        var slot = live.Ams.Slots.FirstOrDefault(s =>
            string.Equals(s.Slot.Trim(), tray.ToString(), StringComparison.Ordinal));
        if (slot is not null)
            return (true, slot.AmsId, slot.TagUid, "");
        if (string.Equals(live.State, "offline", StringComparison.OrdinalIgnoreCase))
            return (false, 0, null, "offline");
        var unitIndex = tray / 4;
        if (live.Ams.UnitIds.Count <= unitIndex)
            return (false, 0, null, "no-ams-unit");
        return (true, live.Ams.UnitIds[unitIndex], null, "");
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G2):
    /// set an AMS tray's filament (type + color) on the
    /// printer (CONTRACT.md §F.1, control `set_filament`).
    /// VERIFIED MQTT shape — `{"print": {"sequence_id":
    /// "1", "command": "ams_filament_setting", "ams_id",
    /// "tray_id", "slot_id", "tray_info_idx", "setting_id":
    /// "", "tray_color": "RRGGBBAA", "nozzle_temp_min",
    /// "nozzle_temp_max", "tray_type"}}` on
    /// `device/{serial}/request`, the same transport as
    /// the other commands. Sources read: the Home
    /// Assistant Bambu Lab X1/X1C MQTT thread
    /// (intercepted Bambu Handy traffic, per-material
    /// examples); OpenBambuFarmAPI farm-mqtt.md
    /// (https://github.com/atillllita/openbambufarmapi/
    /// blob/HEAD/farm-mqtt.md — observed live traffic
    /// decrypted from live GUI actions); the
    /// bambu-mqtt-generator PyPI page (payloads extracted
    /// from Bambu Studio source, validated against real
    /// printers); Fleet Hub API doc §4.5.
    /// RFID GUARD (mandatory, in code): a tray whose live
    /// `tag_uid` is non-zero is RFID-authenticated and
    /// the edit is REFUSED — `tagUid` must be the live
    /// value from a fresh GetStatusAsync, never a stale
    /// or assumed one; the FarmPoller resolves it. An
    /// unknown material or a non-hex color is likewise
    /// refused, never guessed. The printer's answer is
    /// reported honestly; a rejection fails the control,
    /// never claims success. First real use on P2S/X2D
    /// is a first-use verification, as with pause.</summary>
    public async Task<(bool Ok, string Reason)> SetFilamentAsync(
        int amsId, int trayId, int slotId, string material, string color, string? tagUid, CancellationToken ct)
    {
        if (HasRfidTag(tagUid))
            return (false, $"AMS tray {trayId} carries an RFID tag ({tagUid}) — the printer owns that spool's type and color, so the edit is refused.");
        var setting = FilamentSettingForMaterial(material);
        if (setting is null)
            return (false, $"Unknown material '{material}' — no verified nozzle-temperature range / tray_info_idx exists for it (TPU and other unlisted materials are refused, never guessed).");
        var colorHex = NormalizeFilamentColorHex(color);
        if (colorHex is null)
            return (false, $"Color '{color}' is not a hex color (RRGGBB or RRGGBBAA, optional '#') — a color name cannot be sent; the printer needs hex.");
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "ams_filament_setting",
                ams_id = amsId,
                tray_id = trayId,
                slot_id = slotId,
                tray_info_idx = setting.Value.Code,
                setting_id = "",
                tray_color = colorHex,
                nozzle_temp_min = setting.Value.Min,
                nozzle_temp_max = setting.Value.Max,
                tray_type = setting.Value.CanonicalName,
            },
        };
        var (ok, reason) = await PublishCommandAsync(command, ct);
        Program.Log(ok
            ? $"[Bambu] AMS filament set sent to '{Name}': tray {trayId} = {setting.Value.CanonicalName} {colorHex}."
            : $"[Bambu] AMS filament set to '{Name}' tray {trayId} failed: {reason}");
        return (ok, reason);
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G3):
    /// set the EXTERNAL spool's filament (CONTRACT.md
    /// §F.1, control `set_filament` with tray_index 254).
    /// There is NO separate external command — the
    /// external spool is `ams_filament_setting` with
    /// ams_id 255 (OpenBambuFarmAPI farm-mqtt.md states
    /// this explicitly). IDS — CONFLICTING EVIDENCE,
    /// DECIDED: the captured BambuStudio→X1C exchange
    /// (OpenPrintHQ commit 7596725550, issue #1279) says
    /// external = {ams_id: 255, tray_id: 254, slot_id: 0}
    /// and tray_id 0 is what the P1S rejects with
    /// `result: "fail"`; the Fleet Hub API doc §4.5.1
    /// says P1/A1: 255/0/254, X1C/X1E: 255/0/0, H2D:
    /// 255(Right)/254(Left); farm-mqtt.md observed
    /// ams_id 255, tray_id 0 on a C12 farm printer. This
    /// build sends 255 / 254 / 0 for both P2S and X2D;
    /// a rejection fails the control honestly, never
    /// claims success — first use is verification. NO
    /// RFID GUARD applies here: RFID tags are read by
    /// the AMS unit and the external spool holder has no
    /// reader, so no tag_uid exists for the virtual tray.</summary>
    public Task<(bool Ok, string Reason)> SetExternalFilamentAsync(string material, string color, CancellationToken ct) =>
        SetFilamentAsync(255, 254, 0, material, color, null, ct);

    /// <summary>2026.1202.1785-fleet-hub-parity (G11):
    /// confirm the bed is clear after a print (CONTRACT.md
    /// §F.1, control `bed_clean`). VERIFIED MQTT shape —
    /// `{"print": {"sequence_id": "...", "command":
    /// "bed_clean"}}`, `print` namespace, no params:
    /// OpenBambuFarmAPI farm-mqtt.md device-control table
    /// ("Device control commands (`opt` → MQTT) …
    /// bridged 1:1 to a command on `device/{sn}/request`
    /// … Each row below is one observed control, decrypted
    /// from live GUI actions"), row `bed_clean | print |
    /// — | bed-clean / post-print routine`. Corroborated
    /// by Fleet Hub API §4.4b and the demo
    /// `device_clean_bed.py` (Hub HTTP only — NOT the
    /// MQTT transport; the MQTT shape above is the
    /// separate finding). CAVEAT: observed on a farm-mode
    /// C12 printer via the farm broker, not a LAN-only
    /// P2S/X2D — first use on P2S/X2D is a first-use
    /// verification, as with pause/resume. GATE: the
    /// printer must be FINISHED or FAILED on a FRESH
    /// status read — a bed_clean on a printing or idle
    /// printer is refused naming the live state. On
    /// success the adapter's bed-confirm state becomes
    /// "confirmed" (MarkBedCleanConfirmed), so the next
    /// job's `bed-clean` hold clears.</summary>
    public async Task<(bool Ok, string Reason)> BedCleanAsync(CancellationToken ct)
    {
        var live = await GetStatusAsync(ct);
        var native = live.NativeState ?? "";
        if (!string.Equals(native, "FINISH", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(native, "FAILED", StringComparison.OrdinalIgnoreCase))
            return (false, $"Bed clean refused: printer '{Name}' is {native} ({live.State}) — the bed can only be confirmed clear after a print finishes or fails.");
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "bed_clean",
            },
        };
        var (ok, reason) = await PublishCommandAsync(command, ct);
        if (ok)
        {
            MarkBedCleanConfirmed("bed_clean_control");
            Program.Log($"[Bambu] Bed clean confirmed on '{Name}' (was {native}).");
        }
        else
        {
            Program.Log($"[Bambu] Bed clean to '{Name}' failed: {reason}");
        }
        return (ok, reason);
    }

    /// <summary>Load temperature for a material (Bambu
    /// Studio load defaults): PLA 220, PETG 250, ABS 260,
    /// ASA 260, TPU 230, PC 270, PETG-CF 260, PLA-CF 230,
    /// anything else 220. Case-insensitive substring
    /// match; CF variants are checked before their base
    /// material ("petg-cf" contains "petg").</summary>
    private static int LoadTempForMaterial(string? material)
    {
        var m = (material ?? "").Trim().ToLowerInvariant();
        if (m.Contains("petg-cf")) return 260;
        if (m.Contains("pla-cf")) return 230;
        if (m.Contains("petg")) return 250;
        if (m.Contains("pla")) return 220;
        if (m.Contains("abs")) return 260;
        if (m.Contains("asa")) return 260;
        if (m.Contains("tpu")) return 230;
        if (m.Contains("pc")) return 270;
        return 220;
    }

    /// <summary>2026.1119.0710-resume-filament: load a
    /// filament from the named AMS tray (CONTRACT.md §F.1).
    /// Community-documented Bambu MQTT
    /// (print ams_change_filament — bambulab.py / HA MQTT
    /// threads): ams_id 0, target = the 0-based tray, and
    /// the nozzle is preheated to the material's load
    /// temperature first (the AMS change command assumes
    /// a hot nozzle). The two commands go to the same
    /// request topic in order; the M109 gcode_line blocks
    /// until the nozzle reaches temperature, so the change
    /// runs hot. The first real use on P2S/X2D is a
    /// first-use verification — a rejected command fails
    /// the control, never claims success. Only FarmPoller
    /// may call this: it requires the printer idle
    /// (dashboard gate + live-state gate) before
    /// executing, the same pattern as HomeAsync.
    /// trayIndex null = the printer's default tray.</summary>
    public async Task<(bool Ok, string Reason)> LoadFilamentAsync(int? trayIndex, string? material, string? color, CancellationToken ct)
    {
        var temp = LoadTempForMaterial(material);
        var heat = await PublishCommandAsync(new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = $"M109 S{temp}",
            },
        }, ct);
        if (!heat.Ok)
            return (false, $"Nozzle preheat to {temp}C failed: {heat.Reason}");
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "ams_change_filament",
                ams_id = 0,
                target = trayIndex ?? 0,
            },
        };
        var result = await PublishCommandAsync(command, ct);
        if (!result.Ok)
            return (false, $"AMS load failed: {result.Reason}");
        Program.Log($"[Bambu] Load filament ok (tray {(trayIndex?.ToString() ?? "default")}, material {material ?? ""}, color {color ?? ""}, preheat {temp}C)");
        return (true, "");
    }

    /// <summary>2026.1119.0710-resume-filament: unload the
    /// filament in the named AMS tray (CONTRACT.md §F.1).
    /// Same ams_change_filament command as
    /// LoadFilamentAsync with target 255 — the
    /// community-documented unload value (bambulab.py).
    /// ⚠️ UNVERIFIED: target 255 is the least-proven
    /// shape in this build — it has no second source and
    /// has never run on P2S/X2D. The first real use is a
    /// first-use verification on an idle printer; a
    /// rejected command fails the control, never claims
    /// success. The nozzle is preheated first (same
    /// temperature as a load) so the pull is clean.
    /// Only FarmPoller may call this (idle gate, as
    /// LoadFilamentAsync). trayIndex is informational
    /// here — the printer unloads whichever tray is
    /// currently feeding; it is logged, not sent.</summary>
    public async Task<(bool Ok, string Reason)> UnloadFilamentAsync(int? trayIndex, string? material, CancellationToken ct)
    {
        var temp = LoadTempForMaterial(material);
        var heat = await PublishCommandAsync(new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = $"M109 S{temp}",
            },
        }, ct);
        if (!heat.Ok)
            return (false, $"Nozzle preheat to {temp}C failed: {heat.Reason}");
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "ams_change_filament",
                ams_id = 0,
                target = 255,
            },
        };
        var result = await PublishCommandAsync(command, ct);
        if (!result.Ok)
            return (false, $"AMS unload failed: {result.Reason}");
        Program.Log($"[Bambu] Unload filament ok (tray {(trayIndex?.ToString() ?? "default")}, preheat {temp}C)");
        return (true, "");
    }

    /// <summary>Drying temperature for a material (Bambu's
    /// own AMS drying presets, dashboard CONTRACT.md §F.1):
    /// PLA 45, PETG 65, PP 60, PE 45, everything else 65.
    /// EXACT match on the trimmed, upper-cased material —
    /// the same rule as the dashboard's
    /// ams_dry_temp_for_material, so bridge and dashboard
    /// never disagree (a "PLA-CF" request dries at 65, not
    /// at PLA's 45). The dashboard never sends a
    /// temperature; the bridge resolves it here.</summary>
    internal static int DryTempForMaterial(string? material)
    {
        return (material ?? "").Trim().ToUpperInvariant() switch
        {
            "PLA" => 45,
            "PETG" => 65,
            "PP" => 60,
            "PE" => 45,
            _ => 65,
        };
    }

    /// <summary>AMS DRYING (2026.1120.1758): the exact
    /// `ams_filament_drying` payload the bridge publishes
    /// to `device/{serial}/request` (CONTRACT.md §F.1).
    /// Verified shape (reverse-engineered against a real
    /// P2S on firmware 01.00.05.00, confirmed in
    /// pybambu's own sent payloads; the bambu-code-details
    /// table carries the same shape): `mode` 1 start / 0
    /// stop, `filament` = the live tray's `tray_info_idx`,
    /// `temp` from DryTempForMaterial, `duration` in
    /// HOURS, `humidity` 0, `rotate_tray` as requested,
    /// `cooling_temp` 45, `close_power_conflict` true.
    /// Two fields are load-bearing on firmware
    /// 01.02.00.00+ (HA issue #1997 / PR #2052):
    /// `filament` and `close_power_conflict` must both be
    /// present, and `close_power_conflict` must be true —
    /// with false the printer silently ignores the whole
    /// command. `cooling_temp` must be &gt;= 45 or the
    /// printer silently ignores the command. The harness
    /// pins every field, including the two silent-ignore
    /// traps. `rotate_tray` is a real command field
    /// (pybambu / Kiln MCP doc / Bambuddy: "Off by
    /// default") — NOT invented — though Bambu Studio's
    /// own panel offers no rotation switch, and a spool
    /// threaded into the feed tube mechanically locks
    /// rotation for the whole AMS, so a rotation request
    /// can be refused by the printer; the bridge reports
    /// the publish outcome honestly either way.
    /// VERIFICATION STATUS, HONEST: the payload shape is
    /// verified from the three sources above, but NO
    /// drying command has ever run from this bridge on a
    /// P2S/X2D — the first real start/stop is a first-use
    /// verification on an idle printer (the bridge
    /// reports the printer's answer honestly; a rejected
    /// command fails the control, never claims success).
    /// Only FarmPoller may call Start/StopAmsDryingAsync.
    /// Internal static so the harness can pin the exact
    /// JSON the printer receives.</summary>
    internal static object BuildAmsDryingCommand(int amsId, int mode, string filament, int temp, int durationHours, bool rotateTray)
    {
        return new
        {
            print = new
            {
                sequence_id = "1",
                command = "ams_filament_drying",
                ams_id = amsId,
                mode,
                filament,
                temp,
                duration = durationHours,
                humidity = 0,
                rotate_tray = rotateTray,
                cooling_temp = 45,
                close_power_conflict = true,
            },
        };
    }

    /// <summary>AMS DRYING, PER UNIT (2026.1204.1797-
    /// per-unit-dryer): the AMS unit a running print is
    /// feeding from, from the live `tray_now` the printer
    /// reports (`print.ams.tray_now`, numbered
    /// `ams_id * 4 + slot` on a regular AMS — tray_now 5
    /// is AMS 1, tray 1; an AMS-HT unit id, 128+, on an
    /// AMS-HT; 254/255 = external spool / none). Returns
    /// the unit id, or null when the feeding unit cannot
    /// be determined: no tray_now reported, or the print
    /// feeds from the external spool (254/255 — no AMS
    /// unit is in use at all, so the caller treats that
    /// as "not printing from any AMS unit" rather than
    /// unknown). Never throws; never guesses a unit from
    /// slot order. Internal static so the harness can pin
    /// the mapping, including the 254/255 case.</summary>
    internal static int? PrintingAmsUnit(AmsState ams)
    {
        var trayNow = ams.ActiveTrayNow;
        if (trayNow is null) return null;
        if (trayNow is 254 or 255) return null;
        if (trayNow < 0) return null;
        if (trayNow < 128) return trayNow.Value / 4;
        return trayNow.Value;
    }

    /// <summary>AMS DRYING, PER UNIT (2026.1204.1797-
    /// per-unit-dryer): the dry-start gate, now per unit
    /// instead of printer-wide (CONTRACT.md §F.1). The old
    /// rule refused every dry start while the printer was
    /// anything but idle — which blocked drying AMS-B
    /// while AMS-A printed, even though the two units
    /// heat independently. The new rule refuses ONLY
    /// when the printer is actively printing/paused AND
    /// the print feeds from the target unit (the heater
    /// would soften the filament the print is about to
    /// pull); a print feeding from the OTHER unit, or
    /// from the external spool, does not block a dry on
    /// this one. When the printer prints/pauses but
    /// reports no tray_now, the feeding unit cannot be
    /// proven — the start is refused rather than guessed
    /// (fail closed, same as the old printer-wide gate).
    /// Idle / error / finished states allow the start:
    /// no live print feeds any tray. Caveat, stated
    /// plainly: the gate reads the tray feeding AT
    /// EXECUTION TIME — a multi-unit print that later
    /// switches to the drying unit is not covered; the
    /// dashboard's assignment gate (dry_units) is the
    /// layer that keeps jobs off a drying unit. Returns
    /// (Allowed, Reason); Reason is "" when allowed.
    /// Internal static so the harness can pin every
    /// branch without a live printer.</summary>
    internal static (bool Allowed, string Reason) DryStartGate(string? state, AmsState ams, int targetAmsId)
    {
        var s = (state ?? "").Trim().ToLowerInvariant();
        if (s is not ("printing" or "paused")) return (true, "");
        var trayNow = ams.ActiveTrayNow;
        if (trayNow is null)
            return (false, $"Drying refused: the printer is {s} but its report carries no tray_now, so the AMS unit the print feeds from cannot be determined — refusing rather than heating a unit the print may be using.");
        if (trayNow is 254 or 255) return (true, "");
        var feedingUnit = PrintingAmsUnit(ams);
        if (feedingUnit is null)
            return (false, $"Drying refused: the printer is {s} but its report names an unrecognized feeding tray ({trayNow.Value}), so the AMS unit the print feeds from cannot be determined — refusing rather than heating a unit the print may be using.");
        if (feedingUnit.Value == targetAmsId)
            return (false, $"Drying refused: the printer is {s} and the print is feeding from AMS {targetAmsId} — the heater only starts on a unit the running print is not using.");
        return (true, "");
    }

    /// <summary>AMS DRYING (2026.1120.1758): pick the tray
    /// a drying run uses, from the LIVE AMS state (never
    /// from a stored record). With a material: the first
    /// populated tray in slot order whose tray_type matches
    /// it — exact first (case-insensitive), else substring
    /// either way ("PETG" matches a "PETG-CF" tray) — AND
    /// that reports a `tray_info_idx`. A matching tray
    /// with no code is SKIPPED, not fatal (2026.1122.1760-
    /// heater-real-state: the old code returned null on
    /// the first code-less match, refusing the start even
    /// when a later tray carried the same material with a
    /// code). PER-UNIT DRYER (2026.1204.1797): with a
    /// target unit, the first pass considers ONLY trays
    /// on that unit; the second pass falls back to the
    /// first match on any unit, so a requested unit with
    /// no matching coded tray still dries the material
    /// elsewhere instead of refusing outright. With no
    /// target unit (null), the single pass is the old
    /// first-match behaviour. Returns null when no
    /// populated tray matches, or when no matching tray
    /// reports a code — the `filament` field is
    /// load-bearing, so the caller refuses honestly
    /// instead of sending a command the printer will
    /// silently ignore. Internal static so the harness
    /// can pin the resolution.</summary>
    internal static (int AmsId, string Filament)? ResolveDryTray(AmsState ams, string? material, int? targetAmsId)
    {
        var wanted = (material ?? "").Trim();
        bool Matches(AmsSlot slot)
        {
            var trayType = (slot.Material ?? "").Trim();
            if (trayType.Length == 0 && wanted.Length == 0)
                return false;
            var matches = wanted.Length == 0
                || string.Equals(trayType, wanted, StringComparison.OrdinalIgnoreCase)
                || trayType.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                || wanted.Contains(trayType, StringComparison.OrdinalIgnoreCase);
            if (!matches) return false;
            if (string.IsNullOrWhiteSpace(slot.TrayInfoIdx)) return false;
            return true;
        }
        if (targetAmsId is not null)
        {
            foreach (var slot in ams.Slots)
            {
                if (slot.AmsId != targetAmsId.Value) continue;
                if (!Matches(slot)) continue;
                return (slot.AmsId, slot.TrayInfoIdx.Trim());
            }
        }
        foreach (var slot in ams.Slots)
        {
            if (!Matches(slot)) continue;
            return (slot.AmsId, slot.TrayInfoIdx.Trim());
        }
        return null;
    }

    /// <summary>AMS DRYING (2026.1120.1758): start drying
    /// the named material on this printer (CONTRACT.md
    /// §F.1). Reads the LIVE state at execution time.
    /// PER-UNIT DRYER (2026.1204.1797): the gate is per
    /// unit, not printer-wide — the dashboard may name
    /// the target unit (dry_ams_id); the tray is resolved
    /// live on that unit first (ResolveDryTray), and the
    /// start is refused only when the printer is actively
    /// printing/paused FROM the unit actually resolved
    /// (DryStartGate) — a print feeding from the other
    /// unit, or from the external spool, does not block
    /// it. The old printer-wide idle gate blocked drying
    /// AMS-B while AMS-A printed, even though the two
    /// units heat independently; that is the Dec 4 X2D
    /// failure this build fixes. With no target unit the
    /// tray resolves by material alone (first match, as
    /// before) and the gate reads the resolved unit. The
    /// tray is resolved live: no matching loaded tray,
    /// or a tray with no filament code, refuses honestly.
    /// Duration is clamped to 1-24 h (12 when out of
    /// range). Only FarmPoller may call this. First real
    /// use on P2S/X2D is a first-use verification — see
    /// BuildAmsDryingCommand.</summary>
    public async Task<(bool Ok, string Reason)> StartAmsDryingAsync(string? material, int durationHours, bool rotate, int? dryAmsId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(material))
            return (false, "Drying refused: no material was supplied with the dry request.");
        var live = await GetStatusAsync(ct);
        if (live.State == "offline")
            return (false, $"Drying refused: printer '{Name}' is offline — {live.Detail}");
        var tray = ResolveDryTray(live.Ams, material, dryAmsId);
        if (tray is null)
            return (false, $"Drying refused: no loaded tray with '{material.Trim()}' (with a filament code) was reported on '{Name}'{(dryAmsId is not null ? $" on AMS {dryAmsId.Value}" : "")} — load a {material.Trim()} spool first. The drying command needs the live tray's filament code, and the printer silently ignores a command without it.");
        var (allowed, gateReason) = DryStartGate(live.State, live.Ams, tray.Value.AmsId);
        if (!allowed)
            return (false, gateReason);
        var hours = durationHours is >= 1 and <= 24 ? durationHours : 12;
        var temp = DryTempForMaterial(material);
        var command = BuildAmsDryingCommand(tray.Value.AmsId, 1, tray.Value.Filament, temp, hours, rotate);
        var result = await PublishCommandAsync(command, ct);
        if (!result.Ok)
            return (false, $"AMS drying start failed: {result.Reason}");
        Program.Log($"[Bambu] AMS drying started on {Name} (AMS {tray.Value.AmsId}, filament {tray.Value.Filament}, {material.Trim()} {temp}C, {hours}h, rotate {(rotate ? "on" : "off")}{(live.State == "printing" || live.State == "paused" ? $"; printer is {live.State} from another unit" : "")}). The printer runs the dry; the bridge reports its live drying state on the next poll.");
        return (true, "");
    }

    /// <summary>AMS DRYING (2026.1120.1758): stop a drying
    /// run (CONTRACT.md §F.1). The same
    /// `ams_filament_drying` command with `mode: 0`.
    /// Unlike the start, stopping is allowed in ANY live
    /// state — turning the heater OFF can never hurt a
    /// print, so there is no idle gate. The filament code
    /// comes from the first populated tray the printer
    /// reports live (a stop carries no material); when no
    /// tray is populated the stop is refused honestly —
    /// stop it from Bambu Studio instead. PER-UNIT DRYER
    /// (2026.1204.1797): with a target unit (dry_ams_id)
    /// the stop names a tray on that unit first, so it
    /// stops the unit that is actually drying instead of
    /// the first populated tray's unit. Duration 1 is
    /// a placeholder: mode 0 stops the run, the duration
    /// is not used. Only FarmPoller may call this. First
    /// real use on P2S/X2D is a first-use verification —
    /// see BuildAmsDryingCommand.</summary>
    public async Task<(bool Ok, string Reason)> StopAmsDryingAsync(int? dryAmsId, CancellationToken ct)
    {
        var live = await GetStatusAsync(ct);
        if (live.State == "offline")
            return (false, $"Drying stop refused: printer '{Name}' is offline — {live.Detail}");
        var tray = ResolveDryTray(live.Ams, null, dryAmsId);
        if (tray is null)
            return (false, $"Drying stop refused: no loaded tray (with a filament code) was reported on '{Name}'{(dryAmsId is not null ? $" on AMS {dryAmsId.Value}" : "")} — the stop command needs a filament code, and there is none to send. Stop the heater from Bambu Studio instead.");
        var temp = DryTempForMaterial(live.Ams.Slots.FirstOrDefault(s => s.AmsId == tray.Value.AmsId && s.TrayInfoIdx == tray.Value.Filament)?.Material);
        var command = BuildAmsDryingCommand(tray.Value.AmsId, 0, tray.Value.Filament, temp, 1, false);
        var result = await PublishCommandAsync(command, ct);
        if (!result.Ok)
            return (false, $"AMS drying stop failed: {result.Reason}");
        Program.Log($"[Bambu] AMS drying stopped on {Name} (AMS {tray.Value.AmsId}, filament {tray.Value.Filament}).");
        return (true, "");
    }

    public Task<(bool Ok, string Reason)> SetChamberLedAsync(bool on, CancellationToken ct)
    {
        // LEDCTRL-FIX (2026.1105): full community-documented
        // ledctrl form (Home Assistant X1/X1C MQTT thread,
        // Jan 2023, verbatim printer traffic; inferno2minus
        // bambulab.py gist). The earlier minimal form sent
        // only node + mode — a subset the printer may
        // ignore; the documented form carries the four
        // timing fields too. user_id "seems to not matter"
        // per the thread; the documented value is used so
        // the payload matches the proven form exactly.
        var command = new
        {
            system = new
            {
                sequence_id = "1",
                command = "ledctrl",
                led_node = "chamber_light",
                led_mode = on ? "on" : "off",
                led_on_time = 500,
                led_off_time = 500,
                loop_times = 0,
                interval_time = 0,
            },
            user_id = "123456789",
        };
        return PublishCommandAsync(command, ct);
    }

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery,
    /// corrected 2026.1204-light-wake): turn the chamber light
    /// ON — never off, never a toggle. The original toggle
    /// sent OFF whenever the printer-verified mode was "on",
    /// so every wake on a printer whose light was on turned
    /// it off (the P2S symptom Dec 4: light on, print
    /// starts, light turns off; manual on, off again within
    /// 10 minutes). A wake that finds the light already on
    /// sends nothing — the fresh report the wake wants is
    /// fetched anyway by the GetStatusAsync call that follows
    /// (pushall request), so the toggle bought nothing. Only
    /// the wake orchestrator (PrinterWake) calls this.</summary>
    /// <summary>TARGETED RECOVERY (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.36): restart ONLY this printer's MQTT
    /// connection — the same push recovery the MQTT watchdog
    /// runs (AttemptPushRecoveryAsync: connect / subscribe /
    /// pushall with a 20-second wait for a LIVE report).
    /// Touches nothing else: no other printer, no poll
    /// loop, no bridge restart. Never throws.</summary>
    public async Task<(bool Ok, string Reason)> RecoverConnectionAsync(CancellationToken ct)
    {
        var ok = await AttemptPushRecoveryAsync(ct);
        return ok
            ? (true, "MQTT push feed recovered — a live report arrived.")
            : (false, "Push recovery got no live report from the printer; the connection stays down.");
    }

    public Task<(bool Ok, string Reason)> WakeLightAsync(CancellationToken ct)
    {
        if (string.Equals(VerifiedLightMode, "on", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult((true, "Chamber light already on (printer-verified) — no wake command sent."));
        return SetChamberLedAsync(true, ct);
    }

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery):
    /// jog the bed 1 mm down and back up (PrinterWake.
    /// BedJogLines, down first), one gcode_line publish per
    /// line. Stop on the first failure — a half-sent jog
    /// (G91 without the G90 restore) would leave the printer
    /// in relative mode. ONLY the wake orchestrator may call
    /// this, after it confirmed the printer idle with no
    /// print on the bed and no active job.</summary>
    public async Task<(bool Ok, string Reason)> JogBedAsync(CancellationToken ct)
    {
        foreach (var line in PrinterWake.BedJogLines)
        {
            var (ok, reason) = await SendRawGcodeAsync(line, ct);
            if (!ok) return (false, $"Bed jog '{line}' to '{Name}' failed: {reason}");
        }
        return (true, "");
    }

    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): clear the error latch via
    /// clean_print_error. ONLY the wake orchestrator may call
    /// this, after a fresh report showed the same fault as
    /// before the wake.</summary>
    public Task<(bool Ok, string Reason)> ClearLatchedErrorAsync(CancellationToken ct)
        => ClearPrintErrorAsync(ct);

    /// <summary>GATE-LIGHT BUILD (2026.1105): read the
    /// chamber-light mode the printer itself reports, from
    /// the push report's lights_report. CORRECTED 2026.1105:
    /// lights_report lives under PRINT, not system —
    /// verbatim printer report (HA X1/X1C MQTT thread):
    /// {"print":{...,"lights_report":[{"node":
    /// "chamber_light","mode":"on"}],...}}. The original
    /// system-only read missed it entirely, which is why
    /// the 2026.1105 diagnosis ("system: present,
    /// lights_report: absent") could never confirm the
    /// light even if the printer was reporting it. Print
    /// is read first; system is kept as a fallback for
    /// firmware variants that report it there. Shape:
    /// array of {node, mode} objects. A plain object with
    /// a chamber_light property is also accepted, so a
    /// firmware variant does not silently read as "no
    /// report". Anything else (missing sections, wrong
    /// shape, any mode other than on/off) is null =
    /// unreported, never a guess.</summary>
    /// <summary>BED WATCH BUILD (2026.1109), CORRECTED by the
    /// farm rewrite (2026.1117.2136, B3): the canonicalizable
    /// half is attr, not code — the full 16-digit code is attr
    /// (8 hex) + code (8 hex), and the bed watch matches
    /// 0300-8017, which lives in the attr half. The old
    /// CanonicalHmsCode canonicalized the code half, so the
    /// bed watch could never fire; it is deleted. See
    /// CanonicalHmsCodeAttr / CanonicalHmsFullCode below.
    /// Bambu reports a half either as a JSON number (the
    /// 32-bit value, e.g. 50364439 = 0x03008017) or as a
    /// string ("0300-8017" / "03008017"). Anything else
    /// returns null — an unparseable half is dropped, never
    /// guessed. The existing push-summary log already records
    /// the raw hms=[...] text on every change, so a half that
    /// fails to canonicalize leaves evidence instead of
    /// silence.</summary>
    /// <summary>FARM REWRITE (2026.1117.2136, B3):
    /// canonicalize ONE 8-hex-digit HMS half (the attr half
    /// for HmsCodes) to "XXXX-XXXX" form. Bambu reports a
    /// half either as a JSON number (the packed 32-bit value,
    /// e.g. 50364439 = 0x03008017) or as a string ("0300-8017"
    /// / "03008017" / "0x03008017"). Anything else returns
    /// null — an unparseable half is dropped, never guessed.
    /// Pass the JSON RAW text (GetRawText): the quotes mark
    /// the string form, so a quoted "03008017" reads as hex
    /// while a bare 50364439 reads as a decimal number. A bare
    /// hex string without quotes or a 0x prefix cannot be told
    /// apart from a decimal number, so never pre-strip the
    /// quotes.
    /// PUBLIC for the replica tests: the bed-watch code
    /// (0300-8017) lives in the attr half, so canonicalizing
    /// the code half here would be the old bug. A code-only
    /// input (e.g. 0x00010001 → "0001-0001") must NEVER
    /// produce the bed code — the tests prove it.</summary>
    public static string? CanonicalHmsCodeAttr(string raw)
        => CanonicalHmsHalf(raw);

    /// <summary>FARM REWRITE (2026.1117.2136, B3):
    /// canonicalize a full 16-digit HMS code — attr (8 hex)
    /// + code (8 hex) — to "XXXX-XXXX-XXXX-XXXX" form, e.g.
    /// attr 0x03008017 + code 0x00010001 →
    /// "0300-8017-0001-0001". Either half unparseable returns
    /// null. PUBLIC for the replica tests.</summary>
    public static string? CanonicalHmsFullCode(string attrRaw, string codeRaw)
    {
        var attr = CanonicalHmsHalf(attrRaw);
        var code = CanonicalHmsHalf(codeRaw);
        if (attr is null || code is null) return null;
        return attr + "-" + code;
    }

    private static string? CanonicalHmsHalf(string raw)
    {
        var t = (raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(t)) return null;
        // JSON-string form (GetRawText keeps the quotes): the
        // value is HEX digits ("03008017" / "0300-8017" /
        // "0x03008017"). The documented string forms are hex,
        // never decimal — so a quoted all-digit string is hex.
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
            return HexHalf(t[1..^1]);
        // Bare 0x-prefixed form: hex.
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return HexHalf(t[2..]);
        // Bare form with separators ("0300-8017"): hex — a
        // JSON number never carries separators.
        if (t.Any(c => !char.IsDigit(c)))
            return HexHalf(t);
        // Bare all-digit form: a JSON number — the packed
        // 32-bit decimal value (e.g. 50364439 = 0x03008017).
        // A bare hex string without quotes or a 0x prefix
        // cannot be told apart from a decimal number, so the
        // caller must pass the JSON raw text (quoted for
        // strings) — never a pre-stripped value.
        if (uint.TryParse(t, out var num))
        {
            var hex = num.ToString("X8");
            return hex[..4] + "-" + hex[4..];
        }
        return null;
    }

    private static string? HexHalf(string text)
    {
        var digits = "";
        foreach (var c in text)
        {
            if (Uri.IsHexDigit(c)) digits += char.ToUpperInvariant(c);
        }
        if (digits.Length != 8) return null;
        return digits[..4] + "-" + digits[4..];
    }

    /// <summary>STALE-ERROR FIX (2026.1130): map a Bambu
    /// `gcode_state` word + the live print_error to the
    /// dashboard state. `gcode_state` is the last job's
    /// outcome word — it can stay "FAILED" after the fault
    /// is cleared (by clean_print_error or on screen),
    /// because it only resets when a new print starts. A
    /// FAILED word with no active print error (print_error
    /// == 0) is not a live fault — the printer is idle and
    /// ready. Only a non-zero print_error keeps it in
    /// error. HMS codes alone do not decide the state (they
    /// are detail-only; some are informational and persist),
    /// so a fault-free FAILED reads idle and queued jobs
    /// can dispatch again. The raw word still survives in
    /// NativeState. INTERNAL for the replica tests.</summary>
    /// <summary>2026.1212.1714-p2s-cancelled-terminal:
    /// FAILED with 0x0300400C ("task cancelled") in BOTH
    /// print_error and fail_reason is a terminal cancel,
    /// not a latched fault. Either field alone, or any
    /// other code, stays error.</summary>
    public const uint TaskCancelledCode = 0x0300400C;
    internal static bool IsTerminalCancelled(string? gcodeState, uint printError, uint failReason) =>
        string.Equals((gcodeState ?? "").Trim(), "FAILED", StringComparison.OrdinalIgnoreCase)
        && printError == TaskCancelledCode && failReason == TaskCancelledCode;
    internal static bool IsTerminalCancelled(PrinterStatus? s) =>
        s is not null && IsTerminalCancelled(s.NativeState, s.PrintError, s.FailReason);

    internal static string MapBambuState(string gcodeState, uint printError, uint failReason = 0)
    {
        if (IsTerminalCancelled(gcodeState, printError, failReason)) return "idle";
        return (gcodeState ?? "").Trim().ToUpperInvariant() switch
        {
            // 2026.1211.1646: PREPARE/PREPARING is the
            // printer preparing a print (heating/levelling)
            // — busy, never an error, never idle.
            "RUNNING" or "PREPARE" or "PREPARING" => "printing",
            "PAUSE" => "paused",
            "IDLE" or "FINISH" => "idle",
            "FAILED" => printError != 0 ? "error" : "idle",
            _ => "error",
        };
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B3): one-line
    /// fault summary from print_error + the full HMS codes,
    /// e.g. "print_error=0x0502402D; HMS 0300-8017-0001-0001".
    /// "" when the printer reports no fault. PUBLIC for the
    /// replica tests and the FarmPoller monitor.</summary>
    public static string BuildFaultSummary(uint printError, IEnumerable<string> hmsFullCodes)
    {
        var parts = new List<string>();
        if (printError != 0)
            parts.Add($"print_error=0x{printError:X8}");
        var codes = (hmsFullCodes ?? Enumerable.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (codes.Count > 0)
            parts.Add("HMS " + string.Join(", ", codes));
        return string.Join("; ", parts);
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B3): parse a
    /// print_error reported as a string — decimal ("83902466")
    /// or hex with a 0x prefix ("0x05004002"). Returns false
    /// (value 0) when the string names no number.</summary>
    private static bool TryParsePrintError(string? raw, out uint value)
    {
        value = 0;
        var t = (raw ?? "").Trim();
        if (t.Length == 0) return false;
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(t[2..], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        return uint.TryParse(t, out value);
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B2) as
    /// extended by 2026.1204.1798-aux-reach: the aux-nozzle
    /// feed from the live report. TWO FEEDS count — the
    /// external spool (print.vt_tray, tray 254) OR a
    /// populated AMS tray on the unit plumbed to the aux
    /// nozzle (auxAmsUnit, from ams_nozzle_map; null =
    /// vt_tray only, as before). Priority: vt_tray first
    /// (the external spool is the feed the printer is
    /// actually using when loaded), then the tray_now
    /// tray when it sits on the aux unit, then a single
    /// populated tray on the aux unit (its material/color
    /// are unambiguous), then several populated trays on
    /// the unit (verified, material/color "" — the
    /// verifier's material/color checks skip, and its
    /// per-tray check in step (4) decides which tray
    /// matches). Verified only when the source carries a
    /// tray type or a color — an absent or empty source
    /// means no aux feed is loaded, never a guess.
    /// Material/color are the source tray's own values
    /// (color normalized RRGGBBAA -&gt; RRGGBB like AMS
    /// trays). Never throws: an unreadable report reads
    /// as no feed. DEPLOY CHECK (carried from 2136):
    /// confirm vt_tray semantics on the live X2D report
    /// — the field is documented (OpenBambuAPI / P2S
    /// PROTOCOL.md: vt_tray = external spool, 254), but
    /// no live X2D vt_tray has been captured yet.</summary>
    internal static (bool Verified, string Material, string Color) ParseAuxFeed(JsonElement print, int? auxAmsUnit, AmsState ams)
    {
        try
        {
            // 1) External spool (vt_tray, tray 254).
            if (print.TryGetProperty("vt_tray", out var vt) && vt.ValueKind == JsonValueKind.Object)
            {
                var type = (vt.TryGetProperty("tray_type", out var t) ? t.GetString() ?? "" : "").Trim();
                var color = (vt.TryGetProperty("tray_color", out var c) ? c.GetString() ?? "" : "").Trim();
                if (!string.IsNullOrWhiteSpace(type) || !string.IsNullOrWhiteSpace(color))
                    return (true, type, NormalizeColor(color));
            }
            // 2) A populated AMS tray on the aux-plumbed
            // unit. No aux unit in the map = vt_tray only.
            if (auxAmsUnit is null || ams is null) return (false, "", "");
            var unitSlots = ams.Slots
                .Where(s => s is not null && s.AmsId == auxAmsUnit.Value
                    && (!string.IsNullOrWhiteSpace(s.Material) || !string.IsNullOrWhiteSpace(s.Color)))
                .ToList();
            if (unitSlots.Count == 0) return (false, "", "");
            // The tray_now tray first when it sits on the
            // aux unit: it is the tray the printer is
            // actually using right now.
            var now = ams.ActiveTrayNow;
            if (now.HasValue)
            {
                // tray_now IS the global tray number, and
                // Slot carries the same global number (the
                // 1797 fixture proves it: unit 1's tray id
                // is "4", tray_now "5" = unit 1 slot 1) —
                // compare directly, never recompute it from
                // AmsId + an in-unit index.
                var nowSlot = unitSlots.FirstOrDefault(s =>
                    int.TryParse((s.Slot ?? "").Trim(), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var slotNum)
                    && slotNum == now.Value);
                if (nowSlot is not null)
                    return (true, (nowSlot.Material ?? "").Trim(), NormalizeColor(nowSlot.Color ?? ""));
            }
            if (unitSlots.Count == 1)
            {
                var only = unitSlots[0];
                return (true, (only.Material ?? "").Trim(), NormalizeColor(only.Color ?? ""));
            }
            // Several populated trays on the aux unit: the
            // feed is verified, but no single material/color
            // can be named — the verifier's per-tray check
            // decides which tray matches the job.
            return (true, "", "");
        }
        catch
        {
            return (false, "", "");
        }
    }

    /// <summary>DIAG BUILD (2026.1105): one-line description
    /// of what a fresh report actually carries for
    /// lights_report, so a failed verification leaves
    /// evidence instead of silence. Describes BOTH the
    /// print and system sections, so one log line settles
    /// whether the field is under print, under system, or
    /// nowhere; shows the raw value truncated to 200 chars
    /// — never a whole report.</summary>
    private static string DescribeLightsReport(JsonElement root)
    {
        try
        {
            var printDesc = DescribeSectionLightsReport(root, "print");
            var systemDesc = DescribeSectionLightsReport(root, "system");
            return $"print: {printDesc}; system: {systemDesc}";
        }
        catch { return "lights_report: unreadable"; }
    }

    private static string DescribeSectionLightsReport(JsonElement root, string section)
    {
        if (!root.TryGetProperty(section, out var sec)) return $"{section}: absent";
        if (!sec.TryGetProperty("lights_report", out var report)) return $"{section}: present, lights_report: absent";
        var raw = report.GetRawText();
        if (raw.Length > 200) raw = raw.Substring(0, 200) + "…";
        var kind = report.ValueKind.ToString().ToLowerInvariant();
        var extra = report.ValueKind == JsonValueKind.Array ? $" len={report.GetArrayLength()}" : "";
        return $"lights_report: {kind}{extra} raw={raw}";
    }

    private static string? ParseLightsReport(JsonElement root)
    {
        try
        {
            // lights_report is reported under PRINT (see
            // doc comment above); system is a fallback only.
            return ParseSectionLightsReport(root, "print")
                ?? ParseSectionLightsReport(root, "system");
        }
        catch { return null; }
    }

    private static string? ParseSectionLightsReport(JsonElement root, string section)
    {
        try
        {
            if (!root.TryGetProperty(section, out var sec)) return null;
            if (!sec.TryGetProperty("lights_report", out var report)) return null;
            if (report.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in report.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var node = entry.TryGetProperty("node", out var n) ? n.GetString() ?? "" : "";
                    if (!string.Equals(node.Trim(), "chamber_light", StringComparison.OrdinalIgnoreCase)) continue;
                    var mode = entry.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "";
                    return NormalizeLightMode(mode);
                }
                return null;
            }
            if (report.ValueKind == JsonValueKind.Object &&
                report.TryGetProperty("chamber_light", out var cl))
            {
                if (cl.ValueKind == JsonValueKind.String) return NormalizeLightMode(cl.GetString() ?? "");
                if (cl.ValueKind == JsonValueKind.Object && cl.TryGetProperty("mode", out var cm))
                    return NormalizeLightMode(cm.GetString() ?? "");
            }
            return null;
        }
        catch { return null; }
    }

    private static string? NormalizeLightMode(string mode)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        return m is "on" or "off" ? m : null;
    }

    /// <summary>GATE-LIGHT BUILD (2026.1105), extended
    /// 2026.1122.1759-printer-controls for lights_off: turn
    /// the chamber light on or off AND verify the printer
    /// confirms it. A bare PublishCommand only proves the
    /// MQTT publish reached the broker — the old lights
    /// control treated that as "on", which is why the
    /// dashboard showed Light: On while the bed snapshots
    /// stayed dark. This publishes ledctrl chamber_light
    /// on/off, then fetches a fresh pushall report and
    /// reads lights_report for the chamber_light mode.
    /// Verified only when the printer itself reports the
    /// requested mode. Logs the publish result and the
    /// observed mode on every call (calls are infrequent:
    /// lights controls and throttled pre-snapshot ensures).</summary>
    public Task<(bool Verified, string ObservedMode, string Reason)> VerifyChamberLightOnAsync(CancellationToken ct)
        => VerifyChamberLightAsync(true, ct);

    /// <summary>2026.1122.1759-printer-controls: the OFF half
    /// of VerifyChamberLightOnAsync — same publish +
    /// lights_report verification, expecting mode "off".
    /// Only FarmPoller may call this (lights_off).</summary>
    public Task<(bool Verified, string ObservedMode, string Reason)> VerifyChamberLightOffAsync(CancellationToken ct)
        => VerifyChamberLightAsync(false, ct);

    private async Task<(bool Verified, string ObservedMode, string Reason)> VerifyChamberLightAsync(bool on, CancellationToken ct)
    {
        var want = on ? "on" : "off";
        var (ok, reason) = await SetChamberLedAsync(on, ct);
        Program.Log(ok
            ? $"[Bambu] Chamber light ledctrl publish sent to '{Name}' (mode {want})."
            : $"[Bambu] Chamber light ledctrl publish to '{Name}' failed: {reason}");
        // B6d: the four failure branches stay distinct —
        // publish-failed / no-report / no-lights_report /
        // still-on — never collapsed into one wrapper.
        if (!ok) return (false, _verifiedLightMode, $"publish-failed: {reason}");
        // B6a/b/c: up to 3 fetch attempts with 2 s gaps; the
        // fetch drops the broker's retained pre-command report
        // and accepts a report carrying lights_report even when
        // it fails the AMS liveness bar (empty AMS /
        // external-spool-only printers never yield a "live"
        // report). The final attempt runs the 20 s recovery
        // wait first (AttemptPushRecoveryAsync), then reads the
        // lights report it recovered.
        string? lastReport = null;
        string? lastDesc = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt == 2)
            {
                var recovered = await AttemptPushRecoveryAsync(ct);
                Program.Log(recovered
                    ? $"[Bambu] Chamber light verify on '{Name}': 20 s recovery wait recovered the push feed; reading the lights report."
                    : $"[Bambu] Chamber light verify on '{Name}': 20 s recovery wait did not recover the push feed; reading the lights report anyway.");
            }
            var report = await FetchLightReportWithWaitAsync(TimeSpan.FromSeconds(6), ct);
            if (report is null)
            {
                if (attempt < 2)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { throw; }
                    continue;
                }
                Program.Log($"[Bambu] Chamber light verify on '{Name}': verification report request returned no report — not verified.");
                return (false, _verifiedLightMode, "no-report: Light command sent, but the printer did not answer the verification report request.");
            }
            lastReport = report;
            try
            {
                using var doc = JsonDocument.Parse(report);
                var mode = ParseLightsReport(doc.RootElement);
                lastDesc = DescribeLightsReport(doc.RootElement);
                if (mode is null)
                {
                    Program.Log($"[Bambu] Chamber light verify on '{Name}': {lastDesc}; parsed mode: none — not verified.");
                    return (false, _verifiedLightMode, "no-lights_report: Light command sent, but the printer's report carries no lights_report, so the light state is unverified, not on.");
                }
                _verifiedLightMode = mode;
                _verifiedLightUtc = DateTime.UtcNow;
                Program.Log($"[Bambu] Chamber light on '{Name}': printer reports chamber_light mode '{mode}' ({lastDesc}).");
                if (string.Equals(mode, want, StringComparison.OrdinalIgnoreCase))
                    return (true, mode, "");
                return (false, mode, $"still-on: Light command sent, but the printer still reports chamber_light mode '{mode}' (wanted '{want}').");
            }
            catch (Exception ex)
            {
                Program.Log($"[Bambu] Chamber light verify on '{Name}': verification report could not be read: {ex.Message} — not verified.");
                return (false, _verifiedLightMode, $"no-report: Light command sent, but the verification report could not be read: {ex.Message}");
            }
        }
        return (false, _verifiedLightMode, "no-report: Light command sent, but the printer did not answer the verification report request.");
    }

    /// <summary>Throttled ensure for bed-view snapshots: make
    /// sure the chamber light is verified on before a
    /// snapshot grab, at most once every 10 minutes per
    /// printer while it is not already verified on. A
    /// snapshot grab must never wait on a light command that
    /// keeps failing — a failed ensure logs inside the
    /// verify call and returns false, and the caller still
    /// grabs the frame so a dark frame is visible in the log
    /// instead of no frame at all. The throttle decision is
    /// SnapshotRules.LightEnsureAction (shared with the U1
    /// ensure, B1); verified-on here means the printer's own
    /// lights_report said "on".</summary>
    public async Task<bool> EnsureChamberLightOnAsync(CancellationToken ct)
    {
        var action = SnapshotRules.LightEnsureAction(_lastLightEnsureOk, _lastLightEnsureUtc,
            string.Equals(_verifiedLightMode, "on", StringComparison.OrdinalIgnoreCase),
            _verifiedLightUtc, DateTime.UtcNow);
        // Already verified on, recently: nothing to do.
        if (action == "verified") return true;
        // A failed ensure less than 10 minutes ago: do not
        // hammer the printer on every snapshot tick.
        if (action == "blocked") return false;
        _lastLightEnsureUtc = DateTime.UtcNow;
        var (verified, _, _) = await VerifyChamberLightOnAsync(ct);
        _lastLightEnsureOk = verified;
        return verified;
    }

    /// <summary>Home all axes via gcode_line G28. Executed
    /// ONLY behind the bridge's home_power_allowed gate in
    /// FarmPoller (owner A7 decision) — calling this method
    /// directly bypasses that gate, so only FarmPoller may
    /// call it.</summary>
    public Task<(bool Ok, string Reason)> HomeAsync(CancellationToken ct)
    {
        var command = new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = "G28",
            },
        };
        return PublishCommandAsync(command, ct);
    }

    /// <summary>Reboot the printer via the Bambu MQTT system
    /// reboot command. Verified payload (bambulabs_api
    /// PrinterMQTTClient.reboot(), v2.6.4, BambuTools):
    /// {"system": {"command": "reboot"}} on
    /// device/{serial}/request — no sequence_id, no other
    /// fields, matching the verified form exactly. The
    /// publish only proves the command was sent, not that
    /// the printer rebooted; the printer's MQTT connection
    /// drops when it restarts, so the caller must expect a
    /// disconnect and allow ~30-60 s before treating the
    /// printer as down. P2S/X2D are unproven for this
    /// command (single source, no model-specific statement)
    /// — test on an idle printer first. Executed ONLY
    /// behind FarmPoller's live-state gate (idle/error
    /// only) — calling this method directly bypasses that
    /// gate, so only FarmPoller may call it.</summary>
    public Task<(bool Ok, string Reason)> RebootAsync(CancellationToken ct)
    {
        var command = new
        {
            system = new
            {
                command = "reboot",
            },
        };
        return PublishCommandAsync(command, ct);
    }

    /// <summary>2026.1122.1759-printer-controls: the exact
    /// `print_speed` payload published to
    /// `device/{serial}/request` (CONTRACT.md §F.1):
    /// `{"print":{"sequence_id":"1","command":"print_speed",
    /// "param":"&lt;preset&gt;"}}`, preset 1 silent · 2
    /// standard · 3 sport · 4 ludicrous (P2S protocol notes,
    /// firmware 01.00.05.00; OpenBambuFarmAPI farm-mqtt.md).
    /// `param` is a STRING, per the design. Internal static
    /// so the harness pins the exact JSON the printer
    /// receives. VERIFY first use on X2D (the P2S shape is
    /// proven; the X2D runs the same MQTT dialect, but the
    /// first X2D use is still a first-use verification).
    /// Only FarmPoller may call SetPrintSpeedAsync (printing
    /// gate).</summary>
    internal static object BuildPrintSpeedCommand(int preset) => new
    {
        print = new
        {
            sequence_id = "1",
            command = "print_speed",
            param = preset.ToString(CultureInfo.InvariantCulture),
        },
    };

    /// <summary>2026.1122.1759-printer-controls: the exact
    /// `skip_objects` payload (CONTRACT.md §F.1):
    /// `{"print":{"command":"skip_objects","obj_list":[ids]}}`
    /// (P2S protocol notes §2.6; bambu-printer-mcp). Object
    /// ids come from the sliced plate's object list — the
    /// dashboard never lets the operator type one. Internal
    /// static so the harness pins the exact JSON. VERIFY
    /// first use. Only FarmPoller may call SkipObjectsAsync
    /// (printing gate).</summary>
    internal static object BuildSkipObjectsCommand(IReadOnlyList<int> ids) => new
    {
        print = new
        {
            command = "skip_objects",
            obj_list = ids.ToArray(),
        },
    };

    /// <summary>2026.1122.1759-printer-controls: the exact
    /// `clean_print_error` payload (CONTRACT.md §F.1):
    /// `{"print":{"command":"clean_print_error"}}`
    /// (bambu-printer-mcp `clear_hms_errors`). Clears the
    /// printer's error latch only; it does not clear the
    /// job's failed state in the dashboard and does not
    /// restart a failed print. Internal static so the
    /// harness pins the exact JSON. VERIFY first use. Only
    /// FarmPoller may call ClearPrintErrorAsync (error
    /// gate).</summary>
    internal static object BuildClearPrintErrorCommand() => new
    {
        print = new
        {
            // 2026.1213.1620-wake-live-ip-latch-clear: every
            // other print command carries sequence_id; this
            // one did not, and the P2S latch (HMS
            // 0C00-0100-0002-001B) never cleared.
            sequence_id = "1",
            command = "clean_print_error",
        },
    };

    /// <summary>2026.1122.1759-printer-controls, CORRECTED
    /// 2026.1207-calibration-controls: the exact
    /// `calibration` payload (CONTRACT.md §F.1):
    /// `{"print":{"command":"calibration","option":bitmask}}`.
    /// The bitmask is 2 bed-leveling · 4 vibration ·
    /// 8 MOTOR NOISE CANCELLATION, OR'd — the 1759
    /// comment said "8 flow" and that was WRONG. Three
    /// independent sources agree bit 3 (value 8) is motor
    /// noise, not flow: bambulabs_api's calibration()
    /// (bed_levelling 1&lt;&lt;1, vibration 1&lt;&lt;2,
    /// motor_noise_cancellation 1&lt;&lt;3), bambu-rs
    /// Command::Calibration (bit 1 bed, bit 2 vibration,
    /// bit 3 motor-noise; "Lidar — bit 0 — is X1-only"),
    /// and Bambu's own Printer Calibration Guide (the
    /// calibration items are vibration compensation, motor
    /// noise cancellation, and auto bed leveling). Flow
    /// dynamics calibration is a SEPARATE routine
    /// (print-time `flow_cali` / `extrusion_cali_start`),
    /// never a bit of this command. Full run = 14.
    /// Internal static so the harness pins the exact JSON.
    /// VERIFY first use. Only FarmPoller may call
    /// CalibrateAsync (idle gate — a calibration run moves
    /// the toolhead and heats the bed; it must never run
    /// under a print).</summary>
    internal static object BuildCalibrateCommand(int option) => new
    {
        print = new
        {
            command = "calibration",
            option,
        },
    };

    /// <summary>2026.1207-calibration-controls: the full
    /// onboard calibration run — bed leveling (2) +
    /// vibration compensation (4) + motor noise
    /// cancellation (8). A `calibrate` with no option
    /// (null) runs this. Homing has no bit: every
    /// routine homes the axes as part of its run, and
    /// the standalone `home` command (G28 equivalent)
    /// already exists for a homing-only request.</summary>
    internal const int FullCalibrationOption = 14;

    /// <summary>2026.1207-calibration-controls: resolve
    /// the dashboard's calibration_option into the
    /// bitmask to send. Null = no specific option, so
    /// the full run (14). A supplied value must use
    /// only bits 2 / 4 / 8; any other bit (e.g. 1
    /// lidar, 16) is refused, never masked away
    /// silently. Pure, so the harness pins it.</summary>
    internal static (bool Ok, int Value, string Reason) ResolveCalibrationOption(int? option)
    {
        if (option is null)
            return (true, FullCalibrationOption, "");
        if (!IsValidCalibrationOption(option.Value))
            return (false, 0, $"Calibration option '{option.Value}' is not a combination of 2 (bed-leveling), 4 (vibration), 8 (motor noise cancellation) — refused.");
        return (true, option.Value, "");
    }

    /// <summary>2026.1207-calibration-controls: the
    /// plain-words routines in a calibration bitmask
    /// ("bed leveling + vibration compensation"), for
    /// the control report. Pure, so the harness pins
    /// it.</summary>
    internal static string DescribeCalibrationOption(int option)
    {
        var parts = new List<string>();
        if ((option & 2) != 0) parts.Add("bed leveling");
        if ((option & 4) != 0) parts.Add("vibration compensation");
        if ((option & 8) != 0) parts.Add("motor noise cancellation");
        return string.Join(" + ", parts);
    }

    /// <summary>2026.1122.1759-printer-controls: is this a
    /// calibration bitmask the printer accepts — non-zero,
    /// using only bits 2 / 4 / 8? Any other bit (e.g. 1
    /// lidar, 16) is refused, never masked away
    /// silently. Bit 8 is MOTOR NOISE CANCELLATION, not
    /// flow (corrected 2026.1207 — see
    /// BuildCalibrateCommand).</summary>
    internal static bool IsValidCalibrationOption(int option)
        => option != 0 && (option & ~14) == 0;

    /// <summary>2026.1122.1759-printer-controls: the
    /// `gcode_line` param for a temperature set. Heater
    /// `nozzle` → M104 (max 300 °C), `bed` → M140 (max
    /// 120 °C), `chamber` → M141 (max 65 °C, X2D only —
    /// the bridge carries no printer-model field, so the
    /// X2D-only gate is dashboard-side: the button never
    /// renders on a P2S). The P2S protocol doc shows the
    /// exact form WITH a trailing newline
    /// (`"M104 S&lt;temp&gt;\n"`), so the param carries
    /// one — unlike the older G28/M109 sends, which omit
    /// it. A target above the heater's max, below 0, or a
    /// missing/unknown heater is REFUSED (never clamped
    /// down silently — a refused temp names its limit).
    /// No-wait form only — never M109/M190 here.</summary>
    internal static bool TryBuildTempGcode(string? heater, int? target, out string gcode, out string reason)
    {
        gcode = "";
        reason = "";
        var h = (heater ?? "").Trim().ToLowerInvariant();
        var (code, max) = h switch
        {
            "nozzle" => ("M104", 300),
            "bed" => ("M140", 120),
            "chamber" => ("M141", 65),
            _ => ("", 0),
        };
        if (code.Length == 0)
        {
            reason = $"Unknown Bambu heater '{heater ?? ""}' — expected nozzle, bed, or chamber.";
            return false;
        }
        if (target is null)
        {
            reason = $"No target temperature was supplied for the {h} heater.";
            return false;
        }
        if (target.Value < 0 || target.Value > max)
        {
            reason = $"Temperature {target.Value}°C for the {h} heater is outside 0–{max}°C — refused, not clamped.";
            return false;
        }
        gcode = $"{code} S{target.Value}\n";
        return true;
    }

    /// <summary>2026.1122.1759-printer-controls: fan percent
    /// (0–100, clamped) → M106 S value (0–255). Percent 0
    /// is M107, not M106 S0. The dashboard never sends a
    /// raw S value; the conversion lives here, in the
    /// bridge. The gcode_line param carries the trailing
    /// newline, same form as the temp sets.</summary>
    internal static int FanPercentToS(int percent)
    {
        var p = Math.Clamp(percent, 0, 100);
        return (int)Math.Round(p * 255.0 / 100.0);
    }

    internal static string BuildFanGcode(int percent)
    {
        var p = Math.Clamp(percent, 0, 100);
        return p == 0 ? "M107\n" : $"M106 S{FanPercentToS(p)}\n";
    }

    /// <summary>2026.1122.1759-printer-controls: set a Bambu
    /// heater temperature via `gcode_line` (no-wait only).
    /// Validation is TryBuildTempGcode's; a refusal never
    /// publishes. Only FarmPoller may call this (idle or
    /// printing gate — it adjusts the running print's
    /// heater while printing, or preheats while idle).
    /// VERIFY first use for a temp set (the gcode_line
    /// transport is proven; this payload is not).</summary>
    public async Task<(bool Ok, string Reason)> SetTempAsync(string? heater, int? target, CancellationToken ct)
    {
        if (!TryBuildTempGcode(heater, target, out var gcode, out var reason))
            return (false, reason);
        var result = await PublishCommandAsync(new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = gcode,
            },
        }, ct);
        return result.Ok
            ? (true, "")
            : (false, $"Temperature set failed: {result.Reason}");
    }

    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect:
    /// one raw G-code line via MQTT `gcode_line` — the
    /// verified form the typed temp/fan/home sends already
    /// use (P2S protocol doc: param carries a trailing
    /// newline). The line is NOT validated here: only
    /// FarmPoller may call this, after ValidateRawGcode
    /// refused every print-starting / over-max-temp /
    /// M112 / M999 form. A publish only proves the command
    /// was sent — the printer gives no readback for a
    /// gcode_line, so the caller reports "sent,
    /// unconfirmed" honestly.</summary>
    public Task<(bool Ok, string Reason)> SendRawGcodeAsync(string line, CancellationToken ct)
        => PublishCommandAsync(new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = line + "\n",
            },
        }, ct);

    /// <summary>2026.1122.1759-printer-controls: set the
    /// part-cooling fan via `gcode_line` (M106 S / M107).
    /// Percent is clamped 0–100 here (BuildFanGcode). Only
    /// FarmPoller may call this (printing, or idle for a
    /// test). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> SetFanAsync(int? percent, CancellationToken ct)
    {
        if (percent is null)
            return Task.FromResult((false, "No fan percent was supplied with the fan request."));
        var gcode = BuildFanGcode(percent.Value);
        return PublishCommandAsync(new
        {
            print = new
            {
                sequence_id = "1",
                command = "gcode_line",
                param = gcode,
            },
        }, ct);
    }

    /// <summary>2026.1122.1759-printer-controls: set the
    /// print-speed preset (1–4) via `print_speed`. A preset
    /// outside 1–4 is refused, never mapped. The publish
    /// only proves the command was sent: the live preset
    /// is confirmed from the next push report (`spd_lvl` /
    /// `spd_mag`, see ParseTelemetry — 2026.1122.1760-
    /// heater-real-state wired that readback; the 0257
    /// "no verified speed readback" claim is superseded),
    /// so the caller reports the set as sent and the
    /// dashboard confirms it when the reported preset
    /// matches. Only FarmPoller may call this (printing
    /// gate). VERIFY first use on X2D.</summary>
    public Task<(bool Ok, string Reason)> SetPrintSpeedAsync(int? preset, CancellationToken ct)
    {
        if (preset is null or < 1 or > 4)
            return Task.FromResult((false, $"Speed preset '{preset?.ToString() ?? ""}' is outside 1–4 (1 silent, 2 standard, 3 sport, 4 ludicrous) — refused."));
        return PublishCommandAsync(BuildPrintSpeedCommand(preset.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: skip plate
    /// objects via `skip_objects`. An empty or missing id
    /// list is refused. Only FarmPoller may call this
    /// (printing gate). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> SkipObjectsAsync(IReadOnlyList<int>? ids, CancellationToken ct)
    {
        if (ids is null || ids.Count == 0)
            return Task.FromResult((false, "No object ids were supplied with the skip request."));
        return PublishCommandAsync(BuildSkipObjectsCommand(ids), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: clear the
    /// printer's HMS / print-error latch via
    /// `clean_print_error`. Only FarmPoller may call this
    /// (error gate). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> ClearPrintErrorAsync(CancellationToken ct)
        => PublishCommandAsync(BuildClearPrintErrorCommand(), ct);

    /// <summary>2026.1122.1759-printer-controls, extended
    /// 2026.1207-calibration-controls: run a calibration
    /// via `calibration` with the option bitmask (2 bed /
    /// 4 vibration / 8 motor noise, OR'd). A null option
    /// runs the FULL run (14 — all three routines).
    /// Any other bit is refused. Only FarmPoller may
    /// call this (idle gate). VERIFY first use. The
    /// publish only proves the printer accepted the
    /// command — completion is observed by FarmPoller's
    /// calibration watcher from the live state, never
    /// claimed here.</summary>
    public Task<(bool Ok, string Reason)> CalibrateAsync(int? option, CancellationToken ct)
    {
        var (ok, value, reason) = ResolveCalibrationOption(option);
        if (!ok)
            return Task.FromResult((false, reason));
        return PublishCommandAsync(BuildCalibrateCommand(value), ct);
    }

    public async Task<byte[]?> TryGetSnapshotAsync(CancellationToken ct)
    {
        var ownerUrl = !string.IsNullOrWhiteSpace(_cfg.SnapshotUrl);
        var url = ownerUrl ? _cfg.SnapshotUrl : _discoveredSnapshotUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            // No HTTP JPEG URL (the normal P2S/X2D case):
            // fall back to the RTSP frame grab ladder. The grab
            // sets LastSnapshotError itself (B2).
            return await TryGrabRtspFrameAsync(ct);
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var bytes = await http.GetByteArrayAsync(url, ct);
            if (bytes.Length < 100 || bytes.Length > 2_000_000)
            {
                _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                return await HttpFailedAsync(ownerUrl, ct);
            }
            // Must look like a JPEG (SOI marker); anything else is not
            // a snapshot and is discarded, never forwarded.
            if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                return await HttpFailedAsync(ownerUrl, ct);
            }
            _lastSnapshotError = null;
            return bytes;
        }
        catch
        {
            _lastSnapshotError = SnapshotRules.HttpUnreachable;
            return await HttpFailedAsync(ownerUrl, ct);
        }
    }

    /// <summary>2026.1206.1801, serial-camera-fix: an HTTP JPEG
    /// fetch failed. An owner-set URL keeps today's behavior
    /// (null with the HTTP reason — the owner chose that URL).
    /// A DISCOVERED URL is different: it was built from an
    /// address that may since have moved, so the stale
    /// discovery is cleared (the next tick re-discovers at
    /// the current camera hosts) and the snapshot falls
    /// through to the RTSP grab ladder, which tries the
    /// live-verified address first — a moved printer recovers
    /// its camera without a manual config edit.</summary>
    private async Task<byte[]?> HttpFailedAsync(bool ownerUrl, CancellationToken ct)
    {
        if (ownerUrl) return null;
        _discoveredSnapshotUrl = null;
        return await TryGrabRtspFrameAsync(ct);
    }

    /// <summary>RTSP frame grab (Oct 30, 2026): P2S/X2D expose
    /// no HTTP JPEG endpoint, so a still is grabbed from the
    /// printer's RTSPS stream with ffmpeg: one frame, JPEG to
    /// stdout, validated like the HTTP path (SOI marker, 100
    /// bytes - 2 MB). The stream URL embeds the LAN access
    /// code, so it is NEVER logged, and ffmpeg's stderr is
    /// never logged either (it echoes the input URL). ffmpeg
    /// resolves from C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe
    /// first, then PATH. Failures back off 10 minutes so a
    /// broken camera path cannot stall the worker loop; a
    /// 30-second process timeout bounds each attempt. AUTO BED
    /// CHECK (2026.1118.2137, B2): every null return sets
    /// LastSnapshotError — no_access_code (no LAN code, so no
    /// stream can be opened), ffmpeg_missing (the executable
    /// itself is absent), rtsp_failed (timeout / stream error /
    /// bad exit), non_jpeg_or_bad_size (ffmpeg answered with
    /// bytes that are not a valid JPEG). 2026.1206.1801,
    /// serial-camera-fix: the grab walks the camera hosts in
    /// order (live-verified first, then the configured
    /// primary, then the recorded second address) — a stale
    /// configured address is never a single point of failure
    /// for the camera. The 10-minute backoff starts only after
    /// EVERY host has failed; a success at any host returns
    /// at once.</summary>
    private async Task<byte[]?> TryGrabRtspFrameAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_cfg.AccessCode))
        {
            _lastSnapshotError = SnapshotRules.NoAccessCode;
            return null;
        }
        if (DateTime.UtcNow - _lastRtspGrabFailure < TimeSpan.FromMinutes(10))
        {
            // Still in backoff from an earlier grab failure.
            // A missing ffmpeg stays ffmpeg_missing (the
            // pre-check below would say so again); any other
            // earlier failure stays rtsp_failed.
            _lastSnapshotError = string.Equals(_lastSnapshotError, SnapshotRules.FfmpegMissing, StringComparison.Ordinal)
                && !FfmpegAvailable()
                ? SnapshotRules.FfmpegMissing : SnapshotRules.RtspFailed;
            return null;
        }
        if (!FfmpegAvailable())
        {
            _lastSnapshotError = SnapshotRules.FfmpegMissing;
            _lastRtspGrabFailure = DateTime.UtcNow;
            Program.Log($"Bambu RTSP grab for '{Name}' failed: ffmpeg is missing (not in C:\\C3D_Bridge\\tools\\ffmpeg\\bin\\ and not on PATH); retry in 10 minutes.");
            return null;
        }
        // QUEUE-CLEARING (2026.1206.1803, item 9): log the
        // camera-host ladder (hosts only — never the access
        // code) before the first grab, so the next "no
        // snapshot" diagnosis reads the tried addresses from
        // the log instead of guessing them from a summary.
        // The Dec 6 P2S diagnosis had to infer the tried
        // address from 8 timeouts; this line ends that.
        var cameraHosts = CameraHosts();
        Program.Log($"Bambu camera for '{Name}': trying RTSP at {string.Join(", ", cameraHosts)} (live {(LiveIp is null ? "unknown" : "known")}, recorded {(RecordedIp is null ? "unknown" : "known")}).");
        // B8c: the whole ladder is capped at 60 s — 30 s x up
        // to 4 hosts used to overrun the 1-minute snapshot
        // cadence. Each host gets what is left of the budget.
        var ladderDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        foreach (var host in cameraHosts)
        {
            var remaining = ladderDeadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.FromSeconds(5)) break;
            var bytes = await TryGrabRtspFrameFromHostAsync(host, ct, Math.Min(30, (int)remaining.TotalSeconds));
            if (bytes is not null) return bytes;
        }
        // Every known address failed: the backoff starts now,
        // and the reason is whatever the last host left behind.
        _lastRtspGrabFailure = DateTime.UtcNow;
        Program.Log($"Bambu RTSP grab for '{Name}' failed at every known address; retry in 10 minutes.");
        return null;
    }

    /// <summary>One RTSP frame-grab attempt at one camera host
    /// (2026.1206.1801, serial-camera-fix). The URL is built
    /// for this host only (BuildRtspStreamUrl) and never
    /// logged. Sets LastSnapshotError on failure; never sets
    /// the 10-minute backoff itself — the caller does that
    /// once, after every host has failed. A shutdown
    /// cancellation still rethrows, exactly as before.</summary>
    private async Task<byte[]?> TryGrabRtspFrameFromHostAsync(string host, CancellationToken ct, int timeoutSeconds = 30)
    {
        var grabStarted = DateTime.UtcNow;
        try
        {
            // URL built in memory only - never logged. The
            // printer's certificate is self-signed, so TLS
            // verification is disabled (same LAN-only trust
            // as the MQTT connection).
            var url = BuildRtspStreamUrl(host, _cfg.AccessCode!);
            var psi = new ProcessStartInfo
            {
                FileName = ResolveFfmpegPath(),
                Arguments = $"-nostats -loglevel error -tls_verify 0 -rtsp_transport tcp -i \"{url}\" -frames:v 1 -q:v 2 -f image2 pipe:1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                _lastSnapshotError = SnapshotRules.RtspFailed;
                return null;
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
                await using var ms = new MemoryStream();
                await proc.StandardOutput.BaseStream.CopyToAsync(ms, timeout.Token);
                await proc.WaitForExitAsync(timeout.Token);
                _ = await stderrTask; // Drained only to avoid a pipe stall; never logged (may echo the URL).
                if (proc.ExitCode != 0) throw new InvalidOperationException($"ffmpeg exited {proc.ExitCode}");
                var bytes = ms.ToArray();
                if (bytes.Length < 100 || bytes.Length > 2_000_000)
                {
                    _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                    return null;
                }
                if (bytes[0] != 0xFF || bytes[1] != 0xD8)
                {
                    _lastSnapshotError = SnapshotRules.NonJpegOrBadSize;
                    return null;
                }
                _rtspGrabWorks = true;
                _lastSnapshotError = null;
                return bytes;
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            _lastSnapshotError = SnapshotRules.RtspFailed;
            Program.Log($"Bambu RTSP grab for '{Name}' timed out after {timeoutSeconds} seconds at {host} (stage: timeout, elapsed {(DateTime.UtcNow - grabStarted).TotalSeconds:0.#} s).");
            return null;
        }
        catch (Exception ex)
        {
            _lastSnapshotError = SnapshotRules.ClassifyRtspSpawnFailure(ex);
            // B8b: log which stage failed per host (connect /
            // TLS / timeout / exit code) with elapsed time —
            // never raw ffmpeg stderr (it echoes the URL with
            // credentials) and never the URL itself.
            Program.Log($"Bambu RTSP grab for '{Name}' failed at {host} (stage: {(ex is InvalidOperationException ? "exit-code: " + ex.Message : ex.GetType().Name)}, elapsed {(DateTime.UtcNow - grabStarted).TotalSeconds:0.#} s).");
            return null;
        }
    }

    private static string ResolveFfmpegPath()
    {
        const string toolsPath = @"C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe";
        if (File.Exists(toolsPath)) return toolsPath;
        return "ffmpeg";
    }

    /// <summary>AUTO BED CHECK (2026.1118.2137, B2): is an
    /// ffmpeg executable actually available to spawn — the
    /// tools path, or a `ffmpeg` / `ffmpeg.exe` on PATH.
    /// Checked (without spawning) before every RTSP grab so a
    /// missing ffmpeg reports ffmpeg_missing instead of
    /// failing the spawn and being misread as rtsp_failed.
    /// Internal so the harness can assert the lookup itself
    /// (SnapshotRules.FindOnPath, with synthetic PATHs) — the
    /// live grab is never run in a test.</summary>
    internal static bool FfmpegAvailable()
    {
        const string toolsPath = @"C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe";
        if (File.Exists(toolsPath)) return true;
        var path = Environment.GetEnvironmentVariable("PATH");
        return SnapshotRules.FindOnPath("ffmpeg", path) ||
            SnapshotRules.FindOnPath("ffmpeg.exe", path);
    }

    /// <summary>Camera auto-discovery (2275), best-effort only.
    /// Never overwrites an owner-set URL. Tries ONLY
    /// http://&lt;ip&gt;:6000/recording/JPG/snapshot.jpg - the
    /// P1/A1-style HTTP JPEG endpoint, unverified for P2S/X2D
    /// (and proven absent on both live printers). A valid JPEG
    /// (100 bytes - 2 MB, SOI marker) is kept for this run and
    /// returned for the Worker to persist to the LOCAL config
    /// only. On any miss, the URL stays blank and snapshots
    /// fall back to the RTSP frame grab (see
    /// TryGetSnapshotAsync). No URL is logged. AUTO BED CHECK
    /// (2026.1118.2137, B3): the once-per-startup latch is now
    /// a 10-minute throttle — a miss at startup no longer
    /// sticks for the whole run; a snapshot request with no
    /// known URL re-runs discovery at most once per 10
    /// minutes per printer (SnapshotRules.DiscoveryDue).
    /// 2026.1206.1801, serial-camera-fix: the probe walks the
    /// camera hosts in order (live-verified first, then the
    /// configured primary, then the recorded second address)
    /// instead of probing the configured IP only — a printer
    /// that moved answers the probe at its new address.</summary>
    public async Task<string?> TryAutoDiscoverSnapshotUrlAsync(CancellationToken ct)
    {
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B8d):
        // the :6000 HTTP JPEG endpoint is proven absent on
        // P2S/X2D (its own comment below says so) — never
        // probe it on those models; snapshots use the RTSP
        // grab. Other models keep the probe.
        if (string.Equals(ModelFromSerial(_cfg.Serial), "P2S", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ModelFromSerial(_cfg.Serial), "X2D", StringComparison.OrdinalIgnoreCase))
        {
            if (!_logged6000Skip)
            {
                _logged6000Skip = true;
                Program.Log($"Camera auto-discovery for '{Name}': skipped — the :6000 HTTP JPEG endpoint is absent on {ModelFromSerial(_cfg.Serial)}; snapshots use the RTSP frame grab.");
            }
            return null;
        }
        if (!string.IsNullOrWhiteSpace(_cfg.SnapshotUrl)) return null;
        if (!string.IsNullOrWhiteSpace(_discoveredSnapshotUrl)) return _discoveredSnapshotUrl;
        if (!SnapshotRules.DiscoveryDue(_lastAutoDiscoveryUtc, DateTime.UtcNow)) return null;
        _lastAutoDiscoveryUtc = DateTime.UtcNow;
        foreach (var host in CameraHosts())
        {
            var url = BuildJpegSnapshotUrl(host);
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var bytes = await http.GetByteArrayAsync(url, ct);
                if (bytes.Length >= 100 && bytes.Length <= 2_000_000 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                {
                    _discoveredSnapshotUrl = url;
                    Program.Log($"Camera auto-discovery for '{Name}': snapshot URL auto-discovered from the Bambu HTTP JPEG endpoint.");
                    return url;
                }
                Program.Log($"Camera auto-discovery for '{Name}': Bambu HTTP JPEG endpoint at {host} did not return a valid JPEG; trying the next address.");
            }
            catch (Exception ex)
            {
                Program.Log($"Camera auto-discovery for '{Name}': Bambu HTTP JPEG endpoint at {host} unreachable ({ex.Message}); trying the next address.");
            }
        }
        Program.Log($"Camera auto-discovery for '{Name}': no snapshot URL discovered at any known address; snapshots will use the RTSP frame grab instead.");
        return null;
    }

    private PrinterStatus Offline(string detail) => new()
    {
        Name = Name,
        Type = Type,
        Ip = LiveIp ?? Ip,
        Serial = SerialKey,
        Model = ModelFromSerial(_cfg.Serial),
        State = "offline",
        Detail = detail,
        // 2026.1112.2143-printer-access-codes — this
        // adapter's LAN-code verdict (contract §D.2).
        AccessCodeStatus = AccessCodeStatus,
        Ams = new AmsState { Known = false, Detail = "Printer unreachable; AMS unknown." },
        CameraAvailable = false,
    };
}


/// <summary>FTPS SINGLE-CONNECTION POOL (2026.1211.2105-ftps-single-pool):
/// Bambu's embedded FTPS server allows effectively ONE session;
/// concurrent upload + self-test ftp_cache + storage list/delete,
/// each laddering curl x3 + explicit + built-in, exhausted it
/// ("too many connections" / TLS EOF) and every retry made it
/// worse. ALL FTPS to a host now serializes through one lease
/// per host (re-entrant within one ladder: Curl list -> built-in
/// list is the same session slot, not a second connection).
/// Release starts a drain cooldown so the printer reaps the
/// closed session before the next connect; congestion failures
/// (421/too-many/EOF/reset) extend the drain and are retried
/// after it instead of hammering.</summary>
internal static class FtpsPool
{
    // 2026.1212.1603-medium-audit-fixes: ONE gate/state per
    // PRINTER, not per address spelling. Adapters bind every
    // alias (name, configured/second/live/recorded IP, serial)
    // to a canonical key (serial-first, else name); every pool
    // entry point resolves through it, so a moved printer can
    // never get two concurrent FTPS sessions via two IPs.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> AliasToCanonical =
        new(StringComparer.OrdinalIgnoreCase);
    public static string CanonicalKey(string host)
    {
        var h = (host ?? "").Trim();
        return h.Length > 0 && AliasToCanonical.TryGetValue(h, out var c) ? c : h;
    }
    private static readonly object BindGate = new();
    public static void BindPrinter(string canonical, params string?[] aliases)
    {
        var canon = (canonical ?? "").Trim();
        if (canon.Length == 0) return;
        // 2026.1212.1617-reaudit-fixes: binding is serialized
        // and a stale alias (an IP DHCP-reassigned to another
        // printer, a reused name) rebinds WITHOUT merging the
        // previous printer's silence/drain/gate state into
        // this one. Merge only for a first bind or an identity
        // upgrade of the SAME printer (its old canonical key
        // is among this bind's aliases, e.g. name:X -> serial:Y).
        lock (BindGate)
        {
            if (AliasToCanonical.TryGetValue(canon, out var canonPrev)
                && !string.Equals(canonPrev, canon, StringComparison.OrdinalIgnoreCase))
            {
                Program.Log($"[FtpsPool] bind refused: canonical '{canon}' is already an alias of '{canonPrev}' — not stealing another printer's identity");
                return;
            }
            var aliasSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canon };
            foreach (var a in aliases)
            {
                var t = (a ?? "").Trim();
                if (t.Length > 0) aliasSet.Add(t);
            }
            AliasToCanonical[canon] = canon;
            foreach (var alias in aliasSet)
            {
                if (string.Equals(alias, canon, StringComparison.OrdinalIgnoreCase)) continue;
                if (AliasToCanonical.TryGetValue(alias, out var prev)
                    && !string.Equals(prev, canon, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(prev, alias, StringComparison.OrdinalIgnoreCase))
                    {
                        Program.Log($"[FtpsPool] bind skipped: alias '{alias}' is another printer's canonical identity — not merging it into '{canon}'");
                        continue;
                    }
                    AliasToCanonical[alias] = canon;
                    if (aliasSet.Contains(prev))
                        MigrateState(prev, canon); // same printer, identity upgrade
                    else
                        Program.Log($"[FtpsPool] alias '{alias}' rebound {prev} -> {canon} with NO state merge (stale/reused address)");
                    continue;
                }
                AliasToCanonical[alias] = canon;
                MigrateState(alias, canon);
            }
        }
    }
    private static void MigrateState(string alias, string canon)
    {
        // Legacy per-IP state folds into the canonical key
        // (latest expiry wins; congestion keeps the higher level).
        if (SilenceUntil.TryRemove(alias, out var sil))
            SilenceUntil.AddOrUpdate(canon, sil, (_, old) => old > sil ? old : sil);
        if (CurlBrokenUntil.TryRemove(alias, out var cb))
            CurlBrokenUntil.AddOrUpdate(canon, cb, (_, old) => old > cb ? old : cb);
        if (DrainUntil.TryRemove(alias, out var dr))
            DrainUntil.AddOrUpdate(canon, dr, (_, old) => old > dr ? old : dr);
        if (CongestionLevel.TryRemove(alias, out var lvl))
            CongestionLevel.AddOrUpdate(canon, lvl, (_, old) => Math.Max(old, lvl));
        // A gate created under an alias before binding is
        // adopted only if canonical has none; if both exist
        // the canonical gate wins and the alias gate drains
        // with its current holder (new work uses canonical).
        if (Gates.TryGetValue(alias, out var gate))
            Gates.GetOrAdd(canon, gate);
        FtpsHealth.Migrate(alias, canon);
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> DrainUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<HashSet<string>?> Held = new();
    public static readonly TimeSpan Drain = TimeSpan.FromSeconds(3);
    // 2026.1211.2125-dispatch-unblock: curl TLS to Bambu is
    // deterministically broken on this firmware (exit 35
    // SEC_E_INVALID_TOKEN since Dec 4). Retrying it 3x + explicit
    // per dispatch burned the printer's single FTPS slot (421)
    // before the built-in uploader ever ran. Remember per host
    // for 1h and skip the curl rung entirely.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> CurlBrokenUntil = new(StringComparer.OrdinalIgnoreCase);
    // 2026.1212.0927-bridge-never-down: persist curl-broken
    // per host across bridge restarts/switches. In-memory
    // only meant every restart burned the printer's single
    // FTPS slot on a doomed curl SEC_E_INVALID_TOKEN rung
    // (X2D 10.0.0.214 Revolution upload_failed) before the
    // built-in uploader ran. 24h, refreshed on each mark.
    private static string CurlBrokenFile =>
        Path.Combine(AppContext.BaseDirectory, "ftps-curl-broken.json");
    private static readonly object CurlBrokenGate = new();
    private static void LoadCurlBroken()
    {
        try
        {
            if (!File.Exists(CurlBrokenFile)) return;
            var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DateTime>>(
                File.ReadAllText(CurlBrokenFile));
            if (map is null) return;
            foreach (var kv in map)
                if (kv.Value > DateTime.UtcNow) CurlBrokenUntil[kv.Key] = kv.Value;
        }
        catch { }
    }
    public static bool CurlBroken(string host) => CurlBrokenUntil.TryGetValue(CanonicalKey(host), out var u) && u > DateTime.UtcNow;
    public static bool IsCurlTlsBroken(string? reason, int exitCode = 0) =>
        exitCode == 35 || (reason?.Contains("SEC_E_INVALID_TOKEN", StringComparison.OrdinalIgnoreCase) ?? false)
        || (reason?.Contains("0x80090308", StringComparison.OrdinalIgnoreCase) ?? false);
    private static void PersistCurlBroken()
    {
        lock (CurlBrokenGate)
        {
            try { AtomicWriteShared(CurlBrokenFile,
                System.Text.Json.JsonSerializer.Serialize(
                    CurlBrokenUntil.Where(kv => kv.Value > DateTime.UtcNow)
                        .ToDictionary(kv => kv.Key, kv => kv.Value))); }
            catch { }
        }
    }
    // 2026.1212.1412-ftps-explicit-curl-shift: MarkCurlBroken is
    // called ONLY when BOTH curl shapes failed exit 35 (explicit
    // AUTH TLS and implicit) — never on an implicit exit 35
    // alone. The old rule marked on implicit 35 before the
    // explicit retry even ran, then skipped ALL curl for 24h,
    // leaving only the built-in SslStream uploader, whose fresh
    // data-channel TLS session Bambu refuses (session reuse
    // required, Nov 3) — live Dec 12 attempt 52: X2D power cycle
    // cleared the 421, upload still died on the built-in
    // data-channel handshake timeout because curl was poisoned.
    // The flag now suppresses only the implicit curl rung; the
    // explicit rung is ALWAYS probed (one attempt), and any
    // explicit (or implicit) curl success clears the flag.
    public static void MarkCurlBroken(string host)
    {
        host = CanonicalKey(host);
        CurlBrokenUntil[host] = DateTime.UtcNow.AddHours(24);
        PersistCurlBroken();
        Program.Log($"[FtpsPool] {host}: curl FTPS TLS broken on BOTH explicit and implicit (exit 35) — implicit curl rung skipped for 24h (persisted); explicit curl still probed once per operation, built-in uploader last");
    }
    public static void ClearCurlBroken(string host)
    {
        host = CanonicalKey(host);
        if (CurlBrokenUntil.TryRemove(host, out _))
        {
            PersistCurlBroken();
            Program.Log($"[FtpsPool] {host}: curl FTPS succeeded — curl-broken flag cleared");
        }
    }
    // 2026.1212.1045: exponential congestion drain, minutes
    // not 20s (20s re-hammered X2D's single slot Dec 12).
    public static readonly TimeSpan CongestionDrain = TimeSpan.FromMinutes(1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,int> CongestionLevel=new(StringComparer.OrdinalIgnoreCase);
    public static TimeSpan CongestionDrainForLevel(int level)=>TimeSpan.FromMinutes(Math.Min(8,1<<Math.Clamp(level-1,0,3)));
    public sealed class FtpsSuppressedException(string m):Exception(m){}
    public static bool IsSendOp(string op)=>op.Contains("upload",StringComparison.OrdinalIgnoreCase);
    public static bool CongestionActive(string host,out TimeSpan remaining){host=CanonicalKey(host);remaining=TimeSpan.Zero; if(CongestionLevel.TryGetValue(host,out var l)&&l>0&&DrainUntil.TryGetValue(host,out var u)&&u>DateTime.UtcNow){remaining=u-DateTime.UtcNow;return true;} return false;}
    // 2026.1213.2129-ftps-probe-dispatch: silence may sit
    // under an alias key (persisted IP key loaded before
    // BindPrinter, serial:/name: spellings) while
    // SilenceUntilFor matches it by identity — removing
    // only the canonical key left the alias entry alive,
    // so status kept reporting silence (dashboard kept
    // holding dispatch) and nested non-upload ops kept
    // throwing suppressed after the probe cleared. Clear
    // every key that canonicalizes to this host.
    public static void ClearSilence(string host)
    {
        host = CanonicalKey(host);
        foreach (var key in SilenceUntil.Keys)
            if (string.Equals(CanonicalKey(key), host, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, host, StringComparison.OrdinalIgnoreCase))
                SilenceUntil.TryRemove(key, out _);
        PersistSilence();
    }
    public static void MarkSuccess(string host){host=CanonicalKey(host);CongestionLevel.TryRemove(host,out _); FtpsHealth.NoteSuccess(host); ClearSilence(host); DrainUntil.TryRemove(host,out _);}

    public static bool IsCongestion(string? reason, int exitCode = 0)
    {
        if (exitCode == 56) return true;
        if (string.IsNullOrEmpty(reason)) return false;
        if (HasFtpReplyCode(reason, 421) || HasFtpReplyCode(reason, 425)) return true;
        string[] marks = { "too many", "unexpected eof", "tls eof", "eof occurred",
            "connection reset", "connection aborted", "server closed", "closed connection",
            "recv failure", "send failure", "broken pipe", "control-channel tls" };
        return marks.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    // 2026.1212.1151 FTPS SILENCE: a 421/too-many-connections
    // refusal means the printer's single FTPS slot is held by
    // a session it has not reaped. Probing every 60-120s (the
    // 1135 recovery floor + 1/2/4/8-min drains) may keep that
    // session alive / re-trigger the refusal — X2D 421
    // persisted through 8 Revolution + 3 collar upload_failed
    // Dec 12. 421 = FULL SILENCE 10 min: AcquireAsync throws
    // suppressed for EVERY op incl. upload (no connect at
    // all), countdown shown, then ONE probe (the gate
    // serializes; a fresh 421 re-arms silence). Bambu MQTT
    // reboot (system/reboot) exists but is unproven on
    // X2D/P2S — ladder step 4 tries it idle-only; silence is
    // the fallback that needs no printer cooperation.
    public static readonly TimeSpan Silence421 = TimeSpan.FromMinutes(10);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> SilenceUntil =
        new(StringComparer.OrdinalIgnoreCase);
    // Exact FTP reply code only: "421" inside a filename,
    // byte count, port or timestamp must not arm silence.
    // Matches reply shapes: line-start 421 / 421- / 421 ,
    // curl verbose "< 421 ...", "response: 421", "(421)".
    internal static bool HasFtpReplyCode(string? reason, int code)
    {
        if (string.IsNullOrEmpty(reason)) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(reason,
            @"(?m)(?:^|[<\(\s:])" + code + @"(?:[ \-\):]|$)");
    }
    public static bool Is421(string? reason) => reason is not null &&
        (HasFtpReplyCode(reason, 421) || reason.Contains("too many", StringComparison.OrdinalIgnoreCase));
    // Silence persisted: step-3 bridge restart must not
    // forget silence and probe immediately (1243).
    private static string SilenceFile => Path.Combine(AppContext.BaseDirectory, "ftps-silence.json");
    private static readonly object SilenceGate = new();
    private static void PersistSilence()
    {
        lock (SilenceGate)
        {
            try { AtomicWriteShared(SilenceFile, System.Text.Json.JsonSerializer.Serialize(
                SilenceUntil.Where(kv => kv.Value > DateTime.UtcNow).ToDictionary(kv => kv.Key, kv => kv.Value))); } catch { }
        }
    }
    // Temp+move under the caller's lock, resolving the
    // A/B shared-state symlink so the move never replaces
    // the link with a slot-local file.
    internal static void AtomicWriteShared(string path, string content)
    {
        var target = path;
        try
        {
            var link = new FileInfo(path).LinkTarget;
            if (!string.IsNullOrWhiteSpace(link))
                target = Path.IsPathRooted(link) ? link
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? ".", link));
        }
        catch { }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content);
        File.Move(tmp, target, overwrite: true);
    }
    private static void LoadSilence()
    {
        try {
            if (!File.Exists(SilenceFile)) return;
            var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(SilenceFile));
            if (map is null) return;
            foreach (var kv in map) if (kv.Value > DateTime.UtcNow) SilenceUntil[kv.Key] = kv.Value;
        } catch { }
    }
    static FtpsPool() { LoadCurlBroken(); LoadSilence(); }
    public static DateTime? SilenceUntilUtc(string host) => SilenceUntilFor(host);
    // 2026.1213.2129-ftps-probe-dispatch: status reporting
    // keeps a just-expired silence visible for 1h. The
    // dashboard derives probe-due from silence_until
    // (arm+600s, probe at +120s); reporting 0 the moment
    // silence expired erased that window while
    // failures-hour still blocked dispatch — no probe
    // could ever be dispatched. Active-silence callers
    // keep using SilenceUntilFor/Utc (future only).
    public static DateTime? SilenceUntilForReport(params string?[] identities)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in identities)
        {
            var t = (id ?? "").Trim();
            if (t.Length == 0) continue;
            keys.Add(t); keys.Add("serial:" + t); keys.Add("name:" + t);
            keys.Add(CanonicalKey(t)); keys.Add(CanonicalKey("serial:" + t)); keys.Add(CanonicalKey("name:" + t));
        }
        DateTime? best = null;
        foreach (var kv in SilenceUntil)
            if ((keys.Contains(kv.Key) || keys.Contains(CanonicalKey(kv.Key))) && kv.Value > DateTime.UtcNow.AddHours(-1))
                if (best is null || kv.Value > best) best = kv.Value;
        return best;
    }
    // 2026.1213.0220: same key-aggregate read as FtpsHealth —
    // silence noted under serial:/name: must be visible to a
    // status push counting by IP (and vice versa).
    public static DateTime? SilenceUntilFor(params string?[] identities)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in identities)
        {
            var t = (id ?? "").Trim();
            if (t.Length == 0) continue;
            keys.Add(t); keys.Add("serial:" + t); keys.Add("name:" + t);
            keys.Add(CanonicalKey(t)); keys.Add(CanonicalKey("serial:" + t)); keys.Add(CanonicalKey("name:" + t));
        }
        DateTime? best = null;
        foreach (var kv in SilenceUntil)
            if ((keys.Contains(kv.Key) || keys.Contains(CanonicalKey(kv.Key))) && kv.Value > DateTime.UtcNow)
                if (best is null || kv.Value > best) best = kv.Value;
        return best;
    }
    public static TimeSpan MarkCongested(string host) => MarkCongested(host, null);
    public static TimeSpan MarkCongested(string host, string? reason)
    {
        host = CanonicalKey(host);
        FtpsHealth.NoteFailure(host);
        var level = CongestionLevel.AddOrUpdate(host, 1, (_, old) => Math.Min(old + 1, 4));
        var drain = CongestionDrainForLevel(level);
        if (Is421(reason))
        {
            drain = Silence421;
            var suntil = DateTime.UtcNow + Silence421;
            SilenceUntil.AddOrUpdate(host, suntil, (_, old) => old > suntil ? old : suntil); PersistSilence();
            Program.Log($"[FtpsPool] {host}: FTPS 421 too-many-connections — FULL SILENCE {Silence421.TotalMinutes:F0} min (no FTPS connect at all) until {SilenceUntil[host]:HH:mm:ss} UTC, then a single probe");
        }
        var until = DateTime.UtcNow + drain;
        DrainUntil.AddOrUpdate(host, until, (_, old) => old > until ? old : until);
        Program.Log($"[FtpsPool] {host}: congestion level {level} — draining {drain.TotalMinutes:F0} min; list/cache/status FTPS suppressed, single send probe after drain");
        return drain;
    }

    // POOL WAIT BOUND (2026.1212.1006): the queue wait itself
    // was unbounded — ops stacked behind a wedged session
    // until the caller's flat 15-min send token cancelled
    // them with no exact reason. Every acquire now waits at
    // most MaxWait (callers with a shorter token, e.g. the
    // 20 s cache check, still cancel sooner) and then fails
    // naming the holder op and how long it has held.
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(6);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Op, DateTime SinceUtc)> Holders =
        new(StringComparer.OrdinalIgnoreCase);

    public static async Task<IDisposable> AcquireAsync(string host, string op, CancellationToken ct, TimeSpan? budget = null)
    {
        host = CanonicalKey(host);
        // Silence BEFORE held re-entrancy: nested ops during
        // silence must not connect (2026.1212.1243 audit).
        if (SilenceUntilUtc(host) is { } sil)
        {
            // 2026.1213.2004-send-probe-start-verify: silence suppressed
            // the SEND upload itself for 10 min while dashboard shifted
            // the job between silenced printers — neither ever probed,
            // both idle. List/cache stay suppressed full window; a send
            // upload probes once 120s of silence elapsed (slot reaped
            // or not, the probe is the only way printing resumes; a
            // fresh 421 re-arms silence, bridge backoff bounds probes).
            var probeAt = sil - Silence421 + TimeSpan.FromSeconds(120);
            if (IsSendOp(op) && DateTime.UtcNow >= probeAt)
            {
                ClearSilence(host);
                // 2026.1213.2018-reslice-shift-ftps-probe: MarkCongested
                // armed DrainUntil for the same 10 min, so the probe
                // cleared silence then immediately drained/fail-fasted
                // to drain end — it never probed. Clear drain too.
                DrainUntil.TryRemove(host, out _);
                Program.Log($"[FtpsPool] {host}: send upload probing through 421 silence after 120s (drain cleared) — printing must resume, list ops stay suppressed");
            }
            else
                throw new FtpsSuppressedException(
                    $"FTPS {op} to {host} suppressed: 421 silence window, {(sil - DateTime.UtcNow).TotalSeconds:F0}s left — no FTPS connect at all so the printer can reap its single session; single probe after retry_at_utc={probeAt:yyyy-MM-ddTHH:mm:ssZ}");
        }
        if (Held.Value?.Contains(host) == true) return new Lease(null, host, false, Held.Value);
        ClearSilence(host);
        // 2026.1213.2200: ALL non-upload FTPS suppressed in
        // congestion drain — download/delete/timelapse/prune
        // used to proceed (only "list" was gated), stealing
        // the single slot ahead of the send probe.
        if (!IsSendOp(op) && CongestionActive(host, out var suppressFor))
            throw new FtpsSuppressedException($"FTPS {op} to {host} suppressed during congestion drain ({suppressFor.TotalSeconds:F0}s left); only the send probe runs after drain");
        var gate = Gates.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        var acquireStarted = DateTime.UtcNow;
        while (true)
        {
            // 2026.1212.1536: drain wait happens WITHOUT
            // holding the gate. If the drain outlasts the
            // caller's remaining budget, fail fast naming
            // drain-until + retry_at_utc (drain end) so the
            // send retry is scheduled at drain end instead
            // of holding the gate/token through the drain.
            if (DrainUntil.TryGetValue(host, out var drainUntil))
            {
                var drainWait = drainUntil - DateTime.UtcNow;
                if (drainWait > TimeSpan.Zero)
                {
                    var remaining = budget is { } bb ? bb - (DateTime.UtcNow - acquireStarted) : (TimeSpan?)null;
                    if (remaining is { } rem && drainWait >= rem)
                        throw new FtpsSuppressedException(
                            $"FTPS {op} to {host} deferred: drain until {drainUntil:yyyy-MM-ddTHH:mm:ssZ} ({drainWait.TotalSeconds:F0}s) exceeds remaining budget {rem.TotalSeconds:F0}s — retry_at_utc={drainUntil:yyyy-MM-ddTHH:mm:ssZ} drain_until_utc={drainUntil:yyyy-MM-ddTHH:mm:ssZ}; gate not held while draining");
                    Program.Log($"[FtpsPool] {host}: {op} draining {drainWait.TotalSeconds:F1}s for prior session to clear (gate not held)");
                    await Task.Delay(drainWait, ct);
                    continue;
                }
            }
            if (!await gate.WaitAsync(0, ct))
            {
                var holderNote = Holders.TryGetValue(host, out var h)
                    ? $"held by '{h.Op}' since {h.SinceUtc:HH:mm:ss} UTC" : "holder unknown";
                Program.Log($"[FtpsPool] {host}: {op} queued behind active FTPS session (single-connection pool, {holderNote})");
                // Pool wait draws from the caller's remaining
                // budget: min(MaxWait, remaining), never the
                // flat MaxWait past the operation deadline.
                var waitRemaining = budget is { } wb ? wb - (DateTime.UtcNow - acquireStarted) : MaxWait;
                if (waitRemaining <= TimeSpan.Zero)
                    throw new TimeoutException(
                        $"FTPS pool wait deadline exhausted: '{op}' to {host} queued behind active session ({holderNote}); operation budget spent waiting");
                var waitBound = waitRemaining < MaxWait ? waitRemaining : MaxWait;
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(waitBound);
                try { await gate.WaitAsync(waitCts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"FTPS pool wait timed out after {waitBound.TotalSeconds:F0}s (min of pool max-wait and remaining operation budget): '{op}' to {host} queued behind active session ({holderNote})");
                }
            }
            // A drain may have been armed while queued:
            // release and drain without holding the gate.
            if (DrainUntil.TryGetValue(host, out var drain2) && drain2 > DateTime.UtcNow)
            { gate.Release(); continue; }
            // Identity migration may have adopted a different
            // gate while queued: never run on a superseded
            // gate beside the canonical holder.
            if (!Gates.TryGetValue(host, out var currentGate) || !ReferenceEquals(currentGate, gate))
            { gate.Release(); gate = Gates.GetOrAdd(host, _ => new SemaphoreSlim(1, 1)); continue; }
            break;
        }
        Holders[host] = (op, DateTime.UtcNow);
        var prevHeld = Held.Value;
        Held.Value = prevHeld is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host }
            : new HashSet<string>(prevHeld, StringComparer.OrdinalIgnoreCase) { host };
        return new Lease(gate, host, true, prevHeld);
    }

    /// <summary>Drop-all & reset (2026.1212.1101): clear this
    /// host's pool lease/queue/drain state. The gate semaphore
    /// is REPLACED — waiters queued on the old gate are freed
    /// by their send-token cancellation (drop-all cancels
    /// first), and a late Lease.Dispose releases the OLD gate,
    /// never the new one. Drain is set to the reset drain so
    /// the printer reaps its single FTPS slot before the
    /// software redispatches (countdown shown dashboard-side).
    /// Congestion level is kept: a 421 host stays cautious.</summary>
    public static DateTime ResetHost(string host, TimeSpan drain)
    {
        host = CanonicalKey(host);
        // 2026.1212.1603-medium-audit-fixes: NEVER replace
        // the gate — a fresh semaphore beside the old one is
        // a second concurrent FTPS session to the same
        // printer while the old holder/waiters still run.
        // Keep the one gate; drain below bounds redispatch,
        // drop-all already cancelled the sends, and the old
        // holder releases this same gate when it unwinds.
        Gates.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        // 2026.1212.1135 ROOT CAUSE (Dec 12): reset overwrote
        // a longer congestion drain (up to 8 min at level 4)
        // with the 60s reset drain, so redispatch probed a
        // printer whose single FTPS slot had not reaped yet
        // and failed again (upload_failed / 421), then the
        // 900s recovery wait idled X2D. Reset must NEVER
        // shorten an active drain: keep the later of the
        // existing drain, reset drain, and congestion-level
        // drain. Single send probe runs after that drain
        // (AcquireAsync waits it out; list ops suppressed).
        var until = DateTime.UtcNow + drain;
        if (CongestionLevel.TryGetValue(host, out var level) && level > 0)
        {
            var congestionUntil = DateTime.UtcNow + CongestionDrainForLevel(level);
            if (congestionUntil > until) until = congestionUntil;
        }
        if (SilenceUntilUtc(host) is { } sil2 && sil2 > until) until = sil2;
        DrainUntil.AddOrUpdate(host, until, (_, old) => old > until ? old : until);
        until = DrainUntil[host];
        Program.Log($"[FtpsPool] {host}: drop-all reset — pool lease/queue cleared, draining {(until - DateTime.UtcNow).TotalSeconds:F0}s before redispatch (never shortened below congestion drain)");
        return until;
    }

    public static DateTime? DrainUntilUtc(string host) =>
        DrainUntil.TryGetValue(CanonicalKey(host), out var u) && u > DateTime.UtcNow ? u : null;

    public sealed class LeaseHandle : IDisposable { private readonly IDisposable _inner; internal LeaseHandle(IDisposable inner)=>_inner=inner; public void Dispose()=>_inner.Dispose(); }
    public static async Task<LeaseHandle> AcquireHandleAsync(string host,string op,CancellationToken ct,TimeSpan? budget=null)=>new((Lease)await AcquireAsync(host,op,ct,budget));
    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _gate; private readonly string _host; private readonly bool _owned;
        private readonly HashSet<string>? _prevHeld;
        public Lease(SemaphoreSlim? gate, string host, bool owned, HashSet<string>? prevHeld)
        { _gate = gate; _host = host; _owned = owned; _prevHeld = prevHeld; }
        public void Dispose()
        {
            if (!_owned || _gate is null) return;
            Holders.TryRemove(_host, out _);
            var until = DateTime.UtcNow + Drain;
            DrainUntil.AddOrUpdate(_host, until, (_, old) => old > until ? old : until);
            Held.Value = _prevHeld;
            _gate.Release(); _gate = null;
        }
    }
}

/// <summary>Minimal implicit-FTPS uploader (TLS from the first byte,
/// port 990). Built on SslStream so the bridge needs no extra FTP
/// dependency. FTPS LADDER, SECOND RUNG (2026.1204.1800-ftps-fix):
/// the curl rung is tried first; this rung runs when curl fails or
/// is missing. The Nov 3 defects are fixed here: PBSZ 0 + PROT P
/// are negotiated after login, the data channel's TLS handshake
/// runs immediately on connect (before STOR/LIST), and files are
/// streamed in 64 KiB chunks instead of one giant write. A refusal
/// surfaces as an error here and fails the job honestly; it is
/// never hidden or retried as a fake success.</summary>
internal static class ImplicitFtps
{
    private const int ConnectTimeoutSeconds = 10;
    private const int ChunkBytes = 64 * 1024;
    // A TLS handshake against a printer (or a stub) that never
    // answers must fail fast, not hang the job: the harness stub
    // proved a stalled handshake can block ~10 minutes per
    // attempt before the connection resets, because the
    // 4-argument AuthenticateAsClientAsync overload takes no
    // CancellationToken at all. 30 s bounds it; the caller's
    // step-named catch turns the timeout into a clean error.
    private const int TlsHandshakeTimeoutSeconds = 30;
    // 2026.1212.1412-ftps-explicit-curl-shift: the DATA-channel
    // handshake gets 15 s, not 30. On a LAN a handshake the
    // server will accept completes in milliseconds; the
    // session-reuse refusal shape is a stall (live attempt 52
    // burned the full 30 s), so 15 s is still orders of
    // magnitude beyond LAN RTT while halving the time to the
    // PROT C plain-data fallback below. Control stays 30 s
    // (a booting printer may answer slowly there).
    private const int DataTlsHandshakeTimeoutSeconds = 15;
    // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a control
    // reply that never arrives used to hang forever — the
    // Dec 7 wedge stalled on a server silent after login, and
    // the data-transfer loops awaited on the shutdown token
    // only, so a printer that stops reading mid-upload held
    // the poll loop (and the health tick) until the watchdog
    // killed the bridge. Every control reply is now bounded
    // (60 s), and every upload/list carries a TOTAL budget
    // (240 s / 180 s) enforced by a linked token, so a silent
    // or stalled printer fails with a named stage instead of
    // wedging the bridge. The harness overrides the budget
    // (totalBudgetOverride) to prove the bound quickly.
    private const int ReplyTimeoutSeconds = 60;
    private const int UploadTotalBudgetSeconds = 240;
    private const int ListTotalBudgetSeconds = 180;

    // IPv4-ONLY sockets (2026.1204.1800-ftps-fix): `new TcpClient()`
    // opens a dual-mode IPv6 socket, and connecting it to an IPv4
    // address goes through an IPv4-mapped IPv6 address — which the
    // VM's loopback RSTs outright (harness 37/45, Dec 5 rerun: the
    // client's connection never reached the stub's accept queue, no
    // "accepted" log lines while the client stalled). Printers are
    // IPv4-only on the LAN, so pin the socket to InterNetwork.
    // On the shop PC (Windows) dual-mode works, so this changes
    // nothing there — it only stops the mapped-address path.
    private static TcpClient NewIpv4TcpClient() => new(AddressFamily.InterNetwork);

    private static async Task AuthenticateAsClientWithTimeoutAsync(SslStream stream, string host, CancellationToken ct,
        int timeoutSeconds = TlsHandshakeTimeoutSeconds)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the handshake's own 30 s
        // timeout surfaces as a TimeoutException (not the
        // bare OperationCanceledException the token throws),
        // so a stalled handshake names itself instead of
        // being misread as the total-budget timeout by the
        // caller's cancellation catch. A cancelled caller
        // token still propagates as OperationCanceledException.
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12,
                // NOTE: no RemoteCertificateValidationCallback here.
                // Every SslStream passed to this helper is already
                // constructed with an accept-any-cert callback, and
                // .NET throws InvalidOperationException if the option
                // is set on top of a constructor callback.
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"FTPS TLS handshake timed out after {timeoutSeconds}s");
        }
    }
    public static async Task<(bool Ok, string Reason)> UploadAsync(
        string host, int port, string user, string password,
        string localPath, string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        long bytes = 0; try { bytes = new FileInfo(localPath).Length; } catch { }
        var budget = totalBudgetOverride ?? UploadBudget.ForBytes(bytes);
        var started = DateTime.UtcNow;
        using var lease = await FtpsPool.AcquireAsync(host, "built-in upload", ct, budget);
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.Zero)
            return (false, $"FTPS upload via built-in uploader deadline exhausted waiting for the FTPS pool ({budget.TotalSeconds:F0}s file-sized budget)");
        var r = await UploadCoreAsync(host, port, user, password, localPath, remotePath, ct, remaining);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    // 2026.1212.1412-ftps-explicit-curl-shift PROT C FALLBACK:
    // Bambu requires TLS session reuse on the data channel;
    // SslStream cannot reuse the control session, so the PROT P
    // data handshake stalls/refuses (Nov 3, live attempt 52).
    // Plain data under PROT C has no data TLS session at all,
    // so there is nothing to reuse — control channel stays TLS
    // (credentials + commands encrypted), data is the print
    // file on the LAN only. One fresh-session retry, only when
    // the PROT P attempt failed AT the data handshake stage;
    // a PROT C refusal returns the printer's exact reply.
    private static bool IsDataTlsHandshakeFailure(string reason) =>
        reason.Contains("at data-channel TLS handshake", StringComparison.Ordinal);

    private static async Task<(bool Ok, string Reason)> UploadCoreAsync(
        string host, int port, string user, string password,
        string localPath, string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        var started = DateTime.UtcNow;
        long fileBytes = 0;
        try { fileBytes = new FileInfo(localPath).Length; } catch { /* floor budget */ }
        var budget = totalBudgetOverride ?? UploadBudget.ForBytes(fileBytes);
        var first = await UploadAttemptAsync(host, port, user, password, localPath, remotePath, ct,
            plainData: false, CurlFtps.TransferRungTimeout(budget, fileBytes));
        if (first.Ok || !IsDataTlsHandshakeFailure(first.Reason) || FtpsPool.Is421(first.Reason)) return first; // 2026.1213.2200: no second session into 421
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.FromSeconds(5))
            return (false, first.Reason + "; PROT C plain-data fallback not tried: upload budget exhausted");
        Program.Log($"[ImplicitFtps] {host}: PROT P data-channel TLS handshake failed ({CurlFtps.OneLine(first.Reason)}) — retrying once on a fresh session with PROT C plain data (control stays TLS, LAN only; bypasses data-channel session-reuse requirement)");
        await Task.Delay(TimeSpan.FromSeconds(2), ct); // let printer reap its single FTPS slot
        remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.Zero)
            return (false, first.Reason + "; PROT C plain-data fallback not tried: upload budget exhausted during drain");
        var second = await UploadAttemptAsync(host, port, user, password, localPath, remotePath, ct,
            plainData: true, remaining);
        if (second.Ok)
        {
            Program.Log($"[ImplicitFtps] {host}: upload succeeded via PROT C plain-data fallback");
            return second;
        }
        return (false, $"{first.Reason}; PROT C plain-data fallback: {second.Reason}");
    }

    private static async Task<(bool Ok, string Reason)> UploadAttemptAsync(
        string host, int port, string user, string password,
        string localPath, string remotePath, CancellationToken ct,
        bool plainData, TimeSpan? totalBudgetOverride = null)
    {
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the whole upload — login,
        // PASV, data connect, handshake, STOR, transfer,
        // completion — runs under ONE total budget (240 s
        // by default). The budget token replaces the
        // caller's token inside this method (callerCt keeps
        // the original, so the cancellation catch below can
        // tell a real shutdown from a budget expiry). A
        // budget expiry returns a timeout reason naming the
        // stage; a shutdown still propagates.
        var callerCt = ct;
        long fileBytes = 0;
        try { fileBytes = new FileInfo(localPath).Length; } catch { /* floor budget */ }
        // FILE-SIZED BUDGET (2026.1212.1006): flat 240 s
        // cancelled large plates mid-transfer and let small
        // stalled files burn the whole send token silently.
        var budget = totalBudgetOverride ?? UploadBudget.ForBytes(fileBytes);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);
        ct = budgetCts.Token;
        var stage = "login";
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking):
        // the login runs BEFORE the try below, so a budget
        // expiry mid-login needs its own cancellation catch
        // here — otherwise it escapes as an unhandled
        // OperationCanceledException (the harness proved it:
        // a server silent after login faulted the whole run).
        // A shutdown still propagates; a budget expiry
        // returns a timeout naming the login stage.
        SslStream? controlStream = null;
        string loginReason = "";
        try
        {
            (controlStream, loginReason) = await ConnectAndLoginAsync(host, port, user, password, ct, plainData);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, $"FTPS upload via built-in uploader timed out after {budget.TotalSeconds:F0}s at login");
        }
        if (controlStream is null) return (false, loginReason);
        using var _ = controlStream;
        // QUEUE-CLEARING (2026.1206.1803, item B7): the
        // post-login stage, so a built-in failure names WHERE
        // it failed instead of collapsing every post-login
        // fault into one generic message. Until this build the
        // catch below said only "FTPS upload via built-in
        // uploader failed (Type: message)" — a data-channel
        // TLS failure, a PASV failure, and a STOR refusal all
        // read the same, and the diagnosis had to guess the
        // stage. The login stages are already named inside
        // ConnectAndLoginAsync; these are the steps after it.
        try
        {
            stage = "TYPE I";
            await SendAsync(controlStream, "TYPE I", ct);
            await ReadReplyAsync(controlStream, ct);
            stage = "PASV";
            await SendAsync(controlStream, "PASV", ct);
            var pasv = await ReadReplyAsync(controlStream, ct);
            var (dataHost, dataPort) = ParsePasv(pasv);
            if (dataPort == 0)
                return (false, $"FTPS passive-mode reply not understood: {pasv.Trim()}");

            stage = "data-channel TCP connect";
            using var data = NewIpv4TcpClient();
            await ConnectWithTimeoutAsync(data, dataHost, dataPort, ct);
            Stream dataStream;
            if (plainData)
            {
                // PROT C: plain data channel, no TLS session to
                // reuse. Control channel remains TLS.
                dataStream = data.GetStream();
            }
            else
            {
                var ssl = new SslStream(data.GetStream(), leaveInnerStreamOpen: false,
                    (sender, cert, chain, errors) => true);
                // Implicit FTPS: the data channel is TLS from the
                // first byte, so its handshake runs immediately on
                // connect — before STOR. (The old code sent STOR
                // first, racing the server's data-channel wait.)
                stage = "data-channel TLS handshake";
                await AuthenticateAsClientWithTimeoutAsync(ssl, host, ct, DataTlsHandshakeTimeoutSeconds);
                dataStream = ssl;
            }
            using var _dataStream = dataStream;
            stage = "STOR";
            await SendAsync(controlStream, $"STOR {remotePath}", ct);
            // STOR REPLY (2026.1212.1006): read the preliminary
            // reply before streaming. A refusal (4xx/5xx) used
            // to surface only as a blocked write minutes later;
            // now it fails exact and immediate. No reply in
            // 5 s = stream anyway (some firmware sends 150
            // only once data flows; the completion reader
            // skips a late 1xx).
            var storPrelim = await ReadReplyAvailableAsync(controlStream, TimeSpan.FromSeconds(5), ct);
            if (storPrelim is not null && storPrelim.Length > 0 && (storPrelim[0] == '4' || storPrelim[0] == '5'))
                return (false, $"FTPS STOR refused by the printer: {storPrelim.Trim()}");
            // Stream in 64 KiB chunks with PROGRESS + STALL
            // ABORT (2026.1212.1006): log bytes/rate every 5 s;
            // a chunk write that does not complete within
            // StallAfter (60 s, no bytes moving) aborts the
            // session — sockets disposed, pool lease freed by
            // the caller — with the exact byte count, instead
            // of hanging to the send token with no signal.
            stage = "data transfer";
            await using var file = File.OpenRead(localPath);
            var buf = new byte[ChunkBytes];
            long sent = 0;
            var transferStarted = DateTime.UtcNow;
            var lastProgressLog = DateTime.UtcNow;
            Program.Log($"[ImplicitFtps] {host}: uploading {fileBytes} bytes to {remotePath} (budget {budget.TotalSeconds:F0}s, stall abort {UploadBudget.StallAfter.TotalSeconds:F0}s)");
            int n;
            while ((n = await file.ReadAsync(buf, ct)) > 0)
            {
                var writeTask = dataStream.WriteAsync(buf.AsMemory(0, n), ct).AsTask();
                var winner = await Task.WhenAny(writeTask, Task.Delay(UploadBudget.StallAfter, ct));
                if (winner != writeTask)
                {
                    ct.ThrowIfCancellationRequested();
                    writeTask.ContinueWith(t => { var ignored = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    try { data.Dispose(); } catch { /* aborting */ }
                    return (false, $"FTPS upload stalled: no bytes moved for {UploadBudget.StallAfter.TotalSeconds:F0}s at {sent}/{fileBytes} bytes to {host} — session aborted, drain and retry");
                }
                await writeTask;
                sent += n;
                if (DateTime.UtcNow - lastProgressLog >= TimeSpan.FromSeconds(5))
                {
                    lastProgressLog = DateTime.UtcNow;
                    var secs = Math.Max(0.1, (DateTime.UtcNow - transferStarted).TotalSeconds);
                    Program.Log($"[ImplicitFtps] {host}: upload progress {sent}/{fileBytes} bytes ({(fileBytes > 0 ? sent * 100 / fileBytes : 100)}%, {sent / secs / 1024:F0} KiB/s)");
                }
            }
            await dataStream.FlushAsync(ct);
            Program.Log($"[ImplicitFtps] {host}: upload sent {sent}/{fileBytes} bytes in {(DateTime.UtcNow - transferStarted).TotalSeconds:F1}s, awaiting completion reply");
            await CloseDataStreamBoundedAsync(dataStream);
            data.Dispose();
            stage = "upload completion reply";
            var (storOk, storReply) = await ReadCompletionAsync(controlStream, ct);
            if (!storOk)
                return (false, $"FTPS upload not confirmed by the printer: {storReply.Trim()}");
            return (true, "");
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a cancelled caller token is
        // a real shutdown — it propagates, never a reason.
        // A budget expiry returns a timeout naming the
        // stage, so the poll loop (and the health tick) keep
        // moving instead of wedging on a silent printer.
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, $"FTPS upload via built-in uploader timed out after {budget.TotalSeconds:F0}s at {stage}");
        }
        catch (Exception ex)
        {
            return (false, $"FTPS upload via built-in uploader failed at {stage} ({ex.GetType().Name}: {ex.Message})");
        }
        finally { await QuitGracefullyAsync(controlStream); }
    }

    /// <summary>FTPS directory listing via the built-in uploader
    /// (2026.1204.1800-ftps-fix): the second rung of the list
    /// ladder in CurlFtps.ListAsync. Same login + PBSZ/PROT +
    /// PASV shape as UploadAsync; reads the listing bytes off
    /// the data channel, then the control completion reply.
    /// Returns the same FtpEntry shape as the curl list, so
    /// callers cannot tell which rung served them.</summary>
    public static async Task<(bool Ok, List<CurlFtps.FtpEntry> Entries, string Reason)> ListAsync(
        string host, int port, string user, string password, string path, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        FtpsPool.LeaseHandle lease;
        try { lease = await FtpsPool.AcquireHandleAsync(host, "built-in list", ct, totalBudgetOverride ?? TimeSpan.FromSeconds(ListTotalBudgetSeconds)); }
        catch (FtpsPool.FtpsSuppressedException ex) { return (false, new List<CurlFtps.FtpEntry>(), ex.Message); }
        using var _lease = lease;
        var r = await ListCoreAsync(host, port, user, password, path, ct, totalBudgetOverride);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    private static async Task<(bool Ok, List<CurlFtps.FtpEntry> Entries, string Reason)> ListCoreAsync(
        string host, int port, string user, string password, string path, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        // PROT C fallback, same shape as UploadCoreAsync.
        var started = DateTime.UtcNow;
        var budget = totalBudgetOverride ?? TimeSpan.FromSeconds(ListTotalBudgetSeconds);
        var first = await ListAttemptAsync(host, port, user, password, path, ct,
            plainData: false, totalBudgetOverride);
        if (first.Ok || !IsDataTlsHandshakeFailure(first.Reason) || FtpsPool.Is421(first.Reason)) return first; // 2026.1213.2200: no second session into 421
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.FromSeconds(5))
            return (false, first.Entries, first.Reason + "; PROT C plain-data fallback not tried: listing budget exhausted");
        Program.Log($"[ImplicitFtps] {host}: PROT P data-channel TLS handshake failed on list ({CurlFtps.OneLine(first.Reason)}) — retrying once with PROT C plain data (control stays TLS, LAN only)");
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        var second = await ListAttemptAsync(host, port, user, password, path, ct,
            plainData: true, remaining);
        if (second.Ok) return second;
        return (false, second.Entries, $"{first.Reason}; PROT C plain-data fallback: {second.Reason}");
    }

    private static async Task<(bool Ok, List<CurlFtps.FtpEntry> Entries, string Reason)> ListAttemptAsync(
        string host, int port, string user, string password, string path, CancellationToken ct,
        bool plainData, TimeSpan? totalBudgetOverride = null)
    {
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): same total budget as the
        // upload (180 s by default) — see UploadAsync.
        var callerCt = ct;
        var budget = totalBudgetOverride ?? TimeSpan.FromSeconds(ListTotalBudgetSeconds);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);
        ct = budgetCts.Token;
        var stage = "login";
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking):
        // same pre-try login-cancellation catch as UploadAsync
        // — a budget expiry mid-login must return a timeout,
        // never escape as an unhandled OperationCanceledException.
        SslStream? controlStream = null;
        string loginReason = "";
        try
        {
            (controlStream, loginReason) = await ConnectAndLoginAsync(host, port, user, password, ct, plainData);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, new List<CurlFtps.FtpEntry>(), $"FTPS listing via built-in uploader timed out after {budget.TotalSeconds:F0}s at login");
        }
        if (controlStream is null) return (false, new List<CurlFtps.FtpEntry>(), loginReason);
        using var _ = controlStream;
        try
        {
            stage = "TYPE A";
            await SendAsync(controlStream, "TYPE A", ct);
            await ReadReplyAsync(controlStream, ct);
            stage = "PASV";
            await SendAsync(controlStream, "PASV", ct);
            var pasv = await ReadReplyAsync(controlStream, ct);
            var (dataHost, dataPort) = ParsePasv(pasv);
            if (dataPort == 0)
                return (false, new List<CurlFtps.FtpEntry>(), $"FTPS passive-mode reply not understood: {pasv.Trim()}");

            stage = "data-channel TCP connect";
            using var data = NewIpv4TcpClient();
            await ConnectWithTimeoutAsync(data, dataHost, dataPort, ct);
            Stream dataStream;
            if (plainData)
            {
                dataStream = data.GetStream();
            }
            else
            {
                var ssl = new SslStream(data.GetStream(), leaveInnerStreamOpen: false,
                    (sender, cert, chain, errors) => true);
                stage = "data-channel TLS handshake";
                await AuthenticateAsClientWithTimeoutAsync(ssl, host, ct, DataTlsHandshakeTimeoutSeconds);
                dataStream = ssl;
            }
            using var _dataStream = dataStream;
            stage = "LIST";
            await SendAsync(controlStream, $"LIST {path}", ct);
            stage = "data transfer";
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while (true)
            {
                var readTask = dataStream.ReadAsync(buf, ct).AsTask();
                var winner = await Task.WhenAny(readTask, Task.Delay(UploadBudget.StallAfter, ct));
                if (winner != readTask)
                {
                    ct.ThrowIfCancellationRequested();
                    readTask.ContinueWith(t => { var ignored = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    try { data.Dispose(); } catch { /* aborting */ }
                    return (false, new List<CurlFtps.FtpEntry>(),
                        $"FTPS listing stalled: no bytes for {UploadBudget.StallAfter.TotalSeconds:F0}s from {host} — session aborted");
                }
                n = await readTask;
                if (n == 0) break;
                await ms.WriteAsync(buf.AsMemory(0, n), ct);
            }
            await CloseDataStreamBoundedAsync(dataStream);
            data.Dispose();
            stage = "listing completion reply";
            var (listOk, listReply) = await ReadCompletionAsync(controlStream, ct);
            if (!listOk)
                return (false, new List<CurlFtps.FtpEntry>(), $"FTPS listing not confirmed by the printer: {listReply.Trim()}");
            var entries = new List<CurlFtps.FtpEntry>();
            foreach (var raw in Encoding.UTF8.GetString(ms.ToArray()).Split('\n'))
            {
                var entry = CurlFtps.ParseListLine(raw);
                if (entry is not null) entries.Add(entry);
            }
            return (true, entries, "");
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): shutdown propagates; a
        // budget expiry returns a timeout naming the stage.
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, new List<CurlFtps.FtpEntry>(), $"FTPS listing via built-in uploader timed out after {budget.TotalSeconds:F0}s at {stage}");
        }
        catch (Exception ex)
        {
            return (false, new List<CurlFtps.FtpEntry>(), $"FTPS listing via built-in uploader failed at {stage} ({ex.GetType().Name}: {ex.Message})");
        }
        finally { await QuitGracefullyAsync(controlStream); }
    }


    private static async Task CloseDataStreamBoundedAsync(Stream stream)
    {
        if (stream is SslStream ssl)
        {
            try { await ssl.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
        }
        try { stream.Dispose(); } catch { /* best effort */ }
    }

    // Graceful session teardown: QUIT + TLS close_notify so the
    // printer frees its single FTPS slot immediately instead of
    // holding it until timeout (too-many-connections source).
    private static async Task QuitGracefullyAsync(SslStream? stream)
    {
        if (stream is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(stream, "QUIT", cts.Token);
            try { await ReadReplyAsync(stream, cts.Token); } catch { /* closing anyway */ }
            // BOUNDED TEARDOWN (2026.1212.1006): ShutdownAsync
            // with no timeout can hang forever waiting for the
            // peer's close_notify — holding the FtpsPool lease
            // and queueing every later op behind a dead
            // session (Dec 12 second relaunch shape). 2 s max,
            // then dispose closes the socket regardless.
            try { await stream.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
        }
        catch { /* best effort — dispose closes socket */ }
    }

    // FTPS LADDER SHARED LOGIN (2026.1204.1800-ftps-fix): open the
    // control connection, TLS it, log in, and negotiate PBSZ/PROT.
    // The PBSZ/PROT step is the Nov 3 fix: the built-in uploader
    // used to send neither, and Bambu printers on current firmware
    // refuse a data transfer without them (BUILD-NOTE.md: proven
    // live Nov 3 — fresh data session + no PBSZ/PROT refused;
    // size, folder, and credentials all ruled out). On success the
    // caller owns the returned stream (disposing it closes the
    // TCP connection); on failure the stream is already disposed
    // and the reason names the step that failed.
    private static async Task<(SslStream? Stream, string Reason)> ConnectAndLoginAsync(
        string host, int port, string user, string password, CancellationToken ct,
        bool plainData = false)
    {
        var tcp = NewIpv4TcpClient();
        try
        {
            await ConnectWithTimeoutAsync(tcp, host, port, ct);
            // FTPS HANDSHAKE (2026.1206.2307-ftps-handshake):
            // the printers' 990 server sends a plaintext
            // greeting before TLS. Probe for it BEFORE the
            // TLS handshake: a pure-implicit server sends
            // nothing and is untouched; a greeting-first
            // server gets its greeting consumed + AUTH TLS,
            // so the handshake starts clean.
            var (transport, greetingConsumed, greetingNote) = await PrepareControlTransportAsync(tcp, ct);
            var stream = new SslStream(transport, leaveInnerStreamOpen: false,
                (sender, cert, chain, errors) => true);
            try
            {
                await AuthenticateAsClientWithTimeoutAsync(stream, host, ct);
            }
            // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a cancelled token
            // (budget or shutdown) is NOT a handshake
            // failure — it propagates so the caller's
            // cancellation catch names the budget or lets
            // the shutdown through. A TimeoutException
            // (the handshake's own 30 s) still converts
            // to a reason below.
            catch (OperationCanceledException)
            {
                stream.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                stream.Dispose();
                var greetingTail = greetingNote is null ? "" : $"; {greetingNote}";
                return (null, $"FTPS control-channel TLS to {host}:{port} failed ({ex.GetType().Name}: {ex.Message}){greetingTail}");
            }
            if (greetingConsumed)
            {
                // The plaintext greeting was already consumed
                // pre-TLS, so there is no greeting to read
                // here — but some servers re-greet after TLS.
                // Drain one line if it arrives promptly; a
                // stale re-greeting left in the stream would
                // be read as the USER reply and break the
                // login below (the PASS check would see
                // "331" instead of "230"). Nothing arriving
                // in 500 ms means no re-greeting; proceed.
                var extra = await ReadReplyAvailableAsync(stream, TimeSpan.FromMilliseconds(PostTlsGreetingDrainMilliseconds), ct);
                if (extra is not null)
                    Program.Log($"[ImplicitFtps] Post-TLS greeting drained ('{extra.Trim()}')");
            }
            else
            {
                await ReadReplyAsync(stream, ct); // greeting
            }
            await SendAsync(stream, $"USER {user}", ct);
            await ReadReplyAsync(stream, ct);
            await SendAsync(stream, $"PASS {password}", ct);
            var passReply = await ReadReplyAsync(stream, ct);
            if (!passReply.StartsWith("230"))
            {
                stream.Dispose();
                return (null, $"FTPS login rejected by the printer: {passReply.Trim()}");
            }
            await SendAsync(stream, "PBSZ 0", ct);
            var pbsz = await ReadReplyAsync(stream, ct);
            if (!pbsz.StartsWith("200"))
            {
                stream.Dispose();
                return (null, $"FTPS PBSZ rejected by the printer: {pbsz.Trim()}");
            }
            await SendAsync(stream, plainData ? "PROT C" : "PROT P", ct);
            var prot = await ReadReplyAsync(stream, ct);
            if (!prot.StartsWith("200"))
            {
                stream.Dispose();
                return (null, plainData
                    ? $"FTPS PROT C refused by the printer: {prot.Trim()}"
                    : $"FTPS PROT rejected by the printer: {prot.Trim()}");
            }
            return (stream, "");
        }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): same as the handshake
        // catch above — a cancelled token propagates.
        catch (OperationCanceledException)
        {
            tcp.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            return (null, $"FTPS control connect to {host}:{port} failed: {ex.Message}");
        }
    }

    // FTPS HANDSHAKE (2026.1206.2307-ftps-handshake): the
    // greeting probe. A pure-implicit server sends nothing
    // before TLS; the printers' 990 server sends a plaintext
    // "220 ..." greeting first. Read ONE byte with a short
    // timeout: nothing in 1 s means pure-implicit (a
    // greeting, sent at accept time on a LAN, arrives in
    // milliseconds when it exists). A 0x16 byte is already
    // a TLS record — replay it untouched. Printable ASCII
    // is the greeting: consume its lines, send AUTH TLS,
    // then TLS. A timeout here costs the pure-implicit path
    // 1 s per control connection and changes nothing else
    // about it.
    private const int GreetingProbeTimeoutSeconds = 3;
    private const int GreetingByteTimeoutSeconds = 5;
    private const int PostTlsGreetingDrainMilliseconds = 500;

    private static async Task<(Stream Transport, bool GreetingConsumed, string? Note)> PrepareControlTransportAsync(
        TcpClient tcp, CancellationToken ct)
    {
        var raw = tcp.GetStream();
        var first = await ReadByteWithTimeoutAsync(raw, TimeSpan.FromSeconds(GreetingProbeTimeoutSeconds), ct);
        if (first is null) return (raw, false, null);
        if (first.Value == 0x16 || first.Value < 0x20 || first.Value > 0x7E)
        {
            // Already TLS bytes (or an alert): replay the byte
            // into the TLS handshake, untouched.
            return (new PrefixedStream(raw, new[] { first.Value }), false, null);
        }
        // Plaintext greeting: consume its lines. Multi-line
        // FTP replies continue while a line starts with
        // "220-"; the final line is "220 ".
        var prefix = new List<byte> { first.Value };
        var lines = new List<string>();
        string? line;
        do
        {
            line = await ReadRawLineAsync(raw, prefix, ct);
            if (line is not null) lines.Add(line);
        }
        while (line is not null && line.StartsWith("220-", StringComparison.Ordinal));
        var greeting = lines.Count == 0 ? "(unreadable greeting)" : string.Join(" | ", lines);
        // Explicit FTPS: ask for TLS. A "234" means the
        // server does AUTH TLS; anything else means it sent
        // the greeting but wants a raw ClientHello next
        // (greeting-then-implicit) — try TLS anyway, the
        // greeting bytes are already consumed so the
        // handshake now starts clean either way. But first
        // try the legacy spelling: real curl sends AUTH SSL,
        // not AUTH TLS (probed: curl 8.5.0, with and without
        // the tlsv1.2 pin), so a server that only knows the
        // legacy spelling refuses AUTH TLS and accepts
        // AUTH SSL — the second attempt covers it.
        string note;
        if (greeting.StartsWith("421", StringComparison.Ordinal))
            throw new IOException($"FTPS greeting refused (421 congestion): {greeting}");
        try
        {
            var authReply = await SendAuthAsync(raw, prefix, "AUTH TLS", ct);
            if (authReply is not null && authReply.StartsWith("234"))
            {
                note = $"plaintext greeting consumed ('{greeting}'), AUTH TLS accepted ('{authReply.Trim()}')";
            }
            else if (authReply is not null && authReply.StartsWith("500"))
            {
                var sslReply = await SendAuthAsync(raw, prefix, "AUTH SSL", ct);
                if (sslReply is null || !sslReply.StartsWith("234"))
                    throw new IOException($"FTPS AUTH refused: AUTH TLS '{authReply.Trim()}', AUTH SSL '{(sslReply ?? "(no reply)").Trim()}'");
                note = $"plaintext greeting consumed ('{greeting}'), AUTH TLS unknown-command, AUTH SSL accepted ('{sslReply.Trim()}')";
            }
            else
                throw new IOException($"FTPS AUTH TLS refused ('{(authReply ?? "(no reply)").Trim()}') after greeting '{greeting}'");
        }
        catch (IOException) { throw; }
        catch (Exception ex)
        {
            throw new IOException($"FTPS AUTH TLS send/read failed after greeting '{greeting}' ({ex.GetType().Name}: {ex.Message})", ex);
        }
        Program.Log($"[ImplicitFtps] {note}");
        return (raw, true, note);
    }

    // Sends one AUTH command on the raw (pre-TLS) stream and
    // reads its reply line; null when no reply arrives.
    private static async Task<string?> SendAuthAsync(NetworkStream raw, List<byte> prefix, string command, CancellationToken ct)
    {
        var authBytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await raw.WriteAsync(authBytes, ct);
        await raw.FlushAsync(ct);
        return await ReadRawLineAsync(raw, prefix, ct);
    }

    // Reads one CRLF-terminated ASCII line from the raw
    // (pre-TLS) stream, draining `prefix` first (bytes
    // already read by the probe). Returns null when the
    // stream closes or no byte arrives within the per-byte
    // timeout before any byte of the line; a partial line
    // is returned as-is when the timeout hits mid-line.
    private static async Task<string?> ReadRawLineAsync(NetworkStream stream, List<byte> prefix, CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            byte b;
            if (prefix.Count > 0)
            {
                b = prefix[0];
                prefix.RemoveAt(0);
            }
            else
            {
                var got = await ReadByteWithTimeoutAsync(stream, TimeSpan.FromSeconds(GreetingByteTimeoutSeconds), ct);
                if (got is null) return sb.Length == 0 ? null : sb.ToString();
                b = got.Value;
            }
            if (b == (byte)'\n') break;
            if (b != (byte)'\r') sb.Append((char)b);
        }
        return sb.ToString();
    }

    private static async Task<byte?> ReadByteWithTimeoutAsync(NetworkStream stream, TimeSpan timeout, CancellationToken ct)
    {
        var buf = new byte[1];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var n = await stream.ReadAsync(buf, timeoutCts.Token);
            return n == 0 ? null : buf[0];
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    // Reads one control reply line if it arrives within
    // `wait`; null when nothing arrives in time (no bytes
    // consumed). Once the first byte arrives the line is
    // read to completion under the caller's token — the
    // server is mid-send, so it completes. Used only for
    // the post-TLS greeting drain.
    private static async Task<string?> ReadReplyAvailableAsync(SslStream stream, TimeSpan wait, CancellationToken ct)
    {
        var buf = new byte[1];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(wait);
        byte first;
        try
        {
            var n = await stream.ReadAsync(buf, timeoutCts.Token);
            if (n == 0) return null;
            first = buf[0];
        }
        catch (OperationCanceledException) { return null; }
        var sb = new StringBuilder();
        sb.Append((char)first);
        if (first == (byte)'\n') return sb.ToString();
        while (true)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n == 0) break;
            sb.Append((char)buf[0]);
            if (sb.ToString().EndsWith("\n")) break;
        }
        return sb.ToString();
    }

    // A stream that serves buffered prefix bytes first,
    // then the inner stream — so a TLS byte the probe
    // already read is replayed into the SslStream
    // handshake instead of being lost. Disposing it
    // disposes the inner stream (the TCP connection).
    private sealed class PrefixedStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _prefix;
        private int _pos;

        public PrefixedStream(Stream inner, byte[] prefix)
        {
            _inner = inner;
            _prefix = prefix;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(count, _prefix.Length - _pos);
                Array.Copy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(buffer.Length, _prefix.Length - _pos);
                _prefix.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            return await _inner.ReadAsync(buffer, ct);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(count, _prefix.Length - _pos);
                Array.Copy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return await _inner.ReadAsync(buffer, offset, count, ct);
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => _inner.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => _inner.WriteAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // Bounded TCP connect (10 s): a dead printer must fail fast,
    // never hang a self-test or an upload on the OS default.
    private static async Task ConnectWithTimeoutAsync(TcpClient tcp, string host, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ConnectTimeoutSeconds));
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the connect's own 10 s
        // timeout used to surface as a bare
        // OperationCanceledException — which the live
        // built-in list read as a cancellation and the
        // caller's catch could not tell from a shutdown.
        // It now names itself; a cancelled caller token
        // still propagates as OperationCanceledException.
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"TCP connect to {host}:{port} timed out after {ConnectTimeoutSeconds}s");
        }
    }

    private static async Task<string> ReadReplyAsync(SslStream stream, CancellationToken ct)
    {
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a control reply that
        // never arrives used to hang forever — the Dec 7
        // wedge stalled on a server silent after login.
        // Each reply is now bounded (60 s) and a stalled
        // reply names itself; a cancelled caller token
        // still propagates as OperationCanceledException.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ReplyTimeoutSeconds));
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (true)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buf, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"FTPS control reply timed out after {ReplyTimeoutSeconds}s (no reply from the printer)");
            }
            if (n == 0) break;
            sb.Append((char)buf[0]);
            if (sb.ToString().EndsWith("\n")) break;
        }
        return sb.ToString();
    }

    private static async Task SendAsync(SslStream stream, string line, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(line + "\r\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    // Reads control replies until a completion (2xx) or error
    // (4xx/5xx) line; 1xx preliminary replies (e.g. 150 after
    // STOR/LIST) are skipped. Returns ("", false) on an empty
    // reply (connection closed).
    private static async Task<(bool Ok, string Line)> ReadCompletionAsync(SslStream stream, CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadReplyAsync(stream, ct);
            if (line.Length == 0) return (false, "");
            if (line[0] == '1') continue;
            return (line[0] == '2', line);
        }
    }

    private static (string Host, int Port) ParsePasv(string reply)
    {
        var start = reply.IndexOf('(');
        var end = reply.IndexOf(')');
        if (start < 0 || end <= start) return ("", 0);
        var parts = reply[(start + 1)..end].Split(',');
        if (parts.Length != 6) return ("", 0);
        if (!int.TryParse(parts[4], out var p1) || !int.TryParse(parts[5], out var p2)) return ("", 0);
        return (string.Join(".", parts[..4]), p1 * 256 + p2);
    }
}

/// <summary>FTPS uploader via curl.exe, plus the FTPS ladder
/// (2026.1204.1800-ftps-fix). curl reuses the control channel's TLS
/// session for the data channel and negotiates PBSZ/PROT itself,
/// which is what Bambu printers on current firmware require
/// (proven live Nov 3, 2026: 90MB via curl succeeded where the
/// built-in uploader failed). LADDER: the curl used here is
/// selected by SelectCurlExeAsync — an OpenSSL-backed curl
/// (e.g. Git for Windows') is preferred over the Windows inbox
/// Schannel curl, because the Schannel backend fails the TLS
/// handshake to these printers deterministically (Dec 4, 2026,
/// SEC_E_INVALID_TOKEN, exit 35, on both Bambus — the 1799 TLS
/// 1.2 pin changed nothing). CORRECTION (2026.1206.2307-
/// ftps-handshake): that Dec 4 reading was wrong — the Dec 6
/// evidence shows the built-in SslStream rung failing at the
/// same control handshake, so the fault is NOT in curl's
/// Schannel path; the printers' 990 server sends a plaintext
/// greeting before TLS, which every implicit-TLS client
/// chokes on. The OpenSSL preference stays (it is still the
/// better backend), and the curl rung now retries once as
/// EXPLICIT FTPS (ftp:// + ssl-reqd: read the greeting, send
/// AUTH TLS) when the implicit attempt fails with exit 35.
/// When the curl rung fails, UploadAsync's caller and
/// ListAsync fall through to the built-in SslStream uploader
/// (ImplicitFtps). Credentials travel only in a temp curl
/// config file that is deleted afterwards; they never appear
/// on the command line, and any returned reason has them
/// redacted, so they cannot leak into the bridge log or the
/// dashboard.</summary>
internal static class CurlFtps
{
    // FTPS UPLOAD RETRY (2026.1126.1767-ftps-upload-retry): the Nov 25
    // uploads to both Bambu printers failed once each with curl exit 28
    // (FTP response timeout) ~60 s after pre-send verification passed,
    // and the bridge attempted the upload exactly once, so both jobs
    // failed with no re-queue. The upload now retries up to 3 attempts
    // with a fresh curl process each time and a 5 s pause between
    // attempts. Each attempt is verified by the existing %{size_upload}
    // check, so a retry can never fake success — a partial upload fails
    // the size check and is retried, not accepted. The job fails only
    // after the last attempt. Every failed attempt is logged with its
    // duration and reason, so the next failure is diagnosable from the
    // log alone. curl-missing is NOT retried: it returns immediately
    // and the caller falls back to ImplicitFtps once, as before.
    private const int MaxUploadAttempts = 1; // 2026.1212.1432: one attempt, no 3x timeout hammering
    private const int RetryDelaySeconds = 5;
    // WEDGE (2026.1207.0137-ftps-upload-nonblocking):
    // per-attempt wall-clock timeout for one curl run
    // (120 s) and the total budget for a whole upload
    // (240 s) / list (180 s) across all attempts and
    // rungs. curl's own --max-time 300 cannot bound a
    // wedged curl (it is only checked in the transfer
    // loop, not during a blocked pipe write), so the
    // wall-clock timeout is the real bound.
    private const int UploadAttemptTimeoutSeconds = 120;
    private const int UploadTotalBudgetSeconds = 240;
    private const int ListAttemptTimeoutSeconds = 60;
    private const int ListTotalBudgetSeconds = 180;
    // Exit-code sentinel for a wall-clock timeout —
    // distinct from any real curl exit code, so the
    // retry loop never mistakes a timeout for a
    // handshake failure (no explicit-FTPS retry).
    private const int CurlTimeoutExitCode = -2;
    // 2026.1212.1617-reaudit-fixes: one rung never consumes
    // the whole remaining budget (the next rung/host needs
    // its share), and curl aborts a transfer averaging under
    // 8 KiB/s for 30s (speed-limit/speed-time) instead of
    // crawling to max-time.
    internal static TimeSpan RungTimeout(TimeSpan remaining, double fraction = 0.6)
    {
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        var cap = TimeSpan.FromTicks((long)(remaining.Ticks * fraction));
        var floor = remaining < TimeSpan.FromSeconds(60) ? remaining : TimeSpan.FromSeconds(60);
        if (cap < floor) cap = floor;
        return cap < remaining ? cap : remaining;
    }
    /// <summary>Progress-aware transfer rung cap
    /// (2026.1212.1630-final-reaudit-fixes): the fraction cap
    /// alone killed a transfer that was progressing and would
    /// have finished inside the total budget (file-sized
    /// budget, rung at 60% of it). A data rung now gets at
    /// least the file-sized time it needs at the floor
    /// throughput, never more than the remaining total;
    /// a stalled/slow transfer is aborted by curl's
    /// low-speed limit (8 KiB/s x 30s) / the built-in stall
    /// abort, freeing the remainder for the next rung.
    /// Unknown size: the whole remaining total, low-speed
    /// is the only early abort.</summary>
    internal static TimeSpan TransferRungTimeout(TimeSpan remaining, long bytes, double fraction = 0.6)
    {
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        if (bytes <= 0) return remaining;
        var needed = UploadBudget.ForBytes(bytes);
        var cap = RungTimeout(remaining, fraction);
        var fileCap = needed < remaining ? needed : remaining;
        if (fileCap > cap) cap = fileCap;
        return cap < remaining ? cap : remaining;
    }
    internal const string LowSpeedLimitLine = "speed-limit = 8192";
    internal const string LowSpeedTimeLine = "speed-time = 30";

    // WEDGE (2026.1207.0137-ftps-upload-nonblocking): ONE curl process spawn,
    // shared by the upload and list paths. The old code
    // drained stdout to end FIRST, then stderr, then
    // waited for exit — a verbose curl that floods stderr
    // past the pipe buffer blocks writing it while the
    // parent waits on stdout EOF, and curl's --max-time
    // never fires because it is only checked in the
    // transfer loop, not during a blocked write(). That
    // is the Dec 7 wedge: the christmas-bell upload
    // logged its args and then nothing for 10-12 minutes
    // (no upload result, no health tick) until the
    // watchdog killed the bridge — and three such wedges
    // burned the watchdog's whole 3-restart/hour budget
    // (NEEDS-HUMAN, no automatic recovery). Both streams
    // are now drained CONCURRENTLY from the start, and
    // the wait is bounded by a wall-clock timeout
    // independent of curl's own max-time: on expiry the
    // process tree is killed and the attempt fails with
    // the timeout sentinel instead of hanging the poll
    // loop. A cancelled caller token propagates as
    // OperationCanceledException.
    private static async Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> RunCurlProcessAsync(
        string curlExe, string configPath, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = curlExe,
            Arguments = "-K \"" + configPath + "\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        // Drains/exit are NOT tied to ct: cancellation kills
        // the process, then we still WAIT for actual exit —
        // a surviving curl keeps the printer's single FTPS
        // session while the pool lease is released.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var exitTask = proc.WaitForExitAsync();
        var all = Task.WhenAll(stdoutTask, stderrTask, exitTask);
        async Task<bool> KillAndWaitAsync()
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            var done = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10)));
            if (done != all)
            {
                Program.Log($"[CurlFtps] WARNING: curl pid {proc.Id} did not exit within 10s of kill — its FTPS session may still hold the printer slot; pool drain/silence must cover it");
                _ = all.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                return false;
            }
            try { await all; } catch { /* killed streams */ }
            return true;
        }
        using var reg = ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
        var winner = await Task.WhenAny(all, Task.Delay(timeout));
        if (winner != all || ct.IsCancellationRequested)
        {
            var exited = await KillAndWaitAsync();
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            if (!exited) stderr += " [curl kill unconfirmed: process did not exit within 10s]";
            ct.ThrowIfCancellationRequested();
            return (CurlTimeoutExitCode, stdout, stderr, true);
        }
        await all;
        ct.ThrowIfCancellationRequested();
        return (proc.ExitCode, await stdoutTask, await stderrTask, false);
    }

    public static async Task<(bool Ok, string Reason, bool CurlMissing)> UploadAsync(
        string host, string user, string password,
        string localPath, string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        long bytes = 0; try { bytes = new FileInfo(localPath).Length; } catch { }
        var budget = totalBudgetOverride ?? UploadBudget.ForBytes(bytes);
        var started = DateTime.UtcNow;
        using var lease = await FtpsPool.AcquireAsync(host, "upload", ct, budget);
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.Zero)
            return (false, $"curl FTPS upload deadline exhausted waiting for the FTPS pool ({budget.TotalSeconds:F0}s file-sized budget)", false);
        var r = await UploadCoreAsync(host, user, password, localPath, remotePath, ct, remaining);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    private static async Task<(bool Ok, string Reason, bool CurlMissing)> UploadCoreAsync(
        string host, string user, string password,
        string localPath, string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        var selection = await SelectCurlExeAsync(ct);
        if (selection is null) return (false, "curl.exe not found", true);
        var curlExe = selection.Path;
        LogCurlVersionOnce(selection);
        long fileLen;
        try { fileLen = new FileInfo(localPath).Length; }
        catch (Exception ex) { return (false, $"cannot read local file: {ex.Message}", false); }
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the whole upload ladder
        // runs under ONE total budget (240 s by default),
        // so a dead printer costs at most the budget, not
        // 3 x 300 s + an explicit retry + the built-in
        // rung's unbounded waits. The harness overrides
        // the budget to prove the bound quickly.
        var budget = totalBudgetOverride ?? UploadBudget.ForBytes(fileLen);
        var budgetStarted = DateTime.UtcNow;
        TimeSpan RemainingBudget() => budget - (DateTime.UtcNow - budgetStarted);
        string lastReason = "";
        var lastExitCode = -1;
        // 2026.1212.1412-ftps-explicit-curl-shift: EXPLICIT FTPS
        // (ftp:// + ssl-reqd, AUTH TLS) is the PRIMARY curl rung.
        // The printers send a plaintext greeting first on 990, so
        // implicit TLS deterministically exit-35s, while explicit
        // reads the greeting and curl reuses the control TLS
        // session for data (the session reuse Bambu requires).
        // CurlBroken NEVER skips explicit: a marked host gets
        // exactly one explicit probe per upload (a power cycle
        // may have fixed it — live Dec 12 attempt 52), success
        // clears the flag, and the flag is (re)marked only when
        // explicit AND implicit both exit 35. Implicit is the
        // fallback rung; built-in (with PROT C) is last, in the
        // caller.
        var curlBroken = FtpsPool.CurlBroken(host);
        var maxExplicitAttempts = curlBroken ? 1 : MaxUploadAttempts;
        for (var attempt = 1; attempt <= maxExplicitAttempts; attempt++)
        {
            if (RemainingBudget() <= TimeSpan.Zero)
            {
                lastReason = $"curl FTPS upload timed out after {budget.TotalSeconds:F0}s (total budget; {attempt - 1} attempt(s))";
                Program.Log($"[CurlFtps] Upload budget exhausted after {budget.TotalSeconds:F0}s: {lastReason}");
                break;
            }
            var attemptTimeout = TransferRungTimeout(RemainingBudget(), fileLen);
            var started = DateTime.UtcNow;
            var verbose = attempt == 1 || attempt == maxExplicitAttempts;
            var (ok, reason, exitCode) = await UploadOnceAsync(curlExe, host, user, password, localPath, remotePath, fileLen, verbose, attempt == 1, explicitFtps: false, attemptTimeout, ct);
            var elapsed = DateTime.UtcNow - started;
            if (ok)
            {
                FtpsPool.ClearCurlBroken(host);
                if (attempt > 1 || curlBroken)
                    Program.Log($"[CurlFtps] Upload succeeded via implicit FTPS (ftps://:990) on attempt {attempt} of {maxExplicitAttempts} after {elapsed.TotalSeconds:F1}s");
                return (true, "", false);
            }
            lastReason = reason;
            lastExitCode = exitCode;
            Program.Log($"[CurlFtps] Implicit FTPS upload attempt {attempt} of {maxExplicitAttempts} failed after {elapsed.TotalSeconds:F1}s: {reason}");
            if (exitCode == 35) break;
            if (FtpsPool.IsCongestion(reason, exitCode)) break;
            if (attempt < maxExplicitAttempts && RemainingBudget() > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(RetryDelaySeconds, RemainingBudget().TotalSeconds)), ct);
        }
        // Explicit :21 probe fallback: one attempt, only on a handshake-
        // shape explicit failure, never when CurlBroken already
        // proved implicit exit-35s on this host, never into
        // congestion (protect the single slot).
        if ((lastExitCode == 35 || lastExitCode == 60)
            && !FtpsPool.IsCongestion(lastReason, lastExitCode) && RemainingBudget() > TimeSpan.Zero)
        {
            var started = DateTime.UtcNow;
            var implicitTimeout = TransferRungTimeout(RemainingBudget(), fileLen, 0.7);
            var (impOk, impReason, impExit) = await UploadOnceAsync(curlExe, host, user, password, localPath, remotePath, fileLen, verbose: true, logArgs: true, explicitFtps: true, implicitTimeout, ct);
            var elapsed = DateTime.UtcNow - started;
            if (impOk)
            {
                FtpsPool.ClearCurlBroken(host);
                Program.Log($"[CurlFtps] Upload succeeded via explicit FTPS :21 probe fallback after implicit exit {lastExitCode}, in {elapsed.TotalSeconds:F1}s");
                return (true, "", false);
            }
            Program.Log($"[CurlFtps] Explicit FTPS :21 probe fallback failed after {elapsed.TotalSeconds:F1}s: {impReason}");
            if (lastExitCode == 35 && impExit == 35) FtpsPool.MarkCurlBroken(host);
            lastReason = $"{lastReason}; {impReason}";
        }
        else if (lastExitCode == 35 && curlBroken)
        {
            FtpsPool.MarkCurlBroken(host);
        }
        return (false, lastReason, false);
    }

    /// <summary>TIMELAPSE (Bridge V2b, §F.45): download one file
    /// from the printer over FTPS (curl RETR, same config-file
    /// credential handling as UploadAsync — temp config file,
    /// never on the command line, redacted in reasons, deleted
    /// afterwards). One implicit attempt + one explicit-FTPS
    /// retry on exit 35 (the plaintext-greeting handshake
    /// shape), under one total budget (240 s by default). A
    /// zero-byte download counts as failure — a timelapse that
    /// small is a truncated transfer, not a file. There is no
    /// built-in rung (ImplicitFtps has no download); when curl
    /// is missing the call fails honestly and says so.</summary>
    public static async Task<(bool Ok, string Reason, bool CurlMissing)> DownloadAsync(
        string host, string user, string password,
        string remotePath, string localPath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null, long? expectedBytes = null)
    {
        var budget = totalBudgetOverride ?? (expectedBytes is > 0 ? UploadBudget.ForBytes(expectedBytes.Value) : TimeSpan.FromSeconds(UploadTotalBudgetSeconds));
        var started = DateTime.UtcNow;
        using var lease = await FtpsPool.AcquireAsync(host, "download", ct, budget);
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining <= TimeSpan.Zero)
            return (false, $"curl FTPS download deadline exhausted waiting for the FTPS pool ({budget.TotalSeconds:F0}s budget)", false);
        var r = await DownloadCoreAsync(host, user, password, remotePath, localPath, ct, remaining, expectedBytes);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    private static async Task<(bool Ok, string Reason, bool CurlMissing)> DownloadCoreAsync(
        string host, string user, string password,
        string remotePath, string localPath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null, long? expectedBytes = null)
    {
        // 2026.1212.1412-ftps-explicit-curl-shift: CurlBroken
        // never skips explicit curl (see UploadCoreAsync).
        var selection = await SelectCurlExeAsync(ct);
        if (selection is null) return (false, "curl.exe not found", true);
        var curlExe = selection.Path;
        LogCurlVersionOnce(selection);
        var budget = totalBudgetOverride ?? TimeSpan.FromSeconds(UploadTotalBudgetSeconds);
        var budgetStarted = DateTime.UtcNow;
        TimeSpan RemainingBudget() => budget - (DateTime.UtcNow - budgetStarted);
        string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var segments = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var urlPath = "/" + string.Join("/", segments);
        async Task<(bool Ok, string Reason, int ExitCode)> OnceAsync(bool explicitFtps, TimeSpan timeout)
        {
            var configPath = Path.Combine(Path.GetTempPath(), "c3d-curl-" + Guid.NewGuid().ToString("N") + ".txt");
            // Temp sibling: a truncated download must never
            // overwrite a previously good file.
            var tmpPath = localPath + ".part-" + Guid.NewGuid().ToString("N");
            try
            {
                var scheme = explicitFtps ? "ftp" : "ftps";
                var config = string.Join("\n",
                    "user = \"" + Esc(user) + ":" + Esc(password) + "\"",
                    "insecure",
                    explicitFtps ? "ssl-reqd\nftp-skip-pasv-ip" : "ftp-skip-pasv-ip",
                    "disable-epsv",
                    "tlsv1.2",
                    "tls-max = 1.2",
                    "connect-timeout = 10",
                    LowSpeedLimitLine,
                    LowSpeedTimeLine,
                    "max-time = " + Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds)),
                    "output = \"" + Esc(tmpPath) + "\"",
                    "url = \"" + scheme + "://" + host + ":" + (explicitFtps ? 21 : 990) + urlPath + "\"",
                    "silent",
                    "show-error",
                    "write-out = \"%{size_download}\"");
                await File.WriteAllTextAsync(configPath, config, ct);
                var (exitCode, stdout, stderr, timedOut) = await RunCurlProcessAsync(curlExe, configPath, timeout, ct);
                if (timedOut)
                    return (false, $"curl FTPS download timed out after {timeout.TotalSeconds:F0}s (no reply from the printer)", CurlTimeoutExitCode);
                if (exitCode != 0)
                {
                    var err = OneLine(Redact(stderr.Trim(), password));
                    if (err.Length > 2000) err = err[..2000];
                    return (false, $"curl FTPS download failed (exit {exitCode}): {err}", exitCode);
                }
                long len;
                try { len = new FileInfo(tmpPath).Length; }
                catch (Exception ex) { return (false, $"downloaded file cannot be read: {ex.Message}", 0); }
                if (len <= 0) return (false, "downloaded file is empty (truncated transfer)", 0);
                if (long.TryParse(stdout.Trim(), out var reported) && reported != len)
                    return (false, $"download size mismatch: curl reported {reported} bytes, file has {len} (truncated transfer)", 0);
                if (expectedBytes is > 0 && len != expectedBytes.Value)
                    return (false, $"download size mismatch: got {len} bytes, listing said {expectedBytes.Value} (truncated transfer)", 0);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
                File.Move(tmpPath, localPath, overwrite: true);
                return (true, "", 0);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // (C) cancel propagates, no next rung/address
            }
            catch (Exception ex)
            {
                return (false, $"curl FTPS download failed: {OneLine(Redact(ex.Message, password))}", -1);
            }
            finally
            {
                try { File.Delete(configPath); } catch { /* best effort */ }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* best effort */ }
            }
        }
        if (RemainingBudget() <= TimeSpan.Zero)
            return (false, $"curl FTPS download timed out after {budget.TotalSeconds:F0}s (total budget)", false);
        var attemptTimeout = TransferRungTimeout(RemainingBudget(), expectedBytes ?? 0);
        var (ok, reason, exitCode) = await OnceAsync(explicitFtps: false, attemptTimeout);
        if (ok) { FtpsPool.ClearCurlBroken(host); return (true, "", false); }
        if ((exitCode == 35 || exitCode == 60)
            && !FtpsPool.IsCongestion(reason, exitCode) && RemainingBudget() > TimeSpan.Zero)
        {
            var implicitTimeout = RemainingBudget();
            var (impOk, impReason, impExit) = await OnceAsync(explicitFtps: true, implicitTimeout);
            if (impOk) { FtpsPool.ClearCurlBroken(host); return (true, "", false); }
            if (exitCode == 35 && impExit == 35) FtpsPool.MarkCurlBroken(host);
            reason = $"{reason}; {impReason}";
        }
        else if (exitCode == 35 && FtpsPool.CurlBroken(host)) FtpsPool.MarkCurlBroken(host);
        return (false, reason, false);
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, §F.40): delete one
    /// file on the printer over FTPS (curl with a DELE quote,
    /// same config-file credential handling as the other rungs).
    /// One implicit attempt + one explicit-FTPS retry on exit
    /// 35, under one total budget (60 s by default — a delete
    /// is fast or it is failing). No built-in rung; when curl
    /// is missing the call fails honestly and says so.</summary>
    public static async Task<(bool Ok, string Reason, bool CurlMissing)> DeleteAsync(
        string host, string user, string password,
        string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        var deleteBudget = totalBudgetOverride ?? TimeSpan.FromSeconds(60);
        var deleteStarted = DateTime.UtcNow;
        using var lease = await FtpsPool.AcquireAsync(host, "delete", ct, deleteBudget);
        var deleteRemaining = deleteBudget - (DateTime.UtcNow - deleteStarted);
        if (deleteRemaining <= TimeSpan.Zero)
            return (false, $"curl FTPS delete deadline exhausted waiting for the FTPS pool ({deleteBudget.TotalSeconds:F0}s budget)", false);
        var r = await DeleteCoreAsync(host, user, password, remotePath, ct, deleteRemaining);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    private static async Task<(bool Ok, string Reason, bool CurlMissing)> DeleteCoreAsync(
        string host, string user, string password,
        string remotePath, CancellationToken ct,
        TimeSpan? totalBudgetOverride = null)
    {
        // CurlBroken never skips explicit curl (2026.1212.1412).
        var selection = await SelectCurlExeAsync(ct);
        if (selection is null) return (false, "curl.exe not found", true);
        var curlExe = selection.Path;
        LogCurlVersionOnce(selection);
        var budget = totalBudgetOverride ?? TimeSpan.FromSeconds(60);
        var budgetStarted = DateTime.UtcNow;
        TimeSpan RemainingBudget() => budget - (DateTime.UtcNow - budgetStarted);
        string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        // (E) DELE is an FTP command, not a URL: the path
        // goes UNESCAPED (EscapeDataString turned spaces
        // into %20 and the printer deleted nothing). Only
        // curl-config quoting is escaped, at use below.
        var delePath = "/" + string.Join("/", remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
        async Task<(bool Ok, string Reason, int ExitCode)> OnceAsync(bool explicitFtps, TimeSpan timeout)
        {
            var configPath = Path.Combine(Path.GetTempPath(), "c3d-curl-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var scheme = explicitFtps ? "ftp" : "ftps";
                var config = string.Join("\n",
                    "user = \"" + Esc(user) + ":" + Esc(password) + "\"",
                    "insecure",
                    explicitFtps ? "ssl-reqd\nftp-skip-pasv-ip" : "ftp-skip-pasv-ip",
                    "disable-epsv",
                    "tlsv1.2",
                    "tls-max = 1.2",
                    "connect-timeout = 10",
                    LowSpeedLimitLine,
                    LowSpeedTimeLine,
                    "max-time = " + Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds)),
                    "quote = \"DELE " + Esc(delePath) + "\"",
                    // (E) explicit FTPS is port 21, implicit 990.
                    "url = \"" + scheme + "://" + host + ":" + (explicitFtps ? 21 : 990) + "/\"",
                    "silent",
                    "show-error");
                await File.WriteAllTextAsync(configPath, config, ct);
                var (exitCode, _, stderr, timedOut) = await RunCurlProcessAsync(curlExe, configPath, timeout, ct);
                if (timedOut)
                    return (false, $"curl FTPS delete timed out after {timeout.TotalSeconds:F0}s", CurlTimeoutExitCode);
                if (exitCode != 0)
                {
                    var err = OneLine(Redact(stderr.Trim(), password));
                    if (err.Length > 2000) err = err[..2000];
                    return (false, $"curl FTPS delete failed (exit {exitCode}): {err}", exitCode);
                }
                return (true, "", 0);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // (C) cancel propagates, no next rung/address
            }
            catch (Exception ex)
            {
                return (false, $"curl FTPS delete failed: {OneLine(Redact(ex.Message, password))}", -1);
            }
            finally
            {
                try { File.Delete(configPath); } catch { /* best effort */ }
            }
        }
        if (RemainingBudget() <= TimeSpan.Zero)
            return (false, $"curl FTPS delete timed out after {budget.TotalSeconds:F0}s (total budget)", false);
        var attemptTimeout = TimeSpan.FromSeconds(Math.Min(60, RemainingBudget().TotalSeconds));
        var (ok, reason, exitCode) = await OnceAsync(explicitFtps: false, attemptTimeout);
        if (ok) { FtpsPool.ClearCurlBroken(host); return (true, "", false); }
        if ((exitCode == 35 || exitCode == 60)
            && !FtpsPool.IsCongestion(reason, exitCode) && RemainingBudget() > TimeSpan.Zero)
        {
            var implicitTimeout = TimeSpan.FromSeconds(Math.Min(60, RemainingBudget().TotalSeconds));
            var (impOk, impReason, impExit) = await OnceAsync(explicitFtps: true, implicitTimeout);
            if (impOk) { FtpsPool.ClearCurlBroken(host); return (true, "", false); }
            if (exitCode == 35 && impExit == 35) FtpsPool.MarkCurlBroken(host);
            reason = $"{reason}; {impReason}";
        }
        else if (exitCode == 35 && FtpsPool.CurlBroken(host)) FtpsPool.MarkCurlBroken(host);
        return (false, reason, false);
    }

    // One curl upload attempt: fresh temp config file, fresh curl
    // process, verified by %{size_upload} against the local file
    // length. CURL CONFIG HARDENING (2026.1126.1767): ssl-reqd
    // instead of ftp-ssl (require TLS — correct for implicit FTPS on
    // port 990; removes the "insecure option" warning), plus explicit
    // connect-timeout 30 and max-time 300 so a stall is bounded and
    // diagnosable instead of depending on curl's internal default.
    // --disable-epsv was considered and NOT included: EPSV is proven
    // to work live (Nov 3, 2026: 90 MB via curl) and PASV against
    // these printers is untested, so forcing PASV could regress the
    // upload; it stays a hypothesis to test live after deploy, not a
    // change in this build.
    private static async Task<(bool Ok, string Reason, int ExitCode)> UploadOnceAsync(
        string curlExe, string host, string user, string password,
        string localPath, string remotePath, long fileLen, bool verbose, bool logArgs, bool explicitFtps, TimeSpan attemptTimeout, CancellationToken ct)
    {
        var configPath = Path.Combine(Path.GetTempPath(), "c3d-curl-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var segments = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString);
            var urlPath = "/" + string.Join("/", segments);
            // FTPS HANDSHAKE (2026.1206.2307-ftps-handshake):
            // explicitFtps switches the URL scheme from ftps://
            // (implicit TLS: handshake immediately) to ftp://
            // (explicit TLS: curl reads the plaintext greeting,
            // sends AUTH TLS, then handshakes). ssl-reqd still
            // requires TLS either way — a plaintext fallback
            // is impossible. Everything else in the config is
            // identical between the two modes.
            var scheme = explicitFtps ? "ftp" : "ftps";
            var config = string.Join("\n",
                "user = \"" + Esc(user) + ":" + Esc(password) + "\"",
                "insecure",
                explicitFtps ? "ssl-reqd\nftp-skip-pasv-ip" : "ftp-skip-pasv-ip",
                    "disable-epsv",
                // FTPS TLS PIN (2026.1204.1799-ftps-fix): curl on
                // Windows negotiates TLS 1.3 by default through
                // schannel. The pin was built on the theory that
                // the printers' embedded TLS servers fail a TLS
                // 1.3 handshake with SEC_E_INVALID_TOKEN — but
                // the pin changed nothing live (self-test still
                // 8/11 after 1799), and the Dec 6 evidence shows
                // the built-in SslStream rung failing at the same
                // handshake, so the fault was never the TLS
                // version: it is the plaintext greeting the
                // server sends before TLS. The pin stays — it
                // matches every other TLS path in this bridge
                // (MQTT, ImplicitFtps) and costs nothing — but
                // it is not the fix; the explicit retry is.
                "tlsv1.2",
                "tls-max = 1.2",
                "connect-timeout = 10",
                    LowSpeedLimitLine,
                    LowSpeedTimeLine,
                "max-time = " + Math.Max(1, (int)Math.Ceiling(attemptTimeout.TotalSeconds)),
                "ftp-create-dirs",
                "upload-file = \"" + Esc(localPath) + "\"",
                "url = \"" + scheme + "://" + host + ":" + (explicitFtps ? 21 : 990) + urlPath + "\"",
                "silent",
                "show-error",
                "write-out = \"%{size_upload}\"");
            if (verbose) config += "\nverbose";
            // QUEUE-CLEARING (2026.1206.1803, item B7): log the
            // RAW upload attempt — the effective curl config —
            // on the first attempt of each upload. Until this
            // build the config file was written, used, and
            // deleted without ever being logged, so a failed
            // upload left only the one-line reason ("curl FTPS
            // upload failed (exit 35)") and the diagnosis had
            // to guess the args. Only the password inside the
            // user line is redacted (a targeted replace on
            // that line — a blanket replace could corrupt the
            // log if the password collided with config text
            // like "1.2"). One line per upload, newlines
            // flattened.
            if (logArgs)
                Program.Log($"[CurlFtps] Upload args ({fileLen} bytes -> {scheme}://{host}:990{urlPath}): " +
                    config.Replace("user = \"" + Esc(user) + ":" + Esc(password) + "\"",
                        "user = \"" + Esc(user) + ":****\"", StringComparison.Ordinal)
                        .Replace("\n", " | ", StringComparison.Ordinal));
            await File.WriteAllTextAsync(configPath, config, ct);
            // WEDGE (2026.1207.0137-ftps-upload-nonblocking): concurrent stream
            // drains + a wall-clock timeout (see
            // RunCurlProcessAsync) — the old sequential
            // drains deadlocked on a verbose curl flooding
            // stderr, and curl's --max-time never fired.
            var (exitCode, stdout, stderr, timedOut) = await RunCurlProcessAsync(curlExe, configPath, attemptTimeout, ct);
            if (timedOut)
            {
                // The attempt hit its wall-clock timeout —
                // the printer never answered (or curl wedged
                // writing stderr). Sentinel exit code -2, so
                // the retry loop does NOT treat this as a
                // handshake failure (no explicit-FTPS retry)
                // and the caller ladders to the built-in
                // uploader. The partial stderr (if any) still
                // leaves its trace when verbose.
                if (verbose) LogTlsTrace(explicitFtps ? "upload-explicit" : "upload", stderr, password);
                var timeoutMode = explicitFtps ? "explicit FTPS upload" : "curl FTPS upload";
                return (false, $"{timeoutMode} timed out after {attemptTimeout.TotalSeconds:F0}s (no reply from the printer — curl process killed)", CurlTimeoutExitCode);
            }
            if (exitCode != 0)
            {
                var err = OneLine(Redact(stderr.Trim(), password));
                // The verbose final attempt leaves its handshake
                // trace in the bridge log (redacted, tail only —
                // the failure is at the end), so the next TLS
                // failure is diagnosable from the log alone.
                // The explicit retry logs under "upload-explicit"
                // so its trace is distinguishable from the
                // implicit attempts' traces.
                if (verbose) LogTlsTrace(explicitFtps ? "upload-explicit" : "upload", stderr, password);
                // FTPS CAPTURE (2026.1206.2112-ftps-capture): the
                // old 300-char cap clipped the diagnostic tail.
                // The Dec 6 stderr was 299 chars — it fit by ONE
                // char, and the SEC_E_INVALID_TOKEN suffix lives
                // at the end. 2000 keeps the whole handshake
                // failure; the dashboard stores the reason
                // verbatim (c3d_bridge_errors, no cap), so no
                // dashboard change is needed. The reason is
                // flattened (OneLine) so the both-rung log line
                // and the dashboard reason are single-line.
                if (err.Length > 2000) err = err[..2000];
                var mode = explicitFtps ? "explicit FTPS upload" : "curl FTPS upload";
                return (false, $"{mode} failed (exit {exitCode}): {err}", exitCode);
            }
            if (!long.TryParse(stdout.Trim(), out var uploaded) || uploaded != fileLen)
                return (false, $"curl FTPS upload size mismatch (uploaded {stdout.Trim()} of {fileLen} bytes)", 0);
            return (true, "", 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // (C) cancel propagates, no next rung/address
        }
        catch (Exception ex)
        {
            return (false, $"curl FTPS upload failed: {OneLine(Redact(ex.Message, password))}", -1);
        }
        finally
        {
            try { File.Delete(configPath); } catch { /* best effort */ }
        }
    }

    /// <summary>2026.1202.1785-fleet-hub-parity (G8): one
    /// FTP listing entry. `Size` is null when the listing
    /// did not carry a size (NLST-style bare names) — a
    /// null size never matches a G1 cache check, so a
    /// size-less listing can only report, never skip an
    /// upload.</summary>
    internal sealed record FtpEntry(string Name, long? Size, bool IsDirectory, DateTimeOffset? Modified = null);

    // Unix long listing: name is tokens 9.. joined (names
    // may carry spaces); symlink "name -> target" keeps the
    // link name; bare NLST line is the whole line.
    internal static FtpEntry? ParseListLine(string raw)
    {
        var line = (raw ?? "").Trim();
        if (line.Length == 0) return null;
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var isLong = parts.Length >= 9
            && parts[0].Length >= 10
            && (parts[0][0] is '-' or 'd' or 'l')
            && long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        if (!isLong) return new FtpEntry(line, null, false, null);
        var name = string.Join(" ", parts.Skip(8));
        var arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
        if (parts[0][0] == 'l' && arrow > 0) name = name[..arrow];
        if (name.Length == 0 || name is "." or "..") return null;
        var isDir = parts[0][0] == 'd';
        long? size = null;
        if (!isDir && long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            size = s;
        return new FtpEntry(name, size, isDir, ParseListDate(parts));
    }

    /// <summary>TIMELAPSE / PRINTER STORAGE (Bridge V2b, §F.40/
    /// §F.45): modified time from a Unix long-listing line's
    /// date tokens — month (parts[5]), day (parts[6]), time
    /// "HH:MM" or year (parts[7]). A time means the current
    /// year (ls shows the time for files under ~6 months old;
    /// a future date reads as last year). A year means Jan 1
    /// 00:00 of that year is wrong — the month + day still
    /// apply, only the time is unknown (midnight). Null when
    /// the tokens are not a date (bare-name lines have no
    /// date at all). Never throws.</summary>
    internal static DateTimeOffset? ParseListDate(string[] parts)
    {
        try
        {
            if (parts.Length < 8) return null;
            if (!DateTime.TryParseExact(parts[5], "MMM", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var month)) return null;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) ||
                day < 1 || day > 31) return null;
            var timePart = parts[7];
            if (timePart.Contains(':') && TimeSpan.TryParseExact(timePart, "hh\\:mm", CultureInfo.InvariantCulture, out var tod))
            {
                var year = DateTime.UtcNow.Year;
                var dt = new DateTimeOffset(year, month.Month, day, tod.Hours, tod.Minutes, 0, TimeSpan.Zero);
                if (dt > DateTimeOffset.UtcNow.AddDays(1)) dt = dt.AddYears(-1);
                return dt;
            }
            if (int.TryParse(timePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var yr) && yr >= 1970 && yr <= 2100)
                return new DateTimeOffset(yr, month.Month, day, 0, 0, 0, TimeSpan.Zero);
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// list a directory on the printer's FTP root (FTPS,
    /// implicit TLS on 990) via curl, same credential
    /// handling as UploadAsync (temp config file, never
    /// on the command line, redacted in reasons, deleted
    /// afterwards). Returns (ok, entries, reason). A LIST
    /// line is either a bare name or a long listing whose
    /// name is the last token — either way the name is
    /// what is returned; a long listing also yields the
    /// byte size (token 4) for regular files, and a
    /// leading 'd' marks a directory. `path` defaults to
    /// the root ("/"); "/cache" lists the cached print
    /// files (G8). 2026.1202.1785-fleet-hub-parity: the
    /// path parameter and size parsing are new; the root
    /// call keeps its old shape (names only, sizes null
    /// when the listing omits them).</summary>
    public static async Task<(bool Ok, List<FtpEntry> Entries, string Reason)> ListAsync(
        string host, string user, string password, CancellationToken ct, string path = "/", bool verbose = false, int port = 990,
        TimeSpan? totalBudgetOverride = null)
    {
        var listBudget = totalBudgetOverride ?? TimeSpan.FromSeconds(ListTotalBudgetSeconds);
        var listStarted = DateTime.UtcNow;
        FtpsPool.LeaseHandle lease;
        try { lease = await FtpsPool.AcquireHandleAsync(host, "list", ct, listBudget); }
        catch (FtpsPool.FtpsSuppressedException ex) { return (false, new List<FtpEntry>(), ex.Message); }
        using var _lease = lease;
        var listRemaining = listBudget - (DateTime.UtcNow - listStarted);
        if (listRemaining <= TimeSpan.Zero)
            return (false, new List<FtpEntry>(), $"curl FTPS list deadline exhausted waiting for the FTPS pool ({listBudget.TotalSeconds:F0}s budget)");
        var r = await ListCoreAsync(host, user, password, ct, path, verbose, port, listRemaining);
        if (r.Ok) FtpsPool.MarkSuccess(host); else if (FtpsPool.IsCongestion(r.Reason)) FtpsPool.MarkCongested(host, r.Reason);
        return r;
    }
    private static async Task<(bool Ok, List<FtpEntry> Entries, string Reason)> ListCoreAsync(
        string host, string user, string password, CancellationToken ct, string path = "/", bool verbose = false, int port = 990,
        TimeSpan? totalBudgetOverride = null)
    {
        // WEDGE (2026.1207.0137-ftps-upload-nonblocking): the whole list ladder
        // runs under ONE total budget (180 s by default),
        // shared by the curl attempts and the built-in
        // rung — a dead printer costs at most the budget.
        var budget = totalBudgetOverride ?? TimeSpan.FromSeconds(ListTotalBudgetSeconds);
        var budgetStarted = DateTime.UtcNow;
        TimeSpan RemainingBudget() => budget - (DateTime.UtcNow - budgetStarted);
        TimeSpan AttemptTimeout() => TimeSpan.FromSeconds(Math.Min(ListAttemptTimeoutSeconds, Math.Max(1, RemainingBudget().TotalSeconds)));
        // CurlBroken never skips explicit curl (2026.1212.1412):
        // explicit list runs first even on a marked host.
        var selection = await SelectCurlExeAsync(ct);
        if (selection is null)
        {
            // No curl at all — the built-in uploader is the only
            // rung (same ladder as the upload path).
            return await ImplicitFtps.ListAsync(host, port, user, password, path, ct, totalBudgetOverride: budget);
        }
        var curlExe = selection.Path;
        LogCurlVersionOnce(selection);
        var (ok, entries, reason, exitCode) = await ListOnceAsync(curlExe, host, user, password, path, verbose, explicitFtps: false, port, AttemptTimeout(), ct);
        if (ok) { FtpsPool.ClearCurlBroken(host); return (true, entries, ""); }
        if (verbose) return (false, new List<FtpEntry>(), reason);
        // (D) 421/congestion/timeout: the printer's single
        // FTPS slot is the problem — no explicit retry and
        // NO built-in rung may connect again this ladder.
        var noMoreRungs = exitCode == CurlTimeoutExitCode
            || FtpsPool.IsCongestion(reason, exitCode) || FtpsPool.Is421(reason);
        // FTPS HANDSHAKE (2026.1206.2307-ftps-handshake):
        // exit 35 only. First the diagnostic verbose re-run
        // (its result is discarded — it only leaves the
        // handshake trace; timeouts are not re-run, a stalled
        // list already cost its timeout once). Then ONE
        // explicit FTPS retry: the server sends a plaintext
        // greeting first, which implicit TLS cannot read.
        if ((exitCode == 35 || exitCode == 60)
            && !FtpsPool.IsCongestion(reason, exitCode) && RemainingBudget() > TimeSpan.Zero)
        {
            var (impOk2, impEntries2, impReason2, impExit) = await ListOnceAsync(curlExe, host, user, password, path, verbose: true, explicitFtps: true, port, AttemptTimeout(), ct);
            if (impOk2) { FtpsPool.ClearCurlBroken(host); return (true, impEntries2, ""); }
            if (exitCode == 35 && impExit == 35) FtpsPool.MarkCurlBroken(host);
            if (impExit == CurlTimeoutExitCode || FtpsPool.IsCongestion(impReason2, impExit) || FtpsPool.Is421(impReason2))
                noMoreRungs = true;
            reason = $"{reason}; {impReason2}";
        }
        else if (exitCode == 35 && FtpsPool.CurlBroken(host)) FtpsPool.MarkCurlBroken(host);
        // FTPS LADDER, SECOND RUNG (2026.1204.1800-ftps-fix):
        // the curl rung failed — try the built-in uploader
        // before failing. The curl reason is still what is
        // returned when both rungs fail (it names the live
        // address the operator checks first). The built-in
        // rung gets only the budget that is left.
        var curlReason = reason;
        if (noMoreRungs)
        {
            Program.Log($"[CurlFtps] curl list failed ({curlReason}); built-in list NOT tried (421/congestion/timeout — single FTPS slot drains).");
            return (false, new List<FtpEntry>(), curlReason);
        }
        ct.ThrowIfCancellationRequested();
        var (impOk, impEntries, impReason) = await ImplicitFtps.ListAsync(host, port, user, password, path, ct,
            totalBudgetOverride: RemainingBudget() > TimeSpan.Zero ? RemainingBudget() : TimeSpan.FromSeconds(1));
        if (impOk) return (true, impEntries, "");
        Program.Log($"[CurlFtps] curl list failed ({curlReason}); built-in list failed ({OneLine(impReason)}).");
        return (false, new List<FtpEntry>(), curlReason);
    }

    // One curl listing invocation: fresh temp config file,
    // fresh curl process. explicitFtps switches the URL
    // scheme from ftps:// to ftp:// (explicit TLS: curl
    // reads the plaintext greeting, sends AUTH TLS, then
    // handshakes) — see UploadOnceAsync. Returns the curl
    // exit code so the caller can tell a handshake failure
    // (35) from a timeout (28) or anything else.
    private static async Task<(bool Ok, List<FtpEntry> Entries, string Reason, int ExitCode)> ListOnceAsync(
        string curlExe, string host, string user, string password, string path, bool verbose, bool explicitFtps, int port, TimeSpan timeout, CancellationToken ct)
    {
        var configPath = Path.Combine(Path.GetTempPath(), "c3d-curl-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var urlPath = "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
            // WEDGE (2026.1207.0137-ftps-upload-nonblocking): a directory listing URL
            // MUST end in '/' — without it curl sends SIZE +
            // RETR for a file that does not exist (the
            // printer answers 550, exit 78) instead of CWD +
            // LIST. Proven Dec 7 against a stub: no slash
            // -> RETR -> 550 -> exit 78 (the live /cache
            // failure on both Bambus); with slash -> LIST,
            // exit 0. The built-in rung sends LIST {path}
            // explicitly and needs no change.
            if (!urlPath.EndsWith('/')) urlPath += "/";
            var scheme = explicitFtps ? "ftp" : "ftps";
            var config = string.Join("\n",
                "user = \"" + Esc(user) + ":" + Esc(password) + "\"",
                "insecure",
                // Same hardening as UploadOnceAsync (2026.1126.1767):
                // ssl-reqd instead of ftp-ssl, explicit timeouts.
                // Same TLS 1.2 pin as UploadOnceAsync
                // (2026.1204.1799-ftps-fix): see the comment there.
                explicitFtps ? "ssl-reqd\nftp-skip-pasv-ip" : "ftp-skip-pasv-ip",
                    "disable-epsv",
                "tlsv1.2",
                "tls-max = 1.2",
                "connect-timeout = 10",
                    LowSpeedLimitLine,
                    LowSpeedTimeLine,
                "max-time = " + Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds)),
                "url = \"" + scheme + "://" + host + ":" + (explicitFtps ? 21 : 990) + urlPath + "\"",
                "silent",
                "show-error");
            if (verbose) config += "\nverbose";
            await File.WriteAllTextAsync(configPath, config, ct);
            // WEDGE (2026.1207.0137-ftps-upload-nonblocking): concurrent stream
            // drains + a wall-clock timeout (see
            // RunCurlProcessAsync) — same deadlock as the
            // upload path.
            var (exitCode, stdout, stderr, timedOut) = await RunCurlProcessAsync(curlExe, configPath, timeout, ct);
            if (timedOut)
            {
                if (verbose) LogTlsTrace(explicitFtps ? "list-explicit" : "list", stderr, password);
                var timeoutMode = explicitFtps ? "explicit FTPS listing" : "curl FTP listing";
                return (false, new List<FtpEntry>(), $"{timeoutMode} timed out after {timeout.TotalSeconds:F0}s (no reply from the printer — curl process killed)", CurlTimeoutExitCode);
            }
            if (exitCode != 0)
            {
                var err = OneLine(Redact(stderr.Trim(), password));
                if (verbose)
                {
                    // Diagnostic run: leave the handshake trace
                    // in the bridge log (redacted, tail only).
                    // The explicit retry logs under
                    // "list-explicit" so its trace is
                    // distinguishable from the implicit one.
                    LogTlsTrace(explicitFtps ? "list-explicit" : "list", stderr, password);
                }
                // FTPS CAPTURE (2026.1206.2112-ftps-capture): same
                // 300 -> 2000 cap raise and OneLine flattening as
                // UploadOnceAsync — the list reason carries the
                // same handshake tail, and the combined log line
                // below must stay one line.
                if (err.Length > 2000) err = err[..2000];
                var mode = explicitFtps ? "explicit FTPS listing" : "curl FTP listing";
                return (false, new List<FtpEntry>(), $"{mode} failed (exit {exitCode}): {err}", exitCode);
            }
            var entries = new List<FtpEntry>();
            foreach (var raw in stdout.Split('\n'))
            {
                var entry = ParseListLine(raw);
                if (entry is not null) entries.Add(entry);
            }
            return (true, entries, "", 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // (C) cancel propagates, no next rung/address
        }
        catch (Exception ex)
        {
            return (false, new List<FtpEntry>(), $"curl FTP listing failed: {OneLine(Redact(ex.Message, password))}", -1);
        }
        finally
        {
            try { File.Delete(configPath); } catch { /* best effort */ }
        }
    }

    // FTPS LADDER, CURL SELECTION (2026.1204.1800-ftps-fix): pick
    // which curl.exe serves the curl rung. An OpenSSL-backed curl
    // is preferred over the Windows inbox Schannel curl, because
    // the Schannel backend fails the TLS handshake to these
    // printers deterministically (Dec 4, 2026, SEC_E_INVALID_TOKEN,
    // exit 35, both Bambus; the 1799 TLS 1.2 pin changed nothing).
    // CORRECTION (2026.1206.2307-ftps-handshake): the Dec 6
    // evidence shows the built-in SslStream rung failing at the
    // same handshake, so the fault is the printers' plaintext
    // greeting before TLS, not the Schannel backend — but the
    // OpenSSL preference stays: an OpenSSL curl is the more
    // forgiving TLS stack, and the explicit-FTPS retry below is
    // what actually addresses the greeting, on either backend.
    // Git for Windows ships an OpenSSL curl at
    // <ProgramFiles>\Git\mingw64\bin\curl.exe — probed here
    // alongside PATH + System32. The choice is re-probed on every
    // call (one --version spawn per existing candidate, ~tens of
    // ms) so a PATH change is picked up; only the LOG below is
    // once per process. A candidate is classified by its own
    // --version output ("OpenSSL" vs "Schannel"); a candidate
    // whose --version cannot be run is skipped, never selected.
    internal sealed record CurlSelection(string Path, string Backend, string VersionLine);

    private static async Task<CurlSelection?> SelectCurlExeAsync(CancellationToken ct)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var candidate = Path.Combine(dir.Trim(), "curl.exe");
                if (seen.Add(candidate)) candidates.Add(candidate);
            }
            catch { /* ignore bad PATH entries */ }
        }
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
            foreach (var dir in path.Split(Path.PathSeparator)) AddDir(dir);
        try { AddDir(Environment.GetFolderPath(Environment.SpecialFolder.System)); } catch { /* best effort */ }
        foreach (var dir in GitCurlDirs()) AddDir(dir);
        CurlSelection? schannel = null;
        CurlSelection? unknown = null;
        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            var version = await ProbeCurlVersionAsync(candidate, ct);
            if (version is null) continue;
            var backend = version.Contains("OpenSSL", StringComparison.OrdinalIgnoreCase) ? "OpenSSL"
                : version.Contains("Schannel", StringComparison.OrdinalIgnoreCase) ? "Schannel" : "Unknown";
            var sel = new CurlSelection(candidate, backend, version);
            if (backend == "OpenSSL") return sel;
            if (backend == "Schannel") schannel ??= sel;
            else unknown ??= sel;
        }
        return schannel ?? unknown;
    }

    private static IEnumerable<string> GitCurlDirs()
    {
        string? pf = null, pf86 = null;
        try { pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); } catch { /* best effort */ }
        try { pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86); } catch { /* best effort */ }
        if (!string.IsNullOrWhiteSpace(pf)) yield return Path.Combine(pf, "Git", "mingw64", "bin");
        if (!string.IsNullOrWhiteSpace(pf86)) yield return Path.Combine(pf86, "Git", "mingw64", "bin");
        // Marlena's rule: installs on 3d1PC go to the D drive.
        yield return @"D:\C3D-Tools\Git\mingw64\bin";
    }

    private static async Task<string?> ProbeCurlVersionAsync(string curlExe, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var psi = new ProcessStartInfo
            {
                FileName = curlExe,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return string.IsNullOrWhiteSpace(first) ? null : first;
        }
        catch { return null; }
    }

    // FTPS TLS FIX (2026.1204.1799-ftps-fix): record which curl
    // build the bridge is using, once per process, so a future
    // Windows/curl update that changes the TLS handshake is
    // attributable from the bridge log. The version line comes
    // from the selection probe (1800) — no second --version
    // spawn. Best effort only — version logging must never break
    // an upload or a listing.
    private static bool _curlVersionLogged;
    private static void LogCurlVersionOnce(CurlSelection selection)
    {
        if (_curlVersionLogged) return;
        _curlVersionLogged = true;
        Program.Log($"[CurlFtps] curl: {selection.VersionLine} [backend {selection.Backend}, {selection.Path}]");
    }

    // FTPS CAPTURE (2026.1206.2112-ftps-capture): flatten a
    // multi-line string to ONE log line. The Dec 6 failures
    // proved the trap: the TLS trace and the failure Reasons
    // carried embedded newlines, so a pattern grep on the PC
    // (Action1 Select-String) returned only the first physical
    // line — "* Trying 10.0.0.127:990..." — and the rest of
    // the trace and the reason, including the built-in rung's
    // verdict, sat on following lines nobody fetched. One
    // line per entry makes the whole trace retrievable by one
    // pattern, the same convention the Upload-args line
    // already uses (" | " separators).
    internal static string OneLine(string s) =>
        s.Replace("\r\n", "\n", StringComparison.Ordinal)
         .Replace('\r', '\n')
         .Replace("\n", " | ", StringComparison.Ordinal);

    // Log the redacted verbose curl trace, so the next TLS
    // failure is diagnosable from the bridge log alone: the
    // trace shows whether the server sent anything at all,
    // which TLS version was negotiated, and the exact
    // schannel failure. The access code is redacted the same
    // way as in failure reasons.
    // QUEUE-CLEARING (2026.1206.1803, FTPS exit-35): the
    // trace is logged WHOLE when it fits (8 KiB) — a failed
    // handshake trace is short, and the control-vs-data
    // distinction lives in the EARLY lines (connection
    // markers, FTP command sequence), which a tail-only
    // log would cut. Only a long trace is tail-truncated.
    // FTPS CAPTURE (2026.1206.2112-ftps-capture): the trace
    // is flattened to one line (OneLine) — the Dec 6 trace
    // was logged multi-line and a pattern grep returned only
    // its first line, so the control-vs-data distinction it
    // carried was never retrieved.
    private static void LogTlsTrace(string what, string stderr, string password)
    {
        var trace = OneLine(Redact(stderr.Trim(), password));
        if (trace.Length > 8000) trace = "...(truncated, tail only)..." + trace[^2000..];
        Program.Log($"[CurlFtps] TLS trace ({what}, {trace.Length} chars): {trace}");
    }

    private static string? FindCurlExe()
    {
        var dirs = new List<string>();
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path)) dirs.AddRange(path.Split(Path.PathSeparator));
        try { dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.System)); } catch { /* best effort */ }
        foreach (var dir in dirs)
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "curl.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* ignore bad PATH entries */ }
        }
        return null;
    }

    private static string Redact(string s, string secret) =>
        string.IsNullOrEmpty(secret) ? s : s.Replace(secret, "****");
}
