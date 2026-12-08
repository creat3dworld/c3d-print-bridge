// C3D Print Bridge — targeted recovery (Bridge V2a,
// 2026.1207, CONTRACT.md §F.36).
//
// THE RULE (Marlena, Dec 7 2026): if just one printer
// connection dies, restart only that connection — not
// the whole bridge.
//
// WHAT "CONNECTION DIES" MEANS HERE: a printer that
// WAS live this run (the bridge has a last-known state
// for it) is now silent — its status is "offline" with
// an offline reason that names the transport (no_ping /
// port_closed / no_messages), not a printer that was
// never configured or never seen. A printer that never
// reported live has no connection to restart; a printer
// whose reason is "unknown" (verified-but-offline, auth
// refused) is not a transport failure and is left alone
// — restarting a refused login cannot help and would
// hammer the printer.
//
// BACKOFF (recorded): first retry 60 s after the
// silence is noticed, then 5 min, then 15 min; at most
// 3 attempts per episode. A live report resets the
// episode (attempts back to 0). The recovery itself is
// one adapter call — IPrinterAdapter.RecoverConnectionAsync
// — Bambu re-runs its push recovery (AttemptPushRecoveryAsync),
// Snapmaker re-establishes its Moonraker session,
// Generic reports "not supported". The call touches
// ONLY that adapter: no other printer's connection, no
// poll loop restart, no bridge restart — by
// construction, the recovery path holds no reference to
// anything but the one adapter.
//
// Pure decision logic (the caller supplies the offline
// reason + clocks and executes the adapter call).
namespace C3DBridge;

/// <summary>The recovery decision for one printer.</summary>
public sealed record TargetedRecoveryDecision
{
    /// <summary>"recover" (attempt now), "wait" (backoff
    /// not elapsed), or "give_up" (attempts exhausted —
    /// the printer stays offline and the dashboard's
    /// offline alert is the record).</summary>
    public required string Action { get; init; }
    public required string Reason { get; init; }
}

public sealed class TargetedRecovery
{
    /// <summary>Backoff between attempts, by attempt
    /// number (0-based): 60 s, 5 min, 15 min.</summary>
    public static readonly TimeSpan[] Backoff = new[]
    {
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
    };

    /// <summary>Attempts per episode before giving up.</summary>
    public const int MaxAttemptsPerEpisode = 3;

    private sealed record Episode
    {
        public int Attempts { get; init; }
        public DateTime LastAttemptUtc { get; init; }
        public DateTime FirstSilentUtc { get; init; }
    }

    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Decide for one printer, right now.
    /// `wasLiveThisRun` = the bridge has a last-known
    /// state for it; `offlineReason` is the classifier's
    /// word ("" = not yet classified). A live report
    /// resets the episode — call Reset(printerKey) from
    /// the status loop whenever the printer reports live.</summary>
    public TargetedRecoveryDecision Decide(
        string printerKey, bool wasLiveThisRun, string offlineReason, DateTime nowUtc)
    {
        if (!wasLiveThisRun)
            return new TargetedRecoveryDecision
            {
                Action = "wait",
                Reason = $"Printer '{printerKey}' was never live this run — there is no connection to restart.",
            };
        if (!IsTransportReason(offlineReason))
            return new TargetedRecoveryDecision
            {
                Action = "wait",
                Reason = $"Printer '{printerKey}' is offline with reason '{offlineReason}' — not a transport failure, so a connection restart cannot help.",
            };
        var ep = _episodes.TryGetValue(printerKey, out var e) ? e : null;
        if (ep is null)
        {
            _episodes[printerKey] = new Episode { Attempts = 0, LastAttemptUtc = DateTime.MinValue, FirstSilentUtc = nowUtc };
            return new TargetedRecoveryDecision
            {
                Action = "recover",
                Reason = $"Printer '{printerKey}' went silent ({offlineReason}); restarting only its connection (attempt 1 of {MaxAttemptsPerEpisode}).",
            };
        }
        if (ep.Attempts >= MaxAttemptsPerEpisode)
            return new TargetedRecoveryDecision
            {
                Action = "give_up",
                Reason = $"Printer '{printerKey}' stayed silent after {MaxAttemptsPerEpisode} connection restarts; giving up on this episode — the offline alert is the record, and a live report resets the count.",
            };
        // The gap AFTER attempt N is Backoff[N - 1]:
        // 60 s after attempt 1, 5 min after attempt 2.
        // (Backoff is 0-based by the gap number, not the
        // attempt count — indexing by Attempts skipped the
        // 60 s gap entirely.)
        var backoff = Backoff[Math.Min(Math.Max(ep.Attempts - 1, 0), Backoff.Length - 1)];
        if (nowUtc - ep.LastAttemptUtc < backoff)
            return new TargetedRecoveryDecision
            {
                Action = "wait",
                Reason = $"Printer '{printerKey}' is in recovery backoff ({backoff.TotalMinutes:0.#} min between attempts); next attempt after the wait.",
            };
        return new TargetedRecoveryDecision
        {
            Action = "recover",
            Reason = $"Printer '{printerKey}' is still silent ({offlineReason}); restarting only its connection (attempt {ep.Attempts + 1} of {MaxAttemptsPerEpisode}).",
        };
    }

    /// <summary>Record that an attempt was made (call
    /// it when the adapter call is issued, whatever its
    /// outcome — a failed attempt still counts, or the
    /// bridge would hammer a dead printer).</summary>
    public void NoteAttempt(string printerKey, DateTime nowUtc)
    {
        var ep = _episodes.TryGetValue(printerKey, out var e) ? e
            : new Episode { Attempts = 0, LastAttemptUtc = DateTime.MinValue, FirstSilentUtc = nowUtc };
        _episodes[printerKey] = ep with { Attempts = ep.Attempts + 1, LastAttemptUtc = nowUtc };
    }

    /// <summary>A live report resets the episode.</summary>
    public void Reset(string printerKey) => _episodes.Remove(printerKey);

    /// <summary>Only transport reasons qualify: the
    /// printer stopped answering (no ping, port closed,
    /// port open but no messages). "unknown" (auth
    /// refused, verified-but-offline) and "" (not yet
    /// classified) never qualify.</summary>
    public static bool IsTransportReason(string? offlineReason) =>
        (offlineReason ?? "").Trim() is "no_ping" or "port_closed" or "no_messages";
}
