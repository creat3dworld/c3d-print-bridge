// updater-install-location-harness — tests for the
// 2026.1203.1791-updater-fix bridge build.
//
// Pins, against the REAL bridge code (via reflection on the
// private BuildUpdateScript, plus the public DefaultInstallRoot):
//   * Install in place: with installRoot D:\C3D-Tools\Bridge the
//     generated update script installs to D:\C3D-Tools\Bridge and
//     verifies D:\C3D-Tools\Bridge\app\C3DBridge.exe — it never
//     mentions C:\C3D_Bridge as an install target.
//   * Default still works: with installRoot C:\C3D_Bridge the
//     script installs to C:\C3D_Bridge (the default location,
//     used only when no location is set).
//   * Arbitrary location: with installRoot E:\PrintFarm\Bridge
//     the script installs there — no path is hardcoded to C: or D:.
//   * No config copy: the script never copies bridge-config.json
//     or bridge-key.txt anywhere (in-place install leaves them
//     where they are; the old C:-copy block is gone).
//   * Source wiring: the script uses the passed sourceDir for the
//     git pull / project check.
//   * Updater.DefaultInstallRoot is C:\C3D_Bridge.
//   * Program.Version is the build string.
//   * Source pin: Updater.cs contains no "-InstallDir
//     'C:\C3D_Bridge'" literal.
//
// 1791 checks (2026.1203.1791-updater-fix — the auto-update loop
// fix, Dec 3, 2026): CompareVersions on numeric cores only
// (equal core = no update, strictly greater = update),
// ParseVersion on the real Program.cs, VersionCore, the
// ReinstallLatest result kind, BuildUpdateScript with a null
// version (reinstall-latest: generic version match, no
// "expected v" text), and the OrcaSlicer Program Files fallback
// trying both exe names.
//
// What this harness does NOT prove: the live Get updates click on
// 3d1PC (the tray app, the git pull / zip download, the elevated
// installer run, and the scheduled-task restart all happen on the
// PC) — the first Get updates run after the 1789 install is the
// live proof. No printer, no dashboard, no network.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release C3DBridge-2026.1203.1791-updater-fix/src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/updater-install-location-harness/updater-install-location-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network.

using System.Reflection;
using C3DBridge;

internal static class UpdaterInstallLocationHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; _failures.Add(name); Console.WriteLine($"  FAIL {name}"); }
    }

    private static string BuildScript(string installRoot)
    {
        var method = typeof(Updater).GetMethod("BuildUpdateScript",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (method is null) throw new InvalidOperationException("BuildUpdateScript not found.");
        var sourceDir = installRoot + @"\source";
        var installer = sourceDir + @"\Install-C3DBridge.ps1";
        var appDir = installRoot + @"\app";
        var result = method.Invoke(null, new object[]
            { installRoot, sourceDir, installer, appDir, "2026.1203.1794-colormatch" });
        return (string)result!;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "C3DBridge", "Updater.cs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return "";
    }

    public static int Main()
    {
        Console.WriteLine("updater-install-location-harness — 2026.1203.1794-colormatch");

        // D: install (the live PC location) — installs in place, never C:.
        var dScript = BuildScript(@"D:\C3D-Tools\Bridge");
        Check(dScript.Contains(@"-InstallDir 'D:\C3D-Tools\Bridge'"), "D: script installs to D:\\C3D-Tools\\Bridge");
        Check(dScript.Contains(@"& 'D:\C3D-Tools\Bridge\app\C3DBridge.exe' --version"), "D: script verifies the D: exe");
        Check(!dScript.Contains(@"-InstallDir 'C:\C3D_Bridge'"), "D: script never installs to C:");
        Check(!dScript.Contains(@"C:\C3D_Bridge\app\C3DBridge.exe"), "D: script never verifies a C: exe");
        Check(dScript.Contains(@"D:\C3D-Tools\Bridge\source"), "D: script uses the D: source folder");

        // C: install (the default location) — still works when the bridge lives there.
        var cScript = BuildScript(@"C:\C3D_Bridge");
        Check(cScript.Contains(@"-InstallDir 'C:\C3D_Bridge'"), "C: script installs to C:\\C3D_Bridge");
        Check(cScript.Contains(@"& 'C:\C3D_Bridge\app\C3DBridge.exe' --version"), "C: script verifies the C: exe");
        Check(cScript.Contains(@"C:\C3D_Bridge\source"), "C: script uses the C: source folder");

        // Arbitrary location — proves no path is hardcoded to C: or D:.
        var eScript = BuildScript(@"E:\PrintFarm\Bridge");
        Check(eScript.Contains(@"-InstallDir 'E:\PrintFarm\Bridge'"), "E: script installs to E:\\PrintFarm\\Bridge");
        Check(eScript.Contains(@"& 'E:\PrintFarm\Bridge\app\C3DBridge.exe' --version"), "E: script verifies the E: exe");
        Check(!eScript.Contains(@"C:\C3D_Bridge"), "E: script never mentions C:\\C3D_Bridge at all");
        Check(!eScript.Contains(@"D:\C3D-Tools\Bridge"), "E: script never mentions D:\\C3D-Tools\\Bridge");

        // No config/key copy anywhere in any script (in-place install).
        Check(!dScript.Contains("bridge-config.json"), "D: script never copies bridge-config.json");
        Check(!dScript.Contains("bridge-key.txt"), "D: script never copies bridge-key.txt");
        Check(!cScript.Contains("Copy-Item"), "C: script contains no Copy-Item");

        // Public constants and version.
        Check(Updater.DefaultInstallRoot == @"C:\C3D_Bridge", "DefaultInstallRoot is C:\\C3D_Bridge");
        Check(Program.Version == "2026.1207.0816-slicer-location-detect", "Program.Version is the 1794 build string");

        // Source pin: no hardcoded install-target literal left in Updater.cs.
        var root = RepoRoot();
        var updaterSrc = root.Length > 0
            ? File.ReadAllText(Path.Combine(root, "src", "C3DBridge", "Updater.cs"))
            : "";
        Check(updaterSrc.Length > 0, "Updater.cs found");
        Check(!updaterSrc.Contains("-InstallDir 'C:\\C3D_Bridge'"), "Updater.cs has no hardcoded -InstallDir C: literal");
        Check(updaterSrc.Contains("DefaultInstallRoot"), "Updater.cs uses DefaultInstallRoot");

        // ---- 1791: updater comparison — equal numeric core is NOT an update ----
        var compare = typeof(Updater).GetMethod("CompareVersions",
            BindingFlags.NonPublic | BindingFlags.Static);
        int Cmp(string a, string b) => (int)compare!.Invoke(null, new object[] { a, b })!;
        Check(Cmp("2026.1203.1790", "2026.1203.1790-install-slicers") == 0,
            "1791: GitHub core vs suffixed local = equal (no update) — the 1790 loop case");
        Check(Cmp("2026.1203.1790-install-slicers", "2026.1203.1790") == 0,
            "1791: suffixed vs plain = equal either way");
        Check(Cmp("2026.1203.1791-updater-fix", "2026.1203.1790-install-slicers") > 0,
            "1791: strictly greater core = update");
        Check(Cmp("2026.1203.1790", "2026.1203.1791-updater-fix") < 0,
            "1791: older core = no update");
        Check(Cmp("2026.1203.1790.1", "2026.1203.1790") > 0,
            "1791: same-minute .N build is newer");
        Check(Cmp("2026.1203.1791-updater-fix", "2026.1203.1791-updater-fix") == 0,
            "1791: identical suffixed versions = equal");

        // ---- 1791: ParseVersion / VersionCore ----
        var parse = typeof(Updater).GetMethod("ParseVersion",
            BindingFlags.NonPublic | BindingFlags.Static);
        var programCs = File.ReadAllText(Path.Combine(root, "src", "C3DBridge", "Program.cs"));
        Check((string?)parse!.Invoke(null, new object[] { programCs }) == "2026.1207.0816",
            "1794: ParseVersion reads the real Program.cs core 2026.1203.1794");
        Check((string?)parse.Invoke(null, new object[] { "public const string Version = \"2026.1203.1790-install-slicers\";" }) == "2026.1203.1790",
            "1791: ParseVersion strips the -install-slicers suffix");
        Check(parse.Invoke(null, new object[] { "no version here" }) is null,
            "1791: ParseVersion returns null when no version present");
        var core = typeof(Updater).GetMethod("VersionCore",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check((string)core!.Invoke(null, new object[] { "2026.1203.1790-install-slicers" })! == "2026.1203.1790",
            "1791: VersionCore strips the suffix");
        Check((string)core.Invoke(null, new object[] { "2026.1203.1790" })! == "2026.1203.1790",
            "1791: VersionCore leaves a plain core alone");

        // ---- 1791: ReinstallLatest kind exists ----
        Check(Enum.IsDefined(typeof(UpdateCheckResultKind), "ReinstallLatest"),
            "1791: UpdateCheckResultKind.ReinstallLatest exists");

        // ---- 1791: BuildUpdateScript with a null version (reinstall-latest) ----
        var buildScript = typeof(Updater).GetMethod("BuildUpdateScript",
            BindingFlags.NonPublic | BindingFlags.Static);
        var reinstallScript = (string)buildScript!.Invoke(null, new object?[]
            { @"D:\C3D-Tools\Bridge", @"D:\C3D-Tools\Bridge\source",
              @"D:\C3D-Tools\Bridge\source\Install-C3DBridge.ps1",
              @"D:\C3D-Tools\Bridge\app", null })!;
        Check(reinstallScript.Contains("reinstalled to the latest version"),
            "1791: null-version script says reinstalled to the latest version");
        Check(reinstallScript.Contains(@"C3D Print Bridge \d"),
            "1791: null-version script verifies ANY version");
        Check(!reinstallScript.Contains("expected v"),
            "1791: null-version script has no 'expected v' text");
        Check(reinstallScript.Contains(@"-InstallDir 'D:\C3D-Tools\Bridge'"),
            "1791: null-version script still installs in place at D:");

        // ---- 1791: OrcaSlicer Program Files fallback tries both exe names ----
        var candidates = typeof(SlicerSetup).GetMethod("ProgramFilesCandidates",
            BindingFlags.NonPublic | BindingFlags.Static);
        var orca = ((System.Collections.IEnumerable)candidates!.Invoke(null, new object[] { "orcaslicer" })!)
            .Cast<string>().ToArray();
        Check(orca.Contains(@"C:\Program Files\OrcaSlicer\orca-slicer.exe"),
            "1791: OrcaSlicer fallback tries hyphenated orca-slicer.exe");
        Check(orca.Contains(@"C:\Program Files\OrcaSlicer\orcaslicer.exe"),
            "1791: OrcaSlicer fallback still tries unhyphenated orcaslicer.exe");

        Console.WriteLine($"updater-install-location-harness: {_pass} passed, {_fail} failed");
        if (_fail > 0)
        {
            Console.WriteLine("FAILURES:");
            foreach (var f in _failures) Console.WriteLine($"  - {f}");
            return 1;
        }
        return 0;
    }
}
