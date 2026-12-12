# 2026.1212.0728-dispatch-send-token

Diagnosis (Dec 12, 2026 ~07:25 EST, printing 0, Revolution ornament stuck 1 day):
- Background farm send inherited the dispatch section's 120s cancellation
  token. A slow/congested FTPS upload was cancelled at 120s, caught as
  "shutdown", no retry scheduled, re-launched from zero every poll.
- Visual bed check: 2 vision frames x 180s cap could never fit the 120s
  dispatch section when vision was slow.
- P2S clear_error: clean_print_error ignored 83x (latched 0x0300400C);
  dashboard already targets live IP, bridge publishes via live-IP ladder —
  the latch itself does not drop.
- Dashboard slice-jobs hashed every pending file (237) per poll.
- Abandoned section work could wedge a gate for process life.

Fixes:
- Bridge: background send gets its own 15-min token (steps stay bounded,
  _sendingFarm prevents duplicates).
- Bridge: vision frame cap 180s -> 45s.
- Bridge: clear-error escalation — two verified clears ignored -> reboot
  errored printer (throttled 30 min/printer), wait, re-clear; physical
  latch named if still error.
- Bridge: section gate lease force-release past abandon+180s.
- Bridge: poll:slice budget 30s -> 90s (input download).
- Dashboard: slice-jobs serves queue-ordered head of 6, hashes only served.
