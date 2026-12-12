# 2026.1212.1649-pause-audit-fixes (bridge + dashboard) — built, NOT deployed

Base: 2026.1212.1639-pause-source. No deploy, no live test.
Audit of the pause-source build found five holes; all five
fixed here. No contract/wire change.

## Dashboard (`trait-c3d-farm-stats-rest.php`)

- **Stale paused guard:** a `paused` job-report is live only
  for a job still on the printer (printing, paused,
  pending_bridge_confirmation, stuck). For queued / done /
  failed / blocked / interrupted / quarantined it returns
  `stale: true` with no status flip, no history, no notify,
  no dispatch change — a delayed outbox report can no
  longer resurrect a moved-on job as paused.
- **Dispatch clear only the pause command:** both paused
  branches (transition and already-paused backfill) clear a
  pending dispatch only when its command is `pause`. A
  resume/stop/start queued after the pause survives a
  repeat paused report (mirror of `started` clearing only
  `resume`).
- **Failure backfill only paused/pending:** the
  failure-detection endpoint with `auto_paused` backfills
  `pause_source`/`pause_reason`/safety only when the job is
  paused or pending confirmation. A printing job keeps its
  printing record (event still stored); the bridge's own
  `paused` report carries the source/reason when it lands.

## Bridge (`FarmPoller.cs`, `DashboardClient.cs`)

- **Resume at the printer reports started:** a claimed pause
  episode + printing again, with no dashboard/tray resume
  (those clear the gate before their own `started`), now
  reports `started` ("resumed at the printer") so the
  dashboard leaves paused and clears
  `pause_source`/`pause_reason`. Before, only the bridge
  gate cleared and the dashboard stayed paused forever.
  The gate clears only when that report lands or is
  outboxed; a non-outboxed failure keeps the claim so the
  next printing tick retries.
- **Gate release on non-outboxed failure:**
  `ReportFarmJobDeliveredAsync` reports whether a failed
  send was queued in the outbox. `ReportPausedOnceAsync`
  keeps the episode claim only when the paused report
  landed or was outboxed; a 4xx refusal / no-outbox failure
  releases the gate and keeps the exact source + reason,
  and the monitor's next paused tick (already-decided, no
  standing claim) re-reports it verbatim — or
  printer_initiated when no kept report exists.
- **Temperature-watch clear order:** the monitor printing
  tick now runs started-report + pause-episode clear
  BEFORE the temperature watch, and the watch runs last.
  Before, the clear ran after the watch, so a temperature
  pause claimed the episode and the same tick cleared it
  (next paused tick re-reported it as
  printer_initiated/runout), and a bed-watch `started`
  sent after a temperature pause flipped the dashboard
  back to printing over a standing pause.

## Verification (real behavior, not string checks)

- PHP harness `harness-2026.1212.1649-pause-audit-fixes.php`:
  43/43 driving the real `rest_job_report` and
  `rest_failure_detection` paths (1639 cases plus stale
  paused for six moved-on states, paused landing from
  pending/stuck, dispatch preserve/clear per command on
  both branches, failure backfill printing=no /
  paused=yes / pending=yes / first-source-stands).
- Bridge harness `harness-2026.1212.1649-pause-audit-fixes.cs.txt`
  (reflection on built assembly + real HTTP stubs for the
  dashboard and Moonraker): 54/54 (1639 cases plus
  400-release + re-report, 500+outbox claim stands with the
  queued payload verbatim, 500-no-outbox release,
  resume-at-printer started + clear + no duplicate,
  already-decided retry verbatim, temperature-watch pause
  via Moonraker with claim surviving the tick and no
  printer-initiated re-report). The
  2026.1212.1639-pause-source bridge harness still passes
  32/32 on the new assembly.
- dotnet Release build: 0 errors (7 pre-existing warnings).
- PHP lint: 224/224 files clean. Duplicate scan PASS.
  Version-sync PASS. Contract check 50/50 PASS.

## Honest remaining

- NOT deployed, NOT live-tested (per task).
- A pause command whose printer still reports printing for
  one lag tick can sequence started-then-paused on the
  dashboard; it ends paused with the landed reason (the
  live state each tick is what is reported).
- A temperature pause in the same tick as a non-outboxed
  `started` failure is refused by the kept retry claim;
  the dashboard stays paused/pending and the started retry
  lands when printing resumes.
