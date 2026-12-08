# Bridge 2026.1207.2349-calibration-controls — printer calibration + home/unload

Marlena, Dec 7, 2026: a visible Calibrate button per printer, an auto-calibration toggle
per printer that runs the printer's full onboard calibration every 14 days, and calibration
puts the printer in maintenance mode until it completes. This is the bridge half, paired with
dashboard 2026.1207.2341-calibration-controls (canonical contract §F.47). `home` and
`unload_filament` already existed for both brands and are unchanged; `calibrate` is new on
the U1 and extended to a full run on Bambu.

## What changed

### Bambu `calibrate` — bitmask CORRECTED, full run

The 1759 comment (and the old contract text) said the `print calibration` option bitmask
was "2 bed leveling · 4 vibration · 8 flow". That was WRONG. Bit 8 is **motor noise
cancellation**, not flow. Three independent sources plus Bambu's own guide agree:

- `bambulabs_api` `mqtt_client.py` — `calibration(bed_levelling=True,
  motor_noise_cancellation=True, vibration_compensation=True)` builds the bitmask as
  `1<<1` (2, bed), `1<<2` (4, vibration), `1<<3` (8, motor noise).
- `bambu-rs` `src/core/command.rs` — `Command::Calibration { bed_level: bit 1 = 2,
  vibration: bit 2 = 4, motor_noise: bit 3 = 8 }`, noting bit 0 (lidar) is X1-only.
- Bambu Lab Printer Calibration Guide — the calibration items are vibration compensation,
  motor noise cancellation, and auto bed leveling.

Flow dynamics calibration is a SEPARATE routine (print-time `flow_cali` /
`extrusion_cali_start`), never a bit of the `calibration` command. Homing has no bit:
every routine homes the axes as part of its run.

- Correct bitmask: **2 bed leveling · 4 vibration · 8 motor noise cancellation**.
  Full run = **14** (2|4|8). A `calibrate` with no `calibration_option` (null) runs the
  full 14. Bits outside 14 (0, 1, 15, 16, …) are refused with a plain reason, never
  masked — a lidar bit (1) on a non-X1 printer must not silently become a different run.
- `BambuAdapter.BuildCalibrateCommand` doc fixed; new `FullCalibrationOption = 14`,
  `ResolveCalibrationOption(int?)` (null → 14), `DescribeCalibrationOption(int)`
  (plain-words routines). `CalibrateAsync` uses the resolver.
- Note on the canonical contract's "0 = the printer's default set" line (§F.47): the
  dashboard's own code never sends 0 — it maps "none ticked" to 14 before sending, and
  refuses bits outside 14 — so the bridge's refusal of 0 is unreachable from the
  dashboard UI. No verified source establishes what option 0 runs on the printer, so
  the bridge refuses it rather than guessing; if 0 is ever meant to mean "full run",
  the dashboard should send null (omitted) or 14.

### U1 `calibrate` — NEW, verified entry points only

The U1 runs Klipper/Moonraker (Paxx firmware). Its vendor routines are touchscreen-driven
(Settings > Device Calibration), but two have verified G-code entry points, and those are
the ones this build runs. Nothing was guessed.

- `BED_MESH_CALIBRATE PROBE_COUNT=11,11` — Snapmaker's own wiki shows Snapmaker Orca
  emitting exactly this form for auto bed leveling. Runs cold (no bed preheat — Klipper
  accepts a cold mesh; the vendor's heated variant heats first on the touchscreen; live
  verification should compare before adding a preheat step).
- `SHAPER_CALIBRATE` — proven on the U1 by triage log #913 (`~/workspace/u1triage/`,
  "Set action code SHAPER_CALIBRATING", "Shaper calibration data written to ... file").
- Run order: probe support → `G28` (verified homed) → mesh → `SAVE_CONFIG` → shaper →
  `SAVE_CONFIG`. A step failure stops the run with the plain reason. Each `SAVE_CONFIG`
  restarts Klippy (the bridge waits for `/printer/info` state `ready` afterwards).
- Completion is observed from Moonraker `/server/gcode_store`, not `print_stats` — a
  calibration macro does not change `print_stats.state`, so the printer reads "idle"
  throughout. Markers are Klipper master's own lines: `Bed Mesh state has been saved to
  profile` (`klippy/extras/bed_mesh.py:1709`) and `Shaper calibration data written to`
  (`klippy/extras/resonance_tester.py:502`). A step that never produces its line within
  15 minutes fails; a Klipper `!!` error line fails the step with the line verbatim; an
  unreadable gcode store for the whole wait fails as unobservable, never claimed complete.
- A support probe (`printer/gcode/help`) runs synchronously first: definitive absence of
  `BED_MESH_CALIBRATE` / `SHAPER_CALIBRATE` refuses the control immediately as failed.
  Any other `*CALIBRAT*` command the live printer lists is logged as a discovery aid,
  never executed unreviewed.
- NOT implemented, deliberately: Multi-toolhead Offset Calibration and Dynamic Flow
  Calibration have NO public G-code entry point — both are touchscreen-only. No macro
  name for either was found in Snapmaker's wiki, the U1 FAQ, or public sources. They
  stay an operator step on the printer's screen.

### Calibration lifecycle reporting (agreed handshake, §F.47)

- While a run is in progress the bridge sends `calibrating: true` on that printer's
  status push. On success it stamps `last_calibration_unix` (UTC epoch of completion)
  and clears `calibration_error`; on failure it keeps the last success time, sets
  `calibration_error` to the plain reason, and reports the failure via the
  control-report path. A control report's `ok` means the printer ACCEPTED/STARTED the
  run, never that it finished — completion is observed afterwards and reported on the
  status push.
- While a printer is calibrating, the bridge refuses every other control on it except
  `emergency_stop` (which has no state gate by design) and holds new jobs with the hold
  key `calibrating`. This guard exists because the printer reports "idle" during a run
  on both brands, so live-state gates alone would let a load/home/temp control collide
  with the moving toolhead and hot bed.
- Completion signals, per brand:
  - Bambu: no explicit "calibration finished" MQTT signal exists, so the bridge watches
    the printer leave idle and return to idle (up to 45 minutes; never leaves idle
    within 10 minutes = did not start; an error state fails the run at once with the
    fault summary). This is documented in code as an honest approximation, never a
    guarantee.
  - U1: each step is observed from the gcode store as above.
- Only the OUTCOME is persisted, to `calibration-state.json` beside
  `bridge-config.json` (`CalibrationStateStore.cs`, modeled on `BedCleanStateStore.cs`;
  tolerant load — missing/corrupt/wrong-version → empty, never throws). An in-flight
  run is NOT persisted: after a bridge restart `calibrating` restores as false and the
  dashboard keeps its maintenance note because `last_calibration_unix` is not fresh.
- The bridge does NOT own maintenance mode and does NOT invent a 14-day timer. The
  dashboard sets the maintenance note when calibration is queued/started and clears it
  on a success report (or on observing `calibrating` false + fresh
  `last_calibration_unix`); it keeps the note on failure. The dashboard serves, per
  printer in machine-config `printers[]` (§Q.1), `auto_calibration_enabled` (bool),
  `auto_calibration_interval_days` (14), `maintenance_mode` (bool), and owns the
  14-day trigger. Per the canonical contract the bridge does NOT read these settings
  yet (same precedent as `debug_capture_minutes` / `home_power_allowed`): the tolerant
  parser (`DashboardClient.ParseCalibrationSettings`, harness-pinned) is staged for the
  future build that wires machine-config `printers[]`; no call site feeds it in this
  build.

### Capabilities — `calibrate_u1` (dashboard-defined token)

Bare `calibrate` has been in the bridge's capabilities list since 1760 while the bridge
executed it Bambu-only, so it proves nothing about the U1 — and the dashboard's U1
Calibrate gate reads ONLY `calibrate_u1` (canonical contract §D.1 / §F.47,
`class-c3d-watchtower.php` `calibrate_u1_capability()`). This build lists
`calibrate_u1` in `BridgeCapabilities` now that it executes `calibrate` on the U1.
Without it the dashboard never shows the U1 Calibrate button. This is the dashboard's
own token, not a bridge invention; `calibrate` / `home` / `unload_filament` wire names
are unchanged.

## Verification

- Build: 0 errors, 5 warnings — SSH.NET NU1903 vulnerability warnings (pre-existing)
  plus one pre-existing CS8602 at `FarmPoller.cs(2210,40)` (tray-map helper, untouched
  by this work; also present on the pre-change build).
- New harness `harness/calibration-controls-harness/`: **57/57** (Bambu bitmask incl.
  the 8 = motor noise correction, null → 14, 0/1/15/16 refused, exact
  `BuildCalibrateCommand(14)` JSON, descriptions; U1 scripts/markers, gcode-store
  parse + marker scan incl. stale-marker and `!!` cases, homed/ready parses,
  gcode-help probe; `PrinterStatus` wire names; `CalibrationStateStore` round-trip +
  corrupt/missing tolerance; settings parse both envelope forms + bad-interval
  fallback; capabilities incl. `calibrate_u1`, never `power`; `FarmControl`
  deserialization with/without `calibration_option`).
- Regressions against the new DLL:
  - printer-controls: 247/249 — both failures proven pre-existing (identical 2 fail
    against the pre-change build, per the 2256 notes: the stale version pin expecting
    2026.1206.2252-fan-active-toolhead, and the capabilities-length check expecting
    27 while the list has grown).
  - mqtt-recovery: 98/98.
  - per-printer-command-queue: 23/24 — the 1 failure is the stale version pin
    (expects 2026.1207.2213-per-printer-command-queue).
- Contract check (`check-contract.py`, staged 2341 dashboard + live bridge src):
  **48/48 PASS**. First run was 47/48 — the single failure was the canonical
  CONTRACT.json missing the three new fields in the status endpoint's
  `printer_fields_sent` (they were already in `printer_fields_read`); the dashboard
  coordinator landed them in the canonical contract at 04:54 UTC and the re-run
  passed with no bridge change.
- Contract (bridge copy): `CONTRACT.md` / `CONTRACT.json` updated — the three status
  fields, the corrected bitmask (8 = motor noise, null = full 14), the U1 entry
  points, `calibrate` idle only (Bambu + U1), the lifecycle handshake, and the
  `calibrate_u1` capability token.

## Live verification still owed

- First real calibration run on each printer: Bambu full-run 14 actually runs all
  three routines (bed leveling + vibration + motor noise); U1
  `BED_MESH_CALIBRATE` / `SHAPER_CALIBRATE` / `SAVE_CONFIG` accepted on the live Paxx
  firmware; U1 gcode-store markers observed live; `calibrating` status observed on
  the Farm card during a run; maintenance-mode set/clear observed (set on queue,
  cleared on success, kept with the reason on failure).
- U1 cold-mesh result compared against the touchscreen heated run before any preheat
  step is added.
- Any extra `*CALIBRAT*` commands the live U1 lists in `gcode/help` (logged by the
  probe, never executed unreviewed).
- Bridge restart mid-calibration: `calibrating` restores as false, dashboard keeps
  its maintenance note (by design — confirm it behaves that way live).

## Files

Bridge:
- `src/C3DBridge/Program.cs` (version)
- `src/C3DBridge/Printers/BambuAdapter.cs` (bitmask correction, resolver, describer)
- `src/C3DBridge/Printers/SnapmakerAdapter.cs` (U1 calibration: probe, steps, markers, homed/ready waits, SAVE_CONFIG)
- `src/C3DBridge/CalibrationStateStore.cs` (new — persisted calibration outcomes)
- `src/C3DBridge/Models.cs` (`PrinterStatus`: `Calibrating`, `LastCalibrationUnix`, `CalibrationError`)
- `src/C3DBridge/DashboardClient.cs` (status push fields, `calibrate_u1` capability, staged settings parser)
- `src/C3DBridge/FarmPoller.cs` (calibration tracker, control guard, `calibrate` branches, both watchers, job-start holds)
- `src/C3DBridge/Worker.cs` (calibration overlay onto statuses)
- `CONTRACT.md`, `CONTRACT.json` (bridge copy)
- `harness/calibration-controls-harness/` (new, 57 checks)
