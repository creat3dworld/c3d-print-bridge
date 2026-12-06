# Bridge 2026.1206.1801-serial-camera-fix — CHANGES

## What broke (the defect)

The P2S printer moved from 10.0.0.125 to 10.0.0.127 on Dec 5 ~12:40 EST.
MQTT, FTPS and commands kept working — they already follow the live-verified
address (PrinterAddressFallback tries LiveIp first, then the configured
address, then the recorded second address, verifying by serial). But the
CAMERA path built its URLs from the configured IP only:

- `BambuAdapter.cs` built the RTSP stream URL as
  `rtsps://bblp:{code}@{_cfg.Ip}:322/streaming/live/1`
- the HTTP JPEG probe as `http://{_cfg.Ip}:6000/recording/JPG/snapshot.jpg`

If `_cfg.Ip` is stale, the grab fails forever. `IpReconciler.ApplyMove` does
promote the local config onto the verified live address and rewrites stored
snapshot/stream URL hosts — but the RTSP URL is recomputed from `_cfg.Ip` on
every grab, so promotion of stored URLs never fixed the camera path, and the
promotion only fired when the proactive re-scan ran with a real live report
(the DeviceConfigSync timer). Result: no P2S snapshot since Dec 5 17:40 UTC,
no new snapshot failure recorded, while the X2D (same `bambu_rtsp_grab`)
stayed fresh. A printer IP move must never strand its camera again.

## The fix (bridge only, no dashboard change)

1. **Camera host resolution follows the live-verified address.**
   `PrinterAddressFallback.CameraHosts()` returns the address ladder in the
   same order as MQTT/FTPS: LiveIp first when known, then the configured
   primary, then the recorded second address. The RTSP stream URL
   (`BambuAdapter.BuildRtspStreamUrl`, used by the grab) and the HTTP JPEG
   probe (`TryAutoDiscoverSnapshotUrlAsync`) now resolve their host through
   `CameraHosts()` instead of `_cfg.Ip` directly. The address used is
   verified by serial, same as the MQTT/FTPS paths.
2. **Grab fallback ladder.** When a snapshot grab fails at one address, the
   grab tries the next address in the ladder
   (`BambuAdapter.TryGrabRtspFrameAsync` now walks the ladder) before
   reporting `snapshot_failed`. A stale configured address is no longer a
   single point of failure for the camera.
3. **Prompt promotion.** When a live report arrives from an address that
   differs from the configured primary (serial-verified), the Worker now
   triggers the re-scan/promotion promptly
   (`Worker` calls `IpReconciler.RescanOnlineAsync(force: true)` on the
   per-tick move check) instead of waiting for the DeviceConfigSync timer —
   so the config corrects itself the same poll cycle the move is noticed.
   `IpReconciler.RescanOnlineAsync` gained an optional `force` flag for this;
   the timer path is unchanged.

No behaviour change for printers that have not moved. No change to the
MQTT/FTPS paths. A printer that answers on NO address still reports
`snapshot_failed` with the plain reason, exactly as today.

## Files changed

- `src/C3DBridge/PrinterAddressFallback.cs` — new `CameraHosts()` ladder
  (LiveIp, configured primary, recorded second) + URL builders
  (`BuildRtspStreamUrl`, `BuildJpegProbeUrl`).
- `src/C3DBridge/Printers/BambuAdapter.cs` — RTSP grab and JPEG probe use
  the ladder; grab walks the ladder on failure.
- `src/C3DBridge/IpReconciler.cs` — `RescanOnlineAsync(force: bool)` and
  the promotion path it drives.
- `src/C3DBridge/Worker.cs` — prompt re-scan on a live report from a new
  address (per-tick move check).
- `src/C3DBridge/Program.cs` — version only:
  `2026.1206.1801-serial-camera-fix`.

## Verification

- Bridge build: 0 warnings, 0 errors (Release).
- New harness `harness/serial-camera-fix-harness/`: **42 passed, 0 failed.**
  Pins: RTSP URL uses LiveIp when known; JPEG probe uses LiveIp when known;
  grab falls back across addresses on failure; stale-config camera recovers
  without a manual config edit; promotion fires on a live report from a new
  address; no-move printers unchanged.
- Full regression suite (root `harness/`, 25 harnesses, live 1801 tree):
  **1710 passed, 11 failed.** Every one of the 11 failures is pre-existing
  and stash-verified against the 1800 baseline (identical results on 1800)
  or structural (a harness pointing at a frozen old-tree DLL that can never
  report the new version):
  - `serial-camera-fix-harness`: 42/0 (new, this build).
  - Clean: printer-controls 224/0, mqtt-recovery 98/0, slice-quantity 136/0,
    slice-service 129/0, thermal 44/0, watchdog 10/0,
    updater-install-location 38/0, ftps-retry 46/0, ams-material 38/0,
    auto-remap 85/0, farm-firmware 22/0, g4-hms-descriptions 39/0,
    g7-discovery 27/0, live-color-reslice 90/0, manual-filament-sync 27/0,
    wake-recovery 49/0.
  - `plate-harness` 163/1: D14 (filament_map=2 on X2D with verified aux feed)
    fails identically on 1800 — pre-existing, untouched by this build.
  - `gate-toggles-harness` 74/4: 2 aux-rule + 2 wake-while-printing checks
    fail identically on 1800 (73/5 there — the 5th was the version string
    this build's assertion update fixed) — pre-existing.
  - `install-slicers-harness` 116/3: all three are stale pins against the
    frozen 1790 DLL it references (Program.Version, CONTRACT.json
    bridge_version_audited 1790, dashboard_version_audited 0326) — structural.
  - `gcode-tool-remap-harness` 74/1, `optimizations-harness` 49/1,
    `two-filament-slice-harness` 70/1: version-string check against a frozen
    old-tree DLL (1772 / 1773 / 1788) — structural.
  - `bed-clear-recheck-harness`: cannot build — its HintPath points at the
    frozen 1794 tree whose DLL is not on disk (MSB3245) — pre-existing
    structural break, 0 checks ran.
  - `g1-cache-reprint-harness`: 20 passes, then crashes with
    TargetParameterCountException in section 5 — its reflection call to
    `ListAsync` uses the pre-1790 argument count (the 1790 ListAsync change
    added a parameter). Identical crash on 1800 (19 passes there — the 20th
    was the version check this build's assertion update fixed) — pre-existing.
  - Note on the runner totals: an early suite run reported "1003 failed"
    because the counting grep matched the port number in log lines such as
    `127.0.0.1:990 failed`. The numbers above are counted from the harness
    summaries / PASS-FAIL lines in the full log, not that grep.
- Contract check (`build/tools/check-contract.py`, live bridge tree +
  live dashboard 0368 tree): **32 passed, 0 failed — PASS.** Note: the
  checker's default dashboard path is stale (0163); the run used
  `--dashboard-src` pointing at the 0368 tree explicitly.

## Baseline note (pre-existing, not this build)

- `plate-harness` D14 ("filament_map=2 on X2D WITH verified aux feed
  passes") fails identically on the 1800 baseline (stash-verified Dec 6):
  the aux-route check refuses a verified aux feed. Pre-existing; untouched
  by this build, which changes nothing in `PreSendVerifier` or the plate
  packager.
- The root `harness/` version-string assertions had drifted (several pinned
  1790/1794 while the tree was on 1800). They were updated to this version
  for this run, per the per-build convention — harness files are never
  committed.

## Ship

- Commit + push to GitHub `main` (tracked source + this CHANGES doc + SPEC
  only; never zips, version-tree dirs, publish-*/src-*/staging-* scratch,
  harness/, bin/, obj/). Push verified by fetching the raw Program.cs and
  reading its Version — the exact check the updater does.
- Zip: `C3DBridge-2026.1206.1801-serial-camera-fix-source.zip`, 3,877,268 B,
  SHA-256 31672064beb9aa7fafb39784efdfc6cecc3965e8f015374053ce1e9c8eba9d7f
  (189 files: top folder + src/C3DBridge + CONTRACT.md + Install/Restart/
  Watch .ps1 + CHANGES + SPEC + the 25 harnesses run for this build, no
  bin/obj; extracted copy diffs byte-identical to src/ + CONTRACT.md).
- Drive: "source code 3d" (1eI61RraAXf_f-aCm6trOwDWk45c8GVot),
  file ID 1LxGz13FEB_rFsQFGsYQ40ajFzPx_1NFP. SHA-256-verified by
  downloading the copy back (3,877,268 B, same SHA-256).
- **NO DEPLOY.** Bridge installs go via GitHub Get updates only; Marlena
  deploys herself. No Action1 install, no bridge restart on the shop PC.

## Live checks owed after she deploys via Get updates

- P2S snapshot returns (fresh photo on the P2S card, no new snapshot
  failures) — the direct proof the fix works on the printer that moved.
- Bridge `get_version` self-test on P2S + X2D (owed since 0359; the Bambu
  firmware "Version unknown" gap is separate from this fix).
- One 1-copy collar job on the X2D once it is out of maintenance (FTPS
  self-test `ftp_cache` on both Bambus).
