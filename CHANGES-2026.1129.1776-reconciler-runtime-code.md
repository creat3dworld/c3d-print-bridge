# CHANGES — Bridge 2026.1129.1776-reconciler-runtime-code

## Why this build

Bridge 1775 is deployed and healthy on 3d1PC (PID 24344, /health
200, slice service running, live slices verified with thumbnails) —
but its §F.4 acceptance checks (c)/(d) failed: the P2S moved flag
never appeared, because the IP reconciler cannot verify the P2S at
its new address 10.0.0.127.

Root cause, confirmed from the 1775 source on 3d1PC:
`IpReconciler` requires the printer's Serial + AccessCode in the
LOCAL bridge-config.json entry to verify a LAN candidate by serial.
The P2S entry's `access_code` is null. The bridge DOES fetch the
dashboard-stored LAN access code at startup via a per-serial
dashboard endpoint and keeps it in memory for MQTT — the source
states it "is never written to a local config file" — but the
reconciler only reads the local config, so it logs "Cannot match
'10.0.0.125' by serial yet: no serial/access code is configured
for it. Not guessing." The dashboard never shows the code in
readable form, so no config edit can supply it. The P2S serial IS
in the config (the bridge used it to fetch the code at 14:15); only
the access-code value is missing locally.

This build is the one-line-concept fix: the reconciler uses the
bridge's RUNTIME-ADOPTED code (the one already held in memory for
MQTT) when verifying a candidate by serial, with the local config
value as fallback. Nothing else changes.

## What changed (IpReconciler.cs only, plus the version string)

- New `IpReconciler.EffectiveAccessCode(adapter, cfg)` — the
  effective LAN access code for a printer: a `BambuAdapter`'s
  `CurrentAccessCode` first (that property already IS the
  effective code — the config value until adoption, the adopted
  dashboard value after, since the dashboard is the authority
  and its code wins over a local one, 2026.1112.2143), falling
  back to the local config value when the adapter holds nothing.
  Non-Bambu adapters have no adopted code, so they read the
  config value exactly as before.
- Three call sites now resolve through it, all in
  `IpReconciler.cs`:
  - the offline reconciler's Bambu gate + `TryIdentifyAsync`
    call (`ReconcileAsync`);
  - the §F.4 proactive re-scan's Bambu gate
    (`RescanOnlineAsync`);
  - the production identity check (`VerifyAtAddressAsync`),
    which is what actually opens the MQTT session to verify
    the candidate.
- The "Not guessing." behaviour is unchanged: a candidate is
  only verified by a serial match; the access code is used
  solely to verify the matched candidate. A candidate with no
  serial match is still never claimed, and a printer with
  neither a config code nor an adopted code still logs the
  existing "Cannot match ... Not guessing." line (same wording).
- The acceptance case now works: serial `22E8AJ5C0900458`,
  recorded address `10.0.0.125`, live at `10.0.0.127`, local
  config `access_code` null, adopted code present in memory →
  the reconciler identifies the device at `.127` as the P2S
  and reports the move via the existing F.2 `printer-moved`
  fields (`old_ip` `10.0.0.125`, `new_ip` `10.0.0.127`,
  `serial` `22E8AJ5C0900458`, `evidence` `Bambu serial match
  (proactive re-scan)`).

## What did NOT change

- Slice service (plain sockets, port 8092, `X-C3D-Api-Key`
  auth), §F.4 re-scan cadence/throttle (10 minutes, online
  printers only), second-address fallback, MQTT handling, and
  all other 1775 behaviour are exactly as they are. No new
  wire names, no contract change. `Program.Version` bumped to
  `2026.1129.1776-reconciler-runtime-code` (the only other
  source change).
- `CONTRACT.md` untouched: the bridge copy is byte-identical
  to the dashboard canonical copy (verified by diff), and the
  contract check passes 30/30 against the 0308 dashboard tree
  with the 1776 source. Note the "Audited against" header
  still names dashboard 0305 + bridge 1775, because that is
  what the dashboard copy says — the bridge copy must match
  the dashboard copy exactly, so the header updates when the
  dashboard updates it.

## Verification (merged tree, `~/.dotnet/dotnet` 8.0.428)

- `dotnet build -c Release`: **0 warnings, 0 errors**.
- Slice-service harness (real SliceService on
  127.0.0.1:18092, stub slicer), run against the 1776 DLL via
  a 1776-pointing copy of the harness (temp dir, removed
  after the run — the shared harness still points at
  src-1775): **129 passed, 0 failed**.
- Rescan-fallback harness (`src-1776/regression-harnesses/
  rescan-fallback-harness/`): **56 passed, 0 failed** (the
  1775 40 + 16 new 1776 cases). New Section 5: adopted code
  with null config code → exact P2S move tuple queued, and
  the verify delegate sees the adopted code
  (`rescan-adopted-code-*`, 4 checks); adopted code + serial
  mismatch → no move (the code verifies identity, it never
  bypasses the serial check); null config code + no adopted
  code → verify never called, no move, the existing
  "Cannot re-scan ... Not guessing." line logged; config code
  present, no adoption → still works (1775 path); config code
  + adopted code → adopted wins (dashboard authority).
  Section 5f: `EffectiveAccessCode` pure cases (5).
- Regression harnesses (merged tree; version pins re-pointed
  from 1775 to this build): ams-material 38/38, ftps-retry
  17/17, gate-toggles 78/78, live-color-reslice 90/90,
  mqtt-recovery 98/98, plate 147 passed / 1 failed,
  printer-controls 194/194, slice-quantity 79/79,
  wake-recovery 41/41. **Total across all harnesses: 967
  passed, 1 failed.**
- The 1 failure is pre-existing, not a regression: plate H15c
  ("Snapmaker no URLs -> LastSnapshotError
  no_snapshot_source") fails identically on the pristine 1774
  tree (same as the 1775 report).

## Contract

- Contract check: `python3 build/tools/check-contract.py
  --dashboard-src <0308 tree> --bridge-src
  src-1776/C3DBridge` → **30 passed, 0 failed.**
- Zero new wire names in this build.

## Out of scope (unchanged)

- Plate PNGs: `BambuPlatePackager` still writes no plate PNGs
  — stays for a later build.
- No dashboard change needed: the 0308 dashboard already
  reads the `printer-moved` fields.
- No local bind proof attempted — the 3d1PC deploy settles
  the non-elevated bind question, and 1775 already proved
  the slice service binds and runs there.

## Deploy notes (for the parent's Action1 step)

- Standard bridge deploy: back up bridge.log + failed-slices
  folders FIRST (deploy wipes them); download the zip via the
  Drive web UI in Edge on 3d1PC; verify size + SHA-256 on the
  PC; stop via schtasks /End, confirm ZERO C3DBridge
  processes, install IN-PROCESS with `&` after process-scope
  ExecutionPolicy Bypass (never `powershell -File` — it
  silently ignores -SourceDir), always with `-InstallDir
  'D:\C3D-Tools\Bridge' -SourceDir
  'D:\C3D-Tools\Bridge-Update\1776'`; restart ONLY via
  schtasks /End + /Run; verify the version line
  `[machine-config] This bridge is
  2026.1129.1776-reconciler-runtime-code`.
- Post-deploy acceptance (must all pass): (1) slice service
  shows `running` and `GET http://127.0.0.1:8092/health`
  answers under the normal non-elevated task token; (2) the
  Farm tab shows the P2S moved flag with an Update address
  button (recorded 10.0.0.125 vs live 10.0.0.127) — this is
  the acceptance check that failed on 1775 and this build
  exists to fix; (3) SelfTest slice_service passes. Rollback
  is 1775 (still healthy on the PC).
