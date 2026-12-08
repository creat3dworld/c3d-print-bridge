// C3D Print Bridge — failover for copies (Bridge V2a,
// 2026.1207, CONTRACT.md §F.34).
//
// THE RULE (Marlena, Dec 7 2026): if a printer dies
// mid-batch, the copies it didn't finish move to
// another eligible printer on their own; the job record
// says which copies moved where. Never duplicate a
// finished copy.
//
// HOW IT WORKS: the batch plan store (§F.33) is the
// record — a copy is "finished" only when its terminal
// report was confirmed (the farm monitor marks it on
// the finished branch). When a printer goes silent
// mid-print the farm monitor reports the copy
// "interrupted" (the V1 10-minute rule, unchanged) and
// this tracker decides the failover: every copy on the
// dead printer whose state is NOT "finished" is a
// failover candidate; the replacement is the
// least-used eligible printer (wear leveling, §F.30)
// that is idle, the same type, and AMS-matched —
// never the dead printer, never a printer already
// holding a copy of this batch. The decision is
// reported on the proposed endpoint
// farm/batch-failover {parent_job_id, copy_index,
// job_id, from_printer, to_printer, reason} AND in the
// copy's own "interrupted" job-report reason (so the
// record says where the copy moved even before the
// dashboard builds the endpoint). The dashboard owns
// the re-dispatch to the new printer; the bridge never
// starts a copy the dashboard did not dispatch.
//
// NEVER DUPLICATE: a copy with state "finished" is
// never a candidate, even if its printer later dies —
// its terminal report was confirmed, the part exists.
// A copy already failed-over once is eligible again
// (it still has no finished part), but each failover
// is reported with the new printer named, so the
// record shows the whole chain.
//
// Pure logic over the plan store's copy states.
namespace C3DBridge;

public sealed record CopyFailoverDecision
{
    public required int CopyIndex { get; init; }
    public required string JobId { get; init; }
    public required string FromPrinter { get; init; }
    public required string ToPrinter { get; init; }
    public required string Reason { get; init; }
}

public static class CopyFailover
{
    /// <summary>Decide failovers for the copies on a
    /// dead printer. `copies` are the batch's copies on
    /// THAT printer (from the plan store); `eligible`
    /// are the printers that could take a copy right now
    /// (same type, idle, AMS-matched — decided by the
    /// caller, hours from PrintHoursStore). Returns one
    /// decision per movable copy; a copy with no
    /// eligible replacement returns no decision (its
    /// "interrupted" report still names the dead printer
    /// and says no replacement was available — the
    /// dashboard re-queues it when a printer frees up).</summary>
    public static IReadOnlyList<CopyFailoverDecision> Decide(
        string parentJobId,
        IReadOnlyList<BatchCopyAssignment> copiesOnDeadPrinter,
        IReadOnlyList<BatchEligiblePrinter> eligible)
    {
        var decisions = new List<CopyFailoverDecision>();
        var ordered = WearLeveling.OrderLeastUsed(
            eligible.Select(p => new WearCandidate { Name = p.Name, Hours = p.Hours }).ToList());
        var byName = eligible.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var copy in copiesOnDeadPrinter)
        {
            // Finished is finished — never move it, never
            // duplicate it. Anything else that was on the
            // dead printer (printing, planned, interrupted)
            // moves when a replacement exists.
            if (string.Equals(copy.State, "finished", StringComparison.OrdinalIgnoreCase)) continue;
            var pick = ordered.FirstOrDefault(c => !used.Contains(c.Name) && byName.ContainsKey(c.Name));
            if (pick is null) continue;
            used.Add(pick.Name);
            var printer = byName[pick.Name];
            decisions.Add(new CopyFailoverDecision
            {
                CopyIndex = copy.CopyIndex,
                JobId = copy.JobId,
                FromPrinter = copy.Printer,
                ToPrinter = printer.Name,
                Reason = $"Copy {copy.CopyIndex} of batch {parentJobId} was interrupted on '{copy.Printer}' (printer died mid-batch); moving to '{printer.Name}' ({printer.Hours:0.#} print hours, fewest of the eligible printers). The finished copies are untouched.",
            });
        }
        return decisions;
    }
}
