# Bridge 2026.1207.2256-bed-clear-printer-complete

## What changed

Marlena's rule (Dec 7, 2026): most jobs are never marked Collected.
Tapping **Complete on the printer's own touchscreen** must mark the job
done AND clear the bed — no dashboard 'Collected' step, no manual step
at all. Evidence: she pressed Complete on the U1 long ago, yet the
dashboard still showed 'Awaiting bed clear 1' / 'Clear the bed before
the next print' for the finished 6-hangers (Dec 6, 22:03:33).

Root cause: the dashboard's bed-clear machinery was Bambu-only. The
U1 "had no bed_clean concept and stayed 'unknown'" (existing code
comment), so its bed flag never cleared except by a manual `collected`
mark — which nobody does. The Bambu side had the same hole in one
direction: tapping Complete on a Bambu screen produced no bed-clear
signal either (only the bed_clean control, a new print start, or the
30-minute bound).

## How completion is detected

A new pure decision class, `PrinterCompleteAck` — the acknowledgement
is a **transition** in the printer's own native completion word,
observed on two consecutive live polls:

- U1 (Moonraker `print_stats.state`): `complete` -> `standby` =
  the operator tapped Complete on the touchscreen (the U1's
  print_stats resets to standby when the completion is
  acknowledged); `complete` -> `printing` = a new print started.
- Bambu (MQTT `print.gcode_state`): `FINISH` -> `IDLE` = the
  operator tapped Complete on the screen; `FINISH` -> `RUNNING` =
  a new print started.

Only an observed transition fires. A bare idle/standby word with no
observed finish before it proves nothing (the print may still be
sitting on the bed). FAILED / cancelled / error words never produce
an ack (a failed print's remains may still be on the bed). An offline
gap resets the previous word — a printer that rebooted while the
bridge was away must never look "acknowledged".

The FarmPoller runs `DetectPrinterCompleteAcks(statuses)` every tick,
after the monitor and before the re-check, so the bed clears within
one poll of the tap. The confirmed push carries the new provenance
word `printer_complete` in `bed_clean_confirmed_by` (CONTRACT.md
§D.2 / §F.1). The dashboard (staged 1946) auto-collects the done
job, writes the bed-clear pass, and remembers the confirmation per
printer from that word — exactly like `print_started`.

## U1 bed-clean state (new)

`SnapmakerAdapter` now implements the new `IBedCleanState`
interface — the same bed-clean state the Bambu side has, surfaced on
the status push (`bed_clean_state` / `bed_clean_confirmed_unix` /
`bed_clean_confirmed_by`):

- `MarkPrintFinished` at the finish / error / stop / tray-cancel
  branches the FarmPoller already observes (the monitor's finish
  branch, error branch, tray-cancel branch, and the stop path).
- `MarkPrintStarted` at the print-confirmed-started branch.
- `MarkBedCleanConfirmed("printer_complete")` from the detector;
  `"bed_clean_control"` and `"auto_release_30min"` are refused on
  the U1 (no such control, no such bound — any other word stores
  `""`, never an invented signal).

The state is memory-only (no persist/restore): a restart loses at
most the in-flight awaiting flag, and the printer stays in
`complete` until the tap, so the next live poll re-observes it and
the tap after that still fires. The U1 never enters the re-check
cadence (Bambu only) and never gets the 30-minute auto-release or
the dispatch bed-clean hold (Bambu only) — no start-time
foreign-object safety net exists on the U1 to serve as the bound.

`BambuAdapter` also implements `IBedCleanState`, and
`printer_complete` is now a named source in its
`MarkBedCleanConfirmed` allowlist (the three old sources unchanged).

## What did NOT change

- The re-check cadence (Bambu only, 5 / 60 / 15 min) is untouched.
- The dispatch bed-clean hold stays Bambu-only.
- No snapshot comparison anywhere (there never was one).
- The stale 6-hangers flag cannot clear retroactively: the tap
  happened before any bridge run tracked the transition. It clears
  when the next U1 print starts (`print_started`) — i.e. when the
  6-hangers White/T2 job is sent — or by a manual step. The fix
  prevents recurrence.

## UNVERIFIED — Bambu FINISH -> IDLE

The repo's own notes say `gcode_state` "only resets when a new print
starts" (`MapBambuState`; `BedClearRecheck.cs` says FINISH does NOT
transition to IDLE when the print is taken off). Whether tapping
Complete on a Bambu screen actually produces FINISH -> IDLE has
never been captured. The detector is implemented exactly as the U1's,
and if Bambu never produces the transition it simply never fires
there: the existing signals (print_started, the 30-minute bound, the
bed_clean control) still clear the bed. Live verification owed: tap
Complete on a Bambu after a finish and watch the bridge log for the
transition (`[farm] Bed on '...' confirmed clear: ... (source:
printer_complete).`).

## Verification

- Build: 0 errors (1 pre-existing CS8602 warning in the tray-map
  area, also present on the pre-change build).
- New harness `harness/printer-complete-bed-clear-harness/`: **46/46**
  (detector transition table incl. case/whitespace, no-signal cases,
  both adapter state machines, bogus-source refusal, wire shape,
  FarmPoller wiring pins).
- Regressions against the new DLL:
  - bed-clear-recheck: 91/92 — the 1 failure is the harness's stale
    version pin (it expects the 1794 build string); all behavior
    checks pass. (Run with its HintPath temporarily pointed at the
    current DLL, then reverted.)
  - printer-controls: 247/249 — both failures proven pre-existing
    (identical 2 fail against the pre-change 2213 DLL: the stale
    version pin + the capabilities list check).
  - per-printer-command-queue: 23/24 — the 1 failure is the stale
    version pin (expects 2213).
  - mqtt-recovery: 98/98.
- Contract check (`check-contract.py`, staged 1946 dashboard +
  live bridge src): **48/48 PASS**.
- Dashboard standalone verify
  (`build/verify-bed-clear-printer-complete-1946.php`): **24/24**
  (sources/words, printer_complete push auto-collects + passes +
  remembers, print_started regression, auto_release_30min exclusion,
  bogus/stale/awaiting no-ops, row-button gate U1 vs Bambu, card
  button gate, source pins). PHP lint clean on both edited dashboard
  files.

## Files

Bridge:
- `src/C3DBridge/PrinterCompleteAck.cs` (new)
- `src/C3DBridge/Printers/IBedCleanState.cs` (new)
- `src/C3DBridge/Printers/SnapmakerAdapter.cs` (bed-clean state + status fields)
- `src/C3DBridge/Printers/BambuAdapter.cs` (`IBedCleanState`, `printer_complete` source)
- `src/C3DBridge/FarmPoller.cs` (detector, U1 finish/start marks, dispatch-hold comment)
- `src/C3DBridge/Models.cs` (bed-clean field docs)
- `src/C3DBridge/BedClearRecheck.cs` (fourth-signal note)
- `src/C3DBridge/Program.cs` (version)
- `CONTRACT.md`, `CONTRACT.json` (fourth signal + U1 reporting)
- `harness/printer-complete-bed-clear-harness/` (new, 46 checks)

Dashboard (staged 1946 only, not deployed):
- `includes/farm/trait-c3d-farm-safety.php` (`printer_complete` source,
  auto-collect + remember, U1 comment updates)
- `includes/class-c3d-print-queue.php` (row Confirm button Bambu-only)
- `build/CONTRACT.md`, `build/CONTRACT.json` (same contract text)
- `build/verify-bed-clear-printer-complete-1946.php` (new, 24 checks)

## Live verification still owed (after deploy + Get-updates install)

1. U1 finish + Complete tap on its screen → the bed clears within
   one poll; the done job auto-collects; 'Awaiting bed clear' drops.
2. Bambu finish + Complete tap → bridge log shows the FINISH -> IDLE
   transition (or proves it never happens — see UNVERIFIED above).
3. The 6-hangers White/T2 send clears the stale flag via
   `print_started`.
4. U1 queued-job row shows no 'Confirm bed clear' button; Bambu row
   still shows it.
