// C3D Print Bridge — system identity for dashboard dedupe
// (2026.1203.1790-install-slicers, Marlena Dec 3, 2026: a
// duplicate "3d1pc-2" appeared on the dashboard — the same PC
// as 3d1pc, created on re-register instead of updating the
// existing record).
//
// The bridge sends two fields so the dashboard can dedupe
// instead of adding a "-2": `system_serial` (this PC's system
// serial number) and `ip_address` (its primary local IPv4).
// They ride the pairing exchange (first bind) and every
// heartbeat/status push, so the dashboard updates the IP when
// it changes (DHCP) and matches a re-register to the record
// with the same non-empty serial.
//
// Serial: WMI Win32_BIOS.SerialNumber via System.Management
// (never a wmic shell-out); when that is empty/unavailable,
// Win32_ComputerSystemProduct.UUID. When both are unavailable
// (or a placeholder — see below), "" and the dashboard falls
// back to hostname matching. Queried once per bridge run: a
// serial never changes while the bridge runs.
//
// A PLACEHOLDER IS NOT AN IDENTITY: white-box boards report
// "To be filled by O.E.M." (and VMs an all-zeros UUID) —
// two different PCs can report the same placeholder, so
// sending it as the dedupe key would merge two machines into
// one record. Placeholders are treated as empty.
//
// IP: the primary local IPv4 — the address on the interface
// used to reach the LAN/dashboard, loopback and link-local
// (169.254.x.x) excluded, preferring the interface with a
// default gateway. Re-evaluated on every read (never cached):
// a DHCP lease can change while the bridge runs, and the
// dashboard must see the new address on the next heartbeat.

using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace C3DBridge;

public static class SystemIdentity
{
    /// <summary>This PC's system serial (WMI BIOS serial,
    /// else the computer-system-product UUID), or "" when
    /// neither is available or both are placeholders.
    /// Queried once; a serial never changes mid-run.
    /// "" on non-Windows (no WMI there) — the dashboard
    /// falls back to hostname matching.</summary>
    public static string SystemSerial => _systemSerial;
    private static readonly string _systemSerial = QuerySystemSerial();

    /// <summary>This PC's primary local IPv4 address, or
    /// "" when none can be determined. Re-evaluated on
    /// every read: a DHCP address can change while the
    /// bridge runs.</summary>
    public static string LocalIpAddress => QueryLocalIpAddress();

    private static string QuerySystemSerial()
    {
        if (!OperatingSystem.IsWindows()) return "";
        try
        {
            using var bios = new ManagementObjectSearcher("SELECT SerialNumber FROM Win32_BIOS");
            foreach (ManagementObject obj in bios.Get())
            {
                var serial = (obj["SerialNumber"] as string)?.Trim();
                if (!IsPlaceholderSerial(serial)) return serial!;
            }
        }
        catch { /* WMI unavailable — fall through to the UUID */ }
        try
        {
            using var product = new ManagementObjectSearcher("SELECT UUID FROM Win32_ComputerSystemProduct");
            foreach (ManagementObject obj in product.Get())
            {
                var uuid = (obj["UUID"] as string)?.Trim();
                if (!IsPlaceholderSerial(uuid)) return uuid!;
            }
        }
        catch { /* WMI unavailable */ }
        return "";
    }

    /// <summary>A serial value that names no machine:
    /// blank, a BIOS placeholder ("To be filled by
    /// O.E.M.", "None", "Default string", ...), an
    /// all-zeros value, or an all-zeros UUID. Two
    /// different PCs can report the same placeholder —
    /// it must never be a dedupe key.</summary>
    internal static bool IsPlaceholderSerial(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        if (v.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase)
            || v.Equals("To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase)
            || v.Equals("None", StringComparison.OrdinalIgnoreCase)
            || v.Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || v.Equals("NA", StringComparison.OrdinalIgnoreCase)
            || v.Equals("Default string", StringComparison.OrdinalIgnoreCase)
            || v.Equals("Not Specified", StringComparison.OrdinalIgnoreCase)
            || v.Equals("00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase))
            return true;
        // All zeros (any length) or all F's: no serial.
        var digits = v.Replace("-", "").Replace(" ", "");
        if (digits.Length > 0 && digits.All(c => c == '0' || c == 'F' || c == 'f'))
            return true;
        return false;
    }

    /// <summary>Primary local IPv4: the first non-loopback,
    /// non-link-local IPv4 on an UP, non-loopback
    /// interface, preferring an interface with a default
    /// gateway (the route to the LAN/dashboard). "" when
    /// no interface qualifies.</summary>
    internal static string QueryLocalIpAddress()
    {
        try
        {
            string? withGateway = null;
            string? any = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address is not null
                    && g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(g.Address));
                foreach (var unicast in props.UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ip)) continue;
                    if (IsLinkLocal(ip)) continue;
                    var s = ip.ToString();
                    any ??= s;
                    if (hasGateway) withGateway ??= s;
                }
            }
            return withGateway ?? any ?? "";
        }
        catch { return ""; }
    }

    /// <summary>169.254.0.0/16 — a link-local address names
    /// no route and is never the PC's LAN address.</summary>
    internal static bool IsLinkLocal(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }
}
