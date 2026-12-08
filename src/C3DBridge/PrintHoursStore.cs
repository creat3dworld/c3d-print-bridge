// C3D Print Bridge — print-hours store (Bridge V2a,
// 2026.1207, CONTRACT.md §F.30).
//
// WHAT IT IS: accumulated printing time per printer,
// persisted (print-hours.json next to
// bridge-config.json) so a bridge restart never loses
// the count. One source of truth for two V2 features:
// wear leveling (§F.30 — prefer the eligible printer
// with the fewest hours) and maintenance hours (§F.44,
// V2b — the dashboard decides due-ness from these
// hours).
//
// HOW HOURS ARE COUNTED (accumulated basis): every
// status tick, each printer reporting "printing" gains
// the time since the last tick for that printer,
// bounded to the tick interval + 60 seconds (a long
// gap — bridge restart, status stall — never credits
// hours the bridge did not observe). A printer that
// reports anything else gains nothing. This is an
// ACCUMULATED count since this bridge started tracking
// it, not the printer's lifetime odometer: Bambu's MQTT
// report carries no lifetime counter, so the bridge
// cannot know hours printed before it was installed.
// The status push says so (`print_hours_basis:
// "accumulated"`); the U1's Moonraker history totals
// carry a real lifetime figure and override the basis
// to "printer_total" (V2b, MaintenanceHours).
//
// Never throws. Never guesses a starting value: a
// printer with no record starts at 0 hours ACCUMULATED
// — the basis label, not the number, carries the
// honesty (0 accumulated ≠ 0 lifetime).
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

public sealed record PrinterHours
{
    [JsonPropertyName("hours")] public double Hours { get; init; }
    [JsonPropertyName("jobs")] public int Jobs { get; init; }
    [JsonPropertyName("basis")] public string Basis { get; init; } = "accumulated";
    [JsonPropertyName("updated_unix")] public long UpdatedUnix { get; init; }
}

public sealed class PrintHoursStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan MinSaveInterval = TimeSpan.FromMinutes(5);
    /// <summary>A tick gap longer than this never
    /// credits hours (the bridge was not observing).</summary>
    private static readonly TimeSpan MaxCreditableGap = TimeSpan.FromMinutes(10);

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "print-hours.json");
    public static PrintHoursStore ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private readonly string _path;
    private readonly Dictionary<string, PrinterHours> _hours = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastPrintingTick = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;

    public PrintHoursStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, PrinterHours>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _hours[k] = v;
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
    }

    public PrinterHours Get(string printerKey) =>
        _hours.TryGetValue(printerKey, out var h) ? h : new PrinterHours { Hours = 0, Jobs = 0, Basis = "accumulated" };

    public double Hours(string printerKey) => Get(printerKey).Hours;

    /// <summary>Record one finished job on a printer
    /// (the jobs counter). Called by the farm monitor's
    /// finish branch — a job that never confirmed started
    /// is not a completed job and is never counted.</summary>
    public void RecordFinishedJob(string printerKey, DateTime now)
    {
        var cur = Get(printerKey);
        _hours[printerKey] = cur with
        {
            Jobs = cur.Jobs + 1,
            UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
        };
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>Set a printer-reported lifetime figure
    /// (U1 Moonraker history totals, V2b). Overwrites
    /// the accumulated count and flips the basis to
    /// "printer_total" — the printer's own odometer
    /// replaces the bridge's accumulation, never adds
    /// to it (adding would double-count).</summary>
    public void SetPrinterTotal(string printerKey, double hours, int jobs, DateTime now)
    {
        if (hours < 0 || jobs < 0) return;
        _hours[printerKey] = new PrinterHours
        {
            Hours = hours, Jobs = jobs, Basis = "printer_total",
            UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
        };
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>Accumulate one status tick. `printingKeys`
    /// are the printer keys reporting "printing" right
    /// now. Each printing printer gains the time since
    /// its last printing tick; a gap longer than 10
    /// minutes credits NOTHING (the bridge was not
    /// observing — the printer may have finished long
    /// before — so the time is never invented; the field
    /// comment on MaxCreditableGap states the same rule).
    /// A printer that stops printing drops its tick clock
    /// (its next print starts a fresh interval). Pure
    /// except for the throttled save.</summary>
    public void Tick(IReadOnlyCollection<string> printingKeys, DateTime now)
    {
        var printing = new HashSet<string>(printingKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var key in printing)
        {
            if (_lastPrintingTick.TryGetValue(key, out var last))
            {
                var gap = now - last;
                if (gap > TimeSpan.Zero && gap <= MaxCreditableGap)
                {
                    var cur = Get(key);
                    _hours[key] = cur with
                    {
                        Hours = cur.Hours + gap.TotalHours,
                        UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
                    };
                    _dirty = true;
                }
            }
            _lastPrintingTick[key] = now;
        }
        foreach (var key in _lastPrintingTick.Keys.ToList())
            if (!printing.Contains(key))
                _lastPrintingTick.Remove(key);
        SaveIfDue(now);
    }

    public void SaveNow() => Save(force: true);

    private void SaveIfDue(DateTime now)
    {
        if (!_dirty) return;
        if (now - _lastSaveUtc < MinSaveInterval) return;
        Save(force: true);
    }

    private void Save(bool force)
    {
        if (!_dirty && !force) return;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(_hours, JsonOptions));
            _dirty = false;
            _lastSaveUtc = DateTime.UtcNow;
        }
        catch { /* never throws */ }
    }
}
