# CHANGES — Bridge 2026.1207.0816-slicer-location-detect

## The request (Dec 7, 2026, 08:07 EST)

Marlena, with a screenshot of the System health card's Slicers
section: "Don't need to know where each bridge software is
installed. The bridge will know and should detect it. (Might
need to build software installed location detection)"

Today the bridge relied on CONFIGURED slicer exe paths
(`bridge-config.json`: `SlicerBambuStudioPath` /
`SlicerSnapmakerOrcaPath` / `SlicerOrcaslicerPath`, read via
`MachineInfo.ConfiguredPathFor`) plus default locations, and
its detection had known false negatives — the worst being
`MachineInfo.ExeNameFor("orcaslicer")` mapping to the
unhyphenated `orcaslicer.exe`, while the real OrcaSlicer exe
is `orca-slicer.exe`. The dashboard showed those configured
paths on the System health card; a parallel dashboard build
removes the paths from the display and shows only
found/not-found status — this bridge build supplies the
detection and the status.

## Fix

New `SlicerResolver` (`src/C3DBridge/SlicerResolver.cs`). For
each of the three slicers (`bambu-studio`, `snapmaker-orca`,
`orcaslicer`) it finds the exe in this order:

1. **Configured path, IF the file exists.** A configured
   path pointing at a missing file does not count — it falls
   through to detection instead of failing.
2. **Windows registry uninstall entries** (HKLM + HKCU,
   `Uninstall` and `WOW6432Node`): matched by DisplayName
   (Bambu Studio / OrcaSlicer / Snapmaker Orca), read
   `InstallLocation` and look for the exe names there; when
   `InstallLocation` is blank, the directory of `DisplayIcon`
   (quotes and the `,0` icon index stripped) is tried.
   Off Windows the enumeration returns empty, never throws.
3. **Known install locations**: the dashboard default
   location (the root itself, then the slicer-key / display /
   no-space subfolders), `Program Files\<Display>`,
   `Program Files (x86)\<Display>`, and the shop's
   `D:\C3D-Tools\Slicers` root (itself, then the same
   subfolders — including the `SnapmakerOrca-Fixed` fork
   folder).
4. **PATH.**

Every known exe-name variant is tried, from
`SlicerInstaller.Specs`' `ExeNames` table — the single source
of truth, no second hard-coded list:
bambu-studio `bambu-studio.exe`; snapmaker-orca
`snapmaker-orca.exe`, `Snapmaker Orca.exe`; orcaslicer
`orca-slicer.exe`, `orcaslicer.exe`.

`MachineInfo.ExeNameFor("orcaslicer")` is now
`orca-slicer.exe` (primary); `orcaslicer.exe` stays a
fallback variant. `SlicerResolver.Resolve` returns a
`SlicerResolution` (Path + Source: `configured` |
`registry` | `known_location` | `path` | `not_found`);
`ResolvePath` is the path-only convenience. All entry
points use it:

- `SliceService.SlicerExe`, `SlicePoller.StartSliceAsync`,
  `LithophanePoller` — slicing now uses the DETECTED path,
  so slicing works even when no path is configured, and a
  stale configured path pointing at a moved/deleted install
  no longer breaks slicing. SlicePoller distinguishes
  configured-but-missing (`slicer_missing`) from nothing
  configured/detected (`slicer_not_configured`).
- `SelfTest.CheckSlicerAsync` — same distinction, and its
  detail/log strings no longer name a path.
- `SlicerInstaller.FindInstalledExe` and
  `SlicerSetup.FindSlicerExe` — delegate to the resolver.
  `SlicerSetup.EnsureSlicersConfiguredAsync` logs key +
  source only, never the path, and writes a detected path
  into the LOCAL bridge config only when the configured
  path is blank or missing — never overwriting an
  owner-set path that still exists.
- `MachineInfo.SlicersPresent` is detection-based (an
  unconfigured but installed slicer now counts).

## Report: `slicer_status` (no paths)

The bridge status push (`BuildSliceMachineBlock`) now
carries `slicer_status`: a map from slicer key
(`bambu-studio`, `snapmaker-orca`, `orcaslicer`,
`fallback`) to `found` | `not_found` | `not_set`:

- `found` — the exe was located (by any source).
- `not_found` — a path was configured but the file is
  missing and no install was detected; or nothing was
  configured/detected but a fallback directory IS set.
- `not_set` — only when neither a configured path nor any
  install was found AND no fallback is set.

The `fallback` key reads the configured fallback directory:
set+exists → `found`; set+missing dir → `not_found`;
blank → `not_set`. **No resolved paths are sent to the
dashboard** — the status is the whole report, as Marlena
asked. The configured-path entries in the status block
(`slicer_config`) are unchanged and still show only the
configured paths, never detected ones.

## Logging boundary

The resolver never logs a full resolved path at info level
— only the slicer key + found/not-found + source label.
`SlicerSetup` discovery logs key + source only. The
pre-existing `SliceEngine` slice-command logs
(`[slice] Job...: running {req.ExePath} {args}`) still name
the exe being run — left alone (the command being executed,
diagnostic for slice failures); the parent can decide if
those should also drop the path.

## Contract

Canonical `build/CONTRACT.json`: `slicer_status` added to
the status endpoint's `slice_machine_fields` (after
`slicer_config`) and `"slicer_status": ["found",
"not_found", "not_set"]` to the endpoint's `values`.
Identical `slicer_status` prose added to §Q.2 in BOTH
`build/CONTRACT.md` and
`~/workspace/bridge-machine-update/CONTRACT.md`
(detection order, value meanings, no paths logged/sent,
detected path written to local config only when configured
is blank/missing).

Flag for the parent: the parallel dashboard build has NOT
yet adopted this definition (its 0800 tree contains no
`slicer_status`); the dashboard build must adopt the
identical definition and the dashboard code must read
`slicer_status` for the display. The contract entry was
added on the bridge side so the check can pass; this is
not the dashboard defining it first.

## Verification

- Release build: 0 errors (5 pre-existing warnings —
  SSH.NET advisories, one FarmPoller null-deref).
- New harness `harness/slicer-resolver-harness/`: **48
  passed, 0 failed.** Proves: configured path (exists →
  `configured`; missing → falls through to detection);
  registry entries (DisplayName + InstallLocation,
  DisplayIcon-directory fallback, Snapmaker Orca does NOT
  match orcaslicer, absent exe is not a find, real
  enumeration empty off Windows without throwing); known
  locations (default-location root and slicer-key/display
  subfolders; roots pinned incl. Program Files, Program
  Files (x86), `D:\C3D-Tools\Slicers` + `SnapmakerOrca-Fixed`
  fork folder); PATH (found, not found, searched dir by
  dir); order (configured > registry > known location >
  PATH); exe-name variants (`ExeNameFor("orcaslicer")` is
  `orca-slicer.exe`; only-`orca-slicer.exe` dir found — the
  old false negative; only-`orcaslicer.exe` dir still found;
  both present → hyphenated wins); `slicer_status` semantics
  (all four keys, only status words, never a path) and the
  wiring (`FindInstalledExe`, `FindSlicerExe`,
  `SlicersPresent`, `BuildSliceMachineBlock`).
- Regression: `harness/updater-install-location-harness/`:
  **38 passed, 0 failed.** Two things found and fixed while
  running it: (1) the resolver's `ProgramFilesCandidates`
  used `Path.Combine`, which yields mixed separators off
  Windows and broke the harness's exact-string pin for
  `C:\Program Files\OrcaSlicer\orca-slicer.exe` — Windows
  paths are now joined with a literal backslash
  (`WinJoin`), so the candidates are exact on any OS;
  (2) the harness's two version pins were stale (they pinned
  the 1802 build string) — updated to this build's version,
  the same maintenance the pins got when 1802 shipped.
- Contract check: **33/33 PASS** (`build/tools/
  check-contract.py --dashboard-src
  c3d-shipping-dashboard-2026.1207.0725-bridge-errors-left
  --bridge-src ~/workspace/bridge-machine-update/src/
  C3DBridge`).

## Go-live

Pushed to GitHub main (see SPEC). The bridge self-updates
via Get updates and NEVER installs while a print is
running — this goes live when the printer is next idle
(the alphabet job on the P2S runs until ~15:11 EST) or
when Marlena taps Get updates. No Action1 install, no
bridge restart, no farm job touched.

## Live verification owed after deploy

First slice on 3d1PC after the update: confirm a slice
runs with no configured slicer path (detection finds the
exe), and the System health card shows slicer status
found/not-found with no paths. The real Windows registry
enumeration only runs on Windows — the harness proves it
through synthetic entries; the first deploy is the live
proof for the registry step.
