// Harness for 2026.1212.2045-dev-run-script (bridge half).
// Standalone net8.0 console including the REAL DevRunScript.cs +
// QwenAgentTools.cs + AgentSharedLog.cs with stubs for Config /
// Program / DashboardClient / OllamaClient (same signatures).
// Run: ~/.dotnet/dotnet run --project harness/dev-run-script-harness
using System.Text;
using System.Text.Json;
using C3DBridge;

var passed = 0;
var failed = 0;
void Check(string name, bool condition, string detail = "")
{
    if (condition) { passed++; Console.WriteLine($"PASS {name}"); }
    else { failed++; Console.WriteLine($"FAIL {name} {detail}"); }
}

var auditPath = Path.Combine(Path.GetTempPath(), "dev-run-script-harness",
    "audit-" + Guid.NewGuid().ToString("N")[..8] + ".jsonl");
var now = DateTime.UtcNow;

// ---- developer-mode poll gate (pure) ----
Check("gate: never reported -> no poll",
    !DevRunScriptPoller.DeveloperModeAllowsPoll(null, now, now));
Check("gate: reported false -> no poll",
    !DevRunScriptPoller.DeveloperModeAllowsPoll(false, now, now));
Check("gate: reported true fresh -> poll",
    DevRunScriptPoller.DeveloperModeAllowsPoll(true, now, now));
Check("gate: reported true stale -> no poll",
    !DevRunScriptPoller.DeveloperModeAllowsPoll(true,
        now - DevRunScript.DeveloperModeMaxAge - TimeSpan.FromSeconds(1), now));

// ---- poll metadata parsing ----
var scriptText = "Write-Output 'hello'";
var sha = DevRunScript.Sha256Hex(scriptText);
var envelope = DevRunScript.ParseEnvelope(
    "{\"developer_mode\":true,\"runs\":[" +
    "{\"run_id\":42,\"target_machine_id\":\"machine-1\",\"script_language\":\"powershell\"," +
    "\"status\":\"queued\",\"timeout_seconds\":99999,\"destructive\":true," +
    "\"destructive_reasons\":[\"Remove-Item deletes files or folders\"],\"approved\":true," +
    "\"created_at\":1765584000,\"expires_at\":1765585800," +
    "\"script_sha256\":\"" + sha + "\",\"script_text\":\"MUST NOT BE READ FROM POLL\"}," +
    "{\"run_id\":\"run-7\",\"timeout_seconds\":0}," +
    "{\"target_machine_id\":\"machine-1\"}]}");
Check("poll: developer_mode true read", envelope.DeveloperMode == true);
Check("poll: two runs with ids kept", envelope.Scripts.Count == 2);
Check("poll: numeric run_id echoed raw",
    envelope.Scripts[0].Id == "42" && envelope.Scripts[0].IdRaw.GetRawText() == "42");
Check("poll: script_text NOT read from metadata", envelope.Scripts[0].Script == "");
Check("poll: sha read", envelope.Scripts[0].ExpectedSha256 == sha);
Check("poll: timeout clamped to max",
    envelope.Scripts[0].TimeoutSeconds == DevRunScript.MaxTimeoutSeconds);
Check("poll: timeout 0 -> default",
    envelope.Scripts[1].TimeoutSeconds == DevRunScript.DefaultTimeoutSeconds);
Check("poll: canonical target/language/approved/reasons/times read",
    envelope.Scripts[0].MachineId == "machine-1" &&
    envelope.Scripts[0].ScriptLanguage == "powershell" &&
    envelope.Scripts[0].Approved &&
    envelope.Scripts[0].DestructiveReasons.Count == 1 &&
    envelope.Scripts[0].CreatedAt == 1765584000 &&
    envelope.Scripts[0].ExpiresAt == 1765585800);
Check("poll: missing developer_mode -> null (not true)",
    DevRunScript.ParseEnvelope("{\"runs\":[]}").DeveloperMode is null);
Check("poll: developer_mode false read",
    DevRunScript.ParseEnvelope("{\"developer_mode\":false,\"runs\":[]}").DeveloperMode == false);

// ---- claim parsing ----
var meta = envelope.Scripts[0];
var claimed = DevRunScript.ParseClaim(
    "{\"developer_mode\":true,\"authorization_status\":\"approved\",\"machine_id\":\"machine-1\"," +
    "\"run\":{\"run_id\":42,\"target_machine_id\":\"machine-1\",\"script_language\":\"powershell\"," +
    "\"script_text\":\"" + scriptText + "\",\"script_sha256\":\"" + sha +
    "\",\"timeout_seconds\":60,\"destructive\":true,\"approved\":true,\"status\":\"claimed\"," +
    "\"created_at\":1765584000,\"expires_at\":1765585800,\"claimed_at\":1765584100," +
    "\"claim_token\":\"tok-1\"}}", meta);
Check("claim: script_text + token merged",
    claimed is not null && claimed.Script == scriptText && claimed.ClaimToken == "tok-1");
Check("claim: missing token -> null",
    DevRunScript.ParseClaim("{\"run\":{\"script_text\":\"x\"}}", meta) is null);
Check("claim: missing script_text -> null",
    DevRunScript.ParseClaim("{\"run\":{\"claim_token\":\"t\"}}", meta) is null);
Check("claim: flat (non-canonical) answer -> null",
    DevRunScript.ParseClaim(
        "{\"script_text\":\"" + scriptText + "\",\"claim_token\":\"tok-2\"}", meta) is null);
var claimFlags = DevRunScript.ParseClaim(
    "{\"run\":{\"script_text\":\"Remove-Item x\",\"claim_token\":\"t\",\"destructive\":true,\"approved\":true}}",
    meta with { Destructive = false, Approved = false, ExpectedSha256 = "" });
Check("claim: destructive/approved from claim win",
    claimFlags is { Destructive: true, Approved: true });

// ---- validation / destructive ----
DevScriptJob Job(string script, bool destructive = false, bool approved = false, string expectedSha = "") =>
    new()
    {
        Id = "1", Script = script, Destructive = destructive,
        Approved = approved, ExpectedSha256 = expectedSha, ClaimToken = "t",
    };
Check("validate: benign script runs",
    DevRunScript.Validate(Job("Get-Service | Select-Object Name")) is null);
Check("validate: write-but-not-destructive runs",
    DevRunScript.Validate(Job("Set-Content C:\\temp\\x.txt 'hi'; Copy-Item a b")) is null);
Check("validate: dashboard destructive unapproved refused",
    DevRunScript.Validate(Job("Write-Output hi", destructive: true))?.Error ==
    "destructive_not_approved");
Check("validate: dashboard destructive approved runs",
    DevRunScript.Validate(Job("Write-Output hi", destructive: true, approved: true)) is null);
Check("validate: local destructive unapproved refused",
    DevRunScript.Validate(Job("Remove-Item C:\\temp\\x -Recurse -Force"))?.Error ==
    "destructive_not_approved");
Check("validate: local destructive approved runs",
    DevRunScript.Validate(Job("Remove-Item C:\\temp\\x -Recurse -Force", approved: true)) is null);
Check("validate: shutdown detected",
    DevRunScript.DestructiveReasons("Restart-Computer -Force").Count > 0);
Check("validate: reg delete detected",
    DevRunScript.DestructiveReasons("reg delete HKLM\\Software\\X /f").Count > 0);
Check("validate: iex download detected",
    DevRunScript.DestructiveReasons("iex (New-Object Net.WebClient).DownloadString('http://x')").Count > 0);
Check("validate: empty refused",
    DevRunScript.Validate(Job("   "))?.Error == "empty_script");
Check("validate: sha mismatch refused",
    DevRunScript.Validate(Job(scriptText, expectedSha: new string('0', 64)))?.Error ==
    "script_sha_mismatch");
Check("validate: sha match runs",
    DevRunScript.Validate(Job(scriptText, expectedSha: sha)) is null);
Check("validate: oversize refused",
    DevRunScript.Validate(Job(new string('a', DevRunScript.MaxScriptBytes + 1)))?.Error ==
    "script_too_large");

// ---- output cap + decode ----
var (capped, wasCapped) = DevRunScript.CapOutput(new string('x', 100000));
Check("cap: long output capped with marker",
    wasCapped && capped.Length < 40000 && capped.Contains("output truncated"));
var (uncapped, notCapped) = DevRunScript.CapOutput("short");
Check("cap: short output untouched", !notCapped && uncapped == "short");
Check("decode: utf16le bom",
    DevRunScript.DecodeOutputBytes(
        Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("hi")).ToArray()) == "hi");
Check("decode: utf16le no bom (nul density)",
    DevRunScript.DecodeOutputBytes(Encoding.Unicode.GetBytes("hello world")) == "hello world");
Check("decode: utf8",
    DevRunScript.DecodeOutputBytes(Encoding.UTF8.GetBytes("hello")) == "hello");

// ---- wrapper / task builders ----
var wrapper = DevRunScript.BuildWrapperScript();
Check("wrapper: verifies administrator token",
    wrapper.Contains("WindowsBuiltInRole]::Administrator"));
Check("wrapper: aborts 126 when not admin", wrapper.Contains("exit 126"));
Check("wrapper: runs user-payload with redirected streams",
    wrapper.Contains("user-payload.ps1") &&
    wrapper.Contains("RedirectStandardOutput") &&
    wrapper.Contains("RedirectStandardError"));
Check("wrapper: writes exit + done markers",
    wrapper.Contains("exit.txt") && wrapper.Contains("done.txt"));
var register = DevRunScript.BuildRegisterTaskScript(
    "C3D Dev Run Script 42-abc", @"C:\C3D Bridge\temp\wrapper.ps1", @"PC\Admin", 600);
Check("register: Highest run level + Interactive logon",
    register.Contains("-RunLevel Highest") && register.Contains("-LogonType Interactive"));
Check("register: principal is the bridge user", register.Contains(@"'PC\Admin'"));
Check("register: starts the task", register.Contains("Start-ScheduledTask"));
Check("register: quote escaping",
    DevRunScript.BuildRegisterTaskScript("t", @"C:\a'b\wrapper.ps1", "u", 60).Contains("a''b"));
Check("encode: roundtrip",
    Encoding.Unicode.GetString(Convert.FromBase64String(
        DevRunScript.EncodePowerShell(register))) == register);
Check("task name: sanitized + hashed",
    DevRunScript.TaskNameFor("a/b c:d").StartsWith("C3D Dev Run Script a-b-c-d-"));

// ---- result payload exact shape ----
var doneResult = new DevScriptResult
{
    Status = "done", ExitCode = 0, Stdout = "hello", Stderr = "",
    ExecutionRoute = "scheduled_task", ExecutingUser = @"PC\Admin",
    DurationMs = 123, StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
    FinishedAt = DateTimeOffset.UtcNow,
};
var report = DevScriptReport.FromResult("machine-1", claimed!, doneResult);
var payload = report.ToPayload();
Check("result: exact wire keys",
    string.Join(",", payload.Keys.OrderBy(k => k)) ==
    "claim_token,duration_ms,error_message,exit_code,finished_at,machine_id,run_id,started_at,status,stderr,stdout");
Check("result: machine/run/token carried",
    report.MachineId == "machine-1" && report.ClaimToken == "tok-1" &&
    report.RunId.GetRawText() == "42");
Check("result: clean done has empty error_message", report.ErrorMessage == "");
Check("result: internal done maps to wire completed", report.Status == "completed");
Check("result: timestamps parse",
    DateTimeOffset.TryParse(report.StartedAt, out _) &&
    DateTimeOffset.TryParse(report.FinishedAt, out _));
var timeoutReport = DevScriptReport.FromResult("machine-1", claimed!, doneResult with
{
    Status = "failed", ExitCode = null, Error = "timeout", TimedOut = true,
    Detail = "did not finish", OutputTruncated = true,
});
Check("result: timeout named in error_message",
    timeoutReport.ErrorMessage.Contains("timeout") &&
    timeoutReport.ErrorMessage.Contains("output_truncated") &&
    timeoutReport.ErrorMessage.Contains("route=scheduled_task"));
Check("result: timeout maps to wire timed_out", timeoutReport.Status == "timed_out");
Check("result: refused maps to wire refused",
    DevScriptReport.FromResult("machine-1", claimed!,
        doneResult with { Status = "refused", ExitCode = null }).Status == "refused");
Check("result: failed maps to wire failed",
    DevScriptReport.FromResult("machine-1", claimed!,
        doneResult with { Status = "failed", ExitCode = 1 }).Status == "failed");

// ---- runner on non-Windows refuses plainly ----
if (!OperatingSystem.IsWindows())
{
    var r = await DevScriptRunner.RunAsync(claimed!, CancellationToken.None);
    Check("runner: non-Windows fails without running",
        r.Status == "failed" && r.Error == "not_windows" && r.StartedAt != default);
}

// ---- poller end-to-end with fake runner ----
async Task WaitIdle(DevRunScriptPoller p)
{
    for (var i = 0; i < 200 && p.IsRunning; i++) await Task.Delay(10);
}

string PollBodyFor(string runIdJson, bool dev = true) =>
    "{\"developer_mode\":" + (dev ? "true" : "false") + ",\"runs\":[{\"run_id\":" + runIdJson +
    ",\"target_machine_id\":\"machine-1\",\"script_language\":\"powershell\",\"status\":\"queued\",\"timeout_seconds\":60}]}";
string ClaimBodyFor(string script, string token = "tok-9") =>
    JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["developer_mode"] = true,
        ["authorization_status"] = "approved",
        ["machine_id"] = "machine-1",
        ["run"] = new Dictionary<string, object?>
        {
            ["script_text"] = script,
            ["script_sha256"] = DevRunScript.Sha256Hex(script),
            ["claim_token"] = token,
            ["script_language"] = "powershell",
            ["target_machine_id"] = "machine-1",
            ["status"] = "claimed",
        },
    });

// Gate: dev mode never reported -> no poll at all.
{
    var dash = new DashboardClient { PollBody = PollBodyFor("1") };
    var poller = new DevRunScriptPoller(dash, auditPath: auditPath, pollInterval: TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    Check("poller: no dev report -> never polls", dash.PollCount == 0 && dash.ClaimCount == 0);
}
// Gate: dev mode reported false -> no poll.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("1"),
        DeveloperModeReported = false, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var poller = new DevRunScriptPoller(dash, auditPath: auditPath, pollInterval: TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    Check("poller: dev false -> never polls", dash.PollCount == 0);
}
// Gate: dev true but envelope says false -> poll, no claim.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("1", dev: false),
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var poller = new DevRunScriptPoller(dash, auditPath: auditPath, pollInterval: TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    Check("poller: envelope dev false -> no claim",
        dash.PollCount == 1 && dash.ClaimCount == 0 && dash.Results.Count == 0);
}
// Happy path: poll metadata -> claim -> run -> result.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("42"),
        ClaimBody = ClaimBodyFor(scriptText),
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var runs = 0;
    var poller = new DevRunScriptPoller(dash, async (job, ct) =>
    {
        runs++;
        await Task.Delay(10, ct);
        return doneResult;
    }, auditPath, TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    Check("poller: happy path claims, runs once, reports completed",
        dash.ClaimCount == 1 && runs == 1 && dash.Results.Count == 1 &&
        dash.Results[0].Status == "completed" && dash.Results[0].ClaimToken == "tok-9" &&
        dash.Results[0].Stdout == "hello");
    // Re-served after terminal report landed: no re-claim, no re-run, no duplicate result.
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    Check("poller: re-serve after done does nothing",
        dash.ClaimCount == 1 && runs == 1 && dash.Results.Count == 1);
}
// Result POST lost: re-serve re-sends cached result, never re-runs.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("43"),
        ClaimBody = ClaimBodyFor(scriptText),
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
        ResultSucceeds = false,
    };
    var runs = 0;
    var poller = new DevRunScriptPoller(dash, (job, ct) =>
    {
        runs++;
        return Task.FromResult(doneResult);
    }, auditPath, TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    dash.ResultSucceeds = true;
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    Check("poller: lost result re-sent from cache, script not re-run",
        runs == 1 && dash.ClaimCount == 1 && dash.Results.Count == 2 &&
        dash.Results[1].ClaimToken == "tok-9");
}
// Destructive unapproved: claimed, refused, runner never called.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("44"),
        ClaimBody = ClaimBodyFor("Remove-Item C:\\x -Recurse -Force"),
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var runs = 0;
    var poller = new DevRunScriptPoller(dash, (job, ct) =>
    {
        runs++;
        return Task.FromResult(doneResult);
    }, auditPath, TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    Check("poller: destructive unapproved refused, not run",
        runs == 0 && dash.Results.Count == 1 && dash.Results[0].Status == "refused" &&
        dash.Results[0].ErrorMessage.Contains("destructive_not_approved"));
}
// Claim failure: nothing runs, no result.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("45"),
        ClaimProblem = "dev-run-script claim answered 409",
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var runs = 0;
    var poller = new DevRunScriptPoller(dash, (job, ct) =>
    {
        runs++;
        return Task.FromResult(doneResult);
    }, auditPath, TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    await WaitIdle(poller);
    Check("poller: claim failure runs nothing",
        runs == 0 && dash.Results.Count == 0);
}
// Single-flight: second poll while running claims nothing new.
{
    var dash = new DashboardClient
    {
        PollBody = PollBodyFor("46"),
        ClaimBody = ClaimBodyFor(scriptText),
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var gate = new TaskCompletionSource();
    var poller = new DevRunScriptPoller(dash, async (job, ct) =>
    {
        await gate.Task;
        return doneResult;
    }, auditPath, TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    await Task.Delay(50);
    await poller.PollAsync(CancellationToken.None);
    Check("poller: single-flight while running",
        poller.IsRunning && dash.ClaimCount == 1 && dash.PollCount == 1);
    gate.SetResult();
    await WaitIdle(poller);
    Check("poller: single-flight completes once", dash.Results.Count == 1);
}
// Other machine's run is never claimed.
{
    var dash = new DashboardClient
    {
        PollBody = "{\"developer_mode\":true,\"runs\":[{\"run_id\":47,\"status\":\"queued\"," +
                   "\"target_machine_id\":\"other-machine\"}]}",
        DeveloperModeReported = true, DeveloperModeReportedUtc = DateTime.UtcNow,
    };
    var poller = new DevRunScriptPoller(dash, auditPath: auditPath, pollInterval: TimeSpan.Zero);
    await poller.PollAsync(CancellationToken.None);
    Check("poller: other machine's run not claimed", dash.ClaimCount == 0);
}

// ---- audit ----
Check("audit: jsonl written", File.Exists(auditPath) &&
    File.ReadAllLines(auditPath).Length >= 5);
var auditText = File.ReadAllText(auditPath);
Check("audit: carries hash, never script text",
    auditText.Contains(sha) && !auditText.Contains("Write-Output"));
Check("audit: refused event recorded", auditText.Contains("\"refused\""));

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
