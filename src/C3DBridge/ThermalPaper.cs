// C3D Print Bridge — shared 4x6 paper-size matching
// (LOCAL PRINTER DETECTION, 2026.1115.2147, contract §Q.6).
//
// The print gate (ThermalPrintPoller) and the printer report
// (MachineInfo.LocalPrinters) must agree on what counts as
// 4x6 — "offers 4x6" has to mean exactly "can take a job".
// The rule lives here once, moved verbatim from
// ThermalPrintPoller (2026.1115.2146): exact 400x600 first;
// a size within 2% of 400x600 on each dimension second
// (the official FlashLabel driver reports its real
// 100x150mm size as 394x591); name fallback third
// ("4 x 6", "4x6", "100 x 150mm", "100mm x 150mm" —
// "mm" stripped during normalization so "100mmx150mm"
// matches "100x150"). Still 4x6 ONLY — the tolerance and
// the name strip only widen what counts as 4x6 to the
// driver's real metric size; no other size is ever
// accepted, and a missing 4x6 size still fails the job
// honestly.

using System.Drawing.Printing;

namespace C3DBridge;

internal static class ThermalPaper
{
    // 4x6 inches, in the hundredths-of-an-inch units
    // PaperSize.Width/Height use.
    public const int WidthHundredths = 400;
    public const int HeightHundredths = 600;

    /// <summary>Find the printer's 4x6 paper size. Exact
    /// dimensions first (400x600 hundredths of an inch);
    /// near-exact second — a size within 2% of 400x600 on
    /// each dimension, because the official FlashLabel
    /// driver reports its real 100x150mm size as 394x591
    /// (100mm at 203 dpi rounds to 3.94 in, 150mm to
    /// 5.91 in); name fallback third — drivers name it
    /// variously ("4 x 6", "4x6", "100 x 150mm",
    /// "4\" x 6\""), and "mm" is stripped before matching
    /// so "100mmx150mm" matches "100x150". A size that is
    /// neither 4x6 by size nor by name is not a 4x6 size:
    /// returning null fails the job honestly instead of
    /// printing on the wrong paper.</summary>
    public static PaperSize? Find4x6PaperSize(PrinterSettings settings)
    {
        foreach (PaperSize size in settings.PaperSizes)
        {
            if (size.Width == WidthHundredths && size.Height == HeightHundredths)
                return size;
        }
        foreach (PaperSize size in settings.PaperSizes)
        {
            if (IsWithinPercent(size.Width, WidthHundredths, 2)
                && IsWithinPercent(size.Height, HeightHundredths, 2))
                return size;
        }
        foreach (PaperSize size in settings.PaperSizes)
        {
            if (NormalizePaperName(size.PaperName).Contains("4x6") || NormalizePaperName(size.PaperName).Contains("100x150"))
                return size;
        }
        return null;
    }

    /// <summary>Normalize a driver paper-size name for
    /// matching: lowercase, no spaces/quotes, and "mm"
    /// stripped, so "100mm x 150mm" becomes "100x150"
    /// and "4 x 6" becomes "4x6". Lowercasing first so
    /// an all-caps "100MM X 150MM" matches too.</summary>
    public static string NormalizePaperName(string? name)
        => (name ?? "").ToLowerInvariant().Replace(" ", "").Replace("\"", "").Replace("'", "").Replace("mm", "");

    /// <summary>True when value is within percent% of target
    /// (integer math, no rounding surprises: 394 is within
    /// 2% of 400, 591 within 2% of 600).</summary>
    public static bool IsWithinPercent(int value, int target, int percent)
        => Math.Abs(value - target) * 100 <= target * percent;
}
