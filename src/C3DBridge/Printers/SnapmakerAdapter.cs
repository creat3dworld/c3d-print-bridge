// C3D Print Bridge — Snapmaker U1 adapter (Moonraker HTTP API).
//
// The U1 under Paxx firmware runs Klipper + a modified Moonraker,
// so this adapter speaks Moonraker's HTTP API on port 7125
// (configurable per printer). Endpoints used:
//   GET  /printer/objects/query?print_stats&virtual_sdcard&display_status
//        → print_stats.state (standby/printing/paused/complete/
//          cancelled/error), virtual_sdcard.progress, filename.
//   POST /server/files/upload (multipart, print=false)
//        → uploads a file to the printer's storage.
//   POST /printer/print/start {"filename": "<name>"}
//        → starts the uploaded file.
//   POST /printer/print/cancel → stops a print (not used by the
//        v1 worker; present for future dashboard cancel support).
//   POST /machine/reboot → reboots the printer's host (remote
//        reboot, FarmPoller idle/error gate only; unproven on
//        the live U1 — a non-2xx answer is reported as a
//        failure, never claimed as a reboot).
//   GET  /access/api_key → returns the Moonraker API key as JSON
//        when the caller is a trusted client (no login). On a U1
//        whose Fluidd/Paxx UI opens without a password, the bridge
//        on the same LAN can therefore pull the key on Scan with
//        no user typing. If Moonraker answers 401, the caller is
//        not trusted and the key must come from a Paxx login or
//        manual entry instead — never guessed.
//
// HONEST LIMITS:
// - Filament material/color (2026.1122.1759-printer-controls):
//   READABLE via Moonraker on stock U1 firmware — the earlier
//   claim that no endpoint exposes it was wrong (the bridge
//   had simply never queried the U1-specific objects).
//   `print_task_config` is the authority (per-slot
//   filament_type / filament_sub_type / filament_color_rgba
//   "RRGGBBAA" / filament_vendor / filament_exist /
//   filament_official), `filament_detect` is the RFID
//   cross-check. Proven live Nov 22, 2026 (print_task_config
//   returned PLA in all four slots: blue/black/red/white;
//   filament_detect returned blank NONE placeholders, so
//   print_task_config is the source on this printer).
//   Empty ⟺ filament_type "NONE" or filament_exist false —
//   NEVER the color string ("FFFFFFFF" is both empty and
//   white). The bridge reports hex only, never a color
//   name (the dashboard owns the hex→name table). An
//   unfamiliar shape reports Known=false, honestly.
// - The U1 is a 4-toolhead parallel toolchanger
//   (`extruder`, `extruder1`–`extruder3`), NOT a
//   single-extruder machine: tool N sources slot N 1:1, so
//   tray_index 0–3 names the toolhead (T0–T3 ↔ slots 1–4)
//   on load/unload and on the filament record write.
//   Earlier "single-toolhead / single extruder" comments
//   in this file were wrong and are corrected here.
// - Load/unload (2026.1122.1759): the native path is
//   `AUTO_FEEDING EXTRUDER=<n> LOAD=1` / `UNLOAD=1`
//   (helixscreen U1 backend doc, code-verified against the
//   U1's filament_feed.py; AUTO_FEEDING load/unload
//   recorded as verified live on a physical U1, firmware
//   20260608 — first use on THIS printer is still a
//   first-use verification). The old LOAD_FILAMENT /
//   UNLOAD_FILAMENT macros are deleted, not kept as a
//   fallback. `INNER_FILAMENT_UNLOAD` is only a fallback
//   when no slot can be resolved — this bridge always
//   resolves the slot, so it is never sent.
// - Camera: Paxx streams video (RTSP / webcam pages), not stills.
//   Decoding video would need heavy dependencies this thin relay
//   avoids. Snapshots come from an owner-set snapshot_url, or
//   (2275) from auto-discovery: the printer's own Moonraker
//   webcam list (GET /server/webcams/list) and, only if that
//   yields no usable snapshot, the common Fluidd/Moonraker still
//   paths — plus, first among them (2026.1119.0710-resume-
//   filament), the stock camera's own file
//   /server/files/camera/monitor.jpg, proven live Nov 19
//   07:09-07:11 once the camera is woken. All candidates are
//   authenticated with the printer's existing key/login and
//   validated as a real JPEG, and are saved to the LOCAL config
//   only. (2276) The same webcam-list fetch also captures
//   the first webcam's stream_url and service: an HTTP
//   MJPEG/WebRTC/HLS feed is reported to the dashboard as a
//   feed type plus a credential-stripped LAN feed URL, while
//   an RTSP/other feed is reported only as its type label
//   and snapshots remain the fallback. The bridge never
//   fetches a stream to validate it (a stream never ends),
//   never decodes video, and never fakes a feed. Without an
//   owner-set or discovered URL, no snapshot is reported —
//   never a fake image.
// - U1 stock-camera keepalive (2026.1119.0710-resume-
//   filament): the stock firmware `unisrv` camera is
//   IDLE-GATED — it sleeps when nothing requests a picture
//   and serves a stale frame indefinitely. The bridge holds
//   a Moonraker WebSocket open per Snapmaker printer and
//   re-sends camera.start_monitor every 10 s while running
//   (StartCameraKeepalive, started from the Worker status
//   tick), so monitor.jpg stays live. The keepalive is
//   best-effort and off the critical path: reconnects with
//   backoff, logs at most once per 10 minutes, and a camera
//   failure never crashes or stalls the bridge.
// - Any unexpected response (unknown JSON shape, non-2xx) is
//   reported as offline/error with the reason, never papered over.

using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace C3DBridge.Printers;

public sealed class SnapmakerAdapter : IPrinterAdapter, IBedCleanState
{
    private readonly PrinterConfig _cfg;
    private readonly int _port;
    private readonly HttpClient _http;
    private string? _moonrakerToken;
    // Camera auto-discovery (2275, retry 2026.1118.2137 B3):
    // last attempt time — a re-run is allowed at most once per
    // 10 minutes per printer (SnapshotRules.DiscoveryDue), never
    // on every snapshot tick. A discovered URL is kept here so this
    // run can snapshot immediately, and the Worker persists it
    // to the local config (with SnapshotAutoDiscovered=true).
    private string? _discoveredSnapshotUrl;
    private string? _discoveredStreamUrl; // HTTP(S) only; RTSP/other feeds keep a null URL here
    private DateTime _lastCameraDiscoveryUtc = DateTime.MinValue;
    // AUTO BED CHECK (2026.1118.2137, B1): U1 cavity-light
    // ensure throttle — mirrors the Bambu ensure (at most once
    // per 10 minutes while not verified on; a failed ensure is
    // not retried inside the window). See EnsureCavityLightOnAsync.
    private DateTime _lastLightEnsureUtc = DateTime.MinValue;
    private bool _lastLightEnsureOk;
    // WAKE (2026.1126.1768-wake-stale-recovery): when the last
    // Moonraker status query succeeded (a live report), and the
    // last light value the wake sent (null = never). Moonraker
    // reports no light state to read back, so the wake toggles
    // from the last-sent value.
    private DateTime _lastLiveQueryUtc = DateTime.MinValue;
    private bool? _wakeLightOn;
    // AUTO BED CHECK (2026.1118.2137, B2): reason the last
    // snapshot attempt returned null (SnapshotRules code), or
    // null when the last attempt succeeded. Set on EVERY null
    // return from TryGetSnapshotAsync.
    private string? _lastSnapshotError;
    // U1 CONTROL P4 (stale-first-picture guard): when the
    // camera monitor session last (re)connected. The stock
    // camera's monitor.jpg is the camera's LAST picture,
    // which can be hours old; TryGetSnapshotAsync does not
    // trust monitor.jpg within the first 20 s after a
    // (re)connect. MinValue = no session yet (guard never
    // triggers — the age check is huge).
    private DateTime _monitorSessionStartedUtc = DateTime.MinValue;
    // U1 STOCK-CAMERA KEEPALIVE (2026.1119.0710-resume-
    // filament): the stock `unisrv` camera sleeps when idle,
    // so the bridge holds one Moonraker WebSocket per
    // Snapmaker printer and re-sends camera.start_monitor
    // every 10 s. Started once from the Worker status tick;
    // process-lifetime, never on the snapshot/status path.
    // Logs are throttled to at most one per 10 minutes so a
    // dead camera cannot flood the log.
    private readonly object _keepaliveLock = new();
    private CancellationTokenSource? _keepaliveCts;
    private Task? _keepaliveTask;
    private DateTime _lastKeepaliveLogUtc = DateTime.MinValue;
    // 2026.1207.2248-bed-clear-printer-complete — bed-confirm
    // state, owned by this adapter and surfaced on the status
    // push (CONTRACT.md §D.2 / §F.1), exactly like the Bambu
    // side. "unknown" = no finished print seen since bridge
    // start; "awaiting_confirm" = a print finished or failed
    // and the bed has not been confirmed clear since;
    // "confirmed" = confirmed clear — by the operator tapping
    // Complete on the printer's touchscreen (print_stats
    // complete -> standby, source "printer_complete"), or by
    // a new print starting ("print_started"). There is NO
    // 30-minute auto-release and NO bed_clean control on the
    // U1: no start-time foreign-object check to serve as the
    // safety net, and no bed_clean printer command — the
    // automatic signals are the printer's own completion
    // acknowledgement and a new print start. The state is
    // memory-only (no persist/restore): a restart loses at
    // most the in-flight awaiting flag, and the printer stays
    // in "complete" until the tap, so the next live poll
    // re-observes it and the tap after that still fires.
    private string _bedCleanState = "unknown";
    private DateTime _bedCleanAwaitingSinceUtc = DateTime.MinValue;
    private DateTime _bedCleanConfirmedUtc = DateTime.MinValue;
    private string _bedCleanConfirmedBy = "";
    private string _bedVisualState = ""; private int _bedVisualConfidence; private string _bedVisualReason = ""; private long? _bedVisualUnix; private string _bedVisualModel = "";
    public string BedVisualState => _bedVisualState; public int BedVisualConfidence => _bedVisualConfidence; public string BedVisualReason => _bedVisualReason; public long? BedVisualUnix => _bedVisualUnix; public string BedVisualModel => _bedVisualModel;
    public void MarkBedVisual(string state, int confidence, string reason, string model) { _bedVisualState = state; _bedVisualConfidence = confidence; _bedVisualReason = reason; _bedVisualModel = model; _bedVisualUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
    /// <summary>Bed-confirm state — "unknown" /
    /// "awaiting_confirm" / "confirmed".</summary>
    public string BedCleanState => _bedCleanState;
    /// <summary>The signal that confirmed the bed clear —
    /// "printer_complete" / "print_started", "" when never
    /// confirmed.</summary>
    public string BedCleanConfirmedBy => _bedCleanConfirmedBy;
    /// <summary>Unix seconds the bed was last confirmed
    /// clear; null when never confirmed.</summary>
    public long? BedCleanConfirmedUnix => _bedCleanConfirmedUtc == DateTime.MinValue
        ? null : new DateTimeOffset(_bedCleanConfirmedUtc).ToUnixTimeSeconds();
    /// <summary>When the print that left the bed awaiting
    /// confirmation finished; MinValue when the state is
    /// not awaiting_confirm.</summary>
    public DateTime BedCleanAwaitingSinceUtc => _bedCleanAwaitingSinceUtc;
    /// <summary>A print finished or failed on this printer
    /// — the bed now awaits confirmation. Called by the
    /// FarmPoller at the terminal transitions it already
    /// observes. Idempotent: re-marking while already
    /// awaiting keeps the ORIGINAL finish time.</summary>
    public void MarkPrintFinished()
    {
        if (_bedCleanState == "awaiting_confirm") return;
        _bedCleanState = "awaiting_confirm";
        _bedCleanAwaitingSinceUtc = DateTime.UtcNow;
    }
    /// <summary>The bed is confirmed clear — by the operator
    /// tapping Complete on the printer's own screen (the
    /// native word went complete -> standby, source
    /// "printer_complete"), or by a print confirming
    /// started (source "print_started"). Any other word
    /// stores "" (never an invented signal): the dashboard
    /// writes its bed-clear pass only from a named signal.
    /// There is no "bed_clean_control" and no
    /// "auto_release_30min" on the U1 — no such control
    /// and no such bound exist for it.</summary>
    public void MarkBedCleanConfirmed(string source = "")
    {
        _bedCleanState = "confirmed";
        _bedCleanConfirmedUtc = DateTime.UtcNow;
        _bedCleanAwaitingSinceUtc = DateTime.MinValue;
        _bedCleanConfirmedBy = source is "printer_complete" or "print_started" or "visual_ai" ? source : "";
    }
    /// <summary>A print on this printer confirmed started
    /// — the bed was clear at start. Same effect as a
    /// confirm; called by the FarmPoller when the monitor
    /// first sees printing.</summary>
    public void MarkPrintStarted() => MarkBedCleanConfirmed("print_started");
    /// <summary>Reason the last snapshot attempt returned null
    /// (SnapshotRules code); null when the last attempt
    /// succeeded or none has been attempted.</summary>
    public string? LastSnapshotError => _lastSnapshotError;
    /// <summary>True when a snapshot URL is known for this
    /// printer: a verified Moonraker endpoint, an owner-set
    /// snapmaker/generic snapshot URL, or a discovered URL.</summary>
    public bool HasKnownSnapshotUrl => EffectiveSnapshotUrl is not null;
    // 0.9.6: a Moonraker webcam snapshot URL that has
    // actually returned a valid JPEG in this run. A verified
    // Klipper/Moonraker endpoint is preferred over an
    // owner-set snapshot_url; the owner URL is the fallback
    // when no endpoint has verified. Nothing here claims an
    // endpoint is verified on Marlena's U1 until a live probe
    // from the shop PC via Action1 confirms it.
    private string _discoveredFeedType = "none";
    public string SnapshotSource => _discoveredSnapshotUrl is not null || _cfg.SnapshotAutoDiscovered
        ? "auto_discovered_moonraker" : "owner_snapshot_url";
    /// <summary>Feed type (2276). Owner-set stream URL wins
    /// over a discovered one; a discovered RTSP/other feed
    /// still reports its type even though its URL is never
    /// sent to the dashboard.</summary>
    public string FeedType => !string.IsNullOrWhiteSpace(_cfg.SnapmakerStreamUrl)
        ? ClassifyFeedType(_cfg.SnapmakerStreamUrl, null)
        : !string.IsNullOrWhiteSpace(_cfg.StreamUrl)
        ? ClassifyFeedType(_cfg.StreamUrl, null) : _discoveredFeedType;
    /// <summary>Dashboard-facing feed URL (2276): HTTP(S)
    /// only, credential-stripped. Null for RTSP/other
    /// feeds and when no feed is known.</summary>
    public string? FeedUrl
    {
        get
        {
            var raw = !string.IsNullOrWhiteSpace(_cfg.SnapmakerStreamUrl) ? _cfg.SnapmakerStreamUrl : !string.IsNullOrWhiteSpace(_cfg.StreamUrl) ? _cfg.StreamUrl : _discoveredStreamUrl;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return null;
            return StripCredentials(raw);
        }
    }
    public string Name => _cfg.Name;
    public string Type => _cfg.Type;
    public string Ip => _cfg.Ip;
    public string? SecondAddress => _cfg.SecondAddress;
    // 2026.1030.1511-farm-dedupe: Moonraker exposes no factory
    // serial, so the learned Moonraker hostname is this printer's
    // stable identity key; the configured serial is the fallback.
    public string SerialKey => !string.IsNullOrWhiteSpace(_cfg.MoonrakerHostname) ? _cfg.MoonrakerHostname : (_cfg.Serial ?? "");

    public SnapmakerAdapter(PrinterConfig cfg)
    {
        _cfg = cfg;
        _port = cfg.Port ?? 7125;
        // U1 CONTROL P6 (no-redirect transport): the
        // Moonraker client never follows redirects, so a
        // redirect cannot carry the API key (or a Paxx
        // token) to another host. Moonraker does not
        // redirect in normal use; a redirect answer is
        // treated as a failure by the caller, never
        // followed.
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5), // 2026.1211.2205: Moonraker poll hard cap; sequential calls must not stack to minutes
        };
    }

    /// <summary>2026.1202.0319-watchtower-phase2 (gap #10):
    /// extruded mm → measured grams, for a Moonraker
    /// print_stats.filament_used reading (CONTRACT.md
    /// §C.2). Grams = mm × 1.75 mm cross-section
    /// (2.40528 mm² — the fleet rule: all printers take
    /// 1.75 mm filament) × the material's density, rounded
    /// to 0.1 g. Densities are the same table the
    /// dashboard's own E-sum grams use
    /// (C3D_Watchtower::parse_sliced_figures) — PLA 1.24,
    /// PETG 1.27, ABS 1.04, ASA 1.07, TPU 1.21, TPE 1.12,
    /// PA/nylon 1.14, PC 1.20, PVA 1.19, HIPS 1.04, PET
    /// 1.38 g/cm³ — matched by substring in the dashboard's
    /// order (petg before pla before pet, so "PETG" never
    /// reads as PET). Null when the length is negative or
    /// the material is unknown: never a converted guess.
    /// PUBLIC so FarmPoller (the only caller) can convert
    /// the live reading at a terminal report.</summary>
    public static double? FilamentGramsFromMm(double mm, string? material)
    {
        if (mm < 0) return null;
        var mat = (material ?? "").Trim().ToLowerInvariant();
        double? density = null;
        if (mat.Contains("petg")) density = 1.27;
        else if (mat.Contains("pla")) density = 1.24;
        else if (mat.Contains("abs")) density = 1.04;
        else if (mat.Contains("asa")) density = 1.07;
        else if (mat.Contains("tpu")) density = 1.21;
        else if (mat.Contains("tpe")) density = 1.12;
        else if (mat.Contains("nylon") || mat.Contains("pa")) density = 1.14;
        else if (mat.Contains("pc")) density = 1.20;
        else if (mat.Contains("pva")) density = 1.19;
        else if (mat.Contains("hips")) density = 1.04;
        else if (mat.Contains("pet")) density = 1.38;
        if (density is null) return null;
        return Math.Round(mm * 2.40528 * density.Value / 1000.0, 1);
    }

    /// <summary>U1 STOCK-CAMERA KEEPALIVE (2026.1119.0710-
    /// resume-filament): start the background monitor session
    /// for this printer, if it is not already running. Idempotent
    /// — safe to call on every Worker status tick. The loop sends
    /// camera.start_monitor over the Moonraker WebSocket every
    /// 10 s (params {"domain":"lan","interval":0}, the
    /// SimplyPrint-documented form proven by the Nov 19 wake
    /// test: monitor.jpg went 404 -&gt; 200 with live changing
    /// frames). Best-effort only: reconnects with backoff, never
    /// throws, never touches the snapshot/status path.</summary>
    public void StartCameraKeepalive()
    {
        lock (_keepaliveLock)
        {
            if (_keepaliveTask is { IsCompleted: false }) return;
            _keepaliveCts?.Dispose();
            _keepaliveCts = new CancellationTokenSource();
            _keepaliveTask = Task.Run(() => CameraKeepaliveLoopAsync(_keepaliveCts.Token));
        }
    }

    private async Task CameraKeepaliveLoopAsync(CancellationToken ct)
    {
        // Reconnect with backoff (5 s, doubling to 30 s); a
        // clean session end (printer reboot, socket closed)
        // resets the backoff so the next attempt is prompt.
        var backoff = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CameraKeepaliveSessionAsync(ct);
                backoff = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogKeepaliveThrottled($"Camera keepalive for '{Name}' dropped ({ex.Message}); retrying in {backoff.TotalSeconds:0} s.");
            }
            try { await Task.Delay(backoff, ct); }
            catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    private async Task CameraKeepaliveSessionAsync(CancellationToken ct)
    {
        // Moonraker WebSocket: ws://ip:port/websocket. The
        // wake test connected with no auth on the trusted LAN;
        // when this run already holds a Moonraker token (from
        // an HTTP login), send it as ?token= the same way
        // Moonraker's own clients do.
        var wsBase = Base.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
        var wsUri = string.IsNullOrWhiteSpace(_moonrakerToken)
            ? new Uri(wsBase + "/websocket")
            : new Uri(wsBase + "/websocket?token=" + Uri.EscapeDataString(_moonrakerToken));
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(wsUri, connectCts.Token);
        // U1 CONTROL P4 (stale-first-picture guard): the
        // stock camera's monitor.jpg is the camera's LAST
        // picture, which can be hours old. Stamp when this
        // monitor session (re)connected; TryGetSnapshotAsync
        // does not trust monitor.jpg until the monitor has
        // been running for a while, so a stale bed picture
        // is never shown as live.
        _monitorSessionStartedUtc = DateTime.UtcNow;
        LogKeepaliveThrottled($"Camera keepalive connected for '{Name}' (stock-camera monitor session).");
        var id = 0;
        var buffer = new byte[8192];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            // JSON-RPC camera.start_monitor; "params" needs
            // the @ escape because params is a C# keyword.
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "camera.start_monitor",
                @params = new { domain = "lan", interval = 0 },
                id = ++id,
            });
            var bytes = Encoding.UTF8.GetBytes(payload);
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sendCts.CancelAfter(TimeSpan.FromSeconds(5));
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCts.Token);
            // Drain replies/notifications so unread data never
            // fills the socket buffer over a long session.
            await DrainWebSocketAsync(ws, buffer, ct);
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    private static async Task DrainWebSocketAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        // Read at most a few pending frames, each with a
        // short timeout; a timeout just means nothing arrived,
        // not an error. A close frame ends the drain.
        for (var i = 0; i < 5; i++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
            try
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                if (res.MessageType == WebSocketMessageType.Close) return;
                if (res.EndOfMessage) continue;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private void LogKeepaliveThrottled(string message)
    {
        var now = DateTime.UtcNow;
        lock (_keepaliveLock)
        {
            if (now - _lastKeepaliveLogUtc < TimeSpan.FromMinutes(10)) return;
            _lastKeepaliveLogUtc = now;
        }
        Program.Log($"[Snapmaker] {message}");
    }

    private string Base => $"http://{_cfg.Ip}:{_port}";

    /// <summary>The Moonraker base URLs to try, in order — the
    /// live-verified host first (2026.1130.1780, §F.17), then
    /// the configured primary, then the recorded second address
    /// when it is a real second address
    /// (PrinterAddressFallback). A second address never creates
    /// a second printer: every attempt is the SAME printer, and
    /// a status query still has to answer as this printer's
    /// Moonraker — an open port alone is never an identity.</summary>
    private IReadOnlyList<string> AttemptBases => PrinterAddressFallback
        .AttemptAddresses(_cfg.Ip, _port, _cfg.SecondAddress, LiveIp)
        .Select(a => $"http://{a.Host}:{a.Port}")
        .ToList();

    /// <summary>The addresses tried, for offline / failure
    /// details ("10.0.0.125:7125" or "10.0.0.125:7125,
    /// 100.83.247.71:7125"). Hosts + ports only, no scheme,
    /// no credentials.</summary>
    private string AttemptHostsDescription => string.Join(", ",
        PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _port, _cfg.SecondAddress, LiveIp)
            .Select(a => a.Host + ":" + a.Port));

    /// <summary>The Moonraker base URL live calls last came
    /// from, so a switch to (or back from) the second address
    /// is logged once per change instead of once per call.</summary>
    private string? _lastMoonrakerBase;

    /// <summary>IP AUTO-FIX (2026.1130.1780, §F.17): the host
    /// live Moonraker calls last answered from — the address
    /// the printer verified by hostname at. Null until the
    /// first live call this run.</summary>
    public string? LiveIp
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_lastMoonrakerBase)) return null;
            if (!Uri.TryCreate(_lastMoonrakerBase, UriKind.Absolute, out var uri)) return null;
            var host = uri.Host;
            return string.IsNullOrWhiteSpace(host) ? null : host;
        }
    }

    /// <summary>Log the Moonraker address in use only when it
    /// changes: a switch to the second address, and the switch
    /// back to the primary. The first call of a run (no previous
    /// address) logs nothing on the primary — a normal start is
    /// not an event.</summary>
    private void NoteMoonrakerBase(AttemptAddress attempt, string baseUrl)
    {
        if (string.Equals(baseUrl, _lastMoonrakerBase, StringComparison.OrdinalIgnoreCase)) return;
        var was = _lastMoonrakerBase;
        _lastMoonrakerBase = baseUrl;
        if (attempt.IsSecond)
            Program.Log($"[Snapmaker] Moonraker for '{Name}': primary {_cfg.Ip}:{_port} did not answer; calls are going via second address {attempt.Host}:{attempt.Port}.");
        else if (was is not null)
            Program.Log($"[Snapmaker] Moonraker for '{Name}': calls are back on the primary address {_cfg.Ip}:{_port}.");
    }

    /// <summary>SECOND-ADDRESS FALLBACK (2026.1129.1775): send
    /// one Moonraker request, trying each address in order
    /// (primary, then the recorded second address). The request
    /// is built fresh per address — an HttpRequestMessage cannot
    /// be sent twice — and auth is established per address (a
    /// cached Moonraker token is per-printer, so it carries
    /// across addresses; a login that fails on one address is
    /// retried on the next). The first 2xx response wins; when
    /// no address answers 2xx, the PRIMARY's non-2xx answer is
    /// returned (its error is the meaningful one). Response is
    /// null only when no address answered at all — Failure then
    /// says why: "auth" = the Paxx login was refused on every
    /// address (bad credentials, not a dead printer),
    /// "unreachable" = nothing answered. The caller owns the
    /// returned response and disposes it; a null response needs
    /// no dispose. Never throws for a transport failure — a
    /// failed address just falls through to the next. The
    /// camera keepalive WebSocket and camera discovery do NOT
    /// use this helper: they are background / best-effort, not
    /// the offline path.</summary>
    private async Task<(HttpResponseMessage? Response, string? Failure)> SendMoonrakerAsync(
        Func<string, HttpRequestMessage> build, CancellationToken ct, HttpClient? clientOverride = null)
    {
        var client = clientOverride ?? _http;
        HttpResponseMessage? firstFailure = null;
        var anyAuthOk = false;
        var anyLoginRefused = false;
        foreach (var attempt in PrinterAddressFallback.AttemptAddresses(_cfg.Ip, _port, _cfg.SecondAddress, LiveIp))
        {
            var baseUrl = $"http://{attempt.Host}:{attempt.Port}";
            using var req = build(baseUrl);
            var (authOk, loginRefused) = await AddAuthAsync(req, baseUrl, ct);
            if (!authOk)
            {
                if (loginRefused) anyLoginRefused = true;
                continue;
            }
            anyAuthOk = true;
            try
            {
                var res = await client.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    NoteMoonrakerBase(attempt, baseUrl);
                    firstFailure?.Dispose();
                    return (res, null);
                }
                if (firstFailure is null) firstFailure = res;
                else res.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutdown, not a dead address: stop trying addresses.
                firstFailure?.Dispose();
                throw;
            }
            catch
            {
                // Unreachable on this address: try the next.
            }
        }
        if (firstFailure is not null) return (firstFailure, null);
        return (null, anyAuthOk || !anyLoginRefused ? "unreachable" : "auth");
    }

    /// <summary>Try to pull a Moonraker API key from a printer that
    /// answers /access/api_key without a login (trusted LAN client).
    /// Returns null on any failure, including 401 — the caller must
    /// fall back to Paxx login or manual entry, never fabricate a key.</summary>
    public static async Task<string?> TryFetchApiKeyAsync(string ip, int port = 7125)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync($"http://{ip}:{port}/access/api_key");
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.TryGetProperty("result", out var r))
            {
                if (r.ValueKind == JsonValueKind.String) return string.IsNullOrWhiteSpace(r.GetString()) ? null : r.GetString();
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("api_key", out var k) && k.ValueKind == JsonValueKind.String)
                    return string.IsNullOrWhiteSpace(k.GetString()) ? null : k.GetString();
            }
            if (root.TryGetProperty("api_key", out var k2) && k2.ValueKind == JsonValueKind.String)
                return string.IsNullOrWhiteSpace(k2.GetString()) ? null : k2.GetString();
            return null;
        }
        catch { return null; }
    }

    /// <summary>Establish Moonraker auth for one request on
    /// one address (baseUrl). Returns (ok, loginRefused):
    /// ok=false with loginRefused=true means the Paxx login
    /// was REFUSED (non-2xx or no token) — bad credentials,
    /// not a dead printer; ok=false with loginRefused=false
    /// means the address did not answer the login at all.
    /// No credentials configured is ok=true (the trusted-LAN
    /// path: the request goes out unauthenticated, or with
    /// the API key when one is set). A cached token is
    /// per-printer, so it carries across addresses.</summary>
    private async Task<(bool Ok, bool LoginRefused)> AddAuthAsync(HttpRequestMessage req, string baseUrl, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_cfg.PaxxUser) && !string.IsNullOrWhiteSpace(_cfg.PaxxPassword))
        {
            if (_moonrakerToken is null)
            {
                try
                {
                    var body = JsonSerializer.Serialize(new { username = _cfg.PaxxUser, password = _cfg.PaxxPassword });
                    using var login = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/access/login") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                    using var res = await _http.SendAsync(login, ct);
                    if (!res.IsSuccessStatusCode) return (false, true);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                    string? token = null;
                    if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("token", out var tk)) token = tk.GetString();
                    else if (doc.RootElement.TryGetProperty("token", out var tk2)) token = tk2.GetString();
                    if (string.IsNullOrWhiteSpace(token)) return (false, true);
                    _moonrakerToken = token;
                }
                catch { return (false, false); }
            }
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _moonrakerToken);
            return (true, false);
        }
        if (!string.IsNullOrWhiteSpace(_cfg.AccessCode))
            req.Headers.Add("X-Api-Key", SanitizeApiKey(_cfg.AccessCode));
        return (true, false);
    }

    /// <summary>U1 CONTROL P6 (API-key hygiene): strip
    /// whitespace and control characters from an API key
    /// before it is placed in a header. A pasted key with
    /// a trailing line break would otherwise end the
    /// header early (and could inject headers into a
    /// hand-made WebSocket handshake). Returns "" when
    /// nothing usable remains. Never throws.</summary>
    internal static string SanitizeApiKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        var cleaned = new string(key.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());
        return cleaned;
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
        try
        {
            var (res, failure) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?print_stats&virtual_sdcard&display_status"), ct);
            if (res is null)
                return Offline(failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Could not reach Moonraker on '{Name}' at {AttemptHostsDescription}.");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return Offline($"Moonraker on '{Name}' answered {(int)response.StatusCode}; check the IP and port.");
            var statusBody = await response.Content.ReadAsStringAsync(ct);
            // DEBUG MODE (2026.1119.1754): every message the
            // printer sends is captured while a window runs.
            DebugCapture.LogInbound(Name, Ip, statusBody);
            using var doc = JsonDocument.Parse(statusBody);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return Offline($"Moonraker on '{Name}' returned a status reply without a status object.");

            var ps = status.TryGetProperty("print_stats", out var p) ? p : (JsonElement?)null;
            var stateRaw = ps?.TryGetProperty("state", out var s) == true ? s.GetString() ?? "" : "";
            var state = stateRaw switch
            {
                "printing" => "printing",
                "paused" => "paused",
                "standby" or "complete" or "cancelled" => "idle",
                "error" => "error",
                _ => "error",
            };
            // AUTO-START BUILD: when print_stats.state is
            // "error", print_stats.message carries the related
            // error message (Moonraker docs: "Basic Print
            // Status"). It is reported verbatim — never
            // mapped to a meaning the bridge does not know.
            var psMessage = ps?.TryGetProperty("message", out var m) == true ? m.GetString() ?? "" : "";
            var detail = stateRaw is "" or "printing" or "paused" or "standby" or "complete" or "cancelled" or "error"
                ? (stateRaw == "error" && !string.IsNullOrWhiteSpace(psMessage) ? psMessage : "")
                : $"Unrecognized Moonraker print state '{stateRaw}'.";

            double? percent = null;
            double? fileProgress = null;
            if (status.TryGetProperty("virtual_sdcard", out var vs) &&
                vs.TryGetProperty("progress", out var prog) && prog.ValueKind == JsonValueKind.Number)
            {
                fileProgress = prog.GetDouble();
                percent = fileProgress.Value * 100.0;
            }
            double? m73Progress = null;
            if (status.TryGetProperty("display_status", out var ds) &&
                     ds.TryGetProperty("progress", out var dp) && dp.ValueKind == JsonValueKind.Number)
            {
                m73Progress = dp.GetDouble();
                percent ??= m73Progress.Value * 100.0;
            }

            // U1 TIME-LEFT (2026.1208-u1control-P1): the
            // current file + how long the print has run, so
            // RemainingSeconds can be computed below. The
            // file comes from virtual_sdcard.file_path (the
            // file actually printing); print_duration from
            // print_stats. Both are read-only here — the
            // metadata fetch + estimate cache live in
            // GetRemainingSecondsAsync.
            string? currentFile = null;
            if (status.TryGetProperty("virtual_sdcard", out var vs2) &&
                vs2.TryGetProperty("file_path", out var fp) && fp.ValueKind == JsonValueKind.String)
                currentFile = fp.GetString();
            double? printDuration = null;
            if (ps is not null &&
                ps.Value.TryGetProperty("print_duration", out var pdur) &&
                pdur.ValueKind == JsonValueKind.Number)
            {
                var d = pdur.GetDouble();
                if (d >= 0) printDuration = d;
            }
            var remainingSeconds = await GetRemainingSecondsAsync(
                state, currentFile, fileProgress, m73Progress, printDuration, ct);

            // 2026.1202.0319-watchtower-phase2 (gap #10):
            // measured extrusion for this print, in mm
            // (Klipper print_stats.filament_used — it
            // accumulates during the print and still holds
            // the finished print's total when the bridge
            // observes the terminal state; it resets only
            // when the next print starts). Null when the
            // printer reports none: never a guess, never a
            // stale carry-over — FarmPoller only reads it
            // for a print confirmed started (see
            // MeasuredGrams). Not sent on the status
            // projection; it rides the terminal job-report
            // as grams (CONTRACT.md §C.2).
            double? filamentUsedMm = null;
            if (ps is not null &&
                ps.Value.TryGetProperty("filament_used", out var fu) &&
                fu.ValueKind == JsonValueKind.Number)
            {
                var mm = fu.GetDouble();
                if (mm >= 0) filamentUsedMm = mm;
            }

            // WAKE (2026.1126.1768-wake-stale-recovery): a
            // successful Moonraker status query IS a live
            // report — stamp the clock so the wake can say how
            // stale a non-idle state is. (A failed query
            // returns Offline below and never stamps.)
            _lastLiveQueryUtc = DateTime.UtcNow;
            // 2026.1205-farm-firmware (U1 nozzle
            // auto-update): offline→online transition — a
            // cache populated before the printer went
            // offline is dropped here, so the Worker's
            // nozzle overlay on this same tick re-reads
            // the live diameters instead of serving the
            // pre-swap values for up to another minute.
            if (_nozzleWasOffline)
            {
                _nozzleWasOffline = false;
                if (_nozzleCache.Count > 0)
                {
                    _nozzleCache = new Dictionary<string, double>();
                    _nozzleCacheAt = DateTime.MinValue;
                    Program.Log($"[nozzle] Printer '{Name}': nozzle cache cleared on reconnect (offline→online) — the next status tick re-reads live diameters.");
                }
            }
            return new PrinterStatus
            {
                Name = Name,
                Type = Type,
                Ip = Ip,
                Serial = SerialKey,
                State = state,
                // AUTO-START BUILD: the raw print_stats.state
                // word survives beside the mapped state, so
                // "complete" is visible as a finish instead of
                // flat "idle".
                NativeState = stateRaw,
                ProgressPercent = percent,
                // U1 TIME-LEFT (2026.1208-u1control-P1):
                // the U1's remaining time, computed from the
                // file's slicer estimate (see
                // GetRemainingSecondsAsync). Null when the
                // printer is not printing or no estimate /
                // progress is available — never a guess.
                RemainingSeconds = remainingSeconds,
                FilamentUsedMm = filamentUsedMm,
                Detail = detail,
                // 2026.1207.2248-bed-clear-printer-complete:
                // bed-confirm state, surfaced on the status
                // push exactly like the Bambu side
                // (CONTRACT.md §D.2 / §F.1) — the U1 now
                // reports it instead of staying "unknown".
                BedCleanState = _bedCleanState,
                BedCleanConfirmedUnix = BedCleanConfirmedUnix,
                BedCleanConfirmedBy = _bedCleanConfirmedBy, BedVisualState = _bedVisualState, BedVisualConfidence = _bedVisualConfidence, BedVisualReason = _bedVisualReason, BedVisualUnix = _bedVisualUnix, BedVisualModel = _bedVisualModel,
                // 2026.1122.1759-printer-controls: U1 filament
                // from print_task_config (+ filament_detect
                // cross-check), cached 60 s inside
                // QueryFilamentAsync — never the old hardcoded
                // Known=false. The live print state is passed
                // in so the power-cycle RFID recheck
                // (2026.1206.1808-u1-rfid-hardening) can gate
                // on idle.
                Ams = await QueryFilamentAsync(ct, state),
                CameraAvailable = _cfg.Camera, // camera_available means the printer HAS a camera, not that a still URL is configured; snapshot fetching still needs SnapshotUrl separately
            };
        }
        catch (Exception ex)
        {
            return Offline($"Could not reach Moonraker on '{Name}' at {Base}: {ex.Message}");
        }
    }

    // U1 TIME-LEFT estimate cache (2026.1208-u1control-
    // P1): the filename the estimate was fetched for +
    // its slicer estimated_time (seconds). Fetched once
    // per print; dropped when the print ends or the file
    // changes (the U1 Control fleet.py pattern — a
    // re-sliced file with the same name is re-asked).
    // Null estimate = no usable estimate for this file.
    private string? _timeLeftFile;
    private double? _timeLeftEstimate;
    private bool _timeLeftEstimateKnown;

    /// <summary>U1 TIME-LEFT (2026.1208-u1control-P1):
    /// seconds left of the print, as the U1's own screen
    /// shows it — the slicer's estimated_time (from the
    /// file's Moonraker metadata) times the share of the
    /// file still to print (virtual_sdcard.progress =
    /// file position), rounded UP to the minute. Pattern
    /// from U1 Control's time_left() (bloodf/u1control,
    /// GPLv3 — reimplemented, not copied), checked
    /// against two real U1 screens. Fallbacks, in order:
    /// without the file position, the slicer's M73
    /// progress (display_status.progress); without an
    /// estimate, time spent ÷ progress (which the start
    /// sequence — heating, calibration, purge — inflates
    /// early in a print). Returns null when the printer
    /// is not printing/paused, when no progress is
    /// available, or when neither an estimate nor a
    /// usable spent/progress ratio exists — never a
    /// guess. The metadata fetch is once per filename
    /// (cached); a failed fetch never fails the status
    /// push — the estimate just stays unknown and the
    /// fallback (or null) applies.</summary>
    private async Task<long?> GetRemainingSecondsAsync(
        string state, string? file, double? fileProgress, double? m73Progress,
        double? printDuration, CancellationToken ct)
    {
        if (state is not ("printing" or "paused"))
        {
            _timeLeftFile = null;
            _timeLeftEstimate = null;
            _timeLeftEstimateKnown = false;
            return null;
        }
        if (string.IsNullOrWhiteSpace(file))
            return null;
        // Progress: file position first (what the U1's
        // own screen uses), M73 display progress second.
        double? p = null;
        if (fileProgress is not null && fileProgress.Value >= 0 && fileProgress.Value < 1)
            p = fileProgress.Value;
        else if (m73Progress is not null && m73Progress.Value >= 0 && m73Progress.Value < 1)
            p = m73Progress.Value;
        if (p is null)
        {
            // Progress is 1 (or invalid): the print is
            // essentially done, or nothing is measurable.
            if ((fileProgress is not null && fileProgress.Value >= 1) ||
                (m73Progress is not null && m73Progress.Value >= 1))
                return 0;
            return null;
        }
        // Estimate: cached per filename; fetch once when
        // the file changes or no estimate is known.
        if (!string.Equals(_timeLeftFile, file, StringComparison.Ordinal) || !_timeLeftEstimateKnown)
        {
            _timeLeftFile = file;
            _timeLeftEstimate = null;
            _timeLeftEstimateKnown = false;
            try
            {
                var (res, _) = await SendMoonrakerAsync(
                    b => new HttpRequestMessage(HttpMethod.Get,
                        b + "/server/files/metadata?filename=" + Uri.EscapeDataString(file)), ct);
                if (res is not null)
                {
                    using var response = res;
                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        if (doc.RootElement.TryGetProperty("result", out var r) &&
                            r.TryGetProperty("estimated_time", out var et) &&
                            et.ValueKind == JsonValueKind.Number)
                        {
                            var est = et.GetDouble();
                            if (est > 0 && double.IsFinite(est))
                                _timeLeftEstimate = est;
                        }
                    }
                }
            }
            catch
            {
                // Metadata fetch failure: the estimate
                // stays unknown; fallbacks below apply.
            }
            _timeLeftEstimateKnown = true;
        }
        if (_timeLeftEstimate is not null)
        {
            // Slicer estimate × share still to print,
            // rounded up to the minute.
            var seconds = _timeLeftEstimate.Value * (1 - p.Value);
            return (long)Math.Ceiling(seconds / 60.0) * 60;
        }
        if (printDuration is not null && p.Value > 0.01)
        {
            // No estimate: time spent ÷ progress.
            return (long)(printDuration.Value * (1 - p.Value) / p.Value);
        }
        return null;
    }

    // 2026.1123.1762-nozzle-sizes-live — per-toolhead
    // nozzle query. LIVE extruder objects first: GET
    // /printer/objects/query?extruder&extruder1&
    // extruder2&extruder3, diameters read from
    // result.status.<section>.nozzle_diameter (a JSON
    // number on this firmware). PROVEN by the Nov 23
    // probe (Drive "source code 3d",
    // u1-nozzle-probe-2026-11-23, copies in
    // probe-evidence-u1-nozzle-2026-11-23/): T0 0.2,
    // T1–T3 0.4 — the live objects carry the diameters
    // the 1761 note claimed they did not ("extruder
    // objects carry no nozzle field" was WRONG; the
    // probe's extruders-toolhead-ptc.json shows
    // nozzle_diameter on all four extruder objects).
    // FALLBACK, per toolhead only: the configfile query
    // (result.status.configfile.config.<section>.
    // nozzle_diameter, falling back to
    // result.status.configfile.<section>.nozzle_diameter
    // for Moonraker shape variants) fills toolheads the
    // live objects did not report. Klipper configfile
    // values are STRINGS ("0.400"), so the configfile
    // parser accepts numeric strings — the 1761
    // number-only check is what made the bridge report
    // "unknown" for every toolhead. KNOWN STALENESS in
    // the fallback: the probe's configfile says 0.400
    // for ALL four toolheads, including T0, whose live
    // value is 0.2 — the stored config was never updated
    // when the T0 nozzle was swapped. The fallback can
    // therefore only misreport a toolhead the live
    // objects stay silent on; when the live query works
    // (the normal case) the configfile never contributes
    // and T0 reads 0.2. If the dashboard ever shows T0
    // 0.4, the live path failed and the stale fallback
    // answered — fix the printer's stored config (the
    // touchscreen nozzle setting), not the bridge.
    // Klipper convention: "extruder" is toolhead 0,
    // "extruder1" toolhead 1, and so on. Any failure,
    // missing section, or non-numeric value yields an
    // EMPTY map (unknown) — never an invented diameter.
    // Results are cached 60 seconds (2026.1205-farm-
    // firmware: was 10 minutes — the Dec 5 T0 head swap
    // hid inside one 10-minute lifetime while the
    // dashboard showed the stale 0.2; 60 s matches the
    // filament cache and bounds the blind window to one
    // minute). A head change is logged, and a cache
    // populated before an offline period is cleared on
    // the next successful status read (see
    // GetStatusAsync) — the swap happens while the
    // printer is offline.
    // FILAMENT PROBE (same configfile response):
    // configfile section names are scanned for
    // filament-related names. The U1's filament data
    // lives in the print_task_config / filament_detect
    // objects (see QueryFilamentAsync), NOT in
    // configfile — so the expected result here is still
    // nothing found. If a filament section ever appears
    // it is logged once for a human to verify — it is
    // NOT treated as filament state here.
    private Dictionary<string, double> _nozzleCache = new();
    private DateTime _nozzleCacheAt = DateTime.MinValue;
    // 2026.1205-farm-firmware (U1 nozzle auto-update,
    // Marlena Dec 5, 16:01: "the dashboard must DETECT
    // head changes and AUTO-UPDATE — no more manual
    // edits"): the last map returned, for head-change
    // detection, and whether the printer has been
    // offline since the last successful status read —
    // a head swap happens while the printer is offline,
    // so a cache populated before the printer went
    // offline must never survive the reconnect (the
    // cache is cleared on the next successful
    // GetStatusAsync; see below).
    private Dictionary<string, double> _lastNozzleDiameters = new();
    private bool _nozzleWasOffline;
    private bool _filamentProbeLogged;

    // U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD
    // (2026.1206.1808-u1-rfid-hardening, CONTRACT.md
    // §F.3, Marlena Dec 6 13:37): the printer went
    // offline since the last successful status read —
    // the next fresh filament read is a session
    // re-read, not a steady poll (same pattern as
    // _nozzleWasOffline above; consumed by
    // QueryFilamentAsync only on a fresh parse, never
    // on a cache hit).
    private bool _filamentWasOffline;
    // U1 POWER-CYCLE RFID RECHECK (2026.1206.1808-
    // u1-rfid-hardening, CONTRACT.md §F.3, Marlena
    // Dec 6 13:47): the recheck has already run (or
    // been skipped by the idle gate) for the current
    // printer session — it runs ONCE per power cycle,
    // never on every poll. Reset when the printer goes
    // offline (Offline() below); a second power cycle
    // runs it once again.
    private bool _rfidRecheckDoneForSession;
    // U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD: the
    // last-known loaded value per toolhead channel —
    // the PRINTER's stored (material, colour) as read
    // from print_task_config, NOT the reported slot
    // (the duplicate detector may already have cleared
    // the reported slot). Present=false means the
    // channel was absent on the most recent poll; the
    // values are KEPT across the unloaded gap, so a
    // reload can be compared against the value from
    // before the unload. Empty on bridge restart: no
    // load event is inferred on the first read, and
    // nothing is ever cleared on a first poll.
    private readonly Dictionary<int, U1PrevChannel> _prevU1Channels = new();

    /// <summary>U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD:
    /// one channel's last-known loaded value, as the
    /// printer itself reported it.</summary>
    private sealed record U1PrevChannel(string Material, string Color, bool Tagged, bool Stale, bool Present);

    public async Task<Dictionary<string, double>> QueryNozzleDiametersAsync(CancellationToken ct)
    {
        if (_nozzleCache.Count > 0 && DateTime.UtcNow - _nozzleCacheAt < TimeSpan.FromSeconds(60))
            return new Dictionary<string, double>(_nozzleCache);
        // Live extruder objects first; the configfile
        // fills ONLY toolheads the live objects did not
        // report (per-toolhead fallback, never a
        // wholesale override — a live value always wins
        // its toolhead). A toolhead neither source
        // reports stays out of the map (unknown).
        var found = await QueryLiveNozzleDiametersAsync(ct);
        if (found.Count < 4)
        {
            var cfg = await QueryConfigfileNozzleDiametersAsync(ct);
            foreach (var (key, mm) in cfg)
                if (!found.ContainsKey(key))
                    found[key] = mm;
        }
        if (found.Count > 0)
        {
            // 2026.1205-farm-firmware: a head change is
            // an event, not a silent value — log every
            // toolhead whose live diameter moved since
            // the last map (see LogNozzleChanges). The
            // live value is read fresh on every cache
            // refresh (never a static config value), so
            // if the printer reports the new size the
            // bridge reports it within 60 s.
            // QUEUE-CLEARING (2026.1206.1803, item 5): the
            // cache update is a PER-TOOLHEAD MERGE — a
            // partial tick (only the heads the printer
            // answered for) must never wipe the diameters
            // the last full tick knew for the heads it
            // did not answer for. The merged map is what
            // is cached AND what is returned, so the
            // caller never sees a partial map either.
            var merged = MergeNozzleDiameters(_nozzleCache, found);
            LogNozzleChanges(merged);
            _nozzleCache = new Dictionary<string, double>(merged);
            _nozzleCacheAt = DateTime.UtcNow;
            return merged;
        }
        return found;
    }

    /// <summary>QUEUE-CLEARING (2026.1206.1803, item 5):
    /// per-toolhead merge of nozzle-diameter maps — the
    /// fresh map wins each toolhead it reports, the
    /// previous map keeps every toolhead the fresh map
    /// does not report. A partial tick never wipes the
    /// diameters the last full tick knew (the U1's T0
    /// 0.2mm ground truth was lost exactly this way: a
    /// tick that read only T1–T3 replaced the whole
    /// cache, and the bridge then believed T0 unknown).
    /// An empty fresh map returns the previous map
    /// unchanged (unknown when unreadable is preserved
    /// by returning empty only when both are empty).
    /// Internal static so the Worker overlay and the
    /// harness use the same merge.</summary>
    internal static Dictionary<string, double> MergeNozzleDiameters(
        IReadOnlyDictionary<string, double> previous,
        IReadOnlyDictionary<string, double> fresh)
    {
        var merged = new Dictionary<string, double>(previous, StringComparer.Ordinal);
        foreach (var (key, mm) in fresh)
            merged[key] = mm;
        return merged;
    }

    /// <summary>2026.1205-farm-firmware (U1 nozzle
    /// auto-update): compare a freshly read nozzle map
    /// against the last map this adapter returned and
    /// log every toolhead whose diameter moved, so a
    /// head swap is visible in the bridge log the
    /// moment the live report lands. The first map (no
    /// previous) logs nothing. Keys are the 0-based
    /// tool indices ("0" = T0). Never throws.</summary>
    private void LogNozzleChanges(Dictionary<string, double> fresh)
    {
        try
        {
            foreach (var (key, mm) in fresh)
            {
                if (_lastNozzleDiameters.TryGetValue(key, out var old) && old != mm)
                    Program.Log($"[nozzle] Printer '{Name}': T{key} {old} -> {mm} mm (head change detected).");
            }
            _lastNozzleDiameters = new Dictionary<string, double>(fresh);
        }
        catch
        {
            // Logging must never break a status tick.
        }
    }

    /// <summary>2026.1123.1762-nozzle-sizes-live: the
    /// LIVE half of QueryNozzleDiametersAsync. GET
    /// /printer/objects/query?extruder&extruder1&
    /// extruder2&extruder3 and read
    /// result.status.&lt;section&gt;.nozzle_diameter per
    /// toolhead. Proven by the Nov 23 probe
    /// (extruders-toolhead-ptc.json): the objects carry
    /// JSON numbers (T0 0.2, T1–T3 0.4). Any failure or
    /// missing value yields an empty (partial) map —
    /// never an invented diameter.</summary>
    private async Task<Dictionary<string, double>> QueryLiveNozzleDiametersAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, double>();
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?extruder&extruder1&extruder2&extruder3"), ct);
            if (res is null)
                return found;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return found;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return found;
            found = ParseLiveNozzleDiameters(status);
        }
        catch
        {
            return found;
        }
        return found;
    }

    /// <summary>2026.1123.1762-nozzle-sizes-live: the
    /// configfile half of QueryNozzleDiametersAsync —
    /// the 1761 query, unchanged except that it is now
    /// only a per-toolhead fallback for toolheads the
    /// live extruder objects did not report. Same
    /// filament-section probe logging as before.</summary>
    private async Task<Dictionary<string, double>> QueryConfigfileNozzleDiametersAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, double>();
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?configfile"), ct);
            if (res is null)
                return found;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return found;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status) ||
                !status.TryGetProperty("configfile", out var configfile))
                return found;
            JsonElement sections = configfile;
            if (configfile.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                sections = cfg;
            foreach (var section in sections.EnumerateObject())
            {
                if (!_filamentProbeLogged && section.Name.Contains("filament", StringComparison.OrdinalIgnoreCase))
                {
                    _filamentProbeLogged = true;
                    Program.Log($"[nozzle] Configfile on '{Name}' has a filament-related section '{section.Name}': not treated as filament state — needs a human to verify what it means before any AMS use.");
                }
            }
            found = ParseNozzleDiameters(configfile);
        }
        catch
        {
            return found;
        }
        return found;
    }

    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect,
    /// 2026.1123.1762-nozzle-sizes-live: the configfile
    /// nozzle-diameter scan, factored out of
    /// QueryNozzleDiametersAsync so the harness pins it
    /// without a printer. Reads
    /// `result.status.configfile.config.&lt;section&gt;.nozzle_diameter`
    /// (falling back to `result.status.configfile.&lt;section&gt;`
    /// for Moonraker shape variants), one entry per
    /// toolhead: `extruder` → "0", `extruder1` → "1",
    /// `extruder2` → "2", `extruder3` → "3". Only
    /// positive numbers are kept; a missing section or a
    /// non-numeric value leaves that toolhead out — an
    /// empty map means "unknown", never a guessed
    /// diameter. 1762 CORRECTION: Klipper configfile
    /// values are STRINGS ("0.400" on this printer —
    /// proven by the Nov 23 probe's configfile.json),
    /// so a numeric string parses as a diameter; the
    /// 1761 number-only check rejected every value and
    /// is what made the bridge report "unknown" for all
    /// four toolheads. A genuinely non-numeric string
    /// is still skipped. Ground truth to check a live
    /// result against (Marlena, Nov 23 — NOT constants
    /// to hardcode): T0 0.2 mm, T1–T3 0.4 mm. 1762
    /// CORRECTION: the live extruder objects DO carry
    /// nozzle_diameter (see ParseLiveNozzleDiameters) —
    /// the 1761 claim that they do not was disproven by
    /// the probe. The configfile is now only a
    /// per-toolhead fallback, and it is KNOWN STALE for
    /// T0 (0.400 in config vs 0.2 live) — see
    /// QueryNozzleDiametersAsync.</summary>
    internal static Dictionary<string, double> ParseNozzleDiameters(JsonElement configfile)
    {
        var found = new Dictionary<string, double>();
        JsonElement sections = configfile;
        if (configfile.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
            sections = cfg;
        var sectionIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["extruder"] = "0",
            ["extruder1"] = "1",
            ["extruder2"] = "2",
            ["extruder3"] = "3",
        };
        foreach (var section in sections.EnumerateObject())
        {
            if (!sectionIndex.TryGetValue(section.Name, out var toolIndex))
                continue;
            if (section.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (section.Value.TryGetProperty("nozzle_diameter", out var dia) &&
                TryParseDiameter(dia, out var mm))
                found[toolIndex] = mm;
        }
        return found;
    }

    /// <summary>2026.1123.1762-nozzle-sizes-live: the
    /// LIVE extruder-object nozzle-diameter scan, the
    /// primary source for the U1. Reads
    /// `result.status.&lt;section&gt;.nozzle_diameter`
    /// from the GET
    /// /printer/objects/query?extruder&extruder1&
    /// extruder2&extruder3 response: `extruder` → "0",
    /// `extruder1` → "1", `extruder2` → "2",
    /// `extruder3` → "3". Proven by the Nov 23 probe
    /// (extruders-toolhead-ptc.json): the live objects
    /// carry JSON numbers — T0 0.2, T1–T3 0.4 — which is
    /// the ground truth Marlena gave (NOT constants to
    /// hardcode; the probe file is the harness fixture).
    /// Only positive numbers are kept; a missing object
    /// or a non-numeric value leaves that toolhead out —
    /// the configfile fallback (ParseNozzleDiameters)
    /// then fills it, or it stays unknown. Never throws:
    /// an unreadable element is absent.</summary>
    internal static Dictionary<string, double> ParseLiveNozzleDiameters(JsonElement status)
    {
        var found = new Dictionary<string, double>();
        try
        {
            var sectionIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["extruder"] = "0",
                ["extruder1"] = "1",
                ["extruder2"] = "2",
                ["extruder3"] = "3",
            };
            foreach (var (sectionName, toolIndex) in sectionIndex)
            {
                if (!status.TryGetProperty(sectionName, out var section) ||
                    section.ValueKind != JsonValueKind.Object)
                    continue;
                if (section.TryGetProperty("nozzle_diameter", out var dia) &&
                    TryParseDiameter(dia, out var mm))
                    found[toolIndex] = mm;
            }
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
    /// plain number (Klipper configfile values are
    /// strings — "0.400" — and Bambu MQTT diameters are
    /// strings too). Only a POSITIVE value counts; zero,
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

    // 2026.1122.1759-printer-controls — U1 FILAMENT READ.
    // `print_task_config` is the authority (per-slot arrays,
    // index = physical head 0–3 = touchscreen slots 1–4),
    // `filament_detect` is the RFID cross-check. Proven live
    // Nov 22, 2026: filament_type ["PLA"×4],
    // filament_color_rgba ["1E88E5FF","000000FF","E72F1DFF",
    // "E2DEDBFF"] (blue/black/red/white), filament_exist
    // [true×4]; filament_detect returned blank NONE
    // placeholders, so print_task_config is the source on
    // this printer. One combined query, cached 60 s; a
    // transient failure keeps the last good reading (like
    // files/history), and a first failure reports unknown
    // honestly. Rules (design §1c, coded exactly):
    // material = filament_type[i] (+ filament_sub_type[i]
    // appended, e.g. "PLA Basic"); color =
    // filament_color_rgba[i] → RRGGBB (trailing alpha
    // stripped; bare 6-hex uppercase, the same wire form
    // as Bambu slots — the bridge NEVER invents a color
    // name); vendor = filament_vendor[i]; presence =
    // filament_exist[i]. Empty ⟺ filament_type[i]=="NONE"
    // or filament_exist[i]==false — NEVER the color string
    // ("FFFFFFFF" is both empty and white). Unfamiliar
    // shape → Known=false, honestly, never guessed.
    private AmsState? _filamentCache;
    private DateTime _filamentCacheAt = DateTime.MinValue;
    private string? _lastFilamentDisagreement;

    // 2026.1205-0359-mixed-fleet-versions: U1 installed-
    // firmware version, live-read. TWO reads, both GET-only,
    // both cached like the Bambu version (60 min once known,
    // retry at most every 10 min while unknown — a version
    // never changes mid-print, and the status tick already
    // does Moonraker GETs every tick, so no print-state gate
    // is needed here):
    //   1. Moonraker GET /printer/info -> result.software_
    //      version carries the running BASE firmware version
    //      (e.g. 1.2.0.106_20260323113459 -> base 1.2.0),
    //      verified from 3dprintforge's production U1 code +
    //      a build log. result.hostname is the U1's
    //      serial-key. NOT yet live-verified on the farm
    //      printer — the dashboard parses the base and
    //      labels it live-read only when this read answers.
    //   2. Paxx firmware-config Status: GET http://<ip>/
    //      firmware-config/api/status (port 80, NOT
    //      Moonraker 7125), falling back to scraping the
    //      Status block of GET /firmware-config/. The
    //      firmware-config page exists ONLY on Paxx (needs
    //      Advanced Mode + reboot); on stock the same URL
    //      returns the Fluidd SPA fallback — so the HTML
    //      read is trusted ONLY after the SPA-fallback
    //      guard below (Content-Length/ETag vs a known-fake
    //      path). Auth: none by default; a login redirect
    //      (web auth enabled, v1.1.1+) is "not trusted",
    //      never followed. The Status field NAMES are
    //      UNVERIFIED — the bridge copies whatever string
    //      fields the Status object carries, verbatim, and
    //      never renames or invents one.
    // NEVER POSTs anything; never triggers a flash. A
    // failed read keeps the last-known values; a first
    // failure reads ("", "", empty) — unknown, never
    // guessed. Never throws except on cancellation.
    // /server/info, /machine/system_info, update_manager,
    // :8100 API, mDNS/SSDP, HelixScreen are all RULED OUT
    // or UNVERIFIED as version sources — do not build on
    // them. Klipper/Moonraker component versions are NEVER
    // read here: only software_version is forwarded.
    private (string SoftwareVersion, string Hostname, IReadOnlyDictionary<string, string> FirmwareConfig) _u1FirmwareCache = ("", "", new Dictionary<string, string>());
    private DateTime _u1FirmwareCacheAt = DateTime.MinValue;
    private DateTime _u1FirmwareAttemptAt = DateTime.MinValue;

    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// U1's live-read firmware — (raw Moonraker
    /// software_version string, Moonraker hostname, raw
    /// firmware-config Status fields). Cached 60 min once
    /// a version is known, retried at most every 10 min
    /// while unknown. Never throws except on
    /// cancellation.</summary>
    public async Task<(string SoftwareVersion, string Hostname, IReadOnlyDictionary<string, string> FirmwareConfig)> QueryU1FirmwareAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_u1FirmwareCache.SoftwareVersion.Length > 0 && now - _u1FirmwareCacheAt < TimeSpan.FromMinutes(60))
            return _u1FirmwareCache;
        if (_u1FirmwareCache.SoftwareVersion.Length == 0 && _u1FirmwareAttemptAt != DateTime.MinValue
            && now - _u1FirmwareAttemptAt < TimeSpan.FromMinutes(10))
            return _u1FirmwareCache;
        _u1FirmwareAttemptAt = now;
        try
        {
            var (sw, host) = await QueryPrinterInfoAsync(ct);
            var cfg = await QueryFirmwareConfigAsync(ct);
            if (sw.Length == 0 && host.Length == 0 && cfg.Count == 0)
                return _u1FirmwareCache;
            var prev = _u1FirmwareCache.SoftwareVersion;
            _u1FirmwareCache = (sw, host, cfg);
            _u1FirmwareCacheAt = now;
            if (!string.Equals(sw, prev, StringComparison.Ordinal) && sw.Length > 0)
                Program.Log($"[firmware] Printer '{Name}': installed version {(prev.Length > 0 ? prev : "(unknown)")} -> {sw} (Moonraker software_version).");
            return _u1FirmwareCache;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return _u1FirmwareCache;
        }
    }

    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
    /// forget the cached U1 firmware read (both the known
    /// value and the unknown-retry clock) so the next
    /// QueryU1FirmwareAsync reads live. The push's post-reboot
    /// version verify calls this before every poll — a stale
    /// pre-push value must never fail (or pass) the check.</summary>
    public void InvalidateU1FirmwareCache()
    {
        _u1FirmwareCache = ("", "", new Dictionary<string, string>());
        _u1FirmwareCacheAt = DateTime.MinValue;
        _u1FirmwareAttemptAt = DateTime.MinValue;
    }

    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
    /// POST the firmware-config URL upgrade: POST http://
    /// &lt;ip&gt;/firmware-config/api/upgrade/url with JSON
    /// {"url": ...}. This is Paxx's own invocation path
    /// (firmware-config.py handle_upgrade_url runs the
    /// upgrade_url shell from 30_upgrade.yaml and streams its
    /// output). Returns (Ok, Error, Response): Ok + Response
    /// (2xx — the caller reads the streamed body, then
    /// disposes the response) on success; (false, reason,
    /// null) when the service refused or did not answer.
    /// Moonraker auth is attached when configured (the nginx
    /// /firmware-config/api/ location carries an auth_request
    /// to Moonraker /access/user): Bearer token from the Paxx
    /// login, else X-Api-Key — the same auth AddAuthAsync
    /// already establishes for Moonraker calls. Redirects are
    /// NOT followed (a login redirect is "not trusted", never
    /// a version). The response stream has no overall timeout
    /// (a 256 MB download + install takes minutes); the
    /// caller's cancellation token bounds it. Never throws
    /// except on cancellation.</summary>
    public async Task<(bool Ok, string? Error, HttpResponseMessage? Response)> PostFirmwareConfigUpgradeAsync(string firmwareUrl, CancellationToken ct)
    {
        try
        {
            var host = LiveIp ?? _cfg.Ip;
            var body = JsonSerializer.Serialize(new { url = firmwareUrl });
            _firmwareConfigHttp ??= new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{host}/firmware-config/api/upgrade/url")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            var (authOk, loginRefused) = await AddAuthAsync(req, $"http://{host}:{_port}", ct);
            if (!authOk)
                return (false, loginRefused
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Could not reach Moonraker on '{Name}' to establish firmware-config auth.", null);
            var response = await _firmwareConfigHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                response.Dispose();
                return (false, $"The printer refused the firmware-config upgrade (HTTP {(int)response.StatusCode}) — web auth is enabled and the bridge's credentials were refused.", null);
            }
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                response.Dispose();
                return (false, "The printer answered the firmware-config upgrade with a redirect — a login redirect is not trusted, never followed.", null);
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(ct);
                response.Dispose();
                var tail = string.IsNullOrWhiteSpace(detail) ? "" : ": " + (detail.Length > 300 ? detail[..300] : detail);
                return (false, $"The firmware-config upgrade answered HTTP {(int)response.StatusCode}{tail}.", null);
            }
            return (true, null, response);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
            return (false, $"Could not reach the firmware-config service on '{Name}': {msg}", null);
        }
    }

    /// <summary>2026.1206.1809-firmware-push: the long-lived
    /// firmware-config client (no overall timeout — a 256 MB
    /// download + install takes minutes; the caller's token
    /// bounds it). Created once per adapter, like _http.</summary>
    private HttpClient? _firmwareConfigHttp;

    /// <summary>2026.1205-0359-mixed-fleet-versions: GET
    /// /printer/info via the Moonraker address fallback
    /// (SendMoonrakerAsync, same as the nozzle queries).
    /// Returns (software_version, hostname), "" for either
    /// when the reply carries no string there. Never
    /// throws.</summary>
    private async Task<(string SoftwareVersion, string Hostname)> QueryPrinterInfoAsync(CancellationToken ct)
    {
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/info"), ct);
            if (res is null)
                return ("", "");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return ("", "");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object)
                return ("", "");
            var sw = result.TryGetProperty("software_version", out var sv) && sv.ValueKind == JsonValueKind.String
                ? sv.GetString() ?? "" : "";
            var host = result.TryGetProperty("hostname", out var hn) && hn.ValueKind == JsonValueKind.String
                ? hn.GetString() ?? "" : "";
            return (sw, host);
        }
        catch
        {
            return ("", "");
        }
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, 2026.1207, §F.40):
    /// free / total bytes on the U1's storage, from Moonraker
    /// `GET /server/files/directory?path=gcodes&extended=false`
    /// — `result.disk_usage.{total, used, free}` (Moonraker
    /// docs). Cached 5 minutes: disk usage changes slowly and
    /// the status tick is frequent. (null, null) when the reply
    /// carries no disk_usage — unknown, never a guessed total.
    /// Never throws.</summary>
    private (long? Free, long? Total)? _diskUsage;
    private DateTime _diskUsageAt = DateTime.MinValue;

    public async Task<(long? Free, long? Total)> QueryDiskUsageAsync(CancellationToken ct)
    {
        if (_diskUsage is { } cached && DateTime.UtcNow - _diskUsageAt < TimeSpan.FromMinutes(5))
            return cached;
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/files/directory?path=gcodes&extended=false"), ct);
            if (res is null) return (null, null);
            using var response = res;
            if (!response.IsSuccessStatusCode) return (null, null);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("disk_usage", out var du) || du.ValueKind != JsonValueKind.Object)
                return (null, null);
            long? Long(string field) =>
                du.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var d) ? d : null;
            var total = Long("total");
            var free = Long("free");
            _diskUsage = (free, total);
            _diskUsageAt = DateTime.UtcNow;
            return (free, total);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>MAINTENANCE HOURS (Bridge V2b, 2026.1207, §F.44):
    /// the U1's lifetime print time + job count, from Moonraker
    /// `GET /server/history/totals` —
    /// `result.job_totals.{total_print_time, total_jobs}`
    /// (Moonraker docs; total_print_time in seconds). Cached 1
    /// hour: a lifetime figure changes slowly. (null, null)
    /// when the reply carries no figures. The Worker feeds it
    /// to PrintHoursStore.SetPrinterTotal (basis
    /// "printer_total"). Never throws.</summary>
    private (double Seconds, int Jobs)? _historyTotals;
    private DateTime _historyTotalAt = DateTime.MinValue;

    public async Task<(double? Seconds, int? Jobs)> QueryHistoryTotalsAsync(CancellationToken ct)
    {
        if (_historyTotals is (double secs, int jobs) && DateTime.UtcNow - _historyTotalAt < TimeSpan.FromHours(1))
            return (secs, jobs);
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/history/totals"), ct);
            if (res is null) return (null, null);
            using var response = res;
            if (!response.IsSuccessStatusCode) return (null, null);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("job_totals", out var jt) || jt.ValueKind != JsonValueKind.Object ||
                !jt.TryGetProperty("total_print_time", out var t) || t.ValueKind != JsonValueKind.Number ||
                !t.TryGetDouble(out var seconds))
                return (null, null);
            var totalJobs = jt.TryGetProperty("total_jobs", out var j) && j.ValueKind == JsonValueKind.Number && j.TryGetInt32(out var jv) ? jv : 0;
            _historyTotals = (seconds, totalJobs);
            _historyTotalAt = DateTime.UtcNow;
            return (seconds, totalJobs);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, 2026.1207, §F.40):
    /// list the U1's gcodes root over Moonraker (`GET
    /// /server/files/list?root=gcodes`), as StorageFiles
    /// (path, size, modified unix when the reply carries it).
    /// No cache — a prune-time list must see the current card.
    /// Null when the reply cannot be read. Never throws.</summary>
    public async Task<List<StorageFile>?> ListGcodeFilesAsync(CancellationToken ct)
    {
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/files/list?root=gcodes"), ct);
            if (res is null) return null;
            using var response = res;
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
                return null;
            var files = new List<StorageFile>();
            foreach (var el in result.EnumerateArray())
            {
                if (!el.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String) continue;
                var path = p.GetString() ?? "";
                if (path.Length == 0) continue;
                long? size = el.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sv) ? sv : null;
                DateTimeOffset? modified = el.TryGetProperty("modified", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out var mv)
                    ? DateTimeOffset.FromUnixTimeSeconds((long)mv) : null;
                files.Add(new StorageFile(path, size, modified, false));
            }
            return files;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>PRINTER STORAGE (Bridge V2b, 2026.1207, §F.40):
    /// delete one file from the U1's gcodes root over Moonraker
    /// (`DELETE /server/files/gcodes/<name>`). The caller picks
    /// the victims (oldest first, never the currently printing
    /// file); this method only deletes. Returns (ok, reason).
    /// Never throws.</summary>
    public async Task<(bool Ok, string Reason)> DeleteGcodeFileAsync(string relativePath, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return (false, "No file named.");
            var escaped = string.Join("/", relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
            var (res, failure) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Delete, b + "/server/files/gcodes/" + escaped), ct);
            if (res is null) return (false, $"Could not reach Moonraker on '{Name}' ({failure ?? "no response"}).");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return (false, $"Moonraker on '{Name}' answered {(int)response.StatusCode} for the delete.");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }    /// is real (see IsSpaFallbackAsync). A JSON reply can
    /// never be the SPA fallback (the SPA serves HTML),
    /// so the guard applies to the HTML read only.
    /// Redirects are NOT followed (AllowAutoRedirect =
    /// false): a login redirect is "not trusted", never a
    /// version. Returns the raw fields (at most 20, values
    /// capped at 200 chars), empty when nothing real was
    /// found. Never throws except on cancellation.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> QueryFirmwareConfigAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var api = await GetPort80Async("/firmware-config/api/status", ct);
            if (api is not null && api.Value.StatusCode == System.Net.HttpStatusCode.OK && api.Value.Body is not null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(api.Value.Body);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement status = root;
                        if (root.TryGetProperty("Status", out var st) && st.ValueKind == JsonValueKind.Object)
                            status = st;
                        else if (root.TryGetProperty("result", out var rs) && rs.ValueKind == JsonValueKind.Object)
                            status = rs;
                        foreach (var prop in status.EnumerateObject())
                        {
                            if (found.Count >= 20) break;
                            string? val = prop.Value.ValueKind switch
                            {
                                JsonValueKind.String => prop.Value.GetString(),
                                JsonValueKind.Number => prop.Value.GetRawText(),
                                JsonValueKind.True => "true",
                                JsonValueKind.False => "false",
                                _ => null,
                            };
                            if (val is null || val.Length == 0) continue;
                            found[prop.Name.Trim()] = val.Length > 200 ? val[..200] : val;
                        }
                    }
                }
                catch
                {
                    // Not JSON: the API path answered
                    // something else — fall through to the
                    // HTML read below.
                    found.Clear();
                }
                if (found.Count > 0)
                    return found;
            }
            // HTML fallback, SPA-guarded.
            if (await IsSpaFallbackAsync(ct))
                return found;
            var page = await GetPort80Async("/firmware-config/", ct);
            if (page is null || page.Value.StatusCode != System.Net.HttpStatusCode.OK || page.Value.Body is null)
                return found;
            var text = System.Text.RegularExpressions.Regex.Replace(page.Value.Body, "<[^>]+>", " ");
            var baseMatch = System.Text.RegularExpressions.Regex.Match(text,
                @"Base firmware version\s*[:：]?\s*([0-9]+\.[0-9]+\.[0-9]+[^\s<]*)");
            if (baseMatch.Success)
                found["base_firmware_version"] = baseMatch.Groups[1].Value.Trim();
            var buildMatch = System.Text.RegularExpressions.Regex.Match(text,
                @"Build version(?: and profile)?\s*[:：]?\s*([A-Za-z0-9._\-+]+)");
            if (buildMatch.Success)
                found["build_version"] = buildMatch.Groups[1].Value.Trim();
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // A failed probe reads empty — unknown, never
            // a guess, and never a tick failure.
        }
        return found;
    }

    /// <summary>2026.1205-0359-mixed-fleet-versions: one
    /// port-80 GET with redirects disabled (a login
    /// redirect must never be mistaken for the page).
    /// Returns null when nothing answered. Never throws
    /// except on cancellation.</summary>
    private async Task<(System.Net.HttpStatusCode StatusCode, string? Body, long? ContentLength, string? ETag)?> GetPort80Async(string path, CancellationToken ct)
    {
        try
        {
            // The live-verified host first (IP auto-fix,
            // 2026.1130.1780 §F.17): a moved printer's
            // firmware-config page is at its live address,
            // not necessarily the configured one.
            var host = LiveIp ?? _cfg.Ip;
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await http.GetAsync($"http://{host}{path}", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            long? len = response.Content.Headers.ContentLength;
            string? etag = response.Headers.ETag?.Tag;
            return (response.StatusCode, body, len, etag);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// SPA-fallback guard. On stock firmware the U1's web
    /// server answers EVERY /firmware-config/* path with
    /// the Fluidd SPA (HTTP 200, same bytes) — so a 200
    /// from /firmware-config/ proves nothing on its own.
    /// This fetches a KNOWN-FAKE path first and compares
    /// Content-Length + ETag: when the fake path ALSO
    /// answers 200 with the same length (and the same
    /// ETag, when both carry one), the server is serving
    /// the SPA for any path and the real page cannot be
    /// trusted. True = SPA fallback (do not trust a 200);
    /// false = the server distinguishes paths (a 200 is a
    /// real page) or nothing answered. Never throws except
    /// on cancellation.</summary>
    private async Task<bool> IsSpaFallbackAsync(CancellationToken ct)
    {
        try
        {
            var fake = await GetPort80Async("/firmware-config/__c3d_not_a_page__", ct);
            if (fake is null || fake.Value.StatusCode != System.Net.HttpStatusCode.OK)
                return false;
            var page = await GetPort80Async("/firmware-config/", ct);
            if (page is null || page.Value.StatusCode != System.Net.HttpStatusCode.OK)
                return false;
            if (fake.Value.ContentLength.HasValue && page.Value.ContentLength.HasValue
                && fake.Value.ContentLength.Value != page.Value.ContentLength.Value)
                return false;
            if (!string.IsNullOrEmpty(fake.Value.ETag) && !string.IsNullOrEmpty(page.Value.ETag)
                && !string.Equals(fake.Value.ETag, page.Value.ETag, StringComparison.Ordinal))
                return false;
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return false;
        }
    }

    /// <summary>U1 filament read. printState is the live
    /// print state the caller (GetStatusAsync) already
    /// knows — the power-cycle RFID recheck is gated on
    /// it (idle only), so it is passed in rather than
    /// re-read. Null (unknown state) is treated as not
    /// idle: the recheck is skipped for that cycle.</summary>
    public async Task<AmsState> QueryFilamentAsync(CancellationToken ct, string? printState = null)
    {
        if (_filamentCache is not null && DateTime.UtcNow - _filamentCacheAt < TimeSpan.FromSeconds(60))
            return _filamentCache;
        try
        {
            var (res, failure) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?print_task_config&filament_detect"), ct);
            if (res is null)
                return _filamentCache ?? new AmsState { Known = false, Detail = failure == "auth"
                    ? "U1 filament query failed: Paxx login failed — check the Paxx username/password in Configure."
                    : $"U1 filament query failed: Moonraker did not answer at {AttemptHostsDescription}." };
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return _filamentCache ?? new AmsState { Known = false, Detail = $"U1 filament query failed: Moonraker answered {(int)response.StatusCode}." };
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return KeepFilament(new AmsState { Known = false, Detail = "Moonraker on the U1 returned a filament reply without a status object; filament is unverifiable." });
            JsonElement? ptc = status.TryGetProperty("print_task_config", out var p) ? p : null;
            JsonElement? fd = status.TryGetProperty("filament_detect", out var f) ? f : null;
            if (ptc is null)
                return KeepFilament(new AmsState { Known = false, Detail = "Moonraker on the U1 did not report print_task_config (object absent); filament is unverifiable." });
            var (ams, disagreement) = ParseU1Filament(ptc.Value, fd);
            // U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD
            // (2026.1206.1808-u1-rfid-hardening,
            // CONTRACT.md §F.3, Marlena Dec 6 13:37):
            // when a filament load — or a printer boot
            // re-read — happens for a channel and the
            // tag is NOT successfully refreshed, the
            // stored spool value for that channel is
            // FORCE-REMOVED (cleared to empty/unknown),
            // not kept. The raw channels carry the
            // printer's stored values (before the
            // duplicate detector), so the rule can
            // compare them against the last-known value
            // from before the unload. Null = the reply
            // was malformed (the parse already reported
            // it unverifiable): the rule does not run,
            // and the fresh-session flag is NOT consumed
            // — the next good read after the reconnect is
            // still the session re-read. The flag is
            // consumed only on a fresh parse, never on a
            // cache hit above.
            var rawChannels = ExtractU1RawChannels(ptc.Value, fd);
            var recheckRan = false;
            if (rawChannels is not null && _filamentWasOffline)
            {
                // U1 POWER-CYCLE RFID RECHECK
                // (2026.1206.1808-u1-rfid-hardening,
                // CONTRACT.md §F.3, Marlena Dec 6 13:47):
                // the printer came back from offline — a
                // power cycle — so its stored values are
                // re-checked once for this session, and
                // the clear rule below applies to the
                // recheck's fresh read for ALL channels
                // (it replaces the earlier boot rule,
                // which was limited to already-stale
                // channels: after a recheck, the results
                // ARE the fresh read). Once per session:
                // the flag is set whether the recheck ran
                // or was skipped, and resets only when
                // the printer goes offline again.
                if (!_rfidRecheckDoneForSession)
                {
                    _rfidRecheckDoneForSession = true;
                    if (string.Equals(printState, "idle", StringComparison.OrdinalIgnoreCase))
                    {
                        var rechecked = await RunPowerCycleRfidRecheckAsync(rawChannels, ct);
                        if (rechecked is not null)
                        {
                            (ams, rawChannels, disagreement) = rechecked.Value;
                            recheckRan = true;
                        }
                    }
                    else
                    {
                        Program.Log($"[u1-rfid-recheck] Printer '{Name}': power-cycle recheck SKIPPED — printer is {printState ?? "unknown"}, not idle. The recheck runs at the next power cycle when idle; nothing is deferred into the print.");
                    }
                }
                _filamentWasOffline = false;
            }
            if (rawChannels is not null)
            {
                var preRuleSlots = ams.Slots.ToDictionary(s => s.Slot);
                ams = ApplyLoadClearRule(ams, rawChannels, recheckRan);
                if (recheckRan)
                    LogRecheckOutcomes(rawChannels, preRuleSlots, ams.Slots);
            }
            if (disagreement is not null && !string.Equals(disagreement, _lastFilamentDisagreement, StringComparison.Ordinal))
            {
                _lastFilamentDisagreement = disagreement;
                Program.Log($"[Snapmaker] U1 filament cross-check disagreement on '{Name}': {disagreement} (print_task_config wins).");
            }
            else if (disagreement is null)
                _lastFilamentDisagreement = null;
            return KeepFilament(ams);
        }
        catch (Exception ex)
        {
            return _filamentCache ?? new AmsState { Known = false, Detail = $"U1 filament query failed: {ex.Message}" };
        }
    }

    /// <summary>U1 POWER-CYCLE RFID RECHECK
    /// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md
    /// §F.3, Marlena Dec 6 13:47): force a fresh RFID
    /// rescan of each loaded channel, then re-read the
    /// filament objects. The mechanism is
    /// FILAMENT_DT_UPDATE per channel (forces a rescan)
    /// followed by a fresh read of print_task_config +
    /// filament_detect — the same objects query this
    /// adapter already does. The update goes over the
    /// existing Moonraker gcode/script transport
    /// (PostGcodeScriptAsync — the same path
    /// SetFilamentRecordAsync uses); NO new Moonraker
    /// API is invented, and the command name is the
    /// Paxx firmware's own, from the Dec 6 diagnostic
    /// note (FILAMENT_DT_CLEAR / UPDATE / QUERY
    /// CHANNEL=n). CHANNEL is the 0-based tool index
    /// (the note's CHANNEL=2 is T2). FILAMENT_DT_QUERY
    /// is deliberately NOT sent: its response is a
    /// Klipper console reply, and the bridge has no
    /// path that reads gcode responses (the only
    /// Moonraker WebSocket here is the camera
    /// keepalive, which never subscribes to
    /// notify_gcode_response) — so a QUERY would be a
    /// command whose answer nobody can read. The fresh
    /// objects read IS the readback: it shows what the
    /// rescan produced. Best-effort: a failed update is
    /// logged per channel, never throws, never blocks
    /// the tick; a failed re-read means the recheck
    /// produced no fresh read (null) and the clear rule
    /// does not apply to this cycle. No delay is waited
    /// for the rescans: the race is benign — the
    /// bridge-side clear rule clears an unrefreshed
    /// tagless value whether the rescan has finished or
    /// not, and a tagged channel is never cleared.</summary>
    private async Task<(AmsState State, List<U1RawChannel> Raw, string? Disagreement)?> RunPowerCycleRfidRecheckAsync(IReadOnlyList<U1RawChannel> loaded, CancellationToken ct)
    {
        try
        {
            Program.Log($"[u1-rfid-recheck] Printer '{Name}': power cycle detected (offline→online) — forcing a fresh RFID rescan of {loaded.Count} loaded channel(s) (FILAMENT_DT_UPDATE), then re-reading.");
            foreach (var channel in loaded)
            {
                var (ok, reason) = await PostGcodeScriptAsync($"FILAMENT_DT_UPDATE CHANNEL={channel.Index}", ct);
                if (!ok)
                    Program.Log($"[u1-rfid-recheck] Printer '{Name}': rescan for channel {channel.Index} (slot {channel.Index + 1}) was not accepted ({reason}) — the fresh read below still judges the channel.");
            }
            var fresh = await FetchFilamentStateAsync(ct);
            if (fresh is null)
            {
                Program.Log($"[u1-rfid-recheck] Printer '{Name}': fresh read after the rescan failed — the recheck produced no fresh read; the clear rule does not apply to this cycle.");
                return null;
            }
            return fresh;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[u1-rfid-recheck] Printer '{Name}': recheck failed ({ex.Message}) — the clear rule does not apply to this cycle.");
            return null;
        }
    }

    /// <summary>One fresh read of the U1 filament
    /// objects (print_task_config + filament_detect) +
    /// parse, for the power-cycle recheck's second read.
    /// Null when the read fails or the reply is
    /// unusable — the caller keeps the previous state.
    /// (The first read in QueryFilamentAsync keeps its
    /// own distinct failure details; this helper is only
    /// the recheck's re-read.)</summary>
    private async Task<(AmsState State, List<U1RawChannel> Raw, string? Disagreement)?> FetchFilamentStateAsync(CancellationToken ct)
    {
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?print_task_config&filament_detect"), ct);
            if (res is null) return null;
            using var response = res;
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status)) return null;
            JsonElement? ptc = status.TryGetProperty("print_task_config", out var p) ? p : null;
            JsonElement? fd = status.TryGetProperty("filament_detect", out var f) ? f : null;
            if (ptc is null) return null;
            var (ams, disagreement) = ParseU1Filament(ptc.Value, fd);
            var raw = ExtractU1RawChannels(ptc.Value, fd);
            if (raw is null) return null;
            return (ams, raw, disagreement);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>U1 POWER-CYCLE RFID RECHECK: log the
    /// recheck outcome PER CHANNEL — refreshed with tag
    /// / cleared as unrefreshed / unchanged — after the
    /// clear rule ran on the recheck's fresh read. (The
    /// cleared channels also carry their sentence in
    /// ams.Detail, and the duplicate conflict rides the
    /// disagreement/log channel the caller deduplicates
    /// — no new wire field was needed.)</summary>
    private void LogRecheckOutcomes(IReadOnlyList<U1RawChannel> raw, IReadOnlyDictionary<string, AmsSlot> preRuleSlots, IReadOnlyList<AmsSlot> postSlots)
    {
        foreach (var channel in raw)
        {
            var key = channel.Index.ToString(CultureInfo.InvariantCulture);
            var post = postSlots.FirstOrDefault(s => s.Slot == key);
            if (post is null) continue;
            var wasAlreadyCleared = preRuleSlots.TryGetValue(key, out var pre) &&
                pre.Stale && string.IsNullOrWhiteSpace(pre.Material) && string.IsNullOrWhiteSpace(pre.Color);
            if (channel.Tagged == true)
            {
                Program.Log($"[u1-rfid-recheck] Printer '{Name}': slot {channel.Index + 1}: refreshed with tag ({channel.Material} {channel.Color}).");
            }
            else if (post.Stale && string.IsNullOrWhiteSpace(post.Material) && string.IsNullOrWhiteSpace(post.Color))
            {
                Program.Log($"[u1-rfid-recheck] Printer '{Name}': slot {channel.Index + 1}: cleared as unrefreshed (no tag read; stored value not refreshed)" + (wasAlreadyCleared ? " — already stale, recheck confirms." : "."));
            }
            else if (preRuleSlots.TryGetValue(key, out var preSlot) &&
                (!string.Equals(post.Material, preSlot.Material, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(post.Color, preSlot.Color, StringComparison.OrdinalIgnoreCase)))
            {
                Program.Log($"[u1-rfid-recheck] Printer '{Name}': slot {channel.Index + 1}: changed (new stored value {post.Material} {post.Color}).");
            }
            else
            {
                Program.Log($"[u1-rfid-recheck] Printer '{Name}': slot {channel.Index + 1}: unchanged ({post.Material} {post.Color}).");
            }
        }
    }

    private AmsState KeepFilament(AmsState next)
    {
        _filamentCache = next;
        _filamentCacheAt = DateTime.UtcNow;
        return next;
    }

    /// <summary>2026.1122.1759-printer-controls: pure parse of
    /// a `print_task_config` object (+ optional
    /// `filament_detect` cross-check) into the existing
    /// `AmsState` wire shape. Same Known semantics as the
    /// Bambu parse: Known=true only with exactly one
    /// populated slot; several populated slots list every
    /// slot but report Known=false (no single loaded
    /// filament can be picked from this data alone). Slot
    /// ids are the 0-based tool indices ("0".."3") on every
    /// printer (contract §F.3) — the Bambu adapter already
    /// reports 0-based tray ids, and the dashboard's
    /// ams_slot_a_form assumes 0-based input. The
    /// touchscreen slot number (1-4) is a display rule only
    /// (index + 1), never the wire value. The cross-check
    /// only speaks when the tag carries real data
    /// (MAIN_TYPE != "NONE"): a blank NONE placeholder is
    /// "no tag", not a disagreement, and never overrides
    /// print_task_config. Returns the state plus the first
    /// disagreement found, or null. Never throws.</summary>
    internal static (AmsState State, string? Disagreement) ParseU1Filament(JsonElement ptc, JsonElement? fd)
    {
        var observed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        AmsState Unknown(string detail) => new() { Known = false, Detail = detail, AmsObservedUnix = observed };
        try
        {
            if (ptc.ValueKind != JsonValueKind.Object)
                return (Unknown("print_task_config on the U1 has an unfamiliar shape (not an object); filament is unverifiable."), null);
            var types = StringArray(ptc, "filament_type");
            var colors = StringArray(ptc, "filament_color_rgba");
            var exists = BoolArray(ptc, "filament_exist");
            if (types is null || colors is null || exists is null)
                return (Unknown("print_task_config on the U1 is missing filament_type, filament_color_rgba, or filament_exist arrays; filament is unverifiable."), null);
            if (types.Count == 0 || types.Count > 4 || types.Count != colors.Count || types.Count != exists.Count)
                return (Unknown($"print_task_config filament arrays have mismatched lengths (type {types.Count}, color {colors.Count}, exist {exists.Count}); filament is unverifiable."), null);
            if (types.Any(t => string.IsNullOrWhiteSpace(t)))
                return (Unknown("print_task_config on the U1 carries an empty filament_type entry; filament is unverifiable."), null);
            var subs = StringArray(ptc, "filament_sub_type");
            var vendors = StringArray(ptc, "filament_vendor");
            if ((subs is not null && subs.Count != types.Count) || (vendors is not null && vendors.Count != types.Count))
                return (Unknown("print_task_config filament arrays have mismatched lengths; filament is unverifiable."), null);

            var slots = new List<AmsSlot>();
            var slotChannels = new List<int>();
            var detailParts = new List<string>();
            for (var i = 0; i < types.Count; i++)
            {
                var type = types[i].Trim();
                var sub = subs is not null ? subs[i].Trim() : "";
                if (string.Equals(sub, "NONE", StringComparison.OrdinalIgnoreCase)) sub = "";
                var vendor = vendors is not null ? vendors[i].Trim() : "";
                if (string.Equals(vendor, "NONE", StringComparison.OrdinalIgnoreCase)) vendor = "";
                var empty = string.Equals(type, "NONE", StringComparison.OrdinalIgnoreCase) || !exists[i];
                if (empty) continue;
                var material = sub.Length > 0 ? type + " " + sub : type;
                var color = RgbaToRgb(colors[i].Trim());
                slots.Add(new AmsSlot
                {
                    // U1 TOOL ASSIGNMENT (2026.1125.1765,
                    // contract §F.3): the wire slot id is the
                    // 0-based TOOL INDEX, not the touchscreen
                    // slot number. Reporting (i + 1) here made
                    // a live T1 tray read as "2", which the
                    // dashboard wrote as "A3" and the bridge
                    // mapped to tool T2 — the off-by-one that
                    // held the Bench-Car and 6-hangers jobs.
                    // The touchscreen number (i + 1) is a
                    // display rule only, applied by the
                    // dashboard when it renders the tray.
                    Slot = i.ToString(CultureInfo.InvariantCulture),
                    Material = material,
                    Color = color,
                });
                slotChannels.Add(i);
                detailParts.Add($"slot {i + 1} {material}{(vendor.Length > 0 ? $" ({vendor})" : "")}");
            }

            // RFID DUPLICATE CLAIM (2026.1206.1803, Marlena
            // Dec 6 10:06 — the Nov 29 plan, never built):
            // per-channel RFID tag PRESENCE from
            // filament_detect.info[].MAIN_TYPE ("NONE" or
            // blank = no tag on that channel). The bridge
            // does NOT have tag UIDs — Moonraker's
            // filament_detect carries no UID the bridge
            // reads (only MAIN_TYPE + RGB_1), and no UID
            // is captured anywhere on the U1 path — so a
            // "same UID on two heads" check is impossible
            // here (it needs a live payload capture of
            // filament_detect.info[] first, to learn whether
            // a UID field exists at all). What IS
            // detectable with the data the bridge has: an
            // UNTAGGED head reporting the exact
            // material+colour of a TAGGED head's spool — it
            // inherited that head's identity (a stale RFID
            // read), because one physical spool cannot be
            // in two heads and a generic spool has no tag
            // to agree with. Two tagged heads with the same
            // identity, and two untagged heads with the same
            // identity, are genuine duplicates and NEVER
            // hold (different spools of the same filament
            // are normal — same as the Dec 5 AMS duplicate
            // rule). Live case: U1 T2 (slot 3, red generic
            // PLA, no tag) vs T3 (slot 4, white RFID
            // Snapmaker spool), both reporting "PLA
            // SnapSpeed White" — the untagged slot 3
            // inherited slot 4's identity.
            string? duplicateConflict = null;
            if (fd is not null && fd.Value.ValueKind == JsonValueKind.Object &&
                fd.Value.TryGetProperty("info", out var fdInfo) && fdInfo.ValueKind == JsonValueKind.Array)
            {
                var tagged = new bool[types.Count];
                for (var i = 0; i < types.Count && i < fdInfo.GetArrayLength(); i++)
                {
                    var entry = fdInfo[i];
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var mt = entry.TryGetProperty("MAIN_TYPE", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString() ?? "" : "";
                    tagged[i] = !string.IsNullOrWhiteSpace(mt) &&
                        !string.Equals(mt.Trim(), "NONE", StringComparison.OrdinalIgnoreCase);
                }
                for (var a = 0; a < slots.Count && duplicateConflict is null; a++)
                {
                    for (var b = a + 1; b < slots.Count && duplicateConflict is null; b++)
                    {
                        if (!string.Equals(slots[a].Material, slots[b].Material, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.Equals(slots[a].Color, slots[b].Color, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var aTagged = tagged[slotChannels[a]];
                        var bTagged = tagged[slotChannels[b]];
                        if (aTagged == bTagged)
                            continue;
                        var untagged = aTagged ? b : a;
                        var taggedIdx = aTagged ? a : b;
                        // U1 STALE-RFID HARDENING (2026.1206.1808-
                        // u1-rfid-hardening, CONTRACT.md §F.3):
                        // the inheriting (untagged) slot is
                        // marked stale — its material and colour
                        // are cleared to "" (unknown, never the
                        // inherited values) and the slot carries
                        // Stale = true. The tagged head's claim
                        // is trusted (first claim wins) and is
                        // left exactly as reported. The stale
                        // slot STAYS in the Slots list so the
                        // dashboard can display it, and it is
                        // never matched on (LiveHeadForJob /
                        // LiveTraysFromSlots skip stale slots;
                        // the pre-send verifier refuses a send
                        // pinned to one). The Detail's
                        // toolhead list is updated to match, so
                        // the push never still names the stale
                        // slot's inherited filament as loaded.
                        // A power cycle does NOT clear this read
                        // (Dec 6, 13:10 — the stale read
                        // survived the power cycle), so the
                        // sentence names the real fix: setting
                        // the toolhead's filament on the
                        // dashboard printer card.
                        var spoolDesc = $"{slots[a].Material} {slots[a].Color}";
                        slots[untagged] = slots[untagged] with { Material = "", Color = "", Stale = true };
                        detailParts[untagged] = $"slot {slotChannels[untagged] + 1} (stale RFID read — filament unknown)";
                        duplicateConflict = $"slot {slotChannels[untagged] + 1} (no RFID tag) reports the same filament as slot {slotChannels[taggedIdx] + 1} (RFID-tagged): {spoolDesc} — one spool cannot be in two toolheads, so slot {slotChannels[untagged] + 1} inherited the tagged head's identity (stale RFID read). Set slot {slotChannels[untagged] + 1}'s filament on the dashboard printer card to correct it.";
                    }
                }
            }

            string? disagreement = null;
            if (fd is not null && fd.Value.ValueKind == JsonValueKind.Object &&
                fd.Value.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Array)
            {
                var n = Math.Min(info.GetArrayLength(), types.Count);
                for (var i = 0; i < n && disagreement is null; i++)
                {
                    var entry = info[i];
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var mainType = entry.TryGetProperty("MAIN_TYPE", out var mt) && mt.ValueKind == JsonValueKind.String
                        ? mt.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(mainType) ||
                        string.Equals(mainType, "NONE", StringComparison.OrdinalIgnoreCase))
                        continue; // no tag on this channel: nothing to check
                    if (!string.Equals(mainType.Trim(), types[i].Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        disagreement = $"slot {i + 1}: print_task_config says '{types[i].Trim()}', filament_detect tag says '{mainType.Trim()}'";
                        break;
                    }
                    if (entry.TryGetProperty("RGB_1", out var rgb) && rgb.ValueKind == JsonValueKind.Number &&
                        rgb.TryGetInt32(out var rgbInt))
                    {
                        var tagHex = (rgbInt & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
                        var ptcHex = RgbaToRgb(colors[i].Trim());
                        if (ptcHex.Length == 6 && !string.Equals(tagHex, ptcHex, StringComparison.OrdinalIgnoreCase))
                        {
                            disagreement = $"slot {i + 1}: print_task_config color #{ptcHex}, filament_detect tag color #{tagHex}";
                            break;
                        }
                    }
                }
            }

            AmsState state;
            if (slots.Count == 0)
                state = new() { Known = false, Detail = "U1 print_task_config: no filament reported loaded on any toolhead.", AmsObservedUnix = observed };
            else if (slots.Count == 1)
                state = new() { Known = true, Material = slots[0].Material, Color = slots[0].Color, Detail = $"U1 print_task_config: {detailParts[0]}.", Slots = slots, AmsObservedUnix = observed };
            else
                // The duplicate-claim conflict rides in the
                // Detail, which the status push sends to the
                // dashboard (DashboardClient ams.detail) — so
                // the dashboard can hold on it naming both
                // toolheads, instead of believing two white
                // heads. A conflict is a report, not a
                // refusal — but the stale slot is NOT reported
                // as the printer states it: its material and
                // colour are cleared and it carries Stale =
                // true (2026.1206.1808-u1-rfid-hardening), so
                // nothing downstream can match on the
                // inherited identity. The tagged head's claim
                // stands as reported.
                state = new() { Known = false, Detail = $"U1 print_task_config: {slots.Count} toolheads loaded ({string.Join(", ", detailParts)}). No single loaded filament can be picked, so AMS is reported as unknown rather than guessed." + (duplicateConflict is not null ? $" {duplicateConflict}" : ""), Slots = slots, AmsObservedUnix = observed };
            // The conflict is also the disagreement when no
            // per-channel disagreement exists, so it is
            // logged through the existing cross-check channel
            // (deduplicated by the caller, like every other
            // disagreement) instead of needing a new one.
            return (state, disagreement ?? duplicateConflict);
        }
        catch
        {
            return (Unknown("print_task_config on the U1 could not be read; filament is unverifiable."), null);
        }
    }

    /// <summary>U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD
    /// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md
    /// §F.3): one loaded channel's stored value exactly
    /// as the printer reports it in print_task_config
    /// (+ filament_detect tag presence) — BEFORE the
    /// duplicate detector runs, so the load-clear rule
    /// can compare the printer's stored value against
    /// the last-known value from before an unload.
    /// Tagged is null when filament_detect carries no
    /// info for the channel: tag presence is UNKNOWN,
    /// and the rule never clears on an unknown tag.
    /// Only channels with filament loaded are returned
    /// (an unloaded channel has no stored value to
    /// compare — its absence is itself the signal).</summary>
    internal sealed record U1RawChannel(int Index, string Material, string Color, bool? Tagged);

    /// <summary>U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD:
    /// the printer's stored per-channel values, read
    /// straight from print_task_config +
    /// filament_detect with the same guards and the
    /// same material/colour/tag computation as
    /// ParseU1Filament's slot builder and duplicate
    /// block. Null when the reply is malformed (the
    /// parse already reports it unverifiable) — the
    /// rule does not run on a malformed read. Empty
    /// list when the reply is well-formed and nothing
    /// is loaded. Never throws.</summary>
    internal static List<U1RawChannel>? ExtractU1RawChannels(JsonElement ptc, JsonElement? fd)
    {
        try
        {
            if (ptc.ValueKind != JsonValueKind.Object) return null;
            var types = StringArray(ptc, "filament_type");
            var colors = StringArray(ptc, "filament_color_rgba");
            var exists = BoolArray(ptc, "filament_exist");
            if (types is null || colors is null || exists is null) return null;
            if (types.Count == 0 || types.Count > 4 || types.Count != colors.Count || types.Count != exists.Count) return null;
            if (types.Any(t => string.IsNullOrWhiteSpace(t))) return null;
            var subs = StringArray(ptc, "filament_sub_type");
            var vendors = StringArray(ptc, "filament_vendor");
            if ((subs is not null && subs.Count != types.Count) || (vendors is not null && vendors.Count != types.Count)) return null;
            var tagged = new bool?[types.Count];
            if (fd is not null && fd.Value.ValueKind == JsonValueKind.Object &&
                fd.Value.TryGetProperty("info", out var fdInfo) && fdInfo.ValueKind == JsonValueKind.Array)
            {
                for (var i = 0; i < types.Count && i < fdInfo.GetArrayLength(); i++)
                {
                    var entry = fdInfo[i];
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var mt = entry.TryGetProperty("MAIN_TYPE", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString() ?? "" : "";
                    tagged[i] = !string.IsNullOrWhiteSpace(mt) &&
                        !string.Equals(mt.Trim(), "NONE", StringComparison.OrdinalIgnoreCase);
                }
            }
            var raw = new List<U1RawChannel>();
            for (var i = 0; i < types.Count; i++)
            {
                var type = types[i].Trim();
                var sub = subs is not null ? subs[i].Trim() : "";
                if (string.Equals(sub, "NONE", StringComparison.OrdinalIgnoreCase)) sub = "";
                var empty = string.Equals(type, "NONE", StringComparison.OrdinalIgnoreCase) || !exists[i];
                if (empty) continue;
                var material = sub.Length > 0 ? type + " " + sub : type;
                raw.Add(new U1RawChannel(i, material, RgbaToRgb(colors[i].Trim()), tagged[i]));
            }
            return raw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD
    /// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md
    /// §F.3, Marlena Dec 6 13:37 — her design): whenever
    /// a filament load — or a printer boot re-read —
    /// happens for a channel and the tag is NOT
    /// successfully refreshed (no tag read,
    /// empty/unofficial result), the stored spool value
    /// for that channel is FORCE-REMOVED (cleared to
    /// empty/unknown, flagged stale), not kept. The
    /// printer-side sticky guard does the opposite
    /// (keeps the old value); this layer does the
    /// opposite. A plain unload already fires a clear
    /// event in the printer's own code — the power
    /// cycle never did, because the filament stayed
    /// loaded — so one unload/reload of the tagless
    /// spool should clear the stuck value even on
    /// current firmware, unless the antenna
    /// cross-reads the neighbouring tag again during
    /// the reload scan.
    ///
    /// LOAD EVENT: a channel's filament_exist going
    /// false→true. On a load event with NO tag
    /// (filament_detect MAIN_TYPE NONE/blank): when
    /// the printer's stored (material, colour) is the
    /// SAME as the last-known value from before the
    /// unload, it was not refreshed — the channel is
    /// reported CLEARED (material "", colour "",
    /// Stale = true, with a Detail sentence naming
    /// it) and the stored value is NOT passed through.
    /// When the stored value DIFFERS from the
    /// pre-unload value, it is a fresh operator set —
    /// accepted and reported, not stale.
    ///
    /// BOOT / SESSION RE-READ (power-cycle recheck,
    /// Marlena Dec 6 13:47 — this REPLACES the earlier
    /// boot rule, which was limited to already-known-
    /// stale channels): when the bridge detects a
    /// printer power cycle (offline → back online) it
    /// runs a fresh RFID recheck on every loaded channel
    /// once (FILAMENT_DT_UPDATE per channel + a fresh
    /// objects read — see RunPowerCycleRfidRecheckAsync),
    /// idle only. After a recheck, the results ARE the
    /// fresh read, so the clear rule applies to ALL
    /// channels based on the recheck outcome: any
    /// channel that comes back with no tag and the same
    /// stored value it had before the cycle is cleared,
    /// whether or not it was stale before. The dashboard
    /// correction + re-assertion already covers the boot
    /// case for everything else, and the recheck never
    /// runs while printing (the idle gate skips that
    /// cycle outright — nothing is deferred into the
    /// print).
    ///
    /// HONEST LIMIT: this stops the value ever
    /// re-sticking after an EMPTY read, but not an
    /// ACTIVE cross-read — if the antenna keeps
    /// picking up the neighbouring tag on every scan,
    /// the read "succeeds" (official, fresh) with the
    /// wrong tag, so the value is refreshed-with-white
    /// rather than unrefreshed. That case is what the
    /// duplicate-claim hardening is for (two channels
    /// reporting the same tag = one is wrong) plus the
    /// re-assertion of the manual correction.
    ///
    /// STEADY STATE (no load event, no fresh session):
    /// passes through as today. A tagless spool that
    /// was loaded long ago and never unloaded keeps
    /// reporting — this rule fires on LOAD / RE-READ
    /// events only, never on ordinary polls. On bridge
    /// restart the previous state is empty — no load
    /// event is inferred on the first read, and nothing
    /// is ever cleared on a first poll. A tagged reload
    /// keeps its value. Never throws; a fault returns
    /// the state unchanged (and the snapshot is left
    /// alone, so the next poll can still decide).</summary>
    internal AmsState ApplyLoadClearRule(AmsState state, IReadOnlyList<U1RawChannel> raw, bool recheckRan)
    {
        try
        {
            if (state.Slots is null) return state;
            var slots = state.Slots.ToList();
            var cleared = new List<string>();
            foreach (var channel in raw)
            {
                var prev = _prevU1Channels.TryGetValue(channel.Index, out var p) ? p : null;
                var loadEvent = prev is not null && !prev.Present;
                var recheckUnrefreshed = recheckRan && prev is not null && prev.Present;
                if (!loadEvent && !recheckUnrefreshed) continue;
                if (channel.Tagged is not false) continue; // tagged, or tag unknown — never clear
                if (prev is null) continue; // first-seen channel: never clear on a first poll
                if (!string.Equals(channel.Material, prev.Material, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(channel.Color, prev.Color, StringComparison.OrdinalIgnoreCase))
                    continue; // the stored value changed across the unload / re-read: a fresh operator set — accept it
                var slotIdx = slots.FindIndex(s => s.Slot == channel.Index.ToString(CultureInfo.InvariantCulture));
                if (slotIdx < 0) continue; // printer says loaded but no reported slot (cannot happen from the same reply)
                slots[slotIdx] = slots[slotIdx] with { Material = "", Color = "", Stale = true };
                cleared.Add(loadEvent
                    ? $"slot {channel.Index + 1}: no tag read on load — stored value cleared, not kept."
                    : $"slot {channel.Index + 1}: no tag read on power-cycle recheck — stored value cleared, not kept.");
            }
            // Snapshot: present channels take the printer's
            // raw values + the FINAL reported stale flag;
            // absent channels keep their last-known values
            // and are marked not-present, so the next reload
            // compares against the value from before the
            // unload.
            var present = new HashSet<int>(raw.Select(c => c.Index));
            foreach (var channel in raw)
            {
                var slotIdx = slots.FindIndex(s => s.Slot == channel.Index.ToString(CultureInfo.InvariantCulture));
                var reportedStale = slotIdx >= 0 && slots[slotIdx].Stale;
                _prevU1Channels[channel.Index] = new U1PrevChannel(
                    channel.Material, channel.Color, channel.Tagged ?? false, reportedStale, Present: true);
            }
            foreach (var key in _prevU1Channels.Keys.ToList())
            {
                if (present.Contains(key)) continue;
                var p = _prevU1Channels[key];
                _prevU1Channels[key] = p with { Present = false };
            }
            if (cleared.Count == 0) return state;
            var detail = state.Detail;
            if (detail.Length > 0 && !detail.EndsWith(".", StringComparison.Ordinal)) detail += ".";
            detail += " " + string.Join(" ", cleared);
            var next = state with { Slots = slots, Detail = detail.Trim() };
            if (state.Known && slots.Count == 1)
                next = next with { Known = false, Material = "", Color = "" };
            return next;
        }
        catch
        {
            return state;
        }
    }

    internal void ResetLoadClearForTest() => _prevU1Channels.Clear();

    private static List<string>? StringArray(JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String) return null;
            list.Add(e.GetString() ?? "");
        }
        return list;
    }

    private static List<bool>? BoolArray(JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<bool>();
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            list.Add(e.GetBoolean());
        }
        return list;
    }

    /// <summary>"RRGGBBAA" → "RRGGBB" (trailing alpha
    /// stripped), "RRGGBB" → itself, both upper-cased.
    /// Anything else (wrong length, non-hex) → "" — the
    /// slot stays populated with an unknown color rather
    /// than poisoning the whole read.</summary>
    internal static string RgbaToRgb(string rgba)
    {
        var v = (rgba ?? "").Trim().TrimStart('#');
        if (v.Length == 8 && v.All(Uri.IsHexDigit)) return v[..6].ToUpperInvariant();
        if (v.Length == 6 && v.All(Uri.IsHexDigit)) return v.ToUpperInvariant();
        return "";
    }

    // 2026.1122.1759-printer-controls — HEATER MAX TEMPS.
    // `set_temp` on the U1 clamps to the heater's own
    // `max_temp` from configfile (never hardcoded). Same
    // configfile query as the nozzle diameters, same
    // 10-minute cache. A heater with no max_temp is
    // refused at execution time, never guessed.
    private Dictionary<string, double> _heaterMaxCache = new();
    private DateTime _heaterMaxCacheAt = DateTime.MinValue;

    public async Task<Dictionary<string, double>> QueryHeaterMaxTempsAsync(CancellationToken ct)
    {
        if (_heaterMaxCache.Count > 0 && DateTime.UtcNow - _heaterMaxCacheAt < TimeSpan.FromMinutes(10))
            return new Dictionary<string, double>(_heaterMaxCache);
        var found = new Dictionary<string, double>();
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get,
                    b + "/printer/objects/query?configfile"), ct);
            if (res is null)
                return found;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return found;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status) ||
                !status.TryGetProperty("configfile", out var configfile))
                return found;
            found = ParseHeaterMaxTemps(configfile);
        }
        catch
        {
            return found;
        }
        if (found.Count > 0)
        {
            _heaterMaxCache = new Dictionary<string, double>(found);
            _heaterMaxCacheAt = DateTime.UtcNow;
        }
        return found;
    }

    internal static Dictionary<string, double> ParseHeaterMaxTemps(JsonElement configfile)
    {
        var found = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            JsonElement sections = configfile;
            if (configfile.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                sections = cfg;
            foreach (var name in new[] { "extruder", "extruder1", "extruder2", "extruder3", "heater_bed" })
            {
                if (!sections.TryGetProperty(name, out var sec) || sec.ValueKind != JsonValueKind.Object)
                    continue;
                if (sec.TryGetProperty("max_temp", out var mt) && mt.ValueKind == JsonValueKind.Number &&
                    mt.TryGetDouble(out var max) && max > 0)
                    found[name] = max;
            }
        }
        catch
        {
            // A malformed section never takes the whole map down.
        }
        return found;
    }

    // 2026.1122.1759-printer-controls — G-CODE HELP PROBE.
    // GET /printer/gcode/help lists the commands this
    // firmware defines. `exclude_object` runs only when
    // [exclude_object] is configured (the command is listed
    // only then), and the AUTO_FEEDING load/unload runs only
    // when the native command is listed. A probe failure
    // returns null = unknown: the caller proceeds and the
    // printer's own answer decides (fail-open on probe
    // error, fail-closed on a definitive absence).
    private HashSet<string>? _gcodeHelpCache;
    private bool _toolheadCorrectionProbeLogged;
    private DateTime _gcodeHelpCacheAt = DateTime.MinValue;

    public async Task<HashSet<string>?> QueryGcodeHelpAsync(CancellationToken ct)
    {
        if (_gcodeHelpCache is not null && DateTime.UtcNow - _gcodeHelpCacheAt < TimeSpan.FromMinutes(10))
            return _gcodeHelpCache;
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/gcode/help"), ct);
            if (res is null)
                return null;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var parsed = ParseGcodeHelp(doc.RootElement);
            if (parsed is not null)
            {
                _gcodeHelpCache = parsed;
                _gcodeHelpCacheAt = DateTime.UtcNow;
            }
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    internal static HashSet<string>? ParseGcodeHelp(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("result", out var result)) return null;
            if (result.ValueKind != JsonValueKind.Object) return null;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in result.EnumerateObject())
                set.Add(prop.Name.Trim().ToUpperInvariant());
            return set;
        }
        catch
        {
            return null;
        }
    }

    // 2026.1122.1759-printer-controls — MOTION READBACK.
    // `gcode_move` (speed_factor / extrude_factor) + the
    // active toolhead + the part fan, so a speed/flow/fan
    // set verifies on the next status tick. Fan objects are
    // DISCOVERED (objects/list, 10-minute cached): the
    // stock `fan` object first, then any `fan_generic *`
    // (the U1's part fans may live there — named fans are
    /// HELD for the set side until probed, but a discovered
    /// fan still reports its speed here). Moonraker silently
    /// omits unknown objects, so a missing fan reads as
    /// unknown, never guessed. Fresh on every call (the
    /// values move during a print); only the discovery is
    /// cached.
    // 2026.1206.2252-fan-active-toolhead — the PART fan
    // reported is the ACTIVE toolhead's, not `fan` by
    // default. The live U1 (objects/list, Nov 23, 2026)
    // has FOUR part-cooling fans: `fan` (toolhead 0 /
    // extruder) + `fan_generic e1_fan` / `e2_fan` /
    // `e3_fan` (toolheads 1–3). The old code read `fan`
    // whenever present and only fell back when `fan` was
    // ABSENT — so a print on T1–T3 reported T0's fan (0
    // while T0 idles) and the card showed "Fan 0%" while
    // the real part fan ran. The old fallback also took
    // the FIRST fan_generic in query order, which on the
    // live U1 is `cavity_fan` — a chamber fan, not a part
    // fan. See ParseMotion / PartFanSpeed below.
    public sealed record U1Motion(double? SpeedFactor, double? ExtrudeFactor, double? FanPercent, string ActiveExtruder);

    private List<string> _fanObjectCache = new();
    private DateTime _fanObjectCacheAt = DateTime.MinValue;

    public async Task<U1Motion> QueryMotionAsync(CancellationToken ct)
    {
        try
        {
            var fanNames = await QueryFanObjectNamesAsync(ct);
            var wanted = new List<string> { "gcode_move", "toolhead", "fan" };
            foreach (var f in fanNames)
                if (!wanted.Contains(f, StringComparer.OrdinalIgnoreCase))
                    wanted.Add(f);
            var query = string.Join("&", wanted.Select(w => Uri.EscapeDataString(w)));
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/objects/query?" + query), ct);
            if (res is null)
                return new U1Motion(null, null, null, "");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return new U1Motion(null, null, null, "");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return new U1Motion(null, null, null, "");
            return ParseMotion(status);
        }
        catch
        {
            return new U1Motion(null, null, null, "");
        }
    }

    private async Task<List<string>> QueryFanObjectNamesAsync(CancellationToken ct)
    {
        if (_fanObjectCache.Count > 0 && DateTime.UtcNow - _fanObjectCacheAt < TimeSpan.FromMinutes(10))
            return new List<string>(_fanObjectCache);
        var found = new List<string>();
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/objects/list"), ct);
            if (res is null)
                return found;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return found;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("objects", out var objects) ||
                objects.ValueKind != JsonValueKind.Array)
                return found;
            foreach (var o in objects.EnumerateArray())
            {
                var name = o.GetString() ?? "";
                if (name == "fan" || name.StartsWith("fan_generic ", StringComparison.Ordinal))
                    found.Add(name);
            }
        }
        catch
        {
            return found;
        }
        if (found.Count > 0)
        {
            _fanObjectCache = new List<string>(found);
            _fanObjectCacheAt = DateTime.UtcNow;
        }
        return found;
    }

    internal static U1Motion ParseMotion(JsonElement status)
    {
        try
        {
            double? Num(JsonElement obj, string field)
            {
                if (!obj.TryGetProperty(field, out var v)) return null;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                return null;
            }
            double? speed = null, extrude = null, fan = null;
            var active = "";
            if (status.TryGetProperty("gcode_move", out var gm) && gm.ValueKind == JsonValueKind.Object)
            {
                speed = Num(gm, "speed_factor");
                extrude = Num(gm, "extrude_factor");
            }
            if (status.TryGetProperty("toolhead", out var th) && th.ValueKind == JsonValueKind.Object &&
                th.TryGetProperty("extruder", out var ex) && ex.ValueKind == JsonValueKind.String)
                active = ex.GetString() ?? "";
            // 2026.1206.2252-fan-active-toolhead: the ACTIVE
            // toolhead's part fan (PartFanSpeed below), never
            // `fan` by default — see the comment there.
            fan = PartFanSpeed(status, active);
            return new U1Motion(speed, extrude, fan, active);
        }
        catch
        {
            return new U1Motion(null, null, null, "");
        }
    }

    /// <summary>2026.1206.2252-fan-active-toolhead: the
    /// part-cooling fan speed for the ACTIVE toolhead.
    /// The live U1 (Moonraker objects/list, Nov 23, 2026)
    /// has FOUR part fans: `fan` (toolhead 0 / extruder)
    /// + `fan_generic e1_fan` / `e2_fan` / `e3_fan`
    /// (toolheads 1–3). The old code read `fan` whenever
    /// present and only fell back when `fan` was ABSENT,
    /// so a print on T1–T3 reported T0's fan — 0 while
    /// T0 idles — and the card showed "Fan 0%" while the
    /// real part fan ran (Dec 6, 2026: the 6-hangers print
    /// ran on T2 with its part fan going, card stuck at
    /// Fan 0%). The old fallback also took the FIRST
    /// fan_generic in query order, which on the live U1
    /// is `cavity_fan` — a chamber fan, not a part fan.
    /// Now: the active toolhead's part fan; if that
    /// object is absent (or carries no speed), the first
    /// PART fan in toolhead order (`fan`, e1_fan, e2_fan,
    /// e3_fan). `cavity_fan` / `exhaust_fan` /
    /// `circulation_fan` are never part fans and are
    /// never reported here. A part fan that is genuinely
    /// off reports 0 (first layers) — 0 is a real value,
    /// not a fallback trigger. Null = no part fan
    /// reported, never a guessed value.</summary>
    private static double? PartFanSpeed(JsonElement status, string activeExtruder)
    {
        var wanted = activeExtruder switch
        {
            "extruder1" => "fan_generic e1_fan",
            "extruder2" => "fan_generic e2_fan",
            "extruder3" => "fan_generic e3_fan",
            _ => "fan",
        };
        if (status.TryGetProperty(wanted, out var wantObj) && wantObj.ValueKind == JsonValueKind.Object)
        {
            var v = FanSpeed(wantObj);
            if (v is not null) return v;
        }
        foreach (var name in new[] { "fan", "fan_generic e1_fan", "fan_generic e2_fan", "fan_generic e3_fan" })
        {
            if (string.Equals(name, wanted, StringComparison.Ordinal)) continue;
            if (status.TryGetProperty(name, out var obj) && obj.ValueKind == JsonValueKind.Object)
            {
                var v = FanSpeed(obj);
                if (v is not null) return v;
            }
        }
        return null;
    }

    private static double? FanSpeed(JsonElement fanObj)
    {
        if (fanObj.TryGetProperty("speed", out var s) && s.ValueKind == JsonValueKind.Number &&
            s.TryGetDouble(out var d))
            return Math.Clamp(d * 100.0, 0, 100);
        return null;
    }

    // FLUIDD SLICE 1 — Moonraker thermals / files / history.
    // Object names are DISCOVERED, not assumed: objects/list
    // is queried first and only temperature-bearing objects
    // actually present are queried (extruder*, heater_bed,
    // temperature_sensor*). The screenshot's "Cavity" sensor
    // has no assumed object name — if discovery does not
    // find it, it is simply absent (unknown), never invented.
    // Display names are derived from the object name
    // (heater_bed -> "Heater Bed", temperature_sensor X -> X,
    // extruder -> "Extruder", extruder1 -> "Extruder1").
    // Any failure yields an empty list (thermals) — never a
    // guessed temperature. Files/history are 5-minute cached
    // and keep their last good values on a transient failure;
    // null means never successfully fetched (dashboard
    // renders "Not available").
    //
    // THERMALS FIX (2026.1206.2158, Marlena Dec 6): the old
    // discovery rule StartsWith("extruder") also caught
    // `extruder_offset_calibration` — a Klipper calibration
    // object with no temperature field — which then became a
    // ThermalReading with null actual/target and rendered on
    // the dashboard Temperature table as
    // "Extruder_offset_calibration | Actual: Unknown". Two
    // layers stop it: IsWantedThermalObject matches exact
    // heater names (extruder, extruder + digits only), and
    // ParseThermalStatus drops any object with no temperature
    // number, so a non-thermal object can never become a
    // reading even if discovery ever admits one.
    private List<PrinterFile>? _filesCache;
    private DateTime _filesCacheAt = DateTime.MinValue;
    private List<JobHistoryEntry>? _historyCache;
    private DateTime _historyCacheAt = DateTime.MinValue;

    /// <summary>Whether a Moonraker object name is a real
    /// heater / temperature sensor worth querying. Extruder
    /// heaters are exactly `extruder` or `extruder` followed
    /// by digits only (extruder1–extruder3 on the U1) — never
    /// a prefix match, which also catches calibration
    /// objects such as `extruder_offset_calibration`.</summary>
    internal static bool IsWantedThermalObject(string name)
    {
        if (name == "heater_bed") return true;
        if (name == "extruder") return true;
        if (name.StartsWith("extruder", StringComparison.Ordinal))
        {
            var rest = name["extruder".Length..];
            if (rest.Length > 0 && rest.All(char.IsDigit)) return true;
        }
        if (name.StartsWith("temperature_sensor", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Parse a Moonraker objects/query `status`
    /// object into thermal readings. An object with no
    /// `temperature` number is not a thermal object (e.g. a
    /// calibration object) and is skipped — it must never
    /// become a reading with a null actual that renders
    /// "Unknown" on the dashboard. Target stays null for
    /// sensors, which have no target.</summary>
    internal static List<ThermalReading> ParseThermalStatus(JsonElement status)
    {
        var found = new List<ThermalReading>();
        foreach (var obj in status.EnumerateObject())
        {
            if (obj.Value.ValueKind != JsonValueKind.Object)
                continue;
            double? actual = null, target = null;
            if (obj.Value.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var td))
                actual = td;
            if (obj.Value.TryGetProperty("target", out var tg) && tg.ValueKind == JsonValueKind.Number && tg.TryGetDouble(out var tgd))
                target = tgd;
            if (actual is null)
                continue;
            found.Add(new ThermalReading { Name = ThermalDisplayName(obj.Name), Actual = actual, Target = target });
        }
        return found;
    }

    private static string ThermalDisplayName(string obj)
    {
        if (obj == "heater_bed") return "Heater Bed";
        if (obj.StartsWith("temperature_sensor ", StringComparison.Ordinal))
            return obj["temperature_sensor ".Length..];
        if (obj.Length > 0)
            return char.ToUpperInvariant(obj[0]) + obj[1..];
        return obj;
    }

    public async Task<List<ThermalReading>> QueryThermalsAsync(CancellationToken ct)
    {
        var found = new List<ThermalReading>();
        try
        {
            var (listRes, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/objects/list"), ct);
            if (listRes is null)
                return found;
            using var listResponse = listRes;
            if (!listResponse.IsSuccessStatusCode)
                return found;
            using var listDoc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(ct));
            if (!listDoc.RootElement.TryGetProperty("result", out var listResult) ||
                !listResult.TryGetProperty("objects", out var objects) ||
                objects.ValueKind != JsonValueKind.Array)
                return found;
            var wanted = new List<string>();
            foreach (var o in objects.EnumerateArray())
            {
                var name = o.GetString() ?? "";
                if (IsWantedThermalObject(name))
                    wanted.Add(name);
            }
            if (wanted.Count == 0)
                return found;
            var query = string.Join("&", wanted.Select(w => Uri.EscapeDataString(w)));
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/objects/query?" + query), ct);
            if (res is null)
                return found;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return found;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("status", out var status))
                return found;
            found.AddRange(ParseThermalStatus(status));
        }
        catch
        {
            return found;
        }
        return found;
    }

    /// <summary>U1 file list from Moonraker server/files/list
    /// (5-minute cache; forceRefresh re-lists immediately for
    /// the G1 start-time check). A FORCED refresh that fails
    /// returns null — the G1 check must never skip an upload
    /// on a stale list. An unforced call keeps the last good
    /// list on failure.</summary>
    public async Task<List<PrinterFile>?> QueryPrinterFilesAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if (!forceRefresh && _filesCache is not null && DateTime.UtcNow - _filesCacheAt < TimeSpan.FromMinutes(5))
            return _filesCache;
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/files/list?root=gcodes"), ct);
            if (res is null)
                return forceRefresh ? null : _filesCache;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return forceRefresh ? null : _filesCache;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array)
                return forceRefresh ? null : _filesCache;
            var files = new List<PrinterFile>();
            foreach (var f in result.EnumerateArray())
            {
                string name = "";
                if (f.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
                    name = path.GetString() ?? "";
                else if (f.TryGetProperty("filename", out var fn) && fn.ValueKind == JsonValueKind.String)
                    name = fn.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                long? size = null, modified = null;
                if (f.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var sv))
                    size = sv;
                if (f.TryGetProperty("modified", out var mod) && mod.ValueKind == JsonValueKind.Number && mod.TryGetDouble(out var mv))
                    modified = (long)mv;
                files.Add(new PrinterFile { Filename = name, Size = size, Modified = modified });
            }
            files.Sort((a, b) => (b.Modified ?? 0).CompareTo(a.Modified ?? 0));
            if (files.Count > 50)
                files = files.GetRange(0, 50);
            _filesCache = files;
            _filesCacheAt = DateTime.UtcNow;
            return _filesCache;
        }
        catch
        {
            return forceRefresh ? null : _filesCache;
        }
    }

    public async Task<List<JobHistoryEntry>?> QueryJobHistoryAsync(CancellationToken ct)
    {
        if (_historyCache is not null && DateTime.UtcNow - _historyCacheAt < TimeSpan.FromMinutes(5))
            return _historyCache;
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/history/list?limit=20"), ct);
            if (res is null)
                return _historyCache;
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return _historyCache;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("jobs", out var jobs) ||
                jobs.ValueKind != JsonValueKind.Array)
                return _historyCache;
            var entries = new List<JobHistoryEntry>();
            foreach (var j in jobs.EnumerateArray())
            {
                string name = "";
                if (j.TryGetProperty("filename", out var fn) && fn.ValueKind == JsonValueKind.String)
                    name = fn.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                string status = "";
                if (j.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                    status = st.GetString() ?? "";
                long? duration = null, started = null;
                if (j.TryGetProperty("print_duration", out var pd) && pd.ValueKind == JsonValueKind.Number && pd.TryGetDouble(out var pdv))
                    duration = (long)pdv;
                if (j.TryGetProperty("start_time", out var stt) && stt.ValueKind == JsonValueKind.Number && stt.TryGetDouble(out var stv))
                    started = (long)stv;
                entries.Add(new JobHistoryEntry { Filename = name, Status = status, Duration = duration, Started = started });
            }
            if (entries.Count > 20)
                entries = entries.GetRange(0, 20);
            _historyCache = entries;
            _historyCacheAt = DateTime.UtcNow;
            return _historyCache;
        }
        catch
        {
            return _historyCache;
        }
    }

    public async Task<(bool Ok, string Reason)> UploadFileAsync(string localPath, string fileName, CancellationToken ct)
    {
        // No-underscore rule (Nov 7, 2026): printer file names must
        // not contain "_". Sanitize the name the printer receives;
        // the local file bytes are unchanged.
        var uploadFileName = BambuAdapter.SanitizePrinterFileName(fileName);
        if (!string.Equals(uploadFileName, fileName, StringComparison.Ordinal))
            Program.Log($"[Snapmaker] Sanitized printer filename '{fileName}' -> '{uploadFileName}' for upload");
        // U1 THUMBNAILS (2026.1211.2015): guarantee the
        // uploaded G-code carries 48+300 thumbnail blocks
        // (render+inject a temp copy when missing) so the
        // U1 screen/Moonraker shows what is printing, even
        // for files sliced before the required-size fix.
        var (uploadPath, thumbInjected) = await ThumbnailRenderer.EnsureThumbnailsInGcodeAsync(localPath, ct);
        if (thumbInjected)
            Program.Log($"[Snapmaker] Injected missing U1 thumbnails (32/48/300) into '{uploadFileName}' before upload.");
        var missingUploadThumbs = ThumbnailRenderer.VerifyRequiredThumbnailsInFile(uploadPath);
        if (missingUploadThumbs.Count > 0)
            Program.Log($"[Snapmaker] U1 thumbnail verify missing {string.Join(",", missingUploadThumbs)} in '{uploadFileName}' after injection; uploading anyway, slice path must embed them.");
        else
            Program.Log($"[Snapmaker] U1 thumbnail verify passed (32/48/300) for '{uploadFileName}'.");
        try
        {
            var bytes = await File.ReadAllBytesAsync(uploadPath, ct);
            // Upload timeout scales with file size (Oct 30, 2026:
            // the shared 15s client timed out uploading the 41MB
            // collar G-code, failing the first live print). Floor
            // 180s, +5s per MB, cap 600s; status polls keep 15s.
            var uploadSeconds = Math.Min(600.0, Math.Max(180.0, 60.0 + bytes.Length / 1024.0 / 1024.0 * 5.0));
            using var uploadHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(uploadSeconds) };
            // SECOND-ADDRESS FALLBACK (2026.1129.1775): the form
            // is built fresh per address inside the builder — a
            // request (and its content) cannot be sent twice.
            var (res, failure) = await SendMoonrakerAsync(b =>
            {
                var uploadForm = new MultipartFormDataContent();
                var uploadContent = new ByteArrayContent(bytes);
                uploadContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                uploadForm.Add(uploadContent, "file", uploadFileName);
                uploadForm.Add(new StringContent("false"), "print");
                return new HttpRequestMessage(HttpMethod.Post, b + "/server/files/upload") { Content = uploadForm };
            }, ct, uploadHttp);
            if (res is null)
                return (false, failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Upload to '{Name}' failed: Moonraker did not answer at {AttemptHostsDescription}.");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return (false, $"Moonraker upload to '{Name}' answered {(int)response.StatusCode}: {Trim(await response.Content.ReadAsStringAsync(ct))}");
            // G1 UPLOAD JOURNAL (2026.1202.1785-fleet-hub-
            // parity): record the exact bytes uploaded, so a
            // later identical print can skip its upload (see
            // CachedFileReprint). Best-effort, never throws.
            try
            {
                var fullMd5 = CachedFileReprint.ComputeFileMd5(uploadPath);
                if (!string.IsNullOrEmpty(fullMd5))
                    CachedFileReprint.RecordUpload(SerialKey, uploadFileName, bytes.Length, fullMd5, plateMd5: null);
            }
            catch
            {
                // Journal is an optimization record, never a gate.
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"Upload to '{Name}' failed: {ex.Message}");
        }
        finally
        {
            if (thumbInjected)
                try { File.Delete(uploadPath); } catch { }
        }
    }

    public async Task<(bool Ok, string Reason)> StartPrintAsync(string fileName, string jobKey, CancellationToken ct, string? localPath = null, int? trayIndex = null, int?[]? trayMap = null, string? buildPlateType = null)
    {
        // No-underscore rule (Nov 7, 2026): same sanitization as
        // the upload, so the start command names exactly the file
        // that was uploaded. FARM REWRITE (2026.1117.2136, B1):
        // trayIndex is ignored here — a Moonraker start names a
        // file, not a tray; the file's own tool commands pick the
        // toolhead. (The U1 IS a 4-toolhead machine — the old
        // "single-toolhead U1" wording here was wrong; the tray
        // has no meaning for a START, not because the machine
        // has one extruder.) The parameter exists only so the
        // adapter honours the shared interface. MULTI-TRAY
        // (2026.1203.1790-multi-tray): trayMap is ignored here
        // too, for the same reason.
        var startFileName = BambuAdapter.SanitizePrinterFileName(fileName);
        if (!string.Equals(startFileName, fileName, StringComparison.Ordinal))
            Program.Log($"[Snapmaker] Sanitized printer filename '{fileName}' -> '{startFileName}' for start");
        try
        {
            var body = JsonSerializer.Serialize(new { filename = startFileName });
            var (res, failure) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Post, b + "/printer/print/start")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }, ct);
            if (res is null)
                return (false, failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Start command to '{Name}' failed: Moonraker did not answer at {AttemptHostsDescription}.");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return (false, $"Moonraker start on '{Name}' answered {(int)response.StatusCode}: {Trim(await response.Content.ReadAsStringAsync(ct))}");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"Start command to '{Name}' failed: {ex.Message}");
        }
    }

    /// <summary>Farm build: chamber/cavity light control, via
    /// Moonraker gcode SET_LED on the verified U1 light object
    /// "led cavity_led" (confirmed on the live U1, Oct 23,
    /// 2026: color_data white channel at 1.0 when on). This
    /// is a light switch only — it never passes a bed check.
    /// A dark snapshot still never auto-passes; turning the
    /// light on just makes the next snapshot actually visible
    /// so a human can confirm the bed from it. Returns
    /// (ok, reason); a failure never claims the light changed.</summary>
    public async Task<(bool Ok, string Reason)> SetCavityLedAsync(bool on, CancellationToken ct)
    {
        try
        {
            var script = on
                ? "SET_LED LED=cavity_led WHITE=1"
                : "SET_LED LED=cavity_led WHITE=0";
            var body = JsonSerializer.Serialize(new { script });
            var (res, failure) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Post, b + "/printer/gcode/script")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }, ct);
            if (res is null)
                return (false, failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Light command to '{Name}' failed: Moonraker did not answer at {AttemptHostsDescription}.");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return (false, $"Moonraker light command on '{Name}' answered {(int)response.StatusCode}: {Trim(await response.Content.ReadAsStringAsync(ct))}");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"Light command to '{Name}' failed: {ex.Message}");
        }
    }

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery):
    /// the adapter's last live report, for the wake
    /// orchestrator — the last successful Moonraker status
    /// query.</summary>
    public DateTime LastLiveReportUtc => _lastLiveQueryUtc;

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery,
    /// corrected 2026.1204-light-wake): turn the cavity light
    /// ON — never off, never a toggle. The original
    /// alternated on/off from what the wake itself last sent,
    /// so every second wake turned the light off (the same
    /// P2S-shape symptom on the U1). Moonraker reports no
    /// light state to read back, so the wake tracks what it
    /// sent; when that record already says on, nothing is
    /// sent — the fresh status the wake wants is fetched
    /// anyway by the call that follows. No motion. Only the
    /// wake orchestrator (PrinterWake) calls this.</summary>
    /// <summary>TARGETED RECOVERY (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.36): restart ONLY this printer's
    /// Moonraker connection — Moonraker is stateless HTTP,
    /// so there is no socket to restart: a fresh
    /// /printer/info query proves the printer answers
    /// again (and refreshes the learned hostname). The
    /// next status poll then sees it live. Touches
    /// nothing else. Never throws.</summary>
    public async Task<(bool Ok, string Reason)> RecoverConnectionAsync(CancellationToken ct)
    {
        var (sw, host) = await QueryPrinterInfoAsync(ct);
        if (!string.IsNullOrWhiteSpace(host))
            return (true, $"Moonraker answered /printer/info again (host '{host}').");
        if (!string.IsNullOrWhiteSpace(sw))
            return (true, "Moonraker answered /printer/info again.");
        return (false, "Moonraker did not answer /printer/info; the connection stays down.");
    }

    public async Task<(bool Ok, string Reason)> WakeLightAsync(CancellationToken ct)
    {
        if (_wakeLightOn == true)
            return (true, "Cavity light already on (per the wake's own record) — no wake command sent.");
        var (ok, reason) = await SetCavityLedAsync(true, ct);
        if (ok) _wakeLightOn = true;
        return (ok, reason);
    }

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery):
    /// jog the bed 1 mm down and back up (PrinterWake.
    /// BedJogLines, down first) as one multi-line Moonraker
    /// script. ONLY the wake orchestrator may call this, after
    /// it confirmed the printer idle with no print on the bed
    /// and no active job.</summary>
    public Task<(bool Ok, string Reason)> JogBedAsync(CancellationToken ct)
        => SendRawGcodeAsync(string.Join("\n", PrinterWake.BedJogLines), ct);

    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): the U1 has no error latch to clear —
    /// a Moonraker "error" state is cleared on the
    /// touchscreen, not by a command — so this always
    /// returns not-supported and the wake holds the job.</summary>
    public Task<(bool Ok, string Reason)> ClearLatchedErrorAsync(CancellationToken ct)
        => Task.FromResult((false, "The U1 has no error-latch clear command — clear the error on the printer's touchscreen."));

    /// <summary>AUTO BED CHECK (2026.1118.2137, B1): throttled
    /// U1 cavity-light ensure for bed-view snapshots — the U1
    /// mirror of BambuAdapter.EnsureChamberLightOnAsync, same
    /// throttling semantics (SnapshotRules.LightEnsureAction):
    /// at most once per 10 minutes while not verified on; a
    /// failed ensure is not retried inside the window; the
    /// caller still grabs the frame so a dark frame is visible
    /// instead of no frame at all. ONE REAL DIFFERENCE, stated
    /// plainly: Moonraker reports no light state to read back,
    /// so "verified on" here means the last SET_LED command
    /// was acknowledged (Moonraker 2xx) within 10 minutes —
    /// a command acknowledgement, not the independent
    /// lights_report verification the Bambu ensure gets. This
    /// is a light switch only — it never passes a bed check.</summary>
    public async Task<bool> EnsureCavityLightOnAsync(CancellationToken ct)
    {
        // No independent light state exists to verify against
        // on the U1, so the last acknowledged SET_LED doubles
        // as the verification (see the doc comment above).
        var action = SnapshotRules.LightEnsureAction(_lastLightEnsureOk, _lastLightEnsureUtc,
            _lastLightEnsureOk, _lastLightEnsureUtc, DateTime.UtcNow);
        if (action == "verified") return true;
        if (action == "blocked") return false;
        _lastLightEnsureUtc = DateTime.UtcNow;
        var (ok, reason) = await SetCavityLedAsync(true, ct);
        _lastLightEnsureOk = ok;
        if (!ok)
            Program.Log($"[Snapmaker] Cavity light ensure on '{Name}' failed ({reason}); grabbing the snapshot anyway (frame may be dark).");
        return ok;
    }

    /// <summary>AUTO-START BUILD — pause / cancel / home /
    /// resume / load / unload, all via documented Moonraker
    /// endpoints (Moonraker docs: POST /printer/print/pause,
    /// /printer/print/cancel, /printer/print/resume; home
    /// via the same /printer/gcode/script endpoint the
    /// verified SET_LED call already uses, with script
    /// "G28"). Load/unload (2026.1119.0710-resume-filament,
    /// corrected 2026.1122.1759-printer-controls, CONTRACT.md
    /// §F.1) use the same script endpoint with the NATIVE
    /// `AUTO_FEEDING EXTRUDER=&lt;n&gt; LOAD=1` / `UNLOAD=1`
    /// — first-use verification on this printer; a non-2xx
    /// answer is a failure, never claimed success. Home is
    /// executed ONLY behind the bridge's home_power_allowed
    /// gate in FarmPoller (owner A7 decision, APPROVED Nov
    /// 22, 2026) — calling HomeAsync directly bypasses that
    /// gate, so only FarmPoller may call it. Load/unload are
    /// likewise FarmPoller-only (idle gate). A failure never
    /// claims the printer changed state.</summary>
    public async Task<(bool Ok, string Reason)> PausePrintAsync(CancellationToken ct)
        => await PostMoonrakerAsync("/printer/print/pause", null, ct);

    /// <summary>2026.1119.0710-resume-filament: resume a
    /// paused print (CONTRACT.md §D.1). Moonraker docs:
    /// POST /printer/print/resume. Only FarmPoller may
    /// call this — it checks the job is paused AND the
    /// live state is paused first.</summary>
    public async Task<(bool Ok, string Reason)> ResumePrintAsync(CancellationToken ct)
        => await PostMoonrakerAsync("/printer/print/resume", null, ct);

    public async Task<(bool Ok, string Reason)> CancelPrintAsync(CancellationToken ct)
        => await PostMoonrakerAsync("/printer/print/cancel", null, ct);

    public async Task<(bool Ok, string Reason)> HomeAsync(CancellationToken ct)
        => await PostMoonrakerAsync("/printer/gcode/script",
            JsonSerializer.Serialize(new { script = "G28" }), ct);

    /// <summary>2026.1122.1759-printer-controls: load a
    /// filament on the U1 (CONTRACT.md §F.1) via the NATIVE
    /// path — Moonraker POST /printer/gcode/script with
    /// `AUTO_FEEDING EXTRUDER=&lt;n&gt; LOAD=1` (helixscreen
    /// U1 backend doc, code-verified against the U1's
    /// filament_feed.py; AUTO_FEEDING load/unload recorded
    /// there as verified live on a physical U1, firmware
    /// 20260608 — first use on THIS printer is still a
    /// first-use verification). trayIndex 0–3 NAMES THE
    /// TOOLHEAD (T0–T3 ↔ slots 1–4); a missing tray is
    /// refused, never defaulted. The old LOAD_FILAMENT macro
    /// call is DELETED, not kept as a fallback (it was
    /// unverified on the Paxx firmware). AUTO_FEEDING owns
    /// its own heating sequence — no M109 is sent ahead of
    /// it. The gcode-help probe refuses when the firmware
    /// definitively lacks AUTO_FEEDING; a probe failure
    /// proceeds and the printer's own answer decides. Only
    /// FarmPoller may call this (idle gate, as HomeAsync).
    /// material / color are logged only.</summary>
    public async Task<(bool Ok, string Reason)> LoadFilamentAsync(int? trayIndex, string? material, string? color, CancellationToken ct)
    {
        if (trayIndex is null or < 0 or > 3)
        {
            Program.Log($"[Snapmaker] Load filament refused: no toolhead named (tray_index 0–3 required, got '{trayIndex?.ToString() ?? "null"}').");
            return (false, "Load refused: no toolhead was named (tray_index 0–3 names the U1 toolhead T0–T3).");
        }
        Program.Log($"[Snapmaker] Load filament requested (toolhead T{trayIndex.Value}, material {material ?? ""}, color {color ?? ""})");
        var help = await QueryGcodeHelpAsync(ct);
        if (help is not null && !help.Contains("AUTO_FEEDING"))
            return (false, "Load refused: Moonraker's command list on this U1 does not include AUTO_FEEDING — the native load path is absent on this firmware.");
        return await PostGcodeScriptAsync(BuildAutoFeedingScript(trayIndex.Value, isLoad: true), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: unload the
    /// filament on the U1 (CONTRACT.md §F.1) via the NATIVE
    /// path — `AUTO_FEEDING EXTRUDER=&lt;n&gt; UNLOAD=1`
    /// (same source as LoadFilamentAsync).
    /// `INNER_FILAMENT_UNLOAD` is only a fallback when no
    /// slot can be resolved — this bridge always resolves
    /// the slot, so it is never sent. The old
    /// UNLOAD_FILAMENT macro call is DELETED, not kept as a
    /// fallback. Only FarmPoller may call this (idle gate).</summary>
    public async Task<(bool Ok, string Reason)> UnloadFilamentAsync(int? trayIndex, string? material, CancellationToken ct)
    {
        if (trayIndex is null or < 0 or > 3)
        {
            Program.Log($"[Snapmaker] Unload filament refused: no toolhead named (tray_index 0–3 required, got '{trayIndex?.ToString() ?? "null"}').");
            return (false, "Unload refused: no toolhead was named (tray_index 0–3 names the U1 toolhead T0–T3).");
        }
        Program.Log($"[Snapmaker] Unload filament requested (toolhead T{trayIndex.Value})");
        var help = await QueryGcodeHelpAsync(ct);
        if (help is not null && !help.Contains("AUTO_FEEDING"))
            return (false, "Unload refused: Moonraker's command list on this U1 does not include AUTO_FEEDING — the native unload path is absent on this firmware.");
        return await PostGcodeScriptAsync(BuildAutoFeedingScript(trayIndex.Value, isLoad: false), ct);
    }

    // 2026.1207-calibration-controls — U1 CALIBRATION.
    // The U1's onboard routines are touchscreen-driven
    // (Settings > Device Calibration), but two of them
    // have verified Moonraker / G-code entry points, and
    // those two are what `calibrate` runs:
    //
    //   * BED_MESH_CALIBRATE — heated bed leveling.
    //     Snapmaker's own wiki shows Snapmaker Orca's
    //     start G-code emitting exactly
    //     `BED_MESH_CALIBRATE PROBE_COUNT=11,11` for auto
    //     bed leveling before a print, so that form is
    //     the vendor's own mesh entry point. Completion
    //     is Klipper's own line "Bed Mesh state has been
    //     saved to profile [...]" (Klipper master,
    //     klippy/extras/bed_mesh.py).
    //   * SHAPER_CALIBRATE — vibration compensation /
    //     input shaping from the accelerometer. Proven
    //     on the U1 by the triage log (#913): the run
    //     reports "Set action code SHAPER_CALIBRATING",
    //     "Changed main state to SHAPER_CALIBRATE", and
    //     ends with "Shaper calibration data written to
    //     ... file" (Klipper master,
    //     klippy/extras/resonance_tester.py).
    //
    // NOT run here, and never invented: the vendor's
    // Multi-toolhead Offset Calibration and Dynamic
    // Flow Calibration have NO public G-code entry
    // point — both are touchscreen-only (Settings >
    // Device Calibration / print preferences). No
    // macro name for either was found in Snapmaker's
    // wiki, the U1 FAQ, or public sources, so no
    // command is guessed for them; they stay an
    // operator step on the printer's screen. The
    // gcode/help probe below LOGS any other
    // *CALIBRAT* command the live printer lists, so
    // the first live run can name the vendor macros
    // for a follow-up — logged, never executed
    // unreviewed.
    //
    // The mesh runs cold (no bed preheat): Klipper
    // accepts a cold mesh, and the vendor's heated
    // variant heats first on the touchscreen. Live
    // verification should compare a cold-mesh result
    // against the touchscreen's heated run before
    // anyone adds a preheat step.
    //
    // Each step's result is PERSISTED with SAVE_CONFIG
    // (a Klippy restart follows — WaitForReadyAsync
    // waits it out), because a calibration that lives
    // only for the session is lost at the next
    // restart. Completion is observed from Moonraker's
    // /server/gcode_store, not from print_stats: a
    // calibration macro does not change
    // print_stats.state, so the printer reads "idle"
    // throughout — which is exactly why FarmPoller
    // reports calibrating:true while the run is in
    // flight. Only FarmPoller may call CalibrateAsync
    // (idle gate, same as HomeAsync).
    internal const string BedMeshCalibrateScript = "BED_MESH_CALIBRATE PROBE_COUNT=11,11";
    internal const string ShaperCalibrateScript = "SHAPER_CALIBRATE";
    internal const string BedMeshCalibrateDoneMarker = "Bed Mesh state has been saved to profile";
    internal const string ShaperCalibrateDoneMarker = "Shaper calibration data written to";
    internal static readonly TimeSpan CalibrationStepTimeout = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan CalibrationHomeTimeout = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan CalibrationReadyTimeout = TimeSpan.FromSeconds(90);

    /// <summary>One Moonraker gcode_store entry: the
    /// console line Klipper printed, its Unix time, and
    /// its type ("command" for lines sent, "response"
    /// for lines Klipper printed).</summary>
    public sealed record GcodeStoreEntry(double Time, string Message, string Type);

    /// <summary>2026.1207-calibration-controls: probe the
    /// live U1 for the two calibration commands. (true,
    /// true) = both present, the run can proceed.
    /// (false, ...) names the missing one — a
    /// definitive absence refuses the run, never a
    /// guessed substitute. Null = the probe itself
    /// failed (fail-open: the printer's own answer to
    /// the script decides). Any OTHER *CALIBRAT*
    /// command the firmware lists is logged as a
    /// discovery aid for the vendor macros — logged,
    /// never executed.</summary>
    public async Task<(bool? BedMesh, bool? Shaper)> ProbeCalibrationSupportAsync(CancellationToken ct)
    {
        var help = await QueryGcodeHelpAsync(ct);
        if (help is null)
            return (null, null);
        var bedMesh = help.Contains("BED_MESH_CALIBRATE");
        var shaper = help.Contains("SHAPER_CALIBRATE");
        foreach (var cmd in help)
        {
            if (!cmd.Contains("CALIBRAT", StringComparison.Ordinal)) continue;
            if (cmd is "BED_MESH_CALIBRATE" or "SHAPER_CALIBRATE") continue;
            Program.Log($"[u1-calibrate] Discovery: this U1 lists an additional calibration command '{cmd}' — not run (unreviewed vendor macro); note it for a follow-up.");
        }
        return (bedMesh, shaper);
    }

    /// <summary>2026.1207-calibration-controls: read
    /// Moonraker's recent console lines (GET
    /// /server/gcode_store). Empty on any failure —
    /// never throws, never invents lines; the caller
    /// treats an unreadable store as unobservable,
    /// not as a completed step.</summary>
    public async Task<List<GcodeStoreEntry>> QueryGcodeStoreAsync(CancellationToken ct)
    {
        try
        {
            var (res, _) = await SendMoonrakerAsync(
                b => new HttpRequestMessage(HttpMethod.Get, b + "/server/gcode_store"), ct);
            if (res is null)
                return new List<GcodeStoreEntry>();
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return new List<GcodeStoreEntry>();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return ParseGcodeStore(doc.RootElement);
        }
        catch
        {
            return new List<GcodeStoreEntry>();
        }
    }

    /// <summary>2026.1207-calibration-controls: parse a
    /// /server/gcode_store reply into entries. Pure, so
    /// the harness pins it against a fixture.</summary>
    internal static List<GcodeStoreEntry> ParseGcodeStore(JsonElement root)
    {
        var out_ = new List<GcodeStoreEntry>();
        try
        {
            if (!root.TryGetProperty("result", out var result)) return out_;
            if (!result.TryGetProperty("gcode_store", out var store) || store.ValueKind != JsonValueKind.Array) return out_;
            foreach (var entry in store.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var message = entry.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                var type = entry.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                var time = entry.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.Number && tm.TryGetDouble(out var td) ? td : 0;
                out_.Add(new GcodeStoreEntry(time, message, type));
            }
        }
        catch
        {
            return out_;
        }
        return out_;
    }

    /// <summary>2026.1207-calibration-controls: scan
    /// gcode_store entries newer than `sinceTime` (Unix
    /// seconds) for a step's completion marker. Returns
    /// (found, error): found = a response line carrying
    /// the marker; error = a Klipper error line ("!!")
    /// printed after the step started, verbatim. Pure,
    /// so the harness pins it. Entries are scanned in
    /// time order; a stale marker from an earlier run
    /// (time at or before sinceTime) never counts.</summary>
    internal static (bool Found, string? Error) FindStoreMarker(IReadOnlyList<GcodeStoreEntry> entries, double sinceTime, string marker)
    {
        string? error = null;
        var ordered = entries.Where(e => e.Time > sinceTime).OrderBy(e => e.Time).ToList();
        foreach (var e in ordered)
        {
            if (e.Message.Contains(marker, StringComparison.Ordinal))
                return (true, null);
            if (e.Message.Contains("!!", StringComparison.Ordinal))
                error ??= e.Message.Trim();
        }
        return (false, error);
    }

    /// <summary>2026.1207-calibration-controls: the
    /// homed-axes word out of a toolhead objects/query
    /// reply ("xyz" when fully homed). Pure, so the
    /// harness pins it.</summary>
    internal static string ParseHomedAxes(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("result", out var result)) return "";
            if (!result.TryGetProperty("status", out var status)) return "";
            if (!status.TryGetProperty("toolhead", out var toolhead)) return "";
            if (!toolhead.TryGetProperty("homed_axes", out var axes) || axes.ValueKind != JsonValueKind.String) return "";
            return axes.GetString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>2026.1207-calibration-controls: the
    /// Klippy state word out of a /printer/info reply
    /// ("ready" when Klippy is up). Pure, so the
    /// harness pins it.</summary>
    internal static string ParsePrinterInfoState(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("result", out var result)) return "";
            if (!result.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String) return "";
            return state.GetString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>2026.1207-calibration-controls: wait
    /// until the toolhead reports homed_axes "xyz".
    /// A query failure is "not homed yet", never an
    /// error — only the timeout fails.</summary>
    public async Task<(bool Ok, string Reason)> WaitForHomedAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var (res, _) = await SendMoonrakerAsync(
                    b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/objects/query?toolhead"), ct);
                if (res is not null)
                {
                    using var response = res;
                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        if (string.Equals(ParseHomedAxes(doc.RootElement), "xyz", StringComparison.OrdinalIgnoreCase))
                            return (true, "");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Not homed yet / transient — keep waiting.
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        return (false, "Homing did not complete: the toolhead never reported homed_axes 'xyz'.");
    }

    /// <summary>2026.1207-calibration-controls: wait
    /// until /printer/info reports Klippy "ready"
    /// (the SAVE_CONFIG restart window). A query
    /// failure is "not ready yet", never an error —
    /// only the timeout fails.</summary>
    public async Task<(bool Ok, string Reason)> WaitForReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var (res, _) = await SendMoonrakerAsync(
                    b => new HttpRequestMessage(HttpMethod.Get, b + "/printer/info"), ct);
                if (res is not null)
                {
                    using var response = res;
                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        if (string.Equals(ParsePrinterInfoState(doc.RootElement), "ready", StringComparison.OrdinalIgnoreCase))
                            return (true, "");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Not ready yet / transient — keep waiting.
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        return (false, "Klippy did not come back to 'ready' after SAVE_CONFIG.");
    }

    /// <summary>2026.1207-calibration-controls: persist
    /// the in-memory calibration results into
    /// printer.cfg (SAVE_CONFIG) and wait out the
    /// Klippy restart that follows.</summary>
    public async Task<(bool Ok, string Reason)> SaveConfigAsync(CancellationToken ct)
    {
        var (ok, reason) = await PostGcodeScriptAsync("SAVE_CONFIG", ct);
        if (!ok)
            return (false, $"SAVE_CONFIG failed: {reason}");
        return await WaitForReadyAsync(CalibrationReadyTimeout, ct);
    }

    /// <summary>2026.1207-calibration-controls: run ONE
    /// calibration step — send the script, then watch
    /// the gcode store for its completion marker (or a
    /// Klipper "!!" error line) until the timeout.
    /// Moonraker's 2xx only proves the script was
    /// accepted; the marker is what proves it ran.
    /// When the store is unreadable for the whole
    /// wait, the step fails as unobservable — never
    /// claimed complete.</summary>
    public async Task<(bool Ok, string Reason)> RunCalibrationStepAsync(string script, string marker, TimeSpan timeout, CancellationToken ct)
    {
        var sinceTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (sent, sendReason) = await PostGcodeScriptAsync(script, ct);
        if (!sent)
            return (false, $"Calibration step '{script}' was not accepted: {sendReason}");
        var deadline = DateTime.UtcNow + timeout;
        var sawStore = false;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var entries = await QueryGcodeStoreAsync(ct);
            if (entries.Count > 0) sawStore = true;
            var (found, error) = FindStoreMarker(entries, sinceTime, marker);
            if (found)
                return (true, "");
            if (error is not null)
                return (false, $"Calibration step '{script}' failed on the printer: {error}");
        }
        if (!sawStore)
            return (false, $"Calibration step '{script}' is unobservable: Moonraker's gcode store never answered while waiting for '{marker}' — the step may or may not have run.");
        return (false, $"Calibration step '{script}' timed out after {timeout.TotalMinutes:0} minutes without '{marker}'.");
    }

    /// <summary>2026.1207-calibration-controls: the full
    /// U1 onboard calibration run, idle only: home
    /// (G28, verified homed), bed mesh
    /// (BED_MESH_CALIBRATE PROBE_COUNT=11,11, the
    /// vendor's own form) + SAVE_CONFIG, then input
    /// shaping (SHAPER_CALIBRATE) + SAVE_CONFIG. Each
    /// step's completion is observed from the gcode
    /// store; a step failure stops the run with the
    /// plain reason and the later steps never run.
    /// Only FarmPoller may call this (idle gate).
    /// Runs up to ~35 minutes worst case — call it
    /// from FarmPoller's background calibration task,
    /// never awaited on a poll tick.</summary>
    public async Task<(bool Ok, string Reason)> CalibrateAsync(CancellationToken ct)
    {
        var (bedMesh, shaper) = await ProbeCalibrationSupportAsync(ct);
        if (bedMesh == false)
            return (false, "Calibration refused: this U1's Moonraker command list has no BED_MESH_CALIBRATE — the bed-mesh path is absent on this firmware.");
        if (shaper == false)
            return (false, "Calibration refused: this U1's Moonraker command list has no SHAPER_CALIBRATE — the input-shaping path is absent on this firmware.");
        Program.Log($"[u1-calibrate] Calibration starting on '{Name}' (bed mesh + input shaping).");
        var (homeOk, homeReason) = await PostGcodeScriptAsync("G28", ct);
        if (!homeOk)
            return (false, $"Calibration homing failed: {homeReason}");
        var (homedOk, homedReason) = await WaitForHomedAsync(CalibrationHomeTimeout, ct);
        if (!homedOk)
            return (false, $"Calibration homing failed: {homedReason}");
        var (meshOk, meshReason) = await RunCalibrationStepAsync(BedMeshCalibrateScript, BedMeshCalibrateDoneMarker, CalibrationStepTimeout, ct);
        if (!meshOk)
            return (false, $"Bed mesh calibration failed: {meshReason}");
        Program.Log($"[u1-calibrate] Bed mesh done on '{Name}'; saving config.");
        var (saveMeshOk, saveMeshReason) = await SaveConfigAsync(ct);
        if (!saveMeshOk)
            return (false, $"Bed mesh completed but SAVE_CONFIG failed: {saveMeshReason} — the mesh is not persisted.");
        var (shaperOk, shaperReason) = await RunCalibrationStepAsync(ShaperCalibrateScript, ShaperCalibrateDoneMarker, CalibrationStepTimeout, ct);
        if (!shaperOk)
            return (false, $"Input shaping calibration failed: {shaperReason} (the bed mesh was saved).");
        Program.Log($"[u1-calibrate] Input shaping done on '{Name}'; saving config.");
        var (saveShaperOk, saveShaperReason) = await SaveConfigAsync(ct);
        if (!saveShaperOk)
            return (false, $"Input shaping completed but SAVE_CONFIG failed: {saveShaperReason} — the shaper values are not persisted.");
        Program.Log($"[u1-calibrate] Calibration complete on '{Name}' (bed mesh + input shaping, both saved).");
        return (true, "");
    }

    /// <summary>2026.1122.1759-printer-controls: the exact
    /// G-code / endpoint strings the U1 receives, as
    /// internal statics so the harness pins them without a
    /// printer. Load/unload are the native AUTO_FEEDING
    /// path (EXTRUDER=<n> LOAD=1 / UNLOAD=1); the old
    /// LOAD_FILAMENT / UNLOAD_FILAMENT macros are gone.
    /// Emergency stop / restart / firmware restart are
    /// dedicated Moonraker POST endpoints — never M112,
    /// never a script.</summary>
    internal const string EmergencyStopPath = "/printer/emergency_stop";
    internal const string RestartPath = "/printer/restart";
    internal const string FirmwareRestartPath = "/printer/firmware_restart";

    internal static string BuildAutoFeedingScript(int trayIndex, bool isLoad)
        => $"AUTO_FEEDING EXTRUDER={trayIndex} {(isLoad ? "LOAD=1" : "UNLOAD=1")}";

    internal static string BuildTempScript(string heater, int target)
        => $"SET_HEATER_TEMPERATURE HEATER={heater} TARGET={target}";

    internal static string BuildSpeedScript(int percent)
        => $"M220 S{Math.Clamp(percent, 50, 150)}";

    internal static string BuildFlowScript(int percent)
        => $"M221 S{Math.Clamp(percent, 50, 150)}";

    internal static string BuildZOffsetScript(double adjust)
        => $"SET_GCODE_OFFSET Z_ADJUST={Math.Clamp(adjust, -0.2, 0.2).ToString("0.###", CultureInfo.InvariantCulture)} MOVE=1";

    internal static string BuildFilamentRecordScript(int trayIndex, string materialUpper, string rgba8, bool force = false)
        => $"SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER={trayIndex} FILAMENT_TYPE={materialUpper} FILAMENT_COLOR_RGBA={rgba8}" + (force ? " FORCE=1" : "");

    /// <summary>U1 STALE-RFID CORRECTION WRITE-THROUGH
    /// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md §F.3):
    /// write an operator per-toolhead correction into the
    /// printer's own print_task_config record, so the
    /// printer itself stops reporting the stale value.
    /// Sends SET_PRINT_FILAMENT_CONFIG with FORCE=1 — the
    /// exact shape Paxx's own filament-ui app uses
    /// (68-app-filament-ui script.js:1538-1557: writes
    /// straight into print_task_config, deliberately
    /// bypassing the RFID re-read) — because the printer's
    /// sticky guard (print_task_config.py:320-322)
    /// silently ignores a re-read that comes back
    /// empty/unofficial when a stored value exists. The
    /// operator's manual set_filament_record control does
    /// NOT use FORCE=1 (unchanged behaviour, pinned by
    /// the printer-controls harness); only
    /// correction-driven writes do. Material is the
    /// correction's base type (AmsMaterialBase — "PLA
    /// SnapSpeed" writes as PLA); colour is the
    /// correction's colour name mapped to hex through the
    /// canonical table (ToolheadCorrections.ResolveColor)
    /// — a name with no hex is refused, never guessed.
    /// Returns Moonraker's answer; a 2xx only proves the
    /// script was accepted, not that the printer kept it
    /// (the antenna may re-assert the cross-read — see
    /// CorrectionWriteThrough). Only the Worker may call
    /// this, behind its idle + disagreement +
    /// once-per-episode gates; calling it directly
    /// bypasses those gates.</summary>
    public async Task<(bool Ok, string Reason)> WriteToolheadCorrectionAsync(int slotIndex, ToolheadCorrection correction, CancellationToken ct)
    {
        if (slotIndex < 0 || slotIndex > 3)
            return (false, "Correction write refused: no toolhead was named (slot 0–3 names the U1 toolhead T0–T3).");
        if (correction is null)
            return (false, "Correction write refused: no correction was supplied.");
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B11):
        // probe /printer/gcode/help for SET_PRINT_FILAMENT_CONFIG
        // before writing (same pattern as the AUTO_FEEDING probe):
        // skip-and-log-once when the firmware definitively lacks
        // it. A probe failure stays fail-open (null = unknown)
        // and the printer's own answer decides. FORCE=1 is NOT
        // dropped: whether the firmware rejects FORCE=1 needs
        // the 400 body from bridge.log on the PC, still owed.
        var help = await QueryGcodeHelpAsync(ct);
        if (help is not null && !help.Contains("SET_PRINT_FILAMENT_CONFIG"))
        {
            if (!_toolheadCorrectionProbeLogged)
            {
                _toolheadCorrectionProbeLogged = true;
                Program.Log("[Snapmaker] Toolhead correction skipped: Moonraker's command list on this U1 does not include SET_PRINT_FILAMENT_CONFIG — the native correction path is absent on this firmware.");
            }
            return (true, "Skipped: Moonraker's command list on this U1 does not include SET_PRINT_FILAMENT_CONFIG — the native correction path is absent on this firmware.");
        }
        var type = Safety.AmsMaterialBase(correction.Material).ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(type) || type.Contains(' ') || type.Contains(';') || type.Contains('='))
            return (false, $"Correction write refused: material '{correction.Material}' cannot be written to the printer's record.");
        var color = ToolheadCorrections.ResolveColor(correction.Color);
        if (!TryColorToRgba(color, out var rgba))
            return (false, $"Correction write refused: colour '{correction.Color}' has no hex the printer's record takes — a colour name the canonical table does not know cannot be written. The correction still wins at match/send time via the machine-config override.");
        return await PostGcodeScriptAsync(BuildFilamentRecordScript(slotIndex, type, rgba, force: true), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: set a U1
    /// heater temperature via `SET_HEATER_TEMPERATURE
    /// HEATER=&lt;name&gt; TARGET=&lt;temp&gt;` (Klipper
    /// G-Codes doc). Heater names are explicit (never
    /// M104's implicit tool index): `extruder` /
    /// `extruder1`–`extruder3` / `heater_bed`. The target
    /// is clamped to the heater's own `max_temp` from the
    /// printer's configfile — a heater with no max_temp,
    /// or a target above it, is REFUSED, never guessed.
    /// The U1 chamber heater is HELD (its config name is
    /// unknown until probed — a `chamber` heater is refused
    /// here). No-wait form only. Only FarmPoller may call
    /// this (idle or printing gate). VERIFY first use.</summary>
    public async Task<(bool Ok, string Reason)> SetTempAsync(string? heater, int? target, CancellationToken ct)
    {
        var name = (heater ?? "").Trim().ToLowerInvariant();
        if (name is not ("extruder" or "extruder1" or "extruder2" or "extruder3" or "heater_bed"))
            return (false, $"Unknown U1 heater '{heater ?? ""}' — expected extruder, extruder1–extruder3, or heater_bed. The chamber heater is not offered: its config name is unknown until probed.");
        if (target is null)
            return (false, $"No target temperature was supplied for heater '{name}'.");
        var maxTemps = await QueryHeaterMaxTempsAsync(ct);
        if (!maxTemps.TryGetValue(name, out var max))
            return (false, $"Temperature refused: the U1 reports no max_temp for heater '{name}', so no safe limit is known — refused, never guessed.");
        if (target.Value < 0 || target.Value > max)
            return (false, $"Temperature {target.Value}°C for heater '{name}' is outside 0–{max:0}°C (the printer's own max_temp) — refused, not clamped.");
        return await PostGcodeScriptAsync(BuildTempScript(name, target.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: set the
    /// part-cooling fan via `M106 S&lt;0-255&gt;` / `M107`
    /// (primary fan only; named fans are HELD until
    /// `objects/list` names them). Percent is clamped
    /// 0–100 and converted here (BambuAdapter.BuildFanGcode
    /// — one conversion for both brands); the dashboard
    /// never sends a raw S value. Only FarmPoller may call
    /// this (printing, or idle for a test). VERIFY first
    /// use. Readback: the ACTIVE toolhead's part fan speed
    /// on the next status tick (QueryMotionAsync,
    /// 2026.1206.2252-fan-active-toolhead).</summary>
    public Task<(bool Ok, string Reason)> SetFanAsync(int? percent, CancellationToken ct)
    {
        if (percent is null)
            return Task.FromResult((false, "No fan percent was supplied with the fan request."));
        return PostGcodeScriptAsync(BambuAdapter.BuildFanGcode(percent.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: set the
    /// speed factor via `M220 S&lt;percent&gt;` (Klipper
    /// G-Codes doc). Percent is clamped 50–150 by the
    /// bridge (owner-approved clamp). Only FarmPoller may
    /// call this (printing gate). VERIFY first use.
    /// Readback: `gcode_move.speed_factor` on the next
    /// status tick.</summary>
    public Task<(bool Ok, string Reason)> SetSpeedFactorAsync(int? percent, CancellationToken ct)
    {
        if (percent is null)
            return Task.FromResult((false, "No speed percent was supplied with the speed request."));
        return PostGcodeScriptAsync(BuildSpeedScript(percent.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: set the
    /// flow factor via `M221 S&lt;percent&gt;` (Klipper
    /// G-Codes doc). Same 50–150 clamp as the speed
    /// factor. Only FarmPoller may call this (printing
    /// gate). VERIFY first use. Readback:
    /// `gcode_move.extrude_factor` on the next status
    /// tick.</summary>
    public Task<(bool Ok, string Reason)> SetFlowAsync(int? percent, CancellationToken ct)
    {
        if (percent is null)
            return Task.FromResult((false, "No flow percent was supplied with the flow request."));
        return PostGcodeScriptAsync(BuildFlowScript(percent.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: EMERGENCY
    /// STOP. Tries, in order: (1) Moonraker `POST
    /// /printer/emergency_stop` (Moonraker docs); (2) the
    /// same method over the Moonraker WebSocket
    /// (JSON-RPC `printer.emergency_stop`); (3) `M112`
    /// through `/printer/gcode/script` as a last resort.
    /// The chain exists because U1 Control (bloodf/
    /// u1control, GPLv3 — pattern reimplemented, not
    /// copied) reports the U1's Moonraker registers
    /// printer.emergency_stop for websocket/MQTT only, so
    /// the HTTP POST may 404 on this printer; the HTTP
    /// attempt is still first, so a printer where HTTP
    /// works behaves exactly as before. M112 is last
    /// because Moonraker's own docs warn a queued M112
    /// sits behind the G-code queue and will not fire
    /// immediately — but a delayed stop beats no stop.
    /// Any state, no gate: a hung or unreachable
    /// controller is exactly when it is needed. It kills
    /// the print; the dashboard marks the job failed from
    /// the control report. There is NO Bambu equivalent —
    /// Bambu's abort is `stop` (Cancel). Only FarmPoller
    /// may call this. LIVE TEST OWED: whether the HTTP
    /// step works on the real U1 was not testable from
    /// the build VM (printers unreachable there); the
    /// chain logs which step answered, so the first live
    /// e-stop (or an idle controlled test) shows it.</summary>
    public async Task<(bool Ok, string Reason)> EmergencyStopAsync(CancellationToken ct)
    {
        var http = await PostMoonrakerAsync(EmergencyStopPath, null, ct);
        if (http.Ok) return http;
        Program.Log($"[Snapmaker] Emergency stop for '{Name}': HTTP {EmergencyStopPath} did not answer ({http.Reason}); trying the Moonraker WebSocket.");
        var ws = await WsCallAsync("printer.emergency_stop", null, ct);
        if (ws.Ok) return (true, "Emergency stop sent over the Moonraker WebSocket (HTTP e-stop did not answer).");
        Program.Log($"[Snapmaker] Emergency stop for '{Name}': WebSocket printer.emergency_stop did not answer ({ws.Reason}); falling back to M112.");
        var m112 = await PostGcodeScriptAsync("M112", ct);
        if (m112.Ok) return (true, "Emergency stop sent via M112 (HTTP and WebSocket e-stop did not answer; M112 is queued behind the G-code queue and may be delayed).");
        return (false, $"Emergency stop failed on '{Name}': HTTP: {http.Reason}; WebSocket: {ws.Reason}; M112: {m112.Reason}.");
    }

    /// <summary>One JSON-RPC call over a fresh Moonraker
    /// WebSocket (ws://ip:port/websocket, token as
    /// ?token= when this run holds one — the same URI the
    /// camera keepalive uses). Sends the method with a
    /// numeric id, waits for the reply with that id
    /// (3 s), and returns success only on a reply with
    /// no "error" member. Used by the emergency-stop
    /// chain for methods the U1's Moonraker registers
    /// for websocket/MQTT only (U1 Control pattern:
    /// printer.emergency_stop). A new socket per call:
    /// the e-stop is rare, and a shared socket would need
    /// the keepalive's drain loop. Never throws.</summary>
    private async Task<(bool Ok, string Reason)> WsCallAsync(string method, object? @params, CancellationToken ct)
    {
        ClientWebSocket? ws = null;
        try
        {
            var wsBase = Base.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
            var wsUri = string.IsNullOrWhiteSpace(_moonrakerToken)
                ? new Uri(wsBase + "/websocket")
                : new Uri(wsBase + "/websocket?token=" + Uri.EscapeDataString(_moonrakerToken));
            ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(wsUri, connectCts.Token);
            var id = 1;
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method,
                @params,
                id,
            });
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sendCts.CancelAfter(TimeSpan.FromSeconds(3));
            await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload)), WebSocketMessageType.Text, true, sendCts.Token);
            var buffer = new byte[8192];
            using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            recvCts.CancelAfter(TimeSpan.FromSeconds(3));
            var ms = new MemoryStream();
            while (true)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), recvCts.Token);
                if (res.MessageType == WebSocketMessageType.Close)
                    return (false, "WebSocket closed before a reply arrived.");
                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(ms.ToArray());
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt32() == id)
                {
                    if (root.TryGetProperty("error", out var err))
                        return (false, $"Moonraker WebSocket {method} returned an error: {Trim(err.ToString())}");
                    return (true, "");
                }
                // A notification for another id: keep waiting
                // for our reply (the 3 s cap bounds it).
                ms.SetLength(0);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            try { ws?.Dispose(); } catch { /* dispose never fails the call */ }
        }
    }

    /// <summary>2026.1122.1759-printer-controls: restart
    /// Klippy via Moonraker `POST /printer/restart`
    /// (Moonraker docs). Restarts Klippy only, not the
    /// host. Only FarmPoller may call this (idle/error
    /// gate). The bridge reports unreachable until Klippy
    /// is back.</summary>
    public Task<(bool Ok, string Reason)> RestartAsync(CancellationToken ct)
        => PostMoonrakerAsync(RestartPath, null, ct);

    /// <summary>2026.1122.1759-printer-controls: reset
    /// Klippy AND the MCUs via Moonraker `POST
    /// /printer/firmware_restart` (Moonraker docs). Only
    /// FarmPoller may call this (idle/error gate).</summary>
    public Task<(bool Ok, string Reason)> FirmwareRestartAsync(CancellationToken ct)
        => PostMoonrakerAsync(FirmwareRestartPath, null, ct);

    /// <summary>2026.1122.1759-printer-controls: exclude a
    /// plate object via `EXCLUDE_OBJECT NAME=&lt;name&gt;`
    /// (Klipper G-Codes doc, `[exclude_object]` section).
    /// Runs ONLY when the U1's config has
    /// `[exclude_object]` — the gcode-help probe refuses
    /// when the command is definitively absent (a probe
    /// failure proceeds and the printer's answer decides).
    /// Object names come from the plate, never typed; a
    /// name carrying whitespace, control characters, `;`,
    /// quotes, `=` or `#` is refused (it would break
    /// Klipper's parameter parse and could inject a second
    /// command). Only FarmPoller may call this (printing
    /// gate). VERIFY first use.</summary>
    public async Task<(bool Ok, string Reason)> ExcludeObjectAsync(string? name, CancellationToken ct)
    {
        if (!IsSafeObjectName(name, out var cleanName))
            return (false, "Exclude refused: the object name is missing or carries characters the printer cannot take in a command (whitespace, ;, quotes, =, #). Object names come from the plate, never typed.");
        var help = await QueryGcodeHelpAsync(ct);
        if (help is not null && !help.Contains("EXCLUDE_OBJECT"))
            return (false, "Exclude refused: Moonraker's command list on this U1 does not include EXCLUDE_OBJECT — [exclude_object] is not configured on this printer.");
        return await PostGcodeScriptAsync($"EXCLUDE_OBJECT NAME={cleanName}", ct);
    }

    /// <summary>2026.1122.1759-printer-controls: is this
    /// object name safe to embed in one G-code line?
    /// Non-empty, no whitespace, no control characters, no
    /// `;` (comment/inject), no quotes, no `=` (would split
    /// the parameter), no `#`. Internal static so the
    /// harness pins the boundary.</summary>
    internal static bool IsSafeObjectName(string? name, out string cleanName)
    {
        cleanName = "";
        if (string.IsNullOrWhiteSpace(name)) return false;
        var v = name.Trim();
        foreach (var c in v)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is ';' or '"' or '\'' or '=' or '#')
                return false;
        }
        cleanName = v;
        return true;
    }

    /// <summary>2026.1122.1759-printer-controls: adjust the
    /// Z offset via `SET_GCODE_OFFSET Z_ADJUST=&lt;adjust&gt;
    /// MOVE=1` (Klipper G-Codes doc). Clamped to ±0.2 mm
    /// per click by the bridge — a small-step control only,
    /// no free entry. Only FarmPoller may call this
    /// (printing gate). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> SetZOffsetAsync(double? adjust, CancellationToken ct)
    {
        if (adjust is null)
            return Task.FromResult((false, "No Z adjust was supplied with the Z-offset request."));
return PostGcodeScriptAsync(BuildZOffsetScript(adjust.Value), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: turn the
    /// steppers off via `M84` (Klipper G-Codes doc). Idle
    /// only — turning the steppers off under a print drops
    /// the toolhead. Only FarmPoller may call this (idle
    /// gate). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> MotorsOffAsync(CancellationToken ct)
        => PostGcodeScriptAsync("M84", ct);

    /// <summary>2026.1122.1759-printer-controls: write the
    /// operator-confirmed filament record for one toolhead
    /// via `SET_PRINT_FILAMENT_CONFIG` — the stock screen's
    /// own native command for the same object the bridge
    /// reads (`print_task_config`):
    /// `SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER=&lt;0-3&gt;
    /// FILAMENT_TYPE=&lt;MATERIAL&gt;
    /// FILAMENT_COLOR_RGBA=&lt;RRGGBBAA&gt;` (helixscreen
    /// U1 native-API doc; CONFIG_EXTRUDER is physical
    /// 0–3). Writes what the operator says is loaded, so
    /// the touchscreen and the dashboard agree after a
    /// manual (non-RFID) spool change. The color MUST be
    /// hex (RRGGBB or RRGGBBAA, optional leading #) — a
    /// color NAME is refused, never mapped: the dashboard
    /// owns the hex→name table, and the bridge must not
    /// invent a hex for a name. Sub-type and vendor are NOT
    /// written (the dashboard sends neither; a stale
    /// sub-type is left alone rather than overwritten with
    /// a guess). Only FarmPoller may call this (idle gate,
    /// owner-approved Nov 22). VERIFY first use.</summary>
    public Task<(bool Ok, string Reason)> SetFilamentRecordAsync(int? trayIndex, string? material, string? color, CancellationToken ct)
    {
        if (trayIndex is null or < 0 or > 3)
            return Task.FromResult((false, "Filament record refused: no toolhead was named (tray_index 0–3 names the U1 toolhead T0–T3)."));
        if (string.IsNullOrWhiteSpace(material))
            return Task.FromResult((false, "Filament record refused: no material was supplied."));
        if (!TryColorToRgba(color, out var rgba))
            return Task.FromResult((false, "Filament record refused: the color must be hex (RRGGBB or RRGGBBAA) — a color name cannot be written to the printer's record."));
        var type = material.Trim().ToUpperInvariant();
        if (type.Contains(' ') || type.Contains(';') || type.Contains('='))
            return Task.FromResult((false, $"Filament record refused: material '{material}' carries characters the printer cannot take in a command."));
return PostGcodeScriptAsync(BuildFilamentRecordScript(trayIndex.Value, type, rgba), ct);
    }

    /// <summary>2026.1122.1759-printer-controls: a dashboard
    /// color (hex, optional leading #) → the 8-hex RRGGBBAA
    /// string the printer's record takes (alpha FF when the
    /// dashboard sent 6 digits). Anything else (a name, a
    /// short hex, non-hex) → false. Internal static so the
    /// harness pins it.</summary>
    internal static bool TryColorToRgba(string? color, out string rgba)
    {
        rgba = "";
        var v = (color ?? "").Trim().TrimStart('#');
        if (v.Length == 6 && v.All(Uri.IsHexDigit))
        {
            rgba = v.ToUpperInvariant() + "FF";
            return true;
        }
        if (v.Length == 8 && v.All(Uri.IsHexDigit))
        {
            rgba = v.ToUpperInvariant();
            return true;
        }
        return false;
    }

    /// <summary>2026.1122.1759-printer-controls: one G-code
    /// line through Moonraker POST /printer/gcode/script,
    /// the transport the verified SET_LED call already
    /// uses.</summary>
    private Task<(bool Ok, string Reason)> PostGcodeScriptAsync(string script, CancellationToken ct)
        => PostMoonrakerAsync("/printer/gcode/script",
            JsonSerializer.Serialize(new { script }), ct);

    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect:
    /// one raw G-code line via Moonraker POST
    /// /printer/gcode/script. The line is NOT validated
    /// here: only FarmPoller may call this, after
    /// ValidateRawGcode refused every print-starting /
    /// over-max-temp / M112 / M999 form. Moonraker's 2xx
    /// only proves the script was accepted — it gives no
    /// execution readback, so the caller reports "sent,
    /// unconfirmed" honestly.</summary>
    public Task<(bool Ok, string Reason)> SendRawGcodeAsync(string script, CancellationToken ct)
        => PostGcodeScriptAsync(script, ct);

    /// <summary>Reboot the printer's host via Moonraker
    /// POST /machine/reboot (Moonraker docs: reboots the
    /// machine running Moonraker). This is the Snapmaker
    /// equivalent of the Bambu MQTT system reboot: the
    /// whole host restarts, so an errored U1 clears without
    /// walking to it. UNPROVEN on the live U1 — the U1 runs
    /// a Paxx-modified Moonraker, so the endpoint may be
    /// absent or behave differently; a non-2xx answer is
    /// reported as a failure, never claimed as a reboot.
    /// The host takes ~60-90 s to come back; Moonraker is
    /// unreachable until then. Executed ONLY behind
    /// FarmPoller's live-state gate (idle/error only) —
    /// calling this method directly bypasses that gate, so
    /// only FarmPoller may call it.</summary>
    public async Task<(bool Ok, string Reason)> RebootAsync(CancellationToken ct)
        => await PostMoonrakerAsync("/machine/reboot", null, ct);

    /// <summary>SPOOLMAN (P3, 2026.1208): one generic
    /// Moonraker JSON call for the Spoolman client — GET
    /// /server/spoolman/status (the probe that learns
    /// whether this printer has a Spoolman link) and POST
    /// /server/spoolman/proxy (Moonraker forwards the
    /// Spoolman call). Reuses SendMoonrakerAsync, so the
    /// address fallback and the Paxx login ride along —
    /// the Spoolman client needs no Moonraker address of
    /// its own. Returns the raw response body on success;
    /// never throws.</summary>
    public async Task<(bool Ok, string? Json, string? Error)> MoonrakerJsonAsync(
        string method, string path, string? jsonBody, CancellationToken ct)
    {
        try
        {
            var httpMethod = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                ? HttpMethod.Post : HttpMethod.Get;
            var (res, failure) = await SendMoonrakerAsync(
                b =>
                {
                    var req = new HttpRequestMessage(httpMethod, b + path);
                    if (jsonBody is not null)
                        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    return req;
                }, ct);
            if (res is null)
                return (false, null, failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Moonraker {path} on '{Name}' failed: no address answered ({AttemptHostsDescription}).");
            using var response = res;
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return (false, null, $"Moonraker {path} on '{Name}' answered {(int)response.StatusCode}: {Trim(body)}");
            return (true, body, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"Moonraker {path} on '{Name}' failed: {ex.Message}");
        }
    }

    private async Task<(bool Ok, string Reason)> PostMoonrakerAsync(string path, string? jsonBody, CancellationToken ct)
    {
        try
        {
            var (res, failure) = await SendMoonrakerAsync(
                b =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, b + path);
                    if (jsonBody is not null)
                        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    return req;
                }, ct);
            if (res is null)
                return (false, failure == "auth"
                    ? $"Paxx login failed for '{Name}': check the Paxx username/password in Configure."
                    : $"Moonraker {path} on '{Name}' failed: no address answered ({AttemptHostsDescription}).");
            using var response = res;
            if (!response.IsSuccessStatusCode)
                return (false, $"Moonraker {path} on '{Name}' answered {(int)response.StatusCode}: {Trim(await response.Content.ReadAsStringAsync(ct))}");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"Moonraker {path} on '{Name}' failed: {ex.Message}");
        }
    }

    /// <summary>AUTO-START BUILD — identify a Moonraker
    /// candidate by hostname (GET /printer/info, Moonraker
    /// docs: result.hostname). Tries unauthenticated first
    /// (the U1 answered /printer/info that way on Oct 29,
    /// 2026), then with the known printer's Paxx login or
    /// API key. Returns the hostname, or null when the
    /// candidate is not a Moonraker host or cannot be
    /// identified. Used ONLY by IP-change auto-detection:
    /// a hostname match against the learned hostname is
    /// what proves a candidate IS the moved printer.</summary>
    public static async Task<string?> TryGetMoonrakerHostnameAsync(
        string ip, string? paxxUser, string? paxxPassword, string? accessCode, CancellationToken ct)
    {
        var url = $"http://{ip}:7125/printer/info";
        string? TryHostname(string body)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                JsonElement result = default;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var r))
                    result = r;
                else
                    result = root;
                if (result.ValueKind == JsonValueKind.Object &&
                    result.TryGetProperty("hostname", out var h) && h.ValueKind == JsonValueKind.String)
                {
                    var v = h.GetString();
                    return string.IsNullOrWhiteSpace(v) ? null : v;
                }
                return null;
            }
            catch { return null; }
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync(url, ct);
            if (res.IsSuccessStatusCode)
            {
                var host = TryHostname(await res.Content.ReadAsStringAsync(ct));
                if (host is not null) return host;
            }
            // Authenticated retry with the known printer's
            // credentials (Paxx login first, then API key).
            if (!string.IsNullOrWhiteSpace(paxxUser) && !string.IsNullOrWhiteSpace(paxxPassword))
            {
                try
                {
                    var loginBody = JsonSerializer.Serialize(new { username = paxxUser, password = paxxPassword });
                    using var login = new HttpRequestMessage(HttpMethod.Post, $"http://{ip}:7125/access/login")
                    {
                        Content = new StringContent(loginBody, Encoding.UTF8, "application/json"),
                    };
                    using var loginRes = await http.SendAsync(login, ct);
                    if (loginRes.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync(ct));
                        string? token = null;
                        if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("token", out var tk))
                            token = tk.GetString();
                        else if (doc.RootElement.TryGetProperty("token", out var tk2))
                            token = tk2.GetString();
                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            using var authed = new HttpRequestMessage(HttpMethod.Get, url);
                            authed.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                            using var authedRes = await http.SendAsync(authed, ct);
                            if (authedRes.IsSuccessStatusCode)
                                return TryHostname(await authedRes.Content.ReadAsStringAsync(ct));
                        }
                    }
                }
                catch { /* fall through to API-key attempt */ }
            }
            if (!string.IsNullOrWhiteSpace(accessCode))
            {
                try
                {
                    using var keyed = new HttpRequestMessage(HttpMethod.Get, url);
                    keyed.Headers.Add("X-Api-Key", SanitizeApiKey(accessCode));
                    using var keyedRes = await http.SendAsync(keyed, ct);
                    if (keyedRes.IsSuccessStatusCode)
                        return TryHostname(await keyedRes.Content.ReadAsStringAsync(ct));
                }
                catch { /* no identification */ }
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>Instance wrapper: this printer's own
    /// Moonraker hostname, for learning (see
    /// IpReconciler). Null when the printer cannot be
    /// reached or does not answer /printer/info.</summary>
    public Task<string?> TryGetHostnameAsync(CancellationToken ct)
        => TryGetMoonrakerHostnameAsync(_cfg.Ip, _cfg.PaxxUser, _cfg.PaxxPassword, _cfg.AccessCode, ct);

    /// <summary>0.9.6 Snapmaker camera URL preference, in
    /// order: (1) a Moonraker webcam snapshot URL verified
    /// in this run (see TryGetSnapshotAsync, which records
    /// it only after a real JPEG returns); (2) the
    /// Snapmaker-specific snapmaker_snapshot_url, when set;
    /// (3) the generic snapshot_url; (4) a discovered URL.
    /// Paxx IS installed on Marlena's U1, so the Klipper/
    /// Moonraker path is available, but no endpoint is
    /// treated as verified until it actually answers.</summary>
    private string? EffectiveSnapshotUrl =>
        !string.IsNullOrWhiteSpace(_verifiedMoonrakerSnapshotUrl) ? _verifiedMoonrakerSnapshotUrl
        : !string.IsNullOrWhiteSpace(_cfg.SnapmakerSnapshotUrl) ? _cfg.SnapmakerSnapshotUrl
        : !string.IsNullOrWhiteSpace(_cfg.SnapshotUrl) ? _cfg.SnapshotUrl
        : _discoveredSnapshotUrl;

    private string? _verifiedMoonrakerSnapshotUrl;

    public async Task<byte[]?> TryGetSnapshotAsync(CancellationToken ct)
    {
        // Try the verified Moonraker endpoint first, then
        // each fallback in EffectiveSnapshotUrl order, then
        // the common Moonraker still paths as a last resort.
        // A candidate counts as verified only when it
        // returns a real JPEG (FetchJpegAsync enforces the
        // 100B-2MB JPEG check). Idle-only and once-a-minute
        // throttling live in the Worker, not here.
        var candidates = new List<string?>();
        if (!string.IsNullOrWhiteSpace(EffectiveSnapshotUrl)) candidates.Add(EffectiveSnapshotUrl);
        if (!string.IsNullOrWhiteSpace(_cfg.SnapmakerSnapshotUrl) && !candidates.Contains(_cfg.SnapmakerSnapshotUrl)) candidates.Add(_cfg.SnapmakerSnapshotUrl);
        if (!string.IsNullOrWhiteSpace(_cfg.SnapshotUrl) && !candidates.Contains(_cfg.SnapshotUrl)) candidates.Add(_cfg.SnapshotUrl);
        if (!string.IsNullOrWhiteSpace(_discoveredSnapshotUrl) && !candidates.Contains(_discoveredSnapshotUrl)) candidates.Add(_discoveredSnapshotUrl);
        // 2026.1119.0710-resume-filament: the stock camera's
        // own file, as the last resort — the keepalive wakes
        // the idle-gated camera, so a monitor.jpg that 404'd
        // at discovery time can answer by snapshot time.
        // Validated as a real JPEG like every other candidate.
        var monitorUrl = Base + "/server/files/camera/monitor.jpg";
        if (!candidates.Contains(monitorUrl)) candidates.Add(monitorUrl);
        // AUTO BED CHECK (2026.1118.2137, B2): every null
        // return sets LastSnapshotError — no_snapshot_source
        // when no candidate URL exists at all, else the
        // mapped reason for the failed fetches (a candidate
        // that answered with non-JPEG bytes wins over one
        // that did not answer; see SnapshotRules).
        if (candidates.Count == 0)
        {
            _lastSnapshotError = SnapshotRules.NoSnapshotSource;
            return null;
        }
        string? lastError = null;
        var anyBadPayload = false;
        foreach (var url in candidates)
        {
            // U1 CONTROL P4 (stale-first-picture guard):
            // the stock camera's monitor.jpg is the camera's
            // LAST picture — it can be hours old right after
            // the monitor (re)starts. Do not trust it within
            // the first 20 s after the keepalive session
            // (re)connected; try the other candidates first,
            // and return null (stale, not a failure to log
            // as an error) if monitor.jpg is the only one.
            if (url!.EndsWith("/server/files/camera/monitor.jpg", StringComparison.OrdinalIgnoreCase) &&
                _monitorSessionStartedUtc != DateTime.MinValue &&
                DateTime.UtcNow - _monitorSessionStartedUtc < TimeSpan.FromSeconds(20))
            {
                lastError = "stale";
                continue;
            }
            var (bytes, error) = await FetchJpegAsync(url!, ct);
            if (bytes is not null)
            {
                // A Moonraker-origin URL that answered is now
                // the verified endpoint for the rest of this run.
                // Log which candidate won when it is the stock
                // monitor file (path only, never a full URL).
                if (url!.StartsWith(Base, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(_verifiedMoonrakerSnapshotUrl, url, StringComparison.Ordinal) &&
                        url.EndsWith("/server/files/camera/monitor.jpg", StringComparison.OrdinalIgnoreCase))
                        Program.Log($"[Snapmaker] Snapshot for '{Name}' came from the stock-camera monitor file (/server/files/camera/monitor.jpg).");
                    _verifiedMoonrakerSnapshotUrl = url;
                }
                _lastSnapshotError = null;
                return bytes;
            }
            if (string.Equals(error, SnapshotRules.NonJpegOrBadSize, StringComparison.Ordinal))
                anyBadPayload = true;
            lastError = error;
        }
        _lastSnapshotError = SnapshotRules.ForSnapmakerCandidates(
            anyCandidate: true, anyBadPayload, lastError);
        return null;
    }

    /// <summary>Camera auto-discovery (2275 snapshot,
    /// 2276 feed). Never overwrites an owner-set snapshot
    /// URL (returns null when one is set). Tries, in
    /// order: Moonraker GET /server/webcams/list — first
    /// webcam's snapshot_url, resolved against the printer
    /// base URL — then, only when the list yields no usable
    /// snapshot (empty, unavailable, or its snapshot_url
    /// fails JPEG validation — the U1's 502s), the still
    /// paths, stock-camera monitor file first
    /// (/server/files/camera/monitor.jpg, 2026.1119.0710-
    /// resume-filament), then /webcam/?action=snapshot and
    /// /webcam/snapshot. Every snapshot candidate is fetched
    /// with the printer's existing auth and must validate
    /// as a JPEG (100 bytes – 2 MB, SOI marker) before it
    /// is returned. The same webcam-list fetch (2276)
    /// also captures the first webcam's stream_url and
    /// service for feed discovery — see
    /// TryAutoDiscoverFeedAsync. Each miss is logged once
    /// per attempt (a re-run is allowed at most once per 10
    /// minutes per printer, 2026.1118.2137 B3); no URL is logged.</summary>
    public async Task<string?> TryAutoDiscoverSnapshotUrlAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_cfg.SnapshotUrl)) return null;
        if (!string.IsNullOrWhiteSpace(_discoveredSnapshotUrl)) return _discoveredSnapshotUrl;
        await DiscoverCameraAsync(ct);
        return _discoveredSnapshotUrl;
    }

    /// <summary>Feed discovery (2276). Shares the single
    /// webcam-list fetch with snapshot discovery, so it
    /// re-probes at most once per 10 minutes per printer
    /// (2026.1118.2137 B3) and never on every status tick. Returns the
    /// discovered HTTP feed URL, or null when the printer
    /// already has a feed URL set, when no feed was found,
    /// or when the feed is RTSP/other (FeedType still
    /// reports that type, but no URL is returned for it).
    /// The stream URL is NEVER fetched to validate it —
    /// a live stream has no end, so fetching it would hang
    /// the bridge; it is classified only from its scheme,
    /// its Moonraker service name, and its URL pattern.
    /// Never overwrites an owner-set feed URL; no URL is
    /// logged.</summary>
    public async Task<string?> TryAutoDiscoverFeedAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_cfg.StreamUrl)) return null;
        if (!string.IsNullOrWhiteSpace(_discoveredStreamUrl)) return _discoveredStreamUrl;
        await DiscoverCameraAsync(ct);
        return _discoveredStreamUrl;
    }

    /// <summary>One shared camera discovery pass (2276).
    /// Fetches Moonraker GET /server/webcams/list (at most once
    /// per 10 minutes per printer, 2026.1118.2137 B3),
    /// parses the FIRST webcam's snapshot_url, stream_url
    /// and service fields (Moonraker's own webcam API:
    /// name, location, service, target_fps, stream_url,
    /// snapshot_url, flip/rotation), resolves relative
    /// URLs against the printer base URL, validates only
    /// the snapshot as a real JPEG, and classifies the
    /// feed without fetching it. Only if the list yields no
    /// usable snapshot does it fall back to the still paths,
    /// for the snapshot only — there is no defined stream
    /// fallback. 2026.1119.0710-resume-filament: the list
    /// answering is NOT a stop — the U1's list answers with a
    /// snapshot_url (/webcam/snapshot.jpg) that 502s, so a
    /// list miss now falls through to the still paths, whose
    /// first entry is the stock camera's own file
    /// /server/files/camera/monitor.jpg (proven live Nov 19
    /// once the keepalive wakes the idle-gated camera), then
    /// the common still paths. The stock-camera monitor
    /// session itself lives in StartCameraKeepalive (a
    /// camera.start_monitor WebSocket session every 10 s);
    /// discovery only finds the file it keeps alive. If
    /// Moonraker reports no webcam, Bed View keeps showing
    /// snapshots only — never a fake feed. Each miss is
    /// logged once per attempt; no URL is logged, only the
    /// static still path that won or missed.</summary>
    private async Task DiscoverCameraAsync(CancellationToken ct)
    {
        // AUTO BED CHECK (2026.1118.2137, B3): the once-per-run
        // latch is now a 10-minute throttle — a miss at startup
        // no longer sticks for the whole run; a snapshot request
        // with no known URL re-runs discovery at most once per
        // 10 minutes per printer (SnapshotRules.DiscoveryDue).
        if (!SnapshotRules.DiscoveryDue(_lastCameraDiscoveryUtc, DateTime.UtcNow)) return;
        _lastCameraDiscoveryUtc = DateTime.UtcNow;

        // 1. Moonraker webcam list.
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, Base + "/server/webcams/list");
            // Camera discovery stays on the primary address (it is
            // best-effort discovery, not the offline path — the
            // second-address fallback lives in SendMoonrakerAsync).
            var (authOk, _) = await AddAuthAsync(req, Base, ct);
            if (!authOk)
            {
                Program.Log($"Camera auto-discovery for '{Name}': Moonraker login failed; no camera URL discovered.");
            }
            else
            {
                using var res = await _http.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                    var foundAny = false;
                    foreach (var cam in EnumerateWebcams(doc.RootElement))
                    {
                        foundAny = true;
                        // Feed first: classification needs no
                        // network fetch, so it is safe even
                        // when the snapshot check fails.
                        var streamRaw = WebcamStreamField(cam);
                        var service = WebcamServiceField(cam);
                        if (!string.IsNullOrWhiteSpace(streamRaw))
                        {
                            var resolvedStream = ResolveCameraUrl(streamRaw);
                            if (resolvedStream is not null)
                            {
                                _discoveredFeedType = ClassifyFeedType(resolvedStream, service);
                                if (resolvedStream.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    resolvedStream.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                    _discoveredStreamUrl = resolvedStream;
                                Program.Log($"Camera auto-discovery for '{Name}': feed discovered from the Moonraker webcam list (type: {_discoveredFeedType}).");
                            }
                        }
                        if (string.IsNullOrWhiteSpace(_cfg.SnapshotUrl))
                        {
                            var raw = WebcamSnapshotField(cam);
                            if (!string.IsNullOrWhiteSpace(raw))
                            {
                                var resolved = ResolveCameraUrl(raw);
                                if (resolved is not null)
                                {
                                    var (snapBytes, _) = await FetchJpegAsync(resolved, ct);
                                    if (snapBytes is not null)
                                    {
                                        _discoveredSnapshotUrl = resolved;
                                        Program.Log($"Camera auto-discovery for '{Name}': snapshot URL auto-discovered from the Moonraker webcam list.");
                                    }
                                }
                            }
                        }
                        break; // first webcam only, as in 2275
                    }
                    if (!foundAny)
                        Program.Log($"Camera auto-discovery for '{Name}': Moonraker webcam list had no webcams.");
                    else if (_discoveredSnapshotUrl is not null)
                        return; // list gave us a snapshot: no still-path fallback needed
                    else if (string.IsNullOrWhiteSpace(_cfg.SnapshotUrl))
                        // 2026.1119.0710-resume-filament: the list
                        // answered but its snapshot_url did not
                        // validate (the U1's /webcam/snapshot.jpg
                        // 502s) — fall through to the still-path
                        // fallback below instead of giving up.
                        Program.Log($"Camera auto-discovery for '{Name}': Moonraker webcam list had no usable snapshot URL; trying the still-path fallback.");
                    else
                        return; // owner snapshot URL set: nothing more to discover
                }
                Program.Log($"Camera auto-discovery for '{Name}': Moonraker webcam list unavailable (HTTP {(int)res.StatusCode}).");
            }
        }
        catch (Exception ex)
        {
            Program.Log($"Camera auto-discovery for '{Name}': Moonraker webcam list failed ({ex.Message}).");
        }

        // 2. Still paths, snapshot only, as fallback.
        // 2026.1119.0710-resume-filament: the stock camera's
        // own file FIRST — proven live Nov 19 once the
        // keepalive wakes the idle-gated camera (the U1's
        // webcam-list snapshot_url 502s, so the common still
        // paths alone never found it).
        if (string.IsNullOrWhiteSpace(_cfg.SnapshotUrl))
        {
            foreach (var path in new[] { "/server/files/camera/monitor.jpg", "/webcam/?action=snapshot", "/webcam/snapshot" })
            {
                var url = Base + path;
                var (stillBytes, _) = await FetchJpegAsync(url, ct);
                if (stillBytes is not null)
                {
                    _discoveredSnapshotUrl = url;
                    Program.Log($"Camera auto-discovery for '{Name}': snapshot URL auto-discovered from {path}.");
                    return;
                }
                Program.Log($"Camera auto-discovery for '{Name}': fallback still path {path} missed.");
            }
        }

        Program.Log($"Camera auto-discovery for '{Name}': nothing found; no snapshot will be sent until a snapshot URL is set or discovered.");
    }

    /// <summary>Classify a feed from its scheme, its
    /// Moonraker service name, and its URL pattern only —
    /// never by fetching the stream. "mjpeg" covers
    /// mjpegstreamer / uv4l-mjpeg services and mjpg/mjpeg/
    /// action=stream URLs (embeddable as an &lt;img&gt; in a
    /// browser); "webrtc" covers webrtc/go2rtc services and
    /// URLs (needs a WebRTC player, a future dashboard
    /// task); "hls" covers .m3u8 URLs (needs an HLS
    /// player, a future dashboard task); "http" is any
    /// other HTTP(S) URL a dashboard may try to embed;
    /// "rtsp" and "other" are browser-unembeddable and
    /// must fall back to snapshots.</summary>
    internal static string ClassifyFeedType(string url, string? service)
    {
        var u = url.ToLowerInvariant();
        var s = (service ?? "").ToLowerInvariant();
        if (u.StartsWith("rtsp://") || u.StartsWith("rtsps://")) return "rtsp";
        if (s.Contains("webrtc") || s.Contains("go2rtc") || u.Contains("webrtc")) return "webrtc";
        if (u.Contains(".m3u8") || s.Contains("hls")) return "hls";
        if (s.Contains("mjpeg") || s.Contains("uv4l") || u.Contains("mjpg") || u.Contains("mjpeg") ||
            u.Contains("action=stream") || u.Contains("/stream")) return "mjpeg";
        if (u.StartsWith("http://") || u.StartsWith("https://")) return "http";
        return "other";
    }

    /// <summary>Strip any userinfo (username/password)
    /// from a URL before it is ever sent to the dashboard.
    /// Returns the original string when it cannot be
    /// parsed as a URI.</summary>
    internal static string StripCredentials(string url)
    {
        try
        {
            var b = new UriBuilder(url) { UserName = "", Password = "" };
            return b.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }

    private static IEnumerable<JsonElement> EnumerateWebcams(JsonElement root)
    {
        // Moonraker shapes: {"result":{"webcams":[...]}},
        // {"result":[...]}, or {"webcams":[...]}.
        JsonElement list = default;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result))
        {
            if (result.ValueKind == JsonValueKind.Array) list = result;
            else if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("webcams", out var w)) list = w;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("webcams", out var w2)) list = w2;
        if (list.ValueKind != JsonValueKind.Array) yield break;
        foreach (var cam in list.EnumerateArray())
            if (cam.ValueKind == JsonValueKind.Object) yield return cam;
    }

    private static string? WebcamSnapshotField(JsonElement cam)
    {
        foreach (var field in new[] { "snapshot_url", "snapshotUrl", "snapshot" })
            if (cam.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(v.GetString()))
                return v.GetString();
        return null;
    }

    private static string? WebcamStreamField(JsonElement cam)
    {
        foreach (var field in new[] { "stream_url", "streamUrl", "stream" })
            if (cam.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(v.GetString()))
                return v.GetString();
        return null;
    }

    private static string? WebcamServiceField(JsonElement cam)
    {
        if (cam.TryGetProperty("service", out var v) && v.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(v.GetString()))
            return v.GetString();
        return null;
    }

    private string? ResolveCameraUrl(string raw)
    {
        var v = raw.Trim();
        if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return v;
        if (v.StartsWith('/')) return Base + v;
        return Base + "/" + v;
    }

    private async Task<(byte[]? Bytes, string? Error)> FetchJpegAsync(string url, CancellationToken ct)
    {
        try
        {
            byte[] bytes;
            if (url.StartsWith(Base, StringComparison.OrdinalIgnoreCase))
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                // Snapshot fetches stay on the primary address (a
                // still URL is an absolute URL, not the offline
                // path — the second-address fallback lives in
                // SendMoonrakerAsync).
                var (authOk, _) = await AddAuthAsync(req, Base, ct);
                if (!authOk) return (null, SnapshotRules.HttpUnreachable);
                using var res = await _http.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) return (null, SnapshotRules.HttpUnreachable);
                bytes = await res.Content.ReadAsByteArrayAsync(ct);
            }
            else
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                bytes = await http.GetByteArrayAsync(url, ct);
            }
            if (bytes.Length < 100 || bytes.Length > 2_000_000) return (null, SnapshotRules.NonJpegOrBadSize);
            if (bytes[0] != 0xFF || bytes[1] != 0xD8) return (null, SnapshotRules.NonJpegOrBadSize);
            return (bytes, null);
        }
        catch
        {
            return (null, SnapshotRules.HttpUnreachable);
        }
    }

    private PrinterStatus Offline(string detail)
    {
        // 2026.1205-farm-firmware (U1 nozzle
        // auto-update): any offline verdict marks the
        // nozzle cache as pre-offline — a head swap
        // happens while the printer is offline, so the
        // cache must not survive the reconnect. The
        // next successful GetStatusAsync clears it (see
        // below) and the Worker's overlay re-reads live
        // on that same tick.
        _nozzleWasOffline = true;
        // U1 STALE-RFID CLEAR-ON-UNREFRESHED-LOAD
        // (2026.1206.1808-u1-rfid-hardening): the same
        // offline verdict marks the filament read as
        // pre-offline — the next fresh filament parse is
        // a session re-read, and a channel whose value
        // is already known-stale is cleared when the
        // re-read does not refresh it (consumed by
        // QueryFilamentAsync; see below).
        _filamentWasOffline = true;
        // U1 POWER-CYCLE RFID RECHECK (2026.1206.1808-
        // u1-rfid-hardening, Marlena Dec 6 13:47): the
        // session ended, so the once-per-session recheck
        // flag resets — the next reconnect runs the
        // recheck once again.
        _rfidRecheckDoneForSession = false;
        return new()
        {
            Name = Name,
            Type = Type,
            Ip = Ip,
            Serial = SerialKey,
            State = "offline",
            Detail = detail,
            Ams = new AmsState { Known = false, Detail = "Printer unreachable; AMS unknown." },
            CameraAvailable = false,
        };
    }

    private static string Trim(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
