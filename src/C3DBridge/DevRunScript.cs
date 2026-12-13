// C3D Print Bridge — developer-mode Run Script (2026.1212.2045-dev-run-script,
// CONTRACT.md §Z.6).
//
// The dashboard queues a PowerShell script for this PC; this poller
// runs it and reports stdout / stderr / exit code back. It rides the
// existing dashboard<->bridge channel (bridge polls, dashboard never
// calls the PC), same pattern as §Z ai-chat and the agent handoff.
//
// DEVELOPER MODE GATE (the whole point): the bridge does not even
// POLL GET bridge/dev-run-script/poll unless the dashboard has REPORTED
// developer_mode = true on a recent heartbeat/status response (or
// the agent-commands envelope) — see DashboardClient.NoteDeveloperMode.
// No report, a false report, or a report older than
// DeveloperModeMaxAge means no poll, no claim, no run. The
// poll envelope re-states developer_mode and the poller
// re-checks it before claiming, so turning developer mode off
// between heartbeat and poll still stops the run. A queued script
// left behind by a developer-mode-off period stays queued on the
// dashboard; it is never claimed by a bridge that may not run it.
//
// EXECUTION: one script at a time (single-flight, background task —
// the tick never waits on a script). The payload runs through a
// ONE-TIME scheduled task ("C3D Dev Run Script <id>") whose
// principal is the bridge's own user at RunLevel Highest, so on
// 3d1PC it runs as Admin, elevated. The generated wrapper verifies
// the elevated administrator token before anything else and aborts
// with exit 126 when it is missing — a script NEVER runs
// non-elevated. If the scheduled task cannot be registered/started
// and the bridge process itself already runs elevated as an
// administrator (the normal 3d1PC shape), the wrapper runs as a
// direct child instead and the report says
// execution_route = "direct_child_fallback"; the wrapper's admin
// check still applies, so the invariant is identical. If neither
// route can prove elevation, the script is not run at all.
// The one-time task is deleted and the run folder (payload +
// captured output) is removed after every run, success or failure.
//
// TIMEOUT / OUTPUT: timeout_seconds from the dashboard (its
// whitelist is 10/30/60/120/300/600, default 60), clamped
// 10..600 (default 60) bridge-side as well. On timeout the whole process tree is
// killed (schtasks /End + taskkill /T /F on wrapper and payload
// PIDs, or Kill(entireProcessTree) on the direct route). Captured
// output files are size-watched while running (16 MB total cap —
// a spewing script is killed, never allowed to fill the disk) and
// each stream is reported capped at MaxOutputChars (head + tail)
// with output_truncated set honestly. Reported output is redacted
// with the same secret patterns as the Qwen tools; the bridge log
// and the audit file never carry script or output text.
//
// DESTRUCTIVE: a script the dashboard flags destructive, or that
// this bridge's own detector flags (Remove-Item, format, shutdown,
// reg delete, diskpart, ... — see DestructivePatterns), runs ONLY
// when the dashboard served approved = true for it. Otherwise it
// is claimed, refused with error = "destructive_not_approved",
// audited, and never executed. The local detector is defense in
// depth: a dashboard flag that is missing or wrong cannot turn a
// destructive script into an unapproved run.
//
// AUDIT: every claim / refusal / start / finish appends one JSON
// line to AppDir/dev-run-script-audit.jsonl — script id, target,
// SHA-256 of the exact script text, destructive + reasons,
// approved, route, executing user, exit code, timed_out, output
// sizes. No script body, no output body: the hash proves what ran
// without the audit file becoming a secret store.
//
// CLAIM + DEDUPE: the poll returns METADATA only (run_id,
// target_machine_id, script_language, script_sha256,
// timeout_seconds, destructive, destructive_reasons, approved,
// status, created_at, expires_at — dashboard-owned names,
// contract §Z.6). The script text itself arrives only from POST
// bridge/dev-run-script/claim {machine_id, run_id}, which answers
// {developer_mode, authorization_status, machine_id, run:{...,
// script_text, claim_token}}; the bridge verifies
// sha256(script_text) against the served hash before running and
// refuses on mismatch. Claim first, run second — a failed claim
// means another bridge may own it, so this one must not run it.
// The terminal POST bridge/dev-run-script/result carries
// {machine_id, run_id, claim_token, status, exit_code, stdout,
// stderr, started_at, finished_at, duration_ms, error_message}
// exactly, with wire status completed/failed/timed_out/refused
// (internal done maps to completed, a timeout kill to
// timed_out). A finished script is remembered for the run; if
// the dashboard re-serves it (terminal report lost), the cached
// terminal report is re-sent and the script is NEVER re-run;
// the dashboard also dedupes a duplicate terminal result by
// run_id + claim_token.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>One queued developer run. Poll metadata fills
/// everything except Script/ClaimToken; the claim response fills
/// those. Id is the run_id; IdRaw echoes it in the shape the
/// dashboard served it (number or string), like AgentCommand.</summary>
public sealed record DevScriptJob
{
    public string Id { get; init; } = "";
    public JsonElement IdRaw { get; init; }
    public string Script { get; init; } = "";
    public string ScriptLanguage { get; init; } = "";
    public string Status { get; init; } = "";
    /// <summary>Dashboard target_machine_id: the bridge this run
    /// is queued for. The poller never claims another bridge's
    /// run even if served one.</summary>
    public string MachineId { get; init; } = "";
    public int TimeoutSeconds { get; init; }
    public bool Destructive { get; init; }
    /// <summary>Dashboard destructive_reasons, verbatim (audit).</summary>
    public List<string> DestructiveReasons { get; init; } = new();
    public bool Approved { get; init; }
    /// <summary>Dashboard created_at / expires_at (Unix seconds).</summary>
    public long CreatedAt { get; init; }
    public long ExpiresAt { get; init; }
    /// <summary>Hash served with the poll metadata / claim
    /// (script_sha256). Verified against the claimed script_text
    /// before anything runs; empty = dashboard served none.</summary>
    public string ExpectedSha256 { get; init; } = "";
    /// <summary>Token from the claim response; echoed on the
    /// result POST so only the claiming bridge can report.</summary>
    public string ClaimToken { get; init; } = "";
}

/// <summary>GET bridge/dev-run-script/poll envelope. DeveloperMode is null
/// when the dashboard did not serve the field — null is NOT true,
/// so an envelope without the field never authorizes a run.</summary>
public sealed record DevScriptsResult
{
    public bool? DeveloperMode { get; init; }
    public List<DevScriptJob> Scripts { get; init; } = new();
}

/// <summary>Terminal outcome of one script, reported to POST
/// bridge/dev-run-script/result. INTERNAL status is one of
/// done / failed / refused (a timeout is failed + TimedOut);
/// DevScriptReport maps it to the wire values
/// completed / failed / timed_out / refused.</summary>
public sealed record DevScriptResult
{
    public string Status { get; init; } = "failed";
    public int? ExitCode { get; init; }
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public bool TimedOut { get; init; }
    public bool OutputTruncated { get; init; }
    public string Error { get; init; } = "";
    public string Detail { get; init; } = "";
    public string ExecutionRoute { get; init; } = "";
    public string ExecutingUser { get; init; } = "";
    public long DurationMs { get; init; }
    public long StdoutBytes { get; init; }
    public long StderrBytes { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }
}

/// <summary>One POST bridge/dev-run-script/result body — exactly
/// {machine_id, run_id, claim_token, status, exit_code, stdout,
/// stderr, started_at, finished_at, duration_ms, error_message}
/// (CONTRACT.md §Z.6). Route/user/truncation detail rides in
/// error_message on failure and in the local audit always; the
/// wire shape stays exactly what the dashboard defined.</summary>
public sealed record DevScriptReport
{
    public string MachineId { get; init; } = "";
    public JsonElement RunId { get; init; }
    public string ClaimToken { get; init; } = "";
    public string Status { get; init; } = "";
    public int? ExitCode { get; init; }
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public string StartedAt { get; init; } = "";
    public string FinishedAt { get; init; } = "";
    public long DurationMs { get; init; }
    public string ErrorMessage { get; init; } = "";

    public Dictionary<string, object?> ToPayload() => new()
    {
        ["machine_id"] = MachineId,
        ["run_id"] = RunId,
        ["claim_token"] = ClaimToken,
        ["status"] = Status,
        ["exit_code"] = ExitCode,
        ["stdout"] = Stdout,
        ["stderr"] = Stderr,
        ["started_at"] = StartedAt,
        ["finished_at"] = FinishedAt,
        ["duration_ms"] = DurationMs,
        ["error_message"] = ErrorMessage,
    };

    /// <summary>Build the terminal report for a finished/refused
    /// run. error_message carries "error: detail" plus route/user
    /// when known, so a timeout/refusal/not-admin outcome is
    /// plain on the dashboard without extra wire fields. A clean
    /// done carries an empty error_message unless the fallback
    /// route was used, in which case the note says so.</summary>
    public static DevScriptReport FromResult(
        string machineId, DevScriptJob job, DevScriptResult result)
    {
        var parts = new List<string>();
        if (result.Error.Length > 0) parts.Add(result.Error);
        if (result.Detail.Length > 0) parts.Add(result.Detail);
        if (result.TimedOut && result.Error != "timeout") parts.Add("timed_out");
        if (result.OutputTruncated) parts.Add("output_truncated");
        if (result.ExecutionRoute.Length > 0)
            parts.Add("route=" + result.ExecutionRoute +
                      (result.ExecutingUser.Length > 0 ? " user=" + result.ExecutingUser : ""));
        var started = result.StartedAt == default ? DateTimeOffset.UtcNow : result.StartedAt;
        var finished = result.FinishedAt == default ? DateTimeOffset.UtcNow : result.FinishedAt;
        // Wire status (dashboard-owned, contract §Z.6):
        // done -> completed, timeout-failed -> timed_out,
        // refused/failed verbatim. Never send internal "done".
        var wireStatus = result.Status switch
        {
            "done" => "completed",
            "failed" when result.TimedOut => "timed_out",
            "refused" => "refused",
            _ => "failed",
        };
        return new DevScriptReport
        {
            MachineId = machineId,
            RunId = job.IdRaw,
            ClaimToken = job.ClaimToken,
            Status = wireStatus,
            ExitCode = result.ExitCode,
            Stdout = result.Stdout,
            Stderr = result.Stderr,
            StartedAt = started.ToString("o"),
            FinishedAt = finished.ToString("o"),
            DurationMs = result.DurationMs,
            ErrorMessage = result.Status == "done" && result.ExecutionRoute == "scheduled_task"
                ? ""
                : string.Join(" — ", parts),
        };
    }
}

public static class DevRunScript
{
    public const int DefaultTimeoutSeconds = 60;
    public const int MinTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 600;
    public const int MaxScriptBytes = 256 * 1024;
    public const int MaxOutputChars = 32768;
    public const long MaxOutputFileBytes = 16L * 1024 * 1024;
    /// <summary>A developer_mode = true report older than this no
    /// longer authorizes even polling: heartbeats land far more
    /// often, so a stale true means the dashboard stopped saying
    /// it (or stopped answering) and the safe side is silence.</summary>
    public static readonly TimeSpan DeveloperModeMaxAge = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    public static string AuditPath => Path.Combine(Config.AppDir, "dev-run-script-audit.jsonl");

    // -----------------------------------------------------------
    // Parsing (pure)
    // -----------------------------------------------------------

    private static string Str(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(name, out var el) &&
                el.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(el.GetString()))
                return el.GetString()!.Trim();
        return "";
    }

    private static string RawStr(JsonElement obj, params string[] names)
    {
        // Script text is NOT trimmed: the audit hash must cover the
        // exact text the dashboard served.
        foreach (var name in names)
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(name, out var el) &&
                el.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(el.GetString()))
                return el.GetString()!;
        return "";
    }

    private static bool Bool(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(name, out var el) &&
                el.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return el.GetBoolean();
        return false;
    }

    public static int ClampTimeout(int seconds) =>
        seconds <= 0 ? DefaultTimeoutSeconds
        : Math.Clamp(seconds, MinTimeoutSeconds, MaxTimeoutSeconds);

    private static long Long(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(name, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt64(out var v))
            return v;
        return 0;
    }

    private static List<string> StrList(JsonElement obj, string name)
    {
        var out_ = new List<string>();
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(name, out var el) &&
            el.ValueKind == JsonValueKind.Array)
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(item.GetString()))
                    out_.Add(item.GetString()!.Trim());
        return out_;
    }

    /// <summary>Parse the poll envelope: METADATA only.
    /// Canonical (CONTRACT §Z.6, dashboard-owned names):
    /// {developer_mode, authorization_status, machine_id,
    /// runs:[{run_id, target_machine_id, script_language,
    /// script_sha256, timeout_seconds, destructive,
    /// destructive_reasons, approved, status, created_at,
    /// expires_at}]}. The script text is deliberately NOT read
    /// here even if served — it arrives only from the claim,
    /// bound to the claim_token. Exact names only, no aliases:
    /// a naming slip must fail the contract check, not degrade
    /// silently. Runs without a run_id are dropped (never
    /// claimable). approved must be literally true.</summary>
    public static DevScriptsResult ParseEnvelope(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        bool? developerMode = null;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("developer_mode", out var devEl) &&
            devEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            developerMode = devEl.GetBoolean();

        var scripts = new List<DevScriptJob>();
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("runs", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                JsonElement idRaw = default;
                var id = "";
                if (el.TryGetProperty("run_id", out var idEl) &&
                    idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                {
                    idRaw = idEl.Clone();
                    id = idEl.ValueKind == JsonValueKind.String
                        ? (idEl.GetString() ?? "").Trim()
                        : idEl.GetRawText();
                }
                if (string.IsNullOrWhiteSpace(id)) continue;
                var timeout = 0;
                if (el.TryGetProperty("timeout_seconds", out var tEl) &&
                    tEl.ValueKind == JsonValueKind.Number)
                    tEl.TryGetInt32(out timeout);
                scripts.Add(new DevScriptJob
                {
                    Id = id,
                    IdRaw = idRaw,
                    ScriptLanguage = Str(el, "script_language"),
                    Status = Str(el, "status"),
                    MachineId = Str(el, "target_machine_id"),
                    TimeoutSeconds = ClampTimeout(timeout),
                    Destructive = Bool(el, "destructive"),
                    DestructiveReasons = StrList(el, "destructive_reasons"),
                    Approved = Bool(el, "approved"),
                    CreatedAt = Long(el, "created_at"),
                    ExpiresAt = Long(el, "expires_at"),
                    ExpectedSha256 = Str(el, "script_sha256").ToLowerInvariant(),
                });
            }
        }
        return new DevScriptsResult { DeveloperMode = developerMode, Scripts = scripts };
    }

    /// <summary>Merge a claim response into the poll metadata.
    /// Canonical claim answer (CONTRACT §Z.6):
    /// {developer_mode, authorization_status, machine_id,
    /// run:{run_id, target_machine_id, script_language,
    /// script_text, script_sha256, timeout_seconds, destructive,
    /// destructive_reasons, approved, status, created_at,
    /// expires_at, claimed_at, claim_token}}. Returns null when
    /// the answer carries no run.script_text or no
    /// run.claim_token — an unclaimable answer is never run.
    /// Claim-side destructive/approved/timeout win over metadata
    /// when served; approval can only be granted by an explicit
    /// true on either, never assumed.</summary>
    public static DevScriptJob? ParseClaim(string body, DevScriptJob metadata)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("run", out var el) ||
            el.ValueKind != JsonValueKind.Object)
            return null;
        var script = RawStr(el, "script_text");
        var token = Str(el, "claim_token");
        if (script.Length == 0 || token.Length == 0) return null;
        var timeout = 0;
        if (el.TryGetProperty("timeout_seconds", out var tEl) &&
            tEl.ValueKind == JsonValueKind.Number)
            tEl.TryGetInt32(out timeout);
        var sha = Str(el, "script_sha256").ToLowerInvariant();
        var reasons = StrList(el, "destructive_reasons");
        return metadata with
        {
            Script = script,
            ClaimToken = token,
            ScriptLanguage = Str(el, "script_language") is { Length: > 0 } lang
                ? lang : metadata.ScriptLanguage,
            Status = Str(el, "status") is { Length: > 0 } st ? st : metadata.Status,
            MachineId = Str(el, "target_machine_id") is { Length: > 0 } mid
                ? mid : metadata.MachineId,
            TimeoutSeconds = timeout > 0 ? ClampTimeout(timeout) : metadata.TimeoutSeconds,
            Destructive = metadata.Destructive || Bool(el, "destructive"),
            DestructiveReasons = reasons.Count > 0 ? reasons : metadata.DestructiveReasons,
            Approved = metadata.Approved || Bool(el, "approved"),
            CreatedAt = Long(el, "created_at") is var created && created > 0
                ? created : metadata.CreatedAt,
            ExpiresAt = Long(el, "expires_at") is var expires && expires > 0
                ? expires : metadata.ExpiresAt,
            ExpectedSha256 = sha.Length > 0 ? sha : metadata.ExpectedSha256,
        };
    }

    // -----------------------------------------------------------
    // Destructive detection (pure, defense in depth)
    // -----------------------------------------------------------

    // Each pattern names itself in the refusal/audit reason. The
    // list mirrors the destructive half of QwenAgentTools'
    // classifier plus the script-specific verbs; write-but-not-
    // destructive (Set-Content, Copy-Item, installs) is NOT here —
    // developer mode exists to run those.
    private static readonly (Regex Pattern, string Reason)[] DestructivePatterns =
    {
        (new Regex(@"\bremove-item\b|\brmdir\b|\brd\s+/s\b|(^|[\s;|&])(rm|del|erase)(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "deletes files or folders"),
        (new Regex(@"\bclear-content\b|\bclear-disk\b|\binitialize-disk\b|\bformat-volume\b|(^|[\s;|&])format\s+[a-z]:", RegexOptions.IgnoreCase | RegexOptions.Compiled), "clears or formats storage"),
        (new Regex(@"\bstop-computer\b|\brestart-computer\b|(^|[\s;|&])shutdown(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "shuts down or restarts the PC"),
        (new Regex(@"\bstop-process\b|\btaskkill\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "kills processes"),
        (new Regex(@"\breg\s+(delete|add)\b|\bremove-itemproperty\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "modifies the registry"),
        (new Regex(@"\bdiskpart\b|\bbcdedit\b|\bvssadmin\s+delete\b|\bwbadmin\s+delete\b|\bcipher\s+/w", RegexOptions.IgnoreCase | RegexOptions.Compiled), "disk/boot/backup destruction tool"),
        (new Regex(@"\bnet\s+user\b|\bnew-localuser\b|\bremove-localuser\b|\badd-localgroupmember\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "changes local user accounts"),
        (new Regex(@"\binvoke-expression\b|(^|[\s;|&])iex(\s|$)|downloadstring|downloadfile", RegexOptions.IgnoreCase | RegexOptions.Compiled), "executes downloaded or dynamic code"),
        (new Regex(@"\bset-executionpolicy\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "changes the PowerShell execution policy"),
        (new Regex(@"\buninstall-package\b|\bwinget\s+uninstall\b|\bchoco\s+uninstall\b|\bmsiexec\s+/x\b|\bsc\.exe\s+delete\b|\bremove-service\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "uninstalls software or services"),
        (new Regex(@"\bdisable-(localuser|netadapter|scheduledtask|service)\b|\bstop-service\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "disables or stops services/tasks/adapters"),
        (new Regex(@"\bremove-(scheduledtask|printer|netfirewallrule|smbshare)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "removes tasks, printers, firewall rules or shares"),
    };

    /// <summary>Local destructive verdict with named reasons.
    /// Empty reasons = not destructive by local detection (the
    /// dashboard's own destructive flag is checked separately and
    /// either one requires approval).</summary>
    public static List<string> DestructiveReasons(string script)
    {
        var reasons = new List<string>();
        if (string.IsNullOrWhiteSpace(script)) return reasons;
        foreach (var (pattern, reason) in DestructivePatterns)
            if (pattern.IsMatch(script) && !reasons.Contains(reason))
                reasons.Add(reason);
        return reasons;
    }

    /// <summary>Pre-run validation. Returns (error, detail) to
    /// refuse with, or null when the script may run. Pure.</summary>
    public static (string Error, string Detail)? Validate(DevScriptJob job)
    {
        if (job.ScriptLanguage.Length > 0 &&
            !job.ScriptLanguage.Equals("powershell", StringComparison.OrdinalIgnoreCase))
            return ("unsupported_script_language",
                "The dashboard served script_language '" + job.ScriptLanguage +
                "'; only powershell runs here, nothing was run.");
        if (string.IsNullOrWhiteSpace(job.Script))
            return ("empty_script", "The dashboard served a queued script with no script text; nothing was run.");
        if (job.ExpectedSha256.Length > 0 &&
            !string.Equals(Sha256Hex(job.Script), job.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            return ("script_sha_mismatch",
                "sha256(script_text) does not match the script_sha256 the dashboard served; nothing was run.");
        var bytes = Encoding.UTF8.GetByteCount(job.Script);
        if (bytes > MaxScriptBytes)
            return ("script_too_large",
                $"Script is {bytes} bytes, over the {MaxScriptBytes}-byte cap; nothing was run.");
        var reasons = DestructiveReasons(job.Script);
        var destructive = job.Destructive || reasons.Count > 0;
        if (destructive && !job.Approved)
        {
            var why = reasons.Count > 0
                ? string.Join("; ", reasons)
                : "flagged destructive by the dashboard";
            return ("destructive_not_approved",
                $"Destructive script ({why}) requires the dashboard approval flag (approved = true); it was not approved, so nothing was run.");
        }
        return null;
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")))
            .ToLowerInvariant();

    /// <summary>Cap one output stream for the report: head + tail
    /// so both the start and the failure at the end survive, with
    /// an explicit truncation marker. Pure.</summary>
    public static (string Text, bool Truncated) CapOutput(string text, int maxChars = MaxOutputChars)
    {
        text ??= "";
        if (text.Length <= maxChars) return (text, false);
        var head = maxChars * 3 / 4;
        var tail = maxChars - head;
        return (text[..head] +
                $"\n[output truncated: {text.Length} chars total, showing first {head} and last {tail}]\n" +
                text[^tail..], true);
    }

    /// <summary>Decode captured output bytes. Windows PowerShell
    /// 5.1 redirected output can arrive as UTF-16LE (with or
    /// without BOM) or UTF-8; detect by BOM, else by NUL density,
    /// else UTF-8. Pure.</summary>
    public static string DecodeOutputBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var sample = Math.Min(bytes.Length, 512);
        var nuls = 0;
        for (var i = 1; i < sample; i += 2)
            if (bytes[i] == 0) nuls++;
        if (sample >= 8 && nuls > sample / 4)
            return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Read at most head+tail of a captured output file
    /// (the file itself is size-watched during the run, but the
    /// read never trusts that). Returns decoded text, total file
    /// bytes, and whether bytes were skipped.</summary>
    internal static (string Text, long TotalBytes, bool Skipped) ReadOutputFileCapped(string path)
    {
        try
        {
            if (!File.Exists(path)) return ("", 0, false);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var total = fs.Length;
            const int capBytes = 256 * 1024;
            if (total <= capBytes)
            {
                var buf = new byte[total];
                var read = 0;
                while (read < buf.Length)
                {
                    var n = fs.Read(buf, read, buf.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                return (DecodeOutputBytes(buf[..read]), total, false);
            }
            var headBuf = new byte[capBytes * 3 / 4];
            var tailBuf = new byte[capBytes / 4];
            fs.ReadExactly(headBuf);
            fs.Seek(-tailBuf.Length, SeekOrigin.End);
            fs.ReadExactly(tailBuf);
            // A UTF-16 tail can start mid-character; drop a leading
            // NUL/odd byte so decoding stays aligned enough to read.
            var text = DecodeOutputBytes(headBuf) +
                       $"\n[output file truncated: {total} bytes total]\n" +
                       DecodeOutputBytes(tailBuf);
            return (text, total, true);
        }
        catch (Exception ex)
        {
            return ($"(captured output could not be read: {ex.Message})", 0, false);
        }
    }

    // -----------------------------------------------------------
    // Wrapper + scheduled-task scripts (pure builders)
    // -----------------------------------------------------------

    /// <summary>The wrapper that actually runs on the PC, for both
    /// routes. It verifies the elevated administrator token FIRST
    /// (exit 126, nothing run, when missing), records who it is
    /// running as, then runs user-payload.ps1 as a child with
    /// stdout/stderr redirected to files and writes exit.txt +
    /// done.txt. No interpolated values — every path is relative
    /// to the wrapper's own folder, so there is nothing to quote
    /// or inject.</summary>
    public static string BuildWrapperScript() => string.Join("\r\n", new[]
    {
        "# C3D developer Run Script wrapper (generated per run; do not edit).",
        "$ErrorActionPreference = 'Continue'",
        "$root = $PSScriptRoot",
        "$stdoutPath = Join-Path $root 'stdout.txt'",
        "$stderrPath = Join-Path $root 'stderr.txt'",
        "function Write-Result([int]$code) {",
        "    Set-Content -LiteralPath (Join-Path $root 'exit.txt') -Value $code -Encoding Ascii",
        "    Set-Content -LiteralPath (Join-Path $root 'done.txt') -Value 'done' -Encoding Ascii",
        "}",
        "$identity = [Security.Principal.WindowsIdentity]::GetCurrent()",
        "$principal = New-Object Security.Principal.WindowsPrincipal($identity)",
        "Set-Content -LiteralPath (Join-Path $root 'user.txt') -Value $identity.Name -Encoding Ascii",
        "Set-Content -LiteralPath (Join-Path $root 'wrapper-pid.txt') -Value $PID -Encoding Ascii",
        "if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {",
        "    Set-Content -LiteralPath $stdoutPath -Value '' -Encoding Ascii",
        "    Set-Content -LiteralPath $stderrPath -Value (\"Refused: developer Run Script must run as Admin with an elevated administrator token; this process is '\" + $identity.Name + \"' without one. Nothing was run.\") -Encoding Ascii",
        "    Write-Result 126",
        "    exit 126",
        "}",
        "$payloadPath = Join-Path $root 'user-payload.ps1'",
        "$workDir = Split-Path (Split-Path $root -Parent) -Parent",
        "try {",
        "    $proc = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', ('\"' + $payloadPath + '\"')) -WorkingDirectory $workDir -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -NoNewWindow -PassThru",
        "    Set-Content -LiteralPath (Join-Path $root 'child-pid.txt') -Value $proc.Id -Encoding Ascii",
        "    $proc.WaitForExit()",
        "    $code = $proc.ExitCode",
        "} catch {",
        "    Add-Content -LiteralPath $stderrPath -Value (\"Wrapper could not start the payload: \" + $_.Exception.Message) -Encoding Ascii",
        "    $code = 1",
        "}",
        "Write-Result $code",
        "exit $code",
        "",
    });

    private static string PsSingleQuoted(string value) =>
        "'" + (value ?? "").Replace("'", "''") + "'";

    /// <summary>Register + start the one-time scheduled task.
    /// Principal = the bridge's own user, Interactive logon (no
    /// stored password — the user is signed in, same scope as the
    /// bridge task itself), RunLevel Highest so the payload gets
    /// the elevated administrator token the wrapper verifies.
    /// Sent via -EncodedCommand so no quoting layer can mangle it.</summary>
    public static string BuildRegisterTaskScript(
        string taskName, string wrapperPath, string userId, int timeoutSeconds)
    {
        var limit = Math.Clamp(timeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds) + 180;
        return string.Join("\r\n", new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument " +
                PsSingleQuoted("-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + wrapperPath + "\""),
            "$principal = New-ScheduledTaskPrincipal -UserId " + PsSingleQuoted(userId) +
                " -LogonType Interactive -RunLevel Highest",
            "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries" +
                " -ExecutionTimeLimit (New-TimeSpan -Seconds " + limit + ") -MultipleInstances IgnoreNew",
            "Register-ScheduledTask -TaskName " + PsSingleQuoted(taskName) +
                " -Action $action -Principal $principal -Settings $settings -Force | Out-Null",
            "Start-ScheduledTask -TaskName " + PsSingleQuoted(taskName),
            "",
        });
    }

    public static string EncodePowerShell(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    /// <summary>One-time task name for a script id. Sanitized to
    /// task-name-safe characters and length-capped; a short hash
    /// suffix keeps distinct ids distinct after sanitizing.</summary>
    public static string TaskNameFor(string scriptId)
    {
        var clean = Regex.Replace(scriptId ?? "", "[^A-Za-z0-9._-]", "-").Trim('-');
        if (clean.Length > 40) clean = clean[..40];
        if (clean.Length == 0) clean = "script";
        return "C3D Dev Run Script " + clean + "-" + Sha256Hex(scriptId ?? "")[..8];
    }

    // -----------------------------------------------------------
    // Audit (JSONL, append-only, no script/output text)
    // -----------------------------------------------------------

    private static readonly object AuditLock = new();

    public static void Audit(string eventName, DevScriptJob job, DevScriptResult? result,
        string? auditPath = null)
    {
        try
        {
            var reasons = DestructiveReasons(job.Script);
            foreach (var r in job.DestructiveReasons)
                if (!reasons.Contains(r)) reasons.Add(r);
            var row = new Dictionary<string, object?>
            {
                ["at_utc"] = DateTimeOffset.UtcNow.ToString("o"),
                ["event"] = eventName,
                ["script_id"] = job.Id,
                ["target_machine_id"] = job.MachineId,
                ["script_sha256"] = Sha256Hex(job.Script),
                ["script_bytes"] = Encoding.UTF8.GetByteCount(job.Script ?? ""),
                ["destructive_dashboard"] = job.Destructive,
                ["destructive_local"] = reasons.Count > 0,
                ["destructive_reasons"] = reasons,
                ["approved"] = job.Approved,
                ["timeout_seconds"] = job.TimeoutSeconds,
                ["status"] = result?.Status ?? "",
                ["exit_code"] = result?.ExitCode,
                ["timed_out"] = result?.TimedOut ?? false,
                ["output_truncated"] = result?.OutputTruncated ?? false,
                ["stdout_bytes"] = result?.StdoutBytes ?? 0,
                ["stderr_bytes"] = result?.StderrBytes ?? 0,
                ["error"] = result?.Error ?? "",
                ["execution_route"] = result?.ExecutionRoute ?? "",
                ["executing_user"] = result?.ExecutingUser ?? "",
                ["duration_ms"] = result?.DurationMs ?? 0,
                ["bridge_version"] = Program.Version,
            };
            var line = JsonSerializer.Serialize(row) + "\n";
            lock (AuditLock)
            {
                var path = auditPath ?? AuditPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch { /* audit append is best-effort; it must never block or fail a run */ }
    }
}

/// <summary>Executes one validated script. Windows-only; on any
/// other OS it fails plainly without running anything.</summary>
public static class DevScriptRunner
{
    private static int _running;

    public static bool IsRunning => Volatile.Read(ref _running) != 0;

    /// <summary>True when this bridge process itself holds an
    /// elevated administrator token (the direct-child fallback
    /// precondition). Never throws.</summary>
    public static bool BridgeIsElevatedAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static string CurrentUserName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (!string.IsNullOrWhiteSpace(identity.Name)) return identity.Name;
            }
        }
        catch { /* fall through to the environment name */ }
        return Environment.UserName;
    }

    public static async Task<DevScriptResult> RunAsync(DevScriptJob job, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        DevScriptResult Finish(DevScriptResult r) => r with
        {
            DurationMs = started.ElapsedMilliseconds,
            StartedAt = startedAt,
            FinishedAt = DateTimeOffset.UtcNow,
        };

        if (!OperatingSystem.IsWindows())
            return Finish(new DevScriptResult
            {
                Status = "failed", Error = "not_windows",
                Detail = "Developer Run Script runs PowerShell on the bridge PC; this bridge is not on Windows, so nothing was run.",
            });
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return Finish(new DevScriptResult
            {
                Status = "failed", Error = "already_running",
                Detail = "Another developer script is already running on this bridge (single-flight); this one was not run.",
            });

        var runDir = Path.Combine(Config.TempDir, "dev-run-script",
            DevRunScript.TaskNameFor(job.Id).Replace(' ', '-') + "-" +
            Guid.NewGuid().ToString("N")[..8]);
        var taskName = DevRunScript.TaskNameFor(job.Id);
        var taskRegistered = false;
        try
        {
            Directory.CreateDirectory(runDir);
            var utf8Bom = new UTF8Encoding(true);
            File.WriteAllText(Path.Combine(runDir, "user-payload.ps1"), job.Script, utf8Bom);
            var wrapperPath = Path.Combine(runDir, "wrapper.ps1");
            File.WriteAllText(wrapperPath, DevRunScript.BuildWrapperScript(), utf8Bom);

            var timeout = TimeSpan.FromSeconds(job.TimeoutSeconds);
            var deadline = DateTime.UtcNow + timeout;

            // Route 1 (the spec): one-time scheduled task, Highest.
            var registerScript = DevRunScript.BuildRegisterTaskScript(
                taskName, wrapperPath, CurrentUserName(), job.TimeoutSeconds);
            var (regOk, regOutput) = await RunBoundedAsync("powershell.exe",
                new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-EncodedCommand", DevRunScript.EncodePowerShell(registerScript) },
                TimeSpan.FromSeconds(60), ct);
            string route = "";
            string routeDetail = "";
            Process? direct = null;
            if (regOk)
            {
                taskRegistered = true;
                route = "scheduled_task";
                // Give the task a bounded moment to actually start
                // (wrapper-pid.txt / done.txt appears). A task that
                // registers but never starts falls back like a
                // registration failure — but only after ending it,
                // so it can never fire later behind the fallback.
                var startDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                while (DateTime.UtcNow < startDeadline &&
                       !File.Exists(Path.Combine(runDir, "wrapper-pid.txt")) &&
                       !File.Exists(Path.Combine(runDir, "done.txt")))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(250, ct);
                }
                if (!File.Exists(Path.Combine(runDir, "wrapper-pid.txt")) &&
                    !File.Exists(Path.Combine(runDir, "done.txt")))
                {
                    await EndAndDeleteTaskAsync(taskName);
                    taskRegistered = false;
                    regOk = false;
                    regOutput = "scheduled task registered but did not start within 20 seconds";
                }
            }
            if (!regOk)
            {
                // Route 2 (fallback): direct child, ONLY when the
                // bridge itself is already elevated Admin. The
                // wrapper re-verifies elevation either way.
                if (!BridgeIsElevatedAdmin())
                    return Finish(new DevScriptResult
                    {
                        Status = "failed", Error = "not_administrator",
                        Detail = "Could not start the one-time scheduled task (" + FirstLine(regOutput) +
                                 ") and this bridge process is not running with an elevated administrator token, " +
                                 "so the script was not run. Developer Run Script never runs non-elevated.",
                        ExecutingUser = CurrentUserName(),
                    });
                route = "direct_child_fallback";
                routeDetail = "Scheduled task route failed (" + FirstLine(regOutput) +
                              "); ran as a direct child of the already-elevated bridge instead.";
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    WorkingDirectory = Config.AppDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(wrapperPath);
                direct = new Process { StartInfo = psi };
                direct.Start();
                // Drain the wrapper's own streams (it writes results
                // to files; this only prevents a full-pipe stall).
                _ = DrainAsync(direct.StandardOutput);
                _ = DrainAsync(direct.StandardError);
            }

            // Wait for done.txt, the deadline, output runaway, or
            // bridge shutdown — whichever comes first.
            var timedOut = false;
            var outputRunaway = false;
            while (!File.Exists(Path.Combine(runDir, "done.txt")))
            {
                if (ct.IsCancellationRequested)
                {
                    await KillTreeAsync(taskName, taskRegistered, runDir, direct);
                    throw new OperationCanceledException(ct);
                }
                if (DateTime.UtcNow >= deadline)
                {
                    timedOut = true;
                    break;
                }
                if (OutputFileBytes(runDir) > DevRunScript.MaxOutputFileBytes)
                {
                    outputRunaway = true;
                    break;
                }
                if (direct is not null && direct.HasExited &&
                    !File.Exists(Path.Combine(runDir, "done.txt")))
                {
                    // Wrapper died without writing a result: give the
                    // file a beat, then report what exists.
                    await Task.Delay(500, ct);
                    break;
                }
                await Task.Delay(250, ct);
            }
            if (timedOut || outputRunaway)
            {
                await KillTreeAsync(taskName, taskRegistered, runDir, direct);
                // Let redirected files flush/unlock before reading.
                await Task.Delay(500, CancellationToken.None);
            }
            direct?.Dispose();

            var (stdoutRaw, stdoutBytes, stdoutSkipped) =
                DevRunScript.ReadOutputFileCapped(Path.Combine(runDir, "stdout.txt"));
            var (stderrRaw, stderrBytes, stderrSkipped) =
                DevRunScript.ReadOutputFileCapped(Path.Combine(runDir, "stderr.txt"));
            var (stdout, stdoutCapped) = DevRunScript.CapOutput(QwenAgentTools.Redact(stdoutRaw));
            var (stderr, stderrCapped) = DevRunScript.CapOutput(QwenAgentTools.Redact(stderrRaw));
            var truncated = stdoutSkipped || stderrSkipped || stdoutCapped || stderrCapped;
            var user = ReadSmallFile(Path.Combine(runDir, "user.txt")) ?? CurrentUserName();
            int? exitCode = null;
            if (int.TryParse(ReadSmallFile(Path.Combine(runDir, "exit.txt")), out var parsed))
                exitCode = parsed;

            if (timedOut)
                return Finish(new DevScriptResult
                {
                    Status = "failed", Error = "timeout", TimedOut = true,
                    Detail = $"Script did not finish within {job.TimeoutSeconds} seconds; its process tree was killed. " + routeDetail,
                    Stdout = stdout, Stderr = stderr, OutputTruncated = truncated,
                    ExecutionRoute = route, ExecutingUser = user,
                    StdoutBytes = stdoutBytes, StderrBytes = stderrBytes,
                });
            if (outputRunaway)
                return Finish(new DevScriptResult
                {
                    Status = "failed", Error = "output_limit_exceeded",
                    Detail = $"Script produced over {DevRunScript.MaxOutputFileBytes / (1024 * 1024)} MB of output and was killed. " + routeDetail,
                    Stdout = stdout, Stderr = stderr, OutputTruncated = true,
                    ExecutionRoute = route, ExecutingUser = user,
                    StdoutBytes = stdoutBytes, StderrBytes = stderrBytes,
                });
            if (exitCode is null)
                return Finish(new DevScriptResult
                {
                    Status = "failed", Error = "no_result",
                    Detail = "The script wrapper finished without reporting an exit code; captured output is attached. " + routeDetail,
                    Stdout = stdout, Stderr = stderr, OutputTruncated = truncated,
                    ExecutionRoute = route, ExecutingUser = user,
                    StdoutBytes = stdoutBytes, StderrBytes = stderrBytes,
                });
            if (exitCode == 126)
                return Finish(new DevScriptResult
                {
                    Status = "failed", Error = "not_administrator", ExitCode = 126,
                    Detail = "The wrapper refused to run: no elevated administrator token. Nothing was run. " + routeDetail,
                    Stdout = stdout, Stderr = stderr, OutputTruncated = truncated,
                    ExecutionRoute = route, ExecutingUser = user,
                    StdoutBytes = stdoutBytes, StderrBytes = stderrBytes,
                });
            return Finish(new DevScriptResult
            {
                Status = exitCode == 0 ? "done" : "failed",
                Error = exitCode == 0 ? "" : "exit_nonzero",
                ExitCode = exitCode,
                Detail = routeDetail,
                Stdout = stdout, Stderr = stderr, OutputTruncated = truncated,
                ExecutionRoute = route, ExecutingUser = user,
                StdoutBytes = stdoutBytes, StderrBytes = stderrBytes,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Finish(new DevScriptResult
            {
                Status = "failed", Error = "bridge_error",
                Detail = "Bridge error running the developer script: " + ex.Message,
                ExecutingUser = CurrentUserName(),
            });
        }
        finally
        {
            if (taskRegistered)
                await EndAndDeleteTaskAsync(taskName);
            DeleteRunDir(runDir);
            Volatile.Write(ref _running, 0);
        }
    }

    private static long OutputFileBytes(string runDir)
    {
        long total = 0;
        foreach (var name in new[] { "stdout.txt", "stderr.txt" })
        {
            try
            {
                var info = new FileInfo(Path.Combine(runDir, name));
                if (info.Exists) total += info.Length;
            }
            catch { /* a file being written can race the stat; next pass sees it */ }
        }
        return total;
    }

    private static string? ReadSmallFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text;
        }
        catch { return null; }
    }

    private static async Task KillTreeAsync(
        string taskName, bool taskRegistered, string runDir, Process? direct)
    {
        if (direct is not null)
        {
            try { if (!direct.HasExited) direct.Kill(entireProcessTree: true); }
            catch { /* already gone */ }
        }
        if (taskRegistered)
        {
            await RunBoundedAsync("schtasks.exe",
                new[] { "/End", "/TN", taskName }, TimeSpan.FromSeconds(15),
                CancellationToken.None);
        }
        // Kill payload first, then wrapper, each with its tree —
        // /End alone stops the task instance, not necessarily a
        // child the payload spawned.
        foreach (var pidFile in new[] { "child-pid.txt", "wrapper-pid.txt" })
        {
            if (int.TryParse(ReadSmallFile(Path.Combine(runDir, pidFile)), out var pid) && pid > 0)
                await RunBoundedAsync("taskkill.exe",
                    new[] { "/PID", pid.ToString(), "/T", "/F" },
                    TimeSpan.FromSeconds(15), CancellationToken.None);
        }
    }

    private static async Task EndAndDeleteTaskAsync(string taskName)
    {
        // One-time means one-time: the task never survives the run.
        await RunBoundedAsync("schtasks.exe",
            new[] { "/End", "/TN", taskName }, TimeSpan.FromSeconds(15),
            CancellationToken.None);
        await RunBoundedAsync("schtasks.exe",
            new[] { "/Delete", "/TN", taskName, "/F" }, TimeSpan.FromSeconds(15),
            CancellationToken.None);
    }

    private static void DeleteRunDir(string runDir)
    {
        // The payload text and captured output do not outlive the
        // run (either can carry secrets); the audit hash + the
        // dashboard report are the record.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(runDir)) Directory.Delete(runDir, recursive: true);
                return;
            }
            catch
            {
                if (attempt == 2)
                    Program.Log("[dev-script] WARNING: could not delete the run folder " +
                                runDir + " (payload/output files may remain there).");
                else
                    Thread.Sleep(300);
            }
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer.AsMemory()) > 0) { }
        }
        catch { /* wrapper stream closed */ }
    }

    private static async Task<(bool Ok, string Output)> RunBoundedAsync(
        string file, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                if (ct.IsCancellationRequested) throw;
                return (false, file + " timed out after " + (int)timeout.TotalSeconds + " seconds");
            }
            var output = ((await stdoutTask) + (await stderrTask)).Trim();
            return (proc.ExitCode == 0, output);
        }
        catch (OperationCanceledException) { throw; }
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

/// <summary>Tick poller: developer-mode-gated, throttled,
/// single-flight, background execution. Wire into the Worker tick
/// like the sibling pollers; PollAsync itself only fetches and
/// spawns, it never waits on a script.</summary>
public sealed class DevRunScriptPoller
{
    private readonly DashboardClient _dashboard;
    private readonly Func<DevScriptJob, CancellationToken, Task<DevScriptResult>> _runner;
    private readonly string? _auditPath;
    private readonly TimeSpan _pollInterval;
    private Task? _runningTask;
    private DateTime _lastPollUtc = DateTime.MinValue;
    private bool _endpointMissingLogged;
    private bool _envelopeDevOffLogged;
    private readonly Dictionary<string, DevScriptReport> _finished = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _finishedOrder = new();
    private readonly HashSet<string> _terminalReported = new(StringComparer.OrdinalIgnoreCase);

    public DevRunScriptPoller(DashboardClient dashboard,
        Func<DevScriptJob, CancellationToken, Task<DevScriptResult>>? runner = null,
        string? auditPath = null, TimeSpan? pollInterval = null)
    {
        _dashboard = dashboard;
        _runner = runner ?? DevScriptRunner.RunAsync;
        _auditPath = auditPath;
        _pollInterval = pollInterval ?? DevRunScript.PollInterval;
    }

    public bool IsRunning => _runningTask is not null && !_runningTask.IsCompleted;

    /// <summary>The poll gate, pure enough to pin in the harness:
    /// poll ONLY when the dashboard has reported developer mode
    /// enabled, recently. Null (never reported) and false both
    /// mean do not poll — there is no "assume on".</summary>
    public static bool DeveloperModeAllowsPoll(bool? reported, DateTime reportedUtc, DateTime nowUtc) =>
        reported == true && nowUtc - reportedUtc <= DevRunScript.DeveloperModeMaxAge;

    public async Task PollAsync(CancellationToken ct)
    {
        if (!_dashboard.HasKey || _dashboard.KeyRejected || _dashboard.IsAuthorizationGated)
            return;
        if (!DeveloperModeAllowsPoll(_dashboard.DeveloperModeReported,
                _dashboard.DeveloperModeReportedUtc, DateTime.UtcNow))
            return; // developer mode not reported enabled: do not even poll
        if (IsRunning) return; // single-flight
        if (DateTime.UtcNow - _lastPollUtc < _pollInterval) return;
        _lastPollUtc = DateTime.UtcNow;

        var (result, problem) = await _dashboard.PollDevRunScriptAsync(ct);
        if (result is null)
        {
            if (problem is not null && problem.Contains("not installed", StringComparison.OrdinalIgnoreCase))
            {
                if (!_endpointMissingLogged)
                {
                    _endpointMissingLogged = true;
                    Program.Log($"[dev-script] Poll failed: {problem}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(problem))
            {
                Program.Log($"[dev-script] Poll failed: {problem}");
            }
            return;
        }
        if (_endpointMissingLogged)
        {
            _endpointMissingLogged = false;
            Program.Log("[dev-script] Poll resumed: dashboard dev-run-script endpoints are available again.");
        }
        // Envelope re-check: developer mode turned off after the
        // heartbeat that authorized this poll stops everything
        // here — queued runs stay queued, unclaimed.
        if (result.DeveloperMode != true)
        {
            if (!_envelopeDevOffLogged)
            {
                _envelopeDevOffLogged = true;
                Program.Log("[dev-script] Dashboard dev-run-script poll does not report developer_mode = true; queued runs left unclaimed.");
            }
            return;
        }
        _envelopeDevOffLogged = false;

        foreach (var job in result.Scripts)
        {
            if (string.IsNullOrWhiteSpace(job.Id)) continue;
            if (job.Status.Length > 0 &&
                !job.Status.Equals("queued", StringComparison.OrdinalIgnoreCase))
                continue;
            if (job.MachineId.Length > 0 && _dashboard.MachineId is not null &&
                !job.MachineId.Equals(_dashboard.MachineId, StringComparison.OrdinalIgnoreCase))
                continue; // queued for another bridge; never claim it
            if (_finished.TryGetValue(job.Id, out var cached))
            {
                // Re-served after finishing (result POST lost):
                // re-send the cached result, NEVER re-claim/re-run.
                if (!_terminalReported.Contains(job.Id))
                    _runningTask = ResendTerminalAsync(job, cached, ct);
                return;
            }
            _runningTask = ProcessAsync(job, ct);
            return; // one at a time, in the order served
        }
    }

    private async Task ResendTerminalAsync(DevScriptJob job, DevScriptReport cached, CancellationToken ct)
    {
        try
        {
            var sent = await _dashboard.ReportDevRunScriptResultAsync(cached, ct);
            if (sent)
            {
                _terminalReported.Add(job.Id);
                Program.Log($"[dev-script] Run {job.Id}: cached result re-sent (script was not re-run).");
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            Program.Log($"[dev-script] Run {job.Id}: cached result re-send failed ({ex.Message}).");
        }
    }

    private async Task ProcessAsync(DevScriptJob metadata, CancellationToken ct)
    {
        DevScriptJob? job = null;
        try
        {
            // Claim first, run second: the claim is what delivers
            // script_text + script_sha256 + claim_token. A failed
            // claim means another bridge may own the run.
            var (claimed, problem) = await _dashboard.ClaimDevRunScriptAsync(metadata, ct);
            if (claimed is null)
            {
                Program.Log($"[dev-script] Run {metadata.Id}: claim did not succeed ({problem ?? "no script_text/claim_token in the claim answer"}); not run.");
                return;
            }
            job = claimed;
            DevRunScript.Audit("claimed", job, null, _auditPath);

            DevScriptResult result;
            var refusal = DevRunScript.Validate(job);
            if (refusal is not null)
            {
                var now = DateTimeOffset.UtcNow;
                result = new DevScriptResult
                {
                    Status = "refused", Error = refusal.Value.Error, Detail = refusal.Value.Detail,
                    StartedAt = now, FinishedAt = now,
                };
                DevRunScript.Audit("refused", job, result, _auditPath);
                Program.Log($"[dev-script] Run {job.Id} refused ({refusal.Value.Error}).");
            }
            else
            {
                DevRunScript.Audit("started", job, null, _auditPath);
                Program.Log($"[dev-script] Run {job.Id}: claimed, running (timeout {job.TimeoutSeconds}s).");
                result = await _runner(job, ct);
                DevRunScript.Audit("finished", job, result, _auditPath);
                Program.Log($"[dev-script] Run {job.Id}: {result.Status}" +
                            (result.ExitCode is not null ? $" (exit {result.ExitCode})" : "") +
                            (result.TimedOut ? " (timed out, tree killed)" : "") +
                            (result.Error.Length > 0 ? $" [{result.Error}]" : "") +
                            $" via {result.ExecutionRoute} as {result.ExecutingUser}.");
            }

            var report = DevScriptReport.FromResult(_dashboard.MachineId ?? "", job, result);
            // Remember BEFORE reporting: a lost result POST can
            // then only ever cause a re-send, never a re-run.
            RememberFinished(job.Id, report);
            var sent = await _dashboard.ReportDevRunScriptResultAsync(report, ct);
            if (sent)
            {
                _terminalReported.Add(job.Id);
            }
            else
            {
                DevRunScript.Audit("report_failed", job, result, _auditPath);
                Program.Log($"[dev-script] Run {job.Id}: result POST did not reach the dashboard; it will be re-sent if the dashboard re-serves the run (the script will not re-run).");
            }
        }
        catch (OperationCanceledException)
        {
            // Bridge shutting down mid-script: the runner already
            // killed the tree. No result POST — the dashboard
            // holds it claimed by its own expiry rules.
            Program.Log($"[dev-script] Run {metadata.Id}: bridge shutting down; script tree killed, no result reported.");
        }
        catch (Exception ex)
        {
            Program.Log($"[dev-script] Run {metadata.Id}: failed (bridge_error — {ex.Message}).");
            if (job is null) return; // never claimed: nothing to report against a token
            try
            {
                var now = DateTimeOffset.UtcNow;
                var report = DevScriptReport.FromResult(_dashboard.MachineId ?? "", job,
                    new DevScriptResult
                    {
                        Status = "failed", Error = "bridge_error",
                        Detail = "Bridge error: " + ex.Message,
                        StartedAt = now, FinishedAt = now,
                    });
                RememberFinished(job.Id, report);
                if (await _dashboard.ReportDevRunScriptResultAsync(report, ct))
                    _terminalReported.Add(job.Id);
            }
            catch { /* best effort */ }
        }
    }

    private void RememberFinished(string id, DevScriptReport report)
    {
        if (!_finished.ContainsKey(id)) _finishedOrder.Enqueue(id);
        _finished[id] = report;
        while (_finishedOrder.Count > 100)
        {
            var old = _finishedOrder.Dequeue();
            _finished.Remove(old);
            _terminalReported.Remove(old);
        }
    }
}
