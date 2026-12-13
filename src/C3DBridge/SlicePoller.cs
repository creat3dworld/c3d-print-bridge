// C3D Print Bridge — in-dashboard slice poller
// (AUTO-START BUILD).
//
// "In the dashboard" means: the dashboard records a Slice
// action on a File Library entry, and THIS bridge — on the
// shop PC, where the slicers are installed — runs the
// slicer CLI and reports verified G-code back. Slicing
// NEVER runs on the Hostinger web server (shared hosting
// cannot run desktop slicer binaries), and the bridge
// NEVER uploads a slice it did not verify.
//
// FLOW (one slice at a time — slicing is CPU-heavy):
//  - Poll GET farm/slice-jobs for pending slice jobs.
//  - Resolve the slicer executable from bridge-config
//    (empty = not configured → fail honestly, never a
//    guessed binary) and the preset JSONs from the
//    bridge's slicer presets folder. Presets MUST be full
//    exports from the slicer's GUI: the slicer CLI does
//    not resolve inherits/include, and an unresolved
//    preset slices "successfully" onto a generic bed with
//    no printer start G-code. That trap cannot be caught
//    by byte checks alone, so the pilot checklist (see
//    the slice pilot script) verifies bed size and start
//    markers in the header by eye on the first slice per
//    printer — the code checks below are necessary but
//    not sufficient, and they say so.
//  - Download the library file over the authenticated
//    slice-file route (SHA-256 verified), run the CLI in
//    the background (never blocking the worker loop —
//    status polls and heartbeats keep flowing), and on
//    exit verify: exit code 0, plate_N.gcode present,
//    not a ZIP, no NUL bytes, at least 5 G/M/T command
//    lines in the head. Then POST farm/slice-report with
//    the G-code (base64, 64 MiB cap — the dashboard's
//    accepted size, CONTRACT.md §E.2) and the target model
//    as "Sliced for". Any failure reports 'failed' with
//    the reason and attaches nothing.
//  - A failed slice is KEPT, not deleted: the work folder
//    is moved to failed-slices\slice_<jobId>_FAILED_<
//    YYYYMMDD-HHMM> under the app dir, and the slicer's
//    command line plus the tail of its stdout/stderr go
//    into bridge.log — so the next bare exit code (e.g.
//    Bambu Studio -2, Nov 8, 2026) is diagnosable
//    instead of a dead end. Only a successful slice
//    deletes its work folder.
//  - CLI flags are the OrcaSlicer/Bambu Studio family
//    (OrcaSlicer wiki "CLI Mode" + Bambu Studio "Command
//    Line Usage"): --load-settings, --load-filaments,
//    --slice, --outputdir. --export-statistics and
//    --logfile are OrcaSlicer-ONLY: Snapmaker Orca does
//    NOT accept them (prints Usage + "setup params
//    error", proven Nov 8, 2026 on 2.4.1), and Bambu
//    Studio 02.09.01.70 does NOT accept them either —
//    it prints its --help text and exits -2 (proven Nov
//    8, 2026; its --help flag table lists neither flag).
//    So this poller adds both flags only for upstream
//    OrcaSlicer. Snapmaker Orca's CLI also crashes
//    on 3MF input carrying plate data (upstream issue
//    #935, exit -1073741819, proven Nov 8, 2026: mount
//    3MF crashed, mount STL sliced exit 0), so for
//    Snapmaker Orca the input 3MF is converted to STL
//    first (tools\3mf-to-stl.py, Python + trimesh) and
//    the STL is fed to the slicer. Bambu Studio and
//    OrcaSlicer keep the 3MF input; only OrcaSlicer
//    gets the full flag set.
//  - SLICE QUANTITY (2026.1123.1763, MULTI-COPY SLICE
//    2026.1204.1796): a slice job carries a quantity
//    (CONTRACT.md §E.1, dashboard 0256). For quantity > 1
//    the bridge writes an assemble list (one STL, count N,
//    need_arrange, NO assemble_index) and invokes the
//    slicer with --load-assemble-list instead of the input
//    file — the slicer arranges N copies on the one plate.
//    A 3MF input is converted to STL first on this path
//    (--load-assemble-list takes STL paths only), but the
//    conversion extracts ONE plate instance
//    (--item-object-id), never the whole scene: a whole-
//    scene conversion of a multi-instance plate arranged
//    N copies of the whole plate and failed arrange
//    (exit -21). When the chosen plate already carries
//    exactly the requested instances, the 3MF slices
//    directly as-is (no conversion, no assemble list).
//    After slicing, the actually-sliced instance count is
//    verified before 'done': OrcaSlicer via
//    plate_N.statistics.json, Bambu via Metadata/plate_N.json
//    bbox_objects in the exported plate, Snapmaker Orca via
//    the Orca-style object markers in the G-code. A short
//    count fails honestly — never a 1-copy plate reported
//    as N. Quantity 1
//    is exactly the 1762 invocation, with no count check.

using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace C3DBridge;

public sealed class SlicePoller
{
    // MULTI-COPY SLICE (2026.1204.1796): the report cap is
    // the DASHBOARD's accepted size — 64 MiB decoded
    // (CONTRACT.md §E.2, dashboard SLICE_REPORT_MAX_BYTES
    // = 67,108,864). It was 100 MiB, looser than the
    // dashboard: a slice of 64–100 MiB passed this check,
    // left the bridge, and was refused by the dashboard
    // with 400 c3d_slice_too_large — and the old code
    // treated that refusal as a transport failure, so the
    // job stayed pending and the slicer ran again, forever.
    // The cap is compared against the RAW bytes (the
    // dashboard decodes the base64 and caps the decoded
    // size, so the raw length is the quantity that must
    // fit); the base64 length is logged alongside it on a
    // cap failure so the next such failure is diagnosable.
    private const long MaxReportBytes = 64L * 1024 * 1024;

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B5 + contract §E.2a): chunked slice reports — 8 MiB
    /// decoded per chunk, used only above the 64 MiB cap;
    /// the assembled file cap is 512 MiB on the dashboard.</summary>
    public const long SliceChunkBytes = 8L * 1024 * 1024;
    public const long SliceReportMaxAssembledBytes = 512L * 1024 * 1024;
    public static int ChunkTotalFor(long totalBytes) => (int)((totalBytes + SliceChunkBytes - 1) / SliceChunkBytes);

    /// <summary>Base64 length of n raw bytes, without
    /// building the string: ((n + 2) / 3) * 4.</summary>
    internal static long Base64Length(long rawBytes) => ((rawBytes + 2) / 3) * 4;

    /// <summary>MULTI-COPY SLICE (2026.1204.1796): a
    /// dashboard REFUSAL of a slice report — a 4xx the
    /// bridge cannot fix by retrying (400 too large /
    /// malformed, 404 unknown job, 409 conflict, 413
    /// payload too large, 422 unprocessable). 401/403 are
    /// authorization, not refusal (the key may be
    /// re-approved and the job retried); 408/429 are
    /// transient. 0 (never reached the dashboard) and 5xx
    /// are transport / server failures — retrying may help,
    /// so the job stays pending.</summary>
    internal static bool IsDashboardRefusal(int statusCode)
        => statusCode >= 400 && statusCode < 500
            && statusCode is not (401 or 403 or 408 or 429);

    private readonly DashboardClient _dashboard;
    private readonly BridgeConfig _config;
    private readonly ErrorReporter _errors;
    private readonly BridgeScriptsSync _scripts;
    /// <summary>PARALLEL SLICING + PLATE CACHE (Bridge
    /// V2a, §F.32): the slices in flight — at most
    /// MaxConcurrentSlices (2) at once; the slice service
    /// shares the same bound through SliceEngine.Gate.
    /// Each entry carries its slice job and the plate-cache
    /// key for it (null when the job has no input SHA, so
    /// it is never cached).</summary>
    public const int MaxConcurrentSlices = 2;
    private sealed record ActiveSlice(SliceEngine.RunningSlice Run, SliceJob Job, string? CacheKey);
    private readonly List<ActiveSlice> _running = new();

    /// <summary>PLATE CACHE (V2a, §F.32): set by the
    /// Worker after construction. Null means no caching
    /// on this bridge — every slice re-slices, exactly as
    /// before.</summary>
    public PlateCache? PlateCache { get; set; }

    public SlicePoller(DashboardClient dashboard, BridgeConfig config, ErrorReporter errors, BridgeScriptsSync scripts)
    {
        _dashboard = dashboard;
        _config = config;
        _errors = errors;
        _scripts = scripts;
    }

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): the tool a slice job actually slices for.
    /// Only snapmaker-orca honors target_tool — the dashboard
    /// sets it for U1 slices only, and Bambu plates carry
    /// their own filament map. Any other slicer slices for T0
    /// exactly as before. One rule, used by StartSliceAsync
    /// (invocation) and CheckRunningAsync (output
    /// verification) alike, so the two can never disagree
    /// about which tool a slice was for. BRIDGE SLICE
    /// SERVICE (2026.1128.1774): the rule now lives in
    /// SliceEngine; this wrapper stays so existing harnesses
    /// keep compiling.</summary>
    internal static int EffectiveTargetTool(string? slicer, int targetTool) =>
        SliceEngine.EffectiveTargetTool(slicer, targetTool);

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): verify a sliced G-code file declares the tool
    /// the dashboard asked for. Returns the failure reason, or
    /// null when the file proves it is for the right head. A
    /// file that declares a DIFFERENT tool fails — the slicer
    /// invocation is not proof (a preset quirk or a wrong
    /// assemble-list index can silently slice for another
    /// head, and reporting it 'done' would park the farm job
    /// on the file-tool gate again). A file that declares NO
    /// tool fails too: an unverifiable slice is not a proven
    /// T<n> slice. A file that cannot be read at all fails
    /// with its parse error. The caller fails the slice job
    /// honestly and retains the work folder — the dashboard
    /// then never stores a wrong-head slice, and the farm job
    /// is never blocked on a slice this bridge already knew
    /// was wrong. The declared tool is read with the same
    /// GcodeFileParser the dispatch gate uses (bare T lines;
    /// Bambu sentinels T65535/T65279 are not tools), so the
    /// slice-time verdict and the dispatch-time gate can never
    /// disagree about what a file declares.</summary>
    internal static string? TargetToolMismatchReason(GcodeDeclaration decl, int targetTool)
        => SliceEngine.TargetToolMismatchReason(decl, targetTool);

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): the 'done' reason for a plain-G-code slice,
    /// including the tool it sliced for when the dashboard
    /// asked for a head other than T0. The tool rides the
    /// existing free-text `reason` field (contract §E.2) —
    /// no new wire field. A T0 slice reads exactly as before.
    /// The Bambu plate path keeps its own reason (its
    /// effective tool is always T0 — see
    /// EffectiveTargetTool).</summary>
    internal static string SliceDoneReason(SliceJob job, int plate, int quantity, int effectiveTargetTool) =>
        $"Sliced for {job.TargetModel}, plate {plate}{(quantity > 1 ? $" ({quantity} copies)" : "")}{(effectiveTargetTool != 0 ? $" (target tool T{effectiveTargetTool})" : "")}.";

    /// <summary>SLICE DECLARES (2026.1129.1778-remap-before-
    /// verify): the slice declaration for the slice report —
    /// (declared tool, filament material, filament color)
    /// from a parsed slice. The tool is the file's first tool
    /// ("T0"/"T1", "" when the file declares no tool — the
    /// dashboard then logs "File declares no tool" honestly
    /// instead of receiving a guessed tool). The material and
    /// color are the FIRST tool's filament — or, when
    /// `usedFilamentPosition` is given (Bambu plate path:
    /// the used position from plate_1.json), that
    /// position's filament, which is the filament the plate
    /// actually uses. Otherwise the gram-plan entry for the
    /// first tool when one exists (it already encodes the
    /// tool→filament mapping), else the declaration's own
    /// filament lists via the same index rule BuildGramPlan
    /// uses (filament_map[tool]-1, else the tool index),
    /// else the first listed filament.
    /// Color is the bare upper-case hex, no '#' (the same
    /// form as the gram plan's color); material is the
    /// declared type as written ("PLA"). "" when unknown —
    /// never a guess. Internal static so the harness pins
    /// it.</summary>
    internal static (string Tool, string Material, string Color) SliceDeclarationForReport(
        GcodeDeclaration? decl, List<Dictionary<string, object?>>? gramPlan, int? usedFilamentPosition = null)
    {
        if (decl is null || !decl.ParseOk)
            return ("", "", "");
        var tool = decl.FirstTool ?? "";
        var toolIdx = GcodeFileParser.ToolToIndex(tool);
        string material = "", color = "";
        // BAMBU PLATE (2026.1129.1778-remap-before-verify): a
        // plate's used filament is the USED POSITION from
        // plate_1.json, not the tool-mapped one — the header
        // filament_map is indexed per FILAMENT POSITION on a
        // Bambu plate, so the tool route below can name the
        // wrong slot's filament when the project carries
        // several filaments. The position wins when it is in
        // range; otherwise the tool route below applies.
        if (usedFilamentPosition is not null)
        {
            var pos = usedFilamentPosition.Value;
            if (pos >= 0 && pos < decl.FilamentTypes.Count) material = decl.FilamentTypes[pos];
            if (pos >= 0 && pos < decl.FilamentColours.Count) color = decl.FilamentColours[pos];
            if (!string.IsNullOrEmpty(material) || !string.IsNullOrEmpty(color))
                return (tool, material, color);
        }
        if (gramPlan is not null && toolIdx is not null)
        {
            foreach (var entry in gramPlan)
            {
                if (entry.TryGetValue("tool", out var t) && t is int ti && ti == toolIdx.Value)
                {
                    if (entry.TryGetValue("material", out var m) && m is string ms) material = ms;
                    if (entry.TryGetValue("color", out var c) && c is string cs) color = cs;
                    break;
                }
            }
        }
        if (string.IsNullOrEmpty(material) || string.IsNullOrEmpty(color))
        {
            var filamentIdx = -1;
            if (toolIdx is not null && decl.FilamentMap.Count > toolIdx.Value && toolIdx.Value >= 0)
                filamentIdx = decl.FilamentMap[toolIdx.Value] - 1;
            else if (toolIdx is not null)
                filamentIdx = toolIdx.Value;
            if (filamentIdx < 0 || filamentIdx >= decl.FilamentTypes.Count)
                filamentIdx = decl.FilamentTypes.Count > 0 ? 0 : -1;
            if (filamentIdx >= 0)
            {
                if (string.IsNullOrEmpty(material) && filamentIdx < decl.FilamentTypes.Count) material = decl.FilamentTypes[filamentIdx];
                if (string.IsNullOrEmpty(color) && filamentIdx < decl.FilamentColours.Count) color = decl.FilamentColours[filamentIdx];
            }
        }
        return (tool, material, color);
    }

    /// <summary>U1 TOOL ASSIGNMENT (2026.1125.1765): build the
    /// filament arguments for a Snapmaker Orca slice that must
    /// declare tool `targetTool` (0-3). The slicer assigns each
    /// object to a loaded filament by 1-based position
    /// (--load-filament-ids), so the job's ONE preset is loaded
    /// (targetTool + 1) times and the object is mapped to the
    /// last position. Target 0 returns today's single-filament
    /// argument and no ids flag. Proven on real slices (Orca
    /// 2.5.0, Nov 25, 2026): ids "2" + white;black declares T1;
    /// ids "3" + white;white;black declares T2; black;black
    /// with ids "2" also declares T1 (the preset repeats).
    /// --load-filament-ids is NOT used with --load-assemble-list
    /// (the two together exit -2, proven) — the quantity path
    /// carries the assignment in the assemble list's filaments
    /// array instead (SliceQuantity.BuildAssembleList
    /// filamentIndex). The caller appends FilamentIdsArg only
    /// on the quantity-1 path.</summary>
    internal static (string FilamentArg, string? FilamentIdsArg) BuildToolFilamentArgs(string filamentJson, int targetTool)
        => SliceEngine.BuildToolFilamentArgs(new[] { filamentJson }, targetTool);

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139):
    /// every slice failure reports 'failed' to the slice
    /// route AND an error report (slice_failed, source
    /// slice, with the slice_job_id) — one funnel, so no
    /// failure path can report to one channel and forget
    /// the other.</summary>
    private async Task ReportSliceFailedAsync(SliceJob job, string reason, CancellationToken ct,
        string? errorCode = null, int? exitCode = null, string? slicer = null, string? resultMessage = null)
    {
        // SLICE REPORT TIMEOUT (2026.1116.1538): the
        // failure detail is logged when the 'failed' report
        // itself does not reach the dashboard, so a silent
        // report failure is visible in the log instead of
        // leaving the job pending with no explanation.
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B1):
        // named failure fields ride the failed report
        // (contract §E.2) so the dashboard shows the code,
        // not just the prose.
        var (reported, reportProblem, _) = await _dashboard.ReportSliceAsync(job.SliceJobId, "failed", reason, null, null, null, ct,
            errorCode: errorCode, exitCode: exitCode, slicer: slicer, resultMessage: resultMessage);
        if (!reported)
            Program.Log($"[slice] Job {job.SliceJobId}: the 'failed' report did not reach the dashboard ({reportProblem}); the slice job stays pending.");
        await _errors.ReportAsync("slice_failed", "error", "slice",
            $"Slice job {job.SliceJobId} failed.", reason, "", job.SliceJobId, ct);
    }

    /// <summary>MULTI-BRIDGE (2026.1108): true while a slice
    /// is running on this bridge. The Worker reports it as
    /// the slice_machine block's slice_status ("busy" /
    /// "idle"), so the dashboard knows this machine is free
    /// to take the next slice job.</summary>
    public bool IsSlicing => _running.Any(a => SliceEngine.IsAlive(a.Run));

    /// <summary>BRIDGE V2a (§F.35): the slice job ids
    /// currently slicing, so the disk watch never
    /// auto-cleans their work folders.</summary>
    public IReadOnlyList<string> RunningSliceJobIds() =>
        _running.Select(a => a.Job.SliceJobId).ToList();


    /// <summary>Claim order (Marlena, Dec 12, 2026:
    /// "Orders get priority"): order slices first, then
    /// other waiting print-job slices (stock/test/
    /// AutoPrint), then library/manual slices. Stable
    /// within a tier, so the dashboard's served order
    /// (oldest first inside a tier) is kept. The dashboard
    /// already serves this order; the bridge enforces it
    /// at claim time too, so a served head that mixes
    /// tiers can never make the bridge claim a stock slice
    /// ahead of a waiting order slice.</summary>
    internal static IReadOnlyList<SliceJob> OrderSliceJobsForClaim(IReadOnlyList<SliceJob> jobs)
        => jobs.OrderBy(j => j.OrderPriority ? 0 : (j.ReplenishmentPriority ? 1 : (j.Origin == "job" ? 2 : 3))).ToList();

    public async Task PollAsync(CancellationToken ct)
    {
        if (!_dashboard.HasKey)
            return;
        // PARALLEL SLICING (V2a, §F.32): check every slice
        // in flight first, then start more while under the
        // bound — slicing never blocks the poll loop (the
        // slicers run as background processes).
        foreach (var active in _running.ToList())
            await CheckRunningAsync(active, ct);
        // 2026.1212.1030-update-preempts-busy: a verified
        // pending update pauses NEW slice claims so the
        // in-flight slices drain and the install gate opens
        // (queue resumes after the switch). Running slices
        // above are still checked/reported.
        if (Worker.UpdatePreempting) return;
        if (_running.Count >= MaxConcurrentSlices)
            return;
        var (jobs, problem) = await _dashboard.PollSliceJobsAsync(ct);
        if (jobs is null)
        {
            if (!string.IsNullOrWhiteSpace(problem))
                Program.Log($"[slice] Poll failed: {problem}");
            return;
        }
        foreach (var job in OrderSliceJobsForClaim(jobs))
        {
            await StartSliceAsync(job, ct);
            // At most MaxConcurrentSlices at once; the rest
            // wait for later polls.
            if (_running.Count >= MaxConcurrentSlices) break;
        }
    }

    /// <summary>MULTI-BRIDGE claim, extracted for the
    /// cache-hit path (which claims without starting a
    /// slicer) and the normal path: claim FIRST, before
    /// the slicer starts — a 4xx refusal means the
    /// dashboard already gave the job to another bridge:
    /// abort (no slice, no report). A transport failure
    /// (no HTTP status) means the dashboard could not be
    /// reached at all: proceed, because the job is
    /// assigned to this machine and still reports
    /// done/failed when it finishes. Returns false when
    /// the job must not proceed.</summary>
    private async Task<bool> ClaimSliceAsync(SliceJob job, CancellationToken ct)
    {
        var (claimed, claimProblem, claimStatus) = await _dashboard.ReportSliceAsync(job.SliceJobId, "started", "", null, null, null, ct);
        if (!claimed && claimStatus >= 400 && claimStatus < 500)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: the 'started' claim was refused by the dashboard (HTTP {claimStatus}: {claimProblem}) — another bridge owns this slice; not slicing.");
            return false;
        }
        if (!claimed)
            Program.Log($"[slice] Job {job.SliceJobId}: the 'started' claim did not reach the dashboard ({claimProblem}); proceeding anyway — the job is assigned to this machine and will report done/failed when it finishes.");
        return true;
    }

    /// <summary>PLATE CACHE (V2a, §F.32): the fingerprint
    /// for one slice job — the input file (SHA), the
    /// target model + plate, the preset FILES (file name +
    /// content hash, so an edited preset never serves a
    /// stale plate), the quantity, the effective tool,
    /// the arrange offset and the support fields. Two jobs
    /// with the same fingerprint produce the same output,
    /// so the second reuses the first's plate. `conversion`
    /// names how the 3MF was turned into the slice input
    /// ("plate" when the U1 path converted one plate only,
    /// "" otherwise) — a cached plate from the old merged
    /// conversion must never serve a plate-selected slice.</summary>
    private static string ConfiguredPlate(SliceJob job)
    {
        var t = BuildPlate.Normalize(job.ConfiguredBuildPlateType);
        return t.Length > 0 ? t : BuildPlate.DefaultFor(job.TargetModel);
    }
    private static string SliceCacheKey(SliceJob job, int quantity, int effectiveTargetTool,
        string printerPresetPath, string processPresetPath, IReadOnlyList<string> filamentPresetPaths,
        string conversion)
    {
        var filamentKey = string.Join(",", filamentPresetPaths.Select(PresetFileKey));
        return PlateCache.Fingerprint(job.InputSha256 ?? "", job.TargetModel ?? "", job.Plate,
            PresetFileKey(printerPresetPath), PresetFileKey(processPresetPath), filamentKey,
            quantity, effectiveTargetTool, job.ArrangeMinXMm,
            job.SupportMaterial ?? "", job.SupportColor ?? "", job.SupportExplicit, conversion + "|plate:" + ConfiguredPlate(job) + "|thumb-v2");
    }

    /// <summary>One preset file's key: its bare name plus
    /// the first 8 hex of its SHA-256 (or length +
    /// last-write when the hash cannot be read) — a
    /// preset edit changes the key, so a cached plate is
    /// never served for a changed preset.</summary>
    private static string PresetFileKey(string path)
    {
        var name = Path.GetFileName(path);
        try
        {
            var sha = PlateCache.ComputeSha256(path);
            if (!string.IsNullOrWhiteSpace(sha) && sha.Length >= 8) return name + "@" + sha[..8];
            var info = new FileInfo(path);
            return name + "@" + info.Length + "-" + info.LastWriteTimeUtc.Ticks;
        }
        catch { return name; }
    }

    private async Task StartSliceAsync(SliceJob job, CancellationToken ct)
    {
        // SCRIPT VERSIONS (2026.1116.0211, contract §T.3):
        // before-print gate — when the dashboard's scripts
        // version is newer than the one applied here, sync
        // the scripts first, then slice on the update.
        await _scripts.EnsureCurrentAsync(ct);
        var slicer = (job.Slicer ?? "").Trim().ToLowerInvariant();
        // SLICER LOCATION DETECTION (2026.1207): the resolver's
        // full order — the configured path when it exists, else
        // detection (registry, known locations, PATH). It only
        // ever returns a path that actually exists, so a stale
        // configured path falls through to the real install
        // instead of failing the slice.
        var slicerResolved = SlicerResolver.Resolve(slicer, _config);
        var exe = slicerResolved.Path;
        if (slicer != "orcaslicer" && slicer != "snapmaker-orca" && slicer != "bambu-studio")
        {
            Program.Log($"[slice] Job {job.SliceJobId}: unknown slicer '{job.Slicer}'. Failing honestly, nothing sliced.");
            await ReportSliceFailedAsync(job, $"Unknown slicer '{job.Slicer}'.", ct);
            return;
        }
        if (exe is null)
        {
            // No exe anywhere (detection ran). A configured
            // path that points at a missing file is
            // slicer_missing; nothing configured and nothing
            // detected is slicer_not_configured — the Nov 2–6
            // failure mode that sat unnoticed for 8 days.
            // Neither message names a path: the dashboard does
            // not need install locations (Marlena Dec 7, 2026).
            var configured = (MachineInfo.ConfiguredPathFor(_config, slicer) ?? "").Trim();
            if (configured.Length > 0)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: slicer '{slicer}' is configured but the executable was not found, and no install was detected. Failing honestly, nothing sliced.");
                await ReportSliceFailedAsync(job, $"Slicer '{slicer}' is configured but the executable was not found, and no install was detected.", ct);
                await _errors.ReportAsync("slicer_missing", "error", "slicer_config",
                    $"Slicer '{slicer}' is missing on this bridge.",
                    "The configured executable path does not exist, and no install was detected.", "", job.SliceJobId, ct);
            }
            else
            {
                Program.Log($"[slice] Job {job.SliceJobId}: slicer '{slicer}' is not configured and no install was detected. Failing honestly, nothing sliced.");
                var (reported, reportProblem, _) = await _dashboard.ReportSliceAsync(job.SliceJobId, "failed", $"Slicer '{slicer}' is not configured on this bridge and no install was detected.", null, null, null, ct);
                if (!reported)
                    Program.Log($"[slice] Job {job.SliceJobId}: the 'failed' report did not reach the dashboard ({reportProblem}); the slice job stays pending.");
                await _errors.ReportAsync("slicer_not_configured", "error", "slice",
                    $"Slice job {job.SliceJobId}: slicer '{slicer}' is not configured.",
                    "No executable path is configured for this slicer, and no install was detected.", "", job.SliceJobId, ct);
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(_config.SlicerPresetsDir) || !Directory.Exists(_config.SlicerPresetsDir))
        {
            Program.Log($"[slice] Job {job.SliceJobId}: slicer presets folder is not configured or does not exist. Failing honestly.");
            await ReportSliceFailedAsync(job, "Slicer presets folder is not configured on this bridge.", ct);
            return;
        }
        // Preset names must be bare file names under the
        // presets folder — never a path that escapes it.
        string? ResolvePreset(string name, string what)
        {
            if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: {what} preset name '{name}' is not a bare file name. Failing honestly.");
                return null;
            }
            var path = Path.Combine(_config.SlicerPresetsDir!, name);
            if (!File.Exists(path))
            {
                Program.Log($"[slice] Job {job.SliceJobId}: {what} preset file '{name}' was not found in the slicer presets folder. Failing honestly.");
                return null;
            }
            return path;
        }
        var printerJson = ResolvePreset(job.PresetPrinter, "printer");
        if (printerJson is null) { await ReportSliceFailedAsync(job, $"Printer preset '{job.PresetPrinter}' was not found in the slicer presets folder.", ct); return; }
        var processJson = ResolvePreset(job.PresetProcess, "process");
        if (processJson is null) { await ReportSliceFailedAsync(job, $"Process preset '{job.PresetProcess}' was not found in the slicer presets folder.", ct); return; }
        var filamentJson = ResolvePreset(job.PresetFilament, "filament");
        if (filamentJson is null) { await ReportSliceFailedAsync(job, $"Filament preset '{job.PresetFilament}' was not found in the slicer presets folder.", ct); return; }
        if (job.Plate < 0)
        {
            await ReportSliceFailedAsync(job, "Slice plate number is invalid.", ct);
            return;
        }
        // SLICE QUANTITY (2026.1123.1763): a quantity above 1
        // is arranged with --load-assemble-list, which defines
        // one plate — a job that slices all plates (plate 0)
        // cannot carry a quantity. Fail honestly before the
        // library file is downloaded.
        var quantity = SliceQuantity.NormalizeQuantity(job.Quantity);
        if (SliceQuantity.RequiresSpecificPlate(job.Quantity, job.Plate))
        {
            Program.Log($"[slice] Job {job.SliceJobId}: quantity {quantity} needs a specific plate; this job slices all plates (plate 0). Failing honestly.");
            await ReportSliceFailedAsync(job, $"Slice quantity {quantity} needs a specific plate; this job slices all plates (plate 0). Queue one slice job per plate instead.", ct);
            return;
        }
        // U1 TOOL ASSIGNMENT (2026.1125.1765, contract §E.1):
        // the dashboard may ask the U1 slice to declare a tool
        // other than T0. Validate the range now (0-3); anything
        // else fails honestly — never clamped or guessed.
        var targetTool = job.TargetTool;
        if (targetTool < 0 || targetTool > 3)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: target_tool {targetTool} is not a U1 toolhead (0-3). Failing honestly.");
            await ReportSliceFailedAsync(job, $"Target tool {targetTool} is not a U1 toolhead (0-3).", ct);
            return;
        }

        // FARM REWRITE (2026.1117.2136, B5): the work folder
        // name is hyphenated — a temp folder is a filename
        // the bridge produces.
        var workDir = Path.Combine(Config.TempDir, FileNames.WorkDirName("slice", job.SliceJobId));
        var outDir = Path.Combine(workDir, "out");
        try { Directory.CreateDirectory(outDir); }
        catch (Exception ex)
        {
            await ReportSliceFailedAsync(job, $"Could not create the slice work folder: {ex.Message}", ct);
            return;
        }
        // Download to a neutral name first: the library
        // (dashboard 0181) now accepts STL files as well
        // as 3MF, and the file is renamed to match what it
        // actually is once its type is detected below.
        var downloadedPath = Path.Combine(workDir, "input.download");
        var (dlOk, dlReason) = await _dashboard.DownloadFileAsync(job.InputUrl, downloadedPath, job.InputSha256, ct);
        if (!dlOk)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: library file download failed ({dlReason}).");
            await ReportSliceFailedAsync(job, $"Library file download failed: {dlReason}", ct);
            RetainFailedSliceDir(workDir, job.SliceJobId);
            return;
        }
        // Detect the input type — 3MF (ZIP, PK magic) or
        // STL (ASCII "solid" header, or binary STL by the
        // size check: 84 + 50 * triangle count). Anything
        // else is refused before the slicer ever sees it.
        // STL (2026.1112.2144): an STL is fed straight to
        // the slicer — all three slicers slice STL
        // natively — and the 3MF-to-STL conversion below
        // is skipped for it.
        var inputKind = DetectSliceInputKind(downloadedPath);
        if (inputKind is null)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: library file is neither a 3MF nor an STL file. Refused.");
            await ReportSliceFailedAsync(job, "Library file is neither a 3MF nor an STL file.", ct);
            RetainFailedSliceDir(workDir, job.SliceJobId);
            return;
        }
        var inputPath = Path.Combine(workDir, inputKind == SliceInputKind.Stl ? "input.stl" : "input.3mf");
        // Overwrite: a retried job reuses this work folder,
        // and a previous attempt may have left an input
        // file behind (a crash mid-slice keeps the folder;
        // a clean failure moves it away).
        try { File.Move(downloadedPath, inputPath, overwrite: true); }
        catch (Exception ex)
        {
            await ReportSliceFailedAsync(job, $"Could not prepare the library file: {ex.Message}", ct);
            RetainFailedSliceDir(workDir, job.SliceJobId);
            return;
        }
        var isStl = inputKind == SliceInputKind.Stl;

        // TWO-FILAMENT SLICE (2026.1203.1788): a Bambu / Orca
        // 3MF that declares more than one filament on the
        // plate needs one loaded preset per filament — the
        // CLI crashes with 0xC0000005 when it needs a second
        // filament's properties and only one preset was loaded
        // (Book of Mormon v3, Dec 3, 2026). Inspect the 3MF
        // once here — before any STL conversion, which would
        // merge the filaments away — and reuse the inspection
        // for the quantity guard below and the preset list at
        // the SliceRequest. STL inputs never reach this: a
        // single material needs no second preset. MULTI-COPY
        // SLICE (2026.1204.1796): Snapmaker Orca is inspected
        // too when the quantity is above 1 — its quantity
        // path needs the plate's instance count and first
        // item id just like the Bambu/Orca path (a quantity-1
        // U1 job still skips inspection, as before).
        var isSnapmakerOrca = slicer == "snapmaker-orca";
        Inspect3mf.Inspection? sliceInspection = null;
        if ((slicer == "bambu-studio" || slicer == "orcaslicer" || (isSnapmakerOrca && quantity > 1)) && !isStl)
        {
            var (inspOk, inspection, inspError) = Inspect3mf.Inspect(inputPath, job.Plate);
            if (!inspOk || inspection is null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: 3MF inspection failed ({inspError}).");
                await ReportSliceFailedAsync(job, $"Could not inspect the library 3MF before slicing: {inspError}", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            sliceInspection = inspection;
            // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
            // B3): empty-plate / plate-fit pre-check — fail
            // BEFORE invoking the slicer, on the Bambu/Orca
            // path (including quantity 1, which keeps the 3MF
            // input untouched). The preset text is read
            // best-effort; an unreadable preset is fail-open.
            if (slicer == "bambu-studio" || slicer == "orcaslicer")
            {
                string? presetJson = null;
                try { presetJson = File.Exists(printerJson) ? File.ReadAllText(printerJson) : null; } catch { /* fail-open */ }
                var (boundsOk, boundsCode, boundsReason) = Inspect3mf.CheckPlacedBounds(inspection, presetJson, job.TargetModel ?? Path.GetFileName(inputPath),
                    isU1: isSnapmakerOrca || IsU1Target(job.TargetModel));
                if (!boundsOk)
                {
                    // AUTO-ARRANGE + PLATE RESIZE (Marlena,
                    // Dec 12 22:40): neither off-plate nor
                    // plate-too-big refuses here any more.
                    // SliceEngine.Start slices on the target
                    // printer's model: the preset area is
                    // resized to that bed, an off-plate plate
                    // is translated on, and an oversize plate
                    // union is repacked object-by-object onto
                    // the target bed. slice_plate_too_big is
                    // terminal only after that repack fails
                    // (single object larger than the bed is
                    // never silently scaled).
                    Program.Log($"[slice] Job {job.SliceJobId}: plate pre-check ({boundsCode}): {boundsReason} Software will resize/repack it onto the target bed before slicing.");
                }
            }
        }

        // MULTI-COPY SLICE (2026.1204.1796): a plate sliced
        // as-is — the chosen plate already carries exactly
        // the requested instances — needs no conversion and
        // no assemble list, and keeps every filament the
        // plate declares (the multi-filament refusal below
        // does not apply to it: the refusal exists because
        // the assemble-list path converts to a single-
        // material STL). Snapmaker Orca never slices as-is
        // (its CLI cannot take a 3MF); it extracts one
        // instance instead.
        var sliceAsIs = !isSnapmakerOrca && sliceInspection is not null
            && SliceQuantity.SlicePlateAsIs(quantity, sliceInspection.PlateInstanceCount);
        if (sliceInspection is not null && !sliceAsIs)
        {
            var extruders = job.Plate <= 0 ? sliceInspection.AllPlateExtruders : sliceInspection.ExtrudersOnPlate;
            var refusal = SliceFilamentResolver.QuantityRefusalReason(extruders.Count, quantity);
            if (refusal is not null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: {refusal}");
                await ReportSliceFailedAsync(job, refusal, ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
        }

        // SLICE QUANTITY (2026.1123.1763) + SNAPMAKER 3MF
        // (upstream issue #935): the slice input is STL when
        // (a) the slicer is Snapmaker Orca and the library file
        // is a 3MF (its CLI crashes on 3MF carrying plate data,
        // proven Nov 8, 2026), or (b) the quantity is above 1
        // — --load-assemble-list takes STL paths only (a 3MF
        // path is rejected with exit -2, proven on OrcaSlicer
        // 2.5.1 on Nov 24, 2026). MULTI-COPY SLICE
        // (2026.1204.1796): the conversion no longer merges
        // the whole scene for a quantity above 1 — it extracts
        // ONE plate instance (--item-object-id) and the
        // assemble list arranges N copies of that one
        // instance. Merging the whole scene was Bug 2: a
        // 2-instance plate converted whole and arranged twice
        // is 4 instances that do not fit (exit -21). A
        // multi-plate 3MF is no longer refused for quantity
        // > 1: as-is slices one plate directly, and extraction
        // takes one item from the chosen plate. Quantity 1 on
        // Bambu/Orca keeps the 3MF input exactly as before.
        var sliceInputPath = inputPath;
        var arrangeCopies = quantity;
        string? extractItemId = null;
        if (quantity > 1 && !isStl && !sliceAsIs)
        {
            if (sliceInspection is null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: quantity {quantity} needs a 3MF inspection to arrange the copies, and this slicer ('{slicer}') was not inspected. Failing honestly.");
                await ReportSliceFailedAsync(job, $"Slice quantity {quantity} needs the library 3MF inspected to arrange the copies, and this slicer ('{slicer}') was not inspected. Queue the job for a supported slicer instead.", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            extractItemId = sliceInspection.FirstPlateItemObjectId;
            if (string.IsNullOrWhiteSpace(extractItemId))
            {
                Program.Log($"[slice] Job {job.SliceJobId}: the chosen plate carries {sliceInspection.PlateInstanceCount} instances for a quantity of {quantity}, and the first plate item could not be identified for single-instance extraction. Failing honestly.");
                await ReportSliceFailedAsync(job, $"The chosen plate carries {sliceInspection.PlateInstanceCount} instances for a quantity of {quantity}, and the first plate item could not be identified (its plate ids are not model object ids), so one instance cannot be extracted to arrange the copies.", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            Program.Log($"[slice] Job {job.SliceJobId}: plate carries {sliceInspection.PlateInstanceCount} instances for a quantity of {quantity}; extracting one instance (object {extractItemId}) and arranging {quantity} copies of it.");
        }
        if (sliceAsIs)
            arrangeCopies = 1;
        if ((isSnapmakerOrca || quantity > 1) && !isStl && !sliceAsIs)
        {
            var stlPath = Path.Combine(workDir, "input.stl");
            // U1 PLATE SLICE (2026.1207): a Snapmaker slice
            // of a multi-plate 3MF converts ONLY the
            // requested plate (--plate N, plate 1 when the job
            // names no plate) — never the whole scene merged
            // at placed positions, which exceeds the 270 mm
            // bed and fails in Orca with exit -50 ("Nothing
            // to be sliced"). The bed guard (--bed WxD, from
            // the printer preset's printable_area) fails an
            // oversize plate here with the size named. The
            // quantity path (extractItemId set) keeps its
            // single-instance extraction untouched.
            var plateArg = isSnapmakerOrca && extractItemId is null ? (job.Plate <= 0 ? 1 : job.Plate) : 0;
            // Bed guard validated against the TARGET model
            // (U1 270x270), not a mismatched preset's area.
            var bedArg = plateArg > 0
                ? SliceEngine.TryBedMm(printerJson, job.TargetModel, isSnapmakerOrca || IsU1Target(job.TargetModel))
                : null;
            var convertInputPath = inputPath;
            if (isSnapmakerOrca && extractItemId is null && quantity == 1)
            {
                // PLATE RESIZE for the U1 path: Snapmaker Orca
                // cannot take the 3MF, so an oversize plate
                // union is repacked onto the U1 bed in the 3MF
                // BEFORE the plate is converted to STL —
                // converting first would merge the oversize
                // layout into one mesh that can no longer be
                // repacked. Best-effort inspection: an
                // unreadable plate converts as before and the
                // converter/slicer remain the arbiters.
                var (u1InspOk, u1Insp, _) = Inspect3mf.Inspect(inputPath, job.Plate);
                if (u1InspOk && u1Insp?.PlacedBounds is { } u1Bounds)
                {
                    string? u1PresetJson = null;
                    try { u1PresetJson = File.Exists(printerJson) ? File.ReadAllText(printerJson) : null; } catch { /* fallback area */ }
                    var (u1Area, _, _) = AutoArrange.ResolvePrintableArea(
                        u1PresetJson, job.TargetModel, printerJson, isU1: true);
                    if (!AutoArrange.FitsSize(u1Bounds, u1Area))
                    {
                        var repacked = AutoArrange.TryArrangeDetailed(
                            inputPath, Path.Combine(workDir, "repack"), job.Plate, printerJson,
                            job.ArrangeMinXMm, printerModel: job.TargetModel, isU1: true);
                        if (repacked.Note is not null)
                            Program.Log($"[slice] Job {job.SliceJobId}: {repacked.Note}.");
                        if (repacked.FatalReason is not null)
                        {
                            await ReportSliceFailedAsync(job,
                                repacked.FatalCode is not null
                                    ? $"{repacked.FatalCode}: {repacked.FatalReason}"
                                    : repacked.FatalReason,
                                ct, repacked.FatalCode);
                            RetainFailedSliceDir(workDir, job.SliceJobId);
                            return;
                        }
                        convertInputPath = repacked.Path;
                    }
                }
            }
            var (convOk, convReason) = await SliceEngine.Convert3mfToStlAsync(convertInputPath, stlPath, _config.LithophanePythonPath, _scripts, ct, extractItemId, plateArg, bedArg);
            if (!convOk)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: 3MF-to-STL conversion failed ({convReason}).");
                await ReportSliceFailedAsync(job, $"Could not convert the 3MF model to STL{(isSnapmakerOrca ? " for Snapmaker Orca" : " to arrange the requested quantity")}: {convReason}", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            sliceInputPath = stlPath;
        }
        // U1 TOOL ASSIGNMENT (2026.1125.1765): only
        // snapmaker-orca honors target_tool — the dashboard
        // sets it for U1 slices only, and Bambu plates carry
        // their own filament map. A target tool on any other
        // slicer is ignored (logged), never failed: the file
        // declares T0 as before and the file-tool gate is the
        // backstop if a job expects another tool.
        // LIVE-COLOR RESLICE (2026.1126.1771-live-color-
        // reslice): the effective tool is one rule now (see
        // EffectiveTargetTool) — the invocation below and the
        // output verification in CheckRunningAsync use it.
        var effectiveTargetTool = EffectiveTargetTool(slicer, targetTool);
        if (targetTool != 0 && !isSnapmakerOrca)
            Program.Log($"[slice] Job {job.SliceJobId}: target_tool {targetTool} is a U1 (snapmaker-orca) value and this slicer is '{slicer}'; ignoring it — the slice declares T0 as before.");
        // TWO-FILAMENT SLICE (2026.1203.1788): when the slice
        // input is still the 3MF (quantity 1 on Bambu/Orca, or
        // a plate sliced as-is for quantity N — MULTI-COPY
        // SLICE 2026.1204.1796: as-is keeps every filament the
        // plate declares, so it needs the same one-preset-
        // per-filament resolution a quantity-1 3MF slice
        // gets), load one preset per filament the plate
        // declares, in slot order — the job's preset for slot
        // 1, the same preset repeated when the other slots
        // share its material, else a preset from the presets
        // folder matching that slot's material. A single
        // filament reads exactly as before. The 3MF's own
        // filament map assigns objects to the loaded slots;
        // no --load-filament-ids forcing is sent for
        // Bambu/Orca. A quantity above 1 that is NOT as-is
        // already converted the input to a single-material
        // STL (and a multi-filament plate was refused above),
        // so this only runs on the 3MF path.
        var filamentPresetPaths = new List<string> { filamentJson };
        if (sliceInspection is not null && (quantity == 1 || sliceAsIs))
        {
            var extruders = job.Plate <= 0 ? sliceInspection.AllPlateExtruders : sliceInspection.ExtrudersOnPlate;
            var recorded = new List<string>();
            foreach (var ex in extruders)
            {
                var idx = ex - 1;
                recorded.Add(idx >= 0 && idx < sliceInspection.FilamentTypes.Count
                    ? sliceInspection.FilamentTypes[idx]
                    : "");
            }
            // NO RECORDED MATERIAL — Alphabet Stamps
            // (2026.1203.1790): a 3MF may declare extruders on the
            // plate and record no material for them — many
            // MakerWorld profiles omit it entirely, and the
            // file relies on the user to assign it. Do NOT
            // refuse yet: the job's own preset IS the
            // dashboard's explicit material choice for this
            // job, so an unrecorded slot takes the job
            // preset's family (FillUnrecordedMaterials).
            // Only when the job preset carries no usable
            // material either is the job refused — the
            // material then genuinely cannot be determined
            // from either the 3MF or the job.
            var jobFamily = SliceFilamentResolver.JobPresetFamily(filamentJson, _config.SlicerPresetsDir);
            var (materials, materialsKnown) = SliceFilamentResolver.FillUnrecordedMaterials(recorded, jobFamily);
            if (!materialsKnown || materials is null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: 3MF declares {extruders.Count} filaments on plate {job.Plate} but a filament material is not recorded; refusing rather than guessing a preset.");
                await ReportSliceFailedAsync(job, $"Library file declares {extruders.Count} filaments on this plate but a filament material is not recorded, so the bridge cannot choose a preset for it.", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            // SUPPORTS (2026.1206.1803, Marlena Dec 6
            // 10:11/10:13): the effective support material —
            // explicit dashboard choice first, then the
            // FILE's own support type (never flattened to the
            // model type), otherwise the model type. The
            // file-defined type is ALREADY in `materials`
            // (a recorded support slot keeps its own
            // material through FillUnrecordedMaterials, and
            // ResolvePresets below resolves a preset for
            // it) — so only an EXPLICIT choice rewrites a
            // slot here, and only when that support slot is
            // on this plate. An explicit choice with no
            // material fails honestly (the resolver says
            // so); an explicit choice for a support slot not
            // on this plate is logged and ignored (supports
            // are not printed on this plate). The effective
            // support material + source are logged so the
            // next support-type question is answerable from
            // the log alone.
            var (supportMaterial, supportSource, supportError) = SliceFilamentResolver.EffectiveSupportMaterial(
                job.SupportMaterial, job.SupportExplicit,
                sliceInspection.SupportFilament, sliceInspection.FilamentTypes, jobFamily);
            if (supportError is not null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: {supportError}");
                await ReportSliceFailedAsync(job, supportError, ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            if (job.SupportExplicit && sliceInspection.SupportFilament is int supIdx)
            {
                var supExtruder = supIdx + 1;
                var supPos = -1;
                for (var i = 0; i < extruders.Count; i++)
                    if (extruders[i] == supExtruder) { supPos = i; break; }
                if (supPos >= 0 && supPos < materials.Count)
                {
                    var mutable = materials.ToList();
                    mutable[supPos] = supportMaterial;
                    materials = mutable;
                    Program.Log($"[slice] Job {job.SliceJobId}: support filament is the explicit choice ({supportMaterial}, from the dashboard) for extruder {supExtruder}.");
                }
                else
                {
                    Program.Log($"[slice] Job {job.SliceJobId}: explicit support material {supportMaterial} does not apply to plate {job.Plate} (support extruder {supExtruder} is not on it); slicing supports with the file/model type.");
                }
            }
            else if (supportMaterial.Length > 0)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: support filament is {supportMaterial} (from the {supportSource}).");
            }
            var (resolved, resolveError) = SliceFilamentResolver.ResolvePresets(filamentJson, printerJson, _config.SlicerPresetsDir, materials);
            if (resolved is null)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: {resolveError}");
                await ReportSliceFailedAsync(job, resolveError ?? "Could not resolve the filament presets for this multi-filament file.", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            filamentPresetPaths = resolved.ToList();
        }
        // BRIDGE SLICE SERVICE (2026.1128.1774): the
        // invocation now lives in SliceEngine — it writes
        // the assemble list, copies the process preset
        // (U1 plate-temp fill + expert settings), builds the
        // arguments (the poller's invocation verbatim, plus
        // --skip-modified-gcodes on the Orca-family CLIs)
        // and starts the process with per-job temp dirs.
        // The gate is shared with the slice service: one
        // slice at a time across both front-ends.
        var request = new SliceEngine.SliceRequest(
            InputPath: sliceInputPath,
            Slicer: slicer,
            ExePath: exe,
            PrinterPresetPath: printerJson,
            ProcessPresetPath: processJson,
            FilamentPresetPaths: filamentPresetPaths,
            FilamentIds: null,
            Plate: job.Plate,
            Quantity: quantity,
            TargetTool: effectiveTargetTool,
            WorkDir: workDir,
            OutDir: outDir,
            Timeout: TimeSpan.FromMinutes(_config.SliceTimeoutMinutes <= 0 ? 15 : _config.SliceTimeoutMinutes),
            IsU1Target: isSnapmakerOrca || IsU1Target(job.TargetModel),
            ExpertSettings: null,
            JobLabel: job.SliceJobId,
            ArrangeCopies: arrangeCopies,
            ArrangeMinXMm: job.ArrangeMinXMm,
            TargetModel: job.TargetModel,
            AlternateSlicer: SliceEngine.AlternateSlicerFor(slicer, isSnapmakerOrca || IsU1Target(job.TargetModel)),
            AlternateExePath: SliceEngine.AlternateSlicerFor(slicer, isSnapmakerOrca || IsU1Target(job.TargetModel)) is { } altSlicer
                ? SlicerResolver.ResolvePath(altSlicer, _config)
                : null,
            BuildPlateType: ConfiguredPlate(job));
        // PLATE CACHE (Bridge V2a, §F.32): the lookup runs
        // here — after the input was downloaded and the
        // presets resolved, so the fingerprint covers the
        // preset files actually used. A hit skips the
        // slicer entirely: claim first (same rule as a
        // fresh slice — a 4xx refusal means another bridge
        // owns it), then report the cached plate as done
        // with the reuse noted in the reason. The download
        // and 3MF inspection above still ran on a hit
        // (seconds); the slice itself (minutes) is what is
        // skipped.
        string? cacheKey = null;
        if (PlateCache is not null && !string.IsNullOrWhiteSpace(job.InputSha256))
        {
            // U1 PLATE SLICE (2026.1207): the conversion
            // marker is "plate" only when this slice actually
            // converts one plate (--plate); anything else
            // (Bambu 3MF, quantity extraction, STL, as-is)
            // keeps "" — so a stale merged-STL cached plate
            // never serves a plate-selected slice.
            var conversion = isSnapmakerOrca && !isStl && !sliceAsIs && quantity == 1 ? "plate" : "";
            cacheKey = SliceCacheKey(job, quantity, effectiveTargetTool, printerJson, processJson, filamentPresetPaths, conversion);
            var cachedPath = PlateCache.Lookup(cacheKey, DateTime.UtcNow);
            if (cachedPath is not null)
            {
                var entry = PlateCache.GetEntry(cacheKey);
                var plate = job.Plate <= 0 ? 1 : job.Plate;
                if (!await ClaimSliceAsync(job, ct)) return;
                Program.Log($"[slice] Job {job.SliceJobId}: reusing the cached plate for this file/model/plate (no re-slice).");
                if (string.Equals(entry?.PlateType, "plate", StringComparison.OrdinalIgnoreCase))
                    await ReportBambuPlateAsync(job, cachedPath, plate, workDir, cacheKey, fromCache: true, ct);
                else
                    await ReportGcodeAsync(job, cachedPath, plate, workDir, cacheKey, fromCache: true, ct);
                return;
            }
        }
        if (!await ClaimSliceAsync(job, ct)) return;
        var (run, startError) = SliceEngine.Start(request);
        if (run is null)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: could not start the slicer ({startError}).");
            // A repack that could not fit the plate reports
            // the named slice_plate_too_big code (only after
            // the repack attempt, never as a pre-check).
            var startCode = startError is not null
                && startError.StartsWith(SliceEngine.CodePlateTooBig + ":", StringComparison.Ordinal)
                ? SliceEngine.CodePlateTooBig : null;
            await ReportSliceFailedAsync(job, startError ?? "Could not start the slicer.", ct, startCode);
            RetainFailedSliceDir(workDir, job.SliceJobId);
            return;
        }
        _running.Add(new ActiveSlice(run, job, cacheKey));
        Program.Log($"[slice] Job {job.SliceJobId}: slicing started with '{slicer}' for model '{job.TargetModel}', plate {job.Plate}{(quantity > 1 ? $" (quantity {quantity} copies{(sliceAsIs ? ", plate sliced as-is" : "")})" : "")}{(effectiveTargetTool != 0 ? $" (target tool T{effectiveTargetTool})" : "")}{(AuxReach.EffectiveArrangeMinX(job.ArrangeMinXMm) is { } arrangeMinX ? $" (aux-reach: arrange min X {AuxReach.FormatCoord(arrangeMinX)} mm)" : "")}{(filamentPresetPaths.Count > 1 ? $" ({filamentPresetPaths.Count} filament presets: {string.Join(", ", filamentPresetPaths.Select(Path.GetFileName))})" : "")} (runs in the background; status polls continue).");
    }

    private async Task CheckRunningAsync(ActiveSlice active, CancellationToken ct)
    {
        var run = active.Run;
        var job = active.Job;
        // BRIDGE SLICE SERVICE (2026.1128.1774): completion
        // is the engine's — timeout kill, non-zero exit with
        // the one out-of-range clamp retry, output
        // verification (Bambu plate validation, G-code find
        // + verify, quantity check, target-tool proof).
        // This method only does the dashboard reporting.
        var (done, outcome) = await SliceEngine.TryCompleteAsync(run, ct);
        if (!done || outcome is null)
            return;
        _running.Remove(active);
        if (!outcome.Ok)
        {
            var kept = RetainFailedSliceDir(run.WorkDir, job.SliceJobId);
            // The old hint ("See the slice log on the shop
            // PC") pointed at a log the bridge had already
            // deleted with the work folder. The folder is
            // now retained under its own name, so say so;
            // Snapmaker Orca still writes no CLI log file,
            // but the retained folder (input + the slicer's
            // captured output in bridge.log) is the
            // evidence either way.
            var logHint = kept is not null
                ? $"Failed slice kept in failed-slices\\{kept} on the shop PC; the slicer's output is in bridge.log."
                : "The failed slice folder could not be retained on the shop PC.";
            Program.Log($"[slice] Job {job.SliceJobId}: {outcome.Error} {logHint}");
            await ReportSliceFailedAsync(job, $"{outcome.Error} {logHint}", ct,
                outcome.ErrorCode, outcome.ExitCode, outcome.SlicerName ?? job.Slicer, outcome.ResultMessage);
            return;
        }
        // FARM REWRITE (2026.1117.2136, B4): a Bambu Studio
        // slice is reported as the real plate it exported —
        // validated as a ZIP plate before 'done', never as
        // plain G-code (see ReportBambuPlateAsync). Every
        // other slicer keeps the plain-G-code path below.
        var plate = job.Plate <= 0 ? 1 : job.Plate;
        if (outcome.PlatePath is not null)
        {
            await ReportBambuPlateAsync(job, outcome.PlatePath, plate, run.WorkDir, active.CacheKey, fromCache: false, ct);
            return;
        }
        if (outcome.GcodePath is null)
        {
            var missingKept = RetainFailedSliceDir(run.WorkDir, job.SliceJobId);
            Program.Log($"[slice] Job {job.SliceJobId}: slice finished with no output path. Failed; nothing attached.{EvidenceSuffix(missingKept)}");
            await ReportSliceFailedAsync(job, $"Slice finished but produced no output.{EvidenceSuffix(missingKept)}", ct);
            return;
        }
        await ReportGcodeAsync(job, outcome.GcodePath, plate, run.WorkDir, active.CacheKey, fromCache: false, ct);
    }
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774):
    /// report a verified plain-G-code slice as 'done' —
    /// the G-code with the rendered thumbnail injected
    /// into its header (when one rendered), the thumbnail
    /// PNG base64, and the per-slot gram plan from the
    /// footer (contract §E.2). A thumbnail failure never
    /// fails the slice: it reports done without an image.
    /// Slice-output name rule (Nov 7, 2026): the reported
    /// file name carries no "_" (plateN.gcode); the
    /// slicer's on-disk name is unchanged.</summary>
    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B5 + contract §E.2a): report a sliced file larger than
    /// 64 MiB in 8 MiB decoded chunks, streamed with a
    /// FileStream (no ReadAllBytes, no whole-file base64
    /// string). Returns (Sent, Problem, IsRefusal, Is404):
    /// Sent = the dashboard joined the file; IsRefusal = a 4xx
    /// (fail honestly, never retry the refused chunk); Is404 =
    /// the endpoint does not exist (old dashboard). Resume:
    /// acked indices ({ok, received: index}) are recorded; a
    /// transport failure (0/5xx only) resumes from the first
    /// unacked chunk; chunk 0 is never re-sent unless a fresh
    /// attempt starts (fresh upload_id nonce per attempt); a
    /// missing index reported at finish is resent alone.</summary>
    private async Task<(bool Sent, string? Problem, bool IsRefusal, bool Is404)> ReportChunkedAsync(
        SliceJob job, string pathToReport, string fileName, int plate, string reason,
        string? thumbnailBase64, List<Dictionary<string, object?>>? gramPlan,
        string? declaredTool, string? declaredMaterial, string? declaredColor, string plateType,
        bool isPlate, CancellationToken ct, string? slicedBuildPlateType = null)
    {
        var totalBytes = new FileInfo(pathToReport).Length;
        var chunkTotal = ChunkTotalFor(totalBytes);
        var uploadId = Guid.NewGuid().ToString("N");
        string sha256;
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            using (var fs = File.OpenRead(pathToReport))
            {
                var buf = new byte[1024 * 1024];
                int read;
                while ((read = await fs.ReadAsync(buf, ct)) > 0) hash.AppendData(buf, 0, read);
            }
            sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            return (false, $"Could not hash the sliced file for the chunked report: {ex.Message}", false, false);
        }
        var acked = new HashSet<int>();
        var attempts = 0;
        while (attempts < 3)
        {
            attempts++;
            var transportFailed = false;
            for (var index = 0; index < chunkTotal; index++)
            {
                if (acked.Contains(index)) continue;
                ct.ThrowIfCancellationRequested();
                var isFinal = index == chunkTotal - 1;
                byte[] chunkBytes;
                try
                {
                    using var fs = File.OpenRead(pathToReport);
                    fs.Seek(index * SliceChunkBytes, SeekOrigin.Begin);
                    var toRead = (int)Math.Min(SliceChunkBytes, totalBytes - index * SliceChunkBytes);
                    chunkBytes = new byte[toRead];
                    var got = 0;
                    while (got < toRead)
                    {
                        var r = await fs.ReadAsync(chunkBytes.AsMemory(got, toRead - got), ct);
                        if (r == 0) break;
                        got += r;
                    }
                    if (got != toRead) Array.Resize(ref chunkBytes, got);
                }
                catch (Exception ex)
                {
                    return (false, $"Could not read chunk {index} of the sliced file: {ex.Message}", false, false);
                }
                var payload = new Dictionary<string, object?>
                {
                    ["slice_job_id"] = job.SliceJobId,
                    ["chunk_index"] = index,
                    ["chunk_total"] = chunkTotal,
                    ["chunk_base64"] = Convert.ToBase64String(chunkBytes),
                    ["file_name"] = fileName,
                    ["sliced_for"] = job.TargetModel,
                    ["reason"] = reason,
                    ["upload_id"] = uploadId,
                    ["sha256"] = sha256,
                    ["total_bytes"] = totalBytes,
                };
                if (isFinal)
                {
                    payload["thumbnail_png_base64"] = thumbnailBase64;
                    payload["gram_plan"] = gramPlan;
                    payload["declared_tool"] = declaredTool;
                    payload["declared_filament_material"] = declaredMaterial;
                    payload["declared_filament_color"] = declaredColor;
                    payload["plate_type"] = plateType;
                    payload["sliced_build_plate_type"] = slicedBuildPlateType;
                    payload["expected_filaments"] = ExpectedFilaments(gramPlan);
                }
                var (ok, problem, status, received, missing) = await _dashboard.ReportSliceChunkAsync(payload, ct);
                if (status == 404)
                    return (false, problem, false, true);
                if (!ok)
                {
                    if (status >= 400 && status < 500)
                        return (false, problem, true, false);
                    Program.Log($"[slice] Job {job.SliceJobId}: chunk {index}/{chunkTotal} failed ({problem}); resuming from the first unacked chunk.");
                    transportFailed = true;
                    break;
                }
                acked.Add(received ?? index);
                if (missing is not null && !acked.Contains(missing.Value))
                {
                    Program.Log($"[slice] Job {job.SliceJobId}: dashboard reports chunk {missing.Value} missing at finish; resending just that piece.");
                    acked.Remove(missing.Value);
                }
                if (isFinal && missing is null)
                {
                    Program.Log($"[slice] Job {job.SliceJobId}: chunked report complete ({chunkTotal} chunks, {totalBytes} bytes, {fileName}).");
                    return (true, null, false, false);
                }
            }
            if (!transportFailed)
            {
                // All chunks acked but the final ack carried a
                // missing index that was already resent above;
                // loop again only while pieces are still unacked.
                if (acked.Count >= chunkTotal) return (true, null, false, false);
            }
            if (attempts < 3)
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { throw; }
        }
        return (false, "Chunked slice report did not complete after 3 attempts; the slice job stays pending and will be retried.", false, false);
    }

    /// <summary>The §E.2a final-chunk expected_filaments: the
    /// distinct material+color pairs of the gram plan. Null
    /// when there is no gram plan. Never throws.</summary>
    public static List<Dictionary<string, object?>>? ExpectedFilaments(List<Dictionary<string, object?>>? gramPlan)
    {
        if (gramPlan is null) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Dictionary<string, object?>>();
        foreach (var entry in gramPlan)
        {
            var material = entry.TryGetValue("material", out var m) ? m?.ToString() ?? "" : "";
            var color = entry.TryGetValue("color", out var c) ? c?.ToString() ?? "" : "";
            var key = material + "|" + color;
            if (!seen.Add(key)) continue;
            list.Add(new Dictionary<string, object?> { ["material"] = material, ["color"] = color });
        }
        return list;
    }

    private async Task ReportGcodeAsync(SliceJob job, string gcodePath, int plate, string workDir, string? cacheKey, bool fromCache, CancellationToken ct)
    {
        var qty = SliceQuantity.NormalizeQuantity(job.Quantity);
        var sliceTool = EffectiveTargetTool(job.Slicer, job.TargetTool);
        var (thumbnailBase64, gramPlan, reportPath, decl) = await BuildSliceImageAsync(job, gcodePath, workDir, injectThumbnail: true, ct);
        // PLATE CACHE (V2a, §F.32): keep this fresh plate
        // for the next identical slice job (bounded cache;
        // the fingerprint verifies it before reuse). A
        // cache hit never re-stores (the lookup already
        // touched its last-used time).
        if (PlateCache is not null && cacheKey is not null && !fromCache)
            PlateCache.Store(cacheKey, job.SliceJobId, job.LibraryFileId ?? "", reportPath ?? gcodePath, DateTime.UtcNow,
                job.TargetModel ?? "", plate, "gcode", decl?.TotalMinutes, decl?.TotalGrams);
        var pathToReport = reportPath ?? gcodePath;
        var missingThumbs = ThumbnailRenderer.VerifyRequiredThumbnailsInFile(pathToReport);
        if (missingThumbs.Count > 0)
            Program.Log($"[slice] Job {job.SliceJobId}: U1 thumbnail verify missing {string.Join(",", missingThumbs)} after injection/fallback.");
        else
            Program.Log($"[slice] Job {job.SliceJobId}: thumbnail verify passed (32/48/300 embedded).");
        var skuFileName = FileNames.SkuFileName(job.Sku, job.SourceFileName, $"plate{plate}.gcode");
        var fileLength = new FileInfo(pathToReport).Length;
        // B5: over the cap the slice is reported in 8 MiB
        // chunks (§E.2a) instead of failing a slice that
        // succeeded — the old fail-fast is gone.
        if (fileLength > MaxReportBytes)
        {
            var (sliceToolDecl2, sliceMaterial2, sliceColor2) = SliceDeclarationForReport(decl, gramPlan);
            var (sentChunk, sendProblemChunk, isRefusal, is404) = await ReportChunkedAsync(job, pathToReport, skuFileName, plate,
                SliceDoneReason(job, plate, qty, sliceTool) + OrcaCaveat(job) + (fromCache ? " (reused cached plate; no re-slice)" : "") + DashboardThumbnailNote(thumbnailBase64, sliceColor2),
                thumbnailBase64, gramPlan, sliceToolDecl2, sliceMaterial2, sliceColor2, "gcode", isPlate: false, ct);
            if (sentChunk)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: G-code reported in chunks ({fileLength} bytes, plate{plate}.gcode).");
                CleanupDir(workDir);
                return;
            }
            if (is404)
            {
                var kept404 = RetainFailedSliceDir(workDir, job.SliceJobId);
                await ReportSliceFailedAsync(job, $"Sliced G-code is {fileLength} bytes — over the {MaxReportBytes} single-shot report cap, and the dashboard has no slice-chunk endpoint (old dashboard) to receive it in chunks.{EvidenceSuffix(kept404)}", ct);
                return;
            }
            if (isRefusal)
            {
                var keptRef = RetainFailedSliceDir(workDir, job.SliceJobId);
                await ReportSliceFailedAsync(job, $"The dashboard refused the chunked slice report ({sendProblemChunk}); the slice will not be retried.{EvidenceSuffix(keptRef)}", ct);
                return;
            }
            Program.Log($"[slice] Job {job.SliceJobId}: chunked G-code report did not reach the dashboard ({sendProblemChunk}); the slice job stays pending and will be retried.");
            return;
        }
        var bytes = await File.ReadAllBytesAsync(pathToReport, ct);
        var fileName = skuFileName;
        var (sliceToolDecl, sliceMaterial, sliceColor) = SliceDeclarationForReport(decl, gramPlan);
        var (sent, sendProblem, sendStatus) = await _dashboard.ReportSliceAsync(job.SliceJobId, "done",
            SliceDoneReason(job, plate, qty, sliceTool) + OrcaCaveat(job) + (fromCache ? " (reused cached plate; no re-slice)" : "") + DashboardThumbnailNote(thumbnailBase64, sliceColor), Convert.ToBase64String(bytes), fileName, job.TargetModel, ct,
            thumbnailPngBase64: thumbnailBase64, gramPlan: gramPlan,
            declaredTool: sliceToolDecl, declaredFilamentMaterial: sliceMaterial,
            declaredFilamentColor: sliceColor, plateType: "gcode");
        // MULTI-COPY SLICE (2026.1204.1796): a dashboard
        // REFUSAL (4xx, not auth/transient — see
        // IsDashboardRefusal) fails the job honestly
        // instead of leaving it pending for a retry that
        // can never succeed: the old code re-sliced forever
        // on every 400 c3d_slice_too_large. A transport /
        // server failure still stays pending and is retried.
        if (!sent && IsDashboardRefusal(sendStatus))
        {
            var refusedKept = RetainFailedSliceDir(workDir, job.SliceJobId);
            Program.Log($"[slice] Job {job.SliceJobId}: the dashboard refused the slice report (HTTP {sendStatus}: {sendProblem}); retrying cannot help, so the job fails honestly instead of staying pending.{EvidenceSuffix(refusedKept)}");
            await ReportSliceFailedAsync(job, $"The dashboard refused the slice report (HTTP {sendStatus}: {sendProblem}); the slice will not be retried.{EvidenceSuffix(refusedKept)}", ct);
            return;
        }
        Program.Log(sent
            ? $"[slice] Job {job.SliceJobId}: G-code verified and reported ({bytes.Length} bytes, {fileName}{(thumbnailBase64 is not null ? ", thumbnail included" : "")})."
            : $"[slice] Job {job.SliceJobId}: G-code verified but the report did not reach the dashboard ({sendProblem}); the slice job stays pending and will be retried (the slicer will run again).");
        CleanupDir(workDir);
    }

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774):
    /// render the model thumbnail from a sliced G-code
    /// file and build the per-slot gram plan from its
    /// footer. Returns (thumbnail PNG base64 or null,
    /// gram plan or null, injected-G-code path or null,
    /// parsed declaration or null). A thumbnail failure
    /// never fails the slice — it returns nulls and the
    /// caller reports done without an image. The injected
    /// path is a copy in the work dir written via temp file
    /// + rename, verified not smaller than the original;
    /// null when the slicer already wrote a thumbnail
    /// block, or when injectThumbnail is false (the Bambu
    /// plate path — plate bytes are never touched). The
    /// declaration rides along so the caller can declare
    /// the slice (tool / filament / plate type) on the
    /// slice report (2026.1129.1778-remap-before-verify).</summary>
    private async Task<(string? ThumbnailBase64, List<Dictionary<string, object?>>? GramPlan, string? InjectedPath, GcodeDeclaration? Decl)>
        BuildSliceImageAsync(SliceJob job, string gcodePath, string workDir, bool injectThumbnail, CancellationToken ct)
    {
        List<Dictionary<string, object?>>? gramPlan = null;
        GcodeDeclaration? decl = null;
        try
        {
            decl = await GcodeFileParser.ParseAsync(gcodePath, ct);
            if (decl.ParseOk)
            {
                gramPlan = GcodeFileParser.BuildGramPlan(decl)
                    .Select(e => new Dictionary<string, object?>
                    {
                        ["slot"] = e.Slot,
                        ["tool"] = e.Tool,
                        ["grams"] = Math.Round(e.Grams, 1),
                        ["material"] = e.Material,
                        ["color"] = e.Color,
                    }).ToList();
            }
        }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: gram plan could not be read ({ex.Message}); reporting without one.");
        }
        try
        {
            var preview = await ThumbnailRenderer.ParsePreviewAsync(gcodePath, ct);
            var processCopy = Path.Combine(workDir, "process.json");
            var specs = File.Exists(processCopy)
                ? ThumbnailRenderer.WithRequired(ThumbnailRenderer.ThumbnailSpecsFromPreset(processCopy))
                : ThumbnailRenderer.RequiredSpecs();
            var largest = specs.Max(s => s.Size);
            if (!specs.Any(s => s.Format == "png" && s.Size == largest))
                specs.Add(new ThumbnailRenderer.ThumbnailSpec(largest, "png"));
            var rendered = ThumbnailRenderer.RenderThumbnails(preview, specs);
            var pngs = rendered.Where(r => r.Format == "png").OrderByDescending(r => r.Size).ToList();
            var png = pngs.FirstOrDefault();
            if (png is null)
            {
                // Source plate PNG fallback (slicer plate png
                // from the source 3MF) at truthful dimensions.
                var srcPng = ThumbnailRenderer.ExtractPlatePngFrom3mf(Path.Combine(workDir, "input.3mf"), job.Plate);
                if (srcPng is null || !injectThumbnail)
                    return (srcPng is not null && srcPng.Length <= 1024*1024 ? Convert.ToBase64String(srcPng) : null, gramPlan, null, decl);
                var srcText = await File.ReadAllTextAsync(gcodePath, ct);
                var srcInjected = ThumbnailRenderer.InjectSizedPng(srcText, srcPng);
                if (srcInjected == srcText)
                    return (Convert.ToBase64String(srcPng), gramPlan, null, decl);
                var srcTmp = Path.Combine(workDir, "gcode-with-thumb.gcode.tmp");
                var srcPath = Path.Combine(workDir, "gcode-with-thumb.gcode");
                await File.WriteAllTextAsync(srcTmp, srcInjected, ct);
                File.Move(srcTmp, srcPath, overwrite: true);
                return (srcPng.Length <= 1024*1024 ? Convert.ToBase64String(srcPng) : null, gramPlan, srcPath, decl);
            }
            string? injectedPath = null;
            if (injectThumbnail)
            {
                try
                {
                    var text = await File.ReadAllTextAsync(gcodePath, ct);
                    // U1 THUMBNAIL FIX (2026.1206.1804): inject every
                    // configured PNG size that is missing, not just
                    // the largest — the slicer writes only the 300
                    // block and the U1 touchscreen needs the 48 too.
                    var injected = ThumbnailRenderer.InjectMissingThumbnails(text, pngs);
                    if (injected != text)
                    {
                        var tmpPath = Path.Combine(workDir, "gcode-with-thumb.gcode.tmp");
                        injectedPath = Path.Combine(workDir, "gcode-with-thumb.gcode");
                        await File.WriteAllTextAsync(tmpPath, injected, ct);
                        File.Move(tmpPath, injectedPath, overwrite: true);
                        if (new FileInfo(injectedPath).Length < new FileInfo(gcodePath).Length)
                        {
                            Program.Log($"[slice] Job {job.SliceJobId}: injected G-code came out smaller than the original; reporting the original instead.");
                            injectedPath = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Program.Log($"[slice] Job {job.SliceJobId}: thumbnail injection failed ({ex.Message}); reporting the original G-code.");
                    injectedPath = null;
                }
            }
            if (injectThumbnail)
            {
                var checkPath = injectedPath ?? gcodePath;
                if (ThumbnailRenderer.VerifyRequiredThumbnailsInFile(checkPath).Count > 0)
                {
                    var srcPng2 = ThumbnailRenderer.ExtractPlatePngFrom3mf(Path.Combine(workDir, "input.3mf"), job.Plate);
                    if (srcPng2 is not null)
                    {
                        var curText = await File.ReadAllTextAsync(checkPath, ct);
                        var withSrc = ThumbnailRenderer.InjectSizedPng(curText, srcPng2);
                        if (withSrc != curText)
                        {
                            var tmp2 = Path.Combine(workDir, "gcode-with-thumb2.gcode.tmp");
                            var path2 = Path.Combine(workDir, "gcode-with-thumb.gcode");
                            await File.WriteAllTextAsync(tmp2, withSrc, ct);
                            File.Move(tmp2, path2, overwrite: true);
                            injectedPath = path2;
                        }
                    }
                }
            }
            return (Convert.ToBase64String(png.Bytes), gramPlan, injectedPath, decl);
        }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: thumbnail render failed ({ex.Message}); reporting without an image.");
            return (null, gramPlan, null, decl);
        }
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B4): report a
    /// Bambu Studio slice as the real .gcode.3mf plate it
    /// exported. The export is validated as a ZIP plate (the
    /// same check the pre-send verifier uses) before 'done'
    /// — a missing export or a non-plate fails honestly
    /// instead of falling back to plain G-code, because the
    /// plain-G-code fallback is what made every bridge-sliced
    /// Bambu plate unreadable at dispatch. The plate bytes go
    /// in plate_base64 (dashboard 0213 D1 reads it);
    /// gcode_base64 stays null. A report that does not reach
    /// the dashboard leaves the job pending for retry, like
    /// the G-code path.</summary>
    // 2026.1120.1757: Bambu Studio treats --export-3mf as a
    // filename relative to --outputdir. Passing an absolute path
    // makes it join the two into an invalid doubled path
    // ("out/D:\...\out\plate1.gcode.3mf") and the export fails
    // with exit code -13 — every Bambu slice on Nov 20, 2026
    // (5 jobs on 3d1PC), even though the slice itself succeeds.
    // Pass just the filename; the bridge's own absolute
    // exportPath (ReportBambuPlateAsync) is unchanged and still
    // validates the plate on disk. Internal static so the
    // harness pins it (the old Path.Combine form must never
    // come back).
    internal static string BambuExport3mfArg(int plate)
        => SliceEngine.BambuExport3mfArg(plate);

    private async Task ReportBambuPlateAsync(SliceJob job, string exportPath, int plate, string workDir, string? cacheKey, bool fromCache, CancellationToken ct)
    {
        // BRIDGE SLICE SERVICE (2026.1128.1774): the engine
        // already validated the plate as a ZIP plate and the
        // copy count; this method only renders the image
        // from the inner G-code and reports. The plate bytes
        // go in plate_base64 (dashboard 0213 D1 reads it);
        // gcode_base64 stays null; the thumbnail PNG base64
        // and the gram plan ride the report as fields
        // (contract §E.2). A report that does not reach the
        // dashboard leaves the job pending for retry, like
        // the G-code path.
        var qty = SliceQuantity.NormalizeQuantity(job.Quantity);
        var configuredPlate = ConfiguredPlate(job);
        if (configuredPlate.Length > 0 && BuildPlate.ReadFromPlate(exportPath) != configuredPlate)
        {
            var rwPath = Path.Combine(workDir, "plate-buildplate.gcode.3mf");
            var (rwOk, rwDetail) = BuildPlate.RewritePlate(exportPath, rwPath, configuredPlate);
            if (!rwOk)
            {
                await ReportSliceFailedAsync(job, $"Sliced plate build-plate mismatch: sliced for '{BuildPlate.ReadFromPlate(exportPath)}', configured '{configuredPlate}'; curr_bed_type rewrite/verify failed ({rwDetail}). Re-slice required; not reported done.", ct);
                RetainFailedSliceDir(workDir, job.SliceJobId);
                return;
            }
            Program.Log($"[slice] Job {job.SliceJobId}: {rwDetail}.");
            exportPath = rwPath;
        }
        var slicedPlateType = BuildPlate.ReadFromPlate(exportPath);
        var skuPlateName = FileNames.SkuFileName(job.Sku, job.SourceFileName, $"plate{plate}.gcode.3mf");
        string? thumbnailBase64 = null;
        List<Dictionary<string, object?>>? gramPlan = null;
        GcodeDeclaration? decl = null;
        string? innerGcode = null;
        try
        {
            innerGcode = Path.Combine(workDir, "plate-inner.gcode");
            using var zip = ZipFile.OpenRead(exportPath);
            var entry = zip.GetEntry($"Metadata/plate_{plate}.gcode");
            if (entry is not null)
                entry.ExtractToFile(innerGcode, overwrite: true);
            else
                innerGcode = null;
        }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {job.SliceJobId}: plate inner G-code could not be read ({ex.Message}); reporting the plate without a thumbnail.");
            innerGcode = null;
        }
        if (innerGcode is not null && File.Exists(innerGcode))
            (thumbnailBase64, gramPlan, _, decl) = await BuildSliceImageAsync(job, innerGcode, workDir, injectThumbnail: false, ct);
        // Use slicer's own plate screenshot/thumbnail with the plate;
        // texture-stripped G-code render is fallback only.
        try
        {
            using var pzip = ZipFile.OpenRead(exportPath);
            var pentry = pzip.GetEntry($"Metadata/plate_{plate}.png") ?? pzip.GetEntry($"Metadata/top_{plate}.png") ?? pzip.GetEntry("Metadata/plate_1.png")
                ?? pzip.Entries.FirstOrDefault(e => e.FullName.StartsWith("Metadata/plate_", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
            if (pentry is not null && pentry.Length > 0 && pentry.Length <= 1024 * 1024)
            {
                using var ms = new MemoryStream();
                await pentry.Open().CopyToAsync(ms, ct);
                thumbnailBase64 = Convert.ToBase64String(ms.ToArray());
            }
        }
        catch { /* keep rendered fallback */ }
        // PLATE CACHE (V2a, §F.32): keep this fresh plate
        // for the next identical slice job — the totals
        // come from the plate itself, so the ship-by
        // warning can estimate from the cache. A cache hit
        // never re-stores.
        if (PlateCache is not null && cacheKey is not null && !fromCache)
        {
            var (pg, pm) = BambuPlatePackager.TryReadPlateTotals(exportPath);
            PlateCache.Store(cacheKey, job.SliceJobId, job.LibraryFileId ?? "", exportPath, DateTime.UtcNow,
                job.TargetModel ?? "", plate, "plate", pm, pg);
        }
        var usedPositions = BambuPlatePackager.TryReadUsedPositions(exportPath);
        var plateLength = new FileInfo(exportPath).Length;
        // B5: over the cap the plate is reported in 8 MiB
        // chunks (§E.2a) instead of failing a slice that
        // succeeded — the old fail-fast is gone.
        if (plateLength > MaxReportBytes)
        {
            var (sliceToolDeclP, sliceMaterialP, sliceColorP) = SliceDeclarationForReport(decl, gramPlan,
                usedPositions.Length > 0 ? usedPositions[0] : null);
            var (sentP, sendProblemP, isRefusalP, is404P) = await ReportChunkedAsync(job, exportPath, skuPlateName, plate,
                $"Sliced for {job.TargetModel}, plate {plate} (real .gcode.3mf plate{(qty > 1 ? $", {qty} copies" : "")})." + (fromCache ? " (reused cached plate; no re-slice)" : "") + DashboardThumbnailNote(thumbnailBase64, sliceColorP),
                thumbnailBase64, gramPlan, sliceToolDeclP, sliceMaterialP, sliceColorP, "plate", isPlate: true, ct, slicedPlateType);
            if (sentP)
            {
                Program.Log($"[slice] Job {job.SliceJobId}: plate reported in chunks ({plateLength} bytes, plate{plate}.gcode.3mf).");
                CleanupDir(workDir);
                return;
            }
            if (is404P)
            {
                var kept404 = RetainFailedSliceDir(workDir, job.SliceJobId);
                await ReportSliceFailedAsync(job, $"Sliced plate is {plateLength} bytes — over the {MaxReportBytes} single-shot report cap, and the dashboard has no slice-chunk endpoint (old dashboard) to receive it in chunks.{EvidenceSuffix(kept404)}", ct);
                return;
            }
            if (isRefusalP)
            {
                var keptRef = RetainFailedSliceDir(workDir, job.SliceJobId);
                await ReportSliceFailedAsync(job, $"The dashboard refused the chunked slice report ({sendProblemP}); the slice will not be retried.{EvidenceSuffix(keptRef)}", ct);
                return;
            }
            Program.Log($"[slice] Job {job.SliceJobId}: chunked plate report did not reach the dashboard ({sendProblemP}); the slice job stays pending and will be retried.");
            return;
        }
        var bytes = await File.ReadAllBytesAsync(exportPath, ct);
        var fileName = skuPlateName;
        var (sliceToolDecl, sliceMaterial, sliceColor) = SliceDeclarationForReport(decl, gramPlan,
            usedPositions.Length > 0 ? usedPositions[0] : null);
        var (sent, sendProblem, sendStatus) = await _dashboard.ReportSliceAsync(job.SliceJobId, "done",
            $"Sliced for {job.TargetModel}, plate {plate} (real .gcode.3mf plate{(qty > 1 ? $", {qty} copies" : "")})." + (fromCache ? " (reused cached plate; no re-slice)" : "") + DashboardThumbnailNote(thumbnailBase64, sliceColor), null, fileName, job.TargetModel, ct,
            plateBase64: Convert.ToBase64String(bytes), thumbnailPngBase64: thumbnailBase64, gramPlan: gramPlan,
            declaredTool: sliceToolDecl, declaredFilamentMaterial: sliceMaterial,
            declaredFilamentColor: sliceColor, plateType: "plate", slicedBuildPlateType: slicedPlateType);
        // MULTI-COPY SLICE (2026.1204.1796): a dashboard
        // refusal fails the job honestly instead of leaving
        // it pending for a retry that can never succeed —
        // see the G-code path above.
        if (!sent && IsDashboardRefusal(sendStatus))
        {
            var refusedKept = RetainFailedSliceDir(workDir, job.SliceJobId);
            Program.Log($"[slice] Job {job.SliceJobId}: the dashboard refused the slice report (HTTP {sendStatus}: {sendProblem}); retrying cannot help, so the job fails honestly instead of staying pending.{EvidenceSuffix(refusedKept)}");
            await ReportSliceFailedAsync(job, $"The dashboard refused the slice report (HTTP {sendStatus}: {sendProblem}); the slice will not be retried.{EvidenceSuffix(refusedKept)}", ct);
            return;
        }
        Program.Log(sent
            ? $"[slice] Job {job.SliceJobId}: plate validated and reported ({bytes.Length} bytes, {fileName}{(thumbnailBase64 is not null ? ", thumbnail included" : "")})."
            : $"[slice] Job {job.SliceJobId}: plate validated but the report did not reach the dashboard ({sendProblem}); the slice job stays pending and will be retried (the slicer will run again).");
        CleanupDir(workDir);
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B4): OrcaSlicer
    /// issue #13807 — a 10 °C temperature drop after a tower
    /// tool change, still open — affects X2D jobs sliced by
    /// the bridge's Orca path. Recorded in the slice report
    /// when the target is an X2D, so the operator sees it on
    /// the slice; Bambu Studio is the recommended slicer for
    /// the X2D.</summary>
    private static string OrcaCaveat(SliceJob job)
    {
        if (!string.Equals((job.Slicer ?? "").Trim(), "orcaslicer", StringComparison.OrdinalIgnoreCase))
            return "";
        if (!IsX2DTarget(job.TargetModel))
            return "";
        return " Note: sliced with OrcaSlicer — upstream issue #13807 (10 °C temp drop after tower tool change on X2D) may apply; Bambu Studio is the recommended slicer for the X2D.";
    }

    /// <summary>DASHBOARD THUMBNAIL NOTE (2026.1213.1030-
    /// preview-thumb-sku-lookup): the thumbnail reported
    /// with a slice is rendered in the slice's DECLARED
    /// filament colour (live Dec 13: green #00AE42) — a
    /// slice carries no job colour, so it cannot be
    /// recoloured here. At dispatch the bridge recolours
    /// the PRINTER preview (plate_1.png / embedded
    /// thumbnail + filament_colour) to the job colour;
    /// the dashboard thumbnail stays declared-colour. Say
    /// so on the slice report (existing free-text reason,
    /// no new wire field) so a green dashboard thumbnail
    /// on a black job reads as explained, not as a wrong
    /// print. Empty when no thumbnail rides the report.</summary>
    internal static string DashboardThumbnailNote(string? thumbnailBase64, string? declaredColor)
    {
        if (string.IsNullOrEmpty(thumbnailBase64))
            return "";
        var declared = string.IsNullOrWhiteSpace(declaredColor) ? "" : $" ({declaredColor.Trim()})";
        return $" Dashboard thumbnail shows the slice's declared filament colour{declared}; " +
            "at dispatch the printer preview (plate PNG/thumbnail + filament_colour) is recoloured to the job colour, the dashboard thumbnail is not.";
    }

    private static bool IsX2DTarget(string? targetModel)
    {
        var s = (targetModel ?? "").Trim().ToLowerInvariant();
        var kept = new StringBuilder();
        foreach (var c in s)
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                kept.Append(c);
        return kept.ToString().Contains("x2d", StringComparison.Ordinal);
    }

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): a
    /// slice is a U1 target when its model name carries
    /// "u1" (same normalization as IsX2DTarget). The
    /// engine applies the U1 zero-temperature plate fill
    /// for such jobs; the slicer being snapmaker-orca is
    /// checked by the caller alongside this.</summary>
    private static bool IsU1Target(string? targetModel)
    {
        var s = (targetModel ?? "").Trim().ToLowerInvariant();
        var kept = new StringBuilder();
        foreach (var c in s)
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                kept.Append(c);
        return kept.ToString().Contains("u1", StringComparison.Ordinal);
    }

    /// <summary>Byte-level G-code verification, mirroring
    /// the dashboard's sliced-file rule: plain text with
    /// real G/M/T command lines, never a ZIP, never binary
    /// junk. Returns null when the file passes, else the
    /// failure reason. This does NOT prove the bed size
    /// or start G-code match the target printer — an
    /// unresolved preset can still slice "successfully"
    /// onto a generic bed, which is why the pilot
    /// checklist verifies the header by eye on the first
    /// slice per printer.</summary>
    private static string? VerifyGcode(string path)
        => SliceEngine.VerifyGcode(path);

    /// <summary>Library-file input kind for a slice job
    /// (2026.1112.2144): the dashboard library (0181)
    /// accepts STL files as well as 3MF.</summary>
    private enum SliceInputKind { ThreeMf, Stl }

    /// <summary>Detect a downloaded library file's type
    /// from its bytes — 3MF is a ZIP (PK magic); STL is
    /// ASCII ("solid" header) or binary (file size ==
    /// 84 + 50 * triangle count, the count read
    /// little-endian at offset 80). Returns null when
    /// the file is neither. A binary STL whose 80-byte
    /// header happens to start with "solid" is still an
    /// STL either way, so checking the ASCII header
    /// first is harmless.</summary>
    private static SliceInputKind? DetectSliceInputKind(string path)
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
                    return SliceInputKind.ThreeMf;
                if (read >= 5
                    && (head[0] == (byte)'s' || head[0] == (byte)'S')
                    && (head[1] == (byte)'o' || head[1] == (byte)'O')
                    && (head[2] == (byte)'l' || head[2] == (byte)'L')
                    && (head[3] == (byte)'i' || head[3] == (byte)'I')
                    && (head[4] == (byte)'d' || head[4] == (byte)'D'))
                    return SliceInputKind.Stl;
            }
            if (info.Length >= 84)
            {
                uint count = (uint)(head[80] | (head[81] << 8) | (head[82] << 16) | (head[83] << 24));
                if (info.Length == 84L + 50L * count)
                    return SliceInputKind.Stl;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Convert a 3MF model to STL with the bundled
    /// Python script (tools\3mf-to-stl.py, trimesh) — the
    /// Snapmaker Orca slice path, and the slice-quantity
    /// path (2026.1123.1763: --load-assemble-list takes
    /// STL paths only). Returns (ok, reason); a failure
    /// means the slice must not start.</summary>

    /// <summary>Move a failed slice's work folder out of
    /// temp into failed-slices under the app dir, stamped
    /// with the job id and the local date+time (YYYYMMDD-
    /// HHMM, the same date+time rule as log archives) so
    /// one failure never overwrites another. The folder
    /// keeps the downloaded input, the slicer's slice.log
    /// (when it writes one) and any partial output.
    /// Returns the retained folder name, or null when the
    /// move failed — then the folder is deleted instead so
    /// temp does not fill up, and the caller says so.</summary>
    private static string? RetainFailedSliceDir(string workDir, string jobId)
    {
        // Job ids come from the dashboard ("slice_<n>_<n>")
        // but never trust a name that ends up in a path.
        var safeId = string.Concat(jobId.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        if (string.IsNullOrWhiteSpace(safeId)) safeId = "unknown";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        // FARM REWRITE (2026.1117.2136, B5): retained-folder
        // names are hyphenated too.
        var name = $"slice-{FileNames.Hyphenate(safeId)}-FAILED-{stamp}";
        var retainedRoot = Path.Combine(Config.AppDir, "failed-slices");
        try
        {
            Directory.CreateDirectory(retainedRoot);
            var dest = Path.Combine(retainedRoot, name);
            // Two failures in the same minute must not
            // collide: suffix until the name is free.
            var n = 2;
            while (Directory.Exists(dest))
            {
                dest = Path.Combine(retainedRoot, $"{name}-{n}");
                n++;
            }
            Directory.Move(workDir, dest);
            var kept = Path.GetFileName(dest);
            Program.Log($"[slice] Job {jobId}: failed slice kept in failed-slices\\{kept} (input, slice log and any partial output).");
            return kept;
        }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {jobId}: could not retain the failed slice folder ({ex.Message}); deleting it instead.");
            CleanupDir(workDir);
            return null;
        }
    }

    /// <summary>Dashboard-facing suffix naming where the
    /// failed slice's evidence was kept ("" when it could
    /// not be retained).</summary>
    private static string EvidenceSuffix(string? kept)
        => kept is null ? "" : $" Evidence kept in failed-slices\\{kept} on the shop PC.";
    private static void LogSlicerOutputTail(string jobId, string stdout, string stderr)
        => SliceEngine.LogSlicerOutputTail(jobId, stdout, stderr);

    private static void CleanupDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}
