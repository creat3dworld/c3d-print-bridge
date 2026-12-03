# 2026.1202.1786-manual-filament-sync — Changes (bridge)

**Base:** live 2026.1202.1785-fleet-hub-parity (deployed Dec 3, 2026).
**Scope:** manual-filament sync, bridge half (dashboard 2026.1202.0324-manual-filament-sync is the other half). Marlena swapped the X2D AMS slot
A1 from black PLA to a generic red PLA spool (no RFID) on Dec 3, 2026.

## What was wrong

`set_filament` refused any tray the printer did not report live ("not
reported live"). For a generic spool just swapped in, the printer may
report nothing for that slot (no type, no color, no RFID), so the
dashboard could not push the correction — even though the printer's AMS
unit is right there and reachable.

## What changed

- `Models.cs` — `AmsState` gains internal-only `UnitIds`: the live
  `ams.ams[]` unit ids in the push, in array order. `[JsonIgnore]` — the
  status push does NOT send it, so the wire contract is unchanged
  (`ams.slots[]` slot/material/color/tag_uid exactly as before).
- `Printers/BambuAdapter.cs` — `ParseAms` collects the unit ids
  (via the existing `AmsUnitId`) on all three return paths, including
  units whose trays report nothing. The read path is otherwise untouched:
  a tray with neither type nor color is still dropped from `Slots`.
- `Printers/BambuAdapter.cs` — new `ResolveSetFilamentTray(live, tray)`
  (pure, no MQTT, harness-pinned): a reported tray resolves from its own
  slot (ams_id + live tag_uid, exactly as before); an unreported tray on
  a live printer resolves its ams_id from the live AMS units (tray 0–3 =
  first unit, 4–7 = second); it refuses when the printer is offline or
  no live AMS unit covers the tray — never a guessed ams_id.
- `FarmPoller.cs` — the `set_filament` branch uses the resolver instead
  of refusing every unreported tray. The refusal wording distinguishes
  offline ("printer may be offline") from live-but-no-unit.
- `Program.cs` — version 2026.1202.1786-manual-filament-sync.
- `CONTRACT.md` (bridge copy) synced to the canonical dashboard copy —
  wording only ("READ since 0322" for fields the dashboard now reads);
  no wire change in this build.

## What did NOT change

- The read path, the RFID refusal (`SetFilamentAsync` still refuses a
  live non-zero `tag_uid`, fed from the resolved tray), the material
  whitelist (PLA/PLA-CF/PETG/ABS/ASA/PC/PA/PA-CF; TPU refused), the
  hex-only color rule, or the `ams_filament_setting` MQTT shape.
  An RFID spool always reports a type and a color, so it is never an
  unreported tray; the null tag on the unreported-tray path is not a
  bypass.

## Verification

- New harness `harness/manual-filament-sync-harness`: 27/27 — ParseAms
  unit-id capture (unreported A1, empty unit, two units, tagged tray);
  resolver (reported / unreported-live / offline / no-unit / two units);
  RFID/whitelist/hex refusals before any MQTT; `UnitIds` absent from
  serialized `AmsState`; `Program.Version`.
- `dotnet build` 0 warnings / 0 errors; contract check 32/32 vs the
  0324 dashboard tree and the live bridge tree; duplicate-definition
  scan clean for the new names (defined once each); placeholder scan
  clean.
- NOT verified here (needs the live printer after deploy): the MQTT
  `ams_filament_setting` send for an unreported tray — first-use
  verification on the shop PC, like every other control's first use.
  Deploy steps: back up bridge.log + failed-slices first (deploy
  truncates them); download the zip from Drive "source code 3d" in Edge
  on 3d1PC and verify size + SHA-256 on the PC; stop via schtasks /End,
  confirm ZERO C3DBridge processes, install in-process with -InstallDir
  'D:\C3D-Tools\Bridge' -SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1202.1786-manual-filament-sync';
  restart only via schtasks /End + /Run as Admin; verify the log line
  "[machine-config] This bridge is 2026.1202.1786-manual-filament-sync"
  and the self-test.

## Staging

- Source zip uploaded to Drive folder "source code 3d"; dashboard build
  README top entry added (local + Drive copy). STAGED, not deployed.
