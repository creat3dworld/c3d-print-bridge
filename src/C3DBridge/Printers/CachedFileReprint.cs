// C3D Print Bridge — cached-file reprint by hash (G1),
// 2026.1202.1785-fleet-hub-parity.
//
// THE GAP (fleet-hub-api-vs-bridge-gap-2026-12-02.md, rows
// 4.6l / 4.6c): Fleet Hub lists a printer's cached files
// with hashes and can start a print from a cached hash
// without re-uploading.
//
// WHAT NEITHER PRINTER EXPOSES: no hash comes back from
// either listing. Bambu FTPS LIST returns names + sizes
// only, and Moonraker server/files/list returns name +
// size + modified only — there is no MD5/SHA field on
// either side to compare against. So the "exact hash match"
// in G1 is done against the bridge's OWN upload journal
// (below): the MD5 of the exact bytes THIS bridge uploaded
// under that name on that printer, plus a FRESH live listing
// proving the file is still on the printer at the same byte
// size. A skip needs ALL of it — live name + size match AND
// journal MD5 match. Anything missing, mismatched, or any
// error at all falls back to uploading exactly as today.
// The journal alone never skips an upload (the file could
// have been deleted from the printer since), and the listing
// alone never skips one either (same name + size is not a
// hash — the name+size-only check that previously lived in
// FindCachedFileAsync was replaced by this exact check).
// The local file's plate MD5 still rides the start payload
// (StartPrintAsync, unchanged), as before.
//
// LISTING PRIMITIVES (landed alongside G8): Bambu
// ListCacheFilesAsync (FTPS /cache, CacheFile records) and
// Snapmaker QueryPrinterFilesAsync (Moonraker). This file
// adds only the journal + the exact-match decision on top
// of them; it does not re-list anything itself.
//
// INTERNAL ONLY: no new dashboard wire names. The journal
// file holds only printer serial keys, file names, sizes,
// and hashes — never credentials — and lives beside
// bridge-config.json.

using System.Security.Cryptography;
using System.Text.Json;

namespace C3DBridge.Printers;

/// <summary>G8 + G1: the cached-file reprint decision and the
/// upload-skip check. All of it fail-closed: any doubt
/// returns "upload", never "skip". Never throws.</summary>
internal static class CachedFileReprint
{
    internal static readonly TimeSpan CacheCheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>MD5 (lowercase hex) of a local file, streamed
    /// so a ~90 MB plate is never loaded whole. Null when the
    /// file cannot be read. Never throws.</summary>
    public static string? ComputeFileMd5(string localPath)
    {
        try
        {
            using var md5 = MD5.Create();
            using var stream = File.OpenRead(localPath);
            var hash = md5.ComputeHash(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Pure cache-hit decision (harness-tested): the
    /// local file may skip its upload ONLY when (a) the fresh
    /// live listing still shows the repaired file name at
    /// exactly the local byte size, (b) the upload journal
    /// has an entry for this printer + name whose recorded
    /// size matches AND whose recorded full-file MD5 equals
    /// the local file's MD5, and (c) if the listing entry
    /// itself carries an MD5 (none does today), it also
    /// equals the local MD5. Name comparison is ordinal —
    /// the printer's filesystem is case-sensitive and the
    /// repaired name is exact. Returns the matching listed
    /// file, or null (upload as today).</summary>
    public static CacheFile? FindCacheHit(
        IReadOnlyList<CacheFile> inventory,
        string repairedName,
        long localSize,
        string? localMd5,
        UploadCacheJournal.Entry? journalEntry)
    {
        if (string.IsNullOrEmpty(localMd5) || journalEntry is null)
            return null;
        if (!string.Equals(journalEntry.FileName, repairedName, StringComparison.Ordinal))
            return null;
        if (journalEntry.Size != localSize)
            return null;
        if (string.IsNullOrEmpty(journalEntry.Md5) ||
            !string.Equals(journalEntry.Md5, localMd5, StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var entry in inventory)
        {
            if (!string.Equals(entry.FileName, repairedName, StringComparison.Ordinal))
                continue;
            if (entry.SizeBytes != localSize)
                continue;
            if (!string.IsNullOrEmpty(entry.Md5) &&
                !string.Equals(entry.Md5, localMd5, StringComparison.OrdinalIgnoreCase))
                continue;
            return entry;
        }
        return null;
    }

    /// 2026.1213.2004-send-probe-start-verify: journal-only exact
    /// match for congestion-blocked upload. Listing is FTPS too, so
    /// when upload fails 421/congestion the listing cannot confirm —
    /// but this bridge already uploaded these exact bytes (MD5+size)
    /// to this printer under this name. Starting it needs only MQTT.
    /// If the file was deleted since, printer stays idle and the
    /// start-verify/monitor recovery re-uploads — never a wrong file.
    public static bool JournalExactMatch(IPrinterAdapter adapter, string localPath, string fileName)
    {
        try
        {
            if (adapter is not BambuAdapter) return false;
            var repaired = BambuAdapter.RepairPlateFileName(fileName);
            var entry = UploadCacheJournal.Find(adapter.SerialKey, repaired);
            if (entry is null) return false;
            long size = new FileInfo(localPath).Length;
            var md5 = ComputeFileMd5(localPath);
            return entry.Size == size && !string.IsNullOrEmpty(md5)
                && string.Equals(entry.Md5, md5, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Map a Moonraker file list (U1) onto the shared
    /// inventory shape. Moonraker reports no hash, so Md5 stays
    /// null.</summary>
    public static List<CacheFile> FromPrinterFiles(IReadOnlyList<PrinterFile> files)
    {
        var result = new List<CacheFile>(files.Count);
        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f.Filename))
                continue;
            result.Add(new CacheFile { FileName = f.Filename, SizeBytes = f.Size, Md5 = null });
        }
        return result;
    }

    /// <summary>Record a successful upload in the journal, for
    /// a later reprint to match against. Best-effort and never
    /// throws: a journal failure only means the next identical
    /// print uploads again. plateMd5 is the Bambu plate-gcode
    /// MD5 when known (informational only — the skip decision
    /// uses the full-file MD5); null for U1.</summary>
    public static void RecordUpload(string serialKey, string repairedName, long size, string? fullFileMd5, string? plateMd5)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serialKey) || string.IsNullOrWhiteSpace(repairedName))
                return;
            if (string.IsNullOrEmpty(fullFileMd5))
                return;
            UploadCacheJournal.Record(new UploadCacheJournal.Entry
            {
                SerialKey = serialKey,
                FileName = repairedName,
                Size = size,
                Md5 = fullFileMd5,
                PlateMd5 = string.IsNullOrEmpty(plateMd5) ? null : plateMd5,
                UploadedUtc = DateTime.UtcNow,
            });
        }
        catch
        {
            // Journal is an optimization record, never a gate.
        }
    }

    /// <summary>G1 entry point, called by the dispatch paths
    /// AFTER the dashboard download's SHA-256 verification and
    /// (farm path) AFTER PreSendVerifier — this check never
    /// runs before either, and it never skips either. Returns
    /// (skip, detail): skip true means the file is already on
    /// the printer byte-for-byte (live listing + journal MD5)
    /// and the caller should send the start command for the
    /// cached file WITHOUT uploading; skip false means upload
    /// exactly as today, with the detail saying why (logged
    /// once by the caller). Never throws.</summary>
    public static async Task<(bool Skip, string Detail)> TrySkipUploadAsync(
        IPrinterAdapter adapter, string localPath, string fileName, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                return (false, "cache reprint: local file is missing — uploading as today.");
            long localSize;
            try { localSize = new FileInfo(localPath).Length; }
            catch (Exception ex) { return (false, $"cache reprint: local file size unreadable ({ex.Message}) — uploading as today."); }
            var localMd5 = ComputeFileMd5(localPath);
            if (string.IsNullOrEmpty(localMd5))
                return (false, "cache reprint: local file MD5 unreadable — uploading as today.");

            // CACHE BOUND (2026.1212.1006-x2d-send-serialize-
            // ftps-stall): the journal is checked FIRST. No
            // journal entry for this printer+name means no
            // skip is possible, so NO FTPS listing is spent at
            // all — Dec 12 both X2D sends burned the single
            // FTPS pool on cache lists that could never hit.
            // When a listing IS needed it is bounded at 20 s
            // end to end (pool queue wait included): a cache
            // check must never block an upload for minutes.
            // Timeout = upload as today, exact reason logged.
            string serialKey = adapter.SerialKey;
            string repairedName = adapter is BambuAdapter
                ? BambuAdapter.RepairPlateFileName(fileName)
                : BambuAdapter.SanitizePrinterFileName(fileName);
            var journalFirst = UploadCacheJournal.Find(serialKey, repairedName);
            if (journalFirst is null)
                return (false, $"cache reprint: no upload-journal entry for '{repairedName}' on '{adapter.Name}' — no listing spent, uploading as today.");
            // 2026.1213.2200-ftps-one-session-cached-start: journal-
            // exact bytes + FTPS silenced/congested = start cached
            // via MQTT with ZERO FTPS connects. Before, the listing
            // (FTPS) failed 421, then the upload probe burned
            // another session, and only then cached start ran —
            // the probe cycle kept the slot refused. Exact MD5+
            // size from this bridge's own upload journal; if the
            // file is gone the printer stays idle and start-verify
            // recovery re-uploads. Never a wrong file.
            bool journalExact = journalFirst.Size == localSize
                && string.Equals(journalFirst.Md5, localMd5, StringComparison.OrdinalIgnoreCase);
            if (journalExact && adapter is BambuAdapter bb
                && (FtpsPool.SilenceUntilFor(bb.SerialKey, bb.Name, bb.Ip, bb.LiveIp) is not null
                    || FtpsPool.CongestionActive(bb.Ip, out _)))
                return (true, $"cache reprint: '{repairedName}' exact journal match and FTPS 421-silenced/congested on '{adapter.Name}' — starting cached file via MQTT, no FTPS connect.");
            List<CacheFile> inventory;
            using var cacheCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cacheCts.CancelAfter(CacheCheckTimeout);
            try
            {
            if (adapter is BambuAdapter bambu)
            {
                var files = await bambu.ListCacheFilesAsync(cacheCts.Token, forceRefresh: true);
                if (files is null)
                {
                    // 2026.1213.2200: listing unavailable (421) but
                    // journal-exact — cached MQTT start, no upload
                    // session into the held slot.
                    if (journalExact)
                        return (true, $"cache reprint: '{repairedName}' exact journal match, /cache listing unavailable (FTPS refused) on '{adapter.Name}' — starting cached file via MQTT.");
                    return (false, "cache reprint: /cache listing unavailable — uploading as today.");
                }
                inventory = files;
            }
            else if (adapter is SnapmakerAdapter snap)
            {
                // Force a FRESH list: the 5-minute files cache
                // could still show a file deleted since, and a
                // skip on a stale list would start a missing
                // file instead of uploading it.
                var files = await snap.QueryPrinterFilesAsync(cacheCts.Token, forceRefresh: true);
                if (files is null)
                    return (false, "cache reprint: Moonraker file list unavailable — uploading as today.");
                inventory = FromPrinterFiles(files);
            }
            else
            {
                return (false, $"cache reprint: no cache inventory for adapter type '{adapter.GetType().Name}' — uploading as today.");
            }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, $"cache reprint: check timed out after {CacheCheckTimeout.TotalSeconds:F0}s (listing/pool wait) — uploading as today.");
            }

            var hit = FindCacheHit(inventory, repairedName, localSize, localMd5, journalFirst);
            if (hit is null)
                return (false, $"cache reprint: no exact cache hit for '{repairedName}' ({localSize} bytes, md5 {localMd5[..8]}…) on '{adapter.Name}' — uploading as today.");
            return (true, $"cache reprint: '{repairedName}' ({localSize} bytes, md5 {localMd5[..8]}…) already on '{adapter.Name}' — upload skipped, starting the cached file.");
        }
        catch (Exception ex)
        {
            // Any doubt uploads. A cache check must never fail a job.
            return (false, $"cache reprint: check failed ({ex.Message}) — uploading as today.");
        }
    }
}

/// <summary>The upload journal: what THIS bridge uploaded to
/// which printer, by full-file MD5. Local file only
/// (cache-uploads.json beside bridge-config.json) — never
/// sent to the dashboard, never holding a credential. A
/// corrupt or missing file reads as empty (upload as today);
/// writes are best-effort through a temp file + move. Capped
/// at 200 entries, oldest-uploaded evicted first, so it
/// cannot grow without bound. Thread-safe: dispatch paths
/// can run concurrently.</summary>
internal static class UploadCacheJournal
{
    public sealed record Entry
    {
        public string SerialKey { get; init; } = "";
        public string FileName { get; init; } = "";
        public long Size { get; init; }
        public string Md5 { get; init; } = "";
        public string? PlateMd5 { get; init; }
        public DateTime UploadedUtc { get; init; }
    }

    private const int MaxEntries = 200;
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // Test seam: the harness sets this to a temp path so the
    // real bridge install dir is never touched by a test run.
    // Production never sets it — the journal lives beside
    // bridge-config.json.
    internal static string? JournalPathOverride { get; set; }

    internal static string JournalPath =>
        JournalPathOverride ?? Path.Combine(Config.AppDir, "cache-uploads.json");

    public static Entry? Find(string serialKey, string fileName)
    {
        try
        {
            foreach (var e in Load())
            {
                if (string.Equals(e.SerialKey, serialKey, StringComparison.Ordinal) &&
                    string.Equals(e.FileName, fileName, StringComparison.Ordinal))
                    return e;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static void Record(Entry entry)
    {
        try
        {
            lock (Lock)
            {
                var entries = Load();
                entries.RemoveAll(e =>
                    string.Equals(e.SerialKey, entry.SerialKey, StringComparison.Ordinal) &&
                    string.Equals(e.FileName, entry.FileName, StringComparison.Ordinal));
                entries.Add(entry);
                entries.Sort((a, b) => a.UploadedUtc.CompareTo(b.UploadedUtc));
                while (entries.Count > MaxEntries)
                    entries.RemoveAt(0);
                Save(entries);
            }
        }
        catch
        {
            // Best-effort only; a failed record just uploads next time.
        }
    }

    private static List<Entry> Load()
    {
        try
        {
            var path = JournalPath;
            if (!File.Exists(path))
                return new List<Entry>();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<Entry>>(json, JsonOptions) ?? new List<Entry>();
        }
        catch
        {
            // Corrupt journal reads as empty — never block a print.
            return new List<Entry>();
        }
    }

    private static void Save(List<Entry> entries)
    {
        var path = JournalPath;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }
}
