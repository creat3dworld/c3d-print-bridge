# 2026.1211.1929-stored-config-ip-reconcile
- RecordedIp (dashboard serial-matched address, e.g. P2S .127) refreshed for every Bambu adapter every tick, not only snapshot: clear-error/status/FTPS ladders now try live/recorded .127 before stored .125.
- Prompt rescan also fires when recorded != stored; RescanOnline matches stored config row by serial first, promotes stored config to serial-verified live IP even with no dashboard record, reports move.
- ftp_cache tries every upload address (live/recorded/stored/second; X2D .214 rung included), names answering host; self-test ftp_cache ip = live/recorded.
- Command log names live/recorded host when stored primary stale.
- dotnet build Release: succeeded, 0 errors.
