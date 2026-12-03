# U1 nozzle size — DETECT PER TOOLHEAD, do not hardcode (corrected Nov 23)

Date: Nov 23, 2026 (Marlena, voice call, ~06:30 EST).
Correction: nozzle size is PER TOOLHEAD, not one printer-wide value.
**Supersedes the earlier "0.4mm is the U1's fixed nozzle size" note.**

## Ground truth (Marlena, Nov 23)

- Slot 1 / T0 (`extruder`): **0.2mm** nozzle
- Slots 2–4 / T1–T3 (`extruder1`–`extruder3`): **0.4mm** nozzles
- The touchscreen's "nozzle 0.4" in the Nov 22 19:44 photo was the ACTIVE toolhead's size, not all four.

These values are the check values to verify detection against — NOT constants to hardcode.

## Current state (code-verified Nov 23)

- `SnapmakerAdapter.cs` already has `QueryNozzleDiametersAsync` (lines ~438–504): GET `/printer/objects/query?configfile`, section-name scan for `extruder`/`extruder1`/`extruder2`/`extruder3`, reads `nozzle_diameter` per section, returns a per-toolhead map (`Dictionary<string, double>`, keys "0"–"3"), 10-minute cache, empty map on any failure/missing/non-numeric value — never an invented diameter. The shape is already per-toolhead; it just found nothing on this U1 ("Moonraker exposes no verified nozzle diameters" per its comment and the research doc).
- No U1 probe files exist in this VM workspace (they live on 3d1PC at `D:\C3D-Tools\u1-filament-probe-2026-11-22\` and in Drive "source code 3d") — the bridge builder must check them for a nozzle source before writing probe steps.

## Part 2 scope (bridge build)

Find the REAL Moonraker source for EACH U1 toolhead's nozzle diameter. Candidate objects to probe (same Action1 read-only probe route as the chamber-temp and fan-name probes): `print_task_config`, `toolhead`, `extruder`, `extruder1–3`, `configfile`. Wire the bridge to read it on status poll (per-toolhead map) and have the dashboard display the nozzle size PER SLOT/TOOLHEAD. Do not guess the source. Do not hardcode 0.2/0.4.

## Exact probe steps (for the parent / Action1 run on 3d1PC)

Read-only GETs against http://10.0.0.231:7125, save each response to `D:\C3D-Tools\u1-nozzle-probe-2026-11-23\`:
1. `GET /printer/objects/list` — which objects exist (extruder, extruder1–3, toolhead, print_task_config, configfile)?
2. `GET /printer/objects/query?configfile` — dump `configfile.config` keys; look for any `extruder*` section and any `nozzle_diameter` value, PER section.
3. `GET /printer/objects/query?extruder&extruder1&extruder2&extruder3&toolhead&print_task_config` — check every returned object for a `nozzle_diameter` (or equivalent) field, per toolhead.
4. Compare whatever is found against ground truth **T0 0.2mm, T1–T3 0.4mm**. If nothing carries a diameter, report that — the bridge keeps reporting "unknown" per toolhead rather than inventing values.
