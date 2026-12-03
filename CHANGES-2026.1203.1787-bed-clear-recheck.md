# 2026.1203.1787-bed-clear-recheck — Changes (bridge)

**Base:** live bridge source (which already reports
2026.1202.1786-manual-filament-sync — see the rebase note below).
**Scope:** bed-clear re-check cadence, bridge half (dashboard
2026.1203.0324-bed-clear-recheck is the other half). Marlena's spec,
Dec 3, 2026, 07:30: re-check every 5 minutes while a job waits on a
bed-clear hold (adjustable), every hour while no job waits, 15 minutes
after the last job's finished signal — and when a check finds the bed
clear, auto-dismiss the hold so the next job can proceed, no manual
step.

## The honest detection story (do not fake this)

There is NO standalone printer query that returns "bed
clear/occupied", and the printer's `gcode_state` word does NOT
transition FINISH → IDLE when the operator takes the print off the
bed — the word is the last job's outcome and only resets when a new
print starts (`MapBambuState` in `BambuAdapter.cs` documents this;
`BedCleanAsync` stays gated on a fresh FINISH/FAILED read for the
same reason). The MQTT Push summary carries only
gcode_state/subtask_id/print_error/hms — no bed-occupancy field.
`bed_clean` (MQTT + Fleet Hub opt) is a fire-and-forget routine
trigger that returns NO verdict. So the auto-dismiss fires ONLY on
two real, named signals (plus the manual control, which arrives
from the dashboard):

- `print_started` — fresh live state shows the printer printing
  (mapped state "printing" or native word RUNNING): a print started,
  so the printer's own start-time foreign-object check
  (HMS 0300-8017) passed.
- `auto_release_30min` — the existing 30-minute bound elapsed.

"No signal" is never treated as "clear". An offline/unreachable
printer proves nothing, even past the bound. Snapshot comparison
stays OUT — no snapshot code runs anywhere in this build.

## What changed

- New `BedClearRecheck.cs` — pure decision logic, no I/O:
  `HoldMinutes = 30`; `DueReasons` / `IsDue` (waiting / idle /
  post-finish triggers, independent; post-finish fires once per
  finish, a new finish re-arms it); `DismissalFor` (print_started
  on printing/RUNNING; auto_release_30min at/after 30 minutes;
  null otherwise — including offline and undated holds).
- `FarmPoller.cs` — `BedCleanHoldMinutes` now `=
  BedClearRecheck.HoldMinutes` (one source of truth). `PollAsync`
  calls `RecheckBedsAsync(jobs, ct)` last (after
  `MonitorFarmActiveAsync`). `RecheckBedsAsync` iterates
  `_printers.All.OfType<BambuAdapter>()` only (the U1 never enters),
  checks whether a re-check is due for each printer in
  `awaiting_confirm`, stamps the last-recheck time (and the
  post-finish-done-for stamp when that trigger fired), re-reads
  fresh live state via `BambuAdapter.GetStatusAsync`, applies
  `DismissalFor`, marks confirmed with the source word, logs, and
  clears in-memory `bed-clean` holds for waiting jobs on that
  printer. New `NoteBedFinished()` helper replaces the four
  `MarkPrintFinished()` call sites (stop, bed-fail, finish, error)
  and stamps the finish time idempotently; the 30-minute release
  site now passes `"auto_release_30min"`. The dispatch-time hold
  block is untouched.
- `Models.cs` — new `BedClearRecheckSettings` record
  (`waiting_minutes` / `idle_minutes` / `post_finish_minutes`,
  defaults 5 / 60 / 15, `Effective()` clamps null/missing/out-of-range
  per key to the defaults); `FarmJob.BedClearRecheck` +
  `BedClearRecheckEffective`; `PrinterStatus.BedCleanConfirmedBy`
  (`bed_clean_confirmed_by`).
- `Printers/BambuAdapter.cs` — `_bedCleanConfirmedBy` +
  `BedCleanConfirmedBy` property; `MarkBedCleanConfirmed(string
  source = "")` stores only the three exact words
  (`bed_clean_control` / `print_started` / `auto_release_30min`),
  anything else stores ""; `MarkPrintStarted()` →
  `MarkBedCleanConfirmed("print_started")`; `BedCleanAsync()` →
  `MarkBedCleanConfirmed("bed_clean_control")`; the status
  projection includes `BedCleanConfirmedBy`.
- `DashboardClient.cs` — the status-push projection adds
  `bed_clean_confirmed_by = p.BedCleanConfirmedBy`, so the
  dashboard can name the signal as the pass's provenance.
- `Program.cs` — version 2026.1203.1787-bed-clear-recheck.
- `CONTRACT.md` (bridge copy) synced to the canonical dashboard
  copy — it had drifted behind the 0322 canonical and now matches
  exactly; `bed_clean_confirmed_by` added to the status endpoint
  (both lists) and `bed_clear_recheck` to farm/jobs (both lists).

## What did NOT change

- The 30-minute auto-release bound (still the bound — never hold a
  job forever), the printer's start-time check as the safety net, the
  dispatch-time bed-clean hold, the `bed_clean` control flow, or the
  U1 (no bed_clean concept, unaffected).
- The `bed_clean` MQTT shape, the status-push interval (30s), or any
  other wire field.

## Verification

- New harness `harness/bed-clear-recheck-harness`: **50 passed, 0
  failed** — bound = 30; `Effective()` defaults/clamps; FarmJob
  deserialization of the wire shape; due timing (waiting 4:59 no /
  5:00 yes; idle 59:59 no / 60:00 yes; post-finish 14:59 no / 15:00
  yes, once only, new finish re-arms); dismissals (printing/RUNNING
  → print_started; FINISH 29 min no / 30 min yes; FAILED 10 min no /
  45 min yes; offline 60 min no; undated hold no; bare IDLE no); X2D
  mount scenario (awaiting since Dec 1 19:00:36, re-checked Dec 3
  07:30 → due, dismissed by bound); adapter source tracking
  (including bogus source → "", re-mark keeps original finish time);
  wiring pins (RecheckBedsAsync called; `OfType<BambuAdapter>()`; no
  `Snapshot` identifier in BedClearRecheck.cs); `Program.Version`.
- `dotnet build -c Release` 0 warnings / 0 errors (the build is the
  authoritative duplicate check for C# — a true duplicate type or
  method in the same namespace fails it; the new names are defined
  once each). Placeholder scan clean for the new code (hits are
  pre-existing HMS `XXXX` format strings in comments).
- Contract check 32/32 PASS vs the 0324 dashboard tree and this
  tree.
- NOT verified here (needs the live printer after deploy): the MQTT
  read on a due re-check and the push delivery of
  `bed_clean_confirmed_by` — first-use verification on the shop PC,
  like every other status field's first use.

## Rebase note — read before deploying

This build was made on a FRESH copy of the live bridge source, per
the task — but that live source already reports
2026.1202.1786-manual-filament-sync (the 1786 tree and the live src
diff identical, excluding bin/obj). So 1787 was built ON 1786 code,
not parallel to it: **1787 contains all 1786 changes** (the
unreported-tray `set_filament` resolver, `AmsState.UnitIds`, and
everything else in the 1786 CHANGES file). Deploying 1787 therefore
also deploys 1786 — the 1786 deploy, if it happens first, becomes a
no-op for content; if 1786 deploys after 1787, it would REGRESS the
re-check. Deploy 1787 once and retire 1786, or rebase 1786 forward
onto 1787. (The dashboard side has the opposite situation: the 0324
dashboard build does NOT contain the parallel
0324-manual-filament-sync changes — see its CHANGES file.)

## Deploy steps (when approved — NOT done here)

Back up bridge.log + failed-slices first (deploy truncates them);
download the zip from Drive "source code 3d" in Edge on 3d1PC and
verify size + SHA-256 on the PC; stop via schtasks /End, confirm
ZERO C3DBridge processes, install in-process with -InstallDir
'D:\C3D-Tools\Bridge' -SourceDir
'D:\C3D-Tools\Bridge-Update\2026.1203.1787-bed-clear-recheck';
restart only via schtasks /End + /Run as Admin; verify the log line
"[machine-config] This bridge is
2026.1203.1787-bed-clear-recheck" and the self-test.

## Staging

- Source zip uploaded to Drive folder "source code 3d"; dashboard
  build README top entry added (local + Drive copy). STAGED, not
  deployed.
