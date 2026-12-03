# CHANGES — Bridge 2026.1129.1775-slice-service-no-elevation

## Why this build

Bridge 1774's new HTTP slice service never started on 3d1PC: its
`HttpListener` throws "Access is denied" for the non-elevated Admin
token the "C3D Print Bridge" scheduled task runs under — proven by a
direct bind test on the PC (Nov 29 01:44 EST). A `netsh http add
urlacl` reservation for `http://+:8092/` was recorded ("successfully
added") and does NOT fix it; urlacl variants are proven futile and
were not retried. Marlena's decision (Nov 29 09:22 EST): build a code
fix so the slice service doesn't need elevation. She explicitly
rejected the elevated-task route (she first tapped it, then corrected
herself a minute later). This build is that code fix, plus the two
printer follow-ups that were queued behind it (§F.4 re-scan,
second-address fallback). No task-privilege change, no urlacl.

## What changed

### 1. Slice-service transport: HttpListener → plain TCP sockets (SliceService.cs, new SliceHttpTransport.cs)

- The service now listens on a `TcpListener`: `loopback` binds
  `127.0.0.1` only; `lan` (default) binds `0.0.0.0`, which covers
  every interface including after a DHCP move — no rebind needed, no
  URL reservation, no elevation. A liveness check restarts the
  listener if it dies (replaces `RebindIfNeeded`'s rebind).
- The HTTP API surface is IDENTICAL: same port (config
  `slice_service_port`, default 8092), same endpoints (`/health`,
  `/version`, `/machines`, `/printer-info`, `/xdef`, `/slice-jobs`,
  `/slice-jobs/{id}`, `/gcode`, `/thumbnail.png`, `/thumbnail.qoi`,
  `/preview`, `/suggest-map`, `POST /slice-jobs/{id}/map`, `DELETE`),
  same `X-C3D-Api-Key` constant-time auth, same JSON shapes, status
  strings, and error bodies. No key stored → the service still does
  not start.
- New `SliceHttpTransport.cs`: `SliceHttpRequest` /
  `SliceHttpResponse` / `SliceHttpContext` mirror the HttpListener
  surface the handlers already use (`Url`, `HttpMethod`, `Headers`,
  `InputStream`, `StatusCode`, `ContentType`, `ContentLength64`,
  `OutputStream`, `AddHeader`, `Close`). Request parsing is
  byte-at-a-time (no body byte over-read); `Content-Length` and
  chunked bodies both stream to disk, never buffered whole (100 MB
  cap and the 413 "too-large" behavior unchanged); `Expect:
  100-continue` is answered immediately after headers; responses
  stream with headers flushed on first body write; `Connection:
  close` after each response.
- Handler logic, the job worker loop, SliceEngine, thumbnails, and
  the gram plan are untouched — only the transport seam changed.
- Bug found and fixed by the harness: `GET /machines` without a key
  returned 500 instead of 401 — `IsAuthorized` indexes
  `Headers["X-C3D-Api-Key"]`, and a plain `Dictionary` indexer throws
  `KeyNotFoundException` on a missing key where HttpListener's
  `NameValueCollection` returned null. Fixed with `SliceHttpHeaders`,
  a case-insensitive dictionary whose indexer returns null for a
  missing header.
- Grep proof: zero `HttpListener` uses remain in `C3DBridge/` (only
  prose comments explaining the replacement). SelfTest's `HttpClient`
  untouched. The file-header HARD RULES comment no longer claims
  explicit-IP binds need "no URL ACL (the bridge runs as Admin)" —
  it now states plain TCP sockets need no elevation and no URL
  reservation.

### 2. §F.4 proactive re-scan by serial (IpReconciler.cs)

- New `IpReconciler.RescanOnlineAsync`, on the job-poll tick,
  throttled to every 10 minutes, ONLINE printers only (an offline
  printer is the offline reconciler's job). For each online printer
  it compares the dashboard-recorded address for that printer's
  serial (from the machine-config pull, §Q.1 — the dashboard's manual
  record, keyed by serial) against the address where the bridge is
  actually reaching the printer (the adapter's live IP).
- On a mismatch it verifies the printer's identity AT the live
  address before reporting anything: Bambu by a pushall report on
  the printer's serial topic at that address, Snapmaker by the
  Moonraker hostname at that address equalling the learned hostname.
  Only a verified match reports a move, through the existing §F.2
  `printer-moved` fields (`printer_name`, `printer_type`, `old_ip` =
  the dashboard-recorded address, `new_ip` = the live address,
  `serial`, `evidence`); a failed report stays pending and retries on
  the next poll, exactly like the offline path. `evidence` names the
  match and the path: `Bambu serial match (proactive re-scan)` or
  `Moonraker hostname '<host>' (proactive re-scan)`.
- Never guesses: a printer with no dashboard record for its serial is
  skipped; a printer with no serial / access code (Bambu) or no
  learned hostname (Snapmaker) cannot be verified and is skipped; a
  deferred printer is never touched (bridge-priority rule, §Q.1). The
  local config is updated only when it actually changes — when the
  local address already IS the live one, only snapshot/stream URLs
  whose host is the stale recorded address are rewritten; the move
  report goes out either way. A printer reachable on its second
  address (§F.12) reports no move: its live address is still the
  configured primary, so recorded and live agree.
- Acceptance case (the live P2S): recorded `10.0.0.125`, printer
  verifying by serial `22E8AJ5C0900458` at `10.0.0.127` → one
  `printer-moved` report (`old_ip` `10.0.0.125`, `new_ip`
  `10.0.0.127`, `serial` `22E8AJ5C0900458`, `evidence` `Bambu serial
  match (proactive re-scan)`). No new wire names: the scan sends
  only the existing §F.2 fields and reads only the existing §Q.1
  machine-config fields.
- Contract: §F.4 in CONTRACT.md now carries the "Bridge
  implementation (2026.1129.1775 — proactive re-scan)" paragraph
  (dashboard copy first, bridge copy byte-identical).

### 3. Second-address fallback (§F.12; Models.cs, DeviceConfigSync.cs, PrinterAddressFallback.cs, adapters, Worker.cs, SelfTest.cs, ConfigureForm.cs)

- `PrinterConfig.SecondAddress` (JSON `second_address`, local
  config only). New `DeviceConfigSync` merges ONLY `second_address`
  from the device-config GET (serial-first, then IP; blank never
  clears a local value), run once after the first successful
  heartbeat and every 30 minutes in the Worker loop; a tray Configure
  pull brings it in at once (save restarts the relay loop).
  Machine-config is NOT used for it. A dashboard-side second-address
  change reaches the bridge within 30 minutes, or at once after a
  restart / Configure pull.
- Adapters try the primary first, then the normalized second address,
  before declaring the printer offline: Bambu MQTT (status +
  commands) and Snapmaker Moonraker (central `SendMoonrakerAsync`
  helper; all Moonraker calls except camera keepalive/WebSocket,
  `DiscoverCameraAsync`, and the IP-parameterized statics). The
  address in use is logged once per change. Identity stays
  serial-keyed; an open port alone is never an identity; the
  status/pushed IP stays the primary. `NormalizeSecondAddress`
  mirrors the dashboard's `norm_second_address` exactly;
  identical-to-primary or malformed → blank.
- `IpReconciler` treats a printer reachable on its second address as
  online: no move report. SelfTest `printer_reachable` tries the
  second address (per-attempt 3 s timeouts); `printer_ip` stays the
  primary. ConfigureForm pull maps `second_address`; push does NOT
  send it (it would fail the contract check).
- Known limitation: a dashboard-side *deletion* of a second address
  does not clear the bridge's local value (blank never clobbers, same
  convention as machine-config); clearing needs a Configure edit. A
  stale second address is benign — one failed attempt, then offline
  is declared normally.
- No new wire names. `second_address` was already served on the
  device-config GET and is now listed in CONTRACT.json's
  `printer_fields_read_by_bridge`. Contract §F.12's stale "Until that
  bridge build lands, the bridge ignores `second_address`…" sentence
  is replaced with the 1775 implementation paragraph; §K.3 updated
  the same way.

## Contract

- CONTRACT.md (both copies, now byte-identical) + CONTRACT.json:
  §F.4 + §F.12 implementation paragraphs; §E.5 transport wording
  (plain sockets, 0.0.0.0 for lan, no elevation, no URL reservation);
  §K.3 row; `second_address` added to the device-config GET
  `printer_fields_read_by_bridge`; "Audited against" now dashboard
  `2026.1129.0304-slice-thumbnail-merge` + bridge
  `2026.1129.1775-slice-service-no-elevation`.
- Pre-existing CONTRACT.md drift reconciled at merge: the bridge copy
  was missing §§F.5–F.11, F.13–F.16, the 0291 ambiguity-hold
  paragraph, and the 0304-merged §E.2 thumbnail/gram-plan rows; the
  dashboard copy was missing §E.5 (the slice-service LAN API). Both
  copies now carry all of them, byte-identical.
- Contract check: `python3 build/tools/check-contract.py
  --dashboard-src <0304 tree> --bridge-src src-1775/C3DBridge` →
  **30 passed, 0 failed.**
- Zero new wire names in this build.

## Verification (merged tree, `~/.dotnet/dotnet` 8.0.428)

- `dotnet build -c Release`: **0 warnings, 0 errors** (baseline
  unmodified 1774 tree also built clean first, 31 s).
- Slice-service harness (`harness/slice-service-harness/run.sh`,
  real SliceService on 127.0.0.1:18092, stub slicer): **129 passed,
  0 failed**, stable across three runs (122 in 1774 + 6 new transport
  checks + bound-address assertion).
- New rescan-fallback harness
  (`src-1775/regression-harnesses/rescan-fallback-harness/`): **40
  passed, 0 failed** (DecideMove pure 5; NormalizeSecondAddress /
  ParseHostPort / AttemptAddresses pure 12; RescanOnlineAsync with
  the real IpReconciler + scripted verify 16; Snapmaker fallback
  against a loopback stub 7). Two real bugs caught and fixed:
  `ParseHostPort("10.0.0.127:abc")` kept the bad suffix in the host;
  the sandbox's IPv6-to-egress-proxy redirect starved the stub
  (harness-only fix: `DisableIPv6` switch + proxy-env clearing).
- Regression harnesses (merged tree; version pins re-pointed from the
  stale 2026.1126.1772 to this build): ams-material 38/38,
  ftps-retry 17/17, gate-toggles 78/78, live-color-reslice 90/90,
  mqtt-recovery 98/98, plate 147 passed / 1 failed, printer-controls
  194/194, slice-quantity 79/79, wake-recovery 41/41.
  **Total across all harnesses: 951 passed, 1 failed.**
- The 1 failure is pre-existing, not a regression: plate H15c
  ("Snapmaker no URLs -> LastSnapshotError no_snapshot_source")
  fails identically (146 passed / 2 failed, same two lines) on the
  pristine 1774 tree. The version-pin failures on 1774 are the same
  stale-1772 assertion. Slice-quantity crashes identically on 1774
  unless run from the bridge-machine-update dir (fixture path).
- Non-elevated bind proof: **NOT yet run live — open gate.** The
  run-as-nobody step in this VM needs an approval that timed out, and
  `chown` is blocked here ("Operation not permitted"), so the proof
  could not be executed in the sandbox. What stands in its place:
  zero `HttpListener` in the code (grep), the real service binding +
  serving 129/129 harness tests, and the platform fact that a
  `TcpListener` on a high port needs no admin rights on Windows (no
  URL ACL exists for plain sockets). The definitive proof is the
  post-deploy check on 3d1PC: the slice service must show `running`
  and answer `/health` under the normal non-elevated task token.
  Do NOT claim the elevation fix is proven until that check passes.

## Out of scope (unchanged)

- Plate PNGs: `BambuPlatePackager` still writes no plate PNGs —
  stays for a later build.
- Task privileges untouched; no urlacl retries.
- No dashboard change needed: the 0304 dashboard already reads the
  slice-report thumbnail + gram plan and serves `second_address`.

## Deploy notes (for the parent's Action1 step)

- Standard bridge deploy: back up bridge.log + failed-slices folders
  FIRST (deploy wipes them); download the zip via the Drive web UI in
  Edge on 3d1PC; verify size + SHA-256 on the PC; stop via schtasks
  /End, confirm ZERO C3DBridge processes, install IN-PROCESS with
  `&` after process-scope ExecutionPolicy Bypass (never
  `powershell -File` — it silently ignores -SourceDir), always with
  `-InstallDir 'D:\C3D-Tools\Bridge' -SourceDir
  'D:\C3D-Tools\Bridge-Update\1775'`; restart ONLY via schtasks /End
  + /Run; verify the version line `[machine-config] This bridge is
  2026.1129.1775-slice-service-no-elevation`.
- Post-deploy acceptance (must all pass): (1) slice service shows
  `running` and `GET http://127.0.0.1:8092/health` answers under the
  normal non-elevated task token — this is the elevation-fix proof;
  (2) one live slice via the dashboard Slicer tab completes and its
  slice-job row shows the rendered thumbnail + per-slot gram plan
  (closes the owed live-thumbnail check); (3) the P2S moved flag
  fires (recorded 10.0.0.125 vs live 10.0.0.127); (4) second-address
  fallback exercised (primary down, second up → printer stays
  reachable, no move report); (5) SelfTest slice_service passes.

## Post-build note (Nov 29, 15:42 EST) — CONTRACT.md sync + re-zip

While this build was being staged, the parent built dashboard 2026.1129.0305-crosspost-reliability in parallel. Its README entry records contract check 30/30 vs this bridge (0305 tree vs 1775 source) — so the bridge is contract-clean against the newest dashboard tree as well as 0304.

0305's only CONTRACT.md change was the "Audited against" header line (0304 → 0305). Per the standing rule (bridge copy must match the dashboard copy exactly), the bridge CONTRACT.md was synced to the current dashboard copy (byte-identical again), the zip was rebuilt, and the Drive file was updated in place (same file ID). Final zip: 776,226 bytes, SHA-256 `8450ee019bf545186f84fc67c6723502868e0f7c29a91b266fd5bb0df494c0d4`. The earlier hash `538e1bd2…` (776,229 bytes) is superseded — use the new hash for the on-PC verify step.
