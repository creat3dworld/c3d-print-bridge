# 2026.1203.1791-updater-fix — Changes (bridge)

**Base:** the live 1790-install-slicers tree. **Scope: FIX ONLY**
(Marlena, Dec 3, 2026 — no new features, no breaking changes, no
scope creep). Two updater fixes, plus one trivially safe filename
lookup. Everything else is byte-identical to 1790-install-slicers.
**Stage only — do NOT install on the PC.** The bridge (once running
again on plain 1790) grabs this version via its auto-updater / Get
updates — Marlena: "It should grab that version."

## The bug this fixes — the 1790 auto-update loop (Dec 3, 2026)

The 1790 install on 3d1PC was clean (self-test passed, P2S + X2D
idle), but the bridge would not stay running: about 60 seconds
after every startup the auto-updater exited it to "update" to
plain v2026.1203.1790, then a UAC prompt appeared for the update
script. Denying it (correct — it would have replaced the assigned
build) left the bridge down. Root cause, found in code, not
guessed: `Updater.ParseVersion` strips the `-suffix` from the
GitHub version (→ the numeric core `2026.1203.1790`), but
`CheckForUpdateAsync` compared that core against the RAW local
`Program.Version` (`2026.1203.1790-install-slicers`).
`CompareVersions` split the suffixed part on `.` and read
`1790-install-slicers` as 0, so 1790 > 0 and an "update" was
"available" forever. The ParseVersion fix in 1790 fixed the
READING; the COMPARISON still compared a core against a raw
suffixed string.

## What changed

### 1. Updater comparison — equal numeric core is NOT an update

- `Updater.cs` — new `VersionCore(string)`: the numeric core of a
  version string (YYYY.MMDD.HHMM[.N] with any `-slug` stripped;
  a 12-digit stamp passes through unchanged; anything else is
  returned as-is). `CompareVersions` now normalizes BOTH sides
  through `VersionCore` first, so a suffix difference alone
  (e.g. `-install-slicers` vs plain) can never trigger an update:
  equal cores → up to date; only a STRICTLY GREATER GitHub core
  → available. `Program.SortableVersion` (single-instance
  newest-wins) already stripped the suffix since the 2145 build
  and is untouched — the loop was purely in the updater.

### 2. Reinstall latest when a version can't be found (Marlena, Dec 3, 2026)

- `Updater.cs` — new `UpdateCheckResultKind.ReinstallLatest`.
  When the updater cannot find or read a version, it no longer
  stops, reports "up to date", or reports "version could not be
  read" — it reinstalls the latest build from GitHub main:
  - the version file was fetched but `ParseVersion` returns null
    (either the public raw path or the `gh` fallback);
  - the raw fetch answers with a non-404 HTTP error and no
    readable version;
  - the `gh` API fetch fails, or its content cannot be decoded.
- `Updater.StartUpdate` now takes a nullable `latestVersion`.
  For a reinstall-latest the update script verifies the new exe
  reports ANY version (`C3D Print Bridge <digits>`) instead of
  matching a specific one, and its messages say "reinstalled to
  the latest version" instead of "updated to vX".
- `TrayApp.cs` — `AutoUpdateCheckAsync` treats `ReinstallLatest`
  exactly like `Available` (log, `StartUpdate(null)`, exit so the
  installer can replace the exe). `GetUpdatesAsync` offers a
  Yes/No reinstall prompt for it instead of a dead-end warning.
- Deliberate exception, documented in code: a bare network
  exception during the raw fetch (GitHub unreachable — no
  network / DNS / timeout) still returns `Failed`, NOT
  `ReinstallLatest`. The reinstall download would fail the same
  way, and the update closes the bridge first, which would
  strand it down. The bridge stays up and retries next cycle.
  The reinstall-latest rule covers a version that cannot be
  found or read, not a server that cannot be reached.
  `NeedsSignIn` (repo private + `gh` not signed in) is also
  unchanged — it tells the user what to do.

### 3. OrcaSlicer filename — Program Files fallback tries both names

- `SlicerSetup.cs` — `ProgramFilesCandidates("orcaslicer")` now
  tries `C:\Program Files\OrcaSlicer\orca-slicer.exe` (the real
  name) first, then `orcaslicer.exe`, the same two-variant pattern
  the file already documents for Snapmaker Orca. This is the
  one-line change that ends the installer "FAILED" false report
  for OrcaSlicer. `MachineInfo.ExeNameFor` (single name, feeds
  config paths) is untouched — this fix is confined to the
  fallback lookup list and cannot affect anything else.

### Not in this build (per Marlena's scope call, Dec 3, 2026)

- Bambu Studio install failure (the 1790 installer reported
  FAILED and it genuinely did not install). Separate issue for
  a separate build — not investigated or changed here.

## Contract

- No contract change. No new wire names, no field renamed, no
  behavior the dashboard reads. `CONTRACT.md` + `CONTRACT.json`
  are unchanged from 1790. The contract check is still run (it
  must pass before any build ships).

## Verification

- dotnet build: 0 errors, 0 warnings (live tree + staged 1791 tree).
- Harness `harness/updater-install-location-harness/`: **38/38 PASS** —
  updated for 1791 (version pin, DLL path) plus new 1791 checks:
  `CompareVersions` equal-core cases (GitHub core vs suffixed
  local, both directions → 0, no update), strictly-greater core
  → update, same-minute `.N` → newer, `ParseVersion` on the real
  `Program.cs` (→ `2026.1203.1791`, suffix stripped),
  `BuildUpdateScript` with a null version (generic version match,
  "reinstalled to the latest version" wording, no "expected v"
  text), `ReinstallLatest` kind present, `Program.Version` is the
  1791 build string. The 1789 install-location pins (D:/C:/E:
  scripts, no config/key copy) still pass unchanged.
- Harness `harness/plate-harness/`: **164/164 PASS** (unchanged
  code path — regression check only).
- Contract check: `build/tools/check-contract.py --bridge-src
  <live bridge tree> --dashboard-src
  .../c3d-shipping-dashboard-2026.1203.0326-authorized-bridges/`
  — **PASS, 32/32, 0 failed**.
- Zip: `C3DBridge-2026.1203.1791-updater-fix-source.zip`,
  **903,786 B, SHA-256 a03a30be3c1a6363e19c4e06538e3e5f03383b8faee90348b1481827b136a827**,
  77 files, Drive file 1gTT1o4aBbTYVL-n9dYcZ5Pve4r9bqLEA (MD5-verified
  ef1966f9d1ed5fa4c2663774bde52a35).
