# CHANGES — Bridge 2026.1207.0221-stale-ip-upload-host

## The live failure (Dec 7, 2026, 02:01:40 EST)

The christmas-bell test job `farm_1796618441_4407` FAILED with:

> FTPS upload to printer '10.0.0.125' failed: curl FTPS upload failed (exit 28)

The 0137 non-blocking fix had landed and the bridge was healthy
(PID 48040, started 01:56:19, ticking, Farm tab CONNECTED, all 3
printers online IDLE) — the upload no longer wedged, but it still
failed. The bridge log shows the send launched twice (01:57:51,
02:01:43). The job left the queue as failed.

## Root cause (proven from the code, not guessed)

The P2S's local config still held the stale `10.0.0.125` while the
printer lives at `10.0.0.127`. The freshly restarted bridge had no
live MQTT report yet (92 seconds after start), so `LiveIp` was null.
The FTPS upload ladder — live, configured primary, second — never
tried the dashboard-recorded `10.0.0.127`, because
`PrinterAddressFallback.UploadAddresses` took no recorded host. The
dashboard knew `.127` all along (machine-config `printer_ip`,
serial-matched; the adapter's `RecordedIp`, refreshed on every
snapshot attempt), but only the camera ladder used it.

The same gap existed in the adapter's MQTT report fetch, version
fetch, and command ladders: `AttemptAddresses` accepts a recorded
host, but the BambuAdapter call sites never passed `RecordedIp`.
Only the self-test (1793) and the camera ladder (1801/1803) wired
it. That is also why `LiveIp` stayed null on a fresh restart: MQTT
could not reach the printer either, so no live report ever arrived
to populate it — the exact window in which the send launched.

The reason string names the adapter's `Name` (`'10.0.0.125'`), not
the host. The name is a label only and is never used as a host:
every ladder resolves hosts from the live, recorded, primary, and
second addresses. The Dec 7 failure's first host was the dead
`.125` (curl exit 28 is the connect timeout — a live host would
have produced the 0137 wall-clock sentinel instead).

## The fix (this build)

- `PrinterAddressFallback.UploadAddresses` gains an optional
  `recordedHost` parameter. Order is now live, recorded,
  configured primary, second — the same order `AttemptAddresses`
  and `CameraHosts` document. A host is tried at most once; a
  recorded host equal to the live host or the primary adds no
  entry.
- The three BambuAdapter `UploadAddresses` call sites (FTPS
  upload, `/cache` listing, FTP `/cache` existence check) pass
  `RecordedIp`.
- The three BambuAdapter `AttemptAddresses` call sites (MQTT
  report fetch, version fetch, command send) pass `RecordedIp`
  — the same missing rung, which is what lets a fresh bridge
  learn the live address at all.
- `CONTRACT.md` §F.17 (bridge copy only) now states the recorded
  rung and that a configured name is never used as a host. The
  dashboard copy is untouched (known two-way prose divergence;
  merge separately, do not blind copy).
- No new wire names. No dashboard change. No config change on
  the PC (the P2S entry keeps its stale-IP name; the fix is in
  code).

## Verification

- FTPS harness: 97 baseline + 11 new §20 checks = 108 passed,
  0 failed. §20 reproduces the live shape end to end (adapter
  named `10.0.0.125`, stale dead primary, recorded = the live
  stub — upload succeeds via the recorded rung) and pins the
  ladder order (recorded before stale primary; dedup; blank
  recorded = old ladder; MQTT ladder recorded before stale
  primary). Repro on the unfixed DLL: §20 fails (the recorded
  overload does not exist; the adapter upload cannot reach the
  stub). Normal case unbroken (dead recorded + live primary
  still uploads via the primary).
- Contract check: 33/33 PASS vs live dashboard tree
  2026.1207.0026-queue-manager-stuck-list.
- Release build: 0 errors.

## Still owed (not this build)

- The christmas-bell job FAILED and left the queue; after this
  build self-updates, re-send it (a SEND failure — the job never
  started — so the Dec 6 resend-without-asking rule covers it).
- The dashboard pause fix (a paused job's `start` dispatch is
  never cleared) is still owed — separate dashboard work.
- 0137 follow-up polish stands: the "10 min overall" upload
  bound overclaims (two hosts can cost ~16 min); the code after
  `SendFarmJobInBackgroundAsync`'s try/finally can throw as an
  unobserved exception; the shutdown-cancel path skips
  `cleanupStartFiles()`.
