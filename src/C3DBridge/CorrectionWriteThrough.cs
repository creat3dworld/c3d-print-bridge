// C3D Print Bridge — correction write-through episodes
// (2026.1206.1808-u1-rfid-hardening, CONTRACT.md §F.3,
// Marlena Dec 6, 2026).
//
// THE MECHANISM THE WRITE-THROUGH MUST BEAT: the U1's
// print_task_config has a sticky guard
// (print_task_config.py:314-358, lines 320-322) — when a
// new RFID read comes back empty/unofficial (exactly what
// a tagless spool produces) and the stored value for that
// channel isn't 'NONE', the update is silently IGNORED
// and the old value stays. The record is saved to disk,
// so it survives reboots — that is why the power cycle
// didn't clear it. Only a filament-unload clear event or
// a successful official read of different data replaces
// it. T2 and T3 share ONE FM175xx reader chip with
// adjacent antennas, so a one-time cross-read put T3's
// white tag into channel 2 — and the guard then kept it
// there. Assume the printer's stored record stays wrong
// indefinitely.
//
// THE WRITE-THROUGH: when an active correction exists
// for a printer+slot AND the printer is IDLE AND the raw
// report disagrees with the correction, the Worker writes
// the correction into the printer's own record via
// SET_PRINT_FILAMENT_CONFIG … FORCE=1 (the exact shape
// Paxx's own filament-ui app uses — it writes straight
// into print_task_config, deliberately bypassing the RFID
// re-read). The write is best-effort: a failed write
// NEVER blocks the correction, because the dashboard
// overlay + the matching override (ToolheadCorrections)
// are the durable fix.
//
// EXPECTED, NOT A FAILURE: if the antenna keeps
// cross-reading, the printer will re-assert white after
// the write — the correction keeps winning at match/send
// time via the machine-config override, and the next
// disagreement episode re-asserts again. That is why the
// write is per-EPISODE, not per-poll and not once-ever:
//
//   - once per disagreement episode: this tracker
//     remembers the last raw (material, colour) a write
//     was re-asserted against, per printer+slot. A
//     re-send happens only when the raw report changes
//     to a disagreeing value again — never on every
//     poll, never twice for the same raw report.
//   - an agreeing raw report closes the episode: the
//     stored raw is forgotten, so a later disagreement
//     is a fresh episode and writes again.
//
// Pure decision logic (ShouldWrite / RecordWrite), never
// throws, no network — the Worker owns the Moonraker
// call and the idle gate. In-memory only: a bridge
// restart forgets the episodes, and the next disagreeing
// poll re-asserts once — harmless, and the correction
// still wins at match time throughout.

namespace C3DBridge;

public static class CorrectionWriteThrough
{
    private static readonly Dictionary<string, (string Material, string Color)> _lastReasserted = new(StringComparer.Ordinal);
    private static readonly object _lock = new();
    private const int MaxTracked = 64;

    /// <summary>The tracker key for a printer: its stored
    /// serial when present, else its IP — the same
    /// serial-first order as correction matching. "" when
    /// the printer has neither identity: a write with no
    /// identity is never attempted (never write blind).</summary>
    public static string PrinterKey(string? serial, string? ip)
    {
        var s = (serial ?? "").Trim();
        if (s.Length > 0) return "serial:" + s;
        var a = (ip ?? "").Trim();
        return a.Length > 0 ? "ip:" + a : "";
    }

    /// <summary>Does the printer's raw report disagree
    /// with the active correction? The same comparisons
    /// matching uses: material on the normalized base
    /// (Safety.MaterialsMatch — "PLA SnapSpeed" agrees
    /// with "PLA"), colour through the live-head
    /// comparison (Safety.ColorsMatchForLiveHead — a
    /// name that resolves to the raw hex agrees, so a
    /// printer already reporting white needs no write
    /// for a White correction). A blank raw side (a
    /// stale slot, material+colour cleared) always
    /// disagrees — the stale slot IS the case to write.</summary>
    public static bool Disagrees(string? rawMaterial, string? rawColor, ToolheadCorrection? correction)
    {
        if (correction is null) return false;
        if (!Safety.MaterialsMatch(rawMaterial, correction.Material)) return true;
        var correctedColor = ToolheadCorrections.ResolveColor(correction.Color);
        return !Safety.ColorsMatchForLiveHead(correctedColor, rawColor ?? "");
    }

    /// <summary>Should the Worker write the correction
    /// into the printer's record on this tick? True only
    /// when the raw report disagrees with the correction
    /// AND this exact raw report has not already been
    /// re-asserted against. An agreeing raw report
    /// closes the episode (the stored raw is forgotten),
    /// so a later disagreement writes again. Never
    /// throws; a printer with no identity never writes.</summary>
    public static bool ShouldWrite(string printerKey, string? slot, string? rawMaterial, string? rawColor, ToolheadCorrection? correction)
    {
        if (string.IsNullOrWhiteSpace(printerKey)) return false;
        if (correction is null) return false;
        var key = printerKey.Trim() + "|slot:" + (slot ?? "").Trim();
        var raw = ((rawMaterial ?? "").Trim(), (rawColor ?? "").Trim());
        lock (_lock)
        {
            if (!Disagrees(raw.Item1, raw.Item2, correction))
            {
                _lastReasserted.Remove(key);
                return false;
            }
            if (_lastReasserted.TryGetValue(key, out var last) &&
                string.Equals(last.Material, raw.Item1, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(last.Color, raw.Item2, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
    }

    /// <summary>Record that a write was re-asserted
    /// against this raw report (call after the write
    /// attempt, success or failure — the episode is
    /// handled either way, and the correction still wins
    /// at match/send time throughout). Capped: a full
    /// table clears and the next disagreeing poll
    /// re-asserts once.</summary>
    public static void RecordWrite(string printerKey, string? slot, string? rawMaterial, string? rawColor)
    {
        if (string.IsNullOrWhiteSpace(printerKey)) return;
        var key = printerKey.Trim() + "|slot:" + (slot ?? "").Trim();
        lock (_lock)
        {
            if (_lastReasserted.Count >= MaxTracked) _lastReasserted.Clear();
            _lastReasserted[key] = ((rawMaterial ?? "").Trim(), (rawColor ?? "").Trim());
        }
    }

    internal static void ResetForTest()
    {
        lock (_lock) _lastReasserted.Clear();
    }
}
