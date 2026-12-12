# 2026.1212.1617-reaudit-fixes (bridge + dashboard) — built, NOT deployed

Base: 2026.1212.1603-medium-audit-fixes. No deploy, no live test.

## Critical
- BridgeUpdateNotifier.NoteInstallWanted infinite recursion fixed (set flag, clear state).

## High
- Option lock: fresh reads bust `alloptions` too; CAS base is the exact raw value the mutation was computed from (retry on loss); queue/controls closures three-way-merge from `$cur` (concurrent adds survive, concurrent deletes stay deleted); flock failure fail-closed for bare RMW, CAS-only (logged) for mutate; CAS exhaustion/update failure logged + reported via return/`$last_error`.
- Bridge empty/missing ControlId normalizes to null = legacy FIFO (never synthetic).
- FTPS per-rung timeout caps (fraction of remaining, floor, never exceeds remaining) on curl upload/download + built-in PROT P/C; curl low-speed stall abort (8192 B/s x 30s) on upload/download/delete/list; pool wait = min(max, remaining budget), delete/list subtract wait from budget.

## Medium
- FTPS canonical identity: bind serialized, alias-that-is-another-canonical refused, stale-IP alias rebound without merging silence/drain/congestion state, same-printer name->serial upgrade migrates, queued acquire rechecks gate currency.
- Synthetic ack: outcome record only — no cancel-acked timestamp, auto-lights, bridge-error, or dryer-session side effects (reset-ladder progress notes still record).
- Escalation vs dispatch/cancel: ladder generation bumped on cancel/ON; due entries recheck generation before record/schedule/restart/reboot; step 3 atomically blocks dispatch (no claims) before bridge restart and unblocks on abort; step 4 claims printer send gate + fresh idle/error recheck before reboot; adapter-missing/exception entries reschedule bounded, never silently dropped.
- Busy-shift: assigned printer identity-resolved (serial/name/live IP, stale job IP ignored); manual/bed/slice/recovery/dispatch holds block busy-shift; one busy-shift per candidate per pass; candidates reserved by pending jobs (identity) excluded.
- Drop-alias: identity precedence serial>name>live IP, mismatch vetoes IP — no alias-union wrong-printer drops.
- Quarantine judged after up-to-date: desired==running clears quarantine, reports up_to_date.
- Firmware control-id: per-push threading, no static IP map — refused second push cannot hijack, finished ID never lingers/reused.
- Send gate: duplicate same-job launch refused (TryClaimNew); launch/success tails try/finally release gate+markers; failed TryAdd never releases another send's gate.
- Reservation by canonical identity (serial/name/live IP), reserved IPs are live IPs.
- Expiry requeue: bed_clean/home removed — expire as confirmed failures.

## Verification (real behavior, not string checks)
- PHP harness `harness-2026.1212.1617-reaudit-fixes.php`: 22/22 (fake wpdb CAS contention, stale alloptions, merges, fail-closed, synthetic, expiry, drop, reservation, busy-shift hold/stale-IP).
- Bridge harness (reflection on built assembly): 19/19 (recursion, ControlId null, send gate, rung timeout, ladder generation).
- dotnet Release build: 0 errors (7 pre-existing warnings incl. SSH.NET NU1903).
- PHP lint: 224/224 files clean. Duplicate scan PASS. Version-sync PASS. Contract check 50/50 PASS.

## Honest remaining
- NOT deployed, NOT live-tested (per task). Live-path check still owed before any deploy.
- Busy-shift one-per-candidate/reservation candidate filtering is code-reviewed + hold/stale-IP harness-proven; full multi-candidate shift not harness-proven.
- FTPS pool identity migration under real concurrent FTPS load not live-proven.
- Escalation step 3/4 races harness-proven at gate/generation level, not against a live bridge/printer.
- Worker BeginSend partial-failure counter balance not changed.
