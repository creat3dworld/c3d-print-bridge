// C3D Print Bridge — batch mode (Bridge V2a, 2026.1207,
// CONTRACT.md §F.33).
//
// THE RULE (Marlena, Dec 7 2026): one file printed as
// many copies spread across every free eligible printer
// at once; matching rules unchanged.
//
// HOW A BATCH RUNS (the bridge cannot invent dashboard
// jobs): the dashboard marks a job `batch_mode: true`
// (PROPOSED, served on farm/jobs — read via extension
// data until the dashboard serves it) with qty = the
// copy count. When the bridge sees dispatch=start on a
// batch job it plans the copies — one per eligible
// printer, least-used first (wear leveling, §F.30) —
// and asks the dashboard to create the child jobs on
// the proposed endpoint farm/batch-plan
// {parent_job_id, copies:[{copy_index, printer,
// printer_ip}]}. The dashboard answers with the child
// job ids; the bridge records the plan and each child
// starts through the NORMAL dispatch path when the
// dashboard serves it with dispatch=start (the bridge
// never starts a print the dashboard did not dispatch).
// When the dashboard has no batch endpoint yet (404 /
// transport failure) the bridge falls back to today's
// behaviour — one multi-copy plate on the named printer
// — and logs plainly that batch mode needs the
// dashboard endpoint. A batch plan is recorded once
// (batch-state.json) so a re-served start dispatch
// never re-plans or duplicates copies.
//
// ELIGIBILITY (unchanged matching rules): same printer
// TYPE as the job's sliced file (sliced_for — a copy
// never prints a plate sliced for another type),
// idle right now, live AMS tray matching the job's
// material + colour (the auto-remap matcher), and not
// already holding a batch copy this round. One copy per
// printer per round; copies beyond the free-printer
// count wait for the next round (the plan says so —
// the bridge never double-books a printer in one round).
//
// Pure planner + persisted plan store. The caller
// supplies the eligible printers and executes the
// dashboard request.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed record BatchCopyAssignment
{
    [JsonPropertyName("copy_index")] public int CopyIndex { get; init; }
    [JsonPropertyName("printer")] public string Printer { get; init; } = "";
    [JsonPropertyName("printer_ip")] public string PrinterIp { get; init; } = "";
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("state")] public string State { get; init; } = "planned";
}

public sealed record BatchPlan
{
    [JsonPropertyName("parent_job_id")] public string ParentJobId { get; init; } = "";
    [JsonPropertyName("copies")] public List<BatchCopyAssignment> Copies { get; init; } = new();
    [JsonPropertyName("planned_unix")] public long PlannedUnix { get; init; }
    [JsonPropertyName("total_copies")] public int TotalCopies { get; init; }
}

/// <summary>One printer the batch planner may use: the
/// caller has already verified type + idle + AMS match.
/// Hours come from PrintHoursStore (wear leveling).</summary>
public sealed record BatchEligiblePrinter
{
    public required string Name { get; init; }
    public required string Ip { get; init; }
    public required double Hours { get; init; }
}

public static class BatchMode
{
    /// <summary>Plan the copies: one per eligible
    /// printer, least-used first. Returns the
    /// assignments for THIS round plus how many copies
    /// are still unplaced (they wait for the next round
    /// — printers free up — never double-booked).
    /// copy_index is 1-based across the whole batch, so
    /// a second round continues the numbering.</summary>
    public static (IReadOnlyList<BatchCopyAssignment> Placed, int Unplaced) Plan(
        string parentJobId, int totalCopies, int alreadyPlaced,
        IReadOnlyList<BatchEligiblePrinter> eligible, DateTime now)
    {
        var ordered = WearLeveling.OrderLeastUsed(
            eligible.Select(p => new WearCandidate { Name = p.Name, Hours = p.Hours }).ToList());
        var byName = eligible.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var placed = new List<BatchCopyAssignment>();
        var remaining = totalCopies - alreadyPlaced;
        foreach (var pick in ordered)
        {
            if (remaining <= 0) break;
            var printer = byName[pick.Name];
            placed.Add(new BatchCopyAssignment
            {
                CopyIndex = alreadyPlaced + placed.Count + 1,
                Printer = printer.Name,
                PrinterIp = printer.Ip,
                JobId = "",
                State = "planned",
            });
            remaining--;
        }
        return (placed, remaining);
    }
}

/// <summary>Persisted batch plans (one file, beside the
/// other bridge stores). A plan survives a bridge
/// restart so a re-served start dispatch never
/// re-plans the same batch. Never throws.</summary>
public sealed class BatchPlanStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "batch-state.json");
    public static BatchPlanStore ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private readonly string _path;
    private readonly Dictionary<string, BatchPlan> _plans = new(StringComparer.OrdinalIgnoreCase);

    public BatchPlanStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, BatchPlan>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _plans[k] = v;
            }
        }
        catch { /* corrupt file: start empty */ }
    }

    public BatchPlan? Get(string parentJobId) =>
        _plans.TryGetValue(parentJobId, out var p) ? p : null;

    public void SavePlan(BatchPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.ParentJobId)) return;
        _plans[plan.ParentJobId] = plan;
        Save();
    }

    /// <summary>Mark one copy's state (planned →
    /// printing → finished/failed/interrupted). The
    /// failover tracker (§F.34) reads this — a copy is
    /// only ever "finished" when its terminal report
    /// was confirmed, so a finished copy is never
    /// duplicated.</summary>
    public void SetCopyState(string parentJobId, int copyIndex, string state, string? childJobId = null)
    {
        if (!_plans.TryGetValue(parentJobId, out var plan)) return;
        var copies = plan.Copies.Select(c => c.CopyIndex == copyIndex
            ? c with { State = state, JobId = childJobId ?? c.JobId }
            : c).ToList();
        _plans[parentJobId] = plan with { Copies = copies };
        Save();
    }

    /// <summary>Attach the dashboard-issued child job
    /// ids to a plan (the farm/batch-plan answer).</summary>
    public void AttachChildJobIds(string parentJobId, IReadOnlyDictionary<int, string> childJobIds)
    {
        if (!_plans.TryGetValue(parentJobId, out var plan)) return;
        var copies = plan.Copies.Select(c => childJobIds.TryGetValue(c.CopyIndex, out var id)
            ? c with { JobId = id }
            : c).ToList();
        _plans[parentJobId] = plan with { Copies = copies };
        Save();
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(_plans, JsonOptions));
        }
        catch { /* never throws */ }
    }
}
