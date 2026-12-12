// C3D Print Bridge — per-printer send serialization +
// file-sized upload budgets (2026.1212.1006-x2d-send-
// serialize-ftps-stall).
//
// THE INCIDENT (Dec 12, 2026): collar + Revolution both
// launched 09:41:01/04 to the SAME X2D (10.0.0.214).
// _sendingFarm only deduped per JOB, never per PRINTER,
// so two background sends raced one single-connection
// FTPS pool: each send's cache-list queued behind the
// other's session, FtpsPool.AcquireAsync waited with no
// bound of its own, and both sends died exactly at the
// flat 15-minute send token ("cache reprint check failed
// canceled", "FTPS upload failed task canceled") with no
// upload progress, no MQTT start, printer IDLE. Relaunch
// 09:57 repeated it. One printer can only start one
// print: the second send must WAIT QUEUED (dashboard
// hold, exact reason), never launch.
//
// This gate is claimed atomically at launch (farm path)
// and before the send region (ready-jobs path), released
// in the send's finally. A claim older than StaleAfter
// is stealable (logged) so a wedged send can never lock
// a printer forever — the send token itself is now
// file-sized and always shorter than StaleAfter.

using System.Collections.Concurrent;

namespace C3DBridge.Printers;

internal static class PrinterSendGate
{
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(25);

    private sealed record Claim(string JobId, DateTime SinceUtc);
    private static readonly ConcurrentDictionary<string, Claim> Claims =
        new(StringComparer.OrdinalIgnoreCase);
    // 2026.1212.1617-reaudit-fixes: claim/block decisions are
    // serialized so escalation step 3 (bridge restart) can
    // atomically prove no send is claimed AND block new
    // claims — checking InFlight then restarting raced a
    // dispatch launching in between.
    private static readonly object GateLock = new();
    private static DateTime _dispatchBlockedUntilUtc = DateTime.MinValue;
    internal static bool DispatchBlocked
    { get { lock (GateLock) return DateTime.UtcNow < _dispatchBlockedUntilUtc; } }
    internal static bool TryBlockDispatch(TimeSpan span)
    {
        lock (GateLock)
        {
            // Stale-claim steal (2026.1212.1630-final-reaudit-
            // fixes): a wedged claim older than StaleAfter is
            // stealable by TryClaimCore, but step 3's block
            // refused on ANY claim, so one wedged send blocked
            // the bridge restart forever (deferring every
            // 5 min). Prune stale claims here too, loudly;
            // the old send's Release is job-checked and
            // cannot drop a later claim.
            var now = DateTime.UtcNow;
            foreach (var (printer, claim) in Claims.ToList())
            {
                if (now - claim.SinceUtc > StaleAfter
                    && Claims.TryRemove(new KeyValuePair<string, Claim>(printer, claim)))
                    Program.Log($"[send-gate] '{printer}': stale send claim by job {claim.JobId} since {claim.SinceUtc:HH:mm:ss} UTC stolen by reset-escalation dispatch block.");
            }
            if (Claims.Count > 0) return false;
            _dispatchBlockedUntilUtc = DateTime.UtcNow + span;
            return true;
        }
    }
    internal static void UnblockDispatch()
    { lock (GateLock) _dispatchBlockedUntilUtc = DateTime.MinValue; }

    /// <summary>Atomically claim the one in-flight send slot
    /// for a printer. True = claimed (or already held by
    /// this same job). False = another job holds it;
    /// holder names it for the exact hold reason.</summary>
    internal static bool TryClaim(string printer, string jobId, out string holder) =>
        TryClaimCore(printer, jobId, allowSameJob: true, out holder);
    /// <summary>Launch claim: a duplicate launch of the SAME
    /// job is refused (holder = that job) instead of passing
    /// and then releasing the original send's claim.</summary>
    internal static bool TryClaimNew(string printer, string jobId, out string holder) =>
        TryClaimCore(printer, jobId, allowSameJob: false, out holder);
    private static bool TryClaimCore(string printer, string jobId, bool allowSameJob, out string holder)
    {
        holder = "";
        if (string.IsNullOrWhiteSpace(printer)) return true;
        lock (GateLock)
        {
        if (DateTime.UtcNow < _dispatchBlockedUntilUtc
            && !jobId.StartsWith("reset-escalation", StringComparison.OrdinalIgnoreCase))
        { holder = "reset-escalation"; return false; }
        var now = DateTime.UtcNow;
        while (true)
        {
            var fresh = new Claim(jobId, now);
            if (Claims.TryAdd(printer, fresh)) return true;
            if (!Claims.TryGetValue(printer, out var existing)) continue;
            if (string.Equals(existing.JobId, jobId, StringComparison.OrdinalIgnoreCase))
            {
                if (allowSameJob) return true;
                holder = existing.JobId;
                return false;
            }
            if (now - existing.SinceUtc > StaleAfter)
            {
                // Wedged holder: steal, loudly. The old send's
                // token (file-sized, capped below StaleAfter)
                // has already expired; its finally Release is
                // job-checked and cannot drop this claim.
                if (Claims.TryUpdate(printer, fresh, existing))
                {
                    Program.Log($"[send-gate] '{printer}': stale send claim by job {existing.JobId} since {existing.SinceUtc:HH:mm:ss} UTC stolen by job {jobId}.");
                    return true;
                }
                continue;
            }
            holder = existing.JobId;
            return false;
        }
        }
    }

    /// <summary>Release only this job's own claim — a late
    /// finally from a stolen/expired send never frees the
    /// next job's slot.</summary>
    internal static void Release(string printer, string jobId)
    {
        if (string.IsNullOrWhiteSpace(printer)) return;
        lock (GateLock)
        {
            if (Claims.TryGetValue(printer, out var existing)
                && string.Equals(existing.JobId, jobId, StringComparison.OrdinalIgnoreCase))
                Claims.TryRemove(new KeyValuePair<string, Claim>(printer, existing));
        }
    }

    internal static string? Holder(string printer) =>
        Claims.TryGetValue(printer, out var c) ? c.JobId : null;

    /// <summary>Drop-all & reset: force-clear one printer's
    /// claim (or all when printer empty) regardless of holder.
    /// The dropped send's finally Release is job-checked and
    /// cannot free a later claim.</summary>
    internal static void ForceClear(string? printer)
    {
        lock (GateLock)
        {
            if (string.IsNullOrWhiteSpace(printer)) { Claims.Clear(); return; }
            Claims.TryRemove(printer, out _);
        }
    }

    // Test seam: harness isolation between cases.
    internal static void ClearForTest() { lock (GateLock) { Claims.Clear(); _dispatchBlockedUntilUtc = DateTime.MinValue; } }
}

/// <summary>File-sized FTPS upload budgets. The flat
/// 240 s built-in budget + flat 15 min send token meant a
/// stalled small file burned 15 minutes with no progress
/// signal, and a legitimately large plate could be
/// cancelled mid-transfer. Budget = 60 s session overhead
/// + bytes at a conservative 256 KiB/s floor throughput,
/// clamped [120 s, 720 s]. Stall detection (60 s with no
/// bytes moving) is the real abort; this budget is only
/// the outer bound.</summary>
internal static class UploadBudget
{
    internal const long FloorBytesPerSecond = 256 * 1024;
    internal static readonly TimeSpan Min = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan Max = TimeSpan.FromSeconds(720);
    internal static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(60);

    internal static TimeSpan ForBytes(long bytes)
    {
        if (bytes <= 0) return Min;
        var seconds = 60 + (double)bytes / FloorBytesPerSecond;
        var budget = TimeSpan.FromSeconds(seconds);
        if (budget < Min) return Min;
        if (budget > Max) return Max;
        return budget;
    }

    /// <summary>Whole background-send token: upload budget
    /// plus cache check (20 s), start command and reports.
    /// Always below PrinterSendGate.StaleAfter.</summary>
    internal static TimeSpan SendTokenForBytes(long bytes) =>
        ForBytes(bytes) + TimeSpan.FromMinutes(4);
}
