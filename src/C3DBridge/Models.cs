// C3D Print Bridge — data models for the dashboard protocol (see docs/PROTOCOL.md).
//
// THIN RELAY RULE: these models carry messages only. The bridge never
// decides which printer runs which job, never orders a queue, never
// slices, and never prices anything. All decisions live in the
// dashboard on the buyer's own site; this code moves messages faithfully
// and reports real status, or reports that something is unknown.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

/// <summary>A printer the bridge knows how to reach. Routing only:
/// the dashboard assigns jobs to a printer BY NAME, and the bridge
/// looks the name up here. An unknown name is an error, never a
/// reason to pick a different printer.</summary>
public sealed record PrinterConfig
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    /// <summary>Printer brand/firmware, e.g. "bambu", "snapmaker", or any other brand typed in Configure. Unknown types use the generic adapter.</summary>
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("ip")] public string Ip { get; init; } = "";
    /// <summary>MAC address, when known, used to follow a DHCP printer
    /// to a new IP. Never a substitute for serial/access code.</summary>
    [JsonPropertyName("mac")] public string? Mac { get; init; }
    /// <summary>AUTO-START BUILD — Moonraker hostname learned
    /// from the printer itself (GET /printer/info) and saved
    /// to the LOCAL config only, so IP-change auto-detection
    /// can recognize this printer at a new address. Learned,
    /// never typed by hand; empty until the bridge has seen
    /// the printer answer /printer/info. 2026.1030.1511-farm-dedupe:
    /// Moonraker exposes no factory serial, so this hostname
    /// IS now the printer's dashboard identity key — sent as
    /// the serial on status reports and move reports
    /// (SnapmakerAdapter.SerialKey). It is sent ONLY in that
    /// identity role, never as a separate hostname claim.</summary>
    [JsonPropertyName("moonraker_hostname")] public string? MoonrakerHostname { get; init; }
    /// <summary>Still-image URL for Bed View. Owner-set from the
    /// printer's own docs (for example a Paxx webcam still
    /// endpoint), or auto-discovered by the bridge (2275) from
    /// the printer's own authenticated local endpoints and
    /// saved here in the LOCAL config only. When unset and
    /// auto-discovery finds nothing, the bridge captures no
    /// snapshot and reports none — it never fakes an image,
    /// and auto-discovery never overwrites a URL already set
    /// here.</summary>
    [JsonPropertyName("snapshot_url")] public string? SnapshotUrl { get; init; }
    /// <summary>True when SnapshotUrl was filled by bridge
    /// auto-discovery (2275) rather than set by the owner, so
    /// the snapshot_source label stays distinct across
    /// restarts. Never sent to the dashboard on its own — only
    /// the snapshot JPEG and its source label are sent.</summary>
    [JsonPropertyName("snapshot_auto_discovered")] public bool SnapshotAutoDiscovered { get; init; }
    /// <summary>Live-feed URL for Bed View (2276, Snapmaker
    /// only so far). Owner-set, or auto-discovered by the
    /// bridge from the printer's own Moonraker webcam list
    /// and saved here in the LOCAL config only. The bridge
    /// never sends this URL to the dashboard when it is an
    /// RTSP or other non-HTTP URL — the dashboard then gets
    /// only the feed-type label, and snapshots remain the
    /// fallback. Auto-discovery never overwrites a URL
    /// already set here.</summary>
    [JsonPropertyName("stream_url")] public string? StreamUrl { get; init; }
    /// <summary>True when StreamUrl was filled by bridge
    /// auto-discovery (2276) rather than set by the owner.
    /// Never sent to the dashboard on its own — only the
    /// feed-type label and, for HTTP feeds, a
    /// credential-stripped feed URL are sent.</summary>
    [JsonPropertyName("stream_auto_discovered")] public bool StreamAutoDiscovered { get; init; }
    /// <summary>0.9.6 Snapmaker-first camera fields (local
    /// config only, never sent to the dashboard except as
    /// the snapshot JPEG itself and its source/feed labels).
    /// When set, these win over the generic snapshot_url /
    /// stream_url for a Snapmaker printer only, so a U1 can
    /// have its own webcam URLs without touching Bambu
    /// printers. When blank, the generic fields apply.
    /// Paxx IS installed on Marlena's U1 (Oct 23, 2026), so
    /// the Klipper/Moonraker webcam path is available; the
    /// actual endpoint on her printer is still unverified
    /// until a live probe runs from the shop PC via
    /// Action1 — no endpoint is claimed verified here.</summary>
    [JsonPropertyName("snapmaker_snapshot_url")] public string? SnapmakerSnapshotUrl { get; init; }
    [JsonPropertyName("snapmaker_stream_url")] public string? SnapmakerStreamUrl { get; init; }
    /// <summary>Bambu only: printer serial number (for MQTT topics).
    /// This is also the dashboard identity key for Bambu printers:
    /// status reports carry it so the dashboard updates the
    /// existing card in place on an IP move (2026.1030.1511-farm-dedupe).
    /// Snapmaker printers use the learned Moonraker hostname as
    /// their runtime identity instead (SnapmakerAdapter.SerialKey),
    /// because Moonraker exposes no factory serial.</summary>
    [JsonPropertyName("serial")] public string? Serial { get; init; }
    /// <summary>Bambu only: LAN access code from the printer's screen.
    /// Snapmaker only: Moonraker/API key if the printer requires one.
    /// Stored ONLY in the local config file on the PC. Never committed.</summary>
    [JsonPropertyName("access_code")] public string? AccessCode { get; init; }
    /// <summary>X2D AUX-REACH PLUMBING (2026.1204.1798-aux-
    /// reach, CONTRACT.md Sec. Q.1): the AMS-unit -> nozzle
    /// map for this printer, as published by the dashboard
    /// on the printer record in machine-config and synced
    /// here by MachineConfigSync (bootstrap + serial-
    /// matched update). Wire shape: object keyed by AMS
    /// unit id (string keys), values are nozzle numbers
    /// (1 = main, 2 = aux): {"0": 1, "1": 2} on the shop
    /// X2D (AMS A feeds main, AMS B feeds aux). Absent /
    /// empty = the X2D default on a dual-nozzle printer
    /// (AuxReach.EffectiveMap), never a guess about a
    /// Filament Track Switch — if one ever appears, the
    /// dashboard publishes the changed map and the sync
    /// picks it up (effective at the next bridge restart:
    /// adapters are built from this record at startup and
    /// the registry only rebuilds on an empty list). The
    /// BambuAdapter reads it for the aux-feed verdict and
    /// the pre-send routing check; a served map always
    /// wins over the default, whole (a partial served map
    /// is never merged with the default).</summary>
    [JsonPropertyName("ams_nozzle_map")] public Dictionary<string, int> AmsNozzleMap { get; init; } = new();
    /// <summary>Snapmaker Paxx API username, when created on the printer.
    /// Stored ONLY in the local config file on the PC. Never committed.</summary>
    [JsonPropertyName("paxx_user")] public string? PaxxUser { get; init; }
    /// <summary>Snapmaker Paxx API password, when created on the printer.
    /// Stored ONLY in the local config file on the PC. Never committed.</summary>
    [JsonPropertyName("paxx_password")] public string? PaxxPassword { get; init; }
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
    /// SSH root password for this printer, when it differs from
    /// the documented default `snapmaker`. Stored ONLY in the
    /// local config file on the PC, DPAPI-protected like
    /// PaxxPassword. Never committed, never sent to the dashboard
    /// — the password NEVER leaves the PC. Empty = use the
    /// documented default `snapmaker`.</summary>
    [JsonPropertyName("firmware_ssh_password")] public string? FirmwareSshPassword { get; init; }
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
    /// the pinned SSH host-key fingerprint for this printer
    /// (`SHA256:<base64>` as SSH.NET reports it).
    /// Trust-on-first-use: empty until the first successful SSH
    /// connect, which pins the key seen then (and saves it here);
    /// a later connect whose key differs is refused. A
    /// fingerprint is public key material, not a secret, so it
    /// is stored in plain text — but it is NEVER sent to the
    /// dashboard.</summary>
    [JsonPropertyName("firmware_ssh_host_key")] public string? FirmwareSshHostKey { get; init; }
    /// <summary>Generic login username, for brands outside Bambu/Snapmaker.
    /// For Bambu/Snapmaker this mirrors the brand login (Paxx username for Snapmaker).</summary>
    [JsonPropertyName("login_user")] public string? LoginUser { get; init; }
    /// <summary>Generic login password / API key, for brands outside Bambu/Snapmaker.
    /// Stored ONLY in the local config file on the PC. Never committed.</summary>
    [JsonPropertyName("login_password")] public string? LoginPassword { get; init; }
    /// <summary>True when this printer has a camera the bridge could
    /// report a feed from. False/missing means no camera recorded.</summary>
    [JsonPropertyName("camera")] public bool Camera { get; init; }
    /// <summary>Optional override: Bambu MQTT port (default 8883),
    /// Snapmaker Moonraker port (default 7125).</summary>
    [JsonPropertyName("port")] public int? Port { get; init; }
    /// <summary>SECOND-ADDRESS FALLBACK (2026.1129.1775,
    /// CONTRACT.md §F.12): the printer's recorded second
    /// address — a Tailscale / VPN address (e.g.
    /// 100.83.247.71) or a second LAN address — tried when
    /// the primary address stops answering, before the
    /// printer is declared offline. Read from the
    /// device-config pull (DeviceConfigSync / Configure
    /// pull); blank = none recorded, never a guessed
    /// address. A value identical to the primary, or with
    /// unexpected characters, is normalized to blank
    /// (PrinterAddressFallback). Local config only — it is
    /// never sent to the dashboard on its own (the
    /// dashboard's registry is the source of truth and
    /// re-attaches it on every device-config fetch).</summary>
    [JsonPropertyName("second_address")] public string? SecondAddress { get; init; }
}

/// <summary>Local bridge configuration. Loaded from bridge-config.json
/// next to the executable. The bridge API key lives in a SEPARATE
/// restricted file (see KeyStore) and is never part of this file.</summary>
public sealed record BridgeConfig
{
    [JsonPropertyName("dashboard_base_url")] public string DashboardBaseUrl { get; init; } = "";
    [JsonPropertyName("bridge_name")] public string BridgeName { get; init; } = "shop-pc";
    /// <summary>MULTI-BRIDGE (2026.1108, slice priority queue) —
    /// this bridge's slice-machine identity, e.g. "3d1pc" (the
    /// high-power PC, #1) or "3d2pc" (the shop PC, #2). Sent as
    /// machine_id on every dashboard request when set, and
    /// reported in the slice_machine heartbeat block so the
    /// dashboard's Slice priority card shows this machine
    /// online with its specs. Empty/absent = LEGACY mode: no
    /// machine_id is sent anywhere, the bridge claims all
    /// unassigned pending slice jobs, exactly as the
    /// single-bridge bridge behaved before — the shop PC keeps
    /// working untouched until its config is updated. A value
    /// with characters outside [a-z0-9_-] also falls back to
    /// legacy mode with a warning, never a broken id.</summary>
    [JsonPropertyName("machine_id")] public string? MachineId { get; init; }
    /// <summary>MULTI-BRIDGE (2026.1108) — display name for
    /// the slice-machine record (e.g. "3d1PC"). Empty = the
    /// machine_id itself is shown. Never a credential, never
    /// sent anywhere except inside the slice_machine
    /// heartbeat block.</summary>
    [JsonPropertyName("machine_name")] public string? MachineName { get; init; }
    /// <summary>Seconds between status pushes. Default 30.</summary>
    [JsonPropertyName("status_interval_seconds")] public int StatusIntervalSeconds { get; init; } = 30;
    /// <summary>Seconds between job polls. Default 30.</summary>
    [JsonPropertyName("job_poll_interval_seconds")] public int JobPollIntervalSeconds { get; init; } = 30;
    /// <summary>Seconds between heartbeats. Default 60. The dashboard
    /// treats a heartbeat older than 10 minutes as stale.</summary>
    [JsonPropertyName("heartbeat_interval_seconds")] public int HeartbeatIntervalSeconds { get; init; } = 60;
    /// <summary>DEBUG MODE (2026.1119.1754) — minutes of full
    /// message capture from bridge start (0 = off, default).
    /// When &gt; 0 the bridge logs every inbound printer message
    /// and every outbound dashboard call for that many minutes,
    /// then stops by itself. A dashboard toggle (0221) can also
    /// start a window via machine-config; either way a running
    /// window is never extended.</summary>
    [JsonPropertyName("debug_capture_minutes")] public int DebugCaptureMinutes { get; init; }
    /// <summary>Auto-update option (2273). Default ON from
    /// 2026.1203.1790 (Marlena, Dec 3, 2026: vendor model —
    /// the bridge forces an update when it opens, so a bridge
    /// never sits on an old version). When ON, the tray app
    /// checks for a newer bridge version on startup (after a
    /// 60-second settle delay) and every 24 hours, and runs
    /// the normal update path when one is found — never while
    /// a print is in progress (the check defers until the
    /// printer is idle). Stored in bridge-config.json,
    /// preserved by the installer like every other local
    /// setting; set it false there to turn auto-update off. A
    /// stored config that already carries auto_update:false
    /// still wins (an explicit false is never overridden by
    /// this default) — the initializer only supplies the
    /// value when the field is absent.</summary>
    [JsonPropertyName("auto_update")] public bool AutoUpdate { get; init; } = true;
    /// <summary>UPDATE CHANNELS (2026.1207.1648, §Y):
    /// "stable" (default — what buyers get) or "beta" (her
    /// shop tests first). A config value, never hardcoded
    /// per install; the dashboard-served update check
    /// respects it. Unknown values are treated as "stable"
    /// by the updater.</summary>
    [JsonPropertyName("update_channel")] public string UpdateChannel { get; init; } = "stable";
    /// <summary>AUTO-START BUILD — Home/Power safety gate (A7).
    /// APPROVED Nov 22, 2026 19:58 EST (Marlena: "Yes on 1"):
    /// the bridge may home a printer and the dashboard may
    /// offer Home. Default TRUE from 2026.1122.1759: a stored
    /// config file that already carries
    /// home_power_allowed:false still wins for that install,
    /// so the deploy must flip the stored value on 3d1PC.
    /// Power has no verified execution path on any brand
    /// even when this is true (it needs a smart-plug
    /// decision), so power stays reported-unsupported.</summary>
    [JsonPropertyName("home_power_allowed")] public bool HomePowerAllowed { get; init; } = true;
    /// <summary>AUTO-START BUILD — slicer executables for
    /// in-dashboard slicing. Full paths to the slicer CLIs
    /// on this PC, or empty = not configured (slice jobs
    /// then fail honestly instead of running a guessed
    /// binary). Discovered by the slice pilot script, never
    /// guessed here.</summary>
    [JsonPropertyName("slicer_orcaslicer_path")] public string? SlicerOrcaslicerPath { get; init; }
    [JsonPropertyName("slicer_snapmaker_orca_path")] public string? SlicerSnapmakerOrcaPath { get; init; }
    [JsonPropertyName("slicer_bambu_studio_path")] public string? SlicerBambuStudioPath { get; init; }
    /// <summary>AUTO-START BUILD — folder holding the full
    /// exported slicer preset JSONs (printer, process,
    /// filament) referenced by slice jobs. Presets must be
    /// full exports: the slicer CLI does not resolve
    /// inherits/include, and an unresolved preset slices
    /// "successfully" onto a generic bed with no printer
    /// start G-code.</summary>
    [JsonPropertyName("slicer_presets_dir")] public string? SlicerPresetsDir { get; init; }
    /// <summary>AUTO-START BUILD — minutes a slice run may
    /// take before the bridge kills it and reports failure.
    /// Default 15.</summary>
    [JsonPropertyName("slice_timeout_minutes")] public int SliceTimeoutMinutes { get; init; } = 15;
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774) —
    /// whether the LAN slice-service HTTP listener starts.
    /// Default true. When false the service does not bind
    /// at all and the self-test reports it skipped.</summary>
    [JsonPropertyName("slice_service_enabled")] public bool SliceServiceEnabled { get; init; } = true;
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774) — TCP
    /// port the slice service binds. Default 8092: 8090 is
    /// the AllMyPrinters agent and 8080 its slicer on this
    /// PC. Valid range 1024-65535; out of range falls back
    /// to the default and is logged.</summary>
    [JsonPropertyName("slice_service_port")] public int SliceServicePort { get; init; } = 8092;
    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774) —
    /// which interfaces the slice service binds: "lan"
    /// (loopback + the primary LAN IPv4s, default) or
    /// "loopback" (127.0.0.1 only). Anything else falls
    /// back to "lan" and is logged.</summary>
    [JsonPropertyName("slice_service_bind")] public string SliceServiceBind { get; init; } = "lan";
    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed,
    /// CONTRACT.md §LIVE-FEED) — public Cloudflare Tunnel
    /// base URL for the bridge camera relay (e.g.
    /// https://cam.example.com), or "" when no tunnel
    /// is configured. Sent to the dashboard as
    /// live_feed.tunnel_base; the dashboard builds the live
    /// MJPEG URL as {tunnel_base}{relay_path}?token=...&amp;
    /// exp=.... Never a LAN URL.</summary>
    [JsonPropertyName("camera_tunnel_base_url")] public string CameraTunnelBaseUrl { get; init; } = "";
    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed)
    /// — public tunneled go2rtc base URL for the U1 (e.g.
    /// https://cam-u1.example.com), or "" when not
    /// configured. Sent as live_feed.webrtc_url; the
    /// dashboard's WebRTC player uses it with
    /// live_feed.webrtc_src.</summary>
    [JsonPropertyName("camera_go2rtc_tunnel_base_url")] public string CameraGo2rtcTunnelBaseUrl { get; init; } = "";
    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed)
    /// — frames per second the MJPEG relay sends. Default
    /// 5, clamped 1-10 where it is read. The ffmpeg source
    /// slices at this rate (-vf fps=N); the MJPEG proxy
    /// path drops frames above it.</summary>
    [JsonPropertyName("camera_relay_fps")] public int CameraRelayFps { get; init; } = 5;
    /// <summary>BLENDER MESH TOOL (2026.1109.0163) — Blender
    /// used to run the mesh-check / mesh-fix jobs from the
    /// dashboard library. Default D:\C3D-Tools\Blender\
    /// blender.exe on 3d1PC when unset. Empty or missing =
    /// not configured (Blender jobs then fail honestly
    /// instead of running a guessed binary).</summary>
    [JsonPropertyName("blender_path")] public string? BlenderPath { get; init; }
    /// <summary>BLENDER MESH TOOL (2026.1109.0163) — minutes
    /// one Blender run may take before the bridge kills it
    /// and reports failure. Default 15. A mesh_fix job runs
    /// three Blender runs in sequence (report before, clean,
    /// report after); the timeout applies to each run.</summary>
    [JsonPropertyName("blender_timeout_minutes")] public int BlenderTimeoutMinutes { get; init; } = 15;
    /// <summary>LITHOPHANE (2026.1107) — Python used to run
    /// the mesh generator, and the mesh script itself.
    /// Defaults: "python" from PATH, and
    /// tools\lithophane-mesh.py under the bridge install
    /// folder (Config.AppDir). Both are free (Python + numpy
    /// + Pillow + trimesh, pip-installable); a generation job
    /// fails honestly when either is missing, instead of
    /// inventing a mesh.</summary>
    [JsonPropertyName("lithophane_python_path")] public string? LithophanePythonPath { get; init; }
    [JsonPropertyName("lithophane_mesh_script")] public string? LithophaneMeshScript { get; init; }
    /// <summary>Non-3D printer queues the owner picked by Windows
    /// queue name (Oct 24, 2026). These are NOT 3D printers and
    /// are never in PrinterRegistry: no 3D job, farm job, or
    /// safety check ever touches them. Label/document output
    /// only, once a dashboard route exists for it.</summary>
    [JsonPropertyName("non3d_printers")] public List<string> Non3DPrinters { get; init; } = new();
    /// <summary>ACCESS-CODE PERSIST (2026.1129.1777, contract
    /// §R.3): dashboard codes this bridge PROVED wrong — the
    /// printer refused one with NotAuthorized while the local
    /// config code worked. Keyed by normalized serial
    /// (lowercase, trimmed), value the rejected dashboard
    /// code. A code in this map is never re-adopted, across
    /// restarts; a CHANGED dashboard value (different from
    /// the mapped one) is adopted normally. Values are
    /// DPAPI-protected on save and unprotected on load,
    /// exactly like a printer's AccessCode (Config.cs).</summary>
    [JsonPropertyName("rejected_dashboard_codes")] public Dictionary<string, string> RejectedDashboardCodes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>THERMAL LABEL PRINTING (2026.1114.2145,
    /// contract §S) — Windows printer name of the FlashLabel
    /// Y43BT thermal label printer (official FlashLabel
    /// driver queue "Y43BT Label" on USB001 on 3d1PC; the
    /// old generic driver's "POS-80" queue must NOT be
    /// used — it runs the old driver and offers no 4x6
    /// size). The dashboard queues print jobs for this
    /// machine and the bridge prints them on this queue
    /// at 4x6 only. Default "Y43BT Label" (2026.1115.2146):
    /// a stock config works with no edits, and the name is
    /// changeable here (no rebuild) if Windows ever renames
    /// the queue — e.g. after a driver reinstall
    /// ("Y43BT Label (Copy 1)"). The bridge prints ONLY on
    /// this named queue and refuses to print when it is not
    /// installed.</summary>
    [JsonPropertyName("thermal_printer_name")] public string ThermalPrinterName { get; init; } = "Y43BT Label";
    /// <summary>Action1 agent installer (2277). LOCAL PATH ONLY, set
    /// when the operator picks the account-tied installer they
    /// downloaded from their own Action1 console. Never a URL,
    /// never a token, never committed with a real value: the
    /// example config leaves this blank, and a real path lives
    /// only in bridge-config.json on the PC.</summary>
    [JsonPropertyName("action1_installer_path")] public string? Action1InstallerPath { get; init; }
    /// <summary>Action1 agent download link (2282). LOCAL ONLY, set
    /// when the operator pastes the account-tied download link
    /// from their own Action1 console (Other Options → Direct
    /// download) into the tray menu prompt. Never a token on
    /// its own, never committed with a real value, never
    /// logged, never sent to the dashboard: the example config
    /// leaves this blank, and a real link lives only in
    /// bridge-config.json on the PC. The tray menu downloads
    /// from this link (Action1 host only, .msi only) and then
    /// installs from the downloaded file, so the operator no
    /// longer has to download and pick a file by hand.</summary>
    [JsonPropertyName("action1_download_url")] public string? Action1DownloadUrl { get; init; }
    /// <summary>Google Drive for Desktop fallback read
    /// (2026.1105). Local root of the Drive for Desktop sync
    /// (the "My Drive" folder on the mounted virtual drive).
    /// Blank = auto-detect from the mounted virtual drive's
    /// volume label (DriveDesktopClient.VirtualDriveLetter)
    /// + "My Drive". Set this only when the virtual drive
    /// letter or the sync folder was moved. Never a URL,
    /// never a credential — a local path only, and it lives
    /// only in bridge-config.json on the PC.</summary>
    [JsonPropertyName("drive_sync_root")] public string? DriveSyncRoot { get; init; }
    /// <summary>Folder under the Drive sync root holding model
    /// (.3mf) files, as created on the dashboard's Drive
    /// files tab. Default "3MF files".</summary>
    [JsonPropertyName("drive_3mf_folder")] public string Drive3mfFolder { get; init; } = "3MF files";
    /// <summary>Folder under the Drive sync root holding sliced
    /// G-code files (.gcode/.gco/.gcode.3mf plates), as
    /// created on the dashboard's Drive files tab. Default
    /// "Sliced G-code files". Farm jobs fall back to this
    /// folder when the dashboard file download fails.</summary>
    [JsonPropertyName("drive_sliced_folder")] public string DriveSlicedFolder { get; init; } = "Sliced G-code files";
    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139) —
    /// dashboard-held slicer default install locations
    /// (CONTRACT.md §Q.1/Q.5), keyed by slicer word
    /// ("bambu-studio" / "snapmaker-orca" / "orcaslicer")
    /// to a default install directory. Served by GET
    /// bridge/machine-config and written into
    /// bridge-setup.json for new installs; SlicerSetup
    /// discovers slicers there. '' / absent = not set —
    /// the C:\Program Files fallback applies. Bridge-local
    /// only, never sent to the dashboard (the dashboard
    /// already holds these values).</summary>
    [JsonPropertyName("slicer_default_locations")] public Dictionary<string, string> SlicerDefaultLocations { get; init; } = new();
    /// <summary>SPOOL TRACKING (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.28): the operator-recorded starting
    /// grams per spool, keyed "serial:slot" (slot = the
    /// global tray number, e.g. "22E...:3"). The ONLY
    /// bridge-local source of a starting amount — the
    /// bridge never invents one, and a tray with no entry
    /// here reports remaining unknown. Bridge-local only,
    /// never sent to the dashboard. Dashboard follow-up:
    /// serve spool_remaining_g per tray on farm/jobs.</summary>
    [JsonPropertyName("spool_start_grams")] public Dictionary<string, double> SpoolStartGrams { get; init; } = new();
    /// <summary>SPOOLMAN (P3, 2026.1208,
    /// u1control-code-review §3 P3): Spoolman on 3d1PC is
    /// the filament system of record. OFF by default —
    /// when false the Spoolman client is inert and the
    /// bridge behaves exactly as before (local
    /// SpoolTracker only). When true the bridge reads
    /// Spoolman (Phase 1 snapshot for the dashboard
    /// filament tabs) and books grams used on finish
    /// (Phase 2, PUT /spool/{id}/use) for the spool bound
    /// to the printer+toolhead by its Spoolman location.
    /// Spoolman stays LAN-only (see spoolman_url) and is
    /// never exposed publicly; the dashboard never writes
    /// to it. Bridge-local only, never sent to the
    /// dashboard.</summary>
    [JsonPropertyName("spoolman_enabled")] public bool SpoolmanEnabled { get; init; }
    /// <summary>SPOOLMAN (P3, 2026.1208): direct Spoolman
    /// base URL, used only when the printer's Moonraker
    /// has no Spoolman link of its own (the proxy is
    /// tried first). Default http://localhost:7912 —
    /// Spoolman on 3d1PC. A non-http(s) value disables
    /// direct REST; the proxy still works.</summary>
    [JsonPropertyName("spoolman_url")] public string SpoolmanUrl { get; init; } = "http://localhost:7912";
    [JsonPropertyName("printers")] public List<PrinterConfig> Printers { get; init; } = new();
}

/// <summary>One queued physical-line job, assigned by the dashboard.
/// Digital lines never appear here: the dashboard never sends them.</summary>
public sealed record DashboardJob
{
    [JsonPropertyName("job_key")] public string JobKey { get; init; } = "";
    [JsonPropertyName("order_id")] public long OrderId { get; init; }
    [JsonPropertyName("printer_name")] public string PrinterName { get; init; } = "";
    [JsonPropertyName("items")] public List<DashboardJobItem> Items { get; init; } = new();
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    /// <summary>Dashboard's own safety verdict for this job: "ready" or
    /// "held". The bridge executes ONLY "ready" jobs, and still runs
    /// its start-time interlock (see Safety) before forwarding start.</summary>
    [JsonPropertyName("safety_verdict")] public string SafetyVerdict { get; init; } = "held";
    /// <summary>Dashboard-hosted URL of the already-sliced print file
    /// (3MF/G-code). The bridge downloads and forwards it; it never
    /// slices, meshes, or modifies it.</summary>
    [JsonPropertyName("file_url")] public string FileUrl { get; init; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; init; } = "";
    [JsonPropertyName("file_sha256")] public string FileSha256 { get; init; } = "";
    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles):
    /// per-gate debug toggles for this job, served by the
    /// dashboard on farm/jobs (CONTRACT.md §A) and read by
    /// FarmPoller. The legacy bridge/jobs path does not serve
    /// them, so a DashboardJob built from that endpoint always
    /// carries all gates ON — the farm path is where the
    /// toggles bite. A gate the dashboard does not name stays
    /// ON: Safety.InterlockRefusal skips only the AMS
    /// material/color refusal when Ams is false, and only the
    /// idle refusal when PrinterLive is false; the dashboard
    /// verdict check ("ready") is never toggled.</summary>
    [JsonIgnore] public GateToggles GateToggles { get; init; } = new();
}

/// <summary>Per-gate debug toggles for one farm job (2026.1126.
/// 1770-gate-toggles, dashboard 0287). Wire shape: a JSON
/// object on GET farm/jobs, keys `ams`, `slice`,
/// `printer_live`, `wake`, each boolean. true = the gate is
/// enforced (ON); false = the gate is bypassed (debug OFF).
/// All default true: an absent `gate_toggles` field, an
/// absent key, or an explicit null all mean "that gate ON"
/// (the bridge coalesces null to a fresh all-true instance
/// at every use site — see FarmJob.Gates — so a missing
/// field can never silently turn a gate off).</summary>
public sealed record GateToggles
{
    [JsonPropertyName("ams")] public bool Ams { get; init; } = true;
    [JsonPropertyName("slice")] public bool Slice { get; init; } = true;
    [JsonPropertyName("printer_live")] public bool PrinterLive { get; init; } = true;
    [JsonPropertyName("wake")] public bool Wake { get; init; } = true;
}

/// <summary>Bed-clear re-check cadence for one farm job
/// (2026.1203.1787-bed-clear-recheck, dashboard 0324).
/// Wire shape: a JSON object on GET farm/jobs, keys
/// `waiting_minutes`, `idle_minutes`,
/// `post_finish_minutes`, each minutes. Defaults are
/// Marlena's numbers (5 / 60 / 15): while a job waits on
/// the bed-clean hold, while no job waits, and once after
/// the last job's finished signal. Effective() is the
/// only way to read these: a null object, a missing key
/// (0 after deserialization), or a value outside its
/// range all read as the default for that key — a
/// dashboard that serves nothing paces the re-check at
/// 5 / 60 / 15, and a bad value can never spin the
/// re-check every tick or stall it.</summary>
public sealed record BedClearRecheckSettings
{
    public const int DefaultWaitingMinutes = 5;
    public const int DefaultIdleMinutes = 60;
    public const int DefaultPostFinishMinutes = 15;
    public const int WaitingMin = 1;
    public const int WaitingMax = 120;
    public const int IdleMin = 5;
    public const int IdleMax = 1440;
    public const int PostFinishMin = 1;
    public const int PostFinishMax = 120;

    [JsonPropertyName("waiting_minutes")] public int WaitingMinutes { get; init; }
    [JsonPropertyName("idle_minutes")] public int IdleMinutes { get; init; }
    [JsonPropertyName("post_finish_minutes")] public int PostFinishMinutes { get; init; }

    public static BedClearRecheckSettings Defaults => new()
    {
        WaitingMinutes = DefaultWaitingMinutes,
        IdleMinutes = DefaultIdleMinutes,
        PostFinishMinutes = DefaultPostFinishMinutes,
    };

    public static BedClearRecheckSettings Effective(BedClearRecheckSettings? served)
    {
        if (served is null) return Defaults;
        return new BedClearRecheckSettings
        {
            WaitingMinutes = served.WaitingMinutes >= WaitingMin && served.WaitingMinutes <= WaitingMax
                ? served.WaitingMinutes : DefaultWaitingMinutes,
            IdleMinutes = served.IdleMinutes >= IdleMin && served.IdleMinutes <= IdleMax
                ? served.IdleMinutes : DefaultIdleMinutes,
            PostFinishMinutes = served.PostFinishMinutes >= PostFinishMin && served.PostFinishMinutes <= PostFinishMax
                ? served.PostFinishMinutes : DefaultPostFinishMinutes,
        };
    }
}

/// <summary>A Print Farm job from GET farm/jobs, plus its
/// dispatch command. AUTO-START BUILD (2026.1029 farm-auto):
/// farm jobs now carry their file-delivery fields (the
/// dashboard has served them since the farm build), so the
/// FarmPoller execution stage can download, upload, and
/// start them. A job with FileMissing, FileNeedsSlicing, or
/// a non-sliced FileKind is never started — it is held and
/// logged, never guessed into a print.</summary>
public sealed record FarmJob
{
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("order_id")] public long OrderId { get; init; }
    [JsonPropertyName("printer")] public string Printer { get; init; } = "";
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("printer_type")] public string PrinterType { get; init; } = "";
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("qty")] public int Qty { get; init; } = 1;
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    /// <summary>Dashboard bed flag for this job. READ ONLY
    /// since 2026.1125.1766-remove-bed-check: the automatic
    /// empty-bed gate is gone on all printers, so this flag
    /// never gates a start on the bridge (nor on the
    /// dashboard since 0279). Kept on the wire — no
    /// contract change.</summary>
    [JsonPropertyName("bed_confirmed")] public bool BedConfirmed { get; init; }
    [JsonPropertyName("ams_confirmed")] public bool AmsConfirmed { get; init; }
    /// <summary>BED WATCH BUILD (2026.1109): how the bed check
    /// for this job is done. "printer" means the dashboard
    /// delegated the bed check to the printer's own
    /// start-time foreign-object detection (Bambu only, per
    /// Marlena's Nov 9 choice); anything else, including
    /// absent, means manual bed confirmation on the
    /// dashboard side (bed_confirmed flag). The bridge never
    /// invents this: an absent or unknown value is manual.
    /// Since 2026.1125.1766-remove-bed-check the value only
    /// selects the post-dispatch bed-watch monitor for a
    /// Bambu job (HMS 0300-8017) — it never gates a start.</summary>
    [JsonPropertyName("bed_check")] public string BedCheck { get; init; } = "";
    /// <summary>True only when the dashboard explicitly
    /// delegated the bed check to the printer ("printer").</summary>
    public bool BedCheckDelegatedToPrinter =>
        string.Equals((BedCheck ?? "").Trim(), "printer", StringComparison.OrdinalIgnoreCase);
    [JsonPropertyName("dispatch")] public string Dispatch { get; init; } = "";
    /// <summary>Authenticated dashboard file route for this
    /// job (GET farm/file?job_id=...). Empty when the file
    /// is missing — never a broken or public URL.</summary>
    [JsonPropertyName("file_url")] public string FileUrl { get; init; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; init; } = "";
    [JsonPropertyName("file_sha256")] public string FileSha256 { get; init; } = "";
    /// <summary>"sliced" for a verified G-code file, anything
    /// else (including "unsliced") means do not start.</summary>
    [JsonPropertyName("file_kind")] public string FileKind { get; init; } = "";
    [JsonPropertyName("file_missing")] public bool FileMissing { get; init; }
    [JsonPropertyName("file_needs_slicing")] public bool FileNeedsSlicing { get; init; }
    [JsonPropertyName("plate")] public string Plate { get; init; } = "";
    /// <summary>Dashboard job's AMS/slot label as entered by the
    /// operator (free text, e.g. "1" or "AMS A2"). The bridge
    /// maps it to a tool index only via
    /// GcodeFileParser.SlotToToolIndex; unmappable values
    /// stay unknown, never guessed.</summary>
    [JsonPropertyName("ams_slot")] public string AmsSlot { get; init; } = "";
    /// <summary>MULTI-TRAY (2026.1203.1790-multi-tray):
    /// per-filament-position AMS slot labels, parallel to the
    /// plate's filament positions — AmsSlots[i] is the slot
    /// (A-form, e.g. "A3") for filament position i. Served by
    /// the dashboard for a multi-filament job; empty/absent
    /// means the job carries only the single `ams_slot` (the
    /// single-tray path, unchanged). A blank or unmappable
    /// entry for a position the plate uses means that position
    /// has no tray — the pre-send verifier refuses naming the
    /// missing positions, never defaults to a tray.</summary>
    [JsonPropertyName("ams_slots")] public string[] AmsSlots { get; init; } = Array.Empty<string>();
    /// <summary>X2D AUX-REACH PLUMBING (2026.1204.1798-aux-
    /// reach, CONTRACT.md Sec. Q.1, dashboard 0353): the
    /// AMS-unit -> nozzle map for THIS job's printer,
    /// served with every farm job — object keyed by AMS
    /// unit id (string keys), values are nozzle numbers
    /// (1 = main, 2 = aux): {"0": 1, "1": 2} on the shop
    /// X2D. The FarmPoller passes it to the pre-send
    /// verifier's routing check when it carries any usable
    /// entry (the freshest map — no bridge restart needed
    /// for a map change); otherwise the adapter's map
    /// (machine-config, or the X2D default) stands. The
    /// adapter's own aux-feed verdict still reads the
    /// machine-config map, which is built at status time,
    /// not per job.</summary>
    [JsonPropertyName("ams_nozzle_map")] public Dictionary<string, int> AmsNozzleMap { get; init; } = new();
    /// <summary>FILAMENT OVERRIDE (2026.1206.1802-filament-
    /// override, Route B — dashboard UI owed): the per-job
    /// colour override served on the farm job as
    /// `filament_override` ({ position: { material, colour } },
    /// positions 0-based in project order). NAMED model field
    /// since 2026.1206.1803-queue-clearing (the promotion the
    /// 1802 build flagged as owed): the contract checker
    /// requires a named property for a CONTRACT.json
    /// `bridge_reads` entry, and the dashboard serves the
    /// field since 2026.1206.0372-route-b. The raw per-position
    /// entries ride here as JsonElements so the `color` inner-
    /// key alias and the "any" colour keep parsing through
    /// AutoRemap.ParseOverrides exactly as the extension-data
    /// path did. The extension-data fallback below stays for
    /// payloads that carry the field outside this property
    /// (older harness-built jobs); a live dashboard payload
    /// populates this property and never reaches extension
    /// data. The override is per-job only and applied in
    /// memory at send time — never stored on the file, never
    /// applied to another job.</summary>
    [JsonPropertyName("filament_override")] public Dictionary<string, JsonElement>? FilamentOverrideJson { get; init; }
    /// <summary>The parsed per-job colour overrides: the named
    /// `filament_override` property first, the extension-data
    /// field second (older payloads / harness-built jobs).
    /// Empty when the job carries no override.</summary>
    [JsonIgnore] public IReadOnlyDictionary<int, AutoRemap.FilamentOverride> FilamentOverrides
    {
        get
        {
            if (FilamentOverrideJson is not null && FilamentOverrideJson.Count > 0)
                return AutoRemap.ParseOverrides(FilamentOverrideJson);
            if (ExtensionData is null)
                return new Dictionary<int, AutoRemap.FilamentOverride>();
            foreach (var kv in ExtensionData)
            {
                if (string.Equals(kv.Key, "filament_override", StringComparison.OrdinalIgnoreCase))
                    return AutoRemap.ParseOverrides(kv.Value);
            }
            return new Dictionary<int, AutoRemap.FilamentOverride>();
        }
    }
    /// <summary>True when the job payload carries a
    /// `filament_override` field at all (even an unparseable
    /// one) — lets the poller log a malformed override instead
    /// of silently printing the file's colours. The named
    /// property counts when it carries at least one entry;
    /// an empty object counts as no field.</summary>
    [JsonIgnore] public bool HasFilamentOverrideField
    {
        get
        {
            if (FilamentOverrideJson is not null && FilamentOverrideJson.Count > 0)
                return true;
            if (ExtensionData is null)
                return false;
            foreach (var key in ExtensionData.Keys)
            {
                if (string.Equals(key, "filament_override", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
    [JsonPropertyName("library_file_id")] public string LibraryFileId { get; init; } = "";
    [JsonPropertyName("sku")] public string Sku { get; init; } = "";
    [JsonPropertyName("configured_build_plate_type")] public string ConfiguredBuildPlateType { get; init; } = "";
    [JsonPropertyName("detected_build_plate_type")] public string DetectedBuildPlateType { get; init; } = "";
    [JsonPropertyName("source_file_name")] public string SourceFileName { get; init; } = "";
    /// <summary>Printer model the sliced file was recorded
    /// for ("" = not recorded, never guessed). A known
    /// mismatch against the target printer holds the job.</summary>
    [JsonPropertyName("sliced_for")] public string SlicedFor { get; init; } = "";
    [JsonPropertyName("sliced_for_target")] public string SlicedForTarget { get; init; } = "";
    [JsonPropertyName("sliced_for_models")] public List<string> SlicedForModels { get; init; } = new();
    /// <summary>GATE TOGGLES (2026.1126.1770-gate-toggles,
    /// dashboard 0287): per-gate debug toggles served on
    /// farm/jobs. Null when the dashboard serves no
    /// `gate_toggles` field for this job — never a missing
    /// gate: use Gates, which coalesces null to all-true.</summary>
    [JsonPropertyName("gate_toggles")] public GateToggles? GateToggles { get; init; }
    /// <summary>2026.1203.1787-bed-clear-recheck: the
    /// bed-clear re-check cadence served on farm/jobs
    /// (dashboard 0324), in minutes. Null when the
    /// dashboard serves no `bed_clear_recheck` field for
    /// this job — never a missing cadence: use
    /// BedClearRecheckEffective, which coalesces null to
    /// Marlena's defaults (5 waiting / 60 idle / 15
    /// post-finish) and clamps out-of-range values to
    /// those defaults.</summary>
    [JsonPropertyName("bed_clear_recheck")] public BedClearRecheckSettings? BedClearRecheck { get; init; }
    /// <summary>Effective re-check cadence for this job:
    /// the served object, or Marlena's defaults when the
    /// field is absent or null. Every cadence site reads
    /// this, never BedClearRecheck directly, so a missing
    /// field paces the re-check at 5 / 60 / 15.</summary>
    [JsonIgnore] public BedClearRecheckSettings BedClearRecheckEffective => BedClearRecheckSettings.Effective(BedClearRecheck);
    /// <summary>Effective toggles for this job: the served
    /// object, or all-true when the field is absent or null.
    /// Every gate site reads this, never GateToggles
    /// directly, so a missing field defaults every gate ON.</summary>
    [JsonIgnore] public GateToggles Gates => GateToggles ?? new GateToggles();
    /// <summary>AI FAILURE DETECTION (2026.1206.1807-
    /// failure-detection, dashboard 0378, CONTRACT.md §U):
    /// true when the operator ignored the failure warning
    /// for THIS print (job-card "Ignore this warning"). The
    /// bridge skips detection for that job entirely and never
    /// re-alerts it. False / absent = detection active.</summary>
    [JsonPropertyName("failure_ignored")] public bool FailureIgnored { get; init; }
    /// <summary>AI FAILURE DETECTION (2026.1206.1807-
    /// failure-detection, dashboard 0378, CONTRACT.md §U):
    /// farm-wide auto-pause value repeated on every job, like
    /// gate_toggles. True only when the owner enabled
    /// auto-pause; default false. The bridge pauses the
    /// printer on a confirmed detection ONLY when this is
    /// true — alerts-only until the owner enables it. A
    /// missing field defaults false on the bridge (bool
    /// default), so there is no code path that pauses without
    /// this flag being true.</summary>
    [JsonPropertyName("failure_detection_auto_pause")] public bool FailureDetectionAutoPause { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G10):
    /// extension data for fields the dashboard does not
    /// yet serve as named properties (same pattern as
    /// FarmControl's extension data, 2026.1123.1761).
    /// `source_url` / `source_sha256` are now named
    /// properties below (contract check needs named
    /// properties — extension data is invisible to it);
    /// ExtensionData stays for genuinely unknown future
    /// fields only. The bridge never invents these —
    /// absent means "".</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; init; }
    /// <summary>G10: dashboard-supplied download URL for
    /// the file, when the job carries no `file_url`.
    /// "" when absent. Only ever printed after a SHA-256
    /// match against SourceSha256 (see FarmPoller).
    /// Named property (not extension data) so the
    /// contract check can see it.</summary>
    [JsonPropertyName("source_url")] public string SourceUrl { get; init; } = "";
    /// <summary>G10: expected SHA-256 (lowercase hex) of
    /// the file at SourceUrl. "" when absent — and a job
    /// with a source_url but no source_sha256 is HELD,
    /// never printed unverified. Named property (not
    /// extension data) so the contract check can see
    /// it.</summary>
    [JsonPropertyName("source_sha256")] public string SourceSha256 { get; init; } = "";
    /// <summary>OFFLINE-FIRST QUEUE / SHIP-BY / BATCH
    /// (Bridge V2a, 2026.1207, CONTRACT.md §F.27/§F.31/
    /// §F.33): fields the dashboard does NOT serve yet,
    /// read via extension data (the pre-0322 source_url
    /// pattern) so the contract checker — which only sees
    /// named JsonPropertyName props — stays green until
    /// the dashboard serves them. `ship_by` is the
    /// order's ship-by date (ISO date or unix seconds);
    /// `batch_mode` is true when the dashboard wants this
    /// job's copies spread across printers; `copy_of` /
    /// `copy_index` mark a batch child job (parent job id
    /// + 1-based copy number). All absent = today's
    /// behaviour. Named props + CONTRACT.json entries
    /// land when the dashboard serves them (dashboard
    /// follow-up).</summary>
    [JsonIgnore] public string? ShipBy => ExtensionString("ship_by");
    [JsonIgnore] public bool BatchMode => ExtensionBool("batch_mode");
    [JsonIgnore] public string? CopyOf => ExtensionString("copy_of");
    [JsonIgnore] public int? CopyIndex => ExtensionInt("copy_index");
    private string? ExtensionString(string key)
    {
        if (ExtensionData is null) return null;
        foreach (var kv in ExtensionData)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            return kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.GetRawText();
        }
        return null;
    }
    private bool ExtensionBool(string key)
    {
        if (ExtensionData is null) return false;
        foreach (var kv in ExtensionData)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Value.ValueKind == JsonValueKind.True) return true;
            if (kv.Value.ValueKind == JsonValueKind.String && bool.TryParse(kv.Value.GetString(), out var b)) return b;
            if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out var n)) return n != 0;
        }
        return false;
    }
    private int? ExtensionInt(string key)
    {
        if (ExtensionData is null) return null;
        foreach (var kv in ExtensionData)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out var n)) return n;
            if (kv.Value.ValueKind == JsonValueKind.String && int.TryParse(kv.Value.GetString(), out var s)) return s;
        }
        return null;
    }
}

/// <summary>One in-dashboard slice request from GET
/// farm/slice-jobs (AUTO-START BUILD). The dashboard
/// records these when the Slice action is used on a File
/// Library entry; the bridge downloads the library file,
/// runs the slicer CLI on the shop PC, verifies the
/// G-code, and reports it back. The bridge never slices
/// on the web server and never invents settings: preset
/// files come from the bridge's local slicer presets
/// folder, named in the job. Slicer values: "orcaslicer",
/// "snapmaker-orca", "bambu-studio".</summary>
public sealed record SliceJob
{
    [JsonPropertyName("slice_job_id")] public string SliceJobId { get; init; } = "";
    [JsonPropertyName("library_file_id")] public string LibraryFileId { get; init; } = "";
    /// <summary>Authenticated dashboard route serving the
    /// library file bytes for this slice job.</summary>
    [JsonPropertyName("input_url")] public string InputUrl { get; init; } = "";
    [JsonPropertyName("input_sha256")] public string InputSha256 { get; init; } = "";
    [JsonPropertyName("slicer")] public string Slicer { get; init; } = "";
    /// <summary>Printer model the slice is for; becomes the
    /// library entry's "Sliced for" value on success.</summary>
    [JsonPropertyName("target_model")] public string TargetModel { get; init; } = "";
    /// <summary>Plate number to slice (1-based; 0 = all
    /// plates, in which case plate_1.gcode is reported).</summary>
    [JsonPropertyName("plate")] public int Plate { get; init; } = 1;
    /// <summary>Preset JSON file names under the bridge's
    /// slicer presets folder (full exported presets, never
    /// fragments — the slicer CLI does not resolve
    /// inherits/include, and an unresolved preset slices
    /// "successfully" onto a generic bed).</summary>
    [JsonPropertyName("preset_printer")] public string PresetPrinter { get; init; } = "";
    [JsonPropertyName("preset_process")] public string PresetProcess { get; init; } = "";
    [JsonPropertyName("preset_filament")] public string PresetFilament { get; init; } = "";
    /// <summary>Copy count the dashboard sends on the slice job
    /// (CONTRACT.md §E.1, dashboard 0256). 1 is a single copy; a
    /// missing, zero or negative value also reads as 1 (legacy
    /// jobs carry no quantity field at all). The bridge arranges
    /// this many copies on the plate for a quantity above 1 and
    /// verifies the sliced output carries them (SliceQuantity);
    /// quantity 1 slices exactly as before.</summary>
    [JsonPropertyName("quantity")] public int Quantity { get; init; } = 1;
    /// <summary>U1 TOOL ASSIGNMENT (2026.1125.1765, contract
    /// §E.1): the toolhead the sliced G-code must declare
    /// (0-3). Absent (or 0) = today's behavior: the model lands
    /// on extruder 1 and the file declares T0. The dashboard
    /// sets it when the file's (or the requesting job's)
    /// material+color matches a live slot on the target printer;
    /// the bridge never invents it. Only snapmaker-orca honors
    /// it — other slicers ignore it. A value outside 0-3 fails
    /// the slice honestly, never clamped or guessed.</summary>
    [JsonPropertyName("target_tool")] public int TargetTool { get; init; } = 0;
    /// <summary>SUPPORTS (2026.1206.1803, contract §E.1,
    /// Marlena Dec 6 10:11/10:12/10:13): the support
    /// filament the dashboard sends for this slice job.
    /// support_material is the material name (e.g. "PLA",
    /// "PETG"); support_color the colour name or hex, or
    /// the literal "any" (a random tray of the support type
    /// at dispatch); support_explicit true means the user
    /// DELIBERATELY selected this support type — the only
    /// automatic path to a different support type is the
    /// FILE's own definition. When support_explicit is
    /// false/absent and the file defines a support type,
    /// the file's wins; otherwise supports use the model
    /// type. The bridge never invents a support type: an
    /// explicit choice with a blank material fails the
    /// slice honestly. support_color never changes the
    /// slice preset (colour never changes slice properties)
    /// — it is carried for the dispatch-time tray match.</summary>
    [JsonPropertyName("support_material")] public string SupportMaterial { get; init; } = "";
    [JsonPropertyName("support_color")] public string SupportColor { get; init; } = "";
    [JsonPropertyName("support_explicit")] public bool SupportExplicit { get; init; }
    /// <summary>Aux-reach constraint (2026.1204.1798-aux-
    /// reach, contract §E.1): minimum X (mm) every
    /// arranged copy must satisfy, so a job sliced for
    /// the aux nozzle lands inside the aux-reachable
    /// area (X >= 20.5 mm on the X2D, gate 21.0 mm).
    /// The slice engine clamps the value UP to
    /// AuxReach.AuxGateMinXmm and narrows the printer
    /// preset's printable_area so the arranger places
    /// every copy at or right of it. Absent / <= 0 = no
    /// constraint (today's behavior, unshifted). Only
    /// the dashboard sets this; the bridge never
    /// invents a constraint for a job.</summary>
    [JsonPropertyName("arrange_min_x_mm")] public double? ArrangeMinXMm { get; init; }
    /// <summary>ORDERS GET PRIORITY (contract E.1, Marlena
    /// Dec 12, 2026): true when this slice was queued for a
    /// real order job. The dashboard stamps and serves it;
    /// the bridge claims order slices ahead of stock/test/
    /// AutoPrint job slices and library pre-slices, whatever
    /// order they were served in. Absent/false = today's
    /// behavior. The bridge never invents it.</summary>
    [JsonPropertyName("order_priority")] public bool OrderPriority { get; init; }
    [JsonPropertyName("replenishment_priority")] public bool ReplenishmentPriority { get; init; }
    /// <summary>Slice origin as the dashboard stamps it:
    /// "job" (a waiting print job), "library" (pre-slice),
    /// "drop-upload", or "" on a legacy record. Claim tier
    /// only — never a gate.</summary>
    [JsonPropertyName("origin")] public string Origin { get; init; } = "";
    [JsonPropertyName("configured_build_plate_type")] public string ConfiguredBuildPlateType { get; init; } = "";
    [JsonPropertyName("sku")] public string Sku { get; init; } = "";
    [JsonPropertyName("source_file_name")] public string SourceFileName { get; init; } = "";
}

/// <summary>One thermal print job from GET farm/print-jobs
/// (THERMAL LABEL PRINTING, 2026.1114.2145, contract §S.1,
/// dashboard 0188). The dashboard queues one when a shipping
/// label is bought with thermal auto-print ON (shipping label
/// + 4x6 packing sheet), or one test job from the Test Print
/// button. The bridge downloads the document PNG from
/// document_url, verifies it against document_sha256, prints
/// it on the Y43BT Label queue at 4x6 only, and reports started/done/
/// failed. The record carries ONLY the fields the bridge
/// reads (the ✓ fields in §S.1) — status, machine_id,
/// created_at and reason are served too but the bridge does
/// not read them, so they are not in this record (the
/// contract checker enforces the exact set).</summary>
public sealed record PrintJob
{
    [JsonPropertyName("print_job_id")] public string PrintJobId { get; init; } = "";
    [JsonPropertyName("document")] public string Document { get; init; } = "";
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("order_id")] public string OrderId { get; init; } = "";
    [JsonPropertyName("shipment_id")] public string ShipmentId { get; init; } = "";
    [JsonPropertyName("tracking")] public string Tracking { get; init; } = "";
    /// <summary>Authenticated dashboard route serving the
    /// document PNG bytes for this print job (GET
    /// farm/print-file?print_job_id=…).</summary>
    [JsonPropertyName("document_url")] public string DocumentUrl { get; init; } = "";
    [JsonPropertyName("document_sha256")] public string DocumentSha256 { get; init; } = "";
    /// <summary>Always "png" — the bridge prints PNG only
    /// and refuses any other format before printing.</summary>
    [JsonPropertyName("document_format")] public string DocumentFormat { get; init; } = "";
    /// <summary>Number of copies; the dashboard always sends
    /// 1.</summary>
    [JsonPropertyName("copies")] public int Copies { get; init; } = 1;
}

/// <summary>Dashboard-held per-machine config from GET
/// bridge/machine-config (CONTRACT.md §Q.1, 2026.1109.2139).
/// One flat object (no envelope). The bridge fetches it on
/// startup and whenever a heartbeat/status response carries
/// a machine_config_version higher than the version it last
/// applied. slicer_paths are applied only for slicers whose
/// local path is blank or points at a missing exe — a
/// working local path is never clobbered. The printers list
/// is applied only when the local printer list is empty
/// (fresh/rebuilt bridge). The field names here are the
/// contract's exactly — the contract checker reads them
/// from this record.</summary>
public sealed record MachineConfig
{
    [JsonPropertyName("machine_id")] public string MachineId { get; init; } = "";
    [JsonPropertyName("machine_name")] public string MachineName { get; init; } = "";
    /// <summary>Dashboard's slicer default install locations
    /// (Settings / Configuration), keyed by slicer word to
    /// a default install directory; '' = not set.</summary>
    [JsonPropertyName("slicer_default_locations")] public Dictionary<string, string> SlicerDefaultLocations { get; init; } = new();
    /// <summary>Dashboard-held per-machine slicer exe paths,
    /// keyed by slicer word; '' = not configured.</summary>
    [JsonPropertyName("slicer_paths")] public Dictionary<string, string> SlicerPaths { get; init; } = new();
    /// <summary>LOCAL PRINTER DETECTION (2026.1115.2147,
    /// contract §Q.6): the dashboard-selected Windows
    /// queue name for this machine (Settings > thermal
    /// card), '' = none selected. Applied only when
    /// non-empty — an empty value never clobbers the
    /// printer the bridge is already using.</summary>
    [JsonPropertyName("thermal_printer_name")] public string ThermalPrinterName { get; init; } = "";
    [JsonPropertyName("printers")] public List<MachineConfigPrinter> Printers { get; init; } = new();
    [JsonPropertyName("bridge_version_latest")] public string BridgeVersionLatest { get; init; } = "";
    [JsonPropertyName("machine_config_version")] public int MachineConfigVersion { get; init; }
    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): the helper scripts' OWN version number.
    /// Increments only when a script actually changes on
    /// the dashboard — never on an unrelated dashboard
    /// update. The bridge syncs its scripts when this
    /// passes the version it last applied.</summary>
    [JsonPropertyName("scripts_version")] public int ScriptsVersion { get; init; }
    /// <summary>BRIDGE PRIORITY (2026.1111.0177) — printer IP
    /// strings this bridge owns (CONTRACT.md §Q.1), computed
    /// by the dashboard from the bridge priority order +
    /// heartbeat freshness (120 seconds). The bridge skips MQTT
    /// for printers it does not own; an empty list owns nothing.</summary>
    [JsonPropertyName("owned_printers")] public List<string> OwnedPrinters { get; init; } = new();
    /// <summary>U1 STALE-RFID CORRECTION (2026.1206.1808-
    /// u1-rfid-hardening, CONTRACT.md §F.3): the operator's
    /// per-toolhead filament corrections, served with
    /// machine-config. A correction wins over the printer's
    /// own report for that printer+slot until edited or
    /// cleared on the dashboard (which bumps
    /// machine_config_version, so the next fetch replaces
    /// this list wholesale — a cleared correction stops
    /// applying on the next fetch; nothing here is cached
    /// past a fetch). Empty = no corrections.</summary>
    [JsonPropertyName("toolhead_corrections")] public List<ToolheadCorrection> ToolheadCorrections { get; init; } = new();
}

/// <summary>One printer in the dashboard-held machine
/// config (CONTRACT.md §Q.1). The dashboard's stored
/// printer list for this machine — names, IPs, types and
/// serials only; no access codes ever cross here.</summary>
public sealed record MachineConfigPrinter
{
    [JsonPropertyName("printer_name")] public string PrinterName { get; init; } = "";
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("printer_type")] public string PrinterType { get; init; } = "";
    [JsonPropertyName("serial")] public string Serial { get; init; } = "";
    /// <summary>X2D AUX-REACH PLUMBING (2026.1204.1798-
    /// aux-reach, CONTRACT.md Sec. Q.1): the AMS-unit ->
    /// nozzle map the dashboard publishes for this
    /// printer — object keyed by AMS unit id, values are
    /// nozzle numbers (1 = main, 2 = aux): {"0": 1,
    /// "1": 2} on the shop X2D. Absent / empty = the X2D
    /// default on a dual-nozzle printer. The bridge
    /// syncs it into the local PrinterConfig
    /// (MachineConfigSync) and the BambuAdapter reads it
    /// for the aux-feed verdict and the pre-send routing
    /// check. PHP TRAP: a PHP array(0 => 1, 1 => 2)
    /// json_encodes as the LIST [1, 2], not the object
    /// — the dashboard must force the object form.</summary>
    [JsonPropertyName("ams_nozzle_map")] public Dictionary<string, int> AmsNozzleMap { get; init; } = new();
}

/// <summary>One operator per-toolhead filament correction
/// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md §F.3),
/// served inside machine-config's toolhead_corrections.
/// printer = the dashboard's stored serial for the
/// printer when present, else its IP; slot = the 0-based
/// tool index as a string ("2" = T2 / touchscreen slot
/// 3); material + color are the operator's words (color
/// = colour NAME — "Red", not a hex); set_by = who set
/// it; set_at = unix timestamp. The JSON property names
/// are the contract's exactly — the contract checker
/// reads them from this record.</summary>
public sealed record ToolheadCorrection
{
    [JsonPropertyName("printer")] public string Printer { get; init; } = "";
    [JsonPropertyName("slot")] public string Slot { get; init; } = "";
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("set_by")] public string SetBy { get; init; } = "";
    [JsonPropertyName("set_at")] public long SetAt { get; init; }
}

/// <summary>One printer row from GET bridge/device-config
/// (CONTRACT.md §K.3, §F.12, 2026.1129.1775). The pull
/// returns the dashboard's stored device-config blob rows
/// (camelCase, the one exception — §K.3) with the registry's
/// second_address merged in by the dashboard (matched by
/// serial first, then by IP; absent when none is recorded).
/// The bridge reads ONLY these four fields: the identity
/// (deviceId / serial) and the addresses (ip /
/// second_address) — every other blob field (credentials,
/// camera, mac) is Configure-time data the runtime never
/// touches. Unknown fields are ignored by the deserializer.</summary>
public sealed record DeviceConfigPrinter
{
    [JsonPropertyName("ip")] public string Ip { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("serial")] public string Serial { get; init; } = "";
    [JsonPropertyName("second_address")] public string SecondAddress { get; init; } = "";
}

/// <summary>One printer's dashboard-stored LAN access code
/// (2026.1112.2143-printer-access-codes, contract §R): GET
/// /wp-json/c3d-shipping/v1/bridge/printer-access-code?serial=…
/// answers this flat object. AccessCode is the stored code, or
/// "" when the dashboard has none for that printer.</summary>
public sealed record PrinterAccessCode
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("serial")] public string Serial { get; init; } = "";
    [JsonPropertyName("has_code")] public bool HasCode { get; init; }
    [JsonPropertyName("access_code")] public string AccessCode { get; init; } = "";
}

/// <summary>One access-code verify request from GET
/// /wp-json/c3d-shipping/v1/bridge/access-code-verify-requests
/// (2026.1129.0309-access-code-verify + bridge
/// 2026.1129.1777-access-code-persist, CONTRACT.md §R.4).
/// The dashboard queues one when a LAN access code is typed
/// in the Add/Edit printer form; the bridge polls for them,
/// tests the candidate code against the printer with
/// BambuAdapter.TryIdentifyAsync WITHOUT adopting it, and
/// reports the outcome on POST access-code-verify-report.
/// The candidate value is never logged.</summary>
public sealed record AccessCodeVerifyRequest
{
    [JsonPropertyName("verify_id")] public string VerifyId { get; init; } = "";
    [JsonPropertyName("serial")] public string Serial { get; init; } = "";
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("access_code")] public string AccessCode { get; init; } = "";
}

/// <summary>One chat message in a Shop AI chat turn (2026.1210-ai-chat-bridge-relay,
/// CONTRACT.md §Z.1). role is system / user / assistant; the system prompt is
/// first, then the conversation (last 20 turns max). Carried verbatim to
/// Ollama and never logged.</summary>
public sealed record AiChatMessage
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("content")] public string Content { get; init; } = "";
}

/// <summary>One queued Shop AI chat turn from GET
/// /wp-json/c3d-shipping/v1/bridge/ai-chat-requests (2026.1210-ai-chat-bridge-relay,
/// CONTRACT.md §Z.1). The dashboard serves at most one pending request at a
/// time (the oldest unreported one); a request is served until it is reported
/// or expires (15 minutes, same as §R.4). The bridge asks local Ollama for
/// the turn and reports the reply on POST ai-chat-report.</summary>
public sealed record AiChatRequest
{
    [JsonPropertyName("request_id")] public string RequestId { get; init; } = "";
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("messages")] public List<AiChatMessage> Messages { get; init; } = new();
    /// <summary>2026.1212.1756-qwen-local-agent-tools: dashboard-owned
    /// contract fields. tools_enabled turns on the bridge agent tool
    /// loop (QwenAgentTools); suggest_only keeps write/approval tools
    /// as proposals. Defaults are the safe side: tools off, and
    /// suggest-only on if the dashboard ever omits the field.</summary>
    [JsonPropertyName("tools_enabled")] public bool ToolsEnabled { get; init; }
    [JsonPropertyName("suggest_only")] public bool SuggestOnly { get; init; } = true;
    /// <summary>2026.1212.1803-shared-log-handoff-gate: the other
    /// two gate legs. Tool execution needs tools_enabled +
    /// developer_mode + hardware_capable + the bridge's local
    /// hardware recheck (QwenHardwareGate); anything else forces
    /// suggest-only with the exact reason. Defaults off.</summary>
    [JsonPropertyName("developer_mode")] public bool DeveloperMode { get; init; }
    [JsonPropertyName("hardware_capable")] public bool HardwareCapable { get; init; }
}

/// <summary>One bridge helper script from GET
/// /wp-json/c3d-shipping/v1/bridge/scripts (2026.1116.0210,
/// contract §T). Name is the relative path under the bridge
/// tools/ folder (e.g. 3mf-to-stl.py, blender/clean_for_print.py).
/// Version is the dashboard build version the script shipped in
/// (informational — the bridge compares Sha256, never Version).
/// Sha256 is the lowercase hex SHA-256 of the decoded bytes;
/// ContentBase64 is the script bytes, base64-encoded.</summary>
public sealed record BridgeScript
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("content_base64")] public string ContentBase64 { get; init; } = "";
}

/// <summary>One Blender mesh job from GET farm/blender-jobs
/// (2026.1109.0163-blender-mesh-tool). The dashboard records
/// these when the Check mesh / Fix mesh button is used on a
/// File Library entry; the bridge runs Blender headless on
/// the library file and reports the result back. mesh_check
/// runs mesh_report.py and reports the counts; mesh_fix runs
/// mesh_report.py, clean_for_print.py (Recipe A), then
/// mesh_report.py again, and reports before/after counts
/// plus the fixed STL. Action values: "mesh_check",
/// "mesh_fix". input_ext is the library file's extension
/// ("3mf" / "stl" / "obj" / "glb" / "gltf" / "ply") — a
/// 3MF input is converted to STL on the bridge before
/// Blender sees it, because Blender has no 3MF importer.</summary>
public sealed record BlenderJob
{
    [JsonPropertyName("blender_job_id")] public string BlenderJobId { get; init; } = "";
    [JsonPropertyName("library_file_id")] public string LibraryFileId { get; init; } = "";
    /// <summary>Authenticated dashboard route serving the
    /// library file bytes for this Blender job.</summary>
    [JsonPropertyName("input_url")] public string InputUrl { get; init; } = "";
    [JsonPropertyName("input_sha256")] public string InputSha256 { get; init; } = "";
    [JsonPropertyName("input_ext")] public string InputExt { get; init; } = "";
    /// <summary>"mesh_check" or "mesh_fix".</summary>
    [JsonPropertyName("action")] public string Action { get; init; } = "";
}

/// <summary>One queued lithophane print-file generation
/// job from GET /wp-json/c3d-lithophane/v1/generation-jobs
/// (plugin c3d-lithophane v2, 2026.1107). The photo already
/// sits in Drive (Lithophane Orders / order-N /); the
/// bridge reads it from its Drive for Desktop sync copy,
/// generates the lithophane 3MF, slices it for the target
/// printer, and writes the model 3MF + sliced G-code back
/// into the same Drive order folder. The bridge never
/// invents a mesh and never slices without the full preset
/// exports named here — a missing preset fails honestly,
/// exactly like a slice job.</summary>
public sealed record LithophaneJob
{
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("order_id")] public int OrderId { get; init; }
    [JsonPropertyName("photo_name")] public string PhotoName { get; init; } = "";
    [JsonPropertyName("photo_size")] public long PhotoSize { get; init; }
    [JsonPropertyName("drive_file_id")] public string DriveFileId { get; init; } = "";
    [JsonPropertyName("drive_folder_id")] public string DriveFolderId { get; init; } = "";
    [JsonPropertyName("target_model")] public string TargetModel { get; init; } = "";
    [JsonPropertyName("slicer")] public string Slicer { get; init; } = "";
    [JsonPropertyName("preset_printer")] public string PresetPrinter { get; init; } = "";
    [JsonPropertyName("preset_process")] public string PresetProcess { get; init; } = "";
    [JsonPropertyName("preset_filament")] public string PresetFilament { get; init; } = "";
}

/// <summary>One queued Facebook label-PDF OCR job from GET
/// bridge/ocr-jobs (dashboard 2026.1024.2046-fb-ocr). The PDF
/// arrives base64-encoded over the authenticated channel; the
/// bridge renders it locally, OCRs it locally, and posts ONLY
/// extracted text back. The PDF and its image never leave the
/// shop PC except as that text.</summary>
public sealed record OcrJob
{
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("gmail_id")] public string GmailId { get; init; } = "";
    [JsonPropertyName("pdf_b64")] public string PdfB64 { get; init; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; init; } = "";
}

/// <summary>One pending farm control intent from GET
/// farm/controls (DRAFT 2026-10-29). The dashboard records
/// these when the Lights / Home / Power buttons are clicked;
/// the bridge executes what it safely can and reports back.
/// Command is "home", "lights", "power", "reboot",
/// "load_filament", "unload_filament", "ams_dry_start", or
/// "ams_dry_stop" (dashboard-side validation); anything
/// else is reported as unsupported, never executed.
/// Load/unload carry a payload: TrayIndex is the 0-based
/// AMS tray (Bambu only; null = unspecified — the U1 has a
/// single extruder and ignores it), Material/Color name the
/// spool being loaded (empty for an unload), SpoolLabel is
/// the tracker-type label the operator picked
/// (informational). The payload fields are absent
/// (null/empty) on every other command.
/// 2026.1119.0710-resume-filament: load/unload added (see
/// CONTRACT.md §F.1).
/// 2026.1120.1758-ams-drying: ams_dry_start carries
/// DryMaterial (e.g. "PLA"), DryDurationHours (1-24, 12
/// default), DryRotate (default off); ams_dry_stop carries
/// none of the three. The bridge resolves the temperature
/// from DryMaterial and the filament code from the live
/// tray — the dashboard never sends a temperature or a
/// filament code (see CONTRACT.md §F.1).
/// 2026.1204.1797-per-unit-dryer: ams_dry_start (and
/// ams_dry_stop) may carry DryAmsId — the AMS unit to
/// dry / stop; null = the bridge picks by material
/// alone, as before.</summary>
public sealed record FarmControl
{
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("printer_name")] public string PrinterName { get; init; } = "";
    /// <summary>2026.1206.1811-serial-matching (CONTRACT.md
    /// §F.1): the serial-key the dashboard has for this
    /// printer (the adapter's SerialKey — the Bambu config
    /// serial, or the Snapmaker learned Moonraker hostname
    /// when learned, else the config serial). '' when the
    /// dashboard sent none — an older dashboard record, or
    /// a dashboard that has no serial; never guessed. The
    /// bridge matches controls by serial first, so a control
    /// naming a printer whose bridge-config name is its IP
    /// (the U1, configured as "10.0.0.231") still resolves
    /// by identity instead of falling to the IP-only path
    /// that `lights` refuses.</summary>
    [JsonPropertyName("printer_serial")] public string PrinterSerial { get; init; } = "";
    [JsonPropertyName("command")] public string Command { get; init; } = "";
    // Drop-all & reset (2026.1212.1101, CONTRACT §F.1):
    // reset_scope printer|all, reset_reason plain trigger.
    [JsonPropertyName("reset_scope")] public string ResetScope { get; init; } = "";
    [JsonPropertyName("reset_reason")] public string ResetReason { get; init; } = "";
    [JsonPropertyName("reset_source")] public string ResetSource { get; init; } = "";
    [JsonPropertyName("set_at")] public string SetAt { get; init; } = "";
    [JsonPropertyName("set_unix")] public long SetUnix { get; init; }
    // 2026.1212.1603: dashboard-assigned ack correlation +
    // monotonic order + expiry (CONTRACT §F.1). Empty/0 on
    // legacy dashboard records.
    [JsonPropertyName("control_id")] public string? ControlId { get => _controlId; init => _controlId = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
    private readonly string? _controlId;
    [JsonPropertyName("control_seq")] public long ControlSeq { get; init; }
    [JsonPropertyName("expires_unix")] public long ExpiresUnix { get; init; }
    [JsonPropertyName("attempt")] public int Attempt { get; init; }
    [JsonPropertyName("tray_index")] public int? TrayIndex { get; init; }
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("spool_label")] public string SpoolLabel { get; init; } = "";
    [JsonPropertyName("dry_material")] public string DryMaterial { get; init; } = "";
    [JsonPropertyName("dry_duration_hours")] public int DryDurationHours { get; init; }
    [JsonPropertyName("dry_rotate")] public bool DryRotate { get; init; }
    /// <summary>2026.1204.1797-per-unit-dryer (CONTRACT.md
    /// §F.1): the AMS unit the drying run targets
    /// (`ams_id`, 0 = first unit), served by the dashboard
    /// with `ams_dry_start` (and with `ams_dry_stop`, to
    /// name the unit to stop). Null when the dashboard
    /// sent none — an older dashboard record, or a
    /// dashboard that lets the bridge pick: the bridge
    /// then resolves the tray by material alone (first
    /// match, as before). When set, ResolveDryTray
    /// prefers a tray on that unit and only falls back
    /// to another unit when the requested unit has no
    /// matching tray with a filament code; the per-unit
    /// dry-start gate refuses when the print feeds from
    /// the unit actually resolved.</summary>
    [JsonPropertyName("dry_ams_id")] public int? DryAmsId { get; init; }
    /// <summary>2026.1122.1759-printer-controls (CONTRACT.md
    /// §F.1): `set_temp` — heater name (`nozzle` / `bed` /
    /// `chamber` on Bambu; `extruder` / `extruder1`–`extruder3`
    /// / `heater_bed` on the U1) and target °C. The dashboard
    /// never sends a temperature the bridge has not clamped:
    /// Bambu clamps to its own maxima (nozzle 300, bed 120,
    /// chamber 65) and refuses above; the U1 clamps to the
    /// heater's `max_temp` from the printer's own configfile
    /// and refuses when that is unknown. No-wait form only
    /// (M104/M140/M141, SET_HEATER_TEMPERATURE) — never
    /// M109/M190 outside load/unload.</summary>
    [JsonPropertyName("heater")] public string Heater { get; init; } = "";
    [JsonPropertyName("target_temp")] public int? TargetTemp { get; init; }
    /// <summary>2026.1122.1759-printer-controls: `set_fan` —
    /// part-cooling fan percent 0–100. The bridge clamps to
    /// 0–100 and converts to 0–255 (M106 S / M107); the
    /// dashboard never sends a raw S value.</summary>
    [JsonPropertyName("fan_percent")] public int? FanPercent { get; init; }
    /// <summary>2026.1122.1759-printer-controls: `set_speed`
    /// on Bambu — print-speed preset 1–4 (1 silent, 2
    /// standard, 3 sport, 4 ludicrous). Anything else is
    /// refused, never mapped to a preset.</summary>
    [JsonPropertyName("speed_preset")] public int? SpeedPreset { get; init; }
    /// <summary>2026.1122.1759-printer-controls: `set_speed`
    /// on the U1 — speed percent, clamped 50–150 by the
    /// bridge (M220 S). `set_flow` carries `flow_percent`
    /// instead (M221 S, same 50–150 clamp).</summary>
    [JsonPropertyName("speed_percent")] public int? SpeedPercent { get; init; }
    [JsonPropertyName("flow_percent")] public int? FlowPercent { get; init; }
    /// <summary>2026.1122.1759-printer-controls:
    /// `skip_object` on Bambu — the plate's object ids to
    /// skip. They come from the sliced plate's object list;
    /// the dashboard never lets the operator type an id.
    /// Empty/absent is refused.</summary>
    [JsonPropertyName("obj_list")] public List<int>? ObjList { get; init; }
    /// <summary>2026.1122.1759-printer-controls:
    /// `exclude_object` on the U1 — the plate's object name
    /// to exclude. Names come from the plate, never typed;
    /// the bridge refuses names carrying whitespace,
    /// control characters, `;`, quotes, `=` or `#` (they
    /// would break Klipper's parameter parse and could
    /// inject a second command).</summary>
    [JsonPropertyName("object_name")] public string ObjectName { get; init; } = "";
    /// <summary>2026.1122.1759-printer-controls: `calibrate`
    /// on Bambu — bitmask 2 bed-leveling / 4 vibration /
    /// 8 flow, OR'd. Any other bit is refused.</summary>
    [JsonPropertyName("calibration_option")] public int? CalibrationOption { get; init; }
    /// <summary>2026.1122.1759-printer-controls: `set_z_offset`
    /// on the U1 — Z adjust in mm, clamped to ±0.2 per click by the bridge
    /// (SET_GCODE_OFFSET Z_ADJUST=… MOVE=1).</summary>
    [JsonPropertyName("z_adjust")] public double? ZAdjust { get; init; }
    /// <summary>2026.1123.1761-u1-raw-gcode-nozzle-detect,
    /// promoted to a named property by dashboard
    /// 2026.1123.0261-u1-console-nozzle-display: `raw_gcode`
    /// — the owner-typed raw G-code line, carried on the
    /// wire as `gcode_line` (CONTRACT.md §F.1). Named
    /// since 0261, when the dashboard half of the console
    /// (record_control serving `gcode_line`) landed and
    /// CONTRACT.json gained the bridge_reads /
    /// dashboard_serves entries, so the contract check
    /// verifies it end to end. The ExtensionData fallback
    /// stays: the shipped 1761 binary reads `gcode_line`
    /// from extension data (it predates this property),
    /// and any older dashboard record still arrives that
    /// way — RawGcodeLine prefers the named property and
    /// falls back to extension data. A line that arrives
    /// here is NEVER executed unchecked —
    /// FarmPoller.ValidateRawGcode refuses print-starting
    /// / homing-into-a-print / over-max-temp / M112 / M999
    /// forms before anything is sent.</summary>
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — the release asset URL of the .bin to
    /// install. Must be an absolute http/https URL; the bridge
    /// refuses anything else, never executes it. Present only
    /// with `firmware_push`.</summary>
    [JsonPropertyName("firmware_url")] public string FirmwareUrl { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — the target version string (e.g.
    /// 2.1.2-paxx12-develop-8e851cf). Required; a push without
    /// it is refused. The bridge reports done ONLY when the
    /// printer's live version equals this after the reboot.</summary>
    [JsonPropertyName("firmware_version")] public string FirmwareVersion { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — lowercase hex SHA256 of the .bin (64
    /// hex chars) from the release Checksums table. The SSH
    /// path verifies the downloaded file against it; the
    /// firmware-config POST path cannot verify pre-install
    /// (Paxx's own function checks size only) and relies on
    /// the post-reboot version check. A malformed value is
    /// refused. Empty = not given, never a guessed hash.</summary>
    [JsonPropertyName("firmware_sha256")] public string FirmwareSha256 { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — byte size of the .bin. The SSH path
    /// requires the downloaded size to equal it (and ≥ 50 MB
    /// either way); the POST path HEAD-checks it first. Null =
    /// not given.</summary>
    [JsonPropertyName("firmware_size")] public long? FirmwareSize { get; init; }
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — firmware profile: extended /
    /// extended-afc / extended-multiace (default extended).
    /// The dashboard owns the profile → asset mapping; the
    /// bridge pushes the given URL and does not re-derive it.</summary>
    [JsonPropertyName("firmware_profile")] public string FirmwareProfile { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — release channel: stable / testing /
    /// develop. Informational for the rollout record; the
    /// bridge does not change behavior by channel.</summary>
    [JsonPropertyName("firmware_channel")] public string FirmwareChannel { get; init; } = "";
    /// <summary>2026.1206.1810-firmware-compat-gate (CONTRACT.md §V.1):
    /// `firmware_push` — the target printer model the dashboard
    /// names for this push ("snapmaker-u1" — the only model a
    /// firmware push supports). The bridge re-verifies it at
    /// execution: it must be snapmaker-u1 AND the firmware
    /// file's own name must parse as a Paxx U1 asset for the
    /// claimed profile + version. An empty or unknown model is
    /// refused, never guessed.</summary>
    [JsonPropertyName("firmware_model")] public string FirmwareModel { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.1):
    /// `firmware_push` — the dashboard rollout this push
    /// belongs to (opaque string). Carried in the report
    /// detail so the rollout record matches the push.</summary>
    [JsonPropertyName("rollout_id")] public string RolloutId { get; init; } = "";
    [JsonPropertyName("gcode_line")] public string GcodeLine { get; init; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; init; }
    /// <summary>The raw G-code line for a `raw_gcode`
    /// intent (`gcode_line` on the wire), or "" when the
    /// intent carries none. Named property first (0261+),
    /// extension data as fallback (1761 binary / older
    /// records); never serialized back out.</summary>
    [JsonIgnore]
    public string RawGcodeLine =>
        !string.IsNullOrWhiteSpace(GcodeLine) ? GcodeLine :
        ExtensionData is not null &&
        ExtensionData.TryGetValue("gcode_line", out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
}

public sealed record DashboardJobItem
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("qty")] public int Qty { get; init; } = 1;
}

/// <summary>2026.1205-0359-mixed-fleet-versions: one
/// entry of a Bambu get_version reply's raw
/// `info.module[]` array — the verbatim name + sw_ver
/// the printer reported. The bridge forwards the array
/// as-is; the DASHBOARD extracts ota.sw_ver and owns
/// the comparison (the bridge never maps a module to a
/// version meaning itself). Empty / missing entries are
/// never invented.</summary>
public sealed record FirmwareModule
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("sw_ver")] public string SwVer { get; init; } = "";
}

/// <summary>Live printer state, reported exactly as observed.
/// "offline" means the bridge could not reach the printer at all.
/// Nothing here is ever guessed.
/// AUTO-START BUILD additions: NativeState carries the
/// printer's own raw state word verbatim (Bambu gcode_state,
/// Moonraker print_stats.state) beside the mapped State, so
/// a finish word (FINISH / complete) survives instead of
/// being flattened into "idle". LightState carries the
/// bridge-known chamber/cavity light state ("on" / "off" /
/// "unknown") — set only from a light control this bridge
/// actually executed, never guessed from a snapshot.</summary>
/// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed,
/// CONTRACT.md §LIVE-FEED) — one printer's live-feed
/// advertisement, sent per printer on the status push.
/// relay_path is "" when this bridge cannot stream the
/// printer (no access code / failed MJPEG probe / no
/// ffmpeg), so the dashboard shows the honest still
/// fallback, never a fake live view. tunnel_base and
/// webrtc_url are "" when no tunnel is configured.
/// feed_type is the printer's native feed type:
/// "webrtc" | "rtsp" | "mjpeg" | "none". Never a LAN
/// URL, never a credential.</summary>
public sealed record LiveFeedInfo
{
    [JsonPropertyName("relay_path")] public string RelayPath { get; init; } = "";
    [JsonPropertyName("tunnel_base")] public string TunnelBase { get; init; } = "";
    [JsonPropertyName("webrtc_url")] public string WebrtcUrl { get; init; } = "";
    [JsonPropertyName("webrtc_src")] public string WebrtcSrc { get; init; } = "";
    [JsonPropertyName("feed_type")] public string FeedType { get; init; } = "none";
}

public sealed record PrinterStatus
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    // BUGFIX 2272: dashboard expects type/ip/status; older bridge
    // statuses carried neither type nor ip, so dashboard rows
    // rendered blank with status "unknown". Filled by adapters
    // from their own config; empty stays empty (never guessed).
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("ip")] public string Ip { get; init; } = "";
    // 2026.1030.1511-farm-dedupe — the dashboard identity key,
    // sent on every status report so the dashboard updates the
    // existing card in place on an IP move instead of adding a
    // second card. Bambu: the factory serial. Snapmaker: the
    // learned Moonraker hostname (SnapmakerAdapter.SerialKey).
    // Empty when unknown — never a guessed value.
    [JsonPropertyName("serial")] public string Serial { get; init; } = "";
    /// <summary>2026.1202.0319-watchtower-phase2 (gap #21):
    /// printer model as the bridge determines it ("P2S" /
    /// "X2D", "" = unknown, never guessed). Bambu only, from
    /// the factory serial prefix — see BambuAdapter.
    /// ModelFromSerial. Non-Bambu adapters leave this "".
    /// The dashboard prefers it over its own serial-keyed
    /// record on the printer card; an older dashboard
    /// ignores the unknown field.</summary>
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("detected_build_plate_type")] public string DetectedBuildPlateType { get; init; } = "";
    /// <summary>2026.1202.0319-watchtower-phase2 (gap #10):
    /// extruded filament in mm for the current print, as
    /// the printer itself reports it — Moonraker
    /// print_stats.filament_used on the U1 only. Null when
    /// the printer reports none (every Bambu: the MQTT
    /// print object carries no filament-used figure).
    /// FarmPoller converts it to grams at a terminal report
    /// (SnapmakerAdapter.FilamentGramsFromMm); it is never
    /// sent on the status projection.</summary>
    [JsonPropertyName("filament_used_mm")] public double? FilamentUsedMm { get; init; }
    /// <summary>PRINT HOURS (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.30): accumulated printing hours for
    /// this printer, from PrintHoursStore — 0 when the
    /// bridge has never observed it printing. Sent in the
    /// status push; the dashboard reads it for wear
    /// leveling and maintenance display. The basis (below)
    /// says what the number IS: "accumulated" = counted
    /// by this bridge since tracking started, NOT the
    /// printer's lifetime odometer (Bambu reports no
    /// lifetime counter); "printer_total" = the printer's
    /// own lifetime figure (U1 Moonraker history totals,
    /// V2b).</summary>
    [JsonPropertyName("print_hours")] public double PrintHours { get; init; }
    [JsonPropertyName("print_hours_basis")] public string PrintHoursBasis { get; init; } = "accumulated";
    /// <summary>PRINTER STORAGE (Bridge V2b, 2026.1207,
    /// CONTRACT.md §F.40): free / total bytes on the printer's
    /// own storage, as the printer reports it — Bambu:
    /// `print.storage.{free,total}` in the push report (newer
    /// firmwares; absent on models without an SD card); U1:
    /// Moonraker disk_usage (Worker overlay). Null = the
    /// printer reports no figure — never invented. The state
    /// is the bridge's evaluation of the same reading
    /// ("ok" | "warn" | "critical" | "unknown"; warn below 10%
    /// or 500 MiB free, critical below 5% or 200 MiB).</summary>
    [JsonPropertyName("storage_free_bytes")] public long? StorageFreeBytes { get; init; }
    [JsonPropertyName("storage_total_bytes")] public long? StorageTotalBytes { get; init; }
    [JsonPropertyName("storage_state")] public string StorageState { get; init; } = "unknown";
    /// <summary>WI-FI SIGNAL (Bridge V2b, 2026.1207, §F.42):
    /// the printer's Wi-Fi signal in dBm, from the SSDP
    /// announcement (`DevSignal.bambu.com`) the bridge heard
    /// — Bambu only. Null = never heard (a U1 has no Wi-Fi
    /// signal API) — never invented. The unix time says when
    /// the signal was heard; older than 24 h reads as unknown.</summary>
    [JsonPropertyName("wifi_signal_dbm")] public int? WifiSignalDbm { get; init; }
    [JsonPropertyName("wifi_signal_observed_unix")] public long WifiSignalObservedUnix { get; init; }
    /// <summary>FIRST-LAYER LIDAR (Bridge V2b, 2026.1207,
    /// §F.37): whether this printer can do first-layer
    /// inspection, derived from the live-read model — X2D
    /// (X1 class) has lidar per Bambu's spec; P2S (P1 class)
    /// has a toolhead camera, not lidar. Null = unknown model
    /// — never guessed. The per-job inspection report rides
    /// farm/first-layer, not this field.</summary>
    [JsonPropertyName("first_layer_lidar")] public bool? FirstLayerLidar { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "offline";
    // idle | printing | paused | error | offline
    [JsonPropertyName("native_state")] public string NativeState { get; init; } = "";
    [JsonPropertyName("progress_percent")] public double? ProgressPercent { get; init; }
    [JsonPropertyName("remaining_seconds")] public long? RemainingSeconds { get; init; }
    [JsonPropertyName("current_job_key")] public string? CurrentJobKey { get; init; }
    // 2026.1112.2143-printer-access-codes — the bridge's LAN
    // code verdict for this printer, so the dashboard can name
    // the printer that needs a code: "ok" (a code is configured
    // and has not been refused), "missing" (no code configured),
    // "rejected" (the configured code was refused — login
    // denied), "" (unknown: a deferred printer, a non-Bambu
    // printer, or an older bridge that does not report one).
    [JsonPropertyName("access_code_status")] public string AccessCodeStatus { get; init; } = "";
    [JsonPropertyName("detail")] public string Detail { get; init; } = "";
    /// <summary>BED WATCH BUILD (2026.1109): HMS codes the
    /// printer currently reports, canonical "XXXX-XXXX"
    /// form (Bambu only; Snapmaker/other adapters leave
    /// this empty). Populated from the printer's live
    /// report, never invented. The bridge watches for
    /// 0300-8017 (foreign objects on the build plate)
    /// after a delegated start. Older dashboards ignore
    /// unknown JSON fields, so this is backward
    /// compatible.</summary>
    [JsonPropertyName("hms_codes")] public IReadOnlyList<string> HmsCodes { get; init; } = new List<string>();
    /// <summary>FARM REWRITE (2026.1117.2136, B3): the full
    /// 16-digit HMS codes, "XXXX-XXXX-XXXX-XXXX" form — attr
    /// (8 hex) + code (8 hex). The 8-digit HmsCodes above
    /// carry the attr half only; a diagnosis must never be
    /// made from an 8-digit prefix alone (the Nov 17 readings
    /// were wrong: 0500_0400 = download/file errors not AMS;
    /// 0C00_0100 on the P2S = toolhead camera not lidar).
    /// NEW BRIDGE FIELD — needs a contract entry (dashboard
    /// side) before the dashboard reads it; see the
    /// 2136 changes file.</summary>
    [JsonPropertyName("hms_full_codes")] public IReadOnlyList<string> HmsFullCodes { get; init; } = new List<string>();
    /// <summary>FARM REWRITE (2026.1117.2136, B3): the
    /// printer's print_error value (0 = none reported).
    /// NEW BRIDGE FIELD — needs a contract entry (dashboard
    /// side); see the 2136 changes file.</summary>
    [JsonPropertyName("print_error")] public uint PrintError { get; init; }
    /// <summary>2026.1212.1714-p2s-cancelled-terminal: raw
    /// fail_reason (internal; not projected to dashboard).
    /// FAILED + print_error + fail_reason all 0x0300400C =
    /// task cancelled, terminal/ready.</summary>
    [JsonIgnore] public uint FailReason { get; init; }
    /// <summary>FARM REWRITE (2026.1117.2136, B3): one-line
    /// fault summary built from print_error + the full HMS
    /// codes, e.g. "print_error=0x0502402D; HMS
    /// 0300-8017-0001-0001". "" when the printer reports no
    /// fault. NEW BRIDGE FIELD — needs a contract entry
    /// (dashboard side); see the 2136 changes file.</summary>
    [JsonPropertyName("fault_summary")] public string FaultSummary { get; init; } = "";
    /// <summary>FLEET-HUB PARITY GAP G4 (2026.1202.1785):
    /// plain-language descriptions for HmsFullCodes, in the
    /// same order — parallel lists, so the dashboard pairs
    /// each code with its description by index. Sourced from
    /// the Bambu Lab Wiki (ErrorDescriptions); an unknown
    /// code reads "Unknown error code &lt;code&gt;", never
    /// blank. Empty when the printer reports no HMS codes.
    /// NEW BRIDGE FIELD — needs a contract entry (dashboard
    /// side) before the dashboard reads it.</summary>
    [JsonPropertyName("hms_descriptions")] public IReadOnlyList<string> HmsDescriptions { get; init; } = new List<string>();
    /// <summary>FLEET-HUB PARITY GAP G4 (2026.1202.1785):
    /// plain-language description for PrintError, from the
    /// Bambu Lab Wiki (ErrorDescriptions); "Unknown error
    /// code 0x........" when the value is not in the table.
    /// Null when PrintError is 0 (no error reported).
    /// NEW BRIDGE FIELD — needs a contract entry (dashboard
    /// side) before the dashboard reads it.</summary>
    [JsonPropertyName("print_error_description")] public string? PrintErrorDescription { get; init; }
    /// <summary>FARM REWRITE (2026.1117.2136, B2/B3): whether
    /// the printer's live report proves an aux-nozzle feed is
    /// loaded — Bambu only. TWO FEEDS count (2026.1204.1798-
    /// aux-reach): the external spool (print.vt_tray, tray
    /// 254) OR a populated AMS tray on the unit plumbed to
    /// the aux nozzle (AMS2 on the shop X2D, per
    /// ams_nozzle_map). The X2D's aux nozzle has no AMS by
    /// default, so a nozzle-2 job is refused without this.
    /// NEW BRIDGE FIELD — needs a contract entry (dashboard
    /// side); see the 2136 changes file.</summary>
    [JsonPropertyName("aux_feed_verified")] public bool AuxFeedVerified { get; init; }
    /// <summary>FARM REWRITE (2026.1117.2136, B2): material
    /// the aux feed reports (vt_tray tray_type, or the
    /// matching AMS tray's tray_type when the feed is an
    /// AMS tray — 2026.1204.1798-aux-reach), "" when none
    /// or when several AMS trays feed the aux and no single
    /// material can be named. NEW BRIDGE FIELD — needs a
    /// contract entry (dashboard side); see the 2136
    /// changes file.</summary>
    [JsonPropertyName("aux_feed_material")] public string AuxFeedMaterial { get; init; } = "";
    /// <summary>FARM REWRITE (2026.1117.2136, B2): color the
    /// aux feed reports (vt_tray tray_color, RRGGBB, or the
    /// matching AMS tray's color — 2026.1204.1798-aux-
    /// reach), "" when none or when several AMS trays feed
    /// the aux and no single color can be named. NEW
    /// BRIDGE FIELD — needs a contract entry (dashboard
    /// side); see the 2136 changes file.</summary>
    [JsonPropertyName("aux_feed_color")] public string AuxFeedColor { get; init; } = "";
    [JsonPropertyName("ams")] public AmsState Ams { get; init; } = new();
    [JsonPropertyName("camera_available")] public bool CameraAvailable { get; init; }
    /// <summary>LIVE CAMERA FEED (2026.1206.2219-live-feed,
    /// CONTRACT.md §LIVE-FEED) — this printer's live-feed
    /// advertisement (relay path, tunnel bases, go2rtc
    /// stream name, native feed type). Filled by the
    /// Worker on the status tick; default is "no live
    /// feed advertised". Older dashboards ignore the
    /// unknown field.</summary>
    [JsonPropertyName("live_feed")] public LiveFeedInfo LiveFeed { get; init; } = new();
    [JsonPropertyName("light_state")] public string LightState { get; init; } = "unknown";
    /// <summary>GATE-LIGHT BUILD (2026.1105): the chamber/cavity
    /// light mode the PRINTER itself last reported
    /// (lights_report), "on" / "off" / "unknown", with the unix
    /// time it was observed. Unlike LightState — which records
    /// only that this bridge once executed a lights control —
    /// this is printer-confirmed, and its age shows when the
    /// confirmation is stale. 0 = never observed. Older
    /// dashboards ignore unknown JSON fields.</summary>
    [JsonPropertyName("light_verified")] public string LightVerified { get; init; } = "unknown";
    [JsonPropertyName("light_verified_unix")] public long LightVerifiedUnix { get; init; }
    /// <summary>BRIDGE-READS BUILD, 2026.1123.1762-
    /// nozzle-sizes-live: per-toolhead nozzle diameters
    /// in mm, keyed by tool index ("0" = first toolhead,
    /// "1" = second, …), read from the PRINTER's own
    /// live report — never from a bridge config file,
    /// never invented. U1: the live Moonraker extruder
    /// objects (extruder / extruder1–3 nozzle_diameter),
    /// with the configfile as a per-toolhead fallback
    /// only for toolheads the live objects did not
    /// report (the configfile is known stale for T0:
    /// 0.400 stored vs 0.2 live). Bambu: the MQTT push
    /// report's `print` object — `nozzle_diameter` on a
    /// single-nozzle printer, `device.nozzle.info[]`
    /// (`id` 0/1 + `diameter`) on a dual-nozzle printer;
    /// the top-level key is never read on a dual-nozzle
    /// printer (it reports the active nozzle only).
    /// Empty = unknown, never invented. Older dashboards
    /// ignore unknown JSON fields, so this is backward
    /// compatible.</summary>
    [JsonPropertyName("nozzle_diameters")] public Dictionary<string, double> NozzleDiameters { get; init; } = new();
    /// <summary>BRIDGE-READS BUILD: the file tool the bridge
    /// last parsed for a job dispatched to this printer
    /// (e.g. "T0"), from FarmPoller's streaming G-code parse.
    /// "" = no file parsed yet (unknown). Last-parse
    /// semantics: it describes the most recent parsed file
    /// for this printer, not a live printer state.</summary>
    [JsonPropertyName("declared_file_tool")] public string DeclaredFileTool { get; init; } = "";
    /// <summary>BRIDGE-READS BUILD: full declared tool sequence
    /// from that last parse, comma-joined (e.g. "T0,T0").</summary>
    [JsonPropertyName("declared_tool_sequence")] public string DeclaredToolSequence { get; init; } = "";
    /// <summary>BRIDGE-READS BUILD: slicer profile name from
    /// that last parse (filament_settings_id), or "".</summary>
    [JsonPropertyName("file_profile")] public string FileProfile { get; init; } = "";
    /// <summary>BRIDGE-READS BUILD: nozzle size in mm derived
    /// ONLY from the profile label ("<number> nozzle"), or
    /// null when the label names none. Never measured,
    /// never taken from extrusion widths.</summary>
    [JsonPropertyName("file_nozzle_mm")] public double? FileNozzleMm { get; init; }
    /// <summary>2026.1122.1759-printer-controls: live
    /// temperatures / fan readback for the card's Live
    /// console line (CONTRACT.md §D.2). Bambu: read from
    /// the push report's `print` object (`nozzle_temper` /
    /// `bed_temper` / `chamber_temper` in °C;
    /// `cooling_fan_speed` on the printer's native 0–15
    /// scale, converted to percent). U1: overlaid by the
    /// Worker from the Moonraker thermals + motion queries
    /// (active toolhead's nozzle, heater_bed, chamber/cavity
    /// sensor when one is discovered, the ACTIVE toolhead's
    /// part fan — `fan` for extruder, `fan_generic e1_fan`
    /// / `e2_fan` / `e3_fan` for extruder1–3, 2026.1206.
    /// 2251-fan-active-toolhead — speed × 100).
    /// Null = the printer did not report it, never a
    /// guessed value. Older dashboards ignore unknown JSON
    /// fields, so this is backward compatible.</summary>
    [JsonPropertyName("nozzle_temp")] public double? NozzleTemp { get; init; }
    [JsonPropertyName("bed_temp")] public double? BedTemp { get; init; }
    [JsonPropertyName("chamber_temp")] public double? ChamberTemp { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G5): live
    /// temperature TARGETS from the printer's own report
    /// (CONTRACT.md §D.2). Bambu: `nozzle_target_temper` /
    /// `bed_target_temper` in the push report's `print`
    /// object (0 = not heating, per the protocol docs —
    /// sent as reported, never mapped to null). There is
    /// NO chamber target field in the report, so
    /// ChamberTargetTemp stays null on Bambu, never
    /// invented. U1: the Worker overlays the chamber /
    /// heater targets from the Moonraker thermals where a
    /// heater reports one. Null = the printer did not
    /// report a target. Older dashboards ignore unknown
    /// JSON fields, so this is backward compatible.</summary>
    [JsonPropertyName("nozzle_target_temp")] public double? NozzleTargetTemp { get; init; }
    [JsonPropertyName("bed_target_temp")] public double? BedTargetTemp { get; init; }
    [JsonPropertyName("chamber_target_temp")] public double? ChamberTargetTemp { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G5):
    /// firmware-upgrade state, verbatim from the printer's
    /// own report (CONTRACT.md §D.2). Bambu:
    /// `print.upgrade_state` — `new_version_state` (int),
    /// `ota_new_version_number` (the offered version
    /// string, "" when none), `force_upgrade` (bool).
    /// The VALUE MEANINGS of new_version_state are NOT
    /// established from any source the bridge read, so the
    /// bridge reports the number verbatim and never maps
    /// it to "update available" itself — the dashboard
    /// displays it raw. Null / "" = the printer reported
    /// no upgrade_state block. Non-Bambu adapters leave
    /// these unset.</summary>
    [JsonPropertyName("upgrade_new_version_state")] public int? UpgradeNewVersionState { get; init; }
    [JsonPropertyName("upgrade_new_version")] public string UpgradeNewVersion { get; init; } = "";
    [JsonPropertyName("upgrade_force")] public bool? UpgradeForce { get; init; }
    /// <summary>2026.1205-farm-firmware: the printer's
    /// INSTALLED firmware version + family, live-read (not
    /// the offered version in upgrade_* above). Bambu:
    /// `ota.sw_ver` from the MQTT `get_version` reply
    /// (BambuAdapter.QueryFirmwareVersionAsync, cached,
    /// overlaid by the Worker); the raw module array rides
    /// alongside in FirmwareModules (0359) and the
    /// DASHBOARD prefers it. Family is DASHBOARD-derived
    /// since 0359 — Bambu is always "official" there, so
    /// the bridge no longer assigns it (Worker overlay
    /// leaves it empty; the dashboard derives it). U1:
    /// "" for these two fields — the U1's live version
    /// arrives in U1SoftwareVersion / U1FirmwareConfig
    /// below, never here. Empty stays empty — never
    /// guessed, never defaulted.
    /// Family values: "official" | "paxx12" (U1 only).</summary>
    [JsonPropertyName("firmware_version")] public string FirmwareVersion { get; init; } = "";
    [JsonPropertyName("firmware_family")] public string FirmwareFamily { get; init; } = "";
    /// <summary>2026.1207.1648-farm-discovery-offline
    /// (§F.20): why this printer is unreachable, as measured
    /// by the offline-reason classifier — "no_ping" |
    /// "port_closed" | "no_messages" | "unknown". "" when the
    /// printer is live (no reason applies) or unclassified.
    /// The observation, never a guess.</summary>
    [JsonPropertyName("offline_reason")] public string OfflineReason { get; init; } = "";
    /// <summary>2026.1207.1648 (§F.20): Unix time the offline
    /// reason was classified. 0 = never classified.</summary>
    [JsonPropertyName("offline_reason_unix")] public long OfflineReasonUnix { get; init; }
    /// <summary>2026.1207.1648 (§F.20/§F.21): the last IP the
    /// printer was reached at. "" when never seen.</summary>
    [JsonPropertyName("last_seen_ip")] public string LastSeenIp { get; init; } = "";
    /// <summary>2026.1207.1648 (§F.19/§F.21): Unix time this
    /// printer was last seen live. 0 = never seen.</summary>
    [JsonPropertyName("last_seen_unix")] public long LastSeenUnix { get; init; }
    /// <summary>2026.1207.1648 (§F.21): the last LIVE firmware
    /// + IP + filament slots for this printer, with their
    /// last-seen time — from the persisted last-known store,
    /// shown LABELED as last-known, never as live. Null when
    /// nothing was ever seen live.</summary>
    [JsonPropertyName("last_known")] public LastKnownPrinterState? LastKnown { get; init; }
    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// RAW `info.module[]` array from the Bambu get_version
    /// reply (name + sw_ver per module), forwarded verbatim
    /// so the dashboard can extract ota.sw_ver itself. The
    /// parsed FirmwareVersion string rides alongside during
    /// the transition; the dashboard prefers this array when
    /// present. Empty = the printer never answered a
    /// get_version query. Non-Bambu adapters leave it
    /// empty.</summary>
    [JsonPropertyName("firmware_modules")] public IReadOnlyList<FirmwareModule> FirmwareModules { get; init; } = Array.Empty<FirmwareModule>();
    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// U1's RAW Moonraker `result.software_version` string
    /// (the running BASE firmware version, e.g.
    /// 1.2.0.106_20260323113459), forwarded verbatim — the
    /// DASHBOARD parses the leading X.Y.Z base. "" = never
    /// reported. Never a Klipper/Moonraker component
    /// version: the bridge reads ONLY software_version.
    /// Non-U1 adapters leave it empty.</summary>
    [JsonPropertyName("u1_software_version")] public string U1SoftwareVersion { get; init; } = "";
    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// U1's Moonraker hostname from the same /printer/info
    /// reply (the U1's serial-key is its hostname, `lava`).
    /// "" = never reported.</summary>
    [JsonPropertyName("u1_hostname")] public string U1Hostname { get; init; } = "";
    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// RAW firmware-config Status fields from the U1's
    /// http://&lt;ip&gt;/firmware-config/api/status (Paxx
    /// firmware only), forwarded verbatim as key -> value
    /// strings so the dashboard can read a Paxx build tag
    /// out of them when one is present. The field NAMES are
    /// UNVERIFIED (never confirmed against a live printer),
    /// so the bridge copies whatever string fields the
    /// Status object carries and never renames or invents
    /// one. Empty = no firmware-config Status was found
    /// (stock firmware, or the page did not answer).
    /// Non-U1 adapters leave it empty.</summary>
    [JsonPropertyName("u1_firmware_config")] public IReadOnlyDictionary<string, string> U1FirmwareConfig { get; init; } = new Dictionary<string, string>();
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
    /// the last SSH probe result for this printer (full connect
    /// + password auth, cached 10 minutes): true when the printer
    /// answered SSH and the password worked. U1 only — Bambu /
    /// Generic leave the zero value (false), because the field is
    /// meaningless there (Bambu is OTA-managed). False + an empty
    /// error = unprobed, never a proven failure.</summary>
    [JsonPropertyName("firmware_ssh_reachable")] public bool FirmwareSshReachable { get; init; }
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
    /// plain-words reason the SSH probe last failed ("" when
    /// reachable or unprobed). U1 only.</summary>
    [JsonPropertyName("firmware_ssh_error")] public string FirmwareSshError { get; init; } = "";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
    /// the last firmware-push state for this printer: none /
    /// queued / downloading / verifying / installing / rebooting
    /// / done / failed. In-memory; a bridge restart resets it
    /// to none, and the dashboard's rollout record is the
    /// durable side.</summary>
    [JsonPropertyName("firmware_push_state")] public string FirmwarePushState { get; init; } = "none";
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V.2):
    /// plain-words detail for the current push state (the failure
    /// reason on failed, the transport + target version while
    /// running).</summary>
    [JsonPropertyName("firmware_push_detail")] public string FirmwarePushDetail { get; init; } = "";
    [JsonPropertyName("fan_speed")] public double? FanSpeed { get; init; }
    /// <summary>2026.1122.1759-printer-controls: U1 motion
    /// factors from Moonraker `gcode_move` (`speed_factor`
    /// / `extrude_factor`, 1.0 = 100%), read back on the
    /// status tick so a speed/flow set verifies on the next
    /// tick. Null = not reported. Bambu leaves these null:
    /// the U1 is the only printer whose speed is a factor;
    /// a Bambu speed set verifies against `speed_preset` /
    /// `speed_percent` below instead.</summary>
    [JsonPropertyName("speed_factor")] public double? SpeedFactor { get; init; }
    [JsonPropertyName("extrude_factor")] public double? ExtrudeFactor { get; init; }
    /// <summary>2026.1122.1760-heater-real-state: Bambu
    /// live speed readback from the push report's `print`
    /// object — `spd_lvl` (preset 1 silent · 2 standard ·
    /// 3 sport · 4 ludicrous) and `spd_mag` (speed
    /// multiplier percent, 100 = standard). The readback
    /// the 0257 design left unverified, now protocol-
    /// verified (HA X1/X1C MQTT thread verbatim printer
    /// traffic, Bambu-Lab-Cloud-API MQTT protocol doc,
    /// desktop-bambulab live consumer — all three carry
    /// `spd_lvl` / `spd_mag` in the `print` object). A
    /// Bambu `set_speed` verifies on the next status tick:
    /// the card confirms it when the reported preset
    /// matches the requested one. Null = the report
    /// carried no speed fields (a partial fragment), never
    /// a guess. U1 leaves these null (its speed is
    /// `speed_factor`). Older dashboards ignore unknown
    /// JSON fields, so this is backward compatible.</summary>
    [JsonPropertyName("speed_preset")] public int? SpeedPreset { get; init; }
    [JsonPropertyName("speed_percent")] public int? SpeedPercent { get; init; }
    /// <summary>FLUIDD SLICE 1: live heater/sensor readings
    /// from the printer's Moonraker objects query (U1 only;
    /// Bambu adapters leave this empty). Empty = unknown,
    /// never invented. Older dashboards ignore unknown
    /// JSON fields, so this is backward compatible.</summary>
    [JsonPropertyName("thermals")] public List<ThermalReading> Thermals { get; init; } = new();
    /// <summary>FLUIDD SLICE 1: files on the printer, newest
    /// first, from Moonraker server/files/list (U1 only).
    /// Null = the bridge has not successfully fetched the
    /// list (dashboard renders "Not available"); an empty
    /// list = fetched, but no files. Never invented.</summary>
    [JsonPropertyName("printer_files")] public List<PrinterFile>? PrinterFiles { get; init; }
    /// <summary>FLUIDD SLICE 1: recent print jobs, newest
    /// first, from Moonraker server/history/list (U1 only).
    /// Null = not fetched (dashboard renders "Not
    /// available"); empty = fetched, but no jobs.</summary>
    [JsonPropertyName("job_history")] public List<JobHistoryEntry>? JobHistory { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G8): the
    /// printer's cached print files (Bambu /cache over
    /// FTPS, U1 from Moonraker server/files/list), newest
    /// first where the source orders them that way.
    /// Null = the bridge has not successfully fetched the
    /// list yet (dashboard renders "Not available"); an
    /// empty list = fetched, but no cached files. The
    /// per-file `md5` is null for Bambu — no hash command
    /// exists over Bambu FTPS — and is never invented;
    /// G1 matches on file name + exact byte size instead.</summary>
    [JsonPropertyName("cache_files")] public List<CacheFile>? CacheFiles { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G11):
    /// bed-confirm state (CONTRACT.md §D.2 / §F.1).
    /// "unknown" = the bridge has not seen a finished
    /// print on this printer since it started.
    /// "awaiting_confirm" = a print finished or failed on
    /// this printer and the bed has not been confirmed
    /// clear since (the next Bambu job holds on
    /// `bed-clean` until confirmed or the 30-minute
    /// auto-release; the U1 holds nothing — its bed flag
    /// is the dashboard's count, cleared by the same
    /// confirmed push). "confirmed" = the bed was
    /// confirmed clear (dashboard bed_clean control, the
    /// auto-release, a new print's native start-time
    /// foreign-object check passing, or the operator
    /// tapping Complete on the printer's own screen —
    /// 2026.1207.2248-bed-clear-printer-complete). Never
    /// snapshot comparison — the confirm is an operator
    /// step or the printer's own completion
    /// acknowledgement, and the automatic detection is
    /// the printer's own start-time check.</summary>
    [JsonPropertyName("bed_clean_state")] public string BedCleanState { get; init; } = "unknown";
    /// <summary>2026.1202.1785-fleet-hub-parity (G11):
    /// Unix seconds when the bed was last confirmed
    /// clear, or null when never confirmed (unknown /
    /// awaiting). Set by the bed_clean control, by the
    /// 30-minute auto-release, by a print confirming
    /// started (native check passed), or by the operator
    /// tapping Complete on the printer's screen.</summary>
    [JsonPropertyName("bed_clean_confirmed_unix")] public long? BedCleanConfirmedUnix { get; init; }
    /// <summary>2026.1203.1787-bed-clear-recheck: WHICH
    /// real signal confirmed the bed clear (CONTRACT.md
    /// §F.1). Exactly one of "bed_clean_control" (the
    /// operator tapped Confirm bed clear), "print_started"
    /// (a print started — the printer's own start-time
    /// foreign-object check passed),
    /// "auto_release_30min" (the 30-minute bound
    /// elapsed), or "printer_complete" (the operator
    /// tapped Complete on the printer's own screen —
    /// 2026.1207.2248-bed-clear-printer-complete). "" when
    /// never confirmed. The dashboard writes its
    /// bed-clear pass only from one of these words — a
    /// confirmation with no named signal never becomes a
    /// pass.</summary>
    [JsonPropertyName("bed_clean_confirmed_by")] public string BedCleanConfirmedBy { get; init; } = "";
    /// <summary>2026.1211.1715-visual-bed-failure-ai: last automatic
    /// camera verdict — clear/object/uncertain/"" (not checked).</summary>
    [JsonPropertyName("bed_visual_state")] public string BedVisualState { get; init; } = "";
    [JsonPropertyName("bed_visual_confidence")] public int BedVisualConfidence { get; init; }
    [JsonPropertyName("bed_visual_reason")] public string BedVisualReason { get; init; } = "";
    [JsonPropertyName("bed_visual_unix")] public long? BedVisualUnix { get; init; }
    [JsonPropertyName("bed_visual_model")] public string BedVisualModel { get; init; } = "";
    /// <summary>2026.1207-calibration-controls: the
    /// printer's calibration lifecycle, reported on
    /// every status push (CONTRACT.md §D.2 / §F.1).
    /// `calibrating` = a calibration run this bridge
    /// started is still in flight (set from command
    /// accept until the run completes or fails — the
    /// printer itself reports "idle" during a run on
    /// both brands, so this flag, not the state word,
    /// is what keeps jobs and other controls off the
    /// printer while it calibrates).
    /// `last_calibration_unix` = UTC epoch seconds of
    /// the last SUCCESSFUL run's completion, null when
    /// never (survives a bridge restart via
    /// CalibrationStateStore). `calibration_error` =
    /// the plain reason the last run failed, "" when
    /// none / when the last run succeeded. The
    /// dashboard owns the maintenance note: it sets
    /// the note when calibration is queued/started and
    /// clears it on a success report (or on observing
    /// calibrating false + a fresh
    /// last_calibration_unix); it keeps the note on
    /// failure. The bridge only reports; it never owns
    /// maintenance mode.</summary>
    [JsonPropertyName("calibrating")] public bool Calibrating { get; init; }
    [JsonPropertyName("last_calibration_unix")] public long? LastCalibrationUnix { get; init; }
    [JsonPropertyName("calibration_error")] public string CalibrationError { get; init; } = "";
}

/// <summary>One heater or temperature sensor reading, as
/// reported by Moonraker. Target is null for sensors
/// (which have no target) and for any reading Moonraker
/// reported without one.</summary>
public sealed record ThermalReading
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("actual")] public double? Actual { get; init; }
    [JsonPropertyName("target")] public double? Target { get; init; }
}

/// <summary>2026.1202.1785-fleet-hub-parity (G8): one
/// cached print file on a printer (Bambu /cache or the
/// U1's gcode store). `md5` is null for Bambu: no hash
/// command exists over Bambu FTPS, so the field is
/// present-but-null, never invented; the U1 reports the
/// size Moonraker lists and likewise no hash.</summary>
public sealed record CacheFile
{
    [JsonPropertyName("file_name")] public string FileName { get; init; } = "";
    [JsonPropertyName("md5")] public string? Md5 { get; init; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }
}

/// <summary>One file on the printer, from Moonraker
/// server/files/list. Modified is unix seconds.</summary>
public sealed record PrinterFile
{
    [JsonPropertyName("filename")] public string Filename { get; init; } = "";
    [JsonPropertyName("size")] public long? Size { get; init; }
    [JsonPropertyName("modified")] public long? Modified { get; init; }
}

/// <summary>One finished print job, from Moonraker
/// server/history/list. Duration is seconds; started is
/// unix seconds. Status is Moonraker's own word
/// (completed / cancelled / error), verbatim.</summary>
public sealed record JobHistoryEntry
{
    [JsonPropertyName("filename")] public string Filename { get; init; } = "";
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    [JsonPropertyName("duration")] public long? Duration { get; init; }
    [JsonPropertyName("started")] public long? Started { get; init; }
}

/// <summary>One AMS unit's drying block (2026.1204.1797-
/// per-unit-dryer): the decoded `ams.ams[n]` drying datum
/// for ONE unit, with its unit id — so a printer with two
/// heated units (X2D: AMS-A + AMS-B) reports each unit's
/// heater separately instead of collapsing to the first
/// unit with data. Field meanings are the ParseDryBlock
/// decode (CONTRACT.md §D.2 / §E): State is `info` bits
/// 4-7 (`off` / `checking` / `drying` / `cooling` /
/// `stopping` / `error` / `heat_ooc` / `product_test`,
/// "" when unmapped/absent); SubStatus bits 22-25
/// (`off` / `heating` / `dehumidify`); Temp the measured
/// `temp` (°C); Humidity `humidity_raw` (percent);
/// RemainingMinutes `dry_time` (minutes left); Refusals
/// `dry_sf_reason` ([] = a dry can start, null = no list
/// reported). A unit with no drying datum at all is
/// absent from the list, never an invented entry. The
/// decode is protocol-verified (BambuStudio
/// DevFilaSystem.cpp ParseAmsInfo() + bambu-printer-
/// manager) but not yet live-verified on Marlena's AMS
/// 2 Pro — first-use verification is owed after deploy.
/// Serialized on the status push as `dry_units` (one
/// entry per unit, in printer order); the flat `dry_*`
/// fields stay beside it for old-dashboard compat.</summary>
public sealed record AmsDryUnit
{
    [JsonPropertyName("ams_id")] public int AmsId { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "";
    [JsonPropertyName("sub_status")] public string SubStatus { get; init; } = "";
    [JsonPropertyName("temp")] public double? Temp { get; init; }
    [JsonPropertyName("humidity")] public int? Humidity { get; init; }
    [JsonPropertyName("remaining_minutes")] public int? RemainingMinutes { get; init; }
    [JsonPropertyName("refusals")] public List<int>? Refusals { get; init; }
}

/// <summary>What the printer reports as loaded, if anything.
/// Known=false means the printer did not report usable AMS data, so
/// the dashboard must treat material/color as unverifiable.
/// AUTO-START BUILD: Slots carries every populated tray the
/// printer reported (Bambu AMS), so the dashboard can show
/// per-slot material/color even when no single loaded
/// filament can be picked (several trays populated).
/// PER-UNIT DRYER (2026.1204.1797): DryUnits carries one
/// decoded drying block per AMS unit that reports a drying
/// datum (see AmsDryUnit). The flat `dry_*` fields below
/// still carry the FIRST unit with drying data, for
/// old-dashboard compat — the dashboard's per-unit
/// assignment gate reads DryUnits, never the flat fields,
/// so a dry on AMS-B no longer blocks a job that needs
/// AMS-A (X2D, Dec 4, 2026: two independent heated units).
/// ActiveTrayNow is the raw `print.ams.tray_now` the
/// printer reports (the tray feeding the print, numbered
/// `ams_id * 4 + slot` on a regular AMS; 254/255 =
/// external spool / none) — internal only, used by the
/// per-unit dry-start gate (DryStartGate); null when the
/// report carries none, never guessed.</summary>
public sealed record AmsState
{
    [JsonPropertyName("known")] public bool Known { get; init; }
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("detail")] public string Detail { get; init; } = "";
    [JsonPropertyName("slots")] public List<AmsSlot> Slots { get; init; } = new();
    /// <summary>AMS DRYING (2026.1120.1758): the live drying
    /// state the printer itself reports, verbatim from
    /// `ams.ams[n].info` in the printer's own report —
    /// "" when the printer reports none. Verbatim
    /// passthrough: the bridge does NOT decode it, so the
    /// dashboard must not treat it as a decoded state
    /// either — its exact semantics on P2S/X2D are
    /// unverified (first-use verification owed). The
    /// dashboard's own dry-session record (started +
    /// duration) is what shows time remaining; this field
    /// is the printer's own word beside it. First
    /// non-empty unit info wins when several AMS units
    /// report one. Older dashboards ignore unknown JSON
    /// fields, so this is backward compatible.</summary>
    [JsonPropertyName("dry_status")] public string DryStatus { get; init; } = "";
    /// <summary>AMS DRYING, DECODED (2026.1122.1760-heater-
    /// real-state, CONTRACT.md §D.2): the same `ams.ams[n]`
    /// unit block, decoded — `info` is a 32-bit bitfield
    /// (BambuStudio `DevFilaSystem.cpp ParseAmsInfo()`),
    /// so `dry_status` above stays verbatim while these
    /// fields carry what the card renders. DryState is
    /// `info` bits 4–7: `off` / `checking` / `drying` /
    /// `cooling` / `stopping` / `error` / `heat_ooc` /
    /// `product_test`, "" when the unit reports no info
    /// or an unmapped value. DrySubStatus is bits 22–25:
    /// `off` / `heating` / `dehumidify`, "" likewise.
    /// DryTemp is the unit's measured `temp` (°C).
    /// DryHumidity is `humidity_raw` (percent — the 1–5
    /// `humidity` index is never sent as a percent).
    /// DryRemainingMinutes is `dry_time` (minutes left in
    /// the running dry). DryRefusals is `dry_sf_reason`
    /// (why a dry cannot start now — e.g. 8 = plug in the
    /// external AMS power adapter; [] = a dry can start;
    /// null = the unit reported no refusal list). All six
    /// come from the first unit reporting any drying
    /// datum; null/"" = the printer reported nothing for
    /// that field, never a guess. PER-UNIT DRYER
    /// (2026.1204.1797): these six are kept ONLY for
    /// old-dashboard compat — the per-unit list DryUnits
    /// below is authoritative, and the dashboard's
    /// per-unit assignment gate reads that, never these.
    /// First-use verification owed: no drying command
    /// has ever run from this bridge, so the decode is
    /// protocol-verified (BambuStudio + bambu-printer-
    /// manager agree) but not yet live-verified on
    /// Marlena's AMS 2 Pro.</summary>
    [JsonPropertyName("dry_state")] public string DryState { get; init; } = "";
    [JsonPropertyName("dry_sub_status")] public string DrySubStatus { get; init; } = "";
    [JsonPropertyName("dry_temp")] public double? DryTemp { get; init; }
    [JsonPropertyName("dry_humidity")] public int? DryHumidity { get; init; }
    [JsonPropertyName("dry_remaining_minutes")] public int? DryRemainingMinutes { get; init; }
    [JsonPropertyName("dry_refusals")] public List<int>? DryRefusals { get; init; }
    /// <summary>AMS DRYING, PER UNIT (2026.1204.1797-
    /// per-unit-dryer, CONTRACT.md §E): one decoded
    /// drying block per AMS unit that reports any drying
    /// datum, in printer order — (AmsId, State,
    /// SubStatus, Temp, Humidity, RemainingMinutes,
    /// Refusals), same decode as the flat fields above.
    /// A unit with no drying datum is absent, never an
    /// invented entry; empty when no unit reports one.
    /// The dashboard's per-unit assignment gate reads
    /// this list (a dry on one unit blocks only jobs
    /// that need that unit); the flat fields above are
    /// old-dashboard compat only.</summary>
    [JsonPropertyName("dry_units")] public List<AmsDryUnit> DryUnits { get; init; } = new();
    /// <summary>PER-UNIT DRYER (2026.1204.1797): the raw
    /// `print.ams.tray_now` the printer reports in this
    /// push — the tray feeding the print, numbered
    /// `ams_id * 4 + slot` on a regular AMS (tray_now 5
    /// = AMS 1, tray 1), an AMS-HT unit id (128+) on an
    /// AMS-HT, 254/255 = external spool / none. Internal
    /// only — the status push does NOT send it; the
    /// per-unit dry-start gate (DryStartGate) reads it
    /// to tell which unit a running print feeds from.
    /// Null when the report carries no tray_now, never
    /// guessed.</summary>
    [JsonIgnore]
    public int? ActiveTrayNow { get; init; }
    /// <summary>GATE-AMS BUILD (2026.1105): unix time this AMS
    /// reading was observed from the printer's own report. The
    /// dashboard can show the age instead of presenting a stale
    /// value as current. 0 = never observed (printer
    /// unreachable). Older dashboards ignore unknown JSON
    /// fields.</summary>
    [JsonPropertyName("ams_observed_unix")] public long AmsObservedUnix { get; init; }
    /// <summary>2026.1202.1786-manual-filament-sync: the AMS
    /// unit ids the printer reported in this push
    /// (`ams.ams[].id`, 0 = first unit), in array order.
    /// Internal only — the status push does NOT send it (the
    /// projection in DashboardClient lists only
    /// slot/material/color/tag_uid, like AmsId/TrayInfoIdx
    /// above); FarmPoller uses it to resolve the `ams_id`
    /// for a set_filament on a tray the printer currently
    /// reports nothing for, instead of refusing. Empty when
    /// the printer reported no AMS units at all (or is
    /// unreachable). Never a guess: the ids come from the
    /// printer's own unit blocks, via AmsUnitId.</summary>
    [JsonIgnore]
    public List<int> UnitIds { get; init; } = new();
}

/// <summary>One populated AMS tray, as reported by the
/// printer. Slot is the printer's own tray id.</summary>
public sealed record AmsSlot
{
    [JsonPropertyName("slot")] public string Slot { get; init; } = "";
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    /// <summary>AMS DRYING (2026.1120.1758): the Bambu
    /// filament profile code the printer reports for this
    /// tray (`tray_info_idx`, e.g. "GFA01" for PLA,
    /// "GFG99" for PETG), "" when the printer reports
    /// none. Resolved live at execution time for the
    /// drying command — the `filament` field is
    /// load-bearing on firmware 01.02.00.00+, so a drying
    /// start is refused honestly when the tray reports
    /// no code, never guessed from the material name.
    /// Internal: the status push does NOT send it (no
    /// dashboard consumer; the projection lists only
    /// slot/material/color).</summary>
    [JsonPropertyName("tray_info_idx")] public string TrayInfoIdx { get; init; } = "";
    /// <summary>AMS DRYING (2026.1120.1758): the AMS unit
    /// this tray belongs to (0 = first unit), carried so
    /// the drying command sends the right `ams_id`.
    /// Internal, like TrayInfoIdx: not sent in the status
    /// push.</summary>
    [JsonPropertyName("ams_id")] public int AmsId { get; init; }
    /// <summary>2026.1202.1785-fleet-hub-parity (G2/G3):
    /// the RFID tag UID of the spool in this tray, verbatim
    /// from the printer's report (`ams.ams[].tray.tag_uid`).
    /// "0000000000000000" (or "") = no tag / no RFID
    /// spool. A non-zero tag means the spool is RFID-
    /// authenticated and the bridge must REFUSE any tray
    /// edit for it (the printer's own record wins — the
    /// API rule, enforced in code in SetFilamentAsync,
    /// not just docs). Sent in the status push so the
    /// dashboard can show the guard state too.</summary>
    [JsonPropertyName("tag_uid")] public string TagUid { get; init; } = "";
    /// <summary>SPOOL TRACKING (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.28): remaining filament on this
    /// tray's spool in grams, from SpoolTracker — null
    /// when unknown (no starting amount was ever
    /// recorded; unknown is never 0). RemainingKnown is
    /// false exactly when RemainingG is null. Sent per
    /// slot in the status push so the dashboard can show
    /// it; the pre-start warn reads the tracker, not
    /// this field.</summary>
    [JsonPropertyName("remaining_g")] public double? RemainingG { get; init; }
    [JsonPropertyName("remaining_known")] public bool RemainingKnown { get; init; }
    /// <summary>U1 STALE-RFID READ (2026.1206.1808-
    /// u1-rfid-hardening, CONTRACT.md §F.3): true when the
    /// duplicate-claim detector found this untagged slot
    /// reporting the exact material+colour of a tagged
    /// head's spool — it inherited that head's identity.
    /// A stale slot's Material and Color are cleared to ""
    /// (unknown, never the inherited values) and the slot
    /// is never matched on by either side. The slot STAYS
    /// in the Slots list so the dashboard can display it.
    /// Sent in the status push; the dashboard holds jobs
    /// needing its filament, naming the conflict.</summary>
    [JsonPropertyName("stale")] public bool Stale { get; init; }
    /// <summary>U1 STALE-RFID CORRECTION (2026.1206.1808-
    /// u1-rfid-hardening, CONTRACT.md §F.3): true when this
    /// slot's material+colour come from the operator's
    /// per-toolhead correction (machine-config
    /// toolhead_corrections), not the printer's own
    /// report. A corrected slot's Stale is false — the
    /// correction IS the fix for the stale read. Sent in
    /// the status push so the dashboard sees it as
    /// corrected; the dashboard overlay is idempotent
    /// (same value), so re-sending the same correction
    /// changes nothing.</summary>
    [JsonPropertyName("corrected")] public bool Corrected { get; init; }
}

/// <summary>One bed-view snapshot, captured by the bridge on the
/// LAN and pushed to the dashboard. The dashboard stores only
/// the latest snapshot per printer and NEVER auto-passes a bed
/// check from it — a human must confirm from the image.
/// snapshot_source is "owner_snapshot_url" for an owner-set
/// URL, or a distinct "auto_discovered_*" value for a URL the
/// bridge auto-discovered (2275) from the printer's own
/// authenticated local endpoints and validated as a real
/// JPEG. A printer with no snapshot URL set and nothing
/// discovered sends no snapshot at all — never a fake image.</summary>
public sealed record CameraSnapshot
{
    [JsonPropertyName("printer_name")] public string PrinterName { get; init; } = "";
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("printer_type")] public string PrinterType { get; init; } = "";
    [JsonPropertyName("captured_unix")] public long CapturedUnix { get; init; }
    [JsonPropertyName("snapshot_base64")] public string SnapshotBase64 { get; init; } = "";
    [JsonPropertyName("snapshot_source")] public string SnapshotSource { get; init; } = "owner_snapshot_url";
    /// <summary>Feed type for Bed View (2276): "none" when
    /// no feed is known, "mjpeg" / "webrtc" / "hls" / "http"
    /// for HTTP feeds a browser can embed, "rtsp" or "other"
    /// for feeds a browser cannot show directly. This label
    /// is sanitized — it is never a URL and never carries
    /// credentials. A snapshot never auto-passes a bed check,
    /// and a feed label never does either.</summary>
    [JsonPropertyName("feed_type")] public string FeedType { get; init; } = "none";
    /// <summary>LAN feed URL for Bed View (2276), HTTP(S)
    /// only, with any userinfo/credentials stripped. Null
    /// for RTSP/other feeds and when no feed is known, so
    /// the dashboard never receives a non-embeddable URL
    /// and never receives a credential.</summary>
    [JsonPropertyName("feed_url")] public string? FeedUrl { get; init; }
    [JsonPropertyName("camera_available")] public bool CameraAvailable { get; init; }
    [JsonPropertyName("bed_visual_state")] public string BedVisualState { get; init; } = "";
    [JsonPropertyName("bed_visual_confidence")] public int BedVisualConfidence { get; init; }
    [JsonPropertyName("bed_visual_reason")] public string BedVisualReason { get; init; } = "";
    [JsonPropertyName("bed_visual_model")] public string BedVisualModel { get; init; } = "";
}

/// <summary>Per-job progress report back to the dashboard.
/// A partial send is never reported as complete: each job reports
/// its own terminal state.</summary>
public sealed record JobReport
{
    [JsonPropertyName("job_key")] public string JobKey { get; init; } = "";
    [JsonPropertyName("order_id")] public long OrderId { get; init; }
    [JsonPropertyName("printer_name")] public string PrinterName { get; init; } = "";
    // started | progress | completed | failed | refused_unsafe | cancelled
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    [JsonPropertyName("progress_percent")] public double? ProgressPercent { get; init; }
    [JsonPropertyName("reason")] public string Reason { get; init; } = "";
    /// <summary>Base64 JPEG snapshot, ONLY when a still image was
    /// actually captured, and only on failure (or on dashboard
    /// request). Null means no image was available — never a
    /// placeholder, never a stock image.</summary>
    [JsonPropertyName("snapshot_base64")] public string? SnapshotBase64 { get; init; }
}
