// C3D Print Bridge — G-code tool remap (2026.1126.1772-gcode-tool-remap).
//
// At dispatch, instead of holding a single-tool U1 job on a file-tool
// mismatch (and waiting for a re-slice that stores a new plate), REWRITE
// the downloaded G-code's tool numbers to the live head — on a temp file
// only, never stored — verify the remapped file declares the live head,
// and send it. One stored slice serves any head; that is the storage
// saving (Marlena, Nov 26 2026, 22:04: "Yes, build the remap").
//
// HARD RULES (the same as GcodeParse.cs — a remap must never mis-start
// a print):
//  - Single tool only: exactly ONE distinct real tool in the file.
//    Zero tools, or two or more, is not remappable.
//  - Material must match: the file's filament_type for the remapped
//    tool's filament must base-match the job material
//    (Safety.MaterialsMatch). The tool's filament index comes from
//    filament_map (1-based, per tool); without a map, exactly one
//    filament type + one tool means that tool uses that filament
//    (not a guess — there is only one filament); without a map and
//    with several filament types, the mapping is ambiguous and the
//    file is not remappable. A missing type entry is never guessed.
//  - Nozzle STRICT: the file's sliced nozzle (SlicedNozzleMm, from
//    the profile label only) and the live head's nozzle must BOTH be
//    known AND equal. Either unknown, or a mismatch, is not
//    remappable — the job falls back to the re-slice path (1771).
//  - Streaming only: the rewriter reads line by line and never loads
//    the file into memory. It never touches the source file — it
//    writes a separate temp file, and the caller deletes it.
//  - Only bare T commands and the filament_map header line are ever
//    rewritten. M104/M109 temperature lines, T commands inside
//    comments, Bambu sentinels (T65535/T65279), filament_type /
//    filament_colour (per-filament lists, unchanged), and
//    nozzle_diameter (the per-tool MACHINE list — it describes the
//    printer's heads, not the slice's nozzle) are left alone.
//  - Verification re-parses the remapped file with the real
//    GcodeFileParser and requires it to declare the live head — and
//    nothing else — before the file may be sent.

namespace C3DBridge;

/// <summary>Plan + stream-rewrite a single-tool G-code file onto a
/// different toolhead, and verify the result. No new wire field: the
/// remap rides the existing job-report reason (the dashboard matches
/// on the "Tool remap refused: " prefix in hold reasons).</summary>
public static class GcodeToolRemap
{
    /// <summary>Every planner refusal reason starts with this
    /// prefix, so the dashboard's loop guard can see it in the
    /// hold reason. "already correct" is the one non-refusal
    /// non-plan outcome (the file already declares the live
    /// head — no remap needed, not a failure).</summary>
    public const string RefusalPrefix = "Tool remap refused: ";
    public const string AlreadyCorrectReason = "already correct";

    /// <summary>Decide whether the parsed file can be remapped
    /// onto the live head. Returns true only when a remap is
    /// possible, with `mapping` holding { oldTool: liveHead }.
    /// Returns false with `reason` explaining why not: a refusal
    /// ("Tool remap refused: ...") or "already correct" when the
    /// file already declares the live head (no remap needed, not
    /// a failure). `jobColor` is accepted for the caller's
    /// symmetry with LiveHeadForJob — the color was already
    /// proven by that lookup (the live head holds the job's
    /// material+color), so the planner checks material + nozzle
    /// only and never re-derives the color here.</summary>
    public static bool TryPlan(GcodeDeclaration decl, string? jobMaterial, string? jobColor,
        int? liveHead, double? liveNozzleMm, out Dictionary<int, int> mapping, out string reason)
    {
        mapping = new Dictionary<int, int>();
        reason = "";
        _ = jobColor;
        if (!decl.ParseOk)
        {
            reason = RefusalPrefix + "file could not be parsed.";
            return false;
        }
        // Exactly ONE distinct real tool (Bambu sentinels are
        // never tools — GcodeFileParser.IsRealToolIndex).
        var distinct = decl.ToolsInOrder
            .Select(t => GcodeFileParser.ToolToIndex(t))
            .Where(i => i is not null && GcodeFileParser.IsRealToolIndex(i.Value))
            .Select(i => i!.Value)
            .Distinct()
            .ToList();
        if (distinct.Count == 0)
        {
            reason = RefusalPrefix + "file declares no tool.";
            return false;
        }
        if (distinct.Count > 1)
        {
            reason = RefusalPrefix + "file declares multiple tools (" +
                string.Join(", ", distinct.Select(d => "T" + d)) + ").";
            return false;
        }
        var oldTool = distinct[0];
        if (liveHead is null)
        {
            reason = RefusalPrefix + "no live head holds the job's filament.";
            return false;
        }
        if (liveHead.Value == oldTool)
        {
            reason = AlreadyCorrectReason;
            return false;
        }
        // MATERIAL: the file's filament_type for the remapped
        // tool's filament must base-match the job material
        // (Safety.MaterialsMatch — "PLA SnapSpeed" matches a job
        // asking for "PLA", "PLA-CF" stays distinct). The tool's
        // filament index comes from filament_map (1-based, per
        // tool); without a map, exactly one filament type + one
        // tool means that tool uses that filament (there is only
        // one filament — not a guess); without a map and with
        // several types, the mapping is ambiguous.
        string? fileMaterial;
        if (decl.FilamentMap.Count > 0)
        {
            if (oldTool >= decl.FilamentMap.Count)
            {
                reason = RefusalPrefix + $"filament_map has no entry for tool T{oldTool}.";
                return false;
            }
            var filamentIdx = decl.FilamentMap[oldTool];
            if (filamentIdx < 1 || filamentIdx > decl.FilamentTypes.Count)
            {
                reason = RefusalPrefix + "filament_type has no entry for the file's filament.";
                return false;
            }
            fileMaterial = decl.FilamentTypes[filamentIdx - 1];
        }
        else if (decl.FilamentTypes.Count == 1)
        {
            fileMaterial = decl.FilamentTypes[0];
        }
        else if (decl.FilamentTypes.Count == 0)
        {
            reason = RefusalPrefix + "file declares no filament type.";
            return false;
        }
        else
        {
            reason = RefusalPrefix + "no filament_map and several filament types — the file's filament for the tool is ambiguous.";
            return false;
        }
        if (!Safety.MaterialsMatch(fileMaterial, jobMaterial))
        {
            reason = RefusalPrefix + $"file material {fileMaterial} does not match job {jobMaterial}.";
            return false;
        }
        // NOZZLE (STRICT — both known and equal): the file's
        // sliced nozzle comes ONLY from the profile label
        // (SlicedNozzleMm); the target nozzle is the live head's
        // diameter from PrinterStatus.NozzleDiameters, passed in
        // by the caller. Either unknown, or a mismatch, refuses
        // the remap — the job falls back to the re-slice path.
        var fileNozzle = decl.SlicedNozzleMm;
        if (fileNozzle is null || liveNozzleMm is null)
        {
            reason = RefusalPrefix + $"cannot verify the slice nozzle (file nozzle unknown / head T{liveHead.Value} nozzle unknown).";
            return false;
        }
        if (Math.Abs(fileNozzle.Value - liveNozzleMm.Value) > 0.001)
        {
            reason = RefusalPrefix + $"file sliced for {FormatMm(fileNozzle.Value)} mm nozzle, head T{liveHead.Value} is {FormatMm(liveNozzleMm.Value)} mm.";
            return false;
        }
        mapping = new Dictionary<int, int> { [oldTool] = liveHead.Value };
        return true;
    }

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): the main nozzle on a dual-nozzle Bambu printer
    /// is tool T0 / logical extruder 1; the aux nozzle is
    /// logical extruder 2. The AMS feeds the main nozzle only,
    /// so a Bambu plate remap always targets T0 — never the
    /// aux nozzle, never an external spool.
    /// RIGHT-HEAD RESTRICTION (2026.1129.1779-slice-config-
    /// complete, Marlena Nov 29): the right/aux nozzle is NOT
    /// a valid target for the main model — EVER. The build
    /// plate restricts it (dual-nozzle build area
    /// 235.5x256x256 mm vs 256x256x260 main-only — ~20 mm of
    /// width is lost to the aux nozzle's Bowden hardware), and
    /// the feeder is not the same: the main (left) head is a
    /// direct-drive PMSM servo extruder (8.5 kg force, jam
    /// detection, flow sensing) while the 2nd (right) head is
    /// Bowden-fed from a rear-mounted stepper (no jam
    /// detection, ~200 mm/s cap, never TPU) — the aux feeder
    /// is weaker and cannot reliably print the model. The
    /// right head is supports/secondary only. A plate
    /// declaring the right head for the model is remapped to
    /// the left/main nozzle here, or held if it cannot be —
    /// never sent to the right head.</summary>
    public const int BambuMainTool = 0;
    public const int BambuMainLogical = 1;
    public const int BambuAuxLogical = 2;

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): decide whether a Bambu plate's embedded
    /// G-code can be remapped onto the MAIN nozzle (tool T0 /
    /// logical extruder 1). The AMS feeds the main nozzle
    /// only on a dual-nozzle Bambu printer, so the target is
    /// always T0 — never the aux nozzle, never an external
    /// spool. Returns true only when a remap is possible,
    /// with `mapping` holding { oldTool: 0 }. Returns false
    /// with `reason` explaining why not: a refusal
    /// ("Tool remap refused: ...") or "already correct" when
    /// the plate already declares the main nozzle (no remap
    /// needed, not a failure).
    ///
    /// The plate's records use the BAMBU reading of
    /// filament_map — indexed per FILAMENT POSITION, value is
    /// the logical extruder (1 = main, 2 = aux) — which is
    /// NOT the per-tool reading TryPlan uses for plain
    /// G-code. So the material/color checks here index
    /// FilamentTypes / FilamentColours by USED POSITION, and
    /// the header map and the config map must AGREE at every
    /// used position (a plate whose own records disagree is
    /// refused, never guessed). The checks, in order:
    /// parseable; exactly ONE distinct real tool; the tool is
    /// not already T0 (or the plate is already correct /
    /// inconsistent); the slice nozzle and the live head's
    /// nozzle are BOTH known AND equal (STRICT, same rule as
    /// TryPlan — the live nozzle is the MAIN nozzle's
    /// diameter from PrinterStatus.NozzleDiameters["0"]);
    /// every used position is covered by both maps, both maps
    /// agree there, and the position maps to logical 2 (aux)
    /// through a physical map that reads 0 there (any
    /// position already on logical 1 while the G-code
    /// declares the aux tool is an inconsistent plate);
    /// every used position's filament type base-matches the
    /// job material (a missing type is never guessed); every
    /// used position's filament colour does not CONTRADICT
    /// the job color under the three-way rule
    /// (Safety.ColorsContradict — a name versus a hex is
    /// incomparable and passes; the name-to-hex table is
    /// deliberately NOT applied to slicer-declared colors).
    /// `jobColor` may be "" when the job names no color —
    /// then the color check is skipped, never guessed.</summary>
    public static bool TryPlanBambuPlate(GcodeDeclaration decl, int[] usedPositions,
        IReadOnlyList<int> headerMap, IReadOnlyList<int> configMap, IReadOnlyList<int> physicalMap,
        string? jobMaterial, string? jobColor, double? liveNozzleMm,
        out Dictionary<int, int> mapping, out string reason)
    {
        mapping = new Dictionary<int, int>();
        reason = "";
        if (!decl.ParseOk)
        {
            reason = RefusalPrefix + "file could not be parsed.";
            return false;
        }
        var distinct = decl.ToolsInOrder
            .Select(t => GcodeFileParser.ToolToIndex(t))
            .Where(i => i is not null && GcodeFileParser.IsRealToolIndex(i.Value))
            .Select(i => i!.Value)
            .Distinct()
            .ToList();
        if (distinct.Count == 0)
        {
            reason = RefusalPrefix + "file declares no tool.";
            return false;
        }
        if (distinct.Count > 1)
        {
            reason = RefusalPrefix + "file declares multiple tools (" +
                string.Join(", ", distinct.Select(d => "T" + d)) + ").";
            return false;
        }
        var oldTool = distinct[0];
        if (usedPositions is null || usedPositions.Length == 0)
        {
            reason = RefusalPrefix + "plate declares no used filament position.";
            return false;
        }
        if (oldTool == BambuMainTool)
        {
            // Already on the main nozzle — correct only when
            // every used position agrees (maps to logical 1).
            // A G-code that says T0 while a used position maps
            // to the aux nozzle is an inconsistent plate, and
            // "already correct" would send it as-is.
            foreach (var pos in usedPositions)
            {
                if (pos < 0 || pos >= headerMap.Count)
                {
                    reason = RefusalPrefix + $"plate uses filament position {pos}, which the G-code header filament_map does not cover.";
                    return false;
                }
                if (headerMap[pos] != BambuMainLogical)
                {
                    reason = RefusalPrefix + $"plate records disagree: G-code declares T0 but filament position {pos} maps to nozzle {headerMap[pos]} (aux).";
                    return false;
                }
            }
            reason = AlreadyCorrectReason;
            return false;
        }
        // NOZZLE (STRICT — both known and equal): the file's
        // sliced nozzle comes ONLY from the profile label
        // (SlicedNozzleMm); the target nozzle is the MAIN
        // nozzle's diameter, passed in by the caller.
        var fileNozzle = decl.SlicedNozzleMm;
        if (fileNozzle is null || liveNozzleMm is null)
        {
            reason = RefusalPrefix + $"cannot verify the slice nozzle (file nozzle unknown / main nozzle T{BambuMainTool} nozzle unknown).";
            return false;
        }
        if (Math.Abs(fileNozzle.Value - liveNozzleMm.Value) > 0.001)
        {
            reason = RefusalPrefix + $"file sliced for {FormatMm(fileNozzle.Value)} mm nozzle, main nozzle T{BambuMainTool} is {FormatMm(liveNozzleMm.Value)} mm.";
            return false;
        }
        // Every used position: covered by both maps, both maps
        // agree, and the position maps to the AUX nozzle
        // through a physical map that reads 0 there.
        foreach (var pos in usedPositions)
        {
            if (pos < 0 || pos >= headerMap.Count)
            {
                reason = RefusalPrefix + $"plate uses filament position {pos}, which the G-code header filament_map does not cover.";
                return false;
            }
            if (pos >= configMap.Count)
            {
                reason = RefusalPrefix + $"plate uses filament position {pos}, which the project_settings.config filament_map does not cover.";
                return false;
            }
            if (headerMap[pos] != configMap[pos])
            {
                reason = RefusalPrefix + $"plate records disagree: G-code header filament_map and project_settings.config filament_map differ at position {pos} (header {headerMap[pos]}, config {configMap[pos]}).";
                return false;
            }
            var logical = headerMap[pos];
            if (logical < 1 || logical > 2)
            {
                reason = RefusalPrefix + $"plate filament position {pos} maps to logical extruder {logical}, which is not a nozzle on this printer.";
                return false;
            }
            if (logical == BambuMainLogical)
            {
                reason = RefusalPrefix + $"plate records disagree: G-code declares T{oldTool} but filament position {pos} already maps to nozzle 1 (main).";
                return false;
            }
            if (logical - 1 >= physicalMap.Count)
            {
                reason = RefusalPrefix + $"plate filament position {pos} maps to logical extruder {logical}, which the physical_extruder_map does not cover.";
                return false;
            }
            if (physicalMap[logical - 1] != 0)
            {
                reason = RefusalPrefix + $"plate filament position {pos} maps to physical nozzle {physicalMap[logical - 1]}, which is not the aux nozzle (expected 0).";
                return false;
            }
        }
        // MATERIAL: every used position's filament type (per-
        // FILAMENT indexing — the position IS the filament
        // index) must base-match the job material. A missing
        // type entry is never guessed.
        foreach (var pos in usedPositions)
        {
            if (pos >= decl.FilamentTypes.Count)
            {
                reason = RefusalPrefix + $"file declares no filament type for position {pos}.";
                return false;
            }
            if (!Safety.MaterialsMatch(decl.FilamentTypes[pos], jobMaterial))
            {
                reason = RefusalPrefix + $"file material {decl.FilamentTypes[pos]} for position {pos} does not match job {jobMaterial}.";
                return false;
            }
        }
        // COLOR (three-way rule — the name-to-hex table is
        // NOT applied to slicer-declared colors): a used
        // position's declared colour that CONTRADICTS the job
        // color refuses; a name versus a hex is incomparable
        // and passes; a missing colour entry passes (the live
        // head already proved the LOADED filament's color).
        if (!string.IsNullOrWhiteSpace(jobColor))
        {
            foreach (var pos in usedPositions)
            {
                if (pos >= decl.FilamentColours.Count)
                    continue;
                var plateColor = decl.FilamentColours[pos];
                if (string.IsNullOrWhiteSpace(plateColor))
                    continue;
                if (Safety.ColorsContradict(jobColor, plateColor))
                {
                    reason = RefusalPrefix + $"file color {plateColor} for position {pos} contradicts job color {jobColor}.";
                    return false;
                }
            }
        }
        mapping = new Dictionary<int, int> { [oldTool] = BambuMainTool };
        return true;
    }

    private static string FormatMm(double v) =>
        v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Stream-rewrite `sourcePath` to `destPath`,
    /// remapping every bare T command per `mapping` and
    /// rebuilding the `filament_map` header line so the
    /// filament index moves with the tool. Line by line
    /// (StreamReader → StreamWriter, "\n" endings) — the file
    /// is never loaded whole into memory, and the source is
    /// never altered. Only two things are ever rewritten:
    /// (a) a bare T command — a line whose FIRST token is
    /// exactly "T&lt;old&gt;" on a non-comment line (the same
    /// definition as the parser: M104 T0 ... is NOT a tool
    /// change, a T inside a comment line is not one, and
    /// Bambu sentinels T65535/T65279 are never tools) — the
    /// trailing comment on the line is preserved; (b) the
    /// `; filament_map = ...` header line — the two entries
    /// swap, so the filament index follows the tool
    /// ("2,1,1,1" remapped T0→T3 becomes "1,1,1,2"); a map
    /// shorter than either tool index is padded with the
    /// file's single filament first. M104/M109 lines,
    /// filament_type / filament_colour (per-filament lists,
    /// unchanged), and nozzle_diameter (the per-tool MACHINE
    /// list) are left alone. No filament_map line means none
    /// is added. Returns the count of lines rewritten.</summary>
    public static async Task<int> RemapFileAsync(string sourcePath, string destPath,
        IReadOnlyDictionary<int, int> mapping, CancellationToken ct)
    {
        var rewritten = 0;
        using var reader = new StreamReader(sourcePath);
        using var writer = new StreamWriter(destPath, append: false);
        writer.NewLine = "\n";
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            var outLine = RemapLine(line, mapping, ref rewritten);
            await writer.WriteLineAsync(outLine.AsMemory(), ct);
        }
        await writer.FlushAsync(ct);
        return rewritten;
    }

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): stream-rewrite a Bambu plate's embedded
    /// G-code onto the main nozzle — bare T commands per
    /// `mapping` (old tool → T0) and the `; filament_map`
    /// header line with the USED POSITIONS' entries set to
    /// `targetLogical` (1 = main). Line by line, never loaded
    /// whole, source never altered. Unlike RemapFileAsync it
    /// does NOT swap filament_map entries: a Bambu map is
    /// indexed per FILAMENT POSITION, so swapping by tool
    /// index would rewrite the wrong entries (and would miss
    /// a used position at index 2 or later entirely). Only
    /// the two rewrites above ever happen: M104/M109 lines,
    /// filament_type / filament_colour (per-filament lists,
    /// unchanged), filament_map_2, nozzle_diameter, and the
    /// Bambu sentinels are left alone. Returns the count of
    /// lines rewritten.</summary>
    public static async Task<int> RemapBambuPlateGcodeAsync(string sourcePath, string destPath,
        IReadOnlyDictionary<int, int> mapping, IReadOnlyCollection<int> usedPositions,
        int targetLogical, CancellationToken ct)
    {
        var rewritten = 0;
        using var reader = new StreamReader(sourcePath);
        using var writer = new StreamWriter(destPath, append: false);
        writer.NewLine = "\n";
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            string outLine;
            var t = line.Trim();
            if (t.Length == 0)
            {
                outLine = line;
            }
            else if (t[0] == ';')
            {
                outLine = RewriteFilamentMapSet(line, usedPositions, targetLogical, ref rewritten);
            }
            else
            {
                outLine = RewriteBareT(line, mapping, ref rewritten);
            }
            await writer.WriteLineAsync(outLine.AsMemory(), ct);
        }
        await writer.FlushAsync(ct);
        return rewritten;
    }

    private static string RemapLine(string line, IReadOnlyDictionary<int, int> mapping, ref int rewritten)
    {
        var t = line.Trim();
        if (t.Length == 0)
            return line;
        // Comment lines: only the filament_map header line is
        // ever rewritten; a T command inside a comment is not
        // a tool change and is left alone.
        if (t[0] == ';')
            return RewriteFilamentMapSwap(line, mapping, ref rewritten);
        // Bare T command (first token exactly "T<digits>").
        return RewriteBareT(line, mapping, ref rewritten);
    }

    /// <summary>Rewrite one bare-T line per `mapping` (the
    /// first token must be exactly "T&lt;old&gt;" on a
    /// non-comment line — the same definition as the parser:
    /// M104 T0 ... is NOT a tool change, a T inside a
    /// comment line is not one, and Bambu sentinels
    /// T65535/T65279 are never tools). Only the first token
    /// is replaced; the rest of the line (spacing, trailing
    /// comment) is preserved byte-for-byte. Shared by the
    /// plain-G-code remap and the Bambu plate remap.</summary>
    private static string RewriteBareT(string line, IReadOnlyDictionary<int, int> mapping, ref int rewritten)
    {
        var firstStart = 0;
        while (firstStart < line.Length && (line[firstStart] == ' ' || line[firstStart] == '\t'))
            firstStart++;
        var firstEnd = firstStart;
        while (firstEnd < line.Length && line[firstEnd] != ' ' && line[firstEnd] != '\t')
            firstEnd++;
        var head = line[firstStart..firstEnd];
        var tm = System.Text.RegularExpressions.Regex.Match(head, @"^T(\d+)$");
        if (!tm.Success)
            return line;
        if (!int.TryParse(tm.Groups[1].Value, out var toolIdx) ||
            !GcodeFileParser.IsRealToolIndex(toolIdx) ||
            !mapping.TryGetValue(toolIdx, out var newTool))
            return line;
        rewritten++;
        return line[..firstStart] + "T" + newTool.ToString(System.Globalization.CultureInfo.InvariantCulture) + line[firstEnd..];
    }

    /// <summary>Rewrite one `; filament_map = ...` header line
    /// by SWAPPING the entries at the mapped tool indices, so
    /// the filament index follows the tool ("2,1,1,1" remapped
    /// T0→T3 becomes "1,1,1,2"). This is the plain-G-code
    /// (U1) semantics, where the map is indexed per TOOL. A
    /// map shorter than either tool index is padded with the
    /// file's single filament first. Bambu plates do NOT use
    /// this: their map is indexed per FILAMENT POSITION (see
    /// RewriteFilamentMapSet).</summary>
    private static string RewriteFilamentMapSwap(string line, IReadOnlyDictionary<int, int> mapping, ref int rewritten)
    {
        var values = ParseFilamentMapLine(line);
        if (values is null)
            return line;
        var ints = values;
        // One entry per mapping pair, swapped: the filament
        // index follows the tool. A map shorter than either
        // index is padded with the file's single filament
        // (the old tool's entry) first — the entries for
        // tools the file never uses carry no print data.
        var changed = false;
        foreach (var (fromTool, toTool) in mapping)
        {
            var top = Math.Max(fromTool, toTool);
            if (ints.Count <= top)
            {
                var pad = fromTool < ints.Count && ints[fromTool] is not null ? ints[fromTool] : 1;
                while (ints.Count <= top)
                    ints.Add(pad);
            }
            if (fromTool >= ints.Count || toTool >= ints.Count)
                continue;
            if (ints[fromTool] is null || ints[toTool] is null)
                continue;
            var tmp = ints[fromTool];
            ints[fromTool] = ints[toTool];
            ints[toTool] = tmp;
            changed = true;
        }
        if (!changed)
            return line;
        return RebuildFilamentMapLine(line, ints, ref rewritten);
    }

    /// <summary>Rewrite one `; filament_map = ...` header line
    /// by SETTING the entries at the USED FILAMENT POSITIONS
    /// to `targetLogical` (the logical extruder the remap
    /// targets — 1 for the Bambu main nozzle). This is the
    /// Bambu plate semantics, where the map is indexed per
    /// FILAMENT POSITION and the value is the logical
    /// extruder (1 = main, 2 = aux): a plate using position
    /// 2 with map "1,1,2,1" becomes "1,1,1,1". Entries for
    /// unused positions are left alone, and a map that does
    /// not cover a used position is left alone too (the
    /// planner already refused that plate). Never pads,
    /// never swaps.</summary>
    private static string RewriteFilamentMapSet(string line, IReadOnlyCollection<int> usedPositions, int targetLogical, ref int rewritten)
    {
        var values = ParseFilamentMapLine(line);
        if (values is null)
            return line;
        var ints = values;
        var changed = false;
        foreach (var pos in usedPositions)
        {
            if (pos < 0 || pos >= ints.Count)
                continue;
            var cur = ints[pos];
            if (cur is null || cur.Value == targetLogical)
                continue;
            ints[pos] = targetLogical;
            changed = true;
        }
        if (!changed)
            return line;
        return RebuildFilamentMapLine(line, ints, ref rewritten);
    }

    /// <summary>Parse a `; filament_map = ...` header line
    /// into its per-entry ints (null for an unparseable
    /// entry), or null when the line is not a filament_map
    /// line at all. "; filament_map_2 = ..." never matches
    /// (the `_2` fails the `=` after the key).</summary>
    private static List<int?>? ParseFilamentMapLine(string line)
    {
        var mapMatch = System.Text.RegularExpressions.Regex.Match(line.Trim(),
            @"^;\s*filament_map\s*=\s*(.+?)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!mapMatch.Success)
            return null;
        var values = mapMatch.Groups[1].Value.Split(',')
            .Select(p => p.Trim()).ToList();
        var ints = new List<int?>();
        foreach (var v in values)
        {
            ints.Add(int.TryParse(v, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null);
        }
        return ints;
    }

    private static string RebuildFilamentMapLine(string line, List<int?> ints, ref int rewritten)
    {
        var rebuilt = string.Join(",", ints.Select(i => i is null ? "" : i.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var eq = line.IndexOf('=');
        var rebuiltLine = line[..(eq + 1)] + " " + rebuilt;
        if (!string.Equals(rebuiltLine, line, StringComparison.Ordinal))
        {
            rewritten++;
            return rebuiltLine;
        }
        return line;
    }

    /// <summary>Re-parse `path` with the real GcodeFileParser
    /// and confirm it declares the live head — and nothing
    /// else. Anything else (unreadable, a different first
    /// tool, a second real tool) fails verification.</summary>
    public static async Task<bool> VerifyRemappedAsync(string path, int expectedTool, CancellationToken ct)
    {
        var decl = await GcodeFileParser.ParseAsync(path, ct);
        if (!decl.ParseOk)
            return false;
        if (!string.Equals(decl.FirstTool, "T" + expectedTool, StringComparison.Ordinal))
            return false;
        var distinct = decl.ToolsInOrder
            .Select(t => GcodeFileParser.ToolToIndex(t))
            .Where(i => i is not null && GcodeFileParser.IsRealToolIndex(i.Value))
            .Select(i => i!.Value)
            .Distinct()
            .ToList();
        return distinct.Count == 1 && distinct[0] == expectedTool;
    }
}
