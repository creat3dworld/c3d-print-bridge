// C3D Print Bridge — AI failure detection (2026.1206.1807-failure-detection,
// Marlena Dec 6, 2026: alerts only to start; auto-pause built but OFF).
//
// Our own implementation from scratch — NEVER Watchtower code (Watchtower
// is clean-room study only, installed on 3d1PC). Detection runs LOCALLY
// on the shop PC from snapshots taken DURING the print; no cloud service,
// no model weights, no NuGet ML packages.
//
// The analysis is classical computer vision on a downscaled luminance
// grid (64x48): the print is segmented against the bed background
// (border median), and each frame is scored against a baseline frame
// taken early in the print:
//   spaghetti     thin structures / high edge density outside the
//                 baseline silhouette (loose filament tangling)
//   detached      the baseline silhouette is largely absent or moved
//                 (the print came off the bed)
//   layer_shift   the silhouette's centroid moved sideways while its
//                 mass stayed about the same
//   air_printing  the silhouette is unchanged while the printer's
//                 reported progress advanced (nothing extruding)
//
// Rules that keep a good print silent:
//   * No baseline = no alert, ever. The first frame for a print only
//     becomes the baseline; it can never itself alert.
//   * There is NO progress gate: a part that detaches in
//     the first layer fails at progress ~0 (the U1
//     6-hangers job, Dec 6, 2026 — the 21:51 alert at
//     progress 0 was a TRUE positive, the print really had
//     come off the bed and gone spaghetti, caught sooner
//     than the eye could see). A progress threshold would
//     blind the detector for the whole first-layer
//     adhesion window, which is where adhesion failures
//     happen. What separates a real early detachment from
//     the moving head is the arming rule below, not
//     progress: the head never stays put long enough to
//     arm (frames arrive at most every 2 minutes and the
//     head moves continuously while printing), while a
//     print on the bed persists across frames and arms.
//     Absent-from-start must never alert — and arming is
//     what enforces that, not a progress number.
//   * A baseline is only TRUSTED once a later frame shows the
//     same silhouette substantially still there (overlap >=
//     half): the print was observed on the bed first. Until
//     then the baseline may be the moving head, and a
//     disappearance is a re-baseline, never a detached
//     candidate. Detached / air-printing can only fire on an
//     armed (observed) baseline. This — not a progress
//     threshold — is what keeps the moving head from
//     alerting: the head never stays put across two frames
//     (frames arrive at most every 2 minutes, the head moves
//     continuously while printing), so a head baseline never
//     arms. Residual: a head parked 4+ minutes mid-print can
//     still arm and then read as detached when it moves away
//     (a trained local model behind the IFailureDetector seam
//     is the real fix for that case).
//   * A detection counts ONLY when TWO consecutive frames confirm the
//     same failure type. A single bad frame (or the print head passing
//     through) never alerts.
//   * The detector is pure: no network, no printer, no dashboard, no
//     clock except what the caller passes in. It works on a decoded
//     luminance grid, so a trained local model can replace this
//     classical analysis later behind the same IFailureDetector
//     interface — the caller (FailureWatch) never sees the difference.
//
// CONTRACT.md §U: failure_type values are spaghetti | detached | nozzle_blob |
// layer_shift | air_printing; confidence is an integer 0-100.

namespace C3DBridge;

/// <summary>One downscaled camera frame as a luminance grid
/// (row-major, 0 = black, 255 = white). Built by
/// FailureFrame.FromJpeg for live frames, or directly in code
/// for tests.</summary>
public sealed record LuminanceFrame(byte[] Luminance, int Width, int Height);

/// <summary>One confirmed failure detection: the type, a
/// confidence 0-100, and the progress percent the confirming
/// frame was taken at.</summary>
public sealed record FailureDetection(string FailureType, int Confidence, int ProgressPercent);

/// <summary>The detector seam: a trained local model can be
/// plugged in later behind this interface without touching
/// FailureWatch or the Worker. One instance watches ONE print
/// (it holds that print's baseline); a new print gets a new
/// instance.</summary>
public interface IFailureDetector
{
    /// <summary>Score one frame. Returns a detection only when
    /// this frame confirms the same failure type as the
    /// previous frame; otherwise null (including the very
    /// first frame, which only sets the baseline).</summary>
    FailureDetection? AnalyzeFrame(LuminanceFrame frame, int progressPercent);

    /// <summary>Drop the baseline and any pending confirmation
    /// (a new print on the same instance).</summary>
    void Reset();
}

/// <summary>Classical-CV failure detector (see the file header).
/// Pure: the only inputs are the frame and the progress the
/// caller passes in.</summary>
public sealed class FailureDetector : IFailureDetector
{
    public const int GridWidth = 64;
    public const int GridHeight = 48;

    // A foreground pixel differs from the bed background (the
    // frame border's median luminance) by more than this.
    private const int ForegroundDiff = 30;
    // Luminance difference from the baseline frame that counts
    // as "this pixel changed" (air-printing growth check).
    private const int ChangedDiff = 28;
    // The baseline silhouette must cover at least this many grid
    // pixels before any failure type is judged — a print that has
    // barely started is too small to score, so it never alerts.
    private const int MinBaselineMass = 20;
    // Detached: less than half of the baseline silhouette is
    // still foreground.
    private const double DetachedOverlapMax = 0.5;
    // Layer shift: the silhouette centroid moved sideways by at
    // least this many grid pixels (6% of the frame width).
    private const int ShiftMinPixels = 4;
    // Spaghetti: the foreground's edge fraction and the stray
    // fraction (foreground outside the baseline silhouette's
    // dilated bounding box) both above these.
    private const double SpaghettiEdgeMin = 0.50;
    private const double SpaghettiStrayMin = 0.15;
    // Air printing: progress advanced at least this many points
    // since the baseline while the silhouette did not grow.
    private const int AirProgressAdvanceMin = 10;
    // A baseline is only trusted ("armed") once a later frame
    // still shows at least this share of its silhouette: the
    // print was observed on the bed first. Below this the
    // baseline was transient (the head moved) and is discarded.
    private const double ArmOverlapMin = 0.5;

    private byte[]? _baselineLuminance;
    private bool[]? _baselineForeground;
    private int _baselineMass;
    private int _baselineMinX, _baselineMaxX, _baselineMinY, _baselineMaxY;
    private double _baselineCentroidX;
    private int _baselineProgress;
    private bool _armed;
    private string? _pendingType;
    private int _pendingCount;

    public void Reset()
    {
        _baselineLuminance = null;
        _baselineForeground = null;
        _baselineMass = 0;
        _pendingType = null;
        _pendingCount = 0;
        _armed = false;
    }

    public FailureDetection? AnalyzeFrame(LuminanceFrame frame, int progressPercent)
    {
        progressPercent = Math.Clamp(progressPercent, 0, 100);

        var grid = Normalize(frame);
        if (grid is null) return null;

        // No baseline = no alert, ever. The first usable frame
        // only becomes the baseline.
        if (_baselineLuminance is null)
        {
            SetBaseline(grid, progressPercent);
            _armed = false;
            return null;
        }

        var stats = Measure(grid);

        // The baseline is only trusted once a later frame shows
        // it substantially still there — the print was observed
        // on the bed first. If it vanished immediately, it was
        // never the print (the head moved): discard it and
        // re-baseline from this frame instead of counting a
        // detached candidate.
        if (!_armed)
        {
            var overlap = _baselineMass > 0 ? (double)stats.OverlapBaseline / _baselineMass : 0;
            if (overlap < ArmOverlapMin)
            {
                SetBaseline(grid, progressPercent);
                _pendingType = null;
                _pendingCount = 0;
                return null;
            }
            _armed = true;
        }

        var candidate = Classify(stats, progressPercent);
        if (candidate is null)
        {
            _pendingType = null;
            _pendingCount = 0;
            return null;
        }

        // Two consecutive frames must confirm the SAME type.
        if (string.Equals(_pendingType, candidate.FailureType, StringComparison.Ordinal))
        {
            _pendingCount++;
            if (_pendingCount >= 2)
            {
                _pendingType = null;
                _pendingCount = 0;
                return candidate;
            }
            return null;
        }

        _pendingType = candidate.FailureType;
        _pendingCount = 1;
        return null;
    }

    private void SetBaseline(byte[] grid, int progressPercent)
    {
        _baselineLuminance = (byte[])grid.Clone();
        var stats = Measure(grid);
        _baselineForeground = stats.Foreground;
        _baselineMass = stats.Mass;
        _baselineMinX = stats.MinX;
        _baselineMaxX = stats.MaxX;
        _baselineMinY = stats.MinY;
        _baselineMaxY = stats.MaxY;
        _baselineCentroidX = stats.CentroidX;
        _baselineProgress = progressPercent;
    }

    private FailureDetection? Classify(FrameStats s, int progressPercent)
    {
        // Too small a baseline to judge anything — never alert
        // on a print that has barely started.
        if (_baselineMass < MinBaselineMass || _baselineForeground is null)
            return null;

        var massRatio = _baselineMass > 0 ? (double)s.Mass / _baselineMass : 0;
        var overlap = _baselineMass > 0 ? (double)s.OverlapBaseline / _baselineMass : 0;

        // Detached first: the baseline silhouette is largely
        // gone. (A print that slid off still has mass — just
        // not where it was — so mass alone cannot tell this.)
        // Classify only runs on an armed baseline (see
        // AnalyzeFrame): the silhouette was observed present
        // on the bed first, so a disappearance now means the
        // print came off — not the head moving away.
        if (overlap < DetachedOverlapMax)
        {
            var confidence = 55 + (int)Math.Round(40 * (1 - overlap));
            return new FailureDetection("detached", Math.Clamp(confidence, 0, 100), progressPercent);
        }

        // Layer shift: the silhouette moved sideways while its
        // mass stayed about the same.
        var shift = Math.Abs(s.CentroidX - _baselineCentroidX);
        if (shift >= ShiftMinPixels && massRatio >= 0.6 && massRatio <= 1.5 && overlap < 0.95)
        {
            var confidence = 55 + (int)Math.Round(40 * Math.Min(1, shift / 12.0));
            return new FailureDetection("layer_shift", Math.Clamp(confidence, 0, 100), progressPercent);
        }

        // Nozzle blob (2026.1211.1715): dense compact mass
        // ballooning vs baseline, low edge fraction (a lump,
        // not tangled strands), still overlapping the print.
        if (massRatio >= 1.8 && s.EdgeFraction < 0.35 && overlap >= 0.5)
        {
            var confidence = 55 + (int)Math.Round(40 * Math.Min(1, (massRatio - 1.8) / 1.2));
            return new FailureDetection("nozzle_blob", Math.Clamp(confidence, 0, 100), progressPercent);
        }

        // Spaghetti: thin structures — a high share of the
        // foreground is edge, and a real share of it sits
        // outside the baseline silhouette's neighbourhood.
        // A solid growing print has a low edge fraction and
        // its growth stays inside the dilated baseline box.
        if (s.EdgeFraction >= SpaghettiEdgeMin && s.StrayFraction >= SpaghettiStrayMin)
        {
            var confidence = 55 + (int)Math.Round(40 * Math.Min(1, (s.EdgeFraction - SpaghettiEdgeMin) / 0.35));
            return new FailureDetection("spaghetti", Math.Clamp(confidence, 0, 100), progressPercent);
        }

        // Air printing: progress advanced while the frame
        // essentially did not change — the silhouette is the
        // same size and the changed-vs-baseline pixels are
        // only noise. Checked last: a real failure above
        // already explains a still frame.
        var progressAdvance = progressPercent - _baselineProgress;
        if (progressAdvance >= AirProgressAdvanceMin &&
            massRatio >= 0.92 && massRatio <= 1.08 &&
            _baselineMass > 0 && (double)s.ChangedVsBaseline / _baselineMass < 0.05)
        {
            var confidence = 60 + (int)Math.Round(35 * Math.Min(1, (progressAdvance - AirProgressAdvanceMin) / 30.0));
            return new FailureDetection("air_printing", Math.Clamp(confidence, 0, 100), progressPercent);
        }

        return null;
    }

    private sealed record FrameStats(
        bool[] Foreground, int Mass, int MinX, int MaxX, int MinY, int MaxY,
        double CentroidX, double EdgeFraction, double StrayFraction,
        int OverlapBaseline, int ChangedVsBaseline);

    private FrameStats Measure(byte[] grid)
    {
        // Bed background: the median luminance of the frame
        // border (the bed edges). The print is whatever differs
        // from it.
        var border = new List<byte>();
        for (var x = 0; x < GridWidth; x++)
        {
            border.Add(grid[x]);
            border.Add(grid[(GridHeight - 1) * GridWidth + x]);
        }
        for (var y = 1; y < GridHeight - 1; y++)
        {
            border.Add(grid[y * GridWidth]);
            border.Add(grid[y * GridWidth + GridWidth - 1]);
        }
        border.Sort();
        var background = border[border.Count / 2];

        var fg = new bool[GridWidth * GridHeight];
        var mass = 0;
        var minX = GridWidth; var maxX = -1; var minY = GridHeight; var maxY = -1;
        var sumX = 0L;
        for (var y = 0; y < GridHeight; y++)
        {
            for (var x = 0; x < GridWidth; x++)
            {
                var i = y * GridWidth + x;
                if (Math.Abs(grid[i] - background) > ForegroundDiff)
                {
                    fg[i] = true;
                    mass++;
                    sumX += x;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        // Edge fraction: foreground pixels with a background
        // 4-neighbour. Thin tangled filament is almost all
        // edge; a solid print is mostly interior.
        var edge = 0;
        for (var y = 0; y < GridHeight; y++)
        {
            for (var x = 0; x < GridWidth; x++)
            {
                var i = y * GridWidth + x;
                if (!fg[i]) continue;
                var isEdge =
                    x == 0 || !fg[i - 1] ||
                    x == GridWidth - 1 || !fg[i + 1] ||
                    y == 0 || !fg[i - GridWidth] ||
                    y == GridHeight - 1 || !fg[i + GridWidth];
                if (isEdge) edge++;
            }
        }

        var overlap = 0;
        var changed = 0;
        var stray = 0;
        if (_baselineForeground is not null && _baselineLuminance is not null)
        {
            for (var i = 0; i < fg.Length; i++)
            {
                if (fg[i] && _baselineForeground[i]) overlap++;
                if (Math.Abs(grid[i] - _baselineLuminance[i]) > ChangedDiff) changed++;
            }
            // Stray: foreground outside the baseline bounding
            // box dilated by 3 pixels — filament that landed
            // where the print never was.
            const int dilate = 3;
            for (var y = 0; y < GridHeight; y++)
            {
                for (var x = 0; x < GridWidth; x++)
                {
                    if (!fg[y * GridWidth + x]) continue;
                    if (x < _baselineMinX - dilate || x > _baselineMaxX + dilate ||
                        y < _baselineMinY - dilate || y > _baselineMaxY + dilate)
                        stray++;
                }
            }
        }

        return new FrameStats(
            fg, mass, minX, maxX, minY, maxY,
            mass > 0 ? (double)sumX / mass : 0,
            mass > 0 ? (double)edge / mass : 0,
            mass > 0 ? (double)stray / mass : 0,
            overlap, changed);
    }

    /// <summary>Nearest-neighbour downscale of any frame to
    /// the 64x48 analysis grid. Null when the input carries
    /// no pixels at all.</summary>
    private static byte[]? Normalize(LuminanceFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 ||
            frame.Luminance is null || frame.Luminance.Length < frame.Width * frame.Height)
            return null;
        var grid = new byte[GridWidth * GridHeight];
        for (var y = 0; y < GridHeight; y++)
        {
            var srcY = y * frame.Height / GridHeight;
            for (var x = 0; x < GridWidth; x++)
            {
                var srcX = x * frame.Width / GridWidth;
                grid[y * GridWidth + x] = frame.Luminance[srcY * frame.Width + srcX];
            }
        }
        return grid;
    }
}
