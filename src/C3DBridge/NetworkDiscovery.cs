// C3D Print Bridge — network printer discovery (2026.1207.1648,
// CONTRACT.md §F.18).
//
// The permanent fix for a printer that moves IP (the Dec 7 P2S:
// 10.0.0.125 -> 10.0.0.127, then dark at 09:11 with nobody
// knowing): the bridge finds printers on its own LAN three ways.
//
//   1. SUBNET SCAN: SSDP listen (Bambu announcements, serial /
//      model / firmware as the printer reports them) + TCP probe
//      of 8883 (Bambu MQTT) / 7125 (Snapmaker Moonraker) on every
//      Up /24, in parallel. A found printer matching a KNOWN
//      serial at a NEW IP is a MOVE (IpReconciler verifies by
//      serial and reports printer-moved, §F.2) — never a second
//      printer. An UNKNOWN printer identified by serial (SSDP)
//      or Moonraker hostname is reported as new_printer. A host
//      with only an open port is a candidate — reported as such,
//      never added, never guessed.
//   2. SCAN NOW: dashboard-triggered (farm control `scan_now`,
//      §F.1) or self-test; throttled to one scan per 2 minutes;
//      runs on a background task and never blocks the poll loop
//      or a heartbeat. A scan never interrupts a print: a
//      printing printer is never MQTT-probed, and a move is
//      never applied to one.
//   3. NEW-DEVICE LISTENER: ARP-table diff (new/changed IP+MAC
//      probed singly) + an SSDP listen with M-SEARCH on each
//      listener tick. A new host that identifies as a printer
//      is reported with serial/model/IP/capabilities; the
//      DASHBOARD creates the record from the report — the bridge
//      never writes dashboard records itself.
//
// Reports go to POST farm/printer-discovery (§F.18). The bridge
// reports ONLY printers NOT in its local config; known moves go
// through the existing §F.2 printer-moved path. Findings already
// reported in the last 24 h are not re-sent. A pending report
// retries at most 3 times, then is dropped with a log line; a
// fresh scan always sends a fresh report. Local subnet only;
// never scans outside the LAN. Never throws: every failure is
// logged and the scan reports what it found.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using C3DBridge.Printers;

namespace C3DBridge;

/// <summary>One printer (or candidate host) a scan found. Verdict
/// is "new_printer" (identified by serial) or "candidate" (open
/// port only — never added, never guessed). Evidence names how the
/// match was made ("ssdp", "moonraker_hostname", "tcp_8883_open",
/// "tcp_7125_open").</summary>
public sealed record DiscoveredPrinter(
    string Serial,
    string PrinterType,
    string Ip,
    string? Model,
    string? Name,
    string? Firmware,
    string Evidence,
    string Verdict);

/// <summary>One completed scan, for the report, the log, and the
/// self-test summary. Trigger is "scan_now" | "listener" |
/// "startup" | "self_test".</summary>
public sealed record DiscoveryScanResult(
    string ScanId,
    string Trigger,
    DateTimeOffset Started,
    DateTimeOffset Finished,
    IReadOnlyList<DiscoveredPrinter> Discovered,
    IReadOnlyList<string> KnownSeen,
    IReadOnlyList<string> Subnets);

public sealed class NetworkDiscovery
{
    public static readonly TimeSpan ScanNowThrottle = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ReportDedupeWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan SsdpListenWindow = TimeSpan.FromSeconds(6);
    private const int MaxPendingReports = 3;
    private const int MaxReportAttempts = 3;

    private readonly DashboardClient _dashboard;
    private readonly PrinterRegistry _printers;
    private readonly IpReconciler _reconciler;

    /// <summary>Injectable probes (harness): TCP candidates,
    /// SSDP listen, Bambu identify, Moonraker hostname, ARP
    /// table. Defaults are the real implementations.</summary>
    public Func<CancellationToken, Task<List<Candidate>>> ProbeCandidates { get; set; } = ct => Discovery.ProbeCandidatesAsync();
    public Func<TimeSpan?, CancellationToken, Task<List<SsdpPrinter>>> ListenSsdp { get; set; } = (window, _) => Discovery.ListenSsdpAsync(window);
    public Func<string, int, string, string, CancellationToken, Task<(bool Identified, string Outcome, string Detail)>> IdentifyBambu { get; set; } = BambuAdapter.TryIdentifyDetailedAsync;
    public Func<string, string?, string?, string?, CancellationToken, Task<string?>> MoonrakerHostname { get; set; } = SnapmakerAdapter.TryGetMoonrakerHostnameAsync;
    public Func<CancellationToken, Task<Dictionary<string, string>>> ArpTable { get; set; } = ReadArpTableAsync;

    /// <summary>Latest live statuses (Worker supplies
    /// () => _lastStatuses) so a move is never applied to a
    /// printing printer. Null = no status knowledge; moves
    /// are then verified but a printing printer cannot be
    /// excluded — the reconciler still never probes a printer
    /// the live statuses say is printing.</summary>
    public Func<IReadOnlyDictionary<string, PrinterStatus>>? StatusesProvider { get; set; }

    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private DateTime _lastScanUtc = DateTime.MinValue;
    private DiscoveryScanResult? _lastScan;
    private readonly Dictionary<string, DateTime> _reportedFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(DiscoveryScanResult Result, int Attempts)> _pendingReports = new();
    private Dictionary<string, string> _lastArp = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastListenerUtc = DateTime.MinValue;

    public NetworkDiscovery(DashboardClient dashboard, PrinterRegistry printers, IpReconciler reconciler)
    {
        _dashboard = dashboard;
        _printers = printers;
        _reconciler = reconciler;
    }

    public DiscoveryScanResult? LastScan => _lastScan;
    public DateTime LastScanUtc => _lastScanUtc;

    /// <summary>WI-FI SIGNAL (Bridge V2b, §F.42): the SsdpPrinter
    /// list heard by the most recent SSDP listen (with each
    /// printer's DevSignal dBm), kept so the Worker can overlay
    /// Wi-Fi signal onto the status push — the scan result
    /// itself carries no signal. Empty until the first listen;
    /// set on every listen, even when nothing is heard.</summary>
    public IReadOnlyList<SsdpPrinter> LastHeardSsdp { get; private set; } = Array.Empty<SsdpPrinter>();

    /// <summary>Run one full scan (SSDP + TCP probe in
    /// parallel, classify, report). Never throws; a scan in
    /// progress makes a second caller wait for the gate
    /// instead of scanning twice. Throttled: a scan_now
    /// request inside the throttle window returns null with
    /// the reason — the caller reports that, it does not
    /// scan. Startup/listener/self_test scans ignore the
    /// throttle (they are rate-limited by their own
    /// cadence), but still serialize on the gate.</summary>
    public async Task<(DiscoveryScanResult? Result, string? ThrottledReason)> ScanAsync(string trigger, CancellationToken ct)
    {
        if (string.Equals(trigger, "scan_now", StringComparison.OrdinalIgnoreCase) &&
            DateTime.UtcNow - _lastScanUtc < ScanNowThrottle)
        {
            var wait = ScanNowThrottle - (DateTime.UtcNow - _lastScanUtc);
            return (null, $"A scan ran {Math.Round((DateTime.UtcNow - _lastScanUtc).TotalSeconds)}s ago; Scan now is available again in {Math.Ceiling(wait.TotalSeconds)}s.");
        }
        // One scan at a time: a second caller gets
        // "already running" instead of queueing behind (or
        // stalling) the poll loop. The throttle above covers
        // scan_now repeats; the gate covers overlap.
        if (!await _scanGate.WaitAsync(0, ct))
            return (null, "A network scan is already running; try again when it finishes.");
        try
        {
            var started = DateTimeOffset.UtcNow;
            var scanId = Guid.NewGuid().ToString("N");
            var subnets = Discovery.LocalSubnets();
            // SSDP listen and TCP probe run in parallel: the
            // listen window (6 s) bounds the scan, the probe
            // finishes inside it on a normal LAN.
            var ssdpTask = ListenSsdp(SsdpListenWindow, ct);
            var probeTask = ProbeCandidates(ct);
            await Task.WhenAll(ssdpTask, probeTask);
            var discovered = new List<DiscoveredPrinter>();
            var knownSeen = new List<string>();
            var statuses = StatusesProvider?.Invoke();
            await ClassifySsdpAsync(ssdpTask.Result, discovered, knownSeen, statuses, ct);
            await ClassifyTcpAsync(probeTask.Result, discovered, knownSeen, statuses, ct);
            var result = new DiscoveryScanResult(scanId, trigger, started, DateTimeOffset.UtcNow,
                discovered.OrderBy(d => d.Ip).ToList(), knownSeen.OrderBy(s => s).ToList(), subnets);
            _lastScan = result;
            _lastScanUtc = DateTime.UtcNow;
            await FlushPendingReportsAsync(ct);
            await ReportResultAsync(result, ct);
            Program.Log($"[discovery] Scan '{trigger}' ({scanId[..8]}): {discovered.Count} discovered ({discovered.Count(d => d.Verdict == "new_printer")} new, {discovered.Count(d => d.Verdict == "candidate")} candidate), {knownSeen.Count} known seen, subnets {string.Join(", ", subnets)}.");
            return (result, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>Dashboard-triggered scan (farm control
    /// `scan_now`). Throttle applies; a scan already running
    /// returns null with the reason instead of queueing.</summary>
    public Task<(DiscoveryScanResult? Result, string? ThrottledReason)> ScanNowAsync(CancellationToken ct)
        => ScanAsync("scan_now", ct);

    /// <summary>Listener tick (Worker calls every ~5 min):
    /// ARP-table diff for new/changed hosts, probed singly,
    /// plus one SSDP listen (M-SEARCH solicits replies from
    /// printers that joined since the last tick). A newly
    /// identified printer is reported with trigger
    /// "listener". Never throws; a tick that finds nothing
    /// is a quiet no-op.</summary>
    public async Task ListenerTickAsync(CancellationToken ct)
    {
        try
        {
            if (DateTime.UtcNow - _lastListenerUtc < TimeSpan.FromMinutes(5) && _lastArp.Count > 0) return;
            _lastListenerUtc = DateTime.UtcNow;
            var arp = await ArpTable(ct);
            var fresh = arp.Where(kv => !_lastArp.TryGetValue(kv.Key, out var oldMac) ||
                !string.Equals(oldMac, kv.Value, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key).ToList();
            _lastArp = arp;
            if (fresh.Count == 0)
            {
                // No new host on the wire — still listen once:
                // a printer that joined and left no ARP trace
                // (or whose ARP entry predates the bridge) still
                // answers M-SEARCH.
                var discovered = new List<DiscoveredPrinter>();
                var knownSeen = new List<string>();
                await ListenAndClassifyAsync(discovered, knownSeen, ct);
                if (discovered.Count > 0)
                {
                    var onlyListen = new DiscoveryScanResult(Guid.NewGuid().ToString("N"), "listener",
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, discovered, knownSeen, Discovery.LocalSubnets());
                    _lastScan = onlyListen;
                    await ReportResultAsync(onlyListen, ct);
                }
                return;
            }
            Program.Log($"[discovery] Listener: {fresh.Count} new host(s) on the LAN ({string.Join(", ", fresh)}); probing.");
            var discovered2 = new List<DiscoveredPrinter>();
            var knownSeen2 = new List<string>();
            var statuses = StatusesProvider?.Invoke();
            foreach (var ip in fresh)
                await ClassifyHostAsync(ip, discovered2, knownSeen2, statuses, ct);
            await ListenAndClassifyAsync(discovered2, knownSeen2, ct);
            if (discovered2.Count == 0) return;
            var result = new DiscoveryScanResult(Guid.NewGuid().ToString("N"), "listener",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, discovered2, knownSeen2, Discovery.LocalSubnets());
            _lastScan = result;
            await ReportResultAsync(result, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[discovery] Listener tick failed ({ex.Message}); the tick continues.");
        }
    }

    /// <summary>One SSDP listen (with M-SEARCH solicitation),
    /// classifying anything heard into the caller's lists.
    /// Reports nothing itself; the caller reports once.</summary>
    private async Task ListenAndClassifyAsync(List<DiscoveredPrinter> discovered,
        List<string> knownSeen, CancellationToken ct)
    {
        var heard = await ListenSsdp(SsdpListenWindow, ct);
        // WI-FI SIGNAL (Bridge V2b, §F.42): keep the heard
        // list (with DevSignal dBm) for the Worker's status
        // overlay — the scan result itself carries no signal.
        LastHeardSsdp = heard;
        await ClassifySsdpAsync(heard, discovered, knownSeen, StatusesProvider?.Invoke(), ct);
    }

    private async Task ClassifySsdpAsync(List<SsdpPrinter> heard, List<DiscoveredPrinter> discovered,
        List<string> knownSeen, IReadOnlyDictionary<string, PrinterStatus>? statuses, CancellationToken ct)
    {
        var known = KnownSerials();
        foreach (var p in heard)
        {
            if (string.IsNullOrWhiteSpace(p.Serial)) continue;
            if (known.TryGetValue(p.Serial, out var knownPrinter))
            {
                if (string.Equals(knownPrinter.Ip, p.Ip, StringComparison.OrdinalIgnoreCase))
                {
                    knownSeen.Add(p.Serial);
                    continue;
                }
                // Known serial, new IP: a MOVE, not a new
                // printer. The reconciler verifies by serial
                // and reports printer-moved (§F.2); a printing
                // printer is never probed for it.
                var moved = await _reconciler.ApplyKnownMoveAsync(p.Serial, p.Ip, "ssdp", statuses, ct);
                if (moved) knownSeen.Add(p.Serial);
                else Program.Log($"[discovery] Known printer {p.Serial} heard at new IP {p.Ip} via SSDP, but the move could not be verified; it is not reported as a new printer.");
                continue;
            }
            discovered.Add(new DiscoveredPrinter(p.Serial, "bambu", p.Ip, p.Model, p.Name, p.Firmware, "ssdp", "new_printer"));
        }
    }

    private async Task ClassifyTcpAsync(List<Candidate> candidates, List<DiscoveredPrinter> discovered,
        List<string> knownSeen, IReadOnlyDictionary<string, PrinterStatus>? statuses, CancellationToken ct)
    {
        foreach (var c in candidates)
            await ClassifyHostAsync(c.Ip, discovered, knownSeen, statuses, ct, alreadyProbedPort: c.Port);
    }

    /// <summary>Classify one host: Snapmaker via Moonraker
    /// hostname (identified), Bambu via SSDP serial only —
    /// a TCP-only 8883 host can never be identified (MQTT
    /// identify needs the access code and must never hammer
    /// a possibly-printing printer), so it is a candidate.</summary>
    private async Task ClassifyHostAsync(string ip, List<DiscoveredPrinter> discovered,
        List<string> knownSeen, IReadOnlyDictionary<string, PrinterStatus>? statuses,
        CancellationToken ct, int? alreadyProbedPort = null)
    {
        if (discovered.Any(d => string.Equals(d.Ip, ip, StringComparison.OrdinalIgnoreCase))) return;
        var known = KnownSerials();
        var isKnownIp = known.Values.Any(k => string.Equals(k.Ip, ip, StringComparison.OrdinalIgnoreCase));
        // Snapmaker first: the Moonraker hostname IS the
        // identity (no secret needed, read-only GET).
        string? hostname = null;
        try { hostname = await MoonrakerHostname(ip, null, null, null, ct); } catch { /* not a Moonraker host */ }
        if (!string.IsNullOrWhiteSpace(hostname))
        {
            if (known.TryGetValue(hostname, out var knownSnap))
            {
                if (string.Equals(knownSnap.Ip, ip, StringComparison.OrdinalIgnoreCase)) knownSeen.Add(hostname);
                else
                {
                    var moved = await _reconciler.ApplyKnownMoveAsync(hostname, ip, "moonraker_hostname", statuses, ct);
                    if (moved) knownSeen.Add(hostname);
                }
                return;
            }
            discovered.Add(new DiscoveredPrinter(hostname, "snapmaker", ip, null, null, null, "moonraker_hostname", "new_printer"));
            return;
        }
        // Bambu: only SSDP identifies it. A bare 8883 (or a
        // 7125 that is not Moonraker) is a candidate. A known
        // IP with no identity proof this tick is neither a
        // finding nor a confirmed sighting — it is left
        // alone, never claimed seen.
        if (isKnownIp) return;
        var evidence = alreadyProbedPort == 7125 ? "tcp_7125_open" : "tcp_8883_open";
        discovered.Add(new DiscoveredPrinter("", "unknown", ip, null, null, null, evidence, "candidate"));
    }

    /// <summary>Serial -> (ip, name, type) for every printer
    /// this bridge knows, from the live adapters (SerialKey)
    /// and the stored config (Bambu serial, Snapmaker
    /// Moonraker hostname else serial). One serial maps to
    /// one printer: a serial seen twice is the same physical
    /// printer and is never reported twice.</summary>
    private Dictionary<string, (string Ip, string Name, string Type)> KnownSerials()
    {
        var map = new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in _printers.All)
        {
            var serial = adapter.SerialKey;
            if (!string.IsNullOrWhiteSpace(serial) && !map.ContainsKey(serial))
                map[serial] = (adapter.Ip, adapter.Name, adapter.Type);
        }
        var (loaded, _) = Config.Load();
        if (loaded is not null)
        {
            foreach (var p in loaded.Printers)
            {
                var serial = string.Equals(p.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)
                    ? (!string.IsNullOrWhiteSpace(p.MoonrakerHostname) ? p.MoonrakerHostname : (p.Serial ?? ""))
                    : (p.Serial ?? "");
                if (!string.IsNullOrWhiteSpace(serial) && !map.ContainsKey(serial))
                    map[serial] = (p.Ip, p.Name ?? p.Ip, p.Type ?? "");
            }
        }
        return map;
    }

    private async Task ReportResultAsync(DiscoveryScanResult result, CancellationToken ct)
    {
        // 24 h dedupe: only findings not already reported
        // in the window go on the wire. A repeat scan that
        // finds the same printers sends nothing new — the
        // dashboard already has them (it upserts by serial).
        var now = DateTime.UtcNow;
        var fresh = result.Discovered
            .Where(d => !string.IsNullOrWhiteSpace(d.Serial) &&
                (!_reportedFingerprints.TryGetValue(d.Serial, out var at) || now - at > ReportDedupeWindow))
            .ToList();
        var candidates = result.Discovered.Where(d => string.IsNullOrWhiteSpace(d.Serial)).ToList();
        if (fresh.Count == 0 && candidates.Count == 0)
        {
            Program.Log("[discovery] Scan found nothing new to report (all findings already reported within 24 h).");
            return;
        }
        var toSend = fresh.Concat(candidates).ToList();
        var sent = await _dashboard.ReportPrinterDiscoveryAsync(result with { Discovered = toSend }, ct);
        if (sent)
        {
            foreach (var d in fresh) _reportedFingerprints[d.Serial] = now;
            Program.Log($"[discovery] Reported {toSend.Count} finding(s) to the dashboard (scan {result.ScanId[..8]}).");
            return;
        }
        if (_pendingReports.Count < MaxPendingReports)
            _pendingReports.Add((result with { Discovered = toSend }, 0));
        Program.Log("[discovery] Discovery report did not reach the dashboard; it stays pending (max 3 attempts) and retries on the next scan.");
    }

    private async Task FlushPendingReportsAsync(CancellationToken ct)
    {
        foreach (var (result, attempts) in _pendingReports.ToList())
        {
            if (attempts >= MaxReportAttempts)
            {
                _pendingReports.Remove((result, attempts));
                Program.Log($"[discovery] Dropping pending discovery report for scan {result.ScanId[..8]} after {MaxReportAttempts} attempts; a fresh scan sends a fresh report.");
                continue;
            }
            var sent = await _dashboard.ReportPrinterDiscoveryAsync(result, ct);
            _pendingReports.Remove((result, attempts));
            if (sent)
            {
                foreach (var d in result.Discovered.Where(d => !string.IsNullOrWhiteSpace(d.Serial)))
                    _reportedFingerprints[d.Serial] = DateTime.UtcNow;
            }
            else
            {
                _pendingReports.Add((result, attempts + 1));
            }
        }
    }

    /// <summary>Read the ARP table (Windows `arp -a`) as
    /// IP -> MAC. Never throws; an unreadable table is an
    /// empty table (the SSDP listen still runs).</summary>
    private static async Task<Dictionary<string, string>> ReadArpTableAsync(CancellationToken ct)
    {
        var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("arp", "-a")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return table;
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && IPAddress.TryParse(parts[0], out _) &&
                    System.Text.RegularExpressions.Regex.IsMatch(parts[1], @"^([0-9a-f]{2}[:-]){5}[0-9a-f]{2}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    table[parts[0]] = parts[1].ToLowerInvariant();
            }
        }
        catch { /* no ARP table: SSDP still runs */ }
        return table;
    }
}
