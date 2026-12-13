// C3D Print Bridge — per-print failure-watch orchestration
// (2026.1206.1807-failure-detection, Marlena Dec 6, 2026:
// alerts only to start; auto-pause built but OFF).
//
// One FailureWatch owns the per-job detector state for every
// print the bridge is monitoring. The Worker feeds it one
// snapshot per print (at most every 2 minutes); the watch
// decides, and only the watch's collaborators touch the
// outside world — the decode, the dashboard report, and the
// printer pause are all injected delegates, so this class can
// be driven offline in the harness with fakes and no printer,
// no dashboard, no network.
//
// The rules, in order, for every frame:
//   1. An ignored job (FarmJob.FailureIgnored) produces NO
//      detection and NO report — once ignored, that warning
//      never retriggers for that print. Its detector state is
//      dropped.
//   2. A frame that does not decode, or a job with no id, is
//      skipped silently — never evidence.
//   3. A detection counts only when the detector confirms it
//      (two consecutive frames — the rule lives in
//      FailureDetector).
//   4. The same failure type for the same job is reported at
//      most once every 10 minutes.
//   5. AUTO-PAUSE: the printer is paused ONLY when the job
//      payload's failure_detection_auto_pause is true, and
//      only once per job + failure type. When the flag is
//      false or absent there is NO code path that pauses —
//      the event reports auto_paused=false. A failed pause
//      still reports the alert (auto_paused=false); the
//      alert is never lost because the pause failed.

using System.Net;
using C3DBridge.Printers;

namespace C3DBridge;

/// <summary>One confirmed detection, ready to report —
/// the exact CONTRACT.md §U.1 payload (the dashboard route
/// takes these fields).</summary>
public sealed record FailureDetectionEvent(
    string JobId,
    string PrinterName,
    string PrinterIp,
    string PrinterType,
    string FailureType,
    int Confidence,
    long DetectedUnix,
    int ProgressPercent,
    string SnapshotBase64,
    string SnapshotSource,
    bool AutoPaused);

public sealed class FailureWatch
{
    private static readonly TimeSpan ReportDedupeWindow = TimeSpan.FromMinutes(10);

    private readonly Func<byte[], LuminanceFrame?> _decode;
    private readonly Func<FailureDetectionEvent, CancellationToken, Task<(bool Ok, HttpStatusCode Status)>> _report;
    private readonly Func<IPrinterAdapter, CancellationToken, Task<(bool Ok, string Reason)>> _pause;
    // PAUSE SOURCE (2026.1212.1639-pause-source): when the
    // auto-pause lands, the job itself is also reported
    // paused (pause_source=failure_detection) through
    // this delegate — before this build only the failure
    // event went out, so the dashboard job never showed
    // paused or why. Null = no paused report (harness
    // fakes that do not care).
    private readonly Func<string, string, CancellationToken, Task<bool>>? _reportPaused;
    private readonly Func<byte[], CancellationToken, Task<(string? Type, int Confidence)>>? _qwenFallback;
    private readonly Dictionary<string,string> _pendingQwen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> _lastFrameHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,int> _pauseConfirmations = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, IFailureDetector> _detectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastReported = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paused = new(StringComparer.OrdinalIgnoreCase);

    public FailureWatch(
        Func<byte[], LuminanceFrame?> decode,
        Func<FailureDetectionEvent, CancellationToken, Task<(bool Ok, HttpStatusCode Status)>> report,
        Func<IPrinterAdapter, CancellationToken, Task<(bool Ok, string Reason)>> pause,
        Func<string, string, CancellationToken, Task<bool>>? reportPaused = null,
        Func<byte[], CancellationToken, Task<(string? Type, int Confidence)>>? qwenFallback = null)
    {
        _decode = decode;
        _report = report;
        _pause = pause;
        _reportPaused = reportPaused;
        _qwenFallback = qwenFallback;
    }

    /// <summary>Pause one printer through its adapter's
    /// existing PausePrintAsync (Bambu MQTT, Snapmaker
    /// Moonraker). The same concrete-type switch
    /// TryPauseFarmJobAsync uses. Any other adapter type
    /// fails closed — (false, "not supported") — never a
    /// guessed pause path. The Worker passes this as the
    /// watch's pause delegate; FailureWatch itself only
    /// ever CALLS it when the job payload's
    /// failure_detection_auto_pause is true.</summary>
    public static Task<(bool Ok, string Reason)> PauseAdapterAsync(IPrinterAdapter adapter, CancellationToken ct) =>
        adapter switch
        {
            SnapmakerAdapter snap => snap.PausePrintAsync(ct),
            BambuAdapter bambu => bambu.PausePrintAsync(ct),
            _ => Task.FromResult((false, $"Pause is not supported for printer type '{adapter.Type}'.")),
        };

    /// <summary>Feed one snapshot for one actively printing
    /// job. Returns the reported event when a confirmed
    /// detection was reported to the dashboard, else null
    /// (ignored job, undecodable frame, unconfirmed frame,
    /// deduped repeat, or a report the dashboard did not
    /// accept — a refused report is NOT recorded as reported,
    /// so the next confirming frame retries it).</summary>
    public async Task<FailureDetectionEvent?> ProcessAsync(
        FarmJob job, IPrinterAdapter adapter, byte[] jpeg,
        int progressPercent, DateTimeOffset now, CancellationToken ct)
    {
        if (job is null || adapter is null || jpeg is null || jpeg.Length == 0)
            return null;
        if (string.IsNullOrWhiteSpace(job.JobId))
            return null;

        // Rule 1: ignored means skip detection for this job
        // entirely — never re-alert it. Drop its state.
        if (job.FailureIgnored)
        {
            Drop(job.JobId);
            return null;
        }

        // Stale camera: identical bytes are not a second frame.
        var frameHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(jpeg));
        if (_lastFrameHash.TryGetValue(job.JobId, out var prevHash) && prevHash == frameHash)
            return null;
        _lastFrameHash[job.JobId] = frameHash;
        var frame = _decode(jpeg);
        if (frame is null)
            return null;

        if (!_detectors.TryGetValue(job.JobId, out var detector))
        {
            detector = new PerFrameFailureDetector(); // 2026.1212.2237: per-frame, no baseline comparison
            _detectors[job.JobId] = detector;
        }

        // EARLY-PRINT GATE (2026.1213.0925-colour-spaghetti-u1-dispatch):
        // progress <=2% is bed leveling / purge / first lines —
        // no extrusion structure exists to judge. Live Dec 13:
        // P2S paused at 0% during auto bed leveling (stamp grid)
        // and X2D collar paused at 3% layer 2. Never detect here.
        if (progressPercent < 5)
            return null; // 2026.1213.1410: 3% collar/U1 blob false pauses
        var detection = detector.AnalyzeFrame(frame, progressPercent);
        var localDetection = detection is not null;
        if (detection is null && _qwenFallback is not null)
        {
            // Qwen vision fallback for failure kinds the local
            // detector cannot see alone (detached/blob/shift).
            // Two consecutive agreeing Qwen frames confirm.
            var (qType, qConf) = await _qwenFallback(jpeg, ct);
            if (qType is not null && _pendingQwen.TryGetValue(job.JobId, out var pend) && pend == qType)
            { _pendingQwen.Remove(job.JobId); detection = new FailureDetection(qType, qConf, progressPercent); }
            else { if (qType is null) _pendingQwen.Remove(job.JobId); else _pendingQwen[job.JobId] = qType; return null; }
        }
        if (detection is null)
        { _pauseConfirmations.Remove(job.JobId); return null; }

        // Rule 4/5 (2026.1213.1456-no-early-autopause-p2s-idle):
        // Live Dec 13: collar paused at 7% (few layers) and
        // U1 Towel Holder at 3.16% on a Qwen-only nozzle_blob
        // verdict — the Qwen-fallback path skipped arbitration
        // entirely (localDetection=false), and local+Qwen
        // agreeing on the SAME frame could pause. Now:
        //  - progress <10%: alert only, never pause;
        //  - Qwen-only verdict: alert only, never pause;
        //  - pause only when local detector AND Qwen agree on
        //    the same type on TWO separate confirmed
        //    detections (distinct frames; each local detection
        //    already needed two agreeing frames), both
        //    confidences >=80. First agreement alerts only.
        // No auto-resume: a landed pause stays Marlena's call.
        var key = job.JobId + ":" + detection.FailureType;
        var autoPaused = false;
        var pauseAllowed = job.FailureDetectionAutoPause && localDetection && progressPercent >= 10 && detection.Confidence >= 80;
        var qwenConfidence = 0;
        if (pauseAllowed)
        {
            if (_qwenFallback is null) pauseAllowed = false;
            else
            {
                try {
                    var (qType, qConf) = await _qwenFallback(jpeg, ct);
                    qwenConfidence = qConf;
                    if (!string.Equals(qType, detection.FailureType, StringComparison.OrdinalIgnoreCase) || qConf < 80)
                    { pauseAllowed = false; _pauseConfirmations.Remove(job.JobId); Program.Log($"[failure-detection] Local {detection.FailureType} ({detection.Confidence}%) for job {job.JobId} at {progressPercent}% not confirmed by Qwen ({qType ?? "none"} {qConf}%) frame {frameHash[..8]} — alert only, no pause."); }
                } catch { pauseAllowed = false; _pauseConfirmations.Remove(job.JobId); }
            }
        }
        if (pauseAllowed)
        {
            var confirms = _pauseConfirmations.TryGetValue(job.JobId, out var n) ? n + 1 : 1;
            _pauseConfirmations[job.JobId] = confirms;
            Program.Log($"[failure-detection] Pause confirmation {confirms}/2 for job {job.JobId}: local {detection.FailureType} {detection.Confidence}% + Qwen {qwenConfidence}% at {progressPercent}% frame {frameHash[..8]}.");
            if (confirms < 2) pauseAllowed = false;
        }
        else if (!localDetection || progressPercent < 10)
        {
            Program.Log($"[failure-detection] Alert only for job {job.JobId}: {detection.FailureType} {detection.Confidence}% at {progressPercent}% local={localDetection} frame {frameHash[..8]} — no auto-pause (early/Qwen-only gate).");
        }
        // Dedupe reports, but never let an early alert-only
        // report suppress a later pause-eligible detection.
        if (!pauseAllowed && _lastReported.TryGetValue(key, out var last) && now - last < ReportDedupeWindow)
            return null;
        if (pauseAllowed && !_paused.Contains(key))
        {
            (bool ok, string reason) pauseResult;
            try { pauseResult = await _pause(adapter, ct); }
            catch (Exception ex) { pauseResult = (false, ex.Message); }
            if (pauseResult.ok) { autoPaused = true; _paused.Add(key); _pauseConfirmations.Remove(job.JobId); }
            else Program.Log($"[failure-detection] Auto-pause for job {job.JobId} ({detection.FailureType}) failed: {pauseResult.reason} — reporting the alert anyway, auto_paused=false.");
        }

        // PAUSE SOURCE (2026.1212.1639-pause-source): a
        // landed auto-pause reports the JOB paused first
        // (once per episode — the FarmPoller gate owns
        // that), then the failure event below. A failed
        // paused report never loses the alert: the
        // job-report outbox queues it dashboard-side.
        if (autoPaused && _reportPaused is not null)
        {
            try
            {
                await _reportPaused(job.JobId,
                    $"Failure detection paused the print: {detection.FailureType} detected (confidence {detection.Confidence}%, {detection.ProgressPercent}% through the print). Check the print before resuming.",
                    ct);
            }
            catch (Exception ex)
            {
                Program.Log($"[failure-detection] Paused report for job {job.JobId} failed ({ex.Message}); the failure event still reports auto_paused=true.");
            }
        }

        var evt = new FailureDetectionEvent(
            job.JobId,
            job.Printer,
            job.PrinterIp,
            job.PrinterType,
            detection.FailureType,
            detection.Confidence,
            now.ToUnixTimeSeconds(),
            detection.ProgressPercent,
            Convert.ToBase64String(jpeg),
            adapter.SnapshotSource,
            autoPaused);

        (bool reportOk, _) = await _report(evt, ct);
        if (!reportOk)
            return null;
        _lastReported[key] = now;
        Program.Log($"[failure-detection] Reported {detection.FailureType} for job {job.JobId} on '{adapter.Name}' (confidence {detection.Confidence}%, progress {detection.ProgressPercent}%, auto_paused={autoPaused.ToString().ToLowerInvariant()}).");
        return evt;
    }

    /// <summary>Drop all state for jobs that are no longer
    /// actively printing (finished, failed, or gone) so a
    /// later print with a reused id starts from a fresh
    /// baseline. Call once per tick with the live active job
    /// ids.</summary>
    public void Prune(IReadOnlyCollection<string> activeJobIds)
    {
        var active = new HashSet<string>(activeJobIds, StringComparer.OrdinalIgnoreCase);
        foreach (var id in _detectors.Keys.Where(k => !active.Contains(k)).ToList())
            Drop(id);
    }

    private void Drop(string jobId)
    {
        _detectors.Remove(jobId); _pendingQwen.Remove(jobId); _lastFrameHash.Remove(jobId); _pauseConfirmations.Remove(jobId);
        foreach (var key in _lastReported.Keys.Where(k => k.StartsWith(jobId + ":", StringComparison.OrdinalIgnoreCase)).ToList())
            _lastReported.Remove(key);
        foreach (var key in _paused.Where(k => k.StartsWith(jobId + ":", StringComparison.OrdinalIgnoreCase)).ToList())
            _paused.Remove(key);
    }
}
