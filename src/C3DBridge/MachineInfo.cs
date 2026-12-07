// C3D Print Bridge — slice-machine identity + hardware report
// (MULTI-BRIDGE, 2026.1108, slice priority queue).
//
// Two bridges can now run side by side (3d1PC #1, shop PC #2)
// without fighting over the same slice jobs. Each bridge
// identifies itself with a machine_id from bridge-config.json,
// and the dashboard routes each slice job to one machine only.
//
// The hardware strings here are REFERENCE ONLY — the dashboard
// stores them on the machine record so the Slice priority card
// can show them, and routing never reads them (it uses the
// priority order + live idle/busy). A field this PC cannot
// report is "" and the dashboard keeps its stored value, so a
// probe that fails never blanks a known spec. Nothing here is
// ever guessed: unknown stays blank.

using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace C3DBridge;

public static class MachineInfo
{
    /// <summary>Normalize a configured machine_id to the form
    /// the dashboard expects (lowercase, [a-z0-9_-] — the
    /// dashboard's sanitize_key alphabet). Returns (id, null)
    /// when usable; (null, null) when absent/blank (legacy
    /// mode); (null, reason) when the value carries
    /// characters the dashboard would strip — a bad id fails
    /// closed to legacy instead of registering a machine the
    /// dashboard cannot route to.</summary>
    public static (string? Id, string? Problem) NormalizeMachineId(string? raw)
    {
        var id = (raw ?? "").Trim().ToLowerInvariant();
        if (id.Length == 0) return (null, null);
        foreach (var ch in id)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_';
            if (!ok)
            {
                var shown = raw!.Trim();
                if (shown.Length > 40) shown = shown[..40] + "…";
                return (null, $"machine_id \"{shown}\" contains '{ch}', which is not a letter, digit, '-' or '_'");
            }
        }
        return (id, null);
    }

    /// <summary>Build the slice_machine heartbeat block the
    /// dashboard's Slice priority registration reads
    /// (C3D_Slice_Machines::report_from_heartbeat), or null
    /// when this bridge has no machine id (legacy mode —
    /// nothing is sent). slice_status is the live slice
    /// state ("idle" / "busy"); anything else is sent as
    /// null and the dashboard keeps its stored value.</summary>
    public static object? BuildSliceMachineBlock(string machineId, string? machineName, BridgeConfig cfg, string? sliceStatus, int scriptsVersion)
    {
        var hw = Hardware.Value;
        var status = sliceStatus == "busy" ? "busy" : sliceStatus == "idle" ? "idle" : null;
        // LOCAL PRINTER DETECTION (2026.1115.2147, contract
        // §Q.6): the installed Windows queues + the effective
        // label-printer name for the next job. The list is
        // cached (see LocalPrinters), so a heartbeat never
        // blocks on a slow driver; the effective name is
        // resolved against that cached list.
        var printers = LocalPrinters();
        var effective = ResolveThermalPrinterName(cfg, printers).PrinterName ?? "";
        return new
        {
            machine_id = machineId,
            name = string.IsNullOrWhiteSpace(machineName) ? machineId : machineName!.Trim(),
            cpu = hw.Cpu,
            gpu = hw.Gpu,
            ram = hw.Ram,
            storage = hw.Storage,
            os = hw.Os,
            slicers = SlicersPresent(cfg),
            slice_status = status,
            // SLICER LOCATION DETECTION (2026.1207, contract
            // §Q.2): one status word per known slicer plus
            // "fallback" — "found" / "not_found" / "not_set".
            // No resolved path is ever sent here: the
            // dashboard does not need paths (Marlena Dec 7,
            // 2026), the status is the whole report.
            slicer_status = SlicerResolver.SlicerStatus(cfg),
            // BRIDGE-CONFIG HEALTH (2026.1109.2139,
            // CONTRACT.md §Q.2): one entry per known slicer
            // with its configured path, whether the exe is
            // actually there, its file version, and ok /
            // not_configured / missing. The dashboard stores
            // it per machine and flags missing /
            // not_configured on the Slicer tab.
            slicer_config = SlicerConfigEntries(cfg),
            local_printers = printers,
            thermal_printer_name = effective,
            // SCRIPT VERSIONS (2026.1116.0211, contract
            // §T.3): the helper-scripts version this bridge
            // has applied (0 = not synced yet). The
            // dashboard stores it per machine and shows
            // Current / Behind on the Slicer tab.
            scripts_version = scriptsVersion,
        };
    }

    /// <summary>One paper size a Windows printer offers
    /// (contract §Q.6): name verbatim, width/height in
    /// hundredths of an inch, same units as PaperSize.</summary>
    public sealed record LocalPaperSize(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height);

    /// <summary>One installed Windows printer (contract
    /// §Q.6): queue name verbatim, whether it is the
    /// Windows default, whether it offers a 4x6 size
    /// (same rule as the print gate, so "offers 4x6"
    /// means exactly "can take a job"), and every paper
    /// size it reports. ALL installed printers are
    /// reported, not just 4x6-capable ones.</summary>
    public sealed record LocalPrinter(
        [property: JsonPropertyName("printer_name")] string PrinterName,
        [property: JsonPropertyName("is_default")] bool IsDefault,
        [property: JsonPropertyName("offers_4x6")] bool Offers4x6,
        [property: JsonPropertyName("paper_sizes")] IReadOnlyList<LocalPaperSize> PaperSizes,
        /// <summary>THERMAL PRINTER STATUS (2026.1207.1648,
        /// §S.6): the spooler state — "online" | "offline" |
        /// "out_of_paper" | "paused" | "error" | "unknown" —
        /// read at enumeration time (cached 5 min with the
        /// list). "unknown" when the state could not be read.
        /// The dashboard card shows it; the bridge never
        /// hardcodes a printer name here.</summary>
        [property: JsonPropertyName("status")] string Status = "unknown");

    // LOCAL PRINTER DETECTION (2026.1115.2147, contract
    // §Q.6): the installed-printer list, cached for 5
    // minutes. Enumeration reads every printer's
    // PaperSizes from the spooler — cheap on a healthy
    // machine, but a hung driver (e.g. an offline network
    // printer) could stall the heartbeat if it ran inline
    // every 30-60 s. So a heartbeat never enumerates
    // inline: it serves the cache and a background task
    // refreshes it when stale. A refresh that fails (or
    // times out) keeps the last known list; the dashboard
    // never blanks a stored list on an empty report, so a
    // failed enumeration is a stale list, never a vanished
    // one. Print-time resolution (ResolveThermalPrinterName
    // via LocalPrintersFresh) is the only synchronous path,
    // bounded by a 10-second timeout.
    private static readonly object _localPrintersLock = new();
    private static IReadOnlyList<LocalPrinter>? _localPrintersCache;
    private static DateTime _localPrintersCacheAt = DateTime.MinValue;
    private static DateTime _localPrintersLastAttempt = DateTime.MinValue;
    private static bool _localPrintersRefreshRunning;
    private static readonly TimeSpan LocalPrintersCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LocalPrintersAttemptThrottle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LocalPrintersEnumerateTimeout = TimeSpan.FromSeconds(10);
    private static readonly IReadOnlyList<LocalPrinter> NoLocalPrinters = Array.Empty<LocalPrinter>();

    /// <summary>The installed Windows printers, from the
    /// cache when fresh (≤ 5 minutes). When stale, kicks
    /// off a background refresh and returns the last known
    /// list (or empty on the very first call) — never
    /// blocks the heartbeat on a driver. A failed refresh
    /// is retried at most once a minute.</summary>
    public static IReadOnlyList<LocalPrinter> LocalPrinters()
    {
        lock (_localPrintersLock)
        {
            if (_localPrintersCache is not null && DateTime.UtcNow - _localPrintersCacheAt < LocalPrintersCacheTtl)
                return _localPrintersCache;
            if (_localPrintersRefreshRunning || DateTime.UtcNow - _localPrintersLastAttempt < LocalPrintersAttemptThrottle)
                return _localPrintersCache ?? NoLocalPrinters;
            _localPrintersRefreshRunning = true;
            _localPrintersLastAttempt = DateTime.UtcNow;
        }
        _ = Task.Run(() =>
        {
            try
            {
                var list = EnumerateLocalPrinters();
                lock (_localPrintersLock)
                {
                    _localPrintersCache = list;
                    _localPrintersCacheAt = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                Program.Log($"[printers] Local printer enumeration failed ({ex.Message}); keeping the last known list.");
            }
            finally
            {
                lock (_localPrintersLock) { _localPrintersRefreshRunning = false; }
            }
        });
        lock (_localPrintersLock) { return _localPrintersCache ?? NoLocalPrinters; }
    }

    /// <summary>The installed Windows printers, enumerated
    /// fresh right now (print-time path — the auto-pick is
    /// evaluated per job, always fresh). Bounded by a
    /// 10-second timeout; on timeout or failure the last
    /// known list is returned instead, so a hung driver
    /// delays a job by 10 seconds at most, never stalls
    /// it forever.</summary>
    public static IReadOnlyList<LocalPrinter> LocalPrintersFresh()
    {
        try
        {
            var task = Task.Run(EnumerateLocalPrinters);
            if (task.Wait(LocalPrintersEnumerateTimeout))
            {
                var list = task.Result;
                lock (_localPrintersLock)
                {
                    _localPrintersCache = list;
                    _localPrintersCacheAt = DateTime.UtcNow;
                }
                return list;
            }
            Program.Log("[printers] Local printer enumeration timed out after 10 seconds; using the last known list.");
        }
        catch (Exception ex)
        {
            Program.Log($"[printers] Local printer enumeration failed ({ex.Message}); using the last known list.");
        }
        return LocalPrinters();
    }

    /// <summary>Enumerate the installed Windows printers
    /// once, right now. Per printer inside try/catch — a
    /// driver that throws on PaperSizes skips that one
    /// printer (logged once) instead of losing the whole
    /// list. Off Windows there is no printing subsystem,
    /// so the list is empty (the Linux harness path).</summary>
    public static List<LocalPrinter> EnumerateLocalPrinters()
    {
        var list = new List<LocalPrinter>();
        if (!OperatingSystem.IsWindows()) return list;
        System.Drawing.Printing.PrinterSettings.StringCollection installed;
        try { installed = PrinterSettings.InstalledPrinters; }
        catch (Exception ex)
        {
            Program.Log($"[printers] Could not list installed printers ({ex.Message}).");
            return list;
        }
        var defaultName = "";
        try { defaultName = new PrinterSettings().PrinterName ?? ""; } catch { /* no default */ }
        foreach (string? name in installed)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            try
            {
                var settings = new PrinterSettings { PrinterName = name };
                var sizes = new List<LocalPaperSize>();
                foreach (PaperSize size in settings.PaperSizes)
                    sizes.Add(new LocalPaperSize(size.PaperName ?? "", size.Width, size.Height));
                var offers = ThermalPaper.Find4x6PaperSize(settings) is not null;
                list.Add(new LocalPrinter(
                    name,
                    string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase),
                    offers,
                    sizes,
                    ThermalPrinterState.GetState(name).Status));
            }
            catch (Exception ex)
            {
                Program.Log($"[printers] Skipping printer '{name}': could not read its paper sizes ({ex.Message}).");
            }
        }
        return list;
    }

    /// <summary>LOCAL PRINTER DETECTION (2026.1115.2147,
    /// contract §Q.6): the effective label-printer name
    /// for the next job, resolved fresh from the
    /// detected list when no printer is selected.
    ///   - A configured selection (local config, set by
    ///     the dashboard or by hand) always wins — the
    ///     auto-pick never overrides an explicit pick.
    ///     Existence + 4x6 are validated at print time
    ///     by PrintPng, so a stale selection fails
    ///     honestly there, not here.
    ///   - No selection and exactly one detected printer
    ///     offers 4x6 → auto-pick it (AutoPicked true).
    ///   - No selection and two or more offer 4x6 →
    ///     Problem, never guess between label printers.
    ///   - No selection and none offers 4x6 → Problem.
    ///   - No selection and enumeration returned nothing
    ///     → the last-resort local default ("Y43BT Label");
    ///     the print validates the queue exists.
    /// detectedPrinters null means "enumerate fresh"
    /// (print-time path); pass a list to resolve against
    /// a known list (heartbeat path passes the cached
    /// list; the harness passes synthetic lists).</summary>
    public static (string? PrinterName, string? Problem, bool AutoPicked) ResolveThermalPrinterName(
        BridgeConfig cfg, IReadOnlyList<LocalPrinter>? detectedPrinters = null)
    {
        var selected = (cfg.ThermalPrinterName ?? "").Trim();
        if (selected.Length > 0) return (selected, null, false);
        var printers = detectedPrinters ?? LocalPrintersFresh();
        if (printers.Count == 0) return ("Y43BT Label", null, false);
        var fourBySix = printers.Where(p => p.Offers4x6).Select(p => p.PrinterName).ToList();
        if (fourBySix.Count == 1) return (fourBySix[0], null, true);
        if (fourBySix.Count == 0)
            return (null, "No printer on this PC offers a 4x6 paper size — pick a label printer in Settings.", false);
        return (null, $"More than one 4x6 printer detected ({string.Join(", ", fourBySix)}) — pick one in Settings.", false);
    }

    /// <summary>The three known slicer words, in the order
    /// the dashboard lists them.</summary>
    public static readonly string[] KnownSlicers = { "bambu-studio", "snapmaker-orca", "orcaslicer" };

    /// <summary>Exe file name for a slicer word — the PRIMARY
    /// name the slicer's own installer puts on disk.
    /// OrcaSlicer's is the hyphenated orca-slicer.exe (the
    /// unhyphenated orcaslicer.exe is a fallback variant in
    /// SlicerInstaller.Specs, not the primary — Dec 3, 2026:
    /// the installer looked for the unhyphenated name only
    /// and falsely reported OrcaSlicer FAILED when it was
    /// installed). Single-name callers (SlicerSetup) must use
    /// SlicerResolver for every variant, never this alone.</summary>
    public static string ExeNameFor(string slicer) => slicer switch
    {
        "bambu-studio" => "bambu-studio.exe",
        "snapmaker-orca" => "snapmaker-orca.exe",
        "orcaslicer" => "orca-slicer.exe",
        _ => "",
    };

    /// <summary>Configured exe path for a slicer word, or
    /// null/blank when unconfigured.</summary>
    public static string? ConfiguredPathFor(BridgeConfig cfg, string slicer) => slicer switch
    {
        "bambu-studio" => cfg.SlicerBambuStudioPath,
        "snapmaker-orca" => cfg.SlicerSnapmakerOrcaPath,
        "orcaslicer" => cfg.SlicerOrcaslicerPath,
        _ => null,
    };

    /// <summary>Return a config with one slicer's exe path
    /// replaced. The caller loads first and saves after —
    /// every other field is kept.</summary>
    public static BridgeConfig WithSlicerPath(BridgeConfig cfg, string slicer, string path) => slicer switch
    {
        "bambu-studio" => cfg with { SlicerBambuStudioPath = path },
        "snapmaker-orca" => cfg with { SlicerSnapmakerOrcaPath = path },
        "orcaslicer" => cfg with { SlicerOrcaslicerPath = path },
        _ => cfg,
    };

    /// <summary>BRIDGE-CONFIG HEALTH (2026.1109.2139): the
    /// slicer_config array for the slice_machine block —
    /// one entry per known slicer: { slicer, path, exists,
    /// version, status }. status is ok (path set + exe
    /// exists) / not_configured (no path) / missing (path
    /// set, exe not found). version is the exe file
    /// version, or '' when it cannot be read. Checked live
    /// on every heartbeat, like SlicersPresent.</summary>
    public static List<object> SlicerConfigEntries(BridgeConfig cfg)
    {
        var entries = new List<object>();
        foreach (var slicer in KnownSlicers)
        {
            var path = (ConfiguredPathFor(cfg, slicer) ?? "").Trim();
            var exists = path.Length > 0 && SlicerExists(path);
            var version = "";
            if (exists)
            {
                try { version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
                catch { version = ""; }
            }
            var status = path.Length == 0 ? "not_configured" : exists ? "ok" : "missing";
            entries.Add(new
            {
                slicer,
                path,
                exists,
                version,
                status,
            });
        }
        return entries;
    }

    /// <summary>Which of the three known slicers are actually
    /// installed on this PC, by the dashboard's slicer keys.
    /// Detection-based (SlicerResolver): a slicer counts as
    /// present when its exe is located — configured path or
    /// detected (registry, known locations, PATH) — so an
    /// installed slicer that was never configured still
    /// shows up, and a stale configured path pointing at a
    /// moved/deleted install does not hide the real one.
    /// Checked live on every heartbeat, so a slicer
    /// installed mid-run shows up without a restart.</summary>
    public static List<string> SlicersPresent(BridgeConfig cfg)
    {
        var list = new List<string>();
        foreach (var slicer in KnownSlicers)
        {
            if (SlicerResolver.ResolvePath(slicer, cfg) is not null)
                list.Add(slicer);
        }
        return list;
    }

    private static bool SlicerExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return File.Exists(path.Trim()); } catch { return false; }
    }

    // Hardware does not change while the bridge runs, so it is
    // probed once and cached. A probe that throws returns ""
    // for that field — never a crash, never a guess.
    private sealed record HardwareInfo(string Cpu, string Gpu, string Ram, string Storage, string Os);

    private static readonly Lazy<HardwareInfo> Hardware = new(CollectHardware);

    private static HardwareInfo CollectHardware()
    {
        return new HardwareInfo(
            Cpu: CpuDescription(),
            Gpu: GpuDescription(),
            Ram: RamDescription(),
            Storage: StorageDescription(),
            Os: OsDescription());
    }

    private static string CpuDescription()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return "";
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key is null) return "";
            var name = (key.GetValue("ProcessorNameString") as string ?? "").Trim();
            name = name.Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
                .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
                .Replace("  ", " ").Trim();
            var cores = Environment.ProcessorCount;
            var mhz = key.GetValue("~MHz");
            var clock = mhz is int m && m > 0 ? $" @ {m / 1000.0:0.0} GHz" : "";
            if (name.Length == 0) return cores > 0 ? $"{cores} cores" : "";
            return $"{name}, {cores} cores{clock}";
        }
        catch { return ""; }
    }

    private static string GpuDescription()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return "";
            // Display adapters live under the display class GUID.
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return "";
            var names = new List<string>();
            foreach (var sub in cls.GetSubKeyNames())
            {
                if (sub.Length != 4 || !int.TryParse(sub, out _)) continue; // 0000, 0001, …
                using var dev = cls.OpenSubKey(sub);
                var desc = (dev?.GetValue("DriverDesc") as string ?? "").Trim();
                if (desc.Length > 0 && !names.Contains(desc, StringComparer.OrdinalIgnoreCase))
                    names.Add(desc);
            }
            return string.Join("; ", names);
        }
        catch { return ""; }
    }

    private static string RamDescription()
    {
        try
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (bytes <= 0) return "";
            return $"{bytes / 1024.0 / 1024.0 / 1024.0:0} GB";
        }
        catch { return ""; }
    }

    private static string StorageDescription()
    {
        try
        {
            long total = 0, free = 0;
            var count = 0;
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                try
                {
                    total += drive.TotalSize;
                    free += drive.TotalFreeSpace;
                    count++;
                }
                catch { /* one unreadable drive must not hide the rest */ }
            }
            if (count == 0 || total <= 0) return "";
            const double gb = 1024.0 * 1024.0 * 1024.0;
            return $"{total / gb:N0} GB total across {count} drive(s) ({free / gb:N0} GB free)";
        }
        catch { return ""; }
    }

    private static string OsDescription()
    {
        try { return RuntimeInformation.OSDescription.Trim(); }
        catch { return ""; }
    }
}
