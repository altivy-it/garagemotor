using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;

namespace GarageMotor.Api.Charging;

/// <summary>
/// Eficiência elétrica (FR-032, T043) com o mesmo motor de intervalos do consumo: marcos consecutivos com bateria cheia
/// do mesmo veículo, energia (Wh) e custo das sessões depois do marco anterior até o que fecha, incluindo as parciais;
/// válido só com distância positiva e odômetro não decrescente. km/kWh com duas casas, sem float.
/// </summary>
public static class ChargingEfficiencyService
{
    public const string Kind = "electric";

    public static MeasurePoint ToPoint(ElectricCharge charge)
    {
        ArgumentNullException.ThrowIfNull(charge);
        return new(charge.Id, charge.VehicleId, charge.OccurredOn, charge.OdometerKm, charge.FullAtEnd, Kind, charge.EnergyWh, charge.AmountMinor);
    }

    public static IntervalTotals Measure(IEnumerable<ElectricCharge> charges, ExpenseFilter filter)
    {
        ArgumentNullException.ThrowIfNull(charges);
        return ConsumptionService.Measure(charges.Where(charge => charge.State == "active").Select(ToPoint), filter);
    }

    /// <summary>km/kWh dos intervalos válidos: distância × 1000 ÷ Wh; null sem intervalo válido.</summary>
    public static string? EfficiencyKmPerKwh(IntervalTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        return totals.AnyValid ? ConsumptionService.FormatPerUnit(totals) : null;
    }
}
