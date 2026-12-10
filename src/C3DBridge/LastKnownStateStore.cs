// C3D Print Bridge — last-known printer state (2026.1207.1648,
// CONTRACT.md §F.21).
//
// "Firmware: Unknown" after every restart, and a stale IP shown
// as if it were live, are both the same gap: the bridge forgot
// what it knew. This store persists, per printer serial, the
// last LIVE firmware version + IP + filament slots, with the
// Unix time they were last seen. It survives bridge restarts
// (JSON next to bridge-config.json, never inside it). The
// dashboard shows these values LABELED with their last-seen
// time — stale is never presented as live. Only live
// observations are ever written: an offline tick never
// overwrites a last-known value, and a blank live field never
// clears a stored one. Never throws: a corrupt file loads as
// empty and is rewritten on the next save.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed record LastKnownFilament(
    [property: JsonPropertyName("slot")] string Slot,
    [property: JsonPropertyName("material")] string Material,
    [property: JsonPropertyName("color")] string Color);

public sealed record LastKnownPrinterState(
    [property: JsonPropertyName("firmware")] string Firmware,
    [property: JsonPropertyName("ip")] string Ip,
    [property: JsonPropertyName("filaments")] IReadOnlyList<LastKnownFilament> Filaments,
    [property: JsonPropertyName("last_seen_unix")] long LastSeenUnix);

public sealed class LastKnownStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan MinSaveInterval = TimeSpan.FromMinutes(5);

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "printer-last-known.json");

    private readonly string _path;
    private readonly Dictionary<string, LastKnownPrinterState> _states = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;

    public static LastKnownStateStore ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    public LastKnownStateStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, LastKnownPrinterState>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _states[k] = v;
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
    }

    public LastKnownPrinterState? Get(string serial) =>
        string.IsNullOrWhiteSpace(serial) ? null : _states.TryGetValue(serial, out var s) ? s : null;

    public IReadOnlyDictionary<string, LastKnownPrinterState> All => _states;

    /// <summary>Last-seen time per serial (only entries
    /// that were ever seen live), for seeding the offline
    /// alert tracker after a restart.</summary>
    public IReadOnlyDictionary<string, DateTime> LastSeenBySerial()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serial, st) in _states)
        {
            if (st.LastSeenUnix > 0)
                map[serial] = DateTimeOffset.FromUnixTimeSeconds(st.LastSeenUnix).UtcDateTime;
        }
        return map;
    }

    /// <summary>Feed one live status. Only a non-offline
    /// printer with a serial updates the store; blank live
    /// fields keep the stored value. Persists at most once
    /// per 5 minutes (in-memory state is always current).</summary>
    public void Feed(PrinterStatus status, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(status.Serial)) return;
        if (string.Equals(status.State, "offline", StringComparison.OrdinalIgnoreCase)) return;
        var prev = Get(status.Serial);
        var firmware = string.IsNullOrWhiteSpace(status.FirmwareVersion) ? (prev?.Firmware ?? "") : status.FirmwareVersion;
        var ip = string.IsNullOrWhiteSpace(status.Ip) ? (prev?.Ip ?? "") : status.Ip;
        IReadOnlyList<LastKnownFilament> filaments = prev?.Filaments ?? Array.Empty<LastKnownFilament>();
        if (status.Ams is { Known: true } && status.Ams.Slots.Count > 0)
        {
            filaments = status.Ams.Slots
                .Where(s => !string.IsNullOrWhiteSpace(s.Material) || !string.IsNullOrWhiteSpace(s.Color))
                .Select(s => new LastKnownFilament(s.Slot, s.Material ?? "", s.Color ?? ""))
                .ToList();
            if (filaments.Count == 0) filaments = prev?.Filaments ?? Array.Empty<LastKnownFilament>();
        }
        var next = new LastKnownPrinterState(firmware, ip, filaments, new DateTimeOffset(nowUtc).ToUnixTimeSeconds());
        if (prev is not null && prev.Firmware == next.Firmware && prev.Ip == next.Ip &&
            prev.Filaments.SequenceEqual(next.Filaments))
        {
            // Only the timestamp moved: keep it in memory,
            // persist on the normal 5-minute cadence.
            _states[status.Serial] = next;
            _dirty = true;
        }
        else
        {
            _states[status.Serial] = next;
            _dirty = true;
        }
        if (_dirty && nowUtc - _lastSaveUtc >= MinSaveInterval) Save(nowUtc);
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B8a): record the host live MQTT reports actually came
    /// from (BambuAdapter.NoteReportAddress). Only the IP
    /// changes — firmware/filaments are preserved — and a
    /// changed IP is saved immediately, not on the 5-minute
    /// cadence, so a restart right after a printer move keeps
    /// the live address. Never throws.</summary>
    public void RecordLiveIp(string? serial, string ip, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(ip)) return;
        var prev = Get(serial);
        if (prev is not null && string.Equals(prev.Ip, ip, StringComparison.OrdinalIgnoreCase)) return;
        var next = new LastKnownPrinterState(prev?.Firmware ?? "", ip, prev?.Filaments ?? Array.Empty<LastKnownFilament>(),
            new DateTimeOffset(nowUtc).ToUnixTimeSeconds());
        _states[serial!] = next;
        _dirty = true;
        Save(nowUtc);
    }

    /// <summary>Write the file now (best effort, never
    /// throws). Called on the 5-minute cadence above and by
    /// the worker shutdown path.</summary>
    public void Save(DateTime nowUtc)
    {
        if (!_dirty) return;
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_states, JsonOptions));
            _dirty = false;
            _lastSaveUtc = nowUtc;
        }
        catch { /* a failed save keeps the in-memory state; retry next time */ }
    }
}
