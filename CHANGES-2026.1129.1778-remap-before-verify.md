# Bridge 2026.1129.1778-remap-before-verify — Changes

**Version:** `2026.1129.1778-remap-before-verify`
**Built:** Nov 30, 2026 (~01:50 EST). **Build only — NOT deployed, NOT uploaded to Drive.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched, no print job / order / label was touched, no printer access code was recorded anywhere.
**Baseline:** `src-1777` (`2026.1129.1777-access-code-persist`).
**Spec:** `SPEC-2026.1129.1778-remap-before-verify.md`. Companion: dashboard 0310 (built in parallel by another agent; the coordinator verifies, zip-checks, and uploads to Drive).

## What broke (Nov 29, 2026, ~20:16 EST)

The Echo Spot mount (eBay 10-15492-46402, black) failed to print on the X2D (10.0.0.214): the dashboard re-sliced job farm_1795995520_8376 to plate1.gcode-241.3mf, which STILL lands on filament position 2 / aux nozzle, and the bridge refused it at pre-send verification 6 times ("Plate filament position 2 was sliced for nozzle 2 (aux), but the printer reports no aux feed loaded"). Marlena: "Build a fix to expedite this process. It should be quick."

1. The G-code tool remap (2026.1126.1772) was gated `if (!isBambuPlate && ...)` — "Bambu plates never remap" — so it NEVER ran for the `.gcode.3mf` plate, and the verifier then refused it.
2. The slice report declared no tool / filament / plate, so the dashboard logged "File declares no tool" for slices that declare one.

## What this build does

1. **Bambu plates remap BEFORE pre-send verification.** In `FarmPoller.TryStartFarmJobAsync` (after packaging, before verification): a plate that declares a nozzle that is not the live head for the job's material+color is remapped to the live head — always the **main nozzle (T0 / logical 1)**, the AMS feeds the main nozzle only — repackaged into a valid plate on a **temp file only** (never the stored slice), verified, and the pre-send verifier checks the REMAPPED plate. Conditions, all required: Bambu plate + dual-nozzle adapter + slice gate ON + QUEUED job only (`LiveResliceDiagnosisApplies`) + a live head exists AND equals the job's own `trayIdx` (a stale slot means no remap; the dashboard corrects the slot or re-slices). No live head → HOLD with a reason; the plate stays as sliced and the verifier decides — never an aux print, never an external spool. A refused remap falls through to the verifier on the ORIGINAL plate; an already-correct plate writes no file. On success the remapped declaration replaces `decl` for the file_parsed totals report and the started reason carries the remap note.
2. **Plate rewrite is consistent across every record that names the nozzle** (`BambuPlatePackager.TryRemapPlateToMainNozzleAsync`): embedded G-code (bare `T<old>` → `T0` + header `filament_map` at used positions → 1), `project_settings.config` `filament_map` (StartPrint derives `nozzle_mapping` from it), `plate_1.gcode.md5` (recomputed, MD5 uppercase), `plate_1.json` `first_extruder` → 0, `slice_info.config` `filament_maps` → all `1`s, `filament_sequence.json` `nozzle_sequence` → all `0`s. Other ZIP entries copied byte-for-byte, in order. Output verified before return (valid plate, config maps read used positions onto logical 1, embedded G-code re-parses to single tool T0 with matching md5); any failure deletes the output and refuses. Never throws.
3. **Planner (`GcodeToolRemap.TryPlanBambuPlate`).** Bambu `filament_map` is indexed per FILAMENT POSITION, value = logical extruder (1 = main, 2 = aux) — not the per-tool reading the U1 plan uses. Checks in order: parseable; exactly one distinct real tool; already-correct only if every used position maps to logical 1 (else inconsistent-plate refusal); nozzle STRICT (file nozzle from the profile label vs live main-nozzle diameter, both known and equal); every used position covered by both maps, maps agree, maps to logical 2 with `physicalMap[logical-1] == 0`; material base-match per used position (missing type never guessed); color non-contradiction via the three-way rule (name vs hex incomparable passes).
4. **Live head resolves named colours (`Safety.cs`).** `LiveHeadForJob` is now table-aware via `ColorHexForName` — a verbatim mirror of the dashboard's `C3D_Farm::ams_color_hex_for_name` (2026.1119.0221): black → `161616`, white → `FFFFFF`, red → `DE4343`, blue → `0A2989`; unmapped names stay unmapped. Without it a "Black" job never matched a slot reporting `161616`, so the remap could never fire. The table is used ONLY by `LiveHeadForJob` (via `ColorsMatchForLiveHead`) and is NOT applied to slicer-declared colours (Bambu black `#000000` ≠ printer-reported `161616`). `ColorsMatch` / `ColorsContradict` are UNCHANGED — the safety gates keep the three-way rule.
5. **Slice report declares filament colour + plate type.** `SlicePoller.SliceDeclarationForReport(decl, gramPlan, usedFilamentPosition)` returns `(tool, material, color)`; `ReportBambuPlateAsync` passes `usedPositions[0]` so a plate's material/colour come from its USED filament position, not the tool-mapped slot (on the Echo Spot plate the tool route says white, the position route says black). `ReportGcodeAsync` passes `plate_type: "gcode"`, `ReportBambuPlateAsync` passes `"plate"`. `DashboardClient.ReportSliceAsync` gained optional `declaredTool` / `declaredFilamentMaterial` / `declaredFilamentColor` / `plateType`; the four keys are always present in the payload (null on started/failed reports).
6. **Duplicate removed.** `BambuPlatePackager.ReadUsedPositions` was a byte-for-byte duplicate of `PreSendVerifier.ReadUsedPositions`; the packager now delegates to `PreSendVerifier.ReadUsedPositions` (now `internal static`) — one read, shared by the remap and the verifier.
7. **No other behaviour changes.** The non-Bambu remap is unchanged (the `RemapLine` refactor into `RewriteBareT` / `RewriteFilamentMapSwap` / `RewriteFilamentMapSet` preserves the U1 per-tool swap exactly; harness section D guards it).

## Files changed (in `src-1778/C3DBridge/`)

- `Program.cs` — version string only.
- `Safety.cs` — `ColorHexForName` (dashboard 0221 table, verbatim) + `ColorsMatchForLiveHead`, used only by `LiveHeadForJob`.
- `GcodeToolRemap.cs` — `RemapLine` refactored into shared `RewriteBareT` / `RewriteFilamentMapSwap` / `RewriteFilamentMapSet` + `ParseFilamentMapLine` / `RebuildFilamentMapLine`; consts `BambuMainTool` / `BambuMainLogical` / `BambuAuxLogical`; `TryPlanBambuPlate` (planner) + `RemapBambuPlateGcodeAsync` (streaming G-code rewrite).
- `BambuPlatePackager.cs` — `PlateRemapResult` record + `TryRemapPlateToMainNozzleAsync`; public `TryReadUsedPositions` (delegates to the verifier's read); `RewriteConfigFilamentMap`, `RewritePlateJsonFirstExtruder`, `RewriteSliceInfoFilamentMaps`, `RewriteFilamentSequenceNozzles`, `Cleanup`, `ReadEntryText`; `using System.Text.Json.Nodes`.
- `FarmPoller.cs` — Bambu plate remap after packaging, before pre-send verification; `CleanupStartFiles` extended with `plateRemappedPath`; remapped decl replaces `decl` for the file_parsed totals report; `remapSatisfiedGate` + `remapNote`.
- `DashboardClient.cs` — `ReportSliceAsync` optional `declaredTool` / `declaredFilamentMaterial` / `declaredFilamentColor` / `plateType` (four keys always present).
- `SlicePoller.cs` — `BuildSliceImageAsync` returns a 4-tuple including the parsed decl; `SliceDeclarationForReport`; `ReportGcodeAsync` passes `plate_type: "gcode"`, `ReportBambuPlateAsync` passes `"plate"` + `usedPositions[0]`.
- `PreSendVerifier.cs` — `ReadUsedPositions` is now `internal static` so the packager shares it (no behaviour change).
- `regression-harnesses/remap-before-verify-harness/` — **new** harness (62 checks, sections A–F; see SPEC §H).
- `regression-harnesses/` (9 existing harnesses) — version-string assertions updated 1777 → 1778 only (access-code-persist 3, ftps-retry 3, gate-toggles 4, live-color-reslice 4, plate 2, printer-controls 2, rescan-fallback header/build comments, wake-recovery 3, ams-material 3).
- `run-all-harnesses.sh` — **new** runner (in `src-1778/`, not in the zip): builds the bridge Release once, then builds + runs every harness with CWD `bridge-machine-update/` and totals the counts.

## CONTRACT.json (new wire names)

`POST /wp-json/c3d-shipping/v1/farm/slice-report` — added to `bridge_sends` AND `dashboard_reads`, notes extended: **`declared_tool`**, **`declared_filament_material`**, **`declared_filament_color`**, **`plate_type`**. `bridge_version_audited` → `2026.1129.1778-remap-before-verify`. `dashboard_version_audited` untouched. `CONTRACT.md` wording untouched.

## Gates (all run Nov 30, 2026, ~01:50 EST, dotnet 8.0.428)

- **Bridge build:** 0 warnings / 0 errors (also 0/0 after the `ReadUsedPositions` dedup refactor).
- **New harness:** **62 passed, 0 failed** (version 1, A Echo Spot replay 30, B no-live-head hold 3, C already-correct 3, D non-Bambu unchanged 8, E slice declaration + wire 8, F dispatch end to end 9).
- **Slice harness:** **79 passed, 0 failed** — identical in the 1776, 1777, and 1778 trees. No regression.
- **Rescan-fallback harness:** **56 passed, 0 failed**.
- **Full regression suite (12 harnesses, same cases as 1777 plus the new one):** **974 passed / 1 failed** — access-code-persist 74/0, ams-material 38/0, ftps-retry 17/0, gate-toggles 78/0, live-color-reslice 90/0, mqtt-recovery 98/0, plate 147/1, printer-controls 194/0, remap-before-verify 62/0, rescan-fallback 56/0, slice-quantity 79/0, wake-recovery 41/0. The 1 failure is the **pre-existing plate H15c** (`Snapmaker no URLs -> LastSnapshotError no_snapshot_source`), the same failure measured in 1776 and 1777. **No behaviour regression.** (Cross-check against 1777: the original 10 harnesses measure 838 passed / 1 failed on the same 839 cases — 1777 measured 831/8 because 7 version-string assertions hard-coded 1776; those are fixed now that the assertions say 1778, leaving only H15c. Access-code-persist, new in 1777, is pre-existing now at 74/0.)
- **Contract check** (`check-contract.py`, dashboard 0309 tree + src-1778): **31 passed, 1 failed** — the single failure is exactly the slice-report endpoint, with exactly the four new keys unread by the 0309 handler (`declared_tool`, `declared_filament_material`, `declared_filament_color`, `plate_type`). Expected: 0309 does not read them; dashboard 0310 does. **The coordinator runs the final check against the 0310 tree.**
- **Duplicate-definition scan:** one true duplicate found and fixed — `ReadUsedPositions` had identical bodies in `BambuPlatePackager` and `PreSendVerifier`; the packager now delegates to the verifier's (single) read. All other new names are defined exactly once. **Placeholder scan:** clean — no TODO/FIXME/placeholder values in the changed files (the only hit is the pre-existing canonical `"XXXX-XXXX"` access-code format doc in `FarmPoller.cs`).
- **CONTRACT.md:** canonical copy byte-identical at `~/workspace/bridge-machine-update/CONTRACT.md` (verified with `cmp` against the dashboard canonical).

## Harness environment note (harness only, not production)

This VM transparently redirects IPv6 TCP to its egress proxy, and .NET's default dual-mode sockets route even a `127.0.0.1` target through IPv6 — a plain .NET client "connects" to the proxy instead of the loopback stub. The new harness applies the same workaround the rescan-fallback harness already documents: `AppContext.SetSwitch("System.Net.DisableIPv6", true)` + clearing the ambient proxy vars in `Main()` before any socket or `HttpClient` exists. Production code is untouched — on the real PC there is no such proxy.

## Zip

- `C3DBridge-2026.1129.1778-remap-before-verify-source.zip` — **795,950 bytes**, SHA-256 `51f9301e990f2e8cc5e6cc6562e04c7c7bb07760c2bae9630574e615d0c6369b`.
- Contents mirror the 1777 zip exactly (same 67-file list): `src/C3DBridge/` source only (no `bin/`/`obj/`) + top-level `CONTRACT.md` + `Install-C3DBridge.ps1` + `Restart-C3DBridge.ps1`. The regression harnesses are not in the zip (same as 1777); they live in `src-1778/regression-harnesses/`.
- **NOT uploaded to Drive. NOT deployed.** (Coordinator handles Drive upload + README.)

## Open items (for the coordinator)

- Final contract check against the 0310 dashboard tree (the 0309 check fails on exactly the four new slice-report keys, as expected — 0310 reads them).
- Deploy is a separate step — this build only. After deploy, the Echo Spot job (farm_1795995520_8376, PLA Black) should remap at dispatch and print on the X2D main nozzle without a re-slice; the P2S latched-fault question is separate from this fix.
