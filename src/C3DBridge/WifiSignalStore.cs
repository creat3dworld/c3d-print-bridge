// WI-FI SIGNAL PER PRINTER (Bridge V2b, 2026.1207, CONTRACT.md §F.42).
//
// The status push carries each printer's Wi-Fi signal in dBm —
// where the printer reports it, never invented. The source is
// the SSDP discovery the bridge already runs: Bambu printers
// announce `DevSignal.bambu.com` in their SSDP NOTIFY (parsed
// in Discovery.cs as SsdpPrinter.SignalDbm). A U1 / Moonraker
// printer has no Wi-Fi signal API, so it reports null —
// "unknown", never a number made up for it.
//
// Observations are keyed by serial when known, else by IP
// (the same identity rule the offline-reason classifier uses).
// A signal older than 24 h is stale and reads as unknown — a
// yesterday's signal is worse than none, because the printer
// may have moved or the network may have changed since.
//
// In-memory only: the discovery listener re-hears SSDP every
// few minutes, so a restart re-learns the signal on its own.
// Pure logic — the Worker notes observations from the discovery
// results and overlays the latest value onto the status push.

namespace C3DBridge;

public sealed class WifiSignalStore
{
    /// <summary>Seconds after which a signal observation is
    /// stale and reads as unknown.</summary>
    public const int MaxAgeSeconds = 24 * 3600;

    private readonly Dictionary<string, (int Dbm, long ObservedUnix)> _signals = new(StringComparer.OrdinalIgnoreCase);

    public static string KeyFor(string? serial, string? ip)
    {
        if (!string.IsNullOrWhiteSpace(serial)) return "serial:" + serial.Trim();
        if (!string.IsNullOrWhiteSpace(ip)) return "ip:" + ip.Trim();
        return "";
    }

    public void Note(string? serial, string? ip, int dbm, long nowUnix)
    {
        var key = KeyFor(serial, ip);
        if (key.Length == 0) return;
        _signals[key] = (dbm, nowUnix);
    }

    /// <summary>Latest signal for a printer, or (null, 0) when
    /// never heard or stale. The serial key is tried first,
    /// then the IP key (a printer that moved keeps its serial
    /// signal; a printer with no serial falls back to IP).</summary>
    public (int? Dbm, long ObservedUnix) Get(string? serial, string? ip, long nowUnix)
    {
        foreach (var key in new[] { KeyFor(serial, null), KeyFor(null, ip) })
        {
            if (key.Length == 0) continue;
            if (_signals.TryGetValue(key, out var v) && nowUnix - v.ObservedUnix <= MaxAgeSeconds)
                return (v.Dbm, v.ObservedUnix);
        }
        return (null, 0);
    }
}
