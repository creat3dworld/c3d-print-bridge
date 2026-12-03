// AMS SLOT LOGGING (2026.1127.1773-optimizations, Marlena Nov 26
// 2026): the bridge log must record which material is in each AMS
// slot (material + color per slot) so an AMS hold is diagnosable
// from the log instead of guessing. The status payload ALREADY
// sends the same per-slot material+color (DashboardClient status
// projection: ams.slots[] with slot/material/color — contract
// §D.2 ams_slot_fields, dashboard-read), so no wire field is added
// here: this file only formats the log lines. Slot ids ARE the
// 0-based tool indices on every printer (contract §F.3), so a slot
// renders as its tool: "T0: PLA White". An empty tray (no material
// and no color) renders "(empty)", never a guessed filament; a
// printer that reports no AMS data renders "not reported".
// The refresh log is change-only (Worker keeps the last summary
// per printer): the status tick runs every 30 seconds and an
// identical line every tick would bury the log. A change — a spool
// swapped, a tray emptied, a printer going silent — always logs.

namespace C3DBridge;

public static class AmsLog
{
    /// <summary>One line of per-slot material+color for a printer,
    /// e.g. "T0: PLA White; T1: PETG Black; T2: (empty)". The
    /// aggregate (Ams.Material/Color) is named only when the
    /// printer reports no trays at all but does report a single
    /// loaded filament.</summary>
    public static string FormatSlots(AmsState ams)
    {
        var slots = ams.Slots ?? new List<AmsSlot>();
        if (slots.Count == 0)
        {
            if (!ams.Known)
                return "not reported";
            if (!string.IsNullOrWhiteSpace(ams.Material) || !string.IsNullOrWhiteSpace(ams.Color))
                return $"aggregate {FormatFilament(ams.Material, ams.Color)}; no trays reported";
            return "known, no trays reported";
        }
        return string.Join("; ", slots.Select(s =>
        {
            var tool = "T" + s.Slot.Trim();
            var filament = FormatFilament(s.Material, s.Color);
            return filament == "" ? $"{tool}: (empty)" : $"{tool}: {filament}";
        }));
    }

    /// <summary>"Material Color", either side blank when the
    /// printer did not report it — never a guessed value.</summary>
    public static string FormatFilament(string? material, string? color)
    {
        var m = (material ?? "").Trim();
        var c = (color ?? "").Trim();
        if (m == "" && c == "") return "";
        if (m == "") return c;
        if (c == "") return m;
        return m + " " + c;
    }

    /// <summary>The full status-refresh log line for one printer:
    /// "[ams] &lt;printer&gt;: T0: PLA White; T1: ...".</summary>
    public static string FormatLine(PrinterStatus status)
        => $"[ams] {status.Name}: {FormatSlots(status.Ams)}";

    /// <summary>Suffix appended to an AMS hold / verdict message
    /// (log line AND the dashboard hold reason, which rides the
    /// existing free-text reason field — no new wire field):
    /// " AMS slots on '&lt;printer&gt;': T0: ... ." Empty when
    /// the printer reports no AMS data at all.</summary>
    public static string SlotsSuffix(PrinterStatus live)
    {
        var slots = live.Ams.Slots ?? new List<AmsSlot>();
        if (!live.Ams.Known && slots.Count == 0)
            return "";
        return $" AMS slots on '{live.Name}': {FormatSlots(live.Ams)}.";
    }

    /// <summary>Change-only refresh logging: true (and the last
    /// summary updated) when this printer's AMS summary differs
    /// from the last one logged; false when it is identical, so
    /// the 30-second status tick does not repeat the same line.
    /// `last` is the caller's per-printer last-summary map.</summary>
    public static bool ShouldLogRefresh(string printer, string summary, Dictionary<string, string> last)
    {
        if (last.TryGetValue(printer, out var prev) &&
            string.Equals(prev, summary, StringComparison.Ordinal))
            return false;
        last[printer] = summary;
        return true;
    }
}
