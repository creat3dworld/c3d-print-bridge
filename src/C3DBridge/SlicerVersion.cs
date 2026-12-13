using System.Diagnostics;
using System.Text.RegularExpressions;
namespace C3DBridge;
// OrcaSlicer orca-slicer.exe is a launcher stub with no FileVersion;
// fall back ProductVersion -> registry DisplayVersion -> path version.
public static class SlicerVersion
{
    public static string Detect(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path.Trim())) return "";
        path = path.Trim();
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            foreach (var raw in new[] { info.FileVersion, info.ProductVersion })
            {
                var v = Normalize(raw);
                if (v.Length > 0) return v;
            }
        }
        catch { }
        try
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            foreach (var dll in new[] { "OrcaSlicer.dll", "BambuStudio.dll" })
            {
                var dp = Path.Combine(dir, dll);
                if (!File.Exists(dp)) continue;
                try { var di = FileVersionInfo.GetVersionInfo(dp); foreach (var raw in new[]{di.FileVersion, di.ProductVersion}) { var v=Normalize(raw); if (v.Length>0 && v!="1.0.0" && v!="1.0.0.0") return v; } } catch {}
            }
            foreach (var candidate in new[] { Path.Combine(dir, "resources", "version.txt"), Path.Combine(dir, "version.txt") })
                if (File.Exists(candidate))
                {
                    var v = Normalize(File.ReadAllText(candidate));
                    if (v.Length > 0) return v;
                }
            var m = Regex.Match(dir, @"(\d+\.\d+\.\d+)");
            if (m.Success) return m.Groups[1].Value;
        }
        catch { }
        return RegistryVersion(path);
    }
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var m = Regex.Match(raw, @"(\d+\.\d+\.\d+(?:\.\d+)?)");
        return m.Success ? m.Groups[1].Value : "";
    }
    private static string RegistryVersion(string path)
    {
        if (!OperatingSystem.IsWindows()) return "";
        try
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                using var key = hive.OpenSubKey(root);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(name);
                    var loc = sub?.GetValue("InstallLocation") as string ?? "";
                    var disp = sub?.GetValue("DisplayName") as string ?? "";
                    if ((loc.Length > 0 && dir.StartsWith(loc.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        || disp.Contains("Orca", StringComparison.OrdinalIgnoreCase))
                    {
                        var v = Normalize(sub?.GetValue("DisplayVersion") as string);
                        if (v.Length > 0 && (loc.Length == 0 || dir.StartsWith(loc.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return v;
                    }
                }
            }
        }
        catch { }
        return "";
    }
}
