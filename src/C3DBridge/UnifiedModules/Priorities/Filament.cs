// Internal preview module. Dummy data only.
namespace C3DBridge.PrioritiesPreview;

public sealed record Spool(string Id, string Material, string Color, double GramsRemaining,
    double GramsReserved, string? AmsSlot, double DailyUseGrams);
public sealed record ReservationResult(bool Ok, string Reason, Spool? Updated);

public sealed class FilamentLedger
{
    private readonly Dictionary<string, Spool> _spools;
    public FilamentLedger(IEnumerable<Spool> spools) => _spools = spools.ToDictionary(s => s.Id);
    public IReadOnlyCollection<Spool> Spools => _spools.Values;
    public double Available(string id) => _spools.TryGetValue(id, out var s) ? s.GramsRemaining - s.GramsReserved : 0;

    public ReservationResult Reserve(string spoolId, double grams, double safetyGrams = 10)
    {
        if (!_spools.TryGetValue(spoolId, out var s)) return new(false, "Spool not found.", null);
        if (grams <= 0) return new(false, "Job filament estimate must be positive.", null);
        if (Available(spoolId) < grams + safetyGrams)
            return new(false, $"Runout block: needs {grams:0.#}g + {safetyGrams:0.#}g safety, only {Available(spoolId):0.#}g available.", null);
        var updated = s with { GramsReserved = s.GramsReserved + grams };
        _spools[spoolId] = updated;
        return new(true, "Reserved.", updated);
    }
    public bool Release(string spoolId, double grams, bool consumed)
    {
        if (!_spools.TryGetValue(spoolId, out var s) || grams < 0) return false;
        var reserved = Math.Max(0, s.GramsReserved - grams);
        var remaining = consumed ? Math.Max(0, s.GramsRemaining - grams) : s.GramsRemaining;
        _spools[spoolId] = s with { GramsReserved = reserved, GramsRemaining = remaining };
        return true;
    }
    public double DaysUntilLow(string spoolId, double lowGrams = 150)
    {
        if (!_spools.TryGetValue(spoolId, out var s) || s.DailyUseGrams <= 0) return double.PositiveInfinity;
        return Math.Max(0, (Available(spoolId) - lowGrams) / s.DailyUseGrams);
    }
    public IReadOnlyList<string> LowStockForecast(double withinDays = 7, double lowGrams = 150) =>
        _spools.Values.Where(s => DaysUntilLow(s.Id, lowGrams) <= withinDays)
            .Select(s => $"{s.Material} {s.Color} ({s.Id}) low in {DaysUntilLow(s.Id, lowGrams):0.#} days")
            .ToList();
}
