# CHANGES — Bridge 2026.1207.1905-offline-queue-spool-batch

## The request (Dec 7, 2026, 18:39 EST)

Marlena: "Finish all the stuff we talked about." The V2 list from
the V1 report (CHANGES-2026.1207.1648-farm-discovery-offline.md),
designed but not coded. Cloud fallback is NOT in this build — the
V1 report says it needs a Bambu credential decision first; it
stays blocked pending that decision (see "Blocked" below).

V2 was too large for one version, so it is split cleanly in two
(as the task allowed):

- **V2a (this build)** — queue / spool / scheduling core: items
  1, 2, 3, 6, 7, 8, 10, 17, 18, 19, 20 of the V2 list.
- **V2b (next build)** — telemetry / setup / tray: items 4, 5, 9,
  11, 12, 13, 14, 15, 16, 21. Notes and payload evidence for
  V2b are recorded at the end of this file.

## V2a — what landed

### Offline-first queue (contract §F.27)

`OfflineQueue.cs` — persisted queue + outbox in
`offline-queue.json` next to `bridge-config.json`.

- When the farm-jobs poll fails (transport failure / 5xx), the
  bridge records the unreachable-since time and keeps working
  from its stored jobs: `HandleOfflineJobsAsync` dispatches
  stored jobs whose dispatch is `start`, that are fresher than
  24 h, and that the bridge has not already started or tracked.
  A 60 s grace applies after the site first goes unreachable,
  so a brief blip never triggers a local dispatch. Dispatched
  jobs are removed from the store once started/tracked.
- Results (job reports, printer alerts, control reports) go
  into a persisted outbox while the site is down and flush
  oldest-first when it returns. Only transport failures (status
  0) and 5xx responses are outboxed; a 4xx is a refusal, never
  retried. An outbox entry is dropped after 10 attempts.
  Heartbeats and status pushes never enter the outbox.
- On a successful poll the bridge replaces its stored jobs with
  the fresh list (re-serialized from the modeled record +
  extension data, which is faithful) and flushes the outbox.
- Residual risk, bounded and logged: the dashboard may have
  cancelled a job during the outage and the bridge cannot know
  until the site returns. The 60 s grace + 24 h freshness
  bound the window; the dispatch is logged so it is visible.

### Spool tracking (contract §F.28)

`SpoolTracker.cs` — persisted spool state in `spool-state.json`.

- Remaining grams per spool, from actual usage: the bridge
  deducts the finished job's grams (measured `filament_used_g`
  when the printer reports it, else the file's estimated grams)
  from the feeding spool. Multi-filament jobs are NOT deducted
  (no per-spool split is known) — skipped and logged, never
  guessed.
- A starting amount is NEVER invented. It comes only from an
  operator-entered `spool_start_grams` map in bridge-config.json
  (key `serial:slot`, grams) or a future dashboard-served
  figure. A spool with no recorded start stays UNKNOWN:
  `remaining_g` null, `remaining_known` false — and unknown is
  never 0.
- Before a start, `CheckStart` holds the job (`spool_short`)
  when a KNOWN spool cannot finish it, naming the spool and the
  shortfall in grams. Unknown spools are listed in the hold
  note but never block a start.
- A tray change (new tag UID / different material) resets that
  slot's remaining to unknown — a new spool's amount is not
  assumed to equal the old one's.
- The Bambu MQTT AMS tray object carries NO grams figure
  (verified against the adapter's parse: tray_type / tray_color
  / tag_uid only, no `remain` grams field), which is why the
  starting amount must come from the operator or the dashboard.

### Runout mid-print switch (contract §F.29)

`RunoutSwitch.cs` — pure decision logic, wired in
`FarmPoller.HandlePausedRunoutAsync`.

- Detection: the printer is PAUSED + the job is confirmed
  printing + the source feeding tray now reports no filament.
  (The switch itself is the printer's own AMS backup
  behaviour — it switches to another tray with the same
  material + colour on runout; the bridge's job is the
  DECISION + resume.)
- The candidate tray must match by the same rule as
  auto-remap (`Safety.MaterialsMatch` + `AutoRemap.ColorsMatchForRemap`).
  Only on a genuine match does the bridge resume (max 3
  resume attempts per pause episode); otherwise it holds with
  the plain reason (`runout`) and reports the switch attempt
  via `farm/runout-switch`. One decision per pause episode.

### Wear leveling (contract §F.30)

`WearLeveling.cs` + `PrintHoursStore.cs` (`print-hours.json`).

- When several printers can take a job, the eligible printer
  with the FEWEST print hours is preferred (ties by printer
  name). Eligibility is unchanged: idle + same model as the
  job's `sliced_for` (or same type when no model) + AMS match
  by the remap rule on any tray.
- Print hours are tick-accumulated from live printing
  observations, persisted so a restart never loses the count.
  A gap over 10 min between observations credits NOTHING —
  the bridge was not observing, so the time is never invented.
- The same store feeds maintenance hours in V2b (§F.44 — the
  dashboard decides due-ness from these hours).

### Ship-by warning (contract §F.31)

`ShipByWarning.cs` — pure parse + evaluate, wired in
`FarmPoller.CheckShipByWarningsAsync` (once per job per day).

- `ship_by` is read via extension data (the dashboard does not
  serve it yet — see Contract). Parsed as an ISO date (a bare
  date means end of that day UTC) or unix seconds.
- Earliest finish = the live `remaining_seconds` of the job
  currently printing on that printer + the estimated minutes
  of the queued-ahead jobs + the job's own estimate, taken
  from the plate cache when available. Any unknown estimate
  → `cannot_compute`, naming the missing estimate — never a
  guessed date.
- Only `at_risk` is reported, via `farm/ship-by-warning`
  (job, ship-by date, earliest finish). `on_time` and
  `cannot_compute` are logged, not reported.

### Parallel slicing (contract §F.32)

`SliceEngine.Gate` widened from (1,1) to (2,2) — **at most 2
concurrent slices** (recorded bound). `SlicePoller` now tracks
a list of running slices and starts more while under the bound.
Slicer processes run at BelowNormal priority on Windows so a
slice never starves a running print; slicing never delays the
poll loop (the poller checks running slices, then starts more
only if a slot is free).

### Reprint without re-slicing — plate cache (contract §F.32)

`PlateCache.cs` — bounded cache under
`Config.TempDir/plate-cache/`.

- Bounds (recorded): **max 8 plates, max 500 MiB total**, LRU
  eviction oldest-first, never a plate for a live or queued
  job.
- Fingerprint = SHA-256 of input_sha256 + target model +
  plate + preset FILES (file name + content hash, so an edited
  preset never serves a stale plate) + filament preset list +
  quantity + target tool + arrange_min_x + support fields.
- Lookup verifies the cached file still exists at the recorded
  byte size — a mismatch deletes the stale entry and re-slices.
  A cache hit reports the plate with the done reason
  "(reused cached plate; no re-slice)"; a hit never re-stores
  (no self-copy).

### Batch mode (contract §F.33)

`BatchMode.cs` + `BatchPlanStore.cs` (`batch-state.json`).

- `batch_mode` is read via extension data (the dashboard does
  not serve it yet). When set, the bridge plans one copy per
  eligible printer, least-used first, and asks the dashboard to
  create the child jobs via proposed `farm/batch-plan`; the
  dashboard answers `{ok, children:[{copy_index, job_id}]}`.
- The parent job is copy 1; copies 2..N start only via normal
  dashboard dispatch. Matching rules unchanged.
- If the endpoint 404s or the call fails, the bridge falls back
  to a single multi-copy plate with a plain log line — the
  attempt is not retried this run.

### Failover for copies (contract §F.34)

`CopyFailover.cs` — pure failover decisions, wired in
`FarmPoller.PlanBatchFailoverAsync` (called from the
interrupted-job path).

- When a printer dies mid-batch, the copies it did not finish
  move to another eligible printer on their own; the job record
  says which copies moved where (via `farm/batch-failover`).
- A finished copy is NEVER moved or duplicated.

### Disk watch on the shop PC (contract §F.35)

`DiskWatch.cs` — evaluated every 5 min in the Worker status
loop, reported via `farm/disk-watch` and on the status push
(`disk_free_bytes` / `disk_total_bytes` / `disk_state`).

- Thresholds (recorded): warn below **5 GiB free OR below 10%
  of the total**; critical / auto-clean below **2 GiB free**,
  cleaning until **5 GiB free**; at most **one auto-clean per
  10 min**.
- Auto-clean deletes old sliced plates / temp files oldest
  first, never anything for a live or queued job, never files
  under 10 min old, never the plate-cache directory or its
  manifest. Warn is reported at most every 30 min; critical
  or a clean is reported immediately.

### Targeted recovery (contract §F.36)

`TargetedRecovery.cs` — per-printer recovery episodes.

- When exactly one printer connection dies (classifier reason
  `no_ping` / `port_closed` / `no_messages` only — a live
  report resets the episode), the bridge restarts ONLY that
  connection (`RecoverConnectionAsync` on the adapter: Bambu
  reuses its push-recovery path; Snapmaker re-queries
  `/printer/info`; Generic returns not-supported), never the
  whole bridge.
- Backoff ladder: **60 s, then 5 min, then 15 min; max 3
  attempts per episode**, then give_up. (Note: with the 3-attempt
  cap, the gaps actually used are 60 s then 5 min; the 15-min
  entry documents the ladder if the cap were ever raised.)

## Bugs found and fixed during verification (real code fixes)

- **TargetedRecovery backoff off by one.** The gap was indexed
  as `Backoff[Attempts]`, so the 60 s gap was never used —
  attempt 1 waited 5 min. Fixed to `Backoff[Attempts-1]` with
  a comment. Harness test updated to assert the real ladder.
- **PrintHoursStore.Tick doc correction.** The method summary
  said a long gap was "capped"; the code drops gaps over 10
  min (credits nothing — the bridge was not observing, so the
  time is never invented), matching the field comment on
  `MaxCreditableGap`. Summary fixed to agree; harness test
  updated (a gap over 10 min credits nothing; ticking resumes
  after a long gap).
- **Outbox hooks missing on the four new report methods.**
  `ReportShipByWarningAsync`, `ReportRunoutSwitchAsync`,
  `ReportBatchPlanAsync`, `ReportBatchFailoverAsync` and
  `ReportDiskWatchAsync` returned false on transport failure
  without queueing — offline results would have been lost.
  All five now route through `MaybeOutbox` like the older
  report methods.
- **Worker.cs CS8602 (new warning).** The spool-start-grams
  loop dereferenced a possibly-null dictionary key. Restructured
  to a local `k = key ?? ""` used throughout. No V2a-introduced
  warnings remain.

## Contract

Canonical `build/CONTRACT.json` + `build/CONTRACT.md` AND
`~/workspace/bridge-machine-update/CONTRACT.json` +
`CONTRACT.md` (same additions applied to both via
`update-contract-2026.1207.1905.py` and
`update-contract-md-2026.1207.1905.py` — idempotent scripts
kept in the bridge repo root for the audit trail):

- Status endpoint `bridge_sends` += `disk_free_bytes`,
  `disk_total_bytes`, `disk_state`; `printer_fields_sent` +=
  `print_hours`, `print_hours_basis`; `ams_slot_fields` +=
  `remaining_g`, `remaining_known`; `sent_but_ignored` += all
  seven (dashboard doesn't read them yet); new capabilities
  `offline_queue`, `spool_tracking`, `batch_mode`,
  `parallel_slice` (§D.1).
- New proposed endpoint entries (empty `dashboard_reads`,
  proposed notes, NO SEND_CHECKS / SERVE_CHECKS entries —
  the dashboard handlers don't exist yet): POST
  `farm/ship-by-warning`, POST `farm/runout-switch`, POST
  `farm/batch-plan`, POST `farm/batch-failover`, POST
  `farm/disk-watch`.
- CONTRACT.md prose (both copies): §F.27 offline-first
  queue, §F.28 spool tracking, §F.29 runout switch, §F.30
  wear leveling + print hours, §F.31 ship-by warning,
  §F.32 parallel slicing + plate cache, §F.33 batch mode,
  §F.34 copy failover, §F.35 disk watch, §F.36 targeted
  recovery.
- `ship_by`, `batch_mode`, `copy_of`, `copy_index` are read
  via extension data (the pre-0322 `source_url` pattern) so
  the contract checker — which only sees named
  `JsonPropertyName` props — stays green until the dashboard
  serves them. Named props + CONTRACT.json entries land when
  the dashboard serves them (dashboard follow-up).
- `cancelled` is NOT added to job-report `values.status` here
  — it belongs with tray cancel in V2b (§F.43).

The two CONTRACT.md copies still diverge elsewhere (110 diff
lines, pre-existing two-way divergence) — the careful merge
remains separate work, do NOT blind copy. The two
CONTRACT.json copies also differ (dashboard 41 endpoints vs
bridge 38 after the update) — same additions applied to both,
pre-existing differences kept.

Section-number note: maintenance hours (V2b) is §F.44, not
§F.33 — an early `PrintHoursStore.cs` comment said §F.33 and
was corrected; §F.33 is batch mode.

## Verification

- **Release build: 0 errors** (`~/.dotnet/dotnet build -c
  Release src/C3DBridge/C3DBridge.csproj`). Warnings: 2×
  NU1903 SSH.NET (pre-existing, known) + 1× CS8602 in
  FarmPoller.cs:1944 (pre-existing 2026.1126 live-color remap
  code). No V2a-introduced warnings.
- **V2a harness: 118 passed, 0 failed**
  (`bash harness/v2a-offline-queue-harness/run.sh` — pure-logic
  tests for all 11 V2a items + code-verified wiring anchors
  grepping the FarmPoller / SlicePoller / SliceEngine / Worker
  / DashboardClient / Models.cs call sites). Harness is
  scratch (never committed), modeled on
  `harness/network-discovery-harness/`.
- **Duplicate-definition scan:** the Release build is the
  authoritative check for C# (it fails on any duplicate type /
  field / method in the same scope). A regex scan of the tree
  flagged only `private` nested types sharing a name across
  different enclosing classes (`MqttPushWatchdog.Episode`,
  `OfflineAlertTracker.Episode`, `TargetedRecovery.Episode`;
  `BedCleanStateStore.StoreFile`, `OfflineQueue.StoreFile`) —
  distinct types, not duplicates. Clean.
- **Contract check:** `python3 build/tools/check-contract.py
  --dashboard-src <live 2206 tree>` — **42 passed, 4 failed**.
  Every check covering a V2a name passes (status sends,
  job-report sends, farm/jobs serves, status printer
  projection, slice_machine block). The 4 failures are all
  pre-existing dashboard-side gaps in the live 2206 tree and
  name no V2a field: remote poll serves, remote wiring +
  license gate, remote phase2 wire shapes (remote hub Phase 2
  handlers not yet implemented in the dashboard), and bridge
  update endpoint (dashboard-served bridge update not yet
  implemented). They are dashboard follow-up work, not a
  bridge ship-blocker — the V2a additions themselves check
  out. The contract scripts are idempotent (re-run adds
  nothing twice).

## Go-live

- Push to GitHub `main` (this build). Verify by fetching the
  raw `Program.cs` Version exactly as the updater does.
- Install on 3d1PC via GitHub Get updates only — do NOT wait for an idle farm (Dec 6 rule): install is blocked only while a send/upload or slice is in progress; a running print does not block it.
  Do NOT install via Action1; do NOT touch the live bridge
  otherwise.
- Live bridge at ship time is still V1
  (2026.1207.1648-farm-discovery-offline, pushed Dec 7, 2026
  17:24 EST, not yet installed).

## Live verification owed (after the shop PC updates)

- Offline-queue dispatch during a real dashboard outage;
  outbox flush when the site returns.
- Spool pre-start hold with a known short spool (operator
  `spool_start_grams` set); unknown spool never blocks.
- Runout resume on a real runout (same material + colour on
  another AMS unit); hold with the plain reason on no match.
- Batch plan + failover on a real multi-printer batch; a
  finished copy never duplicated.
- Disk-watch warn / critical paths; plate-cache hit on a
  repeat slice; parallel slicing of two jobs.
- Targeted recovery on a real dropped printer connection.
- Note Dec 7, 2026, 19:06 EST: the board still shows P2S
  OFFLINE (MQTT unreachable since 09:11:57 EST) despite
  Marlena saying all three printers are back on and idle — X2D
  is the only one showing IDLE. Live checks unblock when P2S
  is reachable + filament reported. (The v5 tilted plate job
  farm_1796688293_7415 is sliced OK, 139 g / 236 min, and held
  on the same gate.)

From V1, still owed: self-test ftp_cache on both Bambus + one
1-copy collar job on the X2D.

## Dashboard follow-ups (separate work, not in this build)

- Serve `ship_by` + `batch_mode` on farm/jobs (then the
  bridge reads them as named props + CONTRACT.json entries).
- Serve `spool_remaining_g` per spool (then the bridge can
  start from a dashboard-known amount instead of operator
  config only).
- Handlers for `farm/ship-by-warning`, `farm/runout-switch`,
  `farm/batch-plan`, `farm/batch-failover`, `farm/disk-watch`.
- Read the new status-push fields (`print_hours`,
  `print_hours_basis`, spool `remaining_g` /
  `remaining_known`, disk fields) and the new capabilities.
- Remote hub Phase 2 handlers + dashboard-served bridge
  update endpoint (the 4 contract-check failures above).

## Blocked

- **Cloud fallback** — needs a Bambu credential decision
  first (V1 report). NOT built; name it here as blocked
  pending that decision.

## V2b — designed, not coded (next build)

Items 4, 5, 9, 11, 12, 13, 14, 15, 16, 21. Payload evidence
already gathered (Dec 7, 2026, from public protocol docs —
all three printers were offline at the time, so no live
capture was possible; the evidence is recorded in the code
comments where each item lands):

- **§F.37 first-layer result (item 4):** the Bambu MQTT
  `print` object carries NO first-layer *result* field.
  First-layer inspection is a detector setting
  (`first_layer_inspector` in xcam config, `layer_inspect:
  true` in the project_file send command); support is
  indicated only by the `has_lidar` capability. The outcome
  surfaces only as HMS info code `0C00-0300-0003-000B`
  ("Inspecting first layer (lidar scan around layer 2)").
  Honest build: report capability + enabled +
  inspection-observed; `first_layer_result` =
  `not_reported` unless an HMS inspection code was seen.
- **§F.38 photo per print (item 5):** reuse
  `TryGetSnapshotAsync`; new proposed `farm/job-photo`
  endpoint; `photo_status: no_camera` when no feed.
- **§F.39 guided first-run setup (item 9):** wizard form
  (`GuidedSetupForm.cs` + `GuidedSetupFlow` pure logic)
  reusing `FirstRunProvisioning` pairing +
  `NetworkDiscovery` scan-now. A step that cannot complete
  says why and stops instead of guessing.
- **§F.40 printer storage cleanup (item 11):** newer Bambu
  firmwares (H2D, X1C) report a `storage: {free, total}`
  block in `print` push_status, plus `sdcard` bool +
  `home_flag` bit 8 (HAS_SDCARD_NORMAL); P1S/A1 with no SD
  card don't report it. U1: Moonraker
  `GET /server/files/directory?path=gcodes&extended=false`
  returns `result.disk_usage.{total,used,free}`. Parse
  `storage.free/total` when present, else `unknown`; never
  invent a total. Prune via FTPS delete / Moonraker file
  delete, oldest-first, never the currently-printing file.
- **§F.41 temperature watch (item 12):** thresholds from the
  sliced file's own header temps / the printer's live target
  temps; watch band = target ±15% with a ±10 °C floor;
  sustained 2 min → pause + `farm/temperature-alert`.
- **§F.42 Wi-Fi signal (item 13):** SSDP `DevSignal.bambu.com`
  is already parsed in-repo (`Discovery.cs`,
  `SsdpPrinter.SignalDbm`) — the Bambu source. U1/Moonraker
  has no Wi-Fi signal API → `null` / `unknown`. New
  `WifiSignalStore`, status fields `wifi_signal_dbm` /
  `wifi_signal_observed_unix`.
- **§F.43 tray quick actions (item 14):** pause / resume /
  cancel the current print from the tray menu, each with a
  confirm step. Cancel → job-report status `cancelled` (add
  `cancelled` to job-report `values.status` in the V2b
  contract update).
- **§F.44 maintenance hours (item 15):** `PrintHoursStore`
  already accumulates hours (this build); U1 lifetime figures
  via Moonraker `/server/history/totals` (`SetPrinterTotal`,
  basis `printer_total`). Do not invent intervals — use the
  printer's own guidance where it exists, otherwise report
  hours and let the dashboard decide.
- **§F.45 timelapse per print (item 16):** Bambu
  `print.ipcam.timelapse` = `enable` / `disable`; timelapse
  files live on the SD card under `/timelapse/`, fetchable via
  FTPS. U1: no standard timelapse source → record
  `not_produced`. Proposed `farm/job-media` endpoint;
  retention last 5 files / 500 MB.
- **§F.46 chamber check (item 21):** before starting ABS/ASA,
  warn if the chamber is too cold. Warn only — never block.
  Threshold from the file's `chamber_temperature` header when
  present, else no warning. Proposed `farm/chamber-warning`.
