# 2026.1203.1790-install-slicers — Changes (bridge)

**Base:** the live 1789 tree. **Scope:** four things in one install
(so there is one install, not two): (1) Install Slicers — the bridge
can install/update the three slicers on demand (Marlena, Dec 3, 2026:
"The bridge should have a install Slicers function"); (2) the
authorized-bridges bridge side — bind PIN on first bind + approval
status in the tray/log (owed from dashboard 0326); (3) bridge system
identity — `system_serial` + `ip_address` on the pairing exchange and
every heartbeat/status push, so the dashboard can dedupe a re-register
instead of adding a "-2" record (Marlena, Dec 3, 2026: a duplicate
"3d1pc-2" appeared — the same PC as 3d1pc, created on re-register
instead of updating the existing record); (4) the unrecorded-material
slice fallback — a 3MF that records no filament material takes the
material from the slice job's own preset instead of refusing
(Alphabet Stamps, Dec 3, 2026). **Stage only — do NOT install
on the PC.** 1790 installs only after 1789 is confirmed running.
Dashboard 0326 does NOT serve `install_slicers` yet and does NOT read
`system_serial` / `ip_address` yet — both are defined in the contract
first (CONTRACT.md §D.5, §F.1, §K.1; CONTRACT.json `sent_but_ignored`
until the next dashboard build); the bridge half is ready.

## What changed

### Install Slicers

- `SlicerInstaller.cs` (new) — `InstallSlicersAsync(ErrorReporter, ct)`:
  per-slicer results (`installed` / `already_present` / `failed`).
  - Specs table mirroring the installer script: Bambu Studio
    `bambulab/BambuStudio` (`Bambu_Studio_win-*.exe`), OrcaSlicer
    `OrcaSlicer/OrcaSlicer` (`OrcaSlicer_Windows_Installer_V*_x64.exe`),
    Snapmaker Orca `Snapmaker/OrcaSlicer`
    (`Snapmaker_Orca_Windows_Installer_*.exe`). Exe names cover both
    variants (hyphenated `orca-slicer.exe` + unhyphenated
    `orcaslicer.exe`; `snapmaker-orca.exe` + `Snapmaker Orca.exe`).
  - `InstallDirFor`: the dashboard default location when stored, else
    `C:\Program Files\<Display>` — never the bridge folder (a stored
    default equal to/inside `Config.AppDir` falls back to Program Files).
  - `FindInstalledExe`: configured path, then the default location
    (direct + slicer-word/display/no-space subfolders), then
    Program Files.
  - `ResolveLatestInstallerUrlAsync`: GitHub
    `api.github.com/repos/<repo>/releases/latest`, User-Agent
    `C3DBridge/1.0`; `PickLatestInstallerUrl` is pure JSON in/out
    (no network) — first asset matching the wildcard with a
    `https://github.com/` browser_download_url.
  - `DownloadInstallerAsync`: `curl.exe -sS -L --fail` (built into
    Windows 10/11); .NET HttpClient fallback ONLY when curl.exe is
    missing (Win32Exception) — a curl failure is reported honestly,
    never silently retried. Both streams are drained concurrently
    while the process runs (curl's progress meter writes stderr
    continuously; an undrained pipe fills and curl blocks).
  - `VerifyInstallerFile`: exists + ≥ 1 MB (the installer script's
    bar). `RunInstallerAsync`: NSIS `/S /D=<dir>`, /D last and
    unquoted.
  - Already present at the latest version is left alone (no
    download); when either version is unreadable the installed copy
    is left alone with the reason — never a large download on an
    unproven version. Failures fail that slicer only and also go to
    the error report (`install_failed`, source `install`, contract
    §Q.4). Never deletes a slicer or a slicer folder. Writes the
    discovered exe path to bridge-config.json only when the
    configured path is blank or points at a missing exe.
- `Program.cs` — `--install-slicers` console command (load config,
  create DashboardClient + ErrorReporter, run the installer, print
  one line per slicer, exit 0 when all three are installed or
  already present, 1 when any failed); `Version` →
  `2026.1203.1790-install-slicers`.
- `TrayApp.cs` — "Install Slicers" menu item (after Self-test),
  launching `C3DBridge.exe --install-slicers` as its own visible
  console process, same pattern as Self-test.
- `FarmPoller.cs` — `install_slicers` farm control: handled BEFORE
  adapter resolution (machine-level, no printer to resolve); one
  install at a time (a second intent while one runs is logged and
  left for the running install to report); runs with
  `CancellationToken.None` so a worker restart never kills an NSIS
  install mid-run; one control-report line per slicer when finished,
  with report-IP fallback (control's `printer_ip` → first configured
  printer's live/configured IP → error report only when no printer
  exists at all). An install failure is a failed control-report,
  never a poller fault.
- `DashboardClient.cs` — `BridgeCapabilities` gains `install_slicers`
  (the dashboard reads it first for the Install Slicers button).

### Authorized bridges — bridge side (owed from dashboard 0326)

- `FirstRunProvisioning.cs` — `RunPairingSetupAsync` gains
  `string? pin = null` and sends `pin` in the exchange (null when
  none given). Retry loop (max 2 attempts): on a 401 with no PIN
  tried yet, a masked console prompt for the bind PIN and one retry.
  The PIN is never printed or logged. A missing/wrong PIN never
  burns the pairing code (dashboard 0326), so the retry is safe.
  When no PIN is set, the first attempt succeeds and no prompt
  appears.
- `Program.cs` — `ArgValue(args, "--pin")` passed into
  `RunPairingSetupAsync` (`setup --pairing-code <code>
  [--dashboard <url>] [--machine <name>] [--pin <pin>]`). The tray
  never performs a pairing exchange, so there is no tray surface
  for the PIN; the installer runs the setup command, which is the
  first bind.
- `DashboardClient.cs` — authorization tracking: `AuthorizationStatus`
  (default `"approved"` — older dashboards serve no status),
  `AuthorizationMessage`, `IsAuthorizationGated` (pending/revoked),
  `ParseAuthorizationGate(status, body)`, `AuthorizationGateProblem`,
  `SetAuthorizationStatus` (logs once on change), `ReadAuthorizationStatus`
  (parses `authorization_status` + `authorization_message` from
  heartbeat/status success bodies; missing = leave as-is). On a
  gate error, the status is recorded and a revoked 401 does NOT set
  `_keyRejected` — polling continues and resumes the moment the
  bridge is re-approved; a plain 401 still sets `_keyRejected`.
  13 gate checks: 5 fetch methods return the named gate problem,
  8 poll methods return (empty list, null problem) — "no work, no
  problem". `HeartbeatAsync` + `PushStatusAsync` read the status
  from their bodies.
- `TrayApp.cs` — non-owning `_dashboard` field (set in `StartWorker`,
  nulled when the worker task ends), a disabled status menu item
  refreshed when the menu opens ("Bridge: Approved" / "Bridge:
  Pending approval — approve it on the dashboard under Authorized
  Bridges" / "Bridge: Revoked — approve it again…" / "Bridge:
  status unknown"), and the tray tooltip carries the short word
  (Approved / Pending / Revoked / Unknown).
- `MachineConfigSync.cs`, `BridgeScriptsSync.cs`,
  `DeviceConfigSync.cs` — skip their fetch while
  `IsAuthorizationGated`, logging once per status value
  (`DashboardClient.LogAuthorizationGateSkipOnce`) instead of a
  failure every recheck cadence.

### Bridge system identity — dedupe on re-register

- `SystemIdentity.cs` (new) — `SystemSerial` (queried once per run:
  WMI `Win32_BIOS.SerialNumber` via System.Management, falling back
  to `Win32_ComputerSystemProduct.UUID`; `""` when both are
  unavailable) and `LocalIpAddress` (re-evaluated on every read: the
  primary local IPv4 — non-loopback, non-link-local, preferring the
  interface with a default gateway; `""` when none qualifies).
  A placeholder is NOT an identity: "To be filled by O.E.M.",
  "None", "Default string", all-zeros / all-F values, and the
  all-zeros UUID are sent as `""` — two different PCs can report
  the same placeholder, and sending it as the dedupe key would merge
  two machines into one record. The dashboard falls back to hostname
  matching on an empty serial. No `wmic` shell-out anywhere.
  `C3DBridge.csproj` gains `System.Management` 8.0.0 (NuGet restores
  on this VM; Windows-only at runtime, guarded with
  `OperatingSystem.IsWindows()`).
- `FirstRunProvisioning.cs` — the pairing exchange sends
  `system_serial` + `ip_address` (contract §K.1).
- `DashboardClient.cs` — `HeartbeatAsync` + `PushStatusAsync`
  send `system_serial` + `ip_address` on every heartbeat/status
  push (contract §D.1, §D.5), so the dashboard updates the IP when
  it changes (DHCP) and a re-register dedupes on the serial instead
  of adding a "-2" record. The GET job polls carry no body, so
  there is nothing to attach the fields to — the heartbeat/status
  (every 30–60 s) is the channel that carries them.

### Unrecorded filament material — job preset fallback (Alphabet Stamps)

- `SliceFilamentResolver.cs` — new `FillUnrecordedMaterials`:
  an unrecorded slot takes the job preset's material family.
  Recorded materials pass through verbatim; only blank slots
  are filled. Returns (null, false) when a slot is unrecorded
  AND the job preset carries no usable family either — that
  refusal is unchanged.
- `SlicePoller.cs` — the multi-filament block no longer refuses
  the moment a slot's material is unrecorded. It collects the
  per-extruder recorded materials, reads the job preset's
  family (`JobPresetFamily`, the preset the dashboard explicitly
  set for this job), fills the blanks from it, and only then
  refuses — with the existing message — when neither the 3MF
  nor the job preset names a material. The multi-filament
  preset resolution and the quantity guard are untouched.
- Why: the Alphabet Stamps MakerWorld 3MF (2019436) records NO
  filament material at all (no filament_type, no basematerials,
  empty filament colours/ids), so the bridge refused to slice
  it ("a filament material is not recorded"). Many MakerWorld
  profiles omit the material — the file relies on the user to
  assign it — and the dashboard already chose the material for
  the job. Using the job preset's material is the dashboard's
  explicit choice, NOT a guess.

### Contract

- `CONTRACT.md` + `CONTRACT.json` (both copies byte-identical):
  audit line → bridge 1790 / dashboard 0326 / 2026-12-03. New §D.5
  (authorization + bridge system identity); §D.1 `capabilities` row
  gains `install_slicers` (1790) and top-level `system_serial` /
  `ip_address` rows; §F.1 command list + Install Slicers paragraph
  (machine-level, background run, per-slicer control-report,
  never into the bridge folder, already-present-at-latest left
  alone, never deletes); §K.1 `pin`, `system_serial`, `ip_address`
  in Bridge sends. CONTRACT.json: pairing `bridge_sends` +
  `dashboard_reads` + `pin`; pairing/heartbeat/status
  `bridge_sends` + `system_serial`, `ip_address` and
  `sent_but_ignored` (the 0326 dashboard does not read them yet —
  the next dashboard build does); farm/controls + farm/control-report
  `values.command` + `install_slicers` (control-report also gains
  the missing `set_filament` / `bed_clean` — documentation drift,
  values are not checker-validated); heartbeat + status
  `response_serves` + `authorization_status`,
  `authorization_message`.

## Known gap — NOT fixed in this build

- `SlicerSetup` / `MachineInfo.ExeNameFor` still look for
  unhyphenated `orcaslicer.exe` only, but the real OrcaSlicer exe is
  `orca-slicer.exe` (installer false-negative, AGENTS.md Nov 24,
  2026). `SlicerInstaller` uses both names, and the configured-path
  check in `SlicerSetup` still works once the correct path is
  written. Follow-up, not in this build.

## Verification

- dotnet build: 0 errors, 0 warnings.
- Harness `harness/install-slicers-harness/`: **92/92 PASS** (Dec 3,
  2026) — spec table, tag parsing, asset picking (pure JSON, no
  network), installer verification, install-dir rules (never the
  bridge folder), exe discovery, identity fallbacks (empty serial
  on Linux, valid IPv4, placeholder rejection), gate parsing,
  version + contract pins, and the Alphabet Stamps fallback
  (FillUnrecordedMaterials unit cases, JobPresetFamily from
  real preset files, ResolvePresets with filled materials, and
  the real Alphabet Stamps 3MF inspected: 1 extruder on the
  plate, no recorded material, fills from a PETG job preset
  and resolves to it). Not proven here (live-PC matters):
  the actual GitHub download + NSIS install, the WMI serial on
  Windows, the dashboard deduping on `system_serial` (the 0326
  dashboard does not read the fields yet), the tray click, and
  the end-to-end Alphabet Stamps slice on the P2S after the
  1790 install.
- Contract check: `build/tools/check-contract.py --bridge-src
  <live bridge tree> --dashboard-src
  .../c3d-shipping-dashboard-2026.1203.0326-authorized-bridges/`
  — **PASS, 32/32, 0 failed** (Dec 3, 2026).
