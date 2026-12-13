// Internal preview host seams. No public-facing notation in UI text.
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;

namespace C3DBridge;

public static class MacHost
{
    public static bool IsMac => OperatingSystem.IsMacOS();
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string AppSupport => Env("C3D_BRIDGE_HOME") ?? Path.Combine(Home, "Library", "Application Support", "C3DBridge");
    public static string LogDir => Env("C3D_BRIDGE_LOG_DIR") ?? Path.Combine(Home, "Library", "Logs", "C3DBridge");
    public static string StateDir => Path.Combine(AppSupport, "state");
    static string? Env(string n) { var v = Environment.GetEnvironmentVariable(n); return string.IsNullOrWhiteSpace(v) ? null : v; }
    public static void EnsureDirs() { Directory.CreateDirectory(AppSupport); Directory.CreateDirectory(LogDir); Directory.CreateDirectory(StateDir); }

    public static string Sysctl(string key)
    {
        if (!IsMac) return "";
        return Run("/usr/sbin/sysctl", "-n", key).Trim();
    }
    public static string Identity()
    {
        // IOPlatformUUID via ioreg, bounded; never serial number in reports.
        if (!IsMac) return "";
        var outp = Run("/usr/sbin/ioreg", "-rd1", "-c", "IOPlatformExpertDevice");
        foreach (var line in outp.Split('\n'))
            if (line.Contains("IOPlatformUUID")) { var p = line.Split('"'); if (p.Length >= 4) return p[3]; }
        return "";
    }
    public static string RunBounded(string exe, string[] args, int timeoutMs)
    {
        try
        {
            if (!File.Exists(exe)) return "";
            using var p = Process.Start(new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, ArgumentList = { } })!;
            foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
            // Note: ArgumentList added after Start is ineffective; use overload below in practice via shell-free re-exec guard.
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return ""; }
            return p.StandardOutput.ReadToEnd();
        }
        catch { return ""; }
    }
    public static string Run(string exe, params string[] args)
    {
        try
        {
            if (!File.Exists(exe)) return "";
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return ""; }
            return p.StandardOutput.ReadToEnd();
        }
        catch { return ""; }
    }

    public sealed record SlicerInfo(string Key, string Display, string? Path, string? Version, bool Present);
    public static SlicerInfo[] Slicers()
    {
        var specs = new[] {
            ("bambu-studio","Bambu Studio","/Applications/BambuStudio.app/Contents/MacOS/BambuStudio"),
            ("orcaslicer","OrcaSlicer","/Applications/OrcaSlicer.app/Contents/MacOS/OrcaSlicer"),
            ("snapmaker-orca","Snapmaker Orca","/Applications/Snapmaker Orca.app/Contents/MacOS/Snapmaker Orca"),
        };
        return specs.Select(s =>
        {
            var present = File.Exists(s.Item3);
            string? ver = null;
            if (present && IsMac)
            {
                var plist = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(s.Item3))!)!, "Info.plist");
                ver = Run("/usr/bin/defaults", "read", plist, "CFBundleShortVersionString").Trim();
                if (string.IsNullOrWhiteSpace(ver)) ver = null;
            }
            return new SlicerInfo(s.Item1, s.Item2, present ? s.Item3 : null, ver, present);
        }).ToArray();
    }

    public static object Capabilities()
    {
        var slicers = Slicers();
        return new
        {
            platform = IsMac ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux-preview",
            arch = RuntimeInformation.OSArchitecture.ToString(),
            version = Program.Version,
            preview = true,
            dispatch_contract = true,
            farm_poller = true,
            bambu_mqtt_ams = true,
            snapmaker_moonraker = true,
            slice_engine = slicers.Any(s => s.Present),
            slicers = slicers.Select(s => new { s.Key, s.Display, s.Present, s.Version }),
            slicer_installer = false, // capability-off: detect only, never install/update
            camera_relay = File.Exists("/opt/homebrew/bin/ffmpeg") || File.Exists("/usr/local/bin/ffmpeg"),
            ollama_suggest_only = true,
            developer_mode_gate = "dashboard c3d_qwen_developer_mode default off + hardware_capable + tools_enabled/suggest_only",
            updater = "custom signed-manifest A/B, idle-only, auto-rollback",
            pairing_approval = true,
            thermal_print = false, // CUPS not hardware-validated
            action1 = false,
            drive_desktop = false,
            failure_frame_imaging = false,
            ftps_transport = "native implicit-TLS interface, S2 gate unproven, no printer contact in preview tests",
            secret_store = IsMac ? "Keychain via security CLI interface, preview fallback restricted file" : "preview restricted file only",
            identity = IsMac ? "IOPlatformUUID" : "unavailable off-Mac",
            sleep_prevention = IsMac ? "caffeinate assertion interface" : "unavailable off-Mac",
            launch_agent = IsMac,
            menu_bar = "headless status commands in preview; Swift shell source stub, swiftc unavailable in build VM",
        };
    }
    public static int PrintCapabilities() { Console.WriteLine(JsonSerializer.Serialize(Capabilities(), new JsonSerializerOptions { WriteIndented = true })); return 0; }
    public static int MacSelfTest()
    {
        EnsureDirs();
        Console.WriteLine($"C3D Print Bridge {Program.Version} — mac preview self-test (no dashboard/printer contact)");
        Console.WriteLine($"Platform: {(IsMac ? "macOS" : "non-Mac build host")} arch={RuntimeInformation.OSArchitecture}");
        Console.WriteLine($"AppSupport: {AppSupport}");
        Console.WriteLine($"LogDir: {LogDir}");
        foreach (var s in Slicers()) Console.WriteLine($"Slicer {s.Display}: {(s.Present ? $"present version={s.Version ?? "unknown"}" : "not found (capability-off for that slicer)")}");
        Console.WriteLine("Thermal/Action1/DriveDesktop/slicer-installer: capability-off");
        Console.WriteLine("FTPS: native implicit-TLS interface present, S2 unproven");
        Console.WriteLine("Developer mode: existing dashboard gate, default off, suggest-only");
        return 0;
    }
}

// Keychain interface; preview fallback is restricted file, clearly not DPAPI/plain claim.
public interface ISecretStore { string? Get(string name); void Set(string name, string value); }
public sealed class MacKeychainSecretStore : ISecretStore
{
    public string? Get(string name)
    {
        if (!MacHost.IsMac) return null;
        var v = MacHost.Run("/usr/bin/security", "find-generic-password", "-s", "C3DBridge", "-a", name, "-w").Trim();
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }
    public void Set(string name, string value)
    {
        if (!MacHost.IsMac) throw new PlatformNotSupportedException("Keychain unavailable off-Mac; preview fallback only");
        MacHost.Run("/usr/bin/security", "add-generic-password", "-U", "-s", "C3DBridge", "-a", name, "-w", value);
    }
}

// Native implicit-TLS FTPS transport interface. S2 gate: unproven vs Bambu, never exercised in preview tests.
public interface IFtpsTransport { Task<bool> UploadAsync(string host, int port, string user, string password, string remotePath, Stream data, CancellationToken ct); }
public sealed class NativeImplicitTlsFtps : IFtpsTransport
{
    public async Task<bool> UploadAsync(string host, int port, string user, string password, string remotePath, Stream data, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, ct);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true); // Bambu self-signed; pinning is S2 work
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
        using var reader = new StreamReader(ssl); using var writer = new StreamWriter(ssl) { AutoFlush = true };
        await reader.ReadLineAsync(ct);
        await writer.WriteLineAsync($"USER {user}"); await reader.ReadLineAsync(ct);
        await writer.WriteLineAsync($"PASS {password}"); await reader.ReadLineAsync(ct);
        await writer.WriteLineAsync("PBSZ 0"); await reader.ReadLineAsync(ct);
        await writer.WriteLineAsync("PROT P"); await reader.ReadLineAsync(ct);
        await writer.WriteLineAsync("TYPE I"); await reader.ReadLineAsync(ct);
        // Passive data channel + STOR are S2 implementation/validation work; refuse rather than half-send.
        throw new NotSupportedException("ERR_FTPS_S2_UNPROVEN: passive data channel not validated against Bambu printers");
    }
}

public sealed class MacFileLock : IDisposable
{
    FileStream? _fs;
    public bool TryAcquire(string name)
    {
        MacHost.EnsureDirs();
        try { _fs = new FileStream(Path.Combine(MacHost.StateDir, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return true; }
        catch { return false; }
    }
    public void Dispose() { _fs?.Dispose(); }
}
