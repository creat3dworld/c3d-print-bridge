// C3D Print Bridge — slicer auto-configuration
// (BRIDGE-CONFIG HEALTH, 2026.1109.2139, CONTRACT.md §Q.1/Q.5).
//
// Marlena, Nov 10, 2026 (06:56): when a bridge is installed,
// it must install ALL the slicers the dashboard has AND
// automatically set up all of them (executable paths
// configured, no manual slice-pilot step). A bridge must
// never land with slicer paths unconfigured — that is what
// blocked the X2D/U1 slices Nov 10 (22 failed slice jobs,
// "not configured (no executable path)" since Nov 2–6).
//
// This is the runtime half of that rule: for each of the
// three known slicers, when the configured path is blank or
// points at a missing exe, resolve it with SlicerResolver
// (configured path if it exists, registry uninstall entries,
// known install locations, PATH — every exe-name variant).
// A found exe is written into bridge-config.json (load first,
// keep every other field) and logged by slicer key + source
// only — never the full path. A slicer found nowhere reports
// slicer_missing once per startup via the error reporter.
// A working local path is NEVER overwritten — a discovery
// only fills a gap. The resolver's D:\C3D-Tools\Slicers root
// is a known location (Dec 7, 2026: detection must work even
// when no default location was ever configured); a D: path
// still only ever arrives as a detected location, never as
// a hardcoded install target.

namespace C3DBridge;

public static class SlicerSetup
{
    /// <summary>C:\Program Files fallback exe paths, per
    /// slicer. Delegates to SlicerResolver (the single source
    /// of truth): Snapmaker Orca has two known exe name
    /// variants on disk ("snapmaker-orca.exe" and
    /// "Snapmaker Orca.exe") — both are tried. OrcaSlicer
    /// likewise ships as "orca-slicer.exe" (hyphenated),
    /// not "orcaslicer.exe" — both are tried (Dec 3, 2026:
    /// the installer looked for the unhyphenated name only
    /// and falsely reported OrcaSlicer FAILED when it was
    /// installed). Kept as a method because the
    /// updater-install-location harness pins it by
    /// reflection.</summary>
    private static IEnumerable<string> ProgramFilesCandidates(string slicer)
    {
        var spec = SlicerResolver.SpecFor(slicer);
        if (spec is null) return Array.Empty<string>();
        return SlicerResolver.ProgramFilesCandidates(spec);
    }

    /// <summary>Display folder name for a slicer word, for
    /// the "&lt;default location&gt;\&lt;Display Name&gt;\&lt;exe&gt;" search
    /// — e.g. a default location of D:\C3D-Tools\Slicers\
    /// holding a "Bambu Studio" subfolder. Delegates to
    /// SlicerResolver (the spec table).</summary>
    private static string DisplayNameFor(string slicer) =>
        SlicerResolver.SpecFor(slicer)?.Display ?? slicer;

    /// <summary>No-space folder name for a slicer word, for
    /// the "&lt;default location&gt;\&lt;NoSpaceName&gt;\&lt;exe&gt;" search
    /// (2026.1111.2141) — e.g. a default location of
    /// D:\C3D-Tools\Slicers\ holding a "BambuStudio"
    /// subfolder (no space) instead of "Bambu Studio".
    /// "OrcaSlicer" is the same as its display name, so
    /// that candidate simply repeats the display-name one
    /// (one extra File.Exists call, no behaviour change).
    /// Delegates to SlicerResolver.</summary>
    private static string NoSpaceNameFor(string slicer)
    {
        var spec = SlicerResolver.SpecFor(slicer);
        return spec is null ? slicer : SlicerResolver.NoSpaceNameFor(spec);
    }

    /// <summary>Find a slicer's exe without touching the
    /// config: the resolver's full order (configured path if
    /// it exists, registry uninstall entries, known install
    /// locations, PATH), every known exe-name variant tried.
    /// Returns the first path that actually exists, or null
    /// when nothing is found. Kept for callers that only
    /// have the default-locations map: a minimal config is
    /// built from it (no configured paths, so detection runs
    /// from the registry onward).</summary>
    public static string? FindSlicerExe(string slicer, IReadOnlyDictionary<string, string> defaultLocations)
    {
        var spec = SlicerResolver.SpecFor(slicer);
        if (spec is null) return null;
        var cfg = new BridgeConfig
        {
            SlicerDefaultLocations = new Dictionary<string, string>(defaultLocations),
        };
        return SlicerResolver.ResolvePath(spec, cfg);
    }

    /// <summary>Ensure every known slicer is configured:
    /// a configured path that exists is left alone; any
    /// other slicer is resolved (SlicerResolver: configured
    /// path if it exists, registry, known locations, PATH)
    /// and, when found, written into bridge-config.json. The
    /// log names only the slicer key + source, never the full
    /// path. Returns the updated config (fresh-loaded,
    /// applied, saved) when anything changed, else the loaded
    /// config, or null when the local config could not be read
    /// at all. A slicer found nowhere reports slicer_missing
    /// once per startup (the reporter's 15-minute dedupe
    /// covers the repeat calls). Runs at startup (after the
    /// machine-config fetch) and on machine-config version
    /// change.</summary>
    /// slicer found nowhere reports slicer_missing once
    /// per startup (the reporter's 15-minute dedupe
    /// covers the repeat calls). Runs at startup (after
    /// the machine-config fetch) and on machine-config
    /// version change.</summary>
    public static async Task<BridgeConfig?> EnsureSlicersConfiguredAsync(ErrorReporter errors, CancellationToken ct)
    {
        var (loaded, error) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[slicer-setup] Could not reload the local config to configure slicers ({error}).");
            return null;
        }
        var cfg = loaded;
        var changed = false;
        var registryEntries = SlicerResolver.SearchUninstallEntries();
        foreach (var slicer in MachineInfo.KnownSlicers)
        {
            var spec = SlicerResolver.SpecFor(slicer);
            if (spec is null) continue;
            var resolved = SlicerResolver.Resolve(spec, cfg, registryEntries);
            if (resolved.Path is not null)
            {
                var configured = (MachineInfo.ConfiguredPathFor(cfg, slicer) ?? "").Trim();
                var configuredWorks = false;
                try { configuredWorks = configured.Length > 0 && File.Exists(configured); } catch { configuredWorks = false; }
                if (configuredWorks) continue;
                cfg = MachineInfo.WithSlicerPath(cfg, slicer, resolved.Path);
                changed = true;
                Program.Log($"[slicer-setup] {slicer}: found ({resolved.Source}); saved to the local bridge config.");
            }
            else
            {
                Program.Log($"[slicer-setup] {slicer}: no executable found (configured path, registry, known locations, and PATH checked).");
                await errors.ReportAsync("slicer_missing", "error", "slicer_config",
                    $"Slicer '{slicer}' is missing on this bridge.",
                    "No executable was found at the configured path, in the registry uninstall entries, at the known install locations, or on PATH.",
                    "", "", ct);
            }
        }
        if (!changed) return cfg;
        try
        {
            Config.Save(cfg);
        }
        catch (Exception ex)
        {
            Program.Log($"[slicer-setup] Discovered slicer paths could not be saved to the local config ({ex.Message}); they will be re-discovered on the next run.");
            return null;
        }
        return cfg;
    }
}
