# Bridge 2026.1207.2056-u1-plate-slice

## Request

U1 slice path fails multi-plate 3MF files with Orca exit -50
("Nothing to be sliced"). Diagnosed Dec 7, 2026, 20:27 EST (read-only
Action1 diagnostics on 3d1PC): the U1 path converts a 3MF to STL with
`tools/3mf-to-stl.py`, whose default mode merges every build item in
the file, at its placed position, into one STL. For
CW-CUBEE-FANCYORNAMENTS.3mf (3 plates, 8 items) that merge is
375.6 x 379.9 mm — far bigger than the U1's 270 x 270 mm bed — so
Snapmaker Orca 2.4.1 finds nothing fully inside the print volume and
exits -50. The same file slices fine for Bambu P2S/X2D because the
Bambu path feeds the original 3MF to Bambu Studio, which understands
plates and slices only plate 1. Systematic, not one file: 13 of 35
recent Orca runs failed -50, every one a merged STL exceeding 270 mm
in X or Y; the 22 successes all had merged STLs that fit.

Fix the U1 slice path so multi-plate 3MF files slice plate 1 instead.
Do not touch the Bambu path. Do not regress single-plate files. An
oversize plate must fail with a clear human-readable error naming the
size vs the bed, not the bare -50. Commit + push to GitHub main;
install is Get updates only, never Action1.

## What landed

### The converter learns plates (`tools/3mf-to-stl.py`)

- `--plate N` (1-based) exports only that plate's build items,
  recentered into the plate's own frame — plate 1 by default for the
  U1 path, matching what Bambu Studio does. `--plate` and
  `--item-object-id` are mutually exclusive; `--plate < 1` is an error.
- Plate membership, in order: `Metadata/model_settings.config`
  `<plate>` → `<model_instance object_id>` (the real Bambu form);
  `Metadata/plate_N.json` ids matching build object ids (the fixture
  form); geometry (the Nth distinct plate cell, row-major); a bare
  model (plate 1 = all items).
- The plate offset (build frame → plate frame) is recovered by
  matching item bbox SIZE against `plate_N.json` bboxes — the config
  `identify_id`s do NOT match the plate-JSON `id`s (proven on the real
  Snowman + ABC files), so ids can never be matched. Wipe-tower JSON
  entries are skipped (they are not build items). The offset is the
  one MOST items agree on (clustered to 0.1 mm): two items with the
  same size — e.g. the same letter twice on one plate — can match each
  other's JSON entry, so one outlier must not veto the rest. When no
  cluster agrees, or no JSON entry matches, the 307.2 mm plate-grid
  offset of the first item is used. Z is never plate-offset.
- `--bed WxD` fails the export with a clear message when the plate is
  wider/deeper than the bed:
  `Plate 3 is 300.0 mm wide x 20.0 mm deep, but the bed is 270 x 270 mm -- the plate does not fit, so it was not sliced.`
- Plate-missing errors mirror Inspect3mf: `3MF has 2 plate(s); plate 3
  does not exist.` / `3MF plate 3 carries no objects.`
- The plate count is authoritative from config/JSON: a file whose
  plates sit on a wider pitch than the 307.2 mm grid (ABC Ornament,
  408 mm) spreads its items over more grid cells than it has plates,
  so the distinct-cell count must never raise the count above what
  config/JSON name — only a bare model falls back to geometry cells.
- Summary JSON gains `plate`, `plate_build_items`,
  `plate_offset_mm`. Default and `--item-object-id` modes are
  byte-identical for single-plate files.
- Two real-file corrections found while verifying (both fixed in this
  build, both caught by the harness, not by guessing): the offset
  consensus was all-agree, so one duplicate-letter outlier vetoed the
  rest and the 408 mm-pitch ABC file fell back to a wrong 614.4 mm
  grid offset — now majority-cluster; and the plate count let geometry
  cells override config/JSON, so `--plate 3` on the 2-plate ABC file
  silently returned the third cell's items — now config/JSON rule.

### The slice path passes plate + bed (`SliceEngine`, `SlicePoller`, `SliceService`)

- `SliceEngine.Convert3mfToStlAsync` gains optional `int plate = 0`
  and `string? bedMm = null`; it passes `--plate N` / `--bed WxD`
  through to the converter. The converter's stderr JSON error is
  parsed and its plain `error` field surfaced (the raw JSON wrapper
  is no longer shown); the "predates" guard now covers `--plate` too
  — if the dashboard's canonical script reverts the local copy, the
  slice fails honestly naming plate selection and the scripts update,
  instead of the raw argparse error.
- `SliceEngine.TryBedMm(printerPresetPath)` reads the bed as `"WxD"`
  from a printer preset's `printable_area` (either form — string or
  [x, y] arrays — via `AuxReach.TryReadPrintableArea`). Null when the
  preset cannot be read: fail-open, the slicer remains the arbiter
  of fit.
- `SlicePoller.StartSliceAsync`: when the slicer is Snapmaker Orca
  and the conversion is not the quantity path (`extractItemId` null),
  it converts with plate `job.Plate <= 0 ? 1 : job.Plate` and the bed
  from the printer preset. The quantity path (single-instance
  extraction) is untouched. Bambu/Orca paths are untouched.
- `SliceService.PrepareEngineInputAsync`: the same plate + bed when
  the slicer is Snapmaker Orca and quantity is 1.
- `PlateCache.Fingerprint` gains optional trailing
  `string conversion = ""`; the poller passes `"plate"` only when the
  conversion actually uses `--plate` (Snapmaker + 3MF + not as-is +
  quantity 1), else `""`. The marker is appended only when set, so an
  empty marker keeps the historical key exactly (Bambu / quantity /
  STL / as-is plates still hit their cache) while `"plate"` keys a
  plate-selected slice apart from the stale merged-STL plate stored
  under the old key.

## Verification

- New harness `harness/u1-plate-slice-harness/` (csproj + run.sh,
  v2b pattern): **61 passed, 0 failed.** Synthetic 3-plate fixture
  mirroring the real Bambu structure (config plates + model_instance
  object_ids + plate JSONs with local bboxes + build items at
  plate-cell offsets, including a 300 mm oversize plate and a
  wipe-tower decoy listed first): old path merges to > 270 mm in
  both axes (the -50 condition); `--plate 1` / `--plate 2` export
  only their cube, recentered, fitting the bed; `--plate 3 --bed
  270x270` fails with the exact oversize error text and writes no
  STL; `--plate 4` / `--plate 0` / `--plate` + `--item-object-id`
  fail with the exact errors. Single-plate no-regression: cube20
  default output is byte-identical to `--plate 1`. Real Fancy
  Ornaments file: old path merges to 375.6 x 379.9 mm (the diagnosed
  bounds); `--plate 1` is one 85 x 85 mm ornament centred on the
  plate and passes `--bed 270x270`. `TryBedMm`: U1 area → `270x270`,
  Bambu → `256x256`, array form, offset area by width/depth,
  garbage/missing/empty → null. `ConverterError`: JSON → plain
  words, non-JSON passthrough. Fingerprint: `"plate"` keys apart,
  `""` keeps the historical key, marker case-insensitive. Wiring
  anchors for both conversion branches + the engine's `--plate` /
  `--bed` / error-parse / predates-plate-selection code.
- Regressions, same tree: slice-quantity **136 passed, 0 failed**;
  v2a offline-queue **118 passed, 0 failed**; v2b telemetry-tray
  **193 passed, 0 failed**; slice-service **135 passed, 1 failed** —
  the one failure is pre-existing, proven on the pristine tree
  (stashed): the harness's "engine gate is one slice at a time"
  expects a 1-wide gate, but the gate is `new(2, 2)` since V2a
  parallel slicing; untouched by this build.
- Contract check: **48 passed, 0 failed** against the staged
  dashboard `2026.1207.1946-hub-phase2-bridge-followups`. Against
  live `2026.1207.2206-amazon-seo-labels-remote-hub` it is 42 passed
  with the same 4 dashboard-side FAILs + 1 CHECK ERROR as the
  pristine bridge (remote poll serves, remote wiring + license gate,
  remote phase2 wire shapes, bridge update endpoint,
  rest_printer_discovery handler) — the known V2 dashboard gaps the
  finish build closes; this build adds no endpoints, wire fields, or
  contract names, so no CONTRACT.md change.
- Release build: 0 errors (pre-existing warnings only: SSH.NET
  advisories, one FarmPoller null-deref warning).

## Still owed (not this build)

- **Live end-to-end Orca run on 3d1PC**: the harness proves the
  conversion/selection logic and the command construction, but no
  Orca binary runs in this VM. After this build installs via Get
  updates, the Fancy Ornaments U1 slice (job farm_1796691895_8042)
  must be re-run on the PC and watched past the -50 point.
- **Dashboard side (parent arranges, NOT this task):** the dashboard
  hosts the canonical helper scripts (`bridge-tools/3mf-to-stl.py`,
  contract §T). The bridge's scripts sync overwrites the local
  converter whenever the SHA differs, so after this bridge build
  installs, the next bridge restart REVERTS the converter to the
  dashboard's old copy unless the dashboard ships the new
  `bridge-tools/3mf-to-stl.py` AND bumps `c3d_scripts_version`. If
  reverted, `--plate` fails honestly with the predates message above.
  The dashboard 1946 build is staged with the Modify fix — the new
  script should ride with it or a follow-up dashboard build.
- The ornaments job is still held for two other reasons besides the
  slice: the finished 6-hangers print is still on the U1 bed (Marlena
  to collect) and it is 3rd in the U1 queue behind two jobs held for
  PLA Black.
- The stale slice-service harness expectation ("engine gate is one
  slice at a time") should be updated to the 2-wide gate at some
  point; it is not part of this fix.

## Files changed

- `tools/3mf-to-stl.py` — `--plate`, `--bed`, size-match offset with
  majority consensus, authoritative plate count, plate errors.
- `src/C3DBridge/SliceEngine.cs` — `Convert3mfToStlAsync` plate +
  bed args, `ConverterError`, `TryBedMm`, extended predates guard.
- `src/C3DBridge/SlicePoller.cs` — plate + bed on the Snapmaker
  conversion branch; `"plate"` cache-conversion marker.
- `src/C3DBridge/SliceService.cs` — plate + bed on the Snapmaker
  quantity-1 conversion.
- `src/C3DBridge/PlateCache.cs` — optional `conversion` fingerprint
  marker (appended only when set).
- `src/C3DBridge/Program.cs` — version bump.
- `harness/u1-plate-slice-harness/` (new) — csproj, run.sh, Program.cs.
- `CHANGES-2026.1207.2056-u1-plate-slice.md` (this file).
