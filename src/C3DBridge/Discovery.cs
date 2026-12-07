// C3D Print Bridge — opt-in LAN probe (--discover).
//
// Finds printer candidates on the PC's own subnet by attempting
// short TCP connections to the two ports this bridge speaks:
//   8883  — Bambu local MQTT
//   7125  — Snapmaker Moonraker
// A reachable port is a CANDIDATE, not a confirmed printer: the
// output is suggested config lines for the owner to review and add
// by hand. Discovery never edits the config file itself, and it
// never runs unless the owner asks for it (it scans her own LAN
// only — the subnet derived from the PC's own IP address).
//
// Deliberately NOT implemented: the Fleet Hub port-3002 scan.
// No public source documents what bytes the Hub sends to TCP/TLS
// 3002 or what the printer answers — the Hub does that probe
// internally and the demo only calls the Hub's HTTP endpoint
// (device_scan.py). A bare TCP connect to 3002 would report
// nothing richer than the 8883 probe already does, so it is
// left out rather than guessed.
//
// SSDP (gap G7, 3.1) IS implemented below: a passive listener
// on UDP 1990/2021 for the printers' own NOTIFY announcements
// (239.255.255.250), plus one soliciting M-SEARCH. Verified
// shapes: Bambu Wiki "Printer Network Ports" (device discovering
// uses SSDP multicast/broadcast on 1990/2021, Cloud/LAN mode),
// and verbatim packet captures (NT:
// urn:bambulab-com:device:3dprinter:1, USN = serial, Location =
// IP, DevModel/DevName/DevSignal/DevConnect/DevBind/DevVersion
// .bambu.com headers). Bambu Studio itself listens on UDP 2021
// for these announcements.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace C3DBridge;

public sealed record Candidate(string Ip, int Port, string Kind);

/// <summary>One Bambu printer heard via SSDP. Every field after Ip
/// is what the printer itself reported in its announcement, or
/// null when it reported nothing for that field — nothing here is
/// inferred or defaulted.</summary>
public sealed record SsdpPrinter(string Ip, string? Serial, string? Model, string? Name, string? Firmware, string? Connect, string? Bind, int? SignalDbm);

public static class Discovery
{
    /// <summary>Probe the PC's own /24 subnet and return raw
    /// candidates. A reachable port is a CANDIDATE, not a confirmed
    /// printer. Returns an empty list (never null) when nothing is
    /// found or no LAN address exists; the caller reports that.</summary>
    public static async Task<List<Candidate>> ProbeCandidatesAsync()
    {
        // Probe EVERY Up IPv4 /24 on this PC, not just the first
        // interface. The old code picked the first Up adapter, so
        // if that was a VPN, virtual, or Ethernet adapter on a
        // different subnet than the printers' WiFi (10.0.0.x),
        // Scan probed the wrong network and missed printers
        // that were right there. Duplicates across subnets are
        // de-duplicated by IP+port.
        var found = new List<Candidate>();
        var locals = LocalIpv4s();
        if (locals.Count == 0) return found;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tasks = new List<Task>();
        var gate = new SemaphoreSlim(64);
        foreach (var local in locals)
        {
            var bytes = local.GetAddressBytes();
            var prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.";
            for (var host = 1; host <= 254; host++)
            {
                var ip = prefix + host;
                if (ip == local.ToString()) continue;
                foreach (var (port, kind) in new[] { (8883, "bambu"), (7125, "snapmaker") })
                {
                    var key = ip + ":" + port;
                    lock (seen) { if (!seen.Add(key)) continue; }
                    tasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync();
                        try
                        {
                            using var tcp = new TcpClient();
                            var connect = tcp.ConnectAsync(ip, port);
                            if (await Task.WhenAny(connect, Task.Delay(400)) == connect && tcp.Connected)
                            {
                                lock (found) { found.Add(new Candidate(ip, port, kind)); }
                            }
                        }
                        catch { /* unreachable: not a candidate */ }
                        finally { gate.Release(); }
                    }));
                }
            }
        }
        await Task.WhenAll(tasks);
        return found.OrderBy(f => f.Ip).ThenBy(f => f.Port).ToList();
    }

    // -- SSDP (Bambu native discovery, gap G7) -------------------------
    //
    // Verified shapes (public sources):
    // * Bambu Wiki "Printer Network Ports": device discovering uses
    //   SSDP multicast/broadcast on UDP 1990/2021, Cloud/LAN mode.
    // * Printers announce with NOTIFY * HTTP/1.1 to
    //   239.255.255.250:1990, fields NT:
    //   urn:bambulab-com:device:3dprinter:1, USN: <serial>,
    //   Location: <ip>, DevModel.bambu.com, DevName.bambu.com,
    //   DevSignal.bambu.com, DevConnect.bambu.com (cloud|lan),
    //   DevBind.bambu.com (free|occupied), DevVersion.bambu.com
    //   (firmware). Bambu Studio itself listens on UDP 2021 for
    //   these announcements, and third-party discovery libraries
    //   listen for the same broadcast on UDP 2021.
    // * A standard M-SEARCH with ST:
    //   urn:bambulab-com:device:3dprinter:1 solicits a unicast
    //   response carrying the same headers (ST instead of NT).
    //   Whether a given printer/firmware answers M-SEARCH is NOT
    //   yet proven on a live printer — the passive listen is the
    //   verified path; the M-SEARCH is a solicitation only and the
    //   results are identical either way. Live check still needed.

    private const string SsdpMulticastAddress = "239.255.255.250";
    private static readonly int[] SsdpListenPorts = { 1990, 2021 };
    private const string SsdpPrinterNt = "urn:bambulab-com:device:3dprinter:1";
    private static readonly TimeSpan SsdpListenWindow = TimeSpan.FromSeconds(6);

    /// <summary>Listen passively for Bambu SSDP announcements on
    /// UDP 1990/2021 (multicast 239.255.255.250) for a short window,
    /// and solicit a reply with a standard M-SEARCH. Returns the
    /// printers heard, with model/firmware/bind where the printer
    /// reported them. Never throws.</summary>
    public static async Task<List<SsdpPrinter>> ListenSsdpAsync(TimeSpan? window = null)
    {
        var (printers, _, _) = await ListenSsdpWithStatusAsync(window);
        return printers;
    }

    /// <summary>Same as <see cref="ListenSsdpAsync"/>, plus Started
    /// (false when no UDP socket could be opened at all) and
    /// MulticastJoined (false when no interface could join the
    /// multicast group — the sockets are still kept, because they
    /// can receive unicast datagrams addressed to their port, but
    /// the caller must say the announcements could not be heard
    /// rather than reporting "no printers announced").</summary>
    public static async Task<(List<SsdpPrinter> Printers, bool Started, bool MulticastJoined)> ListenSsdpWithStatusAsync(TimeSpan? window = null)
    {
        var found = new Dictionary<string, SsdpPrinter>(StringComparer.OrdinalIgnoreCase);
        var locals = LocalIpv4s();
        if (locals.Count == 0) return (new List<SsdpPrinter>(), false, false);
        var listenFor = window ?? SsdpListenWindow;
        var prefixes = locals.Select(l => { var b = l.GetAddressBytes(); return $"{b[0]}.{b[1]}.{b[2]}."; }).ToList();

        var sockets = new List<UdpClient>();
        var multicastJoined = false;
        try
        {
            // One listener per Bambu discovery port, joined to the
            // multicast group on every up interface. ReuseAddress so
            // the listen works alongside Bambu Studio, which holds
            // UDP 2021 itself. A socket whose join fails is kept:
            // it can still receive unicast datagrams on its port,
            // and MulticastJoined tells the caller the group join
            // did not happen.
            foreach (var port in SsdpListenPorts)
            {
                try
                {
                    var udp = new UdpClient();
                    udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                    foreach (var local in locals)
                    {
                        try { udp.JoinMulticastGroup(IPAddress.Parse(SsdpMulticastAddress), local); multicastJoined = true; }
                        catch { /* this interface can't join: try the next */ }
                    }
                    sockets.Add(udp);
                }
                catch { /* port unavailable: skip it, keep the other */ }
            }

            UdpClient? search = null;
            try
            {
                search = new UdpClient(0);
                sockets.Add(search);
            }
            catch { /* solicitation unavailable; passive listen still works */ }

            if (sockets.Count == 0) return (new List<SsdpPrinter>(), false, false);

            using var cts = new CancellationTokenSource(listenFor);
            var tasks = sockets.Select(udp => ReceiveSsdpLoopAsync(udp, found, prefixes, cts.Token)).ToList();
            if (search != null)
            {
                var searchSocket = search;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        for (var i = 0; i < 2; i++)
                        {
                            SendMSearch(searchSocket);
                            await Task.Delay(2000, cts.Token);
                        }
                    }
                    catch (OperationCanceledException) { /* window over */ }
                    catch { /* send failure: passive listen still runs */ }
                }));
            }

            try { await Task.Delay(listenFor, cts.Token); } catch (OperationCanceledException) { /* window over */ }
            cts.Cancel();
            await Task.WhenAll(tasks);
        }
        finally
        {
            foreach (var udp in sockets) { try { udp.Dispose(); } catch { } }
        }

        return (found.Values.OrderBy(p => p.Ip).ToList(), true, multicastJoined);
    }

    private static async Task ReceiveSsdpLoopAsync(UdpClient udp, Dictionary<string, SsdpPrinter> found, List<string> prefixes, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult res;
            try { res = await udp.ReceiveAsync(ct); }
            catch { return; }
            SsdpPrinter? printer;
            try { printer = TryParseSsdpAnnouncement(Encoding.ASCII.GetString(res.Buffer), res.RemoteEndPoint.Address.ToString()); }
            catch { continue; }
            if (printer == null) continue;
            lock (found) { TryAddSsdpAnnouncement(found, printer, prefixes); }
        }
    }

    /// <summary>Accept one parsed announcement into the result map:
    /// own-LAN only (the printer IP must sit on one of this PC's
    /// own /24s, same stance as the TCP probe), de-duplicated by
    /// serial when known, merging fields across repeat announcements.
    /// Returns false when the announcement was ignored.</summary>
    public static bool TryAddSsdpAnnouncement(Dictionary<string, SsdpPrinter> found, SsdpPrinter printer, List<string> prefixes)
    {
        if (!prefixes.Any(p => printer.Ip.StartsWith(p, StringComparison.Ordinal))) return false;
        var key = !string.IsNullOrEmpty(printer.Serial) ? "sn:" + printer.Serial : "ip:" + printer.Ip;
        if (found.TryGetValue(key, out var existing))
            found[key] = MergeSsdp(existing, printer);
        else
            found[key] = printer;
        return true;
    }

    private static void SendMSearch(UdpClient search)
    {
        const string request =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 3\r\n" +
            "ST: urn:bambulab-com:device:3dprinter:1\r\n" +
            "\r\n";
        var bytes = Encoding.ASCII.GetBytes(request);
        var group = IPAddress.Parse(SsdpMulticastAddress);
        // Standard SSDP port first, then Bambu's own discovery
        // ports — whichever the printer listens on gets the ask.
        foreach (var port in new[] { 1900, 1990, 2021 })
        {
            try { search.Send(bytes, bytes.Length, new IPEndPoint(group, port)); }
            catch { /* one port failing must not stop the others */ }
        }
    }

    /// <summary>Parse one SSDP datagram (a printer NOTIFY or a
    /// unicast reply to our M-SEARCH) into a printer record, or
    /// null when it is not a Bambu printer announcement. Pure
    /// function — no sockets, no state. A packet with neither a
    /// USN nor a Location is not a printer announcement (this is
    /// what drops our own M-SEARCH echo if multicast loopback
    /// hands it back to us).</summary>
    public static SsdpPrinter? TryParseSsdpAnnouncement(string text, string senderIp)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? Get(string name)
        {
            foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                var line = raw.Trim();
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line[(colon + 1)..].Trim();
            }
            return null;
        }

        var nt = Get("NT") ?? Get("ST");
        if (!string.Equals(nt, SsdpPrinterNt, StringComparison.OrdinalIgnoreCase)) return null;

        var usn = Get("USN");
        var location = Get("Location");
        var ip = ParseSsdpLocation(location) ?? senderIp;
        if (!IPAddress.TryParse(ip, out _)) return null;
        if (string.IsNullOrEmpty(usn) && string.IsNullOrEmpty(location)) return null;

        int? signal = int.TryParse(Get("DevSignal.bambu.com"), out var s) ? s : null;
        var serial = usn;
        var sep = serial?.IndexOf("::", StringComparison.Ordinal) ?? -1;
        if (sep > 0 && serial != null) serial = serial[..sep];
        return new SsdpPrinter(ip, serial, Get("DevModel.bambu.com"), Get("DevName.bambu.com"), Get("DevVersion.bambu.com"), Get("DevConnect.bambu.com"), Get("DevBind.bambu.com"), signal);
    }

    private static string? ParseSsdpLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        location = location.Trim();
        if (IPAddress.TryParse(location, out _)) return location;
        // Tolerate a URL form (http://<ip>/...) even though the
        // printers announce a bare IP.
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && IPAddress.TryParse(uri.Host, out _))
            return uri.Host;
        return null;
    }

    private static SsdpPrinter MergeSsdp(SsdpPrinter a, SsdpPrinter b)
        => new(a.Ip,
            FirstNonEmpty(a.Serial, b.Serial), FirstNonEmpty(a.Model, b.Model), FirstNonEmpty(a.Name, b.Name),
            FirstNonEmpty(a.Firmware, b.Firmware), FirstNonEmpty(a.Connect, b.Connect), FirstNonEmpty(a.Bind, b.Bind),
            a.SignalDbm ?? b.SignalDbm);

    private static string? FirstNonEmpty(string? a, string? b) => !string.IsNullOrEmpty(a) ? a : b;

    private static string JsonEscape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static List<string> BuildSsdpReportLines(List<SsdpPrinter> ssdp, bool ssdpStarted, bool multicastJoined, List<Candidate> tcpFound)
    {
        var lines = new List<string>();
        if (!ssdpStarted)
        {
            lines.Add("SSDP listen unavailable on this PC (could not open the UDP 1990/2021 listener) — TCP probe results above are unaffected.");
            return lines;
        }
        if (!multicastJoined)
            lines.Add("SSDP multicast join failed on this PC (printer announcements cannot be heard); the TCP probe results above are unaffected.");
        if (ssdp.Count == 0)
        {
            lines.Add("SSDP: no Bambu printers announced in the listen window. Printers announce periodically; run --discover again, or check the printer is on and on the same network.");
            return lines;
        }
        lines.Add($"SSDP: heard {ssdp.Count} Bambu printer(s) announce — model, firmware, and bind state where reported:");
        var tcpIps = new HashSet<string>(tcpFound.Select(c => c.Ip), StringComparer.OrdinalIgnoreCase);
        foreach (var p in ssdp)
        {
            var bits = new List<string>();
            if (!string.IsNullOrEmpty(p.Model)) bits.Add($"model {p.Model}");
            if (!string.IsNullOrEmpty(p.Name)) bits.Add($"name \"{p.Name}\"");
            if (!string.IsNullOrEmpty(p.Serial)) bits.Add($"serial {p.Serial}");
            if (!string.IsNullOrEmpty(p.Firmware)) bits.Add($"firmware {p.Firmware}");
            if (!string.IsNullOrEmpty(p.Connect)) bits.Add($"connect {p.Connect}");
            if (!string.IsNullOrEmpty(p.Bind)) bits.Add($"bind {p.Bind}");
            if (p.SignalDbm.HasValue) bits.Add($"signal {p.SignalDbm.Value} dBm");
            if (tcpIps.Contains(p.Ip)) bits.Add("also reachable on TCP 8883");
            lines.Add($"  {p.Ip} — {(bits.Count > 0 ? string.Join(", ", bits) : "announced, no details reported")}. Suggested config line — review before adding:");
            lines.Add($"    {{ \"name\": \"{JsonEscape(p.Name ?? "RENAME-ME")}\", \"type\": \"bambu\", \"ip\": \"{p.Ip}\", \"serial\": \"{p.Serial ?? "YOUR_PRINTER_SERIAL"}\", \"access_code\": \"YOUR_BAMBU_LAN_ACCESS_CODE\", \"camera\": true }},");
        }
        lines.Add("SSDP printers are NOT added automatically. Add the lines you want to bridge-config.json, fill in the access code, and restart the bridge.");
        return lines;
    }

    public static async Task<List<string>> ProbeSubnetAsync()
    {
        var lines = new List<string>();
        var locals = LocalIpv4s();
        if (locals.Count == 0)
        {
            lines.Add("Could not determine this PC's local IPv4 address; discovery needs a LAN address.");
            return lines;
        }

        foreach (var local in locals)
        {
            var bytes = local.GetAddressBytes();
            var prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.";
            lines.Add($"Probing {prefix}0/24 (this PC is {local}) — TCP connect to ports 8883 (Bambu) and 7125 (Moonraker), 400 ms timeout each.");
        }

        lines.Add("Listening for Bambu SSDP announcements on UDP 1990/2021 (239.255.255.250) for 6 s — printers report model, firmware, and bind state when they announce.");

        // SSDP runs alongside the TCP probe so the listen window
        // overlaps the sweep instead of adding to it. The TCP probe
        // below is untouched: same ports, same 400 ms timeout, same
        // lines. The SSDP section is appended after it.
        var ssdpTask = ListenSsdpWithStatusAsync();
        var found = await ProbeCandidatesAsync();
        var (ssdp, ssdpStarted, multicastJoined) = await ssdpTask;
        var ssdpLines = BuildSsdpReportLines(ssdp, ssdpStarted, multicastJoined, found);

        if (found.Count == 0)
        {
            lines.Add("No printer candidates found. Check the printers are on, on the same network, and in Developer/LAN mode (Bambu) or with Paxx installed (U1).");
            lines.AddRange(ssdpLines);
            return lines;
        }

        foreach (var (ip, port, kind) in found)
        {
            lines.Add($"Candidate: {ip} port {port} ({kind}). Suggested config line — review before adding:");
            if (kind == "bambu")
                lines.Add($"  {{ \"name\": \"RENAME-ME\", \"type\": \"bambu\", \"ip\": \"{ip}\", \"serial\": \"YOUR_PRINTER_SERIAL\", \"access_code\": \"YOUR_BAMBU_LAN_ACCESS_CODE\", \"camera\": true }},");
            else
                lines.Add($"  {{ \"name\": \"RENAME-ME\", \"type\": \"snapmaker\", \"ip\": \"{ip}\", \"camera\": true }},");
        }
        lines.AddRange(ssdpLines);
        lines.Add("Candidates are NOT added automatically. Add the lines you want to bridge-config.json, fill in the serial/access code, and restart the bridge.");
        return lines;
    }

    /// <summary>2026.1207.1648-farm-discovery-offline
    /// (§F.18): the local /24 subnets this PC sits on, as
    /// "10.0.0.0/24" strings — what a scan covers, for the
    /// discovery report. Local subnets only, never guessed.</summary>
    public static List<string> LocalSubnets()
    {
        var subnets = new List<string>();
        foreach (var local in LocalIpv4s())
        {
            var b = local.GetAddressBytes();
            var subnet = $"{b[0]}.{b[1]}.{b[2]}.0/24";
            if (!subnets.Contains(subnet)) subnets.Add(subnet);
        }
        return subnets;
    }

    private static List<IPAddress> LocalIpv4s()
    {
        var list = new List<IPAddress>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var addr in ni.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !list.Contains(addr.Address))
                    list.Add(addr.Address);
            }
        }
        return list;
    }
    private static IPAddress? LocalIpv4()
    {
        var list = LocalIpv4s();
        return list.Count > 0 ? list[0] : null;
    }
}
