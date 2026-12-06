// C3D Print Bridge — machine-config sync (BRIDGE-CONFIG
// HEALTH, 2026.1109.2139, CONTRACT.md §Q.1).
//
// The dashboard holds each bridge machine's config
// (slicer_paths + printer list) and the slicer default
// install locations, versioned by machine_config_version.
// This class fetches that config (on startup after the
// first successful heartbeat, and whenever a
// heartbeat/status response carries a higher version) and
// applies it to the local bridge-config.json:
//
//   slicer_paths — applied ONLY for slicers whose local
//     path is blank or points at a missing exe. A working
//     local path is never clobbered. A rebuilt bridge has
//     blank paths, so it pulls the whole config down
//     instead of starting blank.
//   slicer_default_locations — kept in the local config
//     for SlicerSetup discovery.
//   printers — applied ONLY when the local printer list
//     is empty (fresh/rebuilt bridge); otherwise the
//     local bridge-config.json printers stay authoritative.
//   bridge_version_latest — logged when this bridge is
//     behind it; the dashboard shows the behind-latest
//     flag from the heartbeat version.
//
// Returns the updated config when anything was applied
// (fresh-loaded, applied, saved), so the Worker can swap
// it in without a restart; null when the fetch failed or
// nothing needed changing. LastAppliedVersion only moves
// on a successful fetch, so a failed fetch retries on the
// next version sighting instead of being forgotten.

namespace C3DBridge;

public sealed class MachineConfigSync
{
    private readonly DashboardClient _dashboard;

    /// <summary>machine_config_version last successfully
    /// applied (0 = none applied yet).</summary>
    public int LastAppliedVersion { get; private set; }

    /// <summary>BRIDGE PRIORITY (2026.1111.2142): printer
    /// IPs this bridge owns, from the last successfully
    /// fetched machine-config's owned_printers (CONTRACT.md
    /// §Q.1). Empty until the first successful fetch.</summary>
    public HashSet<string> OwnedPrinterIps { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>BRIDGE PRIORITY (2026.1111.2142): true
    /// once a machine-config fetch has supplied an
    /// owned_printers list (even an empty one — empty
    /// owns nothing). False before the first fetch: the
    /// bridge has not been told its ownership yet, so
    /// IsOwned fails OPEN (every printer owned) and the
    /// bridge behaves exactly as before until the
    /// dashboard answers.</summary>
    public bool HasOwnedList { get; private set; }

    /// <summary>§F.4 PROACTIVE RE-SCAN (2026.1129.1775):
    /// the dashboard-recorded address per printer serial,
    /// from the last successfully fetched machine-config's
    /// printers list (CONTRACT.md §Q.1) — the dashboard's
    /// manual record, keyed by serial (case-insensitive).
    /// Updated on EVERY successful fetch, even when
    /// nothing is applied locally: the re-scan compares
    /// this record against the address where the printer
    /// actually verifies, so it needs the freshest
    /// dashboard view, not the last applied one. Empty
    /// until the first successful fetch; rows with no
    /// serial or no IP are left out (no identity, nothing
    /// to compare — never a guess).</summary>
    public IReadOnlyDictionary<string, MachineConfigPrinter> RecordedPrinters { get; private set; }
        = new Dictionary<string, MachineConfigPrinter>(StringComparer.OrdinalIgnoreCase);

    /// <summary>U1 STALE-RFID CORRECTION (2026.1206.1808-
    /// u1-rfid-hardening, CONTRACT.md §F.3): the operator's
    /// per-toolhead filament corrections from the last
    /// successfully fetched machine-config's
    /// toolhead_corrections. Replaced WHOLESALE on every
    /// successful fetch — never cached past a fetch, so a
    /// correction the dashboard cleared stops applying on
    /// the next fetch. Empty until the first successful
    /// fetch; a failed fetch never wipes the last known
    /// list. The Worker applies this list as an overlay on
    /// each status tick (see ToolheadCorrections).</summary>
    public IReadOnlyList<ToolheadCorrection> ToolheadCorrections { get; private set; }
        = new List<ToolheadCorrection>();

    /// <summary>BRIDGE PRIORITY (2026.1111.2142): does
    /// this bridge own the printer at this IP? Fails open
    /// before the first owned_printers list arrives
    /// (HasOwnedList false); after that, only an IP in
    /// the list is owned. Whitespace-trimmed,
    /// case-insensitive; a blank IP is never owned once
    /// a list exists.</summary>
    public bool IsOwned(string? ip) =>
        !HasOwnedList ||
        (!string.IsNullOrWhiteSpace(ip) && OwnedPrinterIps.Contains(ip.Trim()));

    public MachineConfigSync(DashboardClient dashboard)
    {
        _dashboard = dashboard;
    }

    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): the
    /// authorization status last logged as a fetch skip
    /// (see LogAuthorizationGateSkipOnce) — one line per
    /// status value, never one per 2-minute recheck.</summary>
    private string? _lastGatedStatusLogged;

    public async Task<BridgeConfig?> FetchAndApplyAsync(CancellationToken ct)
    {
        // AUTHORIZED BRIDGES (2026.1203.1790): the
        // dashboard serves no machine config to a pending
        // or revoked bridge — skip the fetch instead of
        // logging a failure every 2 minutes (the ownership
        // recheck cadence).
        if (_dashboard.IsAuthorizationGated)
        {
            _dashboard.LogAuthorizationGateSkipOnce(ref _lastGatedStatusLogged, "machine-config");
            return null;
        }
        var (remote, problem) = await _dashboard.GetMachineConfigAsync(ct);
        if (remote is null)
        {
            Program.Log($"[machine-config] Fetch failed: {problem}");
            return null;
        }
        var (loaded, error) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[machine-config] Could not reload the local config to apply the fetched config ({error}).");
            return null;
        }
        var cfg = loaded;
        var changed = false;

        foreach (var slicer in MachineInfo.KnownSlicers)
        {
            if (!remote.SlicerPaths.TryGetValue(slicer, out var remotePath) || string.IsNullOrWhiteSpace(remotePath))
                continue;
            var local = MachineInfo.ConfiguredPathFor(cfg, slicer);
            var localWorks = !string.IsNullOrWhiteSpace(local) && File.Exists(local.Trim());
            if (localWorks) continue; // never clobber a working local path
            cfg = MachineInfo.WithSlicerPath(cfg, slicer, remotePath.Trim());
            changed = true;
            Program.Log($"[machine-config] {slicer}: took the dashboard-held path (local path was blank or missing).");
        }

        foreach (var (slicer, location) in remote.SlicerDefaultLocations)
        {
            if (string.IsNullOrWhiteSpace(location)) continue;
            if (cfg.SlicerDefaultLocations.TryGetValue(slicer, out var existing) &&
                string.Equals(existing.Trim(), location.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            var defaults = new Dictionary<string, string>(cfg.SlicerDefaultLocations, StringComparer.OrdinalIgnoreCase)
            {
                [slicer] = location.Trim(),
            };
            cfg = cfg with { SlicerDefaultLocations = defaults };
            changed = true;
        }

        // LOCAL PRINTER DETECTION (2026.1115.2147,
        // contract §Q.6): the dashboard-selected label
        // printer. The dashboard value wins when
        // non-empty; an empty dashboard value NEVER
        // clobbers a working local name (same rule as
        // slicer_paths) — clearing a selection means
        // picking another printer, not blanking the
        // field. Applied to the local config, so the
        // thermal poller (rebuilt by ApplyUpdatedConfig)
        // picks it up with no restart.
        if (!string.IsNullOrWhiteSpace(remote.ThermalPrinterName))
        {
            var remoteName = remote.ThermalPrinterName.Trim();
            var localName = (cfg.ThermalPrinterName ?? "").Trim();
            if (!string.Equals(localName, remoteName, StringComparison.Ordinal))
            {
                cfg = cfg with { ThermalPrinterName = remoteName };
                changed = true;
                Program.Log($"[machine-config] thermal_printer_name: took the dashboard-selected printer '{remoteName}'.");
            }
        }

        if (cfg.Printers.Count == 0 && remote.Printers.Count > 0)
        {
            var printers = remote.Printers
                .Where(p => !string.IsNullOrWhiteSpace(p.PrinterName) && !string.IsNullOrWhiteSpace(p.PrinterIp) && !string.IsNullOrWhiteSpace(p.PrinterType))
                .Select(p => new PrinterConfig
                {
                    Name = p.PrinterName.Trim(),
                    Type = p.PrinterType.Trim(),
                    Ip = p.PrinterIp.Trim(),
                    Serial = string.IsNullOrWhiteSpace(p.Serial) ? null : p.Serial.Trim(),
                    AmsNozzleMap = p.AmsNozzleMap ?? new Dictionary<string, int>(),
                })
                .ToList();
            if (printers.Count > 0)
            {
                cfg = cfg with { Printers = printers };
                changed = true;
                Program.Log($"[machine-config] Local printer list was empty; took {printers.Count} printer(s) from the dashboard-held config.");
            }
        }

        // IP AUTO-FIX (2026.1130.1780, CONTRACT.md §F.17): the
        // dashboard serves the LIVE address in machine-config
        // (dashboard 0312 serves the live/found IP as
        // printer_ip) — a remote address that differs from a
        // serial-matched local printer's primary is learned as
        // that printer's SECOND address, never as a primary
        // overwrite. The local primary stays authoritative
        // until the re-scan (§F.4) verifies the printer by
        // serial at the new address and promotes it; the
        // second address only adds a fallback path, so the
        // next MQTT fetch, command, and FTPS upload can already
        // reach the moved printer. A remote address equal to
        // the local primary, or already the second address, is
        // no change. Serial match only — an IP-only match would
        // be a guess, and a row with no serial is skipped.
        foreach (var remotePrinter in remote.Printers ?? new List<MachineConfigPrinter>())
        {
            if (string.IsNullOrWhiteSpace(remotePrinter.Serial) ||
                string.IsNullOrWhiteSpace(remotePrinter.PrinterIp))
                continue;
            var localIdx = cfg.Printers.FindIndex(p =>
                !string.IsNullOrWhiteSpace(p.Serial) &&
                string.Equals(p.Serial.Trim(), remotePrinter.Serial.Trim(), StringComparison.OrdinalIgnoreCase));
            if (localIdx < 0) continue;
            var local = cfg.Printers[localIdx];
            var remoteIp = remotePrinter.PrinterIp.Trim();
            if (string.Equals(local.Ip.Trim(), remoteIp, StringComparison.OrdinalIgnoreCase)) continue;
            var learned = PrinterAddressFallback.NormalizeSecondAddress(remoteIp, local.Ip);
            if (learned is null) continue;
            if (string.Equals(local.SecondAddress ?? "", learned, StringComparison.OrdinalIgnoreCase)) continue;
            var updated = cfg.Printers.ToList();
            updated[localIdx] = local with { SecondAddress = learned };
            cfg = cfg with { Printers = updated };
            changed = true;
            Program.Log($"[machine-config] Printer '{local.Name}': dashboard reports it at {remoteIp} (local primary {local.Ip}) — recorded as second address; the re-scan promotes it after serial verification.");
        }

        // AUX-REACH PLUMBING (2026.1204.1798-aux-reach,
        // CONTRACT.md Sec. Q.1): the dashboard publishes
        // the per-printer AMS-unit -> nozzle map
        // (ams_nozzle_map) on the printer record — sync it
        // onto the serial-matched local printer. Only a
        // non-empty served map is ever applied: an absent
        // map (old dashboard) never clobbers a map the
        // bridge already knows, so the X2D default keeps
        // working against the old dashboard. Takes effect
        // at the next bridge restart (adapters are built
        // from the local list at startup; the registry
        // only rebuilds on an empty list).
        foreach (var remotePrinter in remote.Printers ?? new List<MachineConfigPrinter>())
        {
            if (string.IsNullOrWhiteSpace(remotePrinter.Serial)) continue;
            var served = remotePrinter.AmsNozzleMap;
            if (served is null || served.Count == 0) continue;
            if (AuxReach.ParseServedMap(served).Count == 0) continue;
            var localIdx = cfg.Printers.FindIndex(p =>
                !string.IsNullOrWhiteSpace(p.Serial) &&
                string.Equals(p.Serial.Trim(), remotePrinter.Serial.Trim(), StringComparison.OrdinalIgnoreCase));
            if (localIdx < 0) continue;
            var local = cfg.Printers[localIdx];
            if (MapsEqual(local.AmsNozzleMap, served)) continue;
            var updated = cfg.Printers.ToList();
            updated[localIdx] = local with { AmsNozzleMap = new Dictionary<string, int>(served) };
            cfg = cfg with { Printers = updated };
            changed = true;
            Program.Log($"[machine-config] Printer '{local.Name}': AMS-unit -> nozzle map updated from the dashboard ({string.Join(", ", served.OrderBy(kv => kv.Key).Select(kv => $"AMS{kv.Key}->{kv.Value}"))}).");
        }

        if (!string.IsNullOrWhiteSpace(remote.BridgeVersionLatest) &&
            !string.Equals(remote.BridgeVersionLatest.Trim(), Program.Version, StringComparison.Ordinal))
        {
            Program.Log($"[machine-config] This bridge is {Program.Version}; the dashboard's latest known bridge version is {remote.BridgeVersionLatest.Trim()}.");
        }

        // BRIDGE PRIORITY (2026.1111.2142): record the
        // dashboard-assigned ownership from owned_printers
        // (CONTRACT.md §Q.1). The list is the dashboard's
        // decision — computed from the bridge priority
        // order + heartbeat freshness — and the Worker
        // applies it to the adapters (deferred printers
        // stop connecting to MQTT). A failed fetch never
        // reaches here, so a stale fetch never wipes the
        // last known ownership; an empty list owns nothing.
        var owned = new HashSet<string>(
            (remote.OwnedPrinters ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var ownershipChanged = !HasOwnedList || !owned.SetEquals(OwnedPrinterIps);
        OwnedPrinterIps = owned;
        HasOwnedList = true;

        // §F.4 PROACTIVE RE-SCAN (2026.1129.1775): snapshot
        // the dashboard-recorded address per serial from
        // this fetch (see RecordedPrinters). A failed fetch
        // never reaches here, so a stale fetch never wipes
        // the last known record.
        var recorded = new Dictionary<string, MachineConfigPrinter>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in remote.Printers ?? new List<MachineConfigPrinter>())
        {
            if (string.IsNullOrWhiteSpace(p.Serial) || string.IsNullOrWhiteSpace(p.PrinterIp)) continue;
            recorded[p.Serial.Trim()] = p;
        }
        RecordedPrinters = recorded;

        // U1 STALE-RFID CORRECTION (2026.1206.1808-
        // u1-rfid-hardening): replace the stored corrections
        // wholesale from this fetch — including an EMPTY
        // list, which is a cleared correction, not a missing
        // field. A failed fetch never reaches here, so a
        // stale fetch never wipes the last known list; a
        // successful fetch with no corrections clears it.
        ToolheadCorrections = remote.ToolheadCorrections ?? new List<ToolheadCorrection>();
        Program.Log(ownershipChanged
            ? $"[machine-config] Owned printers: {(owned.Count == 0 ? "(none — this bridge owns no printer)" : string.Join(", ", owned))}."
            : "[machine-config] Owned printers unchanged.");

        if (changed)
        {
            try
            {
                Config.Save(cfg);
            }
            catch (Exception ex)
            {
                Program.Log($"[machine-config] Version {remote.MachineConfigVersion} fetched but could not be saved to the local config ({ex.Message}); it will be re-fetched.");
                return null;
            }
            Program.Log($"[machine-config] Version {remote.MachineConfigVersion} applied to the local bridge config.");
        }
        else
        {
            Program.Log($"[machine-config] Version {remote.MachineConfigVersion} checked (no local changes needed).");
        }
        LastAppliedVersion = remote.MachineConfigVersion;
        return changed ? cfg : null;
    }

    /// <summary>Content equality for an ams_nozzle_map
    /// (2026.1204.1798-aux-reach): same keys and values,
    /// keyed by the JSON string form. A served map with
    /// the same content is no change (no save, no log).</summary>
    private static bool MapsEqual(Dictionary<string, int>? left, Dictionary<string, int>? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || other != value) return false;
        return true;
    }
}
