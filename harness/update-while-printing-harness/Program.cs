// update-while-printing-harness — unit tests for the C3D
// bridge update-while-printing build
// (2026.1206.1806-update-while-printing, Marlena Dec 6, 2026):
// the update CHECK never skips while a print is running,
// and the INSTALL fires while a print runs — it blocks
// ONLY while a file upload to a printer or a slice is in
// progress, waits (bounded) for the transfer to finish,
// and never blocks on a print that is already running.
// The install is prompt-free when the bridge itself runs
// elevated (the 1806 installer registers the bridge task
// at RunLevel Highest); a genuinely non-elevated bridge
// still prompts once via the update script.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/update-while-printing-harness/update-while-printing-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no
// network, no Windows: the elevation check is expected to
// return false on this Linux VM without throwing. The
// Worker gate, the wait helper and the Updater seams are
// reached by reflection, the same pattern as the
// queue-clearing harness (internal statics by reflection,
// never by making test-only members public).
//
// What is pinned here:
//   A. the pure gate matrix (TransferBlocksInstall);
//   B. the live gate (UpdateInstallBlocked) driven by the
//      real BeginSend/EndSend markers and the slice
//      snapshot, including the 60-minute stale-transfer
//      escape hatch;
//   C. the bounded wait (WaitForTransferClearAsync):
//      returns at once when idle, times out while a
//      transfer is stuck, returns true when the transfer
//      clears mid-wait;
//   D. prompt-free updates: IsProcessElevated is false
//      on Linux without throwing, the generated update
//      script requests elevation ONLY inside its
//      not-admin branch, and the installer registers the
//      bridge task at RunLevel Highest;
//   E. the version string.

using System.Reflection;
using C3DBridge;

internal static class UpdateWhilePrintingHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine($"  PASS {name}");
        }
        else
        {
            _fail++;
            Failures.Add(name);
            Console.WriteLine($"  FAIL {name} {detail}");
        }
    }

    private static void Section(string title) => Console.WriteLine($"\n## {title}");

    // --- Worker gate seams (reflection) ---
    private static bool Gate(bool send, bool slicing, DateTime? since, DateTime now, out string? reason)
    {
        var m = typeof(Worker).GetMethod("TransferBlocksInstall", BindingFlags.Static | BindingFlags.NonPublic)!;
        var args = new object?[] { send, slicing, since, now, null };
        var blocked = (bool)m.Invoke(null, args)!;
        reason = (string?)args[4];
        return blocked;
    }

    private static bool GateBlocked(out string? reason) => Worker.UpdateInstallBlocked(out reason);

    private static void BeginHarnessSend()
    {
        var m = typeof(Worker).GetMethod("BeginSend", BindingFlags.Static | BindingFlags.NonPublic)!;
        m.Invoke(null, new object[] { "harness upload to 'TestPrinter'" });
    }

    private static void EndHarnessSend()
    {
        var m = typeof(Worker).GetMethod("EndSend", BindingFlags.Static | BindingFlags.NonPublic)!;
        m.Invoke(null, null);
    }

    private static void SetSlicing(bool slicing, DateTime? sinceUtc = null)
    {
        var t = typeof(Worker);
        t.GetField("_slicingSnapshot", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, slicing);
        t.GetField("_slicingSinceUtc", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, sinceUtc ?? DateTime.UtcNow);
        t.GetMethod("RefreshTransferState", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    }

    private static void SetSendSinceUtc(DateTime sinceUtc)
    {
        var t = typeof(Worker);
        t.GetField("_sendActiveSinceUtc", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, sinceUtc);
        t.GetMethod("RefreshTransferState", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    }

    private static async Task<bool> WaitForClear(TimeSpan maxWait, TimeSpan poll)
    {
        var m = typeof(Worker).GetMethod("WaitForTransferClearAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var task = (Task<bool>)m.Invoke(null, new object[] { maxWait, poll })!;
        return await task;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Install-C3DBridge.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Install-C3DBridge.ps1 not found by walking up from " + AppContext.BaseDirectory);
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }
        return count;
    }

    private static async Task<int> Main()
    {
        Console.WriteLine($"Running version: {Program.Version}");

        // ---- A. Pure gate matrix ----
        Section("A. TransferBlocksInstall (pure gate)");
        var now = DateTime.UtcNow;
        Check("A1 idle is open", !Gate(false, false, null, now, out var r1) && r1 is null);
        Check("A2 fresh upload blocks", Gate(true, false, now, now, out var r2) && r2 is not null && r2.Contains("upload"));
        Check("A3 fresh slice blocks", Gate(false, true, now, now, out var r3) && r3 is not null && r3.Contains("slice"));
        Check("A4 both fresh block, reason names both", Gate(true, true, now, now, out var r4) && r4 is not null && r4.Contains("upload") && r4.Contains("slice"));
        Check("A5 upload 59 min old still blocks", Gate(true, false, now.AddMinutes(-59), now, out _));
        Check("A6 upload 61 min old is stale, gate opens", !Gate(true, false, now.AddMinutes(-61), now, out _));
        Check("A7 slice 61 min old is stale, gate opens", !Gate(false, true, now.AddMinutes(-61), now, out _));
        Check("A8 active transfer with no start time blocks (conservative)", Gate(true, false, null, now, out _));
        Check("A9 both 61 min old is stale, gate opens", !Gate(true, true, now.AddMinutes(-61), now, out _));

        // ---- B. Live gate ----
        Section("B. UpdateInstallBlocked (live gate)");
        Check("B0 idle is open", !GateBlocked(out var rb0) && rb0 is null);
        BeginHarnessSend();
        try
        {
            Check("B1 upload active blocks", GateBlocked(out var rb1) && rb1 is not null && rb1.Contains("upload"));
            Check("B1b transfer state names the send", Worker.AnyTransferring && Worker.TransferDetail is not null && Worker.TransferDetail.Contains("TestPrinter"));
        }
        finally { EndHarnessSend(); }
        Check("B2 upload ended is open", !GateBlocked(out _));
        SetSlicing(true);
        try
        {
            Check("B3 slice active blocks", GateBlocked(out var rb3) && rb3 is not null && rb3.Contains("slice"));
        }
        finally { SetSlicing(false); }
        Check("B4 slice ended is open", !GateBlocked(out _));
        BeginHarnessSend();
        SetSlicing(true);
        try
        {
            Check("B5 upload + slice block, reason names both", GateBlocked(out var rb5) && rb5 is not null && rb5.Contains("upload") && rb5.Contains("slice"));
        }
        finally { EndHarnessSend(); SetSlicing(false); }
        Check("B6 both ended is open", !GateBlocked(out _));
        BeginHarnessSend();
        try
        {
            SetSendSinceUtc(DateTime.UtcNow.AddMinutes(-61));
            Check("B7 stuck upload (61 min) opens the gate", !GateBlocked(out _));
        }
        finally { EndHarnessSend(); }
        SetSlicing(true, DateTime.UtcNow.AddMinutes(-61));
        try
        {
            Check("B8 stuck slice (61 min) opens the gate", !GateBlocked(out _));
        }
        finally { SetSlicing(false); }
        Check("B9 clean after all clears", !GateBlocked(out _) && !Worker.AnyTransferring);

        // ---- C. Bounded wait ----
        Section("C. WaitForTransferClearAsync (bounded wait)");
        Check("C1 idle returns true at once", await WaitForClear(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50)));
        BeginHarnessSend();
        bool stuckResult;
        try
        {
            // 1s max: proves the timeout path without a long test.
            stuckResult = await WaitForClear(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50));
        }
        finally { EndHarnessSend(); }
        Check("C2 stuck transfer times out (false)", !stuckResult);
        BeginHarnessSend();
        var clearTask = WaitForClear(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50));
        await Task.Delay(300);
        EndHarnessSend();
        Check("C3 transfer clearing mid-wait returns true", await clearTask);

        // ---- D. Prompt-free updates ----
        Section("D. Prompt-free updates (elevation)");
        bool elevated;
        try
        {
            elevated = Updater.IsProcessElevated();
            Check("D1 IsProcessElevated returns false on Linux without throwing", !elevated);
        }
        catch (Exception ex)
        {
            Check("D1 IsProcessElevated returns false on Linux without throwing", false, ex.Message);
        }
        var buildScript = typeof(Updater).GetMethod("BuildUpdateScript", BindingFlags.Static | BindingFlags.NonPublic)!;
        var script = (string)buildScript.Invoke(null, new object?[]
        {
            @"C:\C3D_Bridge", @"C:\C3D_Bridge\source",
            @"C:\C3D_Bridge\source\Install-C3DBridge.ps1",
            @"C:\C3D_Bridge\app", "2026.1206.1807"
        })!;
        var adminCheck = "IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)";
        var runAs = "Start-Process powershell.exe -Verb RunAs";
        Check("D2 generated script checks for admin first", script.Contains(adminCheck), script[..Math.Min(400, script.Length)]);
        Check("D3 generated script requests elevation exactly once", CountOccurrences(script, runAs) == 1);
        Check("D4 elevation request sits inside the not-admin branch", script.IndexOf(runAs, StringComparison.Ordinal) > script.IndexOf(adminCheck, StringComparison.Ordinal));
        Check("D5 generated script notes the 1806 prompt-free fix", script.Contains("2026.1206.1806"));
        var repoRoot = FindRepoRoot();
        var installer = await File.ReadAllTextAsync(Path.Combine(repoRoot, "Install-C3DBridge.ps1"));
        Check("D6 installer registers the task at RunLevel Highest",
            installer.Contains("New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest"));
        Check("D7 installer passes the elevated principal to Register-ScheduledTask",
            installer.Contains("-Principal $principal"));

        // ---- E. Version ----
        Section("E. Version");
        Check("E1 version is 2026.1206.2214-failure-detector-early-adhesion",
            Program.Version == "2026.1206.2214-failure-detector-early-adhesion", Program.Version);

        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures: " + string.Join(", ", Failures));
            return 1;
        }
        return 0;
    }
}
