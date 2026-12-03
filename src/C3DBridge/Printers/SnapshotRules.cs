// C3D Print Bridge — snapshot failure reasons + shared snapshot
// throttles (AUTO BED CHECK, 2026.1118.2137-auto-bed-check, B1–B3).
//
// Pure helpers only: no network, no printer, no dashboard, no clock
// except the DateTime the caller passes in. The plate harness tests
// every function here directly, so a throttle or a reason mapping
// can be verified offline without touching a real printer.
//
// Reason codes (CONTRACT.md, bridge/error-report `snapshot_failed`,
// detail carries the code): the adapter sets LastSnapshotError to
// one of these on EVERY null return from TryGetSnapshotAsync, and
// the Worker reports it. `light_not_verified` is NEVER a primary
// reason — a failed light ensure alone never blocks the grab, so
// it travels only as a secondary note appended to the detail
// ("<reason>;light_not_verified") by the Worker.

using System.ComponentModel;

namespace C3DBridge.Printers;

public static class SnapshotRules
{
    public const string NoSnapshotSource = "no_snapshot_source";
    public const string NoAccessCode = "no_access_code";
    public const string FfmpegMissing = "ffmpeg_missing";
    public const string RtspFailed = "rtsp_failed";
    public const string HttpUnreachable = "http_unreachable";
    public const string NonJpegOrBadSize = "non_jpeg_or_bad_size";
    public const string LightNotVerified = "light_not_verified";

    /// <summary>All primary failure reasons (light_not_verified
    /// excluded: it is a secondary note only, never primary).</summary>
    public static readonly string[] AllReasons =
    {
        NoSnapshotSource, NoAccessCode, FfmpegMissing, RtspFailed,
        HttpUnreachable, NonJpegOrBadSize,
    };

    public static bool IsKnownReason(string? reason) =>
        reason is not null && AllReasons.Contains(reason, StringComparer.Ordinal);

    /// <summary>Bambu snapshot-source selection (B5): an owner-set
    /// or discovered HTTP JPEG URL wins; with no URL the RTSP frame
    /// grab is the fallback, and without a LAN access code there is
    /// no RTSP fallback at all — the null carries no_access_code.
    /// Returns "http", "rtsp", or NoAccessCode.</summary>
    public static string BambuSnapshotPath(bool hasUrl, bool hasAccessCode) =>
        hasUrl ? "http" : hasAccessCode ? "rtsp" : NoAccessCode;

    /// <summary>Map one HTTP JPEG fetch outcome to its reason.
    /// requestFailed = the request threw / answered non-2xx (no
    /// bytes at all); badPayload = bytes arrived but failed the
    /// JPEG/size check. Null = no failure (a good JPEG).</summary>
    public static string? ForHttpFetch(bool requestFailed, bool badPayload) =>
        requestFailed ? HttpUnreachable
        : badPayload ? NonJpegOrBadSize
        : null;

    /// <summary>Map a Snapmaker snapshot attempt (all candidates
    /// tried, none returned a JPEG) to its reason. A candidate
    /// that answered with non-JPEG bytes is more informative than
    /// one that did not answer at all, so any bad payload wins
    /// over unreachable; with no candidate URL at all there was
    /// nothing to try.</summary>
    public static string ForSnapmakerCandidates(bool anyCandidate, bool anyBadPayload, string? lastError) =>
        !anyCandidate ? NoSnapshotSource
        : anyBadPayload ? NonJpegOrBadSize
        : lastError ?? HttpUnreachable;

    /// <summary>Shared 10-minute light-ensure throttle (B1):
    /// the Bambu ensure (verified against lights_report) and the
    /// U1 ensure (SET_LED acknowledged) use the same shape.
    /// Returns "verified" (already on, do nothing, caller treats
    /// as lit), "blocked" (a failed ensure less than 10 minutes
    /// ago — do not hammer the printer), or "run" (attempt the
    /// ensure now). verifiedOn/verifiedUtc are the printer's own
    /// confirmation where one exists (Bambu lights_report); for
    /// the U1 the caller passes its last acknowledged SET_LED as
    /// the verification, since Moonraker reports no light state
    /// to read back — that difference is real and is stated on
    /// EnsureCavityLightOnAsync, not hidden here.</summary>
    public static string LightEnsureAction(bool lastOk, DateTime lastAttemptUtc,
        bool verifiedOn, DateTime verifiedUtc, DateTime now)
    {
        if (verifiedOn && now - verifiedUtc < TimeSpan.FromMinutes(10))
            return "verified";
        if (now - lastAttemptUtc < TimeSpan.FromMinutes(10) && !lastOk)
            return "blocked";
        return "run";
    }

    /// <summary>Camera-discovery retry throttle (B3): a discovery
    /// re-run is due when no attempt has ever been made, or the
    /// last attempt was at least 10 minutes ago.</summary>
    public static bool DiscoveryDue(DateTime lastAttemptUtc, DateTime now) =>
        now - lastAttemptUtc >= TimeSpan.FromMinutes(10);

    /// <summary>Classify an RTSP frame-grab spawn failure: the
    /// ffmpeg executable itself could not be started (missing
    /// from its tools path and from PATH) vs anything else about
    /// the grab failing. Only the spawn failure is
    /// ffmpeg_missing; a timeout, a bad exit code, or a stream
    /// error is rtsp_failed.</summary>
    public static string ClassifyRtspSpawnFailure(Exception ex) =>
        ex is Win32Exception or FileNotFoundException ? FfmpegMissing : RtspFailed;

    /// <summary>PATH lookup for an executable name (no spawn):
    /// true when `fileName` exists in any directory of the given
    /// PATH value. Pure over its inputs, so the harness can test
    /// it with synthetic PATHs.</summary>
    public static bool FindOnPath(string fileName, string? pathEnv)
    {
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                if (File.Exists(Path.Combine(dir, fileName))) return true;
            }
            catch { /* a malformed PATH entry is not an executable */ }
        }
        return false;
    }

    /// <summary>Plain-words description of a snapshot failure
    /// reason, for the error-report message (the machine code
    /// travels separately in `detail`).</summary>
    public static string DescribeReason(string reason) => reason switch
    {
        NoSnapshotSource => "no snapshot source is configured or discovered for this printer",
        NoAccessCode => "no LAN access code is configured, so the RTSP camera stream cannot be opened",
        FfmpegMissing => "ffmpeg is missing, so no frame can be grabbed from the RTSP camera stream",
        RtspFailed => "the RTSP camera stream could not be grabbed (timeout, stream error, or ffmpeg failure)",
        HttpUnreachable => "the HTTP snapshot endpoint did not answer",
        NonJpegOrBadSize => "the snapshot endpoint answered but did not return a valid JPEG of 100 bytes to 2 MB",
        LightNotVerified => "the printer light was not verified on before the snapshot",
        _ => $"snapshot failed ({reason})",
    };
}
