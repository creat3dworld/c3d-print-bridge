// C3D Print Bridge — printer adapter contract.
//
// One adapter per printer TYPE (not per printer). Adapters do three
// things and nothing else:
//   1. Report live state (idle/printing/paused/error/offline) and
//      AMS material/color when the printer actually reports them.
//   2. Accept a file the dashboard already sliced, upload it to the
//      printer, and forward a start command the dashboard ordered.
//   3. Capture a still snapshot when a still endpoint is configured
//      or auto-discovered (2275, brand-local authenticated
//      endpoints only, JPEG-validated) and reachable —
//      otherwise report that none is available.
//
// Adapters NEVER pick jobs, order queues, slice, or decide anything
// about the business. Any failure is reported with its reason.

namespace C3DBridge.Printers;

public interface IPrinterAdapter
{
    string Name { get; }
    string Type { get; }
    string Ip { get; }

    /// <summary>IP AUTO-FIX (2026.1130.1780, CONTRACT.md §F.17):
    /// the host the printer's live reports actually came from
    /// last — the address the printer verified by serial at —
    /// or null when no live report has arrived yet this run.
    /// It is the address an upload / command must try FIRST:
    /// the configured Ip may be stale (the printer moved),
    /// but a live report proves the printer is at this host
    /// right now. Bambu: the host of the last MQTT pushall
    /// report (serial topic). Snapmaker: the host of the last
    /// Moonraker call that answered as this printer. Generic:
    /// null (no live adapter). Never a guessed address — null
    /// until a real report proves one.</summary>
    string? LiveIp { get; }

    /// <summary>Stable identity key sent to the dashboard on every
    /// status report (2026.1030.1511-farm-dedupe). Bambu: the factory
    /// serial. Snapmaker: the learned Moonraker hostname when known,
    /// else the configured serial. Generic: the configured serial.
    /// Empty when unknown — never a guessed value.</summary>
    string SerialKey { get; }

    /// <summary>Current live state. Never throws: on any failure it
    /// returns state "offline" with the reason in Detail.</summary>
    Task<PrinterStatus> GetStatusAsync(CancellationToken ct);

    /// <summary>Upload an already-sliced file to the printer.
    /// Returns (ok, reason). A failure here never starts a print.</summary>
    Task<(bool Ok, string Reason)> UploadFileAsync(string localPath, string fileName, CancellationToken ct);

    /// <summary>Forward a start command for a file already uploaded.
    /// Returns (ok, reason). The caller (Worker) verifies via later
    /// status polls that the printer actually started printing.
    /// FARM REWRITE (2026.1117.2136, B1): trayIndex is the job's
    /// AMS tray (0-based tool index, from
    /// GcodeFileParser.SlotToToolIndex) — the tray the start
    /// payload must map the plate's used filaments to. Null =
    /// the job names no tray: a Bambu start REFUSES it, never
    /// defaults to tray 0 (the Nov 17 P2S incident: job said
    /// A3, the bridge sent tray 0). Non-Bambu adapters ignore
    /// it (their start carries no tray); the legacy Worker path
    /// passes null because DashboardJob carries no slot.
    /// MULTI-TRAY (2026.1203.1790-multi-tray): trayMap is the
    /// per-position tray map — trayMap[i] is the tray for
    /// filament position i, null when that position has no tray.
    /// When non-null, the Bambu start maps each used filament
    /// position to its own tray instead of the single trayIndex;
    /// a used position with no tray refuses. Null means the job
    /// is single-tray (trayIndex applies to every used position).
    /// Non-Bambu adapters ignore it too.</summary>
    Task<(bool Ok, string Reason)> StartPrintAsync(string fileName, string jobKey, CancellationToken ct, string? localPath = null, int? trayIndex = null, int?[]? trayMap = null, string? buildPlateType = null);

    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): UTC time of the last LIVE status report
    /// this adapter received from the printer (MinValue =
    /// never). Bambu: the last live MQTT push (LastLivePushUtc).
    /// Snapmaker: the last successful Moonraker status query.
    /// Generic: MinValue (no live adapter yet). The wake
    /// orchestrator (PrinterWake) reads this to say how stale
    /// a non-idle state is; it never invents a report time.</summary>
    DateTime LastLiveReportUtc { get; }

    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): send a no-motion wake command — turn
    /// the chamber/cavity light on (never off, never a toggle:
    /// a wake must never darken the chamber, 2026.1204-light-
    /// wake) — to force the printer to publish a fresh status
    /// report. Returns (ok, reason). Never moves any axis, so
    /// it is safe on any state; the printer's light is only
    /// ever turned on. Only the wake orchestrator (PrinterWake)
    /// calls this. Non-Bambu / non-Snapmaker adapters return
    /// (false, "not supported").</summary>
    Task<(bool Ok, string Reason)> WakeLightAsync(CancellationToken ct);

    /// <summary>WAKE (2026.1126.1768-wake-stale-recovery): jog
    /// the bed 1 mm down and back up (relative Z: G91, G1 Z1,
    /// G1 Z-1, G90 — the lines in PrinterWake.BedJogLines, down
    /// first so the bed can never be driven into the nozzle).
    /// ONLY the wake orchestrator may call this, after it
    /// confirmed the printer idle with no print on the bed and
    /// no active job — calling it directly bypasses that gate.
    /// Returns (ok, reason). Adapters without a bed jog return
    /// (false, "not supported").</summary>
    Task<(bool Ok, string Reason)> JogBedAsync(CancellationToken ct);

    /// <summary>WAKE / AUTO-RECOVERY (2026.1126.1768-wake-
    /// stale-recovery): clear a latched error (Bambu
    /// clean_print_error). ONLY the wake orchestrator may call
    /// this, after a fresh report showed the printer in error
    /// with the same fault signature as before the wake.
    /// Returns (ok, reason). Non-Bambu adapters return (false,
    /// "not supported") — they have no latch to clear.</summary>
    Task<(bool Ok, string Reason)> ClearLatchedErrorAsync(CancellationToken ct);

    /// <summary>TARGETED RECOVERY (Bridge V2a, 2026.1207,
    /// CONTRACT.md §F.36): restart ONLY this printer's
    /// connection — Bambu re-runs its MQTT push recovery,
    /// Snapmaker re-establishes its Moonraker session with
    /// a fresh /printer/info query, Generic reports "not
    /// supported". Called ONLY by the targeted-recovery
    /// path (TargetedRecovery decides when, with backoff);
    /// it touches nothing but this adapter — no other
    /// printer, no poll loop, no bridge restart. Returns
    /// (ok, reason). Never throws.</summary>
    Task<(bool Ok, string Reason)> RecoverConnectionAsync(CancellationToken ct);

    /// <summary>Capture a still image when one is available, as JPEG
    /// bytes. Returns null when no still can be captured — never a
    /// placeholder, never a stock image.</summary>
    Task<byte[]?> TryGetSnapshotAsync(CancellationToken ct);

    /// <summary>AUTO BED CHECK (2026.1118.2137, B2): the reason
    /// the last snapshot attempt returned null, as one of the
    /// SnapshotRules codes (no_snapshot_source / no_access_code /
    /// ffmpeg_missing / rtsp_failed / http_unreachable /
    /// non_jpeg_or_bad_size). Set on EVERY null return from
    /// TryGetSnapshotAsync; null when the last attempt succeeded
    /// (or none has been attempted). The public byte[]? return
    /// shape is unchanged — the reason travels here, alongside
    /// the null, so the Worker can report WHY a snapshot failed
    /// instead of failing silently. light_not_verified is never
    /// a primary value here: a failed light ensure alone never
    /// blocks the grab, so it is only a secondary note on the
    /// Worker's error report.</summary>
    string? LastSnapshotError { get; }

    /// <summary>AUTO BED CHECK (2026.1118.2137, B3): true when
    /// this adapter knows a snapshot URL for this printer right
    /// now — owner-set, verified in this run, or auto-discovered.
    /// The Worker re-runs camera discovery only when this is
    /// false (throttled to once per 10 minutes per printer).</summary>
    bool HasKnownSnapshotUrl { get; }

    /// <summary>Label for the snapshot source sent to the
    /// dashboard: "owner_snapshot_url", or a distinct
    /// "auto_discovered_*" value once (2275) auto-discovery
    /// has validated and saved a camera URL for this printer.</summary>
    string SnapshotSource { get; }

    /// <summary>Feed type for Bed View (2276): "none",
    /// "mjpeg", "webrtc", "hls", "http", "rtsp", or "other".
    /// A label only — never a URL, never a credential.</summary>
    string FeedType { get; }

    /// <summary>LAN feed URL the dashboard may embed, HTTP(S)
    /// only and credential-stripped. Null for RTSP/other
    /// feeds and when no feed is known, so the dashboard
    /// never receives a non-embeddable URL. Snapshots
    /// remain the fallback in those cases.</summary>
    string? FeedUrl { get; }

    /// <summary>Camera auto-discovery (2275). Runs at startup and,
    /// AUTO BED CHECK (2026.1118.2137, B3), again when a snapshot
    /// is requested and no snapshot URL is known — throttled to at
    /// most once per 10 minutes per printer (the adapter enforces
    /// that throttle itself, so a repeated call inside the window
    /// is a cheap no-op). Returns the discovered snapshot URL, or
    /// null when the printer already has a URL set, when discovery
    /// is not supported for this brand, or when nothing valid was
    /// found. NEVER overwrites an owner-set URL, and NEVER returns a
    /// URL that did not validate as a real JPEG. The caller
    /// (Worker) persists a returned URL to the LOCAL bridge
    /// config only; no config or credential is ever sent to
    /// the dashboard — only the snapshot JPEG itself.</summary>
    Task<string?> TryAutoDiscoverSnapshotUrlAsync(CancellationToken ct);

    /// <summary>Feed auto-discovery (2276, Snapmaker only
    /// so far). Runs at most once per adapter instance,
    /// sharing the webcam-list fetch with snapshot
    /// discovery. Returns the discovered HTTP feed URL, or
    /// null when the printer already has a feed URL set,
    /// when discovery is not supported for this brand, or
    /// when the feed is RTSP/other (FeedType still reports
    /// that, but no URL is returned for it). NEVER
    /// overwrites an owner-set feed URL, and NEVER returns
    /// a URL that was not taken from the printer's own
    /// authenticated webcam list. The caller (Worker)
    /// persists a returned URL to the LOCAL bridge config
    /// only; the dashboard receives only FeedType and, for
    /// HTTP feeds, the credential-stripped FeedUrl.</summary>
    Task<string?> TryAutoDiscoverFeedAsync(CancellationToken ct);
}
