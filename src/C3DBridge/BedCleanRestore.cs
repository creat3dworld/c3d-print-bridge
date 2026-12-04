// C3D Print Bridge — pre-restart bed-clean restore decision
// (2026.1203.1793-bedstate-ip).
//
// Pure decision logic (no MQTT, no dashboard, no clock of its
// own), so the harness can pin it without a printer. The
// FarmPoller owns the wiring (the live status read, the
// NoteBedFinished call, the log line); this class only answers
// one question: does the live evidence justify re-establishing
// a bed-clean hold this bridge run never saw finish?
//
// Why this exists: the bridge cannot read a done job's finish
// time from the dashboard — GET farm/jobs never serves done
// jobs and serves no `finished` field (dashboard-side gap; a
// dashboard change would be needed to serve it). So a hold
// that predates this bridge run — and predates the persisted
// store (BedCleanStateStore), e.g. the X2D's Dec 1 finish —
// is re-established from the live signature only:
//
//   * this bridge has no bed-clean state for the printer
//     ("unknown" — nothing observed since this run started);
//   * the printer is LIVE (not offline — an unreachable
//     printer proves nothing);
//   * the printer's own native word is FINISH or FAILED — a
//     finished print is on record at the printer (the word
//     survives until a new print starts; it is the last job's
//     outcome, not a guess); and
//   * a queued / pending job is waiting for that printer —
//     the dashboard-side signature of an uncleared bed (a
//     done job + a waiting job is exactly what drives the
//     dashboard's "Awaiting bed clear" count).
//
// The finish time is NOT on the wire, so the caller measures
// the 30-minute bound from the moment the hold is
// re-established (conservative: the true finish predates it,
// so the bound fires later than it would with the true time,
// never earlier) and logs that plainly. No signal is never
// clear: the re-check still needs print_started or the
// elapsed bound on a LIVE read to dismiss it.
//
// One honest caveat, documented here and in the CHANGES doc:
// a bed the operator already confirmed clear before the
// restart also still reads FINISH until a new print starts,
// so it matches the signature too and is re-held for at most
// 30 minutes (the bound) — with the manual bed_clean confirm
// still available as the instant escape. That window is
// narrow (the confirm usually starts the waiting job at
// once), and the cost of NOT restoring is the current bug:
// a genuinely uncleared bed stuck forever.

namespace C3DBridge;

public static class BedCleanRestore
{
    /// <summary>Should a bed-clean hold be re-established for
    /// a printer this bridge run has no state for?
    /// `bedCleanState` is the adapter's current state
    /// ("unknown" / "awaiting_confirm" / "confirmed");
    /// `liveState` is the printer's mapped live state
    /// ("offline" proves nothing); `nativeState` is the
    /// printer's own word (FINISH / FAILED / RUNNING /
    /// ...); `jobWaiting` is whether a queued or pending
    /// job is waiting for this printer. Only
    /// unknown + live + FINISH/FAILED + waiting restores.
    /// </summary>
    public static bool ShouldRestore(
        string? bedCleanState,
        string? liveState,
        string? nativeState,
        bool jobWaiting)
    {
        if (!string.Equals((bedCleanState ?? "").Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!jobWaiting)
            return false;
        if (string.Equals((liveState ?? "").Trim(), "offline", StringComparison.OrdinalIgnoreCase))
            return false;
        var native = (nativeState ?? "").Trim();
        return string.Equals(native, "FINISH", StringComparison.OrdinalIgnoreCase)
            || string.Equals(native, "FAILED", StringComparison.OrdinalIgnoreCase);
    }
}
