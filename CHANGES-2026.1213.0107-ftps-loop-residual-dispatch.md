# 2026.1213.0107-ftps-loop-residual-dispatch (Dec 13, 2026)

FTPS loop residual holes on 2026.1213.0052-ftps-loop-root-stale-holds — dispatch other ready jobs instead of re-hammering a blocked FTPS slot. Dashboard logic; bridge version-sync only. NOT deployed — parent deploys.

1. AutoPrint pick loop skips `printer_ftps_blocked_row($p)` idle printers with a named try-reason (other idle printers still picked).
2. Loop-break arm: queued FTPS-blocked jobs arm when `recovery_last_at > ftps_loop_break_armed_at || ftps_loop_break_armed_at == 0` (never-armed jobs now arm once; no re-arm after expiry without a new failure).
3. `start_job()` top guards: future `ftps_loop_break_until` -> WP_Error `c3d_farm_ftps_loop_break`; FTPS-blocked assigned live row -> WP_Error `c3d_farm_ftps_blocked`. Started/paused prints exempt (resume uploads nothing).
4. FTPS-blocked pending jobs exempt from the auto-shift flap guard (cooldown remains ping-pong guard).
5. `autoshift_shift_job` clears `ftps_loop_break_until` + armed stamp; `schedule_failure_recovery` preserves a future loop-break by max() and waits it out instead of zeroing it.
6. `busy_shift_hold_ok` accepts the exact ready_wait texts (waiting-for-dispatch, held-in-dispatch-queue, start-sent, stale-dispatch, assigned-not-idle, AutoPrint-off) — exact patterns only, never bare `Ready —`. `ams_confirmed` requirement dropped from busy-shift: queued/not-started/safe-hold/recovery-due/no-dispatch guards stand and candidate evaluation re-proves full filament set on fresh live AMS + slice.
7. `repoll_held_jobs` runs `maybe_auto_shift_jobs` (freshness-gated, slot-overlaid rows, re-entry guard, isolation) before `run_autoprint`, so shifts + other ready jobs dispatch in the same pass without waiting for a bridge push.

## Checks
- Harness `harness-2026.1213.0107-ftps-loop-residual-dispatch.php` (real traits): 34/34 — pick-skip, arm expression evaluated from source, start_job guards, flap exempt, shift-clear, recovery max, ready-wait holds, repoll order.
- PHP lint changed 5/5 + full 226/226, duplicate scan PASS, version-sync PASS, contract 51/51 explicit paths, dotnet Release 0 errors (7 pre-existing warnings).
- Raw pre-edit evidence: `EVIDENCE-2026.1213.0107-ftps-loop-residual-dispatch.txt` in build dir.
- No deploy, no live test (parent deploys).
