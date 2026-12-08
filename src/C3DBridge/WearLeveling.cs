// C3D Print Bridge — wear leveling (Bridge V2a,
// 2026.1207, CONTRACT.md §F.30).
//
// THE RULE (Marlena, Dec 7 2026): when several printers
// can take a job, prefer the eligible printer with the
// fewest print hours. Eligibility is decided by the
// CALLER (same printer type, idle, AMS match, bed free
// — the matching rules are unchanged); this class only
// orders eligible printers by hours and picks the
// least-used one. A printer with no hours record counts
// as 0 ACCUMULATED hours — the store's own rule — and
// ties break by name so the pick is deterministic.
//
// Pure logic, no I/O: the caller passes the eligible
// printers with their hours (from PrintHoursStore) and
// gets the pick back. Used by batch mode (§F.31, copy
// placement) and copy failover (§F.32, replacement
// printer), and by the farm poller's hold reason when a
// job's named printer is offline but a less-used
// eligible printer is idle.
namespace C3DBridge;

/// <summary>One eligible printer as the leveler sees
/// it. Hours are ACCUMULATED hours from
/// PrintHoursStore (basis "accumulated" unless the
/// printer reports a lifetime total — the number is
/// comparable either way: fewest wins).</summary>
public sealed record WearCandidate
{
    public required string Name { get; init; }
    public required double Hours { get; init; }
}

public static class WearLeveling
{
    /// <summary>Order eligible printers least-used
    /// first. Empty in, empty out — never a guess.</summary>
    public static IReadOnlyList<WearCandidate> OrderLeastUsed(IReadOnlyList<WearCandidate> eligible)
    {
        if (eligible.Count == 0) return Array.Empty<WearCandidate>();
        return eligible
            .OrderBy(c => c.Hours)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The single preferred printer, or null
    /// when none is eligible.</summary>
    public static WearCandidate? PickLeastUsed(IReadOnlyList<WearCandidate> eligible) =>
        OrderLeastUsed(eligible).FirstOrDefault();

    /// <summary>Plain-words line for a hold reason or a
    /// log: why this printer was preferred.</summary>
    public static string PickReason(WearCandidate pick, int eligibleCount) =>
        eligibleCount <= 1
            ? $"'{pick.Name}' is the only eligible printer ({pick.Hours:0.#} print hours)."
            : $"'{pick.Name}' has the fewest print hours ({pick.Hours:0.#} h) of {eligibleCount} eligible printers.";
}
