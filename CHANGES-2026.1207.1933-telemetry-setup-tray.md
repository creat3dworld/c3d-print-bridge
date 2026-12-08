# Bridge 2026.1207.1933-telemetry-setup-tray (V2b)

## Request

Marlena, Dec 7, 2026, 18:39 EST: "Finish all the stuff we talked about."
Build Bridge V2 — the designed-but-not-coded second batch from the V1
report (`CHANGES-2026.1207.1648-farm-discovery-offline.md`). V2a
(`2026.1207.1905-offline-queue-spool-batch`, commit `6df928e`) shipped
the queue/spool/scheduling core first; this is V2b, the
telemetry/setup/tray batch: first-layer result (§F.37), photo per
print (§F.38), guided first-run setup (§F.39), printer storage cleanup
(§F.40), temperature watch (§F.41), Wi-Fi signal (§F.42), tray quick
actions (§F.43), maintenance hours (§F.44), timelapse per print
(§F.45), chamber check (§F.46). Cloud fallback is NOT in this build —
blocked pending the Bambu credential decision (see "Blocked" below).
V3 leftovers stay for later; no scope expansion.

## What landed

### §F.37 First-layer result

The bridge reports the printer's first-layer inspection result per job,
once, at the terminal state (finished or failed).

- **Evidence first.** The Bambu MQTT `print` object carries NO
  first-layer *result* field. First-layer inspection is a detector
  setting (`first_layer_inspector` in the xcam config,
  `layer_inspect: true` in the project_file send command); support is
  indicated only by the `has_lidar` capability. The outcome surfaces
  only as the HMS info code `0C00-0300-0003-000B` ("Inspecting first
  layer (lidar scan around layer 2)"). So the report is honest about
  what was observed, never a guessed pass/fail: capability + whether
  inspection was enabled at send + whether the inspection code was
  seen (and when) + `first_layer_result` = `not_reported` (always,
  today).
- **Capability by model.** Lidar on the X1 class (X2D, X1C: true); the
  P1 class (P2S, P1S, P1P) and A1 have a toolhead camera, not lidar
  (false); anything else is null (unknown, never guessed).
- **Send flags — the behaviour change in this build.**
  `BambuAdapter.StartPrintAsync` sent `timelapse = 0` and
  `layer_inspect = 0` before this build, so no bridge-started print
  ever produced a timelapse or a first-layer inspection. Now:
  `timelapse` is 1 on every Bambu send (all shop Bambus have cameras;
  the file lands on the SD card under `/timelapse/`, fetched at
  finish, §F.45). `layer_inspect` is 1 ONLY on lidar models (X2D —
  Bambu Studio's own default there) and stays 0 on the P2S (a
  camera-only printer — inspection needs lidar, and sending the flag
  there would be guessing what the firmware does with it). The flags
  are recorded per job (`LastSendTimelapseEnabled` /
  `LastSendLayerInspectEnabled`, carried on `FarmActive`), so the
  reports say what was enabled at send.
- **Report — POST /wp-json/c3d-shipping/v1/farm/first-layer
  (PROPOSED).** Fields: `job_id`, `printer`, `has_lidar`,
  `layer_inspect_enabled`, `inspection_observed`,
  `inspection_observed_unix`, `first_layer_result` (`not_reported`).

### §F.38 Photo per print

A camera snapshot is attached to every finished and failed print
record — one attempt at the terminal state, reusing the adapter's
existing snapshot path (`TryGetSnapshotAsync`). Status is honest:
`attached` (JPEG as base64), `no_camera` (no camera feed configured —
no attempt was made, and the record says so instead of faking one),
`failed` (a camera exists but the snapshot call returned nothing). A
failed print still gets its photo attempt. Report — POST
/wp-json/c3d-shipping/v1/farm/job-photo (PROPOSED). Fields: `job_id`,
`job_status` (`finished` | `failed`), `printer`, `photo_status`,
`photo_base64` (null unless attached), `captured_unix`.

### §F.39 Guided first-run setup

Tray menu → "Guided setup…" opens a wizard, step by step in plain
words: pairing → adding printers → one test step → done. A step that
cannot complete says why, in plain words, and stops instead of
guessing.

- **Pairing.** The dashboard URL is REQUIRED and must be an http(s)
  URL — prefilled from `bridge-setup.json` next to the exe when it is
  still present (it is consumed on first start, so usually already
  gone), else from the saved config, else typed by the owner; never
  assumed. The pairing code comes from the dashboard (single-use,
  30-minute expiry); the machine name slugifies (blank defaults to
  `bridge`). The exchange is the existing `RunPairingSetupAsync`; the
  bind-PIN prompt (6-digit, rotating every 90 seconds) is routed to a
  small dialog instead of the console, which does not exist in tray
  mode — a fresh PIN is asked for on every retry, exactly like the
  console flow.
- **Adding printers.** A network scan (`ScanNowAsync`, throttled 2
  min) lists what it found (name — IP (serial)); the owner picks the
  printer to test with, and Next adds the found printers to
  `bridge-config.json` (skipping ones already there, by serial or IP).
  A scanned Bambu printer still needs its LAN access code typed in
  Configure before it can connect — the scan cannot learn it, and the
  wizard never invents one; the step says so on the screen.
- **Test step.** Checks each configured printer answers on the
  network and is ready (a live status read, 30 s budget). It does NOT
  print a test file: the bridge ships no built-in test model, and
  inventing one would be guessing. The first real print is sent from
  the dashboard, which is the normal flow — the step says so. A
  printer that does not answer stops the step with the plain reason
  (on? same Wi-Fi?).

### §F.40 Printer storage cleanup

The bridge warns before a printer's internal storage fills up, and
prunes old plates when nearly full.

- **Evidence first.** Newer Bambu firmwares (H2D, X1C) report a
  `storage: {free, total}` block in the `print` push_status, plus
  `sdcard` and the `home_flag` HAS_SDCARD_NORMAL bit; P1S/A1 with no
  SD card do not report it. The U1 reports it through Moonraker `GET
  /server/files/directory?path=gcodes&extended=false` →
  `result.disk_usage.{total, used, free}`. When a printer reports no
  figure, the state is `unknown` — never a guessed total.
- **Thresholds (recorded).** Warn below 10% free OR below 500 MiB.
  Critical below 5% free OR below 200 MiB.
- **Prune (critical only, at most once an hour per printer).** Old
  plates oldest-first by modified time (files with no known age prune
  last), never the currently printing file, newest 5 timelapses always
  kept, stopping when free reaches 10% of total. The file list comes
  from FTPS `/cache` + `/timelapse` on Bambu and the Moonraker file
  list on the U1; a delete that fails is logged and the prune
  continues with the rest. The freed bytes reported are the files
  actually deleted.
- **Wire.** The state rides every status push per printer
  (`storage_free_bytes` / `storage_total_bytes` / `storage_state`); a
  warn/critical state is reported at most once an hour per printer.
  Report — POST /wp-json/c3d-shipping/v1/farm/printer-storage
  (PROPOSED). Fields: `printer`, `free_bytes`, `total_bytes`,
  `state`, `pruned_files`, `freed_bytes`.

### §F.41 Temperature watch

A nozzle/bed/chamber temperature outside its safe band while printing
pauses the print and alerts — a second layer under the printer's own
safety.

- **Thresholds (recorded).** The band is the printer's own live
  target temperature ±15%, with a ±10 °C floor (a low target's 15%
  would be a hair-trigger band). The source is the live target temps
  (Bambu push temps, U1 Moonraker thermals), never a hardcoded
  material profile — no profile is guessed. A channel with target 0
  (not heating) or no live reading is unwatched.
- **Guards.** A channel arms only once observed IN band during this
  print (the heat-up ramp would otherwise breach at every start); a
  breach must hold 120 seconds before the pause fires; a target change
  mid-print re-arms the channel from scratch (the sustain clock from
  the old target never carries over). One pause + one alert per breach
  episode; the gate clears when every channel reads back in band, so
  a second genuine breach later in the same print fires again. A
  failed pause still alerts (`pause_failed`) — the dashboard must know
  the print is running hot even when the pause did not land.
- **Report — POST /wp-json/c3d-shipping/v1/farm/temperature-alert
  (PROPOSED).** Fields: `job_id`, `printer`, `channels` (breached
  channel names), `live_temps`, `target_temps`, `bands_c`,
  `sustained_seconds` (120), `action` (`paused` | `pause_failed`). A
  successful pause also goes out as a job-report `paused` with the
  breach detail.

### §F.42 Wi-Fi signal per printer

The status push carries each printer's Wi-Fi signal where the printer
reports it — never an invented value. Source: Bambu SSDP
`DevSignal.bambu.com`, already parsed in-repo (`Discovery.cs`,
`SsdpPrinter.SignalDbm`). The bridge keeps the last heard SSDP list
(`NetworkDiscovery.LastHeardSsdp`) and the Worker notes each signal
once per tick into a 24-hour store (serial key first, IP key as
fallback — a printer that moved keeps its serial signal; a printer
with no serial falls back to IP). A signal older than 24 hours reads
as unknown. The U1 has no Wi-Fi signal API — it reports null, always.
Wire per printer: `wifi_signal_dbm` (dBm, null when never heard or
stale) + `wifi_signal_observed_unix` (UTC epoch of the observation).

### §F.43 Tray quick actions

Pause, resume, and cancel the current print from the tray menu, each
with a confirm step. "Pause current print", "Resume current print",
"Cancel current print…" sit under Open Dashboard in the tray menu.
Each is enabled per the live print state (pause when a print is
printing, resume when one is paused, cancel when one is printing or
paused) — disabled, never hidden. With several prints running at once
(batch mode), a small picker lists them (printer — file) and the owner
chooses; with none in the right state, a plain-words box says so
instead of acting on the wrong print. The FarmPoller re-reads the live
state from the adapter before acting — a print that is not in the
expected state right now is left alone (the guard for a stale menu).
Cancel drops the monitor entry (so the monitor does not report a
second 'finished' when the printer goes idle), marks the bed for
confirmation on a Bambu (a cancelled print may leave remains), and
reports the job `cancelled` with the operator's reason — the record is
never deleted. The tray cancel is a distinct path from the dashboard
stop dispatch, which reports `finished`. Job-report `values.status`
gains `cancelled`. No new endpoint — the cancel travels on the
existing job-report.

### §F.44 Maintenance hours

The bridge tracks print hours per printer (§F.30 — tick accumulation
in `print-hours.json`; U1 lifetime figures from Moonraker `GET
/server/history/totals` → `result.job_totals.{total_print_time,
total_jobs}`, basis `printer_total`) and reports the maintenance state
from those hours, at most once a day per printer. Honesty: no
printer-reported maintenance interval exists in any payload the bridge
has read, so the due list is EMPTY and `intervals_source` =
`none_dashboard_decides` — the bridge reports hours, the dashboard
decides due-ness. No interval is invented (nozzle/bed/filter
thresholds are the dashboard's to set, from the printer's own guidance
when it has one). Report — POST
/wp-json/c3d-shipping/v1/farm/maintenance (PROPOSED). Fields:
`printer`, `print_hours`, `print_hours_basis`, `due_items` (empty
today), `intervals_source`, `note`.

### §F.45 Timelapse per print

The bridge fetches the printer's own timelapse for each finished print
and attaches it to the job record. Timelapses attach to finished
prints only; a photo (§F.38) attaches to finished AND failed prints.

- **Source + match.** Bambu only: the send command's `timelapse`
  flag is now 1 on every Bambu send (§F.37), fetched at finish over
  FTPS (new `CurlFtps.DownloadAsync` + `DeleteAsync`; FTPS LIST
  entries now carry a parsed modified time). The timelapse filename
  scheme is not established from any source the bridge has read, so
  the match is by elimination: at finish, list `/timelapse/`, exclude
  every file already attached to an earlier job (persisted
  `timelapse-state.json`, so a restart never re-attaches the same
  file), take the LARGEST remaining file. The attached filename
  travels with the report so a wrong pick is visible. A finished print
  whose printer made no timelapse reports `not_produced` (with the
  printer's own `ipcam.timelapse` setting as a diagnostic hint in the
  log). The U1 has no timelapse source — it reports `not_produced`.
- **Bounds (recorded).** Files over 25 MiB are reported metadata-only
  (filename, size, SHA-256) with status `too_large` — never uploaded
  as base64. The local cache keeps the last 5 files / 500 MB total,
  LRU oldest-first, never a file for a live or queued job.
- **Report — POST /wp-json/c3d-shipping/v1/farm/job-media
  (PROPOSED).** Fields: `job_id`, `printer`, `media_kind`
  (`timelapse`), `status` (`attached` | `not_produced` | `too_large`
  | `failed`), `file_name`, `file_size_bytes`, `sha256`,
  `media_base64` (only when attached and 25 MiB or under).

### §F.46 Chamber check for tricky materials

Before starting an ABS/ASA print, the bridge warns if the chamber is
too cold. Warn only — never blocks a print. Warns when a tricky
material is in the file AND the file commands a chamber temperature
(first `M141 S` in the G-code, now parsed as
`GcodeDeclaration.ChamberTemp`) AND the live chamber temperature is
known AND below that target. Every other case returns no warning with
the reason naming which piece was missing (no ABS/ASA in the file; no
M141 in the file; no live chamber reading; warm enough). "Tricky" is
ABS or ASA by normalized token, including filled variants (ABS-GF,
ASA-CF) and vendor-prefixed labels ("Bambu ABS"). Report — POST
/wp-json/c3d-shipping/v1/farm/chamber-warning (PROPOSED). Fields:
`job_id`, `printer`, `material`, `live_chamber_temp`,
`file_chamber_temp`, `reason`.

## Bugs found and fixed during verification (real code fixes, not just tests)

1. **`TimelapseStore.PickEvictions` under-counted protected files.**
   Protected files were excluded from the count/size before the bound
   was checked, so a cache of 1 protected + 5 others (6 total, over
   the 5-file bound) evicted nothing and stayed over the bound. Fixed:
   protected files still count toward the bounds; only the eviction
   candidates are unprotected. (Harness test "timelapse never evicts
   protected" caught it.)
2. **`TemperatureWatchStore` carried the sustain clock across a
   target change.** `ChannelState` did not store the target, so a
   target change mid-sustain kept the old breach-since and could fire
   instantly at the new target. Fixed: the state stores the target; a
   change re-arms the channel from scratch, exactly as the design
   says. (Harness test "target change re-arms" caught it.)
3. **`_tempAlerted` episode gate, caught during editing.** An
   unconditional `_tempAlerted.Remove(jobId)` was briefly added in the
   printing branch — that would have cleared the once-per-episode gate
   every tick, so a sustained breach re-paused + re-alerted every
   tick. Removed before it could ship; the helper owns the gate.
4. **Contract scripts' notes-append was not idempotent (V2a + V2b).**
   Both `update-contract-*.py` scripts appended the version paragraph
   to the status/job-report notes on EVERY run — the V2a paragraph was
   already duplicated twice in both CONTRACT.json copies from the V2a
   verification re-runs (invisible to `git diff --stat`, which counts
   lines, not single-line growth). Fixed: both scripts now append only
   when the version string is not already in the notes, and
   `dedup-contract-notes.py` (new, kept in the repo root) removed the
   existing duplicates — every version paragraph now appears exactly
   once in both copies. Re-running either script now leaves the files
   byte-identical (verified by md5).
5. **Harness test bugs fixed (not code):** the breach clock starts at
   the first out-of-band tick, so the "breach fires" tick is +180 s
   from arming, not +120 s; the prune test's target exceeded what the
   fixture could free (the printing file + newest timelapse are
   protected); the blank-machine pairing test expected a failure, but
   `SlugifyMachineName("")` deliberately falls back to `"bridge"`, so
   a blank machine name is valid; the FTPS date-parse lookup used the
   wrong namespace (`C3DBridge.CurlFtps` — it lives in
   `C3DBridge.Printers`); the maintenance anchor belonged under
   Worker.cs, not FarmPoller.cs; the timelapse send-flag anchor is the
   literal `["timelapse"] = sendTimelapse`.

## Dashboard-copy CONTRACT.json correction (found by the V2b check)

The contract check failed two endpoints that name NO V2b field
(`farm/job-report` sends, `bridge/status` sends). Cause: the dashboard
copy of CONTRACT.json (`build/CONTRACT.json`) listed 10 status fields
and 2 job-report fields under `dashboard_reads` that the PHP handlers
genuinely never read — verified by grep (`rest_job_report` reads
`hms_full_codes`/`print_error` but never `$body['hms_descriptions']`
or `$body['print_error_description']`; `heartbeat()` never reads the
top-level `all_printers_offline` / `last_known` / `offline_reason` /
`last_seen_*` / `filaments` / `firmware` fields) — and was missing the
`sent_but_ignored` entries the bridge copy has. Corrected the
dashboard copy only (the bridge copy was already right): those fields
moved from `dashboard_reads` to `sent_but_ignored` for the status and
job-report endpoints. No dashboard code changed; the record now states
PHP reality. The still-aspirational `printer_fields_read` list on the
status endpoint (same 7 fields, also unread by the PHP) was left
alone — the checker never reads it, so it is dashboard follow-up, not
part of this fix.

## Verification

- **Release build 0 errors** (`~/.dotnet/dotnet build -c Release
  src/C3DBridge/C3DBridge.csproj`). Warnings: only the pre-existing
  SSH.NET NU1903 pair + 1 pre-existing CS8602 in FarmPoller.cs:1976
  (the 2026.1126 live-color remap code; was line 1944 before V2b's
  edits shifted it). No V2b-introduced warnings. Build-debugging
  fixes on the way: a nullable-tuple pattern in
  `SnapmakerAdapter.QueryDiskUsageAsync` the compiler rejected
  (rewritten as a plain null check); TrayApp.cs needed
  `using C3DBridge.Printers;`; the `LastHeardSsdp` property declaration
  never landed in NetworkDiscovery.cs (only its assignment did —
  added); `ScanNowAsync` returns a `(Result, ThrottledReason)` tuple,
  not the result directly; `SetupFile` is nested in
  `FirstRunProvisioning`.
- **V2b harness: 193 passed, 0 failed**
  (`bash harness/v2b-telemetry-tray-harness/run.sh`; harness at
  `harness/v2b-telemetry-tray-harness/` — scratch, never committed).
  Covers all 10 V2b items with pure-logic tests (first-layer lidar
  table + HMS code + store once-only semantics; photo resolve matrix;
  temp-watch band/arm/sustain/target-change; Wi-Fi store expiry + key
  fallback; storage thresholds + prune-victim order/protection;
  maintenance empty due list; timelapse candidate + eviction bounds +
  attach-store persistence; chamber tricky-material + missing-piece
  cases; guided-setup validation + advance/back guards), the G-code
  M141 parse, the FTPS list-date parse (reflection — the method is
  internal), and code-verified wiring anchors for the FarmPoller /
  Worker / TrayApp / DashboardClient / adapter call sites.
- **Duplicate-definition scan:** Release build is authoritative for
  C#; a regex scan found no top-level duplicates. The only same-name
  hits are the pre-existing `private` nested types in different
  enclosing classes (`MqttPushWatchdog.Episode`,
  `OfflineAlertTracker.Episode`, `TargetedRecovery.Episode`;
  `BedCleanStateStore.StoreFile`, `OfflineQueue.StoreFile`) —
  distinct types, not duplicates. Clean.
- **Contract check: 42 passed, 4 failed**
  (`python3 build/tools/check-contract.py --dashboard-src <live 2206
  tree>`). Every check covering a V2b name passes (status sends,
  job-report sends, status printer projection, all V2b proposed
  endpoints listed with no SEND_CHECKS entry as designed). The 4
  failures are the SAME pre-existing dashboard-side gaps as V2a and
  name no V2b field: remote poll serves, remote wiring + license
  gate, remote phase2 wire shapes, bridge update endpoint (dashboard
  Phase 2 handlers + dashboard-served bridge update not yet
  implemented). They are dashboard follow-up work, not a bridge
  ship-blocker — same call as V2a. The checker then aborts at check
  (E13) with "CHECK ERROR: dashboard handler rest_printer_discovery
  not found in class-c3d-farm.php" — the discovery/alert/daily-summary
  handlers do not exist in the 2206 tree at all, so the E13/E14
  follow-up checks never run; also pre-existing (V1 handlers never
  implemented in the dashboard), also dashboard follow-up.
- **No hardcoded `creat3dworld.com`** in the new code (grep verified;
  the only occurrences remain the deliberate ones: `Updater.cs`
  `RepoOwner`, `AboutForm.cs` vendor attribution, the bootstrap
  installer, one TrayApp comment).
- **Every .ps1 pure ASCII, no BOM** — no .ps1 changed in this build.

## Go-live

Commit + push to GitHub `main` (this file's version). Install via Get
updates on 3d1PC — never wait for an idle farm (Dec 6 rule), never via Action1, live bridge untouched.
The live bridge on 3d1PC is still V1
(`2026.1207.1648-farm-discovery-offline`); V2a
(`2026.1207.1905-offline-queue-spool-batch`) is pushed but also not
installed yet. After Get updates, the bridge will be V2b; V2a's
features ride along (same codebase).

## Live verification owed (after the shop PC updates)

- First-layer inspection observed on an X2D print (HMS code + report;
  watch whether a failed first layer pauses the print — do NOT force
  one).
- Photo attached on a finished + a failed print (and `no_camera` on a
  printer with no feed).
- Temp-watch pause on a real out-of-band event (do NOT force one — wait
  for a genuine event or a controlled test print with a lowered
  target).
- Wi-Fi signal reading on both Bambus (P2S was on the wrong WiFi until
  Dec 7, 2026 19:22 EST — confirm the signal reads on the shop WiFi
  now).
- Printer-storage warn/critical + prune on a nearly-full card.
- Tray pause/resume/cancel from the tray menu with confirms.
- Maintenance report (hours + empty due list) once a day.
- Timelapse attached on a finished Bambu print (and `not_produced` on
  the U1).
- Chamber warning on an ABS/ASA start with a cold chamber.
- Guided setup flow end to end on a fresh install (or a dry run).
- The `timelapse = 1` / `layer_inspect = 1` (X2D only) send flags: the
  first X2D print after the update should produce a timelapse file on
  the card and, if its first layer is inspected, the HMS code in the
  log.

## Blocked

- **Cloud fallback — NOT BUILT, blocked pending a Bambu credential
  decision** (V1 report). Same as V2a: name it here, do not build it.
- **Dashboard follow-ups** (separate work, not in this build): handlers
  for `farm/first-layer`, `farm/job-photo`, `farm/temperature-alert`,
  `farm/chamber-warning`, `farm/maintenance`, `farm/job-media`,
  `farm/printer-storage`; read the new status-push fields
  (`storage_*`, `wifi_signal_*`, `first_layer_lidar`); understand
  `cancelled` as a job-report status; the maintenance interval policy
  (hours per item, per printer model) + the maintenance-due display;
  the remote hub Phase 2 handlers + dashboard-served bridge update
  endpoint (the 4 contract-check failures); the discovery/alert/
  daily-summary handlers (the E13 abort); the stale aspirational
  `printer_fields_read` list on the status endpoint; serve `ship_by` +
  `batch_mode` + `spool_remaining_g` on farm/jobs (V2a follow-up,
  still open).
