# 2026.1203.1792-auto-remap — Changes (bridge)

**Base:** the live 1791-updater-fix tree. **Scope: one feature**
(Marlena, Dec 3, 2026 — "Build that now"). Auto-remap: at send
time the bridge matches each filament position in the sliced file
to the live AMS tray that actually holds that material+color, and
sends with that mapping. No re-slice, no manual tray picking.
**Stage only — do NOT install on the PC while a print is
running.** The bridge grabs this version via its auto-updater /
Get updates when the printers are idle.

## The requirement (Marlena, Dec 3, 2026, recorded in ~/MEMORY.md)

"The Slicer / Bridge should auto remap to printer colors without
having to reslice everytime." Her example: the sliced file says
Red/Green on A1,A2, but the AMS now has Red on A3 and Green on
A4 — the job sends and prints on A3,A4, because that is where
the filament type and color match are. The file still says
A1,A2; the send remaps to A3,A4. Only holds when a needed color
genuinely is not loaded. Re-confirmed Dec 3, 18:56 with
black/white: even if the slice says black and white in A1,A2,
it maps to A3,A4 when that is where black and white actually
are. Multi-AMS counts too: if AMS1 runs out of Red but AMS2
has Red (same type and color), it picks up from AMS2.

## What changed

### 1. Auto-remap — new `AutoRemap.cs` (pure, harness-tested)

- `Remap(file, usedPositions, claimed, live)` derives the tray
  map from the live AMS state: for each used filament position
  it first keeps an explicit claim when the claimed tray still
  holds that material+color ("explicit wins when correct"); a
  claimed tray that no longer matches is stale and re-derived;
  with no claim it picks the first live tray holding that
  filament. A tray is reused for a later position only when
  that position wants the same filament; two different
  filaments never share a tray. Live trays are scanned in
  slot-index order (AMS A 0–3, then AMS B 4–7) — first unit
  wins, second is the fallback. Result carries `Ok`, the tray
  map, whether anything changed, a human-readable detail
  ("auto-remap: position 0 (PETG White): tray 2 ..."), and a
  missing detail when it fails.
- Color match is EXACT, not nearest: material family AND color
  must match, using ONLY the dashboard-published names —
  CONTRACT.md §F.3 / `filament_color_names`, the 8-entry
  exact-hex table (1E88E5→Blue, 000000→Black, E72F1D→Red,
  E2DEDB→White, FFFFFF→White, 161616→Black, DE4343→Red,
  0A2989→Blue) + exact-hex equality + name equality +
  `Safety.ColorHexForName` (0221 rule). Table names are checked
  BEFORE exact-hex equality — two different hexes for the same
  color (slicer black `#000000` vs printer black `161616`)
  match on the name; an exact-hex check first would have
  refused every black/white/red/blue remap (caught by the
  harness before shipping, see Verification). An unmapped hex
  is never guessed: file red `#FF0000` does NOT match tray red
  `#F72323` — the job holds, naming the missing color.
  Material matches on normalized base (`Safety.MaterialsMatch`
  — PLA SnapSpeed matches PLA; PLA-CF distinct; PETG never
  matches PLA). `FilamentMapper` (the weighted suggestion half)
  is untouched.
- Hold reasons name the color, not the raw hex: the missing
  detail says "PETG Black" (`DisplayColor`: table name when
  the hex resolves, else the value as given — an unmapped hex
  stays its hex, never a guessed name).
- No live tray holding a needed filament → HOLD with key
  `auto-remap-missing`, naming the material+color and the
  position ("filament position 1 (PETG Black) has no live AMS
  tray holding it — load PETG Black or set the tray, job left
  queued").

### 2. Plate filament reader — `BambuPlatePackager.ReadPlateFilaments`

- New internal `ReadPlateFilaments(platePath)` returns the
  packaged plate's per-position filaments from the G-code
  header (`filament_type` / `filament_colour`) plus the used
  positions from `filament_ids`, one zip open, never throws
  (empty on failure — a bare plate declares no filaments).
  The file's filaments are the remap's input; the job's own
  material+color stand in only for the single-filament
  fallback (exactly one used position and the header does not
  declare it).

### 3. Dispatch integration — `FarmPoller.cs`

- The "ams-slot-unknown" hold DEFERS for Bambu jobs with the
  `ams` gate ON (log + continue) instead of holding, and the
  per-slot "ams-slot-material" / "ams-slot-color" holds defer
  the same way — the remap step runs later and either resolves
  the tray or holds with the real reason. `ams` OFF keeps
  today's bypass; U1 jobs are untouched (AMS trays are Bambu;
  the U1 keeps the 1772 tool remap).
- Remap step after packaging + normalization, before the 1778
  plate remap + pre-send verifier: calls new internal
  `TryAutoRemap(job, platePath, live, trayIdx, trayMap)`. On
  failure it holds `auto-remap-missing`, files error report
  `auto_remap_missing_filament`, and returns. On success it
  replaces trayIdx/trayMap, clears the three deferred hold
  keys, and logs. A single used position also sets the single
  tray index. The started reason prepends the remap note when
  a tray changed ("auto-remap: ..." + the existing reason);
  the exact prior wording is preserved when nothing changed.
- The existing multi-tray dispatch (1790) and explicit
  `ams_slots` behavior are intact: a job that specifies
  `ams_slots` keeps them when they are correct; auto-remap
  derives the mapping only when no explicit slots are given
  or when the file's declared trays no longer match the live
  AMS. No dashboard change, no new wire field, no renamed
  wire names — the remap detail rides in the existing
  free-text `reason` field.

### Not in this build

- Auto re-slice for all printer types (Marlena, Dec 3, 2026):
  when a job shifts to a different printer type the system
  should automatically re-slice the source 3MF/STL for the
  new printer type. Dashboard + bridge feature, separate
  build — the three blocked U1 test jobs are the concrete
  case, and they stay blocked (file-tool mismatch, no Bambu
  slice) under this build too.

## Contract

- No contract change. No new wire names, no field renamed, no
  behavior the dashboard reads. `CONTRACT.md` + `CONTRACT.json`
  are unchanged from 1791. The contract check is still run (it
  must pass before any build ships).

## Verification

- dotnet build: 0 errors, 0 warnings (live tree + staged 1792 tree).
- New harness `harness/auto-remap-harness/`: **45/45 PASS** —
  section A color matching (16 checks: table names, exact hex,
  alpha suffix, empty color, grey-is-not-black, unmapped hex
  never matches); section B remap (20 checks: the Marlena
  example stale A1/A2→A3/A4, explicit wins, stale single
  re-derived, missing color holds naming material+color and
  position, material never crosses, same filament shares one
  tray, different filaments never share, unknown filament
  keeps claim / holds with no claim, unused position not
  validated, multi-AMS fallback to tray 4 with "AMS B" in the
  detail, first unit wins, LiveTraysFromSlots, out-of-range
  used position); section C plate reader + `TryAutoRemap`
  end-to-end (9 checks incl. the stamps fixture plate →
  map [2,0], white A3 + black A1).
- Harness `harness/updater-install-location-harness/`:
  **38/38 PASS**; `harness/plate-harness/`: **164/164 PASS**
  (regression). Both harnesses' live version pins updated to
  1792 (local working-copy only — `harness/` is never
  committed). The updater harness's DLL reference also moved
  from the staged 1791 tree to the live tree (it read source
  from the live tree but loaded the DLL from the staged 1791
  tree, so its version pin failed against the live 1792
  source) — no per-version DLL-path churn from now on.
- Contract check: `build/tools/check-contract.py --bridge-src
  <live bridge tree> --dashboard-src
  .../c3d-shipping-dashboard-2026.1203.0328-accessibility/`
  — **PASS, 32/32, 0 failed**.
- Duplicate-definition + placeholder scans per
  check_build_before_deploy: one `TryAutoRemap`, one
  `ReadPlateFilaments`; the two `TryHex` are different classes
  (`Safety` private vs `AutoRemap` internal mirror,
  documented) — no collision; no placeholders in changed code.
- Bugs the harness caught before shipping: (1) the color-name
  check ran AFTER the exact-hex check, so two different hexes
  for the same color never reached the table — 14 checks
  failed on the first run; names now run first, 45/45 after
  the fix. (2) Hold reasons named the raw hex ("PETG
  #000000"); they now name the color ("PETG Black").
- Zip: `C3DBridge-2026.1203.1792-auto-remap-source.zip`,
  **911,209 B, SHA-256 8df9820188458943c459e431ac9f663f28bfe2f814fff83433c1d68a4715706e**,
  78 files, Drive file 1KX8G-kdKph6Oi3mTSE91w4O-NLQjO3bT (MD5-verified
  4b61674e7bc675acedce1207a3a05f0b).
