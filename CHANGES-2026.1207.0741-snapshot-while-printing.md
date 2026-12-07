# CHANGES — Bridge 2026.1207.0741-snapshot-while-printing

## The live report (Dec 7, 2026, 07:37 EST)

Marlena, with a screenshot: on the P2S card the snapshot read
"Snapshot — stale, taken 2026-12-07 00:08:58 UTC (745m ago). Not
live. Request a fresh snapshot below." Clicking "Request fresh
snapshot" did nothing, and clicking the picture showed no live
feed. The P2S was PRINTING the alphabet job (started 07:18:58,
473 minutes).

The live-feed half is a separate, known gap and is NOT fixed
here: the dashboard only builds a live MJPEG URL when a tunnel
exists, and the Cloudflare tunnel is not set up (that needs
Marlena's Cloudflare account — a separate decision). This build
fixes the SNAPSHOT refresh, which is the part that should have
worked without a tunnel.

## Root cause (proven from the code, not guessed)

The dashboard button was fine. "Request fresh snapshot" records
the request (`ajax_farm_request_snapshot` / `farm_camera_refresh`
→ `C3D_Farm::request_camera_refresh`, which stores
`$r[$ip] = time()`), the dashboard's `rest_camera_refresh` route
serves requests younger than 10 minutes, and the bridge polls
`farm/camera-refresh` every tick (`DashboardClient.cs:1308`).
The "waiting for fresh snapshot" state also exists
(`camera_refresh_waiting_for`, used by the card and the viewer).

The break was bridge-side, in `Worker.CaptureBedSnapshotsAsync`:
the loop skipped any printer whose live state was not "idle"
BEFORE it even looked at the refresh request. So while the P2S
printed, the request was recorded by the dashboard, polled by
the bridge, and then silently dropped — the refresh-request
check was unreachable for a printing printer. The automatic
once-a-minute cadence is also idle-only by design (a bed picture
is only bed-vacant evidence when the printer is idle), and the
refresh path inherited that gate by accident of ordering.

## Fix

In `CaptureBedSnapshotsAsync`, the refresh-request check now
runs BEFORE the idle gate. An explicit admin refresh request is
served in ANY printer state (idle, printing, paused, or no live
status at all). The automatic once-a-minute cadence stays
idle-only.

The gate is extracted as a public static decision function so
the harness tests the real logic (no `InternalsVisibleTo` in
this repo; harnesses use public members only):

`Worker.ShouldAttemptBedSnapshot(state, refreshRequested,
lastAttempt, now)` — refresh requested → attempt; otherwise
only an idle printer past its 1-minute throttle is attempted.
A refresh request still bypasses the throttle exactly once, and
still marks itself served when first seen, as before. The push
now reads `live?.CameraAvailable ?? false` because `live` can
be null when a refresh is served with no live status.

No live-feed / tunnel code was touched. No dashboard change —
the button was not broken.

## Bed safety (checked, not assumed)

A printing snapshot cannot be misread as vacant-bed proof:

- The bridge never sends `bed_vacant`, here or anywhere else.
- The dashboard's `confirm_bed_from_view` requires the job
  queued/paused, the printer `idle` at confirm time, a fresh
  snapshot, and the admin attesting from the image itself — and
  a printing snapshot shows the print on the bed, so no one can
  honestly attest "clearly empty" from it.
- The auto bed check compares against a human-verified
  empty-bed reference; a printing snapshot mismatches and the
  check HOLDS, never passes.
- Bambu jobs don't even get a manual confirm prompt (the bed
  line is read-only; the printer checks its own bed at print
  start).

The printing snapshot is a view only — which is exactly what
Marlena asked for (to watch the print).

## Verification

- New harness `harness/snapshot-while-printing-harness/`:
  **25 passed, 0 failed** (run twice, second run after a doc
  edit). Section A proves a refresh request is attempted while
  printing, paused, or with no live status; Section B proves
  the automatic cadence is unchanged (printing/paused/no-status
  without a request is skipped, the 1-minute throttle still
  applies, the idle check is case-insensitive); Section C proves
  the REAL `BambuAdapter.TryGetSnapshotAsync` returns the exact
  camera frame against a stub HTTP camera on loopback —
  byte-identical to the fixture, valid JPEG (SOI/EOI markers,
  7,253 bytes), with no printer state involved at all (the
  method takes only a `CancellationToken`). The fixture is a real
  320x240 photo-like JPEG (gradient + blocks, 22,406 unique
  colours), so byte-equality proves a real camera image, not a
  blank or placeholder. A 404 camera path returns null with a
  recorded reason — never a faked image.
- The print-watch path (`CapturePrintSnapshotsAsync`) already
  calls the same `TryGetSnapshotAsync` on printing printers
  every 2 minutes on the live farm — the grab working while
  printing is proven in production, not just in the harness.
  The RTSPS/ffmpeg ladder (used when no HTTP JPEG URL is set)
  is not exercised by the harness; the first "Request fresh
  snapshot" tap on a printing P2S after deploy is the live
  verification for it.
- Release build: 0 errors (5 pre-existing warnings: SSH.NET
  advisories, one FarmPoller null-deref).
- Contract check: **33/33 PASS** against dashboard
  2026.1207.0725-bridge-errors-left.

## Delivery

Pushed to GitHub `main` as `2026.1207.0741-snapshot-while-printing`.
The bridge self-updates via Get updates and NEVER installs while
a print is running, so this goes live when the printer is next
idle (or when Marlena taps Get updates) — it does NOT interrupt
the alphabet print. No Action1 install, no bridge restart, no
farm job touched.

## Known follow-up (not in this build)

The dashboard's `farm_camera_refresh` redirect message still
says "A new image appears only when the bridge fetches and
pushes one (idle printers only, at most once a minute)." That
parenthetical is now stale for refresh requests — a
comment/message-only dashboard cleanup for a later build. The
behaviour is correct; only the wording lags.
