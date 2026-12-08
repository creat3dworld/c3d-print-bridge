using System.Text.Json;
using System.Text.Json.Serialization;

// TIMELAPSE PER PRINT (Bridge V2b, 2026.1207, CONTRACT.md §F.45).
//
// Fetch the printer's own timelapse for each finished print and
// attach it to the job record. Bounded storage — retention rule
// recorded below.
//
// How a timelapse comes to exist: the bridge sends
// `timelapse: 1` in the Bambu project_file command (BambuAdapter.
// StartPrint — it was 0 before this build, so no timelapse was
// ever produced). Bambu's `print.ipcam.timelapse` field reports
// `enable` / `disable` for the printer's own setting; the send
// flag is what matters for a bridge-started print, and it is
// recorded per job. A U1 has no standard timelapse source, so
// it records `not_produced` — never a faked frame.
//
// Matching a file to a job: the FTPS LIST the bridge can run
// carries no timestamps (FtpEntry is name + size only), and the
// timelapse filename scheme is not established from any source
// the bridge has read — so the match is by elimination, and the
// rule is stated plainly: at finish, list /timelapse/, exclude
// every file already attached to an earlier job, and take the
// LARGEST remaining file. A timelapse is far bigger than any
// stray file on the card, and a file is never attached twice.
// The attached filename travels with the report, so the
// dashboard shows exactly what was attached and a wrong pick
// is visible, not silent.
//
// Upload bound (recorded): the timelapse rides the proposed
// `farm/job-media` endpoint as base64, like the bed snapshot —
// but a timelapse can be tens of megabytes, so files over
// 25 MiB are NOT uploaded. They are reported metadata-only
// (filename, size, SHA-256) with status `too_large`; the file
// itself stays in the local cache below for the operator to
// fetch. The 25 MiB cap is the dashboard's unknown upload
// limit being respected rather than tested with a 100 MB POST.
//
// Local retention (recorded): the fetched files live under
// Config.TempDir/timelapses/, at most the LAST 5 files and at
// most 500 MB total, LRU eviction oldest-first. A file for a
// live or queued job is never evicted (the retention sweep
// only runs on finished jobs' files).
//
// Pure logic + persisted attach record — the FTPS list /
// download / report calls live in the FarmPoller.

namespace C3DBridge;

public static class TimelapseStore
{
    /// <summary>Files over this size are reported metadata-only,
    /// never uploaded as base64.</summary>
    public const long MaxUploadBytes = 25L * 1024 * 1024;

    /// <summary>Local timelapse cache keeps at most this many
    /// files.</summary>
    public const int MaxFiles = 5;

    /// <summary>Local timelapse cache keeps at most this many
    /// bytes in total.</summary>
    public const long MaxTotalBytes = 500L * 1024 * 1024;

    public const string NotProduced = "not_produced";
    public const string Attached = "attached";
    public const string TooLarge = "too_large";
    public const string Failed = "failed";

    /// <summary>Pick the timelapse file for a finished job:
    /// the largest file on the card that has not already been
    /// attached to an earlier job. Null when no unattached
    /// file exists (the printer produced none).</summary>
    public static StorageFile? PickCandidate(IReadOnlyList<StorageFile>? files, IReadOnlySet<string> attachedNames)
    {
        if (files is null || files.Count == 0) return null;
        return files
            .Where(f => !attachedNames.Contains(f.Name))
            .OrderByDescending(f => f.SizeBytes ?? 0)
            .FirstOrDefault();
    }

    /// <summary>Files to evict from the local timelapse cache
    /// to get back under the retention bounds. Oldest
    /// (by last write) first; never a file named in
    /// `protectedNames` (a live or queued job's file) — but a
    /// protected file still counts toward the bounds, so a
    /// cache of 1 protected + 5 others (6 total) still evicts
    /// one unprotected file.</summary>
    public static IReadOnlyList<string> PickEvictions(
        IReadOnlyList<(string Name, long SizeBytes, DateTime LastWriteUtc)> files,
        IReadOnlySet<string> protectedNames)
    {
        var victims = new List<string>();
        var ordered = files.Where(f => !protectedNames.Contains(f.Name)).OrderBy(f => f.LastWriteUtc).ToList();
        var total = files.Sum(f => f.SizeBytes);
        var count = files.Count;
        var index = 0;
        while ((count - victims.Count > MaxFiles || total > MaxTotalBytes) && index < ordered.Count)
        {
            var f = ordered[index++];
            victims.Add(f.Name);
            total -= f.SizeBytes;
        }
        return victims;
    }
}

/// <summary>Persisted attach record: which timelapse filenames
/// were already attached to a job, per printer. Lives in
/// timelapse-state.json next to bridge-config.json so a bridge
/// restart never re-attaches the same file to the next job.
/// Never throws; a corrupt file starts empty.</summary>
public sealed class TimelapseAttachStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "timelapse-state.json");
    public static TimelapseAttachStore ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private sealed record AttachedFile(
        [property: JsonPropertyName("file")] string File,
        [property: JsonPropertyName("job_id")] string JobId,
        [property: JsonPropertyName("attached_unix")] long AttachedUnix);

    private readonly string _path;
    private readonly Dictionary<string, List<AttachedFile>> _attached = new(StringComparer.OrdinalIgnoreCase);

    public TimelapseAttachStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<AttachedFile>>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _attached[k] = v;
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
    }

    public IReadOnlySet<string> AttachedNames(string printerKey) =>
        _attached.TryGetValue(printerKey ?? "", out var list)
            ? list.Select(a => a.File).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void MarkAttached(string printerKey, string fileName, string jobId, long nowUnix)
    {
        if (string.IsNullOrWhiteSpace(printerKey) || string.IsNullOrWhiteSpace(fileName)) return;
        if (!_attached.TryGetValue(printerKey, out var list))
            _attached[printerKey] = list = new List<AttachedFile>();
        if (list.Any(a => string.Equals(a.File, fileName, StringComparison.OrdinalIgnoreCase))) return;
        list.Add(new AttachedFile(fileName, jobId ?? "", nowUnix));
        try { File.WriteAllText(_path, JsonSerializer.Serialize(_attached, JsonOptions)); }
        catch { /* best effort — the in-memory record still holds for this run */ }
    }
}
