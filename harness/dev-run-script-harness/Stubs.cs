using System.Text.Json;

namespace C3DBridge
{
    public static class Config
    {
        public static readonly string AppDir =
            Path.Combine(Path.GetTempPath(), "dev-run-script-harness", "app");
        public static string TempDir => Path.Combine(AppDir, "temp");
    }

    public static class Program
    {
        public const string Version = "2026.1212.2045-dev-run-script";
        public static readonly List<string> Logs = new();
        public static void Log(string message) { lock (Logs) Logs.Add(message); }
    }

    public static class OllamaClient
    {
        public static Task<(bool Online, List<string> Models)> GetPresenceAsync(
            bool forceRefresh = false, string? baseUrl = null, CancellationToken ct = default)
            => Task.FromResult((true, new List<string> { "qwen3:32b" }));
    }

    /// <summary>Stub dashboard with the exact surface DevRunScript +
    /// QwenAgentTools use. Poll/claim answers are fed as raw JSON
    /// through the REAL parsers, so the wire shapes are pinned.</summary>
    public sealed class DashboardClient
    {
        public bool HasKey { get; set; } = true;
        public bool KeyRejected { get; set; }
        public bool IsAuthorizationGated { get; set; }
        public bool? DeveloperModeReported { get; set; }
        public DateTime DeveloperModeReportedUtc { get; set; } = DateTime.MinValue;
        public string? MachineId { get; set; } = "machine-1";

        public string PollBody = "{\"developer_mode\":true,\"runs\":[]}";
        public string? PollProblem;
        public int PollCount;
        public string ClaimBody = "{}";
        public string? ClaimProblem;
        public int ClaimCount;
        public List<DevScriptJob> ClaimRequests = new();
        public List<DevScriptReport> Results = new();
        public bool ResultSucceeds = true;

        public Task<(DevScriptsResult? Result, string? Problem)> PollDevRunScriptAsync(CancellationToken ct)
        {
            PollCount++;
            if (PollProblem is not null)
                return Task.FromResult(((DevScriptsResult?)null, (string?)PollProblem));
            var result = DevRunScript.ParseEnvelope(PollBody);
            if (result.DeveloperMode is bool dev)
            {
                DeveloperModeReported = dev;
                DeveloperModeReportedUtc = DateTime.UtcNow;
            }
            return Task.FromResult(((DevScriptsResult?)result, (string?)null));
        }

        public Task<(DevScriptJob? Job, string? Problem)> ClaimDevRunScriptAsync(
            DevScriptJob metadata, CancellationToken ct)
        {
            ClaimCount++;
            ClaimRequests.Add(metadata);
            if (ClaimProblem is not null)
                return Task.FromResult(((DevScriptJob?)null, (string?)ClaimProblem));
            var job = DevRunScript.ParseClaim(ClaimBody, metadata);
            return Task.FromResult((job,
                job is null ? (string?)"claim answer carried no script_text/claim_token" : null));
        }

        public Task<bool> ReportDevRunScriptResultAsync(DevScriptReport report, CancellationToken ct)
        {
            Results.Add(report);
            return Task.FromResult(ResultSucceeds);
        }

        // QwenAgentTools surface (unused by these tests).
        public Task<(string? ApprovalId, string Status, string? Problem)> CreateAiToolApprovalAsync(
            string requestId, string tool, string summary, string argsJson, CancellationToken ct)
            => Task.FromResult(((string?)"appr-1", "pending", (string?)null));
        public Task<(string Status, string? Problem)> GetAiToolApprovalAsync(
            string approvalId, CancellationToken ct)
            => Task.FromResult(("approved", (string?)null));
        public Task<bool> PostAiToolAuditAsync(
            string requestId, IReadOnlyList<AiToolAuditEntry> entries, CancellationToken ct)
            => Task.FromResult(true);
        public Task<(bool Ok, int Status, string Body)> DashboardApiAsync(
            string method, string path, string? bodyJson, CancellationToken ct)
            => Task.FromResult((true, 200, "{\"stub\":true}"));
        public Task<(List<AgentLogEntry>? Entries, long MarkerQwen, string? Problem)> GetAgentLogAsync(
            long sinceId, int limit, CancellationToken ct)
            => Task.FromResult(((List<AgentLogEntry>?)new List<AgentLogEntry>(), 0L, (string?)null));
        public Task<(AgentLogEntry? Entry, string? Problem)> PostAgentLogAsync(
            string kind, string text, string status, object? refs, CancellationToken ct)
            => Task.FromResult(((AgentLogEntry?)new AgentLogEntry { Id = 1, Kind = kind, Text = text, Status = status },
                (string?)null));
        public Task<(bool Ok, string? Problem)> PostAgentFixVoteAsync(
            long entryId, string vote, string reason, CancellationToken ct)
            => Task.FromResult((true, (string?)null));
    }
}
