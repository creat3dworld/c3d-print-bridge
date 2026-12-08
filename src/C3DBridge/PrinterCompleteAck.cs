// 2026.1207.2248-bed-clear-printer-complete — the operator
// acknowledged a finished print on the PRINTER's own screen
// (Marlena, Dec 7, 2026: tapping Complete on the printer's
// touchscreen must mark the job done AND clear the bed —
// most jobs are never marked Collected, and no dashboard
// step can be required). Pure decision logic: no MQTT, no
// dashboard, no clock — the FarmPoller owns the wiring
// (per-printer last observed native state, reset on an
// offline gap; the call).
//
// The signal is a TRANSITION in the printer's own native
// completion word, observed on two consecutive live polls:
//   * U1 (Moonraker print_stats.state): "complete" ->
//     "standby" = the operator tapped Complete on the
//     touchscreen (the U1's print_stats resets to standby
//     when the completion is acknowledged); "complete" ->
//     "printing" = a new print started.
//   * Bambu (MQTT print.gcode_state): "FINISH" -> "IDLE" =
//     the operator tapped Complete on the screen;
//     "FINISH" -> "RUNNING" = a new print started.
// A bare idle/standby word with no observed "complete" /
// FINISH before it proves NOTHING (the print may still be
// sitting on the bed) — only the transition counts, and
// only when the previous word was actually observed (""
// = unknown, never a signal). FAILED / cancelled / error
// words never produce an ack: a failed print's remains may
// still be on the bed, and clearing a fault on screen is
// not a bed clear. An offline gap breaks the chain (the
// FarmPoller clears the previous word) — a printer that
// rebooted while the bridge was away must never look
// "acknowledged", because a reboot resets the completion
// word without anyone touching the bed.
//
// UNVERIFIED (Bambu): the repo's own notes say gcode_state
// "only resets when a new print starts" (MapBambuState;
// BedClearRecheck) — whether tapping Complete on a Bambu
// screen actually produces FINISH -> IDLE has never been
// captured. The detector is implemented exactly as the
// U1's, and if Bambu never produces the transition it
// simply never fires there: the existing signals
// (print_started, the 30-minute bound, the bed_clean
// control) still clear the bed. Live verification owed:
// tap Complete on a Bambu after a finish and watch the
// bridge log for the transition.

namespace C3DBridge;

public static class PrinterCompleteAck
{
    /// <summary>Does the native-state transition from
    /// <paramref name="prevNative"/> to
    /// <paramref name="currentNative"/> prove the bed
    /// clear? <paramref name="kind"/> is "bambu" or
    /// "snapmaker" (anything else: no signal). Returns
    /// (source, reason) — source is "printer_complete"
    /// (the operator tapped Complete on the printer's
    /// screen) or "print_started" (a new print started
    /// after the finished print), and (null, "") when the
    /// transition proves nothing. Never guesses: an
    /// unobserved previous word, a bare idle word, and
    /// any FAILED / cancelled / error word all return no
    /// signal.</summary>
    public static (string? Source, string Reason) Detect(string? prevNative, string? currentNative, string kind)
    {
        var prev = (prevNative ?? "").Trim().ToUpperInvariant();
        var cur = (currentNative ?? "").Trim().ToUpperInvariant();
        if (prev.Length == 0 || cur.Length == 0) return (null, "");
        var k = (kind ?? "").Trim().ToLowerInvariant();
        if (k == "snapmaker")
        {
            if (prev == "COMPLETE" && cur == "STANDBY")
                return ("printer_complete", "operator tapped Complete on the printer's screen — print_stats went complete -> standby");
            if (prev == "COMPLETE" && cur == "PRINTING")
                return ("print_started", "a new print started after the finished print");
            return (null, "");
        }
        if (k == "bambu")
        {
            if (prev == "FINISH" && cur == "IDLE")
                return ("printer_complete", "operator tapped Complete on the printer's screen — gcode_state went FINISH -> IDLE");
            if (prev == "FINISH" && cur == "RUNNING")
                return ("print_started", "a new print started after the finished print");
            return (null, "");
        }
        return (null, "");
    }
}
