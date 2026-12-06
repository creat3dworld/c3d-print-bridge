// C3D Print Bridge — pre-send verification (2026.1117.2136-farm-rewrite, B2).
//
// ARTIFACT-INTEGRITY GATE, NOT A POLICY GATE. This runs in FarmPoller
// after packaging and before UploadFileAsync, and it reads ONLY the
// exact bytes the bridge is about to transmit — the packaged plate
// file, the job's tray, and the printer's live status. It does NOT
// override dashboard assignment or confirmation decisions: the
// dashboard remains the authority for which job goes to which printer
// and whether the bed/AMS confirmations stand. This gate refuses a
// send only when the artifact itself is wrong (not a plate, nozzle
// unfed, mapping length wrong, tray unverified) — the same way the
// bridge already refuses a start when nozzle_mapping cannot be
// derived. Any failure HOLDS the job (ReportHoldAsync with the
// specific reason code) and files an error report; the job stays
// queued, nothing is uploaded, nothing is started.
//
// THREE-WAY RULE (mirrors Safety / EvaluateAmsMatch): a material or
// color comparison is a match, a proven contradiction, or
// incomparable (e.g. a job color name "White" vs the printer's hex
// "FFFFFF"). A contradiction refuses; incomparable passes with a
// note — the dashboard's confirmation stands where the bridge cannot
// compare. Refusing on incomparable would hold every job whose color
// is a name, which is most of them.

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>One pre-send verdict. Ok false always carries a
/// specific ReasonCode (the hold key FarmPoller reports) plus a
/// human Reason. Never throws: a verifier failure refuses closed
/// ("verifier-error"), never passes a job it could not read.</summary>
public sealed record PreSendVerdict
{
    public bool Ok { get; init; }
    /// <summary>Specific hold reason code, e.g.
    /// "plate-not-zip", "nozzle-aux-unfed", "tray-missing".</summary>
    public string ReasonCode { get; init; } = "";
    /// <summary>Human-readable reason for the hold / pass detail.</summary>
    public string Reason { get; init; } = "";
    /// <summary>Pass detail for the log (plate summary).</summary>
    public string Detail { get; init; } = "";
    /// <summary>Project filament count read from the plate.</summary>
    public int FilamentCount { get; init; }
    /// <summary>Plate positions actually used (plate_1.json).</summary>
    public int[] UsedPositions { get; init; } = new[] { 0 };
}

public static class PreSendVerifier
{
    /// <summary>Verify the exact plate bytes about to be sent.
    /// platePath is the packaged .gcode.3mf (or an already-packaged
    /// plate) on local disk. dualNozzle is the target printer's
    /// kind (X2D true, P2S false). trayIndex is the job's AMS tray
    /// (0-based, from GcodeFileParser.SlotToToolIndex) — null
    /// refuses, never defaults to 0. trayMap is the MULTI-TRAY
    /// (2026.1203.1790-multi-tray) per-position tray map — trayMap[i]
    /// is the tray for filament position i, null when that position
    /// has no tray; null means the job is single-tray (trayIndex
    /// applies to every used position, exactly as before). live is
    /// the printer's fresh status from dispatch (AMS slots + aux
    /// feed). enforceAms (GATE TOGGLES, 2026.1126.1770-gate-toggles):
    /// false skips the AMS checks only — the aux-feed checks in
    /// (2c) and the mapped-tray checks in (4) — while the
    /// plate-integrity checks (1), (2a), (2b), (3) still run. The
    /// caller logs the bypass line; this method never logs it.
    /// amsNozzleMap (2026.1204.1798-aux-reach) is the printer's
    /// effective AMS-unit -> nozzle map (BambuAdapter.
    /// AmsNozzleMap — the served map, or the X2D default on a
    /// dual-nozzle printer); null reads as the default on a
    /// dual-nozzle printer, empty elsewhere. It drives the
    /// routing check (2d) only.
    /// Checks, in order: (1) real ZIP plate with plate G-code +
    /// readable config maps; (2) G-code header filament_map present,
    /// every used filament's nozzle FED, and the plate single-filament
    /// for a single-tray job — or, for a multi-tray job, every used
    /// position carrying a tray; (2d) routing consistency (aux-reach,
    /// dual-nozzle only, ALWAYS ON — not gated by enforceAms): the
    /// tray's AMS unit must feed the nozzle the plate sliced for;
    /// (2e) aux reach (aux-reach, dual-nozzle only, ALWAYS ON):
    /// any position on nozzle 2 must have toolpath extents inside
    /// the aux-reachable area (X >= 21.0 mm, Z <= 256 mm); (3)
    /// mapping length == project filament count (the 0x07008012
    /// guard); (4) the mapped tray(s) exist in live AMS state with
    /// matching material (+ color on the single-tray path; a
    /// multi-tray plate carries one color per position and the job
    /// only one color, so the per-position color is the dashboard's
    /// slot assignment, not a bridge comparison — the tray check
    /// there is existence + material).</summary>
    public static PreSendVerdict Verify(string platePath, bool dualNozzle, int? trayIndex,
        string? jobMaterial, string? jobColor, PrinterStatus live, bool enforceAms = true,
        int?[]? trayMap = null, IReadOnlyDictionary<int, int>? amsNozzleMap = null)
    {
        try
        {
            return VerifyCore(platePath, dualNozzle, trayIndex, jobMaterial, jobColor, live, enforceAms, trayMap, amsNozzleMap);
        }
        catch (Exception ex)
        {
            // Fail closed: a verifier that cannot read the plate
            // refuses the send rather than passing it blind.
            return new PreSendVerdict
            {
                Ok = false,
                ReasonCode = "verifier-error",
                Reason = $"Pre-send verification could not read the plate ({ex.GetType().Name}: {ex.Message}); the send is refused rather than made blind.",
            };
        }
    }

    private static PreSendVerdict VerifyCore(string platePath, bool dualNozzle, int? trayIndex,
        string? jobMaterial, string? jobColor, PrinterStatus live, bool enforceAms,
        int?[]? trayMap, IReadOnlyDictionary<int, int>? amsNozzleMap)
    {
        // AUX-REACH PLUMBING (2026.1204.1798-aux-reach): the
        // effective AMS-unit -> nozzle map for the routing
        // check (2d) and the aux-feed reason in (2c). Null
        // reads as the X2D default on a dual-nozzle printer
        // (the adapter already applies the default, so null
        // only arrives from direct callers / the harness).
        var plumbing = amsNozzleMap ?? (dualNozzle
            ? AuxReach.DefaultDualNozzleMap
            : new Dictionary<int, int>());
        // -- (1) Real ZIP plate -------------------------------------
        if (string.IsNullOrWhiteSpace(platePath) || !File.Exists(platePath))
            return Fail("plate-missing", "Plate file does not exist on the shop PC; nothing was uploaded.");
        ZipArchive zip;
        Stream? zipStream;
        try
        {
            zipStream = File.OpenRead(platePath);
            var magic = new byte[2];
            if (zipStream.Read(magic, 0, 2) < 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
            {
                zipStream.Dispose();
                return Fail("plate-not-zip", "File is not a ZIP archive (no PK magic) — it is plain G-code wearing a .gcode.3mf name, not a packaged plate. Re-slice and retry.");
            }
            zipStream.Position = 0;
            try
            {
                zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
            }
            catch
            {
                zipStream.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            return Fail("plate-not-zip", $"Plate could not be opened as a ZIP archive ({ex.GetType().Name}: {ex.Message}).");
        }
        using (zip)
        {
            var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null)
                return Fail("plate-no-gcode", "Plate ZIP carries no Metadata/plate_1.gcode — not a sliced plate.");
            var configEntry = zip.GetEntry("Metadata/project_settings.config")
                ?? zip.GetEntry("project_settings.config");
            if (configEntry is null)
                return Fail("plate-no-config", "Plate carries no project_settings.config — the nozzle mapping cannot be read.");
            var (configMap, physicalMap, mapError) = ReadConfigMaps(configEntry);
            if (mapError is not null)
                return Fail("plate-config-unreadable", mapError);
            if (configMap.Length == 0 || physicalMap.Length == 0)
                return Fail("plate-config-unreadable", "project_settings.config carries an empty filament_map or physical_extruder_map.");

            // -- Plate's own records --------------------------------
            var usedPositions = ReadUsedPositions(zip);
            var sliceInfoCount = ReadSliceInfoFilamentMaps(zip);
            var (headerMap, colourCount, distinctTools) = ReadEmbeddedGcode(gcodeEntry);
            var filamentCount = Math.Max(Math.Max(colourCount, configMap.Length),
                Math.Max(usedPositions.Length == 0 ? 0 : usedPositions.Max() + 1, 1));

            // -- (2a) G-code header filament_map present ------------
            // The packager defaults a missing header map to all-1
            // — that default is an invention, not proof — so the
            // verifier reads the header itself and refuses when
            // the header carries no map.
            if (headerMap.Count == 0)
                return Fail("filament-map-missing",
                    "The plate G-code header carries no filament_map, so the nozzles the plate was sliced for cannot be verified. (A packaged plate whose config map was defaulted to all-1 is unverified, not proof.) Re-slice in Bambu Studio and retry.");
            if (headerMap.Count < filamentCount)
                return Fail("filament-map-incomplete",
                    $"The plate G-code header filament_map has {headerMap.Count} entries for a {filamentCount}-filament project — the plate's own records disagree. Re-slice and retry.");

            // -- (2b) Single-filament plate for a single-tray job --
            // (B1) A plate that uses two filaments cannot print
            // from one AMS tray. Proven two ways: plate_1.json
            // filament_ids, and the distinct bare-T tools in the
            // embedded G-code. The project filament count alone
            // does NOT prove it — a 4-filament project can slice
            // a plate that uses only slot 0 (the router case).
            // MULTI-TRAY (2026.1203.1790-multi-tray): when the
            // job specifies a tray per filament position
            // (trayMap), the plate may use several — but every
            // used position must carry a tray, and the G-code
            // tools must not exceed the declared positions (a
            // tool with no declared position has no tray to map
            // to). The refusal names exactly which positions are
            // missing a tray, so the operator knows what to fix.
            var usedCount = Math.Max(usedPositions.Length, distinctTools);
            if (trayMap is null)
            {
                if (usedCount > 1)
                    return Fail("multi-filament-single-slot",
                        $"Plate uses {usedCount} filaments (positions [{string.Join(",", usedPositions)}], tools in G-code: {distinctTools}) but the job specifies one AMS slot. Multi-filament plates need one tray per filament; the farm sends single-tray jobs only.");
            }
            else
            {
                var missing = usedPositions
                    .Where(p => p < 0 || p >= trayMap.Length || trayMap[p] is null)
                    .ToArray();
                if (missing.Length > 0)
                    return Fail("multi-filament-missing-tray",
                        $"Plate uses {usedCount} filaments (positions [{string.Join(",", usedPositions)}], tools in G-code: {distinctTools}) but the job specifies a tray for only {trayMap.Count(t => t is not null)} of the plate's {usedPositions.Length} used filament position(s). Filament position(s) {string.Join(", ", missing)} have no AMS tray — set one tray per filament position (ams_slots) and retry. Job left queued; nothing was uploaded.");
                if (distinctTools > usedPositions.Length)
                    return Fail("multi-filament-tool-mismatch",
                        $"Plate G-code uses {distinctTools} tools but plate_1.json declares {usedPositions.Length} filament position(s) [{string.Join(",", usedPositions)}] — a tool has no declared position to map a tray to. Re-slice and retry.");
            }

            // -- (2c) Every used filament's nozzle is FED ----------
            // positionPhysical (aux-reach, 2026.1204.1798): the
            // physical nozzle per used position, kept for the
            // routing check (2d) and the reach check (2e) below.
            var positionPhysical = new Dictionary<int, int>();
            foreach (var pos in usedPositions)
            {
                if (pos < 0 || pos >= headerMap.Count)
                    return Fail("nozzle-map-invalid",
                        $"Plate uses filament position {pos}, which the G-code header filament_map does not cover. Re-slice and retry.");
                var logical = headerMap[pos]; // 1-based: 1 = left/main, 2 = right/aux
                if (logical < 1 || logical > 2 || logical - 1 >= physicalMap.Length)
                    return Fail("nozzle-map-invalid",
                        $"Plate filament position {pos} maps to logical extruder {logical}, which the physical_extruder_map does not cover. Re-slice and retry.");
                var physical = physicalMap[logical - 1]; // 0-based physical nozzle id
                if (physical < 0 || physical > 1)
                    return Fail("nozzle-map-invalid",
                        $"Plate filament position {pos} maps to physical nozzle {physical}, which is not a nozzle on this printer. Re-slice and retry.");
                positionPhysical[pos] = physical;
                if (!dualNozzle)
                    continue; // P2S: one nozzle — the tray check below covers the filament.
                if (physical == 1)
                    continue; // Nozzle 1 / main (left): fed by the AMS — the tray check below proves it.
                // Physical 0 on a dual-nozzle printer is nozzle 2 /
                // aux (right). The aux feed is the external spool
                // OR a populated AMS tray on the unit plumbed to
                // the aux nozzle (AMS2 on the shop X2D — 1798),
                // so a nozzle-2 filament without a verified aux
                // feed is refused — Auto grouping at slice time
                // can silently assign a job to the unfed aux
                // nozzle. GATE TOGGLE (2026.1126.1770-gate-
                // toggles): with enforceAms false the aux-feed
                // checks are skipped — the operator bypassed the
                // AMS gate, so an unverified aux feed does not
                // refuse the send.
                if (!enforceAms)
                    continue;
                if (!live.AuxFeedVerified)
                {
                    var auxUnit = AuxReach.UnitForNozzle(plumbing, AuxReach.AuxLogicalExtruder);
                    var auxFeedNote = auxUnit is null
                        ? "no external spool in vt_tray and no AMS unit is plumbed to the aux nozzle"
                        : $"no external spool in vt_tray and no populated tray on {AuxReach.AmsUnitLabel(auxUnit.Value)} (the AMS unit plumbed to the aux nozzle)";
                    return Fail("nozzle-aux-unfed",
                        $"Plate filament position {pos} was sliced for nozzle 2 (aux), but the printer reports no aux feed loaded ({auxFeedNote}). Load the aux feed or re-slice for the main nozzle.");
                }
                if (!string.IsNullOrWhiteSpace(jobMaterial) && !string.IsNullOrWhiteSpace(live.AuxFeedMaterial) &&
                    !Safety.MaterialsMatch(jobMaterial, live.AuxFeedMaterial))
                    return Fail("aux-material-mismatch",
                        $"Plate filament position {pos} was sliced for nozzle 2 (aux), but the aux feed reports material '{live.AuxFeedMaterial}' and the job needs '{jobMaterial}'.");
                if (!string.IsNullOrWhiteSpace(jobColor) && !string.IsNullOrWhiteSpace(live.AuxFeedColor) &&
                    Safety.ColorsContradict(jobColor, live.AuxFeedColor))
                    return Fail("aux-color-mismatch",
                        $"Plate filament position {pos} was sliced for nozzle 2 (aux), but the aux feed reports color '{live.AuxFeedColor}' and the job needs '{jobColor}'.");
            }

            // -- (2d) Routing consistency (aux-reach) --------------
            // (2026.1204.1798-aux-reach, dual-nozzle only, ALWAYS
            // ON — a safety gate, not an AMS-gate check, so
            // enforceAms never skips it.) The tray's AMS unit
            // (tray/4) must feed the nozzle the plate sliced
            // for. The live case: a main-sliced plate + an AMS B
            // tray (or aux-sliced + AMS A) passed every gate
            // before this step — the plate would print from a
            // nozzle its filament cannot reach. Positions with
            // no known tray are skipped: (2b)/(4) already fail
            // closed on those. A tray the map names no nozzle
            // for fails closed too, never assumed.
            if (dualNozzle)
            {
                foreach (var pos in usedPositions)
                {
                    if (!positionPhysical.TryGetValue(pos, out var physical)) continue;
                    var plateNozzle = physical == AuxReach.AuxPhysicalNozzle
                        ? AuxReach.AuxLogicalExtruder : AuxReach.MainLogicalExtruder;
                    int? tray = trayMap is not null
                        ? (pos >= 0 && pos < trayMap.Length ? trayMap[pos] : null)
                        : trayIndex;
                    if (tray is null) continue;
                    if (tray.Value == AuxReach.NoTray) continue;
                    if (tray.Value == AuxReach.ExternalSpoolTray)
                    {
                        // The external spool feeds the aux nozzle.
                        if (plateNozzle != AuxReach.AuxLogicalExtruder)
                            return Fail("aux-route-mismatch",
                                $"Plate filament position {pos} was sliced for {AuxReach.NozzleName(plateNozzle)}, but its tray is the external spool, which feeds the aux nozzle. Re-slice with the filament on the aux nozzle, or load the spool into AMS A (main nozzle).");
                        continue;
                    }
                    var unit = AuxReach.AmsIdForTray(tray.Value);
                    if (unit is null) continue;
                    var expected = AuxReach.NozzleForUnit(plumbing, unit.Value);
                    if (expected is null)
                        return Fail("aux-route-mismatch",
                            $"Plate filament position {pos} was sliced for {AuxReach.NozzleName(plateNozzle)}, but its tray {AuxReach.TrayLabel(tray.Value)} is on {AuxReach.AmsUnitLabel(unit.Value)} and the plumbing map (ams_nozzle_map) names no nozzle for that unit, so the routing cannot be verified. The send is refused rather than made blind.");
                    if (expected.Value != plateNozzle)
                    {
                        var moveUnit = AuxReach.UnitForNozzle(plumbing, plateNozzle);
                        var moveHint = moveUnit is null ? "" : $" or move the spool to {AuxReach.AmsUnitLabel(moveUnit.Value)}";
                        return Fail("aux-route-mismatch",
                            $"Plate filament position {pos} was sliced for {AuxReach.NozzleName(plateNozzle)}, but its tray {AuxReach.TrayLabel(tray.Value)} is on {AuxReach.AmsUnitLabel(unit.Value)}, which feeds {AuxReach.NozzleName(expected.Value)}. Re-slice with the filament on {AuxReach.NozzleName(expected.Value)}{moveHint}.");
                    }
                }
            }

            // -- (2e) Aux reach (aux-reach) ------------------------
            // (2026.1204.1798-aux-reach, dual-nozzle only, ALWAYS
            // ON — same safety gate as (2d).) Any used position
            // on nozzle 2 (aux) must have toolpath extents
            // inside the aux-reachable area (X >= 21.0 mm, Z <=
            // 256 mm). The extents come from the plate's own
            // G-code per tool, falling back to the plate's
            // recorded bounds for a single-position plate; when
            // neither can be determined the send fails closed
            // ("aux-reach-unknown"), never blind. Main-nozzle
            // positions are unaffected (full 256x256x260).
            // Read lazily: only when an aux position exists, so
            // a main-only plate never pays for a second G-code
            // read.
            if (dualNozzle && positionPhysical.Values.Any(p => p == AuxReach.AuxPhysicalNozzle))
            {
                var toolExtents = AuxReach.ReadToolExtentsFromPlateZip(zip, 1);
                var plateBounds = AuxReach.ReadPlateBounds(zip, 1);
                var (reachOk, reachCode, reachReason) = AuxReach.CheckAuxPositionsReach(
                    positionPhysical, toolExtents, plateBounds, usedPositions.Length == 1);
                if (!reachOk)
                    return Fail(reachCode, reachReason);
            }

            // -- (3) Mapping length == project filament count ------
            // (the 0x07008012 guard: a mapping shorter than the
            // project count makes the printer pause at 0% with
            // "Failed to obtain the AMS mapping table"). The
            // project count comes from the plate's own
            // slice_info.config filament_maps; without it, the
            // config filament_map length is the count.
            var projectCount = sliceInfoCount > 0 ? sliceInfoCount : configMap.Length;
            if (projectCount != filamentCount)
                return Fail("mapping-length",
                    $"Plate records disagree on the project filament count: slice_info/config says {projectCount}, the G-code header says {filamentCount}. The ams_mapping the bridge would send would be length {filamentCount} for a {projectCount}-filament project — the printer refuses that with print_error 0x07008012. Re-slice and retry.");

            // -- (4) Mapped tray(s) exist in live AMS state ------
            // GATE TOGGLE (2026.1126.1770-gate-toggles): with
            // enforceAms false the whole tray block is skipped —
            // a null tray, no live trays, a missing tray, or a
            // material/color contradiction never refuses. The
            // pass detail then says the tray checks were
            // bypassed, never that a tray was verified.
            // LIVE-COLOR RESLICE (2026.1126.1771-live-color-
            // reslice): when the mapped tray contradicts the
            // job (or is missing from the live report), say
            // where the filament actually lives right now — the
            // job's slot is stale, not the filament missing.
            // The refusal stands (the plate is still sliced for
            // the wrong tray); only the reason gains the live
            // head, so the operator can see that a re-slice for
            // that tray (or a slot correction) is the fix.
            // MULTI-TRAY (2026.1203.1790-multi-tray): every used
            // position's tray is verified — it must exist in
            // live AMS state and its material must match the job
            // material. The per-position COLOR is NOT checked:
            // the job carries one color for a multi-color plate,
            // so the bridge cannot compare it per position —
            // the dashboard's per-position slot assignment IS
            // the color decision, and the single-tray color
            // contradiction check would false-refuse every
            // multi-color job. A wrong material still refuses
            // (the print-breaking case); a wrong color is the
            // operator's explicit slot choice.
            AmsSlot? slot = null;
            string? multiTrayDetail = null;
            if (enforceAms)
            {
                if (trayMap is null)
                {
                    if (trayIndex is null)
                        return Fail("ams-slot-unknown",
                            "The job specifies no AMS slot that maps to a tray, so the mapped tray cannot be verified against live AMS state. Set the job's AMS slot; the bridge never defaults to tray 0.");
                    var slots = live.Ams?.Slots ?? new List<AmsSlot>();
                    if (slots.Count == 0)
                        return Fail("ams-unknown",
                            $"Live AMS state reports no populated trays, so tray {trayIndex.Value} cannot be verified. The printer may not be reporting AMS data right now — retry once it does.");
                    slot = slots.FirstOrDefault(s =>
                        string.Equals((s.Slot ?? "").Trim(), trayIndex.Value.ToString(), StringComparison.Ordinal));
                    if (slot is null)
                        return Fail("tray-missing",
                            $"Tray {trayIndex.Value} is not among the printer's live AMS trays ({string.Join(",", slots.Select(s => s.Slot))}). The job's slot does not exist on the printer right now.{LiveHeadNote(jobMaterial, jobColor, live, trayIndex.Value)}");
                    // U1 STALE-RFID HARDENING (2026.1206.1808-
                    // u1-rfid-hardening): a send pinned to a
                    // stale tray is refused, naming the
                    // conflict — a blank material/colour on
                    // the tray would otherwise pass as
                    // "unreported" (the dashboard-
                    // confirmation-stands rule below), which
                    // would let a job print on a toolhead
                    // whose filament is unknown. The fix is
                    // the printer-card correction, named here.
                    if (slot.Stale)
                        return Fail("tray-stale",
                            $"Live AMS tray {trayIndex.Value} has a stale RFID read — one spool cannot be in two toolheads. Set this toolhead's filament on the dashboard printer card to correct it; the job stays queued until then.");
                    if (!string.IsNullOrWhiteSpace(jobMaterial) && !string.IsNullOrWhiteSpace(slot.Material) &&
                        !Safety.MaterialsMatch(jobMaterial, slot.Material))
                        return Fail("tray-material-mismatch",
                            $"Live AMS tray {trayIndex.Value} reports material '{slot.Material}', but the job needs '{jobMaterial}'.{LiveHeadNote(jobMaterial, jobColor, live, trayIndex.Value)}");
                    if (!string.IsNullOrWhiteSpace(jobColor) && !string.IsNullOrWhiteSpace(slot.Color) &&
                        Safety.ColorsContradict(jobColor, slot.Color))
                        return Fail("tray-color-mismatch",
                            $"Live AMS tray {trayIndex.Value} reports color '{slot.Color}', but the job needs '{jobColor}'.{LiveHeadNote(jobMaterial, jobColor, live, trayIndex.Value)}");
                }
                else
                {
                    var slots = live.Ams?.Slots ?? new List<AmsSlot>();
                    if (slots.Count == 0)
                        return Fail("ams-unknown",
                            $"Live AMS state reports no populated trays, so the {usedPositions.Length} trays this plate needs cannot be verified. The printer may not be reporting AMS data right now — retry once it does.");
                    var traySummaries = new List<string>();
                    foreach (var pos in usedPositions)
                    {
                        var t = trayMap[pos]!.Value;
                        var posSlot = slots.FirstOrDefault(s =>
                            string.Equals((s.Slot ?? "").Trim(), t.ToString(), StringComparison.Ordinal));
                        if (posSlot is null)
                            return Fail("tray-missing",
                                $"Filament position {pos} maps to tray {t}, which is not among the printer's live AMS trays ({string.Join(",", slots.Select(s => s.Slot))}). The job's slot for that position does not exist on the printer right now.");
                        // U1 STALE-RFID HARDENING (2026.1206.1808-
                        // u1-rfid-hardening): same stale-tray
                        // refusal as the single-tray path above
                        // — a stale tray never passes as
                        // "unreported".
                        if (posSlot.Stale)
                            return Fail("tray-stale",
                                $"Filament position {pos} (tray {t}) has a stale RFID read — one spool cannot be in two toolheads. Set this toolhead's filament on the dashboard printer card to correct it; the job stays queued until then.");
                        if (!string.IsNullOrWhiteSpace(jobMaterial) && !string.IsNullOrWhiteSpace(posSlot.Material) &&
                            !Safety.MaterialsMatch(jobMaterial, posSlot.Material))
                            return Fail("tray-material-mismatch",
                                $"Filament position {pos} (tray {t}) reports material '{posSlot.Material}', but the job needs '{jobMaterial}'.");
                        traySummaries.Add($"{pos}->tray {t} ({posSlot.Material} {posSlot.Color})");
                    }
                    multiTrayDetail = string.Join(", ", traySummaries);
                }
            }

            var notes = new List<string>();
            if (slot is not null)
            {
                if (!string.IsNullOrWhiteSpace(jobColor) && !string.IsNullOrWhiteSpace(slot.Color) &&
                    !Safety.ColorsMatch(jobColor, slot.Color))
                    notes.Add("tray color incomparable (name vs hex); dashboard confirmation stands");
                if (!string.IsNullOrWhiteSpace(jobMaterial) && string.IsNullOrWhiteSpace(slot.Material))
                    notes.Add("tray material unreported; dashboard confirmation stands");
            }
            if (multiTrayDetail is not null)
                notes.Add("tray colors per dashboard slot assignment");
            return new PreSendVerdict
            {
                Ok = true,
                ReasonCode = "ok",
                Reason = "Plate verified.",
                Detail = $"plate valid: {filamentCount} filament(s), used [{string.Join(",", usedPositions)}]"
                    + (multiTrayDetail is not null
                        ? $", trays [{multiTrayDetail}]"
                        : slot is not null
                            ? $", tray {trayIndex!.Value} ({slot.Material} {slot.Color})"
                            : ", tray checks bypassed by dashboard toggle")
                    + (notes.Count > 0 ? " — " + string.Join("; ", notes) : ""),
                FilamentCount = filamentCount,
                UsedPositions = usedPositions,
            };
        }
    }

    private static PreSendVerdict Fail(string code, string reason) => new()
    {
        Ok = false,
        ReasonCode = code,
        Reason = reason,
    };

    /// <summary>LIVE-COLOR RESLICE (2026.1126.1771-live-color-
    /// reslice): the live-head suffix for a tray refusal — ""
    /// when the job's filament lives on no other tray (or the
    /// material/color is unknown on the job side), otherwise
    /// " Live AMS trays hold &lt;material&gt; &lt;color&gt; on tray
    /// T&lt;n&gt; — re-slice for that tray or correct the slot."
    /// The mapped tray itself is never the answer here: when
    /// the live head IS the mapped tray the job would have
    /// matched, so no refusal would be in flight.</summary>
    private static string LiveHeadNote(string? jobMaterial, string? jobColor, PrinterStatus live, int trayIndex)
    {
        var liveHead = Safety.LiveHeadForJob(jobMaterial, jobColor, live);
        if (liveHead is null || liveHead.Value == trayIndex)
            return "";
        return $" Live AMS trays hold {jobMaterial} {jobColor} on tray {liveHead.Value} — re-slice for that tray or correct the slot.";
    }

    // -- Plate reads (independent re-reads of the transmitted bytes) --

    private static (int[] FilamentMap, int[] PhysicalMap, string? Error) ReadConfigMaps(ZipArchiveEntry configEntry)
    {
        try
        {
            using var reader = new StreamReader(configEntry.Open());
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            if (!doc.RootElement.TryGetProperty("filament_map", out var mapEl) || mapEl.ValueKind != JsonValueKind.Array)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config carries no readable filament_map.");
            if (!doc.RootElement.TryGetProperty("physical_extruder_map", out var physEl) || physEl.ValueKind != JsonValueKind.Array)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config carries no readable physical_extruder_map.");
            var filamentMap = ParseIntArray(mapEl);
            var physicalMap = ParseIntArray(physEl);
            if (filamentMap is null)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config filament_map has an entry that is neither an int nor an int-valued string.");
            if (physicalMap is null)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config physical_extruder_map has an entry that is neither an int nor an int-valued string.");
            return (filamentMap, physicalMap, null);
        }
        catch (Exception ex)
        {
            return (Array.Empty<int>(), Array.Empty<int>(), $"project_settings.config could not be parsed ({ex.GetType().Name}: {ex.Message}).");
        }
    }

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

    // 2026.1129.1778-remap-before-verify: internal (not
    // private) so BambuPlatePackager shares this one read —
    // the remap's used-position list must be the verifier's,
    // not a second copy that can drift.
    internal static int[] ReadUsedPositions(ZipArchive zip)
    {
        try
        {
            var jsonEntry = zip.GetEntry("Metadata/plate_1.json");
            if (jsonEntry is null) return new[] { 0 };
            using var reader = new StreamReader(jsonEntry.Open());
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            if (!doc.RootElement.TryGetProperty("filament_ids", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
                return new[] { 0 };
            var ids = idsEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out _))
                .Select(e => e.GetInt32())
                .Where(i => i >= 0)
                .Distinct()
                .ToArray();
            return ids.Length > 0 ? ids : new[] { 0 };
        }
        catch
        {
            return new[] { 0 };
        }
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): the
    /// used filament positions of a plate and the physical
    /// nozzle each was sliced for — the slice engine's
    /// post-slice reach verification reads this from the
    /// OUTPUT plate (never from the request: the plate's
    /// own maps are the truth). Returns
    /// (PositionPhysical, UsedCount, Error): Error is set
    /// when the plate cannot be opened or its config maps
    /// cannot be read — then the reach cannot be verified
    /// and the slice must not be reported as done. Used
    /// positions come from Metadata/plate_N.json
    /// filament_ids (default {0} when the plate carries no
    /// usable record, matching ReadUsedPositions); the
    /// physical nozzle per position comes from the config
    /// filament_map + physical_extruder_map chain (the same
    /// chain as step (2c)). A position the maps do not
    /// cover is an Error, never a guess.</summary>
    internal static (Dictionary<int, int>? PositionPhysical, int UsedCount, string? Error) ReadPlateAuxPositions(string platePath, int plate)
    {
        try
        {
            using var zip = ZipFile.OpenRead(platePath);
            var configEntry = zip.GetEntry("Metadata/project_settings.config") ?? zip.GetEntry("project_settings.config");
            if (configEntry is null)
                return (null, 0, "plate carries no project_settings.config");
            var (configMap, physicalMap, mapError) = ReadConfigMaps(configEntry);
            if (mapError is not null)
                return (null, 0, mapError);
            if (configMap.Length == 0 || physicalMap.Length == 0)
                return (null, 0, "project_settings.config carries an empty filament_map or physical_extruder_map");
            var used = ReadUsedPositionsForPlate(zip, plate);
            var positionPhysical = new Dictionary<int, int>();
            foreach (var pos in used)
            {
                if (pos < 0 || pos >= configMap.Length)
                    return (null, 0, $"plate uses filament position {pos}, which the config filament_map does not cover");
                var logical = configMap[pos];
                if (logical < 1 || logical > 2 || logical - 1 >= physicalMap.Length)
                    return (null, 0, $"plate filament position {pos} maps to logical extruder {logical}, which the physical_extruder_map does not cover");
                var physical = physicalMap[logical - 1];
                if (physical < 0 || physical > 1)
                    return (null, 0, $"plate filament position {pos} maps to physical nozzle {physical}, which is not a nozzle on this printer");
                positionPhysical[pos] = physical;
            }
            return (positionPhysical, used.Length, null);
        }
        catch (Exception ex)
        {
            return (null, 0, $"plate could not be opened ({ex.GetType().Name}: {ex.Message})");
        }
    }

    /// <summary>AUX-REACH (2026.1204.1798-aux-reach): the
    /// plate geometry the bridge reports on the file_parsed
    /// report (CONTRACT.md §C.1) so the dashboard's
    /// aux-reach gate can decide from the bridge's own read
    /// of the exact bytes about to be sent: the union
    /// extrusion extents over all tools (G-code per-tool
    /// extents, falling back to the plate's recorded bounds
    /// when no tool carries readable extents), the logical
    /// nozzle per project filament position (the config
    /// filament_map, comma-joined "1,2" — 1 = main, 2 =
    /// aux, one entry per project position, matching the
    /// dashboard's plate_meta nozzle_map), and the used
    /// filament positions (plate_N.json filament_ids,
    /// comma-joined, as recorded — 0-based, e.g. "1" for a
    /// 1-color plate out of a 4-slot project). Any datum
    /// that cannot be determined reads null — the dashboard
    /// stores only what the report carries and never blanks
    /// values already stored. Never throws.</summary>
    internal static (double? MinX, double? MaxX, double? MinY, double? MaxY, double? MaxZ, string? NozzleMapCsv, string? UsedIdsCsv) ReadPlateGeometry(string platePath, int plate)
    {
        try
        {
            using var zip = ZipFile.OpenRead(platePath);
            var configEntry = zip.GetEntry("Metadata/project_settings.config") ?? zip.GetEntry("project_settings.config");
            string? nozzleMapCsv = null;
            if (configEntry is not null)
            {
                var (configMap, _, mapError) = ReadConfigMaps(configEntry);
                if (mapError is null && configMap.Length > 0)
                    nozzleMapCsv = string.Join(",", configMap);
            }
            var used = ReadUsedPositionsForPlate(zip, plate);
            var usedIdsCsv = used.Length > 0 ? string.Join(",", used) : null;
            var extents = AuxReach.ReadToolExtentsFromPlateZip(zip, plate);
            var union = AuxReach.PlateExtentsUnion(extents);
            if (union.MinX is null)
            {
                var bounds = AuxReach.ReadPlateBounds(zip, plate);
                if (bounds.HasValue)
                    union = (bounds.Value.MinX, bounds.Value.MaxX, bounds.Value.MinY, bounds.Value.MaxY, bounds.Value.MaxZ);
            }
            return (union.MinX, union.MaxX, union.MinY, union.MaxY, union.MaxZ, nozzleMapCsv, usedIdsCsv);
        }
        catch
        {
            return (null, null, null, null, null, null, null);
        }
    }

    /// <summary>Used filament positions for one plate
    /// number (Metadata/plate_N.json filament_ids),
    /// defaulting to {0} when the plate carries no usable
    /// record — the same default as ReadUsedPositions
    /// (plate 1).</summary>
    private static int[] ReadUsedPositionsForPlate(ZipArchive zip, int plate)
    {
        try
        {
            var jsonEntry = zip.GetEntry($"Metadata/plate_{plate}.json");
            if (jsonEntry is null) return new[] { 0 };
            using var reader = new StreamReader(jsonEntry.Open());
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            if (!doc.RootElement.TryGetProperty("filament_ids", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
                return new[] { 0 };
            var ids = idsEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out _))
                .Select(e => e.GetInt32())
                .Where(i => i >= 0)
                .Distinct()
                .ToArray();
            return ids.Length > 0 ? ids : new[] { 0 };
        }
        catch
        {
            return new[] { 0 };
        }
    }

    private static int ReadSliceInfoFilamentMaps(ZipArchive zip)
    {
        try
        {
            var entry = zip.GetEntry("Metadata/slice_info.config");
            if (entry is null) return 0;
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            var m = Regex.Match(text, @"filament_maps""\s+value=""([^""]*)""", RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            return m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Read the embedded plate G-code: the header
    /// filament_map + filament_colour count (header region only,
    /// up to EXECUTABLE_BLOCK_START, capped at 512 KB like the
    /// packager), and the distinct bare-T tools across the whole
    /// file (streaming; stops once two distinct tools are seen).
    /// A bare T command is a line whose first token is exactly
    /// "T" + digits on a non-comment line — the same rule as
    /// GcodeFileParser. Bambu end-G-code sentinels T65535 /
    /// T65279 are not tools (GcodeFileParser.IsRealToolIndex)
    /// and never count: every Bambu plate carries one in its
    /// machine end G-code pull-back block, so counting it made
    /// every single-filament Bambu plate read as two-tool
    /// (2026.1124.1764).</summary>
    private static (List<int> HeaderFilamentMap, int ColourCount, int DistinctTools) ReadEmbeddedGcode(ZipArchiveEntry gcodeEntry)
    {
        var headerMap = new List<int>();
        var colourCount = 0;
        var tools = new HashSet<int>();
        var inHeader = true;
        long headerBytes = 0;
        var toolLine = new Regex(@"^T(\d+)$", RegexOptions.Compiled);
        try
        {
            using var stream = gcodeEntry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (inHeader)
                {
                    headerBytes += line.Length + 1;
                    if (line.Contains("EXECUTABLE_BLOCK_START", StringComparison.Ordinal) || headerBytes > 512 * 1024)
                        inHeader = false;
                    else if (line.Length >= 2 && line[0] == ';')
                    {
                        var text = line[1..].Trim();
                        var sep = text.IndexOf('=');
                        var colon = text.IndexOf(':');
                        var splitAt = sep >= 0 && (colon < 0 || sep < colon) ? sep : colon;
                        if (splitAt >= 0)
                        {
                            var key = text[..splitAt].Trim().ToLowerInvariant();
                            var value = text[(splitAt + 1)..].Trim();
                            if (key == "filament_map")
                            {
                                foreach (var part in value.Split(',', ';'))
                                {
                                    if (int.TryParse(part.Trim(), System.Globalization.NumberStyles.Integer,
                                            System.Globalization.CultureInfo.InvariantCulture, out var n)
                                        && n >= 1 && n <= 2)
                                        headerMap.Add(n);
                                }
                            }
                            else if (key == "filament_colour")
                            {
                                colourCount = value.Split(';').Count(s => !string.IsNullOrWhiteSpace(s));
                            }
                        }
                        continue;
                    }
                }
                // Header done and two distinct tools seen: the
                // multi-filament verdict is already proven, and
                // nothing else in this scan needs the rest of the
                // file.
                if (!inHeader && tools.Count >= 2)
                    break;
                var t = line.Trim();
                if (t.Length == 0 || t[0] == ';')
                    continue;
                var firstToken = t.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (firstToken.Length == 0)
                    continue;
                var tm = toolLine.Match(firstToken[0]);
                if (tm.Success && int.TryParse(tm.Groups[1].Value, out var tool)
                    && GcodeFileParser.IsRealToolIndex(tool))
                    tools.Add(tool);
            }
        }
        catch
        {
            // An unreadable G-code entry fails closed upstream:
            // the header map stays empty and the caller refuses
            // on filament-map-missing.
        }
        return (headerMap, colourCount, tools.Count);
    }
}
