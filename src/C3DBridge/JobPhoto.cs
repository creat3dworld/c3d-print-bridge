// PHOTO PER PRINT (Bridge V2b, 2026.1207, CONTRACT.md §F.38).
//
// A camera snapshot is attached to every finished AND failed
// print record, reusing the existing snapshot path
// (IPrinterAdapter.TryGetSnapshotAsync — the same call the
// bed view uses). The snapshot is attempted ONCE per terminal
// job, at the moment the job ends, so the photo shows the
// finished (or failed) bed — not a frame from mid-print.
//
// The honest statuses, never faked:
// - "attached": a snapshot was captured and sent.
// - "no_camera": the printer has no camera feed configured
//   (CameraAvailable false) — no snapshot was attempted, and
//   the record says so instead of carrying a stale or
//   invented frame.
// - "failed": a camera IS available but the snapshot call
//   returned nothing (or threw) — the attempt happened and
//   produced no frame; the reason travels with the report.
//
// Pure decision logic — the snapshot call and the dashboard
// report live in the FarmPoller.

namespace C3DBridge;

public static class JobPhoto
{
    public const string Attached = "attached";
    public const string NoCamera = "no_camera";
    public const string Failed = "failed";

    /// <summary>Resolve the photo status for a terminal job
    /// from the snapshot attempt. `bytes` is the captured JPEG
    /// (null when the call returned nothing); `cameraAvailable`
    /// is the printer's own CameraAvailable flag — a printer
    /// with no camera never gets an attempt, and says so.</summary>
    public static string Resolve(byte[]? bytes, bool cameraAvailable) =>
        bytes is { Length: > 0 } ? Attached
        : !cameraAvailable ? NoCamera
        : Failed;
}
