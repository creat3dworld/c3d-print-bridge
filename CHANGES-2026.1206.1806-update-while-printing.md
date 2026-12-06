# Bridge 2026.1206.1806-update-while-printing — CHANGES

## What was asked

Marlena, Dec 6, 2026, 12:44: "It can't block the update once a
farm is going they potentially can never be a moment when a
printer isn't running." The 1805 logic installed an update only
when no printer was running, and the periodic auto-check skipped
entirely while printing (`AutoUpdateCheckAsync`: "Auto-update
check skipped this cycle: a print is in progress."). On a farm
that prints around the clock there may never be an idle moment,
so the update could be blocked forever. She is right; fix it.

Marlena, Dec 6, 2026, 12:46 (folded into the same build):
"Needs to update without prompt." The Dec 6 04:15 episode —
the bridge exited for the 1802 update and the installer's UAC
prompt sat unclicked until 07:57, the bridge down for hours
waiting on a tap — must not repeat. When auto-update is on, the
update must complete with no Yes/No dialog and no UAC prompt.

The fix rests on live evidence, not a guess: Dec 6, 11:22, the
bridge restarted during the U1 Ryobi print (PID 38176 → 24252)
and the print continued with tracking recovered. The printer
prints autonomously once the file is uploaded — the bridge is a
monitor/sender, not the print driver. A restart pauses
monitoring, not printing. Do NOT deploy from this doc — the
parent commits/pushes after the contract check passes, and
Marlena deploys via Get updates.

## The mechanism (bridge side)

### 1. The install gate is narrowed: only a transfer or a slice blocks it

`Worker` gains the transfer gate (`Worker.cs`, all new, all
harness-tested):

- `BeginSend(detail)` / `EndSend()` — internal statics marking
  the send (cache-check → upload → start) region. Both send
  paths are wrapped: `Worker.ExecuteReadyJobsAsync` (the
  per-job send) and `FarmPoller.PollAsync` (the farm send).
  The marker is set synchronously in the dispatch code — the
  Worker tick is busy awaiting an upload and cannot refresh it.
  The download is deliberately OUTSIDE the marker: a restart
  mid-download is harmless (SHA-verified re-download).
  `EndSend` runs in a `finally`, so the `continue` failure
  paths inside the region still clear the flag.
- The slice state is snapshotted by the Worker tick next to
  the `AnyPrinting` refresh: `_slicePoller.IsSlicing ||
  _sliceService?.IsSlicing`. Slices run in the background, so
  the tick is not busy during one and can snapshot the flag.
- Public statics `AnyTransferring` / `TransferSinceUtc` /
  `TransferDetail`, refreshed by `RefreshTransferState()`.
- `UpdateInstallBlocked(out reason)` — the shared gate: true
  while a file upload to a printer or a slice is in progress.
  A print already running does NOT block. A transfer held past
  60 minutes (`StaleTransferAfter`) is treated as stuck: the
  gate opens and a loud warning is logged once per transfer,
  instead of blocking the update forever.
- `TransferBlocksInstall(sendActive, slicingActive,
  activeSinceUtc, nowUtc, out reason)` — the pure core of the
  gate (harness-tested directly).
- `WaitForTransferClearAsync(maxWait, pollInterval)` —
  bounded wait: polls the gate until clear or the deadline.
  Never throws.

### 2. The auto-check no longer skips while printing

`TrayApp.AutoUpdateCheckAsync` is restructured:

- The VERSION check runs every cycle regardless of printing.
  Only the Action1 client check keeps its old printing guard —
  it can pop an admin prompt to install the Action1 client, so
  it still runs only when no print is running.
- When a newer version is confirmed (Available or
  ReinstallLatest), the install waits — bounded, at most 10
  minutes, polling every 5s via `WaitForTransferClearAsync` —
  for any file transfer or slice to finish. The 10-minute
  bound matters because the timer's next fire is 24 hours
  away; returning at once would defer the install a day. If
  the wait times out, the install is deferred for this cycle
  (the per-cycle notifier fires it when the transfer ends).
  After a successful wait, auto-update is re-read from config
  and the install is aborted if it was turned off mid-wait.
- The notifier (`BridgeUpdateNotifier.MaybeFireInstallReady`)
  replaces its `Worker.AnyPrinting` guard with the transfer
  gate, with a deduped block log (only when the reason
  changes). Its per-cycle re-check IS its bounded wait, so it
  never blocks the poll loop.

### 3. Manual Get updates uses the same gate

`TrayApp.GetUpdatesAsync`: in the Available and ReinstallLatest
branches, `Worker.UpdateInstallBlocked` is checked first; if
blocked, a warning MessageBox names the reason ("try again in
a moment") and the install does not start. The Yes/No
confirmation is unchanged otherwise. A print already running
does not block a manual update either.

### 4. Prompt-free updates: the bridge runs elevated

Root cause of the Dec 6 04:15 episode, found by reading the
code: the ONLY elevation request in the update path is the
generated update script's conditional self-elevation
(`Updater.BuildUpdateScript`): if the bridge process is not
an administrator it re-launches PowerShell with `-Verb RunAs`
and Windows asks. The bridge ran NON-elevated because its
scheduled task was registered without RunLevel Highest
(`Install-C3DBridge.ps1` §4 registered with no `-Principal`,
confirmed by the `BridgeWatchdog.cs` header comment: "the
bridge task runs non-elevated (no RunLevel in its XML — the
Nov 29, 2026 slice-service finding)").

- `Install-C3DBridge.ps1` §4 now registers the task with an
  elevated principal: `New-ScheduledTaskPrincipal -UserId
  $env:USERNAME -LogonType Interactive -RunLevel Highest`,
  passed as `-Principal` to `Register-ScheduledTask`. The task
  stays Interactive (the tray needs the user session); Highest
  only gives it the full admin token. `-Force` re-registers
  the existing task, so an update repairs an older
  non-elevated registration in place.
- `Updater.IsProcessElevated()` (new, public static,
  Windows-guarded, false on non-Windows, never throws).
  `StartUpdate` logs the elevation state before launching the
  script, and `Program` logs it at startup — so a
  non-elevated bridge is visible in bridge.log instead of
  silent. The script's conditional self-elevation stays as the
  fallback for a genuinely non-elevated bridge.
- The update script's final result MessageBox is unchanged:
  it appears AFTER install + bridge restart and blocks
  nothing.

KNOWN LIMITATION — say it plainly: the 1802→1806 jump still
prompts once, because the update script that runs during that
jump is generated by 1802's `Updater.cs`, not 1806's. 1806
makes every update AFTER it prompt-free. The way to get a
prompt-free 1806 install: fix the task RunLevel on the PC
first (`schtasks /Change /TN "C3D Print Bridge" /RL HIGHEST`
+ bridge restart via the scheduled task — a task-config
change, not a bridge install) so the bridge runs elevated
before the 1802→1806 update fires.

## What this build does NOT change

- The update CHECK itself: the 1805 notifier still checks
  every poll cycle and verifies against GitHub (the dashboard
  hint is never trusted on its own); the 24-hour timer stays
  as the backstop.
- `pending_update_version` in bridge-health.json, the tray
  balloon, and the log lines are unchanged in form; the
  balloon/install-ready wording now says the install waits
  only for a file upload or slice, not for a print to end.
- The update script still verifies the new version and
  restarts the bridge; the installer still runs in place.
- No dashboard change: the dashboard just advertises the
  version (contract §Q.5, unchanged).
- The FTPS exit-35 upload failure is NOT fixed by this build
  (1803 added capture only; the handshake fix is still owed
  after reading the next failure's trace).
- The watchdog's update-exit handling (an update-exit reads
  as an owner stop) is still owed separately.

## Files changed

- src/C3DBridge/Worker.cs (transfer gate: BeginSend/EndSend,
  RefreshTransferState, UpdateInstallBlocked,
  TransferBlocksInstall, WaitForTransferClearAsync, tick
  slice snapshot, send markers in ExecuteReadyJobsAsync)
- src/C3DBridge/FarmPoller.cs (send marker around the
  cache-check → upload → start region)
- src/C3DBridge/BridgeUpdateNotifier.cs (transfer gate in
  MaybeFireInstallReady, deduped block log, wording)
- src/C3DBridge/TrayApp.cs (AutoUpdateCheckAsync: no print
  skip for the version check, bounded 10-minute wait;
  GetUpdatesAsync: transfer gate; balloon wording)
- src/C3DBridge/Updater.cs (IsProcessElevated, elevation log
  in StartUpdate, script comment)
- src/C3DBridge/Program.cs (Version
  2026.1206.1806-update-while-printing, startup elevation log)
- Install-C3DBridge.ps1 (§4: RunLevel Highest principal)
- harness/update-notify-harness/ (copied in from the 1805
  worktree and updated: fixtures bumped to 1807, C1 now
  pins "install fires while printing", new C3/C3b upload-
  and slice-block cases; 49 tests, was 40)
- harness/update-while-printing-harness/ (new)

## Verification

- Build: `~/.dotnet/dotnet build -c Release` — 0 errors
  (1 pre-existing warning in FarmPoller.cs:1280, untouched).
  A first-pass build failed with a scoping error: the
  FarmPoller try/finally wrap put `printedFromCache` inside
  the try while it is read after the region (FarmActive +
  bed watch). Fixed by declaring it before the marker.
- Harness `harness/update-while-printing-harness/` (new):
  31 passed, 0 failed (§A pure gate matrix 9, §B live gate
  11, §C bounded wait 3, §D prompt-free elevation 7, §E
  version 1). The wait tests use short timeouts (1s max,
  50ms poll), never the 10-minute production values.
- Regression: `harness/update-notify-harness/` (updated for
  the 1806 gate, see Files changed): 49 passed, 0 failed
  (was 40/40 in 1805; +9 for install-while-printing,
  upload-block, slice-block, and their clears).
- Regression: `harness/queue-clearing-harness/` (1803 suite,
  run against this DLL): 104 passed, 0 failed — same count
  as the 1803 baseline.
- Contract check: `python3 tools/check-contract.py
  --bridge-src <this tree> --dashboard-src
  <c3d-shipping-dashboard-2026.1206.0377-manageable-queue>`
  — 32 passed, 0 failed. RESULT: PASS. Checked against
  0377 (live as of Dec 6, 12:57) rather than the 0376 named
  in the task, because 0377 superseded it while this build
  was in progress; the gate/installer changes add no new
  wire names, so no contract change was expected.

## Live checks still owed (after deploy)

- With 1806 live and a print running: confirm the bridge
  notices a pushed update while printing (log + balloon +
  `pending_update_version`) and installs it once no send is
  active — without waiting for the print to end.
- Confirm a running print is unaffected by the install
  (the Dec 6 11:22 restart evidence says it will be; verify
  it live on the next update).
- Confirm the install still waits out an in-progress upload
  (log line "Update … is ready but a file upload to a
  printer is in progress") and proceeds once it finishes.
- Confirm a LATER update (1806 → next) completes with no
  UAC prompt. The 1802→1806 jump still prompts once unless
  the task RunLevel is fixed on the PC first — see the known
  limitation above.
