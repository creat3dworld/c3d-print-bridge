// FIRST-LAYER RESULT (Bridge V2b, 2026.1207, CONTRACT.md §F.37).
//
// The honest shape of this feature, from the raw-payload evidence
// gathered Dec 7, 2026 (public Bambu protocol docs — the printers
// were offline, so no live capture was possible; the evidence is
// recorded here, not guessed from a log summary):
//
// - The Bambu MQTT `print` object carries NO first-layer *result*
//   field. There is no pass/fail value to read, on any model.
// - First-layer inspection is a detector SETTING: `first_layer_inspector`
//   in the xcam config, and `layer_inspect: true` in the
//   project_file send command. The bridge sends `layer_inspect`
//   (0 on non-lidar models, 1 on lidar models — see
//   BambuAdapter.StartPrint); the flag the job was sent with is
//   recorded per job, never assumed.
// - Support for inspection is indicated only by the `has_lidar`
//   capability. The printer's own report carries no lidar flag
//   the bridge can read, so capability is derived from the
//   MODEL (live-read from the serial prefix, BambuAdapter.
//   ModelFromSerial): the X1 class (X2D) has lidar per Bambu's
//   own spec; the P1 class (P2S) has a toolhead camera, NOT
//   lidar (established in-repo: HMS 0C00_0100 on the P2S is
//   the toolhead camera, not lidar). An unknown model reports
//   capability unknown (null), never a guess.
// - The only observable outcome is the HMS info code
//   0C00-0300-0003-000B ("Inspecting first layer (lidar scan
//   around layer 2)"), which appears in the printer's
//   HmsFullCodes while the inspection runs. Seeing it proves
//   an inspection happened; it never proves a pass or a fail.
//   A failed first layer surfaces as a pause/error + fault
//   codes, which the monitor already reports — attributing a
//   pause to the first layer without the inspection code
//   would be a guess, so this tracker never does.
//
// So the report per job is: capability + enabled-at-send +
// inspection-observed (+ when), and `first_layer_result` is
// ALWAYS "not_reported" — the printer reports no result field.
// The dashboard shows that honestly instead of a faked
// pass/fail. If Bambu ever ships a result field, this is the
// one place that learns to read it.

namespace C3DBridge;

public sealed record FirstLayerReport(
    string JobId,
    bool? HasLidar,
    bool LayerInspectEnabled,
    bool InspectionObserved,
    long InspectionObservedUnix,
    string FirstLayerResult);

public static class FirstLayerTracker
{
    /// <summary>The HMS info code for a first-layer inspection
    /// in progress ("Inspecting first layer (lidar scan around
    /// layer 2)"), canonical full form attr + code.</summary>
    public const string InspectionHmsCode = "0C00-0300-0003-000B";

    /// <summary>The first-layer result value when the printer
    /// reports no result field — which is always, today.</summary>
    public const string NotReported = "not_reported";

    /// <summary>Lidar capability by printer model (live-read
    /// model string, BambuAdapter.ModelFromSerial). X2D (X1
    /// class) has lidar per Bambu's spec; P2S (P1 class) has a
    /// toolhead camera, not lidar. Anything else is unknown
    /// (null) — never guessed from the model name.</summary>
    public static bool? HasLidar(string? model) => (model ?? "").Trim().ToUpperInvariant() switch
    {
        "X2D" => true,
        "X1C" => true,
        "P2S" => false,
        "P1S" => false,
        "P1P" => false,
        "A1" => false,
        _ => null,
    };

    /// <summary>True when the printer's current full HMS codes
    /// include the first-layer inspection code.</summary>
    public static bool InspectionCodePresent(IReadOnlyList<string>? hmsFullCodes) =>
        hmsFullCodes is not null && hmsFullCodes.Any(c =>
            string.Equals((c ?? "").Trim(), InspectionHmsCode, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Per-job first-layer observation state. One instance
/// lives on the FarmPoller; a job is forgotten when it ends.
/// Pure logic — no I/O, no dashboard calls.</summary>
public sealed class FirstLayerStore
{
    private readonly Dictionary<string, (bool Observed, long ObservedUnix)> _jobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Note this tick's HMS codes for a job. Returns
    /// true only on the FIRST tick the inspection code is seen
    /// for this job (the observation is reported once).</summary>
    public bool Note(string jobId, IReadOnlyList<string>? hmsFullCodes, long nowUnix)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !FirstLayerTracker.InspectionCodePresent(hmsFullCodes))
            return false;
        if (_jobs.TryGetValue(jobId, out var prev) && prev.Observed)
            return false;
        _jobs[jobId] = (true, nowUnix);
        return true;
    }

    public FirstLayerReport Evaluate(string jobId, string? model, bool layerInspectEnabled, IReadOnlyList<string>? hmsFullCodes, long nowUnix)
    {
        // A tick that carries the code counts even if Evaluate
        // is the first call for this job (no Note() before it).
        if (FirstLayerTracker.InspectionCodePresent(hmsFullCodes) &&
            (!_jobs.TryGetValue(jobId, out var prev) || !prev.Observed))
            _jobs[jobId] = (true, nowUnix);
        var observed = _jobs.TryGetValue(jobId, out var cur) && cur.Observed;
        var observedUnix = observed ? cur.ObservedUnix : 0;
        return new FirstLayerReport(jobId, FirstLayerTracker.HasLidar(model), layerInspectEnabled,
            observed, observedUnix, FirstLayerTracker.NotReported);
    }

    public void Forget(string jobId)
    {
        if (!string.IsNullOrWhiteSpace(jobId)) _jobs.Remove(jobId);
    }
}
