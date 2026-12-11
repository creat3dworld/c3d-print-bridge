# Bridge 2026.1211.0114-tool-remap-filament-compat

Tool-head rematch + filament-compatibility half of the dashboard
build 2026.1211.0103-tool-remap-autoslice-queue-filament (dashboard
half is the sibling build). No deploy in this build — commit, push,
package only; release is via the dashboard (Stable) + bridge Get
updates on 3d1PC.

## B1 — the tool-head mismatch: dispatch-time remap now applies to pending jobs (FarmPoller)

Root cause: `LiveResliceDiagnosisApplies` returns true ONLY for
status `"queued"`, but it gated BOTH dispatch-time remaps (the
plain G-code tool remap and the Bambu plate remap), while
`TryStartFarmJobAsync` accepts both `queued` AND
`pending_bridge_confirmation`. A dispatched job with a file-tool
mismatch (live case: Concave Arches ornament,
`CW-CUBEE-CONCAVEARCHESCHRISTMASORNAMENT-SERIE3-B`, file
`plate1-69.gcode` declares T0, job slot maps to T1, dispatched to
U1 at 00:49:31 Dec 11, 2026) skipped the remap, the file-tool gate
held it, and every poll re-parsed and held forever — never
confirming a start.

Fix: new predicate `DispatchToolRemapApplies(job)` (queued OR
`pending_bridge_confirmation`), used at the plain remap and the
Bambu plate remap. The re-slice-diagnosis rationale (don't compute
a re-slice target for a pending job — it would strand the
confirmation) does NOT apply to the dispatch-time remap, which
rewrites tool numbers in a temp file BEFORE the start command is
sent. `LiveResliceDiagnosisApplies` stays queued-only for the
re-slice diagnosis sites. The file-tool hold reason still carries
the tool-remap refusal for pending jobs.

## B2 — filament compatibility: the bond rule, stated in code (FilamentCompatibility.cs)

New file `FilamentCompatibility.cs` — the PHP mirror lives in the
dashboard trait `C3D_Farm_Queue_Filament` (same table, same
fail-closed defaults), so the dashboard never offers what the
bridge would refuse at send time.

- `MaterialsBond(a, b)`: same base bonds (via
  `Safety.AmsMaterialBase`); ABS↔ASA bond (both styrenic); every
  other cross-type pair does NOT bond; unknown/blank never bonds
  (fail-closed).
- `WholeJobSubstitutes(material)`: PLA↔PETG and ABS↔ASA only.
  TPU/PC/PA/Nylon/HIPS/PVA/PVB/PP/PET/unknown have none.
- `NearestWholeJobSubstitute(wantMaterial, wantColor, live)`: same
  colour (exact shade, else same name), substitute material, on a
  live tray; null when none is loaded.

## B3 — no-mix gate + closest-match offer + same-unit preference (AutoRemap)

- `Remap` gains an optional `supportPositions` parameter
  (`IReadOnlyCollection<int>?`).
- `ScanFor` now prefers a tray on an AMS unit the job already uses
  (tie-break inside one tier only — the tier still decides first).
  Less purge waste: fewer AMS-unit switches per print.
- A pass-1 failure reason now appends the nearest whole-job
  substitute offer when one is loaded ("Closest match loaded:
  PETG Green on tray A3 — the whole job could print in PETG Green
  instead (a whole-job change, not a mix; it needs a re-slice for
  PETG).").
- New post-pass no-mix gate `CheckObjectCompatibility`: the
  resolved materials across OBJECT positions must all bond;
  support positions are exempt (support vs. object is the one
  allowed mix — Marlena, Dec 11, 2026). A mix fails with a
  plain-words reason naming both positions (1-based) and the fix,
  `FailedPosition` = the later position. Resolved material = the
  live tray's material for the mapped tray, falling back to the
  file's declared material.

## B4 — support positions from the plate (BambuPlatePackager)

- `GcodeHeader` gains `SupportFilament` (int?, 0-based filament
  index, same value as `project_settings.config`) and
  `FilamentIsSupport` (List<int>, 0/1 per filament).
- `ParseGcodeHeader` parses `support_filament` and
  `filament_is_support` header keys.
- New `ReadPlateSupportPositions(platePath)` returns the used
  positions that are support (empty when the plate carries neither,
  never throws). `TryAutoRemap` reads it and passes the positions
  into `AutoRemap.Remap`.

## Verification

- auto-remap-harness: 97 passed, 0 failed (new sections G: no-mix
  gate, support exception, closest-match offer, bond table,
  substitutes; H: same-unit preference).
- gcode-tool-remap-harness: 84 passed, 0 failed (new section (c):
  the Concave pending case — remap logged, gate satisfied, no
  file-tool hold, dispatch continued; new predicate section:
  `DispatchToolRemapApplies` queued=true, pending=true,
  printing=false, done=false; `LiveResliceDiagnosisApplies` stays
  queued-only).
- live-color-reslice-harness: 90/90. filament-override-harness:
  33/33. two-filament-slice-harness: 71/71.
- queue-clearing-harness: 103/104 — the one failure (C2, "second
  attempt + same exit = no retry") is PRE-EXISTING, failing
  identically on the clean tree. O1/O2 were updated to the Dec 11
  rule (a mixed PETG+PLA "any" plate now HOLDS with "do not bond
  together"; a same-type PETG+PETG "any" plate resolves).
- plate-harness: 162/164 — D14 (filament_map=2 on X2D with verified
  aux feed) and H14b (Bambu discovery with a known URL) are
  PRE-EXISTING, failing identically on the clean tree.
- Harness repoint: gcode-tool-remap-harness and
  two-filament-slice-harness referenced FROZEN copies
  (`src-1772/...`, `C3DBridge-2026.1203.1788-two-filament-slice/...`)
  and were testing old code — both now reference the live `src/`
  (csproj HintPath + run.sh) and their version pins read the new
  version. The exact-version-pin pattern breaks on every bridge
  version bump; the remaining stale pins (bed-clear-recheck,
  install-slicers, optimizations, bridge-errors-permanent-fixes)
  were not run or updated here.
- One warning CS8602 at FarmPoller.cs:2336 (`result.TrayMap`
  possibly null in `TryAutoRemap`) is PRE-EXISTING — the clean tree
  builds with the same warnings.

## Deploy order

Dashboard first (2026.1211.0103), then this bridge via Get updates.
The tool-head fix needs BOTH sides live to work end to end (the
dashboard corrects/flags the slot at pre-flight; the bridge remaps
at dispatch). The bridge side must follow before the Concave job is
expected to start — the live bridge (2026.1210.2240) still has the
queued-only gate. Bridge installs go via GitHub Get updates only,
never manual Action1 install.
