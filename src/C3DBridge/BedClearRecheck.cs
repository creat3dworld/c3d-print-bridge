// 2026.1203.1787-bed-clear-recheck — bed-clear re-check
// cadence (Marlena, Dec 3, 2026): the pure decision logic
// for re-checking a Bambu bed that is awaiting
// confirmation. No MQTT, no dashboard, no clock of its
// own — every input is a parameter, so the harness can
// simulate the clock. The FarmPoller owns the wiring
// (per-printer state, the fresh GetStatusAsync read, the
// MarkBedCleanConfirmed call); this class only answers
// two questions:
//
//   (1) IsDue — is a re-check due on this printer now?
//       Due when a job is waiting on the hold and the
//       waiting interval has elapsed since the last
//       re-check, when no job is waiting and the idle
//       interval has elapsed, or when the post-finish
//       interval has elapsed since the last finished
//       signal and that finish has not had its
//       post-finish re-check yet. Intervals come from the
//       dashboard's bed_clear_recheck settings (farm/jobs),
//       defaulting to Marlena's 5 / 60 / 15 minutes.
//   (2) DismissalFor — does the FRESH live state prove
//       the bed clear? Only two real signals ever
//       dismiss, and both name their source:
//         * the printer is printing (mapped state
//           "printing", or native word RUNNING) — a print
//           started, so the printer's own start-time
//           foreign-object check (HMS 0300-8017) passed:
//           "print_started";
//         * the 30-minute bound elapsed since the finish:
//           "auto_release_30min" (the printer's
//           start-time check stays the safety net).
//       Everything else — FINISH/FAILED still inside the
//       bound, an offline/unreachable printer, a bare
//       idle word — dismisses nothing. NEVER treat "no
//       signal" as "clear".
//
// There is deliberately NO third signal in THIS cadence:
// the printer's gcode_state word does NOT transition
// FINISH -> IDLE when the operator takes the print off
// the bed — the word is the last job's outcome and only
// resets when a new print starts (see MapBambuState),
// which is also why the bed_clean control stays gated on
// a fresh FINISH/FAILED read. No standalone printer query
// returns "bed clear/occupied", and no snapshot
// comparison exists anywhere in this build — the
// re-check re-reads the live state and applies the two
// signals above, nothing else.
//
// The FOURTH signal — the operator tapping Complete on
// the printer's own screen — lives OUTSIDE this cadence:
// 2026.1207.2248-bed-clear-printer-complete watches the
// native completion word across live polls in the
// FarmPoller (PrinterCompleteAck: FINISH -> IDLE on
// Bambu, complete -> standby on the U1) and confirms the
// bed the moment the transition is observed, within one
// poll of the tap. The U1's bed state is transition-driven
// there, not re-checked here: the FarmPoller only
// re-checks BambuAdapter instances, as before.
//
// The U1 never enters this engine: the FarmPoller only
// re-checks BambuAdapter instances — the U1's bed state
// is transition-driven in the FarmPoller instead (see the
// fourth-signal note above).

namespace C3DBridge;

public static class BedClearRecheck
{
    /// <summary>Bound on a bed-clean hold, in minutes —
    /// the same bound the dispatch path enforces
    /// (FarmPoller.BedCleanHoldMinutes reads this, so
    /// there is one source of truth). A hold never
    /// outlives it.</summary>
    public const int HoldMinutes = 30;

    /// <summary>Which re-check trigger (if any) is due on
    /// this printer now. `lastRecheckUtc` is MinValue
    /// before the first re-check (due at once);
    /// `finishedUtc` is MinValue when no finish has been
    /// seen; `postFinishDoneForUtc` is the finish value
    /// the post-finish re-check already ran for
    /// (MinValue when none has run). All three triggers
    /// are independent: a waiting/idle re-check does not
    /// consume the post-finish one.</summary>
    public static (bool WaitingDue, bool IdleDue, bool PostFinishDue) DueReasons(
        DateTime nowUtc,
        DateTime lastRecheckUtc,
        bool jobWaiting,
        DateTime finishedUtc,
        DateTime postFinishDoneForUtc,
        BedClearRecheckSettings? settings)
    {
        var s = BedClearRecheckSettings.Effective(settings);
        var waitingDue = jobWaiting
            && nowUtc - lastRecheckUtc >= TimeSpan.FromMinutes(s.WaitingMinutes);
        var idleDue = !jobWaiting
            && nowUtc - lastRecheckUtc >= TimeSpan.FromMinutes(s.IdleMinutes);
        var postFinishDue = finishedUtc != DateTime.MinValue
            && finishedUtc != postFinishDoneForUtc
            && nowUtc >= finishedUtc.AddMinutes(s.PostFinishMinutes);
        return (waitingDue, idleDue, postFinishDue);
    }

    /// <summary>True when any re-check trigger is due.</summary>
    public static bool IsDue(
        DateTime nowUtc,
        DateTime lastRecheckUtc,
        bool jobWaiting,
        DateTime finishedUtc,
        DateTime postFinishDoneForUtc,
        BedClearRecheckSettings? settings)
    {
        var (waitingDue, idleDue, postFinishDue) = DueReasons(
            nowUtc, lastRecheckUtc, jobWaiting, finishedUtc, postFinishDoneForUtc, settings);
        return waitingDue || idleDue || postFinishDue;
    }

    /// <summary>Does the FRESH live state prove the bed
    /// clear? Returns (source, reason) — source is
    /// "print_started" or "auto_release_30min" when a
    /// real signal fired, and (null, "") when nothing
    /// did. `awaitingSinceUtc` is when the print
    /// finished (MinValue when unknown — the bound then
    /// never fires, so an undated hold is never released
    /// by time alone). An offline/unreachable printer
    /// (fresh.State "offline") proves nothing, even past
    /// the bound: the bound is evaluated on a live read,
    /// exactly like the dispatch path, which never
    /// releases a hold it could not see the printer for.</summary>
    public static (string? Source, string Reason) DismissalFor(
        PrinterStatus fresh,
        DateTime awaitingSinceUtc,
        DateTime nowUtc)
    {
        if (fresh is null) return (null, "");
        if (string.Equals((fresh.State ?? "").Trim(), "offline", StringComparison.OrdinalIgnoreCase))
            return (null, "");
        // A print started: the printer's own start-time
        // foreign-object check passed, so the bed was
        // clear at start. This is the automatic, fast
        // detection of a clear bed — the same signal the
        // monitor already trusts (MarkPrintStarted).
        if (string.Equals((fresh.State ?? "").Trim(), "printing", StringComparison.OrdinalIgnoreCase)
            || string.Equals((fresh.NativeState ?? "").Trim(), "RUNNING", StringComparison.OrdinalIgnoreCase))
            return ("print_started", "printer is printing — its start-time foreign-object check passed");
        // The 30-minute bound elapsed without
        // confirmation. The printer's start-time check is
        // the safety net from here, exactly as the
        // dispatch path releases it.
        if (awaitingSinceUtc != DateTime.MinValue
            && nowUtc - awaitingSinceUtc >= TimeSpan.FromMinutes(HoldMinutes))
            return ("auto_release_30min", "30-minute bound elapsed without confirmation");
        // FINISH/FAILED inside the bound, a bare idle
        // word, an error, anything else: no signal, no
        // dismissal. The hold stands until the next due
        // re-check.
        return (null, "");
    }
}
