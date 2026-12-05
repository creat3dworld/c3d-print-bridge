CHANGES — C3D Bridge 2026.1204.1797-per-unit-dryer
====================================================
Date: 2026-12-05
Base: 2026.1204.1796-multi-copy (main at cca2653, incl. the
2026.1204.1797-remap-black AutoRemap fix and the
2026.1204-light-wake fix — both already on main, both in
this tree)
Version bump: Program.cs 2026.1204.1796-multi-copy ->
2026.1204.1797-per-unit-dryer
Deploy: NOT deployed. Push to GitHub main, then install via
Get updates in the bridge tray (Marlena's rule, Dec 4, 20:17:
bridge installs go via GitHub only — NO Action1 install
step). Rollback: 2026.1204.1796-multi-copy. No print started.
No printer touched. No dashboard contacted. No dashboard
change of any kind by this build (the dashboard half,
2026.1204.0352-per-unit-dryer, is built in parallel and
consumes the new wire fields).

THE FAILURE (Dec 4, 2026)
---------------------------
The X2D now has TWO AMS units (AMS-A: PETG Black/White/
#F72323, PLA Blue; AMS-B: ABS Black, ASA Black, PLA
#5F6367, PLA Black) that work independently — one unit can
dry while the other prints. Marlena's rule: "Don't stop a
job if it's drying and it needs the other ams unit."
Investigation (Dec 4, 22:12, code-proven): the dashboard's
printer_live_for_assignment() blocks EVERY job on the X2D
whenever either unit dries, because the dashboard only ever
sees one flat dryer block. Root cause on the bridge side:
ParseAms kept only the FIRST unit with drying data ("first
non-empty one wins") and dropped per-unit identity; AmsState
carried only flat fields (dry_status, dry_state,
dry_sub_status, dry_temp, dry_humidity,
dry_remaining_minutes, dry_refusals) with no per-unit list;
the status push sent slots[] with no ams_id per slot
(AmsSlot.AmsId existed internally, just not serialized).
Mirror gap: StartAmsDryingAsync refused unless the PRINTER
was idle — printer-wide, not per-unit — while
BuildAmsDryingCommand already took an amsId.

WHAT THIS BUILD CHANGES
------------------------
- Models.cs: new record AmsDryUnit (ams_id, state,
  sub_status, temp, humidity, remaining_minutes, refusals).
  AmsState gains DryUnits (List<AmsDryUnit>, one decoded
  block per unit reporting a drying datum, in printer
  order) and ActiveTrayNow (internal, the raw
  print.ams.tray_now — the tray feeding the print).
  The flat dry_* fields stay, carrying the first unit
  with drying data, for old-dashboard compat only.
  FarmControl gains DryAmsId (int?, the AMS unit a dry
  start/stop targets; null = bridge picks by material
  alone, as before).
- Printers/BambuAdapter.cs ParseAms: keeps a dry block
  PER UNIT (DryUnits) instead of first-with-data; reads
  print.ams.tray_now (string or number; null when
  absent, never guessed). ParseDryBlock itself is
  unchanged — it already decoded one unit correctly.
- Printers/BambuAdapter.cs: new internal statics
  PrintingAmsUnit (tray_now -> feeding unit: tray/4 on
  a regular AMS, the unit id itself on an AMS-HT,
  254/255 external spool = no AMS unit, null = unknown)
  and DryStartGate (per-unit gate — see below).
- Printers/BambuAdapter.cs ResolveDryTray gains a
  target-unit parameter: with a target unit it prefers
  a tray on that unit and only falls back to the first
  match on any unit when the requested unit has no
  matching tray with a filament code; without one it is
  the old first-match behaviour. Code-less matches are
  still skipped in both passes.
- Printers/BambuAdapter.cs StartAmsDryingAsync gains
  dryAmsId: the tray resolves on the target unit first,
  and the start is refused ONLY when the printer is
  actively printing/paused FROM the unit actually
  resolved (DryStartGate). A print feeding from the
  other unit, or from the external spool, does not
  block it. A printing/paused printer that reports no
  tray_now (or an unrecognized tray) is refused rather
  than guessed — fail closed. Idle / error / finished
  states allow the start. StopAmsDryingAsync gains
  dryAmsId the same way (names the unit to stop).
- FarmPoller.cs ExecBambuAmsDryAsync passes
  control.DryAmsId to start/stop and names the unit in
  the control detail.
- DashboardClient.cs status push: slots[] now serializes
  ams_id per slot; ams gains dry_units (one entry per
  unit: ams_id, state, sub_status, temp, humidity,
  remaining_minutes, refusals) alongside the existing
  flat fields.
- CONTRACT.md §E ams row + §F.1: dry_units and
  dry_ams_id documented; the stale "ams_id 0" note in
  §465 corrected (ams_id is the resolved tray's unit);
  the ams_dry_start gate rewritten per-unit.
- CONTRACT.json: dry_units in ams_fields (+ new
  dry_unit_fields list for the nested entries), ams_id
  in ams_slot_fields, dry_ams_id in farm/controls
  bridge_reads + dashboard_serves. The dashboard build
  copy (~/workspace/goals/shipping-dashboard-with-auto-
  rate-shopping/build/CONTRACT.json) was synced with
  the identical additions — the two copies are identical
  again. check-contract.py gained "du" in the
  heartbeat/status read variables: the dashboard's
  heartbeat handler iterates dry_units as $du (the same
  reason "slot" is in that list); without it the checker
  could not see the handler's reads of the nested
  dry-unit fields.

NOT changed: ParseDryBlock decode (unchanged — the
decode itself was already right); the MQTT
ams_filament_drying payload shape (unchanged — ams_id
was already the resolved tray's unit); the flat dry_*
fields (unchanged semantics, compat only); capabilities
(no new capability — the dashboard detects per-unit
support by reading dry_units, version >= 1797
fallback); no new wire names beyond dry_units,
dry_ams_id, and slots[].ams_id.

FILES
-----
- src/C3DBridge/Program.cs (version bump only)
- src/C3DBridge/Models.cs (AmsDryUnit, AmsState.DryUnits
  + ActiveTrayNow, FarmControl.DryAmsId)
- src/C3DBridge/Printers/BambuAdapter.cs (ParseAms
  per-unit, PrintingAmsUnit, DryStartGate,
  ResolveDryTray target unit, Start/StopAmsDryingAsync
  dryAmsId)
- src/C3DBridge/FarmPoller.cs (passes DryAmsId)
- src/C3DBridge/DashboardClient.cs (dry_units + slot
  ams_id on the status push)
- CONTRACT.md, CONTRACT.json (bridge copy)
- SPEC-2026.1204.1797-per-unit-dryer.md (new)
- CHANGES-2026.1204.1797-per-unit-dryer.md (this file, new)
- harness/printer-controls-harness/Program.cs (31 new
  1797 pins; harness/ is untracked by design, ships in
  the version tree only, never committed)
- harness/watchdog-harness/Program.cs (version literal
  only — test maintenance)
- harness/mqtt-recovery-harness/Program.cs (ResolveDryTray
  calls gain the target-unit argument, null = first-match
  as before — the 3-arg signature broke the 2-arg
  reflection calls; caught by the harness run, not by
  the build)

VERIFICATION (this VM, Dec 5, 2026)
--------------------------------------
- dotnet build -c Release: 0 warnings, 0 errors.
- printer-controls-harness: ALL PASS (224 checks;
  31 new 1797 pins: per-unit dry blocks, first-match
  fallback, idle-target refusal — see SPEC §4).
- watchdog-harness: 10 passed, 0 failed.
- slice-quantity-harness: 136 passed, 0 failed.
- mqtt-recovery-harness: 98 passed, 0 failed.
- Contract check: 32 passed, 0 failed (live bridge
  tree vs dashboard 2026.1204.0352-per-unit-dryer).
- Every .ps1 pure ASCII, no BOM (41 files checked,
  zero non-ASCII bytes) — standing rule from the Dec 4
  parse failure.
- Full harness sweep: every other harness green except
  pre-existing stale-version pins (ams-material,
  ftps-retry, g1-cache-reprint, live-color-reslice,
  manual-filament-sync, plate, thermal, updater-
  install-location, wake-recovery — each pins an older
  build string) and gate-toggles (same 2 wake-behavior
  failures on the pristine pre-1797 tree, proven by
  git-stash round-trip: the harness still expects a
  wake on a printing printer, which the 1796 light-wake
  amendment deliberately stopped) and bed-clear-recheck
  (build fails: its csproj points at a 1794 version-tree
  DLL that does not exist in this repo — pre-existing
  broken harness config). None of those is caused by
  this build; none was fixed here.

SHIP RECORD (Dec 5, 2026)
----------------------------
- Commit: 78e49cf (main) — verified by fetching the raw
  Program.cs from GitHub: Version reads
  2026.1204.1797-per-unit-dryer (the exact check the
  updater does).
- Zip: C3DBridge-2026.1204.1797-per-unit-dryer-source.zip,
  2,791,743 bytes, SHA-256
  c8ffece547abe385362bc12f0cace18fdfb938c7a74114bc21af82c4f87ce614
  (110 files: live src minus bin/obj, tools, CONTRACT.md,
  the three root .ps1 scripts, and the four harnesses
  touched by this build).
- Drive: folder "source code 3d"
  (1eI61RraAXf_f-aCm6trOwDWk45c8GVot), file ID
  1YzyMgoalkUwlkD-mnB72-N_4njV9KCtI — download-back
  verified, SHA matches.
- Nothing deployed, nothing run on 3d1PC, nothing
  installed anywhere. Install is via Get updates only.
- Dashboard-side files touched by this build (outside
  the bridge repo — dashboard builder to confirm):
  build/CONTRACT.json (synced identical with the bridge
  copy) and build/tools/check-contract.py ("du" added to
  the heartbeat/status read variables).

OPEN ITEMS (see SPEC for detail)
---------------------------------
- FIRST-USE LIVE VERIFICATION OWED: the ParseDryBlock
  decode (info bits 4-7 / 22-25, temp, humidity_raw,
  dry_time, dry_sf_reason) is protocol-verified from
  BambuStudio DevFilaSystem.cpp ParseAmsInfo() and
  bambu-printer-manager, but no drying command has ever
  run from this bridge and the decode has never been
  verified live on Marlena's AMS 2 Pro. The first real
  heater start/stop on the X2D is first-use verification
  (the bridge reports the printer's answer honestly; a
  rejected command fails the control, never claims
  success). The tray_now gate has the same status: the
  field is documented in three independent sources
  (Bambuddy MQTT docs, OpenBambuAPI, Home Assistant
  community) as `ams_id * 4 + slot`, but it has never
  been observed in a live report from Marlena's X2D —
  the first dry start during a print is the live proof.
- Gate caveat: DryStartGate reads the tray feeding AT
  EXECUTION TIME. A multi-unit print that later switches
  to the drying unit is not covered by the bridge gate;
  the dashboard's assignment gate (dry_units) is the
  layer that keeps jobs off a drying unit.
- The dashboard half (0352) owns its CONTRACT.md copy
  text and the checker change above is in the shared
  build tools — confirm with the dashboard builder that
  the "du" read-variable addition stands.
