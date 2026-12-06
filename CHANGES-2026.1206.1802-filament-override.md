# Bridge 2026.1206.1802-filament-override — CHANGES

## What was asked (the feature)

Marlena (Dec 6, 2026, 00:10): "Build it so the dashboard can
change the colors. Two ways I see: have it open and remap the
color choices then reslice, or when a color choice is set, it
overrides the path routing to the printer and says the file
really wants white and not red or tricks the printer into
thinking red is white." Both ways get built as one "Change
colours" feature (spec: color-change-spec-2026-12-06.md). Route
A (remap colours in the file, then re-slice) shipped in
dashboard 0369. This build is Route B, the send-time override.
The alphabet job (farm_1796524934_4081, plate still says PETG
Red, bridge refused 9 times) is the first use: base/holder red
→ PETG White, letters stay PETG Black.

## The fix (bridge only, no dashboard change)

1. **Contract field `filament_override` defined in both
   contract copies.** `{ position: { material, colour } }` on
   the farm job, positions 0-based in project order
   (CONTRACT.md §A table row + new §E.4a in the bridge copy
   and the dashboard copy; CONTRACT.json farm/jobs notes).
   The dashboard does NOT serve it yet — dashboard 0369 pins
   that Route B is not built there (no job-card picker, no
   plain-words display, no field in the job payload) — so it
   is deliberately NOT in CONTRACT.json `bridge_reads` /
   `dashboard_serves`: the contract checker requires a named
   model field to be served by rest_jobs, and adding the list
   entries before the dashboard serves the field would FAIL
   the check. Promotion to a named FarmJob property + the
   list entries is the mechanical follow-up when the
   dashboard UI lands.
2. **The bridge reads the override via extension data and
   applies it at send time, in memory only.**
   `FarmJob.FilamentOverrides` parses the field from
   `ExtensionData` (the G10 precedent); `AutoRemap.
   ParseOverrides` accepts the contract object form plus a
   `color` inner-key alias and skips malformed entries,
   never guessing. `FarmPoller.TryAutoRemap` applies it after
   the plate read and the single-filament fallback, so the
   override wins over the file's declaration and the
   fallback; `AutoRemap.ApplyOverrides` replaces the
   overridden USED positions in the in-memory filament list
   and `AutoRemap.Remap` then runs its normal tiered
   matching (exact shade first, same colour name second,
   claimed tray wins within a tier, multi-AMS fallback).
   The file is never rewritten — the plate bytes are
   byte-identical after an override run — and the override
   never applies to another job.
3. **Holds name the override.** `RemapResult` carries a new
   `FailedPosition` (the used position that failed, null on
   success). When the failing position carries an override,
   the hold says so plainly: "filament position 0 — your
   colour override says PETG White (file says PETG Red) —
   has no live AMS tray holding it. Load PETG White or
   change the override; job left queued" — same
   `auto-remap-missing` hold key and behaviour as today.
   A present-but-unparseable override logs a warning and the
   job proceeds on the file's filaments, never a guessed
   tray. The remap note carries the override in plain words
   ("colour override: position 0 file PETG Red → PETG White
   (your override)") and rides the started reason.

No behaviour change for a job with no override (today's
matching, unchanged — the full auto-remap suite still passes
85/0). Bambu only: the override runs inside the Bambu
auto-remap step, so a non-Bambu job's override is inert.

## Files changed

- `src/C3DBridge/Program.cs` — version only:
  `2026.1206.1802-filament-override`.
- `src/C3DBridge/AutoRemap.cs` — `FilamentOverride` record,
  `ParseOverrides` (contract wire shape), `ApplyOverrides`
  (in-memory-only application + plain-words note),
  `RemapResult.FailedPosition` (set at all three failure
  returns).
- `src/C3DBridge/Models.cs` — `FarmJob.FilamentOverrides`
  + `HasFilamentOverrideField` (JsonIgnore computed
  properties reading extension data; NOT named model fields,
  by design — see (1) above).
- `src/C3DBridge/FarmPoller.cs` — `TryAutoRemap` applies
  the override after the single-filament fallback, names
  the override in the hold reason via `FailedPosition`,
  and prepends the override note to the remap note.
- `CONTRACT.md` — `filament_override` row in the §A farm
  jobs table + new §E.4a Route B section + §E.4 pointer
  update. (This commit also carries the 0369 contract
  additions — `expected_filaments` §E.1 row + §E.4 — which
  were sitting uncommitted in the working tree from the
  0369 dashboard build; they mirror the dashboard copy,
  which already has them. The 1801 commit did not include
  them.)
- `SPEC-2026.1206.1802-filament-override.md` — this build's
  spec (new).
- `CHANGES-2026.1206.1802-filament-override.md` — this file.
- Dashboard copy: `build/CONTRACT.md` (§A row + §E.4a,
  mirrored) and `build/CONTRACT.json` (farm/jobs notes
  definition) — shared contract copies, not the dashboard
  tree; no dashboard plugin code was modified from this
  build.

## Verification

- Bridge build: 0 warnings, 0 errors (Release).
- New harness `harness/filament-override-harness/`:
  **33 passed, 0 failed.** Pins: override mapping sends the
  position to the override's tray; no override = today's
  matching; override with no live tray = hold naming the
  missing colour as the override; override never stored on
  the file / never applied to another job; wire-shape JSON
  deserialization; malformed override proceeds on the file's
  filaments.
- Full regression suite (root `harness/`, 26 harnesses, live
  1802 tree): **1743 passed, 11 failed** (g1-cache's 20
  passes counted before its pre-existing crash;
  bed-clear-recheck contributes 0 — it cannot build). Every
  one of the 11 failures is pre-existing and stash-verified
  against the 1801 baseline (identical failure names) or
  structural (a harness pointing at a frozen old-tree DLL
  that can never report the new version):
  - `filament-override-harness`: 33/0 (new, this build).
  - Clean: printer-controls 224/0, mqtt-recovery 98/0,
    slice-quantity 136/0, slice-service 129/0, thermal 44/0,
    watchdog 10/0, updater-install-location 38/0,
    ftps-retry 46/0, ams-material 38/0, auto-remap 85/0,
    farm-firmware 22/0, g4-hms-descriptions 39/0,
    g7-discovery 27/0 (+4 skipped),
    live-color-reslice 90/0, manual-filament-sync 27/0,
    wake-recovery 49/0, serial-camera-fix 42/0.
  - `plate-harness` 163/1: D14 (filament_map=2 on X2D with
    verified aux feed) fails identically on 1801 —
    pre-existing, untouched by this build.
  - `gate-toggles-harness` 74/4: 2 aux-rule + 2
    wake-while-printing checks fail identically on 1801 —
    pre-existing.
  - `install-slicers-harness` 116/3: all three are stale
    pins against the frozen 1790 DLL it references
    (Program.Version, CONTRACT.json
    bridge_version_audited 1790, dashboard_version_audited
    0326) — structural.
  - `gcode-tool-remap-harness` 74/1, `optimizations-harness`
    49/1, `two-filament-slice-harness` 70/1: version-string
    check against a frozen old-tree DLL (1772 / 1773 /
    1788) — structural.
  - `bed-clear-recheck-harness`: cannot build — its HintPath
    points at the frozen 1794 tree whose DLL is not on disk
    (MSB3245) — pre-existing structural break, 0 checks ran.
    (A stale Dec 4 DLL sits in its bin/ folder and reports
    92/0 when run directly; that result was discarded — it
    is not the live tree.)
  - `g1-cache-reprint-harness`: 20 passes, then crashes with
    TargetParameterCountException in section 5 — its
    reflection call to `ListAsync` uses the pre-1790
    argument count (the 1790 ListAsync change added a
    parameter). Identical crash on 1801 — pre-existing.
  - Note on the runner totals: the first suite run showed
    several "NO FOOTER" harnesses — runner artifacts, not
    failures: thermal takes the DLL path as an argument,
    slice-quantity / slice-service must run from the repo
    root (fixture paths), and ftps-retry / g4 / g7 /
    mqtt-recovery / printer-controls /
    updater-install-location / wake-recovery print their
    totals in a non-standard footer. Each was re-run the
    documented way and the counts above are from their real
    footers.
- Contract check (`build/tools/check-contract.py`, live
  bridge tree + live dashboard 0371 tree, also vs 0369):
  **32 passed, 0 failed — PASS.** Note: the checker's
  default dashboard path is stale (0163); the runs used
  `--dashboard-src` pointing at the 0371 (and 0369) trees
  explicitly.
- No .ps1 added or changed; every .ps1 in the repo is pure
  ASCII, no BOM.

## Baseline note (pre-existing, not this build)

- The 11 regression failures above reproduce identically on
  the 1801 baseline (stash-verified Dec 6; the baseline runs
  showed the same failure names, plus one extra version-pin
  failure each in gate-toggles, plate, and g1 — the pins in
  the working tree already said 1802 while the DLL was
  1801, exactly the pin-delta pattern the 1801 report
  documents).
- The root `harness/` version-string assertions were updated
  to this version for this run, per the per-build convention
  — harness files are never committed. The frozen-DLL
  harnesses' pins were NOT touched (they can never pass
  against their frozen trees).

## Ship

- Commit + push to GitHub `main` (tracked source + this
  CHANGES doc + SPEC only; never zips, version-tree dirs,
  publish-*/src-*/staging-* scratch, harness/, bin/, obj/).
  Push verified by fetching the raw Program.cs and reading
  its Version — the exact check the updater does.
- Zip: `C3DBridge-2026.1206.1802-filament-override-source.zip`, 3,905,362 B,
  SHA-256 726f46dd92607ca1c934597446b9c32fe61a6f07331a26b50f8d884c3dadadff
  (191 files: top folder + src/C3DBridge + CONTRACT.md + Install/Restart/
  Watch .ps1 + CHANGES + SPEC + the 26 harnesses run for this build, no
  bin/obj; extracted copy diffs byte-identical to src/ + CONTRACT.md).
- Drive: "source code 3d" (1eI61RraAXf_f-aCm6trOwDWk45c8GVot),
  file ID 1kuVvoOqAJR3GLr1K1jFUOZWb56MCVJDm. SHA-256-verified by
  downloading the copy back (3,905,362 B, same SHA-256).
- **NO DEPLOY.** Bridge installs go via GitHub Get updates
  only; Marlena deploys herself. No Action1 install, no
  bridge restart on the shop PC.

## Dashboard side owed (not this build)

- The dashboard does NOT send `filament_override` yet:
  no job-card picker, no plain-words display ("Position 1:
  file says PETG Red → printing PETG White (your
  override)"), no field in the farm-jobs payload.
  Dashboard 0369 pins that Route B is not built there
  (harness check 33p). Until that dashboard build lands
  and serves the field, no live job carries an override
  and this bridge build behaves exactly like 1801.
- When it lands: promote `filament_override` to a named
  FarmJob property + CONTRACT.json `bridge_reads` /
  `dashboard_serves` entries (mechanical; no behaviour
  change).

## Live checks owed after she deploys via Get updates

- Set an override on a queued job (dashboard UI, once
  built) and confirm the job sends to the override's tray
  with the plain-words note in the started reason — the
  alphabet job (red → PETG White, letters stay PETG Black)
  is the first use.
- Confirm an override with no live tray holds naming the
  missing colour as the override, and the job stays queued.
- Confirm a job with no override behaves exactly as today.
- FTPS /cache listing still fails SEC_E_INVALID_TOKEN on
  both Bambus (known live flag, out of scope); the bridge
  keeps its last good list.
