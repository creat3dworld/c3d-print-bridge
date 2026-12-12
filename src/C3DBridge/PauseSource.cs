// C3D Print Bridge — pause source + episode gate
// (2026.1212.1639-pause-source).
//
// Dec 12, 2026: the P2S paused 15:47:46 and the X2D
// 16:06:55 with no reason on the dashboard. Audit found
// three holes: (1) failure-detection auto-pause (default
// ON) reported only the failure event, never the paused
// job; (2) a printer-initiated pause seen by the monitor
// was dropped when it was not a runout, HMS unattached;
// (3) the dashboard overwrote the pause reason with
// generic text and stored HMS only on failed reports.
//
// Contract (dashboard owns the names): every paused
// job-report carries pause_source, exactly one of the
// six values below, plus the plain reason and the
// structured hms_full_codes / print_error when the
// printer reports them. One paused report per pause
// episode, whichever path pauses first; the episode
// clears when the print runs again (or ends), so the
// next pause is a new episode and reports again.

namespace C3DBridge;

/// <summary>The contract pause_source enum (CONTRACT.md
/// §C). Dashboard-defined; the bridge sends exactly
/// these values, never a free-form source.</summary>
public static class PauseSource
{
    /// <summary>Operator paused from the dashboard
    /// (pause dispatch executed by the bridge).</summary>
    public const string DashboardControl = "dashboard_control";
    /// <summary>Operator paused from the bridge tray
    /// menu on the shop PC.</summary>
    public const string Tray = "tray";
    /// <summary>Temperature watch breach paused it.</summary>
    public const string TemperatureWatch = "temperature_watch";
    /// <summary>Failure-detection auto-pause paused it.</summary>
    public const string FailureDetection = "failure_detection";
    /// <summary>The printer paused itself (its own
    /// screen, an HMS condition, a filament event the
    /// runout switch did not claim) — the bridge only
    /// observed it in the monitor.</summary>
    public const string PrinterInitiated = "printer_initiated";
    /// <summary>Filament ran out and no matching tray
    /// could take over — the runout switch holds it.</summary>
    public const string Runout = "runout";

    public static readonly IReadOnlyList<string> All = new[]
    {
        DashboardControl, Tray, TemperatureWatch,
        FailureDetection, PrinterInitiated, Runout,
    };

    public static bool IsValid(string? source) =>
        source is not null && All.Contains(source, StringComparer.Ordinal);
}

/// <summary>One paused report per pause episode, across
/// every pause path. The first path to pause (or to
/// observe the pause) claims the episode; later paths
/// in the same episode do not re-report. Clear when
/// the print runs again or the job ends — the next
/// pause is a new episode. Thread-safe: the failure
/// watch and the farm monitor run on different ticks.</summary>
public sealed class PauseEpisodeGate
{
    private readonly HashSet<string> _claimed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>True exactly once per episode (the
    /// caller reports the pause); false when this
    /// episode was already reported.</summary>
    public bool TryClaim(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return false;
        lock (_lock) return _claimed.Add(jobId.Trim());
    }

    public bool IsClaimed(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return false;
        lock (_lock) return _claimed.Contains(jobId.Trim());
    }

    /// <summary>The episode is over (printing again,
    /// finished, failed, stopped, cancelled, or a fresh
    /// start) — the next pause reports again.</summary>
    public void Clear(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return;
        lock (_lock) _claimed.Remove(jobId.Trim());
    }
}

/// <summary>Pure pause-reason text builders, so the
/// harness pins the exact words the dashboard stores
/// as pause_reason / safety_status.</summary>
public static class PauseReason
{
    /// <summary>Append the printer's fault summary
    /// ("print_error=0x........; HMS XXXX-...") to a
    /// pause reason when the printer reports one and
    /// the reason does not already carry it. The
    /// structured hms_full_codes / print_error fields
    /// ride beside the reason; this keeps the fault
    /// visible in the plain text too.</summary>
    public static string WithFault(string reason, string? faultSummary)
    {
        var text = (reason ?? "").Trim();
        var fault = (faultSummary ?? "").Trim();
        if (fault.Length == 0) return text;
        if (text.Contains(fault, StringComparison.Ordinal)) return text;
        if (text.Length == 0) return $"Fault: {fault}.";
        return text.TrimEnd('.') + $". Fault: {fault}.";
    }

    /// <summary>The monitor-observed printer-initiated
    /// pause reason: names the printer, carries the
    /// printer's own detail when it reports one, and
    /// says plainly when the printer gave no reason —
    /// never a bare "paused" with nothing behind it.
    /// HMS / print_error attach via WithFault + the
    /// structured fields at the report site.</summary>
    public static string PrinterInitiated(string printerName, string? detail, string? faultSummary)
    {
        var name = string.IsNullOrWhiteSpace(printerName) ? "the printer" : $"'{printerName.Trim()}'";
        var d = (detail ?? "").Trim();
        var text = d.Length > 0
            ? $"Printer {name} paused the print itself: {d.TrimEnd('.')}."
            : $"Printer {name} paused the print itself and reported no reason.";
        return WithFault(text, faultSummary);
    }
}
