# 2026.1203.1790-install-slicers — Changes (bridge)

**Base:** the live 1789 tree. **Scope:** seven things in one install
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
(Alphabet Stamps, Dec 3, 2026); (5) rotating bind PIN — a 401 after
a PIN was tried re-prompts for a FRESH PIN and retries, up to 3
attempts (Marlena, Dec 3, 2026: the bind PIN is a 90-second rotating
code, not a static PIN); (6) auto-update default ON + ParseVersion
fix — the bridge forces an update when it opens when idle, and the
updater can now read the `-suffix` version format (Marlena, Dec 3,
2026: vendor model); (7) multi-tray dispatch — a job that specifies
one AMS tray per filament position sends with ALL trays instead of
refusing (Alphabet Stamps was blocked on this; no multi-color print
had ever succeeded). **Stage only — do NOT install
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

### Rotating bind PIN — re-prompt on 401 (Marlena, Dec 3, 2026)

- The bind PIN is a 90-second rotating code (TOTP, dashboard
  0326), NOT a static PIN. The 1790 pairing exchange only
  retried when NO PIN had been tried yet — a PIN passed with
  `--pin` (or typed at a prompt) that rotated before the
  exchange got a 401 and the bridge failed outright, with no
  re-prompt. For a rotating code that is the common failure,
  so the retry is fixed:
- `FirstRunProvisioning.cs` — `MaxPairingAttempts = 3`
  (initial attempt + two re-prompts). Any 401 with attempts
  left re-prompts (masked) for a FRESH PIN and retries —
  never resends the expired one. The retry decision is the
  pure internal `ShouldRetryPinAfter401(status, attempt,
  maxAttempts)`. The prompt reader is the internal
  `PinReader` Func (default: the masked console read), so
  the harness can script the retry without a console. The
  PIN stays a local variable only: never written to config
  or disk, never logged, never printed. The failure message
  now says the code changes every 90 seconds and to use the
  code currently shown on the dashboard.
- `Program.cs` — the usage comment now says a 401 re-prompts
  for the current code and retries, up to 3 attempts total.
- Contract: the Bind PIN paragraph and the §K.1 pin note
  (CONTRACT.md + CONTRACT.json, both copies) now say
  "retries, up to 3 attempts total — re-prompting for a fresh
  PIN on each 401 (never resending the expired one)" instead
  of "retries once". The dashboard side (TOTP generation,
  current-window + previous-window verification, dashboard
  card with countdown) is dashboard 0326's half.

### Auto-update default ON + ParseVersion fix (Marlena, Dec 3, 2026)

- Vendor model: the bridge forces an update when it opens,
  so a bridge never sits on an old version. No manual "Get
  updates" click and no opt-in needed.
- `Models.cs` — `BridgeConfig.AutoUpdate` now has the `= true`
  initializer (the same pattern as `DashboardBaseUrl` and the
  interval defaults): a fresh config and a config file that
  does not carry `auto_update` both behave as ON. A stored
  config that already carries `auto_update:false` still wins
  — an explicit false is never overridden by this default.
  The setting still exists in bridge-config.json and can be
  turned off there, and the tray menu + Configure checkbox
  still show and toggle it.
- `TrayApp.cs` — the auto-update comment now says default ON
  from 1790. The startup check (60-second settle delay, then
  every 24 hours) and the tray state display are unchanged.
- Safety kept: `AutoUpdateCheckAsync` still defers while a
  print is in progress (`Worker.AnyPrinting` guard — a print
  running at startup defers the update until the printer is
  idle). The update itself still runs the normal Updater
  path and exits the tray so the installer can replace the
  exe.
- `Updater.cs` — `ParseVersion` now reads the `-suffix`
  version format (`2026.1203.1790-install-slicers` → the
  numeric core `2026.1203.1790`). The old regex demanded the
  closing quote right after the numeric core, so EVERY
  suffixed build — which is every build since 2026.1109 —
  read as "The version file was fetched but its version could
  not be read" (the 11:27:59 Dec 3, 2026 flag on the 1789
  install) and auto-update could never fire. With the default
  now ON, this fix is what makes the forced update actually
  work. The suffix is a human label only and is stripped
  before comparison (CompareVersions would read
  "1790-install-slicers" as 0); the `.N` same-minute suffix
  is kept.

### Multi-tray dispatch — one AMS tray per filament position (Alphabet Stamps, Dec 3, 2026)

- **The block:** no multi-color print had EVER succeeded on
  this farm. The Alphabet Stamps print (MakerWorld 2019436,
  white PETG base + black PETG letters) was refused twice
  (jobs farm_1796318061_9384, farm_1796319088_6870) with
  "Plate uses 2 filaments (positions [0,1], tools in G-code:
  2) but the job specifies one AMS slot. Multi-filament
  plates need one tray per filament; the farm sends
  single-tray jobs only." A 2026-11-24 job
  (farm_1795451175_2633) hit the identical refusal 4 times
  and never printed. Root cause: the bridge wrote a single
  slot per job and the dashboard job form offered one color
  picker, so a multi-filament job always specified one AMS
  slot.
- **The fix:** when a job specifies MULTIPLE AMS slots (one
  per filament position), the bridge sends the job with ALL
  trays instead of refusing. `FarmJob` gains `ams_slots`
  (`string[]`, A-form `A<n>` per position, parallel to the
  plate's filament positions; empty/absent = single-tray
  path, unchanged). `GcodeParse.SlotsToToolIndexes` maps the
  array to tool indexes. `PreSendVerifier` takes a per-position
  `trayMap`: a multi-tray job verifies EVERY used position's
  tray exists in the live AMS and its material matches, and
  SKIPS the per-position color check (the job carries one
  color for a multi-color plate; the dashboard's per-position
  slot assignment IS the color decision — a wrong material
  still refuses). `BambuAdapter.BuildH2MappingMulti` builds
  the per-position H2 mapping (single-tray `BuildH2Mapping`
  now validates null/out-of-range with the exact existing
  B10/B11 messages and delegates to it). `FarmPoller`
  resolves the tray map from the job (`ResolveTrayMap`),
  defers the per-slot live check to the verifier for
  multi-tray jobs, and passes the map through to the
  verifier and `StartPrintAsync` (new optional `trayMap`
  parameter on the adapter interface; non-Bambu adapters
  ignore it). The alphabet-stamps case dispatches white PETG
  base on AMS A3 (tray 2) + black PETG letters on AMS A1
  (tray 0).
- **Refusal kept, now precise:** a job that does not specify
  enough trays still refuses — and the message names exactly
  which filament positions lack a tray
  (`multi-filament-missing-tray`: "Filament position(s) 1
  have no AMS tray ..."), plus `tray-missing` and
  `tray-material-mismatch` per position, so the operator
  knows what to fix. The single-tray
  `multi-filament-single-slot` refusal is unchanged.
- **Dashboard half (0326, same day):** the job form shows one
  AMS tray picker per filament when the file declares 2+
  filaments, pre-filled from the live AMS report; the job
  stores the trays as `ams_slots` and serves them on
  farm/jobs alongside the single `ams_slot`. Contract
  `ams_slots` added to farm/jobs `bridge_reads` +
  `dashboard_serves` and the CONTRACT.md field table.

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
  `authorization_message`. Farm/jobs `bridge_reads` +
  `dashboard_serves` + `ams_slots` (multi-tray dispatch, this
  build) and the CONTRACT.md field table gains the `ams_slots`
  row (one tray per filament position, A-form, in position
  order; absent/empty/all-blank falls back to the single
  `ams_slot`; a position with no tray is `''`, never guessed).

## Known gap — NOT fixed in this build

- `SlicerSetup` / `MachineInfo.ExeNameFor` still look for
  unhyphenated `orcaslicer.exe` only, but the real OrcaSlicer exe is
  `orca-slicer.exe` (installer false-negative, AGENTS.md Nov 24,
  2026). `SlicerInstaller` uses both names, and the configured-path
  check in `SlicerSetup` still works once the correct path is
  written. Follow-up, not in this build.

## Verification

- dotnet build: 0 errors, 0 warnings (live tree + staged 1790 tree).
- Harness `harness/plate-harness/`: **164/164 PASS** (Dec 3,
  2026) — new section I, 16 multi-tray checks: SlotsToToolIndexes
  ([A3,A1] → [2,0], blanks/unmappable → null, empty → empty),
  ResolveTrayMap ([A3,A1] → [2,0], no/all-blank ams_slots →
  null single-tray), BuildH2MappingMulti ([2,0] for used [0,1]
  with mapping2 {0,2}+{0,0}, missing position 1 refuses naming
  it, tray 300 out of range refuses), and the stamps plate on
  the P2S (2 trays [2,0] PASSES — white PETG base on A3, black
  PETG letters on A1 — with the color check correctly skipped
  on the black second tray; trayMap [2] only refuses
  multi-filament-missing-tray naming position 1; tray 3 not
  live refuses tray-missing naming it; tray 0 reporting PLA
  refuses tray-material-mismatch naming it; single tray still
  refuses multi-filament-single-slot; X2D two-colour plate
  with [2,0] PASSES). The single-tray path is pinned
  unchanged (D1/D17/B13 still pass).
- Harness sweep, all green (Dec 3, 2026): two-filament-slice
  71/71, gate-toggles 78/78, live-color-reslice 90/90,
  ams-material 38/38, slice-quantity 79/79, wake-recovery
  41/41, ftps-retry 17/17, printer-controls 194/194,
  bed-clear-recheck 50/50, gcode-tool-remap 75/75,
  mqtt-recovery 98/98, optimizations 50/50, slice-service
  129/129, updater-install-location 20/20, g1-cache-reprint
  37/37, g4-hms-descriptions 39/39, g7-discovery 27/27 (+4
  skipped), manual-filament-sync 27/27, thermal 44/44,
  install-slicers 119/119 (against the staged-tree DLL),
  u1-tool-slice 6/7 cases match (case 4 qty-T1 exits 254 —
  pre-existing slicer-side, not a regression). Several
  harnesses carried stale pins from 1771–1786 (version checks,
  public-method lookups, a tuple shape, a capabilities count,
  an FTPS signature, a FakeAdapter missing LiveIp + the new
  trayMap parameter) and were repaired as part of this run;
  none of the repairs changes bridge behavior.
- Harness `harness/install-slicers-harness/`: **119/119 PASS** (Dec 3,
  2026) — spec table, tag parsing, asset picking (pure JSON, no
  network), installer verification, install-dir rules (never the
  bridge folder), exe discovery, identity fallbacks (empty serial
  on Linux, valid IPv4, placeholder rejection), gate parsing,
  version + contract pins, the Alphabet Stamps fallback
  (FillUnrecordedMaterials unit cases, JobPresetFamily from
  real preset files, ResolvePresets with filled materials, and
  the real Alphabet Stamps 3MF inspected: 1 extruder on the
  plate, no recorded material, fills from a PETG job preset
  and resolves to it), the rotating PIN (ShouldRetryPinAfter401
  decision cases + a full flow against a stub dashboard:
  expired PIN → 401 → re-prompt fresh PIN → 200, key stored;
  the PIN is never persisted), and the auto-update default ON
  + ParseVersion (fresh config defaults ON, explicit
  auto_update:false still wins, ParseVersion reads the
  -suffix format including the real current Program.cs,
  CompareVersions orders 1790 > 1789, the print-in-progress
  deferral guard kept). Not proven here (live-PC matters):
  the actual GitHub download + NSIS install, the WMI serial on
  Windows, the dashboard deduping on `system_serial` (the 0326
  dashboard does not read the fields yet), the tray click, and
  the end-to-end Alphabet Stamps slice on the P2S after the
  1790 install.
- Dashboard harness (0326, same day): **206/206 PASS** — new
  section R (19 checks) covers the multi-slot job form (one
  tray picker per filament, pre-filled from live slots),
  `ams_slots` served on farm/jobs, and the contract row.
  PHP lint clean on all four changed dashboard files (static
  PHP 8.3.14).
- Contract check: `build/tools/check-contract.py --bridge-src
  <live bridge tree> --dashboard-src
  .../c3d-shipping-dashboard-2026.1203.0326-authorized-bridges/`
  — **PASS, 32/32, 0 failed** (Dec 3, 2026), with `ams_slots`
  in farm/jobs `bridge_reads` + `dashboard_serves`.
- Zip rebuilt with the multi-tray dispatch (Dec 3, 2026):
  `C3DBridge-2026.1203.1790-install-slicers-source.zip`,
  **903,056 B, SHA-256
  9cd15cb4fe6298526b99e43ca49e66a392fc67715b18142c31b3230ac546540d**,
  77 files, Drive file 136u5_C9Zh6Ta3zytHjDmoiEtlyiNuAWT
  (updated in place, MD5-verified
  6c286c390b49156ae31c5d30cddb3b99).
