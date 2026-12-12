# 2026.1211.2319-invoke-bounded-exitcode

Root cause of the update loop from 2026.1211.2208-supervisor-core:
Invoke-Bounded (added 2026.1211.2153-update-timeout-rollback) read
$proc.ExitCode after HasExited polling without caching the process
handle or calling WaitForExit(). A fast child (--backup-log copying a
small bridge.log + failed-slices) exits during the 5s sleep, ExitCode
reads $null in Windows PowerShell 5.1, $null -ne 0, and the updater
aborted every ~70s with "pre-update backup failed (exit code )" -
even though the backup itself succeeded. Moving bridge.log aside
could not help; the backup was never the failure.

Fix: cache $proc.Handle right after Start-Process, WaitForExit()
before reading ExitCode, still-null reported as 127. Same fix for
the installer's dotnet publish exit-code read. This also fixes the
installer step of the update (Invoke-Bounded powershell -FromUpdate),
whose null exit code would have rolled back a successful install.

Chicken-and-egg: the running 2026.1211.2208-supervisor-core updater
still aborts before download, so this build cannot land through the
normal update path until the loop is broken once on the PC.
