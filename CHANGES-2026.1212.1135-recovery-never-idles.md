# 2026.1212.1135-recovery-never-idles (Dec 12, 2026)

Live: drop_all_reset ack 11:26:53 EST, redispatch job_sent, then
failure_recovery Revolution attempt 22 wait=900s escalated, X2D idle,
printing 0. Backoff was idling the printer.

## Diagnosis
- Dashboard recovery backoff escalated to 900s after attempt 8 and
  bridge send-retry backoff also capped 900s — compounded waits.
- Bridge FtpsPool.ResetHost overwrote a longer congestion drain
  (up to 8 min) with the 60s reset drain, so redispatch probed a
  printer whose single FTPS slot had not reaped yet and failed
  again (upload_failed 11:25 / 421), then the 900s wait idled X2D.
- Jobs pinned to X2D with printer-bound confirmations never shifted.

## Fix
- Recovery wait capped 120s at every attempt (dashboard + bridge);
  escalation = notify + other-printer check, not a longer wait.
- Legacy 900s waits clamped to last_failure+120s on next push;
  idle capable printer with no other ready job pulls due to the
  60s FTPS-probe floor (single probe, not hammering).
- Alternate jobs: one recovery release per printer per pass;
  the other job retries at the 60s floor, not blocked by the
  first job's backoff.
- Try other printer (attempt>=3 or assigned not idle): idle +
  live + holds material/colour + usable slice candidate shifts
  (confirmations cleared, re-gate/reslice automatic); no
  candidate names exact per-printer failures and still probes
  own printer instead of waiting.
- ResetHost never shortens an active congestion drain.

Checks: harness 19/19, php lint 223, contract 50/50,
version-sync PASS, dotnet 0 errors. Package only, not deployed.
