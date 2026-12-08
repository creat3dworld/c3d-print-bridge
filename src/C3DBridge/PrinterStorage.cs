// PRINTER STORAGE CLEANUP (Bridge V2b, 2026.1207, CONTRACT.md §F.40).
//
// Warn before a printer's internal storage fills up; prune old
// plates (oldest first, never the currently printing file) when
// nearly full.
//
// Free-space evidence, captured first (Dec 7, 2026, public
// protocol docs — the printers were offline, so no live capture
// was possible):
// - Newer Bambu firmwares (H2D, X1C) report a `storage: {free,
//   total}` block in the `print` push_status, plus an `sdcard`
//   bool and `home_flag` bit 8 (HAS_SDCARD_NORMAL). A P1S/A1
//   with no SD card does not report it. The bridge parses
//   `storage.free` / `storage.total` when present, else the
//   state is `unknown` — a total is never invented.
// - U1: Moonraker `GET /server/files/directory?path=gcodes
//   &extended=false` returns `result.disk_usage.{total, used,
//   free}`. Same rule: present or unknown.
//
// Thresholds (recorded): warn when free is below 10% of the
// total OR below 500 MiB; critical when free is below 5% OR
// below 200 MiB. Printer storage is small (SD cards, not the
// shop PC's drive — the V2a disk-watch 5 GiB / 2 GiB numbers
// do not apply here).
//
// Prune order (recorded): oldest first by the file's modified
// time when the listing carries one (Bambu FTPS long listings
// and Moonraker extended listings do; bare-name listings do
// not — files with no known age prune LAST, after every
// known-old file). Never the currently printing file. The
// newest 5 timelapses are always kept (they are the job media
// §F.45 wants). Pruning stops as soon as free reaches 10% of
// the total, or when the candidates run out — whichever comes
// first. A prune only runs on `critical`, never on `warn`
// (warn is a warning, not a deletion).
//
// Pure logic — the FTPS / Moonraker listing + delete calls live
// in the adapters, the trigger lives in the FarmPoller.

namespace C3DBridge;

public sealed record StorageFile(string Name, long? SizeBytes, DateTimeOffset? Modified, bool IsTimelapse);

public static class PrinterStorage
{
    /// <summary>Warn below this fraction of the total free.</summary>
    public const double WarnFreeFraction = 0.10;

    /// <summary>Warn below this many free bytes, whatever the
    /// fraction.</summary>
    public const long WarnFreeBytes = 500L * 1024 * 1024;

    /// <summary>Critical below this fraction of the total free.</summary>
    public const double CriticalFreeFraction = 0.05;

    /// <summary>Critical below this many free bytes, whatever
    /// the fraction.</summary>
    public const long CriticalFreeBytes = 200L * 1024 * 1024;

    /// <summary>Timelapses always kept, however full the card
    /// is (they are the job media §F.45 wants).</summary>
    public const int KeepNewestTimelapses = 5;

    /// <summary>Storage state from a free/total reading:
    /// "ok" | "warn" | "critical" | "unknown". Unknown when
    /// either figure is missing — never computed from a
    /// guessed total.</summary>
    public static string Evaluate(long? freeBytes, long? totalBytes)
    {
        if (freeBytes is not long free || totalBytes is not long total || total <= 0 || free < 0)
            return "unknown";
        var fraction = (double)free / total;
        if (fraction < CriticalFreeFraction || free < CriticalFreeBytes) return "critical";
        if (fraction < WarnFreeFraction || free < WarnFreeBytes) return "warn";
        return "ok";
    }

    /// <summary>Pick the files to delete to bring free space up
    /// to `targetFreeBytes` (usually 10% of the total).
    /// Oldest first by modified time; files with no known age
    /// go last. Never the currently printing file. Never the
    /// newest KeepNewestTimelapses timelapses. Returns the
    /// victims in deletion order plus the bytes they free.</summary>
    public static (IReadOnlyList<StorageFile> Victims, long FreedBytes) PickPruneVictims(
        IReadOnlyList<StorageFile> files, string? currentlyPrintingFile, long targetFreeBytes, long currentFreeBytes)
    {
        var victims = new List<StorageFile>();
        var freed = 0L;
        if (files is null || files.Count == 0) return (victims, freed);
        var need = targetFreeBytes - currentFreeBytes;
        if (need <= 0) return (victims, freed);
        var printing = (currentlyPrintingFile ?? "").Trim();
        // Newest timelapses are kept: sort timelapses by age
        // (known age first, newest first) and exempt the newest
        // five. Files with no known age count as newest for
        // this purpose — they are never the ones pruned first.
        var timelapses = files.Where(f => f.IsTimelapse).ToList();
        var keepTimelapses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in timelapses
            .OrderByDescending(f => f.Modified ?? DateTimeOffset.MaxValue)
            .Take(KeepNewestTimelapses))
            keepTimelapses.Add(t.Name);
        // Prune order: known age ascending (oldest first),
        // unknown age last.
        var ordered = files
            .Where(f => !keepTimelapses.Contains(f.Name))
            .Where(f => printing.Length == 0 || !string.Equals(f.Name, printing, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Modified ?? DateTimeOffset.MaxValue)
            .ToList();
        foreach (var f in ordered)
        {
            if (freed >= need) break;
            victims.Add(f);
            freed += f.SizeBytes ?? 0;
        }
        return (victims, freed);
    }
}
