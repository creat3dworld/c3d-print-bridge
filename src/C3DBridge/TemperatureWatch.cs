// TEMPERATURE WATCH (Bridge V2b, 2026.1207, CONTRACT.md §F.41).
//
// Nozzle / bed temperature outside its safe band while printing
// -> pause + alert. This is a SECOND layer under the printer's
// own safety (the printer's thermal runaway protection still
// owns the real fault); the bridge pauses early and says why.
//
// Thresholds come from the PRINTER's own live report, never
// hardcoded guesses: each watched channel compares the live
// temperature against the live TARGET temperature from the same
// status tick (Bambu: nozzle_target_temper / bed_target_temper
// in the push report; U1: the Moonraker heater targets the
// Worker overlays). The band is target ±15% with a ±10 °C
// floor — for a 200 °C nozzle target the band is ±30 °C; for a
// 60 °C bed target 15% is ±9 °C, so the floor lifts it to
// ±10 °C. The exact band for a breach is reported with the
// alert, so the numbers are always visible.
//
// Two guards against false pauses, both recorded here:
// 1. HEAT-UP: a channel only arms once it has been observed
//    IN band during this print. A nozzle ramping from room
//    temperature to target is far below target — without the
//    arming rule every print would breach at start.
// 2. SUSTAIN: a breach must hold for 2 minutes before the
//    pause fires. A one-tick dip (a fan gust, a noisy read)
//    never pauses a print.
// A channel whose target is 0 (not heating, per the protocol
// docs — sent as reported, never mapped to null) is not
// watched; a channel whose live temperature is not reported
// is not watched. A target change mid-print (a temp tower, a
// filament change) re-arms the channel: it must be seen in
// band at the new target before it can breach again.
//
// Pure logic — the pause call and the dashboard report live in
// the FarmPoller.

namespace C3DBridge;

public sealed record TempChannel(string Name, double? Live, double? Target);

public static class TemperatureWatch
{
    /// <summary>Band half-width as a fraction of target.</summary>
    public const double BandPercent = 0.15;

    /// <summary>Band half-width floor in °C (a low target's
    /// 15% would be a hair-trigger band).</summary>
    public const double BandFloorC = 10.0;

    /// <summary>Seconds a breach must hold before the pause
    /// fires.</summary>
    public const int SustainSeconds = 120;

    /// <summary>Half-width of the safe band around a target,
    /// in °C: max(15% of target, 10 °C).</summary>
    public static double BandFor(double target) =>
        Math.Max(Math.Abs(target) * BandPercent, BandFloorC);

    /// <summary>True when a live temperature is inside its
    /// target's band. Null live or a non-positive target is
    /// never in band (the channel is not watched at all).</summary>
    public static bool InBand(double? live, double? target) =>
        live is double l && target is double t && t > 0 &&
        Math.Abs(l - t) <= BandFor(t);
}

/// <summary>Per-job temperature-watch state. One instance lives
/// on the FarmPoller; a job is forgotten when it ends.</summary>
public sealed class TemperatureWatchStore
{
    private sealed record ChannelState(bool Armed, long? BreachSinceUnix, double? Target);
    private readonly Dictionary<string, Dictionary<string, ChannelState>> _jobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Evaluate one tick's channels for a job.
    /// Returns (verdict, breached channel names, armed channel
    /// names). Verdict is "breach" only when a channel has been
    /// out of band for SustainSeconds; "watching" when at least
    /// one channel is armed but none has breached; "ok" when
    /// no channel is armed (still heating up, or nothing is
    /// being watched).</summary>
    public (string Verdict, IReadOnlyList<string> Breached, IReadOnlyList<string> Armed) Evaluate(
        string jobId, IReadOnlyList<TempChannel> channels, long nowUnix)
    {
        if (!_jobs.TryGetValue(jobId, out var states))
            _jobs[jobId] = states = new Dictionary<string, ChannelState>(StringComparer.OrdinalIgnoreCase);
        var breached = new List<string>();
        var armed = new List<string>();
        foreach (var ch in channels)
        {
            var name = (ch.Name ?? "").Trim();
            if (name.Length == 0) continue;
            states.TryGetValue(name, out var prev);
            // A target change re-arms the channel from scratch:
            // the sustain clock from the old target never
            // carries over (a new target means a new ramp, and
            // an old breach-since would fire instantly).
            var targetChanged = prev?.Target is double prevT && ch.Target is double curT && Math.Abs(prevT - curT) > 0.001;
            var prevArmed = !targetChanged && (prev?.Armed ?? false);
            var prevSince = targetChanged ? null : prev?.BreachSinceUnix;
            if (ch.Target is not double t || t <= 0 || ch.Live is not double)
            {
                // Not heating, or not reported: unwatched.
                // A re-heat later re-arms from scratch.
                states[name] = new ChannelState(false, null, ch.Target);
                continue;
            }
            if (TemperatureWatch.InBand(ch.Live, ch.Target))
            {
                states[name] = new ChannelState(true, null, ch.Target);
                armed.Add(name);
                continue;
            }
            // Out of band.
            if (!prevArmed)
            {
                // Never seen in band at this target (still
                // ramping, or the target just changed): not a
                // breach, and the channel stays unarmed.
                states[name] = new ChannelState(false, null, ch.Target);
                continue;
            }
            armed.Add(name);
            var since = prevSince ?? nowUnix;
            states[name] = new ChannelState(true, since, ch.Target);
            if (nowUnix - since >= TemperatureWatch.SustainSeconds)
                breached.Add(name);
        }
        var verdict = breached.Count > 0 ? "breach" : armed.Count > 0 ? "watching" : "ok";
        return (verdict, breached, armed);
    }

    /// <summary>Band + target for a breached channel, for the
    /// alert text. Null when the channel is not currently
    /// breached (the caller evaluates first).</summary>
    public void Forget(string jobId)
    {
        if (!string.IsNullOrWhiteSpace(jobId)) _jobs.Remove(jobId);
    }
}
