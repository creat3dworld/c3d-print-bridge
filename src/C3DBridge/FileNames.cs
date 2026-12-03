// C3D Print Bridge — filename hygiene (2026.1117.2136-farm-rewrite, B5).
//
// UNDERSCORE RULE (Marlena, Nov 17, 2026 — preserving the verified
// Nov 16 dashboard behavior on the bridge side): every filename the
// bridge produces or accepts — temp files, packaged plate names,
// FTPS destinations, subtask_name — must be hyphenated. An underscore
// has broken a slice, a plate, a library entry, and a dispatch before
// (Nov 7 plate-name rule; Nov 16 dashboard auto-rename), so the
// replacement happens AT THE BOUNDARY where a name enters the bridge,
// never downstream where a printer or the dashboard has already seen
// the underscore form. One helper, used by every poller and adapter
// that builds a name, so the rule cannot drift per call site.

namespace C3DBridge;

/// <summary>Hyphenate a name the bridge is about to use: every
/// "_" becomes "-". Idempotent, never throws, never touches the
/// extension or any other character. A name that is already clean
/// comes back unchanged.</summary>
public static class FileNames
{
    public static string Hyphenate(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return name ?? "";
        return name.Replace("_", "-", StringComparison.Ordinal);
    }

    /// <summary>The dispatch naming path (FarmPoller + Worker):
    /// the local temp file for a job, built from the job id and
    /// the dashboard file name, hyphenated end to end. This is
    /// the name the FTPS destination and the start command derive
    /// from (via RepairPlateFileName), so an underscore here can
    /// never reach a printer. Example: job "farm_12" + file
    /// "Pumpkin_Dragon.3mf" → "farm-12-Pumpkin-Dragon.3mf".</summary>
    public static string DispatchTempName(string jobId, string fileName)
        => Hyphenate(jobId) + "-" + Hyphenate(fileName);

    /// <summary>A temp work-folder name for a poller job
    /// ("slice", "blender", "litho", "ocr", "print"): prefix +
    /// hyphenated job id. The underscore that used to join the
    /// prefix to the id is a hyphen now — a work folder is a
    /// filename the bridge produces, so the rule covers it.</summary>
    public static string WorkDirName(string prefix, string jobId)
        => prefix + "-" + Hyphenate(jobId);
}
