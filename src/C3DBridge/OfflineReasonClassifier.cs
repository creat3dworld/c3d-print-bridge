// C3D Print Bridge — offline reason classification
// (2026.1207.1648, CONTRACT.md §F.20).
//
// "Could not reach printer" is not a reason. For each
// unreachable printer the bridge measures WHAT failed and
// reports the observation — never a guess as fact:
//   no_ping      — no ICMP reply (powered off / off the LAN)
//   port_closed  — ping answers but the printer's service port
//                  (8883 Bambu / 7125 Snapmaker) refuses the
//                  connection (on, service down)
//   no_messages  — the port is open but the printer's identity
//                  check gets no report (up, not talking — stuck)
//   unknown      — the checks could not tell (e.g. the printer
//                  answered MQTT but the status still says
//                  offline, or the access code was refused — a
//                  config problem, not a network fault; the
//                  detail says which)
// The classification runs only for printers the tick already
// reports offline (never a printing printer), at most once per
// 5 minutes per printer, on a background task — never on the
// poll path. Probes are injectable for the harness.

using System.Net.NetworkInformation;
using System.Net.Sockets;
using C3DBridge.Printers;

namespace C3DBridge;

public sealed record OfflineClassification(
    string Reason,
    string Detail,
    long ClassifiedUnix,
    string LastSeenIp);

public sealed class OfflineReasonClassifier
{
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromMinutes(5);

    public Func<string, CancellationToken, Task<bool>> Ping { get; set; } = DefaultPingAsync;
    public Func<string, int, CancellationToken, Task<bool>> TcpOpen { get; set; } = DefaultTcpOpenAsync;
    public Func<string, int, string, string, CancellationToken, Task<(bool Identified, string Outcome, string Detail)>> IdentifyBambu { get; set; } = BambuAdapter.TryIdentifyDetailedAsync;
    public Func<string, string?, string?, string?, CancellationToken, Task<string?>> MoonrakerHostname { get; set; } = SnapmakerAdapter.TryGetMoonrakerHostnameAsync;

    private readonly Dictionary<string, OfflineClassification> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Classify one offline printer. Returns the
    /// cached result when it is fresher than RecheckInterval.
    /// Never throws: a probe failure is "unknown" with the
    /// detail, never a crash.</summary>
    public async Task<OfflineClassification> ClassifyAsync(string ip, string type, string? serial,
        string? accessCode, string lastSeenIp, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(serial) ? ip : serial;
        if (_cache.TryGetValue(key, out var cached) &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - cached.ClassifiedUnix < (long)RecheckInterval.TotalSeconds)
            return cached;
        var result = await ClassifyFreshAsync(ip, type, serial, accessCode, lastSeenIp, ct);
        _cache[key] = result;
        return result;
    }

    public OfflineClassification? Cached(string serialOrIp) =>
        _cache.TryGetValue(serialOrIp, out var c) ? c : null;

    private async Task<OfflineClassification> ClassifyFreshAsync(string ip, string type, string? serial,
        string? accessCode, string lastSeenIp, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var isBambu = !string.Equals(type, "snapmaker", StringComparison.OrdinalIgnoreCase);
        var port = isBambu ? 8883 : 7125;
        bool pingOk;
        try { pingOk = await Ping(ip, ct); }
        catch (Exception ex) { return new OfflineClassification("unknown", $"Ping check failed: {ex.Message}", now, lastSeenIp); }
        if (!pingOk)
            return new OfflineClassification("no_ping", $"No ping reply from {ip} (powered off or off the LAN).", now, lastSeenIp);
        bool portOk;
        try { portOk = await TcpOpen(ip, port, ct); }
        catch (Exception ex) { return new OfflineClassification("unknown", $"Port check failed: {ex.Message}", now, lastSeenIp); }
        if (!portOk)
            return new OfflineClassification("port_closed", $"Ping answers but port {port} refuses the connection (printer on, service down).", now, lastSeenIp);
        try
        {
            if (isBambu)
            {
                if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(accessCode))
                    return new OfflineClassification("unknown", $"Port {port} is open but the printer cannot be identified without its serial and access code.", now, lastSeenIp);
                var (_, outcome, detail) = await IdentifyBambu(ip, port, serial, accessCode, ct);
                return outcome switch
                {
                    "verified" => new OfflineClassification("unknown", "Printer answered MQTT and identified, but the status still reports it offline — the status is stale, not the printer.", now, lastSeenIp),
                    "rejected" => new OfflineClassification("unknown", "Printer refused the MQTT access code — a config problem, not a network fault.", now, lastSeenIp),
                    "unreachable" => new OfflineClassification("no_messages", $"MQTT port {port} is open but no report arrived within 6 s (printer up, not talking).", now, lastSeenIp),
                    _ => new OfflineClassification("unknown", detail, now, lastSeenIp),
                };
            }
            var hostname = await MoonrakerHostname(ip, null, null, null, ct);
            return string.IsNullOrWhiteSpace(hostname)
                ? new OfflineClassification("no_messages", $"Moonraker port {port} is open but /printer/info gave no hostname (service up, not answering).", now, lastSeenIp)
                : new OfflineClassification("unknown", "Moonraker answers as this printer, but the status still reports it offline — the status is stale, not the printer.", now, lastSeenIp);
        }
        catch (Exception ex)
        {
            return new OfflineClassification("unknown", $"Identity check failed: {ex.Message}", now, lastSeenIp);
        }
    }

    private static async Task<bool> DefaultPingAsync(string ip, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, 1000, new byte[32]);
            return reply.Status == IPStatus.Success;
        }
        catch { return false; }
    }

    private static async Task<bool> DefaultTcpOpenAsync(string ip, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(ip, port);
            return await Task.WhenAny(connect, Task.Delay(400, ct)) == connect && tcp.Connected;
        }
        catch { return false; }
    }
}
