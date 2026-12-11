// update-notify-harness — unit tests for the C3D bridge
// update-notification build (2026.1206.1805-update-notify,
// Marlena Dec 6, 2026), updated for the update-while-
// printing build (2026.1206.1806-update-while-printing,
// Marlena Dec 6, 2026): the 1805 rule "install only when
// idle" is GONE. Under 1806 the install fires while a
// print is running, as long as no file transfer or slice
// fixtures are DERIVED from the running version, not
// hardcoded: under the date+time version rule (Marlena,
// Dec 6, 2026) the running core moves on every build, so
// hardcoded "newer" fixtures (1812/1813/1814) went stale
// the moment the running version passed them — that is
// exactly the 20 failures the 2040 build found. Deriving
// them here means no future build has to re-pin them.
// is in progress — and waits while one is.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/update-notify-harness/update-notify-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network:
// every test runs on local fixture bytes or stubbed
// verification. Updater.IsUpdateAvailable is public static and
// called directly; DashboardClient.ReadBridgeUpdateInfo, the
// notifier's internal seams, and the Worker transfer gate are
// reached by reflection, the same pattern as the queue-clearing
// harness (internal statics by reflection, never by making
// test-only members public).
//
// What is pinned here:
//   - the dashboard hint is never trusted on its own: GitHub
//     (the stubbed VerifyFunc) is the verification;
//   - the CHECK is never skipped while printing, and the
//     INSTALL fires while a print is running when no
//     transfer is active; it waits only while a file upload
//     or slice is in progress (1806, replacing the 1805
//     "install only when idle" rule);
//   - one balloon per version, one install-ready fire per
//     version, verify throttled to once per 15 min;
//   - auto-update OFF means notify-only, never install;
//   - a dashboard hint GitHub does not confirm leaves
//     nothing pending; a stale pending clears when the
//     dashboard stops advertising a newer version.

using System.Reflection;
using System.Text.Json;
using C3DBridge;

internal static class UpdateNotifyHarness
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

    private static void NotifierReset()
    {
        var m = typeof(BridgeUpdateNotifier).GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.NonPublic)!;
        m.Invoke(null, null);
    }

    private static void SetVerifyStub(Func<Task<UpdateCheckResult>> stub, Action? onCall = null)
    {
        var f = typeof(BridgeUpdateNotifier).GetField("VerifyFunc", BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<DashboardClient, Task<UpdateCheckResult>> wrapped = async _ => { onCall?.Invoke(); return await stub(); };
        f.SetValue(null, wrapped);
    }

    private static void SetAutoUpdateStub(bool enabled)
    {
        var f = typeof(BridgeUpdateNotifier).GetField("AutoUpdateEnabledOverride", BindingFlags.Static | BindingFlags.NonPublic)!;
        f.SetValue(null, (Func<bool>)(() => enabled));
    }

    private static void SetAnyPrinting(bool printing)
    {
        var prop = typeof(Worker).GetProperty("AnyPrinting")!;
        prop.GetSetMethod(true)!.Invoke(null, new object[] { printing });
    }

    // --- Worker transfer gate (1806) ---
    // BeginSend/EndSend are the real send markers: they
    // maintain the counter and refresh the public statics.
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

    // A slice has no Begin/End marker (the tick snapshots
    // it): set the private snapshot + since, then refresh
    // the public statics the way the tick does.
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

    private static DashboardClient NewClient()
        => new("https://example.invalid", "test-machine", "key", null);

    private static void FeedStatusBody(DashboardClient client, string body)
    {
        var m = typeof(DashboardClient).GetMethod("ReadBridgeUpdateInfo", BindingFlags.Instance | BindingFlags.NonPublic)!;
        m.Invoke(client, new object[] { body });
    }

    private static UpdateCheckResult Available(string latest)
        => new(UpdateCheckResultKind.Available, Program.Version, latest, $"Version v{latest} is available.");

    private static UpdateCheckResult UpToDate()
        => new(UpdateCheckResultKind.UpToDate, Program.Version, Program.Version, "Already up to date.");

    private static UpdateCheckResult Failed()
        => new(UpdateCheckResultKind.Failed, Program.Version, null, "Version check failed: boom.");

    private static async Task<int> Main()
    {
        Console.WriteLine($"Running version: {Program.Version}");

        // Fixtures derived from the running version (see the
        // header): the core is YYYY.MMDD.HHMM, and +1/+2/+3 on
        // the HHMM part always sorts newer (SortableVersion
        // compares the numeric parts ordinally; 2060 sorts
        // after 2059 even though it is not a real clock time,
        // and these are fixtures, never real versions).
        var core = Program.Version.Split('-')[0];
        var coreParts = core.Split('.');
        var hhmm = int.Parse(coreParts[2]);
        string Newer(int n) => $"{coreParts[0]}.{coreParts[1]}.{hhmm + n:D4}";
        var newer1 = Newer(1);
        var newer2 = Newer(2);
        var newer3 = Newer(3);
        var sameMinute = core + ".1";
        var sameCoreSlug = core + "-other-slug";

        // ---- A. Updater.IsUpdateAvailable ----
        Section("A. IsUpdateAvailable (vs running " + Program.Version + ")");
        Check("A1 newer version is an update", Updater.IsUpdateAvailable(newer1 + "-x"));
        Check("A2 same version is not an update", !Updater.IsUpdateAvailable(Program.Version));
        Check("A3 same core, different slug is not an update", !Updater.IsUpdateAvailable(sameCoreSlug));
        Check("A4 older version is not an update", !Updater.IsUpdateAvailable("2026.1206.1805-update-notify"));
        Check("A5 same-minute .N is an update", Updater.IsUpdateAvailable(sameMinute));
        Check("A6 null is not an update", !Updater.IsUpdateAvailable(null));
        Check("A7 empty is not an update", !Updater.IsUpdateAvailable("   "));
        Check("A8 garbage is not an update (and does not throw)", !Updater.IsUpdateAvailable("garbage"));
        Check("A9 same core, different slug is the same version", Updater.IsSameVersion("2026.1206.1811-x", "2026.1206.1811"));
        Check("A10 different core is not the same version", !Updater.IsSameVersion("2026.1206.1811", "2026.1206.1809-firmware-push"));
        Check("A11 null is never the same version", !Updater.IsSameVersion(null, "2026.1206.1809") && !Updater.IsSameVersion("2026.1206.1809", null));

        // ---- B. DashboardClient.ReadBridgeUpdateInfo ----
        Section("B. ReadBridgeUpdateInfo parses the status body");
        var client = NewClient();
        Check("B0 defaults are empty/false", client.DashboardLatestBridgeVersion == "" && !client.DashboardUpdateAvailable);
        FeedStatusBody(client, """{"ok":true,"bridge_version_latest":"2026.1206.1807-x","bridge_update_available":true}""");
        Check("B1 latest + available parsed", client.DashboardLatestBridgeVersion == "2026.1206.1807-x" && client.DashboardUpdateAvailable);
        FeedStatusBody(client, """{"ok":true,"machine_config_version":27}""");
        Check("B2 body without the fields leaves them alone", client.DashboardLatestBridgeVersion == "2026.1206.1807-x" && client.DashboardUpdateAvailable);
        FeedStatusBody(client, """{"bridge_version_latest":"","bridge_update_available":false}""");
        Check("B3 empty latest ignored, available=false applied", client.DashboardLatestBridgeVersion == "2026.1206.1807-x" && !client.DashboardUpdateAvailable);
        FeedStatusBody(client, "not json at all");
        Check("B4 garbage body does not throw or clobber", client.DashboardLatestBridgeVersion == "2026.1206.1807-x" && !client.DashboardUpdateAvailable);
        FeedStatusBody(client, """{"bridge_version_latest":123,"bridge_update_available":"yes"}""");
        Check("B5 wrong-typed fields ignored", client.DashboardLatestBridgeVersion == "2026.1206.1807-x" && !client.DashboardUpdateAvailable);
        FeedStatusBody(client, """{"bridge_version_latest":"  2026.1206.1807-y  ","bridge_update_available":true}""");
        Check("B6 latest is trimmed", client.DashboardLatestBridgeVersion == "2026.1206.1807-y" && client.DashboardUpdateAvailable);

        // ---- C. BridgeUpdateNotifier ----
        Section("C. Notifier: check / notify / install gate");
        var balloons = new List<string>();
        var installs = new List<string>();
        var verifyCalls = 0;

        // C1 (1809): newer advertised, verified, PRINTING,
        // no transfer -> pending + balloon AND install fires.
        // The 1805 assertion "install NOT fired while
        // printing" is the rule Marlena ordered removed:
        // a running print does not block the install.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available(newer1)), () => verifyCalls++);
        SetAutoUpdateStub(true);
        SetAnyPrinting(true);
        var c1 = NewClient();
        FeedStatusBody(c1, $$"""{"bridge_version_latest":"{{newer1}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c1);
        Check("C1 pending set after verified update", BridgeUpdateNotifier.PendingVersion == newer1);
        Check("C1 balloon fired once", balloons.Count == 1 && balloons[0] == newer1);
        Check("C1 install fires while printing (no transfer)", installs.Count == 1 && installs[0] == newer1);
        Check("C1 verify called once", verifyCalls == 1);

        // C2: same state again -> throttle, no second verify, no second balloon, no second install.
        await BridgeUpdateNotifier.CheckAsync(c1);
        Check("C2 verify throttled (still once)", verifyCalls == 1);
        Check("C2 balloon still once", balloons.Count == 1);
        Check("C2 pending unchanged", BridgeUpdateNotifier.PendingVersion == newer1);
        Check("C2 install still once", installs.Count == 1);

        // C3 (1809): an upload in progress blocks the
        // install; when the upload ends, the next cycle
        // fires it. Fresh version (newer2) because C1's
        // install is deduped per version.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available(newer2)), () => verifyCalls++);
        SetAutoUpdateStub(true);
        SetAnyPrinting(true);
        BeginHarnessSend();
        var c3 = NewClient();
        FeedStatusBody(c3, $$"""{"bridge_version_latest":"{{newer2}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c3);
        Check("C3 pending set while uploading", BridgeUpdateNotifier.PendingVersion == newer2);
        Check("C3 balloon fired while uploading", balloons.Count == 1);
        Check("C3 install NOT fired while uploading", installs.Count == 0);
        EndHarnessSend();
        await BridgeUpdateNotifier.CheckAsync(c3);
        Check("C3 install fires once the upload ends", installs.Count == 1 && installs[0] == newer2);

        // C3b (1809): same for a slice — blocked while
        // slicing, fires once the slice ends. Fresh version
        // (newer3) for the same dedup reason.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available(newer3)), () => verifyCalls++);
        SetAutoUpdateStub(true);
        SetAnyPrinting(false);
        SetSlicing(true);
        var c3b = NewClient();
        FeedStatusBody(c3b, $$"""{"bridge_version_latest":"{{newer3}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c3b);
        Check("C3b pending set while slicing", BridgeUpdateNotifier.PendingVersion == newer3);
        Check("C3b install NOT fired while slicing", installs.Count == 0);
        SetSlicing(false);
        await BridgeUpdateNotifier.CheckAsync(c3b);
        Check("C3b install fires once the slice ends", installs.Count == 1 && installs[0] == newer3);

        // C4: still idle, still pending -> no second install fire.
        await BridgeUpdateNotifier.CheckAsync(c3b);
        Check("C4 install-ready fires once per version", installs.Count == 1);

        // C5: dashboard advertises the running version -> nothing pending, no verify.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available("2026.1206.1809")), () => verifyCalls++);
        SetAutoUpdateStub(true);
        SetAnyPrinting(false);
        var c5 = NewClient();
        FeedStatusBody(c5, """{"bridge_version_latest":"2026.1206.1809-firmware-push","bridge_update_available":false}""");
        await BridgeUpdateNotifier.CheckAsync(c5);
        Check("C5 same version: no pending", BridgeUpdateNotifier.PendingVersion is null);
        Check("C5 same version: no balloon", balloons.Count == 0);
        Check("C5 same version: verify not called", verifyCalls == 0);

        // C6: dashboard advertises newer but GitHub says up to date -> nothing pending.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(UpToDate()), () => verifyCalls++);
        SetAutoUpdateStub(true);
        SetAnyPrinting(false);
        var c6 = NewClient();
        FeedStatusBody(c6, $$"""{"bridge_version_latest":"{{newer1}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c6);
        Check("C6 GitHub up-to-date overrides the hint", BridgeUpdateNotifier.PendingVersion is null && balloons.Count == 0 && installs.Count == 0);

        // C7: verified available, idle, auto-update OFF -> pending + balloon, never install.
        NotifierReset();
        balloons.Clear(); installs.Clear(); verifyCalls = 0;
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available(newer1)), () => verifyCalls++);
        SetAutoUpdateStub(false);
        SetAnyPrinting(false);
        var c7 = NewClient();
        FeedStatusBody(c7, $$"""{"bridge_version_latest":"{{newer1}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c7);
        Check("C7 auto-update OFF: pending + balloon", BridgeUpdateNotifier.PendingVersion == newer1 && balloons.Count == 1);
        Check("C7 auto-update OFF: install never fires", installs.Count == 0);
        await BridgeUpdateNotifier.CheckAsync(c7);
        Check("C7 auto-update OFF: still no install on re-check", installs.Count == 0);

        // C8: GitHub verify fails -> nothing pending.
        NotifierReset();
        balloons.Clear(); installs.Clear();
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Failed()));
        SetAutoUpdateStub(true);
        SetAnyPrinting(false);
        var c8 = NewClient();
        FeedStatusBody(c8, $$"""{"bridge_version_latest":"{{newer1}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c8);
        Check("C8 failed verify: nothing pending", BridgeUpdateNotifier.PendingVersion is null && balloons.Count == 0);

        // C9: stale pending clears when the dashboard stops advertising newer.
        // (1806: the first check fires the install too — a
        // print is running but no transfer is active.)
        NotifierReset();
        balloons.Clear(); installs.Clear();
        BridgeUpdateNotifier.OnUpdateAvailable = v => balloons.Add(v);
        BridgeUpdateNotifier.OnInstallReady = v => installs.Add(v);
        SetVerifyStub(() => Task.FromResult(Available(newer1)));
        SetAutoUpdateStub(true);
        SetAnyPrinting(true);
        var c9 = NewClient();
        FeedStatusBody(c9, $$"""{"bridge_version_latest":"{{newer1}}-x","bridge_update_available":true}""");
        await BridgeUpdateNotifier.CheckAsync(c9);
        Check("C9 pending set first", BridgeUpdateNotifier.PendingVersion == newer1);
        Check("C9 install fires while printing (no transfer)", installs.Count == 1);
        FeedStatusBody(c9, """{"bridge_version_latest":"2026.1206.1809-firmware-push","bridge_update_available":false}""");
        await BridgeUpdateNotifier.CheckAsync(c9);
        Check("C9 pending clears when dashboard stops advertising newer", BridgeUpdateNotifier.PendingVersion is null);
        Check("C9 install still once after the clear", installs.Count == 1);

        // C10: no dashboard field at all -> CheckAsync is a no-op (never throws).
        NotifierReset();
        var c10 = NewClient();
        await BridgeUpdateNotifier.CheckAsync(c10);
        Check("C10 no advertised version: no-op", BridgeUpdateNotifier.PendingVersion is null);

        // ---- D. BridgeHealth pending_update_version ----
        Section("D. BridgeHealth serializes pending_update_version");
        var work = Path.Combine(Path.GetTempPath(), "update-notify-harness-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            var snap = new BridgeHealthSnapshot { PendingUpdateVersion = "2026.1206.1809" };
            var path = Path.Combine(work, "bridge-health.json");
            BridgeHealth.Write(snap, path);
            var json = await File.ReadAllTextAsync(path);
            Check("D1 pending version in health JSON", json.Contains("\"pending_update_version\":\"2026.1206.1809\""), json);
            var snap2 = new BridgeHealthSnapshot();
            var path2 = Path.Combine(work, "bridge-health2.json");
            BridgeHealth.Write(snap2, path2);
            var json2 = await File.ReadAllTextAsync(path2);
            Check("D2 null pending version serializes as null", json2.Contains("\"pending_update_version\":null"), json2);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }

        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures: " + string.Join(", ", Failures));
            return 1;
        }
        return 0;
    }
}
