CHANGES — C3D Bridge 2026.1204.1798-aux-reach
====================================================
Date: 2026-12-05
Base: 2026.1204.1797-per-unit-dryer (main)
Version bump: Program.cs 2026.1204.1797-per-unit-dryer ->
2026.1204.1798-aux-reach
Deploy: NOT deployed. Push to GitHub main, then install via
Get updates in the bridge tray (Marlena's rule, Dec 4, 20:17:
bridge installs go via GitHub only — NO Action1 install
step). Rollback: 2026.1204.1797-per-unit-dryer. No print started.
No printer touched. No dashboard contacted. No dashboard
change of any kind by this build (the dashboard half,
2026.1204.0353-aux-reach, is built in parallel and consumes
the new wire fields).

THE RULE (Marlena, Dec 4, 2026, 22:47)
----------------------------------------
On the shop X2D, AMS2 (unit B) is on the AUX feeder (right/
Bowden nozzle). The aux nozzle cannot reach the leftmost
strip of the build plate. When a job is picked up for a
filament that lives on AMS2 (e.g. PLA Black on B4), the
system needs a SAFETY CHECK: if the sliced plate's geometry
doesn't fit the aux nozzle's reachable area, AUTO RE-SLICE
to fit (re-arrange/shift the model into the reachable area).
Never send a print the nozzle can't reach.

Quantified reach (verified from Bambu Lab's official X2D
product page + X2D User Manual v1.0, May 2026, p.74-93;
forum corroboration ~20 mm):
- Main (left) nozzle: 256 x 256 x 260 mm (full plate).
- Aux (right) nozzle: 235.5 x 256 x 256 mm.
- Strip: 256 - 235.5 = 20.5 mm on the LEFT ("Left nozzle
  only area" in Bambu Studio). Aux reachable: X in
  [20.5, 256], Y in [0, 256], Z <= 256.
- Gate threshold pinned at 21.0 mm (20.5 + 0.5 mm safety
  margin for slicer boundary fuzz). Constants:
  AuxNozzleMinXmm=20.5, AuxReachMarginMm=0.5,
  AuxGateMinXmm=21.0, AuxNozzleMaxZmm=256.0 (exact, no
  margin), AuxReachableWidthMm=235.5, MainNozzleMaxZmm=260.0.

THE GAPS (proven in the 1797 tree)
-----------------------------------
GAP 1 — routing: nothing verified the tray's AMS unit feeds
the nozzle the plate sliced for. A main-sliced plate + an
AMS B tray (or aux-sliced + AMS A tray) passed every gate.
Live case: the x3 PLA Black collar job's tray is B4 (AMS2);
its plate was most likely main-sliced by the slicer's
grouping — a routing contradiction no gate caught.

GAP 2 — aux feed: ParseAuxFeed read ONLY print.vt_tray
(external spool, tray 254). With AMS2 feeding the aux,
AuxFeedVerified was false whenever no external spool was
loaded, so a legitimately aux-sliced job (nozzle 2 + tray
on AMS B) was refused as nozzle-aux-unfed.

GAP 3 — reach: nothing measured whether the plate's aux
toolpaths fit the aux nozzle's reachable area.

GAP 4 — plate geometry never left the bridge: the
file_parsed job report carried no plate extents, nozzle
map, or used filament ids, so the dashboard's aux-reach
gate had nothing to decide from. (Found by the contract
checker: 31 passed, 1 failed — the bridge never sent the
plate_* fields CONTRACT.json listed for POST farm/job-report.)

WHAT CHANGED
------------
New file src/C3DBridge/AuxReach.cs (shared helpers, one copy):
- Reach constants (above); plumbing-map parse
  (ParseServedMap — drops unparseable keys and nozzles
  outside 1..2), EffectiveMap (a served map wins whole — a
  partial served map is NEVER merged with the default, so an
  unnamed unit stays unknown and fails closed),
  NozzleForUnit / UnitForNozzle / AmsIdForTray (null for
  254/255), TrayLabel ("B4"/"A1"/"the external spool
  (tray 254)"), AmsUnitLabel ("AMS1"/"AMS2"), NozzleName
  ("nozzle 1 (main)"/"nozzle 2 (aux)").
- Streaming per-tool G-code extents reader ReadToolExtents
  (bare-T selects tool, T65535/T65279 ignored, M82/M83 +
  G92 aware, current Z/Y from G0/G1 but only Z/Y at
  extrusion moves counts toward MaxZ/MaxY so Z-hop travels
  don't inflate it, G130/travels/retractions/comments
  ignored, packed tokens like G1X100 handled, leading-dot
  numbers like .66023 accepted, never throws).
- ReadToolExtentsFromPlateZip; plate-bounds fallback
  ReadPlateBounds (bbox union X/Y + statistics max Z).
- Shared verdict CheckAuxPositionsReach (X violation is
  determinable from bounds even when Z is unrecorded ->
  aux-reach; X fits but Z unrecorded -> aux-reach-unknown;
  multi-position plate with no tool extents ->
  aux-reach-unknown).
- EffectiveArrangeMinX (null/<=0/NaN -> null; below gate
  clamps UP to 21.0); FormatCoord; TryReadPrintableArea
  (string "WxH" and [x,y] array forms); ShiftPrintableArea
  (preserves original max-X/max-Y and original form; errors
  honestly when area missing/unparseable or min-X >= max-X).
- PlateExtentsUnion (union extents across tools) and
  ReadFileExtentsUnion (plain G-code file extents) for the
  file_parsed plate-geometry report.

Models.cs: AmsNozzleMap (Dictionary<string,int>,
ams_nozzle_map) added to PrinterConfig, MachineConfigPrinter
and FarmJob; ArrangeMinXMm (double?, arrange_min_x_mm)
added to SliceJob; AuxFeed doc comments updated (two feeds).

MachineConfigSync.cs: copies the map on bootstrap +
serial-matched update (content compare via MapsEqual +
log line; never clobbers a known map with an absent one).
Map change takes effect at the next bridge restart.

BambuAdapter.cs: AmsNozzleMap property (effective map:
served, else X2D default on dual-nozzle, else empty) +
AuxFeedAmsUnit() (unit feeding nozzle 2, null when none);
ParseAuxFeed rewritten as (bool, string, string)
ParseAuxFeed(JsonElement print, int? auxAmsUnit, AmsState
ams) — priority: vt_tray first, then tray_now when it sits
on the aux unit (matched by parsed Slot == tray_now
directly, since Slot IS the global tray number), then a
single populated tray on the aux unit (material/color
unambiguous), then several populated trays (verified=true,
material/color="" so the verifier's material/color checks
skip and step (4) decides). ParseAms hoisted above the
line-496 call site so the same parsed state feeds both the
aux-feed verdict and the status record.

PreSendVerifier.cs: Verify()/VerifyCore() gain an
amsNozzleMap param (normalized via EffectiveMap; null ->
X2D default on dual-nozzle). (2c) reason text updated:
nozzle-aux-unfed now names both feeds ("no external spool
in vt_tray and no populated tray on AMS2 (the AMS unit
plumbed to the aux nozzle)"). New (2d) routing-consistency
(dual-nozzle only, ALWAYS ON, ignoring enforceAms): per
used position, tray's AMS unit (tray/4) must feed the plate
nozzle (header filament_map + physical map); external spool
-> aux; tray 255 -> skip; missing map entry -> fail closed.
Code aux-route-mismatch, reason naming position, tray
(e.g. B4), plate nozzle and expected nozzle. New (2e) reach
(dual-nozzle only, ALWAYS ON, after (2d), before (3)): for
any used position on nozzle 2, per-tool G-code extents must
satisfy X_min >= 21.0 and Z_max <= 256; fallback to plate
bounds only for a single-position plate; otherwise
undeterminable -> fail closed. Codes aux-reach
(violations) and aux-reach-unknown (undeterminable, reason
names the missing datum). Main-nozzle positions unaffected.
ReadPlateAuxPositions (internal) added for the slice engine.
Check order: (1) plate integrity, (2a) header map, (2b)
single/multi-tray, (2c) aux feed, (2d) routing, (2e) reach,
(3) mapping length, (4) live tray checks. (2c) runs before
(2d): an aux-sliced plate with no aux feed at all refuses
as nozzle-aux-unfed first. New internal ReadPlateGeometry
(platePath, plate) returns the file_parsed plate geometry:
union extrusion extents, config filament_map comma-joined
("1,2"), used filament positions comma-joined (as recorded,
0-based); nulls for anything undeterminable, never throws.

FarmPoller.cs: line 1953 passes the map to the verifier,
preferring the job's own map when it carries any usable
entry (the freshest map — no restart needed), else
bambuVerify.AmsNozzleMap. Auto-remap (1792) runs BEFORE
the verifier and can change trayIdx/trayMap to live trays;
the routing check therefore sees remapped trays. Bambu
plate path: the file_parsed report now carries the plate
geometry from ReadPlateGeometry (exact bytes about to be
sent) whenever totals OR geometry exist. Plain-G-code path:
the file_parsed report now carries the file's extrusion
extents + used tools (no nozzle map — a plain G-code file
carries no config maps; the dashboard gate fails closed on
the missing datum, never on a guess).

DashboardClient.cs: ReportFileParseAsync gains optional
plate-geometry params (plate_min_x_mm, plate_max_x_mm,
plate_min_y_mm, plate_max_y_mm, plate_max_z_mm,
plate_nozzle_map, plate_used_filament_ids), included in the
file_parsed payload (keys present even when null — the
dashboard ignores null/non-numeric via isset + is_numeric).

SliceEngine.cs: SliceRequest.ArrangeMinXMm (last param,
default null); Start() shifts the printer preset when set
(copy to WorkDir/printer.json via ShiftPrinterPreset;
effective min-X = max(sent, 21.0) with a log line when
clamped up; a shift that cannot be applied fails the slice
honestly before the slicer runs; the RunningSlice carries
the shifted request so the retry path uses it too;
BuildArguments signature unchanged); ClassifyError gains
optional reach parameter: "arrange failed" + constraint ->
fit error naming the aux-reachable area and its width;
"plate is empty / no object fully inside" + constraint ->
bed error naming the placed model not being fully inside
the aux area (TryReachableWidth helper, falls back to
235.5 mm when the preset can't be read); VerifyOutputAsync
re-verifies arranged extents in both branches via
VerifyAuxReachPlate (Bambu: aux positions from the output
plate's config maps + per-tool extents; violation -> "fit",
unreadable -> "error") and VerifyAuxReachGcode (plain
G-code: all tools count as aux). Unreadable extents -> fail
honestly, never report an unverified reach-constrained
slice as done.

SlicePoller.cs: passes job.ArrangeMinXMm; start log line
extended with "(aux-reach: arrange min X ... mm)" when the
effective constraint is set.

SliceService.cs: ServiceJob.ArrangeMinXMm + query-param
parsing on POST /slice-jobs (arrange_min_x_mm; non-numeric
-> 400; <= 0 -> unset) + BuildSliceRequest + ToJson/LoadJob
round-trip + creation log line.

CONTRACT.md / CONTRACT.json: new section A farm-jobs row
ams_nozzle_map; new subsection A.4 X2D aux-nozzle reach
safety gate (rule, quantified reach, plumbing, check order,
refusal codes aux-route-mismatch / aux-reach /
aux-reach-unknown / nozzle-aux-unfed, aux-feed recognition,
reach-constrained re-slice, no-toggle note); section E.1 row
arrange_min_x_mm; section E.5 Jobs paragraph gains the
arrange_min_x_mm query param; section Q.1 printers row
extended with ams_nozzle_map in the printer record
(including the PHP object-form trap: PHP array(0=>1,1=>2)
json_encodes as [1,2], so the dashboard must force the
object form). CONTRACT.json: farm/jobs and slice-jobs
entries synced from the dashboard build CONTRACT.json;
dashboard_version_audited -> 2026.1204.0353-aux-reach,
bridge_version_audited -> 2026.1204.1798-aux-reach, date ->
2026-12-04.

PLUMBING MAP (wire, FINAL)
---------------------------
ams_nozzle_map: {"0": 1, "1": 2} (object form; JSON keys are
strings). Served on the farm job (section A) AND on the
machine-config printer record (section Q.1). The FarmPoller
prefers the job's map; the adapter reads the machine-config
map (construction-time). NOT only on FarmJob and NOT only
on machine-config — both channels, different consumers.
X2D default 0->1, 1->2 when the dashboard sends no map (old
dashboard compat). Never hardcoded as the only source.

REACH-CONSTRAINED RE-SLICE (proven with real OrcaSlicer
2.5.0, P2S 256x256 preset)
---------------------------------------------------------
Narrow the printer preset's printable_area to start at the
effective min-X; the slicer's arrange origin moves +X. 1
copy -> extrusion X [128.71, 148.177] (centered in
[21,256]); 2 copies -> [106.71, 170.177]; 4 copies -> same
X range, 4 objects confirmed; bare-model 3MF direct slice
area21 -> [128.71, 148.177] vs area0 [118.21, 137.677].
Too-wide model fails honestly: 240 mm cube in the 235 mm
reduced area -> exit 235 "arrange failed" (assemble-list
path) / exit 206 "plate is empty" (direct path). Known
limitation (documented): for a placed-project 3MF sliced
as-is, the slicer keeps project positions — if the placed
model isn't fully inside the reduced area the slice fails
honestly instead of shifting; the assemble-list path
(quantity jobs, e.g. the collar) is the path that truly
re-arranges. Start-G-code prime G130 O0 X100 ... is X=100,
reachable by aux — the reach gate measures G1 extrusion
moves only, not G130.

NO NEW TOGGLE — this is a safety gate, always on.
The auto-update cadence (TrayApp.cs: 60 s after start,
then every 24 h) was left alone — BY DESIGN.

VERIFICATION
------------
- dotnet build clean: 0 warnings, 0 errors (1798 tree and
  synced root src/C3DBridge).
- aux-reach harness: 75 passed, 0 failed, 2 skipped
  (live-slice gating: Orca binary + 1796 presets present;
  includes the new ReadPlateGeometry / PlateExtentsUnion /
  ReadFileExtentsUnion / Y-extents cases and the live
  arrange-shift cases: cube x3 with ArrangeMinXMm=21 ->
  Ok + output min-X >= 21; 240 mm cube via assemble list
  -> fail naming the reachable area, kind fit; 240 mm cube
  direct -> bed error naming the area; collar 3MF direct
  slice with ArrangeMinXMm=21 -> Ok + extents >= 21).
- watchdog harness: 10 passed, 0 failed.
- slice-quantity harness: 136 passed, 0 failed (run from
  repo root).
- printer-controls harness: 224 passed, 0 failed.
- mqtt-recovery harness: 98 passed, 0 failed.
- Contract checker (check-contract.py, 1798 tree vs
  dashboard 2026.1204.0353-aux-reach): 32 passed,
  0 failed. RESULT: PASS. (First run was 31 passed,
  1 failed — the file_parsed plate_* fields; fixed by
  wiring ReadPlateGeometry into the FarmPoller report.)
- Duplicate-definition scan: only pre-existing overloads /
  Stream overrides (BambuPlatePackager.ParseGcodeHeader x2,
  BridgeHealth.Iso x2, SliceHttpTransport overrides) —
  none from this build; compiler (0 errors) is authoritative.
- Placeholder scan on changed files: 0 new placeholders
  (only pre-existing "XXXX" HMS-code format examples in
  FarmPoller.cs).
- .ps1 ASCII/BOM check over the new tree: 4 files, NONE
  with BOM or non-ASCII.

SHIP
----
Commit + push to GitHub main (automatic push rule). Zip the
1798 tree; upload to Drive folder "source code 3d"
(1eI61RraAXf_f-aCm6trOwDWk45c8GVot) with download-back
verification. Deploy via Get updates only — never Action1.
Rollback: 1797.
