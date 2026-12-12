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

    /// <summary>Atomically claim the one in-flight send slot
    /// for a printer. True = claimed (or already held by
    /// this same job). False = another job holds it;
    /// holder names it for the exact hold reason.</summary>
    internal static bool TryClaim(string printer, string jobId, out string holder)
    {
        holder = "";
        if (string.IsNullOrWhiteSpace(printer)) return true;
        var now = DateTime.UtcNow;
        while (true)
        {
            var fresh = new Claim(jobId, now);
            if (Claims.TryAdd(printer, fresh)) return true;
            if (!Claims.TryGetValue(printer, out var existing)) continue;
            if (string.Equals(existing.JobId, jobId, StringComparison.OrdinalIgnoreCase))
                return true;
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

    /// <summary>Release only this job's own claim — a late
    /// finally from a stolen/expired send never frees the
    /// next job's slot.</summary>
    internal static void Release(string printer, string jobId)
    {
        if (string.IsNullOrWhiteSpace(printer)) return;
        if (Claims.TryGetValue(printer, out var existing)
            && string.Equals(existing.JobId, jobId, StringComparison.OrdinalIgnoreCase))
            Claims.TryRemove(new KeyValuePair<string, Claim>(printer, existing));
    }

    internal static string? Holder(string printer) =>
        Claims.TryGetValue(printer, out var c) ? c.JobId : null;

    /// <summary>Drop-all & reset: force-clear one printer's
    /// claim (or all when printer empty) regardless of holder.
    /// The dropped send's finally Release is job-checked and
    /// cannot free a later claim.</summary>
    internal static void ForceClear(string? printer)
    {
        if (string.IsNullOrWhiteSpace(printer)) { Claims.Clear(); return; }
        Claims.TryRemove(printer, out _);
    }

    // Test seam: harness isolation between cases.
    internal static void ClearForTest() => Claims.Clear();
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
