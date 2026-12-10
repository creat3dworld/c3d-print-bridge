// C3D Print Bridge — persisted active-farm state (BRIDGE-ERRORS
// PERMANENT FIXES, 2026.1210.2240, B12).
//
// _activeFarm / PrintConfirmed live only in memory, so a bridge
// kill/restart between print end and the next poll loses the
// completion (Dec 7: the bridge wedged and was watchdog-killed
// 3 times while alphabet-stamps was finishing, and the dashboard
// kept showing it printing). This store persists the active farm
// job per printer (job id, title, print-confirmed) to
// farm-active.json next to bridge-config.json, so the poller can
// resume monitoring after a restart and re-send a finish the
// printer already reached. Never throws; a corrupt file loads
// as empty. Written only when the set changes.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed record PersistedFarmActive(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("printer")] string Printer,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("print_confirmed")] bool PrintConfirmed,
    [property: JsonPropertyName("updated_unix")] long UpdatedUnix);

public sealed class FarmActiveStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "farm-active.json");
    public static FarmActiveStore ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private readonly string _path;
    private Dictionary<string, PersistedFarmActive> _entries = new(StringComparer.OrdinalIgnoreCase);
    private string _lastSavedJson = "";

    public FarmActiveStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, PersistedFarmActive>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null) _entries = loaded;
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
        _lastSavedJson = Serialize();
    }

    public IReadOnlyDictionary<string, PersistedFarmActive> All => _entries;

    public void Record(string printer, string jobId, string title, bool printConfirmed)
    {
        if (string.IsNullOrWhiteSpace(printer) || string.IsNullOrWhiteSpace(jobId)) return;
        _entries[printer] = new PersistedFarmActive(jobId, printer, title ?? "", printConfirmed,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        SaveIfChanged();
    }

    public void Remove(string printer)
    {
        if (string.IsNullOrWhiteSpace(printer)) return;
        if (_entries.Remove(printer)) SaveIfChanged();
    }

    private string Serialize() => JsonSerializer.Serialize(_entries, JsonOptions);

    private void SaveIfChanged()
    {
        var json = Serialize();
        if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal)) return;
        try
        {
            File.WriteAllText(_path, json);
            _lastSavedJson = json;
        }
        catch { /* a failed save keeps the in-memory state */ }
    }
}
