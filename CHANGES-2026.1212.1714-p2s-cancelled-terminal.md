# 2026.1212.1714-p2s-cancelled-terminal — built, NOT deployed
Base: 2026.1212.1649-pause-audit-fixes.
P2S after user cancel: gcode_state FAILED, print_error AND fail_reason both 0x0300400C ("task cancelled").
- Bridge parses fail_reason; exact both-fields match = terminal cancelled -> state idle/ready, detail names it. One field/other code stays error.
- Active/reconciled job reports "cancelled" (not finished/failed), bed-confirmation noted, fault fields kept.
- PrinterWake idle-clear accepts terminal cancel despite persistent HMS notices, so next job dispatches.
- clear_error on terminal cancel returns ok no-clear/no-reboot; dashboard auto-clear skips 0x0300400C.
Checks: harness 10/10 reflection on built dll, dotnet Release 0 errors, PHP lint changed clean, version-sync PASS, contract 50/50.
Honest: not deployed/live-tested; bed-clear rules unchanged.
