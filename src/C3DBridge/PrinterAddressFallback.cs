// C3D Print Bridge — second-address fallback + proactive re-scan
// decision helpers (2026.1129.1775, CONTRACT.md §F.4 / §F.12).
//
// Pure functions only — no network, no config, no logging — so the
// regression harness pins them without a printer. The adapters and
// the IpReconciler call these; the rules live here once, not once
// per brand:
//
//   NormalizeSecondAddress — the dashboard's norm_second_address
//     (class-c3d-printers.php, 2026.1129.0301-second-address),
//     mirrored exactly: blank stays blank; a value identical to
//     the primary address is not a second address; anything with
//     a space or an unexpected character is refused. A second
//     address is an IPv4 address or a hostname, with an optional
//     :port suffix (the dashboard regex allows ':').
//   AttemptAddresses — the ordered address list: the configured
//     primary first, then the recorded second address when it is
//     a real second address. A second address never creates a
//     second printer: every attempt is the SAME printer (the
//     caller still verifies by serial/hostname on the address
//     that answers), and an open port alone is never an identity.
//   DecideMove — the §F.4 move verdict: a move is reported only
//     when the dashboard-recorded address differs from the
//     address where the printer actually verified by serial,
//     AND the identity check at that address passed. Anything
//     else (same address, blank address, unverified identity)
//     is no move — never a guess.
//   UploadAddresses — the FTPS upload order (2026.1130.1780,
//     CONTRACT.md §F.17): the live-verified host first, then
//     the configured primary, then the recorded second address.
//     FTPS is always port 990: a ":port" suffix on the second
//     address or the live address is the MQTT/Moonraker port,
//     never the FTPS port, so it is stripped, never carried
//     into the upload URL. A host is tried at most once.

using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>One address to try, in order. IsSecond marks the
/// recorded second address (the fallback); IsRecorded marks
/// the dashboard-recorded address (2026.1203.1793-bedstate-ip
/// — the machine-config printer_ip, serial-matched, i.e. the
/// live-resolved address the dashboard last saw the printer
/// on). The first entry is the live host when one is known;
/// otherwise the recorded address, then the configured
/// primary, then the second.</summary>
public sealed record AttemptAddress(string Host, int Port, bool IsSecond, bool IsRecorded = false);

public static class PrinterAddressFallback
{
    // Dashboard norm_second_address (class-c3d-printers.php):
    // /^[A-Za-z0-9][A-Za-z0-9.\-:]*$/ — a hostname or IPv4, with
    // an optional :port. Anything else is stored as blank.
    private static readonly Regex SecondAddressPattern =
        new("^[A-Za-z0-9][A-Za-z0-9.\\-:]*$", RegexOptions.Compiled);

    /// <summary>Normalize a recorded second address exactly the
    /// way the dashboard does (norm_second_address): trim; blank
    /// stays blank (null here); identical to the primary address
    /// is not a second address; a value with a space or an
    /// unexpected character is refused. Returns the trimmed
    /// address, or null when there is none. Never invents one.</summary>
    public static string? NormalizeSecondAddress(string? second, string? primary)
    {
        var addr = (second ?? "").Trim();
        if (addr.Length == 0) return null;
        if (!string.IsNullOrWhiteSpace(primary) &&
            string.Equals(addr, primary.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;
        if (!SecondAddressPattern.IsMatch(addr)) return null;
        return addr;
    }

    /// <summary>Split an address into host + port. A trailing
    /// ":port" (all digits, 1-65535) wins; anything else —
    /// no colon, a non-numeric suffix, a trailing colon —
    /// reads as the bare host on the default port. Never
    /// throws.</summary>
    public static (string Host, int Port) ParseHostPort(string address, int defaultPort)
    {
        var addr = (address ?? "").Trim();
        var colon = addr.LastIndexOf(':');
        if (colon > 0)
        {
            var tail = addr[(colon + 1)..];
            if (tail.Length == 0)
                return (addr[..colon], defaultPort);
            if (tail.All(char.IsDigit) && int.TryParse(tail, out var port) && port >= 1 && port <= 65535)
                return (addr[..colon], port);
            // Non-numeric suffix (or an out-of-range port):
            // the bare host on the default port, never the
            // suffix carried into the hostname.
            return (addr[..colon], defaultPort);
        }
        return (addr, defaultPort);
    }

    /// <summary>The addresses to try, in order: the live-verified
    /// host first when one is known (2026.1130.1780, §F.17 — the
    /// address live reports actually came from, proven by the
    /// printer's serial topic / Moonraker hostname, so it outranks
    /// a configured primary the printer has moved away from),
    /// then the dashboard-recorded address when one is known
    /// (2026.1203.1793-bedstate-ip — the machine-config
    /// printer_ip, serial-matched: the live-resolved address the
    /// dashboard last saw the printer on, which outranks a stale
    /// configured primary), then the configured primary, then
    /// the recorded second address when it is a real second
    /// address. A host is tried at most once: a live host equal
    /// to the primary (the normal case — nothing moved) adds no
    /// entry, and a second address equal to the live host or the
    /// primary is dropped; the recorded address is dropped when
    /// it is already covered by the live host, the primary, or
    /// the second. The live host is a bare host; it takes the
    /// primary port (the MQTT / Moonraker port the live report
    /// arrived on). Always returns at least the primary, even
    /// when the primary string itself is blank (the caller's
    /// connect then fails honestly on it).</summary>
    public static IReadOnlyList<AttemptAddress> AttemptAddresses(
        string primaryIp, int primaryPort, string? secondAddress, string? liveHost = null, string? recordedHost = null)
    {
        var list = new List<AttemptAddress>();
        var (host, port) = ParseHostPort(primaryIp, primaryPort);
        var second = NormalizeSecondAddress(secondAddress, primaryIp);
        var (host2, port2) = second is null
            ? ("", primaryPort)
            : ParseHostPort(second, primaryPort);
        var live = HostPart(liveHost);
        var recorded = HostPart(recordedHost);
        if (!string.IsNullOrWhiteSpace(live) &&
            !string.Equals(live, host, StringComparison.OrdinalIgnoreCase))
        {
            // A live host that IS the recorded second address
            // keeps its IsSecond flag, so the "via second
            // address" log line stays truthful.
            var liveIsSecond = second is not null &&
                string.Equals(live, host2, StringComparison.OrdinalIgnoreCase) &&
                port2 == primaryPort;
            list.Add(new AttemptAddress(live, primaryPort, liveIsSecond));
        }
        // 2026.1203.1793-bedstate-ip: the dashboard-recorded
        // address, after the live host (live proof outranks a
        // recorded address) and before the configured primary
        // (the recorded address is the live-resolved one, the
        // primary may be stale — the Dec 3 P2S case: stored
        // 10.0.0.127, last seen 10.0.0.125, and the self-test
        // kept probing the stale address). Dropped when it is
        // already covered by the live host, the primary, or the
        // second address.
        if (!string.IsNullOrWhiteSpace(recorded) &&
            !string.Equals(recorded, host, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(recorded, live, StringComparison.OrdinalIgnoreCase) &&
            !(second is not null && string.Equals(recorded, host2, StringComparison.OrdinalIgnoreCase) && port2 == primaryPort))
        {
            list.Add(new AttemptAddress(recorded, primaryPort, IsSecond: false, IsRecorded: true));
        }
        list.Add(new AttemptAddress(host, port, IsSecond: false));
        if (second is null) return list;
        if (string.Equals(host2, host, StringComparison.OrdinalIgnoreCase) && port2 == port)
            return list;
        if (!string.IsNullOrWhiteSpace(live) &&
            string.Equals(host2, live, StringComparison.OrdinalIgnoreCase) && port2 == primaryPort)
            return list;
        // A second address equal to the recorded address is
        // NOT dropped: the recorded entry was skipped above
        // precisely because it equals the second, so the
        // second entry is the one attempt for that host.
        list.Add(new AttemptAddress(host2, port2, IsSecond: true));
        return list;
    }

    /// <summary>The FTPS upload addresses, in order
    /// (2026.1130.1780, CONTRACT.md §F.17 — the fix for the
    /// Nov 29 P2S outage: the bridge uploaded to the stale
    /// configured 10.0.0.125 while the printer was live at
    /// 10.0.0.127, because the upload tried the configured
    /// address only). Live-verified host first, then the
    /// dashboard-recorded address (2026.1207, Dec 7 live
    /// case: the P2S's local config still held the stale
    /// 10.0.0.125, the fresh bridge had no live report
    /// yet, and the upload timed out — curl exit 28 —
    /// against the dead .125 without ever trying the
    /// dashboard-known .127; the recorded rung is the
    /// machine-config printer_ip, serial-matched, refreshed
    /// on every snapshot attempt), then the configured
    /// primary, then the recorded second address; a host
    /// is tried at most once. Every entry carries the
    /// FTPS port (990 by default): a ":port" suffix on the
    /// second address or the live address names the MQTT /
    /// Moonraker port, never FTPS, so it is stripped — an
    /// upload to 10.0.0.127:8883 would never answer FTPS.
    /// The live host is trusted because it is where the
    /// printer's own serial-verified report came from; the
    /// recorded address is trusted because it is the
    /// dashboard's serial-matched machine-config address;
    /// the second address is dashboard-recorded, matched
    /// by serial (§F.12). Never throws.</summary>
    public static IReadOnlyList<AttemptAddress> UploadAddresses(
        string primaryIp, string? secondAddress, string? liveHost, string? recordedHost = null, int ftpsPort = 990)
    {
        var list = new List<AttemptAddress>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? candidate, bool isRecorded = false)
        {
            var h = HostPart(candidate);
            if (string.IsNullOrWhiteSpace(h)) return;
            if (!seen.Add(h)) return;
            list.Add(new AttemptAddress(h, ftpsPort, IsSecond: false, IsRecorded: isRecorded));
        }
        Add(liveHost);
        Add(recordedHost, isRecorded: true);
        Add(primaryIp);
        var second = NormalizeSecondAddress(secondAddress, primaryIp);
        if (second is not null)
        {
            var h2 = HostPart(second);
            if (!string.IsNullOrWhiteSpace(h2) && seen.Add(h2))
                list.Add(new AttemptAddress(h2, ftpsPort, IsSecond: true));
        }
        // The primary is always present, even blank (the
        // caller then fails honestly on it) — Add(primaryIp)
        // above already guarantees that; this only covers a
        // blank primary that HostPart dropped.
        if (list.Count == 0)
            list.Add(new AttemptAddress("", ftpsPort, IsSecond: false));
        return list;
    }

    /// <summary>The bare host of an address: a trailing
    /// ":port" (all digits) is stripped; anything else is
    /// returned trimmed as-is. Never throws; blank in,
    /// blank out.</summary>
    public static string HostPart(string? address)
    {
        var addr = (address ?? "").Trim();
        if (addr.Length == 0) return "";
        var colon = addr.LastIndexOf(':');
        if (colon > 0 && addr[(colon + 1)..].All(char.IsDigit))
            return addr[..colon];
        return addr;
    }

    /// <summary>Camera hosts, in try order (2026.1206.1801,
    /// serial-camera-fix — the Dec 5 P2S case: the printer
    /// moved 10.0.0.125 -> 10.0.0.127, MQTT/FTPS followed the
    /// live-verified address, but the camera URLs were built
    /// from the configured IP only, so the grab failed forever
    /// at the dead address). The same ladder MQTT/FTPS use:
    /// the live-verified host first when one is known (the
    /// address live reports actually came from, proven by the
    /// printer's serial topic — so it outranks a configured
    /// primary the printer has moved away from), then the
    /// dashboard-recorded address when one is known
    /// (2026.1206.1803, queue-clearing item 9 — the recorded
    /// rung MQTT/FTPS/self-test already had: machine-config
    /// printer_ip, serial-matched; the camera ladder was the
    /// only one without it), then the configured primary, then
    /// the recorded second address when it is a real second
    /// address. A host is tried at most once: a live host
    /// equal to the primary (the normal case — nothing moved)
    /// adds no entry, and a second address equal to the live
    /// host or the primary is dropped. Always returns at
    /// least the primary host, even when the primary string
    /// itself is blank (the caller's connect then fails
    /// honestly on it). Never throws.</summary>
    public static IReadOnlyList<string> CameraHosts(
        string primaryIp, string? secondAddress, string? liveHost = null, string? recordedHost = null)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? candidate)
        {
            var h = HostPart(candidate);
            if (string.IsNullOrWhiteSpace(h)) return;
            if (!seen.Add(h)) return;
            list.Add(h);
        }
        Add(liveHost);
        Add(recordedHost);
        Add(primaryIp);
        var second = NormalizeSecondAddress(secondAddress, primaryIp);
        if (second is not null) Add(second);
        return list;
    }

    /// <summary>Rewrite the host of a URL, keeping scheme,
    /// port, path and query (2026.1206.1801, serial-camera-fix:
    /// the HTTP JPEG fetch retries a stale URL at each camera
    /// host in turn). A blank URL, a blank host, or a URL that
    /// does not parse returns the input unchanged — never
    /// throws, never invents a URL.</summary>
    public static string? WithHost(string? url, string host)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(host)) return url;
        try
        {
            var b = new UriBuilder(url) { Host = host.Trim() };
            return b.Uri.ToString();
        }
        catch { return url; }
    }

    /// <summary>§F.4 move verdict. Returns the exact F.2 report
    /// tuple (old_ip, new_ip, serial, evidence) only when the
    /// dashboard-recorded address differs from the address where
    /// the printer actually verified by serial, the identity
    /// check at that address passed, and both addresses + the
    /// serial are present. Anything else is null (no move):
    /// same address, a blank address or serial, or an
    /// unverified identity — a serial mismatch at the candidate
    /// address is never a move.</summary>
    public static (string OldIp, string NewIp, string Serial, string Evidence)? DecideMove(
        string? recordedIp, string? liveIp, string serial, bool identityVerified, string evidence)
    {
        if (!identityVerified) return null;
        if (string.IsNullOrWhiteSpace(recordedIp) || string.IsNullOrWhiteSpace(liveIp)) return null;
        if (string.IsNullOrWhiteSpace(serial)) return null;
        if (string.Equals(recordedIp.Trim(), liveIp.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return (recordedIp.Trim(), liveIp.Trim(), serial.Trim(), evidence);
    }
}
