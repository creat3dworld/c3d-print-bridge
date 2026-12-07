CHANGES — C3D Bridge 2026.1206.2307-ftps-handshake
================================================
Date: 2026-12-06. On top of 2026.1206.2219-live-feed.
Incident: FTPS upload to BOTH Bambu printers broken since
Nov 25, 2026. Three Dec 6 failures on the P2S (10.0.0.127:990)
— 09:57:56 farm_1796524934_4081, 10:45:16
farm_1796571042_7751, 11:14:11 farm_4081 — all on pre-1803
code. Both upload rungs failed at the CONTROL-channel TLS
handshake, before any FTP command: curl/schannel
SEC_E_INVALID_TOKEN (0x80090308, exit 35) and the built-in
SslStream "Cannot determine the frame size or a corrupted
frame was received" (AuthenticationException). Bridge 2112
(capture-only, live on 3d1PC now) proved both rungs fail
identically; the live test of this fix happens after Marlena
taps Get updates.

DIAGNOSIS (proven from the evidence, not guessed)
--------------------------------------------------
1. THE FAULT IS THE PRINTER'S FIRST BYTES ON PORT 990, NOT
   ANY CLIENT STACK. The .NET error means the first bytes off
   the wire are not a TLS record at all (content-type byte not
   20-23). A TLS version/cipher/SNI refusal would arrive as a
   parseable TLS alert record — a different error. Only
   non-TLS bytes first fit BOTH error strings. The only
   non-TLS bytes an FTP server sends at connect time are the
   plaintext greeting ("220 ..."): the printers' 990 server
   sends a plaintext greeting before TLS — explicit-FTPS
   behaviour on the implicit port.
2. THE SAME CLIENT STACK WORKS ON THE PRINTERS' OTHER PORT.
   The same SslStream stack with the same TLS 1.2 pin works
   live to the same printers' MQTT port 8883 (live AMS data).
   Only port 990's first bytes differ.
3. CORRECTION TO THE 1799/1803 READINGS. (a) The "fault is in
   curl's Schannel backend" claim is refuted: the built-in
   SslStream rung fails at the same handshake. (b) The 1803
   comment's "listing works, upload fails" premise never held:
   the LIST failed too (self-test ftp_cache 8/11 on BOTH
   Bambus all day Dec 4). Both paths do the same control
   handshake and both fail at it; there is no upload-vs-list
   discriminator at the handshake. (c) The 1799 TLS 1.2 pin
   changed nothing live — the fault was never the TLS
   version. The pin stays (it matches MQTT/ImplicitFtps),
   but it is not the fix.
4. WHAT CHANGED: FTPS worked Dec 3 ~23:40 with the identical
   binary and config and broke Dec 4 daytime — a printer-side
   (firmware) change to the 990 server, not a bridge change.
   No firmware version is recorded anywhere the bridge can
   see; the live test will confirm the greeting shape.

THE FIX (both rungs greeting-adaptive, either server shape works)
------------------------------------------------------------------
- Built-in rung (ImplicitFtps.ConnectAndLoginAsync): probes
  for the greeting BEFORE the TLS handshake. Nothing in 1 s
  means a pure-implicit server — untouched. Printable ASCII
  means a greeting: consume its lines (multi-line "220-..."
  handled), send AUTH TLS, then TLS. A "234" means the server
  does AUTH TLS; a refusal tries the legacy AUTH SSL spelling
  next (real curl sends AUTH SSL, not AUTH TLS — probed: curl
  8.5.0, with and without the tlsv1.2 pin — so a server that
  only knows the legacy spelling is covered), and only when
  both spellings are refused does the rung fall back to a raw
  TLS handshake on the same connection (greeting-then-implicit
  variant). After TLS, a 500 ms drain consumes a possible
  post-TLS re-greeting (a stale one left in the stream would
  be read as the USER reply and break the login). A 0x16
  first byte is replayed into the handshake untouched
  (PrefixedStream). The greeting note is logged and, on a
  TLS failure, appended to the reason.
- Curl rung (CurlFtps): implicit first, unchanged. On exit 35
  ONLY, one explicit-FTPS retry (ftp:// + ssl-reqd: curl
  reads the greeting and sends AUTH TLS itself). Upload: the
  retry runs once after the 3-attempt implicit loop. List:
  implicit, then the verbose diagnostic re-run, then the
  explicit retry, then the built-in rung as before. Timeouts
  (28), size mismatches (exit 0), and other failures get no
  explicit retry. The explicit failure reason is appended to
  the implicit one, one line, so the dashboard reason names
  both modes.
- Cost of the fix on a pure-implicit server: 1 s per control
  connection (the greeting probe) on the built-in rung, zero
  on the curl rung (implicit succeeds first try, no retry).

HARNESS (harness/ftps-retry-harness, 88 checks, all pass)
----------------------------------------------------------
- Section 15 (new): the stub gains a greeting-first mode
  (plaintext greeting, AUTH TLS / AUTH SSL, TLS). The OLD code
  path (TLS immediately, no probe) fails against it with the
  LIVE error verbatim — "Cannot determine the frame size or a
  corrupted frame was received" — proving the stub
  reproduces the live server's first bytes. The new built-in
  rung uploads and lists against it (bytes match, AUTH TLS
  seen by the stub), handles a multi-line greeting, still
  uploads when AUTH TLS is refused (legacy AUTH SSL fallback,
  both spellings logged), and still uploads when BOTH
  spellings are refused (raw-TLS fallback, logged).
- Section 16 (new): the REAL OpenSSL curl (8.5.0, via a
  curl.exe symlink — the bridge selects the Windows filename)
  against both stub shapes. Greeting-first: implicit fails
  exit 35, explicit uploads for real (bytes match, AUTH TLS
  seen). Pure-implicit: implicit succeeds first try, no
  explicit attempt runs (no regression).
- Sections 7/9 updated for the new call counts (upload
  always-fail-35: 3 implicit + 1 explicit = 4 calls; list
  always-fail-35: implicit + verbose re-run + explicit = 3
  calls) and the new explicit traces ("upload-explicit" /
  "list-explicit"). New fake-curl mode fail-35-implicit-only
  (implicit fails 35, explicit succeeds). Sections 1-6, 8,
  10-14 unchanged in outcome; the version check now pins
  2026.1206.2307-ftps-handshake (it still said 2214 while
  Program.Version was 2219 — fixed here).

CONTRACT CHECK
--------------
python3 tools/check-contract.py --dashboard-src
<c3d-shipping-dashboard-2026.1206.2228-live-feed-merge>
--bridge-src src/C3DBridge: 33 passed, 0 failed — PASS
(the dashboard tree being deployed now).
Against the NEWER dashboard tree
c3d-shipping-dashboard-2026.1206.2233-controls-dropdown:
32 passed, 1 failed — the bridge sends live_feed,
relay_path, tunnel_base, webrtc_src, webrtc_url in the
heartbeat, but the 2233 dashboard's heartbeat handler
never reads them. PROVEN PRE-EXISTING, NOT THIS BUILD:
re-running the check on the pristine 2219 base (changes
stashed) gives the identical 32/33, and this build's diff
contains none of those fields (FTPS only). It is a
dashboard-side gap from the 2219 live-feed work — the 2233
tree has not picked up the heartbeat-handler reads yet —
and needs a dashboard fix, not a change to this build.

DELIBERATELY NOT DONE
----------------------
- No change to the data channel: it has no greeting in FTP
  and both failures are control-channel. If the live test
  shows a data-channel handshake failing the same way, the
  same probe belongs there as a follow-up.
- No switch of the curl rung to explicit by default: implicit
  stays first, so a pure-implicit server costs nothing extra.
- No SNI/hostname change: the "SNI is not supported by OS"
  trace line is curl informational noise (schannel cannot
  send SNI with an IP literal); an SNI refusal would be a
  parseable alert, not a corrupted frame.

LIVE TEST OWED (after Marlena taps Get updates)
-----------------------------------------------
1. Bridge reports 2026.1206.2307-ftps-handshake + fresh
   heartbeat. 2. Fresh small job on the P2S (the
   christmas-bell test; NOT the cancelled alphabet jobs).
   P2S bed is CLEAR (Ryobi Saw Wall Mount marked Collected
   Dec 6, 23:08); dashboard 2228-live-feed-merge is live.
   Marlena: "work on getting the p2s working". 3. Check the bridge
   log for "[ImplicitFtps] plaintext greeting consumed" or
   "[CurlFtps] Upload succeeded via explicit FTPS" — either
   line proves the greeting shape live. If BOTH rungs still
   fail at the control handshake, the reasons now name the
   exact stage + greeting note, and the fix did not regress
   the pure-implicit path (harness sections 11/12/16).
