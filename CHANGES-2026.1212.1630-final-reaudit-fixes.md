# 2026.1212.1630-final-reaudit-fixes (bridge + dashboard) — built, NOT deployed

Base: 2026.1212.1617-reaudit-fixes. No deploy, no live test.

## Fixes
1. Ladder generation persisted in reset-ladder-state.json and reloaded
   after restart (legacy files adopt pending entries' generation), so
   step 4 after a step-3 bridge restart is no longer dropped as stale.
2. Option-lock failures propagate: record_control returns WP_Error,
   confirm_control/expire/purge return false/failed, add_job returns
   WP_Error, update_job_record returns WP_Error — with no success
   return and no side effects (lights/calibrate/log/bed/autoslice/
   confirmed-record/dispatch) on lock or CAS failure. Control-seq
   allocation no longer falls back to an unlocked write.
3. Busy-shift hold is exact-match only (empty, filament hold, or the
   exact assigned/awaiting-safety-gate/not-idle strings this code
   writes); substring waiting/awaiting/busy/queue holds (manual, bed,
   filament-delivery) no longer evaluate.
4. FTPS transfer rung cap is progress-aware: a data rung gets at
   least the file-sized time it needs inside the remaining total
   (curl upload/explicit fallback, curl download, built-in PROT P);
   stalled/slow transfers abort on low-speed (8 KiB/s x 30s) / stall
   abort instead of a fraction cap killing a progressing transfer.
5. Ladder StartedUtc preserved across every deferral/reschedule and
   step progression, so the 2h adapter-missing bound actually fires.
6. Step 2/3 (and step 4 deferral, exception reschedule, drop-all
   step-2 schedule) schedule via ScheduleEscalationIfCurrent —
   generation checked atomically under the persist gate — and acks
   are generation-checked before sending.
7. Identity has no stale-IP fallthrough in reservation/busy-shift:
   serial/name mismatch vetoes the IP owner, live-IP owner beats
   stored/second aliases, unresolved pending jobs reserve serial/name
   identity only (never the raw reused IP), busy-shift assigned state
   and queued counts resolve by identity, dispatch own-printer
   matching is identity-based and writes the resolved live IP.
8. Step 3 stale claim steal: TryBlockDispatch prunes send claims
   older than StaleAfter (logged) instead of deferring forever on a
   wedged claim; an aborted step-3 restart releases its hourly
   bridge-restart claim instead of burning it.

## Verification (real behavior, not string checks)
- PHP harness `harness-2026.1212.1630-final-reaudit-fixes.php`:
  53/53 (1617 regressions + exact holds, identity vetoes/reservation,
  lock+ CAS failure injection for record/confirm/expire/purge/
  add_job/update_job with side-effect counters).
- Bridge harness `harness-2026.1212.1630-final-reaudit-fixes.cs.txt`
  (reflection on built assembly): 28/28 (generation persist/reload
  simulating restart, StartedUtc preservation, conditional schedule,
  claim release, stale-claim steal, transfer rung cap).
- dotnet Release build: 0 errors (7 pre-existing warnings incl.
  SSH.NET NU1903).
- PHP lint: 224/224 files clean. Duplicate scan PASS.
  Version-sync PASS. Contract check 50/50 PASS.

## Honest remaining
- NOT deployed, NOT live-tested (per task). Live-path check still
  owed before any deploy.
- Confirm order: pending removal saves before the confirmed record;
  if the confirmed write then fails, confirm returns false with no
  side effects but the pending record is already removed (outcome
  record lost, re-ack reads stale). No two-option atomicity exists.
- Not every update_job_record caller was audited for WP_Error
  handling; start/dispatch, AutoPrint dispatch, fan-out and the
  update-preempt clear are guarded, other callers that dereference
  the result would fail loudly only under an actual lock/CAS failure
  instead of silently claiming success.
- FTPS progress-awareness is budget-based (file-sized need inside
  remaining total + low-speed/stall abort), not byte-progress
  telemetry from curl; a transfer crawling just above low-speed can
  still consume its file-sized cap before failing.
- Busy-shift exact holds cover the strings this code writes; a
  bridge-written busy-wait hold in other words will not busy-shift
  (fails safe: job stays put).
