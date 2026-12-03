# 2026.1203.1789-updater-install-location — Changes (bridge)

**Base:** live bridge source — the 1788 tree (which already contains
all of 1787 and 1786). **Scope:** the built-in updater only — "Get
updates" now installs IN PLACE wherever the bridge actually lives,
instead of hardcoding `C:\C3D_Bridge`. Dashboard does NOT change (no
new wire field, no dashboard code touched); the live 0325 dashboard
tree stays as-is.

**Why this exists (Dec 3, 2026, owner direction):** the bridge has
had a built-in updater since Oct 20 ("Get updates" in the tray,
`Updater.cs` — checks GitHub for a newer `Program.cs` Version, then
runs the installer), but manual Action1 installs were being done
instead, and the updater itself was broken in two ways: (1) GitHub
`main` was three weeks stale (last push Nov 15, version 2147; the
raw file still read 2142 from Nov 11), so the updater saw nothing
newer than the running bridge; (2) the update script hardcoded
`-InstallDir 'C:\C3D_Bridge'` and verified
`C:\C3D_Bridge\app\C3DBridge.exe`, while the live bridge is installed
at `D:\C3D-Tools\Bridge` — so an update would have installed a second
copy at C: and the scheduled task would have kept starting the old
D: exe. The stopped 1788 manual deploy was also seen putting bridge
files under the Watchtower snapshot folder — a separate wrong-location
symptom of the manual-install path. This build fixes (2); pushing
this build to GitHub fixes (1). Owner rule, Dec 3, 2026: **the bridge
updates and lives where it is installed — never hardcoded to a
location; the default location, if not set, lives in C:.**

## What changed

- `Updater.cs` — install in place:
  - New public const `DefaultInstallRoot = @"C:\C3D_Bridge"` — the
    default, used ONLY when the running bridge's own location cannot
    be determined (fresh install / location not set). Never used to
    override an existing install's location.
  - `StartUpdate` derives the install root from where this bridge is
    actually installed (parent of `Config.AppDir`), falling back to
    `DefaultInstallRoot` only when that cannot be determined. The
    old `parent is null → fail` branch is gone.
  - `BuildUpdateScript` now installs to `{installRoot}` and verifies
    `{installRoot}\app\C3DBridge.exe --version`. The old
    config/key-copy block (copying bridge-config.json and
    bridge-key.txt to `C:\C3D_Bridge\app` when the running bridge
    lived elsewhere) is DELETED — an in-place install leaves the
    config and key exactly where they are; the installer never
    touches them. No `C:\C3D_Bridge` install-target literal remains
    in the updater (verified by grep + harness source pin); the only
    occurrences are the default const and its comment.
  - Header comment records the owner rule (Dec 3, 2026).
- `Program.cs` — Version →
  `2026.1203.1789-updater-install-location`.
- The installer (`Install-C3DBridge.ps1`) is UNCHANGED — its
  `-InstallDir` default is already `C:\C3D_Bridge`, which is the
  correct default-when-not-set. The updater now always passes an
  explicit `-InstallDir`, so the installer default only matters for
  fresh/manual installs.

## Verification

- New harness `harness/updater-install-location-harness`: **20
  passed, 0 failed** — the REAL `BuildUpdateScript` (via reflection)
  at D:\C3D-Tools\Bridge (installs + verifies there, never mentions
  C: as a target), at C:\C3D_Bridge (the default still works when the
  bridge lives there), and at E:\PrintFarm\Bridge (an arbitrary
  location — proves no path is hardcoded to C: or D:); no
  bridge-config.json / bridge-key.txt copy in any script; the source
  folder follows the install root; `DefaultInstallRoot` is
  `C:\C3D_Bridge`; `Program.Version` is the 1789 build string;
  source pin (no `-InstallDir 'C:\C3D_Bridge'` literal in
  Updater.cs).
- `dotnet build -c Release` 0 warnings / 0 errors, on both the live
  `src/C3DBridge` tree and this 1789 tree (the build is the
  authoritative duplicate check for C# — a true duplicate type or
  method in the same namespace fails it; the changed symbols
  BuildUpdateScript, StartUpdate, CheckForUpdateAsync,
  DefaultInstallRoot are each defined exactly once, verified by
  grep). Placeholder scan clean for the changed files (one
  false-positive em-dash in a display string). No PHP changed, so no
  PHP lint applies.
- Contract check 32/32 PASS vs the live 0325 dashboard tree and the
  live bridge tree (run with explicit --bridge-src/--dashboard-src,
  per the Dec 1 lesson). No wire fields changed, so CONTRACT.json /
  CONTRACT.md are untouched; the canonical, bridge-root, 1789-tree,
  and dashboard copies are byte-identical.
- NOT verified here (needs the PC after install): the live "Get
  updates" click on 3d1PC — the git pull / zip download, the elevated
  installer run in place at D:\C3D-Tools\Bridge, and the scheduled-task
  restart. The first Get updates run after 1789 is installed is the
  live proof.

## Rebase note — read before deploying

This build was made on the live source, so **1789 contains all of
1788 (and therefore all of 1787 and 1786)**. Deploying 1789 also
deploys 1788 — the stopped 1788 manual deploy must NOT be resumed;
1789 supersedes it. The live `src/C3DBridge` tree is this 1789 tree
(excluding bin/obj).

## Deploy steps (when approved — NOT done here)

This is the LAST manual install: it exists only to put the fixed
updater on the PC. After it, updates go through the tray's "Get
updates" (GitHub), not Action1. Back up bridge.log + failed-slices
first (deploy truncates them); download the zip from Drive "source
code 3d" in Edge on 3d1PC and verify size + SHA-256 on the PC; stop
via schtasks /End, confirm ZERO C3DBridge processes, install
in-process with -InstallDir 'D:\C3D-Tools\Bridge' -SourceDir
'D:\C3D-Tools\Bridge-Update\2026.1203.1789-updater-install-location';
restart only via schtasks /End + /Run as Admin; verify the log line
"[machine-config] This bridge is
2026.1203.1789-updater-install-location" and the self-test. Also check
the Watchtower snapshot folder for the stray bridge files the stopped
1788 deploy left there and remove them. Then push this build to
GitHub `main` (or before the install — the push is what lets "Get
updates" see 1789 at all).

## Staging

- Source zip uploaded to Drive folder "source code 3d"; dashboard
  build README top entry added (local + Drive copy). STAGED, not
  deployed. GitHub push is a separate step (see below).
