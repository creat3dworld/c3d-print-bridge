#!/usr/bin/env python3
"""Add the Bridge V2b (2026.1207.1933-telemetry-setup-tray) names to CONTRACT.json.
Run against BOTH copies (dashboard canonical in build/ and the bridge
repo copy) — each keeps its own pre-existing content and gains the same
new names. Idempotent: re-running adds nothing twice.

V2b = the telemetry/setup/tray batch: first-layer result (§F.37),
photo per print (§F.38), guided first-run setup (§F.39), printer
storage cleanup (§F.40), temperature watch (§F.41), Wi-Fi signal
(§F.42), tray quick actions (§F.43), maintenance hours (§F.44),
timelapse per print (§F.45), chamber check (§F.46)."""
import json, sys

VERSION = "2026.1207.1933-telemetry-setup-tray"
STATUS = "POST /wp-json/c3d-shipping/v1/bridge/status"
JOB_REPORT = "POST /wp-json/c3d-shipping/v1/farm/job-report"

def add(lst, *items):
    for it in items:
        if it not in lst:
            lst.append(it)
    lst.sort()

def update(path):
    c = json.load(open(path))
    eps = c["endpoints"]

    st = eps[STATUS]
    add(st.setdefault("bridge_sends", []),
        "storage_free_bytes", "storage_total_bytes", "storage_state",
        "wifi_signal_dbm", "wifi_signal_observed_unix", "first_layer_lidar")
    add(st.setdefault("printer_fields_sent", []),
        "storage_free_bytes", "storage_total_bytes", "storage_state",
        "wifi_signal_dbm", "wifi_signal_observed_unix", "first_layer_lidar")
    add(st.setdefault("sent_but_ignored", []),
        "storage_free_bytes", "storage_total_bytes", "storage_state",
        "wifi_signal_dbm", "wifi_signal_observed_unix", "first_layer_lidar")
    # Idempotent notes: append only when this version's paragraph
    # is not already there (a bare += duplicates on every run).
    if VERSION not in st.get("notes", ""):
        st["notes"] = (st.get("notes", "") +
        f" {VERSION} (bridge, §F.37–§F.46): per-printer storage_free_bytes / storage_total_bytes / storage_state (the printer's own internal storage — Bambu `print.storage.{{free,total}}` when the firmware reports it, U1 Moonraker `disk_usage.{{total,used,free}}`; 'ok' | 'warn' | 'critical' | 'unknown', unknown when the printer reports no figure, never a guessed total; warn below 10% free or 500 MiB, critical below 5% or 200 MiB) + wifi_signal_dbm (Bambu SSDP DevSignal dBm, last heard within 24 h; null when never heard or stale; the U1 reports no Wi-Fi signal, so null) + wifi_signal_observed_unix (UTC epoch of that observation) + first_layer_lidar (true on lidar models — X2D/X1C — false on camera-only models — P2S/P1S/P1P/A1 — null when the model is unknown, never guessed). Sent but not read until the dashboard build that renders them. New status capabilities: first_layer_report, job_photo, temperature_watch, wifi_signal, printer_storage, tray_quick_actions, maintenance_hours, timelapse, chamber_check, guided_setup (see §D.1).")

    jr = eps[JOB_REPORT]
    add(jr.setdefault("values", {}).setdefault("status", []), "cancelled")
    if VERSION not in jr.get("notes", ""):
        jr["notes"] = (jr.get("notes", "") +
        f" {VERSION} (bridge, §F.43): values.status gains 'cancelled' — a tray-cancelled print (the operator cancelled it from the tray menu with a confirm step; the record is kept, marked cancelled with the reason, never deleted). The tray cancel is a distinct path from the dashboard stop dispatch, which reports 'finished'.")

    eps["POST /wp-json/c3d-shipping/v1/farm/first-layer"] = {
        "bridge_sends": ["job_id", "printer", "has_lidar", "layer_inspect_enabled",
                         "inspection_observed", "inspection_observed_unix", "first_layer_result"],
        "values": {
            "first_layer_result": ["not_reported"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.37). The printer's first-layer inspection result for a finished or failed job, reported once at the terminal state. has_lidar is the model-derived capability (true X2D/X1C, false P2S/P1S/P1P/A1, null unknown); layer_inspect_enabled is whether inspection was turned on at send (1 only on lidar models — the P2S never gets it); inspection_observed is whether the inspection HMS code (0C00-0300-0003-000B, 'Inspecting first layer') was seen during the print, with its UTC epoch. first_layer_result is always 'not_reported' today — the printer's MQTT push carries NO pass/fail result field, so the bridge reports the observation honestly instead of inventing a result. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/job-photo"] = {
        "bridge_sends": ["job_id", "job_status", "printer", "photo_status", "photo_base64", "captured_unix"],
        "values": {
            "photo_status": ["attached", "no_camera", "failed"],
            "job_status": ["finished", "failed"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.38). A camera snapshot for a finished or failed print, one attempt at the terminal state, reusing the adapter's snapshot path. photo_status 'attached' carries the JPEG as photo_base64 (null otherwise); 'no_camera' means the printer has no camera feed configured (no attempt was made); 'failed' means a camera exists but the snapshot call returned nothing. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/temperature-alert"] = {
        "bridge_sends": ["job_id", "printer", "channels", "live_temps", "target_temps",
                         "bands_c", "sustained_seconds", "action"],
        "values": {
            "action": ["paused", "pause_failed"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.41). A nozzle/bed/chamber temperature outside its safe band while printing: the band is the live target ±15% with a ±10 °C floor (from the printer's own live target temps, never a hardcoded profile), a channel arms only once observed in band during this print, and a breach must hold 120 s before the pause fires (once per breach episode). action 'paused' means the bridge paused the print; 'pause_failed' means the pause did not land and the print is still running hot — the dashboard must surface that. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/chamber-warning"] = {
        "bridge_sends": ["job_id", "printer", "material", "live_chamber_temp", "file_chamber_temp", "reason"],
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.46). A warn-only chamber check before starting an ABS/ASA print: warns when the live chamber temperature is below the chamber target the sliced file commands (first M141 S in the G-code). Warns only — never blocks a print. No M141 in the file, or no live chamber reading, means no warning (the reason names the missing piece). No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/maintenance"] = {
        "bridge_sends": ["printer", "print_hours", "print_hours_basis", "due_items", "intervals_source", "note"],
        "values": {
            "intervals_source": ["none_dashboard_decides"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.44). The per-printer maintenance report, sent at most once a day per printer. print_hours is the bridge's accumulated hours (§F.30; U1 lifetime figures from Moonraker /server/history/totals when available, basis 'printer_total'). due_items is EMPTY today — no printer-reported maintenance interval exists in any payload the bridge has read, so the bridge reports hours and the dashboard decides due-ness; intervals_source 'none_dashboard_decides' says exactly that. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/job-media"] = {
        "bridge_sends": ["job_id", "printer", "media_kind", "status", "file_name", "file_size_bytes", "sha256", "media_base64"],
        "values": {
            "media_kind": ["timelapse"],
            "status": ["attached", "not_produced", "too_large", "failed"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.45). The printer's own timelapse for a finished print (Bambu only — a U1 has no timelapse source and reports 'not_produced'). The candidate is the largest /timelapse/ file not already attached to an earlier job (the filename scheme is not established from any source the bridge has read, so the match is by elimination and the filename travels with the report). 'attached' carries the file as media_base64 when it is 25 MiB or under; 'too_large' is metadata-only (file_name, file_size_bytes, sha256) for a bigger file; 'failed' means the download failed. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/printer-storage"] = {
        "bridge_sends": ["printer", "free_bytes", "total_bytes", "state", "pruned_files", "freed_bytes"],
        "values": {
            "state": ["ok", "warn", "critical", "unknown"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.40). A printer's internal storage state and what a critical-state prune deleted. Warn below 10% free or 500 MiB; critical below 5% or 200 MiB. Pruning runs only on 'critical', at most once an hour per printer: old plates oldest-first, never the currently printing file, newest 5 timelapses always kept, stopping when free reaches 10% of total. A warn/critical state is reported at most once an hour per printer. The same state also rides every status push (storage_free_bytes / storage_total_bytes / storage_state), so the dashboard sees it even before this endpoint exists. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }

    json.dump(c, open(path, "w"), indent=1, ensure_ascii=False)
    open(path, "a").write("\n")
    print("updated", path)

for p in sys.argv[1:]:
    update(p)
