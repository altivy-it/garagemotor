using GarageMotor.Api.Expenses;
using GarageMotor.Api.Infrastructure;

namespace GarageMotor.Api.Fuel;

/// <summary>Indicadores de consumo com cobertura explícita; números só de intervalos válidos.</summary>
public sealed record ConsumptionResult(
    string Coverage,
    string? ConsumptionKmPerLiter,
    string? CostPerKm,
    DateOnly? CoveredFrom,
    DateOnly? CoveredTo,
    long? DistanceKm,
    long? CoveredExpenseMinor)
{
    public static ConsumptionResult Unavailable { get; } = new(ConsumptionService.Unavailable, null, null, null, null, null, null);
}

/// <summary>Ponto de medição: marco (tanque cheio ou bateria cheia), tipo comparável, quantidade (mL ou Wh) e custo.</summary>
public sealed record MeasurePoint(Guid Id, Guid VehicleId, DateOnly Date, int OdometerKm, bool Mark, string Kind, long Quantity, long CostMinor);

/// <summary>Somas dos intervalos válidos e sinais de cobertura de uma fonte de medição.</summary>
public sealed record IntervalTotals(
    bool AnyValid,
    bool AnyInvalid,
    bool AnyUncovered,
    int DistinctKinds,
    long DistanceKm,
    long Quantity,
    long CostMinor,
    DateOnly? CoveredFrom,
    DateOnly? CoveredTo)
{
    public static IntervalTotals Empty { get; } = new(false, false, false, 0, 0, 0, 0, null, null);
}

/// <summary>
/// Consumo (FR-011/FR-012, T037), calculado em decimal sobre os abastecimentos ativos, sem float.
/// <list type="bullet">
/// <item>Sequência por veículo: data, odômetro e id. Intervalo: dois tanques cheios consecutivos A e B; volume e custo
/// são os dos registros depois de A até B, inclusive (parciais somados).</item>
/// <item>Válido somente com distância B−A maior que zero, odômetro não decrescente dentro do intervalo e o mesmo
/// combustível em todos os registros, incluindo A. Leitura regressiva, mesmo justificada, invalida o intervalo.</item>
/// <item>No período, um intervalo conta quando A e B estão em [from, to]. Cobertura "unavailable" sem intervalo válido;
/// "complete" quando todo abastecimento do escopo pertence a um intervalo válido, nenhum intervalo do escopo é inválido
/// e os válidos usam um só combustível; "partial" nos demais casos.</item>
/// <item>km/l com duas casas e custo/km em reais com quatro, arredondados para longe do zero; com combustíveis distintos
/// entre intervalos válidos, km/l é null (não comparável) e o custo/km continua calculado.</item>
/// </list>
/// </summary>
public static class ConsumptionService
{
    public const string Unavailable = "unavailable";
    public const string Partial = "partial";
    public const string Complete = "complete";
    public const int ConsumptionScale = 2;
    public const int CostScale = 4;

    public static ConsumptionResult Calculate(IEnumerable<FuelRecord> records, ExpenseFilter filter)
    {
        ArgumentNullException.ThrowIfNull(records);
        var totals = Measure(records.Where(record => record.State == "active").Select(ToPoint), filter);
        if (!totals.AnyValid)
        {
            return ConsumptionResult.Unavailable;
        }

        var comparable = totals.DistinctKinds == 1;
        var coverage = comparable && !totals.AnyInvalid && !totals.AnyUncovered ? Complete : Partial;
        var consumption = comparable ? FormatPerUnit(totals) : null;
        var costPerKm = DecimalIndicator.Format(totals.CostMinor / 100m / totals.DistanceKm, CostScale);
        return new ConsumptionResult(coverage, consumption, costPerKm, totals.CoveredFrom, totals.CoveredTo, totals.DistanceKm, totals.CostMinor);
    }

    /// <summary>Abastecimento ativo como ponto de medição: tanque cheio é marco; o tipo é o combustível; mL e centavos.</summary>
    public static MeasurePoint ToPoint(FuelRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new(record.Id, record.VehicleId, record.OccurredOn, record.OdometerKm, record.FullTank, record.Fuel, record.VolumeMl, record.AmountMinor);
    }

    /// <summary>km por unidade (litro ou kWh) com duas casas: distância × 1000 ÷ quantidade em mL ou Wh.</summary>
    public static string FormatPerUnit(IntervalTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        return DecimalIndicator.Format(totals.DistanceKm * 1000m / totals.Quantity, ConsumptionScale);
    }

    /// <summary>
    /// Motor comum de intervalos (combustível e recarga): marcos consecutivos do mesmo veículo, quantidade e custo dos
    /// pontos depois do marco anterior até o que fecha, válido com distância positiva, odômetro não decrescente e um só
    /// tipo em todo o intervalo, contado no período quando as duas pontas estão em [from, to].
    /// </summary>
    public static IntervalTotals Measure(IEnumerable<MeasurePoint> points, ExpenseFilter filter)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(filter);

        long distance = 0;
        long quantity = 0;
        long cost = 0;
        DateOnly? coveredFrom = null;
        DateOnly? coveredTo = null;
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var anyValid = false;
        var anyInvalid = false;
        var anyUncovered = false;

        foreach (var vehicle in points
            .Where(point => filter.VehicleId is null || point.VehicleId == filter.VehicleId)
            .GroupBy(point => point.VehicleId))
        {
            var sequence = vehicle
                .OrderBy(point => point.Date)
                .ThenBy(point => point.OdometerKm)
                .ThenBy(point => point.Id)
                .ToList();
            var inScope = sequence.Select(point => InPeriod(point.Date, filter)).ToList();
            var covered = new bool[sequence.Count];
            var start = -1;
            for (var index = 0; index < sequence.Count; index++)
            {
                if (!sequence[index].Mark)
                {
                    continue;
                }

                if (start >= 0 && inScope[start] && inScope[index])
                {
                    var interval = Evaluate(sequence, start, index);
                    if (interval is { } valid)
                    {
                        anyValid = true;
                        distance = checked(distance + valid.Distance);
                        quantity = checked(quantity + valid.Quantity);
                        cost = checked(cost + valid.Cost);
                        kinds.Add(sequence[start].Kind);
                        coveredFrom = Min(coveredFrom, sequence[start].Date);
                        coveredTo = Max(coveredTo, sequence[index].Date);
                        for (var member = start; member <= index; member++)
                        {
                            covered[member] = true;
                        }
                    }
                    else
                    {
                        anyInvalid = true;
                    }
                }

                start = index;
            }

            anyUncovered |= Enumerable.Range(0, sequence.Count).Any(index => inScope[index] && !covered[index]);
        }

        return new IntervalTotals(anyValid, anyInvalid, anyUncovered, kinds.Count, distance, quantity, cost, coveredFrom, coveredTo);
    }

    /// <summary>Intervalo de start (marco) até end (próximo marco), ou null quando inválido.</summary>
    private static (long Distance, long Quantity, long Cost)? Evaluate(List<MeasurePoint> sequence, int start, int end)
    {
        var first = sequence[start];
        long quantity = 0;
        long cost = 0;
        for (var index = start + 1; index <= end; index++)
        {
            var point = sequence[index];
            if (point.OdometerKm < sequence[index - 1].OdometerKm ||
                !string.Equals(point.Kind, first.Kind, StringComparison.Ordinal))
            {
                return null;
            }

            quantity = checked(quantity + point.Quantity);
            cost = checked(cost + point.CostMinor);
        }

        long distance = sequence[end].OdometerKm - first.OdometerKm;
        return distance > 0 ? (distance, quantity, cost) : null;
    }

    private static bool InPeriod(DateOnly date, ExpenseFilter filter) =>
        (filter.From is null || date >= filter.From) && (filter.To is null || date <= filter.To);

    private static DateOnly Min(DateOnly? current, DateOnly candidate) =>
        current is { } value && value <= candidate ? value : candidate;

    private static DateOnly Max(DateOnly? current, DateOnly candidate) =>
        current is { } value && value >= candidate ? value : candidate;
}
