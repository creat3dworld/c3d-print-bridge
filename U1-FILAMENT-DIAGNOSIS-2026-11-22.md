# U1 live filament read — diagnosis (code audit only)

Date: 2026-11-22. Auditor: code read only — no live printer contact, no deploys, no changes.
Bridge audited: `~/workspace/bridge-machine-update/src/C3DBridge/` (live 2026.1122.1760-heater-real-state).
Dashboard audited: `~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/build/c3d-shipping-dashboard-2026.1122.0258-heater-real-state/` (live 2026.1122.0258-heater-real-state).
Contract: `~/workspace/bridge-machine-update/CONTRACT.md` (+ `~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/build/CONTRACT.json`).

## Verdict

**The bridge IS reading the U1's filament and IS sending it on every status push. The break is dashboard-side: the two live display paths gate on `ams.known`, and the bridge (by design, on both brands) sets `known=false` whenever more than one slot is populated. The U1 always has 4 populated slots, so `known` is false on every push, and the dashboard renders "Not reported" — even though the same push carries all four slots, which the dashboard stores and renders in the "U1 toolheads" line. The fix belongs in the dashboard only; the bridge's `known` semantics must not change.**

## 1. The wire, end to end (verified in code)

| Hop | File : line | What happens |
|---|---|---|
| U1 read | `Printers/SnapmakerAdapter.cs:381` `GetStatusAsync` | Every status poll calls `QueryFilamentAsync(ct)` and puts the result in `PrinterStatus.Ams` (`:448`). |
| Moonraker query | `Printers/SnapmakerAdapter.cs:564` `QueryFilamentAsync` | One combined GET `/printer/objects/query?print_task_config&filament_detect`, 60 s cache. Only logs on a cross-check disagreement (`:589`) — see §4. |
| Parse | `Printers/SnapmakerAdapter.cs:622` `ParseU1Filament` | Per index 0–3: material = `filament_type[i]` + sub-type, color = `filament_color_rgba[i]` → bare 6-hex, presence = `filament_exist[i]`. Slot ids are the touchscreen numbers `"1"`–`"4"`. |
| Multi-slot branch | `Printers/SnapmakerAdapter.cs:700–705` | 0 slots → `Known=false`, no slots. 1 slot → `Known=true`, `Material`/`Color` set, `Slots=[1]`. **>1 slot → `Known=false`, `Material=""`, `Color=""`, `Slots=[all populated slots]`**, Detail: "No single loaded filament can be picked, so AMS is reported as unknown rather than guessed." |
| Push projection | `DashboardClient.cs:370` `PushStatusAsync`, `ams` object ~`:415–470` | Sends `ams = { known, material, color, detail, slots: [{slot, material, color}], dry_status, dry_state, …, observed_unix }`. Matches `CONTRACT.json` `ams_fields` / `ams_slot_fields` exactly (`POST /wp-json/c3d-shipping/v1/bridge/status`). |
| Dashboard receipt | `includes/class-c3d-bridge.php:390–408` | `ams_slots` normalized via `C3D_Watchtower::normalize_ams_slot` (hex→name via the dashboard table, `class-c3d-watchtower.php:1069–1100`); `ams_known = !empty($ams_in['known'])` (`:573`); `ams_material`/`ams_color` stored (`:580–581`); `ams_slots` stored (`:583`). Stored on the live row. |
| Dashboard render input | `includes/class-c3d-farm.php:1507–1531` `farm_printers()` | `$tele` passes `ams_known`, `ams_material`, `ams_color`, `ams_detail`, `ams_slots` through to the card row. |
| Stored record ("U1 toolheads") | `includes/class-c3d-farm.php:12101–12124` | Reads `$p['ams_slots']` directly with **no `ams_known` gate** — this is why it shows all four slots live while the other two lines say "Not reported". Same push, same stored row, different gate. |

What the live U1 push therefore carries on every poll: `known=false`, `material=""`, `color=""`, `slots=[{slot:"1", material:"PLA Matte", color:"1E88E5"}, {slot:"2", material:"PLA", color:"000000"}, {slot:"3", material:"PLA SnapSpeed", color:"E72F1D"}, {slot:"4", material:"PLA SnapSpeed", color:"E2DEDB"}]`. (Material/color strings per `ParseU1Filament`; the dashboard's hex table names them Blue/Black/Red/White — `class-c3d-watchtower.php:1053–1056` — which is why the toolheads line shows named colors.)

## 2. The exact break — two `ams_known` gates in the dashboard

**Break 1 — "Live AMS report" line.**
`includes/class-c3d-farm.php:12634` `live_gate_state()`:

```php
$ams_txt = 'Not reported';
if ( ! empty( $printer['ams_known'] ) ) {
    // … renders $printer['ams_slots'] or ams_material/ams_color …
}
```

With `ams_known=false`, the function returns `'Not reported'` without ever looking at `ams_slots` — even though the slots are present on the same row. This function feeds both the card "Live gates" line (`:11534`) and the details "Live AMS report" line (`:12100`).

**Break 2 — "Loaded filament" line.**
`includes/class-c3d-farm.php:1521–1531` in `farm_printers()`:

```php
if ( ! empty( $lp['ams_known'] ) ) {
    if ( isset( $lp['ams_material'] ) … ) $p['material'] = $lp['ams_material'];
    if ( isset( $lp['ams_color'] ) … )    $p['color']    = $lp['ams_color'];
}
```

The live material/color override applies only when `ams_known` is true. With `known=false`, `$p['material']`/`$p['color']` stay at the manual-registry values (empty for the U1 — it has no manual record), so the details render (`:12099`) prints "Loaded filament: Not reported".

**Root cause — a semantic mismatch, not a missing field.** The bridge uses `known` to mean *"exactly one filament can be named as the single loaded filament"* (`Models.cs:936` doc: "Known=false means the printer did not report usable AMS data" — that doc sentence is itself wrong for the multi-slot case: the printer DID report usable data, just not a single filament). The dashboard reads `known` as *"the printer reported usable AMS data at all"*. On a 4-toolhead machine, 4 populated slots is the normal, fully-known state — there is no single loaded filament to name, and `Known=false` is the correct wire value for that. The Bambu side has the identical rule (`Printers/BambuAdapter.cs:645–646`: `trays.Count > 1` → `Known=false`, slots still sent), so the X2D (4 populated trays) and P2S (3 populated trays) hit the same two gates; their cards only look different if a manual-registry material/color stands in.

**Why the job-level gate works anyway:** `ams_tray_verdict_for_job()` (`class-c3d-farm.php:2874`) reads `ams_slots` directly with no `ams_known` gate — that is why the mount job's Held reason correctly reads as a genuine mismatch (PLA in all slots vs PETG White needed). The live display is the only consumer that gates on `known`.

## 3. Why the 1759 bridge log had zero `print_task_config` / `slot` / `tray` / `color` lines

Not a break. The filament path has exactly one `Program.Log` call — the cross-check disagreement log (`SnapmakerAdapter.cs:589`), which fires only when `filament_detect` carries real tag data that disagrees with `print_task_config`. On this U1 `filament_detect` returns blank NONE placeholders, so there is never a disagreement and never a log line. A successful read is silent by design. Zero matching lines is consistent with the read running fine on every poll (60 s cache inside `QueryFilamentAsync`).

## 4. Why the Bambu `dry_status` path works (control case)

The heater card reads `ams_dry_state` / `ams_dry_status` straight off the live row with no `ams_known` gate (`includes/class-c3d-watchtower.php:635–642`). The dry fields ride in the same `ams` object on the same push, so they flow while the filament display — the only consumer gated on `known` — stays dark. This confirms the push itself is flowing and the break is confined to the two gates in §2.

## 5. Side question — "Live gates: AMS: Not reported | Bed: Not reported" on all three cards

By design, not a bug. `live_gate_state()` (`class-c3d-farm.php:12634`) hardcodes:

```php
'bed' => 'Not reported — the bridge reports bed-vacant per queued job (safety report), not per printer',
```

Bed state lives per **job** (`bed_confirmed` / safety report on the job record), never per printer, so the card-level Bed entry is always "Not reported" on every printer — including the U1 whose mount job has bed CONFIRMED at job level. The two stores are different by design: card line = per-printer live row; job bed pill = per-job safety record. No fix needed; only the AMS half of that line is broken (§2, Break 1).

## 6. Secondary bug — "U1 toolheads" slot numbers are off by one

`includes/class-c3d-farm.php:12120`:

```php
$slot_bits[] = 'Slot ' . ( $idx + 1 ) . ' (T' . $idx . '): ' . …
```

The bridge sends 1-based touchscreen slot ids (`"1"`–`"4"`, `ParseU1Filament` `:663` — `Slot = (i + 1).ToString()`), but this render treats the id as a 0-based toolhead index and adds 1. Live display "Slot 2 (T1) … Slot 5 (T4)" is the fingerprint: the real slots are 1–4 (T0–T3). Fix in the same line: `'Slot ' . $idx . ' (T' . ( $idx - 1 ) . ')'`. Dashboard-only, one line. (The job gate is unaffected — `ams_tray_verdict_for_job` uses the raw slot id only as a label.)

## 7. Minimal fix — dashboard only

No bridge change. Do **not** "fix" this by making the bridge return `Known=true` for multi-slot U1 reads: there is no single material/color to put in the scalar fields, and every single-filament consumer (`farm_printers()` override, `ams_material` matching at `class-c3d-farm.php:2585`, dry-tray resolution) assumes `Known=true` means one pickable filament. The wire semantics are correct; the readers are wrong.

In the 0258 tree (next build), `includes/class-c3d-farm.php`:

1. **`live_gate_state()` (`:12634`) — primary fix.** Render `ams_slots` whenever they are non-empty, regardless of `ams_known`. Keep `ams_known` as the gate only for the single-material fallback (`ams_material`/`ams_color`) and for the `ams_detail` fallback. Suggested shape: build `$bits` from `ams_slots` first; if empty and `ams_known` is true, fall back to the single material/color; if still empty, fall back to `ams_detail` / "Reported, no filament detail"; only when there are no slots AND `ams_known` is false, return "Not reported". This also fixes the same line on the Bambu cards (their multi-tray slots will render instead of "Not reported").
2. **"Loaded filament" line (`:12099` + `farm_printers()` `:1521`) — display decision.** A 4-toolhead machine has no single loaded filament, so the honest rendering is either (a) leave the line as-is ("Not reported" for the scalar) now that the "Live AMS report" line directly below it shows the slots, or (b) make the line fall back to the slot summary when no single material exists. Option (a) is the smaller change and avoids inventing a scalar; option (b) matches what the owner asked for ("List what color skus…" / live filament visible). Either way, do not populate `$p['material']`/`$p['color']` from a multi-slot push — those fields mean "the single loaded filament" everywhere else they are read.
3. **Slot off-by-one (`:12120`)** — `'Slot ' . $idx . ' (T' . ( $idx - 1 ) . ')'`, same build.
4. **Contract clarification (doc-only, same build):** `CONTRACT.md` §D.2 `ams` row + §F.3 — state explicitly that `known=true` means "exactly one filament can be named as the single loaded filament" and that `slots[]` is authoritative regardless of `known` (a multi-slot machine reports `known=false` with a full `slots` list). The `check-contract.py` status-projection check already passes on these names (`ams_fields` / `ams_slot_fields` in `CONTRACT.json` match the push projection exactly); no wire change is needed, so the check needs no update — only the prose definition of `known`.

## 8. Verification after the fix (no live contact in this audit)

- Farm tab, U1 card: "Live AMS report" lists all four slots (Slot 1 T0 PLA Matte Blue; Slot 2 T1 PLA Black; Slot 3 T2 PLA SnapSpeed Red; Slot 4 T3 PLA SnapSpeed White) instead of "Not reported"; "Live gates" AMS line shows the same.
- Bambu cards: "Live AMS report" likewise lists their populated trays instead of "Not reported" (same gate fix; no bridge change needed).
- Mount job still Held on the genuine AMS mismatch (job gate untouched; re-check the Held reason text is unchanged).
- `php -l` on the changed file + harness + contract check before any deploy, per the usual pipeline.

## Files read (no modifications made)

- Bridge: `src/C3DBridge/Printers/SnapmakerAdapter.cs` (GetStatusAsync :381, QueryFilamentAsync :564, ParseU1Filament :622, multi-slot :700–705), `src/C3DBridge/Printers/BambuAdapter.cs` (ParseAms :575, multi-tray :643–648), `src/C3DBridge/DashboardClient.cs` (PushStatusAsync :370, `ams` projection), `src/C3DBridge/Models.cs` (AmsState :936, AmsSlot :~1000).
- Dashboard (0258 tree): `includes/class-c3d-bridge.php` (heartbeat :390–408, :573–583, :690–696; `reported_printers()` :2811), `includes/class-c3d-farm.php` (farm_printers :1400–1570, Live gates :11534, details :12098–12124, live_gate_state :12634, ams_tray_verdict_for_job :2874), `includes/class-c3d-watchtower.php` (color_name_for_hex :1069, normalize_ams_slot :1100, hex table :1053–1056, heater dry read :635–642).
- Contract: `CONTRACT.md` §D.2 line 202 (`ams` object), §339 (U1 filament read); `CONTRACT.json` `ams_fields` / `ams_slot_fields` under `POST /wp-json/c3d-shipping/v1/bridge/status`; `build/tools/check-contract.py` status-projection check (:545–547).
