// C3D Print Bridge — operator toolhead corrections
// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md §F.3,
// Marlena Dec 6, 2026).
//
// THE BUG: the Snapmaker U1 (10.0.0.231 "lava", official
// firmware 2.1.2) reports toolhead T2 (slot 3) as WHITE PLA
// while the physical spool on T2 is RED generic PLA. T3
// (slot 4) holds the white RFID Snapmaker spool. A power
// cycle did NOT clear it (Dec 6, 13:10 — the touchscreen
// still showed slot 3 as white PLA after the cycle), so the
// Nov 26 "power-cycle clears it" assumption is disproven
// and no log line or report text may ever advise a power
// cycle as the clearing step again. The fix is the
// operator's per-toolhead correction: on the dashboard
// printer card Marlena sets a toolhead's material + colour
// herself, and the correction wins over the printer's
// report until she edits or clears it.
//
// HOW IT FLOWS: the dashboard serves toolhead_corrections
// with machine-config and bumps machine_config_version
// when one is saved or cleared. MachineConfigSync replaces
// its stored list wholesale on every successful fetch — a
// correction is never cached past a fetch, so a cleared
// correction stops applying on the next fetch. The Worker
// applies the stored list as an overlay on each status
// tick (right after the adapter poll, before the status
// push), so the SAME corrected status feeds both the
// status push (with the corrected flag, so the dashboard
// sees it as corrected) and every match/send-time read
// (FarmPoller, PreSendVerifier, Safety.LiveHeadForJob,
// AutoRemap) — no second application point, nothing to
// drift. A corrected slot's Stale is false: the
// correction IS the fix for the stale read.
//
// MATCHING: a correction matches a printer+slot by the
// dashboard's stored serial first, then by IP (the same
// order as the device-config merge) — the correction's
// printer field carries the stored serial when the
// dashboard has one, else the IP. The slot is the 0-based
// tool index as a string. Colour: the correction carries
// a colour NAME; it is mapped to a hex through the
// existing canonical table (Safety.ColorHexForName) and
// kept as the name verbatim when the table does not know
// it — a hex is never invented.
//
// Pure functions, never throws: a bad list or a bad
// entry is skipped, never a crash, never a guess.

namespace C3DBridge;

public static class ToolheadCorrections
{
    /// <summary>The correction for this printer+slot, or
    /// null when none applies. Serial match wins over IP
    /// match (the dashboard stores the serial when it has
    /// one); a correction whose printer matches neither
    /// identity never applies. The slot must match
    /// exactly (trimmed, ordinal). A correction with a
    /// blank slot, or blank material AND blank colour, is
    /// never a match — the dashboard never saves one, and
    /// the bridge never applies a correction that says
    /// nothing.</summary>
    public static ToolheadCorrection? FindCorrection(
        IReadOnlyList<ToolheadCorrection>? corrections,
        string? serial, string? ip, string? slot)
    {
        if (corrections is null || corrections.Count == 0)
            return null;
        var slotKey = (slot ?? "").Trim();
        if (slotKey.Length == 0)
            return null;
        var serialKey = (serial ?? "").Trim();
        var ipKey = (ip ?? "").Trim();
        ToolheadCorrection? ipMatch = null;
        foreach (var c in corrections)
        {
            if (c is null) continue;
            if (!string.Equals((c.Slot ?? "").Trim(), slotKey, StringComparison.Ordinal))
                continue;
            if (string.IsNullOrWhiteSpace(c.Material) && string.IsNullOrWhiteSpace(c.Color))
                continue;
            var printer = (c.Printer ?? "").Trim();
            if (printer.Length == 0) continue;
            if (serialKey.Length > 0 &&
                string.Equals(printer, serialKey, StringComparison.OrdinalIgnoreCase))
                return c;
            if (ipMatch is null && ipKey.Length > 0 &&
                string.Equals(printer, ipKey, StringComparison.OrdinalIgnoreCase))
                ipMatch = c;
        }
        return ipMatch;
    }

    /// <summary>The colour a correction carries, as the
    /// slot should report it: the canonical hex when the
    /// colour NAME is one the table knows (Safety.
    /// ColorHexForName — "Red" -> "DE4343"), else the name
    /// itself, trimmed. A name the table does not know is
    /// still matchable by name (LiveHeadForJob resolves
    /// names both ways), so keeping it verbatim loses
    /// nothing and invents no hex.</summary>
    public static string ResolveColor(string? colorName)
    {
        var name = (colorName ?? "").Trim();
        if (name.Length == 0) return "";
        return Safety.ColorHexForName(name) ?? name;
    }

    /// <summary>Apply the stored corrections to a polled
    /// status, returning the status with corrected slots.
    /// Returns the SAME status object when no correction
    /// applies to any slot (no copy, no log noise). A
    /// corrected slot reports the correction's material +
    /// colour (colour name mapped to hex via the canonical
    /// table), Stale = false, Corrected = true — the
    /// correction wins over the printer's report, stale
    /// or not. The printer's own (stale) report is NOT
    /// preserved on the slot; the dashboard shows it
    /// beside the corrected value from its own record of
    /// the live report. When the status carries exactly
    /// one slot (Ams.Known) and that slot is corrected,
    /// the Ams aggregate material/colour follow the slot,
    /// so the single-filament summary never still shows
    /// the stale report. Never throws: a fault here
    /// returns the status uncorrected rather than losing
    /// the whole tick.</summary>
    public static PrinterStatus ApplyCorrections(
        PrinterStatus status, IReadOnlyList<ToolheadCorrection>? corrections)
    {
        try
        {
            if (status.Ams?.Slots is null || status.Ams.Slots.Count == 0)
                return status;
            if (corrections is null || corrections.Count == 0)
                return status;
            List<AmsSlot>? changed = null;
            for (var i = 0; i < status.Ams.Slots.Count; i++)
            {
                var slot = status.Ams.Slots[i];
                var correction = FindCorrection(corrections, status.Serial, status.Ip, slot.Slot);
                if (correction is null) continue;
                var material = (correction.Material ?? "").Trim();
                var color = ResolveColor(correction.Color);
                if (string.IsNullOrWhiteSpace(material) && string.IsNullOrWhiteSpace(color))
                    continue;
                changed ??= status.Ams.Slots.ToList();
                changed[i] = slot with
                {
                    Material = material.Length > 0 ? material : slot.Material,
                    Color = color.Length > 0 ? color : slot.Color,
                    Stale = false,
                    Corrected = true,
                };
            }
            if (changed is null)
                return status;
            var ams = status.Ams with { Slots = changed };
            if (status.Ams.Known && changed.Count == 1)
            {
                ams = ams with { Material = changed[0].Material, Color = changed[0].Color };
            }
            return status with { Ams = ams };
        }
        catch
        {
            return status;
        }
    }
}
