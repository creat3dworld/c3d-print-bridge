// bridge-updates-dashboard-harness — unit tests for
// 2026.1211.1540-bridge-updates-dashboard.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/bridge-updates-dashboard-harness/bridge-updates-dashboard-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no
// network: parse functions, the generated update script,
// marker resolution, and the notifier run on fixtures with
// stubbed verification/report seams (internal members by
// reflection, the established harness pattern).
//
// Pinned here:
//   - check-response parse: sha256/size/auto_update/
//     update_command (+command_id, both shapes), bad sha
//     dropped, wrong types absent;
//   - heartbeat parse: bridge_auto_update +
//     bridge_update_command (+id, clear on null/empty);
//   - update script: backup-log -> dashboard download ->
//     size + Get-FileHash SHA256 verify -> expand, ALL
//     before Stop-Process; app-dir rollback copy before the
//     installer; rolled_back restore + scheduled-task
//     restart; marker writes; no secret in the script;
//   - marker resolution: terminal as-is, installing from a
//     previous process succeeded/failed by target, this
//     process's own installing marker not resolved;
//   - notifier: update_now installs despite auto-update OFF
//     (and dedupes by command_id), bridge_auto_update
//     overrides the local toggle both ways, checking is
//     reported, a terminal marker is reported once and
//     deleted.

using System.Reflection;
using C3DBridge;

internal static class BridgeUpdatesDashboardHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; Failures.Add(name); Console.WriteLine($"  FAIL {name} {detail}"); }
    }

    private static void Section(string title) => Console.WriteLine($"\n## {title}");

    private static object? CallInternal(Type type, string method, params object?[] args)
        => type.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

    private static void SetField(Type type, string field, object? value)
        => type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);

    private static void NotifierReset()
        => typeof(BridgeUpdateNotifier).GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, null);

    private static DashboardClient NewClient()
        => new("https://example.invalid", "test-machine", "key", null);

    private static void FeedStatusBody(DashboardClient client, string body)
        => typeof(DashboardClient).GetMethod("ReadBridgeUpdateInfo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, new object[] { body });

    private static string BuildScript(string? downloadUrl, string? sha256, string? commandId, long? size)
    {
        var m = typeof(Updater).GetMethod("BuildUpdateScript", BindingFlags.Static | BindingFlags.NonPublic)!;
        return (string)m.Invoke(null, new object?[]
        {
            @"D:\C3D-Tools\Bridge", @"D:\C3D-Tools\Bridge\source",
            @"D:\C3D-Tools\Bridge\source\Install-C3DBridge.ps1",
            @"D:\C3D-Tools\Bridge\app", "2026.1211.1600-next",
            downloadUrl, sha256, commandId, size,
        })!;
    }

    private static async Task<int> Main()
    {
        Console.WriteLine($"Running version: {Program.Version}");
        var core = Program.Version.Split('-')[0];
        var parts = core.Split('.');
        var hhmm = int.Parse(parts[2]);
        string Newer(int n) => $"{parts[0]}.{parts[1]}.{hhmm + n:D4}";
        var newer = Newer(1) + "-next";
        var sha = new string('a', 64);

        // ---- A. Version + check-response parse ----
        Section("A. Version + dashboard check-response parse");
        Check("A1 version is a full slug version",
            Program.Version.Contains("-") && Updater.VersionCore(Program.Version).Length > 0, Program.Version);
        var info = (DashboardUpdateInfo)CallInternal(typeof(Updater), "ParseDashboardUpdateResponse",
            $$"""{"latest_version":"{{newer}}","download_url":"https://example.invalid/dl?token=t","sha256":"{{sha.ToUpperInvariant()}}","size":123456,"auto_update":false,"update_command":"update_now","command_id":"cmd-7"}""")!;
        Check("A2 latest/download parsed", info.LatestVersion == newer && info.DownloadUrl!.Contains("token=t"));
        Check("A3 sha256 parsed + lowercased", info.Sha256 == sha);
        Check("A4 size parsed", info.Size == 123456);
        Check("A5 auto_update parsed", info.AutoUpdate == false);
        Check("A6 update_command + command_id parsed",
            info.UpdateCommand == "update_now" && info.CommandId == "cmd-7");
        var infoObj = (DashboardUpdateInfo)CallInternal(typeof(Updater), "ParseDashboardUpdateResponse",
            """{"latest_version":"2026.1211.1600","update_command":{"command":"update_now","command_id":42}}""")!;
        Check("A7 object update_command parsed (numeric id)",
            infoObj.UpdateCommand == "update_now" && infoObj.CommandId == "42");
        var infoBad = (DashboardUpdateInfo)CallInternal(typeof(Updater), "ParseDashboardUpdateResponse",
            """{"latest_version":"2026.1211.1600","sha256":"not-a-hash","size":"big","auto_update":"yes","update_command":5}""")!;
        Check("A8 bad sha/size/auto/command dropped, latest kept",
            infoBad.LatestVersion == "2026.1211.1600" && infoBad.Sha256 is null
            && infoBad.Size is null && infoBad.AutoUpdate is null && infoBad.UpdateCommand is null);
        var infoGarbage = (DashboardUpdateInfo)CallInternal(typeof(Updater), "ParseDashboardUpdateResponse", "nope")!;
        Check("A9 garbage body parses empty, never throws", infoGarbage.LatestVersion is null);

        // ---- B. Heartbeat update controls ----
        Section("B. Heartbeat bridge_auto_update / bridge_update_command");
        var client = NewClient();
        Check("B0 defaults null", client.DashboardAutoUpdate is null && client.BridgeUpdateCommand is null);
        FeedStatusBody(client, """{"bridge_auto_update":true,"bridge_update_command":"update_now","bridge_update_command_id":"c1"}""");
        Check("B1 auto + command + id parsed",
            client.DashboardAutoUpdate == true && client.BridgeUpdateCommand == "update_now"
            && client.BridgeUpdateCommandId == "c1");
        FeedStatusBody(client, """{"ok":true}""");
        Check("B2 absent fields leave values alone",
            client.DashboardAutoUpdate == true && client.BridgeUpdateCommand == "update_now");
        FeedStatusBody(client, """{"bridge_auto_update":false,"bridge_update_command":{"id":"c2","action":"update_now","target_version":"2026.1211.1600-next","channel":"beta","queued_at":123}}""");
        Check("B3 auto false + dashboard command shape parsed (id/action/target/channel)",
            client.DashboardAutoUpdate == false && client.BridgeUpdateCommandId == "c2"
            && client.BridgeUpdateCommandTargetVersion == "2026.1211.1600-next"
            && client.BridgeUpdateCommandChannel == "beta");
        FeedStatusBody(client, """{"bridge_update_command":null}""");
        Check("B4 null command clears", client.BridgeUpdateCommand is null && client.BridgeUpdateCommandId is null);
        FeedStatusBody(client, """{"bridge_update_command":"update_now","bridge_update_command_id":"c3"}""");
        FeedStatusBody(client, """{"bridge_update_command":""}""");
        Check("B5 empty command clears", client.BridgeUpdateCommand is null);

        // ---- C. Update script ----
        Section("C. Update script: verify-before-stop, rollback, marker");
        var script = BuildScript("https://example.invalid/dl?token=t", sha, "cmd-7", 123456);
        int Idx(string needle) => script.IndexOf(needle, StringComparison.Ordinal);
        Check("C1 backup-log present", Idx("--backup-log") >= 0);
        Check("C2 dashboard download present", Idx("Downloading the bridge update from the dashboard") >= 0);
        Check("C3 size verify present", Idx("$downloadedSize -ne 123456") >= 0);
        Check("C4 Get-FileHash SHA256 verify with the pin",
            Idx("Get-FileHash -Algorithm SHA256") >= 0 && script.Contains(sha));
        Check("C5 order: backup-log < download < hash verify < expand < stop",
            Idx("--backup-log") < Idx("Invoke-WebRequest")
            && Idx("Invoke-WebRequest") < Idx("Get-FileHash")
            && Idx("Get-FileHash") < Idx("Expand-Archive")
            && script.LastIndexOf("if (-not (Stop-BridgeProcesses))", StringComparison.Ordinal) > Idx("Expand-Archive"));
        Check("C6 sha mismatch aborts before install, old untouched",
            script.Contains("SHA-256 mismatch") && script.Contains("old bridge was not touched"));
        Check("C7 app-dir rollback copy before installer",
            Idx("app-rollback") >= 0
            && Idx(@"Copy-Item 'D:\C3D-Tools\Bridge\app\*' $rollbackDir") >= 0
            && Idx(@"Copy-Item 'D:\C3D-Tools\Bridge\app\*' $rollbackDir") < Idx("-FromUpdate"));
        Check("C8 rollback restore + rolled_back marker",
            script.Contains("Write-UpdateMarker 'rolled_back'")
            && script.Contains("Restore-AppRollback"));
        Check("C9 scheduled task restarted (success/abort/rollback paths)",
            script.Contains("Start-ScheduledTask -TaskName 'C3D Print Bridge'")
            && script.Split("Restart-BridgeTask").Length >= 5);
        Check("C10 marker in install root, installing/succeeded/failed written",
            script.Contains(@"D:\C3D-Tools\Bridge\bridge-update-pending.json")
            && script.Contains("Write-UpdateMarker 'installing'")
            && script.Contains("Write-UpdateMarker 'succeeded'")
            && script.Contains("Write-UpdateMarker 'failed'"));
        Check("C11 command id rides into the marker", script.Contains("$commandId = 'cmd-7'"));
        Check("C12 no secret in the script",
            !script.Contains("Bearer") && !script.Contains("bridge-key")
            && !script.Contains("Invoke-RestMethod"));
        Check("C13 installs in place at D:", script.Contains(@"'-InstallDir', 'D:\C3D-Tools\Bridge'"));
        var ghScript = BuildScript(null, null, null, null);
        Check("C14 GitHub fallback script: no hash pin, still rollback+marker",
            !ghScript.Contains("Get-FileHash") && ghScript.Contains("app-rollback")
            && ghScript.Contains("bridge-update-pending.json"));
        // Canonical verify + switch rollback (2026.1212.0830):
        // label 2026.1211.1600-next must verify any slug with
        // that core, and rollback must never delete the
        // in-use app dir.
        Check("C15 verify pattern is canonical core, not literal label",
            script.Contains(@"2026\.1211\.1600(?:-[A-Za-z0-9._-]*)?(?![0-9])")
            && !script.Contains("-match '2026\\.1211\\.1600-next'"));
        Check("C16 rollback switches/renames aside, never deletes app",
            script.Contains("Restore-AppRollback")
            && script.Contains("Remove-LinkOnly")
            && script.Contains(".aside-")
            && !script.Contains(@"Remove-Item 'D:\C3D-Tools\Bridge\app' -Recurse"));
        Check("C17 stop ends task before kill (no relaunch mid-rollback)",
            script.Contains("schtasks.exe /End /TN 'C3D Print Bridge'"));

        // ---- D. Marker resolution ----
        Section("D. Marker resolution");
        var procStart = new DateTime(2026, 12, 11, 15, 40, 0, DateTimeKind.Utc);
        string? Resolve(UpdateMarker m, string current)
            => (string?)CallInternal(typeof(BridgeUpdateNotifier), "ResolveMarkerStatus", m, current, procStart);
        var before = procStart.AddMinutes(-5);
        Check("D1 terminal rolled_back as-is",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "rolled_back", "x", before), Program.Version) == "rolled_back");
        Check("D2 terminal failed as-is",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "failed", "x", before), Program.Version) == "failed");
        Check("D3 installing (previous process) + running target = succeeded",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "installing", "x", before), newer) == "succeeded");
        Check("D4 installing (previous process) + still old = failed",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "installing", "x", before), Program.Version) == "failed");
        Check("D5 installing (this process) not resolved",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "installing", "x", procStart.AddMinutes(1)), Program.Version) is null);
        Check("D6 unknown status not resolved",
            Resolve(new UpdateMarker(newer, Program.Version, "c", "weird", "x", before), Program.Version) is null);
        var parsedMarker = (UpdateMarker?)CallInternal(typeof(Updater), "ParseUpdateMarker",
            $$"""{"target_version":"{{newer}}","from_version":"{{Program.Version}}","command_id":"c9","status":"rolled_back","detail":"nope","started_utc":"2026-12-11T15:35:00.0000000Z"}""");
        Check("D7 marker JSON parses",
            parsedMarker is not null && parsedMarker.Status == "rolled_back"
            && parsedMarker.CommandId == "c9" && parsedMarker.StartedUtc is not null);

        // ---- E. Notifier command / auto override / reports ----
        Section("E. Notifier: update_now, auto override, marker report");
        var reports = new List<(string Status, string? Version, string? CommandId)>();
        var installs = new List<string>();
        var verifyCalls = 0;
        void SetupNotifier(bool localAuto)
        {
            NotifierReset();
            reports.Clear(); installs.Clear(); verifyCalls = 0;
            SetField(typeof(BridgeUpdateNotifier), "VerifyFunc",
                (Func<DashboardClient, Task<UpdateCheckResult>>)(_ =>
                {
                    verifyCalls++;
                    return Task.FromResult(new UpdateCheckResult(
                        UpdateCheckResultKind.Available, Program.Version, newer,
                        "available", "https://example.invalid/dl?token=t", "dashboard",
                        sha, 123456, null, "update_now", "cmd-7"));
                }));
            SetField(typeof(BridgeUpdateNotifier), "ReportFunc",
                (Func<DashboardClient, string, string?, string?, string?, Task<bool>>)(
                    (_, status, version, _, commandId) =>
                    {
                        reports.Add((status, version, commandId));
                        return Task.FromResult(true);
                    }));
            SetField(typeof(BridgeUpdateNotifier), "AutoUpdateEnabledOverride",
                (Func<bool>)(() => localAuto));
            BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
            // Isolate marker reads from the real install root.
            var tmp = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), "c3d-marker-" + Guid.NewGuid().ToString("N")));
            SetField(typeof(BridgeUpdateNotifier), "MarkerInstallRootOverride", tmp.FullName);
        }

        // E1: update_now installs despite local auto OFF; dedupe.
        SetupNotifier(localAuto: false);
        var cmdClient = NewClient();
        FeedStatusBody(cmdClient,
            $$"""{"bridge_version_latest":"{{newer}}","bridge_update_available":true,"bridge_update_command":"update_now","bridge_update_command_id":"cmd-7"}""");
        await BridgeUpdateNotifier.CheckAsync(cmdClient);
        Check("E1 update_now installs despite auto OFF", installs.Count == 1 && installs[0] == newer,
            $"installs={installs.Count}");
        Check("E2 checking reported with command id",
            reports.Any(r => r.Status == "checking" && r.CommandId == "cmd-7"));
        Check("E3 pending pin carried", BridgeUpdateNotifier.PendingSha256 == sha
            && BridgeUpdateNotifier.PendingSize == 123456
            && BridgeUpdateNotifier.PendingCommandId == "cmd-7");
        await BridgeUpdateNotifier.CheckAsync(cmdClient);
        Check("E4 same command_id deduped (no re-verify, no re-install)",
            verifyCalls == 1 && installs.Count == 1, $"verify={verifyCalls} installs={installs.Count}");

        // E5: bridge_auto_update=false overrides local ON.
        SetupNotifier(localAuto: true);
        var autoOffClient = NewClient();
        FeedStatusBody(autoOffClient,
            $$"""{"bridge_version_latest":"{{newer}}","bridge_update_available":true,"bridge_auto_update":false}""");
        await BridgeUpdateNotifier.CheckAsync(autoOffClient);
        Check("E5 dashboard auto OFF overrides local ON (notify only)",
            installs.Count == 0 && BridgeUpdateNotifier.PendingVersion == newer);

        // E6: bridge_auto_update=true overrides local OFF.
        SetupNotifier(localAuto: false);
        var autoOnClient = NewClient();
        FeedStatusBody(autoOnClient,
            $$"""{"bridge_version_latest":"{{newer}}","bridge_update_available":true,"bridge_auto_update":true}""");
        await BridgeUpdateNotifier.CheckAsync(autoOnClient);
        Check("E6 dashboard auto ON overrides local OFF (installs)", installs.Count == 1);

        // E7: terminal marker reported once and deleted.
        SetupNotifier(localAuto: false);
        var markerRoot = (string)typeof(BridgeUpdateNotifier)
            .GetField("MarkerInstallRootOverride", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        var markerPath = Path.Combine(markerRoot, Updater.UpdateMarkerFileName);
        File.WriteAllText(markerPath,
            $$"""{"target_version":"{{newer}}","from_version":"{{Program.Version}}","command_id":"cmd-9","status":"rolled_back","detail":"verify failed","started_utc":"2020-01-01T00:00:00.0000000Z"}""");
        await BridgeUpdateNotifier.CheckAsync(NewClient());
        Check("E7 rolled_back marker reported with command id + rolled-back-to version",
            reports.Any(r => r.Status == "rolled_back" && r.CommandId == "cmd-9"
                && r.Version == Program.Version));
        Check("E8 marker deleted after accepted report", !File.Exists(markerPath));
        NotifierReset();

        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures: " + string.Join(", ", Failures));
            return 1;
        }
        return 0;
    }
}
