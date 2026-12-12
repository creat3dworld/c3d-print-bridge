# 2026.1212.1639-pause-source (bridge + dashboard) — built, NOT deployed

Base: 2026.1212.1630-final-reaudit-fixes. No deploy, no live test.

Dec 12, 2026: the P2S paused 15:47:46 and the X2D 16:06:55 with
no reason on the dashboard. Audit found three holes: failure
auto-pause (default ON) reported only the failure event, never
the paused job; a printer-initiated pause seen by the monitor
was dropped when it was not a runout, HMS unattached; the
dashboard paused branch overwrote the reason with generic text
and stored HMS only on failed reports.

## Contract
- New `pause_source` on farm/job-report (CONTRACT.md §C,
  CONTRACT.json values): exactly one of `dashboard_control`,
  `tray`, `temperature_watch`, `failure_detection`,
  `printer_initiated`, `runout`. Sent only with `paused`
  (null otherwise), once per pause episode from whichever
  path pauses first, always with the plain reason and the
  structured `hms_full_codes` / `print_error` when the
  printer reports them.

## Bridge
- `PauseSource.cs`: the enum, a thread-safe once-per-episode
  gate, and pure reason builders (fault summary appended
  once; printer-initiated text names the printer, carries
  its detail, or says plainly it reported no reason).
- `FarmPoller.ReportPausedOnceAsync` is the single paused
  report path: claims the episode, attaches live HMS /
  print_error (reads the active adapter when no live status
  is handed in), sends reason + fault + pause_source. A
  report the dashboard misses is queued by the job-report
  outbox, so the claim stands.
- All paths report through it: dashboard pause dispatch
  (`dashboard_control`), tray pause (`tray`), temperature
  watch (`temperature_watch`), failure-detection auto-pause
  (`failure_detection` — the job is now reported paused
  before the failure event; previously only the event went
  out), runout hold / exhausted resume (`runout`), and the
  monitor observing any other pause (`printer_initiated`
  with detail + HMS — previously dropped when not a runout).
- Episode clears when the print runs again (monitor
  printing, dashboard/tray resume), ends (finished, error,
  stop, cancel, interrupted, bed-check fail), or a fresh
  start dispatches — the next pause reports again.
- A runout that resumes (or is retrying its resume) sends
  no paused report; it is not a standing pause.

## Dashboard
- Paused branch stores `pause_source` (enum-sanitized),
  `pause_reason`, and `hms_full_codes` / `print_error` on
  the paused report itself; `safety_status` is derived
  from the reason, never generic text over it.
- Already-paused jobs backfill only EMPTY pause fields
  (source, reason, generic/empty safety, HMS, print_error)
  — the first source/reason/HMS of the episode stands.
  Generic legacy reasons ("Bridge confirmed the printer
  paused.") store no fake pause_reason, so a later real
  reason still backfills.
- Failure-detection endpoint with `auto_paused` backfills
  source `failure_detection` + reason the same way, so the
  record is right whichever report lands first.
- Start/resume and re-queue clear `pause_source` /
  `pause_reason` (history keeps the old episode).

## Verification (real behavior, not string checks)
- PHP harness `harness-2026.1212.1639-pause-source.php`:
  24/24 driving the real `rest_job_report` paused/started
  paths (transition store, all six enum values, invalid
  source, already-paused backfill, first-episode-wins,
  generic-then-real backfill, clear on start/reset).
- Bridge harness `harness-2026.1212.1639-pause-source.cs.txt`
  (reflection on built assembly + real HTTP stub capturing
  the wire payload): 32/32 (enum, gate once/clear/isolation,
  reason builders, one report per episode across paths,
  wire pause_source/reason/HMS/print_error, invalid source
  refused without claiming). 2026.1212.1630-final-reaudit-fixes
  bridge harness still 28/28 on the new assembly.
- dotnet Release build: 0 errors (7 pre-existing warnings).
- PHP lint: 224/224 files clean. Duplicate scan PASS.
  Version-sync PASS. Contract check 50/50 PASS.

## Honest remaining
- NOT deployed, NOT live-tested (per task). The Dec 12
  P2S/X2D pauses themselves stay reasonless on the live
  dashboard until this build deploys and a new pause
  reports; already-paused live jobs backfill only when a
  new paused report for the same job arrives.
- A pause whose first path is dashboard/tray/temperature/
  failure keeps that source even if the underlying cause
  was also a runout — once per episode, first path wins;
  the runout hold report still goes out separately.
- HMS/print_error attach from the live status at report
  time; a printer that raises its HMS code after the
  paused report will not retro-attach it to the episode.
