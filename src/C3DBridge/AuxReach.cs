// C3D Print Bridge — X2D aux-nozzle reach + AMS-unit plumbing
// (2026.1204.1798-aux-reach, Marlena Dec 4, 2026).
//
// THE RULE: on the shop X2D, AMS2 (unit B) is on the AUX feeder
// (right/Bowden nozzle). The aux nozzle cannot reach the leftmost
// strip of the build plate. When a job is picked up for a filament
// that lives on AMS2, the system needs a SAFETY CHECK: if the
// sliced plate's geometry does not fit the aux nozzle's reachable
// area, AUTO RE-SLICE to fit. Never send a print the nozzle
// cannot reach.
//
// QUANTIFIED REACH (verified, do not re-derive — Bambu Lab X2D
// product page: main 256x256x260, auxiliary 235.5x256x256; X2D
// User Manual v1.0 p.74-93: "objects placed in this area can
// only be printed with the main hotend"; Bambu Studio itself
// errors on aux-placement conflicts; forum: "you are not able
// to use like 20mm of the build plate with the right nozzle"):
//   Main (left) nozzle: 256 x 256 x 260 mm (full plate).
//   Aux (right) nozzle: 235.5 x 256 x 256 mm.
//   Strip: 256 - 235.5 = 20.5 mm on the LEFT side of the plate
//   ("Left nozzle only area" in Bambu Studio's Prepare page).
//   Aux reachable: X in [20.5, 256] mm, Y in [0, 256] mm,
//   Z <= 256 mm.
//
// SAFETY MARGIN: the gate uses AuxGateMinXmm = 21.0 mm — the
// 20.5 mm physical edge plus a 0.5 mm margin. The margin is
// explicit (AuxReachMarginMm) because the slicer's own boundary
// is fuzzy at the tenth of a millimetre (wall offsets, brim,
// first-layer squish): a model whose toolpaths start at exactly
// 20.5 mm is too close to the edge to trust. The margin is
// pinned here and in the aux-reach harness; changing it means
// changing this constant and the harness together. Z gets no
// margin: the 256 mm height limit is exact (AuxNozzleMaxZmm).
//
// PLUMBING (shop fact, stored as data, never hardcoded as the
// only truth): X2D AMS unit A (ams_id 0) feeds main/left nozzle
// 1; AMS unit B (ams_id 1) feeds aux/right nozzle 2. No
// Filament Track Switch is confirmed on the shop X2D — if one
// ever appears, the map changes, so the map is per-printer data
// (the dashboard publishes `ams_nozzle_map` on the printer
// record in machine-config; the bridge reads it into
// PrinterConfig and the BambuAdapter), defaulting on X2D to
// 0->1, 1->2. Numbering precedent: tray = ams_id*4 + slot;
// tray -> ams_id = tray/4 (the 1797 DryStartGate reading
// `print.ams.tray_now`).
//
// WIRE SHAPE for `ams_nozzle_map` (CONTRACT.md Sec. Q.1): a
// JSON object keyed by AMS unit id, values are nozzle numbers
// (1 = main, 2 = aux): {"0": 1, "1": 2}. PHP TRAP: a PHP array
// array(0 => 1, 1 => 2) json_encodes as the LIST [1, 2], not
// the object — the dashboard must force the object form
// (JSON_FORCE_OBJECT or string keys), or the bridge reads no
// map and falls back to the X2D default.
//
// WHAT LIVES HERE (shared by the pre-send verifier, the slice
// engine, and the adapter — one copy, never three):
//   * the reach constants above;
//   * the plumbing-map parse + X2D default + tray/AMS labels;
//   * the per-tool G-code extrusion extents (the ground truth
//     for reach: G1 extrusion moves per bare-T tool, M82/M83
//     aware, G92 aware, sentinels ignored);
//   * the plate-bounds fallback (Metadata/plate_N.json bbox
//     + plate statistics max layer Z);
//   * the shared aux-position reach verdict;
//   * the printable_area shift (the reach-constrained re-slice:
//     the slicer's arrange origin moves +X by narrowing the
//     printer preset's printable_area to the reachable area).

using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>X2D aux-nozzle reach + AMS-unit plumbing
/// (2026.1204.1798-aux-reach). Pure helpers: no I/O except
/// the stream/zip reads named on the methods, never throws
/// (a failure comes back as a null/error, never an
/// exception).</summary>
public static class AuxReach
{
    /// <summary>Physical left edge of the aux nozzle's
    /// reach (mm): the 20.5 mm "Left nozzle only area".</summary>
    public const double AuxNozzleMinXmm = 20.5;
    /// <summary>Safety margin (mm) added to the physical
    /// edge for the gate: see the header note.</summary>
    public const double AuxReachMarginMm = 0.5;
    /// <summary>Gate threshold (mm): an aux toolpath must
    /// start at or right of this X. 20.5 + 0.5.</summary>
    public const double AuxGateMinXmm = AuxNozzleMinXmm + AuxReachMarginMm;
    /// <summary>Aux nozzle max height (mm): 256, no
    /// margin (the limit is exact).</summary>
    public const double AuxNozzleMaxZmm = 256.0;
    /// <summary>Width the aux nozzle can reach on the X
    /// axis (mm): 256 - 20.5.</summary>
    public const double AuxReachableWidthMm = 235.5;
    /// <summary>Main nozzle max height (mm), for
    /// reference only — main positions are unaffected by
    /// the reach gate (full 256x256x260).</summary>
    public const double MainNozzleMaxZmm = 260.0;
    /// <summary>Physical nozzle id of the aux (right)
    /// nozzle in project_settings.config terms.</summary>
    public const int AuxPhysicalNozzle = 0;
    /// <summary>Physical nozzle id of the main (left)
    /// nozzle in project_settings.config terms.</summary>
    public const int MainPhysicalNozzle = 1;
    /// <summary>Logical extruder number of the aux nozzle
    /// (header filament_map values are 1-based).</summary>
    public const int AuxLogicalExtruder = 2;
    /// <summary>Logical extruder number of the main
    /// nozzle.</summary>
    public const int MainLogicalExtruder = 1;
    /// <summary>External-spool tray number (vt_tray):
    /// the external spool feeds the aux nozzle.</summary>
    public const int ExternalSpoolTray = 254;
    /// <summary>No-tray marker.</summary>
    public const int NoTray = 255;

    // ---- Plumbing map ----

    /// <summary>The X2D default plumbing (shop fact):
    /// AMS unit 0 feeds nozzle 1 (main), unit 1 feeds
    /// nozzle 2 (aux). Used when the dashboard sends no
    /// map (old-dashboard compat) on a dual-nozzle
    /// printer. Never the only source: a served map
    /// always wins.</summary>
    public static IReadOnlyDictionary<int, int> DefaultDualNozzleMap { get; } =
        new Dictionary<int, int> { [0] = 1, [1] = 2 };

    /// <summary>Parse a dashboard-served `ams_nozzle_map`
    /// (object {"0": 1, "1": 2}, keys = AMS unit ids as
    /// strings, values = nozzle numbers 1/2). Entries with
    /// an unparseable unit, or a nozzle outside 1..2, are
    /// dropped, never guessed. Null / empty / fully
    /// invalid reads as an empty map (the caller applies
    /// the default, never this method).</summary>
    public static Dictionary<int, int> ParseServedMap(Dictionary<string, int>? served)
    {
        var map = new Dictionary<int, int>();
        if (served is null) return map;
        foreach (var (key, nozzle) in served)
        {
            if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unit))
                continue;
            if (nozzle < 1 || nozzle > 2) continue;
            map[unit] = nozzle;
        }
        return map;
    }

    /// <summary>The effective plumbing map for a printer:
    /// the served map when it has any usable entry, else
    /// the X2D default on a dual-nozzle printer, else
    /// empty (a single-nozzle printer has no aux unit to
    /// map). The served map wins whole — a partial served
    /// map is NOT merged with the default, so a unit the
    /// dashboard did not name stays unknown and the
    /// routing check fails closed on it, rather than
    /// silently assuming the old plumbing.</summary>
    public static IReadOnlyDictionary<int, int> EffectiveMap(Dictionary<string, int>? served, bool dualNozzle)
    {
        var parsed = ParseServedMap(served);
        if (parsed.Count > 0) return parsed;
        return dualNozzle ? DefaultDualNozzleMap : new Dictionary<int, int>();
    }

    /// <summary>Nozzle (1/2) an AMS unit feeds, or null
    /// when the map names no nozzle for the unit.</summary>
    public static int? NozzleForUnit(IReadOnlyDictionary<int, int> map, int amsId)
        => map is not null && map.TryGetValue(amsId, out var nozzle) ? nozzle : null;

    /// <summary>AMS unit feeding a nozzle, or null when no
    /// unit in the map feeds it.</summary>
    public static int? UnitForNozzle(IReadOnlyDictionary<int, int> map, int nozzle)
    {
        if (map is null) return null;
        foreach (var (unit, n) in map)
            if (n == nozzle) return unit;
        return null;
    }

    /// <summary>AMS unit id of a tray number (tray =
    /// ams_id*4 + slot). 254/255 have no unit (external /
    /// none) — null, never a computed unit.</summary>
    public static int? AmsIdForTray(int tray)
        => tray is >= 0 and < 254 ? tray / 4 : null;

    /// <summary>Operator label for a tray number: "B4"
    /// (unit B, slot 4), "A1", "the external spool (tray
    /// 254)", "tray 255 (none)" for the markers, "tray N"
    /// for anything else (e.g. an AMS-HT tray number the
    /// letter scheme does not cover).</summary>
    public static string TrayLabel(int tray)
    {
        if (tray == ExternalSpoolTray) return "the external spool (tray 254)";
        if (tray == NoTray) return "tray 255 (none)";
        var amsId = AmsIdForTray(tray);
        if (amsId is null) return $"tray {tray}";
        var unit = amsId.Value;
        var slot = tray % 4 + 1;
        if (unit < 0 || unit > 25) return $"tray {tray} (AMS unit {unit + 1}, slot {slot})";
        return $"{(char)('A' + unit)}{slot}";
    }

    /// <summary>Operator label for an AMS unit id:
    /// "AMS2" (unit 1), "AMS1" (unit 0). The number is
    /// 1-based, matching the dashboard's AMS1/AMS2
    /// naming.</summary>
    public static string AmsUnitLabel(int amsId) => $"AMS{amsId + 1}";

    /// <summary>Nozzle name for a reason string:
    /// "nozzle 1 (main)" / "nozzle 2 (aux)".</summary>
    public static string NozzleName(int nozzle)
        => nozzle == AuxLogicalExtruder ? "nozzle 2 (aux)" : $"nozzle {nozzle} (main)";

    // ---- Per-tool G-code extents (the reach ground truth) ----

    /// <summary>Extrusion extents of one G-code tool
    /// (one bare-T value = one filament position on a
    /// Bambu plate). MinX/MaxX cover extrusion moves
    /// only — travels never count (a nozzle may travel
    /// over the unreachable strip; it must not EXTRUDE
    /// there). MinY/MaxY are the same for Y (null when
    /// no Y was ever set before an extrusion — the
    /// file_parsed plate-geometry report needs Y too,
    /// §C.1). MaxZ is the highest Z at an extrusion
    /// move, or null when no Z was ever set before an
    /// extrusion (unknown, never 0). Moves counts the
    /// extrusion moves seen.</summary>
    public sealed record ToolExtents(double MinX, double MaxX, double? MinY, double? MaxY, double? MaxZ, int Moves);

    private static readonly Regex AxisValue =
        new(@"([XYZE])(-?\d*\.?\d+)", RegexOptions.Compiled);
    private static readonly Regex BareTool =
        new(@"^T(\d+)$", RegexOptions.Compiled);

    /// <summary>A G-code command word at the start of a
    /// code line: the word itself, or the word followed by
    /// whitespace or a letter (packed form, e.g. "G1X100").
    /// A digit after the word means a LONGER command
    /// number (G10 is not G1), so it never matches.</summary>
    private static bool IsCommand(string code, string cmd)
        => code.Length == cmd.Length
            ? string.Equals(code, cmd, StringComparison.Ordinal)
            : code.StartsWith(cmd, StringComparison.Ordinal)
                && (char.IsWhiteSpace(code[cmd.Length]) || char.IsLetter(code[cmd.Length]));

    /// <summary>Read per-tool extrusion extents from a
    /// G-code stream (the embedded Metadata/plate_1.gcode
    /// of a plate, or a plain sliced G-code file).
    /// Streaming: one line at a time, never loads the
    /// file. Rules (proven against real Orca/Bambu
    /// G-code on this VM, Dec 4, 2026):
    ///   * a bare-T line (first token exactly T+digits)
    ///     selects the tool; T65535/T65279 sentinels are
    ///     not tools (GcodeFileParser.IsRealToolIndex);
    ///     before any T, tool 0 is current.
    ///   * M83 = relative E (any positive E on a G1
    ///     extrudes — Bambu plates run M83); M82 =
    ///     absolute E (extrudes when E rises past the
    ///     last seen E); G92 E sets the absolute datum.
    ///     Default is absolute (Marlin) until an M82/M83
    ///     is seen.
    ///   * current Z comes from any G0/G1 Z; only the Z
    ///     at an extrusion move counts toward MaxZ (a
    ///     Z-hop travel must not inflate the height).
    ///   * G130 prime lines, travels, retractions and
    ///     comments never count as extrusion.
    /// Never throws: an unreadable stream reads as no
    /// extents (empty map).</summary>
    public static IReadOnlyDictionary<int, ToolExtents> ReadToolExtents(TextReader reader)
    {
        var byTool = new Dictionary<int, (double MinX, double MaxX, double? MinY, double? MaxY, double? MaxZ, int Moves)>();
        try
        {
            var currentTool = 0;
            var relativeE = false;
            var curE = 0.0;
            var curZ = 0.0;
            var haveZ = false;
            var curY = 0.0;
            var haveY = false;
            string? raw;
            while ((raw = reader.ReadLine()) is not null)
            {
                var code = StripComment(raw).Trim();
                if (code.Length == 0) continue;
                var toolMatch = BareTool.Match(code);
                if (toolMatch.Success && int.TryParse(toolMatch.Groups[1].Value,
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var tool)
                    && GcodeFileParser.IsRealToolIndex(tool))
                {
                    currentTool = tool;
                    continue;
                }
                if (IsCommand(code, "M83"))
                {
                    relativeE = true;
                    continue;
                }
                if (IsCommand(code, "M82"))
                {
                    relativeE = false;
                    continue;
                }
                if (IsCommand(code, "G92"))
                {
                    var e = AxisValueFor(code, 'E');
                    if (e.HasValue) curE = e.Value;
                    continue;
                }
                var isMove = IsCommand(code, "G1") || IsCommand(code, "G0");
                if (!isMove) continue;
                var isG1 = code[1] == '1';
                var z = AxisValueFor(code, 'Z');
                if (z.HasValue)
                {
                    curZ = z.Value;
                    haveZ = true;
                }
                var y = AxisValueFor(code, 'Y');
                if (y.HasValue)
                {
                    curY = y.Value;
                    haveY = true;
                }
                if (!isG1) continue;
                var x = AxisValueFor(code, 'X');
                var eVal = AxisValueFor(code, 'E');
                if (x is null || eVal is null) continue;
                var extruding = relativeE ? eVal.Value > 0 : eVal.Value > curE;
                if (!relativeE) curE = eVal.Value;
                if (!extruding) continue;
                if (!byTool.TryGetValue(currentTool, out var acc))
                    acc = (x.Value, x.Value, haveY ? curY : null, haveY ? curY : null, haveZ ? curZ : null, 0);
                acc = (Math.Min(acc.MinX, x.Value), Math.Max(acc.MaxX, x.Value),
                    acc.MinY is null ? (haveY ? curY : null) : (haveY ? Math.Min(acc.MinY.Value, curY) : acc.MinY),
                    acc.MaxY is null ? (haveY ? curY : null) : (haveY ? Math.Max(acc.MaxY.Value, curY) : acc.MaxY),
                    acc.MaxZ is null ? (haveZ ? curZ : null) : (haveZ ? Math.Max(acc.MaxZ.Value, curZ) : acc.MaxZ),
                    acc.Moves + 1);
                byTool[currentTool] = acc;
            }
        }
        catch
        {
            // Unreadable stream: no extents, never a throw.
        }
        return byTool.ToDictionary(
            kv => kv.Key,
            kv => new ToolExtents(kv.Value.MinX, kv.Value.MaxX, kv.Value.MinY, kv.Value.MaxY, kv.Value.MaxZ, kv.Value.Moves));
    }

    /// <summary>Union extents across tools (the plate's
    /// overall extrusion box, for the file_parsed plate-
    /// geometry report, §C.1): the min X/Y, max X/Y and
    /// max Z over every tool with extrusion moves. Nulls
    /// when no tool carries extents. Never throws.</summary>
    public static (double? MinX, double? MaxX, double? MinY, double? MaxY, double? MaxZ) PlateExtentsUnion(
        IReadOnlyDictionary<int, ToolExtents>? toolExtents)
    {
        double? minX = null, maxX = null, minY = null, maxY = null, maxZ = null;
        if (toolExtents is null) return (null, null, null, null, null);
        foreach (var ext in toolExtents.Values)
        {
            if (ext.Moves <= 0) continue;
            minX = minX is null ? ext.MinX : Math.Min(minX.Value, ext.MinX);
            maxX = maxX is null ? ext.MaxX : Math.Max(maxX.Value, ext.MaxX);
            if (ext.MinY.HasValue) minY = minY is null ? ext.MinY.Value : Math.Min(minY.Value, ext.MinY.Value);
            if (ext.MaxY.HasValue) maxY = maxY is null ? ext.MaxY.Value : Math.Max(maxY.Value, ext.MaxY.Value);
            if (ext.MaxZ.HasValue) maxZ = maxZ is null ? ext.MaxZ.Value : Math.Max(maxZ.Value, ext.MaxZ.Value);
        }
        return (minX, maxX, minY, maxY, maxZ);
    }

    /// <summary>Union extrusion extents of a plain G-code
    /// file (all tools), for the file_parsed plate-
    /// geometry report (§C.1). All nulls when the file
    /// cannot be read or carries no extrusion move. Never
    /// throws.</summary>
    public static (double? MinX, double? MaxX, double? MinY, double? MaxY, double? MaxZ) ReadFileExtentsUnion(string gcodePath)
    {
        try
        {
            using var reader = new StreamReader(gcodePath);
            return PlateExtentsUnion(ReadToolExtents(reader));
        }
        catch
        {
            return (null, null, null, null, null);
        }
    }

    private static string StripComment(string line)
    {
        var at = line.IndexOf(';');
        return at < 0 ? line : line[..at];
    }

    private static double? AxisValueFor(string code, char axis)
    {
        foreach (Match m in AxisValue.Matches(code))
        {
            if (m.Groups[1].Value[0] != axis) continue;
            if (double.TryParse(m.Groups[2].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var v))
                return v;
            return null;
        }
        return null;
    }

    /// <summary>Read per-tool extents from a plate zip's
    /// embedded G-code (Metadata/plate_N.gcode). Null
    /// when the plate carries no readable G-code entry —
    /// the caller treats that as undeterminable, never
    /// as empty extents.</summary>
    public static IReadOnlyDictionary<int, ToolExtents>? ReadToolExtentsFromPlateZip(ZipArchive zip, int plate)
    {
        try
        {
            var entry = zip.GetEntry($"Metadata/plate_{plate}.gcode");
            if (entry is null) return null;
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            return ReadToolExtents(reader);
        }
        catch
        {
            return null;
        }
    }

    // ---- Plate-bounds fallback ----

    /// <summary>Plate bounds from the plate's own records
    /// (the fallback when a tool carries no readable
    /// G-code extents): the union of Metadata/plate_N.json
    /// bbox_objects ([x0,y0,x1,y1] per object — 2D, no Z),
    /// and MaxZ from Metadata/plate_N.statistics.json
    /// layers[].z when the plate carries it. Null when the
    /// plate carries no readable bounds at all. Never
    /// throws.</summary>
    public static (double MinX, double MaxX, double MinY, double MaxY, double? MaxZ)? ReadPlateBounds(ZipArchive zip, int plate)
    {
        try
        {
            var jsonEntry = zip.GetEntry($"Metadata/plate_{plate}.json");
            if (jsonEntry is null) return null;
            double? minX = null;
            double? maxX = null;
            double? minY = null;
            double? maxY = null;
            using (var reader = new StreamReader(jsonEntry.Open()))
            using (var doc = JsonDocument.Parse(reader.ReadToEnd()))
            {
                if (!doc.RootElement.TryGetProperty("bbox_objects", out var objs)
                    || objs.ValueKind != JsonValueKind.Array)
                    return null;
                foreach (var obj in objs.EnumerateArray())
                {
                    if (!obj.TryGetProperty("bbox", out var bbox)
                        || bbox.ValueKind != JsonValueKind.Array
                        || bbox.GetArrayLength() < 4)
                        continue;
                    if (!TryJsonDouble(bbox[0], out var x0)
                        || !TryJsonDouble(bbox[1], out var y0)
                        || !TryJsonDouble(bbox[2], out var x1)
                        || !TryJsonDouble(bbox[3], out var y1))
                        continue;
                    minX = minX is null ? x0 : Math.Min(minX.Value, x0);
                    maxX = maxX is null ? x1 : Math.Max(maxX.Value, x1);
                    minY = minY is null ? y0 : Math.Min(minY.Value, y0);
                    maxY = maxY is null ? y1 : Math.Max(maxY.Value, y1);
                }
            }
            if (minX is null || maxX is null || minY is null || maxY is null) return null;
            double? maxZ = null;
            var statsEntry = zip.GetEntry($"Metadata/plate_{plate}.statistics.json");
            if (statsEntry is not null)
            {
                try
                {
                    using var reader = new StreamReader(statsEntry.Open());
                    using var doc = JsonDocument.Parse(reader.ReadToEnd());
                    if (doc.RootElement.TryGetProperty("layers", out var layers)
                        && layers.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var layer in layers.EnumerateArray())
                        {
                            if (layer.TryGetProperty("z", out var zEl)
                                && TryJsonDouble(zEl, out var z))
                                maxZ = maxZ is null ? z : Math.Max(maxZ.Value, z);
                        }
                    }
                }
                catch
                {
                    // Statistics unreadable: X/Y bounds stand, Z unknown.
                }
            }
            return (minX.Value, maxX.Value, minY.Value, maxY.Value, maxZ);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryJsonDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        value = 0;
        return false;
    }

    // ---- Shared aux-position reach verdict ----

    /// <summary>Check one extent pair against the aux
    /// gate: null when it fits, else the diagnosable
    /// violation reason (X first, then Z). Pure, so the
    /// harness pins the exact wording.</summary>
    public static string? ReachViolation(double minX, double? maxZ, double gateMinX = AuxGateMinXmm, double maxZLimit = AuxNozzleMaxZmm)
    {
        if (minX < gateMinX)
            return $"aux toolpaths extend to X={minX:0.#} mm, left of the aux-reachable area (X >= {gateMinX:0.#} mm — the aux nozzle cannot reach the {AuxNozzleMinXmm:0.#} mm strip on the left of the plate, plus the {AuxReachMarginMm:0.#} mm safety margin)";
        if (maxZ.HasValue && maxZ.Value > maxZLimit)
            return $"aux toolpaths reach Z={maxZ.Value:0.#} mm, above the aux nozzle's {maxZLimit:0.#} mm height limit";
        return null;
    }

    /// <summary>The shared aux-reach verdict for one
    /// plate (used by the pre-send verifier's step (2e)
    /// and by the slice engine's post-slice reach
    /// verification — one rule, never two copies).
    /// positionPhysicalNozzle maps every used filament
    /// position to its physical nozzle (0 = aux, 1 =
    /// main — the same chain as the verifier's (2c)).
    /// toolExtents maps bare-T tool (= filament
    /// position) to its extrusion extents. plateBounds
    /// is the union fallback, used ONLY when the plate
    /// has a single used position (then the union IS
    /// that position's bounds — on a multi-position
    /// plate the union cannot be attributed to one
    /// tool). Returns (Ok, ReasonCode, Reason): Ok true
    /// carries ("ok", ""); a violation carries
    /// ("aux-reach", reason); undeterminable extents
    /// carry ("aux-reach-unknown", reason naming the
    /// missing datum). Main-nozzle positions are never
    /// checked (full 256x256x260).</summary>
    public static (bool Ok, string ReasonCode, string Reason) CheckAuxPositionsReach(
        IReadOnlyDictionary<int, int> positionPhysicalNozzle,
        IReadOnlyDictionary<int, ToolExtents>? toolExtents,
        (double MinX, double MaxX, double MinY, double MaxY, double? MaxZ)? plateBounds,
        bool singlePosition)
    {
        foreach (var (pos, physical) in positionPhysicalNozzle)
        {
            if (physical != AuxPhysicalNozzle) continue;
            ToolExtents? ext = null;
            if (toolExtents is not null && toolExtents.TryGetValue(pos, out var found) && found.Moves > 0)
                ext = found;
            if (ext is not null)
            {
                var violation = ReachViolation(ext.MinX, ext.MaxZ);
                if (violation is not null)
                    return (false, "aux-reach",
                        $"Filament position {pos} was sliced for nozzle 2 (aux), but its {violation}. " +
                        "Re-slice with the model shifted into the aux-reachable area, or move the filament to AMS A (main nozzle).");
                continue;
            }
            // No readable toolpath extents for this aux
            // position: the union bounds stand in ONLY for
            // a single-position plate (then they ARE this
            // position's bounds). Anything else is
            // undeterminable — fail closed, naming what is
            // missing, never send blind.
            if (singlePosition && plateBounds.HasValue)
            {
                var bounds = plateBounds.Value;
                // X is determinable from the bounds; Z only
                // when the plate records a max layer height.
                // An X violation is a violation even when Z
                // is unrecorded; an X that fits with no Z
                // still fails closed (a missing height is a
                // missing datum, not a pass).
                if (bounds.MinX < AuxGateMinXmm)
                    return (false, "aux-reach",
                        $"Filament position {pos} was sliced for nozzle 2 (aux), but its plate bounds show aux toolpaths extend to X={bounds.MinX:0.#} mm, left of the aux-reachable area (X >= {AuxGateMinXmm:0.#} mm). " +
                        "Re-slice with the model shifted into the aux-reachable area, or move the filament to AMS A (main nozzle).");
                if (bounds.MaxZ is null)
                    return (false, "aux-reach-unknown",
                        $"Filament position {pos} was sliced for nozzle 2 (aux), but its toolpath extents cannot be determined (no extrusion moves in the plate G-code, and the plate records no max layer height, so the aux height cannot be proven). The send is refused rather than made blind.");
                var violation = ReachViolation(bounds.MinX, bounds.MaxZ);
                if (violation is not null)
                    return (false, "aux-reach",
                        $"Filament position {pos} was sliced for nozzle 2 (aux), but its plate bounds show {violation}. " +
                        "Re-slice with the model shifted into the aux-reachable area, or move the filament to AMS A (main nozzle).");
                continue;
            }
            return (false, "aux-reach-unknown",
                $"Filament position {pos} was sliced for nozzle 2 (aux), but its toolpath extents cannot be determined (no extrusion moves for that tool in the plate G-code, and the plate bounds cannot be attributed to one tool on a multi-position plate). The send is refused rather than made blind.");
        }
        return (true, "ok", "");
    }

    // ---- Reach-constrained re-slice (printable_area shift) ----

    /// <summary>The effective arrange_min_x_mm for a
    /// slice request: null when the request carries no
    /// constraint (absent, zero, negative, NaN — today's
    /// behavior, unshifted); otherwise the requested
    /// value floored UP to the gate threshold (a
    /// dashboard value below 21.0 mm would arrange a
    /// plate the pre-send gate then refuses, so the
    /// bridge never slices below its own gate).</summary>
    public static double? EffectiveArrangeMinX(double? requested)
    {
        if (requested is null || double.IsNaN(requested.Value) || requested.Value <= 0) return null;
        return Math.Max(requested.Value, AuxGateMinXmm);
    }

    /// <summary>Format a bed coordinate for a preset
    /// printable_area entry: "21", "235.5" — invariant,
    /// no trailing zeros, never scientific.</summary>
    public static string FormatCoord(double v)
        => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Read a printer preset's printable_area
    /// as (MinX, MaxX, MinY, MaxY) in mm. Handles BOTH
    /// preset forms: the string form ["0x0","256x0",
    /// "256x256","0x256"] (Orca/Bambu presets) and the
    /// [x, y] array form. Null when the preset has no
    /// usable area. Never throws.</summary>
    public static (double MinX, double MaxX, double MinY, double MaxY)? TryReadPrintableArea(string? presetJson)
    {
        if (string.IsNullOrWhiteSpace(presetJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(presetJson);
            if (!doc.RootElement.TryGetProperty("printable_area", out var area)
                || area.ValueKind != JsonValueKind.Array)
                return null;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            var points = 0;
            foreach (var p in area.EnumerateArray())
            {
                double? x = null;
                double? y = null;
                if (p.ValueKind == JsonValueKind.String)
                {
                    var parts = (p.GetString() ?? "").Split('x');
                    if (parts.Length == 2
                        && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sx)
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sy))
                    {
                        x = sx;
                        y = sy;
                    }
                }
                else if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                {
                    if (TryJsonDouble(p[0], out var ax) && TryJsonDouble(p[1], out var ay))
                    {
                        x = ax;
                        y = ay;
                    }
                }
                if (x is null || y is null) continue;
                minX = Math.Min(minX, x.Value);
                maxX = Math.Max(maxX, x.Value);
                minY = Math.Min(minY, y.Value);
                maxY = Math.Max(maxY, y.Value);
                points++;
            }
            if (points < 2 || maxX <= minX || maxY <= minY) return null;
            return (minX, maxX, minY, maxY);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Shift a printer preset's printable_area
    /// so its left edge is minXmm: the slicer's arrange
    /// origin moves +X, and the arranger places every
    /// copy inside the reachable area (proven on real
    /// OrcaSlicer 2.5.0 slices on this VM, Dec 4, 2026:
    /// assemble-list copies center inside the reduced
    /// area; a bare model does the same; a placed
    /// project keeps its positions and the slice FAILS
    /// honestly when the placed model is not fully
    /// inside the area; a model wider than the reduced
    /// area fails with "arrange failed"). The area's
    /// max X / max Y are preserved from the original
    /// preset (never hardcoded to 256 — another printer
    /// may have another bed); the entry form is
    /// preserved (strings stay "21x0", arrays stay
    /// [21, 0]). Every other preset key is untouched.
    /// Returns (NewJson, Error): Error is set when the
    /// preset cannot be read, carries no usable area,
    /// or minXmm leaves no width (minX >= maxX) — then
    /// the slice must not start unshifted.</summary>
    public static (string? NewJson, string? Error) ShiftPrintableArea(string presetJson, double minXmm)
    {
        try
        {
            var root = JsonNode.Parse(presetJson)?.AsObject();
            if (root is null)
                return (null, "printer preset is not a JSON object, so its printable_area cannot be shifted into the aux-reachable area.");
            if (!root.TryGetPropertyValue("printable_area", out var areaNode)
                || areaNode is not JsonArray area || area.Count == 0)
                return (null, "printer preset carries no printable_area, so the aux-reach shift cannot be applied.");
            var areaDims = TryReadPrintableArea(presetJson);
            if (areaDims is null)
                return (null, "printer preset's printable_area cannot be read, so the aux-reach shift cannot be applied.");
            var (origMinX, origMaxX, origMinY, origMaxY) = areaDims.Value;
            if (minXmm >= origMaxX)
                return (null, $"arrange_min_x_mm {FormatCoord(minXmm)} mm leaves no printable width on a {FormatCoord(origMaxX)} mm bed — the model cannot fit the aux-reachable area.");
            var first = area[0];
            var stringForm = first is JsonValue v && v.TryGetValue<string>(out _);
            JsonArray shifted;
            if (stringForm)
            {
                shifted = new JsonArray(
                    $"{FormatCoord(minXmm)}x{FormatCoord(origMinY)}",
                    $"{FormatCoord(origMaxX)}x{FormatCoord(origMinY)}",
                    $"{FormatCoord(origMaxX)}x{FormatCoord(origMaxY)}",
                    $"{FormatCoord(minXmm)}x{FormatCoord(origMaxY)}");
            }
            else
            {
                shifted = new JsonArray(
                    new JsonArray(JsonValue.Create(minXmm), JsonValue.Create(origMinY)),
                    new JsonArray(JsonValue.Create(origMaxX), JsonValue.Create(origMinY)),
                    new JsonArray(JsonValue.Create(origMaxX), JsonValue.Create(origMaxY)),
                    new JsonArray(JsonValue.Create(minXmm), JsonValue.Create(origMaxY)));
            }
            root["printable_area"] = shifted;
            return (root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), null);
        }
        catch (Exception ex)
        {
            return (null, $"printer preset could not be shifted into the aux-reachable area ({ex.GetType().Name}: {ex.Message}).");
        }
    }
}
