// slicer-resolver-harness — tests for the 2026.1207.0816-slicer-location-detect build.
//
// WHAT THIS BUILD DOES (Marlena, Dec 7, 2026 08:07, with a screenshot of the
// System health card): "Don't need to know where each bridge software is
// installed. The bridge will know and should detect it." Today the bridge
// relied on CONFIGURED slicer exe paths plus default locations, with known
// false negatives (OrcaSlicer's unhyphenated "orcaslicer.exe" as the only
// name). The new SlicerResolver finds each slicer in this order: (1) the
// configured path, IF the file exists; (2) the Windows registry uninstall
// entries (HKLM/HKCU Uninstall incl. WOW6432Node, matched by DisplayName,
// InstallLocation — else the DisplayIcon directory — searched for every
// known exe name); (3) known install locations (dashboard default location
// + slicer subfolders, Program Files\<Display>, Program Files (x86)\<Display>,
// D:\C3D-Tools\Slicers\<folders>); (4) PATH. Every exe-name variant is tried,
// from SlicerInstaller.Specs' ExeNames table (the single source of truth).
// OrcaSlicer's primary name is now the hyphenated orca-slicer.exe.
// Slicing uses the detected path; a detected path is written into the local
// bridge config only when the configured path is blank or missing. The
// status push carries only slicer_status (found / not_found / not_set) —
// never a resolved path.
//
// WHAT THIS HARNESS PROVES (exit code 0 = all pass; no printer, no
// dashboard, no network; runs on Linux — the registry step is exercised
// through synthetic uninstall entries, and the real registry enumeration
// returns empty off Windows without throwing):
//   A. Configured path: an existing configured path wins (source
//      "configured"); a configured path pointing at a missing file falls
//      through to detection instead of failing.
//   B. Registry entry: a synthetic uninstall entry (DisplayName +
//      InstallLocation, and the DisplayIcon-directory fallback) finds the
//      exe (source "registry"); a "Snapmaker Orca" entry does NOT match
//      orcaslicer, and an entry whose exe is absent is not a find.
//   C. Known install location: the dashboard default location (root and
//      slicer-key / display / no-space subfolders) finds the exe (source
//      "known_location"); KnownLocationDirs is pinned to contain the
//      Program Files, Program Files (x86), and D:\C3D-Tools\Slicers roots.
//   D. PATH: a PATH dir holding the exe finds it (source "path"); a PATH
//      without it falls through.
//   E. Order: configured beats registry beats known location beats PATH
//      when the exe exists in more than one place.
//   F. Exe-name variants: ExeNameFor("orcaslicer") is "orca-slicer.exe"
//      (primary); a dir holding ONLY orca-slicer.exe is found; a dir
//      holding ONLY orcaslicer.exe is still found (fallback variant);
//      when both exist the hyphenated one wins; Snapmaker Orca's
//      "Snapmaker Orca.exe" variant is found.
//   G. slicer_status: the map carries only found / not_found / not_set
//      (never a path), with the exact semantics — configured-but-missing
//      is not_found; nothing configured/detected and no fallback is
//      not_set; nothing configured/detected but a fallback IS set is
//      not_found; the fallback key reads set+exists / set+missing /
//      blank as found / not_found / not_set.
//   H. Wiring: SlicerInstaller.FindInstalledExe and
//      SlicerSetup.FindSlicerExe use the resolver; SlicersPresent is
//      detection-based (an unconfigured but installed slicer counts);
//      BuildSliceMachineBlock carries slicer_status with no paths.
//   I. Unknown slicer words resolve to not_found, never a guess.
//
// BOUNDARY (what this harness does NOT prove): the real Windows registry
// enumeration (SearchUninstallEntries) only runs on Windows — on Linux it
// returns empty by design, and the registry step is proven here through
// the synthetic entries fed to the pure FindInUninstallEntries + Resolve
// overloads. The D:\C3D-Tools\Slicers and Program Files roots are pinned
// as directory lists, not exercised as real files (they do not exist on
// Linux). The first slice on 3d1PC after deploy is the live verification
// (see the spec).
//
// RUN (from the bridge-machine-update dir):
//   bash harness/slicer-resolver-harness/run.sh
// Exit code 0 = all pass.

using C3DBridge;

var passed = 0;
var failed = 0;
var failures = new List<string>();
void Check(string name, bool cond, string detail = "")
{
    if (cond) { passed++; Console.WriteLine($"  PASS {name}"); }
    else { failed++; failures.Add(name + (detail.Length > 0 ? $" — {detail}" : "")); Console.WriteLine($"  FAIL {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}
void Section(string name) => Console.WriteLine($"\n== {name} ==");

var root = Path.Combine(Path.GetTempPath(), "slicer-resolver-harness-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
string MkDir(params string[] parts)
{
    var d = root;
    foreach (var p in parts) d = Path.Combine(d, p);
    Directory.CreateDirectory(d);
    return d;
}
string MkExe(string dir, string exe)
{
    var f = Path.Combine(dir, exe);
    File.WriteAllBytes(f, new byte[] { 0x4D, 0x5A, 0x90, 0x00 }); // "MZ" — a file that exists; content is never read
    return f;
}
BridgeConfig Cfg(
    string? bambu = null, string? snap = null, string? orca = null,
    Dictionary<string, string>? defaults = null) => new()
{
    SlicerBambuStudioPath = bambu,
    SlicerSnapmakerOrcaPath = snap,
    SlicerOrcaslicerPath = orca,
    SlicerDefaultLocations = defaults ?? new Dictionary<string, string>(),
};
var noRegistry = new List<SlicerResolver.UninstallEntry>();
var emptyPath = "";

try
{
    // ---- Section A: configured path ----
    Section("A. Configured path");
    var cfgDir = MkDir("cfg");
    var bambuExe = MkExe(cfgDir, "bambu-studio.exe");
    var r = SlicerResolver.Resolve("bambu-studio", Cfg(bambu: bambuExe), noRegistry, emptyPath);
    Check("configured path that exists -> found (configured)", r.Path == bambuExe && r.Source == "configured", $"path={r.Path} source={r.Source}");
    Check("ResolvePath returns the configured exe", SlicerResolver.ResolvePath("bambu-studio", Cfg(bambu: bambuExe)) == bambuExe);
    var missingConfigured = Path.Combine(cfgDir, "gone", "bambu-studio.exe");
    var foundDir = MkDir("found");
    var foundExe = MkExe(foundDir, "bambu-studio.exe");
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(bambu: missingConfigured, defaults: new Dictionary<string, string> { ["bambu-studio"] = foundDir }),
        noRegistry, emptyPath);
    Check("configured path pointing at a missing file falls through to detection (known_location)",
        r.Path == foundExe && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    r = SlicerResolver.Resolve("bambu-studio", Cfg(bambu: missingConfigured), noRegistry, emptyPath);
    Check("configured path missing + nothing else -> not_found", r.Path is null && r.Source == "not_found", $"source={r.Source}");

    // ---- Section B: registry entry ----
    Section("B. Registry uninstall entry");
    var regDir = MkDir("reg", "bambu");
    var regExe = MkExe(regDir, "bambu-studio.exe");
    var entries = new List<SlicerResolver.UninstallEntry>
    {
        new("Bambu Studio", regDir, null),
    };
    r = SlicerResolver.Resolve("bambu-studio", Cfg(), entries, emptyPath);
    Check("registry entry (DisplayName + InstallLocation) finds the exe", r.Path == regExe && r.Source == "registry", $"path={r.Path} source={r.Source}");
    var orcaRegDir = MkDir("reg", "orca");
    var orcaRegExe = MkExe(orcaRegDir, "orca-slicer.exe");
    entries = new List<SlicerResolver.UninstallEntry> { new("OrcaSlicer", orcaRegDir, null) };
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), entries, emptyPath);
    Check("registry entry finds orca-slicer.exe", r.Path == orcaRegExe && r.Source == "registry", $"path={r.Path} source={r.Source}");
    var snapRegDir = MkDir("reg", "snap");
    var snapRegExe = MkExe(snapRegDir, "Snapmaker Orca.exe");
    entries = new List<SlicerResolver.UninstallEntry> { new("Snapmaker Orca", snapRegDir, null) };
    r = SlicerResolver.Resolve("snapmaker-orca", Cfg(), entries, emptyPath);
    Check("registry entry finds the 'Snapmaker Orca.exe' variant", r.Path == snapRegExe && r.Source == "registry", $"path={r.Path} source={r.Source}");
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), entries, emptyPath);
    Check("'Snapmaker Orca' entry does NOT match orcaslicer", r.Path is null && r.Source == "not_found", $"path={r.Path} source={r.Source}");
    var iconDir = MkDir("reg", "icon");
    var iconExe = MkExe(iconDir, "orca-slicer.exe");
    entries = new List<SlicerResolver.UninstallEntry>
    {
        new("OrcaSlicer", null, Path.Combine(iconDir, "orca-slicer.exe") + ",0"),
    };
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), entries, emptyPath);
    Check("DisplayIcon directory is tried when InstallLocation is blank", r.Path == iconExe && r.Source == "registry", $"path={r.Path} source={r.Source}");
    entries = new List<SlicerResolver.UninstallEntry> { new("Bambu Studio", MkDir("reg", "empty"), null) };
    r = SlicerResolver.Resolve("bambu-studio", Cfg(), entries, emptyPath);
    Check("registry entry whose exe is absent is not a find", r.Path is null && r.Source == "not_found", $"path={r.Path} source={r.Source}");
    Check("real registry enumeration returns empty off Windows without throwing",
        !OperatingSystem.IsWindows() ? SlicerResolver.SearchUninstallEntries().Count == 0 : true,
        $"count={SlicerResolver.SearchUninstallEntries().Count}");

    // ---- Section C: known install location ----
    Section("C. Known install location");
    var defDir = MkDir("default");
    var defExe = MkExe(defDir, "bambu-studio.exe");
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(defaults: new Dictionary<string, string> { ["bambu-studio"] = defDir }), noRegistry, emptyPath);
    Check("default location root finds the exe", r.Path == defExe && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    var subDir = MkDir("default2", "BambuStudio");
    var subExe = MkExe(subDir, "bambu-studio.exe");
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(defaults: new Dictionary<string, string> { ["bambu-studio"] = MkDir("default2") }), noRegistry, emptyPath);
    Check("default location display subfolder finds the exe", r.Path == subExe && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    var keyDir = MkDir("default3", "snapmaker-orca");
    var keyExe = MkExe(keyDir, "snapmaker-orca.exe");
    r = SlicerResolver.Resolve("snapmaker-orca",
        Cfg(defaults: new Dictionary<string, string> { ["snapmaker-orca"] = MkDir("default3") }), noRegistry, emptyPath);
    Check("default location slicer-key subfolder finds the exe", r.Path == keyExe && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    var spec = SlicerResolver.SpecFor("bambu-studio")!;
    var roots = SlicerResolver.KnownLocationDirs(spec, Cfg());
    Check("known-location roots include Program Files\\<Display>",
        roots.Any(d => d.EndsWith(Path.Combine("Bambu Studio"), StringComparison.OrdinalIgnoreCase) && d.Contains("Program Files", StringComparison.OrdinalIgnoreCase)),
        string.Join(" | ", roots));
    Check("known-location roots include Program Files (x86)\\<Display>",
        roots.Any(d => d.Contains("Program Files (x86)", StringComparison.OrdinalIgnoreCase)),
        string.Join(" | ", roots));
    Check("known-location roots include the D:\\C3D-Tools\\Slicers root + BambuStudio subfolder",
        roots.Any(d => d.Contains(@"D:\C3D-Tools\Slicers", StringComparison.OrdinalIgnoreCase))
        && roots.Any(d => d.EndsWith("BambuStudio", StringComparison.OrdinalIgnoreCase) && d.Contains(@"D:\C3D-Tools\Slicers", StringComparison.OrdinalIgnoreCase)),
        string.Join(" | ", roots));
    var snapSpec = SlicerResolver.SpecFor("snapmaker-orca")!;
    var snapRoots = SlicerResolver.KnownLocationDirs(snapSpec, Cfg());
    Check("known-location roots include the SnapmakerOrca-Fixed fork folder",
        snapRoots.Any(d => d.EndsWith("SnapmakerOrca-Fixed", StringComparison.OrdinalIgnoreCase)),
        string.Join(" | ", snapRoots));

    // ---- Section D: PATH ----
    Section("D. PATH");
    var pathDir = MkDir("pathdir");
    var pathExe = MkExe(pathDir, "orcaslicer.exe");
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), noRegistry, pathDir);
    Check("PATH dir holding the exe finds it", r.Path == pathExe && r.Source == "path", $"path={r.Path} source={r.Source}");
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), noRegistry, MkDir("emptypath"));
    Check("PATH without the exe falls through to not_found", r.Path is null && r.Source == "not_found", $"source={r.Source}");
    var multiPath = MkDir("nopath") + Path.PathSeparator + pathDir;
    r = SlicerResolver.Resolve("orcaslicer", Cfg(), noRegistry, multiPath);
    Check("PATH is searched dir by dir (second dir holds it)", r.Path == pathExe && r.Source == "path", $"path={r.Path} source={r.Source}");

    // ---- Section E: order ----
    Section("E. Detection order");
    var regDir2 = MkDir("reg2");
    var regExe2 = MkExe(regDir2, "bambu-studio.exe");
    var knownDir2 = MkDir("known2");
    var knownExe2 = MkExe(knownDir2, "bambu-studio.exe");
    var pathDir2 = MkDir("path2");
    var pathExe2 = MkExe(pathDir2, "bambu-studio.exe");
    var orderEntries = new List<SlicerResolver.UninstallEntry> { new("Bambu Studio", regDir2, null) };
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(bambu: bambuExe, defaults: new Dictionary<string, string> { ["bambu-studio"] = knownDir2 }),
        orderEntries, pathDir2);
    Check("configured beats registry, known location, and PATH", r.Path == bambuExe && r.Source == "configured", $"source={r.Source}");
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(defaults: new Dictionary<string, string> { ["bambu-studio"] = knownDir2 }),
        orderEntries, pathDir2);
    Check("registry beats known location and PATH", r.Path == regExe2 && r.Source == "registry", $"path={r.Path} source={r.Source}");
    r = SlicerResolver.Resolve("bambu-studio",
        Cfg(defaults: new Dictionary<string, string> { ["bambu-studio"] = knownDir2 }),
        noRegistry, pathDir2);
    Check("known location beats PATH", r.Path == knownExe2 && r.Source == "known_location", $"path={r.Path} source={r.Source}");

    // ---- Section F: exe-name variants ----
    Section("F. Exe-name variants");
    Check("ExeNameFor(orcaslicer) is the hyphenated orca-slicer.exe (primary)",
        MachineInfo.ExeNameFor("orcaslicer") == "orca-slicer.exe", MachineInfo.ExeNameFor("orcaslicer"));
    var orcaSpec = SlicerResolver.SpecFor("orcaslicer")!;
    Check("Specs ExeNames for orcaslicer are [orca-slicer.exe, orcaslicer.exe] in that order",
        orcaSpec.ExeNames.SequenceEqual(new[] { "orca-slicer.exe", "orcaslicer.exe" }),
        string.Join(", ", orcaSpec.ExeNames));
    var onlyHyphDir = MkDir("onlyhyph");
    var onlyHyph = MkExe(onlyHyphDir, "orca-slicer.exe");
    r = SlicerResolver.Resolve("orcaslicer",
        Cfg(defaults: new Dictionary<string, string> { ["orcaslicer"] = onlyHyphDir }), noRegistry, emptyPath);
    Check("a dir holding ONLY orca-slicer.exe is found (the old false negative)",
        r.Path == onlyHyph && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    var onlyUnhyphDir = MkDir("onlyunhyph");
    var onlyUnhyph = MkExe(onlyUnhyphDir, "orcaslicer.exe");
    r = SlicerResolver.Resolve("orcaslicer",
        Cfg(defaults: new Dictionary<string, string> { ["orcaslicer"] = onlyUnhyphDir }), noRegistry, emptyPath);
    Check("a dir holding ONLY orcaslicer.exe is still found (fallback variant)",
        r.Path == onlyUnhyph && r.Source == "known_location", $"path={r.Path} source={r.Source}");
    var bothDir = MkDir("both");
    var hyphExe = MkExe(bothDir, "orca-slicer.exe");
    MkExe(bothDir, "orcaslicer.exe");
    r = SlicerResolver.Resolve("orcaslicer",
        Cfg(defaults: new Dictionary<string, string> { ["orcaslicer"] = bothDir }), noRegistry, emptyPath);
    Check("when both names exist the hyphenated (primary) one wins", r.Path == hyphExe, $"path={r.Path}");
    Check("Specs ExeNames for snapmaker-orca include both variants",
        SlicerResolver.SpecFor("snapmaker-orca")!.ExeNames.SequenceEqual(new[] { "snapmaker-orca.exe", "Snapmaker Orca.exe" }),
        string.Join(", ", SlicerResolver.SpecFor("snapmaker-orca")!.ExeNames));

    // ---- Section G: slicer_status ----
    Section("G. slicer_status map");
    bool OnlyStatusWords(Dictionary<string, string> m) =>
        m.Count == 4 && m.Values.All(v => v is "found" or "not_found" or "not_set")
        && m.Values.All(v => !v.Contains(".exe", StringComparison.OrdinalIgnoreCase)
            && !v.Contains('\\') && !v.Contains('/') && !v.Contains(':'));
    var allFoundDir = MkDir("allfound");
    var fbDir = MkDir("fallback");
    var status = SlicerResolver.SlicerStatus(Cfg(
        bambu: MkExe(allFoundDir, "bambu-studio.exe"),
        snap: MkExe(allFoundDir, "snapmaker-orca.exe"),
        orca: MkExe(allFoundDir, "orca-slicer.exe"),
        defaults: new Dictionary<string, string> { ["fallback"] = fbDir }));
    Check("all configured + fallback set+exists -> every key found",
        status["bambu-studio"] == "found" && status["snapmaker-orca"] == "found" && status["orcaslicer"] == "found" && status["fallback"] == "found",
        string.Join(", ", status.Select(kv => kv.Key + "=" + kv.Value)));
    Check("slicer_status carries only status words, never a path", OnlyStatusWords(status),
        string.Join(", ", status.Select(kv => kv.Key + "=" + kv.Value)));
    status = SlicerResolver.SlicerStatus(Cfg(bambu: Path.Combine(root, "gone", "bambu-studio.exe")));
    Check("configured path missing + nothing else -> not_found (not not_set)",
        status["bambu-studio"] == "not_found", $"bambu-studio={status["bambu-studio"]}");
    status = SlicerResolver.SlicerStatus(Cfg());
    Check("nothing configured, nothing detected, no fallback -> not_set for every slicer",
        status["bambu-studio"] == "not_set" && status["snapmaker-orca"] == "not_set" && status["orcaslicer"] == "not_set" && status["fallback"] == "not_set",
        string.Join(", ", status.Select(kv => kv.Key + "=" + kv.Value)));
    status = SlicerResolver.SlicerStatus(Cfg(defaults: new Dictionary<string, string> { ["fallback"] = fbDir }));
    Check("nothing configured/detected but a fallback IS set -> not_found (not not_set)",
        status["bambu-studio"] == "not_found" && status["snapmaker-orca"] == "not_found" && status["orcaslicer"] == "not_found" && status["fallback"] == "found",
        string.Join(", ", status.Select(kv => kv.Key + "=" + kv.Value)));
    status = SlicerResolver.SlicerStatus(Cfg(defaults: new Dictionary<string, string> { ["fallback"] = Path.Combine(root, "no-such-dir") }));
    Check("fallback set but the directory does not exist -> fallback not_found",
        status["fallback"] == "not_found", $"fallback={status["fallback"]}");
    var detectedDir = MkDir("detected");
    MkExe(detectedDir, "snapmaker-orca.exe");
    status = SlicerResolver.SlicerStatus(Cfg(defaults: new Dictionary<string, string> { ["snapmaker-orca"] = detectedDir }));
    Check("a slicer found via known location (unconfigured) reports found",
        status["snapmaker-orca"] == "found", $"snapmaker-orca={status["snapmaker-orca"]}");
    Check("slicer_status map has exactly the four keys",
        status.Keys.OrderBy(k => k).SequenceEqual(new[] { "bambu-studio", "fallback", "orcaslicer", "snapmaker-orca" }),
        string.Join(", ", status.Keys));

    // ---- Section H: wiring ----
    Section("H. Wiring (installer / setup / presence / status push)");
    var instSpec = SlicerResolver.SpecFor("bambu-studio")!;
    var instFound = SlicerInstaller.FindInstalledExe(instSpec,
        Cfg(defaults: new Dictionary<string, string> { ["bambu-studio"] = defDir }));
    Check("SlicerInstaller.FindInstalledExe uses the resolver (default location)",
        instFound == defExe, $"found={instFound}");
    var setupFound = SlicerSetup.FindSlicerExe("bambu-studio",
        new Dictionary<string, string> { ["bambu-studio"] = defDir });
    Check("SlicerSetup.FindSlicerExe uses the resolver", setupFound == defExe, $"found={setupFound}");
    var present = MachineInfo.SlicersPresent(Cfg(defaults: new Dictionary<string, string> { ["snapmaker-orca"] = detectedDir }));
    Check("SlicersPresent is detection-based (unconfigured but installed counts)",
        present.Contains("snapmaker-orca") && !present.Contains("bambu-studio") && !present.Contains("orcaslicer"),
        string.Join(", ", present));
    var block = MachineInfo.BuildSliceMachineBlock("3d1pc", "3d1PC",
        Cfg(defaults: new Dictionary<string, string> { ["snapmaker-orca"] = detectedDir }), "idle", 0);
    var blockType = block!.GetType();
    var statusProp = blockType.GetProperty("slicer_status");
    Check("BuildSliceMachineBlock carries slicer_status", statusProp is not null);
    var blockStatus = statusProp?.GetValue(block) as Dictionary<string, string>;
    Check("block slicer_status reports the detected slicer as found",
        blockStatus is not null && blockStatus["snapmaker-orca"] == "found" && blockStatus["bambu-studio"] == "not_set",
        blockStatus is null ? "null" : string.Join(", ", blockStatus.Select(kv => kv.Key + "=" + kv.Value)));
    Check("block slicer_status carries no paths",
        blockStatus is not null && OnlyStatusWords(blockStatus), "see above");
    var slicersProp = blockType.GetProperty("slicers");
    var blockSlicers = slicersProp?.GetValue(block) as List<string>;
    Check("block slicers list includes the detected slicer",
        blockSlicers is not null && blockSlicers.Contains("snapmaker-orca"),
        blockSlicers is null ? "null" : string.Join(", ", blockSlicers));

    // ---- Section I: unknown words ----
    Section("I. Unknown slicer words");
    Check("SpecFor(unknown) is null", SlicerResolver.SpecFor("nope") is null);
    var unk = SlicerResolver.Resolve("nope", Cfg(), noRegistry, emptyPath);
    Check("Resolve(unknown) is not_found, never a guess", unk.Path is null && unk.Source == "not_found", $"source={unk.Source}");
    Check("ExeNameFor(unknown) is empty", MachineInfo.ExeNameFor("nope") == "");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup is best effort */ }
}

Console.WriteLine($"\nslicer-resolver-harness: {passed} passed, {failed} failed");
if (failed > 0)
{
    Console.WriteLine("FAILURES:");
    foreach (var f in failures) Console.WriteLine($"  - {f}");
    return 1;
}
return 0;
