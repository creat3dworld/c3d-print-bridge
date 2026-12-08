// C3D Print Bridge — disk watch on the shop PC
// (Bridge V2a, 2026.1207, CONTRACT.md §F.35).
//
// THE RULE (Marlena, Dec 7 2026): monitor the drive the
// bridge works on; warn the dashboard before it fills
// up; auto-clean old sliced plates / temp files (oldest
// first, never anything for a live or queued job).
//
// THRESHOLDS (recorded — the brief requires them):
//   - WARN when free space drops below 5 GiB OR below
//     10% of the drive's total capacity (whichever
//     trips first — a small drive warns on percent, a
//     big drive on bytes).
//   - CRITICAL (auto-clean) when free space drops below
//     2 GiB: delete candidate files oldest-first until
//     free space reaches 5 GiB again, or the candidates
//     run out (then the warning says the clean could not
//     reach the target — it never deletes outside the
//     candidate set to force it).
//   - CANDIDATES are only: slice work folders under
//     Config.TempDir (slice-*, blender-*, lithophane-*,
//     plate-cache entries), temp downloads, and rotated
//     bridge logs older than 7 days. NEVER: the live
//     bridge-config.json, the running exe/dlls, the
//     stores (offline-queue / spool-state / print-hours
//     / batch-state / printer-last-known), any file for
//     a LIVE or QUEUED job (the caller passes the
//     protected paths — a plate-cache entry for a queued
//     job is protected by key, a slice work folder for a
//     running slice by name), or anything outside the
//     bridge's own AppDir/TempDir.
//   - The warning rides the status push (top-level
//     disk_free_bytes / disk_total_bytes / disk_state)
//     AND the proposed endpoint farm/disk-watch (with
//     the cleaned list, so the dashboard can show what
//     was deleted). A clean never runs more than once
//     per 10 minutes.
//
// The drive watched is the one holding Config.TempDir —
// the drive the slicer writes to. Pure decision logic
// takes explicit byte counts (harness-testable); the
// DriveInfo read is one small method beside it.
namespace C3DBridge;

/// <summary>One disk snapshot: the drive the bridge
/// works on, as the dashboard sees it.</summary>
public sealed record DiskSnapshot
{
    public required string Drive { get; init; }
    public required long TotalBytes { get; init; }
    public required long FreeBytes { get; init; }
    /// <summary>"ok" | "warn" | "critical" |
    /// "unknown" (the drive could not be read — never a
    /// guessed number).</summary>
    public required string State { get; init; }
    public required string Reason { get; init; }
}

public static class DiskWatch
{
    /// <summary>Warn below 5 GiB free OR below 10% of
    /// total, whichever trips first.</summary>
    public const long WarnFreeBytes = 5L * 1024 * 1024 * 1024;
    public const double WarnFreeFraction = 0.10;
    /// <summary>Auto-clean below 2 GiB free, targeting
    /// 5 GiB free again.</summary>
    public const long CriticalFreeBytes = 2L * 1024 * 1024 * 1024;
    public const long CleanTargetFreeBytes = WarnFreeBytes;
    /// <summary>At most one auto-clean per 10 minutes.</summary>
    public static readonly TimeSpan MinCleanInterval = TimeSpan.FromMinutes(10);

    /// <summary>Decide the disk state from measured
    /// bytes. Total <= 0 = unreadable drive → "unknown",
    /// never a guessed state.</summary>
    public static DiskSnapshot Evaluate(string drive, long totalBytes, long freeBytes)
    {
        if (totalBytes <= 0 || freeBytes < 0)
            return new DiskSnapshot
            {
                Drive = drive, TotalBytes = Math.Max(0, totalBytes), FreeBytes = Math.Max(0, freeBytes),
                State = "unknown",
                Reason = $"The bridge could not read the free space on drive {drive}; disk state unknown, no warning, no cleaning.",
            };
        var freeFraction = (double)freeBytes / totalBytes;
        if (freeBytes < CriticalFreeBytes)
            return new DiskSnapshot
            {
                Drive = drive, TotalBytes = totalBytes, FreeBytes = freeBytes, State = "critical",
                Reason = $"Drive {drive} has {FormatBytes(freeBytes)} free (below the 2 GiB auto-clean line); old sliced plates and temp files will be cleaned oldest-first until 5 GiB is free.",
            };
        if (freeBytes < WarnFreeBytes || freeFraction < WarnFreeFraction)
            return new DiskSnapshot
            {
                Drive = drive, TotalBytes = totalBytes, FreeBytes = freeBytes, State = "warn",
                Reason = $"Drive {drive} has {FormatBytes(freeBytes)} free ({freeFraction:P0} of {FormatBytes(totalBytes)}); below the warn line of 5 GiB or 10%.",
            };
        return new DiskSnapshot
        {
            Drive = drive, TotalBytes = totalBytes, FreeBytes = freeBytes, State = "ok",
            Reason = $"Drive {drive} has {FormatBytes(freeBytes)} free.",
        };
    }

    /// <summary>Pick the auto-clean victims: candidate
    /// files oldest-first, skipping every protected path,
    /// until deleting them would reach the target free
    /// space (or the candidates run out). Returns the
    /// victims in deletion order. Pure — the caller
    /// deletes and measures the result.</summary>
    public static IReadOnlyList<(string Path, long Bytes)> PickCleanVictims(
        IReadOnlyList<(string Path, long Bytes, DateTime ModifiedUtc)> candidates,
        IReadOnlySet<string> protectedPaths,
        long freeBytes)
    {
        var victims = new List<(string, long)>();
        var need = CleanTargetFreeBytes - freeBytes;
        if (need <= 0) return victims;
        foreach (var c in candidates.OrderBy(c => c.ModifiedUtc))
        {
            if (need <= 0) break;
            if (protectedPaths.Contains(c.Path)) continue;
            victims.Add((c.Path, c.Bytes));
            need -= c.Bytes;
        }
        return victims;
    }

    /// <summary>Read the drive holding a directory.
    /// Returns null when the drive cannot be read (the
    /// caller reports "unknown", never a guess).</summary>
    public static DiskSnapshot? ReadForDirectory(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            return Evaluate(drive.Name, drive.TotalSize, drive.TotalFreeSpace);
        }
        catch { return null; }
    }

    public static string FormatBytes(long bytes)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        if (bytes >= gib) return $"{bytes / (double)gib:0.#} GiB";
        if (bytes >= mib) return $"{bytes / (double)mib:0.#} MiB";
        return $"{bytes} B";
    }
}
