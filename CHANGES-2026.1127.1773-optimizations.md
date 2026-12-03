# CHANGES — Bridge 2026.1127.1773-optimizations

## What changed

Two Marlena-approved items (Nov 26 2026): AMS slot materials in the
bridge log, and automatic backup of the bridge log + failed-slices
before every deploy/restart. Neither adds a wire field.

### 1. Bridge logs AMS slot materials

An AMS hold used to say only that the aggregate material/color
contradicted the job — which tray held what was a guess. The bridge
log now records which material is in each AMS slot (material +
color per slot) in two places:

- **Status refresh** — `Worker.cs` logs one line per printer on
  each status tick, change-only:
  `[ams] P2S: T0: PETG Black; T1: PLA White; T2: (empty); T3: PLA Red`.
  Change-only is deliberate: the tick runs every 30 seconds and an
  identical line every tick would bury the log. A change — a spool
  swapped, a tray emptied, a printer going silent — always logs.
  Slot ids ARE the 0-based tool indices on every printer
  (contract §F.3), so a slot renders as its tool (`T<n>`). An empty
  tray renders `(empty)`, never a guessed filament; a printer that
  reports no AMS data renders `not reported`; a printer with no
  trays but a known aggregate names the aggregate and says no
  trays were reported, never inventing trays.
- **AMS holds** — every AMS hold / safety-verdict line in
  `FarmPoller.cs` carries the same slot list as a suffix, e.g.
  `... Job left queued. AMS slots on 'P2S': T0: PETG Black; ... .`
  The suffix rides the existing free-text hold reason (log line AND
  the dashboard hold reason — no new wire field). Covered: the
  aggregate material/color holds, the per-slot material/color
  holds, the unmappable-slot hold, and both AMS safety-verdict
  lines (confirmed / contradicted).

New `AmsLog.cs` — the formatter + the change-only rule
(`FormatSlots`, `FormatFilament`, `FormatLine`, `SlotsSuffix`,
`ShouldLogRefresh`). Pure functions; no I/O, no guessing.

**No payload change was needed.** The status payload ALREADY
sends the same per-slot material+color (`DashboardClient.cs`
status projection: `ams.slots[]` with `slot` / `material` /
`color` — contract §D.2 `ams_slot_fields`, dashboard-read), so
the dashboard already receives every slot's material and color
on every status push. The harness guards that projection against
future removal. Checked `CONTRACT.json` first: `ams_slots` fields
`slot`, `material`, `color` already exist — the bridge invented
no new wire field name.

### 2. Auto-back up the bridge log + failed-slices before every deploy/restart

A bridge deploy truncates `bridge.log` and removes the
`failed-slices` folders, and copying the evidence off the PC
first was a MANUAL step — the step that gets skipped under
pressure. The backup is now part of the flow:

- **Deploy** — `Install-C3DBridge.ps1` §1b, after the project
  check and BEFORE stopping the bridge or replacing any file:
  it runs the OLD bridge's own `--backup-log` command (the same
  verified C# code the harness tests; it copies a locked log
  with ReadWrite sharing while the bridge still runs), with a
  PowerShell copy+verify fallback for an old bridge too broken
  to run it. Either way a failed backup FAILS THE INSTALL
  LOUDLY (`throw "BRIDGE LOG BACKUP FAILED ... Install aborted
  — NOTHING was replaced"`) and nothing is replaced. Backup root
  is the `Bridge-Backup` sibling of the install dir
  (`D:\C3D-Tools\Bridge-Backup\` on the shop PC — never inside
  the app dir the deploy clears); each backup is
  `pre-<version>-<yyyyMMdd-HHmmss>\` (two backups in the same
  second get `-2`, `-3`, ... — a same-second collision used to
  share, and a failed retry could delete, the first backup's
  dir; the harness caught this). The PowerShell fallback names
  the new version in its dir (`pre-2026.1127.1773-optimizations-…`);
  the `--backup-log` route names the OLD bridge's version (it is
  the old bridge doing the backing up). Both are kept verbatim.
- **Restart** — the bridge NEVER truncates its own log (the only
  log writes in this codebase are `File.AppendAllText`), so a
  plain `schtasks /End + /Run` restart loses nothing — and on
  startup an oversized log (over 10 MB) is rotated into the
  backup dir (`startup-<version>-<stamp>\`) instead of growing
  forever. A rotation failure never blocks startup: the old log
  is left untouched and appending continues. New
  `Restart-C3DBridge.ps1` is the deploy runbook for a restart:
  backup first (same two routes, same fail-loudly rule), then
  stop, verify ZERO `C3DBridge` processes, `/Run` via the
  scheduled task (so it relaunches as Admin — the DPAPI key
  only unwraps under Admin), and verify a new process is
  running.
- **Verification** — every copied file must exist in the backup
  with the same byte length; a failed backup removes its partial
  dir, so a failed backup never looks complete. A missing log or
  a missing `failed-slices` dir is not a failure (a fresh
  install has neither); the sources are never modified or
  deleted.

New `BridgeLogBackup.cs` — `Backup`, `RotateLogIfOversized`,
`BackupRootForAppDir`, `DefaultMaxLogBytes` (10 MB). New short
command `C3DBridge.exe --backup-log [--backup-root DIR]`
(`Program.RunBackupLogCommand`, public so the harness invokes
the real installer path): exit 0 = backup verified, 1 = backup
failed. No config, no single-instance check, no dashboard, no
printer — like `--version`.

- `Program.cs` — version bump only, plus the `--backup-log`
  command and the startup-rotation call (before any `Log` call
  in the process, and before provisioning; rotation failure
  only logs).
- `Worker.cs` — the `_lastAmsSummary` per-printer map + the
  change-only AMS log line on the status tick.
- `FarmPoller.cs` — the `AmsLog.SlotsSuffix(live)` suffix on
  the five AMS hold sites + both safety-verdict lines. Hold
  texts are otherwise unchanged (suffix only, after
  "Job left queued." / after the verdict sentence).
- `Install-C3DBridge.ps1` — §1b backup step. Baseline in this
  checkout was 470 lines / 28,819 bytes / SHA-256
  `26bc138fa9a59d35e4d647dab5367f683e23525ce14a51184137cc66abc894b8`
  (the task's quoted 27,365 bytes / 445 lines / `cec6aaa4…` is
  the older 2147-deploy snapshot, not this checkout). New
  identity: **543 lines / 32,777 bytes / SHA-256
  `4bfef3340176a0741493c10c253bd19b02dbc6e3ab5441840ed3107fe406a3ce`**.
- New `Restart-C3DBridge.ps1` — 93 lines / 4,900 bytes /
  SHA-256
  `c6dccf1dd00e925c7849f71c492b1f887c9b4d10bfa0f450fdcd5de14ecb2c7b`.

## What did NOT change

- No new wire or contract field. The AMS slot list rides the
  existing `ams.slots[]` status payload (already shipped) and
  the existing free-text hold reason; the backup is entirely
  local (log files + a PowerShell step). `CONTRACT.md` (bridge
  copy) and the shared build-root `CONTRACT.json` are untouched.
- No hold, gate, verdict, remap, slice, or dispatch logic
  changed: the AMS suffix is appended to messages the same code
  already produced; `EvaluateAmsMatch` is byte-identical in
  behavior (its match / contradiction / unknowable outcomes are
  re-asserted by the harness). Gate toggles (1770), live-color
  reslice (1771), G-code tool remap (1772), wake (1768), FTPS
  retry (1767), slice quantity (1763), plate packaging, printer
  controls, MQTT recovery, and the 1769 AMS material
  normalization are untouched except where the new log/backup
  code calls them.
- The installer still stops the bridge the same way, still
  preserves config/key, still restores the previous app on a
  failed build, still registers the same scheduled task, still
  runs the self-test. The only new failure mode is the intended
  one: a failed backup aborts the install before anything is
  replaced.
- Known maintenance point (not hidden): the PowerShell fallback
  in the installer names the new version literally
  (`pre-2026.1127.1773-optimizations-…`). The next build must
  bump that literal with its version, the same way the C#
  `--backup-log` route picks its version up from
  `Program.Version` automatically.

## Verification

- Baseline: the working copy (src-1773/) was copied from
  src-1772/ and diffed before any change; src-1772/ is
  untouched (its `Program.Version` still reads
  `2026.1126.1772-gcode-tool-remap`).
- dotnet build 0 warnings / 0 errors (`~/.dotnet/dotnet` 8.0.428).
- New harness `harness/optimizations-harness/` **50/50**,
  including the real dispatch path: a per-slot material hold, a
  per-slot color hold, and an aggregate material hold each log
  every slot (material + color, empty tray included); the
  safety verdict still proves match / contradiction /
  unknowable from the live slot; the backup engine copies
  `bridge.log` + nested `failed-slices` byte-exact, never
  modifies the sources, succeeds with nothing to back up, and
  FAILS (with no partial dir left) when the backup root cannot
  be created or a failed-slice file cannot be read; the
  startup rotation copies + truncates an oversized log and
  leaves a small log alone; and the installer/restart wiring
  (backup before the app-clear, backup before the stop, throw
  on backup failure, zero-process check on restart) is asserted
  on the script text — PowerShell cannot run in this VM, so
  those are labelled source assertions in the harness, and the
  real copy+verify engine they call is the tested C# code.
  Three harness failures during development were harness bugs,
  not bridge bugs (a color-hold fixture whose aggregate fired
  first, a match case aimed at the wrong slot, a chmod-000
  file that root can still read); each was fixed in the
  harness and the failing check then passed. One REAL bug was
  found by the harness: two backups in the same second shared
  a dir name, so a failed retry could delete the first
  backup — fixed with unique `-2`/`-3` dir names in
  `BridgeLogBackup` and covered by a new harness check.
- Regressions vs the 1773 DLL (scratch copies, version bumped
  to 1773, shared harnesses and src/ never edited):
  gcode-tool-remap **75/75**, live-color-reslice **90/90**,
  ams-material **38/38**. The scratch copies were removed
  after the run so the 1773 tree stays clean.
- No contract check run: no wire field was added, removed, or
  renamed, so the 1772 check (30/30 vs dashboard 0288) is
  unaffected by this build. The dashboard half of the
  optimizations build owns any contract change.
- Duplicate scan clean (each new method defined exactly once);
  no TODOs added (the two TODO/FIXME grep hits in the changed
  files are pre-existing comments: the HMS "XXXX-XXXX" format
  text and "never a placeholder").

## Ship

- Changed source files vs the 1772 baseline: exactly
  `FarmPoller.cs`, `Program.cs`, `Worker.cs`, plus new
  `AmsLog.cs` and `BridgeLogBackup.cs`; installer
  `Install-C3DBridge.ps1` + new `Restart-C3DBridge.ps1`;
  new harness `harness/optimizations-harness/`.
  `CONTRACT.md` and the shared build-root `CONTRACT.json`
  unchanged.
- NOT deployed. Do NOT touch the live bridge. No zip was made
  and nothing was uploaded — the parent integrates, zips, and
  uploads at the end.

## Packaging (parent integration, Nov 27)

- Zip: `C3DBridge-2026.1127.1773-optimizations-source.zip` —
  679,685 B, SHA-256
  `0cc2f36f4bfbdf1216a7e323ccc6d547447af61f01b55045ec71f7cd1d81813c`,
  MD5 `4e91591aed3dbbb9b8d50937b882f255`, 62 files, verified
  byte-identical to the tree (extracted copy diffs clean).
- Contents DELIBERATELY differ from the 1772 pattern ("no
  .ps1"): this zip ALSO carries `Install-C3DBridge.ps1` (543
  lines / 32,777 B / SHA-256
  `4bfef3340176a0741493c10c253bd19b02dbc6e3ab5441840ed3107fe406a3ce`)
  and the new `Restart-C3DBridge.ps1` (93 lines / 4,900 B /
  SHA-256
  `c6dccf1dd00e925c7849f71c492b1f887c9b4d10bfa0f450fdcd5de14ecb2c7b`)
  at the top level next to `CONTRACT.md`, because the installer
  itself changed in this build (§1b backup). The deploy MUST
  invoke the installer from the extracted folder — a stale
  installer copy already on the PC would skip the backup step.
- Drive: "source code 3d" folder — file ID
  `1jIFjc-Tc4ciksTwS2saiUTc1xiovvviz`, size 679685, MD5 matches
  local.
- First live deploy must confirm the backup dir actually
  appears under `D:\C3D-Tools\Bridge-Backup\` before the stop
  step (PowerShell paths were asserted on script text only —
  PowerShell cannot run in this VM).
