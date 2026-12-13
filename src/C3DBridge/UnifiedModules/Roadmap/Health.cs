// Modified by Muse Jr — 2026-12-12 — internal preview only.
namespace C3DBridge.RoadmapPreview;

public sealed record ErrorInfo(string Code, string Category, string PlainMessage, string NextAction, bool AutoRecoverable);
public sealed record HealthInput(double HeartbeatAgeSeconds, int FtpsFailures, double SliceSuccessRate, double IdleMinutes, bool UpdatePending, bool PrinterPrinting);
public sealed record HealthReport(int Score, string Band, string TopCause, string PlainMessage);

public static class ErrorTaxonomy
{
    private static readonly Dictionary<string, ErrorInfo> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["slice_empty_plate"] = new("slice_empty_plate", "slicer", "The slice came out empty, so nothing was sent to the printer.", "Check the model is on the plate and re-slice.", true),
        ["ftps_421_congestion"] = new("ftps_421_congestion", "transport", "The printer file service is busy from too many sessions.", "Wait for the session to drain; do not retry in a burst.", true),
        ["ftps_tls_handshake"] = new("ftps_tls_handshake", "transport", "Secure file transfer to the printer failed to start.", "Check LAN/developer mode and access code; native FTPS proof required.", false),
        ["moonraker_no_answer"] = new("moonraker_no_answer", "transport", "The Snapmaker accepted the connection but did not answer.", "Check Moonraker/U1 network; heartbeat must stay independent.", true),
        ["duplicate_dispatch_blocked"] = new("duplicate_dispatch_blocked", "dispatch", "A duplicate print send was blocked.", "Reconcile the original attempt before any reprint.", true),
        ["capability_unproven_no_route"] = new("capability_unproven_no_route", "routing", "No bridge has proven it can do this job yet.", "Route to a verified bridge or prove the capability first.", true),
        ["dashboard_504"] = new("dashboard_504", "dashboard", "The dashboard timed out.", "Queue locally and replay idempotently when it returns.", true),
        ["stale_ip"] = new("stale_ip", "network", "The printer address changed or is stale.", "Follow the printer serial, verify identity, then update the address.", true),
        ["disk_low"] = new("disk_low", "host", "The bridge computer is low on disk space.", "Rotate logs and clear slice cache before slicing.", true),
        ["update_busy_deferred"] = new("update_busy_deferred", "update", "Update deferred because a printer is busy.", "Install only when idle, then health-check or roll back.", true),
    };
    public static ErrorInfo Lookup(string code) => Map.TryGetValue(code, out var e)
        ? e : new(code, "unknown", "Something failed with a named code; details are in the log.", "Check health score top cause and recent log correlation id.", false);
    public static IReadOnlyCollection<ErrorInfo> All => Map.Values;
}

public static class HealthScorer
{
    public static HealthReport Score(HealthInput i)
    {
        var score = 100; var causes = new List<(int Penalty, string Cause)>();
        if (i.HeartbeatAgeSeconds > 60) { var p = i.HeartbeatAgeSeconds > 300 ? 40 : 20; score -= p; causes.Add((p, "heartbeat stale")); }
        if (i.FtpsFailures > 0) { var p = Math.Min(30, i.FtpsFailures * 6); score -= p; causes.Add((p, "printer file transfer failures")); }
        if (i.SliceSuccessRate < 0.9) { var p = (int)((0.9 - i.SliceSuccessRate) * 40); score -= p; causes.Add((p, "slice failures")); }
        if (i.IdleMinutes > 5 && !i.PrinterPrinting) { var p = i.IdleMinutes > 15 ? 25 : 12; score -= p; causes.Add((p, "software-caused idle printer minutes")); }
        if (i.UpdatePending) { score -= 5; causes.Add((5, "update pending")); }
        score = Math.Clamp(score, 0, 100);
        var top = causes.OrderByDescending(c => c.Penalty).FirstOrDefault().Cause ?? "healthy";
        var band = score >= 85 ? "good" : score >= 60 ? "watch" : "critical";
        return new(score, band, top, $"Health {score}/100 ({band}). Top cause: {top}.");
    }
    /// <summary>Software-caused idle minutes: queued work exists, printer idle, no human hold.</summary>
    public static double IdlePrinterMinutes(IEnumerable<(DateTimeOffset Start, DateTimeOffset End, bool HasQueuedWork, bool PrinterPrinting, bool HumanHold)> windows) =>
        windows.Where(w => w.HasQueuedWork && !w.PrinterPrinting && !w.HumanHold)
               .Sum(w => Math.Max(0, (w.End - w.Start).TotalMinutes));
}
