// C3D Print Bridge — watchdog task self-ensure (2026.1204.1795-watchdog).
//
// The watchdog is a scheduled task ("C3D Bridge Watchdog") that
// runs Watch-C3DBridge.ps1 every 5 minutes and restarts this
// bridge (schtasks /End + /Run) when the health file shows no
// real work has happened. Marlena, Dec 4, 2026: the watchdog
// ships in the repo via the normal GitHub updater path, never
// hand-installed — so the bridge itself ensures the task exists
// on every startup, and the installer ensures it on every
// install/update. Either path alone is enough; both exist so a
// task deleted by hand comes back on the next bridge start.
//
// The ensure runs ONCE per bridge run, fire-and-forget from
// Worker startup: it must never block the first poll tick and
// never throw. A failed ensure only logs a warning — the
// bridge keeps running without a watchdog until the next
// update, and the installer path is the guaranteed delivery.
//
// Why the bridge may fail to create the task: creating a
// scheduled task needs elevation, and the bridge task runs
// non-elevated (no RunLevel in its XML — the Nov 29, 2026
// slice-service finding). The installer runs elevated, so it
// always succeeds there. The task runs as the installing
// user (no password is stored — Register-ScheduledTask for
// the current user from an elevated installer needs none)
// and only while that user is signed in, the same session
// scope as the bridge itself.
//
// The script is invoked with -Command "& ..." (not -File):
// the 2026.1125.1766 deploy proved `powershell -File
// <script> -NamedParam ...` can silently drop parameters
// on this machine, so valued/switch arguments always go
// through the in-process & form.

using System.Diagnostics;

namespace C3DBridge;

public static class BridgeWatchdog
{
    public const string TaskName = "C3D Bridge Watchdog";
    public const string ScriptFileName = "Watch-C3DBridge.ps1";

    /// <summary>The watchdog script as installed: next to the
    /// app folder (InstallDir), with the app folder itself as
    /// fallback. The installer copies it to InstallDir on
    /// every install/update.</summary>
    public static string ScriptPath
    {
        get
        {
            var installDir = Directory.GetParent(Config.AppDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                var p = Path.Combine(installDir, ScriptFileName);
                if (File.Exists(p)) return p;
            }
            var inApp = Path.Combine(Config.AppDir, ScriptFileName);
            if (File.Exists(inApp)) return inApp;
            return installDir is null ? inApp : Path.Combine(installDir, ScriptFileName);
        }
    }

    /// <summary>Ensure the watchdog scheduled task exists.
    /// Fire-and-forget safe: never throws, and each child
    /// process has a timeout so a hung schtasks/powershell
    /// can never stall bridge startup.</summary>
    public static async Task EnsureAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var script = ScriptPath;
            if (!File.Exists(script))
            {
                Program.Log("[watchdog] Watch-C3DBridge.ps1 was not found next to this bridge install, so the watchdog scheduled task cannot be ensured from here. It arrives with the next bridge update (2026.1204.1795-watchdog or later); the installer creates the task on that update.");
                return;
            }
            var (exists, _) = await RunAsync("schtasks.exe", $"/Query /TN \"{TaskName}\"", 15000);
            if (exists)
            {
                Program.Log($"[watchdog] Watchdog task '{TaskName}' is installed (checks the bridge every 5 minutes).");
                return;
            }
            Program.Log($"[watchdog] Watchdog task '{TaskName}' is missing; creating it (runs as the installing user, every 5 minutes)...");
            var (ok, output) = await RunAsync("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{script}' -EnsureTask\"", 60000);
            Program.Log(ok
                ? $"[watchdog] Watchdog task '{TaskName}' created."
                : $"[watchdog] WARNING: the watchdog task could not be created from the bridge ({FirstLine(output)}). The installer creates it on the next bridge update; the bridge keeps running without a watchdog until then.");
        }
        catch (Exception ex)
        {
            Program.Log($"[watchdog] WARNING: watchdog task check failed ({ex.Message}); the bridge keeps running without a watchdog until the next update.");
        }
    }

    private static async Task<(bool Ok, string Output)> RunAsync(string file, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "could not be started.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            bool exited;
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                await proc.WaitForExitAsync(cts.Token);
                exited = true;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, $"timed out after {timeoutMs} ms.");
            }
            _ = exited;
            var output = ((await stdoutTask) + (await stderrTask)).Trim();
            return (proc.ExitCode == 0, output);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string FirstLine(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return "no detail reported";
        var line = s.Split('\n')[0].Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }
}
