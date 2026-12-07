# CHANGES — Bridge 2026.1207.1648-farm-discovery-offline

## The request (Dec 7, 2026, 16:31–16:52 EST)

Marlena, in five steers across one afternoon, asked for network
printer discovery (subnet scan, scan-now, new-device listener —
the P2S went offline at 09:11 EST and may have moved IP again),
a tray "Open Dashboard" link, then kept adding: no hardcoded
dashboard domain anywhere (hard rule — the bridge is resold),
downloader-populated config, dashboard-served updates, offline
alerts, offline reason, last-known state, pre-deploy log archive,
honest hold when all printers are offline, diagnostics bundle,
real filament used, power-loss vanish, offline-first queue,
multi-bridge, plain-language errors, stuck-job flag, auto-pause,
first-layer result, photo per print, spool tracking, runout
switch, spool mismatch, real remaining time, temperatures,
maintenance hours, firmware notice, cloud fallback, printer
storage cleanup, thermal status, retry label print, tray quick
actions, tray tooltip, config backup, Wi-Fi signal, temperature
watch, slice check, bed-occupied nudge, wear leveling, ship-by
warning, parallel slicing, print-done toast, daily farm summary,
guided first-run setup, reprint without re-slicing, timelapse per
print, batch mode, failover for copies, disk watch, targeted
recovery, startup check, tray status at a glance, update
channels, chamber check.

**Honest split (parent-blessed): this build is V1 — everything
that fits cleanly on the bridge side. V2 (designed in the final
report, not coded) holds the items that need a local queue,
spool state, payload evidence, or a dashboard decision first.
V3 holds the rest plus dashboard follow-ups.**

## V1 — what landed

### Network discovery (contract §F.18)

New `NetworkDiscovery.cs`. SSDP listen (UDP 1990/2021, 6 s
window, M-SEARCH) + TCP probe of 8883/7125 in parallel
(64-way concurrency, 400 ms timeout, every Up /24 — the
existing `Discovery.ProbeCandidatesAsync` / `ListenSsdpAsync`
machinery, plus a public `Discovery.LocalSubnets()` helper).
A found printer matching a known serial at a NEW IP is
reported as a moved printer via the existing §F.2
printer-moved path (`IpReconciler.ApplyKnownMoveAsync` —
verifies by serial, never probes a printing printer, reports
via the existing move report). An unknown Bambu is
identified ONLY from its SSDP serial; a TCP-only 8883 host
is reported as a `candidate`, never added, never guessed.
Snapmaker is identified via a Moonraker hostname GET.
Findings dedupe for 24 h; scan-now throttles at 2 min;
scans run on a background task and never block the poll
loop or heartbeats. The listener diffs the ARP table every
5 min (new/changed IP+MAC probed singly) plus an SSDP
listen each tick.

New capability `scan_now` + machine-level farm control
`scan_now` via the existing `farm/controls` poll (same
pattern as `install_slicers`; background task;
`FarmPoller.HandleScanNowControl` reports done/failed via
`ReportControlAsync`). Self-test entry `network_discovery`
(runs a scan if none in the last 10 min, else reports the
last summary). Pending discovery reports retry bounded
(max 3 attempts, then dropped with a log line).

New endpoint (proposed-for-dashboard):
`POST /wp-json/c3d-shipping/v1/farm/printer-discovery` —
`scan_id`, `trigger` (`scan_now` | `listener` | `startup` |
`self_test`), `started_unix`, `finished_unix`, `discovered`
(array of `{serial, printer_type, ip, model, name,
firmware, evidence, verdict}`; verdict ∈ `new_printer` |
`candidate`), `known_seen`, `subnets`. The dashboard
dedupes by `scan_id` and upserts by serial. The bridge
reports ONLY printers NOT in local config.

### Tray "Open Dashboard" + de-hardcoding (contract §F.23)

New `DashboardLink.cs` (pure static URL builder): trims a
trailing slash, returns null for blank/non-http input.
Tray item "Open Dashboard" opens
`{site}/wp-admin/admin.php?page=c3d-shipping` in the
default browser, URL from `BridgeConfig.DashboardBaseUrl`
only. The item is DISABLED when no URL is configured
(chosen for discoverability — it stays visible so the
owner can see the bridge has no dashboard yet). Click uses
`Process.Start` with `UseShellExecute = true` + try/catch +
MessageBox guard.

The dashboard-URL default is now EMPTY everywhere — no
fallback to any shop domain:

- `Models.cs:176` `DashboardBaseUrl` default `""`.
- `Config.cs` `WriteExampleIfMissing` default `""`.
- `Program.cs` `--configure` fallback `""`.
- `TrayApp.cs:1823` `ShowConfigure` fallback `""`.
- `FirstRunProvisioning.cs` — `DefaultDashboardUrl`
  removed; `NormalizeDashboardUrl` is now public static
  and returns `string?` (null on blank/invalid);
  `Apply()` refuses without a usable URL (logs ERROR,
  leaves the file, does NOT store the key); the pairing
  flow prompts for the URL when `--dashboard` is absent
  and refuses blank; the manual setup flow prompts when
  the config URL is blank.
- `ConfigureForm.cs:122` logo click opens the configured
  dashboard URL, not any shop site.
- `AboutForm.cs:54` licence text rewritten to neutral
  licensed-use wording (kept `© 2026 Creat3d World`
  vendor attribution, removed the resale ban that
  contradicted the resale plan).
- `Action1Client.cs` comment reworded generically (shop
  email removed).
- `Models.cs` comments reworded: the thin-relay rule now
  says "the buyer's own site"; camera tunnel examples use
  `https://cam.example.com` / `https://cam-u1.example.com`.

Whole-tree sweep at ship time: **zero**
`creat3dworld.com` occurrences remain in
`src/C3DBridge/*.cs`. Remaining `creat3dworld`
occurrences, each with its reason:

- `Updater.cs:91` `RepoOwner = "creat3dworld"` — the
  GitHub repo owner, the bridge's own dev/update source
  identifier (see dashboard-served updates below). NOT a
  buyer-facing default; a buyer bridge never needs to
  know it.
- `AboutForm.cs:53,72` `© 2026 Creat3d World` — vendor
  attribution in the About dialog, kept deliberately.
- `Bootstrap-Install.ps1` — the vendor distribution
  entrypoint (references `creat3dworld/C3d-print-bridge`
  and the vendor's `creat3dworld.com/bridge` bootstrap);
  it is the vendor's own installer, not buyer config.
- `TrayApp.cs:259` comment — "Creat3d World logo" for
  the tray icon asset name.

### Downloader provisioning (bridge-setup.json)

The vehicle ALREADY EXISTED — `bridge-setup.json` next
to the exe ("Prepackaged setup file, written next to the
exe by the dashboard-built installer. Single use:
consumed (and deleted) on first start."), fields
`dashboard_url`, `machine_id`, `machine_name`,
`bridge_key`, `slicer_default_locations`. The bridge side
now treats `dashboard_url` as REQUIRED: a missing/invalid
URL means setup is incomplete, stated plainly — never a
hardcoded fallback. Survival across GitHub in-place
updates: the live `bridge-config.json` in the install
root (the updater never deletes it; the installer only
overwrites the program). Dashboard follow-up: a "Download
bridge" button that injects `bridge-setup.json` (that
exact shape, at the zip top level next to the exe) into
the package. The existing shop config already has the URL
in bridge-config.json, so changing code defaults does not
affect the running bridge.

### Dashboard-served updates (contract §Y)

New `Updater.CheckForDashboardUpdateAsync` against the
PROPOSED endpoint
`GET {DashboardBaseUrl}/wp-json/c3d-shipping/v1/bridge/update`
(Bearer bridge key; `?channel=&current=`; response
`{latest_version, download_url, notes?}`; version
comparison on numeric cores, slug ignored — same
`CompareVersions` rule). Flow: dashboard check (15 s
timeout) → if 200 + newer, download from `download_url`
(self-authenticating URL, short-lived token, valid ≥10
min) via the threaded `downloadUrl` through `StartUpdate`
→ `BuildUpdateScript` (dashboard zip replaces the
git-pull/download branch; zip shape must match the
GitHub archive: single top-level folder containing the
source tree with `src/C3DBridge/C3DBridge.csproj` +
installer). If 404 / not-implemented / network error /
invalid → log plainly and fall back to the GitHub check
(`CheckForUpdateAsync` as today, raw Program.cs fetch +
`gh` CLI fallback). Never report "up to date" when
neither check succeeded. GitHub stays as the internal/dev
channel and fallback; a buyer bridge must never need
GitHub to update. Tray call sites (`Get updates`,
auto-update check, notifier install) thread the dashboard
base URL + API key + download URL through.
`UpdateCheckResult` gains optional `DownloadUrl` +
`Source` fields (`"dashboard"` | `"github"`).
`BridgeUpdateNotifier.VerifyFunc` now takes a
`Func<DashboardClient, Task<UpdateCheckResult>>`
defaulting to the dashboard-first check; `PendingDownloadUrl` /
`PendingSource` are tracked and cleared with the pending
version.

### Offline alerts (contract §F.19)

New `OfflineAlertTracker.cs` (pure logic). A printer
silent 10 minutes gets ONE offline alert per episode; the
alert clears with a `back_online` event when the printer
reconnects. A flapping printer (live again within 10
minutes) never alerts. The silence clock seeds from the
last-known store, so a bridge restart does not reset it.
An unconfirmed alert is re-emitted at most every 10
minutes (the dashboard endpoint may be in a deploy
window) — bounded, never per-tick spam. A `back_online`
is only emitted when the offline alert was CONFIRMED: the
dashboard never learns of an episode it was never told
started. The Worker reports alerts and calls `Confirm`
on successful delivery.

New endpoint (proposed-for-dashboard):
`POST /wp-json/c3d-shipping/v1/farm/printer-alert` —
`serial`, `printer_name`, `printer_type`, `event`
(`offline` | `back_online` | `bed_occupied`),
`last_seen_unix`, `silence_minutes`, `job_id`
(`job_id` set only for `bed_occupied`).

### Offline reason (contract §F.20)

New `OfflineReasonClassifier.cs` (injectable probes).
`no_ping` (no ICMP reply), `port_closed` (ping OK,
8883/7125 refuses), `no_messages` (port open, identity
check gets no report — Bambu `TryIdentifyDetailedAsync`
outcome `unreachable`, Snapmaker Moonraker no hostname),
`unknown` (verified-but-status-offline, auth-refused, or
probe failure — the detail says which). Only for printers
the tick already reports offline; at most once per 5 min
per printer; background task. Status fields
`offline_reason`, `offline_reason_unix`, `last_seen_ip`,
`last_seen_unix`. Measured facts only — never a guess
presented as fact.

### Last-known state (contract §F.21)

New `LastKnownStateStore.cs` — file
`printer-last-known.json` next to bridge-config.json; per
serial: firmware, IP, filament slots, `last_seen_unix`.
Only live observations are written; blank live fields
never clear stored values; persist at most once per 5
min. The status push carries a nested `last_known`
object (firmware / ip / filaments / last_seen_unix),
labeled as last-known — stale is never presented as
live. Feeds from `PrinterStatus.FirmwareVersion`, `Ip`,
`Ams.Known` / `Ams.Slots`.

### Pre-deploy log archive (contract §F.22)

`BridgeLogBackup.Backup` (pre-`<version>`-`<stamp>`) +
`--backup-log` + updater pre-backup already existed; the
missing piece was retention pruning — new
`PruneOldBackups` (keep last 5 pre-deploy + 5 startup
rotations), called after successful backup/rotation.
A deploy no longer silently grows the backup folder
without bound, and the evidence of what broke survives
the deploy that follows it.

### Honest hold when all printers are offline (§F.25)

Status push top-level `all_printers_offline` bool (in
CONTRACT.json `bridge_sends` AND `sent_but_ignored` —
the dashboard doesn't read it yet, so check (A) stays
green). Bridge side: accurate offline state per printer
in every status push. Dashboard follow-up: hold jobs
with the plain reason "all printers offline" instead of
leaving them PRINTING STALE, and resume dispatch on
reconnect.

### Diagnostics bundle + config backup (contract §F.22)

New `DiagnosticsBundle.cs` — one tray click builds
`C3DBridge-diagnostics-<yyyyMMdd-HHmmss>.zip` on the
Desktop: bridge.log (REDACTED — see below),
bridge-health.json, config-scrubbed.json, status.json,
version.txt. Config scrub via `ConfigScrub.cs`
(allow-list: dashboard URL, bridge/machine identity,
auto_update, per-printer name/type/IP/serial/camera/MAC
only). The log is never copied verbatim: lines carrying
a secret marker (`dpapi:`, `bridge_key`, `access_code`,
`password`, `api_key`, `secret` spellings) are replaced
whole with "[line redacted — possible secret]" — a
secret ever written to the log must not ship in a bundle
that gets emailed (harness probe 7.01d, Dec 7, 2026).
Tray item "Diagnostics bundle…" (balloon + log, never
modal on a headless bridge). New `ConfigBackup.cs` —
export/import of the scrubbed config; import refuses
secrets (`dpapi:`, `bridge_key`, `access_code`,
`password`), refuses a missing/invalid dashboard URL,
validates shape. The tray import handler now honors a
refusal (shows the plain-words problem, does NOT restart
the relay loop or claim success). Known limitation:
import restores URL / identity / printers; slicer paths
and other fields re-fill from Configure / the dashboard
pull, per `ConfigBackup.Import`'s documented behaviour.

### Real filament used (contract §C.2)

`ReportFarmJobAsync` already sent `filament_used_g` +
`filament_used_g_basis` ("moonraker_mm" for U1; null = no
measurement — Bambu always null). V1 change: Bambu
confirmed prints now send basis `"not_reported"`
(explicit) instead of null; `MeasuredGrams` in
FarmPoller.cs returns `(null, "not_reported")` for Bambu.
Never an estimate.

### Power-loss / vanish mid-print (contract §C.2)

`MonitorFarmActiveAsync`'s offline branch reported
"failed" after 10 min — now reports `"interrupted"`
with the reason naming the last progress percent +
last-seen time. New `FarmActive` fields
(`LastProgressPercent`, `LastProgressChangeUtc`,
`StuckReported`). A printer missing from the `statuses`
dict is now treated as offline (same 10-min rule)
instead of being skipped forever. Progress is tracked
in the printing branch. Layer is NOT tracked by the
bridge today (no `layer_num` anywhere) — percent only;
layer is a V2 follow-up (Bambu MQTT `print.layer_num`
capture). Dashboard follow-up: re-queue from that point
vs restart.

### Multi-bridge slice claim

`PollSliceJobsAsync` already sends `?machine_id=`
(server filters); `PollPrintJobsAsync` (thermal) same
pattern; `machine_id` is attached to every request when
configured. The gap was the claim race:
`SlicePoller.StartSliceAsync` launched the slicer THEN
claimed "started" and ignored refusal. Fix: claim FIRST
(before `SliceEngine.Start`), abort the slice on a 4xx
refusal (dashboard already-claimed), proceed on
transport failure (job is assigned to this machine).
Farm jobs name a specific printer and only the owning
bridge dispatches (adapter lookup fails → hold
"no-printer"), so no farm-side change.

### Stuck-job flag (contract §C.2)

Printing + reported progress == 0 for ≥5 min after a
confirmed start → report status `"stuck"` once (reason
names the time); null progress never flags (can't tell).

### Tray tooltip + tray status at a glance (§F.23)

`NotifyIcon.Text` (max 63 chars) now shows the current
job (printer + file + percent) from the worker's
current-job summary, refreshed on menu open and status
cycles; the tooltip also carries bridge version +
dashboard connection state. Static
`Worker.CurrentJobSummary` + `Worker.LastStatusesSnapshot`
(the tray holds no Worker reference; the snapshot feeds
the diagnostics bundle's status.json).

### Bed-still-occupied nudge (contract §F.26)

When a finished print's bed-confirm is still pending at
30 min, ONE reminder event is reported (printer + job +
finished-at) via the `farm/printer-alert` endpoint
(event `bed_occupied`, `job_id` set). 10-min retry
backoff when delivery fails. Uses the existing
bed-clean state.

### Print-done toast

New `BridgePrintNotifier.cs` — static print-event
callbacks; the tray shows a balloon on finish / fail /
interrupted / bed-watch / no-start (printer + file +
outcome). Toast only, never a modal on a headless
scheduled-task bridge, never blocking.

### Daily farm summary (contract §F.24)

New `DailyFarmSummary.cs` — counts finishes/failures,
filament grams, downtime minutes from what the bridge
recorded; persisted `farm-summary.json` so restarts
don't lose the day; reports once daily (~06:00 local)
via the proposed endpoint
`POST /wp-json/c3d-shipping/v1/farm/daily-summary`.
Numbers only from what was recorded — no estimates.

### Slice check

The send path already verifies the downloaded file hash
(`FarmJob.FileSha256`) before upload at send time; this
build verifies the behaviour is wired and reports it as
already-built rather than adding a second check.

### Startup check (contract §F.23)

New `StartupCheck.cs` — on launch the bridge validates
its own setup (dashboard URL present and well-formed,
API key present, printers configured) and reports any
problem in plain words in the log and the tray (e.g.
"dashboard address is missing" — never a stack trace as
the only message), instead of failing quietly.

### Update channels (contract §Y)

New `UpdateChannel` config field, default `"stable"`.
The dashboard-served update check respects it
(`?channel=`); beta is what the shop tests first. The
channel is a config value, never hardcoded per install.

### Thermal printer status + retry label print (§S.6)

New `ThermalPrinterState.cs` (winspool P/Invoke
PRINTER_INFO_2 Status flags; maps to
online / offline / out_of_paper / paused / error /
unknown / not_found; never throws; non-Windows always
"unknown"). `MachineInfo.LocalPrinter` gains a `status`
field, computed at enumeration and cached by the existing
5-min LocalPrinters cache; the status push's
`local_printers` entries now carry it — never hardcoded
to any one queue. `ThermalPrintPoller.ProcessJobAsync`
now checks the printer state BEFORE the "started" claim:
if the printer is not found / offline / in error, the
job is skipped for the tick WITHOUT claiming and WITHOUT
reporting failed — it stays `pending` on the dashboard
(the poll serves pending jobs only) and is re-served
next poll, so it prints automatically when the printer
returns. Bounded: in-memory retry tracking per job id;
after 24 hours of printer-off, the job is reported
failed plainly ("thermal printer was offline for 24
hours; label not printed — retry from Settings"). If the
state check itself cannot tell (`unknown`), the print is
attempted and its own outcome decides — a status check
never blocks a print.

### Already-built items verified (no new code)

- HMS plain-language descriptions already in the status
  push (`hms_descriptions` alongside the raw codes —
  raw code is never dropped).
- Auto-pause on confident AI failure already exists,
  gated by per-job `failure_detection_auto_pause`.
  Dashboard follow-up: the global setting (propose on,
  default on per Marlena's call; the dashboard owns the
  setting name).
- `remaining_seconds` already sent in the status
  projection (dashboard display is follow-up).
- Firmware-update notice fields
  (`upgrade_new_version_state` / `upgrade_new_version`)
  already sent (dashboard display is follow-up).
- Temperatures already sent as `nozzle_temp` /
  `bed_temp` / `chamber_temp` in the status projection
  and already listed in CONTRACT.json
  `printer_fields_read` (dashboard display is follow-up).

## V2 — designed, not coded (next version)

Offline-first queue (persist fetched jobs + dispatch
while the site is down + outbox results — the only
honest call given scale: no local queue exists today,
`FarmPoller.PollAsync` returns early when the poll
fails); spool tracking; runout mid-print switch;
first-layer result (needs raw-payload evidence first);
photo per print; wear leveling (depends on V2
print-hours tracking); ship-by warning; parallel slicing
(bounded); guided first-run setup wizard; reprint
without re-slicing (bounded plate cache); cloud fallback
for Bambu (needs a Bambu account credential decision);
printer storage cleanup (needs payload evidence for SD
free space); temperature watch (threshold source must be
defined from material/printer profile, never guessed);
Wi-Fi signal (needs evidence of a live per-type source);
tray quick actions (pause/resume/cancel from tray);
maintenance hours (if not fitted into V1 — it was not);
timelapse per print (fetch printer timelapse, attach to
job record, bounded storage + retention rule); batch mode
(one file, many copies across every free eligible printer,
each copy a real job); failover for copies (depends on
batch mode; never duplicate a finished copy); disk watch
on the shop PC (warn before the slice/work drive fills,
auto-clean old sliced plates/temp files oldest-first,
never live/queued jobs; thresholds to record); targeted
recovery (restart only the dead printer connection, not
the whole bridge); chamber check for tricky materials
(warn only, never block; thresholds from the material
profile, never hardcoded guesses, record what was used).

## V3 — later

Anything left over from V2, plus the dashboard
follow-ups listed below.

## Contract

Canonical `build/CONTRACT.json` + `build/CONTRACT.md`
AND `~/workspace/bridge-machine-update/CONTRACT.json` +
`CONTRACT.md` (same additions applied to both via
`update-contract-2026.1207.1648.py` and
`update-contract-md-2026.1207.1648.py` — idempotent
scripts kept in the bridge repo root for the audit
trail):

- Status endpoint `bridge_sends` +=
  `all_printers_offline`; `printer_fields_sent` +=
  `last_known`, `offline_reason`,
  `offline_reason_unix`, `last_seen_ip`,
  `last_seen_unix`; new `last_known_fields` =
  [filaments, firmware, ip, last_seen_unix];
  `sent_but_ignored` += `all_printers_offline`,
  `filaments`, `firmware`, `last_known`,
  `offline_reason`, `offline_reason_unix`,
  `last_seen_ip`, `last_seen_unix` (dashboard doesn't
  read them yet; top-level `ip` deliberately NOT
  ignored — it IS read); `local_printer_fields` +=
  `status`.
- Job-report `values.status` += `interrupted`,
  `stuck`; `values.filament_used_g_basis` +=
  `not_reported`.
- Controls `values.command` += `scan_now` (both GET
  farm/controls and POST farm/control-report).
- New proposed endpoint entries (empty
  `dashboard_reads`, proposed notes, NO SEND_CHECKS /
  SERVE_CHECKS entries — the dashboard handlers don't
  exist yet): POST farm/printer-discovery, POST
  farm/printer-alert, POST farm/daily-summary, GET
  bridge/update.
- bridge-setup.json notes now say `dashboard_url` is
  REQUIRED since bridge 2026.1207.1648.
- CONTRACT.md prose (both copies): §F.18 network
  discovery, §F.19 offline alerts, §F.20 offline
  reason, §F.21 last-known, §F.22 diagnostics bundle +
  config backup + log-archive pruning, §F.23 startup
  check + tray status, §F.24 daily farm summary, §F.25
  honest hold when all printers offline, §F.26
  bed-still-occupied nudge, §C.2 bullet (not_reported
  + interrupted/stuck), §Y dashboard-served updates.

The two CONTRACT.md copies still diverge elsewhere
(110 diff lines, pre-existing two-way divergence: the
dashboard copy has newer §S.6, slicer_status, etc.; the
bridge copy has the Dec 7 FTPS ladder update) — the
careful merge remains separate work, do NOT blind copy.
The two CONTRACT.json copies also differ (dashboard 41
endpoints vs bridge 38 after the update) — same
additions applied to both, pre-existing differences kept.

## Verification

- Release build: 0 errors (warnings: SSH.NET package
  advisories, pre-existing). Build fixed 3 waves of
  compile errors found only by building (duplicate
  `ThermalPrinterState` record/class name, duplicate
  `_lastStatuses` field, two single-string constructors
  colliding in `DailyFarmSummary` / `LastKnownStateStore`,
  missing `PrinterAlert` record, `long` vs `long?` in the
  status projection, `AmsSlot.Slot` is a string so
  `LastKnownFilament.Slot` is a string, missing
  `C3DBridge.Printers` usings, `IReadOnlyDictionary` →
  `Dictionary` assignment, `DiagnosticsBundle.Build` /
  `ConfigBackup.Export` call-site arity, `ReportControlAsync`
  call-site arity in the scan_now handler, `IPrinterAdapter`
  has `SerialKey` not `Serial`). The tray import handler
  also had a real logic bug fixed while compiling: a
  refused import used to restart the relay loop and claim
  success anyway.
- Harness `harness/network-discovery-harness/`
  (`bash harness/network-discovery-harness/run.sh`):
  **56 passed, 0 failed, 1 skipped (of 57).** Covers:
  known-serial-new-IP is a move not a duplicate;
  unknown Bambu by SSDP is `new_printer`; non-printer
  host ignored; repeat scan sends no duplicate (24h
  dedupe); TCP-only 8883 host is `candidate` and is
  never MQTT-identified; printing-printer move never
  probed or applied; scan-now runs once then throttles
  (2 min); listener detects a newly-joined host
  (injected ARP + SSDP) and stays quiet on a repeat
  tick within 5 min; offline alerts (no alert <10 min,
  exactly one at 10 min, no re-emit inside 10 min,
  Confirm prevents re-emit, back_online after a
  confirmed alert, flapping never alerts, Seed from
  last-seen alerts immediately, no back_online without
  a confirmed alert); reason classification per probe
  outcome (no_ping / port_closed / no_messages Bambu
  and Snapmaker / unknown verified-but-offline /
  unknown rejected code); last-known survives restart,
  offline tick never overwrites, blank live field never
  clears; bundle/export contain no key material,
  import refuses secrets and missing/invalid dashboard
  URL, export/import round-trips; DashboardLink builds
  a buyer-domain URL and returns null for blank/non-http
  input; zero `creat3dworld.com` in bridge source and in
  the built DLL (only `Updater.cs` RepoOwner
  `creat3dworld` remains); thermal state on a nonexistent
  printer returns `unknown`, never throws; slice
  claim-first code-verified (claim precedes slice start,
  4xx refusal aborts); daily summary numbers exact and
  survive restart, due after 06:00 then marked reported;
  startup check is plain words for a blank URL / null
  config, clean for a valid config. The one skip is
  1.07 verified-move-applies-at-new-IP — it needs a real
  printer answering MQTT at the new address; the move
  path IS exercised (printing gate short-circuits it, an
  unverified move is refused honestly). §10 slice
  claim-first is code-verified, not runtime-tested (the
  slicer path can't run in-process on this VM); §9
  Windows spooler states only exist on Windows (only
  the Linux `unknown` leg is testable here).
- The harness caught one real bug before ship:
  `DiagnosticsBundle.Build` always reported failure
  (it read `zip.Entries.Count` while the ZipArchive was
  still in Create mode — `InvalidOperationException`),
  so the tray would have told the owner the bundle
  failed when the zip was actually written correctly.
  Fixed by counting entries in a local variable. The
  harness also caught the bundle copying `bridge.log`
  verbatim — a planted fake key reached the zip. Fixed
  by redacting secret-marker lines from the log before
  it enters the bundle (see above). Both fixes
  re-verified by the re-run: 7.01b passes, 7.01d
  confirms the secret no longer reaches the bundle.
- Contract check: **all PASS, zero FAILs**
  (`build/tools/check-contract.py --bridge-src
  ~/workspace/bridge-machine-update/src/C3DBridge
  --dashboard-src
  build/c3d-shipping-dashboard-2026.1207.2206-amazon-seo-labels-remote-hub`),
  run against the CURRENT live dashboard tree — including
  the remote-hub checks (E), which now pass because the
  hub landed in live 2206. The earlier (E) CHECK ERROR
  ("remote hub not built yet") is gone for the same reason.

## Go-live

Pushed to GitHub main. The bridge self-updates via Get
updates (dashboard-served first, GitHub fallback) and
NEVER installs while a print is running. No Action1
install, no bridge restart, no farm job touched.

## Live verification owed after deploy

- Scan-now from the dashboard once the dashboard button
  lands; confirm a known printer at a new IP reports as
  moved, not duplicate.
- Offline alert fires once when a printer goes silent
  for 10 min, and clears on reconnect.
- First label print with the thermal printer off, then
  on: the job must wait (not fail) and print when the
  printer returns.
- Diagnostics bundle from the tray: zip on the Desktop,
  no secrets inside.
- The tray "Open Dashboard" item opens the configured
  dashboard and is disabled with no URL configured.

## Dashboard follow-ups (separate work, not in this build)

Scan Now button + discovered-printer handling +
`farm/printer-discovery` handler; `farm/printer-alert`
handler; `bridge/update` version/download endpoint
(per-channel latest + download URL; zip shape = single
top-level folder with
`src/C3DBridge/C3DBridge.csproj` + installer);
`farm/daily-summary` handler; offline-alert /
offline-reason / last-known display; all-printers-offline
hold ("all printers offline" instead of PRINTING STALE,
resume on reconnect); stuck-job display; interrupted-job
re-queue vs restart decision; diagnostics bundle display;
failure-detection auto-pause global setting (propose on,
default on per Marlena's call — dashboard owns the
setting name); HMS plain-language display;
remaining-time display from `remaining_seconds`;
firmware-update notice display; "Download bridge" button
injecting `bridge-setup.json` (exact shape:
`dashboard_url` (REQUIRED), `machine_id`,
`machine_name`, `bridge_key`,
`slicer_default_locations`, at the zip top level next to
the exe); thermal printer status display (registry from
dashboard build 2026.1207.1633-label-printers);
bed-occupied nudge display.
