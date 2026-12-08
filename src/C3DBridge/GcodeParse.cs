// C3D Print Bridge — streaming G-code declaration parse (bridge-reads build).
//
// Purpose: read a downloaded, SHA-verified G-code file and report what the
// FILE declares — the tool-change sequence in order, the slicer header,
// print temperatures, and the slicer profile name — so the bridge and the
// dashboard can gate on the file's own declarations instead of guessing.
//
// HARD RULES (from the bridge-reads spec):
//  - Streaming only: the file is read line by line with a StreamReader.
//    A 41 MB file is never loaded whole into memory (no File.ReadAllText,
//    no File.ReadAllBytes here). Scanning to end-of-file is required:
//    tool changes can occur anywhere in the file, not only in the header.
//  - Parse failure = hold, never a failed print, never a guess. A file
//    that cannot be opened or read reports ParseOk=false and the caller
//    holds the job with reason "file unreadable". A readable file with
//    no bare T command reports an EMPTY tool list (declared tool
//    unknown), never a defaulted T0.
//  - What counts as a tool change: a line whose FIRST token is exactly
//    "T" followed by digits (e.g. "T0"), on a non-comment line. Lines
//    such as "M104 T0 S130" (a temperature for a tool) and "M104 S0
//    T0/T1/T2/T3" start-up housekeeping are NOT tool changes, and
//    comment lines (first non-space character ';') never count.
//  - Bambu end-G-code sentinels are NOT tools (2026.1124.1764):
//    Bambu hardcodes T65535 (0xFFFF = -1) in the P2S machine end
//    G-code pull-back block ("M620 S65535 / T65535 / M621 S65535")
//    and T65279 (0xFEFF) in a second X2D pull-back block, both
//    meaning "no filament slot". A bare T65535 / T65279 line must
//    not count as a tool change, or every Bambu plate reads as
//    multi-filament. Real Bambu tools are small indices (T0..T3
//    on a single AMS; up to T15 on a four-AMS setup).
//  - Sliced nozzle: derived ONLY from the slicer's own profile label
//    (filament_settings_id, e.g. "Generic PLA @U1 0.2 nozzle") when it
//    names a "<number> nozzle" size. Extrusion widths in the header
//    (e.g. 0.22 mm) are slicer profile values and are NEVER read as
//    the nozzle diameter. Absent label = null (unknown), never guessed.
//  - File totals (2026.1119.0710-resume-filament, CONTRACT.md §C.1):
//    header grams ("total filament weight [g]") when present, else an
//    E-sum over G1 moves converted with the header's own density /
//    diameter (never assumed); minutes from the "total estimated
//    time" header line. Totals are slicer estimates, never measured
//    use — the bridge never sends them as filament_used_g.
//  - This parser never alters the file and never starts a print.

using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>What a G-code file declares. All fields are the file's own
/// words; empty/null means the file did not declare it.</summary>
public sealed record GcodeDeclaration
{
    /// <summary>False only when the file could not be opened/read at
    /// all (or was empty). True even when no tool was declared.</summary>
    public bool ParseOk { get; init; }
    /// <summary>Short failure reason when ParseOk is false.</summary>
    public string ParseError { get; init; } = "";
    /// <summary>Bare tool changes in file order, e.g. ["T0", "T0"].
    /// Empty = the file declared no tool (unknown, never defaulted).</summary>
    public List<string> ToolsInOrder { get; init; } = new();
    /// <summary>First declared tool (e.g. "T0"), or "" when none.</summary>
    public string FirstTool { get; init; } = "";
    /// <summary>Slicer line from the header, e.g. "Snapmaker Orca
    /// 2.4.0", or "" when the header does not name one.</summary>
    public string Slicer { get; init; } = "";
    /// <summary>Total layer count from the header, or null.</summary>
    public int? Layers { get; init; }
    /// <summary>Total filament weight in grams from the
    /// slicer header line ("total filament weight [g]"),
    /// or null when the header carries none. Basis
    /// "header" — the slicer's own figure, already
    /// accounting for all filaments.</summary>
    public double? HeaderGrams { get; init; }
    /// <summary>Extruded length in mm summed over G1 moves
    /// (positive E deltas only, reset at G92 E0), or null
    /// when the file never declared its extrusion mode (no
    /// M83/M82 seen). Diagnostic + E-sum input; never a
    /// grams figure on its own.</summary>
    public double? ExtrudedLengthMm { get; init; }
    /// <summary>Total filament weight in grams: the header
    /// figure when present, else the E-sum conversion when
    /// density + diameter were both read from the header,
    /// else null. Never a guess — a missing density or
    /// diameter means no E-sum grams (no PLA 1.24 / 1.75 mm
    /// defaults). A slicer estimate, never measured use.</summary>
    public double? TotalGrams { get; init; }
    /// <summary>"header" / "footer" / "e_sum" / "" for TotalGrams.</summary>
    public string TotalGramsBasis { get; init; } = "";
    /// <summary>Total print time in minutes from the header
    /// "total estimated time" line, or null. Basis
    /// "header" when present (there is no E-sum equivalent
    /// for time).</summary>
    public double? TotalMinutes { get; init; }
    /// <summary>"header" / "" for TotalMinutes.</summary>
    public string TotalMinutesBasis { get; init; } = "";
    /// <summary>Object/model name from the header, or "" when the
    /// header does not label one in "object:" form.</summary>
    public string HeaderObject { get; init; } = "";
    /// <summary>First header line mentioning an extrusion width,
    /// verbatim, or "". Informational only: widths are NEVER
    /// read as a nozzle diameter.</summary>
    public string WidthsNote { get; init; } = "";
    /// <summary>First bed temperature seen (M140/M190 S value), or null.</summary>
    public double? BedTemp { get; init; }
    /// <summary>CHAMBER CHECK (Bridge V2b, 2026.1207, §F.46):
    /// first chamber temperature seen (M141 S value — the
    /// chamber target the slicer wrote from the material
    /// profile), or null when the file commands none. The
    /// chamber-check threshold: a file with no M141 has no
    /// threshold to check against, so there is no warning.</summary>
    public double? ChamberTemp { get; init; }
    /// <summary>Distinct nozzle temperatures seen (M104/M109 S values),
    /// in file order, capped at 16. Informational only.</summary>
    public List<double> NozzleTemps { get; init; } = new();
    /// <summary>Slicer profile name (filament_settings_id), or "".</summary>
    public string Profile { get; init; } = "";
    /// <summary>Nozzle size in mm from the profile label only
    /// ("<number> nozzle"), or null when the label names none.</summary>
    public double? SlicedNozzleMm { get; init; }
    /// <summary>G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
    /// remap): the slicer's `filament_map` header line, per-TOOL
    /// 1-based filament indices (e.g. [2,1,1,1] means tool 0
    /// uses filament 2). Empty when the header carries no line
    /// — never a default.</summary>
    public List<int> FilamentMap { get; init; } = new();
    /// <summary>G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
    /// remap): the slicer's `filament_type` header line, per-
    /// FILAMENT material names (e.g. ["PLA", "PETG"]).
    /// Empty when the header carries no line.</summary>
    public List<string> FilamentTypes { get; init; } = new();
    /// <summary>G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
    /// remap): the slicer's `filament_colour` header line,
    /// per-FILAMENT hex colors with '#' stripped and upper-
    /// cased (e.g. ["FFFFFF"]). Empty when the header carries
    /// no line.</summary>
    public List<string> FilamentColours { get; init; } = new();
    /// <summary>G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-
    /// remap): the slicer's `nozzle_diameter` header line,
    /// per-TOOL nozzle diameters in mm (e.g. [0.4, 0.4]).
    /// An unparseable entry reads as null, never guessed.
    /// This is the header's per-tool MACHINE list — it is NOT
    /// the slice's nozzle (SlicedNozzleMm is, from the
    /// profile label only). Empty when the header carries no
    /// line.</summary>
    public List<double?> NozzleDiameters { get; init; } = new();
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): the
    /// footer's per-filament grams ("filament used [g] = a,
    /// b"), one entry per extruder, in order. Empty when the
    /// footer carries no split — the gram plan then falls
    /// back to the total on the first slot. Bambu format has
    /// no total line, only this per-filament split.</summary>
    public List<double> FilamentUsedGrams { get; init; } = new();
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): the
    /// printer model the file was sliced for
    /// ("printer_model" / "printer_model_id" header line),
    /// or "" when the header names none.</summary>
    public string PrinterModel { get; init; } = "";
    /// <summary>Total lines scanned (for diagnostics only).</summary>
    public long LinesScanned { get; init; }
}

public static class GcodeFileParser
{
    private const int MaxToolsStored = 128;
    private const int MaxNozzleTempsStored = 16;

    /// <summary>Bambu machine end-G-code sentinel tool values:
    /// 65535 (0xFFFF = -1, P2S + X2D pull-back block) and 65279
    /// (0xFEFF, second X2D pull-back block). Both mean "no
    /// filament slot" and are never a real tool. (2026.1124.1764:
    /// the pre-send verifier counted T65535 as a second tool and
    /// refused every Bambu plate as multi-filament.)</summary>
    public static readonly int[] SentinelToolValues = { 65279, 65535 };

    /// <summary>True when a bare-T value is a real tool, not a
    /// Bambu end-G-code sentinel (65535 / 65279).</summary>
    public static bool IsRealToolIndex(int tool) => tool != 65279 && tool != 65535;

    private static readonly Regex ToolLine =
        new(@"^T(\d+)\s*(;.*)?$", RegexOptions.Compiled);
    private static readonly Regex TempNozzle =
        new(@"^M10[49](?:\s+T\d+)?\s+S(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex TempBed =
        new(@"^M(?:140|190)\s+S(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex TempChamber =
        new(@"^M141\s+S(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex ProfileLine =
        new(@"filament_settings_id\s*=\s*""([^""]+)""", RegexOptions.Compiled);
    // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-remap):
    // the shipped pattern required "mm" before "nozzle"
    // (`\s*mm?\s+nozzle` — the first `m` was mandatory), so
    // it NEVER matched the real profile labels — Bambu and
    // Snapmaker both write "<number> nozzle" with no "mm"
    // ("Generic PLA @U1 0.4 nozzle", "Bambu PLA Basic @BBL
    // X2D 0.4 nozzle"), and SlicedNozzleMm was always null
    // for real files. With the remap's strict nozzle check,
    // that would refuse EVERY remap as "file nozzle unknown".
    // The "mm" is now optional: "0.4 nozzle", "0.4mm nozzle"
    // and "0.4 mm nozzle" all read 0.4; the "mm" forms read
    // exactly as before. The rule is unchanged — the nozzle
    // still comes ONLY from the profile label, never from
    // extrusion widths.
    private static readonly Regex ProfileNozzle =
        new(@"(\d+(?:\.\d+)?)\s*(?:mm)?\s+nozzle", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LayersLine =
        new(@"total\s+layers?\s*[:=]\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HeaderGramsLine =
        new(@"total\s+filament\s+weight\s*\[g\]\s*[:=]\s*([0-9]*\.?[0-9]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TotalTimeLine =
        new(@"total\s+estimated\s+time\s*:\s*([0-9hms ]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DensityLine =
        new(@"filament_density\s*[:=]\s*([0-9]*\.?[0-9]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DiameterLine =
        new(@"filament_diameter\s*[:=]\s*([0-9]*\.?[0-9]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DurationPart =
        new(@"(\d+(?:\.\d+)?)\s*([hms])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ExtrusionValue =
        new(@"\bE(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex G92Value =
        new(@"^G92\s+E(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex GeneratedBy =
        new(@"generated\s+by\s+(.+?)\s+on\s+\d", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ObjectLine =
        new(@"^\s*;\s*object\s*[:=]\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-remap):
    // the slicer's per-tool / per-filament header lists.
    // filament_map and nozzle_diameter are per-TOOL;
    // filament_type and filament_colour are per-FILAMENT
    // (indexed by the filament_map values).
    private static readonly Regex FilamentMapLine =
        new(@"filament_map\s*=\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FilamentTypeLine =
        new(@"filament_type\s*=\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FilamentColourLine =
        new(@"filament_colou?r\s*=\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NozzleDiameterLine =
        new(@"nozzle_diameter\s*=\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // BRIDGE SLICE SERVICE (2026.1128.1774): the footer's
    // per-filament gram split and total, and the printer
    // model the file was sliced for. The footer regexes are
    // anchored to the comment start so "total filament used
    // [g]" never reads as the per-filament split.
    private static readonly Regex FilamentUsedGramsLine =
        new(@"^\s*;\s*filament\s+used\s*\[g\]\s*[:=]\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TotalFilamentUsedLine =
        new(@"^\s*;\s*total\s+filament\s+used\s*\[g\]\s*[:=]\s*([0-9]*\.?[0-9]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PrinterModelLine =
        new(@"printer_model(?:_id)?\s*[:=]\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Stream-parse a G-code file. Never throws for a
    /// missing/unreadable file: that is ParseOk=false.</summary>
    public static async Task<GcodeDeclaration> ParseAsync(string path, CancellationToken ct)
    {
        var tools = new List<string>();
        var nozzleTemps = new List<double>();
        // G-CODE TOOL REMAP (2026.1126.1772-gcode-tool-remap):
        // per-tool / per-filament header lists. Missing line =
        // empty list, never a default.
        var filamentMap = new List<int>();
        var filamentTypes = new List<string>();
        var filamentColours = new List<string>();
        var nozzleDiameters = new List<double?>();
        // BRIDGE SLICE SERVICE (2026.1128.1774): the footer's
        // per-filament gram split + total, and the printer
        // model the file was sliced for.
        var filamentUsedGrams = new List<double>();
        double? totalFilamentUsed = null;
        string printerModel = "";
        string slicer = "", headerObject = "", widthsNote = "", profile = "";
        int? layers = null;
        double? bedTemp = null;
        double? chamberTemp = null;
        // 2026.1119.0710-resume-filament — file totals
        // (CONTRACT.md §C.1): header grams/minutes, E-sum
        // length, and the header's own density/diameter.
        double? headerGrams = null, density = null, diameter = null, totalMinutes = null, extrudedMm = null;
        bool? relativeExtrusion = null;
        double lastE = 0;
        long lines = 0;
        try
        {
            using var reader = new StreamReader(path);
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                lines++;
                var t = line.Trim();
                if (t.Length == 0)
                    continue;
                // Comment lines: header/settings only, never commands.
                if (t[0] == ';')
                {
                    if (slicer.Length == 0)
                    {
                        var g = GeneratedBy.Match(t);
                        if (g.Success)
                            slicer = g.Groups[1].Value.Trim();
                    }
                    if (layers is null)
                    {
                        var lm = LayersLine.Match(t);
                        if (lm.Success && int.TryParse(lm.Groups[1].Value, out var lv))
                            layers = lv;
                    }
                    // 2026.1119.0710-resume-filament — file
                    // totals from the header (CONTRACT.md §C.1).
                    // The grams line is the slicer's own figure
                    // ("total filament weight [g]"); density /
                    // diameter are the E-sum conversion factors
                    // (first value of each comma list — the
                    // header figure is preferred exactly because
                    // it already accounts for all filaments).
                    // A missing line leaves its field null —
                    // never a default, never a guess.
                    if (headerGrams is null)
                    {
                        var gm = HeaderGramsLine.Match(t);
                        if (gm.Success && double.TryParse(gm.Groups[1].Value,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var gv))
                            headerGrams = gv;
                    }
                    if (totalMinutes is null)
                    {
                        var ttm = TotalTimeLine.Match(t);
                        if (ttm.Success)
                        {
                            var secs = ParseDurationSeconds(ttm.Groups[1].Value);
                            if (secs is not null)
                                totalMinutes = secs.Value / 60.0;
                        }
                    }
                    if (density is null)
                    {
                        var dm = DensityLine.Match(t);
                        if (dm.Success && double.TryParse(dm.Groups[1].Value,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var dv))
                            density = dv;
                    }
                    if (diameter is null)
                    {
                        var dim = DiameterLine.Match(t);
                        if (dim.Success && double.TryParse(dim.Groups[1].Value,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var div))
                            diameter = div;
                    }
                    if (profile.Length == 0)
                    {
                        var pm = ProfileLine.Match(t);
                        if (pm.Success)
                            profile = pm.Groups[1].Value.Trim();
                    }
                    if (headerObject.Length == 0)
                    {
                        var om = ObjectLine.Match(t);
                        if (om.Success)
                            headerObject = om.Groups[1].Value.Trim();
                    }
                    // G-CODE TOOL REMAP (2026.1126.1772-gcode-
                    // tool-remap): the slicer's per-tool /
                    // per-filament header lists. First line of
                    // each kind wins, like every other header
                    // field above; a missing line leaves its
                    // list empty — never a default, never a
                    // guess. filament_map values are ints (1-
                    // based filament indices, per tool);
                    // filament_colour carries a '#' prefix,
                    // stripped and upper-cased here;
                    // nozzle_diameter values are doubles, per
                    // tool (an unparseable entry reads null).
                    if (filamentMap.Count == 0)
                    {
                        var fm = FilamentMapLine.Match(t);
                        if (fm.Success)
                            filamentMap = ParseIntList(fm.Groups[1].Value);
                    }
                    if (filamentTypes.Count == 0)
                    {
                        var ft = FilamentTypeLine.Match(t);
                        if (ft.Success)
                            filamentTypes = ParseStringList(ft.Groups[1].Value);
                    }
                    if (filamentColours.Count == 0)
                    {
                        var fc = FilamentColourLine.Match(t);
                        if (fc.Success)
                            filamentColours = ParseStringList(fc.Groups[1].Value)
                                .Select(c => c.TrimStart('#').ToUpperInvariant()).ToList();
                    }
                    if (nozzleDiameters.Count == 0)
                    {
                        var nd = NozzleDiameterLine.Match(t);
                        if (nd.Success)
                            nozzleDiameters = ParseDoubleList(nd.Groups[1].Value);
                    }
                    // BRIDGE SLICE SERVICE (2026.1128.1774):
                    // the footer's per-filament gram split and
                    // total, and the printer model. First line
                    // of each kind wins, like every other
                    // header field above.
                    if (filamentUsedGrams.Count == 0)
                    {
                        var fg = FilamentUsedGramsLine.Match(t);
                        if (fg.Success)
                            // Unparseable entries read as 0 g so
                            // the per-extruder positions stay
                            // aligned; a 0 g entry is dropped
                            // from the gram plan downstream.
                            filamentUsedGrams = ParseDoubleList(fg.Groups[1].Value)
                                .Select(v => v ?? 0.0).ToList();
                    }
                    if (totalFilamentUsed is null)
                    {
                        var tf = TotalFilamentUsedLine.Match(t);
                        if (tf.Success && double.TryParse(tf.Groups[1].Value,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var tfv))
                            totalFilamentUsed = tfv;
                    }
                    if (printerModel.Length == 0)
                    {
                        var pml = PrinterModelLine.Match(t);
                        if (pml.Success)
                            printerModel = pml.Groups[1].Value.Trim().Trim('"');
                    }
                    if (widthsNote.Length == 0 && t.IndexOf("extrusion width", StringComparison.OrdinalIgnoreCase) >= 0)
                        widthsNote = t.Trim();
                    continue;
                }
                // Trailing slicer-settings lines are not ';'-led in
                // every slicer; catch the profile wherever it appears.
                if (profile.Length == 0)
                {
                    var pm = ProfileLine.Match(t);
                    if (pm.Success)
                        profile = pm.Groups[1].Value.Trim();
                }
                var firstToken = t.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (firstToken.Length == 0)
                    continue;
                var head = firstToken[0];
                var tm = ToolLine.Match(head);
                if (tm.Success)
                {
                    // Bare T command only (head == "T<n>" exactly,
                    // because ToolLine anchors the whole token).
                    // Bambu end-G-code sentinels (T65535 / T65279)
                    // are not tools and never count (2026.1124.1764).
                    if (int.TryParse(tm.Groups[1].Value, out var toolIdx) && IsRealToolIndex(toolIdx)
                        && tools.Count < MaxToolsStored)
                        tools.Add("T" + tm.Groups[1].Value);
                    continue;
                }
                var nm = TempNozzle.Match(t);
                if (nm.Success && double.TryParse(nm.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var nt)
                    && nozzleTemps.Count < MaxNozzleTempsStored
                    && !nozzleTemps.Contains(nt))
                {
                    nozzleTemps.Add(nt);
                    continue;
                }
                var bm = TempBed.Match(t);
                if (bm.Success && bedTemp is null && double.TryParse(bm.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var bt))
                {
                    bedTemp = bt;
                }
                // CHAMBER CHECK (Bridge V2b, §F.46): first M141
                // S value — the chamber target from the material
                // profile. First line wins, like the bed temp.
                var cm = TempChamber.Match(t);
                if (cm.Success && chamberTemp is null && double.TryParse(cm.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var ct2))
                {
                    chamberTemp = ct2;
                }
                // 2026.1119.0710-resume-filament — E-sum
                // (CONTRACT.md §C.1): extrusion mode + positive
                // E deltas. M83 = relative (each G1 E is a
                // delta); M82 = absolute (E is a position,
                // G92 E0 resets the baseline). No mode line
                // seen yet = no E-sum at all — the file's mode
                // is never assumed. Retractions (negative or
                // falling E) contribute nothing.
                if (head == "M83")
                {
                    relativeExtrusion = true;
                }
                else if (head == "M82")
                {
                    relativeExtrusion = false;
                }
                else if (head == "G92")
                {
                    var g92 = G92Value.Match(t);
                    if (g92.Success && double.TryParse(g92.Groups[1].Value,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var e0))
                        lastE = e0;
                }
                else if (head == "G1" && relativeExtrusion is not null)
                {
                    var em = ExtrusionValue.Match(t);
                    if (em.Success && double.TryParse(em.Groups[1].Value,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var e))
                    {
                        if (relativeExtrusion.Value)
                        {
                            if (e > 0)
                                extrudedMm = (extrudedMm ?? 0) + e;
                        }
                        else
                        {
                            if (e > lastE)
                                extrudedMm = (extrudedMm ?? 0) + (e - lastE);
                            lastE = e;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new GcodeDeclaration { ParseOk = false, ParseError = TrimReason(ex.Message), LinesScanned = lines };
        }
        if (lines == 0)
            return new GcodeDeclaration { ParseOk = false, ParseError = "File is empty.", LinesScanned = 0 };
        double? slicedNozzle = null;
        if (profile.Length > 0)
        {
            var nm = ProfileNozzle.Match(profile);
            if (nm.Success && double.TryParse(nm.Groups[1].Value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var nz))
                slicedNozzle = nz;
        }
        // 2026.1119.0710-resume-filament — file-total grams:
        // the header figure wins when present; then the
        // footer's own total, then the footer's per-filament
        // split summed; then the E-sum conversion (length ×
        // π × (d/2)² × density / 1000) when the header
        // supplied both factors; else null. A missing density
        // or diameter means no E-sum grams — never a PLA
        // 1.24 / 1.75 mm default. (BRIDGE SLICE SERVICE
        // 2026.1128.1774: the footer fallbacks — Bambu format
        // has no total line, only the per-filament split.)
        double? totalGrams = null;
        var totalGramsBasis = "";
        if (headerGrams is not null)
        {
            totalGrams = headerGrams;
            totalGramsBasis = "header";
        }
        else if (totalFilamentUsed is not null)
        {
            totalGrams = totalFilamentUsed;
            totalGramsBasis = "footer";
        }
        else if (filamentUsedGrams.Count > 0)
        {
            totalGrams = filamentUsedGrams.Sum();
            totalGramsBasis = "footer";
        }
        else if (extrudedMm is not null && density is not null && diameter is not null)
        {
            totalGrams = extrudedMm.Value * Math.PI * Math.Pow(diameter.Value / 2, 2) * density.Value / 1000;
            totalGramsBasis = "e_sum";
        }
        return new GcodeDeclaration
        {
            ParseOk = true,
            ToolsInOrder = tools,
            FirstTool = tools.Count > 0 ? tools[0] : "",
            Slicer = slicer,
            Layers = layers,
            HeaderGrams = headerGrams,
            ExtrudedLengthMm = extrudedMm,
            TotalGrams = totalGrams,
            TotalGramsBasis = totalGramsBasis,
            TotalMinutes = totalMinutes,
            TotalMinutesBasis = totalMinutes is not null ? "header" : "",
            HeaderObject = headerObject,
            WidthsNote = widthsNote,
            BedTemp = bedTemp,
            ChamberTemp = chamberTemp,
            NozzleTemps = nozzleTemps,
            Profile = profile,
            SlicedNozzleMm = slicedNozzle,
            FilamentMap = filamentMap,
            FilamentTypes = filamentTypes,
            FilamentColours = filamentColours,
            NozzleDiameters = nozzleDiameters,
            FilamentUsedGrams = filamentUsedGrams,
            PrinterModel = printerModel,
            LinesScanned = lines,
        };
    }

    /// <summary>Split a comma/semicolon list into trimmed,
    /// non-empty, unquoted strings. SLICE CONFIG COMPLETE
    /// (2026.1129.1779-slice-config-complete): Bambu/Orca
    /// G-code headers join filament_type / filament_colour
    /// with SEMICOLONS ("PLA;PLA;PLA;PLA;TPU"), while the
    /// U1/Orca fixtures — and the old comma-only split —
    /// use commas; the packager, ReadPlateMetadata and the
    /// pre-send verifier all split on ';' already, and
    /// Inspect3mf.SplitList splits on both. The comma-only
    /// split read a real multi-filament Bambu plate's types
    /// as ONE joined entry, so the remap planner's
    /// per-position material check refused every real Bambu
    /// plate ("file material PLA;PLA;PLA;PLA;TPU ... does
    /// not match job PLA") and the colour check read the
    /// joined colours as a contradiction — the 1778 remap
    /// could never fire on a real plate. Both separators,
    /// like SplitList.</summary>
    private static List<string> ParseStringList(string s) => s.Split(',', ';')
        .Select(p => p.Trim().Trim('"'))
        .Where(p => p.Length > 0)
        .ToList();

    /// <summary>Split a comma/semicolon list into ints; an
    /// unparseable entry is skipped (a map entry that is not
    /// a number carries no filament index). Both separators
    /// — same 1779 reason as ParseStringList (Bambu joins
    /// filament_map with commas, but the packager already
    /// accepts both).</summary>
    private static List<int> ParseIntList(string s)
    {
        var list = new List<int>();
        foreach (var p in s.Split(',', ';'))
        {
            if (int.TryParse(p.Trim(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var v))
                list.Add(v);
        }
        return list;
    }

    /// <summary>Split a comma/semicolon list into doubles,
    /// one entry per value; an unparseable entry reads as
    /// null, never guessed. Both separators — same 1779
    /// reason as ParseStringList.</summary>
    private static List<double?> ParseDoubleList(string s)
    {
        var list = new List<double?>();
        foreach (var p in s.Split(',', ';'))
        {
            if (double.TryParse(p.Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v))
                list.Add(v);
            else
                list.Add(null);
        }
        return list;
    }

    /// <summary>Parse a "1h 19m 19s" duration to seconds, or
    /// null when nothing parses.</summary>
    private static double? ParseDurationSeconds(string s)
    {
        double total = 0;
        var found = false;
        foreach (Match m in DurationPart.Matches(s))
        {
            if (!double.TryParse(m.Groups[1].Value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v))
                continue;
            found = true;
            total += m.Groups[2].Value.ToLowerInvariant() switch
            {
                "h" => v * 3600,
                "m" => v * 60,
                _ => v,
            };
        }
        return found ? total : null;
    }

    /// <summary>Normalize a dashboard ams_slot value to a tool
    /// index, or null when it cannot be mapped. "T1" maps to 1.
    /// A bare integer N maps to N-1 (legacy free text: an
    /// operator-typed 1-based slot number — the Oct 30 collar
    /// job carried Plate/AMS "1" for a file that hard-selects
    /// T0). The dashboard's own slot labels "A1".."A4" (and
    /// "AMS A2") map the same way (A1 -> 0). The canonical
    /// live wire value is the 0-based tool index (contract
    /// §F.3, bridge 1765): a live slot id "1" IS tool 1, and
    /// ams_slot_a_form("1") = "A2" maps back to 1 here.
    /// Anything else (blank, free text) maps to null =
    /// unknown, never guessed. A wrong mapping can only HOLD
    /// a job (safe direction), never mis-start one.</summary>
    public static int? SlotToToolIndex(string? amsSlot)
    {
        if (string.IsNullOrWhiteSpace(amsSlot))
            return null;
        var s = amsSlot.Trim();
        var tm = Regex.Match(s, @"^T(\d+)$", RegexOptions.IgnoreCase);
        if (tm.Success && int.TryParse(tm.Groups[1].Value, out var ti))
            return ti;
        if (int.TryParse(s, out var n) && n >= 1 && n <= 16)
            return n - 1;
        var am = Regex.Match(s, @"^(?:AMS\s+)?A(\d+)$", RegexOptions.IgnoreCase);
        if (am.Success && int.TryParse(am.Groups[1].Value, out var an) && an >= 1 && an <= 16)
            return an - 1;
        return null;
    }

    /// <summary>MULTI-TRAY (2026.1203.1790-multi-tray):
    /// normalize a dashboard ams_slots array — one slot label
    /// per filament position, parallel to the plate's filament
    /// positions — to per-position tool indices. Entry i is the
    /// tray for filament position i, or null when that entry is
    /// blank or unmappable (same per-entry rule as
    /// SlotToToolIndex). A null/empty array returns an empty
    /// array (no multi-tray spec). Never throws.</summary>
    public static int?[] SlotsToToolIndexes(string[]? amsSlots)
    {
        if (amsSlots is null || amsSlots.Length == 0)
            return Array.Empty<int?>();
        var map = new int?[amsSlots.Length];
        for (var i = 0; i < amsSlots.Length; i++)
            map[i] = SlotToToolIndex(amsSlots[i]);
        return map;
    }

    /// <summary>Tool index of a "T<n>" token, or null.</summary>
    public static int? ToolToIndex(string? tool)
    {
        if (string.IsNullOrWhiteSpace(tool))
            return null;
        var m = Regex.Match(tool.Trim(), @"^T(\d+)$", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var i) ? i : null;
    }

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): one
    /// entry of the per-slot gram plan — the contract between
    /// slicing and the spool ledger. Slot is the tool's slot
    /// id ("T0".."T3"); Tool is the extruder index; Grams is
    /// the slicer's estimate for that slot.</summary>
    public sealed record GramPlanEntry(string Slot, int Tool, double Grams, string Material, string Color);

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774): build
    /// the per-slot gram plan from a parsed G-code file. Per-
    /// slot grams come from the footer's per-filament
    /// `filament used [g]` split, indexed by extruder; the
    /// slot is the tool ("T0".."T3"), the material/color come
    /// from the header filament_type/filament_colour via
    /// filament_map. The same slot used by two filaments is
    /// summed. If the footer has no split, everything goes
    /// on the first slot ("better than not booking at all").
    /// Entries with 0 g are dropped. An unparseable file
    /// yields an empty plan, never a guess.</summary>
    public static List<GramPlanEntry> BuildGramPlan(GcodeDeclaration decl)
    {
        var plan = new List<GramPlanEntry>();
        if (!decl.ParseOk)
            return plan;
        var perSlot = new Dictionary<string, GramPlanEntry>(StringComparer.OrdinalIgnoreCase);
        void Add(int tool, double grams)
        {
            if (grams <= 0)
                return;
            var filamentIdx = decl.FilamentMap.Count > tool && tool >= 0
                ? decl.FilamentMap[tool] - 1
                : tool;
            var material = filamentIdx >= 0 && filamentIdx < decl.FilamentTypes.Count
                ? decl.FilamentTypes[filamentIdx] : "";
            var color = filamentIdx >= 0 && filamentIdx < decl.FilamentColours.Count
                ? decl.FilamentColours[filamentIdx] : "";
            var slot = "T" + tool;
            if (perSlot.TryGetValue(slot, out var existing))
            {
                perSlot[slot] = existing with { Grams = Math.Round(existing.Grams + grams, 2) };
            }
            else
            {
                perSlot[slot] = new GramPlanEntry(slot, tool, Math.Round(grams, 2), material, color);
            }
        }
        if (decl.FilamentUsedGrams.Count > 0)
        {
            for (var i = 0; i < decl.FilamentUsedGrams.Count; i++)
                Add(i, decl.FilamentUsedGrams[i]);
        }
        else if (decl.TotalGrams is not null)
        {
            Add(0, decl.TotalGrams.Value);
        }
        return perSlot.Values.OrderBy(e => e.Tool).ToList();
    }

    private static string TrimReason(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
