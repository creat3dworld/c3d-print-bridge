// 2026.1207.2248-bed-clear-printer-complete — the
// bed-confirm state owned by an adapter (Bambu + U1 now;
// Generic has none). The FarmPoller uses this surface to
// mark a finish, confirm a clear, and record a print
// start without knowing the printer brand: the Bambu
// dispatch hold, the re-check, and the persist/restore
// machinery stay Bambu-only (they read the BambuAdapter
// members directly), while the Complete-acknowledgement
// detector works through this interface for both brands.

namespace C3DBridge;

public interface IBedCleanState
{
    /// <summary>Current bed-confirm state — "unknown" /
    /// "awaiting_confirm" / "confirmed".</summary>
    string BedCleanState { get; }

    /// <summary>A print finished or failed on this printer
    /// — the bed now awaits confirmation. Idempotent:
    /// re-marking while already awaiting keeps the
    /// ORIGINAL finish time.</summary>
    void MarkPrintFinished();

    /// <summary>The bed is confirmed clear — `source`
    /// names the real signal: "bed_clean_control",
    /// "print_started", "auto_release_30min", or
    /// "printer_complete" (the operator tapped Complete
    /// on the printer's own screen). Any other word
    /// stores "" (never an invented signal).</summary>
    void MarkBedCleanConfirmed(string source = "");

    /// <summary>A print on this printer confirmed started
    /// — the native start-time check passed, so the bed
    /// was clear at start. Same effect as a confirm.</summary>
    void MarkPrintStarted();
    /// <summary>2026.1211.1715: record automatic camera verdict.</summary>
    void MarkBedVisual(string state, int confidence, string reason, string model);
    string BedVisualState { get; }
    int BedVisualConfidence { get; }
    string BedVisualReason { get; }
    long? BedVisualUnix { get; }
    string BedVisualModel { get; }
}
