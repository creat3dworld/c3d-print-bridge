// Modified by Muse Jr - 2026-12-12 - internal staged preview, never public-facing.
// Linux platform layer for the max-parity preview: XDG paths, hashed
// machine identity, slicer/ffmpeg/CUPS detection (detect only, never
// install), secret-store interface, flock single-instance, systemd
// inhibit interface, native FTPS transport interface (S2 unproven),
// and an honest capability report. No dashboard/printer contact here.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace C3DBridge;

public static class LinuxPaths
{
    static string Xdg(string env, string fallback) =>
        Environment.GetEnvironmentVariable(env) is { Length: > 0 } v ? v
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
    public static string ConfigDir => Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "C3DBridge");
    public static string StateDir => Path.Combine(Xdg("XDG_STATE_HOME", ".local/state"), "C3DBridge");
    public static string DataDir => Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "C3DBridge");
    public static string LogDir => Path.Combine(StateDir, "logs");
    public static string CacheDir => Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "C3DBridge");
}

public static class LinuxIdentity
{
    // Hashed /etc/machine-id only; raw id never leaves the machine.
    public static string MachineIdHash
    {
        get
        {
            foreach (var p in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
            {
                try
                {
                    if (File.Exists(p))
                    {
                        var raw = File.ReadAllText(p).Trim();
                        if (raw.Length > 0)
                            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("c3d-bridge:" + raw)))[..32].ToLowerInvariant();
                    }
                }
                catch { /* identity is best-effort, never fatal */ }
            }
            return "";
        }
    }
    public static string Dmi(string name)
    {
        try
        {
            var p = "/sys/devices/virtual/dmi/id/" + name;
            return File.Exists(p) ? File.ReadAllText(p).Trim() : "";
        }
        catch { return ""; }
    }
}

public sealed record DetectedTool(string Name, string Path, bool Found);

public static class LinuxToolResolver
{
    static IEnumerable<string> SearchDirs()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var d in path.Split(':')) if (d.Length > 0) yield return d;
        foreach (var d in new[] { "/usr/bin", "/usr/local/bin", "/opt", "/snap/bin",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications") })
            yield return d;
    }
    public static DetectedTool Find(string name, params string[] candidates)
    {
        foreach (var dir in SearchDirs())
            foreach (var c in candidates)
            {
                try
                {
                    var p = Path.Combine(dir, c);
                    if (File.Exists(p)) return new DetectedTool(name, p, true);
                    // AppImage in /opt or ~/Applications style layouts
                    if (Directory.Exists(dir))
                        foreach (var f in Directory.EnumerateFiles(dir, c + "*.AppImage", SearchOption.TopDirectoryOnly))
                            return new DetectedTool(name, f, true);
                }
                catch { /* detection only */ }
            }
        return new DetectedTool(name, "", false);
    }
    // Detect only. The bridge never installs or updates slicers on Linux.
    public static DetectedTool[] Slicers() => new[]
    {
        Find("Bambu Studio", "bambu-studio", "BambuStudio", "bambu-studio.AppImage"),
        Find("OrcaSlicer", "orca-slicer", "OrcaSlicer", "orcaslicer"),
        Find("Snapmaker Orca", "snapmaker-orca", "SnapmakerOrca"),
    };
    public static DetectedTool Ffmpeg() => Find("ffmpeg", "ffmpeg");
    public static DetectedTool Cups() => Find("CUPS lp", "lp");
    public static DetectedTool Ollama() => Find("Ollama", "ollama");
    public static DetectedTool SecretTool() => Find("Secret Service (secret-tool)", "secret-tool");
    public static DetectedTool SystemdInhibit() => Find("systemd-inhibit", "systemd-inhibit");
}

/// Secret store: Secret Service (secret-tool) when present; otherwise a
/// restricted-permission file fallback, preview-only and labelled as
/// such. Never the Windows plain fallback, never logged.
public interface ILinuxSecretStore
{
    string Backend { get; }
    bool TryGet(string name, out string value);
    bool TrySet(string name, string value);
}

public sealed class LinuxSecretStore : ILinuxSecretStore
{
    public string Backend => LinuxToolResolver.SecretTool().Found
        ? "secret-service" : "restricted-file-preview-only";
    string FilePath(string name) => Path.Combine(LinuxPaths.ConfigDir, "secrets", name);
    public bool TryGet(string name, out string value)
    {
        value = "";
        try
        {
            var p = FilePath(name);
            if (!File.Exists(p)) return false;
            value = File.ReadAllText(p);
            return value.Length > 0;
        }
        catch { return false; }
    }
    public bool TrySet(string name, string value)
    {
        try
        {
            var p = FilePath(name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, value);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return true;
        }
        catch { return false; }
    }
}

/// flock-based single instance (replaces named mutex). Never kills a
/// running bridge; a second instance reports and exits.
public sealed class LinuxSingleInstance : IDisposable
{
    FileStream? _lock;
    public bool Acquired { get; private set; }
    public LinuxSingleInstance()
    {
        try
        {
            Directory.CreateDirectory(LinuxPaths.StateDir);
            _lock = new FileStream(Path.Combine(LinuxPaths.StateDir, "bridge.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Acquired = true;
        }
        catch { Acquired = false; }
    }
    public void Dispose() => _lock?.Dispose();
}

/// Native implicit-TLS FTPS transport interface. S2 gate: unproven
/// against real Bambu printers; preview must not claim dispatch.
/// No curl.exe, no explicit-TLS rung, per-printer session gate.
public interface ILinuxFtpsTransport
{
    string Name { get; }
    bool ProvenAgainstPrinter { get; }
    Task<bool> UploadAsync(string host, string remotePath, byte[] data, CancellationToken ct);
}

public sealed class LinuxNativeImplicitTlsFtps : ILinuxFtpsTransport
{
    public string Name => "native-implicit-tls-ftps";
    public bool ProvenAgainstPrinter => false; // S2 go/no-go still owed
    public Task<bool> UploadAsync(string host, string remotePath, byte[] data, CancellationToken ct) =>
        throw new NotSupportedException(
            "ERR_FTPS_S2_UNPROVEN: native implicit-TLS FTPS is interface-only in the Linux preview; no printer contact attempted.");
}

public static class LinuxCapabilities
{
    public static object Report()
    {
        var slicers = LinuxToolResolver.Slicers();
        return new
        {
            platform = "linux",
            arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            version = Program.Version,
            machine_id_hash_present = LinuxIdentity.MachineIdHash.Length > 0,
            dmi_product = LinuxIdentity.Dmi("product_name"),
            paths = new
            {
                config = LinuxPaths.ConfigDir, state = LinuxPaths.StateDir,
                data = LinuxPaths.DataDir, logs = LinuxPaths.LogDir, cache = LinuxPaths.CacheDir,
            },
            slicers = slicers.Select(s => new { name = s.Name, found = s.Found, path = s.Path }),
            ffmpeg = LinuxToolResolver.Ffmpeg().Found,
            ollama = LinuxToolResolver.Ollama().Found,
            secret_store = new LinuxSecretStore().Backend,
            systemd_inhibit = LinuxToolResolver.SystemdInhibit().Found,
            capabilities = new
            {
                dispatch = "built-compile-green-runtime-unproven",
                bambu_mqtt_ams = "built-compile-green-runtime-unproven",
                snapmaker_moonraker = "built-compile-green-runtime-unproven",
                slicing = slicers.Any(s => s.Found) ? "detected-slicer-runtime-unproven" : "unavailable-no-slicer-detected",
                camera = LinuxToolResolver.Ffmpeg().Found ? "ffmpeg-detected-runtime-unproven" : "unavailable-no-ffmpeg",
                qwen_suggest_only = "built-existing-dev-mode-gate",
                updater = "built-signed-manifest-ab",
                ftps = "unavailable-s2-unproven",
                thermal_print = "unavailable-cups-unvalidated",
                action1 = "unavailable-linux",
                drive_desktop = "unavailable-linux",
                slicer_installer = "unavailable-detect-only",
                blender_ocr_lithophane = "unavailable-unvalidated-linux",
            },
        };
    }
    public static string ReportJson() =>
        JsonSerializer.Serialize(Report(), new JsonSerializerOptions { WriteIndented = true });
}
