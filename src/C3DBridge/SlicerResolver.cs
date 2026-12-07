// C3D Print Bridge — slicer install-location auto-detection
// (2026.1207-slicer-location-detect, Marlena Dec 7, 2026:
// "Don't need to know where each bridge software is installed.
// The bridge will know and should detect it.")
//
// For each of the three known slicers, finds the exe by searching
// in this order:
//   (1) the configured path, IF the file exists (a configured
//       path pointing at a missing file does not count —
//       detection falls through to the real install instead
//       of failing on the stale path);
//   (2) the Windows registry uninstall entries (HKLM/HKCU
//       Uninstall, including the WOW6432Node view, matched by
//       DisplayName; the InstallLocation — else the DisplayIcon
//       directory — is searched for every known exe name);
//   (3) known install locations (the dashboard default location
//       + slicer subfolders, Program Files\<Display>, Program
//       Files (x86)\<Display>, D:\C3D-Tools\Slicers\<folders>);
//   (4) PATH.
// Every known exe-name variant is tried, from
// SlicerInstaller.Specs' ExeNames table — the single source of
// truth. OrcaSlicer's primary name is the hyphenated
// orca-slicer.exe (MachineInfo.ExeNameFor); the unhyphenated
// orcaslicer.exe is a fallback variant only (Dec 3, 2026: the
// installer looked for the unhyphenated name only and falsely
// reported OrcaSlicer FAILED when it was installed).
//
// A resolved path is never logged in full and never sent to the
// dashboard: callers log only the slicer key + found/not-found +
// source label, and the status push carries only the
// slicer_status map (found / not_found / not_set, contract
// §Q.2). A detected path is a fallback, not a replacement for
// a working configured one — SlicerSetup only writes it into
// the local bridge config when the configured path is blank or
// points at a missing exe, never over a path that still exists.

using Microsoft.Win32;

namespace C3DBridge;

public static class SlicerResolver
{
    /// <summary>One Windows uninstall entry (registry data,
    /// no registry access): the display name, the install
    /// directory, and the display-icon path (whose directory
    /// is tried when InstallLocation is blank). A harness
    /// can pass synthetic entries; the live path enumerates
    /// the real registry (SearchUninstallEntries).</summary>
    public sealed record UninstallEntry(
        string DisplayName,
        string? InstallLocation,
        string? DisplayIcon);

    /// <summary>One resolution: the exe path found (null when
    /// nothing was found) and where it came from. Source is
    /// "configured" (the configured path exists) / "registry"
    /// / "known_location" / "path" (PATH) / "not_found". The
    /// source label — never the path — is what callers log.</summary>
    public sealed record SlicerResolution(string? Path, string Source);

    /// <summary>The SlicerInstaller spec for a slicer word,
    /// or null for an unknown word. Specs is the single source
    /// of truth for exe-name variants.</summary>
    public static SlicerInstaller.SlicerSpec? SpecFor(string slicer) =>
        SlicerInstaller.Specs.FirstOrDefault(s =>
            string.Equals(s.Key, (slicer ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Display folder name for a slicer spec, for
    /// the "&lt;root&gt;\&lt;Display&gt;\&lt;exe&gt;" search — e.g. a
    /// default location holding a "Bambu Studio" subfolder.</summary>
    public static string DisplayNameFor(SlicerInstaller.SlicerSpec spec) => spec.Display;

    /// <summary>No-space folder name for a slicer spec, for
    /// the "&lt;root&gt;\&lt;NoSpace&gt;\&lt;exe&gt;" search — e.g. a
    /// default location holding a "BambuStudio" subfolder
    /// (no space) instead of "Bambu Studio".</summary>
    public static string NoSpaceNameFor(SlicerInstaller.SlicerSpec spec) =>
        spec.Display.Replace(" ", "", StringComparison.Ordinal);

    /// <summary>Program Files root: the system's Program
    /// Files folder when the runtime knows one, else the
    /// literal C:\Program Files (the old code hardcoded it;
    /// on Linux the folder resolves empty and the literal
    /// is kept so the candidate list is pinnable — a
    /// Windows path never matches a file here, so it is
    /// harmless off Windows).</summary>
    private static string ProgramFilesRoot()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return string.IsNullOrWhiteSpace(pf) ? @"C:\Program Files" : pf.Trim();
    }

    /// <summary>Program Files (x86) root, same rule.</summary>
    private static string ProgramFilesX86Root()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return string.IsNullOrWhiteSpace(pf) ? @"C:\Program Files (x86)" : pf.Trim();
    }

    /// <summary>Joins two parts of a WINDOWS path with a
    /// literal backslash, so the result is an exact Windows
    /// path on any OS (Path.Combine would use '/' off
    /// Windows and break exact-string pins such as the
    /// updater harness's ProgramFilesCandidates check).</summary>
    private static string WinJoin(string a, string b) => a.TrimEnd('\\', '/') + "\\" + b;

    /// <summary>Program Files candidate exe paths for a
    /// slicer: Program Files\&lt;Display&gt; with every known
    /// exe-name variant. (SlicerSetup.ProgramFilesCandidates
    /// delegates here; the updater harness pins that method.)</summary>
    public static IEnumerable<string> ProgramFilesCandidates(SlicerInstaller.SlicerSpec spec)
    {
        foreach (var exe in spec.ExeNames)
            yield return WinJoin(WinJoin(ProgramFilesRoot(), spec.Display), exe);
    }

    /// <summary>Extra slicer subfolder names tried under a
    /// root directory, beyond the spec key / display / no-space
    /// names. Snapmaker Orca's fork build lives in
    /// "SnapmakerOrca-Fixed" (the fork installed on 3d1PC) —
    /// a folder name no spec field derives, so it is listed
    /// here with its reason, not hidden in a second table.</summary>
    private static IEnumerable<string> ExtraSubfolders(SlicerInstaller.SlicerSpec spec)
    {
        if (string.Equals(spec.Key, "snapmaker-orca", StringComparison.OrdinalIgnoreCase))
            yield return "SnapmakerOrca-Fixed";
    }

    /// <summary>Known install-location directories for a
    /// slicer, in search order, deduplicated: the dashboard
    /// default location (the root itself, then the slicer-key
    /// / display / no-space subfolders), Program
    /// Files\&lt;Display&gt;, Program Files (x86)\&lt;Display&gt;,
    /// and the shop's D:\C3D-Tools\Slicers root (itself, then
    /// the same subfolders) — the D: root is a known location
    /// so detection works even when no default location was
    /// ever configured. Pure (no disk access), so the harness
    /// can pin the roots. Program Files roots fall back to the
    /// literal C:\ paths when the runtime reports none (off
    /// Windows), so the list is pinnable anywhere — a Windows
    /// path never matches a file off Windows.</summary>
    public static IReadOnlyList<string> KnownLocationDirs(SlicerInstaller.SlicerSpec spec, BridgeConfig cfg)
    {
        var dirs = new List<string>();
        void Add(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var d = dir.Trim();
            if (!dirs.Contains(d, StringComparer.OrdinalIgnoreCase)) dirs.Add(d);
        }
        void AddRootWithSubfolders(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var r = root.Trim();
            Add(r);
            Add(Path.Combine(r, spec.Key));
            Add(Path.Combine(r, spec.Display));
            Add(Path.Combine(r, NoSpaceNameFor(spec)));
            foreach (var extra in ExtraSubfolders(spec))
                Add(Path.Combine(r, extra));
        }
        void AddWindowsRootWithSubfolders(string root)
        {
            Add(root);
            Add(WinJoin(root, spec.Key));
            Add(WinJoin(root, spec.Display));
            Add(WinJoin(root, NoSpaceNameFor(spec)));
            foreach (var extra in ExtraSubfolders(spec)) Add(WinJoin(root, extra));
        }

        if (cfg.SlicerDefaultLocations.TryGetValue(spec.Key, out var loc)
            && !string.IsNullOrWhiteSpace(loc))
            AddRootWithSubfolders(loc);
        Add(WinJoin(ProgramFilesRoot(), spec.Display));
        Add(WinJoin(ProgramFilesX86Root(), spec.Display));
        AddWindowsRootWithSubfolders(@"D:\C3D-Tools\Slicers");
        return dirs;
    }

    /// <summary>Enumerate the real Windows uninstall entries
    /// (HKLM + HKCU, Uninstall + WOW6432Node). Off Windows
    /// there is no registry, so the list is empty — never a
    /// throw, never a guess. One unreadable key skips that
    /// entry instead of losing the whole list.</summary>
    public static IReadOnlyList<UninstallEntry> SearchUninstallEntries()
    {
        var list = new List<UninstallEntry>();
        if (!OperatingSystem.IsWindows()) return list;
        var roots = new (RegistryKey Hive, string Path)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, path) in roots)
        {
            try
            {
                using var key = hive.OpenSubKey(path);
                if (key is null) continue;
                foreach (var sub in key.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = key.OpenSubKey(sub);
                        if (entry is null) continue;
                        var display = (entry.GetValue("DisplayName") as string ?? "").Trim();
                        if (display.Length == 0) continue;
                        var install = entry.GetValue("InstallLocation") as string;
                        var icon = entry.GetValue("DisplayIcon") as string;
                        list.Add(new UninstallEntry(display,
                            string.IsNullOrWhiteSpace(install) ? null : install.Trim(),
                            string.IsNullOrWhiteSpace(icon) ? null : icon.Trim()));
                    }
                    catch { /* one unreadable entry is a miss, not a crash */ }
                }
            }
            catch { /* one unreadable root is a miss, not a crash */ }
        }
        return list;
    }

    /// <summary>Find a slicer's exe in uninstall entries: an
    /// entry whose DisplayName contains the spec's display
    /// name, searched in its InstallLocation directory (else
    /// the DisplayIcon directory) for every known exe name.
    /// The exe-name check is the real filter — a loose
    /// DisplayName match without the slicer's exe on disk is
    /// not a find. Pure over the given entries (no registry
    /// access), so the harness can pin it with synthetic
    /// entries. Returns the first path that actually exists,
    /// or null.</summary>
    public static string? FindInUninstallEntries(SlicerInstaller.SlicerSpec spec, IReadOnlyList<UninstallEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!entry.DisplayName.Contains(spec.Display, StringComparison.OrdinalIgnoreCase))
                continue;
            var dirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(entry.InstallLocation))
                dirs.Add(entry.InstallLocation.Trim());
            var iconDir = DisplayIconDirectory(entry.DisplayIcon);
            if (iconDir is not null) dirs.Add(iconDir);
            foreach (var dir in dirs)
            {
                foreach (var exe in spec.ExeNames)
                {
                    var candidate = Path.Combine(dir, exe);
                    try { if (File.Exists(candidate)) return candidate; } catch { /* a miss, not a crash */ }
                }
            }
        }
        return null;
    }

    /// <summary>Directory holding a DisplayIcon value
    /// ("C:\...\orca-slicer.exe,0", optionally quoted) — the
    /// icon index after the comma is stripped. Null when the
    /// value carries no usable directory.</summary>
    private static string? DisplayIconDirectory(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        var v = displayIcon.Trim().Trim('"');
        var comma = v.IndexOf(',');
        if (comma >= 0) v = v[..comma].Trim().Trim('"');
        if (v.Length == 0) return null;
        try
        {
            var dir = Path.GetDirectoryName(v);
            return string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch { return null; }
    }

    /// <summary>Resolve a slicer's exe, in order: (1) the
    /// configured path, IF the file exists; (2) the registry
    /// uninstall entries; (3) the known install locations;
    /// (4) PATH. registryEntries null means "enumerate the
    /// real registry now" (live path); pass a list to search
    /// those entries instead (harness). pathEnv null means
    /// "read PATH now"; pass a value to search that PATH
    /// instead (harness). Never throws: every step treats a
    /// miss as "not here" and moves on. The returned path is
    /// for internal use (slicing, config save) — it is never
    /// logged in full and never sent to the dashboard; log
    /// only the slicer key + Source.</summary>
    public static SlicerResolution Resolve(
        SlicerInstaller.SlicerSpec spec, BridgeConfig cfg,
        IReadOnlyList<UninstallEntry>? registryEntries = null,
        string? pathEnv = null)
    {
        var configured = (MachineInfo.ConfiguredPathFor(cfg, spec.Key) ?? "").Trim();
        if (configured.Length > 0)
        {
            try { if (File.Exists(configured)) return new SlicerResolution(configured, "configured"); }
            catch { /* a stale configured path falls through to detection */ }
        }
        var entries = registryEntries ?? SearchUninstallEntries();
        var fromRegistry = FindInUninstallEntries(spec, entries);
        if (fromRegistry is not null) return new SlicerResolution(fromRegistry, "registry");
        foreach (var dir in KnownLocationDirs(spec, cfg))
        {
            foreach (var exe in spec.ExeNames)
            {
                var candidate = Path.Combine(dir, exe);
                try { if (File.Exists(candidate)) return new SlicerResolution(candidate, "known_location"); }
                catch { /* a miss, not a crash */ }
            }
        }
        var path = pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            var d = dir.Trim();
            if (d.Length == 0) continue;
            foreach (var exe in spec.ExeNames)
            {
                var candidate = Path.Combine(d, exe);
                try { if (File.Exists(candidate)) return new SlicerResolution(candidate, "path"); }
                catch { /* a miss, not a crash */ }
            }
        }
        return new SlicerResolution(null, "not_found");
    }

    /// <summary>Resolve by slicer word; an unknown word
    /// resolves to not_found, never a guess.</summary>
    public static SlicerResolution Resolve(
        string slicer, BridgeConfig cfg,
        IReadOnlyList<UninstallEntry>? registryEntries = null,
        string? pathEnv = null)
    {
        var spec = SpecFor(slicer);
        if (spec is null) return new SlicerResolution(null, "not_found");
        return Resolve(spec, cfg, registryEntries, pathEnv);
    }

    /// <summary>Resolved exe path, or null when nothing was
    /// found. The convenience wrapper for slicing and the
    /// self-test: they need the path, not the source.</summary>
    public static string? ResolvePath(SlicerInstaller.SlicerSpec spec, BridgeConfig cfg) =>
        Resolve(spec, cfg).Path;

    /// <summary>Resolved exe path by slicer word, or null.</summary>
    public static string? ResolvePath(string slicer, BridgeConfig cfg) =>
        Resolve(slicer, cfg).Path;

    /// <summary>The fallback install directory from the
    /// config (the "fallback" key of slicer_default_locations),
    /// or "" when not set.</summary>
    public static string FallbackDir(BridgeConfig cfg)
    {
        if (cfg.SlicerDefaultLocations.TryGetValue("fallback", out var fb)
            && !string.IsNullOrWhiteSpace(fb))
            return fb.Trim();
        return "";
    }

    /// <summary>The slicer_status map for the status push
    /// (contract §Q.2): one entry per known slicer plus
    /// "fallback", each "found" / "not_found" / "not_set" —
    /// and NOTHING else. No resolved path is ever in this
    /// map: the dashboard does not need paths (Marlena Dec 7,
    /// 2026), the status is the whole report.
    ///   slicer "found": the exe was located (configured or
    ///     detected). "not_found": a path was configured but
    ///     the file is missing and no install was detected,
    ///     OR nothing was configured/detected but a fallback
    ///     directory IS set (the bridge knows where slicers
    ///     should go, and this one is not there). "not_set":
    ///     no configured path, no install detected, AND no
    ///     fallback directory set.
    ///   "fallback" "found": a fallback directory is set and
    ///     exists; "not_found": set but the directory does not
    ///     exist; "not_set": no fallback directory set.</summary>
    public static Dictionary<string, string> SlicerStatus(BridgeConfig cfg)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = SearchUninstallEntries();
        var fallback = FallbackDir(cfg);
        var fallbackSet = fallback.Length > 0;
        foreach (var slicer in MachineInfo.KnownSlicers)
        {
            var spec = SpecFor(slicer);
            var resolved = spec is null
                ? new SlicerResolution(null, "not_found")
                : Resolve(spec, cfg, entries, pathEnv: null);
            string status;
            if (resolved.Path is not null)
                status = "found";
            else if (!string.IsNullOrWhiteSpace(MachineInfo.ConfiguredPathFor(cfg, slicer)) || fallbackSet)
                status = "not_found";
            else
                status = "not_set";
            map[slicer] = status;
        }
        string fallbackStatus;
        if (!fallbackSet)
            fallbackStatus = "not_set";
        else
        {
            var exists = false;
            try { exists = Directory.Exists(fallback); } catch { exists = false; }
            fallbackStatus = exists ? "found" : "not_found";
        }
        map["fallback"] = fallbackStatus;
        return map;
    }
}
