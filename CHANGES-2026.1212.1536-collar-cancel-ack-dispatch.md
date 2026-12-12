# 2026.1212.1536-collar-cancel-ack-dispatch

Base: 2026.1212.1527-off-blocks-resets-jobs-first. Audit fixes, collar only.
NOT deployed by builder.

Dashboard:
- record_control no longer blocks cancel_reset_ladder while auto-reset
  OFF (it blocked source=auto_reset_off, so cancel never queued and the
  collar re-dropped every tick); caller checks/logs the result.
- Confirm ack: cancel in outer branch; machine-level commands match by
  command when stored printer_ip=''; empty-IP machine report exempt
  from 400.
- cancel_reset_ladder($requeue_jobs): admin OFF true, tick retry only
  when cancelled=0; retries never re-drop jobs, never bump cancelled_at.
- Purge exempts fresh manual_explicit; ON transition purges pending cancel.
- Real-class harness: OFF -> cancel queued -> confirm removes+ack ->
  second tick drops nothing (29/29).

Bridge:
- Farm dispatch at tick top before status block on last statuses;
  LastTickUtc stamped per section; Sec dispatch renamed
  dispatch:farm / dispatch:ready.
- Controls/cancel polled first on own 45s token before HandleJobsAsync;
  auto_reset_enabled parsed bool/number/string; drop/restart handlers
  recheck AutoResetOff at execution (fresh manual_explicit exempt).
- Status cache-list: failures negative-cached 5 min; FTPS list skipped
  while silence/congestion or send queued/in-flight for the host.
- FtpsPool.AcquireAsync fail-fast when drain exceeds remaining budget,
  naming drain-until + retry_at_utc; send retry scheduled at drain end;
  gate never held while draining.
- Explicit curl config adds ftp-skip-pasv-ip alongside ssl-reqd (x4).

Checks: harness 29/29, php lint 223 clean, dup PASS, contract 50/50,
version-sync PASS, dotnet 0 errors.
