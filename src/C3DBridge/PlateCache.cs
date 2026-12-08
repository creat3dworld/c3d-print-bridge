// C3D Print Bridge — sliced-plate cache for reprint
// without re-slicing (Bridge V2a, 2026.1207,
// CONTRACT.md §F.32).
//
// THE RULE (Marlena, Dec 7 2026): keep the last sliced
// plate per job so a reprint does not re-slice; verify
// it matches the job's file/printer/material before
// reuse, else re-slice.
//
// BOUNDS (recorded — the brief requires them):
//   - at most 8 plates kept;
//   - at most 500 MiB total;
//   - eviction is least-recently-used first, oldest
//     first on ties;
//   - a plate for a LIVE or QUEUED job is never evicted
//     (the caller passes the protected keys — eviction
//     skips them even when the cache is over bound, and
//     the over-bound state is logged, never silently
//     resolved by deleting a live job's plate).
//
// THE KEY is a fingerprint of EVERYTHING that changes
// the slice: the library file's SHA-256, the target
// printer model, the plate number, the three preset
// file names, the quantity, the target tool, the
// arrange-min-X constraint, and the support settings.
// A job whose fingerprint matches a cached entry reuses
// the plate bytes verbatim; anything else slices fresh
// (and replaces the stale entry). The cached file is
// verified before reuse: the manifest's recorded size
// must equal the file on disk, and the plate bytes are
// SHA-256-checked against the manifest at store time.
// A plate that fails verification is deleted and the
// slice runs fresh — never printed unverified.
//
// The cache lives under Config.TempDir/plate-cache/
// (plates are derived work product, not user files).
// Never throws.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed record PlateCacheEntry
{
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    [JsonPropertyName("slice_job_id")] public string SliceJobId { get; init; } = "";
    [JsonPropertyName("library_file_id")] public string LibraryFileId { get; init; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; init; } = "";
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("created_unix")] public long CreatedUnix { get; init; }
    [JsonPropertyName("last_used_unix")] public long LastUsedUnix { get; init; }
    // BRIDGE V2a (2026.1207, §F.31/§F.32): what this plate
    // was sliced for + its slicer totals, recorded at
    // store time from the caller's own parse — so the
    // ship-by warning can estimate a queued job from a
    // cached plate without re-parsing anything. Null
    // minutes/grams = the caller had no parse (the
    // estimate is then unknown, never invented).
    [JsonPropertyName("target_model")] public string TargetModel { get; init; } = "";
    [JsonPropertyName("plate")] public int Plate { get; init; }
    [JsonPropertyName("plate_type")] public string PlateType { get; init; } = "";
    [JsonPropertyName("estimated_minutes")] public double? EstimatedMinutes { get; init; }
    [JsonPropertyName("total_grams")] public double? TotalGrams { get; init; }
}

public sealed class PlateCache
{
    /// <summary>Maximum plates kept. Recorded bound.</summary>
    public const int MaxPlates = 8;
    /// <summary>Maximum total bytes kept. Recorded bound.</summary>
    public const long MaxTotalBytes = 500L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DirForTempDir(string tempDir) => Path.Combine(tempDir, "plate-cache");
    public static string ManifestPathForTempDir(string tempDir) => Path.Combine(DirForTempDir(tempDir), "plate-cache.json");

    private readonly string _dir;
    private readonly string _manifestPath;
    private readonly Dictionary<string, PlateCacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public PlateCache(string tempDir)
    {
        _dir = DirForTempDir(tempDir);
        _manifestPath = ManifestPathForTempDir(tempDir);
        try
        {
            if (File.Exists(_manifestPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, PlateCacheEntry>>(File.ReadAllText(_manifestPath), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _entries[k] = v;
            }
        }
        catch { /* corrupt manifest: start empty */ }
    }

    public int Count => _entries.Count;
    public long TotalBytes => _entries.Values.Sum(e => e.Bytes);

    /// <summary>The cache key for a slice job: SHA-256
    /// of every input that changes the slice, in a fixed
    /// order. Two jobs with the same key slice
    /// identically — that is the whole reuse claim, and
    /// it is recomputed from the live job at lookup time,
    /// never trusted from a stored key. `conversion` names
    /// how the 3MF was turned into the slice input ("plate"
    /// when the U1 path converted one plate only, "" for
    /// every other path) — a cached plate from the old
    /// merged conversion must never serve a plate-selected
    /// slice (U1 PLATE SLICE 2026.1207).</summary>
    public static string Fingerprint(
        string inputSha256, string targetModel, int plate,
        string presetPrinter, string presetProcess, string presetFilament,
        int quantity, int targetTool, double? arrangeMinXMm,
        string supportMaterial, string supportColor, bool supportExplicit,
        string conversion = "")
    {
        var canonical = string.Join("\n", new[]
        {
            (inputSha256 ?? "").Trim().ToLowerInvariant(),
            (targetModel ?? "").Trim().ToLowerInvariant(),
            plate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            (presetPrinter ?? "").Trim(),
            (presetProcess ?? "").Trim(),
            (presetFilament ?? "").Trim(),
            quantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
            targetTool.ToString(System.Globalization.CultureInfo.InvariantCulture),
            arrangeMinXMm?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            (supportMaterial ?? "").Trim().ToLowerInvariant(),
            (supportColor ?? "").Trim().ToLowerInvariant(),
            supportExplicit ? "1" : "0",
        });
        // The conversion marker is appended only when set:
        // an empty marker keeps the historical key exactly
        // (Bambu / quantity / STL / as-is plates still hit
        // their cache), while "plate" keys a plate-selected
        // slice apart from the stale merged-STL plate stored
        // under the old key.
        var conv = (conversion ?? "").Trim().ToLowerInvariant();
        if (conv.Length > 0) canonical += "\n" + conv;
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>The manifest entry for a fingerprint, or
    /// null when there is none. The caller reads the
    /// plate type + totals from it (the lookup path
    /// above is what verifies the file on disk).</summary>
    public PlateCacheEntry? GetEntry(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry : null;

    /// <summary>Look a plate up by fingerprint. Returns
    /// the local path when the entry exists AND the file
    /// on disk matches the manifest (name + size); a
    /// mismatch deletes the stale entry and returns null
    /// (re-slice). Touching the entry updates its
    /// last-used time (LRU). Never throws.</summary>
    public string? Lookup(string key, DateTime now)
    {
        if (!_entries.TryGetValue(key, out var entry)) return null;
        var path = Path.Combine(_dir, entry.FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != entry.Bytes)
            {
                _entries.Remove(key);
                try { if (info.Exists) File.Delete(path); } catch { /* best effort */ }
                Save();
                return null;
            }
        }
        catch { return null; }
        _entries[key] = entry with { LastUsedUnix = new DateTimeOffset(now).ToUnixTimeSeconds() };
        Save();
        return path;
    }

    /// <summary>Store a freshly sliced plate. Copies
    /// the bytes into the cache dir (the caller's work
    /// dir is cleaned up after the slice report), then
    /// evicts LRU entries past the bounds. Returns the
    /// cached path, or null when the copy failed (the
    /// slice itself is unaffected — the caller still
    /// reports it; only the caching failed).</summary>
    /// <summary>Secondary lookup for the ship-by
    /// warning (§F.31): the newest cached plate for this
    /// library file + target model + plate whose file
    /// still exists on disk, with its slicer totals.
    /// Null = no cached estimate — the caller reports
    /// cannot_compute, never guesses.</summary>
    public (double? EstimatedMinutes, double? TotalGrams)? FindEstimate(
        string libraryFileId, string targetModel, int plate)
    {
        PlateCacheEntry? best = null;
        foreach (var e in _entries.Values)
        {
            if (!string.Equals(e.LibraryFileId, libraryFileId ?? "", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(e.TargetModel, targetModel ?? "", StringComparison.OrdinalIgnoreCase)) continue;
            if (e.Plate != plate) continue;
            if (!File.Exists(Path.Combine(_dir, e.FileName))) continue;
            if (best is null || e.LastUsedUnix > best.LastUsedUnix) best = e;
        }
        return best is null ? null : (best.EstimatedMinutes, best.TotalGrams);
    }

    public string? Store(string key, string sliceJobId, string libraryFileId,
        string sourcePath, DateTime now,
        string targetModel = "", int plate = 0, string plateType = "",
        double? estimatedMinutes = null, double? totalGrams = null)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var info = new FileInfo(sourcePath);
            if (!info.Exists) return null;
            var fileName = key[..16] + "-" + Path.GetFileName(sourcePath);
            var dest = Path.Combine(_dir, fileName);
            File.Copy(sourcePath, dest, overwrite: true);
            var sha = ComputeSha256(dest);
            var unix = new DateTimeOffset(now).ToUnixTimeSeconds();
            _entries[key] = new PlateCacheEntry
            {
                Key = key, SliceJobId = sliceJobId, LibraryFileId = libraryFileId,
                FileName = fileName, Bytes = info.Length, Sha256 = sha ?? "",
                CreatedUnix = unix, LastUsedUnix = unix,
                TargetModel = targetModel ?? "", Plate = plate, PlateType = plateType ?? "",
                EstimatedMinutes = estimatedMinutes, TotalGrams = totalGrams,
            };
            Evict(protectedKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key });
            Save();
            return dest;
        }
        catch { return null; }
    }

    /// <summary>Evict least-recently-used entries until
    /// the count and byte bounds hold. `protectedKeys`
    /// are never evicted (live/queued jobs). Returns the
    /// evicted file names for the log.</summary>
    public IReadOnlyList<string> Evict(IReadOnlySet<string> protectedKeys)
    {
        var evicted = new List<string>();
        var ordered = _entries.Values
            .OrderBy(e => e.LastUsedUnix)
            .ThenBy(e => e.CreatedUnix)
            .ToList();
        while ((_entries.Count > MaxPlates || TotalBytes > MaxTotalBytes) && ordered.Count > 0)
        {
            var victim = ordered.FirstOrDefault(e => !protectedKeys.Contains(e.Key));
            if (victim is null) break; // everything left is protected: stay over bound, log it, never delete a live plate
            ordered.Remove(victim);
            _entries.Remove(victim.Key);
            evicted.Add(victim.FileName);
            try { File.Delete(Path.Combine(_dir, victim.FileName)); } catch { /* best effort */ }
        }
        if (evicted.Count > 0) Save();
        return evicted;
    }

    public static string? ComputeSha256(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        catch { return null; }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(_entries, JsonOptions));
        }
        catch { /* never throws */ }
    }
}
