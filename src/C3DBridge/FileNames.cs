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

    /// <summary>SKU sliced filename (2026.1213.0948): base is
    /// SKU, else source filename, else original base. Safe
    /// chars only [A-Za-z0-9.-], underscores and every other
    /// unsafe char become hyphens (consistent), runs collapse,
    /// extension preserved incl .gcode.3mf.</summary>
    public static string SkuFileName(string? sku, string? fallbackName, string originalName)
    {
        var ext = "";
        var lower = (originalName ?? "").ToLowerInvariant();
        if (lower.EndsWith(".gcode.3mf")) ext = ".gcode.3mf";
        else if (lower.EndsWith(".gcode")) ext = ".gcode";
        else if (lower.EndsWith(".3mf")) ext = ".3mf";
        else {
            var dot = (originalName ?? "").LastIndexOf('.');
            if (dot > 0) ext = originalName![dot..].ToLowerInvariant();
        }
        string Clean(string? s) {
            var chars = (s ?? "").Trim().Select(c =>
                (c>='A'&&c<='Z')||(c>='a'&&c<='z')||(c>='0'&&c<='9')||c=='.' ? c : '-').ToArray();
            var v = new string(chars);
            while (v.Contains("--")) v = v.Replace("--","-");
            return v.Trim('-','.',' ');
        }
        var baseName = Clean(sku);
        if (baseName.Length == 0) {
            var fb = (fallbackName ?? "").Trim();
            foreach (var srcExt in new[] { ".gcode.3mf", ".3mf", ".stl", ".gcode", ".obj", ".step", ".stp" })
                if (fb.EndsWith(srcExt, StringComparison.OrdinalIgnoreCase)) { fb = fb[..^srcExt.Length]; break; }
            baseName = Clean(fb);
        }
        if (baseName.Length == 0) {
            var orig = originalName ?? "";
            if (ext.Length>0 && orig.Length>ext.Length) orig = orig[..^ext.Length];
            baseName = Clean(orig);
        }
        if (baseName.Length == 0) baseName = "sliced-file";
        if (baseName.Length > 120) baseName = baseName[..120].Trim('-','.');
        return baseName + ext;
    }
}
