// C3D Print Bridge — shared slice execution core
// (2026.1128.1774-bridge-slice-service).
//
// Extracted from SlicePoller, verbatim where it matters:
// the CLI arguments, the process start, the timeout, the
// output verification (G-code / plate / quantity / target
// tool). Used by BOTH the dashboard poller and the new HTTP
// slice service, so the two can never disagree about what a
// slice is. The engine never reports to the dashboard and
// never downloads — the caller owns the input and the
// report.
//
// The poller runs slices across ticks (start now, check
// later), so the engine splits the same way: Start() launches
// the slicer and returns a RunningSlice; TryComplete() is
// the non-blocking per-tick check (timeout kill, exit-code
// handling, verification). RunAsync() is the convenience
// wrapper for the service's worker loop.
//
// Retry ladder (analysis §2.8): invocation hygiene
// (--skip-modified-gcodes on the Orca-family CLIs, per-job
// HOME/TMPDIR/TEMP/TMP, timeout, slicer log kept) and the
// out-of-range clamp (one retry: a setting the slicer
// reports "not in range [lo, hi]" is clamped to the nearest
// bound in the job's process-settings copy and the slice
// re-runs once). The U1 zero-temperature fill (analysis
// §2.7) runs on the job-local process-preset copy before
// the first attempt.

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace C3DBridge;

public static class SliceEngine
{
    /// <summary>PARALLEL SLICING (Bridge V2a, §F.32):
    /// at most TWO slices at a time across BOTH front-ends
    /// (the recorded bound). The poller and the service
    /// each WaitAsync(0) — a busy gate means "wait for the
    /// next poll / stay queued", never a block. Two is the
    /// bound because a slice is CPU-heavy: more would
    /// starve a running print and the poll loop. Each
    /// slicer process also runs at BelowNormal priority
    /// (see LowerSlicerPriority) for the same reason.</summary>
    public static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>PARALLEL SLICING (V2a, §F.32): a slicer
    /// runs at BelowNormal priority on Windows, so two
    /// concurrent slices never starve a running print or
    /// the poll loop. Best effort — a failure to lower
    /// the priority is logged, never fatal.</summary>
    private static void LowerSlicerPriority(Process proc, string jobLabel)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {jobLabel}: could not lower the slicer priority ({ex.Message}); slicing at normal priority.");
        }
    }

    /// <summary>Everything the engine needs. TargetTool is
    /// the EFFECTIVE tool (already resolved: 0 unless the
    /// slicer is snapmaker-orca — see EffectiveTargetTool).
    /// FilamentPresetPaths is the per-filament preset list
    /// in order; FilamentIds is the optional 1-based mapping
    /// the CLI takes ("2", "1,2"). ExpertSettings are the
    /// validated x_ params (unknown keys already dropped).
    /// JobLabel is the id used in log lines. ArrangeCopies
    /// is how many copies the assemble list arranges:
    /// the full Quantity, except when a plate is sliced
    /// as-is (2026.1204.1796 — the plate already carries
    /// the requested instances), where it is 1. 0 means
    /// "unset": the full Quantity. VerifyOutputAsync still
    /// checks the sliced instance count against Quantity,
    /// never against ArrangeCopies. ArrangeMinXMm is the
    /// aux-reach constraint (2026.1204.1798-aux-reach):
    /// the dashboard's arrange_min_x_mm, clamped UP to
    /// the 21.0 mm gate by AuxReach.EffectiveArrangeMinX —
    /// null = no constraint (today's behavior, unshifted);
    /// set = the printer preset is copied with its
    /// printable_area shifted so the arranger places every
    /// copy at or right of it, and the output is re-
    /// verified against the same constraint before the
    /// slice is reported back.</summary>
    public sealed record SliceRequest(
        string InputPath,
        string Slicer,
        string ExePath,
        string PrinterPresetPath,
        string ProcessPresetPath,
        IReadOnlyList<string> FilamentPresetPaths,
        string? FilamentIds,
        int Plate,
        int Quantity,
        int TargetTool,
        string WorkDir,
        string OutDir,
        TimeSpan Timeout,
        bool IsU1Target,
        IReadOnlyDictionary<string, string>? ExpertSettings,
        string JobLabel,
        int ArrangeCopies = 0,
        double? ArrangeMinXMm = null,
        // 2026.1212.2136: printer model for the fallback
        // printable area when the preset has none; alternate
        // slicer for the one crash retry (different slicer if
        // available); ForceAssembleArrange = the empty-plate
        // retry's assemble-list need_arrange for a single STL.
        string? TargetModel = null,
        string? AlternateSlicer = null,
        string? AlternateExePath = null,
        bool ForceAssembleArrange = false,
        string? BuildPlateType = null);

    /// <summary>The assemble-list copy count for a request:
    /// ArrangeCopies when set (clamped to 1..Quantity),
    /// else the full Quantity.</summary>
    internal static int ArrangeCopiesFor(SliceRequest req)
    {
        var qty = SliceQuantity.NormalizeQuantity(req.Quantity);
        if (req.ArrangeCopies <= 0)
            return qty;
        return Math.Clamp(req.ArrangeCopies, 1, qty);
    }

    /// <summary>The result of a finished slice. GcodePath is
    /// set for plain-G-code slicers, PlatePath for Bambu
    /// Studio's real .gcode.3mf plate. ErrorKind is "bed"
    /// (plate empty / nothing fits), "fit" (overflow /
    /// partially outside the printable area), or "error"
    /// (anything else) when Ok is false.</summary>
    public sealed record SliceOutcome(
        bool Ok,
        string? Error,
        string? ErrorKind,
        int ExitCode,
        string? GcodePath,
        string? PlatePath,
        string StdOutTail,
        string StdErrTail,
        bool PlateTempFilled,
        string PlateTempNote,
        string? LogPath,
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B1):
        // named failure code (contract §E.2), slicer name,
        // slicer result.json message verbatim, quarantine flag.
        string? ErrorCode = null,
        string? SlicerName = null,
        string? ResultMessage = null,
        bool Quarantined = false);

    /// <summary>A slice in flight. Mutable: a retry replaces
    /// Process / StdOutTask / StdErrTask / StartedAt and
    /// bumps Attempt.</summary>
    public sealed class RunningSlice
    {
        public required SliceRequest Request { get; set; }
        public required Process Process { get; set; }
        public required string WorkDir { get; init; }
        public required string OutDir { get; init; }
        public required DateTime StartedAt { get; set; }
        public required Task<string> StdOutTask { get; set; }
        public required Task<string> StdErrTask { get; set; }
        public required string ProcessPresetCopyPath { get; init; }
        public string? AssembleListPath { get; set; }
        public string? LogPath { get; init; }
        public int Attempt { get; set; } = 1;
        /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
        /// B2): whether the one fresh-dir retry (access-violation
        /// crash or no-output slicer fault) has already been used
        /// on this slice — it is available once per slice
        /// regardless of a prior clamp retry, and never twice.</summary>
        public bool FreshRetryUsed { get; set; }
        /// <summary>2026.1212.2136: the one empty-plate retry
        /// (forced arrange/centre + assemble-list need_arrange
        /// for STL) has been used — a second empty plate fails
        /// terminally with exact bounds, never loops.</summary>
        public bool EmptyPlateRetryUsed { get; set; }
        /// <summary>Whether the U1 zero-temperature fill ran
        /// on the process-preset copy, and its note.</summary>
        public bool PlateTempFilled { get; set; }
        public string PlateTempNote { get; set; } = "";
        /// <summary>Expert-setting keys dropped as unknown
        /// against the flattened process preset.</summary>
        public List<string> XDropped { get; set; } = new();
    }

    /// <summary>True only while slicer process actually alive.
    /// Exited/disposed process = not slicing, whatever stale
    /// job record says (idle-process stale gate).</summary>
    public static bool IsAlive(RunningSlice run)
    { try { return !run.Process.HasExited; } catch { return false; } }

    // ---- Shared rules (moved from SlicePoller, verbatim) ----

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771): the tool
    /// a slice job actually slices for. Only snapmaker-orca
    /// honors target_tool — Bambu plates carry their own
    /// filament map. Any other slicer slices for T0 exactly
    /// as before. One rule, used by the invocation and the
    /// output verification alike.
    /// CONVINCE MODE (2026.1129.1779-slice-config-complete,
    /// Marlena Nov 4 + Nov 8, confirmed Nov 29): for the X2D
    /// the slice must use convince mode — the slicer does NOT
    /// force one head or another, but picks the head
    /// automatically based on the colors loaded. This rule IS
    /// the convince mode for the slice service: a dashboard
    /// target_tool is zeroed for Bambu here (and in
    /// SlicePoller, which shares it), so the Bambu CLI loads
    /// the filament presets in order and decides the
    /// filament_map itself — no --load-filament-ids forcing
    /// from a target tool ever reaches a Bambu invocation.
    /// FilamentIds, when the dashboard supplies it, only pins
    /// OBJECTS to filament slots; the slot-to-nozzle mapping
    /// stays the slicer's own auto choice. The dispatch remap
    /// (to the main nozzle) is what guarantees the model goes
    /// to the fed head — separate from, and consistent with,
    /// the slice-time auto mapping.</summary>
    public static int EffectiveTargetTool(string? slicer, int targetTool) =>
        string.Equals((slicer ?? "").Trim(), "snapmaker-orca", StringComparison.OrdinalIgnoreCase) ? targetTool : 0;

    /// <summary>Verify a sliced G-code file declares the tool
    /// the caller asked for. Returns the failure reason, or
    /// null when the file proves it is for the right head. A
    /// file that declares a DIFFERENT tool fails — the slicer
    /// invocation is not proof. A file that declares NO tool
    /// fails too: an unverifiable slice is not a proven
    /// T&lt;n&gt; slice. A file that cannot be read at all fails
    /// with its parse error.</summary>
    public static string? TargetToolMismatchReason(GcodeDeclaration decl, int targetTool)
    {
        if (!decl.ParseOk)
            return $"Sliced output could not be read to verify its tool ({decl.ParseError}); the slice is not proven to be for T{targetTool}.";
        var idx = GcodeFileParser.ToolToIndex(decl.FirstTool);
        if (idx is null)
            return $"Sliced output declares no tool, but the dashboard asked for T{targetTool} — the slice cannot be proven to be for the right head.";
        if (idx.Value != targetTool)
            return $"Sliced output declares tool T{idx.Value}, but the dashboard asked for T{targetTool} — the slice is for the wrong head.";
        return null;
    }

    /// <summary>U1 TOOL ASSIGNMENT (2026.1125.1765): build
    /// the filament arguments. A single filament with a
    /// target tool &gt; 0 loads that one preset (targetTool +
    /// 1) times and maps the object to the last position
    /// with --load-filament-ids (proven on real slices:
    /// ids "2" + white;black declares T1; ids "3" +
    /// white;white;black declares T2). A multi-filament job
    /// loads its presets in order and maps with the
    /// caller's filament_ids when supplied. Target 0 returns
    /// the plain single-list argument and no ids flag.
    /// --load-filament-ids is NOT used with
    /// --load-assemble-list (the two together exit -2,
    /// proven) — the quantity path carries the assignment in
    /// the assemble list instead.</summary>
    public static (string FilamentArg, string? FilamentIdsArg) BuildToolFilamentArgs(
        IReadOnlyList<string> filamentJsons, int targetTool, string? filamentIds = null)
    {
        if (filamentJsons.Count == 0)
            return ("", null);
        if (targetTool > 0 && filamentJsons.Count == 1)
        {
            var repeated = string.Join(";", Enumerable.Repeat(filamentJsons[0], targetTool + 1));
            return ($"--load-filaments \"{repeated}\"", $"--load-filament-ids \"{targetTool + 1}\"");
        }
        var joined = string.Join(";", filamentJsons);
        var ids = string.IsNullOrWhiteSpace(filamentIds) ? null : $"--load-filament-ids \"{filamentIds.Trim()}\"";
        return ($"--load-filaments \"{joined}\"", ids);
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B4): Bambu
    /// Studio treats --export-3mf as a filename relative to
    /// --outputdir. Passing an absolute path makes it join
    /// the two into an invalid doubled path and the export
    /// fails with exit code -13. Pass just the filename.</summary>
    public static string BambuExport3mfArg(int plate)
    {
        var exportPlate = plate <= 0 ? 1 : plate;
        return $" --export-3mf \"plate{exportPlate}.gcode.3mf\"";
    }

    /// <summary>Byte-level G-code verification, mirroring the
    /// dashboard's sliced-file rule: plain text with real
    /// G/M/T command lines, never a ZIP, never binary junk.
    /// Returns null when the file passes, else the failure
    /// reason. This does NOT prove the bed size or start
    /// G-code match the target printer.</summary>
    public static string? VerifyGcode(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 1024) return "file is suspiciously small (< 1 KB).";
            using var fs = File.OpenRead(path);
            var head = new byte[Math.Min(65536, (int)info.Length)];
            var read = fs.Read(head, 0, head.Length);
            if (read >= 2 && head[0] == (byte)'P' && head[1] == (byte)'K')
                return "file is a ZIP archive, not G-code.";
            var text = Encoding.UTF8.GetString(head, 0, read);
            if (text.Contains('\0')) return "file contains NUL bytes; not plain G-code text.";
            var commands = 0;
            foreach (var line in text.Split('\n'))
            {
                var t = line.TrimStart();
                if (t.Length >= 2 && (t[0] == 'G' || t[0] == 'M' || t[0] == 'T') && char.IsDigit(t[1]))
                    commands++;
                if (commands >= 5) break;
            }
            if (commands < 5) return "fewer than 5 G/M/T command lines in the file head; not recognizable G-code.";
            return null;
        }
        catch (Exception ex)
        {
            return $"could not be read ({ex.Message}).";
        }
    }

    /// <summary>Log the tail of the slicer's combined
    /// stdout/stderr (last 30 non-blank lines, stderr
    /// first, each line truncated) so the slicer's own
    /// error text survives in bridge.log when it exits
    /// non-zero or is killed. A slicer that printed
    /// nothing says so in one line.</summary>
    public static void LogSlicerOutputTail(string jobLabel, string stdout, string stderr)
    {
        var tail = new Queue<string>();
        void AddLines(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.Length > 300) line = line[..300] + "…";
                tail.Enqueue(line);
                while (tail.Count > 30) tail.Dequeue();
            }
        }
        AddLines(stderr);
        AddLines(stdout);
        if (tail.Count == 0)
        {
            Program.Log($"[slice] Job {jobLabel}: slicer printed nothing to stdout/stderr.");
            return;
        }
        Program.Log($"[slice] Job {jobLabel}: slicer output (last {tail.Count} lines):");
        foreach (var line in tail)
            Program.Log($"[slice] Job {jobLabel} slicer: {line}");
    }

    // 2026.1213.1410-slice-crash-idle-paused-fix: isolate
    // APPDATA/LOCALAPPDATA per job. HOME/TMP were isolated
    // but Windows slicers keep profile/lock state under
    // APPDATA — two concurrent Bambu Studio slices shared
    // one profile and both crashed 0xC0000005 same minute.
    internal static void ApplySliceEnvironment(ProcessStartInfo start, string workDir)
    {
        try { Directory.CreateDirectory(Path.Combine(workDir, "appdata")); Directory.CreateDirectory(Path.Combine(workDir, "localappdata")); } catch { }
        start.Environment["HOME"] = workDir;
        start.Environment["TMPDIR"] = workDir;
        start.Environment["TEMP"] = workDir;
        start.Environment["TMP"] = workDir;
        start.Environment["APPDATA"] = Path.Combine(workDir, "appdata");
        start.Environment["LOCALAPPDATA"] = Path.Combine(workDir, "localappdata");
    }

    // ---- Argument building ----

    /// <summary>Build the slicer command line for a request,
    /// given the job-local process-preset copy and the
    /// assemble-list path (quantity &gt; 1 only). The poller's
    /// invocation, moved verbatim, plus the invocation
    /// hygiene from analysis §2.8: --skip-modified-gcodes on
    /// the Orca-family CLIs (foreign custom G-code stays out
    /// of the print while the file's own pauses/color
    /// changes survive). Bambu Studio is excluded from that
    /// flag — its CLI already rejects --export-statistics
    /// and --logfile, and its flag set is verified
    /// separately. --export-statistics and --logfile stay
    /// OrcaSlicer-only (Snapmaker Orca and Bambu Studio
    /// reject them, proven Nov 8, 2026).</summary>
    public static string BuildArguments(SliceRequest req, string processPresetCopyPath, string? assembleListPath)
    {
        var (filamentArg, filamentIdsArg) = BuildToolFilamentArgs(req.FilamentPresetPaths, req.TargetTool, req.FilamentIds);
        var arrange = ArrangeCopiesFor(req);
        var args = (arrange > 1 || req.ForceAssembleArrange) && assembleListPath is not null
            ? $"--load-assemble-list \"{assembleListPath}\" --load-settings \"{req.PrinterPresetPath};{processPresetCopyPath}\" " +
              $"{filamentArg} --slice {req.Plate} " +
              $"--outputdir \"{req.OutDir}\""
            : $"\"{req.InputPath}\" --load-settings \"{req.PrinterPresetPath};{processPresetCopyPath}\" " +
              $"{filamentArg}{(filamentIdsArg is not null ? $" {filamentIdsArg}" : "")} --slice {req.Plate} " +
              $"--outputdir \"{req.OutDir}\"";
        var slicer = (req.Slicer ?? "").Trim().ToLowerInvariant();
        if (slicer is "orcaslicer" or "snapmaker-orca")
            args += " --skip-modified-gcodes";
        if (slicer == "orcaslicer")
            args += $" --export-statistics --logfile \"{Path.Combine(req.WorkDir, "slice.log")}\"";
        if (slicer == "bambu-studio")
            args += BambuExport3mfArg(req.Plate);
        return args;
    }

    // ---- Process-preset copy ----

    /// <summary>Prepare the job-local process-preset copy:
    /// copy the shared preset into the work dir, apply the
    /// U1 zero-temperature fill when this is a U1 target,
    /// and apply the validated expert settings. Returns
    /// (CopyPath, PlateTempFilled, PlateTempNote, XDropped,
    /// Error). Error is set when the copy itself fails —
    /// then the slice must not start.</summary>
    public static (string? CopyPath, bool PlateTempFilled, string PlateTempNote, List<string> XDropped, string? Error)
        PrepareProcessPreset(SliceRequest req)
    {
        var copyPath = Path.Combine(req.WorkDir, "process.json");
        try
        {
            Directory.CreateDirectory(req.WorkDir);
            Directory.CreateDirectory(req.OutDir);
            File.Copy(req.ProcessPresetPath, copyPath, overwrite: true);
        }
        catch (Exception ex)
        {
            return (null, false, "", new List<string>(), $"Could not copy the process preset for slicing: {ex.Message}");
        }
        var filled = false;
        var note = "";
        if (req.IsU1Target)
        {
            var (wasFilled, fillNote) = SlicerProfiles.ApplyU1PlateTempFill(copyPath);
            filled = wasFilled;
            note = fillNote;
        }
        var dropped = new List<string>();
        if (req.ExpertSettings is { Count: > 0 })
        {
            try
            {
                var flat = SlicerProfiles.FlattenPreset(req.ProcessPresetPath);
                var (applied, wasDropped) = SlicerProfiles.ValidateExpertSettings(flat, req.ExpertSettings);
                dropped = wasDropped;
                if (applied.Count > 0)
                {
                    var text = File.ReadAllText(copyPath);
                    var obj = System.Text.Json.Nodes.JsonNode.Parse(text)?.AsObject();
                    if (obj is not null)
                    {
                        SlicerProfiles.ApplyExpertSettings(obj, applied);
                        File.WriteAllText(copyPath, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    }
                }
            }
            catch (Exception ex)
            {
                // Expert settings are best-effort: a preset
                // that cannot be edited slices as-is, and the
                // note says so. The slice itself never fails
                // on an expert-settings edit.
                note = AppendNote(note, $"expert settings could not be applied ({ex.Message}); slicing with the preset as-is.");
                dropped = req.ExpertSettings.Keys.ToList();
            }
        }
        // Scarf seam default (2026.1214.0427-scarf-seam-default):
        // Contour and Hole, start 30%, steps 40, length 2mm on
        // every slice; explicit expert seam keys win per key.
        try {
            var txt0 = File.ReadAllText(copyPath);
            var fileDesign = SliceProfiles.FileDesignSettings(req.InputPath);
            var scarfed = ScarfSeam.ApplyToPresetJson(txt0, req.ExpertSettings, fileDesign);
            if (scarfed != txt0) File.WriteAllText(copyPath, scarfed);
        } catch { /* slicer/output verify remains arbiter */ }
        // Slice profiles, all filament types
        // (2026.1214.0441-all-filament-slice-profiles):
        // material-aware support gap/interface + outer-wall cap
        // from the job's filament presets; functional 5 walls +
        // gyroid when selected. File design / expert win per key.
        try {
            var materials = req.FilamentPresetPaths
                .Select(f => SliceProfiles.ClassifyFilament(f, null, req.ExpertSettings)).ToList();
            var functional = SliceProfiles.WantsFunctional(req.ProcessPresetPath, req.ExpertSettings);
            var txt1 = File.ReadAllText(copyPath);
            var profiled = SliceProfiles.ApplyToProcessPresetJson(txt1, functional, materials, req.ExpertSettings,
                SliceProfiles.FileDesignSettings(req.InputPath));
            if (profiled != txt1) File.WriteAllText(copyPath, profiled);
        } catch { /* slicer/output verify remains arbiter */ }
        // Build plate + U1 thumbnails authoritative LAST:
        // source curr_bed_type never wins over configured.
        try {
            var txt = File.ReadAllText(copyPath);
            var rewritten = BuildPlate.ApplyToPresetJson(txt, req.BuildPlateType, req.IsU1Target);
            if (rewritten != txt) File.WriteAllText(copyPath, rewritten);
        } catch { /* slicer/output verify remains arbiter */ }
        return (copyPath, filled, note, dropped, null);
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): copy
    /// the printer preset to WorkDir/printer.json with its
    /// printable_area shifted so its left edge is minXmm
    /// (AuxReach.ShiftPrintableArea — the slicer's arrange
    /// origin moves +X, proven on real OrcaSlicer slices).
    /// Returns (CopyPath, Error); Error is set when the
    /// preset cannot be read, shifted, or written — then
    /// the slice must not start unshifted.</summary>
    private static (string? CopyPath, string? Error) ShiftPrinterPreset(SliceRequest req, double minXmm,
        string? presetPathOverride = null)
    {
        var copyPath = Path.Combine(req.WorkDir, "printer.json");
        try
        {
            Directory.CreateDirectory(req.WorkDir);
            var presetJson = File.ReadAllText(presetPathOverride ?? req.PrinterPresetPath);
            var (shifted, shiftError) = AuxReach.ShiftPrintableArea(presetJson, minXmm);
            if (shiftError is not null || shifted is null)
                return (null, $"Could not shift the printer preset into the aux-reachable area: {shiftError}");
            File.WriteAllText(copyPath, shifted);
            return (copyPath, null);
        }
        catch (Exception ex)
        {
            return (null, $"Could not shift the printer preset into the aux-reachable area: {ex.Message}");
        }
    }

    private static string AppendNote(string note, string extra)
        => string.IsNullOrWhiteSpace(note) ? extra : note + " " + extra;

    // ---- Start / finish ----

    /// <summary>Launch the slicer for a request. Prepares
    /// the process-preset copy and the assemble list, builds
    /// the arguments, and starts the process with stdout /
    /// stderr captured. Returns (Run, Error). Error is set
    /// when the slice cannot start (preset copy failed,
    /// assemble list failed, process would not start) —
    /// then nothing was launched.</summary>
    public static (RunningSlice? Run, string? Error) Start(SliceRequest req)
    {
        var (copyPath, filled, note, dropped, prepError) = PrepareProcessPreset(req);
        if (prepError is not null || copyPath is null)
            return (null, prepError ?? "Process preset copy failed.");
        string? assembleListPath = null;
        var arrange = ArrangeCopiesFor(req);
        if (arrange > 1)
        {
            assembleListPath = Path.Combine(req.WorkDir, "assemble.json");
            try
            {
                File.WriteAllText(assembleListPath,
                    SliceQuantity.BuildAssembleList(req.InputPath, arrange, req.Plate, req.TargetTool + 1));
            }
            catch (Exception ex)
            {
                return (null, $"Could not write the copy-arrangement file: {ex.Message}");
            }
        }
        // AUX-REACH (2026.1204.1798-aux-reach): when the
        // request carries an arrange_min_x_mm constraint,
        // the printer preset is copied with its
        // printable_area shifted so the arranger places
        // every copy at or right of the effective minimum
        // (the requested value clamped UP to the 21.0 mm
        // gate — a dashboard value below the gate would
        // arrange a plate the pre-send gate then refuses).
        // The shifted copy (WorkDir/printer.json) is the
        // preset the slicer sees, on this attempt AND on
        // the retry (the RunningSlice carries the shifted
        // request). A shift that cannot be applied fails
        // the slice honestly here, before the slicer ever
        // runs — never silently unshifted.
        var effectiveReq = req;
        // AUTO-ARRANGE (2026.1211.2016-auto-arrange-plate):
        // a single-plate slice whose objects sit off the bed
        // (centred at 0,0 is the common case) is translated
        // onto the bed by the software before the slicer
        // runs — the CLI never arranges a placed project
        // itself, which is why these plates read empty.
        // Multi-copy jobs skip this: the assemble-list
        // arranger already places their copies.
        if (arrange <= 1)
        {
            // Detailed form: a missing preset falls back to a
            // model/default printable area with the reason
            // logged (never a silent skip), and an arrange that
            // still verifies off-plate fails HERE with exact
            // bounds instead of slicing into an empty plate.
            var arranged = AutoArrange.TryArrangeDetailed(
                req.InputPath, req.WorkDir, req.Plate, req.PrinterPresetPath, req.ArrangeMinXMm,
                printerModel: req.TargetModel, isU1: req.IsU1Target);
            if (arranged.Note is not null)
                Program.Log($"[slice] Job {req.JobLabel}: {arranged.Note}.");
            if (arranged.FatalReason is not null)
                return (null, arranged.FatalCode is not null
                    ? $"{arranged.FatalCode}: {arranged.FatalReason}"
                    : arranged.FatalReason);
            if (!string.Equals(arranged.Path, req.InputPath, StringComparison.Ordinal))
                effectiveReq = effectiveReq with { InputPath = arranged.Path };
        }
        else if (string.Equals(Path.GetExtension(req.InputPath), ".stl", StringComparison.OrdinalIgnoreCase))
        {
            // Multi-copy: the assemble-list arranger places the
            // copies, but a single copy larger than the target
            // bed can never arrange — refuse here with the
            // exact scale/shift detail instead of the slicer's
            // bare "arrange failed". Rotation is the
            // arranger's to try, so either orientation fitting
            // proceeds.
            string? presetText = null;
            try { if (File.Exists(req.PrinterPresetPath)) presetText = File.ReadAllText(req.PrinterPresetPath); }
            catch { /* fallback area below */ }
            var (area, areaSource, _) = AutoArrange.ResolvePrintableArea(
                presetText, req.TargetModel, req.PrinterPresetPath, req.IsU1Target);
            var gate = AuxReach.EffectiveArrangeMinX(req.ArrangeMinXMm);
            if (gate.HasValue && gate.Value > area.MinX)
                area = (gate.Value, area.MaxX, area.MinY, area.MaxY);
            var bounds = AutoArrange.TryGetBounds(req.InputPath, req.Plate);
            if (bounds is not null)
            {
                var w = bounds.Value.MaxX - bounds.Value.MinX;
                var d = bounds.Value.MaxY - bounds.Value.MinY;
                var bedW = area.MaxX - area.MinX;
                var bedD = area.MaxY - area.MinY;
                var fits = (w <= bedW + 0.5 && d <= bedD + 0.5)
                           || (d <= bedW + 0.5 && w <= bedD + 0.5);
                if (!fits)
                    return (null, $"{CodePlateTooBig}: one copy cannot be arranged onto the target bed: " +
                        AutoArrange.TooBigDetail(w, d, area, areaSource));
            }
        }
        // PLATE RESIZED TO TARGET MODEL (Marlena, Dec 12
        // 22:40): a printer preset whose printable_area
        // mismatches the target model bed (P2S/X2D 256x256,
        // U1 270x270) is copied job-locally with the area
        // resized to that bed, so the slicer slices on the
        // printer's own model — not the source plate's size,
        // and not a smaller preset's. Other preset keys are
        // untouched; the presets folder file is never edited.
        {
            string? presetText = null;
            try { if (File.Exists(req.PrinterPresetPath)) presetText = File.ReadAllText(req.PrinterPresetPath); }
            catch { /* unreadable preset: slicer remains arbiter */ }
            var resize = AutoArrange.PresetResizeNeeded(presetText, req.TargetModel, req.IsU1Target);
            if (resize is not null && presetText is not null)
            {
                var resizedJson = AutoArrange.ResizePrintableArea(presetText, resize.Value.W, resize.Value.D);
                if (resizedJson is not null)
                {
                    try
                    {
                        Directory.CreateDirectory(req.WorkDir);
                        var resizedPath = Path.Combine(req.WorkDir, "printer-target.json");
                        File.WriteAllText(resizedPath, resizedJson);
                        effectiveReq = effectiveReq with { PrinterPresetPath = resizedPath };
                        Program.Log($"[slice] Job {req.JobLabel}: {resize.Value.Note}.");
                    }
                    catch (Exception ex)
                    {
                        return (null, $"Could not write the target-model printer preset copy: {ex.Message}");
                    }
                }
            }
        }
        var arrangeMinX = AuxReach.EffectiveArrangeMinX(req.ArrangeMinXMm);
        if (arrangeMinX.HasValue)
        {
            if (req.ArrangeMinXMm.HasValue && req.ArrangeMinXMm.Value < arrangeMinX.Value)
                Program.Log($"[slice] Job {req.JobLabel}: arrange_min_x_mm {req.ArrangeMinXMm.Value} mm is below the aux-reach gate — clamped up to {arrangeMinX.Value} mm.");
            var (shiftedPath, shiftError) = ShiftPrinterPreset(req, arrangeMinX.Value, effectiveReq.PrinterPresetPath);
            if (shiftError is not null || shiftedPath is null)
                return (null, shiftError ?? "Could not shift the printer preset into the aux-reachable area.");
            effectiveReq = effectiveReq with { PrinterPresetPath = shiftedPath };
            Program.Log($"[slice] Job {req.JobLabel}: aux-reach constraint — arrange min X {arrangeMinX.Value} mm (printer preset shifted to the aux-reachable area).");
        }
        if (BuildPlate.Normalize(req.BuildPlateType).Length > 0)
        {
            try {
                var ptxt = File.ReadAllText(effectiveReq.PrinterPresetPath);
                var prw = BuildPlate.ApplyToPresetJson(ptxt, req.BuildPlateType, false);
                if (prw != ptxt) {
                    var pp = Path.Combine(req.WorkDir, "printer-buildplate.json");
                    File.WriteAllText(pp, prw);
                    effectiveReq = effectiveReq with { PrinterPresetPath = pp };
                }
            } catch { /* process preset already carries it */ }
        }
        // Material-aware filament tuning in job-local copies
        // (nozzle bump/clamp, volumetric cap, TPU retraction).
        try {
            var (filamentPaths, anyTuned) = SliceProfiles.PrepareFilamentPresets(
                effectiveReq.FilamentPresetPaths, req.WorkDir, req.ExpertSettings,
                SliceProfiles.FileDesignSettings(req.InputPath));
            if (anyTuned) effectiveReq = effectiveReq with { FilamentPresetPaths = filamentPaths };
        } catch { /* original filament presets slice as-is */ }
        var args = BuildArguments(effectiveReq, copyPath, assembleListPath);
        var logPath = (req.Slicer ?? "").Trim().Equals("orcaslicer", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(req.WorkDir, "slice.log")
            : null;
        Program.Log($"[slice] Job {req.JobLabel}: running {req.ExePath} {args}");
        var start = new ProcessStartInfo
        {
            FileName = req.ExePath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Per-job temp dirs (analysis §2.8): the slicer's
        // 3MF unpack dir cannot collide with a root-owned
        // /tmp folder, and everything the slicer writes
        // lands inside the job folder, which the caller
        // cleans up. The reads start immediately so a chatty
        // slicer can never block on a full pipe.
        ApplySliceEnvironment(start, req.WorkDir);
        Process proc;
        try
        {
            proc = Process.Start(start)!;
            if (proc is null) throw new InvalidOperationException("Process.Start returned nothing.");
            LowerSlicerPriority(proc, req.JobLabel);
        }
        catch (Exception ex)
        {
            return (null, $"Could not start the slicer: {ex.Message}");
        }
        var run = new RunningSlice
        {
            Request = effectiveReq,
            Process = proc,
            WorkDir = req.WorkDir,
            OutDir = req.OutDir,
            StartedAt = DateTime.UtcNow,
            StdOutTask = proc.StandardOutput.ReadToEndAsync(),
            StdErrTask = proc.StandardError.ReadToEndAsync(),
            ProcessPresetCopyPath = copyPath,
            AssembleListPath = assembleListPath,
            LogPath = logPath,
            Attempt = 1,
            PlateTempFilled = filled,
            PlateTempNote = note,
            XDropped = dropped,
        };
        if (filled)
            Program.Log($"[slice] Job {req.JobLabel}: U1 plate-temp fill applied ({note})");
        if (dropped.Count > 0)
            Program.Log($"[slice] Job {req.JobLabel}: expert settings dropped as unknown: {string.Join(", ", dropped)}");
        return (run, null);
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B1): named slice failure codes (contract §E.2).</summary>
    public const string CodeEmptyPlate = "slice_empty_plate";
    public const string CodeModelFailed = "slice_model_failed";
    public const string CodeSlicerFault = "slice_slicer_fault";
    public const string CodeSlicerCrash = "slice_slicer_crash";
    public const string CodePlateTooBig = "slice_plate_too_big";
    public const string CodeScriptsStale = "slice_scripts_stale";

    /// <summary>The slicer's own verdict from OutDir/result.json
    /// (BambuPlatePackager.cs:5 — the file is already on disk;
    /// the bridge never read it before this build). Bambu Studio
    /// writes message / plate_index / layer_height / wall_loops.
    /// Null when the file is absent or unreadable. Never throws.</summary>
    public sealed record SliceResultJson(string? Message, int? PlateIndex, double? LayerHeight, int? WallLoops);

    public static SliceResultJson? TryReadResultJson(string? outDir)
    {
        if (string.IsNullOrWhiteSpace(outDir)) return null;
        var path = Path.Combine(outDir!, "result.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string? msg = root.TryGetProperty("error_string", out var es) && es.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(es.GetString()) ? es.GetString() : (root.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String ? m.GetString() : null);
            int? plate = root.TryGetProperty("plate_index", out var pi) && pi.ValueKind == System.Text.Json.JsonValueKind.Number ? pi.GetInt32() : null;
            double? lh = root.TryGetProperty("layer_height", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Number ? l.GetDouble() : null;
            int? wl = root.TryGetProperty("wall_loops", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.Number ? w.GetInt32() : null;
            return new SliceResultJson(msg, plate, lh, wl);
        }
        catch { return null; }
    }

    /// <summary>Whether a result.json message (or slicer text)
    /// is the empty-plate verdict: "empty" or "no object fully
    /// inside". Pure, so the harness pins it.</summary>
    public static bool IsEmptyPlateMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var lower = message!.ToLowerInvariant();
        return lower.Contains("plate is empty") || lower.Contains("empty plate") || lower.Contains("no object fully inside");
    }

    /// <summary>Classify a result.json message into its named
    /// error code (B1 ladder for -100/-101): a message naming a
    /// setting out of range reuses the clamp-and-retry path
    /// (returns null code + Clampable true); generic "Failed
    /// slicing the model" is slice_model_failed, no retry;
    /// anything else leaves the code null (caller falls back
    /// to the text ladder). Pure, so the harness pins it.</summary>
    public static (string? Code, bool Clampable) ClassifyResultMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return (null, false);
        var lower = message!.ToLowerInvariant();
        if (lower.Contains("not in range")) return (null, true);
        if (lower.Contains("failed slicing the model")) return (CodeModelFailed, false);
        return (null, false);
    }

    /// <summary>Diagnosable-failure suffix (B1): slicer exe
    /// version + SHA-256 (first 12 hex) of the printer and
    /// process presets, so the next -100/-101 is diagnosable
    /// from the failure reason without a PC trip. Best-effort,
    /// never throws.</summary>
    public static string DiagnosticSuffix(SliceRequest req)
    {
        var parts = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(req.ExePath) && File.Exists(req.ExePath))
            {
                var v = FileVersionInfo.GetVersionInfo(req.ExePath).FileVersion;
                if (!string.IsNullOrWhiteSpace(v)) parts.Add($"slicer {req.Slicer} {v}");
            }
        }
        catch { /* best effort */ }
        foreach (var (label, path) in new[] { ("printer preset", req.PrinterPresetPath), ("process preset", req.ProcessPresetPath) })
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    parts.Add($"{label} sha256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))[..12].ToLowerInvariant()}");
            }
            catch { /* best effort */ }
        }
        return parts.Count == 0 ? "" : " [" + string.Join("; ", parts) + "]";
    }

    /// <summary>Fingerprint for the AV quarantine (B2): same
    /// input file + same process preset + same slicer. A second
    /// crash on the same fingerprint in one bridge run is
    /// quarantined — no third attempt.</summary>
    public static string SliceFingerprint(SliceRequest req)
        => $"{req.Slicer}|{req.InputPath}|{req.PrinterPresetPath}|{req.ProcessPresetPath}|{string.Join(",", req.FilamentPresetPaths)}|plate{req.Plate}|qty{req.Quantity}|tool{req.TargetTool}";

    private static readonly Dictionary<string, DateTime> QuarantinedFingerprints = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TimeSpan QuarantineTtl = TimeSpan.FromMinutes(30);
    private static readonly object QuarantineLock = new();

    public static bool IsQuarantined(string fingerprint)
    {
        lock (QuarantineLock)
        {
            if (!QuarantinedFingerprints.TryGetValue(fingerprint, out var until)) return false;
            if (DateTime.UtcNow >= until) { QuarantinedFingerprints.Remove(fingerprint); return false; }
            return true;
        }
    }

    public static void Quarantine(string fingerprint)
    {
        lock (QuarantineLock) QuarantinedFingerprints[fingerprint] = DateTime.UtcNow + QuarantineTtl;
    }

    public static void ClearQuarantineForTests()
    {
        lock (QuarantineLock) QuarantinedFingerprints.Clear();
    }

    /// <summary>Access-violation exit code (2026.1206.1803,
    /// queue-clearing item 3): Bambu Studio / OrcaSlicer CLI
    /// crashes with 0xC0000005 — seen Dec 6, 2026 04:01 EST on
    /// a P2S slice and an X2D slice (exit -1073741819) — when
    /// it needs a second filament's properties and only one
    /// preset was loaded. One retry, exactly like the
    /// out-of-range clamp retry below: a transient crash
    /// must not terminal-fail a slice job on its first
    /// attempt.</summary>
    public const int AccessViolationExitCode = -1073741819;

    /// <summary>Whether a failed slicer run gets the one
    /// access-violation retry (2026.1206.1803, item 3): the
    /// once per slice, and only on the 0xC0000005 exit code —
    /// available even after a clamp retry (the old Attempt == 1
    /// gate meant a crash after a clamp retry never retried).
    /// A crash on the retry, or a quarantined fingerprint,
    /// never retries again. Internal static so the harness
    /// pins the decision without a slicer.</summary>
    internal static bool ShouldRetryAccessViolation(RunningSlice run, int exitCode) =>
        !run.FreshRetryUsed && !IsQuarantined(SliceFingerprint(run.Request)) && IsSlicerCrashExit(exitCode);

    /// <summary>Slicer crash exit codes (2026.1212.2136):
    /// access violation 0xC0000005, stack-buffer overrun
    /// 0xC0000409, stack overflow 0xC00000FD — as signed
    /// Windows exit codes. Pure, harness-pinned.</summary>
    public static bool IsSlicerCrashExit(int exitCode) =>
        exitCode == AccessViolationExitCode || exitCode == -1073740791 || exitCode == -1073741571;

    /// <summary>The alternate slicer word for a crash retry:
    /// bambu-studio &lt;-&gt; orcaslicer, snapmaker-orca -&gt;
    /// orcaslicer. Null for an unknown slicer, and null for a
    /// U1 target on a non-Snapmaker slicer (a Bambu plate is
    /// not a U1 slice). Pure, harness-pinned.</summary>
    public static string? AlternateSlicerFor(string? slicer, bool isU1Target) =>
        (slicer ?? "").Trim().ToLowerInvariant() switch
        {
            "bambu-studio" => isU1Target ? null : "orcaslicer",
            "orcaslicer" => isU1Target ? null : "bambu-studio",
            "snapmaker-orca" => "orcaslicer",
            _ => null,
        };

    /// <summary>Whether the crash retry may switch to the
    /// request's alternate slicer, and why not when it may
    /// not. Switching changes the output form (Bambu plate
    /// vs plain G-code), so it is only safe for a single-
    /// filament, tool-0 slice: a multi-filament plate's
    /// filament map / a U1 target tool cannot be reproduced
    /// by the other slicer from these presets. The caller
    /// logs the reason and retries fresh on the same slicer
    /// instead — the one crash retry is never lost, it just
    /// may not switch. Pure, harness-pinned.</summary>
    public static (bool Ok, string Reason) AlternateCrashRetry(SliceRequest req)
    {
        var alt = (req.AlternateSlicer ?? "").Trim().ToLowerInvariant();
        if (alt.Length == 0)
            return (false, "no alternate slicer was supplied for this job");
        if (string.Equals(alt, (req.Slicer ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return (false, $"alternate slicer '{alt}' is the slicer that just crashed");
        if (string.IsNullOrWhiteSpace(req.AlternateExePath) || !File.Exists(req.AlternateExePath))
            return (false, $"alternate slicer '{alt}' is not installed/configured on this bridge");
        if (req.FilamentPresetPaths.Count > 1)
            return (false, $"multi-filament slice ({req.FilamentPresetPaths.Count} filament presets) — the alternate slicer cannot reproduce the filament map from these presets");
        if (req.TargetTool != 0)
            return (false, $"target tool T{req.TargetTool} — only snapmaker-orca honours it");
        return (true, $"switching to alternate slicer '{alt}'");
    }

    /// <summary>Non-blocking per-tick check. Returns (Done,
    /// Outcome): (false, null) while the slicer is still
    /// running; (true, outcome) when it finished, timed out,
    /// or failed. A timeout kills the process tree. An
    /// out-of-range failure re-runs once after clamping the
    /// setting in the process-preset copy — then it returns
    /// (false, null) with the new process in flight.</summary>
    public static async Task<(bool Done, SliceOutcome? Outcome)> TryCompleteAsync(RunningSlice run, CancellationToken ct)
    {
        var req = run.Request;
        if (!run.Process.HasExited && DateTime.UtcNow - run.StartedAt > req.Timeout)
        {
            try { run.Process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            var timeoutStdout = await ReadOutputSoonAsync(run.StdOutTask);
            var timeoutStderr = await ReadOutputSoonAsync(run.StdErrTask);
            run.Process.Dispose();
            LogSlicerOutputTail(req.JobLabel, timeoutStdout, timeoutStderr);
            return (true, new SliceOutcome(false,
                $"Slicing timed out after {req.Timeout.TotalMinutes} minutes.", "error",
                -1, null, null, timeoutStdout, timeoutStderr, run.PlateTempFilled, run.PlateTempNote, run.LogPath));
        }
        if (!run.Process.HasExited)
            return (false, null);
        var exitCode = run.Process.ExitCode;
        var stdout = await ReadOutputSoonAsync(run.StdOutTask);
        var stderr = await ReadOutputSoonAsync(run.StdErrTask);
        run.Process.Dispose();
        if (exitCode != 0)
        {
            LogSlicerOutputTail(req.JobLabel, stdout, stderr);
            // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B1):
            // result.json is the slicer's real verdict — read it
            // FIRST, before any retry or text classification.
            var result = TryReadResultJson(run.OutDir);
            var resultMsg = result?.Message;
            var diag = DiagnosticSuffix(req);
            string SlicerName() => (req.Slicer ?? "").Trim().ToLowerInvariant() switch
            {
                "bambu-studio" => "bambu-studio",
                "orcaslicer" => "orcaslicer",
                "snapmaker-orca" => "snapmaker-orca",
                var other => other,
            };
            // EMPTY-PLATE RETRY (2026.1212.2136): an empty plate
            // is no longer terminal on first sight — it is the
            // signature of a model the translation-only centre
            // shift never arranged (missing preset, plate-frame
            // offset, multi-object layout). Retry ONCE with a
            // forced arrange/centre, plus an assemble-list
            // need_arrange for STL inputs (the slicer's own
            // arranger, not just a translation). A second empty
            // plate — or a model that cannot be arranged —
            // fails terminally with the EXACT bounds vs the
            // printable area, never another empty_plate loop.
            if (IsEmptyPlateMessage(resultMsg) || IsEmptyPlateMessage(stdout) || IsEmptyPlateMessage(stderr))
            {
                if (!run.EmptyPlateRetryUsed)
                {
                    var (retryRun, retryReq, retryAssemble, terminal) = StartEmptyPlateRetry(run);
                    if (retryRun is not null && retryReq is not null)
                    {
                        run.Request = retryReq;
                        run.AssembleListPath = retryAssemble;
                        run.Process = retryRun.Process;
                        run.StdOutTask = retryRun.StdOutTask;
                        run.StdErrTask = retryRun.StdErrTask;
                        run.StartedAt = retryRun.StartedAt;
                        run.Attempt = retryRun.Attempt;
                        run.EmptyPlateRetryUsed = true;
                        return (false, null);
                    }
                    if (terminal is not null)
                    {
                        run.EmptyPlateRetryUsed = true;
                        return (true, new SliceOutcome(false, terminal + diag, "fit", exitCode, null, null,
                            stdout, stderr, run.PlateTempFilled, run.PlateTempNote, run.LogPath,
                            CodePlateTooBig, SlicerName(), resultMsg));
                    }
                }
                var zeroed = result is not null && result.LayerHeight is 0 && result.WallLoops is 0;
                var plateNo = result?.PlateIndex ?? req.Plate;
                var reason = string.IsNullOrWhiteSpace(resultMsg)
                    ? "The slicer reports the plate is empty (no object fully inside the printable area)."
                    : resultMsg!.Trim();
                reason += $" (plate {plateNo})" + (zeroed ? " — layer_height 0.0 / wall_loops 0 confirms nothing sliced." : "");
                reason += " " + EmptyPlateBoundsNote(run) + diag;
                return (true, new SliceOutcome(false, reason, "bed", exitCode, null, null,
                    stdout, stderr, run.PlateTempFilled, run.PlateTempNote, run.LogPath,
                    CodeEmptyPlate, SlicerName(), resultMsg));
            }
            // -100/-101 ladder on the result.json message:
            // out-of-range naming a setting reuses the clamp
            // path; generic "Failed slicing the model" is a
            // terminal model failure, no retry.
            var (resultCode, clampable) = ClassifyResultMessage(resultMsg);
            if (exitCode is -100 or -101)
            {
                if (clampable && TryClampOutOfRange(run, stdout + "\n" + (resultMsg ?? ""), stderr, out var clamped))
                {
                    Program.Log($"[slice] Job {req.JobLabel}: slicer reported {clamped}; clamped and re-running once.");
                    var (retryRun, retryError) = StartAttempt(run, run.Attempt + 1);
                    if (retryRun is not null)
                    {
                        run.Process = retryRun.Process;
                        run.StdOutTask = retryRun.StdOutTask;
                        run.StdErrTask = retryRun.StdErrTask;
                        run.StartedAt = retryRun.StartedAt;
                        run.Attempt = retryRun.Attempt;
                        return (false, null);
                    }
                    Program.Log($"[slice] Job {req.JobLabel}: retry could not start ({retryError}); the original error stands.");
                }
                if (resultCode == CodeModelFailed)
                {
                    var reason = $"{resultMsg!.Trim()} — verify all plates in Bambu Studio.{diag}";
                    return (true, new SliceOutcome(false, reason, "error", exitCode, null, null,
                        stdout, stderr, run.PlateTempFilled, run.PlateTempNote, run.LogPath,
                        CodeModelFailed, SlicerName(), resultMsg));
                }
            }
            // Out-of-range clamp, one retry (analysis §2.8):
            // the slicer names a setting outside [lo, hi];
            // clamp it in the job's process-settings copy
            // and re-run once. One retry, then the error
            // stands.
            if (run.Attempt == 1 && TryClampOutOfRange(run, stdout, stderr, out var clamped2))
            {
                Program.Log($"[slice] Job {req.JobLabel}: slicer reported {clamped2}; clamped and re-running once.");
                var (retryRun, retryError) = StartAttempt(run, run.Attempt + 1);
                if (retryRun is not null)
                {
                    run.Process = retryRun.Process;
                    run.StdOutTask = retryRun.StdOutTask;
                    run.StdErrTask = retryRun.StdErrTask;
                    run.StartedAt = retryRun.StartedAt;
                    run.Attempt = retryRun.Attempt;
                    return (false, null);
                }
                Program.Log($"[slice] Job {req.JobLabel}: retry could not start ({retryError}); the original error stands.");
            }
            // ACCESS-VIOLATION RETRY (2026.1206.1803, item 3;
            // B2 2026.1210.2240): one FRESH-DIR retry for a
            // slicer crash with 0xC0000005 — available once per
            // slice even after a clamp retry. A second crash
            // quarantines the file+preset fingerprint.
            if (ShouldRetryAccessViolation(run, exitCode))
            {
                // CRASH RETRY (2026.1212.2136): the one fresh
                // retry switches to a DIFFERENT slicer when one
                // is available and safe for this job (same
                // presets — both families load them); otherwise
                // it retries fresh on the same slicer and logs
                // why no switch happened.
                var (altOk, altReason) = AlternateCrashRetry(req);
                var crashReq = altOk
                    ? req with
                    {
                        Slicer = req.AlternateSlicer!.Trim().ToLowerInvariant(),
                        ExePath = req.AlternateExePath!,
                        AlternateSlicer = req.Slicer,
                        AlternateExePath = req.ExePath,
                    }
                    : req;
                Program.Log($"[slice] Job {req.JobLabel}: slicer '{req.Slicer}' crashed (exit {exitCode}); retrying once in a fresh work dir — {altReason}.");
                var (avRetryRun, avRetryError) = StartFreshAttempt(run, run.Attempt + 1, crashReq);
                if (avRetryRun is not null)
                {
                    run.Request = crashReq;
                    run.Process = avRetryRun.Process;
                    run.StdOutTask = avRetryRun.StdOutTask;
                    run.StdErrTask = avRetryRun.StdErrTask;
                    run.StartedAt = avRetryRun.StartedAt;
                    run.Attempt = avRetryRun.Attempt;
                    run.FreshRetryUsed = true;
                    return (false, null);
                }
                Program.Log($"[slice] Job {req.JobLabel}: crash retry could not start ({avRetryError}); the original error stands.");
            }
            // No result.json and no output at all: the slicer
            // faulted without saying anything — one fresh-dir
            // retry, exactly like the AV retry.
            if (!run.FreshRetryUsed && result is null && string.IsNullOrWhiteSpace(stdout) && string.IsNullOrWhiteSpace(stderr)
                && string.IsNullOrWhiteSpace(ReadLogText(run)))
            {
                Program.Log($"[slice] Job {req.JobLabel}: slicer exited {exitCode} with no result.json and no output; retrying once in a fresh work dir.");
                var (faultRun, faultError) = StartFreshAttempt(run, run.Attempt + 1);
                if (faultRun is not null)
                {
                    run.Process = faultRun.Process;
                    run.StdOutTask = faultRun.StdOutTask;
                    run.StdErrTask = faultRun.StdErrTask;
                    run.StartedAt = faultRun.StartedAt;
                    run.Attempt = faultRun.Attempt;
                    run.FreshRetryUsed = true;
                    return (false, null);
                }
                Program.Log($"[slice] Job {req.JobLabel}: slicer-fault retry could not start ({faultError}); the original error stands.");
            }
            var (kind, reason2) = ClassifyError(stdout, stderr, exitCode,
                logText: ReadLogText(run), quantity: req.Quantity, plate: req.Plate,
                printerPresetPath: req.PrinterPresetPath,
                arrangeMinX: AuxReach.EffectiveArrangeMinX(req.ArrangeMinXMm));
            string? code = null;
            var quarantined = false;
            if (IsSlicerCrashExit(exitCode))
            {
                code = CodeSlicerCrash;
                var fp = SliceFingerprint(req);
                Quarantine(fp);
                quarantined = true;
                reason2 += $" The slicer crashed on the retry too (same or alternate slicer) on this file and preset — quarantined for 30 minutes on this exact file+preset+plate (other printers/plates still slice; auto-retries after).{diag}";
            }
            else if (resultCode == CodeModelFailed)
            {
                code = CodeModelFailed;
                reason2 = $"{resultMsg!.Trim()} — verify all plates in Bambu Studio.{diag}";
            }
            else if (result is null && string.IsNullOrWhiteSpace(stdout) && string.IsNullOrWhiteSpace(stderr))
            {
                code = CodeSlicerFault;
                reason2 += diag;
            }
            else if (!string.IsNullOrWhiteSpace(resultMsg))
            {
                reason2 += $" Slicer result: {TrimReason(resultMsg!)}.{diag}";
            }
            else
            {
                reason2 += diag;
            }
            return (true, new SliceOutcome(false, reason2, kind, exitCode, null, null,
                stdout, stderr, run.PlateTempFilled, run.PlateTempNote, run.LogPath,
                code, SlicerName(), resultMsg, quarantined));
        }
        return (true, await VerifyOutputAsync(run, stdout, stderr, exitCode, ct));
    }

    /// <summary>Blocking convenience for the service worker:
    /// start, then poll TryCompleteAsync until done.</summary>
    public static async Task<(RunningSlice? Run, SliceOutcome Outcome)> RunAsync(SliceRequest req, CancellationToken ct)
    {
        var (run, startError) = Start(req);
        if (run is null)
        {
            var tooBig = startError is not null
                && startError.StartsWith(CodePlateTooBig + ":", StringComparison.Ordinal);
            return (null, new SliceOutcome(false, startError ?? "Slicer could not start.",
                tooBig ? "fit" : "error",
                -1, null, null, "", "", false, "", null,
                ErrorCode: tooBig ? CodePlateTooBig : null));
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (done, outcome) = await TryCompleteAsync(run, ct);
            if (done && outcome is not null)
                return (run, outcome);
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), ct); }
            catch (OperationCanceledException)
            {
                try { run.Process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                throw;
            }
        }
    }

    private static (RunningSlice? Run, string? Error) StartAttempt(RunningSlice run, int attempt = 2,
        string? freshWorkDir = null, string? freshPresetCopyPath = null, string? freshAssembleListPath = null,
        SliceRequest? overrideReq = null)
    {
        var req = overrideReq ?? run.Request;
        var presetCopyPath = freshPresetCopyPath ?? run.ProcessPresetCopyPath;
        var assembleListPath = freshAssembleListPath ?? run.AssembleListPath;
        var workDir = freshWorkDir ?? run.WorkDir;
        var args = BuildArguments(req, presetCopyPath, assembleListPath);
        Program.Log($"[slice] Job {req.JobLabel}: retry running {req.ExePath} {args}");
        var start = new ProcessStartInfo
        {
            FileName = req.ExePath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        ApplySliceEnvironment(start, workDir);
        try
        {
            var proc = Process.Start(start)!;
            if (proc is null) throw new InvalidOperationException("Process.Start returned nothing.");
            LowerSlicerPriority(proc, req.JobLabel);
            return (new RunningSlice
            {
                Request = req,
                Process = proc,
                WorkDir = workDir,
                OutDir = run.OutDir,
                StartedAt = DateTime.UtcNow,
                StdOutTask = proc.StandardOutput.ReadToEndAsync(),
                StdErrTask = proc.StandardError.ReadToEndAsync(),
                ProcessPresetCopyPath = presetCopyPath,
                AssembleListPath = assembleListPath,
                LogPath = run.LogPath,
                Attempt = attempt,
                FreshRetryUsed = run.FreshRetryUsed,
            }, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B2): start a retry in a FRESH temp work dir with a FRESHLY
    /// copied process preset (re-run PrepareProcessPreset; never
    /// reuse run.ProcessPresetCopyPath / WorkDir — a poisoned work
    /// dir or corrupted preset copy fails identically twice).
    /// Returns (Run, Error); the run's FreshRetryUsed is set so
    /// the retry is available once per slice, never twice.</summary>
    private static (RunningSlice? Run, string? Error) StartFreshAttempt(RunningSlice run, int attempt,
        SliceRequest? overrideReq = null)
    {
        var req = overrideReq ?? run.Request;
        var parent = Path.GetDirectoryName(run.WorkDir) ?? Path.GetTempPath();
        var freshWorkDir = Path.Combine(parent, Path.GetFileName(run.WorkDir) + "-fresh-" + Guid.NewGuid().ToString("N")[..8]);
        var freshReq = req with { WorkDir = freshWorkDir };
        var (copyPath, filled, note, dropped, prepError) = PrepareProcessPreset(freshReq);
        if (prepError is not null || copyPath is null)
            return (null, prepError ?? "Fresh process preset copy failed.");
        string? assembleListPath = null;
        if (ArrangeCopiesFor(req) > 1)
        {
            assembleListPath = Path.Combine(freshWorkDir, "assemble.json");
            try
            {
                File.WriteAllText(assembleListPath,
                    SliceQuantity.BuildAssembleList(req.InputPath, ArrangeCopiesFor(req), req.Plate, req.TargetTool + 1));
            }
            catch (Exception ex)
            {
                return (null, $"Could not write the copy-arrangement file: {ex.Message}");
            }
        }
        Program.Log($"[slice] Job {req.JobLabel}: retry uses a fresh work dir ({freshWorkDir}) and a freshly copied process preset.");
        ClearStaleOutputs(run.OutDir);
        var (retryRun, retryError) = StartAttempt(run, attempt, freshWorkDir, copyPath, assembleListPath, req);
        if (retryRun is not null)
        {
            retryRun.FreshRetryUsed = true;
            retryRun.PlateTempFilled = filled;
            retryRun.PlateTempNote = note;
            retryRun.XDropped = dropped;
        }
        return (retryRun, retryError);
    }

    /// <summary>Delete a previous attempt's outputs before a
    /// retry, so a stale result.json / plate from the failed
    /// attempt can never be read as the retry's verdict.</summary>
    private static void ClearStaleOutputs(string outDir)
    {
        try
        {
            if (!Directory.Exists(outDir)) return;
            foreach (var pattern in new[] { "result.json", "plate*.gcode", "plate*.gcode.3mf", "plate*.statistics.json" })
                foreach (var f in Directory.GetFiles(outDir, pattern))
                    try { File.Delete(f); } catch { /* best effort */ }
        }
        catch { /* best effort */ }
    }

    /// <summary>Exact-bounds note for a terminal empty plate:
    /// the input's placed bounds vs the printable area (with
    /// its source), and whether the forced-arrange retry ran.
    /// Never throws.</summary>
    internal static string EmptyPlateBoundsNote(RunningSlice run)
    {
        var req = run.Request;
        try
        {
            string? presetJson = null;
            try { if (File.Exists(req.PrinterPresetPath)) presetJson = File.ReadAllText(req.PrinterPresetPath); }
            catch { /* fallback area below names the source */ }
            var (area, source, _) = AutoArrange.ResolvePrintableArea(
                presetJson, req.TargetModel, req.PrinterPresetPath, req.IsU1Target);
            var gate = AuxReach.EffectiveArrangeMinX(req.ArrangeMinXMm);
            if (gate.HasValue && gate.Value > area.MinX)
                area = (gate.Value, area.MaxX, area.MinY, area.MaxY);
            var bounds = AutoArrange.TryGetBounds(req.InputPath, req.Plate);
            var retryNote = run.EmptyPlateRetryUsed
                ? "This is after the one forced arrange/centre retry"
                : "No forced-arrange retry was possible";
            return bounds is null
                ? $"{retryNote}; placed bounds could not be read from the input, printable area {AutoArrange.FormatBounds(area)} ({source})."
                : $"{retryNote}; placed bounds {AutoArrange.FormatBounds(bounds.Value)} " +
                  $"({AuxReach.FormatCoord(bounds.Value.MaxX - bounds.Value.MinX)}x{AuxReach.FormatCoord(bounds.Value.MaxY - bounds.Value.MinY)} mm) " +
                  $"vs printable area {AutoArrange.FormatBounds(area)} ({source}) — " +
                  (AutoArrange.IsInside(bounds.Value, area)
                      ? "the model verifies inside the area, so the slicer itself is refusing the plate (wrong plate index or a plate the CLI cannot see)."
                      : "the model is still off-plate and cannot be placed by translation alone.");
        }
        catch (Exception ex)
        {
            return $"Placed bounds could not be verified ({ex.Message}).";
        }
    }

    /// <summary>Start the one empty-plate retry (2026.1212.2136):
    /// forced arrange/centre of the current input, plus an
    /// assemble-list need_arrange when the input is STL (the
    /// slicer's own arranger places it; a 3MF cannot go through
    /// --load-assemble-list, so it gets the forced-centre copy).
    /// Returns (Run, Request, AssembleListPath, TerminalReason):
    /// TerminalReason is set when no retry can change anything
    /// (oversize / already centred inside / arrange verify
    /// failed) — the caller fails with those exact bounds
    /// instead of looping. All-null = retry could not start;
    /// the original empty-plate error stands.</summary>
    private static (RunningSlice? Run, SliceRequest? Req, string? AssembleListPath, string? TerminalReason)
        StartEmptyPlateRetry(RunningSlice run)
    {
        var req = run.Request;
        try
        {
            var retryDir = Path.Combine(run.WorkDir, "empty-plate-retry");
            var arranged = AutoArrange.TryArrangeDetailed(
                req.InputPath, retryDir, req.Plate, req.PrinterPresetPath, req.ArrangeMinXMm,
                printerModel: req.TargetModel, isU1: req.IsU1Target, forceCentre: true);
            if (arranged.Note is not null)
                Program.Log($"[slice] Job {req.JobLabel}: empty-plate retry: {arranged.Note}.");
            if (arranged.FatalReason is not null)
                return (null, null, null,
                    $"The slicer reported an empty plate and the forced arrange/centre retry cannot place the model: {arranged.FatalReason}");
            var isStl = string.Equals(Path.GetExtension(arranged.Path), ".stl", StringComparison.OrdinalIgnoreCase);
            string? assembleListPath = run.AssembleListPath;
            var retryReq = req with { InputPath = arranged.Path };
            if (isStl)
            {
                // Assemble-list need_arrange: the slicer's own
                // arranger, count = the copies this job arranges
                // (1 for a single-copy job — need_arrange still
                // places that one copy on the plate).
                Directory.CreateDirectory(retryDir);
                assembleListPath = Path.Combine(retryDir, "assemble.json");
                File.WriteAllText(assembleListPath,
                    SliceQuantity.BuildAssembleList(arranged.Path, ArrangeCopiesFor(req), req.Plate, req.TargetTool + 1));
                retryReq = retryReq with { ForceAssembleArrange = true };
            }
            else if (!arranged.Arranged)
            {
                // 3MF already centred inside the area and the
                // slicer still says empty: re-running the same
                // file would loop. Fail with exact bounds.
                return (null, null, null,
                    $"The slicer reported an empty plate, but the model already verifies centred inside the printable area " +
                    $"(placed bounds {(arranged.Bounds is null ? "unreadable" : AutoArrange.FormatBounds(arranged.Bounds.Value))} vs printable area {AutoArrange.FormatBounds(arranged.Area)}, {arranged.AreaSource}); " +
                    "a forced arrange/centre cannot change it — check the plate index and that the selected plate carries the objects.");
            }
            Program.Log($"[slice] Job {req.JobLabel}: slicer reported an empty plate; retrying once with forced arrange/centre" +
                (isStl ? " + assemble-list need_arrange" : "") + ".");
            ClearStaleOutputs(run.OutDir);
            var (retryRun, retryError) = StartAttempt(run, run.Attempt + 1,
                freshAssembleListPath: assembleListPath, overrideReq: retryReq);
            if (retryRun is null)
            {
                Program.Log($"[slice] Job {req.JobLabel}: empty-plate retry could not start ({retryError}); the original error stands.");
                return (null, null, null, null);
            }
            retryRun.EmptyPlateRetryUsed = true;
            return (retryRun, retryReq, assembleListPath, null);
        }
        catch (Exception ex)
        {
            Program.Log($"[slice] Job {req.JobLabel}: empty-plate retry could not be prepared ({ex.Message}); the original error stands.");
            return (null, null, null, null);
        }
    }

    /// <summary>The slicer's --logfile text (slice.log, Orca
    /// only), best-effort — the arrange-failure line lives
    /// there, not in stdout/stderr. Null when there is no
    /// log file.</summary>
    private static string? ReadLogText(RunningSlice run)
    {
        if (run.LogPath is null || !File.Exists(run.LogPath)) return null;
        try { return File.ReadAllText(run.LogPath); } catch { return null; }
    }

    private static readonly Regex OutOfRangeLine =
        new(@"([A-Za-z_][A-Za-z0-9_]*)\D*?not in range\s*\[\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*\]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Parse an "X not in range [lo, hi]" line out
    /// of the slicer output (or its log file) and clamp X to
    /// the nearest bound in the job's process-preset copy.
    /// Returns true when a setting was clamped (the caller
    /// re-runs); false when no clampable setting was found
    /// (the error stands).</summary>
    private static bool TryClampOutOfRange(RunningSlice run, string stdout, string stderr, out string clamped)
    {
        clamped = "";
        try
        {
            var text = stderr + "\n" + stdout;
            if (run.LogPath is not null && File.Exists(run.LogPath))
            {
                try { text += "\n" + File.ReadAllText(run.LogPath); } catch { /* log is best-effort */ }
            }
            var m = OutOfRangeLine.Match(text);
            if (!m.Success)
                return false;
            var key = m.Groups[1].Value;
            if (!double.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var lo))
                return false;
            if (!double.TryParse(m.Groups[3].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var hi))
                return false;
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(run.ProcessPresetCopyPath))?.AsObject();
            if (json is null || !json.ContainsKey(key))
                return false;
            if (!double.TryParse(json[key]?.ToJsonString().Trim('"'),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var current))
                return false;
            var clampedValue = Math.Clamp(current, lo, hi);
            if (Math.Abs(clampedValue - current) < 1e-9)
                return false;
            json[key] = System.Text.Json.Nodes.JsonValue.Create(clampedValue);
            File.WriteAllText(run.ProcessPresetCopyPath,
                json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            clamped = $"'{key}' = {current} not in range [{lo}, {hi}] (clamped to {clampedValue})";
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Classify a failed slice from the slicer's own
    /// output: an Orca "plate is empty / no object fully
    /// inside" error is a bed error; an "overflow" or
    /// "partially outside the printable area" / "prime tower
    /// is partially outside" is a fit error (how many of how
    /// many parts fit, when the log says so); an Orca
    /// "arrange failed" line (MULTI-COPY SLICE 2026.1204.1796:
    /// exit -21, the arranger overflowed a copy onto a second
    /// bed) is a fit error naming the requested copies, the
    /// plate, and the bed size from the printer preset —
    /// never the cryptic arrange line alone. The arrange line
    /// lives in the slicer's --logfile (slice.log), not in
    /// stdout/stderr, so the caller passes the log text when
    /// it has it; anything else is a generic error carrying
    /// the slicer's last line. AUX-REACH (2026.1204.1798):
    /// when arrangeMinX is set, the two failures above are
    /// named against the aux-reachable area instead of the
    /// whole bed — "arrange failed" means the model is wider
    /// than the reachable width and cannot fit even shifted,
    /// and "plate is empty" means the placed model is not
    /// fully inside the reachable area (a placed project
    /// keeps its positions; the slicer does not shift it).</summary>
    public static (string Kind, string Reason) ClassifyError(string stdout, string stderr, int exitCode,
        string? logText = null, int quantity = 1, int plate = 1, string? printerPresetPath = null,
        double? arrangeMinX = null)
    {
        var combined = (stderr + "\n" + stdout + "\n" + (logText ?? "")).Trim();
        var lower = combined.ToLowerInvariant();
        if (lower.Contains("arrange failed"))
        {
            var arrangeLine = FindArrangeLine(combined);
            if (arrangeMinX.HasValue)
            {
                var width = TryReachableWidth(printerPresetPath, arrangeMinX.Value);
                return ("fit", $"Could not arrange {SliceQuantity.NormalizeQuantity(quantity)} copies on plate {plate} in the aux-reachable area (X >= {AuxReach.FormatCoord(arrangeMinX.Value)} mm, {AuxReach.FormatCoord(width)} mm wide): " +
                    "the model is wider than the aux nozzle can reach — it cannot fit even shifted. Re-slice for the main nozzle or use a smaller model." +
                    (arrangeLine is null ? "" : $" Slicer: {TrimReason(arrangeLine)}"));
            }
            var dims = TryBedDimensions(printerPresetPath);
            var bed = dims is null ? "the printer's bed" : $"a {dims} bed";
            return ("fit", $"Could not arrange {SliceQuantity.NormalizeQuantity(quantity)} copies on plate {plate} ({bed}): " +
                $"the copies do not all fit the plate." +
                (arrangeLine is null ? "" : $" Slicer: {TrimReason(arrangeLine)}"));
        }
        if (lower.Contains("plate is empty") || lower.Contains("no object fully inside"))
        {
            if (arrangeMinX.HasValue)
                return ("bed", $"The slicer reports the plate is empty: the placed model is not fully inside the aux-reachable area (X >= {AuxReach.FormatCoord(arrangeMinX.Value)} mm), even after the software auto-arranged it onto the bed. Re-slice for the main nozzle.");
            return ("bed", "The slicer reports the plate is empty (no object fully inside the printable area).");
        }
        if (lower.Contains("partially outside the printable area") || lower.Contains("prime tower is partially outside")
            || lower.Contains("unprintable area") || lower.Contains("overflow"))
        {
            var last = LastNonBlankLine(combined);
            return ("fit", string.IsNullOrWhiteSpace(last)
                ? "The model does not fit the printer's bed."
                : $"The model does not fit the printer's bed: {TrimReason(last)}");
        }
        var tail = LastNonBlankLine(combined);
        // ACCESS VIOLATION (2026.1206.1803, item 3): name the
        // crash plainly — the bare exit code alone sent the
        // Dec 6 diagnosis hunting, and the failed-slices
        // evidence was already gone. Reached only when no
        // retry ran (a crash on the retry, or a retry that
        // could not start), so the reason says the retry did
        // not recover it.
        if (IsSlicerCrashExit(exitCode))
            return ("error", $"Slicer crashed (exit {exitCode}) and the one retry — on a different slicer when one was available — did not produce a slice; the slicer itself faulted, not the model or the presets.");
        return ("error", string.IsNullOrWhiteSpace(tail)
            ? $"Slicer exited with code {exitCode}."
            : $"Slicer exited with code {exitCode}: {TrimReason(tail)}");
    }

    private static readonly Regex ArrangeFailedLine =
        new(@"arrange failed[^\r\n]*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The "arrange failed: ..." line from the
    /// slicer output or its log, trimmed — the arranger's
    /// own words (copy name, bed index, plate index).</summary>
    internal static string? FindArrangeLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = ArrangeFailedLine.Match(text);
        return m.Success ? m.Value.Trim() : null;
    }

    /// <summary>Bed size from a printer preset's
    /// printable_area ([[x,y], ...] corners): "256 x 256
    /// mm". Best-effort — null when the preset cannot be
    /// read or carries no usable area. Never throws.</summary>
    internal static string? TryBedDimensions(string? printerPresetPath)
    {
        if (string.IsNullOrWhiteSpace(printerPresetPath) || !File.Exists(printerPresetPath!))
            return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(printerPresetPath!));
            if (!doc.RootElement.TryGetProperty("printable_area", out var area)
                || area.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;
            double maxX = 0, maxY = 0;
            var points = 0;
            foreach (var p in area.EnumerateArray())
            {
                if (p.ValueKind != System.Text.Json.JsonValueKind.Array || p.GetArrayLength() < 2) continue;
                var x = p[0].ValueKind == System.Text.Json.JsonValueKind.Number ? p[0].GetDouble() : double.NaN;
                var y = p[1].ValueKind == System.Text.Json.JsonValueKind.Number ? p[1].GetDouble() : double.NaN;
                if (double.IsNaN(x) || double.IsNaN(y)) continue;
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                points++;
            }
            if (points < 2 || maxX <= 0 || maxY <= 0) return null;
            return $"{maxX:0.#} x {maxY:0.#} mm";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): the
    /// width of the aux-reachable area (mm) from a printer
    /// preset's printable_area (either form — string or
    /// [x, y] arrays — via AuxReach.TryReadPrintableArea).
    /// The preset passed here is the SHIFTED copy, so its
    /// width already is the reachable width; when the
    /// preset cannot be read, the X2D constant stands in
    /// (235.5 mm). Never throws.</summary>
    internal static double TryReachableWidth(string? printerPresetPath, double arrangeMinX)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(printerPresetPath) && File.Exists(printerPresetPath!))
            {
                var area = AuxReach.TryReadPrintableArea(File.ReadAllText(printerPresetPath!));
                if (area.HasValue && area.Value.MaxX > area.Value.MinX)
                    return area.Value.MaxX - area.Value.MinX;
            }
        }
        catch
        {
            // Preset unreadable: the constant stands in.
        }
        return AuxReach.AuxReachableWidthMm;
    }

    private static string LastNonBlankLine(string text)
    {
        foreach (var raw in text.Split('\n').Reverse())
        {
            var line = raw.Trim();
            if (line.Length > 0)
                return line;
        }
        return "";
    }

    private static string TrimReason(string s)
    {
        s = (s ?? "").Trim();
        return s.Length <= 200 ? s : s[..200] + "…";
    }

    private static async Task<string> ReadOutputSoonAsync(Task<string> task)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        if (done != task) return "";
        try { return await task; } catch { return ""; }
    }

    // ---- 3MF -> STL conversion (shared by both front-ends) ----

    /// <summary>Convert a 3MF model to STL with the bundled
    /// Python script (tools\3mf-to-stl.py) — the Snapmaker
    /// Orca slice path, and the slice-quantity path
    /// (--load-assemble-list takes STL paths only).
    /// `itemObjectId` extracts one build item only
    /// (MULTI-COPY SLICE 2026.1204.1796: the assemble list
    /// arranges N copies of ONE instance, never N copies of
    /// a whole multi-instance plate); null converts the
    /// whole scene. `plate` (U1 PLATE SLICE 2026.1207):
    /// when above 0, convert ONLY that plate's items
    /// (--plate N) — a multi-plate 3MF merged whole
    /// exceeds the U1's 270 mm bed and Orca fails it with
    /// exit -50 ("Nothing to be sliced"); plate 1 is the
    /// Bambu default. `bedMm` ("WxD") guards the export:
    /// a plate wider/deeper than the bed fails here with
    /// the size named, instead of the bare -50. The two
    /// are mutually exclusive in the script (plate wins
    /// when both are given — the callers never set both).
    /// Returns (ok, reason); a failure means the slice
    /// must not start. Moved here from SlicePoller so the
    /// service uses the same conversion, never its own
    /// copy.</summary>
    public static async Task<(bool Ok, string Reason)> Convert3mfToStlAsync(
        string input3mf, string outputStl, string? pythonPath, BridgeScriptsSync? scripts, CancellationToken ct,
        string? itemObjectId = null, int plate = 0, string? bedMm = null)
    {
        // Python: the bridge's shared install, the same one
        // the lithophane mesh step uses (lithophane_python_
        // path in bridge-config.json, default "python" from
        // PATH). The converter needs numpy only (2026.1204.
        // 1796: it parses the 3MF XML directly and writes
        // the STL itself; trimesh/networkx are no longer
        // required).
        var python = string.IsNullOrWhiteSpace(pythonPath) ? "python" : pythonPath!.Trim();
        var pythonExe = python.Contains(Path.DirectorySeparatorChar) || python.Contains(Path.AltDirectorySeparatorChar)
            ? (File.Exists(python) ? python : null)
            : FindOnPath(python.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? python : python + ".exe")
              ?? FindOnPath(python);
        if (pythonExe is null)
            return (false, "Python is not installed on the shop PC, so the 3MF model could not be converted to STL for Snapmaker Orca. Install Python 3.10+ with numpy (pip install numpy) and make python available on PATH.");
        var script = Path.Combine(Config.AppDir, "tools", "3mf-to-stl.py");
        // BRIDGE SCRIPT PULL (2026.1116.0210, contract §T):
        // a wiped tools/ folder heals itself — fetch the
        // dashboard scripts once and re-check before failing
        // the slice honestly.
        if (!File.Exists(script) && scripts is not null && !await scripts.EnsureScriptAsync("3mf-to-stl.py", ct))
            return (false, "The 3MF-to-STL script is missing on the shop PC (tools\\3mf-to-stl.py). Redeploy the bridge.");
        if (!File.Exists(script))
            return (false, "The 3MF-to-STL script is missing on the shop PC (tools\\3mf-to-stl.py). Redeploy the bridge.");
        var itemArg = string.IsNullOrWhiteSpace(itemObjectId)
            ? ""
            : $" --item-object-id \"{itemObjectId!.Trim()}\"";
        var plateArg = plate > 0 ? $" --plate {plate}" : "";
        var bedArg = string.IsNullOrWhiteSpace(bedMm)
            ? ""
            : $" --bed \"{bedMm!.Trim()}\"";
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B4b):
        // verify capability BEFORE running: check the local
        // script text for the flags this call needs; if absent,
        // sync once + re-check, then fail with the named code
        // slice_scripts_stale instead of letting argparse fail
        // the job with "unrecognized arguments".
        var neededFlags = new List<string>();
        if (plateArg.Length > 0) neededFlags.Add("--plate");
        if (itemArg.Length > 0) neededFlags.Add("--item-object-id");
        if (bedArg.Length > 0) neededFlags.Add("--bed");
        if (neededFlags.Count > 0)
        {
            var missing = ScriptMissingFlags(script, neededFlags);
            if (missing.Count > 0 && scripts is not null)
            {
                await scripts.SyncAsync(ct);
                missing = ScriptMissingFlags(script, neededFlags);
            }
            if (missing.Count > 0)
                return (false, $"{CodeScriptsStale}: the 3MF-to-STL script on this bridge predates {string.Join(", ", missing)}; update the bridge scripts from the dashboard or redeploy the bridge.");
        }
        var (ok, text, reason) = await RunToolWithOutputAsync(
            pythonExe, $"\"{script}\" --in \"{input3mf}\" --out \"{outputStl}\"{itemArg}{plateArg}{bedArg}", TimeSpan.FromMinutes(5), ct);
        if (!ok && (reason ?? "").Contains("unrecognized arguments", StringComparison.OrdinalIgnoreCase))
        {
            // The script on this bridge predates the flag the
            // slice asked for — the dashboard hosts the
            // canonical scripts (contract §T) and a restart
            // reverts a local copy, so the fix is a scripts
            // update, named plainly instead of the raw
            // argparse error.
            if (plateArg.Length > 0)
                return (false, "the 3MF-to-STL script on this bridge predates plate selection (--plate); update the bridge scripts from the dashboard or redeploy the bridge.");
            if (itemArg.Length > 0)
                return (false, "the 3MF-to-STL script on this bridge predates single-instance extraction (--item-object-id); update the bridge scripts from the dashboard or redeploy the bridge.");
        }
        if (!ok)
            return (false, string.IsNullOrWhiteSpace(reason) ? "the converter failed." : ConverterError(reason));
        if (!File.Exists(outputStl) || new FileInfo(outputStl).Length == 0)
            return (false, "the converter reported success but wrote no STL file.");
        Program.Log($"[slice] 3MF converted to STL for Snapmaker Orca ({new FileInfo(outputStl).Length} bytes; {TrimReason(text)}).");
        return (true, "");
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B4b/d): which of the needed CLI flags the local script
    /// text does NOT contain. Empty = capable. Never throws.</summary>
    public static List<string> ScriptMissingFlags(string scriptPath, IEnumerable<string> neededFlags)
    {
        var missing = new List<string>();
        try
        {
            var text = File.ReadAllText(scriptPath);
            foreach (var flag in neededFlags)
                if (!text.Contains(flag, StringComparison.Ordinal)) missing.Add(flag);
        }
        catch
        {
            foreach (var flag in neededFlags) missing.Add(flag);
        }
        return missing;
    }

    public static bool ScriptHasFlags(string scriptPath, IEnumerable<string> neededFlags)
        => ScriptMissingFlags(scriptPath, neededFlags).Count == 0;

    /// <summary>U1 PLATE SLICE (2026.1207): the converter
    /// reports a failure as one JSON line on stderr:
    /// {"ok": false, "error": "&lt;plain words&gt;"}. Surface
    /// the plain words — the oversize error names the plate
    /// size against the bed — not the JSON wrapper. Any
    /// non-JSON text passes through unchanged. Never
    /// throws.</summary>
    internal static string ConverterError(string reason)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(reason.Trim());
            if (doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var msg = err.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(msg)) return msg;
            }
        }
        catch { /* not JSON: fall through to the raw text */ }
        return reason;
    }

    /// <summary>U1 PLATE SLICE (2026.1207): the bed size
    /// for the converter's --bed guard, "WxD" in mm, from a
    /// printer preset's printable_area (either form — string
    /// or [x, y] arrays — via AuxReach.TryReadPrintableArea).
    /// Null when the preset cannot be read — fail-open; the
    /// slicer remains the arbiter of fit. Never throws.</summary>
    /// <summary>Target-model bed for the converter guard:
    /// the area validated/resized to the target model
    /// (P2S/X2D 256x256, U1 270x270), so a mismatched preset
    /// never refuses a plate the target printer can take —
    /// or waves through one it cannot.</summary>
    internal static string? TryBedMm(string? printerPresetPath, string? targetModel, bool isU1)
    {
        try
        {
            string? presetJson = null;
            if (!string.IsNullOrWhiteSpace(printerPresetPath) && File.Exists(printerPresetPath!))
                presetJson = File.ReadAllText(printerPresetPath!);
            var (area, _, _) = AutoArrange.ResolvePrintableArea(
                presetJson, targetModel, printerPresetPath, isU1);
            var w = area.MaxX - area.MinX;
            var d = area.MaxY - area.MinY;
            if (w <= 0 || d <= 0) return null;
            return $"{AuxReach.FormatCoord(w)}x{AuxReach.FormatCoord(d)}";
        }
        catch { return null; }
    }

    internal static string? TryBedMm(string? printerPresetPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(printerPresetPath) || !File.Exists(printerPresetPath!)) return null;
            var area = AuxReach.TryReadPrintableArea(File.ReadAllText(printerPresetPath!));
            if (area is null) return null;
            var w = area.Value.MaxX - area.Value.MinX;
            var d = area.Value.MaxY - area.Value.MinY;
            if (w <= 0 || d <= 0) return null;
            return $"{AuxReach.FormatCoord(w)}x{AuxReach.FormatCoord(d)}";
        }
        catch { return null; }
    }

    private static string? FindOnPath(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(dir.Trim(), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* ignore an unusable PATH entry */ }
        }
        return null;
    }

    private static async Task<(bool Ok, string Text, string Reason)> RunToolWithOutputAsync(
        string exe, string args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "", "");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return (false, "", "Tool timed out.");
            }
            var text = await outTask;
            var err = await errTask;
            return (proc.ExitCode == 0, text, TrimReason(err));
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    // ---- Output verification (exit 0) ----

    private static async Task<SliceOutcome> VerifyOutputAsync(RunningSlice run, string stdout, string stderr, int exitCode, CancellationToken ct)
    {
        var req = run.Request;
        var plate = req.Plate <= 0 ? 1 : req.Plate;
        var slicer = (req.Slicer ?? "").Trim().ToLowerInvariant();
        var filled = run.PlateTempFilled;
        var note = run.PlateTempNote;
        if (slicer == "bambu-studio")
        {
            var exportPath = Path.Combine(run.OutDir, $"plate{plate}.gcode.3mf");
            if (!File.Exists(exportPath))
                return new SliceOutcome(false, $"Bambu Studio finished but produced no .gcode.3mf plate export.", "error",
                    exitCode, null, null, stdout, stderr, filled, note, run.LogPath);
            if (!BambuPlatePackager.IsValidPlate(exportPath, out var plateError))
                return new SliceOutcome(false, $"Bambu Studio plate export failed plate validation: {plateError}", "error",
                    exitCode, null, null, stdout, stderr, filled, note, run.LogPath);
            // SLICE CONFIG COMPLETE (2026.1129.1779-slice-
            // config-complete): the CLI export's
            // project_settings.config can carry a filament_map
            // SHORTER than the project filament count (Echo
            // Spot: 4 entries for a 5-filament project). The
            // plate still validates — IsValidPlate only
            // requires non-empty maps — but StartPrint then
            // refuses it on a dual-nozzle printer, 13 times.
            // Normalize the export IN PLACE through the same
            // routine dispatch uses, so every plate the slice
            // service produces carries a complete config. A
            // plate that cannot be normalized fails the slice
            // here with the reason — it could never print on
            // the X2D, and failing here names the cause instead
            // of failing at dispatch. The dual-nozzle kind is
            // derived from the plate's own printer_model
            // (null = derive).
            var normalizedExportPath = exportPath + ".normalized";
            var (normOk, normOut, normComplete, normError, normDetail) =
                BambuPlatePackager.TryNormalizePlateConfig(exportPath, normalizedExportPath, dualNozzle: null);
            if (!normComplete && normOk && normOut is not null)
            {
                File.Move(normOut, exportPath, overwrite: true);
                Program.Log($"[slice] Job {req.JobLabel}: plate config normalized at slice time: {normDetail}");
            }
            else if (!normComplete && !normOk)
            {
                return new SliceOutcome(false, $"Bambu Studio plate export has an incomplete project_settings.config that cannot be completed from the plate G-code header: {normError}", "error",
                    exitCode, null, null, stdout, stderr, filled, note, run.LogPath);
            }
            var qty = SliceQuantity.NormalizeQuantity(req.Quantity);
            if (qty > 1)
            {
                var (bboxCount, bboxError) = SliceQuantity.CountPlateBBoxObjects(exportPath, plate);
                var qtyMismatch = SliceQuantity.CopyCountMismatch(bboxCount, qty, qty,
                    bboxError ?? $"Metadata/plate_{plate}.json \"bbox_objects\" in the exported plate");
                if (qtyMismatch is not null)
                    return new SliceOutcome(false, qtyMismatch, "error", exitCode, null, null,
                        stdout, stderr, filled, note, run.LogPath);
            }
            // AUX-REACH (2026.1204.1798-aux-reach): when the
            // request carried an arrange_min_x_mm constraint,
            // the arranged extents are re-verified from the
            // OUTPUT plate before the slice is reported back
            // — a slice is never reported done with an
            // unverified reach.
            var reach = VerifyAuxReachPlate(exportPath, plate, req.ArrangeMinXMm);
            if (reach.Error is not null)
                return new SliceOutcome(false, reach.Error, reach.Kind ?? "error", exitCode, null, null,
                    stdout, stderr, filled, note, run.LogPath);
            return new SliceOutcome(true, null, null, exitCode, null, exportPath, stdout, stderr, filled, note, run.LogPath);
        }
        // Find plate_N.gcode in the output dir; if the slicer
        // only wrote a sliced 3MF, extract Metadata/plate_N.gcode
        // from it (a sliced 3MF is a ZIP carrying its plate
        // G-code).
        var gcodePath = Path.Combine(run.OutDir, $"plate_{plate}.gcode");
        if (!File.Exists(gcodePath))
        {
            var threeMf = Directory.GetFiles(run.OutDir, "*.3mf").FirstOrDefault();
            if (threeMf is not null)
            {
                try
                {
                    using var zip = ZipFile.OpenRead(threeMf);
                    var entry = zip.GetEntry($"Metadata/plate_{plate}.gcode");
                    if (entry is not null)
                    {
                        entry.ExtractToFile(gcodePath, overwrite: true);
                        Program.Log($"[slice] Job {req.JobLabel}: plate G-code extracted from the sliced 3MF.");
                    }
                }
                catch (Exception ex)
                {
                    Program.Log($"[slice] Job {req.JobLabel}: could not extract plate G-code from the sliced 3MF ({ex.Message}).");
                }
            }
        }
        if (!File.Exists(gcodePath))
            return new SliceOutcome(false, $"Slicer finished but produced no plate_{plate}.gcode.", "error",
                exitCode, null, null, stdout, stderr, filled, note, run.LogPath);
        var verify = VerifyGcode(gcodePath);
        if (verify is not null)
            return new SliceOutcome(false, $"Sliced G-code failed verification: {verify}", "error",
                exitCode, null, null, stdout, stderr, filled, note, run.LogPath);
        var qty2 = SliceQuantity.NormalizeQuantity(req.Quantity);
        if (qty2 > 1)
        {
            string? qtyMismatch;
            if (slicer == "orcaslicer")
            {
                var statsPath = Path.Combine(run.OutDir, $"plate_{plate}.statistics.json");
                var (statsCount, statsError) = SliceQuantity.CountStatisticsObjects(statsPath);
                qtyMismatch = SliceQuantity.CopyCountMismatch(statsCount, qty2, qty2,
                    statsError ?? $"plate_{plate}.statistics.json \"objects\" in the slicer output");
            }
            else
            {
                var (markerCount, markerError) = SliceQuantity.CountGcodeObjectMarkers(gcodePath);
                qtyMismatch = SliceQuantity.CopyCountMismatch(markerCount, qty2, qty2,
                    markerError ?? "object markers in the sliced G-code");
            }
            if (qtyMismatch is not null)
                return new SliceOutcome(false, qtyMismatch, "error", exitCode, null, null,
                    stdout, stderr, filled, note, run.LogPath);
        }
        var sliceTool = req.TargetTool;
        if (sliceTool != 0)
        {
            var decl = await GcodeFileParser.ParseAsync(gcodePath, ct);
            if (TargetToolMismatchReason(decl, sliceTool) is { } toolMismatch)
                return new SliceOutcome(false, toolMismatch, "error", exitCode, null, null,
                    stdout, stderr, filled, note, run.LogPath);
            Program.Log($"[slice] Job {req.JobLabel}: sliced output declares T{sliceTool} as requested.");
        }
        // AUX-REACH (2026.1204.1798-aux-reach): the same
        // post-slice reach verification for plain G-code —
        // every tool in the file counts as aux (a
        // single-nozzle slicer has no other nozzle to
        // attribute it to).
        var reachGcode = VerifyAuxReachGcode(gcodePath, req.ArrangeMinXMm);
        if (reachGcode.Error is not null)
            return new SliceOutcome(false, reachGcode.Error, reachGcode.Kind ?? "error", exitCode, null, null,
                stdout, stderr, filled, note, run.LogPath);
        return new SliceOutcome(true, null, null, exitCode, gcodePath, null, stdout, stderr, filled, note, run.LogPath);
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): verify
    /// a sliced Bambu plate satisfies the arrange_min_x_mm
    /// constraint, from the OUTPUT plate's own maps and
    /// G-code extents (the same shared rule as the
    /// pre-send verifier's step (2e) — one rule, never two
    /// copies). Null constraint = no check (today's
    /// behavior). Returns (Error, Kind): null Error = the
    /// reach is verified. A reach violation is a "fit"
    /// failure (the model does not fit the reachable area);
    /// unreadable extents are an "error" (the slice is not
    /// reported as done without a verified reach).</summary>
    internal static (string? Error, string? Kind) VerifyAuxReachPlate(string platePath, int plate, double? arrangeMinXMm)
    {
        var effective = AuxReach.EffectiveArrangeMinX(arrangeMinXMm);
        if (effective is null) return (null, null);
        var (posPhysical, usedCount, posError) = PreSendVerifier.ReadPlateAuxPositions(platePath, plate);
        if (posError is not null || posPhysical is null)
            return ($"Reach-constrained slice (arrange_min_x_mm {AuxReach.FormatCoord(effective.Value)} mm) produced a plate whose filament positions cannot be read ({posError ?? "unknown error"}) — the slice is not reported as done without a verified reach.", "error");
        IReadOnlyDictionary<int, AuxReach.ToolExtents>? extents;
        (double MinX, double MaxX, double MinY, double MaxY, double? MaxZ)? bounds;
        try
        {
            using var zip = ZipFile.OpenRead(platePath);
            extents = AuxReach.ReadToolExtentsFromPlateZip(zip, plate);
            bounds = AuxReach.ReadPlateBounds(zip, plate);
        }
        catch (Exception ex)
        {
            return ($"Reach-constrained slice (arrange_min_x_mm {AuxReach.FormatCoord(effective.Value)} mm) produced a plate whose G-code cannot be read ({ex.GetType().Name}: {ex.Message}) — the slice is not reported as done without a verified reach.", "error");
        }
        var (ok, code, reason) = AuxReach.CheckAuxPositionsReach(posPhysical, extents, bounds, usedCount == 1);
        if (ok) return (null, null);
        return ($"Reach-constrained slice failed verification: {reason}", code == "aux-reach" ? "fit" : "error");
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): the
    /// same post-slice reach verification for a plain
    /// sliced G-code file — every tool in the file counts
    /// as aux (a single-nozzle slicer has no other nozzle
    /// to attribute it to). Null constraint = no check.</summary>
    internal static (string? Error, string? Kind) VerifyAuxReachGcode(string gcodePath, double? arrangeMinXMm)
    {
        var effective = AuxReach.EffectiveArrangeMinX(arrangeMinXMm);
        if (effective is null) return (null, null);
        IReadOnlyDictionary<int, AuxReach.ToolExtents>? extents;
        try
        {
            using var reader = new StreamReader(gcodePath);
            extents = AuxReach.ReadToolExtents(reader);
        }
        catch (Exception ex)
        {
            return ($"Reach-constrained slice (arrange_min_x_mm {AuxReach.FormatCoord(effective.Value)} mm) produced G-code that cannot be read ({ex.GetType().Name}: {ex.Message}) — the slice is not reported as done without a verified reach.", "error");
        }
        if (extents is null || extents.Count == 0)
            return ($"Reach-constrained slice (arrange_min_x_mm {AuxReach.FormatCoord(effective.Value)} mm) produced G-code with no readable extrusion moves — the slice is not reported as done without a verified reach.", "error");
        var posPhysical = extents.Keys.ToDictionary(k => k, _ => AuxReach.AuxPhysicalNozzle);
        var (ok, code, reason) = AuxReach.CheckAuxPositionsReach(posPhysical, extents, null, posPhysical.Count == 1);
        if (ok) return (null, null);
        return ($"Reach-constrained slice failed verification: {reason}", code == "aux-reach" ? "fit" : "error");
    }
}
