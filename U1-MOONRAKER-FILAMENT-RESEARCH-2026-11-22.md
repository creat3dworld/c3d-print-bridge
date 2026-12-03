# U1 loaded filament via Moonraker — relearn (2026-11-22)

**Verdict: READABLE VIA MOONRAKER, on stock U1 firmware, with zero printer-side changes.**
The owner was right. The earlier "code-verified" conclusion — that Moonraker does not
expose the U1's filament data — was wrong. It was true only in the narrow sense that
*this build* had verified no endpoint: the bridge never actually queried the two
U1-specific Klipper objects that carry the data. Both are readable over the exact
transport the bridge already uses (`GET /printer/objects/query`, port 7125).

**Ground truth (owner's photo, Nov 22 19:44 EST):** U1 touchscreen shows nozzle 0.4 at
28 °C, bed 26 °C, chamber 31 °C, and four PLA slots — 1 blue, 2 black, 3 red, 4 white.
The printer knows material + color per slot. The dashboard shows "Filament / AMS: Not
reported" only because the bridge never asks.

**The two sources (in priority order):**

| # | Object | Query | Gives |
|---|--------|-------|-------|
| 1 | `print_task_config` | `GET /printer/objects/query?print_task_config` | Per-slot (0–3) material, sub-type, vendor, RGBA color, loaded/empty, official, SKU — the merged view the touchscreen itself displays |
| 2 | `filament_detect` | `GET /printer/objects/query?filament_detect` | Per-channel (0–3) raw RFID tag read: vendor, material, sub-type, RGB ints, alpha, temps, weight, diameter, SKU, card UID/type, official |

Probe 1 first. If it answers, the job is done. Probe 2 is the RFID cross-check.

---

## 1. What the earlier claim actually said — and why it was wrong

The claim lives in `src/C3DBridge/Printers/SnapmakerAdapter.cs`:

- **Header, lines 28–34:** "Filament material/color: Moonraker does not expose the U1's
  RFID filament data through any endpoint verified for this build, so AMS is always
  reported as unknown for the U1."
- **GetStatusAsync, lines 414–418:** hardcodes
  `Ams = new AmsState { Known = false, Detail = "U1 filament data is not exposed by a
  verified Moonraker endpoint; AMS is unverifiable." }` on every status push.
- **QueryNozzleDiametersAsync comment, lines 438–443:** "Moonraker exposes no verified
  U1 RFID filament endpoint, so the expected result is nothing found and AMS stays
  unknown." The same method (lines 479–482) scans configfile section names for
  "filament" and logs once if one appears — but never treats it as filament state.

What the bridge actually queried, end to end (all of `SnapmakerAdapter.cs`, 1425 lines):

| Call | Purpose | Filament content |
|------|---------|------------------|
| `GET /printer/objects/query?print_stats&virtual_sdcard&display_status` (line 357) | status | none — state/progress only |
| `GET /printer/objects/query?configfile` (line 456) | nozzle diameters | section-name scan only; expects nothing found |
| `GET /printer/objects/list` + query `heater_bed`, `extruder*`, `temperature_sensor*` (lines ~540–563) | thermals | temperatures only; object list is filtered to thermal names, so a filament object would never even be noticed |
| `GET /server/webcams/list`, `/server/files/camera/monitor.jpg`, `/webcam/?action=snapshot`, `/webcam/snapshot` | camera | none |
| `GET /server/files/list?root=gcodes`, `GET /server/history/list?limit=20` | files/history | none |
| `GET /printer/info`, `GET /access/api_key`, `POST /access/login` | identity/auth | none |
| WebSocket `camera.start_monitor` keepalive | camera wake | none |
| `POST /printer/gcode/script` (`SET_LED`, `G28`, `LOAD_FILAMENT`, `UNLOAD_FILAMENT`) | control | load/unload macros are **unverified** on stock firmware (see §5) |

The claim's wording — "through any endpoint **verified for this build**" — was the tell.
No filament endpoint was ever probed: `print_task_config` and `filament_detect` appear
nowhere in the bridge source (verified by grep), and no saved U1 `objects/list` dump
exists anywhere in the workspace to have checked them against. The conclusion was
drawn from absence of evidence, then baked into a hardcoded `Known = false`.

A second, related error in the same file: the U1 is repeatedly described as a
**single-toolhead / single-extruder** machine — `StartPrintAsync` comment, lines
727–729 ("the AMS tray has no meaning on a single-toolhead U1"), `LoadFilamentAsync`,
lines 863–868 ("tray ignored — single extruder"). **Wrong.** The U1 is a 4-toolhead
parallel toolchanger: four independent extruders (`extruder`, `extruder1`–`extruder3`),
each with its own filament path from its own feeder slot to its own nozzle — tool N
sources slot N directly, fixed 1:1, no hub, no selector, no shared Bowden. The
touchscreen's slots 1–4 are toolheads T0–T3. `trayIndex` is therefore meaningful, not
ignorable, and any future load/unload work must target a toolhead, not "the extruder".

---

## 2. Source 1 — `print_task_config` (read this first)

Snapmaker's custom Klipper object. It is what the stock touchscreen's filament display
is built from, and what the stock firmware's task manager populates — regardless of
RFID reader state (Snapmaker RFID spools: tag read; third-party spools: what was
picked on the touchscreen). Works on **stock firmware with no setup** (ha-snapmaker-u1
README: "The integration reads this from the printer (Klipper's `print_task_config`
object), so it works on stock firmware with no setup").

- **Query:** `GET http://10.0.0.231:7125/printer/objects/query?print_task_config`
- **WebSocket:** `printer.objects.subscribe` with `{"print_task_config": null}`
- **Source code (Snapmaker's own fork):**
  https://github.com/Snapmaker/u1-klipper/blob/main/klippy/extras/print_task_config.py
  (`DEFAULT_PRINT_TASK_CONFIG`). Also ships in every stock firmware image
  (1.3.0.168–2.1.0.157) at `klippy/extras/print_task_config.py` — see
  https://github.com/bespok3d/u1-base/blob/HEAD/tests_support/snapmaker_source/README.md
- **Official repos (Snapmaker blog, 2026-03-30):**
  https://blog.snapmaker.com/blog/snapmaker-u1-firmware-now-on-github/ —
  Klipper https://github.com/Snapmaker/u1-klipper.git,
  Moonraker https://github.com/Snapmaker/u1-moonraker.git,
  Fluidd https://github.com/Snapmaker/u1-fluidd.git

**Fields** (per-slot arrays, index = physical head 0–3 = touchscreen slots 1–4):

| Field | Example | Meaning |
|-------|---------|---------|
| `filament_vendor` | `["Snapmaker", ...]` | Brand per slot; `"NONE"` = empty |
| `filament_type` | `["PLA", "PLA", "PLA", "PLA"]` | Material per slot; `"NONE"` = empty |
| `filament_sub_type` | `["SnapSpeed", "Basic", "Silk", ...]` | Appended to type, e.g. "PLA Basic" |
| `filament_color_rgba` | `["080A0DFF", ...]` | 8-hex-char `"RRGGBBAA"` strings — **read this one** |
| `filament_color` | `[4278716941, ...]` | ARGB integer; redundant with `_rgba`, can disagree — do not parse |
| `filament_color_multi` | `{"nums": 1, "alpha": 255, "mode": 0, "colors": ["FFFFFF"]}` per slot | Multi-color/gradient spools |
| `filament_exist` | `[true, true, true, true]` | Filament present per slot |
| `filament_official` | `[true, ...]` | Verified Snapmaker spool |
| `filament_sku` | `[900001, ...]` | Snapmaker product SKU |
| `filament_soft` | `[false, ...]` | Soft filament (TPU etc.) |
| `filament_edit` | `[false, ...]` | User edited the info |
| `extruder_map_table` | `[0,1,2,3,0,…]` (32 entries) | Logical tool (0–31) → physical head (0–3) for the running print |
| `extruders_used` | `[false, ...]` | Which heads the current task uses |

**Example response** (extended-firmware design doc; read path identical on stock):

```json
{"result": {"status": {"print_task_config": {
  "filament_vendor": ["Generic"],
  "filament_type": ["PLA"],
  "filament_sub_type": ["Basic"],
  "filament_color_rgba": ["3366CC80"],
  "filament_official": [true] } } } }
```

**Caveats (do not get these wrong in the build):**

- **Color has three representations that can disagree** (`filament_color` ARGB int,
  `filament_color_rgba` string, `filament_color_multi`). Read `filament_color_rgba` —
  it is what the firmware itself uses to repair `filament_color_multi`. Strip the
  trailing alpha (`"3366CC80"` → `#3366CC`).
- **`"FFFFFFFF"` does NOT mean white.** An empty slot also reports `"FFFFFFFF"`.
  A genuinely white spool is `"FFFFFF"` + alpha `FF` = `"FFFFFFFF"` too. Distinguish
  empty from white **only** via `filament_type[i] == "NONE"` and/or
  `filament_exist[i] == false`. Never infer emptiness from the color string.
- **Shape varies by firmware build.** At least one independent reader accepts alternate
  container keys (`"filaments"`, `"filament_info"`, `"filament_config"`, `"extruders"`)
  and gives up rather than guessing at an unfamiliar shape. The probe must capture the
  raw JSON and record the actual shape on this printer; the build must parse the
  recorded shape and fail honestly (unknown) on anything else.
- **Only read `extruder_map_table` while a task is configured.** `extruders_used`
  all-false = no task; idle, the table holds a default identity `[0,1,2,3,0,…]` that
  looks like "no remap". For the AMS gate (idle printer, no task), the map is
  irrelevant — the per-slot arrays are the truth.
- **Per-color filament usage (grams) is NOT here.** A second dict
  (`filament_used_g/mm`) is never returned by `get_status`, so Moonraker cannot see
  it. Only slicer-file metadata has per-color weights.

**Cross-checks:** Moonraker Home Assistant docs —
https://moonraker-home-assistant.readthedocs.io/en/latest/entities/sensors.html
("E0 Filament Info to E3 Filament Info … Only available on Snapmaker U1. From Klipper
(print_task_config)"); ha-snapmaker-u1 —
https://github.com/kbaker827/ha-snapmaker-u1/blob/HEAD/README.md; HelixScreen U1 object
reference — https://www.helixscreen.org/dev/printers/snapmaker-u1/ and
https://github.com/prestonbrown/helixscreen/blob/HEAD/docs/devel/FILAMENT_BACKEND_SNAPMAKER_U1.md.

---

## 3. Source 2 — `filament_detect` (raw RFID read; cross-check)

Per-channel (0–3) RFID tag data from the built-in 4-channel FM175xx reader
(Snapmaker proprietary MIFARE Classic + RSA-2048 tags; also OpenSpool NTAG215/216).
Stock Klipper module `klippy/extras/filament_detect.py` (+ `fm175xx_reader.py`) ships
in Snapmaker's firmware; the field table is documented at
https://develop.snapmakeru1-extended-firmware.pages.dev/design/filament_detect
(extended-firmware doc — the **read** path is stock; only the `POST
/printer/filament_detect/set` write endpoint is an extended-firmware addition and
returns 404 on stock. The bridge must only read.)

- **Query:** `GET http://10.0.0.231:7125/printer/objects/query?filament_detect`
- **Shape:** `result.status.filament_detect.info[0..3]`; top-level
  `filament_detect.state` = `[1,1,1,1]` (presence per channel — note: sources disagree
  slightly on `state` semantics; treat `info[]` as authoritative, `state` as a hint).

**Per-channel `info[]` fields:**

| Field | Type | Notes |
|-------|------|-------|
| `VENDOR` / `MANUFACTURER` | string | Brand; `"NONE"` when no tag |
| `MAIN_TYPE` | string | `PLA`, `PETG`, `ABS`, `TPU`, `PVA`; `"NONE"` if no tag |
| `SUB_TYPE` | string | `Basic`, `Matte`, `SnapSpeed`, `Silk`, `Support`, `HF`, `95A`, `95A HF` |
| `RGB_1` (+ `RGB_2`–`RGB_5`) | int (decimal) | Integer RGB; `RGB_2+` only when `COLOR_NUMS` ≥ 2 |
| `ALPHA` | int 0–255 | |
| `ARGB_COLOR` | int (read-only, derived) | `(ALPHA << 24) \| RGB_1` |
| `OFFICIAL` | bool (read-only) | `true` when info has any filament field besides `CARD_UID` |
| `CARD_UID` | list[int] | Tag physically present, independent of filament data |
| `CARD_TYPE` | string | `NTAG` / `M1` |
| `SKU` | int | |
| `HOTEND_MIN_TEMP` / `HOTEND_MAX_TEMP` / `BED_TEMP` | int | |
| `DRYING_TEMP` / `DRYING_TIME` | | |
| `DIAMETER` / `WEIGHT` / `LENGTH` | | `WEIGHT` in grams |
| `COLOR_NUMS` | int (read-only, derived) | Count of `RGB_x` fields, minimum 1 |
| `CARD_EVENT_TIME` | float (read-only) | Last write time for this channel |
| `VERSION` / `TRAY` / `MF_DATE` / `RSA_KEY_VERSION` / `BED_TYPE` / `FIRST_LAYER_TEMP` / `OTHER_LAYER_TEMP` | | Read-only extras |

**Example response** (same design doc):

```json
{"result": {"status": {"filament_detect": {"info": [{
  "VENDOR": "Generic", "MAIN_TYPE": "PLA", "SUB_TYPE": "Basic",
  "RGB_1": 3368652, "ALPHA": 128, "ARGB_COLOR": 2150852300,
  "HOTEND_MIN_TEMP": 205, "HOTEND_MAX_TEMP": 225, "BED_TEMP": 55,
  "OFFICIAL": true }] } } } }
```

**Relationship between the two sources:** a full RFID write updates `print_task_config`
too ("`print_task_config` mirrored" on set), so `print_task_config` is the merged view
and `filament_detect` is the raw tag read. If the RFID reader is disabled, all
`filament_detect` fields return `"NONE"`/`0` and `print_task_config` becomes the sole
source. Third-party filament with no tag: `filament_detect` shows `VENDOR: "NONE"` but
`print_task_config` still shows the touchscreen-picked material/color. **Read
`print_task_config` as the authority; use `filament_detect` as the RFID cross-check
(tag vendor, weight, temps).**

---

## 4. What stock Moonraker/Klipper can and cannot report (generic printers)

Verified against the official docs — this is the part the owner suspected, and it
matters for getting the claim right:

**No stock Moonraker/Klipper object reports filament MATERIAL or COLOR.** The only
stock signals are present/absent (runout sensors), temperatures, and usage amounts.

| Object / endpoint | Query | Material/color? |
|---|---|---|
| `filament_switch_sensor <name>` | `GET /printer/objects/query?filament_switch_sensor%20<name>` | No — `filament_detected`, `enabled` only |
| `filament_motion_sensor <name>` | same pattern | No — `enabled`, `filament_detected` only |
| `extruder` / `extruder1…` | `GET /printer/objects/query?extruder` | No filament fields at all (`temperature`, `target`, `power`, `can_extrude`, `pressure_advance`, `smooth_time`, `motion_queue`) |
| `toolhead` | — | Only the *name* of the active extruder |
| `print_stats` | — | `filament_used` (mm) only, no material/color |
| `hall_filament_width_sensor` | — | Diameter only, not material/color |
| `gcode_macro <name>` | `GET /printer/objects/query?gcode_macro%20<name>` | Only if a macro was deliberately set up to hold filament variables — needs printer.cfg additions and something maintaining the values |
| `save_variables` | — | **Not a documented status object** (neither Moonraker's Printer Objects doc nor Klipper's Status Reference lists it); documented access is inside macros only. Probe `objects/list` before assuming it is queryable. |
| `configfile` | `GET /printer/objects/query?configfile` | Static config only (e.g. `settings.extruder.filament_diameter` = configured 1.75) — not the loaded spool |
| `server/database/*` | `GET /server/database/list`, `GET /server/database/item?namespace=…&key=…` | No namespace holds filament data by default. A bridge could store its own record there — but that would be the bridge writing its own belief, not reading the printer. Cache only, never a source of truth. |
| `server/files/metadata?filename=` | — | Slicer-declared filament for that *file* (`filament_type`, `filament_colors`, `filament_weight_total`) — what the file wants, never what is loaded. |
| Spoolman (`/server/spoolman/status`, `/server/spoolman/spool_id`, `/server/spoolman/proxy`) | — | **Yes, via proxy → Spoolman spool record** (`filament.material`, `filament.color_hex`, vendor, remaining weight) — but only if a Spoolman server exists AND `[spoolman]` is configured in `moonraker.conf`. Moonraker itself stores only an integer `spool_id`. The active spool is manually set; it does NOT auto-detect a physical swap. Not present on this U1 unless someone configured it (probe 6 below confirms). |

Sources: https://moonraker.readthedocs.io/en/latest/external_api/printer/,
https://moonraker.readthedocs.io/en/latest/printer_objects/,
https://moonraker.readthedocs.io/en/latest/external_api/integrations/ (Spoolman),
https://moonraker.readthedocs.io/en/latest/external_api/database/,
https://moonraker.readthedocs.io/en/latest/external_api/file_manager/,
https://www.klipper3d.org/Status_Reference.html,
https://www.klipper3d.org/Config_Reference.html (§ [save_variables]),
https://github.com/Donkie/Spoolman,
https://github.com/Arksine/moonraker/pull/1054 (proposes caching spool data; confirms
stock stores spool_id only).

**So the U1 is the exception, not the rule:** Snapmaker's custom objects are the only
stock-firmware source of loaded material/color on this printer, and they do not exist
on a generic Klipper machine. The earlier claim would have been correct for a generic
Klipper printer; it was wrong for the U1 specifically because nobody checked the
U1-specific objects.

---

## 5. How the touchscreen / web UI gets it (the data's origin)

- The U1's stock GUI and Fluidd web UI are Moonraker clients on the same box:
  Moonraker listens on **port 7125**; nginx proxies it on **port 80** (Fluidd). The
  bridge's existing direct-7125 access is the right path — no new port needed.
- The stock screen uses the `print_task_config` native command API
  (`SET_PRINT_FILAMENT_CONFIG`, `SET_PRINT_EXTRUDER_MAP`,
  `SET_PRINT_USED_EXTRUDERS`) — the same object the bridge will read. The RFID
  reader feeds `filament_detect`, which mirrors into `print_task_config`.
- Moonraker has no object allowlist — it forwards whatever Klippy answers, so both
  objects are readable on stock firmware with no config change and no SSH.
- Auth: the fork's shipped `moonraker.conf` trusts LAN clients (`trusted_clients`), so
  no API key is needed on the LAN. The bridge already talks to this Moonraker, so this
  is proven in practice for this printer. If a probe 401s, fall back to the bridge's
  existing auth (Paxx login → Bearer token, or `X-Api-Key`) — see
  `SnapmakerAdapter.AddAuthAsync`.
- **Presence-only cross-checks on the same transport:** `filament_motion_sensor
  e0_filament` … `e3_filament` (`filament_detected`, `enabled`) and `filament_feed
  left` / `filament_feed right` (per-extruder `filament_detected`, `channel_state`
  ∈ `idle|preloading|loading|load_finish|unloading`, `channel_error`) — load state,
  not identity.
- **A second Snapmaker API exists on port 8100** (`/api/device_info`,
  `/device_control`, `/files/filament`, …) — the vendor app's orchestration layer.
  Confidence LOW / hardware-unvalidated (documented only from strings in the vendor
  app's compiled bundle:
  https://github.com/chestnutlabs/printer-protocol-orchard/blob/HEAD/protocols/snapmaker.md).
  **Ignore it for filament reads** — Moonraker on 7125 already has the data, and the
  bridge already reaches it.
- **Load/unload caveat (for the later controls build, not this probe):** the bridge's
  `LOAD_FILAMENT` / `UNLOAD_FILAMENT` macros are unverified on stock firmware. The
  U1's native load/unload is `AUTO_FEEDING`, and per-head metadata is set with
  `SET_PRINT_FILAMENT_CONFIG`. Any load/unload work must be re-verified against
  `AUTO_FEEDING`, not assumed from the macro names.

---

## 6. Probe plan — live U1 at http://10.0.0.231 (port 7125)

Run from 3d1PC (same LAN; it holds the bridge and the Action1 session). Read-only:
every step is a GET. Do not POST anything, do not start a print, do not load/unload.
Save every raw response to `D:\C3D-Tools\u1-filament-probe-2026-11-22\` and copy the
files off the PC before any bridge deploy (a deploy wipes the bridge log and
failed-slices folders; keep probe evidence the same way). Printer state at probe
time: idle, 4 PLA spools loaded — expected touchscreen truth: slot 1 blue, 2 black,
3 red, 4 white.

Auth: try unauthenticated first (LAN trusted clients). If a call 401s, repeat it with
the bridge's stored key/login (same auth `SnapmakerAdapter.AddAuthAsync` uses).

### Step 0 — enumerate everything (do this first; it settles what exists)

```powershell
curl.exe -s "http://10.0.0.231:7125/printer/objects/list" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\objects-list.json
```

**Found it if:** the JSON lists `print_task_config` and `filament_detect` among
`result.objects` (expect ~32 objects, also `filament_motion_sensor e0_filament` …
`e3_filament`, `filament_feed left`, `filament_feed right`, `extruder` …
`extruder3`, `toolchanger`, `fm175xx_reader`). **Not found if:** either name is
absent — then the verdict flips and the fallback (§7) applies. Record the full list
verbatim; it is the single most valuable artifact of the probe.

### Step 1 — `print_task_config` (the primary source)

```powershell
curl.exe -s "http://10.0.0.231:7125/printer/objects/query?print_task_config" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\print-task-config.json
```

**Found it if** `result.status.print_task_config` contains per-slot arrays, e.g.:

```json
{"result": {"status": {"print_task_config": {
  "filament_vendor": ["Snapmaker", "Snapmaker", "Snapmaker", "Snapmaker"],
  "filament_type": ["PLA", "PLA", "PLA", "PLA"],
  "filament_sub_type": ["Basic", "Basic", "Basic", "Basic"],
  "filament_color_rgba": ["<blue>", "<black>", "<red>", "FFFFFFFF"],
  "filament_exist": [true, true, true, true],
  "filament_official": [true, true, true, true] } } } }
```

Expected colors (to confirm against the photo, not to assume): slot 1 blue
(some blue hex, e.g. `2E86FFFF`), slot 2 black (near-black, e.g. `080A0DFF`),
slot 3 red (e.g. `FF0000FF`), slot 4 white (`FFFFFFFF` — and note §2: white and
empty share this string; `filament_type[3] == "PLA"` + `filament_exist[3] == true`
is what proves slot 4 is white PLA, not empty). Record the exact strings —
they are the calibration values the build will map to color names.
**Not found if:** the object is absent from `result.status` (Moonraker silently
omits unknown objects — no error) or the arrays are empty/absent.

### Step 2 — `filament_detect` (RFID cross-check)

```powershell
curl.exe -s "http://10.0.0.231:7125/printer/objects/query?filament_detect" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\filament-detect.json
```

**Found it if** `result.status.filament_detect.info` is an array of 4 entries with
`MAIN_TYPE: "PLA"` and `RGB_1`/`ALPHA`/`OFFICIAL` per channel, e.g.:

```json
{"result": {"status": {"filament_detect": {"info": [{
  "VENDOR": "Snapmaker", "MAIN_TYPE": "PLA", "SUB_TYPE": "Basic",
  "RGB_1": 3368652, "ALPHA": 255, "ARGB_COLOR": 2150852300,
  "OFFICIAL": true }] } } } }
```

Compare channel by channel with Step 1: same material, same color (RGB_1 as int vs
`filament_color_rgba` hex — `3368652` decimal = `0x3366CC`). A mismatch between the
two is itself a finding (record both; `print_task_config` wins for the gate).
**Not found if:** `info` is absent, or all entries are `"NONE"`/0 (RFID reader
disabled or no tags) — in that case Step 1 is the sole source and the probe still
succeeds.

### Step 3 — presence cross-check (runout sensors)

```powershell
curl.exe -s "http://10.0.0.231:7125/printer/objects/query?filament_motion_sensor%20e0_filament&filament_motion_sensor%20e1_filament&filament_motion_sensor%20e2_filament&filament_motion_sensor%20e3_filament" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\motion-sensors.json
```

**Found it if** each sensor reports `{"filament_detected": true, "enabled": true}`.
Presence only — confirms "loaded" independently of the color/type objects. If a
sensor reports `filament_detected: false` while `print_task_config` says the slot is
loaded, record the disagreement (sensor or config is stale).

### Step 4 — confirm the 4 toolheads (and correct the "single extruder" record)

```powershell
curl.exe -s "http://10.0.0.231:7125/printer/objects/query?extruder&extruder1&extruder2&extruder3" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\extruders.json
```

**Found it if** all four objects answer with `temperature`/`target`/`power` (idle,
expect ~28 °C on the active head, matching the touchscreen). This kills the
"single-toolhead U1" comment in the bridge for good and confirms tool N ↔ slot N.

### Step 5 — rule out Spoolman (expected 404)

```powershell
curl.exe -s "http://10.0.0.231:7125/server/spoolman/status" -o D:\C3D-Tools\u1-filament-probe-2026-11-22\spoolman-status.json
```

**Found it if:** 200 with `spoolman_connected` — then a Spoolman server exists and
is a second source (note its spool IDs). **Expected:** 404 / Moonraker "method not
found" — no `[spoolman]` configured, Spoolman is not an option on this printer.

### Step 6 — check the bridge's own filament probe log line

On 3d1PC, search the current bridge log for `[nozzle] Configfile … has a
filament-related section`. The bridge's configfile scan logs once if any section
name contains "filament".

**Found it if:** the line exists — record the section name; it may be a third
signal (e.g. a `[filament_switch_sensor …]` config section). **Expected:** no such
line (the probe was built to expect nothing) — which is consistent with the
configfile having no filament sections, not with "no filament data exists".

### Step 7 — repeat after a change (proves the values move)

After the owner next changes a slot's filament (or after the next print's tool
change), re-run Steps 1–2 and diff. A value that changes with the physical spool is
live data; a value that never changes is a stale default. This is the one probe
that cannot be done in a single session — schedule it with the next filament change.

**What NOT to probe:** `POST /printer/filament_detect/set` (write; extended
firmware only, 404 on stock — and a write could overwrite the slot's record);
port 8100 (unvalidated vendor API, not needed); anything that starts, pauses, or
loads filament.

---

## 7. Fallbacks (only if Steps 0–1 come back empty)

Ordered by likelihood. All are strictly worse than `print_task_config`.

1. **`filament_detect` alone** (Step 2) — if `print_task_config` is absent but
   `filament_detect` answers, the RFID data is still readable; manual-entry
   (non-RFID) spools would read `"NONE"` there, so the bridge would need the
   touchscreen-picked values from somewhere else (there is nowhere else).
2. **Presence + manual printer record** — `filament_motion_sensor e0–e3` proves
   *something* is loaded per slot; the dashboard's existing "confirm the loaded
   filament in the printer record" fallback supplies material/color by hand. This is
   today's behavior, just with presence confirmed instead of "Not reported".
3. **Spoolman** — only if Step 5 finds a configured server; otherwise requires
   installing a Spoolman server, adding `[spoolman]` to `moonraker.conf`, and a
   human keeping the active spool ID in sync with physical swaps. Manual, fragile,
   and unnecessary if Step 1 works.
4. **U1 web UI (Fluidd) on port 80** — the same Moonraker objects behind nginx;
   no new data, only a different door to the same room. Useful only if port 7125
   were blocked (it is not — the bridge uses it today).
5. **Port 8100 vendor API** — last resort, unvalidated, documented only from
   app-binary strings. Do not build on it without a hardware-validated capture.

---

## 8. What the bridge would need to change (for the build, not this doc)

- **Read:** add `print_task_config` and `filament_detect` to the status query
  (same `printer/objects/query` transport, same auth — no new dependency). A second
  query on the status tick, cached ~30–60 s, keeps the main status query small.
  Subscribe via `printer.objects.subscribe` is also available on the existing
  WebSocket, but a poll is simpler and matches the current status-tick pattern.
- **Parse (in `SnapmakerAdapter`, near `GetStatusAsync`):** per index 0–3
  (touchscreen slots 1–4): material = `filament_type[i]` (+ `filament_sub_type[i]`
  appended, e.g. "PLA Basic"); color = `filament_color_rgba[i]` → `#RRGGBB`
  (strip trailing alpha); vendor = `filament_vendor[i]`; presence =
  `filament_exist[i]`; official = `filament_official[i]`. Empty ⟺
  `filament_type[i] == "NONE"` or `filament_exist[i] == false` — never the color
  string. Unknown/unfamiliar shape → `Known = false`, honestly, never guessed.
  Cross-check `filament_detect.info[i]` (material/color/weight) and log a
  disagreement; `print_task_config` wins.
- **Report:** fill the existing `AmsState` shape (`Models.cs` lines 838+:
  `Known`, `Material`, `Color`, `Detail`, `Slots[]` with `Slot`/`Material`/`Color`
  per tray) — the wire shape already exists; the U1 path just never populated it.
  Vendor/official/SKU have no fields in `AmsSlot` today: either add them (a
  contract change — dashboard owns names, so CONTRACT.md + `check-contract.py`
  must cover it) or carry them in `Detail` text. Decide in the build design.
- **Color naming (open design decision):** the dashboard matches jobs by color
  NAME ("White", "Black"). The bridge reports hex. Someone must map hex → name:
  either the bridge maps via a nearest-named-color table, or the dashboard maps
  hex → name on receipt. The dashboard owns names (contract rule), so the mapping
  table belongs in the dashboard's contract, whichever side executes it. Do not
  let the bridge invent color names ad hoc.
- **Correct the record:** remove the header claim (lines 28–34), the hardcoded
  `Known = false` (lines 414–418), the "expects nothing found" probe comment
  (lines 438–443), and the "single-toolhead / single extruder" comments
  (lines 727–729, 863–868). Replace with the probed truth. Also re-verify
  `LOAD_FILAMENT` / `UNLOAD_FILAMENT` against the U1's native `AUTO_FEEDING`
  before any controls build relies on them.
- **Dashboard consequence (no bridge change):** once slots are reported, the mount
  job's AMS gate evaluates for real — U1 has PLA in all four slots, the mount
  needs PETG White, so the verdict becomes a genuine **mismatch** (hold with
  reason) instead of "Not reported". The mount still cannot print on the U1 as-is;
  the gate just finally knows why. The PLA ornament test print (owner's pending
  color pick) is the job that can actually use the U1's loaded filament.
- **Contract:** the bridge sends `ams.slots[]`; the dashboard maps to
  `ams_slots[]` → `ams_tray_verdict_for_job`. Any new field (vendor/official/SKU)
  needs a CONTRACT.md entry and a `check-contract.py` pass before the build ships,
  per the standing rule.

---

## 9. Sources

**Snapmaker official:**
- https://blog.snapmaker.com/blog/snapmaker-u1-firmware-now-on-github/ (2026-03-30 announcement; repo links)
- https://github.com/Snapmaker/u1-klipper (esp. `klippy/extras/print_task_config.py`, `klippy/extras/filament_detect.py`, `klippy/extras/fm175xx_reader.py`, `klippy/extras/filament_feed.py`)
- https://github.com/Snapmaker/u1-moonraker
- https://github.com/Snapmaker/u1-fluidd

**Design docs / field tables (community, read against the stock source above):**
- https://develop.snapmakeru1-extended-firmware.pages.dev/design/filament_detect (filament_detect field table; print_task_config mirror; example responses for both queries)
- https://github.com/prestonbrown/helixscreen/blob/HEAD/docs/devel/FILAMENT_BACKEND_SNAPMAKER_U1.md (4-toolhead parallel toolchanger topology; detection via `filament_detect` in objects/list; `print_task_config.filament_exist`, `extruder_map_table`)
- https://github.com/bespok3d/u1-base/blob/HEAD/tests_support/snapmaker_source/README.md (stock source files per firmware version 1.3.0.168–2.1.0.157)
- https://github.com/DVOpenLabs/snapmaker-studio/commit/e9ee2d521f4c30a0f0ba8c79e0fda7cdb2322731 (read-only `loaded_filaments()` via `GET /printer/objects/query?print_task_config`; shape varies by build)
- https://snapmakeru1-extended-firmware.pages.dev/afc-lite (AFC-Lite maps U1's 4 extruders to lanes from `print_task_config`)

**Independent integrations (stock-firmware reads):**
- https://github.com/kbaker827/ha-snapmaker-u1/blob/HEAD/README.md ("reads this from the printer (Klipper's `print_task_config` object), so it works on stock firmware with no setup"; T0–T3 filament sensors with color/vendor/material)
- https://moonraker-home-assistant.readthedocs.io/en/latest/entities/sensors.html ("E0 Filament Info to E3 Filament Info … Only available on Snapmaker U1. From Klipper (print_task_config)")
- https://github.com/spoolsense/spoolsense_scanner/issues/98 (U1 runs stock Klipper + Moonraker; RFID reader proprietary; Davo1624/snapmaker-u1 community Spoolman + NFC)
- https://forum.snapmaker.com/t/paxx12-firmware-two-integration-questions-spoolman-multi-extruder-tracking-t0-t31-fluidd-tool-panel/42276 (Paxx12, Spoolman multi-extruder tracking, T0–T3)

**Moonraker / Klipper official docs:**
- https://moonraker.readthedocs.io/en/latest/external_api/printer/ (objects list/query/subscribe)
- https://moonraker.readthedocs.io/en/latest/printer_objects/ (object field specs)
- https://moonraker.readthedocs.io/en/latest/external_api/integrations/ (Spoolman endpoints + proxy)
- https://moonraker.readthedocs.io/en/latest/external_api/database/ (database list/item)
- https://moonraker.readthedocs.io/en/latest/external_api/file_manager/ (file metadata filament fields)
- https://www.klipper3d.org/Status_Reference.html (filament sensors, extruder, gcode_macro, configfile)
- https://www.klipper3d.org/Config_Reference.html (§ [save_variables])
- https://github.com/Donkie/Spoolman
- https://github.com/Arksine/moonraker/pull/1054 (spool_id-only storage)

**Bridge code (VM, read-only):**
- `~/workspace/bridge-machine-update/src/C3DBridge/Printers/SnapmakerAdapter.cs` (header claim lines 28–34; `GetStatusAsync` lines 352–427, AMS hardcode lines 414–418; `QueryNozzleDiametersAsync` lines 448–504, probe comment 438–443, log line 479–482; thermals `objects/list` filter ~lines 540–563; `StartPrintAsync` "single-toolhead" comment lines 727–729; `LoadFilamentAsync` lines 863–868)
- `~/workspace/bridge-machine-update/src/C3DBridge/Models.cs` (`AmsState` line 838+, `AmsSlot` line 871+)
- `~/workspace/bridge-machine-update/CONTRACT.md` (§F.1 load/unload; §D.1 resume; Moonraker object names §482)

**Ground truth for the probe:** owner's touchscreen photo, Nov 22 19:44 EST — 4 PLA
slots: 1 blue, 2 black, 3 red, 4 white; nozzle 0.4, 28 °C; bed 26 °C; chamber 31 °C.
