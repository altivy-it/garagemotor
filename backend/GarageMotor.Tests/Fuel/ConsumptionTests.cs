using System.Text.Json;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using Xunit;

namespace GarageMotor.Tests.Fuel;

/// <summary>T037: cálculo de consumo e leitura estrita do corpo, sem banco.</summary>
public sealed class ConsumptionTests
{
    private static readonly Guid Car = Guid.NewGuid();
    private static readonly Guid Moto = Guid.NewGuid();

    private static FuelRecord Record(string date, int odometer, int volumeMl, long amount, bool full = true, string fuel = "gasoline", Guid? vehicle = null, string state = "active") =>
        new(Guid.CreateVersion7(), Guid.Empty, vehicle ?? Car, DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), odometer, volumeMl, amount, fuel, full, null, null, Guid.NewGuid(), DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), state, 1);

    private static ConsumptionResult Calculate(ExpenseFilter? filter = null, params FuelRecord[] records) =>
        ConsumptionService.Calculate(records, filter ?? ExpenseFilter.None);

    [Fact]
    [Trait("Category", "Unit")]
    public void FullToFullGivesElevenKmPerLiterAndCostInReaisPerKm()
    {
        var result = Calculate(null, Record("2026-02-01", 100_000, 40_000, 24_000), Record("2026-02-15", 100_550, 50_000, 30_000));
        Assert.Equal(new ConsumptionResult("complete", "11.00", "0.5455", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 15), 550, 30_000), result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PartialsAreSummedAndAnOpenTailIsPartialNeverComplete()
    {
        var a = Record("2026-02-01", 100_000, 40_000, 24_000);
        var b = Record("2026-02-15", 100_550, 50_000, 30_000);
        var p1 = Record("2026-03-01", 100_750, 20_000, 12_000, full: false);
        var p2 = Record("2026-03-10", 100_950, 15_000, 9_000, full: false);
        Assert.Equal(("partial", "11.00"), (Calculate(null, a, b, p1, p2).Coverage, Calculate(null, a, b, p1, p2).ConsumptionKmPerLiter));
        var c = Record("2026-03-20", 101_250, 25_000, 15_000);
        Assert.Equal(new ConsumptionResult("complete", "11.36", "0.5280", new DateOnly(2026, 2, 1), new DateOnly(2026, 3, 20), 1_250, 66_000), Calculate(null, c, p2, a, p1, b));
        Assert.Equal(("complete", "11.67", "0.5143", 700L), Pick(Calculate(new ExpenseFilter(new DateOnly(2026, 2, 15), null, null), a, b, p1, p2, c)));
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(new ExpenseFilter(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), null), a, b, p1, p2, c));
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, p1, p2));
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, a));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DistinctFuelsZeroDistanceAndRegressionInvalidateIntervals()
    {
        var g1 = Record("2026-04-01", 100_000, 45_000, 27_000);
        var g2 = Record("2026-04-10", 100_500, 50_000, 30_000);
        var e1 = Record("2026-04-20", 100_900, 50_000, 22_500, fuel: "ethanol");
        var e2 = Record("2026-04-30", 101_250, 50_000, 22_500, fuel: "ethanol");
        Assert.Equal(new ConsumptionResult("partial", null, "0.6176", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), 850, 52_500), Calculate(null, g1, g2, e1, e2));
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, Record("2026-05-01", 50_000, 40_000, 1), Record("2026-05-02", 50_000, 5_000, 1)));
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, Record("2026-05-01", 20_000, 40_000, 1), Record("2026-05-05", 20_200, 10_000, 1, full: false, fuel: "ethanol"), Record("2026-05-09", 20_500, 30_000, 1)));

        // Regressivo justificado: o intervalo que o contém é inválido, mas o anterior continua.
        var a = Record("2026-01-01", 100_000, 40_000, 24_000);
        var b = Record("2026-01-20", 100_550, 50_000, 30_000);
        var regressive = Record("2026-01-25", 100_500, 55_000, 33_000);
        Assert.Equal(("partial", "11.00", "0.5455", 550L), Pick(Calculate(null, a, b, regressive)));
        var dip = Record("2026-01-10", 99_000, 10_000, 1, full: false);
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, a, dip, b));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void VoidedRecordsAreIgnoredAndVehiclesAreSeparateSequences()
    {
        var a = Record("2026-06-01", 100_000, 40_000, 24_000);
        var b = Record("2026-06-15", 100_550, 50_000, 30_000);
        Assert.Equal(ConsumptionResult.Unavailable, Calculate(null, a, b with { State = "voided" }));
        var m1 = Record("2026-06-02", 10_000, 10_000, 6_000, vehicle: Moto);
        var m2 = Record("2026-06-10", 10_300, 10_000, 6_000, vehicle: Moto);
        Assert.Equal(new ConsumptionResult("complete", "14.17", "0.4235", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 15), 850, 36_000), Calculate(null, a, m1, b, m2));
        Assert.Equal(("complete", "30.00", "0.2000", 300L), Pick(Calculate(new ExpenseFilter(null, null, Moto), a, m1, b, m2)));
        Assert.Equal("0.0000", Calculate(null, Record("2026-01-01", 0, 1, 1), Record("2026-01-02", 9_999_999, 1, 1)).CostPerKm);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BodyIsReadWithExactJsonTypesAndOptionalTextMayBeNull()
    {
        var vehicle = Guid.NewGuid();
        var valid = $$"""{"vehicleId":"{{vehicle}}","occurredOn":"2026-02-15","odometerKm":100550,"volumeMl":50000,"amountMinor":30000,"fuel":"gasoline","fullTank":true,"station":null,"historicalReason":"Painel"}""";
        Assert.Equal(new FuelInput(vehicle, new DateOnly(2026, 2, 15), 100_550, 50_000, 30_000, "gasoline", true, null, "Painel"), Parse(valid));
        Assert.Equal(new FuelInput(vehicle, null, null, null, null, null, false, null, null), Parse($$"""{"vehicleId":"{{vehicle}}","fullTank":false}"""));
        foreach (var invalid in new[]
        {
            valid.Replace("100550", "\"100550\"", StringComparison.Ordinal),
            valid.Replace("50000", "50000.5", StringComparison.Ordinal),
            valid.Replace("30000", "\"30000\"", StringComparison.Ordinal),
            valid.Replace("true", "\"true\"", StringComparison.Ordinal),
            valid.Replace("100550", "3000000000", StringComparison.Ordinal),
            valid.Replace("\"station\":null", "\"station\":1", StringComparison.Ordinal),
            valid.Replace("2026-02-15", "15/02/2026", StringComparison.Ordinal),
            valid.Replace("}", ",\"liters\":50}", StringComparison.Ordinal),
            "[]",
        })
        {
            Assert.Null(Parse(invalid));
        }
    }

    private static FuelInput? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return FuelEndpoints.ParseInput(document.RootElement);
    }

    private static (string Coverage, string? Consumption, string? Cost, long? Distance) Pick(ConsumptionResult result) =>
        (result.Coverage, result.ConsumptionKmPerLiter, result.CostPerKm, result.DistanceKm);
}
