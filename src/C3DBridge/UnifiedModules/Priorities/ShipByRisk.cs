// Internal preview module. Dummy data only; no live order/dashboard contact.
namespace C3DBridge.PrioritiesPreview;

public sealed record ShipByJob(string Id, DateTimeOffset ShipBy, DateTimeOffset CarrierCutoff,
    double QueueMinutes, double PrintMinutes, double PackMinutes, bool PrinterHealthy,
    bool MaterialReady, bool SliceReady, bool LabelReady);
public sealed record ShipByRisk(string Id, int Score, string Level, IReadOnlyList<string> Reasons,
    double SlackMinutes);

public static class ShipByRiskEngine
{
    public static ShipByRisk Score(ShipByJob j, DateTimeOffset now)
    {
        var deadline = j.ShipBy < j.CarrierCutoff ? j.ShipBy : j.CarrierCutoff;
        var needed = j.QueueMinutes + j.PrintMinutes + j.PackMinutes;
        var slack = (deadline - now).TotalMinutes - needed;
        var reasons = new List<string>(); var score = 0;
        if (slack < 0) { score += 60; reasons.Add("Will miss ship-by/carrier cutoff at current queue and print time."); }
        else if (slack < 60) { score += 35; reasons.Add("Less than one hour of slack before cutoff."); }
        else if (slack < 240) { score += 15; reasons.Add("Less than four hours of slack before cutoff."); }
        if (!j.PrinterHealthy) { score += 20; reasons.Add("Assigned printer is not healthy."); }
        if (!j.MaterialReady) { score += 15; reasons.Add("Material is not ready or reserved."); }
        if (!j.SliceReady) { score += 10; reasons.Add("Slice is not proven ready."); }
        if (!j.LabelReady) { score += 5; reasons.Add("Label is not ready."); }
        if (reasons.Count == 0) reasons.Add("On track with healthy printer, material, slice, and label.");
        score = Math.Clamp(score, 0, 100);
        var level = score >= 60 ? "breach" : score >= 35 ? "high" : score >= 15 ? "watch" : "ok";
        return new(j.Id, score, level, reasons, Math.Round(slack, 1));
    }
    public static IReadOnlyList<ShipByRisk> SortByBreachRisk(IEnumerable<ShipByJob> jobs, DateTimeOffset now) =>
        jobs.Select(j => Score(j, now)).OrderByDescending(r => r.Score).ThenBy(r => r.SlackMinutes).ToList();
}
