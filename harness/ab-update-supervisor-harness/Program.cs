// A/B update supervisor harness (2026.1212.0758-ab-update-supervisor).
// Chaos shapes: bad signature, changed pinned key, tampered
// hash field, dashboard-down decision inputs, busy pending,
// rollback desired-state, health gate waiting/healthy/failed.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using C3DBridge;

var failures = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
    if (!ok) failures++;
}

using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var pub = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());

UpdateManifest Make(string desired = "2026.1212.0758-ab-update-supervisor",
    string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
{
    var m = new UpdateManifest(1, "stable", desired, sha, 2425290,
        $"/wp-json/c3d-shipping/v1/bridge/update/manifest/download?channel=stable&version={desired}",
        true, 1, 1797078000, "notes", pub, "");
    var sig = ecdsa.SignData(Encoding.UTF8.GetBytes(UpdateSupervisor.Canonical(m)),
        HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    return m with { Signature = Convert.ToBase64String(sig) };
}

var manifest = Make();
var json = JsonSerializer.Serialize(new Dictionary<string, object>
{
    ["manifest_version"] = 1, ["channel"] = "stable",
    ["desired_version"] = manifest.DesiredVersion, ["sha256"] = manifest.Sha256,
    ["size"] = manifest.Size, ["download_path"] = manifest.DownloadPath,
    ["auto_update"] = true, ["supervisor_protocol"] = 1,
    ["published_at"] = manifest.PublishedAt, ["notes"] = "notes",
    ["signing_public_key"] = pub, ["signature"] = manifest.Signature,
});
var parsed = UpdateSupervisor.ParseManifest(json);
Check("manifest parses", parsed is not null && parsed.DesiredVersion == manifest.DesiredVersion);
Check("garbage manifest rejected", UpdateSupervisor.ParseManifest("{nope") is null);
Check("bad sha shape rejected", UpdateSupervisor.ParseManifest(
    json.Replace(manifest.Sha256, "xyz")) is null);

var (ok, _, pin) = UpdateSupervisor.VerifyManifest(manifest, null);
Check("valid signature verifies + TOFU pin", ok && pin == pub);
var (ok2, _, pin2) = UpdateSupervisor.VerifyManifest(manifest, pub);
Check("pinned key verifies, no re-pin", ok2 && pin2 is null);

var tampered = manifest with { Sha256 = new string('b', 64) };
var (okT, reasonT, _) = UpdateSupervisor.VerifyManifest(tampered, pub);
Check("tampered hash fails signature", !okT, reasonT);

using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var otherPub = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
var (okK, reasonK, _) = UpdateSupervisor.VerifyManifest(manifest, otherPub);
Check("changed pinned key refused", !okK, reasonK);

var future = Make() with { SupervisorProtocol = 99 };
var (okF, reasonF, _) = UpdateSupervisor.VerifyManifest(future, pub);
Check("future supervisor protocol refused", !okF, reasonF);

// Decisions: update, rollback (older desired), up-to-date,
// auto-update off, busy pending distinct from wedge.
Check("newer desired installs", UpdateSupervisor.Decide(
    "2026.1212.0758-ab-update-supervisor", "2026.1212.0752-update-check-unwedge",
    true, null).Kind == UpdateDecisionKind.Install);
Check("older desired installs (rollback)", UpdateSupervisor.Decide(
    "2026.1212.0752-update-check-unwedge", "2026.1212.0758-ab-update-supervisor",
    true, null).Kind == UpdateDecisionKind.Install);
Check("same desired up to date", UpdateSupervisor.Decide(
    "2026.1212.0758-ab-update-supervisor", "2026.1212.0758-other-slug",
    true, null).Kind == UpdateDecisionKind.UpToDate);
var busy = UpdateSupervisor.Decide("2026.1212.0758-ab-update-supervisor",
    "2026.1212.0752-update-check-unwedge", true, "X2D is printing");
Check("busy is pending with reason", busy.Kind == UpdateDecisionKind.Pending
    && busy.Reason.Contains("X2D is printing"));
Check("auto-update off is pending", UpdateSupervisor.Decide(
    "2026.1212.0758-ab-update-supervisor", "2026.1212.0752-update-check-unwedge",
    false, null).Kind == UpdateDecisionKind.Pending);
Check("inactive slot flips", UpdateSupervisor.InactiveSlot("app-a") == "app-b"
    && UpdateSupervisor.InactiveSlot("app-b") == "app-a");

// Busy detection from health file.
Check("printing printer does NOT block (autonomous)", UpdateSupervisor.BusyReason(
    """{"printers":[{"name":"X2D","state":"printing"}],"sections":[]}""") is null);
Check("preparing printer is busy inside drain", UpdateSupervisor.BusyReason(
    """{"printers":[{"name":"X2D","state":"preparing"}],"sections":[]}""") == "X2D is preparing");
// 2026.1212.1030-update-preempts-busy: drain bound preempts
// busy slice/send; inside bound busy still waits.
var pendNow = new DateTime(2026,12,12,15,0,0,DateTimeKind.Utc);
string BusyHealth(string since) =>
    $$"""{"pending_update_version":"2026.1212.1030-update-preempts-busy","pending_update_since_utc":"{{since}}","update_preempting":true,"printers":[{"name":"X2D","state":"preparing"}],"sections":[{"name":"poll:slice","running":true},{"name":"dispatch","running":true}]}""";
Check("busy slice+send waits inside drain bound",
    UpdateSupervisor.BusyReason(BusyHealth("2026-12-12T14:58:00Z"), pendNow) is not null);
Check("drain expired preempts busy slice+send (install proceeds, queue resumes after)",
    UpdateSupervisor.BusyReason(BusyHealth("2026-12-12T14:54:00Z"), pendNow) is null);
Check("drain exactly at bound preempts",
    UpdateSupervisor.BusyReason(BusyHealth("2026-12-12T14:55:00Z"), pendNow) is null);
Check("slicing section is busy", UpdateSupervisor.BusyReason(
    """{"printers":[],"sections":[{"name":"poll:slice","running":true}]}""") is not null);
Check("idle is not busy", UpdateSupervisor.BusyReason(
    """{"printers":[{"name":"X2D","state":"idle"}],"sections":[]}""") is null);
Check("missing health is not busy", UpdateSupervisor.BusyReason(null) is null);

// Health gate.
var switched = new DateTime(2026, 12, 12, 13, 0, 0, DateTimeKind.Utc);
string Health(string version, string tick, string heartbeat, string status = "running") =>
    $$"""{"version":"{{version}}","status":"{{status}}","last_tick_utc":"{{tick}}","last_heartbeat_utc":"{{heartbeat}}"}""";
var healthy = UpdateSupervisor.JudgeHealth(
    Health("2026.1212.0758-ab-update-supervisor", "2026-12-12T13:00:30Z", "2026-12-12T13:00:40Z"),
    "2026.1212.0758-ab-update-supervisor", switched, switched.AddSeconds(45),
    TimeSpan.FromMinutes(2));
Check("health gate healthy", healthy.Kind == HealthVerdictKind.Healthy, healthy.Reason);
var waiting = UpdateSupervisor.JudgeHealth(null,
    "2026.1212.0758-ab-update-supervisor", switched, switched.AddSeconds(30),
    TimeSpan.FromMinutes(2));
Check("health gate waiting before deadline", waiting.Kind == HealthVerdictKind.Waiting);
var timedOut = UpdateSupervisor.JudgeHealth(
    Health("2026.1212.0752-update-check-unwedge", "2026-12-12T13:00:30Z", "2026-12-12T13:00:40Z"),
    "2026.1212.0758-ab-update-supervisor", switched, switched.AddMinutes(3),
    TimeSpan.FromMinutes(2));
Check("health gate fails past deadline (rollback)", timedOut.Kind == HealthVerdictKind.Failed,
    timedOut.Reason);
var stopped = UpdateSupervisor.JudgeHealth(
    Health("2026.1212.0758-ab-update-supervisor", "2026-12-12T13:00:30Z",
        "2026-12-12T13:00:40Z", "stopped"),
    "2026.1212.0758-ab-update-supervisor", switched, switched.AddSeconds(45),
    TimeSpan.FromMinutes(2));
Check("stopped new bridge fails gate at once", stopped.Kind == HealthVerdictKind.Failed);


// Canonical version (2026.1212.0830-canonical-version-verify):
// -main label == slug version, same timestamp.
Check("canonical: -main label is same release as slug",
    Updater.IsSameVersion("2026.1212.0758-main", "2026.1212.0758-ab-update-supervisor"));
Check("canonical: different timestamp is not same release",
    !Updater.IsSameVersion("2026.1212.0758-main", "2026.1212.0830-canonical-version-verify"));
Check("canonical: decide up-to-date on -main desired",
    UpdateSupervisor.Decide("2026.1212.0758-main",
        "2026.1212.0758-ab-update-supervisor", true, null).Kind
        == UpdateDecisionKind.UpToDate);
Check("canonical: health gate accepts slug vs -main desired",
    UpdateSupervisor.JudgeHealth(
        Health("2026.1212.0758-ab-update-supervisor", "2026-12-12T13:00:30Z", "2026-12-12T13:00:40Z"),
        "2026.1212.0758-main", switched, switched.AddSeconds(45),
        TimeSpan.FromMinutes(2)).Kind == HealthVerdictKind.Healthy);
var verifyPattern = Updater.CanonicalVersionRegex("2026.1212.0758-main");
Check("canonical: verify regex matches slug report",
    System.Text.RegularExpressions.Regex.IsMatch(
        "C3D Print Bridge 2026.1212.0758-ab-update-supervisor", verifyPattern));
Check("canonical: verify regex matches -main and bare core",
    System.Text.RegularExpressions.Regex.IsMatch("2026.1212.0758-main", verifyPattern)
    && System.Text.RegularExpressions.Regex.IsMatch("2026.1212.0758", verifyPattern));
Check("canonical: verify regex rejects other core + prefix trap",
    !System.Text.RegularExpressions.Regex.IsMatch("2026.1212.0830-canonical-version-verify", verifyPattern)
    && !System.Text.RegularExpressions.Regex.IsMatch("2026.1212.07580-main", verifyPattern));
Check("canonical: core strips slug",
    Updater.VersionCore("2026.1212.0830-canonical-version-verify") == "2026.1212.0830");

// Cross-language: a PHP openssl_sign manifest (dashboard
// code path) must verify in C# when the fixture exists.
if (File.Exists("/tmp/php-manifest.json"))
{
    var phpManifest = UpdateSupervisor.ParseManifest(File.ReadAllText("/tmp/php-manifest.json"));
    Check("PHP-signed manifest parses", phpManifest is not null);
    if (phpManifest is not null)
    {
        var (phpOk, phpReason, _) = UpdateSupervisor.VerifyManifest(phpManifest, null);
        Check("PHP-signed manifest verifies in C#", phpOk, phpReason);
    }
}


// ---- 2026.1212.0938-supervisor-reconcile exact live cases ----
// Live loop: state active=0758, app actually runs 0900
// (self-updated in place), desired=0900. Reconcile must
// correct state and Decide must be UpToDate (no switch).
var live = UpdateSupervisor.Reconcile("app",
    "2026.1212.0758-ab-update-supervisor", "app",
    "2026.1212.0900-orders-priority-shipped-replenish",
    "2026.1212.0900-orders-priority-shipped-replenish", healthFresh: true);
Check("reconcile: stale state corrected to actual 0900",
    live.Changed && live.ActiveVersion == "2026.1212.0900-orders-priority-shipped-replenish", live.Reason);
Check("reconcile: running==desired => UpToDate, no switch",
    UpdateSupervisor.Decide("2026.1212.0900-orders-priority-shipped-replenish",
        live.ActiveVersion, true, null).Kind == UpdateDecisionKind.UpToDate);
Check("reconcile: without reconcile it would wrongly Install (the loop)",
    UpdateSupervisor.Decide("2026.1212.0900-orders-priority-shipped-replenish",
        "2026.1212.0758-ab-update-supervisor", true, null).Kind == UpdateDecisionKind.Install);
// Fresh health outranks exe; stale health does not.
Check("reconcile: fresh health wins over exe",
    UpdateSupervisor.Reconcile("app-a", "2026.1212.0758-ab-update-supervisor",
        "app-a", "2026.1212.0830-canonical-version-verify",
        "2026.1212.0900-orders-priority-shipped-replenish", true)
        .ActiveVersion == "2026.1212.0900-orders-priority-shipped-replenish");
Check("reconcile: stale health ignored, exe wins",
    UpdateSupervisor.Reconcile("app-a", "2026.1212.0758-ab-update-supervisor",
        "app-a", "2026.1212.0830-canonical-version-verify",
        "2026.1212.0900-orders-priority-shipped-replenish", false)
        .ActiveVersion == "2026.1212.0830-canonical-version-verify");
Check("reconcile: matching state unchanged",
    !UpdateSupervisor.Reconcile("app-b", "2026.1212.0900-orders-priority-shipped-replenish",
        "app-b", "2026.1212.0900-orders-priority-shipped-replenish", null, false).Changed);
Check("reconcile: no evidence keeps stored",
    !UpdateSupervisor.Reconcile("app", "2026.1212.0758-ab-update-supervisor",
        null, null, null, false).Changed);
Check("reconcile: slot corrected from process path",
    UpdateSupervisor.Reconcile("app-a", "2026.1212.0900-orders-priority-shipped-replenish",
        "app", "2026.1212.0900-orders-priority-shipped-replenish", null, false)
        is { Changed: true, ActiveSlot: "app" });
// Slot derivation
Check("slot: slots/app-b path", UpdateSupervisor.SlotFromExePath(
    @"D:\C3D-Tools\Bridge", @"D:\C3D-Tools\Bridge\slots\app-b\C3DBridge.exe") == "app-b");
Check("slot: app path", UpdateSupervisor.SlotFromExePath(
    @"D:\C3D-Tools\Bridge", @"D:\C3D-Tools\Bridge\app\C3DBridge.exe") == "app");
Check("slot: supervisor path", UpdateSupervisor.SlotFromExePath(
    @"D:\C3D-Tools\Bridge", @"D:\C3D-Tools\Bridge\supervisor\C3DBridge.exe") == "supervisor");
Check("slot: outside root null", UpdateSupervisor.SlotFromExePath(
    @"D:\C3D-Tools\Bridge", @"C:\elsewhere\C3DBridge.exe") is null);
// Stale update scripts: 9 from Dec 11 still present Dec 12.
var nowUtc = new DateTime(2026, 12, 12, 14, 37, 0, DateTimeKind.Utc);
Check("stale script: Dec 11 powershell update script is stale",
    UpdateSupervisor.IsStaleUpdateScript("powershell",
        @"powershell -File C:\Users\Admin\AppData\Local\Temp\C3DBridge-update.ps1",
        nowUtc.AddDays(-1), nowUtc));
Check("stale script: young update script kept",
    !UpdateSupervisor.IsStaleUpdateScript("powershell.exe",
        @"-File C:\Temp\C3DBridge-update.ps1", nowUtc.AddMinutes(-5), nowUtc));
Check("stale script: other powershell kept",
    !UpdateSupervisor.IsStaleUpdateScript("powershell",
        @"-File D:\C3D-Tools\Bridge\Install-C3DBridge.ps1", nowUtc.AddDays(-1), nowUtc));
Check("stale script: non-powershell kept",
    !UpdateSupervisor.IsStaleUpdateScript("C3DBridge",
        "C3DBridge-update.ps1", nowUtc.AddDays(-1), nowUtc));
// Supervisor self-refresh judge
Check("refresh: pinned older than active => refresh",
    UpdateSupervisor.SupervisorRefreshNeeded(
        "2026.1212.0758-ab-update-supervisor", "2026.1212.0938-supervisor-reconcile"));
Check("refresh: unmarked pinned => refresh",
    UpdateSupervisor.SupervisorRefreshNeeded(null, "2026.1212.0938-supervisor-reconcile"));
Check("refresh: same core => no refresh",
    !UpdateSupervisor.SupervisorRefreshNeeded(
        "2026.1212.0938-main", "2026.1212.0938-supervisor-reconcile"));
// Failure plan: no stage leaves bridge down
foreach (var stage in new[] { "switch", "health-gate", "rollback", "download",
             "slot-build", "manifest", "verify", "config", "pass" })
    Check($"failure plan {stage}: bridge ends running",
        UpdateSupervisor.FailurePlan(stage).Contains("restart")
        || UpdateSupervisor.FailurePlan(stage).Contains("ensure alive"),
        UpdateSupervisor.FailurePlan(stage));


// ---- core-only version validation (Marlena Dec 12 2026) ----
// First 3 number sets, ignore after.
Check("core: same core diff slug equal",
    Updater.CompareVersionCores("2026.1212.0938-supervisor-reconcile",
        "2026.1212.0938-main") == 0
    && Updater.IsSameVersion("2026.1212.0938-a", "2026.1212.0938-b"));
Check("core: 4th numeric set ignored",
    Updater.CompareVersionCores("2026.1212.0938.9-x", "2026.1212.0938.1-y") == 0
    && Updater.VersionCore("2026.1212.0938.9-x") == "2026.1212.0938");
Check("core: older core is older",
    Updater.CompareVersionCores("2026.1212.0900-orders-priority-shipped-replenish",
        "2026.1212.0938-supervisor-reconcile") < 0);
Check("core: newer core is newer",
    Updater.CompareVersionCores("2026.1212.0938-supervisor-reconcile",
        "2026.1212.0900-orders-priority-shipped-replenish") > 0);
Check("core: desired same core diff slug => UpToDate no switch",
    UpdateSupervisor.Decide("2026.1212.0938-main",
        "2026.1212.0938-supervisor-reconcile", true, null).Kind
        == UpdateDecisionKind.UpToDate);
Check("core: desired newer core => Install (update)",
    UpdateSupervisor.Decide("2026.1212.0938-supervisor-reconcile",
        "2026.1212.0900-orders-priority-shipped-replenish", true, null).Kind
        == UpdateDecisionKind.Install);
Check("core: desired explicitly older core => Install (rollback)",
    UpdateSupervisor.Decide("2026.1212.0900-orders-priority-shipped-replenish",
        "2026.1212.0938-supervisor-reconcile", true, null).Kind
        == UpdateDecisionKind.Install);
Check("core: self-update same/older core never downgrades",
    !Updater.IsUpdateAvailable("2026.1212.0938-other-slug")
    && !Updater.IsUpdateAvailable("2026.1212.0900-orders-priority-shipped-replenish"));
Check("core: verify regex accepts 4th set + slug",
    System.Text.RegularExpressions.Regex.IsMatch(
        "C3D Print Bridge 2026.1212.0938.2-supervisor-reconcile",
        Updater.CanonicalVersionRegex("2026.1212.0938-main")));

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
