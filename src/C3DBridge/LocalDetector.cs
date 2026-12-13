// 2026.1212.2237-obico-bed-failure-ai — Obico-STYLE local
// per-frame detector (concepts only; no Obico code/weights,
// AGPL). NO screenshot/baseline comparison anywhere: each
// frame is classified on its own (bed occupancy + edge/
// texture structure in the bed region). Runs on CPU in
// milliseconds, so a VRAM-full Qwen4 can never stall bed
// rechecks. Detector verdicts: confident clear/object/
// spaghetti/blob stand alone; anything mid-range is
// "uncertain" and falls back to Qwen vision.
namespace C3DBridge;

public sealed record LocalDetection(string Kind, int Confidence, double Occupancy, double EdgeDensity);

public static class LocalDetector
{
    public const string ModelName = "local-detector-v1";
    // Bed region: central area, excluding frame borders/toolhead top.
    public static LocalDetection Classify(LuminanceFrame f)
    {
        if (f is null || f.Luminance.Length != f.Width * f.Height || f.Width < 8 || f.Height < 8)
            return new("uncertain", 0, 0, 0);
        int w = f.Width, h = f.Height;
        int x0 = w / 8, x1 = w - w / 8, y0 = h / 4, y1 = h - h / 16;
        // Background = median of bed-region border rows.
        var border = new List<byte>();
        for (int x = x0; x < x1; x++) { border.Add(f.Luminance[y0 * w + x]); border.Add(f.Luminance[(y1 - 1) * w + x]); }
        border.Sort(); int bg = border[border.Count / 2];
        int total = 0, fg = 0, edges = 0, thin = 0;
        for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++)
        {
            int v = f.Luminance[y * w + x]; total++;
            bool isFg = Math.Abs(v - bg) > 30;
            if (isFg) fg++;
            int gx = Math.Abs(v - f.Luminance[y * w + Math.Min(x + 1, w - 1)]);
            int gy = Math.Abs(v - f.Luminance[Math.Min(y + 1, h - 1) * w + x]);
            if (gx > 40 || gy > 40) { edges++; if (isFg) thin++; }
        }
        double occ = (double)fg / total, edge = (double)edges / total;
        // 2026.1213.0358-bed-object-reconcile: uniform
        // foreground across the whole region is the plate/
        // background itself (lighting/texture vs border
        // median), not a localized object — live false
        // positive occupancy 52.3% object 96% on a confirmed
        // clear bed. Grid-check: fg spread over >=75% of
        // cells at high occupancy with low edge structure
        // is uncertain -> Qwen vision decides, never object.
        if (occ > 0.35 && edge < 0.16)
        {
            int cols = 6, rows = 4, hot = 0, cells = 0;
            for (int r = 0; r < rows; r++) for (int c = 0; c < cols; c++)
            {
                int cx0 = x0 + (x1 - x0) * c / cols, cx1 = x0 + (x1 - x0) * (c + 1) / cols;
                int cy0 = y0 + (y1 - y0) * r / rows, cy1 = y0 + (y1 - y0) * (r + 1) / rows;
                int ct = 0, cf = 0;
                for (int y = cy0; y < cy1; y++) for (int x = cx0; x < cx1; x++)
                { ct++; if (Math.Abs(f.Luminance[y * w + x] - bg) > 30) cf++; }
                if (ct > 0) { cells++; if ((double)cf / ct > 0.35) hot++; }
            }
            if (cells > 0 && (double)hot / cells >= 0.75)
                return new("uncertain", 40, occ, edge);
        }
        // Spaghetti: lots of thin high-edge structure, moderate occupancy.
        if (edge > 0.16 && occ > 0.05 && occ < 0.55)
            return new("spaghetti", Math.Clamp((int)(60 + edge * 160), 60, 95), occ, edge);
        if (occ < 0.015 && edge < 0.03) return new("clear", 92, occ, edge);
        if (occ > 0.07) return new("object", Math.Clamp((int)(70 + occ * 60), 70, 96), occ, edge);
        return new("uncertain", 40, occ, edge);
    }

    public static BedVisualVerdict BedVerdict(LuminanceFrame f)
    {
        var d = Classify(f);
        return d.Kind switch
        {
            "clear" => new("clear", d.Confidence, $"local detector: bed empty (occupancy {d.Occupancy:P1})", ModelName),
            "object" or "spaghetti" => new("object", d.Confidence, $"local detector: {d.Kind} on bed (occupancy {d.Occupancy:P1})", ModelName),
            _ => BedVisualCheck.Uncertain($"local detector uncertain (occupancy {d.Occupancy:P1}, edge {d.EdgeDensity:P1}) — Qwen vision fallback", ModelName),
        };
    }
}

/// <summary>Per-frame failure detector: two consecutive frames
/// agreeing on a failure type confirm. No baseline, no
/// screenshot comparison.</summary>
public sealed class PerFrameFailureDetector : IFailureDetector
{
    private string? _pending;
    public FailureDetection? AnalyzeFrame(LuminanceFrame frame, int progressPercent)
    {
        var d = LocalDetector.Classify(frame);
        string? type = d.Kind == "spaghetti" ? "spaghetti" : null;
        if (type is null) { _pending = null; return null; }
        if (_pending == type) { _pending = null; return new(type, d.Confidence, progressPercent); }
        _pending = type; return null;
    }
    public void Reset() => _pending = null;
}
