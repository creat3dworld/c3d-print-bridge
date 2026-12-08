#!/usr/bin/env python3
"""Insert the Bridge V2a (2026.1207.1905-offline-queue-spool-batch) prose
into CONTRACT.md. Same text in BOTH copies (dashboard canonical +
bridge repo copy). Idempotent: skips a file that already has the F.27
heading. The F.27–F.36 block goes after F.26 (before the second F.16,
'Firmware push', which is where the F.18–F.26 block already sits)."""
import sys

VERSION = "2026.1207.1905-offline-queue-spool-batch"

F_BLOCK = """
### F.27 Offline-first queue (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard follow-ups are listed at the end of each item)

When the dashboard/site is unreachable, the bridge keeps working from its local queue instead of stopping. The store is `offline-queue.json` next to `bridge-config.json`: the last fetched farm jobs (verbatim payloads, replaced on every successful poll — a job the dashboard no longer serves drops out, so a cancelled job never lingers for a later offline dispatch) plus an outbox of undelivered results.

- **Grace + freshness.** The bridge waits 60 seconds after the poll first fails before dispatching locally (a blip never triggers it). Only stored jobs under 24 hours old with dispatch `start` are dispatched, never a job this bridge already started or tracks. Stored jobs older than 7 days are pruned. The residual risk — the dashboard may have cancelled a job during the outage — is bounded by the grace + freshness and every local dispatch is logged as one.
- **Outbox.** Only job/control/alert reports enter the outbox (heartbeats and status pushes are live-only; re-sending a stale one would lie). An entry is queued only on a transport failure (status 0) or a 5xx; a 4xx is a refusal and is never queued. The outbox flushes oldest-first when the site returns (a 2xx drops the entry, a 4xx drops it as refused, a transport failure counts an attempt and drops the entry after 10 attempts). A job-report dedupes on the dashboard by job id + status exactly as a live report does.
- **Dashboard follow-up:** serve `ship_by` + `batch_mode` + `spool_remaining_g` on farm/jobs (needed by §F.28/§F.31/§F.33); the outbox flush needs no dashboard change.

### F.28 Spool tracking (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard display is follow-up work)

The bridge tracks remaining filament per spool from actual usage, keyed `serial:slot` in `spool-state.json` next to `bridge-config.json`.

- **Starting amount is never invented.** It comes only from the operator-entered `spool_start_grams` in `bridge-config.json` (key `serial:slot`, grams) or a future dashboard-served figure. A spool with no recorded starting amount stays UNKNOWN — its remaining is null, never 0 — and an unknown spool never blocks a start (the pre-start check logs it and proceeds).
- **Pre-start check.** Before a job sends, the job's file total (the slicer's grams for a plain G-code file, the plate totals for a Bambu plate) is checked against every feeding tray's recorded remaining. A known spool that cannot finish the job holds it (`spool_short`) with the spool and the shortfall named (e.g. \"Spool tray 1 (PLA Red) has 40 g left but this print needs 150 g — short by 110 g\").
- **Deduct + swap.** At a terminal report (finished, or a confirmed failed print — an unconfirmed start used no filament), the used grams are deducted from the feeding spool — measured grams on the U1, the slicer's file total on Bambu — but only when exactly one tray fed the job; a multi-filament job's per-tray split is not tracked, so its deduct is skipped and logged rather than guessed across trays. A deduct never goes below zero. A tray whose RFID tag UID changes (or whose material/colour changes on an untagged tray) is a DIFFERENT spool: its remaining resets to unknown — the old spool's grams never carry over.
- **Wire.** Per AMS slot in the status push: `remaining_g` (null = unknown) + `remaining_known` (false exactly when `remaining_g` is null). Sent; the dashboard does not read them yet.
- **Dashboard follow-up:** show remaining grams per tray; serve `spool_remaining_g` per tray on farm/jobs (or a spool-starting-grams editor) so the bridge need not rely on the local config alone.

### F.29 Runout mid-print switch (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

When a confirmed print pauses and its source tray no longer reports filament, the bridge decides once per pause episode: resume on a genuine same material + colour tray (preferably another AMS unit — the auto-remap rule: `Safety.MaterialsMatch` + shade-insensitive colour match), or hold with the plain reason when no tray matches. A failed resume is retried at most 3 times per episode, then the bridge stops deciding until the state changes. Any other pause (an operator pause, a tray that still reports filament, a print that never confirmed started) is left alone — the switch itself is the printer's own AMS backup behaviour; the bridge's job is the decision + the resume call.

- **Report — POST /wp-json/c3d-shipping/v1/farm/runout-switch (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `action` (`resume` | `hold`), `from_slot` (the empty tray), `to_slot` (the resumption tray, `\"\"` on hold), `reason`. A hold also goes out as a job-report `held` with the same reason. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** the `farm/runout-switch` handler (record the switch on the job) and the held-job display.

### F.30 Wear leveling + print hours (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard display is follow-up work)

The bridge accumulates printing time per printer in `print-hours.json` next to `bridge-config.json` (one status tick at a time; a gap over 10 minutes credits nothing — the bridge was not observing, so the time is never invented). A finished job bumps the printer's job count. The hours feed two features: wear leveling (this item) and maintenance hours (§F.44, V2b).

- **Wear leveling.** When several printers can take a job (batch mode §F.33, copy failover §F.34), the bridge prefers the eligible printer with the fewest print hours; ties break by printer name. The preference is named in the log/reason (\"'U1' has the fewest print hours (5 h) of 3 eligible printers\").
- **Wire.** Per printer in the status push: `print_hours` (hours, 0 when unknown) + `print_hours_basis` (`accumulated` = the bridge's own tick accumulation; `printer_total` = a printer-reported lifetime figure, V2b). Sent; the dashboard does not read them yet.
- **Dashboard follow-up:** show print hours per printer; the maintenance-due display (§F.44, V2b) reads these hours.

### F.31 Ship-by warning (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

When a queued job cannot finish by its ship-by date given the current queue and printer state, the bridge reports the warning with the job, the ship-by date, and the earliest it could finish — once per job per day, a warning only, never a hold or a reorder.

- **Computation.** Earliest finish = the live `remaining_seconds` of the job printing on that printer right now + the cached-plate estimates of the queued jobs ahead of it on the same printer (in dashboard order) + its own estimate. Every estimate comes from the plate cache (§F.32: a cached plate for the same library file + model + plate) — a job with no cached estimate, or with a job ahead of it that has none, is `cannot_compute`: logged with the missing estimate named, never reported with a guessed finish time. A bare ship-by date means end of that day UTC; a timestamp is taken as given; unix seconds also parse.
- **Report — POST /wp-json/c3d-shipping/v1/farm/ship-by-warning (PROPOSED, dashboard handler does not exist yet).** Fields: `job_id`, `printer`, `ship_by` (the served value verbatim), `ship_by_unix`, `earliest_finish_unix`, `queue_ahead_minutes`, `reason`. Only `at_risk` verdicts are reported. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** serve `ship_by` on farm/jobs (the bridge reads it from the job's extension data today — it is not a contract `bridge_reads` field until the dashboard serves it); the `farm/ship-by-warning` handler and the at-risk display.

### F.32 Parallel slicing + plate cache (2026.1207.1905-offline-queue-spool-batch — bridge; no dashboard change)

- **Parallel slicing (bounded: 2).** At most TWO slices run at once across both front-ends (the poller + the slice service share `SliceEngine.Gate`, widened from 1 to 2). The poll loop checks every slice in flight, then starts more while under the bound — slicing never blocks the poll loop. Each slicer process runs at BelowNormal priority on Windows, so two concurrent slices never starve a running print.
- **Plate cache (reprint without re-slicing).** The last sliced plates are kept under the temp dir (`plate-cache/`, manifest `plate-cache.json`): at most 8 plates, at most 500 MiB total, LRU eviction oldest-first, never a plate for a live or queued job. The fingerprint covers the input file (SHA-256), the target model + plate, the preset FILES (file name + content hash, so an edited preset never serves a stale plate), the quantity, the effective tool, the arrange offset, and the support fields. A lookup verifies the cached file still exists at the recorded byte size — a mismatch deletes the stale entry and re-slices. A cache hit claims the slice job first (same rule as a fresh slice: a 4xx refusal means another bridge owns it), then reports the cached plate as done with \"(reused cached plate; no re-slice)\" in the reason. The cache also records each plate's slicer totals (estimated minutes + grams) for the §F.31 ship-by estimates.
- **Dashboard follow-up:** none — the cache is entirely bridge-local. (A slice job re-served after a failed report still re-slices when no cache entry exists; that is the pre-existing behaviour.)

### F.33 Batch mode (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

One file printed as many copies spread across every free eligible printer at once; the matching rules are unchanged (same printer model the file was sliced for, idle, and an AMS tray matching the job's material + colour by the send-time remap rule).

- **Plan.** The parent job is copy 1 on its named printer and proceeds down the normal path; the extra copies are planned one per other eligible printer, least-used first (§F.30), with 1-based copy indices across the whole batch. Copies past the eligible printers stay unplaced — they wait for a printer to free up, never double-booked. The plan persists in `batch-state.json`, so a re-served start dispatch never re-plans the same batch.
- **Report — POST /wp-json/c3d-shipping/v1/farm/batch-plan (PROPOSED, dashboard handler does not exist yet).** Fields: `parent_job_id`, `copies` (array of `{copy_index, printer, printer_ip}`). The dashboard answers `{ ok, children: [{ copy_index, job_id }] }`; a 404 or any failure means the dashboard has no handler yet and the bridge falls back to a single multi-copy plate (the attempt is not retried every poll). Child copies arrive later as their own farm jobs (`copy_of` = parent job id, `copy_index` set) and start through the normal dispatch path. No SEND_CHECKS entry until the dashboard handler exists.
- **Dashboard follow-up:** serve `batch_mode` on farm/jobs (the bridge reads it from the job's extension data today — it is not a contract `bridge_reads` field until the dashboard serves it); the `farm/batch-plan` handler (create the child jobs) and the batch display.

### F.34 Failover for copies (2026.1207.1905-offline-queue-spool-batch — bridge; dashboard handler is follow-up work)

If a printer dies mid-batch, the copies it didn't finish move to another eligible printer on their own; the job record says which copies moved where.

- **Rule.** When a batch copy (or parent) is reported `interrupted` (printer silent 10 minutes mid-print), the unfinished copies on that printer move to other eligible printers — one printer per copy, least-used first (§F.30). A finished copy is never moved or duplicated. A copy with no eligible replacement stays interrupted and the dashboard re-queues it when a printer frees up. The move is recorded in the plan store (the copy's printer becomes its new printer) and named in the interrupted reason (\"copy 2 moved to 'X2D'\").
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
"""

CAPABILITIES_SENTENCE = ("`offline_queue`, `spool_tracking`, `batch_mode`, and `parallel_slice` join the list in bridge "
    + VERSION + " (the dashboard reads them first for the offline-queue / spool / batch / parallel-slice features, same as drying; the dashboard does not consume them yet). ")

for path in sys.argv[1:]:
    text = open(path).read()
    if "### F.27 Offline-first queue" in text:
        print("already has F.27:", path)
        continue
    anchor = "### F.16 Firmware push — U1-on-Paxx"
    i = text.index(anchor)
    text = text[:i] + F_BLOCK.strip() + "\n\n" + text[i:]
    cap_anchor = "`power` is deliberately never listed"
    j = text.index(cap_anchor)
    text = text[:j] + CAPABILITIES_SENTENCE + text[j:]
    open(path, "w").write(text)
    print("updated", path)
