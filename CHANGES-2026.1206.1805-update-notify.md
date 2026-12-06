# Bridge 2026.1206.1805-update-notify — CHANGES

## What was asked

Marlena, Dec 6, 2026, 11:40: "The bridge should check the dashboard
for new updates, and when an update is pushed the dashboard should
notify the bridge there's one."

The trigger was live evidence the same morning: bridge 1803 was
pushed to GitHub at ~11:10, but a read-only check at 11:37–11:41
found the bridge had NOT detected it — "1803" appears 0 times in
bridge.log (9,212 lines); the only auto-update lines were 08:06:47
"Already up to date (v2026.1206.1802-filament-override)" and
11:23:26 "Auto-update check skipped this cycle: a print is in
progress." The bridge only checked at startup (+60s) and then every
24 hours, and the check was skipped entirely while a print was
running. No UAC prompt, no Get updates prompt — nothing was waiting
for Marlena to tap, and the P2S sat idle. Dashboard 0375 lands in
parallel (it advertises the latest version on every heartbeat/status
response); the bridge side is this build. Do NOT deploy from this
doc — the parent commits/pushes after the contract check passes,
and Marlena deploys via Get updates.

## The mechanism (bridge side)

The dashboard now serves `bridge_version_latest` +
`bridge_update_available` on every heartbeat/status response
(contract §Q.5). This build reads those fields on every poll
cycle and acts on them:

### 1. DashboardClient reads the update fields on every status response

`DashboardClient.ReadBridgeUpdateInfo` (new, same pattern as
`ReadMachineConfigVersion` — a missing or unreadable value is
not a version, ignore it silently) parses `bridge_version_latest`
(string) and `bridge_update_available` (bool) out of every
heartbeat/status success body, into the new public properties
`DashboardLatestBridgeVersion` / `DashboardUpdateAvailable`. It
is called in `HeartbeatAsync` and `PushStatusAsync` alongside
the existing readers, so the bridge learns of a pushed update on
its next poll at the latest — no restart, no manual Get updates
click.

### 2. BridgeUpdateNotifier — check, notify, install (new file)

`BridgeUpdateNotifier.CheckAsync(dashboard)` is called once per
status cycle from the Worker loop (right after `PushStatusAsync`,
fire-and-forget). It never throws and never blocks the tick.

- CHECK — never skipped while printing. A version read is
  harmless mid-print. When the dashboard-advertised latest is
  strictly newer than the running version
  (`Updater.IsUpdateAvailable`, core comparison), the notifier
  verifies with `Updater.CheckForUpdateAsync()` — the same
  GitHub read the updater does. The verify is throttled: once
  per candidate version, at most once per 15 minutes, so a poll
  cycle never hammers GitHub. A dashboard hint GitHub does not
  confirm (up-to-date / failed / unreadable) leaves nothing
  pending — GitHub is the verification, never the hint.
- NOTIFY — when an update is verified available: tray balloon
  (non-modal, 10s) + log line + `pending_update_version` in
  bridge-health.json. One balloon per version, never one per
  poll. Never a modal dialog: a background check must never
  block the tray UI on an unseen display (same rule as the
  Action1 auto-check).
- INSTALL — only through the existing auto-update path
  (`Updater.StartUpdate` + tray exit), only when no print is
  running, and only with the Windows admin (UAC) prompt as the
  gate. While a print runs, the update stays pending; the next
  poll cycle after the print ends fires `OnInstallReady`. When
  auto-update is OFF, nothing installs — the balloon + pending
  state are the whole notification and the operator uses manual
  Get updates. The notifier never installs anything itself and
  never closes the bridge — TrayApp owns both, via the callbacks
  it registers at startup.

A harness-caught bug fixed in the build: the dashboard
advertises the full slugged version ("2026.1206.1806-x") while
the GitHub-verified version is the numeric core
("2026.1206.1806"). The first pass compared them as raw
strings, so a pending update never matched the advertised
version and the install-ready fire never happened. Fixed with
`Updater.IsSameVersion` (core comparison) for the pending and
throttle checks, and the throttled path now also re-checks the
install gate (a print may have ended since the verify). Harness
C3/C4 pin this.

### 3. Updater — public version predicates

`Updater.IsUpdateAvailable(latestVersion)` (strictly newer than
the running version, core comparison; null/empty/garbage are
never an update) and `Updater.IsSameVersion(a, b)` (cores
equal; a -slug difference alone is never a difference). The
existing private `CompareVersions` / `VersionCore` are unchanged.

### 4. Worker hook + health

The Worker loop calls `BridgeUpdateNotifier.CheckAsync` once per
status cycle (after `PushStatusAsync`, inside the HasKey block).
The health snapshot gains `PendingUpdateVersion`, stamped on
every tick (`BridgeHealthSnapshot.PendingUpdateVersion`,
serialized as `pending_update_version` in bridge-health.json).
The health file is local-only (bridge <-> watchdog), so it needs
no CONTRACT.md entry.

### 5. TrayApp wires the callbacks

`RegisterUpdateNotifier()` (called at the end of the
`TrayApplicationContext` constructor) sets
`OnUpdateAvailable` (balloon via `_icon.ShowBalloonTip`,
marshalled to the UI thread) and `OnInstallReady` (the same
`StartUpdate` + `ExitApp` the auto-update check uses, guarded
by `_autoUpdateRunning` / `_exitRequested`; a failed start is
logged, never retried blind).

## What this build does NOT change

- The 24-hour auto-update timer stays as the backstop for the
  case where the dashboard is unreachable (the bridge then falls
  back to its direct GitHub checks). The poll-cycle notifier is
  the fast path; the timer is unchanged.
- Manual Get updates is unchanged.
- No install while printing, no change to the UAC gate, no
  change to the watchdog's update-exit handling (the known gap —
  an update-exit reads as an owner stop — is still owed
  separately).
- The FTPS exit-35 upload failure is NOT fixed by this build
  (1803 added capture only; the handshake fix is still owed
  after reading the next failure's trace).

## Files changed

- src/C3DBridge/BridgeUpdateNotifier.cs (new)
- src/C3DBridge/Updater.cs (IsUpdateAvailable, IsSameVersion)
- src/C3DBridge/DashboardClient.cs (DashboardLatestBridgeVersion,
  DashboardUpdateAvailable, ReadBridgeUpdateInfo, two call sites)
- src/C3DBridge/Worker.cs (per-status-cycle hook, health stamp)
- src/C3DBridge/BridgeHealth.cs (PendingUpdateVersion)
- src/C3DBridge/TrayApp.cs (RegisterUpdateNotifier)
- src/C3DBridge/Program.cs (Version 2026.1206.1805-update-notify)

## Verification

- Build: `~/.dotnet/dotnet build -c Release` — 0 errors
  (1 pre-existing warning in FarmPoller.cs:1280, untouched).
- Harness `harness/update-notify-harness/` (new): 40 passed,
  0 failed (§A IsUpdateAvailable/IsSameVersion 11, §B
  ReadBridgeUpdateInfo 7, §C notifier check/notify/install
  gate 20, §D health serialization 2). Harness-caught bug C3/C4
  (slug-vs-core comparison) fixed in the build; see §2 above.
- Regression: `harness/queue-clearing-harness/` (1803 suite,
  copied into this worktree to test this DLL): 104 passed,
  0 failed — same count as the 1803 baseline run.
- Contract check: run by the parent at integration against
  dashboard 0375 (the dashboard side adds
  `bridge_version_latest` + `bridge_update_available` to the
  heartbeat response contract). A FAIL blocks the ship.

## Live checks still owed (after deploy)

- Push a test bridge version and confirm the bridge detects it
  mid-print without a restart: dashboard advertises it in the
  heartbeat response within ~10 minutes, the bridge logs
  "[update-notify] Bridge update … is available", the balloon
  shows, `pending_update_version` appears in
  bridge-health.json, and nothing installs while the print runs.
- After the print ends, confirm the install proceeds via the
  existing path (UAC prompt on the PC, Marlena's tap).
- Confirm no update is offered when auto-update is OFF
  (balloon + pending only; manual Get updates still works).
