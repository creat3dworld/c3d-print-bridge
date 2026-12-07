// C3D Print Bridge — offline alert tracker (2026.1207.1648,
// CONTRACT.md §F.19).
//
// A printer silent for 10 minutes gets ONE offline alert
// per episode; the alert clears with a back_online event
// when the printer reconnects. A flapping printer (live
// again within 10 minutes) never alerts. The silence clock
// seeds from the last-known store, so a bridge restart
// does not reset it. Pure logic: the tracker emits alert
// objects; the Worker reports them and calls Confirm on a
// successful delivery. An unconfirmed alert is re-emitted
// at most every 10 minutes (the dashboard endpoint may be
// in a deploy window) — bounded, never per-tick spam. A
// back_online is only emitted when the offline alert was
// CONFIRMED: the dashboard never learns of an episode it
// was never told started.

namespace C3DBridge;

/// <summary>One alert event for POST farm/printer-alert
/// (contract §F.19/§F.26). Event is "offline" (silent 10
/// min), "back_online" (reconnected), or "bed_occupied"
/// (finished print still on the bed after 30 min).
/// JobId is set only for bed_occupied.</summary>
public sealed record PrinterAlert(
    string Serial, string PrinterName, string PrinterType, string Event,
    long LastSeenUnix, int SilenceMinutes, string? JobId = null);

public sealed class OfflineAlertTracker
{
    public const int SilenceMinutesThreshold = 10;
    private const int ReEmitMinutes = 10;

    private sealed class Episode
    {
        public DateTime LastLiveUtc;
        public bool Alerted;
        public bool AlertConfirmed;
        public DateTime LastEmittedUtc;
    }

    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Seed the silence clock from the persisted
    /// last-known store (serial → last-seen time), so a
    /// bridge restart does not reset a silence that began
    /// before it.</summary>
    public void Seed(IReadOnlyDictionary<string, DateTime> lastSeenBySerial)
    {
        foreach (var (serial, lastSeen) in lastSeenBySerial)
        {
            if (!_episodes.ContainsKey(serial))
                _episodes[serial] = new Episode { LastLiveUtc = lastSeen };
        }
    }

    /// <summary>Tick against the live statuses. Returns the
    /// alerts to report now (usually empty). Never throws.</summary>
    public IReadOnlyList<PrinterAlert> Tick(IReadOnlyDictionary<string, PrinterStatus> statuses, DateTime nowUtc)
    {
        var alerts = new List<PrinterAlert>();
        try
        {
            foreach (var st in statuses.Values)
            {
                var key = string.IsNullOrWhiteSpace(st.Serial) ? st.Name : st.Serial;
                if (string.IsNullOrWhiteSpace(key)) continue;
                var live = !string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase);
                if (live)
                {
                    if (_episodes.TryGetValue(key, out var ep))
                    {
                        if (ep.Alerted && ep.AlertConfirmed)
                        {
                            alerts.Add(new PrinterAlert(st.Serial, st.Name, st.Type, "back_online",
                                new DateTimeOffset(ep.LastLiveUtc).ToUnixTimeSeconds(), 0));
                        }
                        _episodes.Remove(key);
                    }
                    continue;
                }
                if (!_episodes.TryGetValue(key, out var episode))
                {
                    episode = new Episode { LastLiveUtc = nowUtc };
                    _episodes[key] = episode;
                }
                var silence = nowUtc - episode.LastLiveUtc;
                if (silence < TimeSpan.FromMinutes(SilenceMinutesThreshold)) continue;
                if (episode.Alerted && episode.AlertConfirmed) continue;
                if (episode.Alerted && nowUtc - episode.LastEmittedUtc < TimeSpan.FromMinutes(ReEmitMinutes)) continue;
                episode.Alerted = true;
                episode.AlertConfirmed = false;
                episode.LastEmittedUtc = nowUtc;
                alerts.Add(new PrinterAlert(st.Serial, st.Name, st.Type, "offline",
                    new DateTimeOffset(episode.LastLiveUtc).ToUnixTimeSeconds(),
                    (int)silence.TotalMinutes));
            }
        }
        catch { /* never fault the tick */ }
        return alerts;
    }

    /// <summary>Mark an alert as delivered, so it is not
    /// re-emitted. Call only after the dashboard accepted
    /// the report. A back_online needs no confirm — its
    /// episode is already gone.</summary>
    public void Confirm(PrinterAlert alert)
    {
        if (!string.Equals(alert.Event, "offline", StringComparison.OrdinalIgnoreCase)) return;
        var key = string.IsNullOrWhiteSpace(alert.Serial) ? alert.PrinterName : alert.Serial;
        if (_episodes.TryGetValue(key, out var episode) && episode.Alerted)
            episode.AlertConfirmed = true;
    }
}
