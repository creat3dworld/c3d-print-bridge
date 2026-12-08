# Naming Contract — Dashboard ↔ Bridge

**Canonical copy: this file** (`~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/build/CONTRACT.md`).
The bridge repo holds an exact copy (`~/workspace/bridge-machine-update/CONTRACT.md`); the dashboard copy rules, and the bridge copy must match it exactly at bridge build time. Machine-readable twin: `CONTRACT.json` beside this file. Check script: `tools/check-contract.py` (stdlib only).

**Audited against:** dashboard `2026.1203.0326-authorized-bridges` (staged tree) and bridge `2026.1203.1790-install-slicers` (Dec 3, 2026). Per-unit dryer fields (`dry_units`, `dry_ams_id`, `ams.slots[].ams_id`) audited against dashboard `2026.1204.0352-per-unit-dryer` and bridge `2026.1204.1797-per-unit-dryer` (Dec 4, 2026). §F.17 IP auto-fix is implemented in 0312/1780; §F.4 proactive re-scan, §F.12 second-address fallback, and the §E.5 plain-socket slice-service transport are implemented in 1775; §T.3 (script versions) is implemented on both sides in 0211/1753.

## The rule (Marlena, Nov 9, 2026)

**The dashboard owns all names. The bridge never invents a name.**

- Every field name, value word, file name, and folder name that crosses the wire is defined here, by the dashboard, first. The bridge uses only names on this list.
- A new name is defined by the dashboard in this contract first, then served, then read by the bridge. Never the other way round.
- The dashboard never renames a field without updating this contract and the bridge in the same change. The bridge never renames a field on its own.
- Extra fields are allowed: a side may send a field the other side ignores, and may serve a field the other side does not read — but only if the field is listed here as sent/ignored or served/unread. A field that is neither side's, or spelled differently on the two sides, is a bug, not a tolerance.
- Run `tools/check-contract.py` before any bridge or dashboard build ships. A FAIL blocks the ship.
- Why this exists: on Nov 9, 2026 the bridge invented `bed_check` while the dashboard used `bed_check_mode`, and the two builds would not have worked together. The audit that wrote this contract found a second live case of the same bug (printer-moved, §N) — proof the check is needed.

## How to read the tables

- **Bridge sends / dashboard reads** — the bridge's request body keys; the dashboard handler must read every key that is not listed as ignored.
- **Dashboard serves / bridge reads** — the dashboard's response keys; the bridge's model must find every key it reads.
- **Values** — the only allowed words for a field. Anything else is never sent, never read as valid.
- Keys are case-sensitive and spelled exactly as shown. `snake_case` everywhere on the wire, except the device-config blob (§K), which is camelCase for legacy reasons and must stay that way.

## A. Farm jobs — GET /wp-json/c3d-shipping/v1/farm/jobs

Dashboard serves (one object per job, envelope `{ jobs, dispatch }`); the bridge reads the subset marked ✓.

| Field | Bridge reads | Values / notes |
|---|---|---|
| job_id | ✓ | Dashboard job id, e.g. `farm_…` |
| title | ✓ | Free text |
| order_id | ✓ | Number |
| printer | ✓ | Printer name as the dashboard spells it |
| printer_ip | ✓ | |
| printer_type | ✓ | `bambu` / `snapmaker` / other brand word |
| material | ✓ | Free text, from the dashboard's material list |
| material_options | — | Served; bridge does not read |
| material_label | — | Served; bridge does not read |
| color | ✓ | Free text |
| qty | ✓ | Number, ≥ 1 |
| status | ✓ | `queued` / `pending_bridge_confirmation` / `printing` / `paused` / `done` / `failed` |
| bed_confirmed | ✓ | Boolean |
| ams_confirmed | ✓ | Boolean |
| safety_verdict | — | `ready` / `held`. Served for the record. The farm poller does NOT read it: the farm execution gate reads `bed_check` + `ams_confirmed` + `dispatch`. (The legacy `bridge/jobs` path always serves `held`; see §H.) With the `ams` gate toggle OFF (see `gate_toggles` below) the verdict reads `ready` for an unconfirmed job — the toggle, not a confirmation, is what passed it. |
| gate_toggles | ✓ | JSON object `{ ams, slice, printer_live, wake }`, each boolean (2026.1126.0287-gate-toggles + bridge 1770). `true` = gate enforced (ON), `false` = gate bypassed (debug OFF). All default `true`; a missing field or a missing key defaults `true` on the bridge. The dashboard stores the toggles (WP option `c3d_farm_gate_toggles`, Settings > Gates (debug)) and serves the current states with every job; the bridge skips the matching start-time check when a toggle is `false` and logs `gate bypassed by dashboard toggle: <gate>`. `ams` = AMS match (material + color must match a live slot). `slice` = sliced-file / plate resolution (job must have a resolved sliced file for the printer + run size). `printer_live` = printer live-reporting + idle. `wake` = wake attempt on a non-live printer (the 1768 feature) — served through only; the dashboard performs no wake itself and never treats it as a block. The bed gate is already removed (0279/1766) — no toggle. |
| bed_clear_recheck | ✓ | JSON object `{ waiting_minutes, idle_minutes, post_finish_minutes }`, each minutes (2026.1203.0324-bed-clear-recheck + bridge 1787). The bed-clear re-check cadence: how often the bridge re-checks a bed awaiting confirmation — while a job waits on the hold (default 5), while no job waits (default 60), and once 15 minutes after the last job's finished signal (default 15). Served with every job (same value on each, like `gate_toggles`); the bridge paces its FarmPoller re-checks from it and uses the same defaults when the field is absent. Settings live in WP options `c3d_bed_clear_recheck_waiting_minutes` / `_idle_minutes` / `_post_finish_minutes` (Settings > Bed-clear re-check); out-of-range values save as the defaults. |
| bed_check_mode | — | Stored audit trail, `printer` / `''`. Served; the bridge does not read it. The wire field is `bed_check`, not this one. |
| bed_delegated | — | Boolean, live computation. Served; the bridge does not read it. |
| bed_check | ✓ | `printer` / `''`. **The** bed-delegation wire field (0159). `printer` = the dashboard delegated the bed check to the printer's own start-time detection (Bambu only); anything else, including absent, means manual bed confirmation. |
| copies_done | — | Served; bridge does not read |
| plate | ✓ | Plate number as text |
| ams_slot | ✓ | Canonical write form `A<n>` (the dashboard writes it from a live-slot match via `ams_slot_a_form`); the bridge maps it with `SlotToToolIndex` (`A<n>` → n−1, `T<n>` → n, bare integer N → N−1 legacy). Unmappable stays unknown, never guessed |
| ams_slots | ✓ | One AMS tray per filament position, in position order, each in A-form `A<n>` (2026.1203.0326-multi-slot + bridge multi-tray dispatch). A single-filament job serves one entry, identical to its `ams_slot`; a multi-filament job serves one per position. The dashboard writes it from the operator's tray pickers (form `c3d_farm_ams_slots[]`) and from the per-position live-slot verdicts. The bridge reads it (FarmJob.AmsSlots) and dispatches one tray per filament position; when it is absent, empty, or all blank the bridge falls back to the single `ams_slot` (position 1), so a single-tray job still works. A position with no tray is `''`, never a guessed tray |
| ams_nozzle_map | ✓ | JSON object `{"0":1,"1":2}` — AMS unit id (string key) → nozzle (1 = main/left, 2 = aux/right) — for the job's printer (2026.1204.0353-aux-reach + bridge 1798). X2D default `{"0":1,"1":2}` (unit A feeds the main nozzle, unit B feeds the aux nozzle); `{}` when the printer has no map (non-X2D). The bridge reads it as a `Dictionary<int,int>` to tell which nozzle a tray feeds. The dashboard serves it from the printer registry (Edit printer form field, blank = default) or the X2D default; the map is per-printer data, never hardcoded — if a Filament Track Switch ever appears on the shop X2D the map changes there and the bridge follows. |
| filament_override | ✓ | JSON object `{ position: { material, colour } }` — per-filament-position colour override for THIS job only (2026.1206.0369-color-change Route B + bridge 2026.1206.1802-filament-override). Position keys are 0-based in project order; each entry is `{ material, colour }` (colour is a hex `#RRGGBB`, a colour name, or the literal string `any` — see §E.4a; the bridge also accepts `color` as the inner key). At send time the bridge replaces the file's declared filament for that position with the override's material+colour, in memory only, and maps it to a live AMS tray with the same tiered matching as auto-remap (shade-insensitive, by colour name) — the override wins over the file's declaration. If no live tray matches the override, the job holds naming the missing colour as the override (`auto-remap-missing` hold). Per-job only: never stored on the file, never applied to other jobs. No override on a job = today's behaviour, unchanged. **Served by the dashboard since 2026.1206.0372-route-b (job-card picker, plain-words display, `filament_override` in the farm-jobs payload; listed in CONTRACT.json `dashboard_serves`). Bridge 2026.1206.1803-queue-clearing promotes it to a named `FarmJob` property (read from that property, extension data kept as fallback) and lists it in CONTRACT.json `bridge_reads`.** |
| library_file_id | ✓ | e.g. `lib_…` |
| sliced_for | ✓ | Printer model the file was sliced for; `''` = not recorded, never guessed |
| sliced_for_models | — | Served; bridge does not read |
| sliced_for_target | — | Served; bridge does not read |
| file_sliced_for_other | — | Served; bridge does not read |
| file_sliced_models | — | Served; bridge does not read |
| plates | — | Served; bridge does not read |
| combo_group | — | Served; bridge does not read |
| combo_index | — | Served; bridge does not read |
| combo_total | — | Served; bridge does not read |
| file | — | Served; bridge does not read |
| file_name | ✓ | Dashboard's file name, used verbatim (§L) |
| file_url | ✓ | Dashboard file route; empty when the file is missing, never a broken URL |
| file_sha256 | ✓ | Lowercase hex; a mismatch discards the file, never prints it |
| source_url | ✓ | Dashboard-supplied download URL for the file, when the job carries no `file_url` (G10, bridge 2026.1202.1785-fleet-hub-parity). The bridge downloads from it and SHA-256-verifies against `source_sha256` exactly like a dashboard download before printing; the bridge's Bearer key is never sent to an external host. **Bridge reads via extension data (FarmJob.ExtensionData) in 1785. The dashboard half (serving it as a named field) landed in the stage-2 dashboard build 2026.1202.0322-fleet-hub-parity, with the CONTRACT.json entries; the bridge reads the field exactly as served, never a guess.** |
| source_sha256 | ✓ | Lowercase hex; the expected SHA-256 of the file at `source_url`. A job with a `source_url` but no `source_sha256` is HELD by the bridge, never printed unverified. Same extension-data note as `source_url`. |
| file_kind | ✓ | `sliced` = verified G-code, anything else (including `unsliced`) means do not start |
| file_missing | ✓ | Boolean |
| file_needs_slicing | ✓ | Boolean |
| bridge_confirmation | — | Served; bridge does not read |
| bridge_started | — | Served; bridge does not read |
| dispatch_age_seconds | — | Served; bridge does not read |
| dispatch_stale | — | Served; bridge does not read |
| dispatch_stale_reason | — | Served; bridge does not read |
| dispatch_payload | — | Served; bridge does not read |
| dispatch | ✓ | `start` / `pause` / `stop` / `fail` / `resume` / `''`. The bridge acts on `start`, `pause`, `stop`, `resume`; any other non-empty value is logged and left untouched. |
| failure_ignored | ✓ | Boolean (2026.1206.0378-failure-detection + bridge 2026.1206.1807-failure-detection). `true` when the operator ignored the failure warning for THIS print (job-card "Ignore this warning"); the bridge skips detection for that job entirely and never re-alerts it. `false` / absent = detection active. |
| failure_detection_auto_pause | ✓ | Boolean (2026.1206.0378-failure-detection + bridge 2026.1206.1807-failure-detection). Farm-wide value repeated on every job, like `gate_toggles`. `true` only when the owner enabled auto-pause; default `false`. The bridge pauses the printer on a confirmed detection ONLY when this is `true` — alerts-only until the owner enables it. A missing field defaults `false` on the bridge. |
| (envelope) jobs | ✓ | Array of the objects above |
| (envelope) dispatch | — | Map; the bridge reads the flattened per-job `dispatch`, not the map |

### A.1 Dashboard-stored auto-shift job fields (2026.1119.0218-auto-shift) — NOT wire fields

These live on the dashboard job record (WP option `c3d_farm_queue`) only. They are never served by `farm/jobs` and the bridge never reads or sends them — the dashboard owns the assignment, the bridge is pass-through. The contract checker ignores this subsection; it exists so the names are defined in exactly one place.

| Field | Values / notes |
|---|---|
| ams_hold_since | Unix timestamp (int) when the job FIRST became held on the AMS gate; `''`/0 when not held. Stamped by the live-slots auto-confirm and the safety report when they write an `AMS mismatch:` hold (never reset by restating the same hold); cleared whenever AMS confirms (live slots, safety report, or manual confirm) — loading the filament inside the grace window cancels the shift timer. The auto-shift evaluator also stamps it defensively when it finds an AMS-held job without one. |
| auto_shift_last | Object `{ from, from_ip, to, to_ip, reason, detail, at, at_unix, slots, slot, bed_via }` — the most recent shift. `reason` is the short human reason (e.g. `P2S has black PETG loaded`); `detail` is the full reason (`X2D AMS lacks black PETG; P2S has black PETG loaded`); `slots` is the new printer's normalized live slots at shift time (sorted `material\|color` pairs) — the flap guard compares against this. `bed_via` is `manual` (a bed confirmation already recorded for this job on the new printer) or `auto` (a fresh snapshot passed the auto bed compare). |
| auto_shift_history | Array of shift records, same shape as `auto_shift_last`, newest last, kept to the last 10. The job history also records one `auto_shifted` event per shift with the same reason. |
| auto_shift_checked | String naming the last no-candidate evaluation, e.g. `No printer qualified — P2S: no empty-bed reference set for P2S; U1: no live AMS report in this push.` Rewritten only when the text changes; never a history event. Empty when the job shifted or is inside its grace window. |
| bed_confirmed_printer_ip | IP of the printer a bed confirmation belongs to. Set by every bed-confirm writer (manual confirm, camera confirm, U1 two-stage confirm, auto bed check pass, and the auto-shift itself). A confirmation recorded for one printer never counts as the bed gate for another — the auto-shift candidate check requires this to equal the candidate's IP. |

Auto-shift settings (dashboard options, not wire): `c3d_farm_autoshift` (`'1'`/`'0'`, default `'0'` — the toggle, owner-only, in Settings) and `c3d_farm_autoshift_grace_minutes` (one of `0` / `5` / `15` / `30` / `60`, default `15`, read live at every evaluation). AMS provenance gains a fourth value: `auto_shift` (the job's AMS was confirmed by shifting to a printer whose live tray matched).

### A.2 Dashboard-stored auto-deduct fields (2026.1119.0219-resume-filament) — NOT wire fields

These live on the dashboard job record (WP option `c3d_farm_queue`) and in the WP option `c3d_filament_deductions` only. They are never served by `farm/jobs` and the bridge never reads or sends them — the bridge's only part is sending the file totals (§C.1); the deduct decision is dashboard-side. The contract checker ignores this subsection; it exists so the names are defined in exactly one place.

| Field | Values / notes |
|---|---|
| filament_deduct_g | Number (grams) deducted from a spool for this job, or `null` when nothing was deducted. The deducted grams are the job's stored `file_total_g` (slicer estimate, §C.1) — never `filament_used_g` (measured/admin-entered, cost math only). |
| filament_deduct_outcome | `deducted` / `ambiguous_color` / `no_match` / `material_mismatch` / `no_grams` / `stopped`. |
| filament_deduct_at | MySQL time string when the deduct decision ran. |
| c3d_filament_deductions | WP option: the deduct log, array of records newest last, capped at 200. One record per finished job: `{ at, at_unix, job_id, title, printer, material, color, grams, grams_basis, outcome, spool_index, spool_label, reason }`. `grams_basis` is `file_estimate` plus the file-total basis (`header` / `e_sum`) when known. This log IS the color-only record: an `ambiguous_color` entry records the job's material + color + grams with no spool, so color-only use is never lost and never attributed to a brand. |

**Matching rule (color-only honesty).** On a print completion, the dashboard looks up the job's color (normalized: lowercase, trimmed) across the tracker types (`c3d_filament_prices`): exactly ONE type with that color AND a material compatible with the job's material (normalized: one contains the other — `petg` in `crpetg`, `petg` in `petghf`) → `grams_used += file_total_g` on that type (added, never overwritten; a null `grams_used` starts at the deducted grams) and the outcome is `deducted`. A blank material on either side can never be verified, so it never matches — a spool is never deducted on an unverified material. More than one type with the color (e.g. Sunlu Black + Creality Black) → NO deduct to any brand, outcome `ambiguous_color`, color-only log entry. No type with the color → `no_match`. Material incompatible (e.g. a PLA job against a PETG-only color) → `material_mismatch`. No type with the color → `no_match`. Material incompatible (e.g. a PLA job against a PETG-only color) → `material_mismatch`. No `file_total_g` stored → `no_grams`, no deduct (manual entry stays the fallback). A `finished` report that arrives with a pending `stop` dispatch is a stop, not a completion → `stopped`, no file-total deduct (a stopped print did not use the full file total). A cancelled print never deducts. The deduct runs once per completion, before any infinite-item re-queue resets the job.

### A.3 Dashboard-stored fields (2026.1119.0220-camera-autoplay-auto-slice) — NOT wire fields

These live on the dashboard job record (WP option `c3d_farm_queue`) only. They are never served by `farm/jobs` and the bridge never reads or sends them. The contract checker ignores this subsection; it exists so the names are defined in exactly one place.

| Field | Values / notes |
|---|---|
| order_number | String — the human order number for this job (e.g. an eBay order id like `13-15439-94485`). Set at job creation from the order (`source_order_id` when no explicit number was passed) or later in the queue drawer. `''` when the job has no order — the queue then reads "Test job". Never int-cast (eBay/Facebook ids contain hyphens). |
| custom_fields | Object of label => value pairs (at most 10, labels ≤ 60 chars, values ≤ 200 chars) — free display data on a queue item. Never drives a gate, a start, or a purchase. |
| auto_shift_slice_requested | Object keyed by printer IP: `{ printer, printer_ip, library_file_id, plate, target_model, status, slice_job_id, reason, at, at_unix }` — the slice jobs auto-shift queued for this job. `status` is `queued` / `active` / `has_slice` / `failed` / `cancelled` / `error`. Cleared when the job shifts or is re-queued. |
| spool_low_warning | String — the nearly-empty spool warning from the last bed clear for this job (e.g. `Spool Sunlu Black PETG is nearly empty — 42.0 g left.`), or `''` when none. Cleared when the job is re-queued. |

**Auto-shift rule change (2026.1119.0220-camera-autoplay-auto-slice).** The type check is loosened for auto-shift ONLY: a candidate of a different printer type CAN qualify — the per-printer slice gate (§A, `assignment_file_check`) stays as the guard, so a Bambu job shifts to the U1 only when a U1 slice exists for that file + plate. AutoPrint's own assignment keeps its type rule (`autoprint_match`) — only auto-shift loosens it. **Auto-slice on shift:** when a printer passes every auto-shift gate EXCEPT the slice gate, the dashboard queues a slice job for that (library file, plate, printer model) pair through the existing `farm/slice-jobs` flow (`add_slice_job`, same presets/slicer as a manual slice); the next evaluation can shift once the slice lands. Dedup: an active slice job for the pair is never duplicated; a finished slice is never re-queued; a failed or cancelled slice is never re-queued automatically (the note names it); a refused queue (validation error, no bridge work) is re-attempted on the next push. A slice job never starts a print.

**Camera viewer (2026.1119.0220-camera-autoplay-auto-slice).** Dashboard-internal only — no new wire fields. Clicking a printer's snapshot opens the viewer and autoplays that printer's live camera feed: an http(s) MJPEG `feed_url` (§G) plays as a live stream; otherwise the viewer polls the latest stored snapshot (`bed_snapshot_for`, §G) every 5 s and swaps in a newer frame when one arrives, labelled "Live snapshots" with the frame's captured time — never "live video". A snapshot older than `BED_SNAPSHOT_FRESH_SECONDS` (600 s) is shown labelled as a stale snapshot with its captured time, never as live. The viewer never starts a print. AJAX actions (admin-ajax, nonce + `manage_options`): `c3d_farm_snapshot` (read-only poll) and `c3d_farm_request_snapshot` (records a `farm/camera-refresh` request, §G.2).

## B. Safety report — POST /wp-json/c3d-shipping/v1/farm/safety-report

Bridge sends; dashboard reads. Response: `{ ok, job_id, bed_confirmed, ams_confirmed }` (+ `bed_ignored` when a bed report was ignored for an already-active job).

| Field | Values / notes |
|---|---|
| job_id | Dashboard job id |
| ams_match | Boolean. `true` = proven AMS match, `false` = proven contradiction. The bridge sends only a proven verdict; an unprovable verdict sends nothing. |
| ams_trays | **Dashboard-accepted, bridge-never-sends yet (2026.1119.0217-backup-ams-fix).** Reported tray contents, each `{ slot, material, color }` (max 8). The dashboard checks them against the job itself with the live-slots rule; a matching tray confirms AMS with provenance `bridge_report`, a proven material contradiction holds the job, anything else leaves AMS untouched. When sent it wins over `ams_match`. |
| bed_vacant | **Dashboard-accepted, bridge-never-sends (by design).** The bridge cannot see the bed, so it never claims a bed is empty. The dashboard accepts it from no current sender; a future sender must follow the U1 two-stage rule. |

AMS provenance (dashboard-stored, not wire): `ams_confirmed_by` is `live_slots` (status-push live slots), `bridge_report` (safety report: `ams_match=true` or a matching `ams_trays` tray), `manual` (admin Confirm AMS match), or `auto_shift` (2026.1119.0218-auto-shift: the job shifted to a printer whose live tray matched). The AMS pill shows `confirmed (machine)` for the first two and for `auto_shift`, `confirmed (manual)` for `manual`.

## C. Farm job report — POST /wp-json/c3d-shipping/v1/farm/job-report

Bridge sends; dashboard reads. Response: `{ ok, job_id, status }` (+ `stale`, `bed_check_failed`, `control_ack`, `command` where applicable).

| Field | Values / notes |
|---|---|
| job_id | Dashboard job id |
| status | `started` / `paused` / `finished` / `failed` / `held` / `control_failed` / `file_parsed` |
| reason | Free text. A reason naming HMS 0300-8017 is a terminal bed failure, never a retry. |
| filament_used_g | Number (grams) or null |
| filament_used_g_basis | `moonraker_mm` / `''` (only with `finished` / `failed`, beside a bridge-sent `filament_used_g`). **Sent by the bridge build in 2026.1202.0319-watchtower-phase2** — see §C.2. |
| finished_unix | Unix seconds when the bridge observed the terminal state (only with `finished` / `failed`; null otherwise). **Sent by the bridge build in 2026.1202.0319-watchtower-phase2** — see §C.2. The dashboard stores it on the job record beside its own receipt time (`finished_received_unix`, §C.2) so finish-to-dashboard latency can be measured. |
| printed_from_cache | Boolean or null. Only with `started`: `true` when the start skipped the upload because the file was already in the printer's cache (same name + exact byte size — G1, bridge 2026.1202.1785-fleet-hub-parity). Null on every other report. **READ since 2026.1202.0322-fleet-hub-parity: stored on the job record on `started`; shown as "Printed from printer cache" / "Uploaded to printer".** |
| progress_percent | Number 0–100 or null. **Dashboard-read, bridge-does-not-send on farm job-report** (the bridge sends it only on the legacy `bridge/job-report`, where the dashboard ignores it). |
| control_ack | `pause` / `stop` / `fail` / `resume` (target state: `paused` / `done` / `failed` / `printing`). **Dashboard-read, bridge-does-not-send.** Absence means "not acknowledged". A `resume` ack is only meaningful when the job is already `printing` with a `resume` dispatch pending; a resumed print normally confirms via a fresh `started` report instead. |
| command | `pause` / `stop` / `fail` / `resume`. Required with `control_failed`. |
| hms_full_codes | Array of full 16-digit HMS codes, `XXXX-XXXX-XXXX-XXXX` (attr 8 hex + code 8 hex), e.g. `0300-8017-0001-0001`. Only with `failed`. Sent as a structured field by bridge 2026.1117.2136-farm-rewrite (B3 follow-up); null on non-failed reports. The bridge also carries the same detail inside `reason` as its FaultSummary (`print_error=0x........; HMS XXXX-XXXX-XXXX-XXXX`), which the dashboard extracts as a fallback. Stored on the job record and linked to the Bambu wiki per code. |
| print_error | Hex string, e.g. `0x0502402D`. Only with `failed`. Sent as a structured field by bridge 2026.1117.2136-farm-rewrite (B3 follow-up); null when no fault. A bare decimal is refused by the dashboard parser — the bridge formats the uint as `0x........` at the send boundary. The dashboard also extracts `print_error=0x........` from `reason` as a fallback. Stored on the job record and shown on the job row. |
| hms_descriptions | Array of plain-language descriptions, parallel to `hms_full_codes` (same order). Only with `failed`. Sourced from the Bambu Lab Wiki Error Code page; an unknown code reads `Unknown error code <code>`. Sent since bridge 2026.1202.1785-fleet-hub-parity (G4); null on non-failed reports; **dashboard does not read it yet.** |
| print_error_description | Plain-language description for `print_error`, from the Bambu Lab Wiki. Only with `failed`. Sent since bridge 2026.1202.1785-fleet-hub-parity (G4); null on non-failed reports; **dashboard does not read it yet.** |
| declared_tool | e.g. `T0` (only with `file_parsed`) |
| tool_sequence | Comma-joined, e.g. `T0,T0` (only with `file_parsed`) |
| file_profile | Slicer profile name (only with `file_parsed`) |
| file_nozzle_mm | Number or null (only with `file_parsed`) |
| slicer | `orcaslicer` / `snapmaker-orca` / `bambu-studio` (only with `file_parsed`) |
| layers | Number or null (only with `file_parsed`) |
| file_total_g | Number > 0 (only with `file_parsed`). **Sent by bridge 2026.1119.0710-resume-filament** — see §C.1. |
| file_total_g_basis | `header` / `e_sum` / `''` (only with `file_parsed`). **Sent by bridge 2026.1119.0710-resume-filament** — see §C.1. |
| file_total_minutes | Number > 0 (only with `file_parsed`). **Sent by bridge 2026.1119.0710-resume-filament** — see §C.1. |
| file_total_minutes_basis | `header` / `e_sum` / `''` (only with `file_parsed`). **Sent by bridge 2026.1119.0710-resume-filament** — see §C.1. |
| plate_min_x_mm | Number, mm (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_max_x_mm | Number, mm (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_min_y_mm | Number, mm (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_max_y_mm | Number, mm (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_max_z_mm | Number, mm (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_nozzle_map | Comma list, e.g. `1,1,1,1` (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| plate_used_filament_ids | Comma list, e.g. `1` (only with `file_parsed`). **2026.1204.0353-aux-reach + bridge 1798** — see §C.3. |
| file_filaments | Comma-separated `"Material #HEX"` entries, one per filament position in file order, e.g. `PETG #FFFFFF, PETG #000000` (only with `file_parsed`). **Sent by bridge 2026.1206.1803-queue-clearing** — the bridge's own read of the file, from the G-code header's `filament_type` / `filament_colour` lines (for a plate, the packaged plate's `plate_1.gcode` header, which the slicer wrote from the slice presets). The bridge never reads basematerials, and reads `project_settings.config` only for `filament_map` / `physical_extruder_map`. The dashboard stores it on the job record (only when the report carries it) and compares it against the library file's `project_settings` read, flagging disagreements in `file_filaments_disagreement` (1-based positions, `''` when they agree) — a dashboard-only stored field, never a gate. |
| file_filaments_source | Source string, e.g. `G-code header filament_type/filament_colour, in file order` (only with `file_parsed`). **Sent by bridge 2026.1206.1803-queue-clearing.** Stored beside `file_filaments`. |

### C.1 File totals — bridge sources (2026.1119.0710-resume-filament)

The bridge sends the slicer's own file figures on the `file_parsed` report, for plain G-code (U1) and for Bambu plates alike. They are **slicer estimates, never measured use**: the bridge never sends them as `filament_used_g`, and the dashboard's auto-deduct (§A.2) reads the job's stored `file_total_g` separately, with basis `file_estimate`.

- **Header grams (basis `header`, preferred):** the slicer header line `total filament weight [g]` (verified verbatim on a real Bambu plate's `plate_1.gcode` and in Bambu Studio / OrcaSlicer headers). For a Bambu plate the same figure is read from the packaged plate's `Metadata/slice_info.config` (`<metadata key="weight" …/>`).
- **E-sum (basis `e_sum`, fallback):** only when the header carries no grams line. The bridge sums positive `E` deltas on `G1` moves, streaming, resetting at each `G92 E0`, in the file's own extrusion mode (`M83` relative / `M82` absolute — no mode seen means no E-sum). Converted with the header's own first `filament_density` and `filament_diameter` values (verified tokens, colon and `=` forms); if either is absent, grams are null — never assumed (no PLA 1.24 / 1.75 mm defaults). Multi-filament files use the first filament's density/diameter for the E-sum; the header figure is preferred exactly because it already accounts for all filaments.
- **Minutes (basis `header`):** only from a `total estimated time` header line; for a Bambu plate from `slice_info.config` `prediction` (seconds). There is no E-sum equivalent for time.
- Parse failure = hold, never a failed print, never a guess; absent = null, never a default. No price, wattage, or dollar figure is ever computed in the bridge: grams and minutes only.

### C.2 Measured grams + finish timestamps (2026.1202.0319-watchtower-phase2)

`filament_used_g` is measured use only — never a slicer estimate, never a progress proportion. The bridge sends it on a terminal (`finished` / `failed`) report only when a trustworthy measured source exists for that printer; otherwise it sends null. This unlocks auto-deduct later (Phase 3); no deduct or warn-before-print change rides with it.

- **Bambu (P2S / X2D): no measured source — always null.** The MQTT `print` object carries no filament-used figure (verified against the fields the bridge parses: `gcode_state`, `mc_percent`, `mc_remaining_time`, `subtask_id`, `print_error`, `hms`, `vt_tray`, `lights_report`, AMS trays, nozzle diameters — nothing that counts extrusion). Progress × file total is an estimate, not a measurement, and is never sent as `filament_used_g`.
- **Snapmaker U1: Moonraker `print_stats.filament_used` (basis `moonraker_mm`).** Klipper's `print_stats` object reports the extruded length in mm for the current print; it accumulates during the print and still holds the finished print's total when the bridge observes the terminal state (it resets only when the next print starts). The bridge converts mm to grams with the 1.75 mm filament cross-section (2.40528 mm², the fleet rule: all printers take 1.75 mm) and the material's density from the same table the dashboard's own E-sum grams use (PLA 1.24, PETG 1.27, ABS 1.04, ASA 1.07, TPU 1.21, TPE 1.12, PA/nylon 1.14, PC 1.20, PVA 1.19, HIPS 1.04, PET 1.38 g/cm³). The job's material comes from the dashboard job record. An unknown material, a missing `filament_used` field, or a print that never confirmed started (upload/start failure, bed-watch failure, no-start, lost contact) sends null — never a converted guess, never a stale previous print's figure.
- **`finished_unix` (bridge job-finished time).** Unix seconds when the bridge observed the terminal state — the poll tick that saw the printer idle after printing (or the error/fail observation), stamped when the bridge sends the terminal report. It measures the bridge→dashboard ingest leg only: the printer-finish → bridge-detection leg is bounded by the status poll cadence and is not in this number, and the poll cadence is unchanged by this build. Null on non-terminal reports. The dashboard stores it on the job record (`finished_unix`) beside its own receipt time (`finished_received_unix`, Unix seconds when the dashboard handler received the report) and on the completion history event, so `C3D_Watchtower::completion_latency_summary()` can report recent finish-to-dashboard latencies. A report from an older bridge carries no `finished_unix`; the dashboard still stores its own receipt time and the latency for that job is unknown, never zero.

- **`filament_used_g_basis` gains `not_reported` + new terminal statuses (bridge 2026.1207.1648-farm-discovery-offline).** A confirmed Bambu print reports no usage measurement, so the bridge sends `(null, "not_reported")` instead of a bare null the dashboard could mistake for zero or an estimate; only `moonraker_mm` (U1, measured) carries grams. A job that never confirmed started still sends `(null, null)` — no usage exists to report. New job-report statuses: `interrupted` (a printer stopped responding mid-print — the reason names the exact percent reached and the last-seen time; the dashboard follow-up is re-queue-from-that-point vs restart) and `stuck` (still at 0% five minutes after a successful send, reported once; null progress never flags, because it cannot be told from a printer that does not report one).

### C.3 Plate geometry + aux-nozzle reach gate (2026.1204.0353-aux-reach + bridge 1798)

On the shop X2D, AMS unit B feeds the AUX (right/Bowden) nozzle, which cannot reach the leftmost 20.5 mm strip of the build plate (main nozzle: 256 x 256 x 260 mm; aux nozzle: 235.5 x 256 x 256 mm — Bambu Lab X2D product page and User Manual v1.0, May 2026). Aux reachable: X in [20.5, 256], Y in [0, 256], Z <= 256. The dashboard enforces this as an always-on safety gate (no toggle — a safety gate, not a preference) and auto re-slices to fit; it never sends a print the nozzle cannot reach.

- **Plate geometry (this section's fields):** the bridge parses its own sliced file and sends the extrusion extents (`plate_min_x_mm` / `plate_max_x_mm` / `plate_min_y_mm` / `plate_max_y_mm` / `plate_max_z_mm`, mm; extrusion moves only, start G-code purge excluded), the sliced nozzle per filament position (`plate_nozzle_map`, comma list, 1 = main, 2 = aux), and the used filament positions (`plate_used_filament_ids`, comma list, 1-based) on the `file_parsed` report. The dashboard stores them on the job record only when the report carries them (a re-parse without them never blanks stored values) and range-checks numerics (outside +/-1000 mm is not a plate coordinate) and nozzle values (1|2 only, anything else dropped). The dashboard's own plate verification (`plate_meta` on the stored sliced file, §E.3 — same extents + used ids, measured by the dashboard from the plate bytes) wins over these fields when both exist.
- **Arrange constraint (§E.1):** a slice request for a job whose tray feeds the aux nozzle carries `arrange_min_x_mm` = 21.0 (20.5 mm strip + 0.5 mm margin for G-code / arrange rounding), so the slicer arranges inside aux reach from the start. Null = no constraint.
- **Routing + reach holds:** once a plate exists, the dashboard holds the job (diagnosable reason, auto re-slice queued) when the plate's sliced nozzle for a used position contradicts the tray's AMS unit (tray on AMS B but plate sliced for main, or vice versa), or when the plate's aux toolpaths extend below X = 21.0 mm or above Z = 256 mm. Fail closed: when a plate exists but its nozzle data or extents cannot be determined, the job holds naming the missing datum, never assuming. Fit is re-verified after the re-slice before the job becomes dispatchable.
- **Refusal codes:** there is no separate error_code field on `held` or failed slice reports — the reason is the only channel. The bridge includes the bare token `aux-reach` or `aux-route-mismatch` (whole word, case-insensitive) in the reason when it refuses on aux reach / routing. The dashboard turns it into the constrained auto re-slice above, not a dead hold. One auto task failing never stops the others (Dec 4 auto-failure-isolation rule).
- **Constants (dashboard):** strip 20.5 mm, margin 0.5 mm, constrained arrange origin 21.0 mm, aux max X/Y 256 mm, aux max Z 256 mm. The gate applies only to X2D printers; a stored map on any other printer is inert.

## D. Heartbeat & status — POST /wp-json/c3d-shipping/v1/bridge/heartbeat, /bridge/status

Bridge sends; dashboard reads. Both routes run the same handler. Response: `{ ok, bridge, printers_received, printers_kept }` (+ `new_key`, only when the caller authenticated with the previous key — see §D.3; + `authorization_status` / `authorization_message`, see §D.5; + `bridge_version_latest` / `bridge_update_available`, see §D.6).

### D.1 Top level

| Field | Values / notes |
|---|---|
| bridge_name | This bridge's name. Legacy alias `bridge` is also accepted. |
| version | Bridge version string, e.g. `2026.1109.2109-ams-safety-bed-watch` |
| capabilities | Array of command names this bridge build can execute (bridge 1760+, status push only — the plain heartbeat does not send one). The dashboard reads it FIRST for feature detection (`ams_dry_start` present = drying-capable, whatever the version string says); version >= 2026.1120.1758 is the fallback for bridges that never sent a list. `raw_gcode` joins the list in bridge 2026.1123.1761 (the dashboard reads it first for the raw G-code console, same as drying; version >= 2026.1123.1761 is the fallback). `set_filament` and `bed_clean` join the list in bridge 2026.1202.1785-fleet-hub-parity (Bambu only; the dashboard reads them first for the filament-set form and the bed-clear button, same as drying; version >= 2026.1202.1785 is the fallback). `install_slicers` joins the list in bridge 2026.1203.1790-install-slicers (the dashboard reads it first for the Install Slicers button, same as drying; version >= 2026.1203.1790 is the fallback). `offline_queue`, `spool_tracking`, `batch_mode`, and `parallel_slice` join the list in bridge 2026.1207.1905-offline-queue-spool-batch (the dashboard reads them first for the offline-queue / spool / batch / parallel-slice features, same as drying; the dashboard does not consume them yet). `first_layer_report`, `job_photo`, `temperature_watch`, `wifi_signal`, `printer_storage`, `tray_quick_actions`, `maintenance_hours`, `timelapse`, `chamber_check`, and `guided_setup` join the list in bridge 2026.1207.1933-telemetry-setup-tray (the dashboard reads them first for the first-layer / photo / temperature / Wi-Fi / storage / tray / maintenance / timelapse / chamber / setup features, same as drying; the dashboard does not consume them yet). `calibrate_u1` joins the list when the bridge build executes `calibrate` on the U1 (dashboard 2026.1207.2341-calibration-controls; bridge 2026.1207.2349-calibration-controls): `calibrate` in the list means the bridge executes it on Bambu (listed since 1760, Bambu-only in FarmPoller), so the dashboard NEVER reads bare `calibrate` as U1 support — the U1 gate reads `calibrate_u1` only (see §F.1 / §F.47). `power` is deliberately never listed: no verified power path exists on any brand. |
| timestamp | Unix seconds. Sent; dashboard does not read it. |
| system_serial | This PC's system serial number (bridge 2026.1203.1790, §D.5). Sent on every heartbeat and status push; the dashboard dedupes a re-register on it instead of adding a "-2" record. `''` when the bridge could not determine one — the dashboard then falls back to hostname matching. |
| ip_address | This PC's primary local IPv4 address (bridge 2026.1203.1790, §D.5). Sent on every heartbeat and status push; the dashboard updates the bridge record's IP from it when it changes (DHCP). `''` when no address can be determined. |
| queue_length | Number. Sent on status; dashboard does not read it. |
| printers | Array of printer objects (§D.2). A heartbeat sends none; only a status push carries it. |
| slice_machine | Block (§D.4). Omitted entirely in legacy mode (no `machine_id`). |
| system_serial | This PC's system serial number — its stable hardware identity (§D.5). Sent on every heartbeat and status push (bridge 2026.1203.1790-install-slicers). `''` when the bridge cannot read one: unknown, never guessed. The dashboard stores it on the bridge registry record and dedupes a re-register on it instead of taking a "-2" suffix. |
| ip_address | This PC's primary local IPv4 (§D.5). Sent on every heartbeat and status push (bridge 1790). Re-evaluated on every send, never cached — a DHCP change updates the stored address on the next heartbeat. `''` when none. |

### D.2 One printer object

| Field | Values / notes |
|---|---|
| name | Printer name |
| type | `bambu` / `snapmaker` / other brand word |
| model | `P2S` / `X2D` / `''`. **Sent by the bridge build in 2026.1202.0319-watchtower-phase2.** The printer model as the bridge determines it — Bambu only, from the factory serial prefix (`20P…` → X2D, `22E…` → P2S, the two verified fleet serials; the same prefix check the bridge already uses for its dual-nozzle gate). Any other prefix, and any non-Bambu printer (the U1 sends `''` — Moonraker reports no model string), reads `''`: unknown, never guessed. `type` stays the brand/config word and is not the model source — the dashboard's own record must not round-trip as bridge data. The dashboard stores it on the live row and the printer card prefers it over the serial-keyed manual record; an absent model falls back to that record exactly as before. A future Bambu model needs a prefix entry before the bridge names it. |
| ip | |
| status | Printer state word; the dashboard reads `status` first, then `state`. Bridge sends both with the same value. |
| state | Same as `status`. |
| serial | Bambu factory serial, or the learned Moonraker hostname for Snapmaker. Empty = unknown, never guessed. Sent on every status push (2026.1109.0163 — before that the bridge never sent it, so a live row with no serial keyed by IP and never merged with the serial-keyed manual record); the dashboard keys live rows serial-first and the stored device config backfills it when absent. |
| native_state | The printer's own raw state word, verbatim (Bambu `gcode_state`, Moonraker `print_stats.state`). Never mapped. |
| progress_percent | Number or null. Dashboard also accepts the alias `progress`. |
| remaining_seconds | Number or null |
| current_job_key | Dashboard also accepts the alias `current_job`. |
| detail | Free text |
| access_code_status | `ok` / `missing` / `rejected` / `''` (unknown). The bridge's LAN-code verdict for a Bambu printer: `ok` = a code is configured and has not been rejected; `missing` = no code configured; `rejected` = the configured code was refused (login denied). `''` when the bridge did not report one (older bridge, deferred printer, or non-Bambu). The dashboard stores it on the live row and alerts on `missing` / `rejected` (§R). |
| ams | Object: `known` (boolean), `material`, `color`, `detail`, `slots` (array of `{ slot, material, color, tag_uid }` — `tag_uid` is the tray's RFID tag UID verbatim, `"0000000000000000"` / `""` = no tag; sent by bridge 2026.1202.1785-fleet-hub-parity, **READ since 2026.1202.0322-fleet-hub-parity: stored per slot; feeds the set-filament RFID refusal**), `dry_status` (the printer's own drying state, verbatim from `ams.ams[n].info`, `''` when none — READ since 2026.1122.0258: stored per printer as `ams_dry_status` on the live row; the Farm card renders the verbatim report, never a decoded state), `observed_unix` (unix time of the reading — READ since 2026.1122.0258: stored as `ams_dry_observed_unix`; a reading under 10 minutes old is live, older is stale, absent is not reported). Decoded since bridge 1760 (same unit block, `info` is a 32-bit bitfield): `dry_state` (`off` / `checking` / `drying` / `cooling` / `stopping` / `error` / `heat_ooc` / `product_test`, `""` when none), `dry_sub_status` (`off` / `heating` / `dehumidify`), `dry_temp` (measured temp °C), `dry_humidity` (percent, `humidity_raw`), `dry_remaining_minutes` (`dry_time`, minutes left), `dry_refusals` (`dry_sf_reason` list — `[]` = a dry can start, e.g. 8 = plug in the external AMS power adapter; null = no list reported). The card renders from the decoded fields when present; the verbatim `dry_status` is only the fallback for a 1758 bridge. `slot` is the printer's own tray id. Per-unit drying (2026.1204.1797-per-unit-dryer + dashboard 2026.1204.0352-per-unit-dryer): `dry_units` is one decoded drying block per AMS unit that reports a drying datum, each `{ ams_id, state, sub_status, temp, humidity, remaining_minutes, refusals }` (`ams_id` 0 = the first unit; the flat `dry_*` fields carry only the FIRST unit with a datum, so they stay as compat and are never the per-unit source of truth); `slots[]` entries also carry `ams_id` (the unit the tray belongs to). The stored `slot` id is the GLOBAL tray number: Bambu's tray ids restart at 0 on every unit (a two-unit machine sends 0,1,2,3,0,1,2,3), so the dashboard renumbers on ingest to `ams_id*4 + slot` (second unit = 4-7, A5-A8) \u2014 otherwise the two units' trays would share the labels A1-A4 and no tray-to-unit map could tell them apart. The bridge dispatches A<n> as the global tray n-1, so A5-A8 address the second unit directly. The dashboard stores `dry_units` per printer and reads it for the per-unit assignment gate — a dry on one unit blocks only jobs that need that unit — and the Farm card renders one dryer line under each AMS section. With an older bridge that sends no `dry_units`, the printer-wide flat fields are the fallback, as before. (2026.1122.0259: `known=true` means exactly one filament can be named as the single loaded filament — `material`/`color` carry it. A multi-slot machine (U1: 4 slots; Bambu: 2+ trays) reports `known=false` with a full `slots` list; `slots[]` is authoritative regardless of `known`, and the dashboard renders the slots whenever they are populated, never "Not reported" while slots are present.) |
| light_state | `on` / `off` / `unknown`. Bridge-executed light state. |
| light_verified | `on` / `off` / `unknown`. Printer-confirmed light mode. **READ since 2026.1204.0351-ams-auto-assign: stored on the live row; auto-lights reads it first (a verified `off` while printing queues the ON), falling back to `light_state` when the printer reports no verified mode.** |
| light_verified_unix | Unix seconds. **READ since 2026.1204.0351-ams-auto-assign: stored on the live row beside `light_verified` (0 = never observed).** |
| camera_available | Boolean |
| nozzle_diameters | Map, tool index (`"0"` = first toolhead) → mm, per toolhead — never one printer-wide value. Only positive numbers kept. An empty map (or a missing toolhead key) means that toolhead's diameter is UNKNOWN, never a guessed value: the bridge reads it from the U1's configfile (`extruder` / `extruder1`–`extruder3` `nozzle_diameter`, 10-minute cache) and reports only what the printer's own config carries. Ground truth to check a live result against (Marlena, Nov 23 — NOT constants the bridge may hardcode): T0 0.2 mm, T1–T3 0.4 mm. No other Moonraker object is a determinable source (extruder objects carry no nozzle field; `toolhead` names only the active extruder; `print_task_config` carries filament fields only) — if the configfile carries no diameters on this firmware, the map stays empty and the dashboard renders "unknown" per toolhead. |
| declared_file_tool | e.g. `T0`, or `''` |
| declared_tool_sequence | Comma-joined, e.g. `T0,T0`, or `''` |
| file_profile | Slicer profile name, or `''` |
| file_nozzle_mm | Number or null |
| thermals | Array of `{ name, actual, target }` (Moonraker, U1 only). |
| printer_files | Array of `{ filename, size, modified }`, or null = not fetched. |
| job_history | Array of `{ filename, status, duration, started }`, or null = not fetched. `status` is Moonraker's own word (`completed` / `cancelled` / `error`), verbatim. |
| feed_type | `none` / `mjpeg` / `webrtc` / `hls` / `http` / `rtsp` / `other`. **Dashboard-read, bridge-does-not-send on status** (the bridge sends feed fields only with a bed snapshot, §G). |
| feed_url | HTTP(S) URL, credentials stripped, or `''`. **Dashboard-read, bridge-does-not-send on status.** |
| live_feed | Object: `{ relay_path, tunnel_base, webrtc_url, webrtc_src, feed_type }` — the live camera advertisement, §LIVE-FEED. `relay_path` is `"/cam/{printer-key}/live.mjpeg"` when this bridge can stream the printer, `""` when it cannot (no access code / failed MJPEG probe / no ffmpeg); `tunnel_base` / `webrtc_url` are `""` when no tunnel is configured; `webrtc_src` is the go2rtc stream name (U1) or `""`; `feed_type` is the printer's native feed type (`"webrtc"` / `"rtsp"` / `"mjpeg"` / `"none"`). Sent on every status push (bridge 2026.1206.2219-live-feed). |
| nozzle_temp_c / nozzle_temp / nozzle_temperature / extruder_temp | Number or null. Sent on every status push (the bridge sends them; the older "bridge-does-not-send" note was stale). First present alias wins. |
| bed_temp_c / bed_temp / bed_temperature | Same — sent on every status push. |
| chamber_temp_c / chamber_temp / chamber_temperature | Same — sent on every status push. |
| nozzle_target_temp_c / nozzle_target_temp | Number or null. The printer's live nozzle temperature TARGET (°C). Bambu: `print.nozzle_target_temper` in the push report (0 = not heating, sent as reported). U1: the active toolhead's target from the Moonraker thermals. Sent on every status push (bridge 2026.1202.1785-fleet-hub-parity); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown beside the current temp when the target is above 0.** Null when the printer reported no target. |
| bed_target_temp_c / bed_target_temp | Number or null. Same, for the bed target. Bambu: `print.bed_target_temper` (0 = not heating). U1: the bed heater's target from the thermals. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown beside the current temp when the target is above 0.** |
| chamber_target_temp_c / chamber_target_temp | Number or null. The chamber temperature target. **Always null on Bambu — no chamber target field exists in the printer's report, and the bridge never invents one.** U1: the chamber/cavity heater's target from the thermals, null when it reports none. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown beside the current temp when the target is above 0.** |
| fan_speed | Number or null. The printer's live part-cooling fan speed (percent). Sent on every status push (2026.1122.0257-printer-controls); the dashboard stores it on the live row and shows it on the Live console line. Readback for a `set_fan`. |
| speed_factor | Number or null, 1.0 = 100%. The printer's live speed factor (`gcode_move.speed_factor` on the U1). Sent on every status push (2026.1122.0257-printer-controls); the dashboard stores it on the live row and shows it in the expanded view as "Speed factor". Readback for a `set_speed`. |
| speed_preset | Integer or null — Bambu live speed preset (`spd_lvl` 1–4). Sent on every status push (bridge 1760); the dashboard stores it on the live row and shows it beside the speed factor as the readback for a Bambu `set_speed`. Null when the report carried no speed fields. |
| speed_percent | Integer or null — Bambu live speed percent (`spd_mag`). Sent on every status push (bridge 1760); stored and shown beside the preset the same way. Null when the report carried no speed fields. |
| upgrade_new_version_state | Integer or null. Bambu firmware-upgrade state, verbatim from `print.upgrade_state.new_version_state`. The VALUE MEANINGS of the numbers are NOT established from any source the bridge read — the bridge reports the number as-is and never maps it to "update available"; the dashboard displays it raw. Null when the printer reported no upgrade state. Sent on every status push (bridge 2026.1202.1785-fleet-hub-parity); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown raw as the state number, never mapped to a meaning.** |
| upgrade_new_version | String, `''` when none. The offered firmware version, verbatim from `print.upgrade_state.ota_new_version_number`. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown raw as the offered version.** |
| upgrade_force | Boolean or null. Verbatim `force_upgrade` from the upgrade state block (falling back to the top-level `print.force_upgrade` when no block is present). Null when the printer reported neither. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown raw as the force flag.** |
| firmware_version | String, `''` when unknown. The printer's INSTALLED firmware version, live-read — NOT the offered version in `upgrade_new_version`. Bambu: `ota.sw_ver` from the MQTT `get_version` reply (bridge 2026.1204.1800-ftps-fix working tree, farm-firmware additions — unversioned until the 1800 commit lands; the `ota` / `sw_ver` shape is X1/P1-era community docs only, first-use verification on the real P2S/X2D still owed). The raw `info.module[]` array rides alongside in `firmware_modules` (0359) and the dashboard prefers it. U1: `''` for this field — the U1's live version arrives in `u1_software_version` / `u1_firmware_config` below, never here. Sent on every status push; **READ since 2026.1205.0358-farm-firmware: stored per printer; the weekly firmware check compares it against the latest per model/track.** Never guessed, never defaulted. |
| firmware_family | String, `''` when unknown. `official` \| `paxx12` (U1 only). Sent on every status push (bridge 2026.1204.1800-ftps-fix working tree); **READ since 2026.1205.0358-farm-firmware: stored per printer; gates which track's releases are offered.** `''` = unknown track — no update is ever offered for a printer with an unknown family. **0359: the bridge no longer assigns a family (family is dashboard-derived — Bambu is always `official` there); the field is sent as `''` and the dashboard ignores an empty value.** |
| firmware_modules | Array of `{name, sw_ver}` objects, `[]` when unknown. The RAW `info.module[]` array from the Bambu get_version reply, forwarded verbatim (bridge 2026.1205.0359-mixed-fleet-versions, working tree). The dashboard extracts `ota.sw_ver` from it itself and owns the comparison; the parsed `firmware_version` string rides alongside during the transition. Sent on every status push; **READ since 2026.1205.0359-mixed-fleet-versions: stored per printer, verbatim; the dashboard prefers this array when present.** Never guessed. |
| u1_software_version | String, `''` when unknown. The U1's RAW Moonraker `result.software_version` string — the running BASE firmware version (e.g. `1.2.0.106_20260323113459`), forwarded verbatim (bridge 2026.1205.0359-mixed-fleet-versions, working tree). The dashboard parses the leading X.Y.Z base. Never a Klipper/Moonraker component version: the bridge reads ONLY `software_version`. Sent on every status push; **READ since 2026.1205.0359-mixed-fleet-versions: stored per printer; the weekly firmware check compares the parsed base against the latest per U1 track.** Never guessed, never defaulted. |
| u1_hostname | String, `''` when unknown. The U1's Moonraker hostname from the same `/printer/info` reply (the U1's serial-key is its hostname, `lava`). Sent on every status push; **READ since 2026.1205.0359-mixed-fleet-versions: stored per printer.** |
| u1_firmware_config | Object, `{}` when none. The RAW firmware-config Status fields from the U1's `http://<ip>/firmware-config/api/status` (Paxx firmware only), forwarded verbatim as key -> value strings (bridge 2026.1205.0359-mixed-fleet-versions, working tree). The field NAMES are UNVERIFIED (never confirmed against a live printer); the bridge copies whatever string fields the Status object carries and never renames or invents one. The HTML fallback is SPA-guarded (Content-Length/ETag vs a known-fake path — stock firmware's Fluidd SPA fallback is never trusted as a Status block). Sent on every status push; **READ since 2026.1205.0359-mixed-fleet-versions: stored per printer, verbatim; the dashboard reads a Paxx build tag out of it when one is present.** Empty = no firmware-config Status was found (stock firmware, or the page did not answer). |
| firmware_ssh_reachable | Boolean. Whether the bridge could open an SSH session to this printer on its last probe (U1-on-Paxx only; `false` for every other printer — a Bambu has no SSH, a stock U1 has none enabled). Sent on every status push (bridge 2026.1206.1807-firmware-push); **READ since 2026.1206.0379-firmware-push: stored per printer; gates whether a firmware push is offered at all — a push is offered only when this is true.** |
| firmware_ssh_error | String, `''` when reachable. The plain-words reason the last SSH probe failed (`unreachable` / `auth failed` / `host key changed` / the probe's own words), `''` when the probe succeeded. Sent on every status push (bridge 2026.1206.1807-firmware-push); **READ since 2026.1206.0379-firmware-push: stored per printer; shown on the printer's firmware row when a push is refused for SSH reasons.** Never a password, never a key. |
| firmware_push_state | One of `none` / `queued` / `downloading` / `verifying` / `installing` / `rebooting` / `done` / `failed`, `none` when no push has ever run for this printer. The bridge's own live push state for this printer, from its last report. Sent on every status push (bridge 2026.1206.1807-firmware-push); **READ since 2026.1206.0379-firmware-push: stored per printer; the Farm firmware section shows `updating` while this is `queued` / `downloading` / `verifying` / `installing` / `rebooting`, and `failed` while it is `failed`.** |
| firmware_push_detail | String, `''` when none. Plain-words detail for the current push state — the failure reason when `failed`, the progress note otherwise. Sent on every status push (bridge 2026.1206.1807-firmware-push); **READ since 2026.1206.0379-firmware-push: stored per printer; shown on the printer's firmware row, with the rollback path when the state is `failed`.** |
| cache_files | Array of `{ file_name, md5, size_bytes }`, or null = never fetched. The printer's cached print files — Bambu `/cache` over FTPS, U1 from Moonraker `server/files/list`. `md5` is null for Bambu: no hash command exists over Bambu FTPS, so the field is present-but-null, never invented; G1 matches on a fresh live listing plus the bridge's own upload journal (full-file MD5) instead — name+size alone never skips an upload. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown as the printer cache table (name + size; MD5 when present, "—" when null).** |
| bed_clean_state | `unknown` / `awaiting_confirm` / `confirmed`. Bed-confirm state (G11, bridge 1785 — see §F.1). `unknown` = no finished print seen since bridge start (U1 always: no bed_clean concept). `awaiting_confirm` = a print finished or failed and the bed has not been confirmed clear since (the next Bambu job holds on `bed-clean`). `confirmed` = confirmed clear — by the `bed_clean` control, the 30-minute auto-release, or a new print's native start-time check passing. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown on the card and detail view, with the Confirm bed clear button while awaiting confirmation.** |
| calibrating | Boolean, `true` while a calibration run is in progress on this printer (bridge 2026.1207.2349-calibration-controls — see §F.1). `false` otherwise. Sent on every status push; **READ since the 2341 dashboard: the Farm card shows the printer as calibrating and the dashboard holds the maintenance note until the run completes.** |
| last_calibration_unix | Integer (UTC epoch seconds) of the last SUCCESSFUL calibration completion, or `null` when no calibration has ever succeeded. Sent on every status push (bridge 2026.1207.2349-calibration-controls); **READ since the 2341 dashboard: drives the due display and the maintenance-note clear (with `calibrating` false).** |
| calibration_error | String, the plain reason for the last calibration failure, or `""` when the last run succeeded (or none ran). Sent on every status push (bridge 2026.1207.2349-calibration-controls); **READ since the 2341 dashboard: shown on the card, and the maintenance note is kept while a failure stands.** |
| bed_clean_confirmed_unix | Unix seconds when the bed was last confirmed clear, or null when never confirmed. Sent on every status push (bridge 1785); **READ since 2026.1202.0322-fleet-hub-parity: stored per printer; shown beside the confirmed-clear state when known.** |
| bed_clean_confirmed_by | Exactly `bed_clean_control` / `print_started` / `auto_release_30min` / `printer_complete`, or `''` when never confirmed. WHICH real signal confirmed the bed clear (bridge 1787; `printer_complete` added by bridge 2026.1207.2256-bed-clear-printer-complete, Marlena Dec 7, 2026): the operator tapped Confirm bed clear, a print started (the printer's own start-time foreign-object check passed), the 30-minute bound elapsed, or the operator tapped Complete on the printer's own screen (the native completion word went complete -> standby on the U1, FINISH -> IDLE on Bambu — watched across two consecutive live polls). Sent on every status push (bridge 1787); **READ since 2026.1203.0324-bed-clear-recheck: stored per printer (allowlisted — any other word is not stored); names the provenance of the bed-clear pass the dashboard writes from a confirmed push. A confirmation with no named signal never becomes a pass.** |
| extrude_factor | Number or null, 1.0 = 100%. The printer's live flow factor (`gcode_move.extrude_factor` on the U1). Sent on every status push (2026.1122.0257-printer-controls); the dashboard stores it on the live row and shows it in the expanded view as "Flow factor". Readback for a `set_flow`. |
| hms_codes | Array of 8-digit HMS codes, `XXXX-XXXX` (the attr half of the full code). Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** The bridge also reads them for its own bed watch. |
| fault_summary | String. One-line fault summary, e.g. `print_error=0x........; HMS XXXX-XXXX-XXXX-XXXX`. Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** Empty when no fault. |
| hms_full_codes | Array of full 16-digit HMS codes, same as the job-report field. Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** Empty when the printer reports no HMS codes. |
| print_error | Hex string, e.g. `0x0502402D`, same as the job-report field. Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** Null when no fault. |
| hms_descriptions | Array of plain-language descriptions, parallel to `hms_full_codes` (same order). Sourced from the Bambu Lab Wiki Error Code page; an unknown code reads `Unknown error code <code>`. Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** |
| print_error_description | Plain-language description for `print_error`, from the Bambu Lab Wiki. Sent on every status push since bridge 2026.1202.1785-fleet-hub-parity (G4); **dashboard does not read it yet.** Null when `print_error` is null/0. |

Printer state values the bridge sends (`status`/`state`): `idle` / `printing` / `paused` / `error` / `offline`. The dashboard maps `standby`/`complete`/`completed`/`cancelled`/`canceled` → `idle` when it sees them, and anything else unmapped is stored verbatim (never `unknown` unless empty).

### D.3 Key rotation

When the bridge authenticates with the previous key, the heartbeat/status response carries `new_key` (the current key). The bridge adopts it and stores it. Key format: exactly 64 lowercase hex chars (`bin2hex(random_bytes(32))`). The bridge never adopts any other shape.

### D.4 Slice-machine block (`slice_machine`)

| Field | Values / notes |
|---|---|
| machine_id | Lowercase slug, `[a-z0-9_-]` only, e.g. `3d1pc`. Empty = legacy mode, block omitted. |
| name | Display name, e.g. `3d1PC`. Falls back to `machine_id`. |
| cpu | Free text (hardware probe) |
| gpu | Free text |
| ram | Free text |
| storage | Free text |
| os | Free text |
| slicers | Array, subset of `bambu-studio` / `snapmaker-orca` / `orcaslicer` |
| slice_status | `idle` / `busy` / absent |
| slicer_config | Array of `{ slicer, path, exists, version, status }` — see §Q.2 |
| local_printers | Array of `{ printer_name, is_default, offers_4x6, paper_sizes }` — the Windows queues the bridge enumerated on its machine, one entry per installed printer (see §Q.6). Reported from the bridge build that implements local printer detection; the dashboard stores the list from the first report and never blanks it on an empty report. |
| thermal_printer_name | String — the effective label-printer name the bridge will use for the next job (selected / auto-picked / local fallback), `''` when none. Reported from the same bridge build as `local_printers`. |

### D.5 Authorization + bridge system identity (2026.1203.1790-install-slicers + dashboard 0326-authorized-bridges)

**Authorization (dashboard 0326 serves it; bridge 1790 reads it).** Every heartbeat and status response carries `authorization_status` (`approved` / `pending` / `revoked`) and `authorization_message` (the dashboard's plain-language message, present only when not approved). A bridge that installs and binds freely starts `pending` and does no work until approved on the dashboard (Authorized Bridges table, Overview > Install bridge client — Approve / Revoke). The bridge reads the status on every heartbeat/status body, logs a change once (tray status line + log), and keeps polling normally while pending — no crash, no error spam, no work fetched, no fetch failure logged every cycle. A revoked bridge is the same: gated, polling, waiting. The bridge NEVER treats a revoked 401 as a rejected key (that would stop polling forever and it would never notice a re-approval); a plain 401 (no gate code) still means a bad key. The dashboard gates with `require_authorized_bridge()`: pending → 403 `c3d_bridge_pending_approval`, revoked → 401 `c3d_bridge_revoked`. The gate applies to every poll (jobs, farm jobs, slice jobs, print jobs, Blender/lithophane/OCR jobs, farm controls) and every fetch (machine config, device config, access codes, verify requests, bridge scripts) and the control-report — a gated bridge reports nothing and fetches nothing. The three periodic syncs (machine config, bridge scripts, device config) skip their fetch while gated and log the skip once per status value, so a 2-minute recheck cadence costs no repeated log line. The tray shows the status (Approved / Pending approval / Revoked / Unknown) and the tooltip carries the short word.

**Rotating bind PIN (dashboard 0326 serves it, off by default; bridge 1790 sends it).** Marlena, Dec 3: the bind PIN is a 90-second rotating code (TOTP, RFC 6238), replacing the static PIN. A per-site secret (20 random bytes, base32) is stored server-side and never displayed; the dashboard card shows the current 6-digit code with a countdown, refreshed by AJAX. When the rotating PIN is on, the pairing exchange (§K.1) must carry the current code in `pin` (the code from the window just before it is also accepted, so a code typed as the window turns over still works); a missing, wrong, or expired PIN fails with a generic 401 and does NOT burn the pairing code, so the bridge prompts for the PIN on the console (masked, `setup --pairing-code` flow; also `--pin` on the command line) and retries, up to 3 attempts total — re-prompting for a fresh PIN on each 401 (never resending the expired one). When it is off, no prompt appears. The PIN is never printed or logged, and no static PIN is ever stored. The tray never performs a pairing exchange, so there is no tray surface for the PIN; the installer runs the setup command, which is the first bind.

**Bridge system identity (bridge 1790 sends it; dashboard 0326 reads it).** The pairing exchange (§K.1) and every heartbeat/status push carry `system_serial` + `ip_address` (top level, §D.1). `system_serial` is this PC's system serial number: WMI `Win32_BIOS.SerialNumber` via System.Management (never a `wmic` shell-out), falling back to `Win32_ComputerSystemProduct.UUID` when the BIOS serial is empty/unavailable; `''` when both are unavailable or both are placeholders. A placeholder is NOT an identity — white-box boards report "To be filled by O.E.M." and VMs an all-zeros UUID, and two different PCs can report the same placeholder, so placeholders (and all-zeros / all-F values) are sent as `''` and the dashboard falls back to hostname matching. `ip_address` is the PC's primary local IPv4 address — the address on the interface used to reach the LAN/dashboard, loopback and link-local (169.254.x.x) excluded, preferring the interface with a default gateway; re-evaluated on every heartbeat/status (never cached), `''` when no address qualifies. The dashboard dedupes on `system_serial`: a bind or heartbeat carrying a non-empty serial that matches an existing bridge record updates that record (including its IP, from `ip_address`) instead of creating a new "-2" entry — that is what the Dec 3 duplicate "3d1pc-2" (same PC as 3d1pc, created on re-register) must never do again. Dashboard 0326 reads both fields (CONTRACT.json `dashboard_reads` on the pairing, heartbeat, and status endpoints).

### D.6 Bridge update notification (dashboard 2026.1206.0375-update-notify serves it; bridge 1805 reads it)

**The problem it fixes.** The bridge used to learn about a new published version only from its own timer (startup + 60 s, then every 24 h) — and a post-push check was skipped whenever a printer was printing, so bridge 1803 (pushed Dec 6, ~11:10) was never detected at all. Marlena, Dec 6, 11:40: "The bridge should check the dashboard for new updates, and when an update is pushed the dashboard should notify the bridge there's one."

**What the dashboard serves.** Every heartbeat/status response carries two fields: `bridge_version_latest` (string — the newest published bridge version, `''` when unknown) and `bridge_update_available` (boolean — true when that version is strictly newer than the version the reporting bridge sent; false when the reporting version is `''`/unknown, unparseable, or the same build — but `bridge_version_latest` is still served then, so the bridge can compare itself). The dashboard learns the newest version from the public GitHub `Program.cs` (`https://raw.githubusercontent.com/creat3dworld/C3d-print-bridge/main/src/C3DBridge/Program.cs`, `Version = "..."`, numeric core `YYYY.MMDD.HHMM` with optional `.N` and optional `-slug` — the same shape the bridge's own `ParseVersion` reads), fetched at most once per 10 minutes (transient `c3d_bridge_latest_version_github`) and stored in option `c3d_bridge_latest_version` only when the fetched version is newer. A fetch or parse failure falls back silently to the stored option — the heartbeat response never breaks because GitHub did not answer. The old check-in learning stays: a bridge reporting a newer version than the stored one still moves the stored option forward. The Slicer tab's behind-latest flag reads the same stored option.

**What the bridge does with it.** The bridge reads both fields on every poll cycle and, when `bridge_update_available` is true, verifies the version against GitHub itself before acting — the dashboard only notifies, it never pushes an install. The bridge never installs while a printer is printing. Older bridges ignore the two new fields (unknown JSON fields are ignored), so nothing changes for them.

## E. Slice jobs — GET /wp-json/c3d-shipping/v1/farm/slice-jobs, POST /farm/slice-report

### E.1 Poll (GET, query `machine_id`)

Dashboard serves envelope `{ jobs }`; each job is the stored slice record plus `input_url` and `input_sha256`. The bridge reads the subset marked ✓.

| Field | Bridge reads | Values / notes |
|---|---|---|
| slice_job_id | ✓ | |
| library_file_id | ✓ | |
| input_url | ✓ | Dashboard route serving the library file bytes (`farm/slice-file?slice_job_id=…`) |
| input_sha256 | ✓ | Lowercase hex; a mismatch discards the file |
| slicer | ✓ | `orcaslicer` / `snapmaker-orca` / `bambu-studio` |
| target_model | ✓ | Printer model the slice is for |
| plate | ✓ | Number, 1-based; 0 = all plates |
| preset_printer | ✓ | Preset file name under the bridge's slicer presets folder |
| preset_process | ✓ | Same |
| preset_filament | ✓ | Same |
| quantity | ✓ | Number, copies of the model to arrange on the plate; 1 = single copy (default); absent = 1 (2026.1123.1763-slice-quantity) |
| target_tool | ✓ | Integer 0–3. The toolhead the sliced G-code must declare. 0 = today's behavior (the model lands on extruder 1 and the file declares T0); the field is always present on the job. The dashboard sets it when the file's (or the requesting job's) material+color matches a live slot on the target printer; `snapmaker-orca` honors it (2026.1125.0276-u1-tool-assignment; bridge 2026.1125.1765), and Bambu Studio honors it from bridge 2026.1129.1778-remap-before-verify (the bridge remaps a Bambu plate to the requested head before pre-send verification; dashboard 2026.1129.0310-print-flow-expedite). |
| arrange_min_x_mm | ✓ | Number (mm) or null. **2026.1204.0353-aux-reach + bridge 1798** — the leftmost X, in mm, any arranged copy may start at: 21.0 for an aux-nozzle job on the X2D (20.5 mm unreachable strip + 0.5 mm margin), so the slicer arranges inside aux reach from the start. Null = no constraint (today's behavior). The bridge slice service honors it when arranging; it is NOT part of the slice identity, so a constrained re-slice waits for an unconstrained running slice to finish rather than duplicating it. |
| support_material | ✓ | **2026.1206.0373-queue-clearing + bridge 2026.1206.1803-queue-clearing (§E.4e)** — the support filament's material for this slice (e.g. `PLA`, `PETG`). The model type when supports use the model's filament. Always present on the job. |
| support_color | ✓ | **2026.1206.0373-queue-clearing + bridge 2026.1206.1803-queue-clearing (§E.4e)** — the support filament's colour: a hex `#RRGGBB`, a colour name, the literal string `any` (any colour of the support material, decided at send time like §E.4b), or `''` when supports use the model's filament (no support colour to choose). Always present on the job. |
| support_explicit | ✓ | **2026.1206.0373-queue-clearing + bridge 2026.1206.1803-queue-clearing (§E.4e)** — boolean. True only when the support type differs from the model's type (by deliberate user pick or by the file's own definition). False = supports use the model's filament. Always present on the job. |
| support_source | ✓ | **2026.1206.0373-queue-clearing + bridge 2026.1206.1803-queue-clearing (§E.4e)** — `user` (deliberately picked in the slicer/job UI), `file` (the 3MF itself defines a different support type), or `model` (supports use the model's filament). Always present on the job. |
| expected_filaments | — | **2026.1206.0369-color-change — dashboard-internal verify list, NOT served to the bridge and never read by it.** List of `{material, color, color_name}` per filament position (color `#RRGGBB` uppercase), present only on slice jobs queued for a colour change. The dashboard reads it on the slice report (§E.4) to verify the sliced file declares the asked-for colours. |
| status | — | `pending` / `slicing` / `done` / `failed`. Served; the bridge filters on `pending` only. |
| machine_id | — | Served; the bridge asks with `?machine_id=` and is served only its own jobs |
| claimed_at | — | Served; bridge does not read |
| reason | — | Served; bridge does not read |

### E.2 Report (POST)

Bridge sends; dashboard reads. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| slice_job_id | |
| status | `started` / `done` / `failed`. `started` is the claim (first claim wins). |
| reason | Free text. `done` carries a human reason too (e.g. `Sliced for <model>, plate <n>.`). |
| gcode_base64 | Base64 G-code, 64 MB cap. Required with `done` when the slice is plain G-code (OrcaSlicer path). |
| plate_base64 | Base64 real plate (`.gcode.3mf` ZIP), 64 MB cap. Sent with `done` instead of `gcode_base64` when the slicer is Bambu Studio with `--export-3mf` (bridge 2026.1117.2136-farm-rewrite, B4). The dashboard validates it as a ZIP carrying `Metadata/plate_<N>.gcode` + `Metadata/project_settings.config` with a readable `filament_map` and stores it as the sliced file. |
| file_name | Reported slice file name, `plate<N>.gcode` (§L), or `<name>.gcode.3mf` for a real plate. Required with `done`. |
| sliced_for | Target model. `done` falls back to the job's `target_model` when empty. |
| machine_id | Sent when the bridge has one; omitted in legacy mode. |
| thumbnail_png_base64 | **BRIDGE SLICE SERVICE (2026.1128.1774).** Rendered model thumbnail (PNG, base64) — the largest profile spec, capped at 1 MB (over the cap it is sent as null). Sent with `done` alongside `gcode_base64` or `plate_base64`; null when the thumbnail could not be rendered (a thumbnail failure never fails the slice). For plain G-code the thumbnail block is also injected into the reported G-code header; a Bambu plate's bytes are never touched — the field carries the image only. **Dashboard 2026.1129.0304-slice-thumbnail-merge reads it:** validated (strict base64, at most 1 MB decoded, PNG magic bytes) and stored as a Media Library attachment; the slice job keeps only the attachment id, and the Slice jobs table shows the image. A value that does not validate stores nothing and never fails the slice. |
| gram_plan | **BRIDGE SLICE SERVICE (2026.1128.1774).** Per-slot gram plan parsed from the sliced G-code footer (`filament used [g]` per extruder, falling back to the total on the first slot). Sent with `done` as a list of `{slot, tool, grams, material, color}` — `slot` is `"T<n>"`, `tool` the extruder index, `grams` rounded to 0.1 g, `material`/`color` from the file's `filament_map` ("" when unknown). 0 g entries are dropped; an unparseable footer sends an empty list. **Dashboard 2026.1129.0304-slice-thumbnail-merge reads it:** validated per entry (slot `T<n>`, tool 0–15, positive grams) and stored on the slice job; the Slice jobs table shows one line per slot. A value that does not validate stores nothing and never fails the slice. |
| declared_tool | **BRIDGE 2026.1129.1778-remap-before-verify.** The first tool the sliced file declares (e.g. `T0`, `T1`), or `''` when the file declares no tool. Sent with `done`. **Dashboard 2026.1129.0310-print-flow-expedite reads it:** recorded on the slice job and shown in the Slice jobs table. |
| declared_filament_material | **BRIDGE 2026.1129.1778-remap-before-verify.** The material the sliced file declares (e.g. `PLA`, `PETG`). Sent with `done`. **Dashboard 2026.1129.0310-print-flow-expedite reads it** (same as `declared_tool`). On a Bambu plate it comes from the plate's USED filament position, not the tool-mapped slot. |
| declared_filament_color | **BRIDGE 2026.1129.1778-remap-before-verify.** The color the sliced file declares as a bare upper-case hex (e.g. `161616` for black, no `#`). Sent with `done`. **Dashboard 2026.1129.0310-print-flow-expedite reads it** (same as `declared_tool`). On a Bambu plate it comes from the plate's USED filament position, not the tool-mapped slot. |
| plate_type | **BRIDGE 2026.1129.1778-remap-before-verify.** `"plate"` for a real `.gcode.3mf` plate, `"gcode"` for plain G-code. Sent with `done`. **Dashboard 2026.1129.0310-print-flow-expedite reads it** (same as `declared_tool`). |

**Refusal codes (2026.1204.0353-aux-reach + bridge 1798):** a failed slice report whose `reason` carries the bare token `aux-reach` or `aux-route-mismatch` (whole word, case-insensitive) means the bridge refused the slice on aux reach / routing. The dashboard re-queues an `aux-reach` refusal WITH the reach constraint (`arrange_min_x_mm` 21.0) when the failed slice carried no constraint and was sliced for the aux head (`target_tool` 1); a constrained slice that still fails means the model genuinely does not fit aux reach and is left failed for the operator. An `aux-route-mismatch` failure is not re-queued here — only the print job's tray context knows the right tool, so the job sweep re-slices it. No duplicate re-queue while a slice for the same identity is active, and never past three failures for the identity. There is no separate error_code field — the reason is the only channel.

### E.3 Per-plate slices (2026.1110.0168-farm-dispatch) — dashboard-internal storage

A library entry holds one slice per (plate, printer model) pair. The `sliced_files` map on the entry is keyed by the normalized printer-model key for a single-plate slice, or by `plate<N>|<model-key>` for a plated slice. Each map entry is `array('id' => int, 'model' => string, 'plate' => int, 'plate_meta' => array|null)`: `plate` is the 1-based plate number the slice is for; `0` or absent means the file's single plate (legacy, from before per-plate slices — such an entry matches any plate of that file). `plate_meta` is set only when the sliced file is a real plate (`.gcode.3mf`): `array('valid' => bool, 'reason' => string, 'filament_count' => int|null, 'nozzle_map' => array|null, 'physical_map' => array|null, 'md5' => string, 'extents' => array|null, 'used_filament_ids' => array|null, 'filament_colours' => array|null, 'filament_types' => array|null)` — the dashboard's own verification verdict, recorded when the slice is attached (slice report or Replace sliced file) and shown as "plate valid / invalid + reason" in the library row. `filament_colours` / `filament_types` (2026.1206.0369-color-change) are the plate's own `filament_colour` / `filament_type` arrays from its `project_settings.config`, read by the dashboard from the plate bytes — the colours the plate declares, never the bridge's word for them. `extents` (2026.1204.0353-aux-reach) is `array('min_x','max_x','min_y','max_y','min_z','max_z','moves')` in mm — the plate's extrusion-toolpath box, measured by the dashboard from the plate G-code (extrusion moves only, start G-code purge excluded via `EXECUTABLE_BLOCK_START`); null when no extrusion move is found. `used_filament_ids` is the plate's used filament positions from `Metadata/plate_<N>.json`. A job whose sliced file is a plate with `valid` false cannot dispatch: the dashboard re-validates the plate bytes at Start and holds the job with the reason. Plain G-code slices carry no `plate_meta` and are unaffected by the gate. The slice job's `plate` field (§E.1) is the source of the plate number: when a slice report completes, the dashboard stores the slice under the plate of its slice job.

Slice-for-all: when a library file is sliced, the dashboard queues a slice job for EVERY (plate, printer model) pair — every plate of the file (1..N from the entry's recorded plate count; 1 when unrecorded) for every printer model in the farm (P2S, X2D, U1). A pair that already has a finished slice, or an active slice job, is skipped, so a re-slice never duplicates work. At dispatch, the dashboard picks the slice whose (plate, printer model) matches the job's plate and the chosen printer; when no slice matches, it queues a slice job for that pair on demand instead of failing. A file with two parts on the same plate slices both parts together into one print — parts are not plates, and no separate slice is made per part.

### E.4 Colour-change verify (2026.1206.0369-color-change — dashboard-internal, Route A only)

A colour change rewrites the library 3MF in all three places — `Metadata/project_settings.config` (`filament_colour` + `filament_type` arrays, index order = extruder order), `3D/3dmodel.model` `<basematerials>` (material name + colour per extruder), and `Metadata/model_settings.config` (colours only, never the object→extruder split) — then re-slices through the existing slice tool, with the expected colours carried on the slice job as `expected_filaments` (§E.1). The verify runs on the slice report, before any plate is saved: the plate path reads the colours from the plate's own `project_settings.config` (`filament_colours` / `filament_types` on the plate verdict, §E.3) and compares them per index with the expected list (material too, when the plate carries types); the plain-G-code path uses the report's gram plan (per-slot material + colour, skipping positions the plan does not cover) and falls back to the declared colour for a single used filament. A mismatch fails the slice job with a plain reason, notifies `slice_failed`, holds the print job it was queued for with the same reason, and attaches nothing — the old plates stay in place. Old plates are never purged up front: the rewrite updates the entry's `source_sha256`, which makes old plates stale (inert, refused by the freshness gate) until the verified slice replaces each pair. Route B's `filament_override` (per-job override at send time) is defined in §A and §E.4a — it belongs to the bridge build (2026.1206.1802-filament-override); the dashboard UI to set it landed in 2026.1206.0372-route-b.

### E.4a Colour override at send time — Route B (2026.1206.0369-color-change + bridge 2026.1206.1802-filament-override)

On a queued job, "Colour override" — per filament position, pick the material + colour the printer should actually use. No re-slice: the G-code doesn't care about colour, only which AMS tray feeds each position. The dashboard stores the override on the job as `filament_override` (§A); at send time the bridge maps that position to a live AMS tray matching the OVERRIDE's material + colour, using the same matching as auto-remap (shade-insensitive, by colour name) — the user's override wins over the file's declaration. This is the same mechanism as the gift-wrap cutter print (file PLA #C12E1F → live PLA #FF0000), with a user-supplied mapping instead of a colour-name match.

Rules: override is per-job only — never stored on the file, never applied to other jobs, never silent: the job card shows it plainly, e.g. "Position 1: file says PETG Red → printing PETG White (your override)". Never invents a tray: if no live tray matches the override, the job holds naming the missing colour as the override (same `auto-remap-missing` hold behaviour as today). No override on a job = today's behaviour, unchanged. The bridge applies the override in memory only, at the auto-remap step, before the pre-send verifier — the verifier sees the remapped trays. Bambu only: a non-Bambu job has no AMS trays, so an override on it is inert. **Dashboard side landed in 2026.1206.0372-route-b: the job-card picker, the plain-words display, and `filament_override` in the farm-jobs payload (listed in CONTRACT.json `dashboard_serves`). Bridge 2026.1206.1803-queue-clearing gives `FarmJob` a named `filament_override` property and lists it in CONTRACT.json `bridge_reads`.**

### E.4b "Any color" — a colour that means any colour of the material (2026.1206.0373-queue-clearing dashboard + bridge 2026.1206.1803-queue-clearing)

On any colour picker for a print job (the Slicer form, a job's Slice / Re-slice, the job-card override picker), a position may be set to "Any color": the override entry carries the literal string `any` (lowercase) as its `colour`, and the material is REQUIRED. "Any" means: print this position in any colour of that material, decided at send time by remap — never at slice time. The file is never rewritten for an "Any" pick: the file's own colour stays as the slice placeholder, so slicing cannot error on it, and the 3MF, plates, and library entry are untouched.

At send time the bridge resolves each "any" position to a RANDOM colour among the live AMS trays holding that position's material (same tiered matching as auto-remap — shade-insensitive, by colour name, across AMS units). Named positions are resolved first and claim their trays; "any" positions are resolved second, against the trays left. A job may carry more than two "any" positions, and ALL of them must resolve to DIFFERENT colours (distinct colour names, not just distinct trays — two trays can hold the same colour). The pick is stable once made for a dispatch: the bridge caches the resolution per job and does not re-randomise on every poll; it re-resolves only if the picked tray is no longer available. If no free tray of that material exists, the job holds naming the missing MATERIAL plainly (never a colour), e.g. "position 1 (any PETG) has no free PETG tray". The bridge reports the resolved colour per "any" position in the started / file_parsed farm job-report `reason` as one line per position in the exact form `position 0 (any PETG): tray A3 (PETG White)` (positions 0-based, same base as `filament_override`); the dashboard records it on the job as `remap_resolved` and the job card shows it in plain words, e.g. "Position 1: any colour → printing PETG White". Before any resolution the card shows "Position 1: any colour (PETG — decided at send time)". Colour matching still groups by colour NAME, brand doesn't matter; "any" never means a specific brand or hex. Bambu only, like the rest of Route B.

### E.4c Position numbering — wire 0-based, human-facing 1-based (2026.1206.0373-queue-clearing dashboard + bridge 2026.1206.1803-queue-clearing)

Filament positions have two numberings and they must never be confused. On the WIRE (`filament_override` keys, the structured remap token, `expected_filaments` order, slice-job filament lists) positions are 0-based, in file/project order: position 0 is the file's first filament. In every HUMAN-facing label on both sides (job-card picker rows, plain-words display, hold reasons, bridge error/hold text) positions are 1-based: the same filament is "Position 1". The structured remap token `position 0 (any PETG): tray A3 (PETG White)` stays 0-based — it is a machine token the dashboard parses by regex — and the dashboard renders it 1-based on the card. The live Dec 6 mismatch that forced this rule: the dashboard picker numbered by file order (Filament 1 = PLA Black, Filament 2 = PLA Red) while the bridge called Red "filament position 1 (PETG Red)". A bridge hold/error message must name one consistent source for the material: the FILE's declared type for that position (see §E.4d) — never the override's material mixed with the file's colour.

### E.4d Never mix filament types (Marlena, Dec 6, 2026 — standing rule; 2026.1206.0373-queue-clearing dashboard + bridge 2026.1206.1803-queue-clearing)

An "Any" position resolves to a random colour among live trays of THAT position's declared material type ONLY; a plate's positions must never end up mixed types (never one PETG + one PLA in the same plate/job). Consequences, enforced on both sides: an "Any" pick is colour-only within the position's effective (file-declared) type — the type is fixed by the file and is not user-changeable to a different type; an override to a different type than the file declares for that position is refused (dashboard `set_filament_override`, error `c3d_override_mixed_types`) or never offered; auto-remap never remaps a model position across types; a Route A colour change whose picked positions span two base types is refused (`c3d_color_mixed_types`) before anything is rewritten. Base-material comparison (so "PLA SnapSpeed" still counts as PLA) is the rule everywhere — the dashboard's `ams_material_base` and the bridge's equivalent. Colour-name resolution for off-table hexes: a hex the stocked table does not know is named by nearest-colour hue bands (Orange 15–45°, Yellow 45–80°, Green 80–170°, alongside the existing Red/Blue/Black/White bands) — so a live U1 head holding PETG #1B5E20 is "Green" and a job wanting green PETG can match it. Teal/cyan (170–200°) and purple/magenta (260–345°) and pale-red pink stay deliberately unmapped (never guessed). If the file's own places disagree on type (the live alphabet file: `project_settings.config` says PLA/PLA while `<basematerials>` says PETG White / PETG Black), the type used for Any resolution is the FILE's declared type as read from `project_settings.config`, and the disagreement is flagged (dashboard `filament_type_disagreement_for_file`) — the file is repaired via Route A, which rewrites all three places consistently. The ONLY exception to never-mix-types is supports (§E.4e).

### E.4e Supports — file-defined honor, deliberate-only, gray-out UI (Marlena, Dec 6, 2026 — standing rule; 2026.1206.0373-queue-clearing dashboard + bridge 2026.1206.1803-queue-clearing)

A support structure may use a different filament type from the model, but ONLY when the file itself defines it or the user deliberately selects it. Never automatic, never by default, never by auto-remap, never by an Any pick, never by fallback. If no support material is deliberately chosen and the file defines none, supports use the model's type. The existing "support on by default" behaviour is untouched — this rule is about the support MATERIAL type, not whether supports are on.

File-defined: when the 3MF itself defines a support filament whose type differs from the main print's type (`Metadata/project_settings.config`: `support_filament` index, `support_interface_filament`, `filament_is_support`, `enable_support` — read by dashboard `read_3mf_support_filament`), auto-slice slices with that support type and auto-map maps it to a live tray of that support type (naming the missing type plainly if no tray holds it). A file-defined different support type is NEVER flattened back to the model type — a Route A colour change that would do so is refused (`c3d_color_support_type`). The slice job carries the support choice as `support_material` / `support_color` / `support_explicit` / `support_source` (§E.1): `support_source` is `file` when the file defines it, `user` when deliberately picked, `model` otherwise; `support_explicit` is true only when the support type differs from the model's. Changing colours for supports adds a LOT of print time (purges and swaps on every support change), so the system never introduces a support colour/type change that was not already in the file or deliberately selected — the file is the source of truth for supports, consistent with the standing rule that a file's own support settings win over the preset.

UI (slicer form + job Slice / Re-slice form): support colour can be Any or a specifically defined colour (same "Any" + specific colours as model positions). GRAY-OUT RULE: the support colour field is GRAYED OUT (disabled) unless the support filament TYPE is set to a different type from the model's main filament type. If the support type matches the model type, there is nothing to choose — supports just use the model's filament — so the colour field stays disabled and cannot confuse anyone. Only when the user deliberately picks a different support type does the support colour field become active. Flow: support type defaults to the model's type (field grayed out) → user deliberately changes support type to something different → support colour field activates → user picks Any or a defined colour. The intentional-selection rule above still applies: a different support type only ever happens by deliberate user choice (recorded as `support_explicit` + `support_source: user` on the slice job) or by the file's own definition (`support_source: file`).

### E.4f U1 RFID duplicate claim (Marlena, Dec 6, 2026; 2026.1206.0373-queue-clearing dashboard + bridge 2026.1206.1803-queue-clearing)

When two U1 toolheads claim the SAME spool, the dashboard HOLDS instead of guessing, naming the conflict plainly, until the operator sets the toolhead's filament on the printer card (the correction is the clearing step — a power cycle does not clear this read, proven Dec 6, 2026). The rule uses the RFID tag UID (`tag_uid` on `ams.slots[]`, §D), not just material+colour: the same non-empty RFID tag UID reported on two toolheads = one physical spool claimed twice = impossible = stale read → hold, naming both toolheads and the spool; a toolhead with NO tag (generic spool) reporting the exact material+colour of another head's RFID-tagged spool = it inherited that head's identity → hold, naming it. It must NOT hold on genuine duplicates: two different spools of the same filament (different tag UIDs, or both untagged) are normal and never hold — same as the Dec 5 AMS duplicate rule. `''` and `'0000000000000000'` both count as no tag. U1-only (Bambu AMS slots carry no per-slot tag UIDs in this report). Live case (Dec 6): U1 toolhead 3 is red generic PLA (no tag), toolhead 4 is the white RFID Snapmaker spool — both reported "PLA SnapSpeed White"; after this fix that state surfaces as a named conflict hold, not two white heads. The bridge half (per-toolhead merge, diagnosis B5) may share the root; the dashboard hold is the part that stops the system believing the lie in the meantime.

### E.5 Bridge slice service — LAN HTTP API (2026.1128.1774-bridge-slice-service; transport replaced with plain sockets in 2026.1129.1775-slice-service-no-elevation)

The bridge runs its own slice service on the shop LAN (default port **8092** — 8090 is the AllMyPrinters agent, 8080 its slicer). It is the same slice engine the dashboard poller uses (`SliceEngine`: one slice at a time across both front-ends, shared gate), exposed over HTTP so a LAN caller (the dashboard, a phone on the shop Wi-Fi) can slice a model file directly. It does NOT replace the dashboard slice jobs (§E.1–E.2): the poller path is unchanged, and the service's output goes through the same verification, thumbnail render, and gram plan as a poller slice. Own code throughout — the behavior matches the AllMyPrinters slicer's features to a minimum, but no AllMyPrinters code is used or copied (their slicer repo is AGPL-3.0).

**Auth.** Every route except `/health` and `/version` requires header `X-C3D-Api-Key` with the bridge's dashboard API key (the same key the bridge reports with — `bridge-key.txt`, DPAPI). The comparison is constant-time. No key stored on the bridge → the service does not start. There is no other auth, no account, no telemetry.

**Binding.** Plain TCP sockets — no `HttpListener`, no URL reservation, no elevation needed (2026.1129.1775-slice-service-no-elevation replaced the `HttpListener` transport, which required a URL ACL a non-elevated Admin token cannot hold — the `netsh http add urlacl` reservation was proven not to fix it). `loopback` binds `127.0.0.1` only; `lan` (default) binds `0.0.0.0`, which covers every interface including after a DHCP move, so no rebind is needed — a liveness check restarts the listener if it dies. Config: `slice_service_enabled` (default true), `slice_service_port` (default 8092), `slice_service_bind` (`loopback`|`lan`, default `lan`). The installer adds a Windows Firewall rule for the port (Private profile, TCP inbound, the bridge exe) after publish — warn-and-continue on failure.

**Jobs.** `slice_job_id` is `svc-` + 12 hex chars. A job's body is the raw model file (STL / 3MF / G-code, 100 MB cap, streamed to disk, never held in memory whole). Settings arrive as query params: `slicer` (`orcaslicer` / `snapmaker-orca` / `bambu-studio`), `target_model`, `plate` (0 = all plates), `quantity` (≥1; >1 needs a specific plate), `target_tool` (0–3), `filament_ids` (comma-separated 1–4), `preset_printer` / `preset_process` / `preset_filament` (bare file names under the slicer presets folder; `filaments` may repeat for multi-filament), `x_<key>` expert settings (validated against the flattened process preset; unknown keys dropped and reported). Validation is fail-fast (400) before anything is queued: unknown slicer, unconfigured slicer exe, bad plate/quantity/tool, missing presets folder, preset not found, >4 filaments, quantity >1 on all plates, a 3MF that fails inspection, a G-code upload that fails inspection. A multi-filament 3MF with no `filament_ids` does NOT queue — it waits in status `mapping` for `POST /slice-jobs/{id}/map` (see below). A G-code upload skips the slicer entirely (validate → thumbnail → done). Jobs are kept 24 h, then deleted by the retention sweep (hourly); a job `slicing` at startup restarts as `failed: interrupted`, queued/mapping jobs re-register.

**Status values.** `queued` / `mapping` / `slicing` / `done` / `failed` / `cancelled`. `job_error` is the failure reason; `error_kind` is `bed` (plate empty / nothing fits), `fit` (overflow / partially outside the printable area), or `error` (anything else).

**Routes.**

| Route | Method | Notes |
|---|---|---|
| `/health` | GET | No auth. `{ok, version, slice_service, queued}`. The self-test probes this on 127.0.0.1 within 2 s. |
| `/version` | GET | No auth. `{name, api: 1, version, features: [...], slicers: {orcaslicer, snapmaker-orca, bambu-studio: bool}}`. |
| `/machines` | GET | Machine profiles from the presets folder (`type == "machine"`), with vendor by name prefix. Empty list when no presets folder — never an error. |
| `/printer-info?model=` | GET | `{name, vendor, file, bed: [W, D, H] mm \| null, nozzles: [...], pause: bool, materials: [...]}`. 404 when no profile matches. |
| `/xdef?vendor=&machine=` | GET | Flattened machine profile (`inherits` resolved) + best-matching process preset temps (`process_temps`, null when no process preset matches by name). 404 when no machine profile matches. |
| `/slice-jobs` | POST | Raw model body; 202 `{slice_job_id, status}` (+ `reason` + `filaments` when `mapping`). |
| `/slice-jobs` | GET | `[{slice_job_id, status, created_at}]`, newest first. |
| `/slice-jobs/{id}` | GET | Full record: status, reason, error_kind, slicer, target_model, file_type, file_bytes, presets, plate, quantity, target_tool, expert_settings, filament_ids, inspection (3MF: plate_count, extruders_on_plate, filament_types/colours, painted_supports/colours, tool_changes_by_layer, off_plate_objects), x_dropped, plate_temp_filled, plate_temp_note, grams, minutes, layers, nozzle_mm, gram_plan, thumbnail_format/size, created/started/finished times, output_bytes. |
| `/slice-jobs/{id}` | DELETE | Cancel: queued/mapping → `cancelled`; slicing → cancel token kills the slicer. |
| `/slice-jobs/{id}/gcode` | GET | The sliced output: plain G-code (thumbnail block injected when rendered) or the real `.gcode.3mf` plate. 404 until `done`. |
| `/slice-jobs/{id}/thumbnail.png` | GET | Largest rendered PNG. 404 until rendered. |
| `/slice-jobs/{id}/thumbnail.qoi` | GET | Largest rendered QOI. 404 until rendered. |
| `/slice-jobs/{id}/preview` | GET | Gzipped PSV3 preview binary (per-layer polylines; the compact preview format — stats live on the job GET, not here). 404 until rendered. |
| `/slice-jobs/{id}/suggest-map?printer=` | GET | Weighted filament→slot suggestion from the printer's live AMS state: per filament `{filament_index, material, color, slot, score, alternatives: [{slot, score}], ambiguous}`. Scoring: weighted RGB distance (2/4/3) + saturation difference + 1000 material-family mismatch + 3000 taken slot + 200 empty slot; unknown color = max distance 765. A suggestion whose best and second-best scores are within 50 is `ambiguous` — the dashboard holds (0291 ambiguity-hold), never guesses. 400 when the job carries no filament information; 404 when no live slot state exists for the printer. |
| `/slice-jobs/{id}/map` | POST | Body `{"filament_ids": "1,2", "printer": "<name>"}`. Only in `mapping` status; the printer must match the job's target model; 1–4 positions. Moves the job to `queued`. |

**3MF inspection (before slicing).** Only the chosen plate's objects/extruders are read (part extruder wins, default 1); painted supports/colors are found by streaming the `.model` XML in 1 MB chunks (`paint_supports=` / `paint_color=` / `mmu_segmentation=`); off-plate objects are listed; config entries over 8 MB are never read. A bare model 3MF (no configs) inspects as one plate, extruder 1 — not a failure. Only "not a zip" and "no objects on the chosen plate" fail.

**G-code upload inspection (before queueing).** Head + tail 256 KB are read: the file must carry G/M command lines and no NUL bytes in the first 4 KB; tools come from `^T<n>` lines (Bambu sentinels excluded); `printer_model` / `filament_type` are read from the header/footer. More than one tool → refused as `gcode_multi`. A printer mismatch against `target_model` is refused with both names.

**Thumbnails.** Sliced G-code is parsed into a per-layer polyline preview (PSV3), rendered by a Z-buffer rasterizer (front-top oblique view, per-filament colors, directional light, edge darkening), and emitted as PNG + QOI at the profile's requested sizes (JPG asks fall back to PNG — no JPEG encoder in v1). The largest PNG is injected into the plain-G-code header in Orca format (`; THUMBNAIL_BLOCK_START` … `; thumbnail begin WxH <bytes>` … `; THUMBNAIL_BLOCK_END`, after `; HEADER_BLOCK_END`); an existing block is left alone. A Bambu plate's bytes are never touched — the thumbnail is served by the field/endpoint only. A thumbnail failure never fails the slice.

**Gram plan.** From the G-code footer `filament used [g] = a, b` per extruder (fall back to the total on the first slot); 0 g entries dropped; same slot used by two filaments summed. Served on the job GET and on the dashboard slice report (§E.2).

**Self-test.** `slice_service` check: `skip` when disabled in config; `fail` when it should be running and is not, or when `/health` does not answer 200 within 2 s on 127.0.0.1.

**Out of scope for this build.** JPEG/WebP encoders; layer-slider 3D preview (the bridge returns the PSV3 binary; the dashboard viewer is a later build); model search / library / print log; Obico/spaghetti detection; Docker; remote relay; phone pairing; prime-tower spot retry; scale-it-yourself; 3MF→STL geometry fallback; the /ha bridge-API redesign; the mock printer fleet; plate PNG entries in the Bambu packager (follow-up — the packager still writes no `plate_1.png` / `top_1.png` / `pick_1.png` / `plate_1_small.png`); any change to dispatch, AMS gates, remap, plates, or the U1 Moonraker flow.

## F. Controls & printer moves

### F.1 Controls — GET /wp-json/c3d-shipping/v1/farm/controls, POST /farm/control-report

Controls served (envelope `{ controls }`); the bridge reads the fields below.

| Field | Values / notes |
|---|---|
| printer_ip | |
| printer_name | |
| printer_serial | String, the serial-key of the printer the control is for (2026.1206.0382-serial-matching). Bambu: the factory serial. Snapmaker: the Moonraker hostname (`lava` for the U1). Present on every control intent; `''` when no serial is known — never guessed, never a fallback to name or IP. The bridge matches the control by this serial first, falling back to name/IP only when it is empty (an older dashboard's intent). The dashboard resolves it serial-first at record time: the caller's serial when passed, else the live farm row's serial when a row matches, else `''`. |
| command | `home` / `lights` / `lights_off` / `power` / `reboot` / `load_filament` / `unload_filament` / `ams_dry_start` / `ams_dry_stop` / `set_temp` / `set_fan` / `set_speed` / `set_flow` / `skip_object` / `exclude_object` / `clear_error` / `calibrate` / `set_z_offset` / `motors_off` / `set_filament_record` / `emergency_stop` / `restart` / `firmware_restart` / `raw_gcode` / `set_filament` / `bed_clean` / `install_slicers` / `firmware_push` |
| set_at | MySQL time string |
| set_unix | Unix seconds |
| tray_index | Integer, 0-based. Bambu: AMS tray. U1: toolhead — the U1 is a 4-toolhead parallel toolchanger (`extruder`, `extruder1`–`extruder3`), tool N sources slot N directly, fixed 1:1 (T0–T3 ↔ slots 1–4); `tray_index` names the toolhead. `null` = unspecified. Present only with `load_filament` / `unload_filament` / `set_filament_record` / `set_filament` (Bambu: `tray_index` 0–3 = AMS slot, 254 = external spool). |
| material | Free text, the spool's material for a load (e.g. `PETG`). Empty for an unload. Present only with `load_filament` / `unload_filament` / `set_filament_record` / `set_filament` (the material to set on the tray — PLA / PLA-CF / PETG / ABS / ASA / PC / PA / PA-CF only; anything else, including TPU, is refused by the bridge, never guessed). |
| color | The spool's color. For `load_filament` / `unload_filament`: free text, the spool's color name (e.g. `Black`). Empty for an unload. For `set_filament_record`: HEX (`RRGGBB`, optional leading `#` or trailing alpha — stored normalized as 6-digit uppercase) — the U1's record takes RGBA (`SET_PRINT_FILAMENT_CONFIG`) and the bridge refuses a color name outright, so the dashboard refuses a name here too instead of letting it fail on the printer. The form offers the dashboard's known colors as a datalist (name shown, hex sent). For `set_filament`: HEX (`RRGGBB` / `RRGGBBAA`, optional leading `#`) — the MQTT command needs RRGGBBAA; a color NAME is refused outright by the bridge (it must not guess name→hex — Bambu black is `161616FF`, not `000000FF`), so the dashboard refuses a name here too instead of letting it fail on the printer. The form offers the dashboard's known colors as a datalist (name shown, hex sent). Present only with `load_filament` / `unload_filament` / `set_filament_record` / `set_filament`. |
| spool_label | Free text, the tracker-type label the operator picked (e.g. `Sunlu PETG Black`) — informational, recorded in the control intent. Present only with `load_filament` / `unload_filament`. |
| dry_material | Free text, the filament material the operator picked for drying (e.g. `PLA`). Present only with `ams_dry_start`. The dashboard never sends a temperature — the bridge resolves it from Bambu's own drying presets (PLA 45 °C, PETG 65 °C, PP 60 °C, PE 45 °C, everything else 65 °C; 12 h default). |
| dry_duration_hours | Integer hours for the drying run (1–24; 12 default). Present only with `ams_dry_start`. The bridge sends `duration` in hours on the MQTT command. |
| dry_rotate | Boolean, whether the AMS turns the spool during drying. Present only with `ams_dry_start`. Default off. The MQTT command carries `rotate_tray` — Bambu Studio's own panel has no rotation switch, but the command does, so the dashboard offers it. |
| dry_ams_id | Integer (0-based) or null, the AMS unit the dry targets. Present with `ams_dry_start` and `ams_dry_stop` (2026.1204.0352-per-unit-dryer + bridge 2026.1204.1797-per-unit-dryer). Null = the bridge picks the unit by material (start) or stops whichever unit is drying (stop). The dashboard serves it from the modal's unit picker (start) and the per-unit End button (stop); the bridge reads it as `FarmControl.DryAmsId` / `dry_ams_id`. |
| heater | String, the heater a `set_temp` targets. Bambu: `nozzle` / `bed` / `chamber` (chamber is X2D only — the P2S has no heated chamber). U1: `extruder` / `extruder1` / `extruder2` / `extruder3` / `heater_bed` (explicit heater name, never an implicit tool index). Present only with `set_temp`. |
| target_temp | Integer °C for a `set_temp`. Dashboard ceilings: Bambu nozzle 300, bed 120, chamber 65; U1 extruder 300, bed 120. The bridge re-clamps to the heater's own config maximum (`max_temp` from the printer's config). No-wait form only — never M109 / M190 outside load/unload. Present only with `set_temp`. |
| fan_percent | Integer 0–100 for a `set_fan` (part-cooling fan only). The bridge converts percent → 0–255, never the dashboard. Present only with `set_fan`. |
| speed_preset | Integer 1–4 for a Bambu `set_speed`: 1 silent · 2 standard · 3 sport · 4 ludicrous. No arbitrary percent on Bambu. Present only with `set_speed` on Bambu. |
| speed_percent | Integer 50–150 for a U1 `set_speed` (M220). The dashboard clamps 50–150%; the bridge re-clamps. Present only with `set_speed` on the U1. |
| flow_percent | Integer 50–150 for a U1 `set_flow` (M221). Present only with `set_flow` (U1 only). |
| obj_list | Integer array for a Bambu `skip_object`: object ids from the sliced plate's own object list, never typed. Present only with `skip_object`. |
| object_name | String for a U1 `exclude_object`: an object name from the sliced plate's own object list, never typed. Present only with `exclude_object`. |
| calibration_option | Integer bitmask for a Bambu `calibrate`: 2 bed leveling · 4 vibration · 8 motor noise cancellation, OR'd (CORRECTED 2026.1207-calibration-controls: the 1759 text said "8 flow" and was wrong — bambulabs_api, bambu-rs, and Bambu's own Printer Calibration Guide all agree bit 3 is motor noise; flow dynamics calibration is a separate routine, never a bit of this command). Absent / null = the full run (14: all three routines). Present only with `calibrate`. |
| z_adjust | Decimal −0.2…+0.2 mm for a U1 `set_z_offset` (SET_GCODE_OFFSET Z_ADJUST, MOVE=1). Small steps only. Present only with `set_z_offset`. |
| gcode_line | Free text, ONE raw G-code line as the operator typed it (e.g. `M106 S128`). Present only with `raw_gcode`. Served by the dashboard from 2026.1123.0261-u1-console-nozzle-display as a named FarmControl property (CONTRACT.json bridge_reads / dashboard_serves); the bridge carried it via extension data in 2026.1123.1761-u1-raw-gcode-nozzle-detect only because the dashboard half did not exist yet. The bridge NEVER executes the line unchecked (see the execution paragraph below): it validates first and refuses with a plain reason. |
| firmware_url | HTTPS URL of the `.bin` to install — the release asset URL from the Paxx GitHub release (e.g. `https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/rolling/U1_extended_2.1.2-paxx12-develop-8e851cf_upgrade.bin`). Present only with `firmware_push`. The printer downloads the file itself, direct from the release host (§F.16); the file is never transferred through the bridge or the server. The dashboard refuses any URL whose host is not `github.com` on this repo's releases path — never a pasted or hand-built URL. |
| firmware_version | String, the target firmware version (e.g. `2.1.2-paxx12-develop-8e851cf`). Present only with `firmware_push`. The dashboard shows `done` only when the printer's reported version equals this value after the reboot. |
| firmware_sha256 | String, 64 lowercase hex characters — the SHA256 of the `.bin` from the release's Checksums table (falling back to the asset digest when the table has no row for the file; the two must agree when both exist, or the file is refused). Present only with `firmware_push`. The printer verifies the downloaded file against it before installing; a mismatch fails the push and installs nothing. |
| firmware_size | Integer bytes, the expected size of the `.bin` from the release (e.g. `256363050`). Present only with `firmware_push`. The printer verifies the download is at least 50 MB and exactly this size when given; a mismatch fails the push and installs nothing. |
| firmware_profile | `extended` / `extended-afc` / `extended-multiace` (default `extended`). Which Paxx build profile the `.bin` is. Present only with `firmware_push`. Must match the profile in the asset filename (`U1_<profile>_*_upgrade.bin`). |
| firmware_channel | `stable` / `testing` / `develop`. Which Paxx release channel the version came from. Present only with `firmware_push`. `stable` = latest non-prerelease; `testing` = latest tagged pre-release (the `rolling` tag is never testing); `develop` = the `rolling`-tagged pre-release, always the tip of develop. |
| rollout_id | String, the dashboard rollout this push belongs to (e.g. `fwr_1796531441_a1b2c3`). Present only with `firmware_push`. The bridge reports it back with every progress report so the dashboard can file the report on the right rollout. |

Control report sends: `printer_ip`, `command`, `ok` (boolean), `detail` (free text). For `firmware_push` the report also sends `status` (one of `firmware_downloading` / `firmware_verifying` / `firmware_installing` / `firmware_rebooting` / `firmware_done` / `firmware_failed`) and `rollout_id`. A progress status (`firmware_downloading` … `firmware_rebooting`) is a progress report, not a completion: the dashboard updates the printer's push state and keeps the control pending. Only `firmware_done` / `firmware_failed` complete the control. Response: `{ ok: true }`.

**Gating (2026.1122.0257-printer-controls).** Three layers: (a) the dashboard hides or disables a control with a reason when the printer's last known state forbids it; (b) the admin-post handler re-checks the state before recording the intent; (c) the bridge re-reads the LIVE state at execution and refuses on the spot. Availability: `lights` / `lights_off` / `power` any state, either brand; `emergency_stop` any state, U1 only (Bambu has no equivalent — Cancel/`stop` is the abort); `home` idle only, behind `home_power_allowed` (A7, approved Nov 22, 2026 — the dashboard serves `home_power_allowed: true` in machine-config, contract §Q.1; the bridge reads its local bridge-config value until the bridge build maps the wire field); `power` renders but has NO execution path on any brand (no smart-plug decision) — the bridge reports "not supported", never executes; `reboot` / `restart` / `firmware_restart` idle or error only; `load_filament` / `unload_filament` / `set_filament_record` idle only; `set_filament` idle only (Bambu); `bed_clean` after a finished print (Bambu — only while `bed_clean_state` is `awaiting_confirm`, or idle/error when no state was reported); `ams_dry_start` idle only (Bambu) — per-unit since 2026.1204.0352-per-unit-dryer: idle, or printing/paused when a unit is named that is not the running print's unit and is not drying (a start with no unit named while printing is refused; a start on the print's own unit is refused; the bridge re-checks live at execution), `ams_dry_stop` any state (Bambu); `set_temp` / `set_fan` idle or printing; `set_speed` / `set_flow` / `skip_object` / `exclude_object` / `set_z_offset` printing only; `clear_error` error only (Bambu); `calibrate` idle only (Bambu + U1, since bridge 2026.1207.2349-calibration-controls); `motors_off` idle only (U1); `raw_gcode` idle or printing, either brand, only when the bridge lists `raw_gcode` (1761+) — the dashboard refuses a refused line with the reason instead of queuing it. `firmware_push` idle only, U1-on-Paxx with SSH reachable only (see §F.16): the dashboard offers it only for an eligible printer, queues it only from the confirm screen, and the bridge re-checks idle via Moonraker immediately before executing and refuses with a plain reason otherwise — also while the bridge itself is mid-update. No control starts a print or touches a job's gates. A control is never reported as worked until the bridge confirms it through control-report. (2026.1122.0258: `ams_dry_start` gains its layer-2 idle gate + a real capability check in the admin handler — a start on a printing printer, or against a bridge older than 2026.1120.1758, is refused with the reason instead of queuing; `reboot` and `lights` gain their layer-2 gate the same way, and `ams_dry_stop` gains a layer-2 Bambu-only brand gate. The Home display follows the live `home_power_allowed()` flag — approved Nov 22, so the card shows Home enabled in plain text, never as gated on an undecided decision.)

**New-command execution (2026.1122.0257-printer-controls, bridge half).** Bambu (MQTT `device/{serial}/request`): `lights_off` = `system ledctrl`, `led_node: chamber_light`, `led_mode: off` + the same four timing fields as the ON form, verified against `lights_report` the same way as ON; `set_speed` = `print_speed` with `param` = preset string; `skip_object` = `print skip_objects` with `obj_list`; `clear_error` = `print clean_print_error`; `set_temp` = `print gcode_line` `M104` / `M140` / `M141` (chamber X2D only), clamped 300 / 120 / 65; `set_fan` = `gcode_line` `M106 S<0-255>` / `M107`; `calibrate` = `print calibration` with `option` = bitmask (2 bed leveling · 4 vibration · 8 motor noise cancellation, OR'd; null = full run 14 — see the calibration_option row above). U1 (Moonraker, port 7125): `calibrate` = home (G28, verified homed) then `BED_MESH_CALIBRATE PROBE_COUNT=11,11` + `SAVE_CONFIG`, then `SHAPER_CALIBRATE` + `SAVE_CONFIG` (bridge 2026.1207.2349-calibration-controls — the mesh form is Snapmaker Orca's own start G-code per Snapmaker's wiki; the shaper command is proven on the U1 by the triage #913 log; completion is observed from Moonraker's `/server/gcode_store` for Klipper's own lines, never from print_stats, which does not change during a calibration macro). The U1's Multi-toolhead Offset Calibration and Dynamic Flow Calibration have NO public G-code entry point and are NOT run by `calibrate` — both stay touchscreen-only on the printer. `lights_off` = `SET_LED LED=cavity_led WHITE=0`; `set_temp` = `SET_HEATER_TEMPERATURE HEATER=<name> TARGET=<temp>`; `set_fan` = `M106 S<0-255>` (primary fan; named fans held until probed); `set_speed` = `M220 S<percent>`; `set_flow` = `M221 S<percent>`; `emergency_stop` = `POST /printer/emergency_stop` (immediate; never M112 through `/printer/gcode/script` — a queued M112 sits behind the G-code queue); `restart` = `POST /printer/restart`; `firmware_restart` = `POST /printer/firmware_restart`; `exclude_object` = `EXCLUDE_OBJECT NAME=<name>` (only when `[exclude_object]` is configured); `set_z_offset` = `SET_GCODE_OFFSET Z_ADJUST=<adjust> MOVE=1`; `motors_off` = `M84`; `set_filament_record` = `SET_PRINT_FILAMENT_CONFIG` for the named toolhead (idle only, after a physical load the operator confirms; two-click confirm). Every new command is first-use verification on its printer: the bridge reports the printer's answer honestly either way, and a rejected command fails the control, never claims success.

**Calibration lifecycle (2026.1207.2349-calibration-controls, bridge half).** A `calibrate` control report's `ok` means the printer ACCEPTED/STARTED the run, never that it finished — completion is observed afterwards and reported on the status push. While a run is in progress the bridge sends `calibrating: true` on that printer's status push; on success it stamps `last_calibration_unix` (UTC epoch of completion) and clears `calibration_error`; on failure it keeps the last success time, sets `calibration_error` to the plain reason, and reports the failure via the control-report path. The bridge also refuses every other control on a calibrating printer (except `emergency_stop`, which has no state gate by design) and holds new jobs on that printer with the hold key `calibrating` — the printer reports "idle" during a run on both brands, so live-state gates alone would let a load/home/temp control collide with the moving toolhead. Completion signals: Bambu — no explicit "calibration finished" MQTT signal exists, so the bridge watches the printer leave idle and return to idle (up to 45 minutes; never leaves idle within 10 minutes = did not start; an error state fails the run at once) and documents this as an approximation, never a guarantee. U1 — each step is observed from Moonraker's `/server/gcode_store` for Klipper's own completion lines (`Bed Mesh state has been saved to profile`, `Shaper calibration data written to`); a step that never produces its line within 15 minutes fails, and an unreadable gcode store for the whole wait fails as unobservable, never claimed complete. The bridge persists only the OUTCOME (last success time + last error) to `calibration-state.json` beside bridge-config.json; an in-flight run is NOT persisted — after a bridge restart `calibrating` restores as false and the dashboard keeps its maintenance note because `last_calibration_unix` is not fresh. The dashboard owns the maintenance note: it sets the note when calibration is queued/started and clears it on a success report (or on observing `calibrating` false + fresh `last_calibration_unix`); it keeps the note on failure. The dashboard also serves, per printer in the machine-config `printers[]` array (contract §Q.1, §F.47), `auto_calibration_enabled` (bool), `auto_calibration_interval_days` (14), and `maintenance_mode` (bool) — the dashboard owns the 14-day trigger and queues a `calibrate` control when a printer is due and idle; the bridge NEVER invents its own 14-day timer. Per the canonical contract the bridge does NOT read these settings yet (same precedent as `debug_capture_minutes` / `home_power_allowed`): the parser is staged in `DashboardClient.cs`, harness-pinned, for the future build that wires machine-config `printers[]`.

**Set filament + bed clean (2026.1202.1785-fleet-hub-parity, bridge half).** Bambu (MQTT `device/{serial}/request`): `set_filament` = `print ams_filament_setting` with `ams_id` / `tray_id` / `slot_id` / `tray_info_idx` / `setting_id: ""` / `tray_color` (RRGGBBAA) / `nozzle_temp_min` / `nozzle_temp_max` / `tray_type` — verified against intercepted Bambu Handy traffic (Home Assistant Bambu Lab X1/X1C MQTT thread), OpenBambuFarmAPI farm-mqtt.md (observed live traffic decrypted from live GUI actions), the bambu-mqtt-generator PyPI page (payloads extracted from Bambu Studio source, validated against real printers), and Fleet Hub API §4.5. Verified material table (generic codes, correct for third-party Sunlu/Creality spools): PLA GFL99 190–250, PLA-CF GFL98 190–250, PETG GFG99 220–260, ABS GFB99 240–270, ASA GFB98 240–270, PC GFC99 260–280, PA GFN99 270–300, PA-CF GFN98 270–300. Anything else is refused, never guessed (TPU's code GFU99 is known but its temp range was never verified). RFID GUARD, in code: a tray whose live `tag_uid` is non-zero is RFID-authenticated and the edit is refused — the bridge resolves the live tray from a fresh status read and refuses on the tag, never on a stale value. The external spool is the SAME command with `ams_id` 255 / `tray_id` 254 / `slot_id` 0 (the captured BambuStudio→X1C exchange, OpenPrintHQ commit 7596725550, says external = 255/254/0; the Fleet Hub doc §4.5.1 and farm-mqtt.md disagree on the tray id, so 255/254/0 is the build's choice and first use is verification — a rejection fails the control honestly). No RFID guard applies to the external spool: the external holder has no reader, so no `tag_uid` exists for the virtual tray. `bed_clean` = `print bed_clean`, no params — verified in OpenBambuFarmAPI farm-mqtt.md's device-control table (observed control, decrypted from live GUI actions on a farm-mode C12 printer; first use on a LAN-only P2S/X2D is verification), corroborated by Fleet Hub API §4.4b and the demo `device_clean_bed.py` (Hub HTTP only — NOT the MQTT transport). The bridge gates `bed_clean` on a FRESH status read: the printer must be FINISHED or FAILED, else refused naming the live state. Every new command is first-use verification on its printer, same as above. DASHBOARD DONE (stage-2, 2026.1202.0322-fleet-hub-parity): the filament-set form (AMS tray A1–A4 or external spool, verified materials only, hex color only, RFID-tagged trays refused up front) and the Confirm bed clear button send these controls; the admin handler gates + validates before dispatch, and the bridge re-checks live state at execution.

**Install slicers (2026.1203.1790-install-slicers, bridge half; Marlena, Dec 3, 2026: "The bridge should have a install Slicers function").** `install_slicers` is a MACHINE-level control, not a printer control: it names no printer, so the bridge handles it before resolving a printer adapter, and it reports through the normal control-report path with the control's `printer_ip` — falling back to the first configured printer's live/configured IP when the control carries none (a control-report 400s without an IP), and to the error report only when no printer exists at all. The bridge downloads the latest official installer for each of the three slicers from their GitHub latest releases (Bambu Studio `bambulab/BambuStudio`, OrcaSlicer `OrcaSlicer/OrcaSlicer`, Snapmaker Orca `Snapmaker/OrcaSlicer`), fetched with `curl.exe` (built into Windows 10/11) and falling back to .NET HttpClient only when curl.exe is missing; a curl failure is reported honestly, never silently retried. The downloaded file is verified (exists, ≥ 1 MB) before it runs — a failed verification fails that slicer only, and the install continues with the others. Each installer runs silently (NSIS `/S`, `/D=<dir>` last and unquoted) into the dashboard default location (the same `slicer_default_locations` the installer script uses: Bambu Studio to `D:\C3D-Tools\Slicers\BambuStudio`, OrcaSlicer and Snapmaker Orca to `C:\Program Files\<Display>` unless bridge-config.json already records a different path) — NEVER into the bridge folder. The bridge discovers the installed exe afterwards and writes/updates its path in bridge-config.json (`slicer_bambu_studio_path` / `slicer_snapmaker_orca_path` / `slicer_orcaslicer_path`) only when the configured path is blank or points at a missing exe. A slicer already present at the latest version is left alone (no download); when either version is unreadable the installed copy is left alone with the reason — the bridge never spends a large download on a version it cannot prove is newer. Nothing is ever deleted: no slicer, no slicer folder. The install runs on a background task (one at a time — a second intent while one runs is logged and left for the running install to report) with a cancellation token of `None`, so a worker restart never kills an NSIS install mid-run. One control-report line per slicer when finished: `installed` / `already_present` / `failed` with the reason; a failure also goes to the error report (`install_failed`, source `install`, §Q.4). The same installer runs from the tray ("Install Slicers" menu item) and from `C3DBridge.exe --install-slicers` (one console line per slicer, exit 0 when all three are installed or already present, 1 when any failed). The bridge lists `install_slicers` in its status `capabilities` (§D.1); the dashboard reads that first for the Install Slicers button. DASHBOARD STILL OWED (next build): `install_slicers` in `control_commands()` + the Install Slicers button — the 0326 dashboard does not serve the command yet, so the bridge half is ready and the contract defines the name first.

**Bed-confirm hold (G11, 2026.1202.1785-fleet-hub-parity).** Marlena revoked the bed-check removal (Dec 2, 2026): the bed check returns as a CONFIRM step, not a detection. The bridge tracks `bed_clean_state` per Bambu printer (`unknown` / `awaiting_confirm` / `confirmed`, §D.2): a print finishing or failing sets `awaiting_confirm`; a `bed_clean` control, a print confirming started, or the auto-release sets `confirmed`. While a Bambu printer is `awaiting_confirm`, the next job for it HOLDS with key `bed-clean` and a reason naming the finished print and the escapes — tap "Confirm bed clear" on the dashboard (farm control `bed_clean`), wait for the auto-release, or move the job to another printer. The hold is BOUNDED to 30 minutes from the finish: after that the next start attempt proceeds, and the printer's own start-time foreign-object check (HMS 0300-8017, the existing bed-watch monitor) is the safety net — an occupied bed makes the printer refuse and the job fails fast, never hangs. The hold is independent of the gate toggles (it is Marlena's rule, not a debug gate) and NEVER uses snapshot comparison: the automatic, fast detection of a clear bed is the printer's own start-time check — a print that confirms started passed it. The U1 has no bed_clean concept and is unaffected (stays `unknown`). DASHBOARD DONE (stage-2, 2026.1202.0322-fleet-hub-parity): `bed_clean_state` shows per printer (and `bed_clean_confirmed_unix` beside a confirmed state); a "Confirm bed clear" button sends farm control `bed_clean` when a print has finished (and while a job is held on `bed-clean`); held jobs display the hold reason + auto-release time.

**Bed-clear re-check cadence (2026.1203.0324-bed-clear-recheck + bridge 1787, Marlena Dec 3, 2026).** The bridge re-checks every Bambu printer in `awaiting_confirm` on a schedule — every 5 minutes while a job waits on the hold, every hour while no job waits, and 15 minutes after the last job's finished signal (Settings > Bed-clear re-check; served as `bed_clear_recheck` on farm/jobs, §A). On a due re-check the bridge re-reads the printer's fresh live state and dismisses the hold ONLY on a real signal: the printer is printing (a print started — its start-time check passed, source `print_started`) or the 30-minute bound elapsed (source `auto_release_30min`); the `bed_clean` control is the third source (`bed_clean_control`); the fourth is the operator tapping Complete on the printer's own screen (`printer_complete`, bridge 2026.1207.2256 — the native completion word transitioning complete -> standby on the U1 or FINISH -> IDLE on Bambu, observed across two consecutive live polls; the dashboard auto-collects the done job and remembers the confirmation per printer, exactly like `print_started`). The dismissal is reported on the next status push as `bed_clean_state` = `confirmed` + `bed_clean_confirmed_unix` + `bed_clean_confirmed_by`. The re-check cadence itself has no further signal: a bare IDLE word proves nothing — the printer's `gcode_state` word does NOT transition FINISH → IDLE when the operator merely takes the print off the bed (the word is the last job's outcome and only resets when a new print starts, see `MapBambuState`), which is also why the `bed_clean` control stays gated on a fresh FINISH/FAILED read. Only an OBSERVED FINISH -> IDLE transition across two consecutive live polls counts as the Complete tap, and that is watched by the separate per-tick detector in the FarmPoller (`PrinterCompleteAck`, bridge 2026.1207.2256), not by this cadence — and whether tapping Complete on a Bambu screen actually produces FINISH -> IDLE is unverified live: the detector simply never fires there if it doesn't. The U1 reports bed_clean state since bridge 2026.1207.2256 (its bed clears from the Complete tap or a new print start); it never enters the re-check cadence or the 30-minute auto-release. No standalone printer query returns bed clear/occupied, and no snapshot comparison exists. DASHBOARD DONE (0324): on a status push reporting a bed `confirmed`, the dashboard clears the bed-clean hold on the waiting job(s) for that printer, and writes a bed-clear `pass` (checked_at = the confirmation time, reason = the `bed_clean_confirmed_by` word, method `bridge-bed-clear-recheck`) on the waiting queued job(s) — but ONLY when the push names one of the four signals and the confirmation is newer than the most recent done job's finish on that printer. That pass is what clears the Farm tab's "Awaiting bed clear" count and its "Clear the bed" to-do, through the existing 2026.1120.0222 escape in `farm_overview_data()` (a queued job with a `pass` newer than the done finish). A confirmation with no named signal (an older bridge) still clears the job's hold, but writes no pass — the count then still needs a 1787 push. The count is never forced to 0 by hiding it; it clears because the driver (the pass) is written.

**Raw G-code console (2026.1123.1761-u1-raw-gcode-nozzle-detect bridge half, 2026.1123.0261-u1-console-nozzle-display dashboard half).** `raw_gcode`: one owner-typed G-code line (`gcode_line`), both brands — Bambu via MQTT `gcode_line` (the verified form the typed temp/fan/home sends already use, param with trailing newline), U1 via Moonraker `POST /printer/gcode/script` (the verified form the typed SET_LED / AUTO_FEEDING sends already use). Idle or printing only (offline / error / paused refused). The dashboard validates the line before recording the intent (same refusal list as the bridge) and the bridge validates it again BEFORE sending, refusing with a plain reason: print-starting codes (M23/M24/M32/M30/M21/M26/M0/M1/M25), file/SD selection, filament-change codes (M600/M701/M702 — the load/unload control owns those), tool changes (bare T0–T3), extrusion-mode changes (M82/M83), position sets (G92), config writes (M500/M502, SAVE_CONFIG), firmware update/restart (M997/M999, RESTART/FIRMWARE_RESTART), cold-extrude allow (M302), PID autotune (M303), blocking-wait heat (M109/M190/M191 — use the no-wait form or set_temp), M112 emergency stop (use the emergency_stop control on the U1, Cancel/stop on a Bambu — the raw console can never be used to emergency-stop a Bambu, and Bambu emergency stop stays EXCLUDED: Cancel/stop is the abort), motion into a print (G0/G1/G2/G3 and G28 while printing), homing while the home_power_allowed flag is off (G28, same A7 gate as `home`), M84 under a print, any Klipper SET_* command (every one has a typed control), and temperature sets above the printer's own max — Bambu nozzle 300 / bed 120 / chamber 65, U1 the active toolhead's / heater_bed's `max_temp` from the printer's own configfile (M141 chamber refused on the U1: the chamber heater's config name is unknown until probed, HELD). M220/M221 are allowed only inside the owner-approved 50–150% clamp; M106 S must be 0–255. A comment (`;…`) is stripped before validation and never hides a second command; multi-line blocks and lines over 200 characters are refused. Neither printer gives an execution readback for a raw line, so a send is reported honestly as "sent, unconfirmed" via the control-report path — the next status push shows the effect. It never starts a print, never touches a job's gates, and never bypasses the bed/filament gates (those live on the job path, not on the printer). The dashboard-side validator is dashboard-stricter in one place: a second command word on the same line (e.g. `M106 S128 M112`) is refused, because the bridge only reads the first token — the line is one command, never two. The U1's exact configfile maxima do not travel on the status push, so the dashboard checks a U1 temp line against the coarse ceilings (nozzle 300, bed 120) and the bridge enforces the exact configfile max at execution.

### F.3 U1 filament read + hex→name color table (2026.1122.0257-printer-controls)

The bridge reads the U1's loaded filament from Moonraker's U1-specific Klipper objects (`print_task_config` authority, `filament_detect` RFID cross-check) and reports it on the existing `ams.slots[]` wire shape (`slot` / `material` / `color`) — no new wire shape. Per index 0–3 (touchscreen slots 1–4, toolheads T0–T3): material = `filament_type[i]` (+ `filament_sub_type[i]` appended, e.g. "PLA Basic"); color = `filament_color_rgba[i]` → `#RRGGBB` (trailing alpha stripped); presence = `filament_exist[i]`; vendor = `filament_vendor[i]` (carried in `Detail` text — `AmsSlot` has no vendor field). **Empty ⟺ `filament_type[i] == "NONE"` or `filament_exist[i] == false` — never the color string.** `"FFFFFFFF"` is both empty and white: a white spool is `"FFFFFFFF"` + `filament_type "PLA"` + `filament_exist true`. Unfamiliar shape → `Known = false`, honestly, never guessed. `print_task_config` wins over `filament_detect` on a disagreement.

**`slot` value (2026.1125.0276, bridge 1765): the 0-based tool index as a string (`"0"`..`"3"`) on EVERY printer** — Bambu tray ids already are; the U1's index is the toolhead index, NOT the touchscreen slot number (1–4). Touchscreen slot number = index + 1 and is a DISPLAY rule only, never the wire value. The job field `ams_slot` stays in A-form (`"A<n>"`); the bridge maps `"A<n>"` → n−1 (`SlotToToolIndex`).

**`known` semantics (2026.1122.0259).** `known=true` means exactly one filament can be named as the single loaded filament; `known=false` on a multi-slot machine is the normal, fully-known state, not a missing report — the U1 always reports `known=false` with all four slots populated, and a Bambu with 2+ populated trays does the same. `slots[]` is authoritative regardless of `known`: the dashboard renders the slots whenever they are populated (live AMS report + Loaded filament fallback) and only says "Not reported" when there are no slots AND `known` is false. The job-level gate already read `slots[]` directly and is unchanged.

**Color naming — the dashboard owns names.** The bridge reports hex; the dashboard maps hex → name on receipt through this table (exact hex only, uppercase, alpha stripped). The bridge never invents color names ad hoc. The table is seeded from the live probe (Nov 22, 2026 19:51–19:53 EST, `print_task_config` on the idle U1) plus the exact hexes the gate already asserts for Bambu; it grows as new spools are seen. **An unmapped hex shows as its hex value (`#RRGGBB`), never a guessed name.**

| Hex | Name | Source |
|---|---|---|
| `1E88E5` | Blue | U1 probe, slot 1 |
| `000000` | Black | U1 probe, slot 2 |
| `E72F1D` | Red | U1 probe, slot 3 |
| `E2DEDB` | White | U1 probe, slot 4 (off-white) |
| `FFFFFF` | White | Pure white (research doc white rule: `FFFFFFFF` + PLA + exist true) |
| `161616` | Black | Bambu tray report (gate map) |
| `DE4343` | Red | Bambu tray report (gate map) |
| `0A2989` | Blue | Bambu tray report (gate map) |

Live-probe fixture (U1, idle, 4 PLA spools): `filament_type ["PLA","PLA","PLA","PLA"]`, `filament_color_rgba ["1E88E5FF","000000FF","E72F1DFF","E2DEDBFF"]`, `filament_exist [true,true,true,true]`; vendors Snapmaker/Generic/Snapmaker/Snapmaker; sub-types Matte/""/SnapSpeed/SnapSpeed. Dashboard consequence: once slots are reported, the mount job's AMS gate evaluates for real — the U1 has PLA in all four slots, the mount needs PETG White, so the verdict becomes a genuine **mismatch** (hold with reason) instead of "Not reported".

**Ambiguity HOLD + confirm-head (2026.1128.0291-u1-wrong-color-fix).** When 2+ live slots match a job's material + color, the verdict is NO match — never the first match. The hold reads `AMS ambiguous: live slots T2 and T3 both hold PLA White — confirm which head before starting.` (labels joined "A and B" / "A, B and C"; "both hold" for 2, "all hold" for 3+; a job naming no color keeps the old first-match behavior, because there is no color to get wrong). The hold stores its matching heads on the job (`ams_ambiguous_slots`, wire ids), and the queue row offers one small button per head ("Use T2", "Use T3"). A tap posts `c3d_farm_confirm_ams_head` with the head; the dashboard re-validates the tapped head against the printer's LIVE slots at tap time and refuses when it no longer holds the filament — a tap never confirms a stale head. The confirmed head is written in A-form to `ams_slot` (position 1's tray; a multi-filament job also writes every head to `ams_slots`) with `ams_confirmed_by` = `manual`; a blanket manual AMS confirm is refused on an ambiguity hold (it names no head). A later live match clears an `AMS ambiguous:` hold. **Color unknown (same build).** A job from an order whose color is still unknown never auto-confirms — with no color the verdict matches on material alone, which is a guess — and holds as `Color unknown: ...`. The job's color comes from the order itself: eBay sync imports the line's Color (payload variation / line-item aspects, else the listing's `product.aspects.Color`) into the unified store, and the next sync backfills open jobs from it. The SKU map never supplies a color for an order-sourced job. No wire change: the verdict, the hold, and the confirm-head all ride existing job fields and the existing admin-post action.

**Stale RFID read + operator toolhead correction (2026.1206.0381-merged, from 2026.1206.0380-u1-rfid-correction + bridge 2026.1206.1808-u1-rfid-hardening, Marlena Dec 6, 2026).** The U1's slots 3/4 share one RFID reader, and the printer can report one slot's spool on the other (live Dec 6: T2, red generic PLA with no tag, reported "PLA SnapSpeed White" — T3's white RFID spool). A power cycle does NOT clear it (Dec 6, 13:10 photo: the stale read survived the power cycle) — no hold reason or card text may ever advise a power cycle as the clearing step again. The fix is the operator's per-toolhead correction: on the printer card Marlena sets a toolhead's material + colour herself, and the correction wins over the printer's report until she edits or clears it. Corrections ride machine-config as `toolhead_corrections` (array of `{ printer, slot, material, color, set_by, set_at }` — printer = stored serial when present else IP; slot = 0-based tool index string; color = colour name; set_at = unix timestamp); the dashboard applies them at display/match time and bumps `machine_config_version` when one is saved or cleared, and the bridge applies them at match/send time. A corrected slot shows its corrected filament plainly on the printer card and the job card, with who set it and when, and the printer's own (stale) report beside it — never hidden. Bridge-side (1808): when the duplicate-claim detector fires, the inheriting (untagged) slot is marked stale — its material and colour are cleared to unknown and the slot carries `"stale": true` on the `ams.slots[]` wire shape and a slot corrected by the operator carries `"corrected": true` (both read by the heartbeat handler and stored per slot); the tagged head's claim is trusted (first claim wins). A stale slot is never matched on by either side, and a job needing its filament holds naming the conflict. The duplicate-claim hold reasons (dashboard Rules 1/2, bridge Detail sentence) name both toolheads and the spool, keep the marker phrase "one spool cannot be in two toolheads", and point at the printer-card correction as the fix. Paxx firmware does NOT fix this bug (verified Dec 6 against the project repo: issues #792/#694 still open, PR #693 closed unmerged, the rolling build's RFID items are an NTAG crash fix #890 and an OpenRFID tag-size update #940) — the correction is the fix, not a firmware switch.

**AMS drying execution (2026.1120.0242-farm-maintenance-ams-heater — bridge support in 2026.1120.1758-ams-drying).** `ams_dry_start` / `ams_dry_stop` run only on Bambu printers with a heated AMS (AMS 2 Pro / AMS HT); the dashboard shows the controls only on Bambu cards. The bridge executes via MQTT `ams_filament_drying` on the print node (`ams_id` 0, `mode` 1 start / 0 stop). The verified start payload shape (reverse-engineered against a real P2S on firmware 01.00.05.00, and confirmed in pybambu's own sent payloads): `{"print":{"command":"ams_filament_drying","ams_id":0,"mode":1,"filament":"<Bambu code from the live tray's tray_info_idx>","temp":<preset>,"duration":<hours>,"humidity":0,"rotate_tray":<bool>,"cooling_temp":45,"close_power_conflict":true}}`. Two fields are load-bearing on firmware 01.02.00.00+: `filament` and `close_power_conflict` must both be present (the printer silently ignores the whole command without them), and `close_power_conflict` must be `true` — with `false` the printer silently ignores the command. `cooling_temp` must be >= 45 or the printer silently ignores the command. Stopping sends the same command with `mode: 0` (Bambu Studio instead uses `{"print":{"command":"auto_stop_ams_dry"}}` — both appear to work). Rotation caveat: the whole AMS rotates as one mechanism, so when any tray has filament threaded into the feed tube the unit cannot rotate — the bridge must report the printer's answer honestly when a rotation request cannot be honoured. Execution rules (1758): a START runs only on an idle printer (bridge live-state gate — heating the whole AMS chamber under a running print risks softening the feeding filament); a STOP runs in any live state. The bridge resolves the tray live: the first populated tray whose type matches `dry_material` (exact, else substring either way); `filament` is that tray's `tray_info_idx` — a start is refused honestly when no tray matches or the tray reports no code, never guessed from the material name. A stop names the first populated tray (it carries no material). Temperature comes from the bridge's own map (PLA 45, PETG 65, PP 60, PE 45, everything else 65 — exact match, the same rule as the dashboard's `ams_dry_temp_for_material`); duration is clamped to 1–24 h (12 when the record carries none). The bridge reports the live drying state verbatim as `ams.dry_status` on the status push (from `ams.ams[n].info`, undeciphered — the dashboard's own session record counts time remaining). (2026.1122.0258 — the dashboard now READS it: the status handler stores `ams.dry_status` + `ams.observed_unix` per printer, the Farm card shows Idle / Drying from that live report, the session record is only a "requested, awaiting printer confirmation" fallback that never shows drying on its own, and a capable bridge's empty report clears a stale session instead of leaving it displayed. Capability is a real check: the `capabilities` list on the status push (bridge 1760+) is read first — a bridge listing `ams_dry_start` there is capable, whatever the version string says — with the stored bridge version (>= 2026.1120.1758) as the fallback for bridges that never sent a list. Temperature / humidity / time remaining are shown only as the printer reports them — the bridge sends no decoded fields, only the verbatim string, so the card shows that string as-is and takes time remaining from the session record, labelled as the requested run.) First real start/stop on P2S/X2D is first-use verification: the payload shape is verified from three sources, but no drying command has ever run from this bridge. Per-unit drying (2026.1204.0352-per-unit-dryer + bridge 2026.1204.1797-per-unit-dryer): the bridge sends one decoded drying block per unit (`ams.dry_units`, each with `ams_id`) alongside the flat fields, and `ams.slots[]` entries carry `ams_id`; the dashboard stores them per printer, gates assignment and dry-start per unit, and renders one dryer line per unit section. A start names its unit (`dry_ams_id`, null = bridge picks by material); the bridge resolves the tray preferring the target unit and refuses only when the print feeds from that unit. A stop names its unit the same way. The flat `dry_*` fields carry only the first unit with a datum, so a dry on the second unit beside an idle first unit used to read as printer-wide idle — the per-unit gate is the fix, and the old-bridge fallback is the printer-wide flat check.

**Load / unload execution (2026.1119.0710-resume-filament).** Both commands run only on an **idle** printer: the dashboard disables them while the printer is not idle, and the bridge re-reads the live state at execution time and refuses anything but idle (a stale page can never load filament into a running print). Bambu executes via MQTT `ams_change_filament` on the print node (`ams_id` 0, `target` = tray index for a load, `255` for an unload — the 255 unload value is community-documented and **first-use verification on P2S/X2D**; the bridge reports the printer's answer honestly either way). Snapmaker U1: `tray_index` 0–3 names the toolhead (T0–T3 ↔ slots 1–4 — the U1 is a 4-toolhead parallel toolchanger, corrected 2026.1122.0257; the old "single extruder, tray ignored" reading was wrong). The U1's native load/unload is `AUTO_FEEDING`; the bridge's `LOAD_FILAMENT` / `UNLOAD_FILAMENT` macro call is unverified on stock firmware and is being re-verified against `AUTO_FEEDING` in the 0257 bridge half (a non-2xx answer is reported as a failure, never claimed as a load). Load temperatures on Bambu come from the bridge's material→temp map (PLA 220, PETG 250, ABS 260, ASA 260, TPU 230, PC 270, PETG-CF 260, PLA-CF 230, unknown 220 °C); the dashboard never sends a temperature. A load/unload is a physical filament move, not a job action: it never touches a job's gates, and the dashboard never claims a tray's contents changed — the next status push reports what the machine says is loaded.

### F.2 Printer moved — POST /wp-json/c3d-shipping/v1/farm/printer-moved

**NON-CONFORMING — see §N.** Canonical (dashboard) field names:

| Field | Values / notes |
|---|---|
| printer_name | |
| printer_type | |
| old_ip | |
| new_ip | |
| evidence | Free text, how the move was matched |
| serial | Bambu serial or Moonraker hostname; empty = unknown |

Response: `{ ok: true, manual_record_updated: <bool> }`.

### F.4 Serial re-discovery (2026.1128.0292-printer-refind — dashboard defined; bridge build follows)

**Identity is the serial, never the address.** A printer is identified by its serial number — Bambu serial (e.g. X2D `20P9AJ611600877`, P2S `22E8AJ5C0900458`) or the U1's Moonraker hostname (`lava`) as its serial-key. The address is where the printer was last seen, not who it is. A printer whose address changes (DHCP renewal, router restart) is the SAME printer at a new address — never a second printer, never an offline printer plus a new one.

**Bridge obligations (the bridge build that implements this follows this contract).** The bridge MUST send `serial` on every status push (same wire name as §F.2, empty only when the printer genuinely reports none). When a stored address stops answering, the bridge MUST re-discover by serial before declaring the printer offline: a LAN scan of the subnet for the known serial — Bambu via SSDP/mDNS, U1 via its Moonraker hostname — and when the printer is found elsewhere, send `printer-moved` with the existing §F.2 field names (`printer_name`, `printer_type`, `old_ip`, `new_ip`, `evidence`, `serial`), `evidence` naming how the match was made. The bridge MUST never create a second record for a known serial, and MUST never match by IP alone or by an open port alone (an open port is not an identity — §N). Bridge 1773's `IpReconciler` already sends `printer-moved` when it detects a move; the new obligation in this section is the proactive re-scan when a stored address goes unanswered, instead of waiting for a move to be noticed.

**Bridge implementation (2026.1129.1775 — proactive re-scan).** The re-scan (`IpReconciler.RescanOnlineAsync`) runs on the job-poll tick, throttled to every 10 minutes, and covers ONLINE printers only — an offline printer is the offline reconciler's job, not this scan's. For each online printer it compares the dashboard-recorded address for that printer's serial (from the machine-config pull, §Q.1 — the dashboard's manual record, keyed by serial) against the address where the bridge is actually reaching the printer (the adapter's live IP). When they differ, it verifies the printer's identity AT the live address before reporting anything: Bambu by a pushall report on the printer's serial topic at that address, Snapmaker by the Moonraker hostname at that address equalling the learned hostname. Only a verified match reports a move, through the existing §F.2 `printer-moved` fields (`printer_name`, `printer_type`, `old_ip` = the dashboard-recorded address, `new_ip` = the live address, `serial`, `evidence`); a failed report stays pending and retries on the next poll, exactly like the offline path. `evidence` names the match and the path: `Bambu serial match (proactive re-scan)` or `Moonraker hostname '<host>' (proactive re-scan)`. A printer with no dashboard record for its serial is skipped; a printer with no serial / access code (Bambu) or no learned hostname (Snapmaker) cannot be verified and is skipped, never guessed; a deferred printer is never touched (bridge-priority rule, §Q.1). The local config is updated only when it actually changes — when the local address already IS the live one, only snapshot/stream URLs whose host is the stale recorded address are rewritten; the move report goes out either way. A printer reachable on its second address (§F.12) reports no move: its live address is still the configured primary, so recorded and live agree. Acceptance case (the live P2S): recorded `10.0.0.125`, printer verifying by serial `22E8AJ5C0900458` at `10.0.0.127` → one `printer-moved` report (`old_ip` `10.0.0.125`, `new_ip` `10.0.0.127`, `serial` `22E8AJ5C0900458`, `evidence` `Bambu serial match (proactive re-scan)`). No new wire names: the scan sends only the existing §F.2 fields and reads only the existing §Q.1 machine-config fields.

**Dashboard obligations (2026.1128.0292-printer-refind).** The dashboard keys live rows serial-first: heartbeat live-update persists a new IP onto the manual record for an exact serial match; a live report at a new IP merges into the board row for that serial (or, when the report carries no serial, into the row with the same name — a name match is display-only and never rewrites a stored record); a serial-less report NEVER moves a stored record. When a board row's live address differs from its stored manual record and no bridge-verified path has persisted the new address yet, the Farm tab shows "printer moved — last seen at <live IP>" with a one-tap "Update address" button that writes only the IP (name, type, filament, camera untouched) after re-validating it as IPv4 and different from the stored one. A manual record with no serial recorded gets a short nudge on its card ("No serial recorded — add it with Edit so the farm can find this printer if its address changes") — the serial is entered by the owner with Edit, and the dashboard stamps the two confirmed Bambu serials (X2D `20P9AJ611600877` at 10.0.0.214, P2S `22E8AJ5C0900458` at 10.0.0.125) onto serial-less records once, never overwriting a serial already present. The live proof case: the P2S was found at 10.0.0.127 while the dashboard recorded 10.0.0.125 — confirmed twice independently, first by Marlena's phone app (Nov 28, 22:57 EST) and then by the AllMyPrinters agent's own network search on 3d1PC, which found Home-Yellow-P2S at 10.0.0.127:8883 and the X2D at 10.0.0.214:8883 (Nov 28). The X2D's address is unchanged; the P2S's stored address is stale. After this build deploys, the Farm tab must show the P2S moved flag with the one-tap Update address button — that is the live test of the flow.

### F.5 Spool ledger booking (2026.1128.0293-spool-ledger — dashboard defined; no wire change)

**Only bridge job events book filament.** A reservation is made when the bridge confirms a print started (`started`, §C); it is settled when the bridge confirms it finished (`finished`, §C); the unused rest is released when the bridge confirms it cancelled or failed (`finished` with `pending_cancel`, or `failed`, §C). The grams booked are the existing `file_total_g` (§C.1) — no new wire field. Nothing else writes the ledger: no timer, no page view, no manual save, no second writer anywhere in the plugin. The dashboard never books filament on its own initiative.

**A reservation never blocks a job.** Booking is record-keeping only. A spool with unknown or insufficient remaining never holds, delays, or re-routes a job, and a missing spool record never stops a print — the type-level deduct and the color-only log (§A.2) still run exactly as before, with or without a spool.

**One reservation per attempt, idempotent.** A repeated `started` report (pause/resume, bridge retry) never double-books; a re-queued run reserves fresh after the reset clears the attempt's reservation fields. The reservation is keyed by job id on the job record and cleared by the settle, never left dangling.

**Cancelled / failed prints give the rest back.** The used portion stays booked — measured when the bridge reports `filament_used_g`, admin-entered when the operator entered it, progress-estimated on a failure — and every gram of the reservation beyond that returns to the spool. A cancel with no used figure releases the whole reservation.

**Learning is visible, never silent.** A learned use ratio is applied only when at least one empty spool taught it, is shown wherever it is applied (grams basis, deduct reason, ledger section), and is clamped to 0.5–2.0. The dashboard never invents a tare: a weigh-in with no known empty weight is refused, not guessed. Spoolman / SpoolDB import is not part of this section (CSV is the v1 import); the spool id (`SP-0001`) is the lookup key everywhere the ledger is read.

**Dashboard obligations (2026.1128.0293-spool-ledger).** The dashboard reserves on a fresh `started` (type must match uniquely by the existing deduct rule; the spool picker takes the active spool of that type assigned to the job's printer first, else the oldest active spool of that type), settles on `finished` (including per-run completions), and releases on cancel/fail. The run-out forecast prefers the ledger's summed remaining for a color only when every active spool for that color has a known remainder; otherwise it falls back to the type-derived figure. The bridge build that reads this rule follows it; bridge 1773 already sends every event this rule needs.

### F.6 Notification rule (2026.1128.0294-notifications — dashboard defined; no wire change)

**Notifications are dashboard-side only.** The bridge sends no notification, no recipient list, no email address. The dashboard decides who gets told, on which channel, from the job-report statuses it already receives — no new wire field. A notification is never a command: it never starts, stops, or re-routes a job.

**Only bridge-confirmed transitions notify.** A dispatch (start / pause / stop / cancel / fail) never notifies; the notification fires when the bridge confirms the new state: `started` (fresh start only, not a repeat report), `paused` (transition only, not the already-paused report), `finished` with `pending_cancel` (cancelled), `finished` (done), `failed` (failed), and the spool-low check on a confirmed finish. A repeat report of a state the job already holds notifies nothing.

**One recipient list, per event, per admin.** The dashboard's devices are its admin users. Each administrator picks their own job events (`print_done`, `print_failed`, `print_cancelled`, `print_paused`, `print_started`, `spool_low`) and their own channels (dashboard notice, email), with an email override (blank = their WordPress email). Never saved means everything on, both channels. The global event toggle is the master switch — no recipient ever receives an event the global setting has off. A per-printer mute silences the whole event for that printer (email, Discord, centre notice); watchdog farm-trouble alerts are not muted and are not covered by per-user picks.

**Email is opt-in per recipient; the centre is the record.** A notice is stored once, newest first, capped at 50 (oldest drops), with its recipient list; each admin sees only the notices addressed to them, with per-user read state (last-read timestamp + dismissed ids). Email goes out as one `wp_mail` per opted-in recipient, deduplicated by address; when no recipient has email on for an event, the admin email alone gets the mail, so a notification is never silently lost. The Discord webhook stays one global webhook.

**The test message proves the channels, not the picks.** It goes only to the admin who asked for it, bypasses the event opt-ins, stores a centre notice visible only to them, and sends one test email to their notify email — and reports exactly what was sent where. Nothing is ever sent to any other address by a test.

**Dashboard obligations (2026.1128.0294-notifications).** The dashboard fires the three new events from the same bridge-confirmed transitions that already fire `print_done` / `print_failed`, stores the centre notice, fans the email out per recipient, and renders the centre on the Farm tab next to (never instead of) the completion-notices banner. The bridge build that reads this rule follows it; bridge 1773 already sends every event this rule needs.

### F.7 Queue gate chips, fit check, runway strip (2026.1128.0295-queue-gates — dashboard defined; no wire change)

**The chips are display only.** Every queue row (table, list, and cards views) carries four gate chips — Bed, AMS, Bridge, File — each pass (green), wait (amber), fail (red), or n/a (grey, the gate is off or does not apply), with the full reason in the title tooltip. The chips read the gates that already exist; they never add, remove, or bypass a gate, and no chip ever holds, starts, assigns, or re-routes a job. The bridge sends nothing new — every chip is computed from the job record, the live printer rows, and the bridge-connected flag the dashboard already has.

**Bed chip: the bed check stays removed.** The chip only reports what the dashboard already knows: a bed the printer itself reported blocked (the job record carries `bed_check_failed` with `bed_failed_reason`, or a full HMS `0300-8017` code in `hms_full_codes`) reads fail; a manually confirmed bed, or one delegated to the printer, reads pass; anything else reads wait ("not gated"). A wait Bed chip is informational only — it never holds a job, and no bed confirmation is needed to start.

**AMS chip: trust what the machine says.** Confirmed reads pass (with the machine/manual source from `ams_confirmed_source_label`); a live-slot contradiction for the assigned printer, or a stored `AMS mismatch` hold, reads fail; with the ams gate toggle OFF it reads n/a ("gate off"); anything else reads wait ("not confirmed"). A mismatch or no report HOLDS the job, never auto-passes — the chip shows the same verdict the gate enforces.

**Bridge chip: the link, not the printer's work.** Bridge down reads fail; the assigned printer offline / not-connected / unknown / error reads fail naming the printer; otherwise pass ("connected").

**File chip: the recorded file, read against the assigned printer.** No file recorded, or the recorded file not found in the library, reads fail ("missing"); sliced for another printer reads fail naming the models; recorded but no sliced file reads wait ("needs slice"); a multi-plate file with no plate picked reads fail ("plate required"); a nozzle or file-tool mismatch against the assigned printer reads fail (a remappable file-tool mismatch passes, same as the start-time gate in `safety_check`); otherwise pass ("ready"). Unknown on either side is no gate, exactly like the start-time gates.

**Fit check: the assignment gates, read across every printer.** For each printer in the farm list, the check runs the same two tests assignment already uses — `autoprint_match` (printer type + live filament) and `assignment_file_check` (file, slice, nozzle, toolhead) — and reports "Fits <names>" or "Fits neither" with the first reason. Printer liveness and maintenance are availability, not fit, and are deliberately NOT part of the check: a busy printer still fits the job. An assigned job's line names ITS printer ("Fits P2S" / "Does not fit P2S — …"); an unassigned job's line is the fleet-wide summary. The fit check is read-only and runs at render time; it changes no assignment — AutoPrint still assigns by the same rules, and a job that fits no printer is shown as such, not blocked by the check itself.

**Runway strip: the timeline data, drawn as bars.** "Today's runway" renders `timeline_data` (current job + progress + remaining + finish clock + upcoming per printer): one row per printer, the running job first (elapsed portion filled, remaining portion open), then the queued jobs as segments sized by their estimated minutes, ending at their finish times. A segment whose time is not recorded is striped, takes a display-only share of the bar (the average known segment, or 30 minutes when nothing is known), and is labelled "time not recorded" — no finish time is ever guessed for it. The same facts appear as words in a legend line under each bar, so the bar is never the only place a finish time appears. Display only.

**Dashboard obligations (2026.1128.0295-queue-gates).** The dashboard renders the four chips and the fit line on every queue row in all three views, and the runway strip under the Farm overview. The bridge build that reads this rule follows it; bridge 1773 already sends every fact these displays need.

### F.8 Maintenance log reminder line (2026.1129.0296-maintenance-log — dashboard defined; no wire change)

**The reminder line is display only.** Each farm printer card carries one hours-based reminder line, computed from the same `maintenance_due()` rows the Maintenance tab board reads: recorded print hours per printer (from recorded `_c3d_print_minutes`, nothing guessed) against the owner's maintenance-hours threshold from Settings. Due (at/past the threshold) or due soon (at/past 80% of it) gets a line naming the hours since last upkeep and the last logged upkeep (type + date); OK, unknown threshold, or unknown hours gets no line — the card stays quiet rather than guessing a status. The line links to the Maintenance tab, where the upkeep is logged. It never holds, starts, assigns, or re-routes a job, and it never changes maintenance mode (the Watchtower maintenance note is a separate, operator-set flag).

**Hours at service are prefilled, never guessed.** The "Log maintenance" form fills the hours box from the selected printer's recorded hours and stays editable; when the box is left blank, the save stores the printer's recorded hours with the entry, so "hours since last upkeep" keeps working. A printer with no recorded hours saves a blank hours value, never an invented one.

**Dashboard obligations (2026.1129.0296-maintenance-log).** The dashboard renders the reminder line on every farm printer card and prefills/backfills the log form's hours as above. The bridge sends nothing new — every fact the line needs (recorded print minutes, the log, the threshold) already lives in the dashboard.

### F.9 Onboarding card (2026.1129.0297-onboarding — dashboard defined; no wire change)

**The four steps are read from live dashboard state, never guessed.** The Farm tab carries a "Getting set up" card with four steps — 1 Connect a printer, 2 Add spools (optional), 3 Assign spools to slots (optional), 4 First print. Step 1 is done when the farm printer list is non-empty; step 2 when the spool ledger holds at least one spool; step 3 when at least one spool carries a printer + slot assignment; step 4 when the print history holds at least one finished print. Each step shows done/not-yet with the counted fact ("2 printers on the farm", "No spools recorded yet") and one small button to where it is done — the Add printer form on the Farm tab, Supplies > Filament, the Files tab. No step is ever shown done from a guess, and a step with no data says "not yet", never a number.

**The card folds itself away once the farm is set up.** It starts open while a must-do step (connect a printer, first print) is undone, and closed once both are done; the two optional spool steps never block the fold. Reopening is a click on the summary — never hover — and needs no script. The same card answers "What does my printer need?" in three short lines: Bambu needs LAN Only + Developer mode on the printer (Settings → Network) and the 8-digit access code from its screen; Snapmaker U1 needs Moonraker on, nothing to switch on; Prusa and others need PrusaLink or OctoPrint on, on the printer's network address.

**Display only.** The card never starts, assigns, or re-routes a job, never changes maintenance mode, and never touches a printer.

**Dashboard obligations (2026.1129.0297-onboarding).** The dashboard renders the card at the top of the Farm tab with the steps and brand guide as above. The bridge sends nothing new — every fact the card needs (printer list, spool ledger, print history) already lives in the dashboard.

### F.10 Phone-first printer cards (2026.1129.0298-phone-first-cards — dashboard defined; no wire change)

**The card is photo-led.** Each farm printer card opens with the printer's image at the top — the latest bridge camera snapshot, full width — then the printer name, then the running job with its progress bar. A printer with no snapshot yet, or no camera, shows the same dashed placeholder as before ("No camera snapshot yet for this printer" / "No camera for this printer — check the bed in person"), never a made-up picture. The image is the bridge snapshot only; nothing here invents a printer photo, and the live camera view (click the image) is unchanged.

**The progress bar is the first thing read after the photo.** The running job's title, percent, and remaining time sit directly under the header with the tall (16px) bar below them. The bar renders only while a job is actually running — a printer with no running job shows no bar, never a made-up percentage. The live poll still updates the progress line in place (it finds it by class, not by position in the card).

**One-thumb actions, aligned across the row.** The job buttons (Pause / Cancel, Resume / Cancel, Print removed? / Reprint, Start next) pin to the bottom of the card, so the action row lines up across cards in a row instead of floating at different heights. On a phone-width screen (600px and under) the job buttons stack full width at 44px tall, so each is a thumb target; on desktop they stay inline as before.

**Layout only.** The card shows the same status, filament/AMS, gates, maintenance warning, and controls as before — only the order on the card changed. The double-click rename, the delete button (with its confirm step), the Details link, the lights control, and the maintenance toggle all work exactly as before. The card never starts, assigns, or re-routes a job on its own, never changes maintenance mode, and never touches a printer.

**Dashboard obligations (2026.1129.0298-phone-first-cards).** The dashboard renders the photo, the progress bar, and the pinned job-buttons row on every farm printer card as above, with the phone-width stacking in the farm stylesheet. The bridge sends nothing new — every fact the card needs (snapshot, progress, job state) already lives in the dashboard.

### F.11 Model library + print log + two-tap reprint (2026.1129.0299-model-library — dashboard defined; no wire change)

**The Model library lives on the Farm tab.** One card per saved model in a grid: the model's own photo (or the dashed placeholder when no photo is recorded — never a made-up picture), title, material and colour, source, designer, and licence. The licence is shown on every row, including every search result. A model with no prints on record says so — never a made-up history.

**The licence is flagged, never guessed.** A library entry records its source, designer, licence as stated by the source, intended use (physical / digital), and photo — all blank when not recorded, never guessed. The flag rule: a digital file must be CC0 (anything else, or a missing licence, is flagged); a physical print must be Cubee or an own design (anything else, or a missing source, is flagged). A flag is a warning on the row only — it never lists, prints, or blocks anything on its own.

**Each model keeps its print log.** When it printed, on which printer, finished or failed — from the queue jobs that printed that library file, plus finished / failed history events for the same file whose job has since been collected off the queue (history events carry the library file id from this build on). The log's photo is the model's own photo: the dashboard stores no photo per print, so a print never invents one.

**Reprint is two taps and only ever queues.** Tap one on the model card opens the confirm box (which names whether the new job comes from the last finished print or from the file, and asks for the plate when the file has more than one); tap two queues the job. The new job waits in the queue under the normal gates and never starts on its own. A file with more than one plate needs an explicit plate choice — no plate is ever assumed.

**Dashboard obligations (2026.1129.0299-model-library).** The dashboard renders the library, search, flags, log, and reprint confirm as above. The bridge sends nothing new — every fact the section needs (library entries, queue jobs, history events) already lives in the dashboard.

### F.12 Second address per printer + watch-only labels (2026.1129.0301-second-address — dashboard defined; bridge build follows)

**A printer may have a second address.** Each printer record carries an optional `second_address` — a Tailscale / VPN address (e.g. `100.83.247.71`) or a second LAN address — recorded on the Add and Edit printer forms, shown on the printer card and in the Printers table, and stored alongside the primary address. Blank means none recorded, never a guessed address; a value identical to the primary address, or with unexpected characters, is stored as blank. The dashboard hands `second_address` to the bridge on the device-config pull (GET /wp-json/c3d-shipping/v1/bridge/device-config, §K.3), matched by serial first, then by IP, and never invents one for a printer with none recorded.

**Bridge obligations (the bridge build that implements this follows this contract).** The bridge MUST read `second_address` from the device-config pull and, when the primary address stops answering, MUST try the second address before declaring the printer offline — the same serial-keyed identity rules as §F.4 apply (a second address never creates a second printer, and an open port alone is never an identity).

**Bridge implementation (2026.1129.1775).** The bridge reads `second_address` from the device-config pull (GET bridge/device-config, §K.3 — matched by serial first, then by IP) into the local config, and the adapters try it when the primary stops answering, before the printer is declared offline: Bambu retries the MQTT connect / subscribe / pushall cycle on the second address, Snapmaker retries every Moonraker call on the second base URL. The runtime bridge re-pulls device-config once after the first heartbeat and every 30 minutes after that, merging ONLY `second_address` (a blank value on the pull never clears a local one); a tray Configure pull brings it in at once. A printer reachable on its second address is NOT offline and triggers no move report. A second address identical to the primary, or with unexpected characters, is treated as blank (same validation as the dashboard). No new wire names: the fallback is internal plus log lines; no field is added to any status/report payload.

**A printer that can only be watched says so.** When a Bambu printer is reachable for status and camera but the dashboard cannot control it — the bridge's LAN-code verdict on the live row is `missing` (no access code on file: LAN Only + Developer mode off, or the code never entered) or `rejected` (the stored code was refused) — the card shows a plain "WATCH ONLY — status and camera only, no pause/cancel" label with the reason, and the control buttons (Pause / Cancel / Resume / Start next, lights, AMS heater) are not shown at all, never shown dead. When the bridge reports no verdict, the control state is unknown and the card says nothing about control either way — a stored code alone does not prove control works. Non-Bambu printers carry control on the same connection as status, so a live one is controllable and an offline one is unknown until it answers. Dashboard-side actions stay available on a watch-only card: the maintenance toggle (it sets a note, not a printer command), Details, and clearing / reprinting a finished job (those queue or clear in the dashboard, they do not command the printer).

**Dashboard obligations (2026.1129.0301-second-address).** The dashboard records `second_address` on add and edit (validated as above), carries it through the registry poll and the farm-board merge onto the card, and merges it into the device-config pull as above. The card renders the watch-only label and hides the control buttons exactly as above, from the bridge's `access_code_status` verdict passed through the live merge. The bridge sends nothing new in this build.

### F.13 Etsy sync off switch (2026.1129.0300-etsy-off — dashboard defined; no wire change)

**Etsy sync has an on/off switch, off by default.** The cross-post engine carries one master switch for its Etsy leg, stored as boolean `c3d_etsy_sync_enabled` (off when nothing is stored), set from a dropdown in Settings > Integrations > Stores > Cross-post defaults (On / Off — a dropdown, never free text, per the general platform rule). While the switch is off, NO Etsy API call is made anywhere: no posting, no price/quantity push, no reference reconciliation, no inbound-quantity audit, no receipts sync, no connect-resync, no taxonomy refresh, no listings_w scope probe, no Etsy delete. eBay is untouched and keeps working.

**While off, Etsy reads as closed, not live.** The Stores page Etsy section shows "Shop suspended — Etsy closed this shop Nov 28, 2026" with the switch off, and offers no re-auth notice, Connect / Re-connect button, "Sync Etsy now" button, or Test connection button. The home banner's stored Etsy refusal counts and the Etsy re-consent warning stop showing as if Etsy were still live. The Integrations card reads "Shop suspended" (not-connected) with the same reason. The source-health offline banner never banners a deliberately switched-off Etsy. Past Etsy orders already in the dashboard stay visible with their tracking — only new Etsy posting and syncing stop.

**Reversible and per shop.** The Etsy connector, the taxonomy mapping, and the listing code all stay in the plugin, gated behind the switch — nothing is deleted. A seller with a live Etsy shop turns the switch on and Etsy works exactly as before. A successful Etsy token exchange (a fresh connect) turns the switch on: connecting Etsy is the owner opting in. A token refresh never touches the switch — an owner who turned it off stays off.

**Dashboard obligations (2026.1129.0300-etsy-off).** The dashboard gates every Etsy call behind the switch as above, renders the closed-shop notices as above, and turns the switch on only on a successful Etsy token exchange. The bridge sends nothing new — the switch is dashboard-side only.

### F.14 Farm-on-phone QR code (2026.1129.0302-qr-pairing — dashboard defined; no wire change)

**The Farm tab carries a QR code that opens the same farm view on a phone.** One small card near the top of the Farm tab ("Farm on your phone") shows a QR code encoding the farm page's own URL (`admin.php?page=c3d-shipping&tab=farm` under the site's wp-admin). Scanning it on a phone opens that URL in the phone's browser — the same farm view, the same login.

**The QR is a link, not a key.** The code holds the farm page address and nothing else: no token, no nonce, no credential, no session, no auto-login. A phone that is not signed in to WordPress lands on the normal WordPress login screen, exactly as opening the URL by hand would. Nothing about admin gating changes — the QR cannot log anyone in, cannot skip the login, and opens nothing the farm page itself does not already show. The code is rendered with the plugin's existing self-contained QR encoder (byte mode, error-correction level M, versions 1-5; the farm URL needs version 5 on this shop); when a farm address is too long for the encoder, no code is shown and the card shows the plain link instead — never a broken image.

**Dashboard obligations (2026.1129.0302-qr-pairing).** The dashboard renders the card and the code from the farm page's own URL as above, and shows the plain link when the URL does not fit the encoder. The bridge sends nothing new — the QR is dashboard-side only, and no job, printer, or setting is touched by it.

### F.15 Runway + Timeline + card progress for a live print with no dashboard job (2026.1129.0303-runway-live-print — dashboard defined; no wire change)

**A printer printing live with no dashboard job is shown from live status, not hidden.** When a printer's live status says printing (or paused) and it reports a numeric progress percent, and no queue job with status printing/paused points at it, `timeline_data()` synthesises a `current` entry from the live report: progress and remaining seconds from the printer, finish clock from the remaining seconds, title from the printer's own live job key (`current_job_key`) when the bridge reports one, else the plain words "Live print", always suffixed "(no dashboard job)". The entry carries `live: true`; a queued job's entry carries `live: false`. A queued job still wins when one exists. A printing printer that reports no progress percent gets no synthesised entry — no percentage is ever invented.

**The runway, the Timeline, and the card bar all read that entry.** The runway renders the live print as its current segment with its live progress split and its finish clock, or "finish time not recorded" when no remaining time is reported — the same striped-segment rule as a queued job with no recorded time; the legend's "Now:" line names it the same way. The Timeline's "Now:" line and its bar read the same entry. The printer card renders its progress bar from the same live numbers while the print is actually running. The overview's "Next printer finish" already read live status directly and is unchanged.

**No job, no buttons.** A live print with no dashboard job has no Pause / Cancel buttons on its card: there is no dashboard job id to dispatch one against. The printer itself is the control path for a print the dashboard did not start. Nothing is started, assigned, or re-routed by this change.

**Dashboard obligations (2026.1129.0303-runway-live-print).** The dashboard synthesises the live `current` entry and renders the bar as above, never inventing a progress percent or a finish time. The bridge sends nothing new.

### F.16 Slice-report thumbnail + gram plan (2026.1129.0304-slice-thumbnail-merge — dashboard reads the bridge slice service's §E.2 extras)

**The dashboard reads both keys the bridge slice service (1774) sends with a done slice.** `thumbnail_png_base64` is the rendered model thumbnail (PNG, base64, at most 1 MB) and `gram_plan` is the per-slot gram plan from the sliced G-code footer (a list of `{slot, tool, grams, material, color}`). Both are read in `rest_slice_report`, on both done paths (real plate and plain G-code).

**Validate, never trust.** The thumbnail is accepted only when it is strict base64, at most 1 MB decoded, and starts with the PNG magic bytes; the gram plan is accepted entry by entry (slot `T<n>`, tool 0–15, positive grams rounded to 0.1 g, material and color free text, `""` when the bridge did not know them; 0 g entries dropped; at most 16 entries kept). A value that does not validate stores nothing and never fails the slice — the slice already succeeded.

**Store small, show plainly.** The thumbnail is stored as a Media Library attachment (the sliced file is stored the same way), so a 1 MB image never lands in the slice-jobs option row; the slice job keeps only the attachment id (`thumbnail_attachment_id`) and the gram plan rides on the job record (`gram_plan`). The Slicer tab's Slice jobs table shows both: a Thumbnail column with the image (small, 96 px wide) and a Filament column with one line per slot (`T0 — 12.3 g PLA Black`; material and color omitted when the bridge did not know them). A job sliced before the bridge sent them — or one whose thumbnail or plan did not validate — shows "—" in both columns, never a placeholder image or guessed grams.

**Dashboard obligations (2026.1129.0304-slice-thumbnail-merge).** The dashboard reads, validates, stores, and displays both keys as above. The bridge sends nothing new in this build; the bridge side landed in 2026.1128.1774-bridge-slice-service.

### F.17 Printer IP auto-fix (2026.1130.0312-ip-auto-fix + bridge 2026.1130.1780-ip-auto-fix — Marlena, Nov 30, 2026: "The bridge and dashboard should auto fix it when that device hops ip to the new ip seamlessly.")

**The live case.** The P2S moved from 10.0.0.125 to 10.0.0.127 on Nov 29, 2026 15:50:34 (Bambu serial `22E8AJ5C0900458`), and every FTPS upload after the move timed out (curl exit 28) against the stale 10.0.0.125 while the printer sat ONLINE, IDLE, at 10.0.0.127 with PETG Black in slot 0 — so the 3-collar job (Dawn, eBay 26-15464-61685, ship by Dec 2) could not print. The bridge's upload tried the configured address only; the dashboard's stored lists still served the stale address; the 1775 re-scan compared the dashboard record against the configured address, so it verified "at the live address" but read that address from the config and never fired. This section closes all three gaps. No new wire names: every field below already exists in §F.2, §Q.1, §K.3, or §F.12.

**Bridge obligations (1780).** The bridge MUST resolve a printer's CURRENT IP by serial for ALL operations, including the FTPS upload — never upload to a stale IP the printer has moved away from. The order is: the live-verified host first (the host the printer's own serial-proven reports actually came from — Bambu: the MQTT pushall report on the serial topic; Snapmaker: the Moonraker call that answered as the learned hostname), then the dashboard-recorded address (machine-config §Q.1, serial-matched — the address the dashboard last saw the printer on; this rung is what reaches a printer whose local config is still stale on a fresh bridge with no live report yet — Dec 7, 2026 live case: the P2S's local config still held the stale 10.0.0.125, the restarted bridge had no live report 92 seconds after start, and the FTPS upload timed out — curl exit 28 — against the dead .125 without ever trying the dashboard-known .127), then the configured primary, then the recorded second address (§F.12). The same order applies to the MQTT report fetch, the version fetch, and commands — the recorded rung is what lets a fresh bridge learn the live address at all. FTPS is always port 990: a ":port" suffix on the second or live address names the MQTT/Moonraker port, never FTPS, so it is stripped. A host is tried at most once; when every host fails, the first host's reason is returned. The re-scan (§F.4) MUST compare the dashboard-recorded address against the adapter's live address, not the configured one — and when the dashboard record already agrees with the live address but the LOCAL config is stale, it MUST promote the local config onto the verified live address (old = the stale local address) and report that move through the existing §F.2 fields. A dashboard-recorded address (machine-config §Q.1, device-config §K.3) that differs from a serial-matched local printer's primary is learned as that printer's second address — never as a primary overwrite; the local primary changes only after the re-scan verifies by serial. A printer is owned when EITHER its configured address or its live address is in the owned set (§Q.1), so a moved printer is never deferred for exactly the outage this section fixes. A job or control naming a printer by a stale address still resolves to it (by name first, then by configured or live address). A printer's configured NAME is never used as a host: a name that happens to parse as an IP (a stale address kept as the row name, e.g. the P2S named "10.0.0.125") is a label only — the upload, MQTT, version, and command ladders resolve hosts from the live, recorded, primary, and second addresses, never from the name.

**Dashboard obligations (0312).** The dashboard MUST serve the live IP to the bridge: machine-config (§Q.1) and the device-config pull (§K.3) both resolve each printer's served `printer_ip` through the live/found resolver (serial first, then name, over the farm live merge — the same resolver the 0310 controls use); a printer with no live row keeps its stored address, never a guess. When a bridge-verified live report shows a printer at a new address, the dashboard MUST converge every stored address on its own: the manual record, the machine list, and the machine-config version bump so the bridge re-fetches and learns the new address on its next heartbeat. The address being replaced is kept as the record's second address when the record has none, so the bridge keeps a fallback path to the address the printer just left. A queued or in-flight job uses the new address with no manual step and no failed upload; the one-tap "Update address" button from §F.4 stays as a manual path and is no longer the only one.

**Acceptance case (the live P2S).** Stored 10.0.0.125, live 10.0.0.127, serial `22E8AJ5C0900458`: the FTPS upload targets 10.0.0.127 (live host first — or recorded host first on a fresh bridge with no live report yet — no timeout against .125); the dashboard serves 10.0.0.127 in machine-config and device-config; the bridge's local config promotes to 10.0.0.127 after serial verification and reports the move (old 10.0.0.125, new 10.0.0.127); the manual record keeps 10.0.0.125 as its second address; a job queued against 10.0.0.125 still resolves to the P2S and prints.

### F.18 Network printer discovery (2026.1207.1648-farm-discovery-offline — bridge; dashboard handler is follow-up work)

The bridge discovers printers on the local subnet(s) it sits on, so a printer that moved IP (the Dec 7, 2026 P2S case: 10.0.0.125 → 10.0.0.127, then dark) is found instead of guessed at. Local subnet only, never outside the LAN; scans are rate-limited and low-concurrency (64-way, 400 ms probe timeout) and run on a background task — a scan never blocks the poll loop, never delays heartbeats, and never interrupts a running print (it only probes ports/SSDP and never touches a printer's MQTT session).

- **Discovery mechanisms.** Bambu: SSDP listen (UDP 1990/2021, 6 s window, M-SEARCH; NT `urn:bambulab-com:device:3dprinter:1`, USN = serial) + TCP 8883 probe. Snapmaker/U1: Moonraker hostname GET (`/printer/info`, 5 s) + TCP 7125 probe. A found printer is identified ONLY by serial/SerialKey (Bambu serial, Snapmaker Moonraker hostname) — an open port alone never identifies anything.
- **Known serial at a new IP = a move, not a new printer.** The bridge verifies the serial at the new address (same proof as §F.4: Bambu pushall on the serial topic, Snapmaker Moonraker hostname) and, on proof, promotes the local config and reports it through the existing §F.2 printer-moved fields. A printing printer is never probed or moved mid-print. A known serial that does not verify is left alone.
- **Unknown printer = a discovery report, never an auto-add.** The bridge reports it (serial/model/IP/capabilities) and the DASHBOARD creates the record — the bridge never writes dashboard records. A host with an open printer port but no readable serial is reported as a `candidate` verdict, never added, never guessed.
- **Scan triggers.** `scan_now` (dashboard farm control, machine-level, no printer; capability `scan_now`; 2-minute throttle; a scan already running swallows the new intent), `startup` (once, fire-and-forget, on the first tick), `listener` (ARP-table diff every 5 min + SSDP listen each tick; a new/changed IP+MAC is probed singly), `self_test` (the `network_discovery` self-test entry; runs a scan when none ran in the last 10 min, else reports the last summary).
- **Report — POST /wp-json/c3d-shipping/v1/farm/printer-discovery (PROPOSED, dashboard handler does not exist yet).** Fields: `scan_id` (dedup key — the dashboard dedupes by it), `trigger` (`scan_now` | `listener` | `startup` | `self_test`), `started_unix`, `finished_unix`, `discovered` (array of `{serial, printer_type, ip, model, name, firmware, evidence, verdict}`; verdict `new_printer` | `candidate`), `known_seen` (serials of known printers seen, for the dashboard's own cross-check), `subnets` (the /24s scanned). Only printers NOT in the local config are in `discovered`. Delivery is retried bounded (max 3 attempts, then dropped with a log line). No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up (separate work, not this build):** the Scan Now button, the `farm/printer-discovery` handler (upsert by serial, never a duplicate record for a known serial), and the discovered-printer handling UI.

### F.19 Offline alerts (2026.1207.1648-farm-discovery-offline — bridge; dashboard handler is follow-up work)

When a printer has been silent for 10 minutes, the bridge reports an alert event — once per offline episode, cleared on reconnect, with a cooldown so a flapping printer never spams. The concrete case: the P2S went dark Dec 7, 2026, 09:11 EST and nobody knew for 7 hours.

- **Report — POST /wp-json/c3d-shipping/v1/farm/printer-alert (PROPOSED, dashboard handler does not exist yet).** Fields: `serial`, `printer_name`, `printer_type`, `event` (`offline` | `back_online` | `bed_occupied` — see §F.26 for the bed event), `last_seen_unix`, `silence_minutes`, `job_id` (set only on `bed_occupied`, else `""`). An unconfirmed alert is re-emitted at most every 10 minutes (the dashboard endpoint may be in a deploy window) until the dashboard confirms it; a `back_online` is only emitted when the offline alert was confirmed. The silence clock seeds from the persisted last-known store (§F.21), so a bridge restart does not reset it. A printer live again within 10 minutes never alerts. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/printer-alert` handler and the alert display/notification; an offline alert may also be cleared from a live status push showing the printer live again.

### F.20 Offline reason, not just "could not reach" (2026.1207.1648-farm-discovery-offline — bridge; dashboard display is follow-up work)

Each unreachable printer is classified by measured probes — never presented as a guess:

- `no_ping` — no ICMP reply (powered off / off the LAN).
- `port_closed` — ping OK, MQTT/Moonraker port (8883/7125) refuses (on, but the service is down).
- `no_messages` — port open, identity check gets no report (Bambu `TryIdentifyDetailedAsync` outcome `unreachable`; Snapmaker Moonraker returns no hostname).
- `unknown` — verified-but-status-offline, auth-refused, or a probe failure (the detail says which).

Classification runs at most once per 5 minutes per printer, only for printers the tick already reports offline, on a background task. It rides the status push as per-printer `offline_reason` + `offline_reason_unix`, with `last_seen_ip` (the last IP the printer was reached at) and `last_seen_unix`. Empty/zero when the printer is live or never seen. The dashboard display is follow-up work.

### F.21 Last-known state retention (2026.1207.1648-farm-discovery-offline — bridge; dashboard display is follow-up work)

The bridge persists last-known firmware version + IP + filament per printer to disk (`printer-last-known.json` next to `bridge-config.json`), so it survives bridge restarts. Only live observations are written; a blank live field never clears a stored value; the file is written at most once per 5 minutes.

It rides the status push as a nested per-printer `last_known` object: `{firmware, ip, filaments: [{slot, material, color}], last_seen_unix}`. The dashboard shows last-known values LABELED with their last-seen time instead of "Firmware: Unknown" and stale IPs. Stale is never presented as live. Null when nothing was ever seen live. The dashboard display is follow-up work.

### F.22 Diagnostics bundle + config backup (2026.1207.1648-farm-discovery-offline — bridge; dashboard display is follow-up work)

- **Diagnostics bundle.** One tray click ("Diagnostics bundle…") builds `C3DBridge-diagnostics-<yyyyMMdd-HHmmss>.zip` on the Desktop: `bridge.log`, `bridge-health.json`, `config-scrubbed.json`, `status.json`, `version.txt`. The config is scrubbed through an allow-list (dashboard URL, bridge/machine identity, auto_update, per-printer name/type/IP/serial/camera/MAC only) — the API key and every secret are excluded, verified by the harness. Support is email-only, so this zip is the triage path. Never a modal on a headless bridge — balloon + log only.
- **Config backup.** Export writes the scrubbed config (no secrets — the import refuses `dpapi:`, `bridge_key`, `access_code`, `password`, and refuses a missing/invalid dashboard URL); import validates the shape. Tray items: "Export setup…" / "Import setup…". A new PC can be set up from an export.
- **Pre-deploy log archive.** The updater already backs up `bridge.log` + failed-slices before an install (`BridgeLogBackup`, `--backup-log`); this build adds retention pruning (keep the last 5 pre-deploy + 5 startup rotations) so a deploy stops wiping the evidence of what broke (the Nov 20, 2026 loss: a deploy truncated `bridge.log` and removed the failed-slices folders).

### F.23 Startup check + tray status at a glance (2026.1207.1648-farm-discovery-offline — bridge)

- **Startup check.** On launch the bridge validates its own setup (dashboard URL present and well-formed, API key present, printers configured) and reports any problem in plain words in the log and on the tray (e.g. "dashboard address is missing" — never a stack trace as the only message), instead of failing quietly.
- **Tray status.** The tray tooltip shows the bridge version, the dashboard connection state, and the current job (printer + file + percent), refreshing as it changes (NotifyIcon text, 63-char cap).

### F.24 Daily farm summary (2026.1207.1648-farm-discovery-offline — bridge; dashboard handler is follow-up work)

Once a day the bridge reports a farm summary for the dashboard to show each morning. Report — POST /wp-json/c3d-shipping/v1/farm/daily-summary (PROPOSED, dashboard handler does not exist yet). Fields: `date` (the day just ended), `prints_finished`, `prints_failed`, `prints_interrupted`, `filament_used_g` (measured grams only), `printer_downtime_minutes` (per serial, counted only while the bridge was running). Sent once, after 06:00 local; counters persist to disk (`farm-summary.json`) so a restart does not lose the day. Numbers only from what the bridge actually recorded — no estimates presented as facts. No SEND_CHECKS entry until the dashboard handler exists.

### F.25 Honest hold when all printers are offline (2026.1207.1648-farm-discovery-offline — bridge side; dashboard dispatch logic is follow-up work)

The status push carries top-level `all_printers_offline` (true when every configured printer is offline, or there are no printers). A job that cannot dispatch because no printer is reachable must be held with the plain reason ("all printers offline") instead of sitting PRINTING STALE for hours; when a printer returns, held jobs resume dispatch normally. The bridge side is the accurate per-printer offline state + this flag; the dashboard owns the dispatch/hold logic. Dashboard follow-up: hold with that reason, resume on reconnect.

### F.26 Bed-still-occupied nudge (2026.1207.1648-farm-discovery-offline — bridge; dashboard display is follow-up work)

When a finished print has sat on the bed for 30 minutes, the bridge reports a single "bed still occupied" reminder event — once per finished print, not repeated. It rides the §F.19 alert endpoint with `event` = `bed_occupied`, `silence_minutes` = minutes since finish, `last_seen_unix` = finished time, `job_id` set. Only finishes observed in the current bridge run nudge (a restart resets the clock); the dashboard also knows the finish time from the job record and may nudge itself. The dashboard display is follow-up work.

### F.27 Offline-first queue (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard follow-ups are listed at the end of each item)

When the dashboard/site is unreachable, the bridge keeps working from its local queue instead of stopping. The store is `offline-queue.json` next to `bridge-config.json`: the last fetched farm jobs (verbatim payloads, replaced on every successful poll — a job the dashboard no longer serves drops out, so a cancelled job never lingers for a later offline dispatch) plus an outbox of undelivered results.

- **Grace + freshness.** The bridge waits 60 seconds after the poll first fails before dispatching locally (a blip never triggers it). Only stored jobs under 24 hours old with dispatch `start` are dispatched, never a job this bridge already started or tracks. Stored jobs older than 7 days are pruned. The residual risk — the dashboard may have cancelled a job during the outage — is bounded by the grace + freshness and every local dispatch is logged as one.
- **Outbox.** Only job/control/alert reports enter the outbox (heartbeats and status pushes are live-only; re-sending a stale one would lie). An entry is queued only on a transport failure (status 0) or a 5xx; a 4xx is a refusal and is never queued. The outbox flushes oldest-first when the site returns (a 2xx drops the entry, a 4xx drops it as refused, a transport failure counts an attempt and drops the entry after 10 attempts). A job-report dedupes on the dashboard by job id + status exactly as a live report does.
- **Dashboard follow-up:** serve `ship_by` + `batch_mode` + `spool_remaining_g` on farm/jobs (needed by §F.28/§F.31/§F.33); the outbox flush needs no dashboard change.

### F.28 Spool tracking (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard display is follow-up work)

The bridge tracks remaining filament per spool from actual usage, keyed `serial:slot` in `spool-state.json` next to `bridge-config.json`.

- **Starting amount is never invented.** It comes only from the operator-entered `spool_start_grams` in `bridge-config.json` (key `serial:slot`, grams) or a future dashboard-served figure. A spool with no recorded starting amount stays UNKNOWN — its remaining is null, never 0 — and an unknown spool never blocks a start (the pre-start check logs it and proceeds).
- **Pre-start check.** Before a job sends, the job's file total (the slicer's grams for a plain G-code file, the plate totals for a Bambu plate) is checked against every feeding tray's recorded remaining. A known spool that cannot finish the job holds it (`spool_short`) with the spool and the shortfall named (e.g. "Spool tray 1 (PLA Red) has 40 g left but this print needs 150 g — short by 110 g").
- **Deduct + swap.** At a terminal report (finished, or a confirmed failed print — an unconfirmed start used no filament), the used grams are deducted from the feeding spool — measured grams on the U1, the slicer's file total on Bambu — but only when exactly one tray fed the job; a multi-filament job's per-tray split is not tracked, so its deduct is skipped and logged rather than guessed across trays. A deduct never goes below zero. A tray whose RFID tag UID changes (or whose material/colour changes on an untagged tray) is a DIFFERENT spool: its remaining resets to unknown — the old spool's grams never carry over.
- **Wire.** Per AMS slot in the status push: `remaining_g` (null = unknown) + `remaining_known` (false exactly when `remaining_g` is null). Sent; the dashboard does not read them yet.
- **Dashboard follow-up:** show remaining grams per tray; serve `spool_remaining_g` per tray on farm/jobs (or a spool-starting-grams editor) so the bridge need not rely on the local config alone.

### F.29 Runout mid-print switch (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

When a confirmed print pauses and its source tray no longer reports filament, the bridge decides once per pause episode: resume on a genuine same material + colour tray (preferably another AMS unit — the auto-remap rule: `Safety.MaterialsMatch` + shade-insensitive colour match), or hold with the plain reason when no tray matches. A failed resume is retried at most 3 times per episode, then the bridge stops deciding until the state changes. Any other pause (an operator pause, a tray that still reports filament, a print that never confirmed started) is left alone — the switch itself is the printer's own AMS backup behaviour; the bridge's job is the decision + the resume call.

- **Report — POST /wp-json/c3d-shipping/v1/farm/runout-switch (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `action` (`resume` | `hold`), `from_slot` (the empty tray), `to_slot` (the resumption tray, `""` on hold), `reason`. A hold also goes out as a job-report `held` with the same reason. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/runout-switch` handler (record the switch on the job) and the held-job display.

### F.30 Wear leveling + print hours (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard display is follow-up work)

The bridge accumulates printing time per printer in `print-hours.json` next to `bridge-config.json` (one status tick at a time; a gap over 10 minutes credits nothing — the bridge was not observing, so the time is never invented). A finished job bumps the printer's job count. The hours feed two features: wear leveling (this item) and maintenance hours (§F.44, V2b).

- **Wear leveling.** When several printers can take a job (batch mode §F.33, copy failover §F.34), the bridge prefers the eligible printer with the fewest print hours; ties break by printer name. The preference is named in the log/reason ("'U1' has the fewest print hours (5 h) of 3 eligible printers").
- **Wire.** Per printer in the status push: `print_hours` (hours, 0 when unknown) + `print_hours_basis` (`accumulated` = the bridge's own tick accumulation; `printer_total` = a printer-reported lifetime figure, V2b). Sent; the dashboard does not read them yet.
- **Dashboard follow-up:** show print hours per printer; the maintenance-due display (§F.44, V2b) reads these hours.

### F.31 Ship-by warning (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

When a queued job cannot finish by its ship-by date given the current queue and printer state, the bridge reports the warning with the job, the ship-by date, and the earliest it could finish — once per job per day, a warning only, never a hold or a reorder.

- **Computation.** Earliest finish = the live `remaining_seconds` of the job printing on that printer right now + the cached-plate estimates of the queued jobs ahead of it on the same printer (in dashboard order) + its own estimate. Every estimate comes from the plate cache (§F.32: a cached plate for the same library file + model + plate) — a job with no cached estimate, or with a job ahead of it that has none, is `cannot_compute`: logged with the missing estimate named, never reported with a guessed finish time. A bare ship-by date means end of that day UTC; a timestamp is taken as given; unix seconds also parse.
- **Report — POST /wp-json/c3d-shipping/v1/farm/ship-by-warning (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `ship_by` (the served value verbatim), `ship_by_unix`, `earliest_finish_unix`, `queue_ahead_minutes`, `reason`. Only `at_risk` verdicts are reported. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** serve `ship_by` on farm/jobs (the bridge reads it from the job's extension data today — it is not a contract `bridge_reads` field until the dashboard serves it); the `farm/ship-by-warning` handler and the at-risk display.

### F.32 Parallel slicing + plate cache (2026.1207.1905-offline-queue-spool-batch — bridge; no dashboard change)

- **Parallel slicing (bounded: 2).** At most TWO slices run at once across both front-ends (the poller + the slice service share `SliceEngine.Gate`, widened from 1 to 2). The poll loop checks every slice in flight, then starts more while under the bound — slicing never blocks the poll loop. Each slicer process runs at BelowNormal priority on Windows, so two concurrent slices never starve a running print.
- **Plate cache (reprint without re-slicing).** The last sliced plates are kept under the temp dir (`plate-cache/`, manifest `plate-cache.json`): at most 8 plates, at most 500 MiB total, LRU eviction oldest-first, never a plate for a live or queued job. The fingerprint covers the input file (SHA-256), the target model + plate, the preset FILES (file name + content hash, so an edited preset never serves a stale plate), the quantity, the effective tool, the arrange offset, and the support fields. A lookup verifies the cached file still exists at the recorded byte size — a mismatch deletes the stale entry and re-slices. A cache hit claims the slice job first (same rule as a fresh slice: a 4xx refusal means another bridge owns it), then reports the cached plate as done with "(reused cached plate; no re-slice)" in the reason. The cache also records each plate's slicer totals (estimated minutes + grams) for the §F.31 ship-by estimates.
- **Dashboard follow-up:** none — the cache is entirely bridge-local. (A slice job re-served after a failed report still re-slices when no cache entry exists; that is the pre-existing behaviour.)

### F.33 Batch mode (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

One file printed as many copies spread across every free eligible printer at once; the matching rules are unchanged (same printer model the file was sliced for, idle, and an AMS tray matching the job's material + colour by the send-time remap rule).

- **Plan.** The parent job is copy 1 on its named printer and proceeds down the normal path; the extra copies are planned one per other eligible printer, least-used first (§F.30), with 1-based copy indices across the whole batch. Copies past the eligible printers stay unplaced — they wait for a printer to free up, never double-booked. The plan persists in `batch-state.json`, so a re-served start dispatch never re-plans the same batch.
- **Report — POST /wp-json/c3d-shipping/v1/farm/batch-plan (PROPOSED, dashboard handler does not exist yet).** Fields: `parent_job_id`, `copies` (array of `{copy_index, printer, printer_ip}`). The dashboard answers `{ ok, children: [{ copy_index, job_id }] }`; a 404 or any failure means the dashboard has no handler yet and the bridge falls back to a single multi-copy plate (the attempt is not retried every poll). Child copies arrive later as their own farm jobs (`copy_of` = parent job id, `copy_index` set) and start through the normal dispatch path. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** serve `batch_mode` on farm/jobs (the bridge reads it from the job's extension data today — it is not a contract `bridge_reads` field until the dashboard serves it); the `farm/batch-plan` handler (create the child jobs) and the batch display.

### F.34 Failover for copies (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

If a printer dies mid-batch, the copies it didn't finish move to another eligible printer on their own; the job record says which copies moved where.

- **Rule.** When a batch copy (or parent) is reported `interrupted` (printer silent 10 minutes mid-print), the unfinished copies on that printer move to other eligible printers — one printer per copy, least-used first (§F.30). A finished copy is never moved or duplicated. A copy with no eligible replacement stays interrupted and the dashboard re-queues it when a printer frees up. The move is recorded in the plan store (the copy's printer becomes its new printer) and named in the interrupted reason ("copy 2 moved to 'X2D'").
- **Report — POST /wp-json/c3d-shipping/v1/farm/batch-failover (PROPOSED, dashboard handler does not exist yet).** Fields: `parent_job_id`, `copy_index`, `job_id`, `from_printer`, `to_printer`, `reason`. The copy's own `interrupted` job-report carries the same move, so the record exists even before this endpoint exists. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/batch-failover` handler and the moved-copy display.

### F.35 Disk watch on the shop PC (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

The bridge monitors the drive it works on (the temp dir's drive, read every 5 minutes) and warns the dashboard before it fills up.

- **Thresholds (recorded).** Warn below 5 GiB free OR below 10% of total, whichever trips first. Critical (auto-clean) below 2 GiB free, targeting 5 GiB free again. At most one auto-clean per 10 minutes. An unreadable drive reports `unknown` — never a guessed number.
- **Auto-clean.** Old sliced plates/temp files, oldest-first, never the plate cache (it manages itself by LRU), never a file for a live or queued job (a file whose path names a live farm or slice job id), never anything written in the last 10 minutes.
- **Wire.** The state rides every status push as top-level `disk_free_bytes` / `disk_total_bytes` / `disk_state` (`ok` | `warn` | `critical` | `unknown`); a warn is reported to the dashboard at most every 30 minutes, a critical state or a clean at once. Report — POST /wp-json/c3d-shipping/v1/farm/disk-watch (PROPOSED, dashboard handler does not exist yet). Fields: `drive`, `total_bytes`, `free_bytes`, `state`, `reason`, `cleaned_files`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/disk-watch` handler and the drive-state display.

### F.36 Targeted recovery (2026.1207.1905-offline-queue-spool-batch — bridge; no dashboard change)

If just one printer connection dies, the bridge restarts only that connection — not the whole bridge. Only for a printer that was live this run (a printer never seen live has no connection to restart), only for a transport reason (`no_ping` | `port_closed` | `no_messages` — the §F.20 classifier's word; `unknown` never qualifies), and only when the backoff says an attempt is due: 60 s after attempt 1, 5 min after attempt 2, at most 3 attempts per episode, then the bridge gives up on that episode and the dashboard's offline alert is the record. A live report resets the episode. The recovery itself is the adapter's own reconnect (Bambu: the MQTT push recovery; Snapmaker: a fresh `/printer/info` query — Moonraker is stateless HTTP, so there is no socket to restart). No dashboard change: the recovery is visible only as the printer coming back online.

### F.37 First-layer result (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

The bridge reports the printer's first-layer inspection result per job, once, at the terminal state (finished or failed).

- **Evidence first.** The Bambu MQTT `print` object carries NO first-layer *result* field. First-layer inspection is a detector setting (`first_layer_inspector` in the xcam config, `layer_inspect: true` in the project_file send command); support is indicated only by the `has_lidar` capability. The outcome surfaces only as the HMS info code `0C00-0300-0003-000B` ("Inspecting first layer (lidar scan around layer 2)"). So the report is honest about what was observed, never a guessed pass/fail: capability + whether inspection was enabled at send + whether the inspection code was seen (and when) + `first_layer_result` = `not_reported` (always, today).
- **Capability by model.** Lidar lives on the X1 class (X2D, X1C: true); the P1 class (P2S, P1S, P1P) and A1 have a toolhead camera, not lidar (false); anything else is null (unknown, never guessed from the model name).
- **Send flags.** `timelapse` is now 1 on every Bambu send and `layer_inspect` is 1 ONLY on lidar models (X2D — Bambu Studio's own default there) and stays 0 on the P2S (a camera-only printer — inspection needs lidar, and sending the flag there would be guessing what the firmware does with it). Before this build both flags were 0, so no bridge-started print ever produced a timelapse or a first-layer inspection. The flags are recorded per job, so the reports say what was enabled at send.
- **Report — POST /wp-json/c3d-shipping/v1/farm/first-layer (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `has_lidar`, `layer_inspect_enabled`, `inspection_observed`, `inspection_observed_unix`, `first_layer_result` (`not_reported`). No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/first-layer` handler and the first-layer display.

### F.38 Photo per print (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

A camera snapshot is attached to every finished and failed print record — one attempt at the terminal state, reusing the adapter's existing snapshot path (`TryGetSnapshotAsync`).

- **Honest status.** `attached` (the JPEG rides as base64), `no_camera` (the printer has no camera feed configured — no attempt was made, and the record says so instead of faking one), `failed` (a camera exists but the snapshot call returned nothing). A failed print still gets its photo attempt — a failed print's photo is often the most useful one.
- **Report — POST /wp-json/c3d-shipping/v1/farm/job-photo (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `job_status` (`finished` | `failed`), `printer`, `photo_status`, `photo_base64` (null unless attached), `captured_unix`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/job-photo` handler and the photo display on the job record.

### F.39 Guided first-run setup (2026.1207.1933-telemetry-setup-tray — bridge; no dashboard change)

A tray-guided flow (tray menu → "Guided setup…"), step by step in plain words: pairing → adding printers → one test step → done. A step that cannot complete says why, in plain words, and stops instead of guessing.

- **Pairing.** The dashboard URL is REQUIRED and must be an http(s) URL — prefilled from `bridge-setup.json` next to the exe when it is still present (it is consumed on first start, so usually already gone), else from the saved config, else typed by the owner; never assumed. The pairing code comes from the dashboard (single-use, 30-minute expiry); the machine name slugifies (blank defaults to `bridge`). The exchange itself is the existing `RunPairingSetupAsync`; the bind-PIN prompt (the 6-digit code, rotating every 90 seconds) is routed to a small dialog instead of the console, which does not exist in tray mode — a fresh PIN is asked for on every retry, exactly like the console flow.
- **Adding printers.** A network scan (`ScanNowAsync`, throttled 2 min) lists what it found (name — IP (serial)); the owner picks the printer to test with, and Next adds the found printers to `bridge-config.json` (skipping ones already there, by serial or IP). A scanned Bambu printer still needs its LAN access code typed in Configure before it can connect — the scan cannot learn it, and the wizard never invents one; the step says so on the screen.
- **Test step.** Checks each configured printer answers on the network and is ready (a live status read, 30 s budget). It does NOT print a test file: the bridge ships no built-in test model, and inventing one would be guessing. The first real print is sent from the dashboard, which is the normal flow — the step says so. A printer that does not answer stops the step with the plain reason (on? same Wi-Fi?).
- **Dashboard follow-up:** none — the flow is entirely bridge-local.

### F.40 Printer storage cleanup (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

The bridge warns before a printer's internal storage fills up, and prunes old plates when nearly full.

- **Evidence first.** Newer Bambu firmwares (H2D, X1C) report a `storage: {free, total}` block in the `print` push_status, plus `sdcard` and the `home_flag` HAS_SDCARD_NORMAL bit; P1S/A1 with no SD card do not report it. The U1 reports it through Moonraker `GET /server/files/directory?path=gcodes&extended=false` → `result.disk_usage.{total, used, free}`. When a printer reports no figure, the state is `unknown` — never a guessed total.
- **Thresholds (recorded).** Warn below 10% free OR below 500 MiB. Critical below 5% free OR below 200 MiB.
- **Prune (critical only, at most once an hour per printer).** Old plates oldest-first by modified time (files with no known age prune last), never the currently printing file, newest 5 timelapses always kept, stopping when free reaches 10% of total. The file list comes from FTPS `/cache` + `/timelapse` on Bambu and the Moonraker file list on the U1; a delete that fails is logged and the prune continues with the rest. The freed bytes reported are the files actually deleted.
- **Wire.** The state rides every status push per printer (`storage_free_bytes` / `storage_total_bytes` / `storage_state`); a warn/critical state is reported at most once an hour per printer. Report — POST /wp-json/c3d-shipping/v1/farm/printer-storage (PROPOSED, dashboard handler does not exist yet). Fields: `printer`, `free_bytes`, `total_bytes`, `state`, `pruned_files`, `freed_bytes`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/printer-storage` handler and the storage display.

### F.41 Temperature watch (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

A nozzle/bed/chamber temperature outside its safe band while printing pauses the print and alerts — a second layer under the printer's own safety.

- **Thresholds (recorded).** The band is the printer's own live target temperature ±15%, with a ±10 °C floor (a low target's 15% would be a hair-trigger band). The source is the live target temps (Bambu push temps, U1 Moonraker thermals), never a hardcoded material profile — no profile is guessed. A channel with target 0 (not heating) or no live reading is unwatched.
- **Guards.** A channel arms only once observed IN band during this print (the heat-up ramp would otherwise breach at every start); a breach must hold 120 seconds before the pause fires; a target change mid-print re-arms the channel from scratch (the sustain clock from the old target never carries over). One pause + one alert per breach episode; the gate clears when every channel reads back in band, so a second genuine breach later in the same print fires again. A failed pause still alerts (`pause_failed`) — the dashboard must know the print is running hot even when the pause did not land.
- **Report — POST /wp-json/c3d-shipping/v1/farm/temperature-alert (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `channels` (breached channel names), `live_temps`, `target_temps`, `bands_c`, `sustained_seconds` (120), `action` (`paused` | `pause_failed`). A successful pause also goes out as a job-report `paused` with the breach detail. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/temperature-alert` handler and the alert display.

### F.42 Wi-Fi signal per printer (2026.1207.1933-telemetry-setup-tray — bridge; dashboard display is follow-up work)

The status push carries each printer's Wi-Fi signal where the printer reports it — never an invented value.

- **Source.** Bambu SSDP `DevSignal.bambu.com`, already parsed in-repo (`Discovery.cs`, `SsdpPrinter.SignalDbm`). The bridge keeps the last heard SSDP list (`NetworkDiscovery.LastHeardSsdp`) and the Worker notes each signal once per tick into a 24-hour store (serial key first, IP key as fallback — a printer that moved keeps its serial signal; a printer with no serial falls back to IP). A signal older than 24 hours reads as unknown.
- **U1.** Moonraker has no Wi-Fi signal API — the U1 reports null, always.
- **Wire.** Per printer in the status push: `wifi_signal_dbm` (dBm, null when never heard or stale) + `wifi_signal_observed_unix` (UTC epoch of the observation). Sent; the dashboard does not read them yet.
- **Dashboard follow-up:** show the signal per printer (and the staleness — a printer whose signal is hours old is worth a glance at the shop Wi-Fi).

### F.43 Tray quick actions (2026.1207.1933-telemetry-setup-tray — bridge; dashboard reads the new job-report status)

Pause, resume, and cancel the current print from the tray menu, each with a confirm step.

- **Menu.** "Pause current print", "Resume current print", "Cancel current print…" sit under Open Dashboard in the tray menu. Each is enabled per the live print state (pause when a print is printing, resume when one is paused, cancel when one is printing or paused) — disabled, never hidden, so the owner can see they exist. With several prints running at once (batch mode), a small picker lists them (printer — file) and the owner chooses; with none in the right state, a plain-words box says so instead of acting on the wrong print.
- **Guards.** The FarmPoller re-reads the live state from the adapter before acting — a print that is not in the expected state right now is left alone (the guard for a stale menu). Cancel drops the monitor entry (so the monitor does not report a second 'finished' when the printer goes idle), marks the bed for confirmation on a Bambu (a cancelled print may leave remains), and reports the job `cancelled` with the operator's reason — the record is never deleted. The tray cancel is a distinct path from the dashboard stop dispatch, which reports `finished`.
- **Wire.** Job-report `values.status` gains `cancelled`. No new endpoint — the cancel travels on the existing job-report.
- **Dashboard follow-up:** understand `cancelled` as a job-report status (display + any status filters).

### F.44 Maintenance hours (2026.1207.1933-telemetry-setup-tray — bridge; dashboard decides due-ness)

The bridge tracks print hours per printer (§F.30 — tick accumulation in `print-hours.json`; U1 lifetime figures from Moonraker `GET /server/history/totals` → `result.job_totals.{total_print_time, total_jobs}`, basis `printer_total`) and reports the maintenance state from those hours, at most once a day per printer.

- **Honesty.** No printer-reported maintenance interval exists in any payload the bridge has read, so the due list is EMPTY and `intervals_source` = `none_dashboard_decides` — the bridge reports hours, the dashboard decides due-ness. No interval is invented (nozzle/bed/filter thresholds are the dashboard's to set, from the printer's own guidance when it has one).
- **Report — POST /wp-json/c3d-shipping/v1/farm/maintenance (PROPOSED, dashboard handler does not exist yet).** Fields: `printer`, `print_hours`, `print_hours_basis`, `due_items` (empty today), `intervals_source`, `note`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/maintenance` handler, the maintenance-due display, and the interval policy (hours per item, per printer model).

### F.45 Timelapse per print (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

The bridge fetches the printer's own timelapse for each finished print and attaches it to the job record. Timelapses attach to finished prints only; a photo (§F.38) attaches to finished AND failed prints.

- **Source + match.** Bambu only: the send command's `timelapse` flag is now 1 on every Bambu send (all shop Bambus have cameras; the file lands on the SD card under `/timelapse/`), fetched at finish over FTPS. The timelapse filename scheme is not established from any source the bridge has read, so the match is by elimination: at finish, list `/timelapse/`, exclude every file already attached to an earlier job (persisted `timelapse-state.json`, so a restart never re-attaches the same file), take the LARGEST remaining file. The attached filename travels with the report so a wrong pick is visible. A finished print whose printer made no timelapse reports `not_produced` (with the printer's own `ipcam.timelapse` setting as a diagnostic hint in the log). The U1 has no timelapse source — it reports `not_produced`.
- **Bounds (recorded).** Files over 25 MiB are reported metadata-only (filename, size, SHA-256) with status `too_large` — never uploaded as base64. The local cache keeps the last 5 files / 500 MB total, LRU oldest-first, never a file for a live or queued job.
- **Report — POST /wp-json/c3d-shipping/v1/farm/job-media (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `media_kind` (`timelapse`), `status` (`attached` | `not_produced` | `too_large` | `failed`), `file_name`, `file_size_bytes`, `sha256`, `media_base64` (only when attached and 25 MiB or under). No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/job-media` handler and the timelapse display on the job record.

### F.46 Chamber check for tricky materials (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

Before starting an ABS/ASA print, the bridge warns if the chamber is too cold. Warn only — never blocks a print.

- **Rule.** Warns when a tricky material is in the file AND the file commands a chamber temperature (first `M141 S` in the G-code, now parsed as `GcodeDeclaration.ChamberTemp`) AND the live chamber temperature is known AND below that target. Every other case returns no warning with the reason naming which piece was missing (no ABS/ASA in the file; no M141 in the file; no live chamber reading; warm enough). "Tricky" is ABS or ASA by normalized token, including filled variants (ABS-GF, ASA-CF) and vendor-prefixed labels ("Bambu ABS").
- **Report — POST /wp-json/c3d-shipping/v1/farm/chamber-warning (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `material`, `live_chamber_temp`, `file_chamber_temp`, `reason`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/chamber-warning` handler and the warning display.

### F.16 Firmware push — U1-on-Paxx remote update, batched rollout (2026.1206.0381-merged, from 2026.1206.0379-firmware-push dashboard + bridge 2026.1206.1809-firmware-push; gate + rollback in bridge 2026.1206.1810-firmware-compat-gate)

**In scope: Snapmaker U1 already running Paxx firmware, with SSH enabled.** Detected by the bridge from the live firmware version string containing `paxx` (e.g. `2.1.2-paxx12-develop-8e851cf`, `2.0.0-paxx12-24`). Out of scope, and shown as such on the Farm tab, never offered a push: stock U1 (no SSH, no firmware-config) — "not eligible — stock firmware, USB install only"; Bambu (OTA-signed packages, no user-installable `.bin`, no SSH) — "not eligible — managed by Bambu OTA", with its real OTA state (`upgrade_new_version` / `upgrade_new_version_state`, shown raw) beside it. If eligibility cannot be proven, the printer is not eligible.

**Transport — SSH, the printer downloads the file itself.** The bridge opens SSH to the printer as root. The password comes from bridge-config.json (per-printer override; default the documented `snapmaker`) — it NEVER leaves the PC and NEVER goes to the dashboard. Host key: trust-on-first-use, pin the fingerprint in bridge-config, warn on change — never blindly accept. The bridge does NOT transfer the 256 MB `.bin` through itself: it runs on the printer (over SSH) `curl -L -f -o /userdata/fw_push.bin <firmware_url>`, verifies size (≥ 50 MB, must equal `firmware_size` when given) and SHA256 (`firmware_sha256` when given), then runs `/home/lava/bin/systemUpgrade.sh upgrade all /userdata/fw_push.bin` — the stock script Paxx's own firmware-config functions run. The stop token for install completion is "upgrade soc finish, prepare to reboot" — after it, the printer reboots. A lost SSH connection AFTER the stop token is expected (the printer reboots); a lost connection BEFORE the token is a failure ("connection lost during install; check the printer") and the post-reboot version check resolves the true state. SSH library: SSH.NET (Renci.SshNet) via NuGet. If NuGet restore fails in the build environment, the bridge builder must say so plainly and stop — never shell out to ssh.exe with a password on the command line.

**Paxx release channels (dashboard weekly check, GitHub releases list, one fetch).** `stable` = latest non-prerelease; `testing` = latest tagged pre-release (the `rolling` tag is never testing — it is a moving tag, not a release); `develop` = the release tagged exactly `rolling`, always the tip of develop. Asset names are `U1_<profile>_*_upgrade.bin` where profile is `extended` / `extended-afc` / `extended-multiace`; a channel+profile with no asset has no file and is never offered. SHA256 + size come from the release's Checksums table, falling back to the asset's own digest/size when the table has no row for the file; when both exist and disagree, the file is refused. The version is parsed from the asset filename (the `rolling` tag carries no version — the version is `2.1.2-paxx12-develop-8e851cf` in the asset name). Develop versions do not order like tagged builds: two different develop strings mean the printer is behind the rolling tip (the tip is by definition newest); only an exact string match counts as up to date.

**Safety gates (both sides enforce).** Dashboard: a push is offered only for eligible printers (U1-on-Paxx AND `firmware_ssh_reachable`) AND only for firmware proven compatible with that printer — the compatibility gate (§V: exact model + variant + channel + file, unknown = refuse) runs at selection and again at confirm; a rollback target goes through the same gate and the confirm screen flags it as a rollback naming both versions (§V); a push is queued ONLY from the confirm screen, which names the printer, its current version, the target version and channel, and the rollback path (for the U1: the stock `.bin` from the firmware page, same USB steps). Bridge: immediately before executing, re-check via Moonraker that the printer is idle — not printing, not paused mid-print, no job assigned that would auto-send — refuse with a plain reason otherwise; also refuse while the bridge itself is mid-update. After the update the bridge must re-read the firmware version (poll Moonraker until the printer answers again) and report it; the dashboard shows `done` ONLY when the reported version equals the target. A failure must leave the printer usable and say so plainly, with the rollback path shown on that printer's row. Firmware NEVER auto-updates: pushes are operator-started only, never scheduled or automatic — the batched rollout below is operator-started, never automatic.

**Batched rollout — at most N concurrently updating.** A rollout queues its printers and runs at most N concurrently updating; the rest wait queued. N is the dashboard setting `c3d_firmware_batch_size` (default 5, per-setting save like every other dashboard setting, clamped 1–25). The firmware file is fetched once: the dashboard resolves the release metadata once, and every printer in the rollout downloads the `.bin` direct from the release host — no per-printer download through the server, no per-printer re-fetch of metadata. Per-printer failure isolation: one printer failing (timeout, offline, bad file, checksum mismatch) is recorded on that printer's row and the rollout continues with the next queued printer. The rollout ends with a per-printer result list (`done` / `failed` + reason). A printer that stops being idle between queueing and dispatch is marked failed with "no longer idle" and the rollout moves on — never dispatched onto a printing printer.

**Dashboard obligations (2026.1206.0381-merged).** The dashboard renders the Farm tab firmware section (per-printer current version live-read, latest available for its model/brand/channel, update state `up to date` / `update available` / `updating` / `failed` / `unknown`), summary counts at the top, filters by model and by update state, and paginates (25 rows a page — hundreds of printers never render at once). It extends the U1 tracking with the Paxx GitHub releases channels above without breaking Bambu / Snapmaker-stock tracking. It serves `firmware_push` on the farm-controls channel with exactly the fields in §F.1, reads the `status` + `rollout_id` on the control-report channel, stores the four printer status fields from §D.2, advances rollouts to the batch cap as pushes complete or fail, and verifies a push only when the printer's reported version equals the target. It never queues a push except from the confirm screen.

**Bridge obligations (2026.1206.1810-firmware-compat-gate).** The bridge reads `firmware_push` from the farm-controls poll, probes SSH reachability per U1-on-Paxx printer and reports `firmware_ssh_reachable` / `firmware_ssh_error` on every status push, reports `firmware_push_state` / `firmware_push_detail` on every status push, executes the SSH download → verify → `systemUpgrade.sh` flow above with the idle re-check, reports progress through the control-report `status` values, re-reads the firmware version after the reboot, and never installs while printing or while the bridge itself is mid-update.

## G. Bed snapshot & camera refresh

### G.1 Bed snapshot — POST /wp-json/c3d-shipping/v1/farm/bed-snapshot

Bridge sends; dashboard reads. A snapshot NEVER sets `bed_confirmed`. The dashboard itself sets `bed_confirmed` from its own reference comparison of the snapshot (Auto Bed Check, 2026.1118.0214) — that is a dashboard-side decision, not a bridge claim: the bridge never sends `bed_vacant` and never sets the bed state. Response: `{ ok, printer_name, printer_ip, captured_unix }`.

| Field | Values / notes |
|---|---|
| printer_name | |
| printer_ip | At least one of `printer_ip` / `printer_name` is required |
| printer_type | |
| captured_unix | Unix seconds, within the last 24 hours |
| snapshot_base64 | Base64 JPEG, 100 bytes–2 MB, SOI marker required |
| snapshot_source | `owner_snapshot_url` / `auto_discovered_*` |
| feed_type | `none` / `mjpeg` / `webrtc` / `hls` / `http` / `rtsp` / `other` |
| feed_url | HTTP(S) only, credentials stripped, or `''` |
| camera_available | Boolean |

### G.2 Camera refresh — GET /wp-json/c3d-shipping/v1/farm/camera-refresh

Dashboard serves `{ requests }`: a map of printer IP → unix time. The bridge reads `requests`. Requests older than 10 minutes are pruned by the dashboard.

## H. Legacy bridge jobs — GET /wp-json/c3d-shipping/v1/bridge/jobs, POST /bridge/job-report

### H.1 Jobs (GET, query `bridge=<name>`)

Dashboard serves envelope `{ jobs, source }`; the bridge reads all fields.

| Field | Values / notes |
|---|---|
| job_key | = the farm job id |
| order_id | Number |
| printer_name | |
| items | Array of `{ name, qty }` (one item: the job title) |
| color | Free text |
| material | Free text |
| safety_verdict | Always `held` here, on purpose — farm execution is owned by FarmPoller via farm/jobs, never by this mirror. |
| file_url | |
| file_name | |
| file_sha256 | |

### H.2 Job report (POST, legacy)

Bridge sends; dashboard stores `job_key` + `status` only — the rest are accepted-but-ignored.

| Field | Values / notes |
|---|---|
| job_key | |
| status | `started` / `progress` / `completed` / `failed` / `refused_unsafe` / `cancelled` |
| order_id | Sent; dashboard ignores |
| printer_name | Sent; dashboard ignores |
| progress_percent | Sent; dashboard ignores |
| reason | Sent; dashboard ignores |
| snapshot_base64 | Sent; dashboard ignores |

## I. OCR — GET /wp-json/c3d-shipping/v1/bridge/ocr-jobs, POST /bridge/ocr-report

### I.1 Jobs (GET)

Dashboard serves envelope `{ jobs }`; each job: `job_id`, `gmail_id`, `pdf_b64`, `file_name`. The bridge reads all four.

### I.2 Report (POST)

Bridge sends; dashboard reads `job_id` + `text` only. Response: `{ ok, stored }` (+ `tracking` when stored).

| Field | Values / notes |
|---|---|
| job_id | |
| text | Extracted text only — never a PDF, never an image |
| engine | `tesseract`. **Sent; dashboard ignores.** |
| status | **Sent; dashboard ignores.** |
| reason | **Sent; dashboard ignores.** |

## J. Lithophane — GET /wp-json/c3d-lithophane/v1/generation-jobs, POST /generation-report

Separate plugin (`c3d-lithophane`), same rule.

### J.1 Jobs (GET)

Dashboard serves envelope `{ jobs }`; the bridge reads all fields: `job_id`, `order_id`, `photo_name`, `photo_size`, `drive_file_id`, `drive_folder_id`, `target_model`, `slicer` (`orcaslicer` / `snapmaker-orca` / `bambu-studio`), `preset_printer`, `preset_process`, `preset_filament`.

### J.2 Report (POST)

Bridge sends; dashboard reads all fields. Response: `{ ok, drive_verified }` on `done`, `{ ok }` on `failed`.

| Field | Values / notes |
|---|---|
| job_id | |
| status | `done` / `failed` |
| reason | Free text |
| model_3mf_name | Dashboard file name, used verbatim (§L) |
| gcode_name | Same |
| plate_3mf_name | Same |
| model_bytes | Number |
| gcode_bytes | Number |
| layers | Number |

## K. Install, pairing & device config

### K.1 Pairing exchange — POST /wp-json/c3d-shipping/v1/bridge/pairing/exchange

No Bearer key; the code is the credential (single-use, 30-minute expiry).

| Direction | Fields |
|---|---|
| Bridge sends | `code`, `machine_id`, `machine_name`, `pin`, `system_serial`, `ip_address` |
| Dashboard returns | `bridge_key`, `machine_id` (no `machine_name` — the bridge keeps its own) |

`pin` (2026.1203.1790, dashboard 0326): the rotating bind PIN (90-second TOTP), sent as null when none was given; required only when the dashboard has the rotating PIN enabled — a missing, wrong, or expired PIN fails with a generic 401 and does not burn the code, so the bridge prompts (masked) and retries, up to 3 attempts total — re-prompting for a fresh PIN on each 401 (never resending the expired one). The code from the window just before the current one is also accepted. `system_serial` / `ip_address` (2026.1203.1790, §D.5): this PC's system serial + primary local IPv4, so the dashboard can dedupe a re-register on the serial instead of adding a "-2" record; read by dashboard 0326.

### K.2 Prepackaged setup file — bridge-setup.json

Written by the dashboard installer into the install zip; read once by the bridge on first start, then deleted. Fields: `dashboard_url`, `machine_id`, `machine_name`, `bridge_key`. All optional except `bridge_key`; a missing `dashboard_url` means `https://creat3dworld.com`.

### K.3 Device config — POST/GET /wp-json/c3d-shipping/v1/bridge/device-config

**The one camelCase exception.** The device-config blob predates the snake_case wire and keeps its camelCase keys on both sides. Do not "fix" it to snake_case — the pull side reads camelCase.

Push (bridge sends `{ bridge, printers[] }`; `bridge` is legacy and ignored):

| Field (per printer) | Notes |
|---|---|
| name | |
| type | |
| ip | |
| deviceId | = serial (Bambu) or Moonraker hostname (Snapmaker) |
| username | |
| password | |
| apiKey | Sent; dashboard does not read it |
| serial | |
| accessCode | |
| paxxUser | |
| paxxPassword | |
| loginUser | |
| loginPassword | |
| camera | Boolean |
| mac | |
| second_address | Dashboard-served on the fetch (2026.1129.0301-second-address): the registry's fallback address for the printer, matched by serial first, then by IP; absent when none is recorded. The bridge reads it (2026.1129.1775) — see §F.12. A row the bridge itself carries a second_address on keeps the bridge's value. |

Fetch (dashboard returns `{ printers[], stored, stored_at }`); the bridge pull reads `ip`, `type`, `name`, `deviceId`/`serial`, `username`/`paxxUser`/`loginUser`, `password`/`paxxPassword`/`accessCode`/`loginPassword`, `mac`, `second_address`. The dashboard stores the blob encrypted and returns it verbatim; it reads `name`/`ip`/`type`/`serial`/`deviceId` from it only to fill heartbeat rows.

## L. File naming

- **The dashboard names all files and plates.** The bridge uses `file_name`, `file_url`, and `file_sha256` verbatim. It never renames a file, never invents a file name, and never serves a file under a different name than the dashboard gave it.
- **Printer file names never contain `_`** (Marlena's rule, Nov 6, 2026). Slice outputs reported to the dashboard are named `plate<N>.gcode` — the slicer's on-disk file is `plate_<N>.gcode` and the bridge looks it up by that name, but only the stripped name is ever reported or stored. Uploads with `_` are refused by the dashboard.
- **Drive folders are dashboard-named:** `3MF files`, `Sliced G-code files`, `Lithophane Orders / order-<number>/`. The bridge reads them from its Drive sync copy using the configured folder names; it never invents a folder name.
- **`machine_id`** is a lowercase slug, `[a-z0-9_-]` only (e.g. `3d1pc`, `3d2pc`).
- **Library file ids** are dashboard-issued (`lib_…`).

## M. Out of scope — not dashboard names

These cross the wire or the LAN but are owned by someone else, and this contract does not define them:

- **Bambu HMS codes** (e.g. `0300-8017` "Foreign Objects on Build Plate") — Bambu's names. The bridge reads them from the printer and repeats the code verbatim in reasons; the dashboard matches on the code and the full phrase.
- **Bambu MQTT `print` object** (`gcode_state`, `mc_percent`, `mc_remaining_time`, `ams`/`tray`/`tray_type`, `hms`/`code`/`attr`, `print_error`, `subtask_id`) — Bambu's names.
- **Moonraker objects** (`print_stats.state`, `server/files/list`, `server/history/list`, configfile, webcam list) — Moonraker's names.
- **Bridge-local `bridge-config.json` keys** (slicer paths, poll intervals, `drive_sync_root`, `home_power_allowed`, `auto_update`, `non3d_printers`, `action1_*`, lithophane paths) — bridge-local. Only the keys that cross the wire are in this contract: `dashboard_base_url`, `bridge_name`, `machine_id`, `machine_name`.
- **WordPress error codes** (`c3d_farm_no_job`, `c3d_slice_no_job`, …) — dashboard-internal.
- **Printer `native_state`** — the printer's own raw word, verbatim, never a dashboard name.

## N. Known non-conformances (open — fix is a separate build)

### N.1 Printer-moved report — fixed in bridge 2026.1109.2136-printer-moved-names

- **Bridge sends** (`DashboardClient.ReportPrinterMovedAsync`, called from `IpReconciler`): `printer_name`, `printer_type`, `old_ip`, `new_ip`, `evidence`, `serial`.
- **Dashboard reads** (`C3D_Watchtower::rest_printer_moved`): `printer_name`, `printer_type`, `old_ip`, `new_ip`, `evidence`, `serial`.
- **Was broken until 2136:** the bridge sent `name`, `type`, `match_evidence` instead, so `printer_name` was absent and the handler returned 400 "A printer move report must name the printer and both addresses." **Every printer-move report from the bridge failed.** Fixed by renaming the three keys on the bridge side only — the dashboard names were canonical throughout.

## O. Changing this contract

1. The dashboard defines the new or renamed name here (this file + `CONTRACT.json`) first.
2. The dashboard serves it.
3. The bridge reads it.
4. Run `tools/check-contract.py` — it must PASS — before either build ships.
5. Update the "Audited against" line at the top with the new dashboard and bridge versions.
6. A rename is never one-sided: the contract, the dashboard, and the bridge change together, or not at all.

## P. Blender mesh jobs — GET /wp-json/c3d-shipping/v1/farm/blender-jobs, POST /farm/blender-report

Blender runs on a bridge machine (3d1PC), never on the web server. The dashboard queues a mesh job per library file from the "Check mesh" / "Fix mesh" buttons; the bridge runs Blender headless with the bundled scripts (`tools/blender/mesh_report.py`, `clean_for_print.py`) and reports the result back. Both actions are manual per file — nothing runs Blender automatically before slicing.

### P.1 Poll (GET)

Dashboard serves envelope `{ jobs }`; each job is the stored blender record plus `input_url` and `input_sha256`. The bridge reads the subset marked ✓.

| Field | Bridge reads | Values / notes |
|---|---|---|
| blender_job_id | ✓ | Dashboard job id, `blender_…` |
| library_file_id | ✓ | e.g. `lib_…` |
| action | ✓ | `mesh_check` / `mesh_fix` |
| input_url | ✓ | Dashboard route serving the library file bytes (`farm/blender-file?blender_job_id=…`) |
| input_sha256 | ✓ | Lowercase hex; a mismatch discards the file |
| input_ext | ✓ | File extension of the library file, lowercase without the dot: `3mf` / `stl` / `obj` / `glb` / `gltf` / `ply`. A `3mf` input is converted to STL on the bridge before Blender sees it (Blender has no 3MF importer; the conversion merges all parts into one mesh). |
| status | — | `pending` / `running` / `done` / `failed`. Served; the bridge filters on `pending` only. |
| machine_id | — | Served; bridge does not read |

### P.2 Report (POST)

Bridge sends; dashboard reads. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| blender_job_id | |
| status | `started` / `done` / `failed`. `started` is the claim (first claim wins). |
| reason | Free text. On `failed`, Blender's own error text (trimmed). On `done`, a one-line summary. |
| machine_id | Sent when the bridge has one; omitted in legacy mode. |
| result | Object. Sent on `done` only. A check result (P.3) or a fix result (`before` + `after`, each a check result). |
| fixed_base64 | Base64 STL of the fixed file, 64 MB cap. Sent on `done` for `mesh_fix` only. |
| fixed_file_name | Fixed STL file name, e.g. `<name>-blender-fix.stl`. No underscore (§L). Sent on `done` for `mesh_fix` only. |

### P.3 Check result object (`result` on a `mesh_check` done)

The bridge sends the counts; the **dashboard computes the verdict** from them (the bridge never sends a verdict). Verdict rule: `pass` only when `manifold` is true AND `degenerate_faces` is 0 AND `loose_verts` is 0 AND `inverted_normals` is 0; anything else is `needs_work`.

| Field | Values / notes |
|---|---|
| manifold | Boolean. True when `non_manifold_edges` is 0. |
| degenerate_faces | Zero-area faces. |
| non_manifold_edges | Edges not shared by exactly two faces. |
| inverted_normals | Faces whose winding disagrees with the mesh's consistent winding (counted by comparing against a recalculated copy). |
| normals_flipped | Boolean. True when the mesh's signed volume is negative (the whole mesh is inside-out). |
| loose_verts | Vertices with no faces. |
| verts | Number of vertices. |
| faces | Number of faces. |
| size_mm_x / size_mm_y / size_mm_z | Bounding-box size in millimetres. |
| volume_cm3 | Absolute volume in cm³ (meaningful only for a closed mesh). |
| min_wall_thickness_mm | Sampled minimum wall thickness in mm (raycast sampling, best effort). `null` when it could not be measured — never guessed. |

A fix result is `{ before: <check result>, after: <check result> }`. The Fix run is Recipe A from the Blender guide: join parts, Merge by Distance, Delete Loose, Degenerate Dissolve, Recalculate Normals, origin to bottom centre, export STL. It keeps the original size (no rescale) and does not decimate. It merges multi-part files into one mesh — a file with separate parts (for example the Ryobi mount's text cutter) comes back as a single merged mesh. The original library file is never overwritten: the fixed file is saved as a NEW library entry.

### P.4 Blender path (bridge-local config, out of scope for the wire)

`blender_path` in `bridge-config.json` is bridge-local only and never crosses the wire. Default `D:\C3D-Tools\Blender\blender.exe` on 3d1PC. Empty or missing = the bridge fails a Blender job honestly ("Blender is not installed on this bridge") instead of guessing a path.

## Q. Bridge configuration health, self-test, machine config & error reporting (0164 / 2139, Nov 10, 2026)

Marlena, Nov 10, 2026: the Nov 2–6 slice failures (22 jobs, "not configured (no executable path)") sat unnoticed for 8 days because nothing surfaced them — no dashboard view of the bridge's slicer setup, no self-test, no error notification. This section makes that impossible: the dashboard shows each bridge's configuration and health, the bridge self-tests on connect, the dashboard holds each machine's config, and **every bridge error is reported and notified**.

### Q.1 Machine config — GET /wp-json/c3d-shipping/v1/bridge/machine-config?machine_id=…

Dashboard serves; bridge reads. The bridge fetches it on startup and whenever a heartbeat/status response carries a `machine_config_version` higher than the version it last applied. The response is one flat object (no envelope).

| Field | Values / notes |
|---|---|
| machine_id | Lowercase slug (§L) |
| machine_name | Display name |
| slicer_default_locations | Object keyed by slicer word (`bambu-studio` / `snapmaker-orca` / `orcaslicer`) → default install directory path, plus a `fallback` key → the fallback install directory used when a slicer location is blank. The dashboard's Settings option (§Q.5); `''` = not set. The bridge installs/discovers slicers there; absent = the `C:\Program Files` fallback. |
| slicer_paths | Object keyed by slicer word → configured exe path. The dashboard-held per-machine config (§Q.5); `''` = not configured. The bridge applies these only for slicers whose local path is blank or points at a missing exe — it never clobbers a working local path. A rebuilt bridge has blank paths, so it pulls the whole config down instead of starting blank. |
| thermal_printer_name | String — the dashboard-selected Windows queue name for this machine (contract §Q.6), `''` = none selected. The bridge applies it only when non-empty; an empty value never clobbers the printer the bridge is already using. The dashboard bumps `machine_config_version` when the selection changes, so the bridge picks it up on its next check (≤ ~60 s). |
| printers | Array of `{ printer_name, printer_ip, printer_type, serial }` — the dashboard's stored printer list for this machine. |
| bridge_version_latest | Latest known bridge version string, e.g. `2026.1109.2139-bridge-config-health`. The dashboard's option; the bridge logs when it is behind. |
| machine_config_version | Integer. The dashboard bumps it on every save of the per-machine config, the slicer default locations, the bridge priority order, or the Debug logging toggle/minutes (when the served `debug_capture_minutes` value changes). |
| owned_printers | Array of printer IP strings this bridge owns, e.g. `["10.0.0.125", "10.0.0.214"]`. Computed at serve time from the bridge priority order (Settings > LAN bridge) + heartbeat freshness (120 seconds): the highest-priority bridge that is online owns every printer; when it goes offline, the next-highest-priority online bridge takes over. The bridge skips MQTT for printers it does not own. |
| debug_capture_minutes | Integer (2026.1119.0221-debug-mode-color-match). Minutes the bridge should run its debug capture for; `0` = off. Served from the dashboard's Debug logging toggle (Settings; default OFF, minutes default 5). The dashboard bumps `machine_config_version` when the served value changes, so the bridge picks it up on its next check. NOTE: this field is in `dashboard_serves` only, not `bridge_reads` — the bridge's `MachineConfig` model does not carry the field yet (the live bridge reads the local bridge-config value at startup); the next bridge build that adds the model field moves it to `bridge_reads`. Served anyway, so the field is live the moment a bridge reads it (unknown JSON fields are ignored by older bridges). |
| home_power_allowed | Boolean (2026.1122.0257-printer-controls). A7 home/power, APPROVED by the owner Nov 22, 2026 19:58 EST ("Yes on 1"): the dashboard may home the print head. Served `true`. Same note as `debug_capture_minutes` above: in `dashboard_serves` only, not `bridge_reads` — the bridge's wire `MachineConfig` model does not carry the field yet (the flag lives in the bridge's local `bridge-config.json`, read at startup); the bridge build that maps the wire field moves it to `bridge_reads`, and until then the local bridge-config value still governs home. Power is NOT enabled by this flag: it has no execution path on any brand (no smart-plug decision), so the bridge keeps reporting it "not supported". |

### Q.2 Slicer config health — inside the `slice_machine` block (heartbeat + status, §D.4)

The bridge reports one entry per known slicer inside the `slice_machine` block it already sends on every heartbeat/status push, under the key `slicer_config` (an array). The dashboard stores it per machine and flags `missing` / `not_configured` prominently on the Slicer tab, and a missing/not-configured slicer also produces an error report (§Q.4).

| Field (per entry) | Values / notes |
|---|---|
| slicer | `bambu-studio` / `snapmaker-orca` / `orcaslicer` |
| path | Configured exe path, or `''` when unconfigured |
| exists | Boolean — the exe file is actually present at `path` |
| version | Exe file version string, or `''` when unknown |
| status | `ok` = path set and exe exists; `not_configured` = no path; `missing` = path set but exe not found |

**Slicer install-location detection — `slicer_status` (2026.1207.0816-slicer-location-detect, bridge half; Marlena Dec 7, 2026: "Don't need to know where each bridge software is installed. The bridge will know and should detect it.")**

The bridge detects each slicer's install location itself and reports only a status word per slicer — never a path. Inside the `slice_machine` block it already sends on every heartbeat/status push, under the key `slicer_status` (an object), the bridge reports one entry per known slicer plus `fallback`. The dashboard shows only found / not-found status, never install paths.

Detection order, per slicer (SlicerResolver): (1) the configured path, IF the file exists — a configured path pointing at a missing file does not count, detection falls through to the real install; (2) the Windows registry uninstall entries (HKLM/HKCU Uninstall, including WOW6432Node, matched by DisplayName; the InstallLocation — else the DisplayIcon directory — searched for every known exe name); (3) known install locations (the dashboard default location + slicer subfolders, Program Files\<Display>, Program Files (x86)\<Display>, D:\C3D-Tools\Slicers\<folders>); (4) PATH. Every known exe-name variant is tried, from SlicerInstaller.Specs' ExeNames table (the single source of truth). OrcaSlicer's primary exe name is the hyphenated `orca-slicer.exe`; the unhyphenated `orcaslicer.exe` is a fallback variant only. Slicing uses the detected path, so a slice works even when no path is configured, and a stale configured path no longer breaks slicing. A detected path is written into the local bridge config only when the configured path is blank or points at a missing exe — a working configured path is never overwritten. A resolved path is never logged in full (log: slicer key + found/not-found + source label only) and never sent to the dashboard.

| Key | Values / notes |
|---|---|
| `bambu-studio` / `snapmaker-orca` / `orcaslicer` | `found` = the exe was located (configured or detected). `not_found` = a path was configured but the file is missing and no install was detected, OR nothing was configured/detected but a fallback directory IS set. `not_set` = no configured path, no install detected, AND no fallback directory set. |
| `fallback` | `found` = a fallback install directory is set and exists; `not_found` = set but the directory does not exist; `not_set` = no fallback directory set. |

### Q.3 Self-test — POST /wp-json/c3d-shipping/v1/bridge/self-test

Bridge sends; dashboard reads. The bridge runs the self-test on startup, on reconnect (heartbeat re-established after a failure), and when the machine config version changes. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| machine_id | |
| machine_name | |
| version | Bridge version string |
| ran_unix | Unix seconds the test ran |
| overall | `pass` / `fail` |
| checks | Array of check objects: `{ check, printer_ip, printer_name, result, detail }` |

Check words (`check`): `slicer_bambu_studio` / `slicer_snapmaker_orca` / `slicer_orcaslicer` (exe present and runnable); `printer_reachable` (TCP connect to a configured printer; `printer_ip` / `printer_name` name it); `ftp_cache` (FTP `/cache` exists on a Bambu printer); `mqtt_push` (a Bambu push arrived within the last 10 minutes); `firmware_version` (2026.1205-farm-firmware: read-only MQTT `get_version` probe per Bambu printer — `pass` with the ota sw_ver when the printer answers, `skip`, never `fail`, when it does not report one; 2026.1205.0359: the same check name also covers the U1 via read-only Moonraker GET `/printer/info` — software_version is the running base firmware version — and the Bambu pass detail names the raw module count); `firmware_config_page` (2026.1205-farm-firmware: read-only GET probe of the U1's `http://<ip>/firmware-config` page; 2026.1205.0359: the SPA-guarded probe — api/status first, HTML Status block second, Fluidd SPA fallback refused — `pass` names the Status fields found, `skip`, never `fail`, when none is found; NEVER posts anything). `result` is `pass` / `fail` / `skip` (`skip` when the check cannot run yet, e.g. no push window since connect — with the reason in `detail`). `detail` is free text. The dashboard stores the latest self-test per machine and shows it with the failing check named; a failed self-test also creates a dashboard bridge-error notification (§Q.4).

### Q.4 Error report — POST /wp-json/c3d-shipping/v1/bridge/error-report

Bridge sends; dashboard reads. **The bridge reports ALL errors here; the dashboard stores them and NOTIFIES — a visible alert (admin notice + Bridge errors card), not a silent list.** No error may sit unreported: slice failures, upload failures, MQTT push silence, printer faults, missing slicer config, anything. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| machine_id | |
| machine_name | |
| version | Bridge version string that reported it |
| error_code | Dashboard-defined words (below). A new code is added to this contract in the same change that introduces it (§O). The dashboard stores unknown codes verbatim — never drops an error. |
| severity | `error` / `warning` |
| source | `slice` / `upload` / `mqtt` / `printer` / `slicer_config` / `self_test` / `install` / `bridge` |
| message | Short free text |
| detail | Longer free text |
| occurred_unix | Unix seconds |
| job_id | Dashboard job id when related, else `''` |
| slice_job_id | Slice job id when related, else `''` |

Error codes: `slicer_not_configured` (slice attempted with no exe path), `slicer_missing` (configured path, exe not found), `slice_failed`, `upload_failed`, `mqtt_push_silent` (no Bambu push for 10 minutes), `printer_fault`, `printer_unreachable`, `self_test_failed`, `config_missing`, `install_failed`, `access_code_missing` (no LAN access code configured for a Bambu printer the bridge cannot reach), `access_code_rejected` (the configured LAN access code was refused by the printer — login denied), `access_code_local_works` (0309/1777: the dashboard code was rejected and the bridge fell back to its local config code, which works — the dashboard stored value is wrong), `thermal_print_failed` (the bridge could not print a queued thermal print job — printer offline, driver error, or bad document; §S), `snapshot_failed` (the bridge attempted a bed snapshot and got none — the reason code travels in `detail`, e.g. `no_snapshot_source`, `no_access_code`, `ffmpeg_missing`, `rtsp_failed`, `http_unreachable`, `non_jpeg_or_bad_size`; 2026.1118.0214), `bridge_error` (catch-all). The bridge throttles repeats of the same `error_code` + `source` + job within 15 minutes so one stuck failure does not flood the dashboard — the first report still arrives immediately.

### Q.5 Dashboard-held config & defaults (dashboard side, no new wire beyond §Q.1)

- **Slicer default install locations** (Settings / Configuration): one directory per slicer (`bambu-studio`, `snapmaker-orca`, `orcaslicer`), plus a `fallback` key holding the fallback install directory (used when a slicer location is blank; a blank fallback means `C:\Program Files`), stored in the `c3d_slicer_default_locations` option. The dashboard serves them in §Q.1 and writes them into `bridge-setup.json` (`slicer_default_locations`) for new installs. Fallback when unset: the bridge uses `C:\Program Files`.
- **Per-machine config**: the dashboard stores each bridge machine's `slicer_paths` and printer list (in the slice-machines record), editable on the Slicer tab, served by §Q.1, versioned by `machine_config_version` (option `c3d_machine_config_version`, bumped on every save).
- **Latest bridge version**: option `c3d_bridge_latest_version` (default: the bridge version this dashboard build knows). The dashboard refreshes it from the public GitHub `Program.cs` at most once per 10 minutes (2026.1206.0375-update-notify — transient `c3d_bridge_latest_version_github`; a fetch/parse failure falls back silently to the stored option) and still learns from a check-in: a bridge reporting a newer version moves the option forward. The dashboard shows each machine's reported `version` (from heartbeat, §D.1) with a behind-latest flag when it differs, and serves the latest + an update-available flag on every heartbeat/status response (§D.6).
- **Bridge errors**: option `c3d_bridge_errors` (capped list, newest first, with an acknowledged flag). Unacknowledged errors render as an admin notice on C3D dashboard pages and in a Bridge errors card on the Farm tab, with an acknowledge action. Slice failures also keep their existing slice-record `reason` — the error report is in addition, not instead.

### Q.6 Local printer detection — inside the `slice_machine` block (heartbeat + status, §D.4) (0195, Nov 15, 2026)

Marlena, Nov 15, 2026: "We need to find a way for the local printer to be detected and added back to the dashboard for label printer that get added on the future so it's not hard coded in." The bridge enumerates the printers installed on its machine and reports them; the dashboard shows them in the thermal card and the owner picks one — no printer name is ever hardcoded on either side.

The bridge reports one entry per installed printer inside the `slice_machine` block it already sends on every heartbeat/status push, under the key `local_printers` (an array). The dashboard stores it per machine (option `c3d_slice_machines`) and shows it in the thermal card's "Label printer" dropdown. All installed printers are reported, not just 4×6-capable ones — Windows does not know a printer is thermal; the 4×6 offer is the signal, and a future printer must at least appear so its failure reason is visible.

| Field (per entry) | Values / notes |
|---|---|
| printer_name | Windows queue name, verbatim (e.g. `Y43BT Label`, `POS-80`) |
| is_default | Boolean — this is the Windows default printer |
| offers_4x6 | Boolean — a 4×6 size is found for this printer (exact 400×600, 2% tolerance, or name match — the same rule as the print gate, §S), so "offers 4×6" means exactly "can take a job" |
| paper_sizes | Array of `{ name, width, height }` — width/height in hundredths of an inch, same units as `PaperSize` |

Plus one more block field: `thermal_printer_name` (string) — the effective name the bridge will use for the next job (selected / auto-picked / local fallback), `''` when none. The dashboard stores it per machine and shows it in the card as "Bridge is using: X".

**Dashboard storage (per machine, option `c3d_slice_machines`):** `local_printers` (the reported array) + `local_printers_updated_at` (Unix, set only when a non-empty report replaces the list — an empty report never blanks a stored list), `thermal_printer` (selected queue name, `''` = none selected) + `thermal_printer_updated_at`, `thermal_printer_effective` (last reported effective name). The card shows the detected list with `4×6 ✓` or `no 4×6 size — cannot print labels` per printer; printers without a 4×6 size are shown disabled (visible, unpickable). Status line: `Bridge is using: <effective name> · list updated <last_seen>`; if the selected printer is no longer in the detected list, the card warns: "The selected printer 'X' is no longer installed on this machine — pick another printer." Empty state: "No printers reported yet — the bridge reports its printers after its next update."

**Selection flow (dashboard → bridge, §Q.1):** the owner picks a printer in the card → the dashboard stores it per machine and bumps `machine_config_version` → the bridge fetches machine-config on its next check and applies `thermal_printer_name` → the poller is rebuilt with the new name, no restart. The dashboard value wins when non-empty; an empty dashboard value never clobbers a working local name (same rule as `slicer_paths`) — so clearing a selection means picking another printer, not blanking the field. The card help text says so.

**Auto-pick rule (bridge side, evaluated per job at print time, always fresh):**

- Exactly one detected printer offers 4×6 → the bridge auto-picks it, logs the pick, and reports it as the effective name. A fresh install with one label printer just works with zero clicks.
- Two or more offer 4×6 and none is selected → do NOT print. Fail honestly (`thermal_print_failed`, "more than one 4×6 printer detected — pick one in Settings") and show the choice in the card. Never guess between two label printers.
- None offers 4×6 → fail honestly with the existing message ("does not offer a 4×6 paper size"); never print on another size.
- Enumeration itself returns nothing → fall back to the local `thermal_printer_name` value and fail honestly if that queue does not exist.

**Build order:** dashboard first (this build: storage, card, machine-config field, contract), bridge second (report `local_printers` + effective name, read `thermal_printer_name`, implement the auto-pick rule). The dashboard ships harmlessly first: the dropdown shows the empty state and the machine-config field is served but ignored by the old bridge (unknown JSON fields are ignored). The bridge half adds `local_printers` + `thermal_printer_name` to `slice_machine_fields` and `thermal_printer_name` to `bridge_reads` in CONTRACT.json when it implements them — the contract checker enforces both additions at that build.

## R. Printer LAN access codes (0178 / 2143, Nov 12, 2026)

Marlena, Nov 12, 2026: "The bridges should always get the code from the dashboard." The dashboard is the ONLY place LAN access codes live — it is the authority for changes. A bridge fetches the code from the dashboard whenever it cannot connect to a Bambu printer (missing code, or login denied on a stale one). Since bridge 2026.1129.1777-access-code-persist the bridge PERSISTS a proven adopted code (first successful MQTT authentication or FTP login) to its DPAPI-protected local config — the old rule ("a fetched code is never written back") was the root cause of the Nov 29 farm outage: every move detection rebuilt the adapters from disk and threw the in-memory code away. A fresh bridge with no code in its local config comes up, fetches the code, and connects. On startup the bridge also fetches the dashboard code for each Bambu printer, so a code entered in the dashboard replaces a local one without waiting for a failure; a fetched code that differs still wins and is then persisted after it proves itself.

### R.1 Code request — GET /wp-json/c3d-shipping/v1/bridge/printer-access-code?serial=…

Bridge sends the serial as a query parameter; dashboard serves one flat object (no envelope).

| Field | Values / notes |
|---|---|
| ok | Boolean |
| serial | The serial asked for, verbatim |
| has_code | Boolean — a code is stored for this printer |
| access_code | The stored code, or `''` when none is stored |

Auth: Bearer bridge key, same as the other bridge routes. The code is served only to an authenticated bridge, only for the exact serial asked for — never to the browser, never in a list.

Verified-only serving (0309/1777): the dashboard serves a stored code only when it is verified — a code typed in the Add/Edit printer form is unverified until the bridge proves it via the §R.4 verify flow, and an unverified code is served as `has_code: false`. Codes stored before the verify feature (0309) are grandfathered as verified at upgrade, so the P2S and X2D codes keep being served.

### R.2 Code verdict on the status push (§D.2)

The bridge reports `access_code_status` per printer (`ok` / `missing` / `rejected` / `''`); the dashboard stores it on the live row. A `missing` or `rejected` verdict — or a Bambu printer that is offline with no code stored in the dashboard — raises the top-of-page access-code alert naming the printer (serial + display name).

Per-printer display (0309): the Farm card renders each printer's `access_code_status` (`missing` / `rejected` / `ok`) with its last-verified time from the stored provenance (`saved_at`, `verified_at`, verified against which serial); the code value is never shown. The top-of-page alert distinguishes three states: no code stored in the dashboard; a code stored but the bridge reports `missing` (the bridge lost the code in memory — it will re-fetch, no re-read needed); a code the bridge tried and the printer rejected. A `rejected` verdict — the bridge got NotAuthorized trying the stored code, or the verify flow returned `rejected` — is itself the proof, so the alert PROMINENTLY prompts the owner to read the current code off the printer's screen and re-enter it through the guided flow, which verifies the new code before serving it. (Why a stored code can go wrong with nothing mistyped: Bambu LAN codes can regenerate on their own — on power cycle/reboot (a firmware bug: the auto-generated code is not persisted), after a firmware update, after a network-settings reset, or when LAN Only / Developer Mode is toggled. No setting exists to lock or pin the code. The guided flow's refresh-ONCE tip covers this: tap the refresh icon next to the code once on the printer screen — a manually-generated code reportedly then sticks — and never keep tapping refresh.) A `missing` verdict with a stored code never prompts a re-read: the bridge lost the code in memory and will re-fetch it.

### R.3 Error codes (new, §Q.4)

`access_code_missing`, `access_code_rejected` (source `printer`). `access_code_local_works` (0309/1777, source `printer`): the dashboard code was rejected by the printer and the bridge fell back to its local config code, which works — the dashboard stored value is wrong and must be flagged, never silently re-adopted.

### R.4 Access-code verify flow (2026.1129.0309-access-code-verify + bridge 2026.1129.1777-access-code-persist)

The dashboard can never call the bridge (the bridge sits on the shop LAN; the dashboard is remote), so verification is asynchronous over the existing poll pattern — the same shape as slice jobs (§E) and print jobs (§S).

**Request — GET /wp-json/c3d-shipping/v1/bridge/access-code-verify-requests?machine_id=….** Dashboard serves envelope `{ verify_requests }`; the bridge polls it and reads the subset marked ✓. Bearer bridge-key auth, same as the other bridge routes. The bridge asks with `?machine_id=` and is served only the requests for printers that machine owns (same ownership rule as §E.1). A request is served until it is reported or expires (15 minutes); the bridge never adopts a code from this endpoint.

| Field | Bridge reads | Values / notes |
|---|---|---|
| verify_requests | ✓ | Array of request objects (below). Empty array when none are pending. |
| verify_id | ✓ | Dashboard verify id, `verify_…` |
| serial | ✓ | The printer serial the code is for |
| printer_ip | ✓ | The IP to test the code against |
| access_code | ✓ | The candidate code, verbatim |

**Report — POST /wp-json/c3d-shipping/v1/bridge/access-code-verify-report.** Bridge sends; dashboard reads. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| verify_id | The request being reported |
| serial | The printer serial |
| ok | Boolean — true exactly when `result` is `verified` |
| result | `verified` (the candidate authenticated against the printer — MQTT identify proof) / `rejected` (the printer refused it — login denied) / `unreachable` (the printer could not be reached at `printer_ip`) / `error` (the test itself failed; the reason travels in `detail`) |
| detail | Free text |

**Rules.** The bridge tests the candidate with `BambuAdapter.TryIdentifyAsync` WITHOUT adopting it — a failed test must not change the adapter's adopted code, and a passed test must not adopt it either: adoption happens only through the normal §R.1 path after the dashboard marks the code verified. The dashboard marks a stored code verified (with `verified_at`) only on a `verified` report, and records a failed result with its reason. A code that fails verification is never served on §R.1 and the form shows the failure, never a silent success. A verify request with no report in 15 minutes expires; the code stays unverified and unserved. A verify request is served only to an authenticated bridge, only for the serial in the request — never to the browser, never in a list.

## S. Thermal label printing (0188, Nov 14, 2026)

The thermal label printer is attached by USB to one bridge machine (3d1PC, `machine_id` `3d1pc`). The bridge reports the printers installed on that machine (§Q.6) and the dashboard picks which one prints labels (§Q.1 `thermal_printer_name`) — no printer name is hardcoded on either side. The dashboard cannot print to it directly: the dashboard queues print jobs, the bridge polls them, downloads the document PNGs from the dashboard, prints them on the picked printer, and reports back. Same poll pattern as slice jobs (§E) and blender jobs (§P). Every document is a PNG, 4x6 at 203 dpi — the bridge prints the PNG on the picked printer through the Windows driver; it never renders a PDF and never talks to EasyPost directly.

**PAPER SIZE IS 4x6 ONLY (Marlena, Nov 14, 2026 — standing rule).** Test prints, shipping labels, and packaging labels are all 4x6, no other size. The dashboard renders its own PNGs at exactly 4x6 (812x1218 px at 203 dpi) and verifies the EasyPost label PNG is 4x6 (2:3 aspect, at any DPI) before queueing it — a PNG in any other size is refused, never printed. The bridge prints every PNG scaled to fill 4x6 paper on the picked printer. It never prints any other size.

### S.1 Poll — GET /wp-json/c3d-shipping/v1/farm/print-jobs?machine_id=…

Dashboard serves envelope `{ jobs }`; the bridge reads the subset marked ✓. Only `pending` jobs are served. A job assigned to a machine is served only to that machine (same rule as §E.1).

| Field | Bridge reads | Values / notes |
|---|---|---|
| print_job_id | ✓ | Dashboard job id, `print_…` |
| document | ✓ | `shipping_label` / `packaging_label` / `test` / `cancel_notice` |
| source | ✓ | Order source word, e.g. `ebay` / `woocommerce` / `etsy` / `facebook`; `''` for a test job |
| order_id | ✓ | Dashboard order id; `''` for a test job |
| shipment_id | ✓ | EasyPost shipment id; `''` for a test job |
| tracking | ✓ | Tracking number; `''` when none |
| document_url | ✓ | Dashboard route serving the document PNG bytes (`farm/print-file?print_job_id=…`) |
| document_sha256 | ✓ | Lowercase hex; a mismatch discards the file, never prints it |
| document_format | ✓ | `png` — always PNG, 4x6 at 203 dpi |
| copies | ✓ | Number, 1 |
| status | — | `pending` / `printing` / `done` / `failed`. Served; the bridge filters on `pending` only. |
| machine_id | — | Served; the bridge asks with `?machine_id=` and is served only its own jobs |
| created_at | — | Served; bridge does not read |
| reason | — | Served; bridge does not read |

`packaging_label` is the 4x6 shipping details sheet (order number, buyer name, items with quantities, ship-by date, tracking) — the same content as the browser "Shipping details sheet", rendered as a PNG for the thermal printer. It never carries the full buyer address (that is on the shipping label).

`cancel_notice` (2026.1120.0227-cancel-notice-cleanup) is the 4x6 CANCELLED / DO NOT SHIP notice the dashboard queues when an order is cancelled or a label is voided — order number, source, and date, the same words as the old browser "Print cancelled notice" button, rendered as a PNG for the thermal printer. It is queued once per order, never twice, and only when thermal auto-print is ON. The bridge prints it exactly like any other document: the document value is opaque to it, so no bridge build ships with this version.

### S.2 File — GET /wp-json/c3d-shipping/v1/farm/print-file?print_job_id=…

Dashboard serves the document PNG bytes to the authenticated bridge, with the same uploads-directory containment rule and binary-output guard as the slice-file route (§E.1). Served only while the job is `pending` or `printing`. (File-download routes are not listed in CONTRACT.json — same as slice-file and blender-file.)

### S.3 Report — POST /wp-json/c3d-shipping/v1/farm/print-report

Bridge sends; dashboard reads. Response: `{ ok: true }`.

| Field | Values / notes |
|---|---|
| print_job_id | |
| status | `started` / `done` / `failed`. `started` is the claim (first claim wins). |
| reason | Free text. On `failed`, the printer/driver error text (trimmed). On `done`, a one-line summary. |
| machine_id | Sent when the bridge has one; omitted in legacy mode. |

On `done` for a `shipping_label` job, the dashboard marks the shipment label-printed (the `c3d_label_printed` flag), so the browser auto-print never opens it again.

### S.4 Dashboard-side rules (no new wire)

- Thermal auto-print is a separate Settings toggle (`c3d_thermal_auto_print`, default OFF), independent of auto-buy (`c3d_auto_buy_label`) and browser auto-print (`c3d_auto_print_label`). It never buys a label.
- A print job is queued only in the label-buy flow, only when the toggle is ON at buy time, and only for a label bought after the toggle was turned on (the dashboard stores the enable time and checks it). Labels bought before the toggle was turned on never queue a print job — they are reprinted manually. A `cancel_notice` job is queued only by a cancel or a label void, only when the toggle is ON, and only once per order (a once-per-order dedupe flag; a pending or printing `cancel_notice` for the same order never queues a second one). A test or sandbox label never triggers a cancel notice, and an eBay sync reconciliation cancel never triggers one (those cancels have no dashboard label to void).
- A TEST label (sandbox mode) never queues a print job.
- A shipment that already has a pending print job never queues a second one.
- The bridge half of this section is implemented in bridge 2026.1114.2145-thermal-label-print (ThermalPrintPoller): it polls print-jobs every 30 seconds, downloads the PNG (SHA-256 verified), prints it on the picked label printer at 4x6 only, and reports started/done/failed. The contract checker (`tools/check-contract.py`) lists both endpoints in its SEND/SERVE maps.

### S.5 Error code (new, §Q.4)

`thermal_print_failed` (source `printer`): the bridge could not print a queued thermal print job (printer offline, driver error, bad document). Reported via the §Q.4 error-report as well as the print-report `failed` status.

## T. Bridge helper scripts (0210 / bridge-script-pull, Nov 16, 2026)

Marlena, Nov 16, 2026: "The bridge might need to pull scripts from the dashboard to prevent this in the future?" The installer wiped the bridge's helper scripts (`tools\3mf-to-stl.py` etc.) on every deploy, breaking U1 3MF slicing until someone restored them by hand. The dashboard now hosts the canonical helper scripts and the bridge pulls them: on startup and whenever a needed script is missing at use time. The installer also copies `tools/` from the source on every deploy (the quick fix) — belt and braces.

### T.1 List — GET /wp-json/c3d-shipping/v1/bridge/scripts

Dashboard serves envelope `{ scripts }`; the bridge reads the subset marked ✓. Bearer bridge-key auth, same as the other bridge routes.

| Field | Bridge reads | Values / notes |
|---|---|---|
| scripts | ✓ | Array of script objects (below). Empty array when no scripts are published. |
| name | ✓ | Relative path under the bridge's `tools/` folder, e.g. `3mf-to-stl.py`, `lithophane-mesh.py`, `blender/clean_for_print.py`. Forward slashes; never `..`, never an absolute path. |
| version | ✓ | The dashboard build version the script shipped in, e.g. `2026.1116.0210-bridge-script-pull`. Informational only — the bridge compares `sha256`, never `version`. |
| sha256 | ✓ | Lowercase hex SHA-256 of the decoded script bytes. The bridge verifies the decoded content against this hash before writing; a mismatch is discarded, never written. |
| content_base64 | ✓ | The script bytes, base64-encoded. |

The six scripts the bridge uses (served from the plugin tree under `bridge-tools/`):

| Name | Used by |
|---|---|
| `3mf-to-stl.py` | SlicePoller + BlenderPoller — 3MF→STL conversion for Snapmaker Orca slicing |
| `lithophane-mesh.py` | LithophanePoller — lithophane mesh generation |
| `blender/batch_convert.py` | BlenderPoller — Blender mesh jobs |
| `blender/clean_for_print.py` | BlenderPoller — Blender mesh jobs |
| `blender/mesh_report.py` | BlenderPoller — Blender mesh jobs |
| `blender/product_render.py` | BlenderPoller — Blender mesh jobs |

### T.2 Bridge rules (no new wire)

- The bridge fetches the list on startup (after the first successful heartbeat, alongside the machine-config sync) and re-fetches when a needed script is missing at use time (slice, blender, lithophane).
- For each script: if the local file is missing or its SHA-256 differs, decode, verify the hash, and write it (atomic: write to a temp file in the same folder, then move over the old one). A hash mismatch is logged and the local file is left untouched.
- A failed fetch (dashboard unreachable, 401, 404, unreadable response) never deletes or overwrites a local script: the bridge keeps the last-known-good local copy and logs the reason. The honest "script is missing" failure at use time is unchanged when no local copy exists and no fetch succeeds.
- The dashboard serves only the scripts in its own plugin tree (`bridge-tools/`); it never serves arbitrary paths. Names are allow-listed to the six scripts above.

## T.3 Script versions — the push (0211 / bridge-script-versions, Nov 16, 2026)

Marlena, Nov 16, 2026: "If scripts had their own version number all it would need to do is check the version is current before a print, if not then it updates then prints" — and "The version control would increment anytime there is a script change on the dashboard."

The helper scripts have their OWN version number, separate from the dashboard build version and the bridge version:

| Field | Values / notes |
|---|---|
| scripts_version | Integer, starts at 1. The dashboard stores it (`c3d_scripts_version`) and serves it in the `bridge/scripts` envelope, in `machine-config`, and in every heartbeat/status response. The bridge reads it everywhere it is served. |

**Increment rule (dashboard side, the whole rule):** the version increments ONLY when a script actually changes. On plugin activation the dashboard compares the SHA-256 of each of the six scripts on disk with the hashes stored at the last activation (`c3d_script_hashes`); when any script changed, appeared, or vanished, the version goes up by one and the new hashes are stored. First activation only stores the hashes — version 1 IS the first script set. A dashboard update that leaves the scripts untouched bumps nothing, and no dashboard action other than a script change ever bumps it.

**Bridge rules (no new wire beyond the field):**

- **Background pick-up:** the bridge watches `scripts_version` on every heartbeat/status response (60 s heartbeat, 30 s status, 2-minute machine-config recheck as backstop). When the dashboard reports a higher version than the one the bridge last applied, the bridge syncs the scripts at once — within about a minute of the change, with no restart and no job needed. A sync is scripts-only: never a config apply, never a self-test.
- **Before-print gate:** before a slice, Blender, or lithophane job starts, the bridge reads the dashboard's CURRENT scripts version fresh (machine-config) and compares it with the version it applied. When the dashboard is newer, the bridge syncs first and the job then runs on the updated scripts — update, then print. When the version read fails (dashboard unreachable), the job proceeds on the local scripts and the reason is logged: a version check never stops a print by itself.
- **Reporting:** the bridge reports the scripts version it has applied in the heartbeat `slice_machine` block (`scripts_version`, 0 = not synced yet). The dashboard stores it per machine and shows Current / Behind on the Slicer tab.
- A failed sync never deletes or overwrites a local script (§T.2 still applies): the bridge keeps the last-known-good copy, and the applied version only moves on a successful fetch.

## U. AI failure detection (2026.1206.0378-failure-detection + bridge 2026.1206.1807-failure-detection)

Marlena, Dec 6, 2026 (reversing the earlier do-not-build rule): build AI failure detection. Alerts only to start; auto-pause is also built but NOT enabled — it stays off until alerts are proven, and enabling it is her call only. Per-print ignore: an "ignore this warning" option on a print, once ignored that warning never retriggers for that print. Our own implementation from scratch — never Watchtower code (Watchtower is clean-room study only). Detection runs locally on the shop PC; no cloud service is involved.

### U.1 Detection event — POST /wp-json/c3d-shipping/v1/farm/failure-detection

Bridge sends; dashboard reads. One event per confirmed detection — a detection only counts when two consecutive frames confirm it, so a single bad frame (or the print head passing through) never alerts. A good print never alerts. The bridge takes snapshots DURING the print (all three printers: Bambu P2S/X2D cameras, U1 camera) and analyses them on the shop PC. Response: `{ ok, job_id, detected_unix }`.

| Field | Values / notes |
|---|---|
| job_id | Dashboard job id of the printing job |
| printer_name | |
| printer_ip | |
| printer_type | `bambu` / `snapmaker` / other brand word |
| failure_type | `spaghetti` / `detached` / `layer_shift` / `air_printing`. `spaghetti` = loose filament tangling; `detached` = the print came off the bed; `layer_shift` = layers shifted sideways; `air_printing` = nothing extruding (no growth while progress advances). |
| confidence | Integer 0–100 |
| detected_unix | Unix seconds |
| progress_percent | Integer 0–100, `0` = unknown |
| snapshot_base64 | Base64 JPEG, 100 bytes–2 MB, SOI marker required — the frame the detection was confirmed on, stored with the event and shown on the job card and printer card |
| snapshot_source | `owner_snapshot_url` / `auto_discovered_*` |
| auto_paused | Boolean — `true` only when the bridge actually paused the printer for this detection (auto-pause enabled); `false` in alerts-only mode. A detection NEVER pauses a print unless `failure_detection_auto_pause` is `true` on the job payload (§A). |

### U.2 Dashboard side (no new wire beyond §A)

- The dashboard stores each event (with its snapshot) in the detection history and attaches the latest detection to the job record. The job card and the printer card show the alert with the snapshot, the failure type in plain words, and the confidence.
- Per-print ignore is dashboard state: the job-card "Ignore this warning" action sets `failure_ignored` (§A) and records who ignored it and when; an ignored print shows as ignored, not as a failure, and the bridge never reports it again.
- Auto-pause is a farm-wide dashboard setting (WP option `c3d_farm_failure_detection_auto_pause`, `'0'` default, Settings > Farm), served as `failure_detection_auto_pause` on every job (§A). It is OFF until the owner enables it; the build must not turn it on.
- Detection history view: time, printer, job, failure type, confidence, ignored / auto-paused state. A failure-detection event also writes a job-history entry, like any other job event.
## V. Firmware push to a U1 on Paxx (2026.1206.0381-merged, from 2026.1206.0379-firmware-push + bridge 2026.1206.1809-firmware-push; compatibility gate + rollback in bridge 2026.1206.1810-firmware-compat-gate, Marlena Dec 6, 2026)

A firmware push happens ONLY from the dashboard's explicit confirm screen — never automatically, never scheduled (standing rule, Marlena Dec 5, 16:02: firmware must NEVER auto-update). The dashboard queues one `firmware_push` control per printer; the bridge polls it on the existing farm-controls channel, executes it, and reports progress on the existing control-report channel. The rollout runs at most 5 printers at a time (dashboard setting `c3d_firmware_batch_size`, default 5); one printer failing never stops the others.

**Feasibility — proven from Paxx's own code (read Dec 6, 2026; repo paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware).** SSH exists on Paxx U1s (docs page ssh_access: enable once per printer at Settings > Maintenance > Root Access, or via http://<printer-ip>/firmware-config/; users root / snapmaker, lava / snapmaker — documented defaults). The firmware applies with the stock script `/home/lava/bin/systemUpgrade.sh upgrade all <file>` — exactly what Paxx's own firmware-config functions run (`overlays/firmware-extended/02-firmware-config/.../functions/30_upgrade.yaml`: `upgrade_url` downloads a .bin to /userdata/url_upgrade.bin, checks size ≥ 50 MB, runs systemUpgrade.sh; `upgrade_upload` does the same for an uploaded file). Stop token for install completion (same yaml): "upgrade soc finish, prepare to reboot" — after it, the printer reboots.

**Transport — firmware-config POST first, SSH fallback.** The firmware-config web service (`overlays/firmware-extended/02-firmware-config/root/usr/local/bin/firmware-config.py`) serves `POST /api/upgrade/url` with JSON `{"url": "<firmware .bin URL>"}`; the service binds 127.0.0.1:9091 (init script S99firmware-config) and nginx proxies `http://<printer-ip>/firmware-config/api/` to it (`overlays/firmware-extended/02-firmware-config/root/etc/nginx/fluidd.d/firmware-config.conf`). The POST runs Paxx's own `upgrade_url` shell and streams plain-text output; the stream ends with `SUCCESS: Completed successfully.` when the stop token is seen or the script exits 0, and with an `ERROR:` line otherwise. The `/firmware-config/api/` location carries an `auth_request` to Moonraker `/access/user` (the request's Authorization header is forwarded): the bridge attaches the same Moonraker auth it already uses (Bearer token from the Paxx login, else X-Api-Key) when configured, and none when the printer has no web auth (the existing unauthenticated GET of `/firmware-config/api/status` proves the anonymous path passes the check on a no-auth printer). The bridge PREFERS this POST for the URL-based push (§11 of the firmware-push build contract) because it is Paxx's own invocation path. Its limits, stated honestly: the POST runs download + install atomically, so the bridge cannot verify the downloaded file's exact size or SHA256 before install — Paxx's own function checks ≥ 50 MB only. The bridge therefore HEADs the firmware URL first and refuses when the release host's Content-Length is present and differs from `firmware_size` (a HEAD that fails or carries no length never blocks the push), and the post-reboot version-equality check is the authoritative verification. When the POST endpoint is unusable (connection refused / timeout / 404 / 401 / 403 — the service disabled or the auth refused), the bridge falls back to SSH; a POST that connected but failed (download error, `ERROR:` line) is terminal and is NOT retried over SSH, because the failure is in the URL/payload, not the transport. **SSH (the fallback, and the §3 transport):** the bridge opens SSH to the printer as root (SSH.NET/Renci.SshNet — the standard .NET SSH client; password auth works in the non-interactive scheduled-task context, which the Windows OpenSSH CLI does not do cleanly). The password comes from bridge-config.json (per-printer `firmware_ssh_password` override; default the documented `snapmaker`) — it NEVER leaves the PC and NEVER goes to the dashboard. Host key: trust-on-first-use, the fingerprint is pinned in bridge-config (`firmware_ssh_host_key`, `SHA256:<base64>` as SSH.NET reports it) on first connect, and a changed key refuses the push — never blindly accepted. Over SSH the bridge runs the equivalent of Paxx's own `upgrade_url`: `curl -L -f -o /userdata/fw_push.bin <url>`, verify size (≥ 50 MB, must equal `firmware_size` when given) and SHA256 (when given), then `/home/lava/bin/systemUpgrade.sh upgrade all /userdata/fw_push.bin`. The bridge does NOT transfer the 256 MB .bin through itself on either transport: the printer downloads it direct from the release host. A lost connection AFTER the stop token is expected (the printer reboots). A lost connection BEFORE the token is a failure: "connection lost during install; check the printer" — the post-reboot version read on the next status tick resolves the true state.

**Eligibility (bridge-enforced at execution).** IN SCOPE: Snapmaker U1 already running Paxx firmware, with SSH enabled — detected by the bridge from the live firmware version string containing "paxx" (the firmware-config `build_version` scraped field, the Moonraker `software_version`, or any firmware-config Status value). OUT OF SCOPE, never pushed: stock U1 (no SSH, no firmware-config) — "not eligible — stock firmware, USB install only"; Bambu (OTA-signed packages, no user-installable .bin, no SSH) — "not eligible — managed by Bambu OTA". When the version cannot be read at all the push is refused ("could not read the printer's firmware version"), never guessed. Never hack a printer. Never guess at an update mechanism. If a printer's eligibility cannot be proven, it is not eligible.

**Safety gates (bridge, re-checked immediately before executing, even when the dashboard already checked).** (a) The printer must be idle via Moonraker — not printing, not paused mid-print, and no job assigned that would auto-send (a farm job with dispatch `start` naming this printer, or a job this bridge is mid-start for). Refused with a plain reason naming the state/job otherwise. (b) Refused while the bridge itself is mid-update (its own updater script launched). (c) One push per printer at a time — a second `firmware_push` for a printer with a push running is refused at once. (d) The bridge re-reads the firmware version after the reboot (polling Moonraker until the printer answers again, up to 10 minutes) and reports done ONLY when it equals the target — the live Paxx tag is the firmware-config `build_version` field (exact match first; a config value containing the target also counts). A failure leaves the printer usable and says so plainly, with the rollback path (the stock .bin from the firmware page, same USB steps) shown on that printer's row. A push that the bridge process dies during is resolved by the next status tick's live version read, never by guessing.

### V.1 Control — GET /wp-json/c3d-shipping/v1/farm/controls, POST /farm/control-report

| Field | Values / notes |
|---|---|
| command | `firmware_push` (added to the §F.1 command list) |
| printer_ip | The printer's address (the dashboard's live-IP resolution in `record_control` applies, §F.1). |
| firmware_url | The release asset URL of the .bin (GitHub release asset, or the Drive archive fallback when the dashboard wires it as such). Must be an absolute http/https URL — anything else is refused by the bridge, never executed. Present only with `firmware_push`. |
| firmware_version | The target version string (e.g. `2.1.2-paxx12-develop-8e851cf`). Required — a push without it is refused. Present only with `firmware_push`. |
| firmware_sha256 | Lowercase hex SHA256 of the .bin (64 hex chars) from the release Checksums table. When present the SSH path verifies the downloaded file against it; the POST path cannot verify pre-install (see the transport paragraph) and relies on the version check. A malformed value is refused. Present only with `firmware_push`. |
| firmware_size | Byte size of the .bin (e.g. 256363050). When present the SSH path requires the downloaded size to equal it (and ≥ 50 MB either way); the POST path HEAD-checks it first. Present only with `firmware_push`. |
| firmware_profile | `extended` / `extended-afc` / `extended-multiace` (default `extended`). The dashboard owns the profile → asset mapping; the bridge pushes the given URL and does not re-derive it. Present only with `firmware_push`. |
| firmware_channel | `stable` / `testing` / `develop`. Informational for the rollout record; the bridge does not change behavior by channel. Present only with `firmware_push`. |
| rollout_id | The dashboard rollout this push belongs to (opaque string). Carried on the control, and again as its own field on every control report for the push, so the dashboard can attribute the report to the rollout even when several run at once ('' when the control carried none). Present only with `firmware_push`. |
| firmware_model | The printer's exact model (`snapmaker-u1`). Required since bridge 2026.1206.1810-firmware-compat-gate: the bridge's compatibility gate refuses the push when it is missing or is not `snapmaker-u1`. Present only with `firmware_push`. |

Control report sends (same endpoint, same `printer_ip` / `command` / `ok` / `detail` as §F.1, plus two fields): `status` — one of `firmware_downloading` / `firmware_verifying` / `firmware_installing` / `firmware_rebooting` / `firmware_done` / `firmware_failed`, with a plain-words `detail` (the failure reason on `firmware_failed`, the transport used — "via firmware-config POST" / "via SSH" — and the rollout id when one was sent); and `rollout_id` — the rollout the push belongs to, as its own field ('' when the control carried none). `ok` is true for the intermediate statuses and `firmware_done`, false for `firmware_failed`. The first report (downloading, or failed on a gate refusal) clears the pending intent, exactly like every other control; later reports update the rollout record. `status` is sent ONLY with `firmware_push` reports — every other control keeps sending exactly the §F.1 four fields.

**Execution (bridge half).** The push runs on a background task (a push takes minutes: download + install + reboot + version verify) so the farm poll loop never stalls; the task catches everything itself, so a push failure can never fault the poller. Progress is reported on every transition. The version verify polls Moonraker every 15 s for up to 10 minutes after the stop token; done only on an exact version match, failed otherwise with the actual version reported. The dashboard shows done ONLY when the reported version equals the target (§5 of the build contract).


**Compatibility gate (Marlena, Dec 6, 14:07: "It won't try to push incompatible firmware from the dashboard to machines even if brand matches").** Brand match alone is NEVER enough. Before any push the dashboard and the bridge both verify: MODEL — the firmware file's target model must equal the printer's exact model (`snapmaker-u1` only; never another Snapmaker model, never another brand); VARIANT/PROFILE — the file's profile (`extended` / `extended-afc` / `extended-multiace`, parsed from the asset filename) must equal the printer's stored profile; CHANNEL — the target channel (`stable` / `testing` / `develop`) must equal the printer's stored channel (to push from another channel the operator first changes it via the printer's "Set channel" action); FILE — the URL must be a Paxx releases download ending `.bin`, the filename must parse as a Paxx U1 asset with profile and version matching the target, SHA256 64-hex, size ≥ 50 MB. UNKNOWN = REFUSE with a plain reason — never attempted on a guess. Checked in three places: at SELECTION (the Farm firmware section greys out incompatible options with the reason shown), at CONFIRM (the confirm screen re-checks and blocks a mismatch), and at EXECUTION (bridge Gate 6, `FirmwarePushService.cs`, re-verifies model + variant + channel + file immediately before executing and refuses even if the dashboard asked — the transport never runs on a refusal).

**Rollback (Marlena, Dec 6, 14:10: "we should allow you to go back to previous versions").** The dashboard retains release history (`paxx_history`: up to 5 releases per channel+profile, newest first, from the weekly releases-list fetch) and the per-printer version picker offers older releases, not just the latest per channel. A rollback is a push of an older version through the same machinery — same gates (idle-only, compatibility gate, batching, failure isolation), and done ONLY on exact live-version match after reboot. The confirm screen flags it plainly ("Rolling back from X to Y", naming both versions) and the rollout record carries `rollback` per printer. Rollback to STOCK is USB-only and never offered as a push: the firmware-config URL/upload path has NO hash/magic check beyond ≥ 50 MB and NO post-reboot version check (Paxx audit, Dec 6, 2026 — `30_upgrade.yaml:54-63,:101-109`, `firmware-config.py:613,664` report SUCCESS on `systemUpgrade.sh`'s exit code), and `systemUpgrade.sh` itself was not readable from the Paxx repo, so a stock `.bin` through the POST path is NOT proven — the dashboard labels stock rollback USB-only and never offers it as a push. (The same missing script means a Paxx→older-Paxx rollback is also unproven at the printer-script level; the dashboard attempts it through the same machinery and verifies the outcome by exact live-version match after reboot — if the printer refuses, the rollout records the failure and the printer stays on its current firmware.)

### V.2 Status — POST /wp-json/c3d-shipping/v1/bridge/status (printer fields)

| Field | Values / notes |
|---|---|
| firmware_ssh_reachable | Boolean. The last SSH probe result for this printer (full connect + password auth, cached 10 minutes, 5 s timeout): true when the printer answered SSH and the password worked. U1 only — Bambu/Generic leave the zero value (false), because the field is meaningless there (Bambu is OTA-managed, §V eligibility). |
| firmware_ssh_error | Plain-words reason the SSH probe last failed ("" when reachable or unprobed): "SSH unreachable" (nothing on port 22 — enable Root Access on the printer), "SSH authentication failed" (check the root password in bridge-config), "SSH host key changed" (the pinned key no longer matches — check the printer before trusting a new key), or the library's message otherwise. U1 only. |
| firmware_push_state | One of `none` / `queued` / `downloading` / `verifying` / `installing` / `rebooting` / `done` / `failed` — the last push state for this printer (in-memory; a bridge restart resets it to `none`, and the dashboard's rollout record is the durable side). |
| firmware_push_detail | Plain-words detail for the current push state (the failure reason on `failed`, the transport + target version while running). |

`firmware_version` (already reported for the U1, §D.2 — the live-read `u1_software_version` + `u1_firmware_config` `build_version`) is the version the dashboard compares against the target; the bridge re-reads it forcefully (bypassing the 60-minute firmware cache) after a push, so a stale pre-push value can never fail the verification. The bridge lists `firmware_push` in its status `capabilities` (§D.1); the dashboard reads that first for the push button, with the stored bridge version (>= 2026.1206.1809) as the fallback for bridges that never sent a list.

## LIVE-FEED (live camera)

§LIVE-FEED (live camera)
- Bridge → dashboard, per printer, on the status push: `live_feed` = { relay_path, tunnel_base, webrtc_url, webrtc_src, feed_type }.
  - relay_path: "/cam/{printer-key}/live.mjpeg" — the bridge's per-printer MJPEG relay path (same listener as the slice service, port 8092).
  - tunnel_base: the public Cloudflare Tunnel base URL for the bridge camera relay (e.g. https://cam.creat3dworld.com), or "" when no tunnel is configured.
  - webrtc_url: the public tunneled go2rtc base URL for the U1 (e.g. https://cam-u1.creat3dworld.com), or "" when not configured.
  - webrtc_src: the go2rtc stream name for the U1, or "".
  - feed_type: "webrtc" | "rtsp" | "mjpeg" | "none" — the printer's native feed type.
- Dashboard builds the live MJPEG URL as {tunnel_base}{relay_path}?token={token}&exp={exp}; token = lowercase hex HMAC-SHA256(bridge API key, "live:{printer-key}:{exp}"), exp = unix seconds, valid 900s.
- The bridge validates the token (HMAC recompute, constant-time compare, exp in the future and within 900s) before streaming any frame. No token, no stream.
- The dashboard NEVER embeds a LAN feed URL. When tunnel_base is empty, the dashboard shows the honest still fallback, never a fake live view.

## Y. Dashboard-served bridge updates (2026.1207.1648-farm-discovery-offline — bridge; dashboard endpoint is follow-up work)

GitHub stays for OUR use — internal development, pushing builds, working bugs out. The buyer-facing update path is dashboard-served, not GitHub-served: a buyer bridge must never need GitHub to update; a dev build must still be able to come from GitHub.

- **Flow.** The bridge asks its configured dashboard first (GET `{DashboardBaseUrl}/wp-json/c3d-shipping/v1/bridge/update`, Bearer bridge key, 15 s timeout), sending its channel (`stable` | `beta` — a config value, `update_channel`, default `stable`, never hardcoded per install) and its current version. The dashboard answers `{latest_version, download_url, notes?}`; when the dashboard version is newer (numeric cores compared, `YYYY.MMDD.HHMM`, slug ignored — the same `CompareVersions` rule as the GitHub path), the bridge downloads from `download_url` (a self-authenticating URL, short-lived token, valid >= 10 min) through the existing in-place install script. The zip shape must match the GitHub archive: a single top-level folder containing the source tree with `src/C3DBridge/C3DBridge.csproj` + the installer.
- **Fallback.** On 404/not-implemented/network error/invalid response, the bridge logs plainly and falls back to the GitHub check (raw `Program.cs` fetch + `gh` CLI fallback, as today). It NEVER reports "up to date" when neither check succeeded. The GitHub repo owner (`creat3dworld` in `Updater.cs`) stays as the dev/update source identifier — the bridge's own update channel — NOT as a buyer-facing default and NOT as a dashboard domain.
- **Dashboard follow-up (separate work, not this build):** the `GET /wp-json/c3d-shipping/v1/bridge/update` endpoint (per-channel latest version + download URL), and the "Download bridge" button that injects `bridge-setup.json` (that exact shape, at the zip top level next to the exe) into the package — see §F.18 and the `bridge-setup.json` entry in CONTRACT.json (`dashboard_url` is REQUIRED since bridge 2026.1207.1648; the bridge refuses to provision a package without one, and stores no key either).
