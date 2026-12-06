# Bridge 2026.1206.1807-failure-detection — AI failure detection, alerts only

Marlena, Dec 6, 2026 (reversing the earlier do-not-build rule): build AI
failure detection. Alerts only to start. Auto-pause is ALSO built but must
NOT be enabled — default OFF, enabling is her call only. Per-print ignore:
once ignored, that warning never retriggers for that print. Our own
implementation from scratch — NEVER Watchtower code (Watchtower is
clean-room study only, installed on 3d1PC). Detection runs LOCALLY on the
shop PC; no cloud dependency.

## What it does, in plain words

While a print is running, the bridge takes a photo of the printer bed
about once every 2 minutes (it already took bed photos, but only while the
printer was idle — now it also takes them mid-print). Each photo is
compared on the shop PC against an early photo of the same print:

- **Spaghetti** — loose filament tangling: thin stringy bits show up where
  the print never was.
- **Detached** — the print came off the bed: the shape that was there is
  mostly gone or has moved.
- **Layer shift** — the layers shifted sideways: the shape is still there
  but its middle moved sideways.
- **Air printing** — nothing is coming out: the photo looks the same even
  though the printer says the print is further along.

When the bridge is sure, it sends an alert to the dashboard (job, printer,
failure type, confidence 0–100, the photo, progress percent). The job card
and printer card show the alert with the photo. That is all it does today:
it watches and tells you. It does not stop, pause, or touch any print
unless the auto-pause switch is turned on (see below).

## What is deliberately NOT on

- **Auto-pause is OFF.** The pause code is built and tested, but it only
  runs when the dashboard serves `failure_detection_auto_pause: true` on
  the job — a farm-wide setting that is off by default and only Marlena
  turns on. In alerts-only mode every event reports `auto_paused: false`
  and no pause call is ever made. There is no code path that pauses
  without that flag being true.
- **No cloud.** No model weights, no NuGet ML packages, no call to any
  outside service. The analysis is plain classical computer vision
  (brightness shapes on a small 64×48 grid) running on the shop PC.
- **No Watchtower code.** Written from scratch. Watchtower was study
  only.
- **No re-alerting an ignored print.** "Ignore this warning" on a job
  card sets `failure_ignored` on that job; the bridge then skips
  detection for that job entirely, forever for that print.
- **No alert on a single bad frame.** A detection only counts when TWO
  consecutive photos (about 2 minutes apart) show the same failure. One
  odd photo — the print head passing through, a flicker — never alerts.
- **No alert without a baseline.** The first photo of a print only becomes
  the thing later photos are compared against; it can never itself alert.

## How it works (for the next build)

- `FailureDetector.cs` — pure analysis, no network/printer/dashboard/clock
  except what the caller passes. Works on a decoded brightness grid, so a
  trained local model can replace this classical analysis later behind the
  same `IFailureDetector` interface — `FailureWatch` never sees the
  difference.
- `FailureFrame.cs` — thin JPEG → 64×48 brightness grid step
  (System.Drawing, Windows only at runtime; an undecodable frame is
  skipped, never evidence).
- `FailureWatch.cs` — per-print orchestration: ignore check, two-frame
  confirmation (in the detector), one report per failure type per job per
  10 minutes, auto-pause gate (flag true + once per job+type), and the
  dashboard report. Decode/report/pause are injected, so it runs offline
  in the harness with fakes.
- `DashboardClient.ReportFailureDetectionAsync` — POST
  `/wp-json/c3d-shipping/v1/farm/failure-detection` with the exact contract
  keys (`job_id`, `printer_name`, `printer_ip`, `printer_type`,
  `failure_type`, `confidence`, `detected_unix`, `progress_percent`,
  `snapshot_base64`, `snapshot_source`, `auto_paused`). The snapshot is
  validated before sending (Base64 JPEG, 100 bytes–2 MB, SOI marker).
- `Models.cs` — `FarmJob.FailureIgnored` and
  `FarmJob.FailureDetectionAutoPause` as named properties (missing fields
  default false: detection on, never pauses).
- `Worker.CapturePrintSnapshotsAsync` — the new print-watch path: for each
  farm job whose print confirmed started and whose printer is
  live-printing, at most once every 2 minutes per printer, same
  chamber/cavity light ensure and camera ladder as the bed path. The bed
  path (`CaptureBedSnapshotsAsync`) is untouched — idle-only stays.
- `FarmPoller.ActivePrintingJobs()` — the live active-print tracking the
  watch reads (the same `_activeFarm` the monitor resolves finishes and
  failures from).
- A 404 from the failure-detection route latches reporting for 10 minutes,
  like the bed-snapshot route.

## Known limits (honest ones)

- A printer with no working camera gets no detection for its prints — no
  photo, no verdict, no false alarm. (Camera failures already surface
  through the bed-snapshot path while idle.)
- The first photo of a print becomes the baseline, so a failure that
  already happened before the bridge first saw the print is the baseline
  and will not alert. Detection starts from the first photo the bridge
  takes, not from layer one.
- A print that fills the whole camera frame edge to edge leaves no bed
  border to measure against, so the shape test degrades. A very small
  just-started print (under ~20 grid pixels) never alerts.
- The two-frame rule means the earliest an alert can fire is about 2
  minutes after the failure first appears, and repeat alerts for the same
  failure type on the same job come at most every 10 minutes.
- Spaghetti vs. a legitimately lacy/stringy model is a judgment call the
  classical test can get wrong — that is why this build is alerts-only.

## Verify

- `dotnet build -c Release`: 0 errors. 1 warning, pre-existing
  (FarmPoller.cs CS8602, was already there at 1806; this build only moved
  its line number).
- New harness `harness/failure-detection-harness/`: **39/39** — good print
  never alerts; spaghetti / detached / layer_shift / air_printing each
  alert with the right type; a single bad frame does not alert; no
  baseline never alerts; an ignored job produces no report and no pause;
  auto-pause OFF reports `auto_paused=false` with zero pause calls;
  auto-pause ON pauses exactly once and reports `auto_paused=true`;
  same-type dedupe (10 min), different-type still reports, refused
  report retries.
- Regressions: update-notify harness **49/49** (its version-pinned
  fixtures were re-pinned for the 1807 running version — the same
  mechanical update the 1806 build did to the 1805 harness; verified
  49/49 at 1806 before the re-pin, so the 14 failures seen mid-build were
  pinning, not a behaviour change); queue-clearing harness **104/104**.
- Contract check vs dashboard
  `2026.1206.0378-failure-detection`: **32 passed, 1 failed**. The
  failure-detection send (`POST .../farm/failure-detection`) PASSES and
  the farm-jobs serve (`failure_ignored`,
  `failure_detection_auto_pause`) PASSES. The one FAIL is unrelated and
  pre-existing: `toolhead_corrections` on machine-config, a contract
  entry for the in-flight 0379-u1-rfid-correction / bridge
  1808-u1-rfid-hardening build — neither the bridge model nor the
  dashboard handler serves it yet. Not touched by this build; the
  coordinator runs the final combined check.

## Live checks still owed (with it live)

- A real failed print alerts with a photo and never pauses.
- Ignoring it on the job card silences it for that print.
- Auto-pause stays off until Marlena enables it.
