# Naming Contract — Dashboard ↔ Bridge

**Canonical copy: this file** (`~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/build/CONTRACT.md`).
The bridge repo holds an exact copy (`~/workspace/bridge-machine-update/CONTRACT.md`); the dashboard copy rules, and the bridge copy must match it exactly at bridge build time. Machine-readable twin: `CONTRACT.json` beside this file. Check script: `tools/check-contract.py` (stdlib only).

**Audited against:** dashboard `2026.1114.0188-thermal-auto-print` (staged tree) and bridge `2026.1114.2145-thermal-label-print` (Nov 14, 2026). §S (thermal label printing) is implemented on both sides in 0188/2145.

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
| safety_verdict | — | `ready` / `held`. Served for the record. The farm poller does NOT read it: the farm execution gate reads `bed_check` + `ams_confirmed` + `dispatch`. (The legacy `bridge/jobs` path always serves `held`; see §H.) |
| bed_check_mode | — | Stored audit trail, `printer` / `''`. Served; the bridge does not read it. The wire field is `bed_check`, not this one. |
| bed_delegated | — | Boolean, live computation. Served; the bridge does not read it. |
| bed_check | ✓ | `printer` / `''`. **The** bed-delegation wire field (0159). `printer` = the dashboard delegated the bed check to the printer's own start-time detection (Bambu only); anything else, including absent, means manual bed confirmation. |
| copies_done | — | Served; bridge does not read |
| plate | ✓ | Plate number as text |
| ams_slot | ✓ | Free text (e.g. `1`, `AMS A2`); unmappable stays unknown, never guessed |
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
| file_kind | ✓ | `sliced` = verified G-code, anything else (including `unsliced`) means do not start |
| file_missing | ✓ | Boolean |
| file_needs_slicing | ✓ | Boolean |
| bridge_confirmation | — | Served; bridge does not read |
| bridge_started | — | Served; bridge does not read |
| dispatch_age_seconds | — | Served; bridge does not read |
| dispatch_stale | — | Served; bridge does not read |
| dispatch_stale_reason | — | Served; bridge does not read |
| dispatch_payload | — | Served; bridge does not read |
| dispatch | ✓ | `start` / `pause` / `stop` / `fail` / `''`. The bridge acts on `start`, `pause`, `stop`; any other non-empty value is logged and left untouched. |
| (envelope) jobs | ✓ | Array of the objects above |
| (envelope) dispatch | — | Map; the bridge reads the flattened per-job `dispatch`, not the map |

## B. Safety report — POST /wp-json/c3d-shipping/v1/farm/safety-report

Bridge sends; dashboard reads. Response: `{ ok, job_id, bed_confirmed, ams_confirmed }` (+ `bed_ignored` when a bed report was ignored for an already-active job).

| Field | Values / notes |
|---|---|
| job_id | Dashboard job id |
| ams_match | Boolean. `true` = proven AMS match, `false` = proven contradiction. The bridge sends only a proven verdict; an unprovable verdict sends nothing. |
| bed_vacant | **Dashboard-accepted, bridge-never-sends (by design).** The bridge cannot see the bed, so it never claims a bed is empty. The dashboard accepts it from no current sender; a future sender must follow the U1 two-stage rule. |

## C. Farm job report — POST /wp-json/c3d-shipping/v1/farm/job-report

Bridge sends; dashboard reads. Response: `{ ok, job_id, status }` (+ `stale`, `bed_check_failed`, `control_ack`, `command` where applicable).

| Field | Values / notes |
|---|---|
| job_id | Dashboard job id |
| status | `started` / `paused` / `finished` / `failed` / `held` / `control_failed` / `file_parsed` |
| reason | Free text. A reason naming HMS 0300-8017 is a terminal bed failure, never a retry. |
| filament_used_g | Number (grams) or null |
| progress_percent | Number 0–100 or null. **Dashboard-read, bridge-does-not-send on farm job-report** (the bridge sends it only on the legacy `bridge/job-report`, where the dashboard ignores it). |
| control_ack | `pause` / `stop` / `fail`. **Dashboard-read, bridge-does-not-send.** Absence means "not acknowledged". |
| command | `pause` / `stop` / `fail`. Required with `control_failed`. |
| declared_tool | e.g. `T0` (only with `file_parsed`) |
| tool_sequence | Comma-joined, e.g. `T0,T0` (only with `file_parsed`) |
| file_profile | Slicer profile name (only with `file_parsed`) |
| file_nozzle_mm | Number or null (only with `file_parsed`) |
| slicer | `orcaslicer` / `snapmaker-orca` / `bambu-studio` (only with `file_parsed`) |
| layers | Number or null (only with `file_parsed`) |
| file_total_g | Number > 0 (only with `file_parsed`). **Dashboard-read, bridge-not-yet-built.** |
| file_total_g_basis | `header` / `e_sum` / `''` (only with `file_parsed`). **Dashboard-read, bridge-not-yet-built.** |
| file_total_minutes | Number > 0 (only with `file_parsed`). **Dashboard-read, bridge-not-yet-built.** |
| file_total_minutes_basis | `header` / `e_sum` / `''` (only with `file_parsed`). **Dashboard-read, bridge-not-yet-built.** |

## D. Heartbeat & status — POST /wp-json/c3d-shipping/v1/bridge/heartbeat, /bridge/status

Bridge sends; dashboard reads. Both routes run the same handler. Response: `{ ok, bridge, printers_received, printers_kept }` (+ `new_key`, only when the caller authenticated with the previous key — see §D.3).

### D.1 Top level

| Field | Values / notes |
|---|---|
| bridge_name | This bridge's name. Legacy alias `bridge` is also accepted. |
| version | Bridge version string, e.g. `2026.1109.2109-ams-safety-bed-watch` |
| timestamp | Unix seconds. Sent; dashboard does not read it. |
| queue_length | Number. Sent on status; dashboard does not read it. |
| printers | Array of printer objects (§D.2). A heartbeat sends none; only a status push carries it. |
| slice_machine | Block (§D.4). Omitted entirely in legacy mode (no `machine_id`). |

### D.2 One printer object

| Field | Values / notes |
|---|---|
| name | Printer name |
| type | `bambu` / `snapmaker` / other brand word |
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
| ams | Object: `known` (boolean), `material`, `color`, `detail`, `slots` (array of `{ slot, material, color }`), `observed_unix` (unix time of the reading). **The dashboard does NOT read `ams.observed_unix`** — sent, ignored. `slot` is the printer's own tray id. |
| light_state | `on` / `off` / `unknown`. Bridge-executed light state. |
| light_verified | `on` / `off` / `unknown`. Printer-confirmed light mode. **Sent; dashboard does not read it.** |
| light_verified_unix | Unix seconds. **Sent; dashboard does not read it.** |
| camera_available | Boolean |
| nozzle_diameters | Map, tool index (`"0"` = first toolhead) → mm. Only positive numbers kept. |
| declared_file_tool | e.g. `T0`, or `''` |
| declared_tool_sequence | Comma-joined, e.g. `T0,T0`, or `''` |
| file_profile | Slicer profile name, or `''` |
| file_nozzle_mm | Number or null |
| thermals | Array of `{ name, actual, target }` (Moonraker, U1 only). |
| printer_files | Array of `{ filename, size, modified }`, or null = not fetched. |
| job_history | Array of `{ filename, status, duration, started }`, or null = not fetched. `status` is Moonraker's own word (`completed` / `cancelled` / `error`), verbatim. |
| feed_type | `none` / `mjpeg` / `webrtc` / `hls` / `http` / `rtsp` / `other`. **Dashboard-read, bridge-does-not-send on status** (the bridge sends feed fields only with a bed snapshot, §G). |
| feed_url | HTTP(S) URL, credentials stripped, or `''`. **Dashboard-read, bridge-does-not-send on status.** |
| nozzle_temp_c / nozzle_temp / nozzle_temperature / extruder_temp | Number or null. **Dashboard-read, bridge-does-not-send** (the bridge sends no temperatures). First present alias wins. |
| bed_temp_c / bed_temp / bed_temperature | Same. **Dashboard-read, bridge-does-not-send.** |
| chamber_temp_c / chamber_temp / chamber_temperature | Same. **Dashboard-read, bridge-does-not-send.** |
| hms_codes | **Bridge-internal only. Never sent.** The bridge reads the printer's live HMS codes for its own bed watch; the status push does not carry them and the dashboard does not read them. |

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
| gcode_base64 | Base64 G-code, 64 MB cap. Required with `done`. |
| file_name | Reported slice file name, `plate<N>.gcode` (§L). Required with `done`. |
| sliced_for | Target model. `done` falls back to the job's `target_model` when empty. |
| machine_id | Sent when the bridge has one; omitted in legacy mode. |

### E.3 Per-plate slices (2026.1110.0168-farm-dispatch) — dashboard-internal storage

A library entry holds one slice per (plate, printer model) pair. The `sliced_files` map on the entry is keyed by the normalized printer-model key for a single-plate slice, or by `plate<N>|<model-key>` for a plated slice. Each map entry is `array('id' => int, 'model' => string, 'plate' => int)`: `plate` is the 1-based plate number the slice is for; `0` or absent means the file's single plate (legacy, from before per-plate slices — such an entry matches any plate of that file). The slice job's `plate` field (§E.1) is the source of the plate number: when a slice report completes, the dashboard stores the slice under the plate of its slice job.

Slice-for-all: when a library file is sliced, the dashboard queues a slice job for EVERY (plate, printer model) pair — every plate of the file (1..N from the entry's recorded plate count; 1 when unrecorded) for every printer model in the farm (P2S, X2D, U1). A pair that already has a finished slice, or an active slice job, is skipped, so a re-slice never duplicates work. At dispatch, the dashboard picks the slice whose (plate, printer model) matches the job's plate and the chosen printer; when no slice matches, it queues a slice job for that pair on demand instead of failing. A file with two parts on the same plate slices both parts together into one print — parts are not plates, and no separate slice is made per part.

## F. Controls & printer moves

### F.1 Controls — GET /wp-json/c3d-shipping/v1/farm/controls, POST /farm/control-report

Controls served (envelope `{ controls }`); the bridge reads all three fields.

| Field | Values / notes |
|---|---|
| printer_ip | |
| printer_name | |
| command | `home` / `lights` / `power` / `reboot` |
| set_at | MySQL time string |
| set_unix | Unix seconds |

Control report sends: `printer_ip`, `command`, `ok` (boolean), `detail` (free text). Response: `{ ok: true }`.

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

## G. Bed snapshot & camera refresh

### G.1 Bed snapshot — POST /wp-json/c3d-shipping/v1/farm/bed-snapshot

Bridge sends; dashboard reads. A snapshot NEVER sets `bed_confirmed`. Response: `{ ok, printer_name, printer_ip, captured_unix }`.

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
| Bridge sends | `code`, `machine_id`, `machine_name` |
| Dashboard returns | `bridge_key`, `machine_id` (no `machine_name` — the bridge keeps its own) |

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

Fetch (dashboard returns `{ printers[], stored, stored_at }`); the bridge pull reads `ip`, `type`, `name`, `deviceId`/`serial`, `username`/`paxxUser`/`loginUser`, `password`/`paxxPassword`/`accessCode`/`loginPassword`, `mac`. The dashboard stores the blob encrypted and returns it verbatim; it reads `name`/`ip`/`type`/`serial`/`deviceId` from it only to fill heartbeat rows.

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
| machine_config_version | Integer. The dashboard bumps it on every save of the per-machine config, the slicer default locations, or the bridge priority order. |
| owned_printers | Array of printer IP strings this bridge owns, e.g. `["10.0.0.125", "10.0.0.214"]`. Computed at serve time from the bridge priority order (Settings > LAN bridge) + heartbeat freshness (120 seconds): the highest-priority bridge that is online owns every printer; when it goes offline, the next-highest-priority online bridge takes over. The bridge skips MQTT for printers it does not own. |

### Q.2 Slicer config health — inside the `slice_machine` block (heartbeat + status, §D.4)

The bridge reports one entry per known slicer inside the `slice_machine` block it already sends on every heartbeat/status push, under the key `slicer_config` (an array). The dashboard stores it per machine and flags `missing` / `not_configured` prominently on the Slicer tab, and a missing/not-configured slicer also produces an error report (§Q.4).

| Field (per entry) | Values / notes |
|---|---|
| slicer | `bambu-studio` / `snapmaker-orca` / `orcaslicer` |
| path | Configured exe path, or `''` when unconfigured |
| exists | Boolean — the exe file is actually present at `path` |
| version | Exe file version string, or `''` when unknown |
| status | `ok` = path set and exe exists; `not_configured` = no path; `missing` = path set but exe not found |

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

Check words (`check`): `slicer_bambu_studio` / `slicer_snapmaker_orca` / `slicer_orcaslicer` (exe present and runnable); `printer_reachable` (TCP connect to a configured printer; `printer_ip` / `printer_name` name it); `ftp_cache` (FTP `/cache` exists on a Bambu printer); `mqtt_push` (a Bambu push arrived within the last 10 minutes). `result` is `pass` / `fail` / `skip` (`skip` when the check cannot run yet, e.g. no push window since connect — with the reason in `detail`). `detail` is free text. The dashboard stores the latest self-test per machine and shows it with the failing check named; a failed self-test also creates a dashboard bridge-error notification (§Q.4).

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

Error codes: `slicer_not_configured` (slice attempted with no exe path), `slicer_missing` (configured path, exe not found), `slice_failed`, `upload_failed`, `mqtt_push_silent` (no Bambu push for 10 minutes), `printer_fault`, `printer_unreachable`, `self_test_failed`, `config_missing`, `install_failed`, `access_code_missing` (no LAN access code configured for a Bambu printer the bridge cannot reach), `access_code_rejected` (the configured LAN access code was refused by the printer — login denied), `thermal_print_failed` (the bridge could not print a queued thermal print job — printer offline, driver error, or bad document; §S), `bridge_error` (catch-all). The bridge throttles repeats of the same `error_code` + `source` + job within 15 minutes so one stuck failure does not flood the dashboard — the first report still arrives immediately.

### Q.5 Dashboard-held config & defaults (dashboard side, no new wire beyond §Q.1)

- **Slicer default install locations** (Settings / Configuration): one directory per slicer (`bambu-studio`, `snapmaker-orca`, `orcaslicer`), plus a `fallback` key holding the fallback install directory (used when a slicer location is blank; a blank fallback means `C:\Program Files`), stored in the `c3d_slicer_default_locations` option. The dashboard serves them in §Q.1 and writes them into `bridge-setup.json` (`slicer_default_locations`) for new installs. Fallback when unset: the bridge uses `C:\Program Files`.
- **Per-machine config**: the dashboard stores each bridge machine's `slicer_paths` and printer list (in the slice-machines record), editable on the Slicer tab, served by §Q.1, versioned by `machine_config_version` (option `c3d_machine_config_version`, bumped on every save).
- **Latest bridge version**: option `c3d_bridge_latest_version` (default: the bridge version this dashboard build knows). The dashboard shows each machine's reported `version` (from heartbeat, §D.1) with a behind-latest flag when it differs.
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

Marlena, Nov 12, 2026: "The bridges should always get the code from the dashboard." The dashboard is the ONLY place LAN access codes live. A bridge fetches the code from the dashboard whenever it cannot connect to a Bambu printer (missing code, or login denied on a stale one) and keeps the fetched code in memory only — never written to a local config file, installer, or script. A fresh bridge with no code in its local config comes up, fetches the code, and connects. On startup the bridge also fetches the dashboard code for each Bambu printer, so a code entered in the dashboard replaces a local one without waiting for a failure.

### R.1 Code request — GET /wp-json/c3d-shipping/v1/bridge/printer-access-code?serial=…

Bridge sends the serial as a query parameter; dashboard serves one flat object (no envelope).

| Field | Values / notes |
|---|---|
| ok | Boolean |
| serial | The serial asked for, verbatim |
| has_code | Boolean — a code is stored for this printer |
| access_code | The stored code, or `''` when none is stored |

Auth: Bearer bridge key, same as the other bridge routes. The code is served only to an authenticated bridge, only for the exact serial asked for — never to the browser, never in a list.

### R.2 Code verdict on the status push (§D.2)

The bridge reports `access_code_status` per printer (`ok` / `missing` / `rejected` / `''`); the dashboard stores it on the live row. A `missing` or `rejected` verdict — or a Bambu printer that is offline with no code stored in the dashboard — raises the top-of-page access-code alert naming the printer (serial + display name).

### R.3 Error codes (new, §Q.4)

`access_code_missing`, `access_code_rejected` (source `printer`).

## S. Thermal label printing (0188, Nov 14, 2026)

The thermal label printer is attached by USB to one bridge machine (3d1PC, `machine_id` `3d1pc`). The bridge reports the printers installed on that machine (§Q.6) and the dashboard picks which one prints labels (§Q.1 `thermal_printer_name`) — no printer name is hardcoded on either side. The dashboard cannot print to it directly: the dashboard queues print jobs, the bridge polls them, downloads the document PNGs from the dashboard, prints them on the picked printer, and reports back. Same poll pattern as slice jobs (§E) and blender jobs (§P). Every document is a PNG, 4x6 at 203 dpi — the bridge prints the PNG on the picked printer through the Windows driver; it never renders a PDF and never talks to EasyPost directly.

**PAPER SIZE IS 4x6 ONLY (Marlena, Nov 14, 2026 — standing rule).** Test prints, shipping labels, and packaging labels are all 4x6, no other size. The dashboard renders its own PNGs at exactly 4x6 (812x1218 px at 203 dpi) and verifies the EasyPost label PNG is 4x6 (2:3 aspect, at any DPI) before queueing it — a PNG in any other size is refused, never printed. The bridge prints every PNG scaled to fill 4x6 paper on the picked printer. It never prints any other size.

### S.1 Poll — GET /wp-json/c3d-shipping/v1/farm/print-jobs?machine_id=…

Dashboard serves envelope `{ jobs }`; the bridge reads the subset marked ✓. Only `pending` jobs are served. A job assigned to a machine is served only to that machine (same rule as §E.1).

| Field | Bridge reads | Values / notes |
|---|---|---|
| print_job_id | ✓ | Dashboard job id, `print_…` |
| document | ✓ | `shipping_label` / `packaging_label` / `test` |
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
- A print job is queued only in the label-buy flow, only when the toggle is ON at buy time, and only for a label bought after the toggle was turned on (the dashboard stores the enable time and checks it). Labels bought before the toggle was turned on never queue a print job — they are reprinted manually.
- A TEST label (sandbox mode) never queues a print job.
- A shipment that already has a pending print job never queues a second one.
- The bridge half of this section is implemented in bridge 2026.1114.2145-thermal-label-print (ThermalPrintPoller): it polls print-jobs every 30 seconds, downloads the PNG (SHA-256 verified), prints it on the picked label printer at 4x6 only, and reports started/done/failed. The contract checker (`tools/check-contract.py`) lists both endpoints in its SEND/SERVE maps.

### S.5 Error code (new, §Q.4)

`thermal_print_failed` (source `printer`): the bridge could not print a queued thermal print job (printer offline, driver error, bad document). Reported via the §Q.4 error-report as well as the print-report `failed` status.
