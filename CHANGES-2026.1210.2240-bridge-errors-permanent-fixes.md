# Bridge 2026.1210.2240-bridge-errors-permanent-fixes

Permanent bridge half of the bridge-errors fixes (dashboard half is a
sibling build; contract §E.2a is shared verbatim). No deploy in this
build — commit, push, package only; release is via the dashboard
(Stable) + bridge Get updates on 3d1PC.

## B1 — result.json is the slicer's real verdict (SliceEngine)
- Non-zero Bambu exits now read OutDir/result.json FIRST (message /
  plate_index / layer_height / wall_loops). Empty-plate message
  (empty / no object fully inside) → `slice_empty_plate`, kind bed,
  no retry, reason = the result.json message verbatim + plate number
  + "layer_height 0.0 / wall_loops 0 confirms nothing sliced" when
  those stats are zeroed.
- -100/-101 ladder: a message naming a setting out of range reuses
  the clamp-and-retry path; generic "Failed slicing the model" →
  `slice_model_failed`, kind error, no retry, reason carries the
  result.json message + "verify all plates in Bambu Studio".
- No result.json and no output → `slice_slicer_fault`, one fresh-dir
  retry exactly like the AV retry. Second AV crash →
  `slice_slicer_crash` with a quarantine flag (no third attempt on
  the same file+preset fingerprint in this bridge run).
- Failure reasons now carry the slicer exe version + SHA-256 (first
  12 hex) of the printer and process presets, so the next -100/-101
  is diagnosable without a PC trip.
- Failed slice reports ship `error_code` + `exit_code` + `slicer` +
  `result_message` (contract §E.2).

## B2 — access-violation retry in a fresh dir (SliceEngine)
- The AV retry now runs in a FRESH temp work dir with a FRESHLY
  copied process preset (re-run PrepareProcessPreset; never reuse
  the old WorkDir / preset copy). Available once per slice even
  after a clamp retry (the old Attempt == 1 gate is gone); never
  twice, never on a quarantined fingerprint.

## B3 — empty-plate / plate-fit pre-check (Inspect3mf + SlicePoller)
- Inspection now carries per-plate placed bounds: Metadata/plate_N.json
  bbox_objects when present (already plate-frame), else 3D/3dmodel.model
  vertices + build-item transforms with the plate-grid offset
  (307.2 mm pitch, plate 1 at the origin — same rule as
  tools/3mf-to-stl.py). Compared against the printer preset's
  printable_area before the slicer runs, on the Bambu/Orca path
  including quantity 1. Refusals: `slice_empty_plate` with the spec
  wording, `slice_plate_too_big` when the plate exceeds the bed.
  Unknown bounds or an unreadable preset stay fail-open.

## B4 — stale-script gate (SliceService, SliceEngine, BridgeScriptsSync)
- SliceService.ProcessJobAsync now calls EnsureCurrentAsync before
  PrepareEngineInputAsync (same gate as the poller).
- Convert3mfToStlAsync verifies capability BEFORE running: the local
  script text must contain the flags the call needs (--plate,
  --item-object-id, --bed); if absent, SyncAsync + re-check once,
  then fail with `slice_scripts_stale`.
- BridgeScriptsSync compares per-script SHA-256 from the
  bridge_scripts envelope rather than trusting the integer
  scripts_version alone (the dashboard only bumps it on activation).
- After a sync, VerifyRequiredFlags blocks the job with "bridge
  scripts are stale — update pending" (job stays queued, no slice
  failure recorded) instead of slicing on a stale script.
  Genuinely unreachable dashboards stay fail-open.

## B5 — chunked slice upload (DashboardClient + SlicePoller)
- New ReportSliceChunkAsync (POST /farm/slice-chunk, 10-minute
  client). Files > 64 MiB stream in 8 MiB decoded chunks (FileStream,
  no ReadAllBytes, no whole-file base64 string); the final chunk
  carries the §E.2 extras (thumbnail, gram plan, declared_*,
  plate_type, expected_filaments). Resume from the first unacked
  chunk after a transport failure (0/5xx only); chunk 0 never
  re-sent unless a fresh attempt starts (fresh upload_id nonce per
  attempt); a missing index reported at finish is resent alone.
  A 4xx refusal fails honestly. A 404 falls back to single-shot
  ≤ 64 MiB and fails honestly above it. The old ":1005/:1206"
  fail-fast ("over the report cap. Failed; nothing attached.") is
  gone for both the G-code and plate paths. ≤ 64 MiB single-shot
  reporting is untouched.

## B6 — light verification (BambuAdapter)
- The verify fetch drops the first message after subscribe (the
  broker's retained pre-command report) and accepts a report
  carrying lights_report even when it fails the AMS liveness bar
  (empty AMS / external-spool-only printers never yield a "live"
  report). Scoped to the verify fetch ONLY — global IsLiveReport
  is unchanged. Up to 3 fetch attempts with 2 s gaps; the final
  attempt runs the 20 s recovery wait first. The four failure
  branches stay distinct: publish-failed / no-report /
  no-lights_report / still-on.
- STILL OWED from the PC: the DebugCapture lights payloads
  (before/after lights_off on P2S + X2D) to confirm whether P2S/X2D
  firmware emits lights_report at all.

## B7 — light publish timeout (BambuAdapter)
- PublishCommandToAsync now has a 10 s per-attempt connect timeout;
  a black-holed address can no longer stall the per-printer command
  queue unboundedly.

## B8 — snapshot (BambuAdapter + LastKnownStateStore)
- The learned LiveIp is persisted to printer-last-known.json on
  first live report (RecordLiveIp) and seeded back at construction,
  so a bridge restart does not revert to the stale configured
  primary (P2S .125 → .127).
- RTSP grab logs which hosts were tried and which stage failed per
  host (connect / TLS / timeout / exit code, elapsed only) — never
  raw ffmpeg stderr and never the URL. Total ladder budget capped
  at 60 s.
- The :6000 HTTP JPEG probe is skipped on P2S/X2D (model-gated;
  the endpoint is proven absent on both) — one-per-run debug log.

## B9 — U1 stale snapshot (Worker)
- ReportSnapshotFailureAsync no longer reports the P4 freshness
  guard as snapshot_failed: a "stale" reason is skipped (logged
  once per printer). STILL OWED from the PC: the keepalive-restart
  investigation (why the monitor session restarts that often).

## B10 — farm poll 404s (DashboardClient + FarmPoller)
- "Not installed yet" is now said only when the 404 body carries
  WordPress's rest_no_route code; otherwise the problem logs the
  URL + status + a body snippet. The farm poll failure logs once
  per outage (same text, or 10 minutes) instead of every tick.
  No latch change: the farm poller keeps polling and recovers on
  its own. Root cause of the Dec 10 17:10 404s is most probably the
  deploy window (plugin deactivated during replace), not version
  skew.

## B11 — toolhead correction probe (SnapmakerAdapter)
- WriteToolheadCorrectionAsync probes /printer/gcode/help for
  SET_PRINT_FILAMENT_CONFIG first (same pattern as the AUTO_FEEDING
  probe) and skips-and-logs-once when absent. FORCE=1 is NOT
  dropped — whether the firmware rejects FORCE=1 needs the 400
  body from bridge.log on the PC, still owed.

## B12 — stale completion (FarmPoller + FarmActiveStore)
- Active-farm state (job id, printer, PrintConfirmed) is persisted
  to farm-active.json and resumed after a bridge restart. On
  startup and each poll the bridge reconciles: a job the dashboard
  still shows printing on this bridge's printers, whose printer is
  idle, gets "finished" re-sent (and feeds _lastFinishedByPrinter
  for the bed-occupied nudge). A failed finished report is now
  logged instead of silently relying on the outbox.

## B13 — contract
- CONTRACT.md gains §E.2a (chunked slice report) verbatim and the
  §E.2 failed-report fields (error_code / exit_code / slicer /
  result_message). The stale "no separate error_code field" sentence
  is updated.

## Verification
- dotnet build Release: 0 errors, 5 warnings (pre-existing: 4x
  NU1903 SSH.NET advisories + 1x FarmPoller CS8602 — none new).
- Harness harness/bridge-errors-permanent-fixes-harness: see
  run.sh (checks per fix B1–B12).
- check-contract.py: run against the live bridge tree; see the
  release report for the §E.2a result (the dashboard half lands
  in parallel).
