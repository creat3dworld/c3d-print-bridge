// C3D Print Bridge — HTTP slice service
// (2026.1128.1774-bridge-slice-service).
//
// Our own code, written from the behavior described in
// ~/workspace/allmyprinters-research/FINDINGS.md and
// ~/workspace/allmyprinters-research/code-analysis-2026-11-29.md
// §2.2–§2.4 — NOT copied from the AllMyPrinters slicer
// (AGPL-3.0) or any other source. What it does: an HTTP
// slice API on the bridge (upload STL/3MF/G-code → slice →
// G-code out), a FIFO job queue with one slice at a time
// (the shared SliceEngine.Gate), multi-color mapping
// (two-phase: mapping → map → queued), thumbnails + PSV3
// preview, a per-slot gram plan, and discovery endpoints.
// LAN only, behind the bridge's existing API-key auth.
// No account, no telemetry, no outbound calls, no relay.
//
// HARD RULES:
//  - Plain TCP sockets only (TcpListener on 127.0.0.1 for
//    loopback, 0.0.0.0 for lan) — no HttpListener, no URL
//    ACL, no elevation needed to bind. A lan bind on
//    0.0.0.0 covers every interface including after a DHCP
//    move, so there is nothing to rebind; the 5-minute
//    check is a liveness check (restart the listener if
//    it died) and logs honestly.
//  - Every route except GET /health and GET /version
//    requires header X-C3D-Api-Key equal to the bridge's
//    dashboard API key, compared in constant time. No key
//    stored → the service does not start.
//  - Jobs live under temp/slice-service/<id>/ and are
//    swept after 24 h. A deploy wipes temp/; the dashboard
//    already stores what was reported, so nothing
//    diagnostic is lost that the dashboard does not hold.
//  - One log line per job (start/end, file type, size,
//    slicer, result/grams/layers) — never filenames, model
//    names, or addresses.
//  - The service never starts a print, never claims a
//    dashboard job, and never books grams. It slices; the
//    existing farm path decides what prints.

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace C3DBridge;

public sealed class SliceService
{
    public const int DefaultPort = 8092;
    public const long MaxUploadBytes = 100L * 1024 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly string[] Features =
    {
        "slice", "thumbs", "gram_plan", "auto_map", "inspect_3mf",
        "multi_plate", "gcode_passthrough", "preview_psv3", "two_phase_map",
        // LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
        // §LIVE-FEED): GET /cam/{key}/live.mjpeg, token-authenticated.
        "cam_live",
    };

    private readonly BridgeConfig _config;
    private readonly Func<string?> _getApiKey;
    private readonly Func<string, AmsState?> _getLiveAms;
    private readonly BridgeScriptsSync? _scripts;
    private readonly CameraRelay? _cameraRelay;
    private TcpListener? _listener;
    private bool _listening;
    private bool _running;
    private string _bindMode = "lan";
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private string _apiKey = "";
    private readonly object _jobsLock = new();
    private readonly Dictionary<string, ServiceJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastSweepUtc = DateTime.MinValue;
    private DateTime _lastRebindCheckUtc = DateTime.MinValue;
    private List<string> _boundAddresses = new();

    /// <summary>"running", "disabled", or "failed: ...".
    /// The bridge keeps running when the service fails.</summary>
    public string Status { get; private set; } = "disabled";
    public bool IsRunning => _listener is not null && _listening;
    /// <summary>True while a service slice job is running
    /// (the shared engine gate is held by the service).
    /// The worker's SliceStatus() reports "busy" while
    /// either front-end slices.</summary>
    public bool IsSlicing
    {
        get
        {
            lock (_jobsLock)
                // Stale record (process idle/gone, gate free) must not block updates.
                return SliceEngine.Gate.CurrentCount < 2
                    && _jobs.Values.Any(j => j.Status == "slicing");
        }
    }
    public int Port { get; private set; } = DefaultPort;
    public IReadOnlyList<string> BoundAddresses => _boundAddresses;
    public int QueuedCount
    {
        get
        {
            lock (_jobsLock)
                return _jobs.Values.Count(j => j.Status == "queued");
        }
    }

    public SliceService(BridgeConfig config, Func<string?> getApiKey, Func<string, AmsState?> getLiveAms, BridgeScriptsSync? scripts = null, CameraRelay? cameraRelay = null)
    {
        _config = config;
        _getApiKey = getApiKey;
        _getLiveAms = getLiveAms;
        _scripts = scripts;
        _cameraRelay = cameraRelay;
    }

    // ---- Lifecycle ----

    public void Start()
    {
        if (_config.SliceServiceEnabled == false)
        {
            Status = "disabled";
            Program.Log("[slice-service] Disabled in bridge-config (slice_service_enabled=false).");
            return;
        }
        var key = _getApiKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            Status = "failed: no API key stored (bridge-key.txt); the slice service cannot authenticate callers, so it did not start.";
            Program.Log("[slice-service] No API key stored; service did not start.");
            return;
        }
        _apiKey = key;
        Port = _config.SliceServicePort is >= 1 and <= 65535 ? _config.SliceServicePort : DefaultPort;
        if (_config.SliceServicePort is < 1 or > 65535)
            Program.Log($"[slice-service] Configured port {_config.SliceServicePort} is out of range; using {DefaultPort}.");
        var bind = (_config.SliceServiceBind ?? "lan").Trim().ToLowerInvariant();
        if (bind is not ("loopback" or "lan"))
        {
            Program.Log($"[slice-service] Configured bind '{_config.SliceServiceBind}' is not loopback/lan; using lan.");
            bind = "lan";
        }
        try
        {
            Directory.CreateDirectory(JobRoot);
            RecoverJobs();
            StartListener(bind);
        }
        catch (Exception ex)
        {
            Status = $"failed: {ex.Message}";
            Program.Log($"[slice-service] Failed to start ({ex.Message}); the bridge keeps running without it.");
            return;
        }
        Status = "running";
        _running = true;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
        Program.Log($"[slice-service] Running on port {Port} ({string.Join(", ", _boundAddresses)}); auth is the bridge API key.");
    }

    public void Stop()
    {
        _running = false;
        _listening = false;
        try { _cts?.Cancel(); } catch { /* best effort */ }
        try
        {
            _listener?.Stop();
            _listener = null;
        }
        catch { /* best effort */ }
        // The camera relay is NOT stopped here: it belongs to the
        // Worker, not the listener, so a config reload that rebuilds
        // the listener keeps in-flight live views running (the relay
        // reads the new config through its delegate). The process
        // exit ends the relay; there is no other shutdown path.
        Status = "disabled";
    }

    private string JobRoot => Path.Combine(Config.TempDir, "slice-service");

    private void StartListener(string bind)
    {
        _bindMode = bind;
        // Plain TCP needs no elevation and no URL
        // reservation. Loopback binds 127.0.0.1 only; lan
        // binds 0.0.0.0, which covers every interface —
        // including after a DHCP move — on one socket.
        var address = bind == "lan" ? IPAddress.Any : IPAddress.Loopback;
        var listener = new TcpListener(address, Port);
        listener.Start();
        _listener = listener;
        _listening = true;
        _boundAddresses = new List<string> { address.ToString() };
        _lastRebindCheckUtc = DateTime.UtcNow;
    }

    /// <summary>Primary LAN IPv4s: operational, non-loopback,
    /// non-APIPA addresses. Best effort; an empty list means
    /// loopback-only (the service still works locally).</summary>
    public static IReadOnlyList<string> LanIPv4s()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                        continue;
                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue; // APIPA — not a real LAN address
                    if (!list.Contains(ip))
                        list.Add(ip);
                }
            }
        }
        catch { /* best effort */ }
        return list;
    }

    // ---- Job store ----

    public sealed class ServiceJob
    {
        public required string Id { get; set; }
        public required string Status { get; set; } // queued|mapping|slicing|done|failed|cancelled
        public string Reason { get; set; } = "";
        public string ErrorKind { get; set; } = "";
        /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
        /// B1): named failure code (contract §E.2) when the job
        /// failed in the slicer.</summary>
        public string? ErrorCode { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public string Slicer { get; set; } = "";
        public string TargetModel { get; set; } = "";
        public string FileType { get; set; } = ""; // 3mf|stl|gcode
        public long FileBytes { get; set; }
        public string PresetPrinter { get; set; } = "";
        public string PresetProcess { get; set; } = "";
        public List<string> FilamentPresets { get; set; } = new();
        public string FilamentIds { get; set; } = "";
        public int Plate { get; set; }
        public int Quantity { get; set; } = 1;
        public int TargetTool { get; set; }
        /// <summary>Aux-reach constraint (2026.1204.1798-
        /// aux-reach, CONTRACT.md Sec. E.5): the dashboard's
        /// arrange_min_x_mm query param on the create
        /// endpoint, in mm. Null / <= 0 = no constraint
        /// (today's behavior, unshifted); otherwise the
        /// engine clamps it UP to the 21.0 mm gate and
        /// shifts the printer preset's printable_area so
        /// the arranger places every copy at or right of
        /// it, then re-verifies the arranged extents
        /// before reporting the slice back.</summary>
        public double? ArrangeMinXMm { get; set; }
        public Dictionary<string, string> ExpertSettings { get; set; } = new();
        public List<string> XDropped { get; set; } = new();
        public bool PlateTempFilled { get; set; }
        public string PlateTempNote { get; set; } = "";
        public string? DashboardSliceJobId { get; set; }
        public Inspect3mf.Inspection? Inspection { get; set; }
        public List<GcodeFileParser.GramPlanEntry> GramPlan { get; set; } = new();
        public double? Grams { get; set; }
        public double? Minutes { get; set; }
        public int? Layers { get; set; }
        public double? NozzleMm { get; set; }
        public string ThumbnailFormat { get; set; } = "";
        public int ThumbnailSize { get; set; }
        public long? OutputBytes { get; set; }
        public string InputPath { get; set; } = "";
        public string WorkDir { get; set; } = "";
        public string OutDir { get; set; } = "";
        public string? OutputPath { get; set; }
        public bool IsPlate { get; set; }
        public CancellationTokenSource? RunCts { get; set; }

        public JsonObject ToJson()
        {
            var o = new JsonObject
            {
                ["slice_job_id"] = Id,
                ["status"] = Status,
                ["reason"] = Reason,
                ["error_kind"] = ErrorKind,
                ["error_code"] = ErrorCode,
                ["created_at"] = CreatedAt.ToString("o"),
                ["started_at"] = StartedAt?.ToString("o"),
                ["finished_at"] = FinishedAt?.ToString("o"),
                ["slicer"] = Slicer,
                ["target_model"] = TargetModel,
                ["file_type"] = FileType,
                ["file_bytes"] = FileBytes,
                ["plate"] = Plate,
                ["quantity"] = Quantity,
                ["target_tool"] = TargetTool,
                ["arrange_min_x_mm"] = ArrangeMinXMm,
                ["filament_ids"] = FilamentIds,
                ["x_dropped"] = new JsonArray(XDropped.Select(s => (JsonNode?)s).ToArray()),
                ["plate_temp_filled"] = PlateTempFilled,
                ["plate_temp_note"] = PlateTempNote,
                ["grams"] = Grams,
                ["minutes"] = Minutes,
                ["layers"] = Layers,
                ["nozzle_mm"] = NozzleMm,
                ["output_bytes"] = OutputBytes,
                ["is_plate"] = IsPlate,
            };
            var plan = new JsonArray();
            foreach (var e in GramPlan)
            {
                plan.Add(new JsonObject
                {
                    ["slot"] = e.Slot,
                    ["tool"] = e.Tool,
                    ["grams"] = e.Grams,
                    ["material"] = e.Material,
                    ["color"] = e.Color,
                });
            }
            o["plan"] = plan;
            if (Inspection is not null)
            {
                o["inspection"] = new JsonObject
                {
                    ["plate_count"] = Inspection.PlateCount,
                    ["selected_plate"] = Inspection.SelectedPlate,
                    ["is_bare_model"] = Inspection.IsBareModel,
                    ["printer_model"] = Inspection.PrinterModel,
                    ["supports_enabled"] = Inspection.SupportsEnabled,
                    ["filament_types"] = new JsonArray(Inspection.FilamentTypes.Select(s => (JsonNode?)s).ToArray()),
                    ["filament_colours"] = new JsonArray(Inspection.FilamentColours.Select(s => (JsonNode?)s).ToArray()),
                    ["extruders_on_plate"] = new JsonArray(Inspection.ExtrudersOnPlate.Select(v => (JsonNode?)v).ToArray()),
                    ["objects_on_plate"] = new JsonArray(Inspection.ObjectsOnPlate.Select(s => (JsonNode?)s).ToArray()),
                    ["off_plate_objects"] = new JsonArray(Inspection.OffPlateObjects.Select(s => (JsonNode?)s).ToArray()),
                    ["painted_supports"] = Inspection.PaintedSupports,
                    ["painted_colors"] = Inspection.PaintedColors,
                    ["layer_toolchanges"] = Inspection.LayerToolchanges,
                    ["skipped_objects"] = Inspection.SkippedObjects,
                    ["config_parse_note"] = Inspection.ConfigParseNote,
                    ["plate_instance_count"] = Inspection.PlateInstanceCount,
                    ["first_plate_item_object_id"] = Inspection.FirstPlateItemObjectId,
                };
            }
            if (ThumbnailSize > 0)
            {
                o["thumbnail"] = new JsonObject
                {
                    ["format"] = ThumbnailFormat,
                    ["width"] = ThumbnailSize,
                    ["height"] = ThumbnailSize,
                };
            }
            return o;
        }
    }

    private string JobDir(string id) => Path.Combine(JobRoot, id);

    private void SaveJob(ServiceJob job)
    {
        try
        {
            Directory.CreateDirectory(JobDir(job.Id));
            File.WriteAllText(Path.Combine(JobDir(job.Id), "job.json"),
                job.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* a record that cannot be written is logged by the caller path */ }
    }

    /// <summary>Startup recovery: jobs left `slicing` are
    /// marked `error: interrupted` (a restart never leaves a
    /// job stuck); queued/mapping jobs are kept for the
    /// worker; jobs older than 24 h are deleted.</summary>
    private void RecoverJobs()
    {
        if (!Directory.Exists(JobRoot))
            return;
        foreach (var dir in Directory.GetDirectories(JobRoot))
        {
            var recordPath = Path.Combine(dir, "job.json");
            try
            {
                if (!File.Exists(recordPath))
                {
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                var json = JsonNode.Parse(File.ReadAllText(recordPath))?.AsObject();
                if (json is null)
                {
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                var id = json["slice_job_id"]?.GetValue<string>() ?? Path.GetFileName(dir);
                var created = DateTime.TryParse(json["created_at"]?.GetValue<string>(), out var c)
                    ? c : Directory.GetCreationTimeUtc(dir);
                if (DateTime.UtcNow - created > Retention)
                {
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                var status = json["status"]?.GetValue<string>() ?? "failed";
                if (status == "slicing")
                {
                    json["status"] = "failed";
                    json["reason"] = "Bridge restarted while slicing (interrupted).";
                    json["error_kind"] = "error";
                    json["finished_at"] = DateTime.UtcNow.ToString("o");
                    File.WriteAllText(recordPath, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
                // Queued/mapping jobs are re-registered so the
                // worker picks them up; done/failed/cancelled
                // jobs stay on disk until the sweep.
                if (status is "queued" or "mapping")
                {
                    var job = LoadJobRecord(dir, json);
                    if (job is not null)
                    {
                        lock (_jobsLock)
                            _jobs[job.Id] = job;
                    }
                }
            }
            catch
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    private static ServiceJob? LoadJobRecord(string dir, JsonObject json)
    {
        try
        {
            var id = json["slice_job_id"]?.GetValue<string>() ?? "";
            if (id.Length == 0)
                return null;
            return new ServiceJob
            {
                Id = id,
                Status = json["status"]?.GetValue<string>() ?? "failed",
                Reason = json["reason"]?.GetValue<string>() ?? "",
                ErrorKind = json["error_kind"]?.GetValue<string>() ?? "",
                CreatedAt = DateTime.TryParse(json["created_at"]?.GetValue<string>(), out var c) ? c : DateTime.UtcNow,
                StartedAt = DateTime.TryParse(json["started_at"]?.GetValue<string>(), out var s) ? s : null,
                FinishedAt = DateTime.TryParse(json["finished_at"]?.GetValue<string>(), out var f) ? f : null,
                Slicer = json["slicer"]?.GetValue<string>() ?? "",
                TargetModel = json["target_model"]?.GetValue<string>() ?? "",
                FileType = json["file_type"]?.GetValue<string>() ?? "",
                FileBytes = json["file_bytes"]?.GetValue<long>() ?? 0,
                Plate = json["plate"]?.GetValue<int>() ?? 0,
                Quantity = json["quantity"]?.GetValue<int>() ?? 1,
                TargetTool = json["target_tool"]?.GetValue<int>() ?? 0,
                ArrangeMinXMm = json["arrange_min_x_mm"]?.GetValue<double?>(),
                FilamentIds = json["filament_ids"]?.GetValue<string>() ?? "",
                InputPath = Path.Combine(dir, "input"),
                WorkDir = Path.Combine(dir, "work"),
                OutDir = Path.Combine(dir, "out"),
            };
        }
        catch
        {
            return null;
        }
    }

    private void SweepRetention()
    {
        try
        {
            if (!Directory.Exists(JobRoot))
                return;
            foreach (var dir in Directory.GetDirectories(JobRoot))
            {
                var recordPath = Path.Combine(dir, "job.json");
                DateTime created;
                if (File.Exists(recordPath))
                {
                    try
                    {
                        var json = JsonNode.Parse(File.ReadAllText(recordPath))?.AsObject();
                        created = DateTime.TryParse(json?["created_at"]?.GetValue<string>(), out var c)
                            ? c : Directory.GetCreationTimeUtc(dir);
                    }
                    catch { created = Directory.GetCreationTimeUtc(dir); }
                }
                else
                {
                    created = Directory.GetCreationTimeUtc(dir);
                }
                if (DateTime.UtcNow - created > Retention)
                {
                    var id = Path.GetFileName(dir);
                    lock (_jobsLock)
                        _jobs.Remove(id);
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch { /* the sweep never fails the service */ }
    }

    // ---- Worker loop ----

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        _ = AcceptLoopAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (DateTime.UtcNow - _lastSweepUtc > TimeSpan.FromHours(1))
                {
                    SweepRetention();
                    _lastSweepUtc = DateTime.UtcNow;
                }
                if (DateTime.UtcNow - _lastRebindCheckUtc > TimeSpan.FromMinutes(5))
                {
                    RebindIfNeeded();
                    _lastRebindCheckUtc = DateTime.UtcNow;
                }
                ServiceJob? next = null;
                lock (_jobsLock)
                    next = _jobs.Values
                        .Where(j => j.Status == "queued")
                        .OrderBy(j => j.CreatedAt)
                        .FirstOrDefault();
                if (next is not null)
                    await ProcessJobAsync(next, ct);
                else
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Program.Log($"[slice-service] Worker loop error (continuing): {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch { break; }
            }
        }
    }

    /// <summary>With plain sockets there is nothing to
    /// rebind: a lan listener on 0.0.0.0 already covers
    /// every interface after a DHCP move. This is a
    /// liveness check — restart the listener only if it
    /// died. The accept loop picks the fresh listener up
    /// on its next pass; no second accept loop is started.</summary>
    private void RebindIfNeeded()
    {
        try
        {
            if (!_running)
                return;
            if (_listener is not null && _listening)
                return;
            Program.Log("[slice-service] Listener is not running; restarting it.");
            StartListener(_bindMode);
            Status = "running";
        }
        catch (Exception ex)
        {
            Program.Log($"[slice-service] Listener restart failed ({ex.Message}); the service will retry on the next check.");
            Status = $"failed: listener restart failed ({ex.Message})";
        }
    }

    /// <summary>Self-healing accept loop: a dead listener
    /// waits for the rebind check to restart it, and a
    /// stopped service exits. One loop only — a restart
    /// never spawns a second one.</summary>
    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_running)
                    return;
                var listener = _listener;
                if (listener is null || !_listening)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = HandleConnectionAsync(client, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch (OperationCanceledException) { return; }
            }
            catch (SocketException ex)
            {
                Program.Log($"[slice-service] Accept error ({ex.Message}).");
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var ctx = await SliceHttpTransport.ParseRequestAsync(client, stream, ct);
                if (ctx is null)
                {
                    await SliceHttpTransport.SendSimpleAsync(stream, 400, new JsonObject { ["error"] = "bad request" });
                    return;
                }
                try { await HandleAsync(ctx); }
                finally { try { ctx.Response.Close(); } catch { /* best effort */ } }
            }
        }
        catch (Exception ex)
        {
            Program.Log($"[slice-service] Connection error ({ex.Message}).");
        }
    }

    private async Task ProcessJobAsync(ServiceJob job, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        // The gate is shared with the dashboard poller: a
        // busy gate means "stay queued", never a block.
        var acquired = await SliceEngine.Gate.WaitAsync(0, ct);
        if (!acquired)
            return;
        job.RunCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            job.Status = "slicing";
            job.StartedAt = started;
            SaveJob(job);
            if (job.FileType == "gcode")
            {
                // G-code passthrough: validate already ran at
                // creation; render the thumbnail and finish —
                // no slicer run.
                await FinishGcodePassthroughAsync(job, job.RunCts.Token);
                return;
            }
            // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
            // B4a/d): the same scripts gate the poller runs
            // (SlicePoller.StartSliceAsync) — the service never
            // called it. A stale sync blocks the job here with
            // "bridge scripts are stale — update pending" and
            // the job stays queued (no slice failure recorded);
            // a genuinely unreachable dashboard stays fail-open
            // (EnsureCurrentAsync logs and proceeds).
            if (_scripts is not null)
            {
                await _scripts.EnsureCurrentAsync(job.RunCts.Token);
                if (_scripts.LastSyncStale)
                {
                    Program.Log($"[slice-service] Job {job.Id}: bridge scripts are stale — update pending; job stays queued.");
                    job.Status = "queued";
                    SaveJob(job);
                    return;
                }
            }
            var (ok, engineInput, prepError) = await PrepareEngineInputAsync(job, job.RunCts.Token);
            if (!ok || engineInput is null)
            {
                FailJob(job, prepError ?? "Input preparation failed.", "error");
                return;
            }
            var req = BuildSliceRequest(job, engineInput);
            Program.Log($"[slice-service] Job {job.Id}: started ({job.FileType}, {FormatBytes(job.FileBytes)}, {job.Slicer}, plate {job.Plate}{(job.Quantity > 1 ? $", quantity {job.Quantity}" : "")}{(req.TargetTool != 0 ? $", target tool T{req.TargetTool}" : "")}).");
            var (run, outcome) = await SliceEngine.RunAsync(req, job.RunCts.Token);
            if (run is not null)
            {
                job.XDropped = run.XDropped;
                job.PlateTempFilled = run.PlateTempFilled;
                job.PlateTempNote = run.PlateTempNote;
            }
            if (!outcome.Ok)
            {
                FailJob(job, outcome.Error ?? "Slicing failed.", outcome.ErrorKind ?? "error", outcome.ErrorCode);
                return;
            }
            await FinishSliceAsync(job, run!, outcome, job.RunCts.Token);
        }
        catch (OperationCanceledException) when (job.Status == "cancelled" || ct.IsCancellationRequested)
        {
            // Deleted while slicing, or the service is
            // stopping: a deleted job stays cancelled; a
            // stopping service leaves the record `slicing`
            // so startup recovery marks it interrupted.
            if (job.Status == "cancelled")
            {
                job.FinishedAt = DateTime.UtcNow;
                SaveJob(job);
                Program.Log($"[slice-service] Job {job.Id}: cancelled while slicing.");
            }
        }
        catch (Exception ex)
        {
            FailJob(job, $"Slice service error: {ex.Message}", "error");
        }
        finally
        {
            try { SliceEngine.Gate.Release(); } catch { /* already released */ }
            job.RunCts?.Dispose();
            job.RunCts = null;
        }
    }

    private void FailJob(ServiceJob job, string reason, string kind, string? errorCode = null)
    {
        job.Status = "failed";
        job.Reason = reason;
        job.ErrorKind = kind;
        job.ErrorCode = errorCode;
        job.FinishedAt = DateTime.UtcNow;
        SaveJob(job);
        Program.Log($"[slice-service] Job {job.Id}: failed ({reason}).");
    }

    private SliceEngine.SliceRequest BuildSliceRequest(ServiceJob job, string engineInput)
    {
        var timeout = TimeSpan.FromMinutes(_config.SliceTimeoutMinutes <= 0 ? 15 : _config.SliceTimeoutMinutes);
        var isU1 = string.Equals(job.Slicer, "snapmaker-orca", StringComparison.OrdinalIgnoreCase)
            || (job.TargetModel ?? "").ToLowerInvariant().Contains("u1");
        return new SliceEngine.SliceRequest(
            InputPath: engineInput,
            Slicer: job.Slicer,
            ExePath: SlicerExe(job.Slicer) ?? "",
            PrinterPresetPath: Path.Combine(_config.SlicerPresetsDir ?? "", job.PresetPrinter),
            ProcessPresetPath: Path.Combine(_config.SlicerPresetsDir ?? "", job.PresetProcess),
            FilamentPresetPaths: job.FilamentPresets.Select(f => Path.Combine(_config.SlicerPresetsDir ?? "", f)).ToList(),
            FilamentIds: string.IsNullOrWhiteSpace(job.FilamentIds) ? null : job.FilamentIds,
            Plate: job.Plate,
            Quantity: job.Quantity,
            TargetTool: SliceEngine.EffectiveTargetTool(job.Slicer, job.TargetTool),
            WorkDir: job.WorkDir,
            OutDir: job.OutDir,
            Timeout: timeout,
            IsU1Target: isU1,
            ExpertSettings: job.ExpertSettings.Count > 0 ? job.ExpertSettings : null,
            JobLabel: job.Id,
            ArrangeCopies: SliceAsIs(job) ? 1 : SliceQuantity.NormalizeQuantity(job.Quantity),
            ArrangeMinXMm: job.ArrangeMinXMm,
            TargetModel: job.TargetModel,
            AlternateSlicer: SliceEngine.AlternateSlicerFor(job.Slicer, isU1),
            AlternateExePath: SliceEngine.AlternateSlicerFor(job.Slicer, isU1) is { } altSlicer
                ? SlicerExe(altSlicer)
                : null,
            BuildPlateType: BuildPlate.DefaultFor(job.TargetModel));
    }

    /// <summary>Prepare the engine input: a 3MF becomes an
    /// STL when the slicer cannot take 3MF (snapmaker-orca)
    /// or when the job arranges copies (--load-assemble-list
    /// takes STL paths only). The poller's conversion, shared
    /// via the engine. MULTI-COPY SLICE (2026.1204.1796):
    /// a plate sliced as-is (SliceAsIs) skips the conversion
    /// entirely; otherwise the conversion extracts ONE plate
    /// instance (--item-object-id) and the assemble list
    /// arranges N copies of it — never the whole scene.</summary>
    private async Task<(bool Ok, string? EngineInput, string? Error)> PrepareEngineInputAsync(ServiceJob job, CancellationToken ct)
    {
        var quantity = SliceQuantity.NormalizeQuantity(job.Quantity);
        var sliceAsIs = SliceAsIs(job);
        var needsStl = job.FileType == "3mf"
            && (string.Equals(job.Slicer, "snapmaker-orca", StringComparison.OrdinalIgnoreCase) || job.Quantity > 1)
            && !sliceAsIs;
        if (!needsStl)
            return (true, job.InputPath, null);
        string? extractItemId = null;
        if (job.Quantity > 1)
        {
            if (job.Inspection is null)
                return (false, null, $"Slice quantity {quantity} needs the library 3MF inspected to arrange the copies, and this job carries no inspection.");
            extractItemId = job.Inspection.FirstPlateItemObjectId;
            if (string.IsNullOrWhiteSpace(extractItemId))
                return (false, null, $"The chosen plate carries {job.Inspection.PlateInstanceCount} instances for a quantity of {quantity}, and the first plate item could not be identified (its plate ids are not model object ids), so one instance cannot be extracted to arrange the copies.");
            Program.Log($"[slice-service] Job {job.Id}: plate carries {job.Inspection.PlateInstanceCount} instances for a quantity of {quantity}; extracting one instance (object {extractItemId}) and arranging {quantity} copies of it.");
        }
        var stlPath = Path.Combine(job.WorkDir, "model.stl");
        try { Directory.CreateDirectory(job.WorkDir); } catch (Exception ex) { return (false, null, ex.Message); }
        // U1 PLATE SLICE (2026.1207): same as the poller —
        // a Snapmaker quantity-1 slice converts only the
        // requested plate (--plate N, plate 1 when the job
        // names no plate), with the bed guard from the
        // printer preset; the quantity path (extractItemId
        // set) keeps its single-instance extraction.
        var plateArg = string.Equals(job.Slicer, "snapmaker-orca", StringComparison.OrdinalIgnoreCase) && extractItemId is null
            ? (job.Plate <= 0 ? 1 : job.Plate) : 0;
        var bedArg = plateArg > 0
            ? SliceEngine.TryBedMm(Path.Combine(_config.SlicerPresetsDir ?? "", job.PresetPrinter)) : null;
        var (ok, reason) = await SliceEngine.Convert3mfToStlAsync(
            job.InputPath, stlPath, _config.LithophanePythonPath, _scripts, ct, extractItemId, plateArg, bedArg);
        return ok ? (true, stlPath, null) : (false, null, $"3MF-to-STL conversion failed ({reason}).");
    }

    /// <summary>MULTI-COPY SLICE (2026.1204.1796): a
    /// quantity-N 3MF job whose chosen plate already carries
    /// exactly N instances slices the 3MF directly — no
    /// conversion, no assemble list. Snapmaker Orca never
    /// slices as-is (its CLI cannot take a 3MF).</summary>
    private static bool SliceAsIs(ServiceJob job)
        => !string.Equals(job.Slicer, "snapmaker-orca", StringComparison.OrdinalIgnoreCase)
            && job.FileType == "3mf" && job.Inspection is not null
            && SliceQuantity.SlicePlateAsIs(job.Quantity, job.Inspection.PlateInstanceCount);

    private async Task FinishGcodePassthroughAsync(ServiceJob job, CancellationToken ct)
    {
        var decl = await GcodeFileParser.ParseAsync(job.InputPath, ct);
        if (!decl.ParseOk)
        {
            FailJob(job, $"Uploaded G-code could not be parsed ({decl.ParseError}).", "error");
            return;
        }
        job.GramPlan = GcodeFileParser.BuildGramPlan(decl);
        job.Grams = decl.TotalGrams;
        job.Minutes = decl.TotalMinutes;
        job.Layers = decl.Layers;
        job.NozzleMm = decl.NozzleDiameters.FirstOrDefault(d => d is not null);
        await RenderThumbnailsAsync(job, job.InputPath, ct);
        job.OutputPath = await WriteInjectedGcodeAsync(job, job.InputPath)
            ?? job.InputPath;
        job.IsPlate = false;
        job.OutputBytes = job.OutputPath is not null ? new FileInfo(job.OutputPath).Length : job.FileBytes;
        job.Status = "done";
        job.Reason = $"G-code validated ({job.FileType}, {FormatBytes(job.FileBytes)}); no slicing needed.";
        job.FinishedAt = DateTime.UtcNow;
        SaveJob(job);
        Program.Log($"[slice-service] Job {job.Id}: done (gcode passthrough, {FormatBytes(job.FileBytes)}, {job.Grams?.ToString("0.0") ?? "?"} g).");
    }

    private async Task FinishSliceAsync(ServiceJob job, SliceEngine.RunningSlice run, SliceEngine.SliceOutcome outcome, CancellationToken ct)
    {
        string gcodeToParse;
        if (outcome.PlatePath is not null)
        {
            // Bambu plate: parse the inner G-code for stats
            // + thumbnail; the plate bytes themselves are
            // untouched (v1 boundary — the plate packager is
            // not changed by this build).
            job.IsPlate = true;
            job.OutputPath = outcome.PlatePath;
            gcodeToParse = Path.Combine(job.WorkDir, "plate-inner.gcode");
            try
            {
                using var zip = ZipFile.OpenRead(outcome.PlatePath);
                var entry = zip.GetEntry($"Metadata/plate_{(job.Plate <= 0 ? 1 : job.Plate)}.gcode");
                if (entry is null)
                {
                    FailJob(job, "Bambu plate carries no inner plate G-code to read stats from.", "error");
                    return;
                }
                entry.ExtractToFile(gcodeToParse, overwrite: true);
            }
            catch (Exception ex)
            {
                FailJob(job, $"Bambu plate inner G-code could not be read ({ex.Message}).", "error");
                return;
            }
        }
        else
        {
            job.IsPlate = false;
            gcodeToParse = outcome.GcodePath!;
        }
        var decl = await GcodeFileParser.ParseAsync(gcodeToParse, ct);
        if (!decl.ParseOk)
        {
            FailJob(job, $"Sliced output could not be parsed ({decl.ParseError}).", "error");
            return;
        }
        job.GramPlan = GcodeFileParser.BuildGramPlan(decl);
        job.Grams = decl.TotalGrams;
        job.Minutes = decl.TotalMinutes;
        job.Layers = decl.Layers;
        job.NozzleMm = decl.NozzleDiameters.FirstOrDefault(d => d is not null);
        // Thumbnails render BEFORE the injection: the inject
        // step reads thumbnail.png from the job dir, so it must
        // exist first (an earlier draft injected first and
        // always fell back to the raw output).
        await RenderThumbnailsAsync(job, gcodeToParse, ct);
        if (!job.IsPlate)
        {
            job.OutputPath = await WriteInjectedGcodeAsync(job, outcome.GcodePath!)
                ?? outcome.GcodePath;
        }
        job.OutputBytes = job.OutputPath is not null ? new FileInfo(job.OutputPath).Length : null;
        job.Status = "done";
        job.Reason = $"Sliced for {job.TargetModel}, plate {(job.Plate <= 0 ? 1 : job.Plate)} ({job.Grams?.ToString("0.0") ?? "?"} g, {job.Minutes?.ToString("0") ?? "?"} min, {job.Layers?.ToString() ?? "?"} layers).";
        job.FinishedAt = DateTime.UtcNow;
        SaveJob(job);
        var elapsed = job.StartedAt is not null ? (DateTime.UtcNow - job.StartedAt.Value).TotalSeconds : 0;
        Program.Log($"[slice-service] Job {job.Id}: done ({job.FileType}, {FormatBytes(job.FileBytes)}, {job.Slicer}, {job.Grams?.ToString("0.0") ?? "?"} g, {job.Minutes?.ToString("0") ?? "?"} min, {job.Layers?.ToString() ?? "?"} layers, {elapsed:0.0} s).");
    }

    /// <summary>Render the thumbnails for a job: parse the
    /// preview once, render the profile's requested specs
    /// (plus a PNG and a QOI at the largest size, so the
    /// endpoints always have both), write thumbnail.png /
    /// thumbnail.qoi / preview.psv3.gz into the job dir.</summary>
    private async Task RenderThumbnailsAsync(ServiceJob job, string gcodePath, CancellationToken ct)
    {
        try
        {
            var preview = await ThumbnailRenderer.ParsePreviewAsync(gcodePath, ct);
            var processCopy = Path.Combine(job.WorkDir, "process.json");
            var specs = File.Exists(processCopy)
                ? ThumbnailRenderer.WithRequired(ThumbnailRenderer.ThumbnailSpecsFromPreset(processCopy))
                : ThumbnailRenderer.RequiredSpecs();
            var largest = specs.Max(s => s.Size);
            if (!specs.Any(s => s.Format == "png" && s.Size == largest))
                specs.Add(new ThumbnailRenderer.ThumbnailSpec(largest, "png"));
            if (!specs.Any(s => s.Format == "qoi" && s.Size == largest))
                specs.Add(new ThumbnailRenderer.ThumbnailSpec(largest, "qoi"));
            var rendered = ThumbnailRenderer.RenderThumbnails(preview, specs);
            var png = rendered.Where(r => r.Format == "png").OrderByDescending(r => r.Size).FirstOrDefault();
            var qoi = rendered.Where(r => r.Format == "qoi").OrderByDescending(r => r.Size).FirstOrDefault();
            if (png is not null)
            {
                File.WriteAllBytes(Path.Combine(JobDir(job.Id), "thumbnail.png"), png.Bytes);
                job.ThumbnailFormat = "png";
                job.ThumbnailSize = png.Size;
            }
            // U1 THUMBNAIL FIX (2026.1206.1804): keep every rendered
            // PNG size on disk (thumbnail-<size>.png) so the
            // injection step can add the sizes the slicer skipped
            // — the slicer writes only the 300 block and the U1
            // touchscreen needs the 48 too. thumbnail.png above
            // stays the largest, for the existing consumers.
            foreach (var f in Directory.GetFiles(JobDir(job.Id), "thumbnail-*.png"))
                File.Delete(f);
            foreach (var r in rendered.Where(r => r.Format == "png"))
                File.WriteAllBytes(Path.Combine(JobDir(job.Id), $"thumbnail-{r.Size}.png"), r.Bytes);
            if (qoi is not null)
                File.WriteAllBytes(Path.Combine(JobDir(job.Id), "thumbnail.qoi"), qoi.Bytes);
            var psv3 = ThumbnailRenderer.PackPsv3(preview);
            using (var fs = File.Create(Path.Combine(JobDir(job.Id), "preview.psv3.gz")))
            using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal))
                gz.Write(psv3, 0, psv3.Length);
        }
        catch (Exception ex)
        {
            // A thumbnail failure never fails the slice: the
            // job is done without an image, and the log says
            // so.
            Program.Log($"[slice-service] Job {job.Id}: thumbnail render failed ({ex.Message}); the job is done without an image.");
        }
    }

    /// <summary>Write the G-code with the thumbnail block
    /// injected, via temp file + rename, and verify the new
    /// file is not smaller than the old one. Returns the
    /// injected path, or null when no thumbnail was rendered
    /// (the caller then serves the raw output).</summary>
    private async Task<string?> WriteInjectedGcodeAsync(ServiceJob job, string gcodePath)
    {
        var dir = JobDir(job.Id);
        var thumbFiles = Directory.GetFiles(dir, "thumbnail-*.png");
        if (thumbFiles.Length == 0 && !File.Exists(Path.Combine(dir, "thumbnail.png")))
            return null;
        try
        {
            // U1 THUMBNAIL FIX (2026.1206.1804): inject every
            // rendered PNG size that is missing from the G-code,
            // not just the largest — the slicer writes only the
            // 300 block and the U1 touchscreen needs the 48 too.
            var rendered = new List<ThumbnailRenderer.RenderedThumbnail>();
            foreach (var f in thumbFiles)
            {
                var name = Path.GetFileNameWithoutExtension(f); // thumbnail-48
                if (int.TryParse(name["thumbnail-".Length..], out var size))
                    rendered.Add(new ThumbnailRenderer.RenderedThumbnail(size, "png", await File.ReadAllBytesAsync(f)));
            }
            if (rendered.Count == 0)
            {
                // Legacy single-file layout: the largest PNG only.
                var png = await File.ReadAllBytesAsync(Path.Combine(dir, "thumbnail.png"));
                rendered.Add(new ThumbnailRenderer.RenderedThumbnail(job.ThumbnailSize > 0 ? job.ThumbnailSize : ThumbnailRenderer.DefaultSize, "png", png));
            }
            var text = await File.ReadAllTextAsync(gcodePath);
            var injected = ThumbnailRenderer.InjectMissingThumbnails(text, rendered);
            if (injected == text)
                return null; // every configured size already present
            var outPath = Path.Combine(JobDir(job.Id), "gcode-with-thumb.gcode");
            var tmpPath = outPath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, injected);
            if (new FileInfo(tmpPath).Length < new FileInfo(gcodePath).Length)
            {
                File.Delete(tmpPath);
                Program.Log($"[slice-service] Job {job.Id}: injected G-code was smaller than the original; serving the raw output instead.");
                return null;
            }
            File.Move(tmpPath, outPath, overwrite: true);
            return outPath;
        }
        catch (Exception ex)
        {
            Program.Log($"[slice-service] Job {job.Id}: thumbnail injection failed ({ex.Message}); serving the raw output.");
            return null;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    // ---- HTTP dispatch ----

    private async Task HandleAsync(SliceHttpContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var path = req.Url?.AbsolutePath ?? "/";
            var method = req.HttpMethod.ToUpperInvariant();
            if (method == "GET" && path == "/health")
            {
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["version"] = Program.Version,
                    ["slice_service"] = Status,
                    ["queued"] = QueuedCount,
                });
                return;
            }
            if (method == "GET" && path == "/version")
            {
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["name"] = "C3D Bridge Slice Service",
                    ["api"] = 1,
                    ["version"] = Program.Version,
                    ["features"] = new JsonArray(Features.Select(f => (JsonNode?)f).ToArray()),
                    ["slicers"] = new JsonObject
                    {
                        ["orcaslicer"] = SlicerConfigured("orcaslicer"),
                        ["snapmaker-orca"] = SlicerConfigured("snapmaker-orca"),
                        ["bambu-studio"] = SlicerConfigured("bambu-studio"),
                    },
                });
                return;
            }
            // LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
            // §LIVE-FEED): GET /cam/{key}/live.mjpeg is
            // TOKEN-authenticated (HMAC, ?token=&exp=), NOT
            // header-authenticated — a browser <img> cannot send the
            // X-C3D-Api-Key header. It is routed before the header
            // auth check below, and anything without a valid token
            // gets 401 with no detail. No token, no stream.
            if (method == "GET" && path.StartsWith("/cam/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleCamLiveAsync(ctx);
                return;
            }
            if (!IsAuthorized(req))
            {
                await WriteJsonAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" });
                return;
            }
            if (method == "GET" && path == "/machines") { await HandleMachinesAsync(ctx); return; }
            if (method == "GET" && path == "/printer-info") { await HandlePrinterInfoAsync(ctx); return; }
            if (method == "GET" && path == "/xdef") { await HandleXdefAsync(ctx); return; }
            if (method == "POST" && path == "/slice-jobs") { await HandleCreateJobAsync(ctx); return; }
            if (method == "GET" && path == "/slice-jobs") { await HandleListJobsAsync(ctx); return; }
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[0] == "slice-jobs")
            {
                var id = segments[1];
                if (segments.Length == 2 && method == "GET") { await HandleGetJobAsync(ctx, id); return; }
                if (segments.Length == 2 && method == "DELETE") { await HandleDeleteJobAsync(ctx, id); return; }
                if (segments.Length == 3 && method == "GET" && segments[2] == "gcode") { await HandleGetGcodeAsync(ctx, id); return; }
                if (segments.Length == 3 && method == "GET" && segments[2] == "thumbnail.png") { await HandleGetThumbnailAsync(ctx, id, "thumbnail.png", "image/png"); return; }
                if (segments.Length == 3 && method == "GET" && segments[2] == "thumbnail.qoi") { await HandleGetThumbnailAsync(ctx, id, "thumbnail.qoi", "image/qoi"); return; }
                if (segments.Length == 3 && method == "GET" && segments[2] == "preview") { await HandleGetPreviewAsync(ctx, id); return; }
                if (segments.Length == 3 && method == "GET" && segments[2] == "suggest-map") { await HandleSuggestMapAsync(ctx, id); return; }
                if (segments.Length == 3 && method == "POST" && segments[2] == "map") { await HandleMapAsync(ctx, id); return; }
            }
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = "unknown route" });
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(ctx, 500, new JsonObject { ["error"] = $"slice service error: {ex.Message}" });
            }
            catch { /* the response itself failed; nothing more to do */ }
        }
    }

    private bool IsAuthorized(SliceHttpRequest req)
    {
        var provided = req.Headers["X-C3D-Api-Key"];
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(_apiKey))
            return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(_apiKey);
        if (a.Length != b.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed, CONTRACT.md
    /// §LIVE-FEED): GET /cam/{key}/live.mjpeg?token={token}&amp;exp={exp}.
    /// Token-authenticated only: the token is lowercase hex
    /// HMAC-SHA256(bridge API key, "live:{key}:{exp}"), exp = unix
    /// seconds, valid 900 s. A missing/invalid/expired token gets 401
    /// with no detail; an unknown printer key gets 404; a printer
    /// whose source yields no frame gets 503 — never an empty stream.
    /// A valid request streams multipart/x-mixed-replace until the
    /// viewer disconnects (a disconnect mid-stream is normal, not an
    /// error, and is not logged as one) or the relay stops. No URL,
    /// credential, or access code is ever logged here.</summary>
    private async Task HandleCamLiveAsync(SliceHttpContext ctx)
    {
        var segments = (ctx.Request.Url?.AbsolutePath ?? "/").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (_cameraRelay is null || segments.Length != 3
            || !string.Equals(segments[0], "cam", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(segments[2], "live.mjpeg", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = "unknown route" });
            return;
        }
        var key = CameraRelay.NormalizePrinterKey(segments[1]);
        if (key.Length == 0)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = "unknown route" });
            return;
        }
        var query = ParseQuery(ctx.Request.Url?.Query);
        var token = QueryFirst(query, "token");
        var exp = QueryFirst(query, "exp");
        var apiKey = _getApiKey();
        if (string.IsNullOrWhiteSpace(apiKey) || !CameraRelay.ValidateLiveToken(apiKey, key, token, exp))
        {
            await WriteJsonAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" });
            return;
        }
        if (!_cameraRelay.HasSource(key))
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = "unknown route" });
            return;
        }
        CameraRelayHandle? handle;
        try { handle = await _cameraRelay.AcquireAsync(key, CancellationToken.None); }
        catch (OperationCanceledException)
        {
            await WriteJsonAsync(ctx, 503, new JsonObject { ["error"] = "camera source unavailable" });
            return;
        }
        if (handle is null)
        {
            await WriteJsonAsync(ctx, 503, new JsonObject { ["error"] = "camera source unavailable" });
            return;
        }
        await using (handle)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=c3dframe";
            ctx.Response.AddHeader("Cache-Control", "no-cache, no-store, must-revalidate");
            Program.Log($"[camera-relay] Live view started for '{key}'.");
            try
            {
                await foreach (var frame in handle.ReadFramesAsync(CancellationToken.None))
                {
                    var head = Encoding.ASCII.GetBytes(
                        $"--c3dframe\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
                    await ctx.Response.OutputStream.WriteAsync(head, 0, head.Length);
                    await ctx.Response.OutputStream.WriteAsync(frame, 0, frame.Length);
                    await ctx.Response.OutputStream.WriteAsync(new byte[] { (byte)'\r', (byte)'\n' }, 0, 2);
                    await ctx.Response.OutputStream.FlushAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Viewer went away mid-stream: normal, not an error.
            }
            Program.Log($"[camera-relay] Live view ended for '{key}'.");
        }
    }

    private static Dictionary<string, List<string>> ParseQuery(string? query)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
            return map;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? Uri.UnescapeDataString(pair[..eq].Replace('+', ' ')) : Uri.UnescapeDataString(pair);
            var value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
            if (!map.TryGetValue(key, out var list))
                map[key] = list = new List<string>();
            list.Add(value);
        }
        return map;
    }

    private static string? QueryFirst(Dictionary<string, List<string>> query, string key)
        => query.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : null;

    private static async Task WriteJsonAsync(SliceHttpContext ctx, int status, JsonObject obj)
    {
        var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }

    private static async Task WriteFileAsync(SliceHttpContext ctx, string path, string contentType, string fileName, string? contentEncoding = null)
    {
        var info = new FileInfo(path);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType;
        ctx.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{fileName}\"");
        if (contentEncoding is not null)
            ctx.Response.AddHeader("Content-Encoding", contentEncoding);
        ctx.Response.ContentLength64 = info.Length;
        await using var fs = File.OpenRead(path);
        await fs.CopyToAsync(ctx.Response.OutputStream);
        ctx.Response.Close();
    }

    private ServiceJob? FindJob(string id)
    {
        lock (_jobsLock)
            return _jobs.TryGetValue(id, out var job) ? job : null;
    }

    // ---- Discovery endpoints ----

    private async Task HandleMachinesAsync(SliceHttpContext ctx)
    {
        var list = new JsonArray();
        var presetsDir = _config.SlicerPresetsDir;
        if (!string.IsNullOrWhiteSpace(presetsDir) && Directory.Exists(presetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(presetsDir, "*.json").OrderBy(f => f))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (!doc.RootElement.TryGetProperty("type", out var typeEl))
                        continue;
                    if (!string.Equals(typeEl.GetString(), "machine", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var name = doc.RootElement.TryGetProperty("name", out var nEl)
                        ? nEl.GetString() ?? Path.GetFileNameWithoutExtension(file)
                        : Path.GetFileNameWithoutExtension(file);
                    list.Add(new JsonObject
                    {
                        ["name"] = name,
                        ["vendor"] = VendorFromName(name),
                        ["file"] = Path.GetFileName(file),
                    });
                }
                catch { /* one bad preset never fails the list */ }
            }
        }
        await WriteJsonAsync(ctx, 200, new JsonObject { ["machines"] = list });
    }

    private static string VendorFromName(string name)
    {
        foreach (var vendor in new[] { "Bambu Lab", "Snapmaker", "Prusa", "Creality", "Elegoo", "Anycubic", "Flashforge" })
            if (name.StartsWith(vendor, StringComparison.OrdinalIgnoreCase))
                return vendor;
        return "Other";
    }

    private async Task HandlePrinterInfoAsync(SliceHttpContext ctx)
    {
        var query = ParseQuery(ctx.Request.Url?.Query);
        var model = QueryFirst(query, "model") ?? "";
        if (string.IsNullOrWhiteSpace(model))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "model is required" });
            return;
        }
        var (path, name) = FindMachineProfile(model);
        if (path is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no machine profile for model '{model}' on this bridge" });
            return;
        }
        var flat = SlicerProfiles.FlattenPreset(path, _config.SlicerPresetsDir);
        var bed = SlicerProfiles.BedDimensions(flat);
        var nozzles = SlicerProfiles.MachineNozzles(_config.SlicerPresetsDir ?? "", path);
        var materials = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var presetsDir = _config.SlicerPresetsDir;
        if (!string.IsNullOrWhiteSpace(presetsDir) && Directory.Exists(presetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(presetsDir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (doc.RootElement.TryGetProperty("type", out var t)
                        && string.Equals(t.GetString(), "filament", StringComparison.OrdinalIgnoreCase)
                        && doc.RootElement.TryGetProperty("filament_type", out var ft))
                    {
                        var v = ft.ValueKind == JsonValueKind.String ? ft.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(v))
                            materials.Add(v.Trim());
                    }
                }
                catch { /* best effort */ }
            }
        }
        await WriteJsonAsync(ctx, 200, new JsonObject
        {
            ["name"] = name,
            ["vendor"] = VendorFromName(name ?? ""),
            ["file"] = Path.GetFileName(path),
            ["bed"] = bed is null ? null : new JsonArray(bed.Value.W, bed.Value.D, bed.Value.H),
            ["nozzles"] = new JsonArray(nozzles.Select(v => (JsonNode?)v).ToArray()),
            ["pause"] = SlicerProfiles.HasPauseGcode(flat),
            ["materials"] = new JsonArray(materials.Select(m => (JsonNode?)m).ToArray()),
        });
    }

    private async Task HandleXdefAsync(SliceHttpContext ctx)
    {
        var query = ParseQuery(ctx.Request.Url?.Query);
        var vendor = QueryFirst(query, "vendor") ?? "";
        var machine = QueryFirst(query, "machine") ?? "";
        if (string.IsNullOrWhiteSpace(machine))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "machine is required" });
            return;
        }
        var (path, name) = FindMachineProfile(machine, vendor);
        if (path is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no machine profile for '{machine}' on this bridge" });
            return;
        }
        var flat = SlicerProfiles.FlattenPreset(path, _config.SlicerPresetsDir);
        var bed = SlicerProfiles.BedDimensions(flat);
        // Process temps: the best-matching process preset by
        // machine name. Null when no process preset matches
        // — the caller then does not pre-fill temps.
        JsonObject? processTemps = null;
        var processPath = FindProcessPresetForMachine(name ?? machine);
        if (processPath is not null)
        {
            var procFlat = SlicerProfiles.FlattenPreset(processPath, _config.SlicerPresetsDir);
            processTemps = new JsonObject();
            foreach (var key in new[] { "nozzle_temperature", "hot_plate_temp", "textured_plate_temp",
                "cool_plate_temp", "engineering_plate_temp", "smooth_plate_temp", "layer_height" })
            {
                if (procFlat.TryGetPropertyValue(key, out var node) && node is not null)
                    processTemps[key] = node.DeepClone();
            }
        }
        await WriteJsonAsync(ctx, 200, new JsonObject
        {
            ["machine"] = name,
            ["bed"] = bed is null ? null : new JsonArray(bed.Value.W, bed.Value.D, bed.Value.H),
            ["nozzles"] = new JsonArray(SlicerProfiles.MachineNozzles(_config.SlicerPresetsDir ?? "", path).Select(v => (JsonNode?)v).ToArray()),
            ["pause"] = SlicerProfiles.HasPauseGcode(flat),
            ["process_temps"] = processTemps,
            ["note"] = processTemps is null ? "no process preset matches this machine by name; process temps are not pre-filled." : "",
        });
    }

    private (string? Path, string? Name) FindMachineProfile(string model, string? vendor = null)
    {
        var presetsDir = _config.SlicerPresetsDir;
        if (string.IsNullOrWhiteSpace(presetsDir) || !Directory.Exists(presetsDir))
            return (null, null);
        var want = NormalizeName(model);
        foreach (var file in Directory.EnumerateFiles(presetsDir, "*.json").OrderBy(f => f))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (!doc.RootElement.TryGetProperty("type", out var t)
                    || !string.Equals(t.GetString(), "machine", StringComparison.OrdinalIgnoreCase))
                    continue;
                var name = doc.RootElement.TryGetProperty("name", out var nEl)
                    ? nEl.GetString() ?? Path.GetFileNameWithoutExtension(file)
                    : Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(vendor)
                    && !string.Equals(VendorFromName(name), vendor, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (NormalizeName(name).Contains(want, StringComparison.Ordinal))
                    return (file, name);
            }
            catch { /* best effort */ }
        }
        return (null, null);
    }

    private string? FindProcessPresetForMachine(string machineName)
    {
        var presetsDir = _config.SlicerPresetsDir;
        if (string.IsNullOrWhiteSpace(presetsDir) || !Directory.Exists(presetsDir))
            return null;
        var want = NormalizeName(machineName);
        // Prefer a process preset whose name carries the
        // machine model; fall back to any process preset
        // only when exactly one exists.
        string? fallback = null;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(presetsDir, "*.json").OrderBy(f => f))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (!doc.RootElement.TryGetProperty("type", out var t)
                    || !string.Equals(t.GetString(), "process", StringComparison.OrdinalIgnoreCase))
                    continue;
                count++;
                fallback ??= file;
                var name = doc.RootElement.TryGetProperty("name", out var nEl)
                    ? nEl.GetString() ?? Path.GetFileNameWithoutExtension(file)
                    : Path.GetFileNameWithoutExtension(file);
                if (NormalizeName(name).Contains(want, StringComparison.Ordinal)
                    || want.Contains(NormalizeName(name), StringComparison.Ordinal))
                    return file;
            }
            catch { /* best effort */ }
        }
        return count == 1 ? fallback : null;
    }

    private static string NormalizeName(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in (s ?? "").ToLowerInvariant())
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                sb.Append(c);
        return sb.ToString();
    }

    // ---- Job endpoints ----

    private async Task HandleListJobsAsync(SliceHttpContext ctx)
    {
        var arr = new JsonArray();
        lock (_jobsLock)
        {
            foreach (var job in _jobs.Values.OrderByDescending(j => j.CreatedAt))
            {
                arr.Add(new JsonObject
                {
                    ["slice_job_id"] = job.Id,
                    ["status"] = job.Status,
                    ["created_at"] = job.CreatedAt.ToString("o"),
                });
            }
        }
        await WriteJsonAsync(ctx, 200, new JsonObject { ["jobs"] = arr });
    }

    private async Task HandleGetJobAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        if (job is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no slice job '{id}'" });
            return;
        }
        await WriteJsonAsync(ctx, 200, job.ToJson());
    }

    private async Task HandleDeleteJobAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        if (job is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no slice job '{id}'" });
            return;
        }
        lock (_jobsLock)
        {
            if (job.Status is "queued" or "mapping")
            {
                job.Status = "cancelled";
                job.FinishedAt = DateTime.UtcNow;
                SaveJob(job);
            }
            else if (job.Status == "slicing")
            {
                job.Status = "cancelled";
                try { job.RunCts?.Cancel(); } catch { /* best effort */ }
                SaveJob(job);
            }
        }
        await WriteJsonAsync(ctx, 200, job.ToJson());
    }

    private async Task HandleGetGcodeAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        if (job is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no slice job '{id}'" });
            return;
        }
        if (job.Status != "done" || job.OutputPath is null || !File.Exists(job.OutputPath))
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"slice job '{id}' has no output yet" });
            return;
        }
        var plate = job.Plate <= 0 ? 1 : job.Plate;
        var fileName = job.IsPlate ? $"plate{plate}.gcode.3mf" : $"plate{plate}.gcode";
        await WriteFileAsync(ctx, job.OutputPath, "application/octet-stream", fileName);
    }

    private async Task HandleGetThumbnailAsync(SliceHttpContext ctx, string id, string file, string contentType)
    {
        var job = FindJob(id);
        var path = job is null ? null : Path.Combine(JobDir(id), file);
        if (job is null || path is null || !File.Exists(path))
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"slice job '{id}' has no {file} yet" });
            return;
        }
        await WriteFileAsync(ctx, path, contentType, file);
    }

    private async Task HandleGetPreviewAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        var path = job is null ? null : Path.Combine(JobDir(id), "preview.psv3.gz");
        if (job is null || path is null || !File.Exists(path))
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"slice job '{id}' has no preview yet" });
            return;
        }
        await WriteFileAsync(ctx, path, "application/octet-stream", "preview.psv3.gz", contentEncoding: "gzip");
    }

    private async Task HandleSuggestMapAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        if (job is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no slice job '{id}'" });
            return;
        }
        var query = ParseQuery(ctx.Request.Url?.Query);
        var printer = QueryFirst(query, "printer") ?? "";
        if (string.IsNullOrWhiteSpace(printer))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "printer is required" });
            return;
        }
        var project = ProjectFilaments(job);
        if (project.Count == 0)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "this job carries no filament information to map" });
            return;
        }
        var ams = _getLiveAms(printer);
        if (ams is null || !ams.Known)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no live slot state for printer '{printer}'" });
            return;
        }
        var slots = ams.Slots.Select(s => new FilamentMapper.SlotCandidate(s.Slot, s.Material, s.Color, IsEmpty: false, IsLocked: false)).ToList();
        var suggestions = FilamentMapper.Suggest(project, slots);
        var arr = new JsonArray();
        foreach (var s in suggestions)
        {
            var alts = new JsonArray();
            foreach (var (slot, score) in s.Alternatives)
                alts.Add(new JsonObject { ["slot"] = slot, ["score"] = Math.Round(score, 1) });
            arr.Add(new JsonObject
            {
                ["filament_index"] = s.FilamentIndex,
                ["material"] = s.FilamentMaterial,
                ["color"] = s.FilamentColor,
                ["slot"] = s.Slot,
                ["score"] = s.Score is 0 ? null : Math.Round(s.Score, 1),
                ["alternatives"] = alts,
                ["ambiguous"] = s.Ambiguous,
            });
        }
        await WriteJsonAsync(ctx, 200, new JsonObject { ["slice_job_id"] = id, ["printer"] = printer, ["suggestions"] = arr });
    }

    /// <summary>The filaments the job needs, in extruder
    /// order: from the 3MF inspection when present, else
    /// from the sliced output's header when the job is done.
    /// Empty when neither exists — the caller then has
    /// nothing to map.</summary>
    private static List<FilamentMapper.ProjectFilament> ProjectFilaments(ServiceJob job)
    {
        var list = new List<FilamentMapper.ProjectFilament>();
        if (job.Inspection is not null)
        {
            foreach (var extruder in job.Inspection.ExtrudersOnPlate)
            {
                var idx = extruder - 1;
                var material = idx >= 0 && idx < job.Inspection.FilamentTypes.Count
                    ? job.Inspection.FilamentTypes[idx] : "";
                var color = idx >= 0 && idx < job.Inspection.FilamentColours.Count
                    ? job.Inspection.FilamentColours[idx] : "";
                list.Add(new FilamentMapper.ProjectFilament(material, color));
            }
            return list;
        }
        return list;
    }

    private async Task HandleMapAsync(SliceHttpContext ctx, string id)
    {
        var job = FindJob(id);
        if (job is null)
        {
            await WriteJsonAsync(ctx, 404, new JsonObject { ["error"] = $"no slice job '{id}'" });
            return;
        }
        string body;
        using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            body = await reader.ReadToEndAsync();
        JsonObject? map;
        try { map = JsonNode.Parse(body)?.AsObject(); }
        catch { map = null; }
        if (map is null)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "body must be JSON" });
            return;
        }
        var filamentIds = map["filament_ids"]?.GetValue<string>() ?? "";
        var printer = map["printer"]?.GetValue<string>() ?? "";
        if (job.Status != "mapping")
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"job '{id}' is {job.Status}, not mapping" });
            return;
        }
        if (!string.IsNullOrWhiteSpace(printer) && !string.IsNullOrWhiteSpace(job.TargetModel)
            && !string.Equals(NormalizeName(printer), NormalizeName(job.TargetModel), StringComparison.Ordinal))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"map is for printer '{printer}' but the job is for '{job.TargetModel}'" });
            return;
        }
        if (!TryParseFilamentIds(filamentIds, out var parsed) || parsed.Count == 0 || parsed.Count > 4)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "filament_ids must be 1-4 comma-separated positions (1-4)" });
            return;
        }
        lock (_jobsLock)
        {
            job.FilamentIds = string.Join(",", parsed);
            job.Status = "queued";
            SaveJob(job);
        }
        await WriteJsonAsync(ctx, 200, job.ToJson());
    }

    private static bool TryParseFilamentIds(string value, out List<int> parsed)
    {
        parsed = new List<int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part.Trim(), out var v) || v < 1 || v > 4)
                return false;
            parsed.Add(v);
        }
        return parsed.Count > 0;
    }

    // ---- Job creation + validation ----

    private async Task HandleCreateJobAsync(SliceHttpContext ctx)
    {
        var query = ParseQuery(ctx.Request.Url?.Query);
        var slicer = (QueryFirst(query, "slicer") ?? "").Trim().ToLowerInvariant();
        var targetModel = QueryFirst(query, "target_model") ?? "";
        var plateRaw = QueryFirst(query, "plate") ?? "0";
        var quantityRaw = QueryFirst(query, "quantity") ?? "1";
        var targetToolRaw = QueryFirst(query, "target_tool") ?? "0";
        var filamentIds = QueryFirst(query, "filament_ids") ?? "";
        var dashboardSliceJobId = QueryFirst(query, "slice_job_id");
        var expertSettings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in query)
            if (kv.Key.StartsWith("x_", StringComparison.OrdinalIgnoreCase) && kv.Value.Count > 0)
                expertSettings[kv.Key[2..]] = kv.Value[0];

        // Fail fast, before anything is queued or written.
        if (!MachineInfo.KnownSlicers.Contains(slicer))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"unknown slicer '{slicer}' (known: {string.Join(", ", MachineInfo.KnownSlicers)})" });
            return;
        }
        var exe = SlicerExe(slicer);
        if (exe is null)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"slicer '{slicer}' is not configured on this bridge (no executable path in bridge-config)" });
            return;
        }
        if (!int.TryParse(plateRaw, out var plate) || plate < 0)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "plate must be an integer >= 0 (0 = all plates)" });
            return;
        }
        if (!int.TryParse(quantityRaw, out var quantity) || quantity < 1)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "quantity must be an integer >= 1" });
            return;
        }
        if (!int.TryParse(targetToolRaw, out var targetTool) || targetTool < 0 || targetTool > 3)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "target_tool must be 0-3" });
            return;
        }
        // AUX-REACH (2026.1204.1798-aux-reach, CONTRACT.md
        // Sec. E.5): arrange_min_x_mm, in mm — the minimum X
        // every arranged copy must satisfy, so a job sliced
        // for the aux nozzle lands inside the aux-reachable
        // area. Absent = no constraint. A non-numeric value
        // is a 400 (fail fast, before anything is queued);
        // <= 0 reads as unset (the engine treats it as no
        // constraint); a value below the 21.0 mm gate is
        // clamped UP by the engine, never refused.
        double? arrangeMinXMm = null;
        var arrangeMinXRaw = QueryFirst(query, "arrange_min_x_mm");
        if (!string.IsNullOrWhiteSpace(arrangeMinXRaw))
        {
            if (!double.TryParse(arrangeMinXRaw.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedMinX))
            {
                await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "arrange_min_x_mm must be a number (mm)" });
                return;
            }
            arrangeMinXMm = parsedMinX;
        }
        if (!string.IsNullOrWhiteSpace(filamentIds) && (!TryParseFilamentIds(filamentIds, out _) ))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "filament_ids must be comma-separated positions (1-4)" });
            return;
        }
        if (quantity > 1 && plate == 0)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "quantity > 1 needs a specific plate; this job slices all plates (plate 0)" });
            return;
        }
        if (string.IsNullOrWhiteSpace(_config.SlicerPresetsDir) || !Directory.Exists(_config.SlicerPresetsDir))
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "slicer presets folder is not configured on this bridge" });
            return;
        }
        // Presets are required for STL/3MF jobs (a G-code
        // upload skips the slicer entirely). Bare file names
        // under the presets folder only — never a path that
        // escapes it.
        var presetPrinter = QueryFirst(query, "preset_printer") ?? "";
        var presetProcess = QueryFirst(query, "preset_process") ?? "";
        var presetFilament = QueryFirst(query, "preset_filament") ?? "";
        var filamentsParam = query.TryGetValue("filaments", out var filList) ? filList : new List<string>();
        var filaments = filamentsParam
            .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(v => v.Trim())
            .Where(v => v.Length > 0)
            .ToList();
        if (filaments.Count == 0 && !string.IsNullOrWhiteSpace(presetFilament))
            filaments.Add(presetFilament.Trim());
        if (filaments.Count > 4)
        {
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "at most 4 filaments per job" });
            return;
        }

        var id = "svc-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var dir = JobDir(id);
        Directory.CreateDirectory(dir);
        var inputPath = Path.Combine(dir, "input");
        long fileBytes;
        try
        {
            fileBytes = await StreamBodyToFileAsync(ctx, inputPath);
        }
        catch (InvalidOperationException ex) when (ex.Message == "too-large")
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            await WriteJsonAsync(ctx, 413, new JsonObject { ["error"] = $"model file is over the {MaxUploadBytes / (1024 * 1024)} MB upload cap" });
            return;
        }
        catch (Exception ex)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"could not read the uploaded model ({ex.Message})" });
            return;
        }
        if (fileBytes == 0)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "uploaded model is empty" });
            return;
        }
        var fileType = DetectUploadKind(inputPath);
        if (fileType is null)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = "uploaded file is neither a 3MF nor an STL nor G-code" });
            return;
        }
        // G-code uploads need no presets; STL/3MF jobs do.
        if (fileType != "gcode")
        {
            var presetError = ValidatePresets(presetPrinter, presetProcess, filaments);
            if (presetError is not null)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
                await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = presetError });
                return;
            }
        }
        var job = new ServiceJob
        {
            Id = id,
            Status = "queued",
            CreatedAt = DateTime.UtcNow,
            Slicer = slicer,
            TargetModel = targetModel,
            FileType = fileType,
            FileBytes = fileBytes,
            PresetPrinter = presetPrinter,
            PresetProcess = presetProcess,
            FilamentPresets = filaments,
            FilamentIds = filamentIds,
            Plate = plate,
            Quantity = quantity,
            TargetTool = targetTool,
            ArrangeMinXMm = arrangeMinXMm,
            ExpertSettings = expertSettings,
            DashboardSliceJobId = string.IsNullOrWhiteSpace(dashboardSliceJobId) ? null : dashboardSliceJobId,
            InputPath = inputPath,
            WorkDir = Path.Combine(dir, "work"),
            OutDir = Path.Combine(dir, "out"),
        };
        // 3MF: inspect the chosen plate before queueing.
        // G-code: inspect head + tail before queueing.
        if (fileType == "3mf")
        {
            var (ok, inspection, inspectError) = Inspect3mf.Inspect(inputPath, plate);
            if (!ok || inspection is null)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
                await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"3MF inspection failed: {inspectError}" });
                return;
            }
            job.Inspection = inspection;
            // MULTI-COPY SLICE (2026.1204.1796): a multi-
            // plate 3MF is no longer refused for quantity
            // > 1 — the old refusal existed because the
            // conversion merged every plate's objects onto
            // one plate. A plate now slices as-is when it
            // already carries the requested instances, and
            // otherwise one instance is extracted from the
            // chosen plate; neither merges plates.
            // Two-phase mapping: a multi-filament file with
            // no map waits for the caller's map instead of
            // queueing blind.
            if (inspection.ExtrudersOnPlate.Count > 1 && string.IsNullOrWhiteSpace(filamentIds))
            {
                job.Status = "mapping";
                job.Reason = "Multi-filament file: send a filament map before slicing.";
            }
        }
        else if (fileType == "gcode")
        {
            var (ok, gcodeError) = InspectGcode(inputPath, targetModel);
            if (!ok)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
                await WriteJsonAsync(ctx, 400, new JsonObject { ["error"] = $"G-code inspection failed: {gcodeError}" });
                return;
            }
        }
        lock (_jobsLock)
            _jobs[job.Id] = job;
        SaveJob(job);
        Program.Log($"[slice-service] Job {job.Id}: created ({fileType}, {FormatBytes(fileBytes)}, {slicer}, plate {plate}, {job.Status}{(AuxReach.EffectiveArrangeMinX(job.ArrangeMinXMm) is { } arrangeMinX ? $", aux-reach: arrange min X {AuxReach.FormatCoord(arrangeMinX)} mm" : "")}).");
        var response = new JsonObject
        {
            ["slice_job_id"] = job.Id,
            ["status"] = job.Status,
        };
        if (job.Status == "mapping" && job.Inspection is not null)
        {
            response["reason"] = job.Reason;
            var fils = new JsonArray();
            foreach (var extruder in job.Inspection.ExtrudersOnPlate)
            {
                var idx = extruder - 1;
                fils.Add(new JsonObject
                {
                    ["extruder"] = extruder,
                    ["material"] = idx >= 0 && idx < job.Inspection.FilamentTypes.Count ? job.Inspection.FilamentTypes[idx] : "",
                    ["color"] = idx >= 0 && idx < job.Inspection.FilamentColours.Count ? job.Inspection.FilamentColours[idx] : "",
                });
            }
            response["filaments"] = fils;
        }
        await WriteJsonAsync(ctx, 202, response);
    }

    /// <summary>Stream the request body to a file, counting
    /// bytes; throws InvalidOperationException("too-large")
    /// past the upload cap. The body is never held in
    /// memory whole.</summary>
    private static async Task<long> StreamBodyToFileAsync(SliceHttpContext ctx, string path)
    {
        long total = 0;
        await using var fs = File.Create(path);
        var buffer = new byte[81920];
        int read;
        while ((read = await ctx.Request.InputStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxUploadBytes)
            {
                await fs.DisposeAsync();
                try { File.Delete(path); } catch { /* best effort */ }
                throw new InvalidOperationException("too-large");
            }
            await fs.WriteAsync(buffer, 0, read);
        }
        return total;
    }

    /// <summary>Detect an uploaded file's kind from its
    /// bytes — 3MF is a ZIP (PK magic); STL is ASCII
    /// ("solid" header) or binary (size == 84 + 50 ×
    /// triangle count); G-code is plain text with real G/M
    /// command lines and no NUL bytes. Null when none.</summary>
    public static string? DetectUploadKind(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 5) return null;
            var head = new byte[84];
            using (var fs = File.OpenRead(path))
            {
                var read = fs.Read(head, 0, head.Length);
                if (read >= 2 && head[0] == (byte)'P' && head[1] == (byte)'K')
                    return "3mf";
                if (read >= 5
                    && (head[0] == (byte)'s' || head[0] == (byte)'S')
                    && (head[1] == (byte)'o' || head[1] == (byte)'O')
                    && (head[2] == (byte)'l' || head[2] == (byte)'L')
                    && (head[3] == (byte)'i' || head[3] == (byte)'I')
                    && (head[4] == (byte)'d' || head[4] == (byte)'D'))
                    return "stl";
            }
            if (info.Length >= 84)
            {
                uint count = (uint)(head[80] | (head[81] << 8) | (head[82] << 16) | (head[83] << 24));
                if (info.Length == 84L + 50L * count)
                    return "stl";
            }
            // G-code: the first 4 KB carry G/M command lines
            // and no NUL bytes.
            using (var fs = File.OpenRead(path))
            {
                var buf = new byte[Math.Min(4096, (int)info.Length)];
                var read = fs.Read(buf, 0, buf.Length);
                var text = Encoding.UTF8.GetString(buf, 0, read);
                if (text.Contains('\0')) return null;
                var commands = 0;
                foreach (var line in text.Split('\n'))
                {
                    var t = line.TrimStart();
                    if (t.Length >= 2 && (t[0] == 'G' || t[0] == 'M') && char.IsDigit(t[1]))
                        commands++;
                    if (commands >= 3) return "gcode";
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private string? ValidatePresets(string printer, string process, List<string> filaments)
    {
        string? Resolve(string name, string what)
        {
            if (string.IsNullOrWhiteSpace(name))
                return $"{what} preset is required";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.Contains('/') || name.Contains('\\') || name == ".." || name.Contains(".."))
                return $"{what} preset name '{name}' is not a bare file name";
            var path = Path.Combine(_config.SlicerPresetsDir ?? "", name);
            if (!File.Exists(path))
                return $"{what} preset '{name}' was not found in the slicer presets folder";
            return null;
        }
        return Resolve(printer, "printer")
            ?? Resolve(process, "process")
            ?? filaments.Select(f => Resolve(f, "filament")).FirstOrDefault(e => e is not null);
    }

    private string? SlicerExe(string slicer) =>
        // SLICER LOCATION DETECTION (2026.1207): the resolver's
        // full order — the configured path when it exists, else
        // detection (registry, known locations, PATH). A stale
        // configured path pointing at a moved/deleted install
        // falls through to the real one instead of failing the
        // slice, and a slicer that was never configured still
        // slices when it is installed.
        SlicerResolver.ResolvePath(slicer, _config);

    private bool SlicerConfigured(string slicer) => SlicerExe(slicer) is not null;

    // ---- G-code upload inspection (analysis §2.9) ----

    /// <summary>Inspect an uploaded G-code file: read the
    /// first and last 256 KB (head + tail only), check it
    /// looks like G-code, collect the tools, read
    /// printer_model / filament_type from the header/footer.
    /// More than one tool → gcode_multi (refused as a
    /// single-tool upload). A printer mismatch against the
    /// requested target is a refusal with both names.</summary>
    public static (bool Ok, string? Error) InspectGcode(string path, string? expectedPrinterModel)
    {
        try
        {
            var info = new FileInfo(path);
            var head = ReadChunk(path, 0, 256 * 1024);
            var tail = info.Length > 256 * 1024
                ? ReadChunk(path, info.Length - 256 * 1024, 256 * 1024)
                : "";
            var text = head + "\n" + tail;
            var head4k = head.Length > 4096 ? head[..4096] : head;
            if (head4k.Contains('\0'))
                return (false, "file contains NUL bytes; not plain G-code text.");
            var commands = 0;
            foreach (var line in head.Split('\n'))
            {
                var t = line.TrimStart();
                if (t.Length >= 2 && (t[0] == 'G' || t[0] == 'M') && char.IsDigit(t[1]))
                    commands++;
                if (commands >= 3) break;
            }
            if (commands < 3)
                return (false, "file carries no recognizable G/M command lines; not G-code.");
            var tools = new HashSet<int>();
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                var m = System.Text.RegularExpressions.Regex.Match(t, @"^T(\d+)\s*(;.*)?$");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var ti) && GcodeFileParser.IsRealToolIndex(ti))
                    tools.Add(ti);
            }
            if (tools.Count > 1)
                return (false, $"gcode_multi: file uses {tools.Count} tools (T{string.Join(", T", tools.OrderBy(v => v))}); a multi-tool G-code upload is refused as a single-tool upload.");
            string? printerModel = null;
            string? filamentType = null;
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                var pm = System.Text.RegularExpressions.Regex.Match(t, @"^;\s*printer_model(?:_id)?\s*[:=]\s*(.+?)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (pm.Success && printerModel is null)
                    printerModel = pm.Groups[1].Value.Trim().Trim('"');
                var ft = System.Text.RegularExpressions.Regex.Match(t, @"^;\s*filament_type\s*[:=]\s*(.+?)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (ft.Success && filamentType is null)
                    filamentType = ft.Groups[1].Value.Trim();
            }
            if (!string.IsNullOrWhiteSpace(expectedPrinterModel) && !string.IsNullOrWhiteSpace(printerModel)
                && !string.Equals(NormalizeName(printerModel), NormalizeName(expectedPrinterModel), StringComparison.Ordinal)
                && !NormalizeName(printerModel).Contains(NormalizeName(expectedPrinterModel), StringComparison.Ordinal)
                && !NormalizeName(expectedPrinterModel).Contains(NormalizeName(printerModel), StringComparison.Ordinal))
            {
                return (false, $"printer mismatch: file was sliced for '{printerModel}' but the job targets '{expectedPrinterModel}'.");
            }
            _ = filamentType;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"G-code inspection failed ({ex.Message}).");
        }
    }

    private static string ReadChunk(string path, long offset, int length)
    {
        using var fs = File.OpenRead(path);
        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[length];
        var read = fs.Read(buf, 0, buf.Length);
        return Encoding.UTF8.GetString(buf, 0, read);
    }
}
