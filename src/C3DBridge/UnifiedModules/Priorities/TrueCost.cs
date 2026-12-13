// Internal preview module. Dummy data only; reconcile with partly-live cost/ROI before product use.
namespace C3DBridge.PrioritiesPreview;

public sealed record CostInputs(decimal SalePrice, double FilamentGrams, decimal FilamentCostPerKg,
    double EnergyKwh, decimal EnergyCostPerKwh, double MachineMinutes, decimal MachineCostPerHour,
    decimal LabelCost, decimal PackagingCost, decimal MarketplaceFeePercent, decimal PaymentFee);
public sealed record CostResult(decimal Filament, decimal Energy, decimal Machine, decimal Fees,
    decimal TotalCost, decimal Margin, bool Losing, string Verdict);

public static class TrueCost
{
    public static CostResult Calculate(CostInputs i)
    {
        var filament = Round((decimal)i.FilamentGrams / 1000m * i.FilamentCostPerKg);
        var energy = Round((decimal)i.EnergyKwh * i.EnergyCostPerKwh);
        var machine = Round((decimal)i.MachineMinutes / 60m * i.MachineCostPerHour);
        var fees = Round(i.SalePrice * i.MarketplaceFeePercent / 100m + i.PaymentFee);
        var total = filament + energy + machine + i.LabelCost + i.PackagingCost + fees;
        var margin = Round(i.SalePrice - total);
        var losing = margin < 0;
        return new(filament, energy, machine, fees, Round(total), margin, losing,
            losing ? $"Losing job named pre-dispatch: margin {margin:C}." : $"Margin {margin:C} before labour/tax.");
    }
    private static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
