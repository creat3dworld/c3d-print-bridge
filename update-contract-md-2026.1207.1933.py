#!/usr/bin/env python3
"""Insert the Bridge V2b (2026.1207.1933-telemetry-setup-tray) prose
into CONTRACT.md. Same text in BOTH copies (dashboard canonical +
bridge repo copy). Idempotent: skips a file that already has the F.37
heading. The F.37–F.46 block goes after F.36 (before the second F.16,
'Firmware push', which is where the F.18–F.36 block already sits)."""
import sys

VERSION = "2026.1207.1933-telemetry-setup-tray"

F_BLOCK = """
### F.37 First-layer result (2026.1207.1933-telemetry-setup-tray — bridge; dashboard handler is follow-up work)

The bridge reports the printer's first-layer inspection result per job, once, at the terminal state (finished or failed).

- **Evidence first.** The Bambu MQTT `print` object carries NO first-layer *result* field. First-layer inspection is a detector setting (`first_layer_inspector` in the xcam config, `layer_inspect: true` in the project_file send command); support is indicated only by the `has_lidar` capability. The outcome surfaces only as the HMS info code `0C00-0300-0003-000B` (\"Inspecting first layer (lidar scan around layer 2)\"). So the report is honest about what was observed, never a guessed pass/fail: capability + whether inspection was enabled at send + whether the inspection code was seen (and when) + `first_layer_result` = `not_reported` (always, today).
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

A tray-guided flow (tray menu → \"Guided setup…\"), step by step in plain words: pairing → adding printers → one test step → done. A step that cannot complete says why, in plain words, and stops instead of guessing.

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

- **Menu.** \"Pause current print\", \"Resume current print\", \"Cancel current print…\" sit under Open Dashboard in the tray menu. Each is enabled per the live print state (pause when a print is printing, resume when one is paused, cancel when one is printing or paused) — disabled, never hidden, so the owner can see they exist. With several prints running at once (batch mode), a small picker lists them (printer — file) and the owner chooses; with none in the right state, a plain-words box says so instead of acting on the wrong print.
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

- **Rule.** Warns when a tricky material is in the file AND the file commands a chamber temperature (first `M141 S` in the G-code, now parsed as `GcodeDeclaration.ChamberTemp`) AND the live chamber temperature is known AND below that target. Every other case returns no warning with the reason naming which piece was missing (no ABS/ASA in the file; no M141 in the file; no live chamber reading; warm enough). \"Tricky\" is ABS or ASA by normalized token, including filled variants (ABS-GF, ASA-CF) and vendor-prefixed labels (\"Bambu ABS\").
- **Report — POST /wp-json/c3d-shipping/v1/farm/chamber-warning (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `material`, `live_chamber_temp`, `file_chamber_temp`, `reason`. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/chamber-warning` handler and the warning display.
"""

CAPABILITIES_SENTENCE = ("`first_layer_report`, `job_photo`, `temperature_watch`, `wifi_signal`, `printer_storage`, "
    + "`tray_quick_actions`, `maintenance_hours`, `timelapse`, `chamber_check`, and `guided_setup` join the list in bridge "
    + VERSION + " (the dashboard reads them first for the first-layer / photo / temperature / Wi-Fi / storage / tray / maintenance / timelapse / chamber / setup features, same as drying; the dashboard does not consume them yet). ")

for path in sys.argv[1:]:
    text = open(path).read()
    if "### F.37 First-layer result" in text:
        print("already has F.37:", path)
        continue
    anchor = "### F.16 Firmware push — U1-on-Paxx"
    i = text.index(anchor)
    text = text[:i] + F_BLOCK.strip() + "\n\n" + text[i:]
    cap_anchor = "`power` is deliberately never listed"
    j = text.index(cap_anchor)
    text = text[:j] + CAPABILITIES_SENTENCE + text[j:]
    open(path, "w").write(text)
    print("updated", path)
