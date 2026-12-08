#!/usr/bin/env python3
"""Add the Bridge V2a (2026.1207.1905-offline-queue-spool-batch) names to CONTRACT.json.
Run against BOTH copies (dashboard canonical in build/ and the bridge
repo copy) — each keeps its own pre-existing content and gains the same
new names. Idempotent: re-running adds nothing twice.

V2a = the queue/spool/scheduling core: offline-first queue (§F.27),
spool tracking (§F.28), runout switch (§F.29), wear leveling / print
hours (§F.30), ship-by warning (§F.31), parallel slicing + plate cache
(§F.32), batch mode (§F.33), copy failover (§F.34), disk watch (§F.35),
targeted recovery (§F.36)."""
import json, sys

VERSION = "2026.1207.1905-offline-queue-spool-batch"
STATUS = "POST /wp-json/c3d-shipping/v1/bridge/status"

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
        "disk_free_bytes", "disk_total_bytes", "disk_state")
    add(st.setdefault("printer_fields_sent", []),
        "print_hours", "print_hours_basis")
    add(st.setdefault("ams_slot_fields", []),
        "remaining_g", "remaining_known")
    add(st.setdefault("sent_but_ignored", []),
        "disk_free_bytes", "disk_total_bytes", "disk_state",
        "print_hours", "print_hours_basis",
        "remaining_g", "remaining_known")
    # Idempotent notes: append only when this version's paragraph
    # is not already there (a bare += duplicates on every run).
    if VERSION not in st.get("notes", ""):
        st["notes"] = (st.get("notes", "") +
        f" {VERSION} (bridge, §F.27–§F.36): top-level disk_free_bytes / disk_total_bytes / disk_state (the drive the bridge works on, read every 5 min; 'ok' | 'warn' | 'critical' | 'unknown'; sent but not read until the dashboard build that renders it). Per-printer: print_hours (accumulated printing hours from the bridge's print-hours.json — tick accumulation, a gap over 10 min credits nothing, never invented; U1 lifetime figures replace the accumulation when the dashboard serves them, V2b) + print_hours_basis ('accumulated' | 'printer_total'). Per AMS slot: remaining_g (remaining filament in grams, null = unknown — no starting amount was ever recorded; unknown is never 0) + remaining_known (false exactly when remaining_g is null). New status capabilities: offline_queue, spool_tracking, batch_mode, parallel_slice (see §D.1).")

    eps["POST /wp-json/c3d-shipping/v1/farm/ship-by-warning"] = {
        "bridge_sends": ["job_id", "printer", "ship_by", "ship_by_unix",
                         "earliest_finish_unix", "queue_ahead_minutes", "reason"],
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.31). A queued job that cannot finish by its ship-by date, reported once per job per day — a warning only, never a hold or a reorder. ship_by is the served value verbatim; ship_by_unix is its UTC epoch (a bare date means end of that day); earliest_finish_unix is the earliest the job could finish given the live remaining seconds of the printing job plus the cached-plate estimates of the queued jobs ahead of it on the same printer; queue_ahead_minutes is that queued work in minutes. The bridge reports only at_risk verdicts (a job whose estimate cannot be computed honestly is logged as cannot_compute and never reported with a guessed finish). No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/runout-switch"] = {
        "bridge_sends": ["job_id", "printer", "action", "from_slot", "to_slot", "reason"],
        "values": {
            "action": ["resume", "hold"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.29). A mid-print filament runout and what the bridge did: 'resume' (a genuine same material + colour match on another tray, preferably another AMS unit — the print resumed on to_slot) or 'hold' (no match — the print stays paused, from_slot names the empty tray). One decision per pause episode; a failed resume is retried at most 3 times. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/batch-plan"] = {
        "bridge_sends": ["parent_job_id", "copies"],
        "copies_fields": ["copy_index", "printer", "printer_ip"],
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.33). The bridge asks the dashboard to create the child jobs for a batch plan (one copy per eligible printer, least-used first; the parent job itself is copy 1 on its named printer). The dashboard answers {{ ok, children: [{{ copy_index, job_id }}] }}; a 404 or any failure means the dashboard has no handler yet and the bridge falls back to a single multi-copy plate. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/batch-failover"] = {
        "bridge_sends": ["parent_job_id", "copy_index", "job_id",
                         "from_printer", "to_printer", "reason"],
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.34). An unfinished batch copy moved from a dead printer to a replacement (one eligible printer per copy, least-used first). A finished copy is never moved or duplicated; a copy with no eligible replacement stays interrupted and the dashboard re-queues it when a printer frees up. The copy's own 'interrupted' job-report carries the same move, so the record exists even before this endpoint exists. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }
    eps["POST /wp-json/c3d-shipping/v1/farm/disk-watch"] = {
        "bridge_sends": ["drive", "total_bytes", "free_bytes", "state", "reason", "cleaned_files"],
        "values": {
            "state": ["ok", "warn", "critical", "unknown"],
        },
        "dashboard_reads": [],
        "notes": f"PROPOSED for the dashboard (bridge {VERSION}, contract §F.35). The shop PC drive state and what the auto-clean deleted. Warn below 5 GiB free or below 10% of total; critical (auto-clean) below 2 GiB free, targeting 5 GiB free again; at most one auto-clean per 10 min; the clean deletes old sliced plates/temp files oldest-first, never the plate cache (it manages itself), never a file for a live or queued job, never anything written in the last 10 minutes. A warn is reported at most every 30 min; a critical state or a clean is reported at once. The same state also rides every status push (disk_free_bytes / disk_total_bytes / disk_state), so the dashboard sees it even before this endpoint exists. No SEND_CHECKS entry yet: the dashboard handler does not exist.",
    }

    json.dump(c, open(path, "w"), indent=1, ensure_ascii=False)
    open(path, "a").write("\n")
    print("updated", path)

for p in sys.argv[1:]:
    update(p)
