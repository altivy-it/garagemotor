using System.Text.Json;
using GarageMotor.Api.Charging;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using Xunit;

namespace GarageMotor.Tests.Charging;

/// <summary>T043: custo doméstico, validação, leitura estrita do corpo, eficiência e junção do resumo, sem banco.</summary>
public sealed class ChargingUnitTests
{
    private static readonly Guid Ev = Guid.NewGuid();
    private static readonly ElectricChargeInput Home = new(Ev, new DateOnly(2026, 6, 1), 40_000, 20_000, true, "home", null, null);

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(45_500, 89, 4_050)]
    [InlineData(12_345, 102, 1_259)]
    [InlineData(40_000, 89, 3_560)]
    [InlineData(500, 1, 1)]
    [InlineData(400, 1, 0)]
    [InlineData(1_000_000, 999_999_999_999, 999_999_999_999_000)]
    public void HomeCostIsRoundedOnceAwayFromZero(int energyWh, long rate, long expected)
    {
        Assert.Equal(expected, ElectricChargeStore.HomeCostMinor(energyWh, rate));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HomeHasNoAmountPublicNeedsOneCentAndLimitsAreInclusive()
    {
        Assert.Equal(Home with { Station = "Garagem" }, ElectricChargeStore.Normalize(Home with { Station = "  Garagem " }));
        Assert.Equal(Home, ElectricChargeStore.Normalize(Home with { Station = "   " }));
        foreach (var valid in new[]
        {
            Home with { EnergyWh = 1 }, Home with { EnergyWh = 1_000_000 }, Home with { OdometerKm = 0 }, Home with { OdometerKm = 9_999_999 },
            Home with { Source = "public", AmountMinor = 1 }, Home with { Source = "public", AmountMinor = 999_999_999_999 },
        })
        {
            Assert.NotNull(ElectricChargeStore.Normalize(valid));
        }

        foreach (var invalid in new[]
        {
            Home with { VehicleId = null }, Home with { VehicleId = Guid.Empty }, Home with { OccurredOn = null },
            Home with { EnergyWh = 0 }, Home with { EnergyWh = 1_000_001 }, Home with { OdometerKm = -1 }, Home with { OdometerKm = 10_000_000 },
            Home with { FullAtEnd = null }, Home with { Source = null }, Home with { Source = "workplace" }, Home with { AmountMinor = 1 },
            Home with { Source = "public" }, Home with { Source = "public", AmountMinor = 0 }, Home with { Source = "public", AmountMinor = 1_000_000_000_000 },
            Home with { Station = new string('p', 201) },
        })
        {
            Assert.Null(ElectricChargeStore.Normalize(invalid));
        }

        Assert.Null(ElectricChargeStore.Normalize(new ElectricityTariffInput(new DateOnly(2026, 1, 1), 0)));
        Assert.Null(ElectricChargeStore.Normalize(new ElectricityTariffInput(null, 89)));
        Assert.NotNull(ElectricChargeStore.Normalize(new ElectricityTariffInput(new DateOnly(2026, 1, 1), 999_999_999_999)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BodyIsReadWithExactJsonTypes()
    {
        var valid = $$"""{"vehicleId":"{{Ev}}","occurredOn":"2026-06-01","energyWh":40000,"odometerKm":20000,"fullAtEnd":true,"source":"public","station":null,"amountMinor":2500}""";
        Assert.Equal(new ElectricChargeInput(Ev, new DateOnly(2026, 6, 1), 40_000, 20_000, true, "public", null, 2_500), ParseCharge(valid));
        foreach (var invalid in new[]
        {
            valid.Replace("40000", "40000.5", StringComparison.Ordinal),
            valid.Replace("40000", "\"40000\"", StringComparison.Ordinal),
            valid.Replace("2500", "\"2500\"", StringComparison.Ordinal),
            valid.Replace("true", "\"true\"", StringComparison.Ordinal),
            valid.Replace("}", ",\"batteryPercent\":80}", StringComparison.Ordinal),
            valid.Replace("2026-06-01", "01/06/2026", StringComparison.Ordinal),
            "[]",
        })
        {
            Assert.Null(ParseCharge(invalid));
        }

        Assert.Equal(new ElectricityTariffInput(new DateOnly(2026, 1, 1), 89), ParseTariff("""{"effectiveFrom":"2026-01-01","rateMinorPerKwh":89}"""));
        Assert.Null(ParseTariff("""{"effectiveFrom":"2026-01-01","rateMinorPerKwh":8.9}"""));
        Assert.Null(ParseTariff("""{"effectiveFrom":"2026-01-01","rateMinorPerKwh":89,"currency":"BRL"}"""));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EfficiencySumsPartialsBetweenFullMarksAndTheSummaryCombinesBothSources()
    {
        var charges = new[]
        {
            Charge("2026-06-01", 20_000, 40_000, 3_560, true),
            Charge("2026-06-05", 20_150, 10_000, 2_500, false),
            Charge("2026-06-10", 20_400, 30_000, 2_670, true),
        };
        var electric = ChargingEfficiencyService.Measure(charges, ExpenseFilter.None);
        Assert.Equal(("10.00", 400L, 40_000L, 5_170L), (ChargingEfficiencyService.EfficiencyKmPerKwh(electric), electric.DistanceKm, electric.Quantity, electric.CostMinor));
        Assert.Null(ChargingEfficiencyService.EfficiencyKmPerKwh(ChargingEfficiencyService.Measure(charges[..2], ExpenseFilter.None)));
        Assert.Null(ChargingEfficiencyService.EfficiencyKmPerKwh(ChargingEfficiencyService.Measure([charges[0], charges[1] with { State = "voided" }, charges[2] with { State = "voided" }], ExpenseFilter.None)));

        var onlyElectric = SummaryService.Combine(8_730, new Dictionary<string, long>(), IntervalTotals.Empty, electric);
        Assert.Equal(("complete", null, "10.00", "0.1293", 400L, 5_170L), (onlyElectric.Coverage, onlyElectric.ConsumptionKmPerLiter, onlyElectric.EfficiencyKmPerKwh, onlyElectric.CostPerKm, onlyElectric.DistanceKm, onlyElectric.CoveredExpenseMinor));

        var fuel = ConsumptionService.Measure(
            [
                new MeasurePoint(Guid.CreateVersion7(), Guid.NewGuid(), new DateOnly(2026, 6, 1), 50_000, true, "gasoline", 40_000, 24_000),
                new MeasurePoint(Guid.CreateVersion7(), Guid.NewGuid(), new DateOnly(2026, 6, 15), 50_550, true, "gasoline", 50_000, 30_000),
            ],
            ExpenseFilter.None);
        // Pontos de veículos distintos: nenhum intervalo de combustível, e os registros ficam fora de intervalo válido.
        Assert.False(fuel.AnyValid);
        var mixed = SummaryService.Combine(0, new Dictionary<string, long>(), fuel, electric);
        Assert.Equal(("partial", null, "10.00"), (mixed.Coverage, mixed.ConsumptionKmPerLiter, mixed.EfficiencyKmPerKwh));
        Assert.Equal(
            ("unavailable", null, null, null),
            (SummaryService.Combine(0, new Dictionary<string, long>(), IntervalTotals.Empty, IntervalTotals.Empty) is var none
                ? (none.Coverage, none.ConsumptionKmPerLiter, none.EfficiencyKmPerKwh, none.CostPerKm)
                : default));
    }

    private static ElectricCharge Charge(string date, int odometer, int energyWh, long amount, bool full) =>
        new(Guid.CreateVersion7(), Guid.Empty, Ev, DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), energyWh, odometer, full, "home", null, amount, 89, Guid.NewGuid(), DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), "active", 1);

    private static ElectricChargeInput? ParseCharge(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ChargingEndpoints.ParseCharge(document.RootElement);
    }

    private static ElectricityTariffInput? ParseTariff(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ChargingEndpoints.ParseTariff(document.RootElement);
    }
}
