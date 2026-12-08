// MAINTENANCE HOURS (Bridge V2b, 2026.1207, CONTRACT.md §F.44).
//
// Track print hours per printer and report the maintenance-due
// state (nozzle / bed / filter) from those hours. The hours
// come from PrintHoursStore (V2a §F.30 — tick-accumulated,
// persisted; the U1's lifetime figure replaces the accumulation
// via SetPrinterTotal when Moonraker /server/history/totals
// reports it, basis "printer_total").
//
// Intervals: do NOT invent them. No printer-reported
// maintenance interval exists in any payload the bridge has
// read — Bambu reports no interval in the MQTT push, Moonraker
// reports no interval in history totals. So the due list is
// EMPTY and the intervals source says so plainly: the bridge
// reports the hours, and the DASHBOARD decides due-ness from
// them. When a printer (or Bambu) publishes an interval, this
// is the one place that learns to read it — the endpoint and
// the report shape already exist, so the dashboard needs no
// new route for it.
//
// Pure logic — the daily report call lives in the Worker.

namespace C3DBridge;

public sealed record MaintenanceReport(
    string Printer,
    double PrintHours,
    string PrintHoursBasis,
    IReadOnlyList<string> DueItems,
    string IntervalsSource,
    string Note);

public static class MaintenanceHours
{
    /// <summary>Intervals source value while no printer
    /// reports an interval: the dashboard decides.</summary>
    public const string NoIntervalSource = "none_dashboard_decides";

    public static MaintenanceReport Evaluate(string printer, double printHours, string basis) =>
        new(
            Printer: printer ?? "",
            PrintHours: printHours,
            PrintHoursBasis: string.IsNullOrWhiteSpace(basis) ? "accumulated" : basis,
            DueItems: Array.Empty<string>(),
            IntervalsSource: NoIntervalSource,
            Note: "No printer-reported maintenance interval exists; the dashboard decides due-ness from these hours.");
}
