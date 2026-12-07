# Live camera feed — Cloudflare Tunnel setup

Bridge build: 2026.1206.2219-live-feed (CONTRACT.md §LIVE-FEED).
Marlena approved the live feed Dec 6, 2026, 22:05: "Snapshots is a thing of the past."

## What this is

The bridge serves a live MJPEG relay per printer on its own slice-service
listener: `GET /cam/{printer-key}/live.mjpeg?token={token}&exp={exp}` on
port 8092 (same listener as the slice service — no new port, no elevation).
The dashboard builds that URL as
`{tunnel_base}{relay_path}?token={token}&exp={exp}` and shows it in the
printer card. The tunnel makes the bridge's port 8092 reachable from the
browser without opening a firewall port or exposing the shop LAN.

Two hostnames:

| Hostname | Points at | What it carries |
|---|---|---|
| `cam.creat3dworld.com` | `http://127.0.0.1:8092` on 3d1PC | The MJPEG relay — **the guaranteed live path**. |
| `cam-u1.creat3dworld.com` (optional) | `http://10.0.0.231:1984` (the U1's go2rtc HTTP API) | WebRTC signaling only, for the U1's native WebRTC player. |

**WebRTC media/ICE through the tunnel is UNTESTED.** go2rtc's WebRTC
signaling goes over HTTP (which the tunnel carries fine), but the media
itself is UDP/SRTP peer-to-peer ICE — whether the browser and go2rtc can
establish that through a Cloudflare Tunnel was not proven in this build,
and there is no live U1 in the build VM to test it against. The MJPEG
relay is the guaranteed live path: it is plain HTTP over the tunnel and
works for every printer (Bambu via ffmpeg, U1 via the go2rtc MJPEG proxy).
If the WebRTC player cannot connect through the tunnel, the dashboard
falls back to the MJPEG relay for the U1 too — the relay is the live view
either way.

## How the bridge advertises the feed

On every status push (~30 s) the bridge sends per printer:

```json
"live_feed": {
  "relay_path": "/cam/lava/live.mjpeg",
  "tunnel_base": "https://cam.creat3dworld.com",
  "webrtc_url": "https://cam-u1.creat3dworld.com",
  "webrtc_src": "camera",
  "feed_type": "webrtc"
}
```

- `relay_path` is `""` when this bridge cannot stream the printer (Bambu:
  no LAN access code, or no ffmpeg on the PC; U1: the go2rtc MJPEG probe
  failed). The dashboard then shows the honest still fallback — never a
  fake live view.
- `tunnel_base` / `webrtc_url` are `""` until the two values below are put
  in `bridge-config.json`. With an empty `tunnel_base` the dashboard shows
  the still fallback even when a relay path is advertised — it never
  embeds a LAN feed URL.
- `feed_type` is the printer's native feed type: `webrtc` (U1),
  `rtsp` (Bambu), `mjpeg`, or `none`.

Auth: the token is lowercase hex
HMAC-SHA256(bridge API key, `"live:{printer-key}:{exp}"`), `exp` = unix
seconds, valid 900 s. The bridge recomputes the HMAC, compares in
constant time, and requires `exp` in the future and within 900 s. No
token, no stream — the relay endpoint is never open.

## Setup — what Marlena / the parent agent must do

Nothing in this section is done by the bridge build. Each step is a
human step on the shop PC or in the Cloudflare dashboard.

### 1. Cloudflare account + the two DNS hostnames

- A Cloudflare account that manages DNS for `creat3dworld.com` (the
  domain already lives on Cloudflare — the site is served through it).
- In Cloudflare Zero Trust → Networks → Tunnels, create a tunnel
  (name it e.g. `c3d-cam`). Cloudflare shows a Tunnel ID and a
  credentials file.
- Add two public hostnames on that tunnel (or, equivalently, two CNAME
  DNS records pointing at the tunnel):
  - `cam.creat3dworld.com` → the tunnel
  - `cam-u1.creat3dworld.com` → the tunnel (only needed for the U1
    WebRTC player; skip it if the MJPEG relay is enough)

### 2. cloudflared on 3d1PC, as a service

- Download `cloudflared` for Windows (64-bit) from Cloudflare and
  install it on 3d1PC.
- Log in / authenticate it against the tunnel from step 1
  (`cloudflared tunnel login`, then `cloudflared tunnel create` if the
  tunnel was not created in the dashboard — either order works, the
  tunnel ID is what matters).
- Copy `docs/cloudflared-config-template.yml` to the cloudflared config
  location on 3d1PC and fill in the Tunnel ID + credentials-file path.
  The template routes `cam.creat3dworld.com` → `http://127.0.0.1:8092`
  and `cam-u1.creat3dworld.com` → `http://10.0.0.231:1984`.
- Install it as a Windows service so it survives reboots
  (`cloudflared service install`), then start it and check
  `cloudflared tunnel info` shows the tunnel connected.

### 3. Two values in bridge-config.json (on 3d1PC)

Targeted edits only — never a full round-trip rewrite of the file
(the file holds DPAPI-protected access codes). Add / set:

```json
"camera_tunnel_base_url": "https://cam.creat3dworld.com",
"camera_go2rtc_tunnel_base_url": "https://cam-u1.creat3dworld.com"
```

(Leave the second one out, or `""`, if the U1 WebRTC hostname was
skipped — the MJPEG relay does not need it.) No bridge restart is
needed for these two: the Worker reads them from the live config on
every status tick. `camera_relay_fps` (default 5, clamp 1–10) is
optional — set it only to change the relay frame rate.

### 4. Verify

- On the dashboard, a printer card with a live feed shows the live
  view; a printer with `relay_path: ""` (or an empty tunnel base)
  shows the still fallback.
- Direct check (from any browser): open
  `https://cam.creat3dworld.com/health` — it answers the slice-service
  health JSON with no auth. Then open a live URL from a printer card;
  without a valid `token`/`exp` it answers 401.
- Bridge log lines to expect: `[camera-relay] Live view started for
  '<key>'` / `Live view ended for '<key>'`, and (U1 only)
  `[camera-relay] MJPEG probe failed for '<name>' ...` when the go2rtc
  MJPEG proxy does not answer — that means the relay is not advertised
  for the U1 and the dashboard falls back to stills. Check that go2rtc
  is running on the U1 (port 1984) before anything else.

## Security notes

- The relay is token-authenticated per printer, per 900-second window.
  The token is an HMAC of the bridge API key — the key itself never
  leaves the PC or the dashboard server.
- The tunnel exposes ONLY the bridge's port 8092 (and, optionally,
  go2rtc's port 1984 on the U1). Nothing else on the shop LAN is
  reachable through it.
- The bridge never logs a relay URL, a token, an access code, or
  ffmpeg's stderr (which echoes the RTSP URL).
- The tunnel does not change the bridge's own auth: the slice-service
  routes still need `X-C3D-Api-Key`, and `/health` / `/version` stay
  unauthenticated, exactly as before.
