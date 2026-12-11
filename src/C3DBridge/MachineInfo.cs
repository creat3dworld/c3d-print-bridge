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
        // STARTUP SCAN (Marlena, Dec 11 2026): the cache starts
        // empty, so the FIRST heartbeat/status after bridge
        // start always does the full device enumeration
        // (CPU/GPU/RAM/OS/all drives) — the hourly re-scan
        // never replaces or delays the startup check. Only
        // after that first collection does the 1-hour TTL
        // apply. Printers likewise start enumerating on the
        // first call (5-min background cache) and slicers are
        // checked live below on every heartbeat.
        var hw = HardwareCache.Get().Value;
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
            // HOURLY SYSTEM INFO (2026.1211.1532-hourly-system-info,
            // contract §D.4): per-drive fixed ready drives as
            // enumerated at the last hourly refresh — dynamic, no
            // hardcoded drive letters — plus when that snapshot
            // was taken (Unix seconds). Legacy storage aggregate
            // above is kept, derived from the same snapshot.
            drives = hw.Drives,
            system_info_updated_at = hw.SystemInfoUpdatedAt,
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
    public static readonly TimeSpan LocalPrintersCacheTtl = TimeSpan.FromMinutes(5);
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

    // HOURLY SYSTEM INFO (2026.1211.1532-hourly-system-info):
    // hardware is re-enumerated at most once an hour, not probed
    // once and cached forever. Every refresh re-runs the whole
    // enumeration — CPU, GPU/display adapters (registry display
    // class), RAM, OS, and ALL fixed ready drives present at
    // that moment (DriveInfo.GetDrives(), dynamic: a drive
    // added/removed mid-run appears/disappears at the next
    // refresh without a bridge restart; no drive letter is
    // hardcoded). Printers refresh faster (LocalPrinters, 5-min
    // background cache) and slicers are checked live on every
    // heartbeat (SlicersPresent / SlicerResolver), so every
    // device class is re-enumerated within an hour. A probe
    // that throws returns "" / skips that one drive — never a
    // crash, never a guess.
    public static readonly TimeSpan SystemInfoCacheTtl = TimeSpan.FromHours(1);

    /// <summary>One fixed ready drive in the slice_machine
    /// block (contract §D.4): drive label as enumerated
    /// (e.g. "C:"), total and free bytes at refresh time.</summary>
    public sealed record DriveEntry(
        [property: JsonPropertyName("drive")] string Drive,
        [property: JsonPropertyName("total_bytes")] long TotalBytes,
        [property: JsonPropertyName("free_bytes")] long FreeBytes);

    /// <summary>One raw drive candidate before filtering —
    /// the pure input SelectFixedReadyDrives tests against,
    /// so enumeration refresh (drive added/removed) is
    /// provable without real hardware.</summary>
    public sealed record DriveCandidate(
        string Drive, bool IsFixed, bool IsReady, long TotalBytes, long FreeBytes);

    /// <summary>Keep only fixed, ready drives with a usable
    /// label, normalize "C:\\" to "C:", de-duplicate by
    /// label (first wins), sort by label. Dynamic: whatever
    /// the enumeration returned is what is reported.</summary>
    public static List<DriveEntry> SelectFixedReadyDrives(IEnumerable<DriveCandidate> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<DriveEntry>();
        foreach (var c in candidates)
        {
            if (!c.IsFixed || !c.IsReady) continue;
            var label = (c.Drive ?? "").Trim().TrimEnd('\\', '/');
            if (label.Length == 0) label = (c.Drive ?? "").Trim();
            if (label.Length == 0 || !seen.Add(label)) continue;
            list.Add(new DriveEntry(label, Math.Max(0, c.TotalBytes), Math.Max(0, c.FreeBytes)));
        }
        list.Sort((a, b) => string.Compare(a.Drive, b.Drive, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// <summary>Thread-safe expiring cache with an injected
    /// clock and collector, so cache-expiry / re-enumeration
    /// is unit-testable: Get() serves the cached value while
    /// younger than the TTL and re-collects (under the lock,
    /// so concurrent heartbeats trigger exactly one refresh)
    /// once it is at least TTL old. A collector that throws
    /// keeps the last good value (its timestamp stays old, so
    /// the next Get retries); with no good value yet the
    /// exception propagates. The collector receives the
    /// collection timestamp so the snapshot can stamp itself
    /// (system_info_updated_at) with exactly that moment.</summary>
    public sealed class ExpiringCache<T>
    {
        private readonly object _lock = new();
        private readonly Func<DateTimeOffset, T> _collect;
        private readonly Func<DateTimeOffset> _clock;
        private readonly TimeSpan _ttl;
        private T? _value;
        private DateTimeOffset _collectedAt;
        private bool _hasValue;

        public ExpiringCache(Func<DateTimeOffset, T> collect, Func<DateTimeOffset> clock, TimeSpan ttl)
        {
            _collect = collect;
            _clock = clock;
            _ttl = ttl;
        }

        public (T Value, DateTimeOffset CollectedAt) Get()
        {
            lock (_lock)
            {
                var now = _clock();
                if (_hasValue && now - _collectedAt < _ttl)
                    return (_value!, _collectedAt);
                try
                {
                    var fresh = _collect(now);
                    _value = fresh;
                    _collectedAt = now;
                    _hasValue = true;
                    return (fresh, now);
                }
                catch
                {
                    if (_hasValue) return (_value!, _collectedAt);
                    throw;
                }
            }
        }
    }

    private sealed record HardwareInfo(
        string Cpu, string Gpu, string Ram, string Storage, string Os,
        IReadOnlyList<DriveEntry> Drives, long SystemInfoUpdatedAt);

    private static readonly ExpiringCache<HardwareInfo> HardwareCache = new(
        CollectHardware, () => DateTimeOffset.UtcNow, SystemInfoCacheTtl);

    private static HardwareInfo CollectHardware(DateTimeOffset collectedAt)
    {
        var drives = CollectDrives();
        return new HardwareInfo(
            Cpu: CpuDescription(),
            Gpu: GpuDescription(),
            Ram: RamDescription(),
            Storage: StorageDescription(drives),
            Os: OsDescription(),
            Drives: drives,
            SystemInfoUpdatedAt: collectedAt.ToUnixTimeSeconds());
    }

    /// <summary>Enumerate every drive present right now and
    /// keep the fixed ready ones. Per-drive try/catch: one
    /// unreadable drive must not hide the rest.</summary>
    private static List<DriveEntry> CollectDrives()
    {
        var candidates = new List<DriveCandidate>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    var ready = drive.IsReady;
                    candidates.Add(new DriveCandidate(
                        drive.Name,
                        drive.DriveType == DriveType.Fixed,
                        ready,
                        ready ? drive.TotalSize : 0,
                        ready ? drive.TotalFreeSpace : 0));
                }
                catch { /* one unreadable drive must not hide the rest */ }
            }
        }
        catch { return new List<DriveEntry>(); }
        return SelectFixedReadyDrives(candidates);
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

    /// <summary>Legacy aggregate storage string, derived
    /// from the same hourly drive snapshot as drives[] so
    /// the two can never disagree.</summary>
    private static string StorageDescription(IReadOnlyList<DriveEntry> drives)
    {
        long total = 0, free = 0;
        foreach (var d in drives) { total += d.TotalBytes; free += d.FreeBytes; }
        if (drives.Count == 0 || total <= 0) return "";
        const double gb = 1024.0 * 1024.0 * 1024.0;
        return $"{total / gb:N0} GB total across {drives.Count} drive(s) ({free / gb:N0} GB free)";
    }

    private static string OsDescription()
    {
        try { return RuntimeInformation.OSDescription.Trim(); }
        catch { return ""; }
    }
}
