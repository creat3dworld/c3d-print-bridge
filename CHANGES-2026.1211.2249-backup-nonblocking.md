# 2026.1211.2249-backup-nonblocking
On 2026.1211.2227-tick-isolation. Bridge-only fix; dashboard label bump.

## Why - update abort loop
Pre-update diagnostic backup (bridge.log + failed-slices) ran while
the old bridge was live and appending to bridge.log, then verified
backup size == CURRENT source size. Any append during the copy =
size mismatch = backup "failed" = updater threw "the pre-update
backup failed" and aborted; installer threw the same. Deterministic
failure, so every retry aborted at the same step - bridge could
never update again.

## What - backup non-blocking
- BridgeLogBackup: snapshot verify (backup must hold bytes copied;
  live source growing after is success, not mismatch). Per-file
  best effort: one locked/vanishing failed-slice file is skipped
  and reported, partial backup still succeeds.
- Updater.ps1 (generated): backup failure/timeout warns loudly,
  notes it in the success marker, update CONTINUES. Cap 120s->60s.
- Install-C3DBridge.ps1: both backup routes failing warns and
  install CONTINUES (was throw/abort). PS fallback now shared-read
  snapshot copy + snapshot verify (was Copy-Item + exact-size).
- App-rollback backup unchanged (that one still gates: it is the
  rollback safety copy, not diagnostic evidence).

## Verified
- dotnet Release 0 errors. Contract 50/50 explicit paths.
- Not live-tested. Deploy: dashboard label package + bridge Stable
  2026.1211.2249-main -> Update Bridge now; verify update completes
  even if log backup warns, marker succeeded, heartbeat advances.
