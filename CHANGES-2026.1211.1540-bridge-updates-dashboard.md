# Bridge 2026.1211.1540-bridge-updates-dashboard

Bridge updates are delivered by the dashboard (contract §Y).
GitHub is fallback only — used when the dashboard has no
release or is unreachable — and the code/comments say so.

- Check response parse: `latest_version`, `download_url`,
  `sha256`, `size`, `auto_update`, `update_command`
  ({id, action, target_version, channel, queued_at} or a
  plain string, plus a sibling `command_id`).
  `UpdateCheckResult` carries `Sha256` (and size, the
  dashboard auto-update flag, the command and its id). A
  sha256 that is not 64 hex is dropped, never guessed.
  The check sends `machine_id` so the dashboard can answer
  with this machine's queued command.
- `Updater.StartUpdate(..., sha256, commandId, size)`: the
  generated update script reorders to backup-log, then
  download + size check + `Get-FileHash` SHA-256 verify +
  expand, ALL before stopping the bridge. A mismatch (or
  any pre-install failure) aborts with the old bridge
  untouched, restarts the `C3D Print Bridge` scheduled
  task, and records the failure in the marker.
- Failure rollback: after stopping the bridge the script
  copies the whole app dir to `app-rollback` in the
  install root before running the installer. If the
  installer exits non-zero or the new `--version` does not
  verify, the backup is restored over the app dir, the
  restored version is verified, the scheduled task is
  restarted, and a message says what happened. A failed
  rollback keeps the backup and names its path. Success
  removes the backup and restarts the task as before.
- Status reports: POST
  `{dashboard}/wp-json/c3d-shipping/v1/bridge/update/report`
  (Bearer bridge key) with {machine_id, version, status,
  detail, command_id}; statuses checking / downloading /
  installing / succeeded / failed / rolled_back. The
  bridge reports checking (notifier + tray auto/manual),
  downloading and installing (tray, before exit). The
  script never reports and never holds the key (no secret
  in the script file, no env var — self-elevation would
  drop it): it writes `bridge-update-pending.json` in the
  install root (target/from versions, command id, status,
  detail, timestamps). Terminal marker statuses are
  reported on the next status cycle; a still-installing
  marker from a previous process resolves on startup
  (succeeded when the running version is the target,
  failed when it is not; rolled_back reports the version
  rolled back to). The marker is deleted once the
  dashboard accepts the report and retried at most every
  15 minutes until then. Startup logs a leftover marker.
- Dashboard command: heartbeat/status
  `bridge_update_command` + `bridge_auto_update` are read
  in `DashboardClient`. `update_now` triggers check +
  install when idle (the existing transfer/slice gate
  still applies; a running print does not block), bypasses
  the auto-update toggle and the verify throttle, uses the
  command's channel for its check, and dedupes by command
  id. `bridge_auto_update` (heartbeat, else the check
  response's `auto_update`) overrides the local toggle
  when present, in the notifier and the tray auto-check.
- Generated update script is pure ASCII and parses clean
  under PowerShell (dashboard, GitHub-fallback, and
  reinstall variants).

Verification: Release build clean (0 errors; pre-existing
NU1903/CS8602 warnings only);
`harness/bridge-updates-dashboard-harness` 44/44 (check +
heartbeat parse, script ordering/rollback/marker/no-secret,
marker resolution, update_now install + dedupe, auto
override both ways, marker report + delete);
`harness/update-notify-harness` 49/49 (its VerifyFunc stub
fixed to the dashboard-first signature);
contract check PASS 50/50 against the live bridge tree +
dashboard 2026.1211.1540-bridge-updates-dashboard tree.
Not installed/restarted — ships via the dashboard release
upload (GitHub Get updates remains the fallback).
