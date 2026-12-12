# 2026.1212.1243-ladder-outcome-total-silence (Dec 12, 2026)

Live 12:41 EST: FTPS silence held uploads, probe 12:39 still
421. Reset ack step1 repeats ~every 5min all printers, never
escalates. P2S ack still .125. Empty_plate recurring.

Root causes:
- Re-triggered drop_all_reset repeated step1 and overwrote
  pending step3/4 with step2; ack success treated as progress.
  Pending was ValueTuple JSON (dropped on restart).
- Cleared check = idle+no new failure during silence (probe
  had not run), so ladder could clear without outcome.
- Silence in-memory only (bridge restart forgot it), held
  re-entrancy bypassed silence, self-test ftp_cache walked
  stale addresses multiplying connects.
- Final ack keyed control.PrinterIp / dashboard job IP stale
  .125 instead of live .127.
- Empty plate re-sliced same identity (bridge already
  auto-arranges) spamming slice_empty_plate.

Fix:
- Ladder by OUTCOME, persisted explicit PendingEntry with
  StartedUtc; schedule never downgrades; re-trigger acks
  "ladder already active, step1 not repeated"; clears only
  on FTPS success or printing after ladder start. Step3 due
  after silence+2min probe; 421 persisting advances 2→3→4
  (reboot MQTT system/reboot idle/error only).
- Silence TOTAL + persisted ftps-silence.json: all FTPS ops
  incl list/cache/status/self-test suppressed, held bypass
  removed, self-test live-host only + skip in silence.
- Ack/control resolve live IP (bridge summary live, dashboard
  live_ip_for_printer) — P2S .127.
- Empty plate: aux-constrained gets one main reslice; other/
  repeat empty parks print job once (quarantined) exact
  reason, no same-slice retry spam.

Checks: harness 16/16, dotnet 0 errors, PHP lint 223 clean,
contract 50/50, version-sync PASS. Package only, not deployed.
