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
Check("printing printer is busy", UpdateSupervisor.BusyReason(
    """{"printers":[{"name":"X2D","state":"printing"}],"sections":[]}""") == "X2D is printing");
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

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
