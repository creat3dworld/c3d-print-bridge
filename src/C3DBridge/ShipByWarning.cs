// C3D Print Bridge — ship-by warning (Bridge V2a,
// 2026.1207, CONTRACT.md §F.31).
//
// THE RULE (Marlena, Dec 7 2026): when a queued job
// cannot finish by its ship-by date given the current
// queue and printer state, report the warning with the
// job, the ship-by date, and the earliest it could
// finish. If it cannot be computed honestly, say so
// instead of guessing.
//
// WHAT "EARLIEST FINISH" IS BUILT FROM (live data
// only):
//   - the printer's live remaining_seconds for the job
//     printing on it right now (0 when idle);
//   - the estimated minutes of each queued job ahead of
//     this one on the SAME printer — from the sliced
//     plate cache (§F.32) when the bridge has parsed
//     that job's file before, else UNKNOWN;
//   - this job's own estimated minutes — same source.
// A job ahead with no known estimate makes the whole
// computation UNKNOWN (the warning names the missing
// estimate — it never substitutes an average print
// time, a guess from the file size, or the dashboard's
// queue position alone).
//
// THE SHIP-BY DATE comes from the dashboard job record
// (`ship_by`, served on farm/jobs — PROPOSED, dashboard
// follow-up; read via extension data until the
// dashboard serves it). Absent, unparseable, or in the
// past with no finish possible: CannotCompute with the
// plain reason. A warning fires once per job per day
// (the caller dedupes on the verdict key) and is a
// WARNING only — it never holds, pauses, or reorders a
// job. Reported on the proposed endpoint
// farm/ship-by-warning.
namespace C3DBridge;

/// <summary>One job ahead in the same printer's queue,
/// as the warning sees it. EstimatedMinutes null =
/// unknown — the computation fails honest, never
/// guessed.</summary>
public sealed record ShipByQueueEntry
{
    public required string JobId { get; init; }
    public double? EstimatedMinutes { get; init; }
}

public sealed record ShipByVerdict
{
    /// <summary>"at_risk" (earliest finish is past
    /// ship-by), "on_time", or "cannot_compute".</summary>
    public required string Outcome { get; init; }
    public required string JobId { get; init; }
    /// <summary>The ship-by date as served (ISO date or
    /// unix), verbatim — the dashboard owns the value.</summary>
    public string? ShipByRaw { get; init; }
    public DateTime? ShipByUtc { get; init; }
    public DateTime? EarliestFinishUtc { get; init; }
    /// <summary>Minutes of queued work ahead of this
    /// job on its printer (printing remainder + jobs
    /// ahead), null when uncomputable.</summary>
    public double? QueueAheadMinutes { get; init; }
    /// <summary>Plain reason — the warning text, or why
    /// the computation cannot be made.</summary>
    public required string Reason { get; init; }
}

public static class ShipByWarning
{
    /// <summary>Parse a served ship-by value: ISO date
    /// ("2026-12-10", "2026-12-10T15:00:00Z") or unix
    /// seconds. A bare date means end of that day UTC
    /// (the order ships BY that date). Null when the
    /// value is absent or unparseable — never a guessed
    /// date.</summary>
    public static DateTime? ParseShipBy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (long.TryParse(text, out var unix) && unix > 1_000_000_000 && unix < 4_000_000_000)
            return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            // A bare date (no time part) ships by END of
            // that day; a timestamp is taken as given.
            if (text.Length == 10)
                return dt.Date.AddDays(1).AddSeconds(-1);
            return dt;
        }
        return null;
    }

    /// <summary>Evaluate one queued job. `printingRemainderSeconds`
    /// is the live remaining_seconds of the job printing
    /// on this printer right now (null/0 = idle);
    /// `ahead` are the queued jobs ahead of this one on
    /// the SAME printer, in queue order; `ownMinutes`
    /// is this job's estimated minutes (null = unknown).
    /// Pure: no I/O, no clock reads inside (now is a
    /// parameter, so the harness drives it).</summary>
    public static ShipByVerdict Evaluate(
        string jobId, string? shipByRaw,
        double? printingRemainderSeconds,
        IReadOnlyList<ShipByQueueEntry> ahead,
        double? ownMinutes,
        DateTime nowUtc)
    {
        var shipBy = ParseShipBy(shipByRaw);
        if (shipBy is null)
            return new ShipByVerdict
            {
                Outcome = "cannot_compute", JobId = jobId, ShipByRaw = shipByRaw,
                Reason = "No ship-by date is served for this job, so the bridge cannot tell whether it will finish in time.",
            };
        if (ownMinutes is null)
            return new ShipByVerdict
            {
                Outcome = "cannot_compute", JobId = jobId, ShipByRaw = shipByRaw, ShipByUtc = shipBy,
                Reason = "This job's estimated print time is unknown (its file has not been parsed), so the earliest finish cannot be computed.",
            };
        double aheadMinutes = (printingRemainderSeconds ?? 0) / 60.0;
        foreach (var entry in ahead)
        {
            if (entry.EstimatedMinutes is null)
                return new ShipByVerdict
                {
                    Outcome = "cannot_compute", JobId = jobId, ShipByRaw = shipByRaw, ShipByUtc = shipBy,
                    Reason = $"Job {entry.JobId} ahead of this one in the queue has no known estimated time, so the earliest finish cannot be computed.",
                };
            aheadMinutes += entry.EstimatedMinutes.Value;
        }
        var earliest = nowUtc.AddMinutes(aheadMinutes + ownMinutes.Value);
        if (earliest > shipBy.Value)
            return new ShipByVerdict
            {
                Outcome = "at_risk", JobId = jobId, ShipByRaw = shipByRaw, ShipByUtc = shipBy,
                EarliestFinishUtc = earliest, QueueAheadMinutes = aheadMinutes,
                Reason = $"This job cannot finish by its ship-by date {shipBy.Value:yyyy-MM-dd HH:mm} UTC: earliest finish is {earliest:yyyy-MM-dd HH:mm} UTC with {aheadMinutes:0.#} minutes of queued work ahead of it.",
            };
        return new ShipByVerdict
        {
            Outcome = "on_time", JobId = jobId, ShipByRaw = shipByRaw, ShipByUtc = shipBy,
            EarliestFinishUtc = earliest, QueueAheadMinutes = aheadMinutes,
            Reason = $"Earliest finish {earliest:yyyy-MM-dd HH:mm} UTC is before the ship-by date {shipBy.Value:yyyy-MM-dd HH:mm} UTC.",
        };
    }
}
