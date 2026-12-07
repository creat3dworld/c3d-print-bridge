CHANGES — C3D Bridge 2026.1206.2219-live-feed
=============================================================
Date: 2026-12-06. On top of 2026.1206.2214-failure-detector-early-adhesion.
Marlena, Dec 6, 2026, 22:05: "Snapshots is a thing of the past."
Build the bridge half of the live camera feed (WebRTC player +
tunnel), replacing snapshots: a per-printer live MJPEG relay on the
slice-service listener, token-authenticated, advertised per printer
on the status push as live_feed (CONTRACT.md §LIVE-FEED).

WHAT CHANGED
------------
- New src/C3DBridge/CameraRelay.cs — the relay itself:
  - Token: lowercase hex HMAC-SHA256(bridge API key,
    "live:{key}:{exp}"), exp = unix seconds, valid 900 s.
    ValidateLiveToken recomputes the HMAC, compares in constant
    time, and requires exp in the future and within 900 s.
    Anything else fails with no detail (401).
  - GET /cam/{key}/live.mjpeg (SliceService, same listener,
    port 8092, no new port, no elevation): one relay session per
    printer, shared across viewers (refcounted); the producer
    stops when the last viewer disconnects. Acquire waits for the
    first frame (up to 15 s) and returns null otherwise — a source
    that yields no frame gets 503, never an empty stream.
  - Bambu source: ffmpeg run continuously against the RTSPS URL
    (same camera-host ladder + access code as the snapshot grab),
    stdout re-framed on SOI/EOI markers; a host that yields no
    frame in 10 s is abandoned for the next host. ffmpeg resolves
    the same way as the grab, with a C3D_BRIDGE_FFMPEG override
    for the harness stub. The RTSP URL embeds the access code and
    is built in memory only, never logged; ffmpeg stderr is
    drained, never logged.
  - U1/MJPEG source: the go2rtc MJPEG proxy
    ({base}/api/stream.mjpeg?src={name}) or any plain MJPEG HTTP
    stream, re-framed from its multipart parts (Content-Length
    when present, boundary scan when not; non-JPEG parts skipped).
    DeriveGo2rtcMjpeg derives the proxy URL + stream name from a
    discovered stream URL (query src first, else last path
    segment). ProbeMjpegAsync GETs the derived URL and confirms a
    real multipart MJPEG stream (cached 10 min on success,
    2 min on failure).
  - Frames capped at camera_relay_fps (default 5, clamp 1-10):
    ffmpeg slices at that rate (-vf fps=N); the MJPEG proxy path
    drops frames above it, never queues them.
- SliceService.cs — /cam/{key}/live.mjpeg routed BEFORE the
  X-C3D-Api-Key header check (a browser <img> cannot send that
  header); token failures 401, unknown/unstreamable printer 404,
  dead source 503; "cam_live" added to /version features.
  SliceHttpTransport.cs gains a 403 reason string.
- Models.cs — BridgeConfig: camera_tunnel_base_url (""),
  camera_go2rtc_tunnel_base_url (""), camera_relay_fps (5).
  PrinterStatus gains live_feed (new LiveFeedInfo record:
  relay_path, tunnel_base, webrtc_url, webrtc_src, feed_type).
- DashboardClient.cs — PushStatusAsync projects live_feed per
  printer.
- Worker.cs — owns a CameraRelay (config + API key + source
  resolver by normalized serial key); a live-feed overlay on the
  status tick builds live_feed per printer, guarded like the
  firmware overlays (a failure never fails the tick). relay_path
  is set only when the bridge can actually stream the printer:
  Bambu needs a LAN access code AND an ffmpeg binary; the U1
  needs its go2rtc MJPEG URL to probe as a real multipart MJPEG
  stream first. webrtc_src rides even when the MJPEG probe fails
  (the WebRTC player path is independent of the MJPEG relay).
  The relay survives a listener rebuild (config reload) so
  in-flight live views keep running.
- CONTRACT.md — new §LIVE-FEED section (exact text, mirrored by
  the dashboard worker in the dashboard copy) + a live_feed row
  in the §D.2 table. CONTRACT.json — live_feed added to the
  status printer_fields_sent + a live_feed_fields list + a notes
  sentence.
- docs/camera-tunnel.md + docs/cloudflared-config-template.yml —
  Cloudflare Tunnel setup: cam.creat3dworld.com → 127.0.0.1:8092
  (the MJPEG relay, the guaranteed live path), optional
  cam-u1.creat3dworld.com → 10.0.0.231:1984 (go2rtc HTTP API,
  WebRTC signaling only). No account, subdomain, or install was
  created — the doc lists exactly what Marlena/parent must do.
- harness/camera-relay-harness/ — new harness (see SPEC).

WHAT WAS NOT DONE (by design — needs the shop PC / Marlena)
-------------------------------------------------------------
- The U1's derived go2rtc MJPEG URL was never probed against the
  real U1: there is no live U1 in this VM. The probe runs on the
  PC on the first status tick after deploy; if it fails, no relay
  is advertised for the U1 and the dashboard shows the still
  fallback (the bridge logs "[camera-relay] MJPEG probe failed
  for '<name>' ..."). The harness proves the probe logic against
  a fake MJPEG server.
- WebRTC media/ICE through the Cloudflare Tunnel is UNTESTED.
  Signaling goes over HTTP (the tunnel carries it), but the media
  is UDP/SRTP peer-to-peer ICE and no live U1 exists here to prove
  the browser and go2rtc can establish it through the tunnel. The
  MJPEG relay is the guaranteed live path and the dashboard falls
  back to it for the U1 too.
- No tunnel was created, no subdomain, no cloudflared install, no
  bridge-config values were set on the PC (see docs/camera-tunnel.md
  § Setup). No deploy, no install on 3d1PC, no live-site change.
- The real RTSPS path was never opened (no Bambu in this VM): the
  stub ffmpeg stands in for the printer. The first live view on
  3d1PC after deploy is the verification for the real RTSPS +
  go2rtc paths.

TOKEN TEST VECTOR (dashboard cross-check)
------------------------------------------
key = "test-bridge-key", printer key = "lava", exp = 1796500000
token = d6b7da8a0554ea40c87899a2e189087ac463ff0513c699c2bbdc85b6a19db93e
Harness asserts this exact value (section 1).

HARNESS
-------
harness/camera-relay-harness (bash harness/camera-relay-harness/run.sh):
59 checks, all passing. Token vector + validation cases, go2rtc
derivation cases, MJPEG probe cases, live relay through the real
SliceService on 127.0.0.1:18093 (fake MJPEG server + stub ffmpeg),
refcount sharing, relay stop on disconnect (incl. stub ffmpeg
process killed), 401/404 cases, fps clamp, live_feed JSON shape.
See SPEC § Harness for the section breakdown.

CHANGED FILES
-------------
- src/C3DBridge/CameraRelay.cs (new)
- src/C3DBridge/Models.cs (config + LiveFeedInfo + PrinterStatus.live_feed)
- src/C3DBridge/SliceService.cs (/cam route, relay wiring, cam_live feature)
- src/C3DBridge/SliceHttpTransport.cs (403 reason)
- src/C3DBridge/DashboardClient.cs (live_feed projection)
- src/C3DBridge/Worker.cs (relay ownership, source resolver, live-feed overlay)
- src/C3DBridge/Program.cs (version)
- CONTRACT.md (§LIVE-FEED + §D.2 live_feed row)
- CONTRACT.json (live_feed in printer_fields_sent + live_feed_fields)
- docs/camera-tunnel.md (new)
- docs/cloudflared-config-template.yml (new)
- harness/camera-relay-harness/ (new: Program.cs, .csproj, run.sh,
  fixtures/stub-ffmpeg.sh, fixtures/frame1.jpg, fixtures/frame2.jpg)
