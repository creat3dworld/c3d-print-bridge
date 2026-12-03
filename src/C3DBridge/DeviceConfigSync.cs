// C3D Print Bridge — device-config second-address sync
// (SECOND-ADDRESS FALLBACK, 2026.1129.1775, CONTRACT.md §F.12).
//
// The runtime bridge never fetched device-config before: only the
// tray Configure window pulls it (ConfigureForm, on demand). This
// class is the runtime path for the ONE field the running bridge
// needs from that pull — second_address — and nothing else:
//
//   * Fetch GET bridge/device-config (the dashboard merges the
//     registry's second address into each row, matched by serial
//     first, then by IP; a row with none recorded gains none).
//   * Merge ONLY second_address into the local bridge-config.json,
//     matched by serial first (the row's deviceId/serial against
//     the local serial — Bambu — or the learned Moonraker hostname
//     — Snapmaker), then by IP. No other field is touched: the
//     pull's credentials, names, and camera flags are
//     Configure-time data, and the running bridge must never
//     rewrite them from a fetch. 2026.1130.1780 (§F.17): the
//     dashboard also serves the LIVE address as the row's `ip` —
//     a pulled `ip` that differs from a serial-matched local
//     printer's primary is learned as that printer's second
//     address too (same rule as the machine-config pull), so a
//     moved printer is reachable on the next fetch even before
//     the re-scan promotes it. The local primary is never
//     overwritten from either pull.
//   * A blank second_address on the pull NEVER clears a local
//     value (the same empty-never-clobbers rule as
//     machine-config): the dashboard serves blank for a row it
//     could not match, and wiping a working local fallback on a
//     missed match would be a guess. A changed value is saved to
//     disk and the registry is reloaded in place (no restart),
//     the same pattern as IpReconciler's move reload.
//   * A failed fetch keeps the local config and logs the reason;
//     the next sync retries. The fallback itself (adapters trying
//     the second address) reads ONLY the local config value —
//     this sync is just how a dashboard-side change reaches it.
//
// Cadence (Worker): once after the first successful heartbeat
// (ApplyConfigChangeAsync) and every 30 minutes after that. A
// second address edited on the dashboard reaches the bridge
// within 30 minutes, or immediately after a bridge restart. A
// Configure pull (tray window) still brings it in at once, and
// a Configure save restarts the relay loop, so that path needs
// no timer at all.

namespace C3DBridge;

public sealed class DeviceConfigSync
{
    private readonly DashboardClient _dashboard;
    private readonly PrinterRegistry _printers;

    public DeviceConfigSync(DashboardClient dashboard, PrinterRegistry printers)
    {
        _dashboard = dashboard;
        _printers = printers;
    }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): the
    /// authorization status last logged as a fetch skip
    /// (see DashboardClient.LogAuthorizationGateSkipOnce).</summary>
    private string? _lastGatedStatusLogged;

    /// <summary>Fetch the device-config pull and merge only
    /// second_address into the local config. Never throws: a
    /// failed fetch, an unreadable config, or an unsavable
    /// config is logged and the local config stays as it is.</summary>
    public async Task SyncSecondAddressesAsync(CancellationToken ct)
    {
        // AUTHORIZED BRIDGES (2026.1203.1790): the
        // dashboard serves no device config to a pending or
        // revoked bridge — skip the fetch instead of
        // logging a failure every 30 minutes.
        if (_dashboard.IsAuthorizationGated)
        {
            _dashboard.LogAuthorizationGateSkipOnce(ref _lastGatedStatusLogged, "device-config");
            return;
        }
        var (rows, problem) = await _dashboard.GetDeviceConfigAsync(ct);
        if (rows is null)
        {
            Program.Log($"[device-config] Second-address sync skipped: {problem}");
            return;
        }
        var (loaded, error) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[device-config] Second-address sync skipped: could not reload the local config ({error}).");
            return;
        }
        var printers = loaded.Printers.ToList();
        var changed = false;
        foreach (var row in rows)
        {
            var idx = FindLocalIndex(printers, row);
            if (idx < 0) continue; // no local printer for this row: never invent one
            var cfg = printers[idx];
            var second = PrinterAddressFallback.NormalizeSecondAddress(row.SecondAddress, row.Ip);
            if (second is not null &&
                !string.Equals(cfg.SecondAddress, second, StringComparison.OrdinalIgnoreCase))
            {
                printers[idx] = cfg with { SecondAddress = second };
                cfg = printers[idx];
                changed = true;
                Program.Log($"[device-config] Printer '{cfg.Name}': second address set to {second} (primary {cfg.Ip}).");
            }
            // IP AUTO-FIX (2026.1130.1780, §F.17): the dashboard
            // serves the LIVE address in the device-config pull
            // too (dashboard 0312 merges the live/found IP into
            // each row) — a pulled row address that differs from
            // a serial-matched local printer's primary is learned
            // as that printer's SECOND address, the same rule as
            // the machine-config pull. The local primary stays
            // authoritative until the re-scan verifies by serial
            // and promotes it. A pulled address equal to the
            // local primary is no change (the normal case: the
            // blob carries this bridge's own address).
            if (!string.IsNullOrWhiteSpace(row.Ip) &&
                !string.Equals(cfg.Ip.Trim(), row.Ip.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var learned = PrinterAddressFallback.NormalizeSecondAddress(row.Ip.Trim(), cfg.Ip);
                if (learned is not null &&
                    !string.Equals(cfg.SecondAddress, learned, StringComparison.OrdinalIgnoreCase))
                {
                    printers[idx] = cfg with { SecondAddress = learned };
                    changed = true;
                    Program.Log($"[device-config] Printer '{cfg.Name}': dashboard reports it at {row.Ip.Trim()} (local primary {cfg.Ip}) — recorded as second address; the re-scan promotes it after serial verification.");
                }
            }
        }
        if (!changed) return;
        try
        {
            Config.Save(loaded with { Printers = printers });
            _printers.Reload(printers);
            Program.Log("[device-config] Local bridge config updated and registry reloaded in place (no restart needed).");
        }
        catch (Exception ex)
        {
            Program.Log($"[device-config] Second address(es) learned but could not be saved to the local config ({ex.Message}). They will be re-fetched on the next sync.");
        }
    }

    /// <summary>Match one pulled row to a local printer: by
    /// serial first, then by IP — the same order as the
    /// dashboard's own merge (second_address_for). The row's
    /// serial is the deviceId/serial; the local identity is
    /// the Bambu factory serial, or the learned Moonraker
    /// hostname for a Snapmaker (Moonraker exposes no factory
    /// serial). A row matching nothing local is ignored.</summary>
    internal static int FindLocalIndex(List<PrinterConfig> printers, DeviceConfigPrinter row)
    {
        var serial = !string.IsNullOrWhiteSpace(row.Serial) ? row.Serial.Trim()
            : !string.IsNullOrWhiteSpace(row.DeviceId) ? row.DeviceId.Trim() : "";
        if (serial.Length > 0)
        {
            var bySerial = printers.FindIndex(p =>
                (!string.IsNullOrWhiteSpace(p.Serial) &&
                    string.Equals(p.Serial.Trim(), serial, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(p.MoonrakerHostname) &&
                    string.Equals(p.MoonrakerHostname.Trim(), serial, StringComparison.OrdinalIgnoreCase)));
            if (bySerial >= 0) return bySerial;
        }
        if (string.IsNullOrWhiteSpace(row.Ip)) return -1;
        return printers.FindIndex(p =>
            string.Equals(p.Ip.Trim(), row.Ip.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
