// failure-detection-harness — unit tests for the C3D bridge
// AI failure detection build (2026.1206.1807-failure-detection,
// Marlena Dec 6, 2026: alerts only to start; auto-pause built
// but OFF by default; per-print ignore never retriggers).
// Version check re-pinned for 2026.1206.2214-failure-detector-early-adhesion
// (the C1 version assertion follows the running version on
// every version bump — the same mechanical update as the
// update-notify harness).
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/failure-detection-harness/failure-detection-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network,
// no Windows: the detector works on synthetic luminance grids
// built in code, the watch is driven with a fake adapter /
// fake reporter / fake pause, and the JPEG decode step is
// injected (never called here — System.Drawing is Windows-only
// at runtime on the shop PC).
//
// What is pinned here:
//   A. the pure detector (FailureDetector): a good print never
//      alerts; spaghetti / detached / layer_shift /
//      air_printing each DO alert with the right type; a
//      single anomalous frame does NOT alert; the first
//      frame (no baseline yet) never alerts; there is NO
//      progress gate — an early adhesion failure at progress
//      0 (the Dec 6 6-hangers TRUE positive: the print came
//      off at line 3 and went spaghetti) must alert, and
//      arming — not a progress number — is what keeps the
//      moving head from alerting (head-only frames at
//      progress 0 re-baseline instead of alerting); a
//      baseline is only trusted once a later frame shows it
//      still there (arming) — a silhouette that vanishes
//      immediately re-baselines instead of alerting detached;
//   B. the watch (FailureWatch): an ignored job produces NO
//      detection and NO report; auto-pause OFF produces NO
//      pause call and reports auto_paused=false; auto-pause
//      ON pauses exactly once and reports auto_paused=true;
//      the same type is not re-reported within 10 minutes
//      but is after; a different type still reports; a
//      refused report retries on the next confirming frames;
//   C. the wire: version string, the two new FarmJob
//      properties (failure_ignored,
//      failure_detection_auto_pause), the
//      ReportFailureDetectionAsync method, the Worker's
//      print-watch path, the FarmPoller active-print
//      accessor, and the pause switch failing closed on an
//      unknown adapter type.

using System.Net;
using System.Reflection;
using C3DBridge;
using C3DBridge.Printers;

internal static class FailureDetectionHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine($"  PASS {name}");
        }
        else
        {
            _fail++;
            Failures.Add(name);
            Console.WriteLine($"  FAIL {name} {detail}");
        }
    }

    private static void Section(string title) => Console.WriteLine($"\n## {title}");

    // --- synthetic 64x48 luminance frames: bed 40, print 200 ---
    private const int W = 64;
    private const int H = 48;

    private static byte[] Blank()
    {
        var f = new byte[W * H];
        Array.Fill(f, (byte)40);
        return f;
    }

    private static void Rect(byte[] f, int x0, int y0, int x1, int y1)
    {
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                f[y * W + x] = 200;
    }

    // Baseline: a solid print, 21x11 at (22,20)-(42,30).
    private static byte[] BaselineFrame()
    {
        var f = Blank();
        Rect(f, 22, 20, 42, 30);
        return f;
    }

    // A good growing print: slightly larger each frame.
    private static byte[] GoodFrame(int step)
    {
        var f = Blank();
        Rect(f, 22, 20, 42 + step, 30 + step);
        return f;
    }

    // Spaghetti: the print plus 20 thin 1px lines scattered
    // outside the print's neighbourhood (alternating left /
    // right so the centroid barely moves).
    private static byte[] SpaghettiFrame()
    {
        var f = BaselineFrame();
        for (var i = 0; i < 20; i++)
        {
            var y = 4 + i * 2;
            var x0 = i % 2 == 0 ? 2 : 52;
            for (var x = x0; x < x0 + 8; x++)
                f[y * W + x] = 200;
        }
        return f;
    }

    // Detached: the print slid to the right edge, no overlap
    // with the baseline silhouette.
    private static byte[] DetachedFrame()
    {
        var f = Blank();
        Rect(f, 44, 20, 63, 30);
        return f;
    }

    // The Dec 6 6-hangers false positive, modelled: the print
    // head (a 21x7 blob at the top of the frame), no print on
    // the bed yet — then the head moved to the other side.
    // Under the old logic the first frame baselined the head
    // and the move read as "detached".
    private static byte[] HeadFrame()
    {
        var f = Blank();
        Rect(f, 10, 4, 30, 10);
        return f;
    }

    private static byte[] HeadMovedFrame()
    {
        var f = Blank();
        Rect(f, 34, 4, 54, 10);
        return f;
    }

    // Layer shift: the same print shifted 6px right (overlap
    // 0.71, centroid moved 6).
    private static byte[] ShiftedFrame()
    {
        var f = Blank();
        Rect(f, 28, 20, 48, 30);
        return f;
    }

    private static LuminanceFrame Lum(byte[] f) => new(f, W, H);

    // --- fake adapter: only Name/Type/Ip/SnapshotSource matter
    // to the watch; PausePrintAsync records pause calls. ---
    private sealed class FakeAdapter : IPrinterAdapter
    {
        public int PauseCalls;
        public string Name => "P2S";
        public string Type => "bambu";
        public string Ip => "10.0.0.10";
        public string? LiveIp => null;
        public string SerialKey => "FAKE";
        public DateTime LastLiveReportUtc => DateTime.MinValue;
        public string? LastSnapshotError => null;
        public bool HasKnownSnapshotUrl => true;
        public string SnapshotSource => "owner_snapshot_url";
        public string FeedType => "none";
        public string? FeedUrl => null;
        public Task<PrinterStatus> GetStatusAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Ok, string Reason)> UploadFileAsync(string localPath, string fileName, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Ok, string Reason)> StartPrintAsync(string fileName, string jobKey, CancellationToken ct, string? localPath = null, int? trayIndex = null, int?[]? trayMap = null) => throw new NotImplementedException();
        public Task<(bool Ok, string Reason)> WakeLightAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Ok, string Reason)> JogBedAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Ok, string Reason)> ClearLatchedErrorAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]?> TryGetSnapshotAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<string?> TryAutoDiscoverSnapshotUrlAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<string?> TryAutoDiscoverFeedAsync(CancellationToken ct) => throw new NotImplementedException();

        public Task<(bool Ok, string Reason)> PausePrintAsync(CancellationToken ct)
        {
            PauseCalls++;
            return Task.FromResult((true, ""));
        }
    }

    private static readonly DateTimeOffset BaseNow = new(2026, 12, 6, 13, 0, 0, TimeSpan.Zero);

    private static FarmJob Job(string id, bool ignored = false, bool autoPause = false) => new()
    {
        JobId = id,
        Printer = "P2S",
        PrinterIp = "10.0.0.10",
        PrinterType = "bambu",
        FailureIgnored = ignored,
        FailureDetectionAutoPause = autoPause,
    };

    // Decode markers the watch tests feed as "jpeg" bytes:
    // 0 baseline, 1 good growth, 2 spaghetti, 3 detached,
    // 4 shifted, 5 identical-to-baseline (air-printing),
    // 6 head-only (no print yet), 7 head moved,
    // 8 blank (empty bed — the print came off).
    private static LuminanceFrame? DecodeMarker(byte[] jpeg) => jpeg[0] switch
    {
        0 => Lum(BaselineFrame()),
        1 => Lum(GoodFrame(1)),
        2 => Lum(SpaghettiFrame()),
        3 => Lum(DetachedFrame()),
        4 => Lum(ShiftedFrame()),
        5 => Lum(BaselineFrame()),
        6 => Lum(HeadFrame()),
        7 => Lum(HeadMovedFrame()),
        8 => Lum(Blank()),
        _ => null,
    };

    private static async Task<int> Main()
    {
        // ---- A. Detector ----
        Section("A. Detector (pure, synthetic frames)");

        var dGood = new FailureDetector();
        Check("A1 good print: baseline sets, no alert", dGood.AnalyzeFrame(Lum(BaselineFrame()), 10) is null);
        Check("A2 good print: growth frame, no alert", dGood.AnalyzeFrame(Lum(GoodFrame(1)), 12) is null);
        Check("A3 good print: further growth, no alert", dGood.AnalyzeFrame(Lum(GoodFrame(2)), 14) is null);

        var dSpag = new FailureDetector();
        dSpag.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A4 spaghetti: first bad frame does NOT alert (needs two)",
            dSpag.AnalyzeFrame(Lum(SpaghettiFrame()), 12) is null);
        var spag = dSpag.AnalyzeFrame(Lum(SpaghettiFrame()), 14);
        Check("A5 spaghetti: second bad frame alerts as spaghetti",
            spag?.FailureType == "spaghetti", spag?.FailureType ?? "null");
        Check("A6 spaghetti: confidence in range 55-100",
            spag is not null && spag.Confidence >= 55 && spag.Confidence <= 100, spag?.Confidence.ToString() ?? "null");

        // Detached needs an ARMED baseline: the baseline frame
        // alone is not trusted (it may be the moving head).
        // A good frame first proves the print is on the bed;
        // only then does a move count as detached.
        var dDet = new FailureDetector();
        dDet.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A7 detached: good frame arms the baseline, no alert",
            dDet.AnalyzeFrame(Lum(GoodFrame(1)), 12) is null);
        Check("A7b detached: first moved frame after arming does NOT alert",
            dDet.AnalyzeFrame(Lum(DetachedFrame()), 14) is null);
        var det = dDet.AnalyzeFrame(Lum(DetachedFrame()), 16);
        Check("A8 detached: second moved frame alerts as detached",
            det?.FailureType == "detached", det?.FailureType ?? "null");

        var dShift = new FailureDetector();
        dShift.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A9 layer_shift: first shifted frame does NOT alert",
            dShift.AnalyzeFrame(Lum(ShiftedFrame()), 12) is null);
        var shift = dShift.AnalyzeFrame(Lum(ShiftedFrame()), 14);
        Check("A10 layer_shift: second shifted frame alerts as layer_shift",
            shift?.FailureType == "layer_shift", shift?.FailureType ?? "null");

        var dAir = new FailureDetector();
        dAir.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A11 air_printing: unchanged frame at +15 progress does NOT alert alone",
            dAir.AnalyzeFrame(Lum(BaselineFrame()), 25) is null);
        var air = dAir.AnalyzeFrame(Lum(BaselineFrame()), 40);
        Check("A12 air_printing: second unchanged frame at +30 alerts as air_printing",
            air?.FailureType == "air_printing", air?.FailureType ?? "null");

        var dSingle = new FailureDetector();
        dSingle.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A13 single bad frame: spaghetti frame, no alert",
            dSingle.AnalyzeFrame(Lum(SpaghettiFrame()), 12) is null);
        Check("A14 single bad frame: good frame after it, still no alert",
            dSingle.AnalyzeFrame(Lum(GoodFrame(1)), 14) is null);

        var dNoBase = new FailureDetector();
        Check("A15 no baseline: first frame is spaghetti-looking but never alerts",
            dNoBase.AnalyzeFrame(Lum(SpaghettiFrame()), 10) is null);
        Check("A16 detector implements the IFailureDetector seam (model swappable later)",
            dNoBase is IFailureDetector);

        // A17: the Dec 6 6-hangers false positive, replayed.
        // Head-only frames at progress 0 (line 3, nothing on
        // the bed yet): the old logic baselined the head and
        // alerted "detached" on the second moved frame. Now
        // every sub-2% frame is ignored — no baseline, no
        // alert, ever.
        var dEarly = new FailureDetector();
        Check("A17 early print: head frame at progress 0, no alert",
            dEarly.AnalyzeFrame(Lum(HeadFrame()), 0) is null);
        Check("A17b early print: head moved at progress 0, no alert",
            dEarly.AnalyzeFrame(Lum(HeadMovedFrame()), 0) is null);
        Check("A17c early print: head still away at progress 0, STILL no alert (was the false positive)",
            dEarly.AnalyzeFrame(Lum(HeadMovedFrame()), 0) is null);

        // A18: a baseline that vanishes immediately was never
        // the print — it re-baselines instead of alerting.
        // (Baseline at 10, print "slides away" at 12 before
        // any frame confirmed it present: no alert, and the
        // slid print becomes the new baseline, which the next
        // frame then confirms — still no alert.)
        var dTransient = new FailureDetector();
        dTransient.AnalyzeFrame(Lum(BaselineFrame()), 10);
        Check("A18 transient baseline: vanished silhouette re-baselines, no alert",
            dTransient.AnalyzeFrame(Lum(DetachedFrame()), 12) is null);
        Check("A18b transient baseline: confirming frame on the new baseline, still no alert",
            dTransient.AnalyzeFrame(Lum(DetachedFrame()), 14) is null);

        // A19: low-progress frames are handled by arming, not
        // by a gate (the 2% gate was removed: it blinded the
        // detector to first-layer adhesion failures, the Dec
        // 6 6-hangers true positive). A full print at progress
        // 1 sets the baseline; the moved frames after it
        // follow the arming rule (re-baseline, then confirm,
        // no alert). The progress advance is kept small on
        // purpose: the air-printing rule (A11/A12) would
        // rightly fire on a silhouette that never changes
        // while progress advances 10+ points, and that is
        // not what this sequence tests.
        var dGate = new FailureDetector();
        Check("A19 low progress: full print at progress 1 sets the baseline, no alert",
            dGate.AnalyzeFrame(Lum(BaselineFrame()), 1) is null);
        Check("A19b low progress: moved frame at progress 1 re-baselines, no alert",
            dGate.AnalyzeFrame(Lum(DetachedFrame()), 1) is null);
        Check("A19c low progress: frame at progress 2 arms the re-baseline, no alert",
            dGate.AnalyzeFrame(Lum(DetachedFrame()), 2) is null);
        Check("A19d low progress: identical frame on the armed baseline, no alert",
            dGate.AnalyzeFrame(Lum(DetachedFrame()), 3) is null);
        Check("A19e low progress: further identical frame, still no alert",
            dGate.AnalyzeFrame(Lum(DetachedFrame()), 4) is null);

        // A20: the Dec 6 6-hangers TRUE positive, replayed —
        // an early adhesion failure at progress 0. The print
        // IS on the bed (baseline), a later frame confirms it
        // still there (arming), then it comes off (the bed is
        // empty) and two consecutive gone frames must alert
        // "detached". Under the 2% progress gate this never
        // alerted: every sub-2% frame was ignored, so a part
        // that detaches at line 3 was never observed on the
        // bed at all. Without the gate, arming (not progress)
        // is what separates this from the head-only false
        // positive: the head never stays put long enough to
        // arm, the print does.
        var dEarlyAdh = new FailureDetector();
        dEarlyAdh.AnalyzeFrame(Lum(BaselineFrame()), 0);
        Check("A20 early adhesion: good frame at progress 0 arms the baseline, no alert",
            dEarlyAdh.AnalyzeFrame(Lum(GoodFrame(1)), 0) is null);
        Check("A20b early adhesion: first gone frame at progress 0 does NOT alert (needs two)",
            dEarlyAdh.AnalyzeFrame(Lum(Blank()), 0) is null);
        var earlyAdh = dEarlyAdh.AnalyzeFrame(Lum(Blank()), 0);
        Check("A20c early adhesion: second gone frame at progress 0 alerts as detached",
            earlyAdh?.FailureType == "detached", earlyAdh?.FailureType ?? "null");

        // ---- B. Watch ----
        Section("B. Watch (fake adapter / reporter / pause)");

        // B1: ignored job — nothing at all.
        var reportsB1 = new List<FailureDetectionEvent>();
        var adapterB1 = new FakeAdapter();
        var watchB1 = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsB1.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var ignoredJob = Job("job-ignored", ignored: true);
        Check("B1 ignored job: baseline frame, no report",
            await watchB1.ProcessAsync(ignoredJob, adapterB1, new byte[] { 0 }, 10, BaseNow, CancellationToken.None) is null);
        Check("B2 ignored job: spaghetti frames, still no report",
            await watchB1.ProcessAsync(ignoredJob, adapterB1, new byte[] { 2 }, 12, BaseNow, CancellationToken.None) is null
            && await watchB1.ProcessAsync(ignoredJob, adapterB1, new byte[] { 2 }, 14, BaseNow, CancellationToken.None) is null
            && reportsB1.Count == 0 && adapterB1.PauseCalls == 0);

        // B3-B4: auto-pause OFF — reports, never pauses.
        var reportsOff = new List<FailureDetectionEvent>();
        var adapterOff = new FakeAdapter();
        var watchOff = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsOff.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobOff = Job("job-off", autoPause: false);
        await watchOff.ProcessAsync(jobOff, adapterOff, new byte[] { 0 }, 10, BaseNow, CancellationToken.None);
        await watchOff.ProcessAsync(jobOff, adapterOff, new byte[] { 2 }, 12, BaseNow, CancellationToken.None);
        var evtOff = await watchOff.ProcessAsync(jobOff, adapterOff, new byte[] { 2 }, 14, BaseNow, CancellationToken.None);
        Check("B3 auto-pause OFF: confirmed spaghetti reports once",
            evtOff is not null && reportsOff.Count == 1, $"reports={reportsOff.Count}");
        Check("B4 auto-pause OFF: NO pause call, auto_paused=false",
            adapterOff.PauseCalls == 0 && evtOff is not null && !evtOff.AutoPaused);
        Check("B5 auto-pause OFF: event carries job, type, confidence, progress, snapshot",
            evtOff is not null && evtOff.JobId == "job-off" && evtOff.FailureType == "spaghetti"
            && evtOff.Confidence is >= 0 and <= 100 && evtOff.ProgressPercent == 14
            && evtOff.SnapshotBase64.Length > 0 && evtOff.SnapshotSource == "owner_snapshot_url"
            && evtOff.PrinterName == "P2S" && evtOff.PrinterIp == "10.0.0.10" && evtOff.PrinterType == "bambu");

        // B6-B8: auto-pause ON — pauses exactly once, reports auto_paused=true.
        var reportsOn = new List<FailureDetectionEvent>();
        var adapterOn = new FakeAdapter();
        var watchOn = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsOn.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobOn = Job("job-on", autoPause: true);
        await watchOn.ProcessAsync(jobOn, adapterOn, new byte[] { 0 }, 10, BaseNow, CancellationToken.None);
        await watchOn.ProcessAsync(jobOn, adapterOn, new byte[] { 2 }, 12, BaseNow, CancellationToken.None);
        var evtOn = await watchOn.ProcessAsync(jobOn, adapterOn, new byte[] { 2 }, 14, BaseNow, CancellationToken.None);
        Check("B6 auto-pause ON: confirmed spaghetti reports once",
            evtOn is not null && reportsOn.Count == 1, $"reports={reportsOn.Count}");
        Check("B7 auto-pause ON: pauses exactly once, auto_paused=true",
            adapterOn.PauseCalls == 1 && evtOn is not null && evtOn.AutoPaused,
            $"pauseCalls={adapterOn.PauseCalls}");
        // Same failure again 11 minutes later: re-reports, does NOT pause again.
        await watchOn.ProcessAsync(jobOn, adapterOn, new byte[] { 2 }, 16, BaseNow.AddMinutes(11), CancellationToken.None);
        var evtOn2 = await watchOn.ProcessAsync(jobOn, adapterOn, new byte[] { 2 }, 18, BaseNow.AddMinutes(11), CancellationToken.None);
        Check("B8 auto-pause ON: repeat after 10 min re-reports but never pauses twice",
            evtOn2 is not null && reportsOn.Count == 2 && adapterOn.PauseCalls == 1,
            $"reports={reportsOn.Count} pauseCalls={adapterOn.PauseCalls}");

        // B9: dedupe — same type within 10 minutes is not re-reported.
        var reportsDedupe = new List<FailureDetectionEvent>();
        var adapterDedupe = new FakeAdapter();
        var watchDedupe = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsDedupe.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobDedupe = Job("job-dedupe");
        await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 0 }, 10, BaseNow, CancellationToken.None);
        await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 2 }, 12, BaseNow, CancellationToken.None);
        await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 2 }, 14, BaseNow, CancellationToken.None);
        await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 2 }, 16, BaseNow.AddMinutes(2), CancellationToken.None);
        var deduped = await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 2 }, 18, BaseNow.AddMinutes(2), CancellationToken.None);
        Check("B9 dedupe: same type within 10 min is NOT re-reported",
            deduped is null && reportsDedupe.Count == 1, $"reports={reportsDedupe.Count}");

        // B10: a different type still reports while spaghetti is deduped.
        await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 3 }, 20, BaseNow.AddMinutes(3), CancellationToken.None);
        var evtDet = await watchDedupe.ProcessAsync(jobDedupe, adapterDedupe, new byte[] { 3 }, 22, BaseNow.AddMinutes(3), CancellationToken.None);
        Check("B10 different type: detached still reports while spaghetti is deduped",
            evtDet is not null && evtDet.FailureType == "detached" && reportsDedupe.Count == 2,
            $"reports={reportsDedupe.Count} type={evtDet?.FailureType}");

        // B11: a refused report is NOT recorded — the next confirming frames retry it.
        var reportsRetry = new List<FailureDetectionEvent>();
        var failFirst = true;
        var adapterRetry = new FakeAdapter();
        var watchRetry = new FailureWatch(DecodeMarker,
            (evt, _) =>
            {
                if (failFirst) { failFirst = false; return Task.FromResult((false, HttpStatusCode.InternalServerError)); }
                reportsRetry.Add(evt);
                return Task.FromResult((true, HttpStatusCode.OK));
            },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobRetry = Job("job-retry");
        await watchRetry.ProcessAsync(jobRetry, adapterRetry, new byte[] { 0 }, 10, BaseNow, CancellationToken.None);
        await watchRetry.ProcessAsync(jobRetry, adapterRetry, new byte[] { 2 }, 12, BaseNow, CancellationToken.None);
        var refused = await watchRetry.ProcessAsync(jobRetry, adapterRetry, new byte[] { 2 }, 14, BaseNow, CancellationToken.None);
        Check("B11 refused report: returns null, records nothing",
            refused is null && reportsRetry.Count == 0);
        await watchRetry.ProcessAsync(jobRetry, adapterRetry, new byte[] { 2 }, 16, BaseNow.AddMinutes(1), CancellationToken.None);
        var retried = await watchRetry.ProcessAsync(jobRetry, adapterRetry, new byte[] { 2 }, 18, BaseNow.AddMinutes(1), CancellationToken.None);
        Check("B12 refused report: next confirming frames retry and report",
            retried is not null && reportsRetry.Count == 1, $"reports={reportsRetry.Count}");

        // B13: the pause switch fails closed on an unknown adapter type.
        var (pauseOk, _) = await FailureWatch.PauseAdapterAsync(new FakeAdapter(), CancellationToken.None);
        Check("B13 pause switch: unknown adapter type fails closed (no pause, no throw)",
            !pauseOk);

        // B14: undecodable frame is skipped, never evidence.
        var reportsBad = new List<FailureDetectionEvent>();
        var watchBad = new FailureWatch(_ => null,
            (evt, _) => { reportsBad.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        Check("B14 undecodable frame: no report, no crash",
            await watchBad.ProcessAsync(Job("job-bad"), new FakeAdapter(), new byte[] { 9 }, 10, BaseNow, CancellationToken.None) is null
            && reportsBad.Count == 0);

        // B15/B16: the Dec 6 6-hangers false positive, end to
        // end through the watch — head-only frames must never
        // produce a report, at progress 0 (the actual alert)
        // or at progress 10+ (the re-baseline path).
        var reportsEarly = new List<FailureDetectionEvent>();
        var watchEarly = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsEarly.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobEarly = Job("job-early");
        var e1 = await watchEarly.ProcessAsync(jobEarly, new FakeAdapter(), new byte[] { 6 }, 0, BaseNow, CancellationToken.None);
        var e2 = await watchEarly.ProcessAsync(jobEarly, new FakeAdapter(), new byte[] { 7 }, 0, BaseNow, CancellationToken.None);
        var e3 = await watchEarly.ProcessAsync(jobEarly, new FakeAdapter(), new byte[] { 7 }, 0, BaseNow, CancellationToken.None);
        Check("B15 early print through the watch: head frames at progress 0, no report",
            e1 is null && e2 is null && e3 is null && reportsEarly.Count == 0,
            $"reports={reportsEarly.Count}");
        var reportsHead = new List<FailureDetectionEvent>();
        var watchHead = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsHead.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobHead = Job("job-head");
        var h1 = await watchHead.ProcessAsync(jobHead, new FakeAdapter(), new byte[] { 6 }, 10, BaseNow, CancellationToken.None);
        var h2 = await watchHead.ProcessAsync(jobHead, new FakeAdapter(), new byte[] { 7 }, 12, BaseNow, CancellationToken.None);
        var h3 = await watchHead.ProcessAsync(jobHead, new FakeAdapter(), new byte[] { 7 }, 14, BaseNow, CancellationToken.None);
        Check("B16 head-only frames at progress 10+: transient baseline re-baselines, no report",
            h1 is null && h2 is null && h3 is null && reportsHead.Count == 0,
            $"reports={reportsHead.Count}");

        // B17: the Dec 6 6-hangers true positive end to end
        // through the watch — a print on the bed at progress
        // 0 that comes off must report detached. The 2% gate
        // suppressed this: the watch never saw a frame below
        // 2%, so the failure was invisible to it.
        var reportsAdh = new List<FailureDetectionEvent>();
        var watchAdh = new FailureWatch(DecodeMarker,
            (evt, _) => { reportsAdh.Add(evt); return Task.FromResult((true, HttpStatusCode.OK)); },
            (a, ct) => ((FakeAdapter)a).PausePrintAsync(ct));
        var jobAdh = Job("job-adh");
        await watchAdh.ProcessAsync(jobAdh, new FakeAdapter(), new byte[] { 0 }, 0, BaseNow, CancellationToken.None);
        await watchAdh.ProcessAsync(jobAdh, new FakeAdapter(), new byte[] { 1 }, 0, BaseNow, CancellationToken.None);
        await watchAdh.ProcessAsync(jobAdh, new FakeAdapter(), new byte[] { 8 }, 0, BaseNow, CancellationToken.None);
        var evtAdh = await watchAdh.ProcessAsync(jobAdh, new FakeAdapter(), new byte[] { 8 }, 0, BaseNow, CancellationToken.None);
        Check("B17 early adhesion through the watch: print on bed then gone at progress 0, reports detached",
            evtAdh is not null && evtAdh.FailureType == "detached" && reportsAdh.Count == 1,
            $"reports={reportsAdh.Count} type={evtAdh?.FailureType}");

        // ---- C. Wire ----
        Section("C. Wire (version, model, methods)");

        Check("C1 version is 2026.1206.2214-failure-detector-early-adhesion",
            Program.Version == "2026.1206.2214-failure-detector-early-adhesion", Program.Version);

        string? JsonProp(string propName)
        {
            var prop = typeof(FarmJob).GetProperty(propName);
            return prop?.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name;
        }
        Check("C2 FarmJob.failure_ignored is a named property (contract checker reads it)",
            JsonProp("FailureIgnored") == "failure_ignored", JsonProp("FailureIgnored") ?? "missing");
        Check("C3 FarmJob.failure_detection_auto_pause is a named property",
            JsonProp("FailureDetectionAutoPause") == "failure_detection_auto_pause", JsonProp("FailureDetectionAutoPause") ?? "missing");
        Check("C4 FarmJob defaults: missing fields read false (never pauses, detection on)",
            new FarmJob().FailureIgnored == false && new FarmJob().FailureDetectionAutoPause == false);

        var reportMethod = typeof(DashboardClient).GetMethod("ReportFailureDetectionAsync");
        Check("C5 DashboardClient.ReportFailureDetectionAsync exists",
            reportMethod is not null);
        Check("C6 ReportFailureDetectionAsync takes the 11 contract fields + ct",
            reportMethod is not null && reportMethod.GetParameters().Length == 12,
            reportMethod is null ? "missing" : reportMethod.GetParameters().Length.ToString());

        var watchMethod = typeof(Worker).GetMethod("CapturePrintSnapshotsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Check("C7 Worker.CapturePrintSnapshotsAsync exists (print-watch path, bed path untouched)",
            watchMethod is not null);
        var bedMethod = typeof(Worker).GetMethod("CaptureBedSnapshotsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Check("C8 Worker.CaptureBedSnapshotsAsync still exists (idle-only bed path kept)",
            bedMethod is not null);
        var activeMethod = typeof(FarmPoller).GetMethod("ActivePrintingJobs");
        Check("C9 FarmPoller.ActivePrintingJobs exists (live active-print tracking)",
            activeMethod is not null);

        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures: " + string.Join(", ", Failures));
            return 1;
        }
        return 0;
    }
}
