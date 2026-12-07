// C3D Print Bridge — daily farm summary (2026.1207.1648,
// CONTRACT.md §F.24).
//
// Once a day the bridge reports a farm summary for the
// dashboard to show each morning: prints finished/failed/
// interrupted, filament used (measured grams only), and
// printer downtime in the last 24 h. Numbers ONLY from what
// the bridge actually recorded — no estimates presented as
// facts. Counters are fed by the farm monitor (terminal
// reports) and the status tick (offline seconds per printer,
// counted only while the bridge itself is running). State is
// persisted to disk (one JSON file) so a restart does not
// lose the day. The report goes out once, after 06:00 local,
// for the day just ended.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed class DailyFarmSummary
{
    private sealed record SummaryState(
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("finished")] int Finished,
        [property: JsonPropertyName("failed")] int Failed,
        [property: JsonPropertyName("interrupted")] int Interrupted,
        [property: JsonPropertyName("filament_used_g")] double FilamentUsedG,
        [property: JsonPropertyName("downtime_minutes")] Dictionary<string, double> DowntimeMinutes,
        [property: JsonPropertyName("reported_for")] string ReportedFor);

    private readonly string _path;
    private SummaryState _state;
    private readonly Dictionary<string, DateTime> _offlineSince = new(StringComparer.OrdinalIgnoreCase);

    public static DailyFarmSummary ForAppDir(string appDir) => new(Path.Combine(appDir, "farm-summary.json"));

    public DailyFarmSummary(string path)
    {
        _path = path;
        _state = Load();
    }

    private SummaryState Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<SummaryState>(File.ReadAllText(_path));
                if (loaded is not null) return loaded;
            }
        }
        catch { /* corrupt: start fresh */ }
        return new SummaryState(Today(), 0, 0, 0, 0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase), "");
    }

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");

    private void Save()
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(_state)); } catch { /* retry next time */ }
    }

    private void RolloverIfNeeded()
    {
        if (_state.Date == Today()) return;
        _state = new SummaryState(Today(), 0, 0, 0, 0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase), _state.ReportedFor);
        Save();
    }

    public void RecordFinished(double? filamentUsedG)
    {
        RolloverIfNeeded();
        _state = _state with { Finished = _state.Finished + 1, FilamentUsedG = _state.FilamentUsedG + (filamentUsedG ?? 0) };
        Save();
    }

    public void RecordFailed()
    {
        RolloverIfNeeded();
        _state = _state with { Failed = _state.Failed + 1 };
        Save();
    }

    public void RecordInterrupted()
    {
        RolloverIfNeeded();
        _state = _state with { Interrupted = _state.Interrupted + 1 };
        Save();
    }

    /// <summary>Accumulate offline seconds per printer from
    /// the live statuses. A printer that stays offline across
    /// ticks accrues the tick gap (capped at 5 min per tick,
    /// so a bridge restart cannot invent downtime). Called
    /// every status tick; never throws.</summary>
    public void Tick(IReadOnlyDictionary<string, PrinterStatus> statuses, DateTime nowUtc)
    {
        RolloverIfNeeded();
        var changed = false;
        foreach (var st in statuses.Values)
        {
            var key = string.IsNullOrWhiteSpace(st.Serial) ? st.Name : st.Serial;
            if (string.IsNullOrWhiteSpace(key)) continue;
            var offline = string.Equals(st.State, "offline", StringComparison.OrdinalIgnoreCase);
            if (offline)
            {
                if (!_offlineSince.TryGetValue(key, out var since))
                {
                    _offlineSince[key] = nowUtc;
                    continue;
                }
                var gap = nowUtc - since;
                if (gap > TimeSpan.Zero && gap <= TimeSpan.FromMinutes(5))
                {
                    var mins = gap.TotalMinutes;
                    _state.DowntimeMinutes.TryGetValue(key, out var have);
                    _state.DowntimeMinutes[key] = have + mins;
                    changed = true;
                }
                _offlineSince[key] = nowUtc;
            }
            else
            {
                _offlineSince.Remove(key);
            }
        }
        if (changed) Save();
    }

    /// <summary>True when yesterday's summary is due: it is
    /// past 06:00 local and yesterday has not been reported
    /// yet. The payload covers the day just ended (the
    /// counters roll over at midnight, so a report sent
    /// after 06:00 describes yesterday).</summary>
    public bool DueForReport(DateTime nowLocal)
    {
        if (nowLocal.Hour < 6) return false;
        var yesterday = nowLocal.AddDays(-1).ToString("yyyy-MM-dd");
        return _state.ReportedFor != yesterday;
    }

    /// <summary>Build yesterday's payload and mark it
    /// reported (the caller sends it; a failed send must
    /// NOT mark it — use MarkReported only after a
    /// successful send).</summary>
    public Dictionary<string, object?> BuildReport(DateTime nowLocal)
    {
        var yesterday = nowLocal.AddDays(-1).ToString("yyyy-MM-dd");
        return new Dictionary<string, object?>
        {
            ["date"] = yesterday,
            ["prints_finished"] = _state.Finished,
            ["prints_failed"] = _state.Failed,
            ["prints_interrupted"] = _state.Interrupted,
            ["filament_used_g"] = Math.Round(_state.FilamentUsedG, 1),
            ["printer_downtime_minutes"] = _state.DowntimeMinutes.ToDictionary(
                kv => kv.Key, kv => (object?)Math.Round(kv.Value, 1)),
        };
    }

    public void MarkReported(DateTime nowLocal)
    {
        var yesterday = nowLocal.AddDays(-1).ToString("yyyy-MM-dd");
        _state = _state with { ReportedFor = yesterday };
        Save();
    }
}
