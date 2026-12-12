// C3D Print Bridge — Qwen shared log / handoff / agreement gate
// (2026.1212.1803-shared-log-handoff-gate, on top of
// 2026.1212.1756-qwen-local-agent-tools).
//
// The dashboard owns the contract names. This file (with
// DashboardClient's agent-* methods and AiChatPoller) uses exactly:
//   ai-chat request fields tools_enabled / suggest_only /
//     developer_mode / hardware_capable
//   GET  /wp-json/c3d-shipping/v1/bridge/agent-log?since_id=&limit=
//        -> {entries, marker_qwen}
//   POST /wp-json/c3d-shipping/v1/bridge/agent-log
//        {author:"qwen", kind, text, status, refs} -> {entry}
//   POST /wp-json/c3d-shipping/v1/bridge/agent-log-marker
//        {agent:"qwen", entry_id}
//   GET  /wp-json/c3d-shipping/v1/bridge/agent-commands
//        -> {commands (queued, target qwen), tools_enabled,
//            suggest_only, developer_mode, hardware_capable}
//   POST /wp-json/c3d-shipping/v1/bridge/agent-command-report
//        {command_id, status claimed|done|failed, result}
//   POST /wp-json/c3d-shipping/v1/bridge/agent-fix-vote
//        {entry_id, agent:"qwen", vote agree|disagree, reason}
// and reports qwen_hardware {ram_gb, gpu_name, vram_gb,
// ollama_online, models, capable, reason} on heartbeat + status.
//
// GATE: tool/agent/command EXECUTION (write + approval tools, and
// autonomous handoff commands) happens only when ALL of
// tools_enabled, developer_mode, the dashboard's hardware_capable
// and this PC's local hardware recheck pass. Anything else forces
// suggest-only (read tools still run, write/approval calls become
// proposals) with the exact reason named in the reply and the
// system prompt; a queued handoff command is not even claimed
// while the gate fails, so a capable bridge can still take it.
// Local recheck: RAM >= 16 GB, Ollama online with the model
// present, and VRAM >= 8 GB (nvidia-smi) or, with no such GPU,
// RAM >= 32 GB for CPU inference. Thresholds allow the usual
// reporting shave (a 16 GB machine reporting 15.7 GB usable, an
// 8 GB card reporting 7.9) — the reported numbers stay exact.
//
// NEVER DOWNLOAD: nothing here pulls or installs a model, and a
// incapable PC never triggers one. (The pre-existing bed-vision
// auto-pull in OllamaClient.VisionBedAsync is deliberately left
// as-is in this build — see CHANGES note.)
//
// LOCAL MIRROR: every shared-log entry this bridge fetches or
// posts is appended once (deduped by id) to
// AppDir/agent-shared-log.jsonl, and Qwen's read marker is kept in
// AppDir/agent-shared-log-markers.json. Both files are secret-
// denied to the file tools (QwenAgentTools.IsSecretPath); the
// agent_log_read tool is the way in. Entry text is never written
// to the bridge log — ids, kinds and outcomes only.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

/// <summary>One shared-log entry. Ids are dashboard-assigned
/// integers (parsed tolerantly from number or numeric string);
/// Refs is preserved verbatim as the dashboard sent it.</summary>
public sealed record AgentLogEntry
{
    public long Id { get; init; }
    public string Author { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Text { get; init; } = "";
    public string Status { get; init; } = "";
    public JsonElement? Refs { get; init; }
    public string CreatedAt { get; init; } = "";
}

/// <summary>One queued handoff command targeted at Qwen. IdRaw is
/// the id exactly as served (number or string) so reports echo it
/// back in the same shape; Text accepts text/task/command.</summary>
public sealed record AgentCommand
{
    public string Id { get; init; } = "";
    public JsonElement IdRaw { get; init; }
    public string Text { get; init; } = "";
    public string Target { get; init; } = "";
    public string Status { get; init; } = "";
    public string Model { get; init; } = "";
}

/// <summary>GET bridge/agent-commands envelope: the queued
/// commands plus the four gate fields. Defaults are the safe
/// side (tools off, suggest-only on, developer/hardware off).</summary>
public sealed record AgentCommandsResult
{
    public List<AgentCommand> Commands { get; init; } = new();
    public bool ToolsEnabled { get; init; }
    public bool SuggestOnly { get; init; } = true;
    public bool DeveloperMode { get; init; }
    public bool HardwareCapable { get; init; }
    public string Model { get; init; } = "";
}

/// <summary>qwen_hardware block for heartbeat/status, wire names
/// exactly as the contract defines them.</summary>
public sealed record QwenHardware
{
    [JsonPropertyName("ram_gb")] public double RamGb { get; init; }
    [JsonPropertyName("gpu_name")] public string GpuName { get; init; } = "";
    [JsonPropertyName("vram_gb")] public double VramGb { get; init; }
    [JsonPropertyName("ollama_online")] public bool OllamaOnline { get; init; }
    [JsonPropertyName("models")] public List<string> Models { get; init; } = new();
    [JsonPropertyName("capable")] public bool Capable { get; init; }
    [JsonPropertyName("reason")] public string Reason { get; init; } = "";
}

public static class QwenHardwareGate
{
    // Reporting-shave allowances (see header): nominal 16/32 GB
    // RAM and 8 GB VRAM, judged at 15.5/31/7.5 reported GB.
    public const double MinRamGb = 15.5;
    public const double MinCpuRamGb = 31.0;
    public const double MinVramGb = 7.5;

    /// <summary>Pure capability judgement. vramGb null = no
    /// nvidia-smi GPU found. model null/empty = any installed
    /// model counts (heartbeat); a named model must be present
    /// (":latest" suffix-insensitive). Reason names every failure,
    /// or the passing shape when capable.</summary>
    public static (bool Capable, string Reason) Evaluate(
        double ramGb, string gpuName, double? vramGb,
        bool ollamaOnline, IReadOnlyList<string> models, string? model)
    {
        var failures = new List<string>();
        if (ramGb < MinRamGb)
            failures.Add($"RAM {ramGb:0.0} GB is under the 16 GB minimum");
        if (!ollamaOnline)
            failures.Add("Ollama is not answering on 127.0.0.1:11434");
        else if (!string.IsNullOrWhiteSpace(model) && !ModelPresent(models, model))
            failures.Add($"model \"{model}\" is not installed in Ollama");
        else if (models.Count == 0)
            failures.Add("no Ollama model is installed");
        var gpuOk = vramGb is double v && v >= MinVramGb;
        var cpuOk = ramGb >= MinCpuRamGb;
        if (!gpuOk && !cpuOk)
        {
            failures.Add(vramGb is double vv
                ? $"VRAM {vv:0.0} GB ({gpuName}) is under the 8 GB minimum and RAM {ramGb:0.0} GB is under the 32 GB CPU-inference minimum"
                : $"no NVIDIA GPU found via nvidia-smi and RAM {ramGb:0.0} GB is under the 32 GB CPU-inference minimum");
        }
        if (failures.Count > 0)
            return (false, string.Join("; ", failures));
        return (true, gpuOk
            ? $"capable: RAM {ramGb:0.0} GB, {gpuName} {vramGb:0.0} GB VRAM, Ollama online with model present"
            : $"capable: RAM {ramGb:0.0} GB (CPU inference, no 8 GB GPU), Ollama online with model present");
    }

    public static bool ModelPresent(IReadOnlyList<string> models, string model)
    {
        static string Norm(string m)
        {
            m = m.Trim().ToLowerInvariant();
            return m.EndsWith(":latest", StringComparison.Ordinal) ? m[..^7] : m;
        }
        var want = Norm(model);
        return models.Any(m => Norm(m) == want);
    }

    /// <summary>Combined gate: execution only when every leg
    /// passes. EffectiveSuggestOnly is the dashboard's suggest_only
    /// OR any gate failure; ForcedReason names the gate failures
    /// (empty when the gate itself passes, even if suggest_only is
    /// on by choice).</summary>
    public static (bool ExecuteAllowed, bool EffectiveSuggestOnly, string ForcedReason) EvaluateGate(
        bool toolsEnabled, bool suggestOnly, bool developerMode,
        bool dashboardHardwareCapable, QwenHardware local)
    {
        var failures = new List<string>();
        if (!toolsEnabled) failures.Add("tools_enabled is off");
        if (!developerMode) failures.Add("developer_mode is off");
        if (!dashboardHardwareCapable) failures.Add("dashboard hardware_capable is false");
        if (!local.Capable) failures.Add("local hardware recheck failed: " + local.Reason);
        var allowed = failures.Count == 0;
        return (allowed, suggestOnly || !allowed, string.Join("; ", failures));
    }

    // -----------------------------------------------------------
    // Live probe (cached GPU/RAM; Ollama presence has its own
    // ~60 s cache). Never throws, never downloads anything.
    // -----------------------------------------------------------

    private static readonly object ProbeLock = new();
    private static DateTime _gpuProbedUtc = DateTime.MinValue;
    private static string _gpuName = "";
    private static double? _vramGb;
    private static readonly TimeSpan GpuCacheTtl = TimeSpan.FromMinutes(10);

    public static async Task<QwenHardware> ProbeAsync(string? model = null)
    {
        double ramGb = 0;
        try { ramGb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024.0 / 1024.0; }
        catch { /* unreadable RAM reads as 0 and fails the gate plainly */ }
        var (gpuName, vramGb) = await GpuAsync();
        bool online;
        List<string> models;
        try { (online, models) = await OllamaClient.GetPresenceAsync(); }
        catch { online = false; models = new List<string>(); }
        var (capable, reason) = Evaluate(ramGb, gpuName, vramGb, online, models, model);
        return new QwenHardware
        {
            RamGb = Math.Round(ramGb, 1),
            GpuName = gpuName,
            VramGb = vramGb is double v ? Math.Round(v, 1) : 0,
            OllamaOnline = online,
            Models = models,
            Capable = capable,
            Reason = reason,
        };
    }

    private static async Task<(string Name, double? VramGb)> GpuAsync()
    {
        lock (ProbeLock)
        {
            if (DateTime.UtcNow - _gpuProbedUtc < GpuCacheTtl)
                return (_gpuName, _vramGb);
        }
        var (name, vram) = await NvidiaSmiAsync();
        lock (ProbeLock)
        {
            _gpuName = name;
            _vramGb = vram;
            _gpuProbedUtc = DateTime.UtcNow;
        }
        return (name, vram);
    }

    /// <summary>nvidia-smi name + total VRAM of the largest GPU.
    /// Absent/failing/timing-out nvidia-smi reads as no GPU —
    /// never an exception into a heartbeat.</summary>
    internal static async Task<(string Name, double? VramGb)> NvidiaSmiAsync()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--query-gpu=name,memory.total");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return ("", null);
            }
            if (proc.ExitCode != 0) return ("", null);
            return ParseNvidiaSmi(await stdoutTask);
        }
        catch { return ("", null); }
    }

    /// <summary>Parse "name, MiB" lines; largest VRAM wins.
    /// Pure, so the harness pins it.</summary>
    public static (string Name, double? VramGb) ParseNvidiaSmi(string output)
    {
        var bestName = "";
        double? bestGb = null;
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length < 2) continue;
            if (!double.TryParse(parts[^1].Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var mib))
                continue;
            var gb = mib / 1024.0;
            if (bestGb is null || gb > bestGb)
            {
                bestGb = gb;
                bestName = string.Join(",", parts[..^1]).Trim();
            }
        }
        return (bestName, bestGb);
    }
}

/// <summary>Local mirror + marker + tolerant response parsing for
/// the shared log. All file work is best-effort: a mirror failure
/// never fails a chat turn or a heartbeat.</summary>
public static class AgentSharedLogStore
{
    public static string MirrorPath => Path.Combine(Config.AppDir, "agent-shared-log.jsonl");
    public static string MarkersPath => Path.Combine(Config.AppDir, "agent-shared-log-markers.json");

    private static readonly object FileLock = new();
    private static HashSet<long>? _mirroredIds;

    // -----------------------------------------------------------
    // Parsing (pure)
    // -----------------------------------------------------------

    public static long ParseId(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt64(out var n) => n,
        JsonValueKind.String when long.TryParse(el.GetString(), out var s) => s,
        _ => 0,
    };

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

    private static bool Bool(JsonElement obj, string name, bool fallback) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var el) &&
        el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    public static AgentLogEntry ParseEntry(JsonElement el)
    {
        long id = 0;
        if (el.TryGetProperty("id", out var idEl)) id = ParseId(idEl);
        else if (el.TryGetProperty("entry_id", out var entryIdEl)) id = ParseId(entryIdEl);
        return new AgentLogEntry
        {
            Id = id,
            Author = Str(el, "author", "agent"),
            Kind = Str(el, "kind"),
            Text = Str(el, "text", "body", "message"),
            Status = Str(el, "status"),
            Refs = el.ValueKind == JsonValueKind.Object &&
                   el.TryGetProperty("refs", out var refs) &&
                   refs.ValueKind != JsonValueKind.Null
                ? refs.Clone()
                : null,
            CreatedAt = Str(el, "created_at", "at", "created"),
        };
    }

    /// <summary>marker_qwen as a bare id or an {entry_id}/{id}
    /// object — both shapes read the same.</summary>
    public static long ParseMarker(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("marker_qwen", out var marker))
            return 0;
        if (marker.ValueKind == JsonValueKind.Object)
        {
            if (marker.TryGetProperty("entry_id", out var e)) return ParseId(e);
            if (marker.TryGetProperty("id", out var i)) return ParseId(i);
            return 0;
        }
        return ParseId(marker);
    }

    public static (List<AgentLogEntry> Entries, long MarkerQwen) ParseLogResponse(string body)
    {
        var entries = new List<AgentLogEntry>();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("entries", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.Object)
                    entries.Add(ParseEntry(el));
        entries.Sort((a, b) => a.Id.CompareTo(b.Id));
        return (entries, ParseMarker(root));
    }

    /// <summary>POST agent-log -> {entry}; a bare entry object is
    /// also accepted. Null when no entry can be read.</summary>
    public static AgentLogEntry? ParseEntryResponse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("entry", out var entry) &&
                entry.ValueKind == JsonValueKind.Object)
                return ParseEntry(entry);
            var bare = ParseEntry(root);
            return bare.Id != 0 || bare.Text.Length > 0 ? bare : null;
        }
        catch { return null; }
    }

    public static AgentCommandsResult ParseCommandsResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var commands = new List<AgentCommand>();
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("commands", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                JsonElement idRaw = default;
                var id = "";
                foreach (var name in new[] { "command_id", "id" })
                {
                    if (el.TryGetProperty(name, out var idEl) &&
                        idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    {
                        idRaw = idEl.Clone();
                        id = idEl.ValueKind == JsonValueKind.String
                            ? idEl.GetString() ?? ""
                            : idEl.GetRawText();
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(id)) continue;
                commands.Add(new AgentCommand
                {
                    Id = id,
                    IdRaw = idRaw,
                    Text = Str(el, "text", "task", "command", "body"),
                    Target = Str(el, "target", "agent"),
                    Status = Str(el, "status"),
                    Model = Str(el, "model"),
                });
            }
        }
        return new AgentCommandsResult
        {
            Commands = commands,
            ToolsEnabled = Bool(root, "tools_enabled", false),
            SuggestOnly = Bool(root, "suggest_only", true),
            DeveloperMode = Bool(root, "developer_mode", false),
            HardwareCapable = Bool(root, "hardware_capable", false),
            Model = Str(root, "model"),
        };
    }

    /// <summary>Compact unread-entries summary for the system
    /// context / agent_log_read result. Each entry one block,
    /// text capped, whole summary capped; caller redacts.</summary>
    public static string FormatEntries(IReadOnlyList<AgentLogEntry> entries, int maxChars = 6000)
    {
        if (entries.Count == 0) return "(no shared-log entries)";
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            var text = e.Text.Length > 800 ? e.Text[..800] + "…" : e.Text;
            sb.Append('#').Append(e.Id)
              .Append(" [").Append(e.Author.Length > 0 ? e.Author : "?")
              .Append('/').Append(e.Kind.Length > 0 ? e.Kind : "note");
            if (e.Status.Length > 0) sb.Append('/').Append(e.Status);
            sb.Append(']');
            if (e.CreatedAt.Length > 0) sb.Append(' ').Append(e.CreatedAt);
            sb.Append(": ").Append(text.Replace("\r", " ").Replace("\n", " ")).Append('\n');
            if (sb.Length >= maxChars)
            {
                sb.Append("[summary truncated at ").Append(maxChars).Append(" chars]\n");
                break;
            }
        }
        return sb.ToString().TrimEnd();
    }

    // -----------------------------------------------------------
    // Mirror + markers (best-effort file work)
    // -----------------------------------------------------------

    private static HashSet<long> MirroredIds()
    {
        if (_mirroredIds is not null) return _mirroredIds;
        var ids = new HashSet<long>();
        try
        {
            if (File.Exists(MirrorPath))
                foreach (var line in File.ReadLines(MirrorPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("id", out var idEl))
                        {
                            var id = ParseId(idEl);
                            if (id != 0) ids.Add(id);
                        }
                    }
                    catch { /* one unreadable mirror line never blocks the rest */ }
                }
        }
        catch { /* mirror unreadable: dedupe restarts empty, appends still work */ }
        _mirroredIds = ids;
        return ids;
    }

    /// <summary>Append entries not already mirrored (by id).
    /// Returns how many were newly written.</summary>
    public static int AppendMirror(IEnumerable<AgentLogEntry> entries)
    {
        var added = 0;
        try
        {
            lock (FileLock)
            {
                var known = MirroredIds();
                var lines = new StringBuilder();
                foreach (var e in entries)
                {
                    if (e.Id == 0 || known.Contains(e.Id)) continue;
                    known.Add(e.Id);
                    lines.Append(JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["id"] = e.Id,
                        ["author"] = e.Author,
                        ["kind"] = e.Kind,
                        ["text"] = e.Text,
                        ["status"] = e.Status,
                        ["refs"] = e.Refs,
                        ["created_at"] = e.CreatedAt,
                        ["mirrored_at"] = DateTimeOffset.UtcNow.ToString("o"),
                    })).Append('\n');
                    added++;
                }
                if (added > 0)
                {
                    Directory.CreateDirectory(Config.AppDir);
                    File.AppendAllText(MirrorPath, lines.ToString(), Encoding.UTF8);
                }
            }
        }
        catch { /* mirror is best-effort; the dashboard log is the record */ }
        return added;
    }

    public static long ReadMarker()
    {
        try
        {
            lock (FileLock)
            {
                if (!File.Exists(MarkersPath)) return 0;
                using var doc = JsonDocument.Parse(File.ReadAllText(MarkersPath));
                return doc.RootElement.TryGetProperty("qwen", out var q) ? ParseId(q) : 0;
            }
        }
        catch { return 0; }
    }

    /// <summary>Advance Qwen's local marker (never backwards).</summary>
    public static void WriteMarker(long entryId)
    {
        try
        {
            lock (FileLock)
            {
                if (entryId <= ReadMarkerLocked()) return;
                Directory.CreateDirectory(Config.AppDir);
                File.WriteAllText(MarkersPath, JsonSerializer.Serialize(
                    new Dictionary<string, object?>
                    {
                        ["qwen"] = entryId,
                        ["updated_at"] = DateTimeOffset.UtcNow.ToString("o"),
                    }), Encoding.UTF8);
            }
        }
        catch { /* marker file is best-effort; the dashboard marker still posts */ }
    }

    private static long ReadMarkerLocked()
    {
        // Caller holds FileLock; ReadMarker would deadlock on the
        // same lock only if it were non-reentrant — Monitor is
        // reentrant, but keep the locked path explicit anyway.
        try
        {
            if (!File.Exists(MarkersPath)) return 0;
            using var doc = JsonDocument.Parse(File.ReadAllText(MarkersPath));
            return doc.RootElement.TryGetProperty("qwen", out var q) ? ParseId(q) : 0;
        }
        catch { return 0; }
    }
}
