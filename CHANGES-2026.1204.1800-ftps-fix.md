CHANGES — C3D Bridge 2026.1204.1800-ftps-fix
=============================================
Date: 2026-12-05. On top of 2026.1204.1799-ftps-fix.
Incident: Dec 5, 2026, 22:20 EST — alphabet-stamps job
farm_1796524934_4081 (P2S, white PETG base + black PETG
letters) was dispatched from the dashboard at 22:07:04 and
sat "Pending bridge confirmation" with the P2S IDLE
(hotend 30 C, bed 25 C), no bridge error, no start
confirmation. The bridge could not upload to the Bambus
over FTPS. Same shape as the all-day Dec 5 FTPS harness
failures (37/45 on the Dec 5, 21:29 rerun).

ROOT CAUSE (proven, not guessed — see SPEC §2): `new
TcpClient()` opens a dual-mode IPv6 socket, and
connecting it to an IPv4 address goes through an
IPv4-mapped IPv6 address. This VM RSTs IPv4-mapped
IPv6 loopback connections outright — the client's
connection never reached the stub's accept queue (zero
"accepted" log lines while the client stalled, though
the stub's accept loop was alive). The bridge code was
exonerated at the app layer; the break is below it, in
the socket path. On the shop PC (Windows) dual-mode
works, so this changes nothing live — it only stops
the mapped-address path.

CHANGED FILES
-------------
- src/C3DBridge/Printers/BambuAdapter.cs
  - ImplicitFtps: new `NewIpv4TcpClient()` helper —
    `new TcpClient(AddressFamily.InterNetwork)`
    (IPv4-only socket). Used at all three FTPS
    connection sites: the control-channel login
    (ConnectAndLoginAsync), the upload data channel,
    and the list data channel. Printers are IPv4-only
    on the LAN.
  - 0359 mixed-fleet firmware live-read (riding with
    this release, uncommitted since Dec 5): Bambu
    `get_version` via MQTT — firmware_version /
    firmware_family from `ota.sw_ver` + the raw
    `info.module[]` array (FirmwareModule records);
    U1 Moonraker `/printer/info` raw pass-through
    (u1_software_version / u1_hostname /
    u1_firmware_config). The bridge never maps a
    module to a version meaning or compares versions
    — the dashboard does that.
- src/C3DBridge/Printers/SnapmakerAdapter.cs
  - U1 nozzle cache fix (riding, 0359): cache TTL
    10 min -> 60 s, invalidated on offline->online
    (cleared + logged), head changes logged. This is
    the T0 root cause: the stale 0.2 cache overwrote
    the dashboard's 0.4 every 30 s.
  - U1 firmware raw pass-through (0359, see above).
- src/C3DBridge/Models.cs
  - FirmwareVersion / FirmwareFamily /
    FirmwareModules (Bambu) + U1SoftwareVersion /
    U1Hostname / U1FirmwareConfig (U1) fields on the
    printer status record (0359).
- src/C3DBridge/DashboardClient.cs
  - Forwards the new firmware fields on the status
    push (0359).
- src/C3DBridge/SelfTest.cs
  - New firmware_version probe (0359).
- src/C3DBridge/Worker.cs
  - Firmware overlay on the status tick (0359).
- src/C3DBridge/Program.cs
  - Version = "2026.1204.1800-ftps-fix".

HARNESS (harness/ftps-retry-harness/Program.cs)
------------------------------------------------
- No harness logic change in this release — the
  Dec 5 proving change (accept-line + handler-start
  logging) already in place. Sections 11-12 now
  pass because the client reaches the stub: the
  accept lines (`accepted 127.0.0.1:...`) appear.
- Version pins updated to 1800 in
  harness/printer-controls-harness/Program.cs and
  harness/watchdog-harness/Program.cs (the watchdog
  health-file check reads Program.Version, so its
  pin covers both failures). harness/ is never
  committed.

VERIFICATION
------------
- dotnet build -c Release: 0 warnings, 0 errors.
- ftps-retry-harness: 46 passed, 0 failed (was
  37/45 on the Dec 5, 21:29 rerun).
- printer-controls-harness: 224/224.
- slice-quantity-harness: 136/136.
- mqtt-recovery-harness: 98/98.
- watchdog-harness: 10/10.
- Contract check vs dashboard 0364-farm-gate-
  reevaluation (live tree): 32/32 PASS.
- Duplicate-definition scan: no duplicate class
  declarations; same-name methods (UploadFileAsync,
  StartPrintAsync, etc.) exist only in different
  adapter classes (Bambu vs Snapmaker) — legitimate;
  the 0-error build is the backstop. Placeholder
  scan clean (only pre-existing "XXXX" HMS-code doc
  text); no .ps1 touched (ASCII/BOM rule unaffected).

KNOWN ITEMS (not in this release)
---------------------------------
- CONTRACT.md prose copies have diverged two-way:
  the dashboard copy has §C.3 plate-geometry +
  per-unit-dryer audit lines the bridge copy lacks,
  and the bridge copy has the full §A.4 aux-reach
  section the dashboard copy lacks. Neither copy is
  a superset — a blind copy-over would lose content.
  The machine-readable CONTRACT.json agrees
  (32/32). Needs a careful merge, separately.

DEPLOY
------
Via Get updates only (GitHub main). Rollback: 1799.
Live test: self-test ftp_cache must pass on both
Bambus; re-queue one 1-copy collar job on the X2D
and confirm a real upload + print start. The P2S
alphabet job farm_1796524934_4081 is already
dispatched and pending bridge confirmation — it
should start once 1800 is live, or be re-queued.
