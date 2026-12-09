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
        ArgumentNullException.ThrowIfNull(filter);

        long distance = 0;
        long volumeMl = 0;
        long cost = 0;
        DateOnly? coveredFrom = null;
        DateOnly? coveredTo = null;
        var fuels = new HashSet<string>(StringComparer.Ordinal);
        var anyValid = false;
        var anyInvalid = false;
        var anyUncovered = false;

        foreach (var vehicle in records
            .Where(record => record.State == "active" && (filter.VehicleId is null || record.VehicleId == filter.VehicleId))
            .GroupBy(record => record.VehicleId))
        {
            var sequence = vehicle
                .OrderBy(record => record.OccurredOn)
                .ThenBy(record => record.OdometerKm)
                .ThenBy(record => record.Id)
                .ToList();
            var inScope = sequence.Select(record => InPeriod(record.OccurredOn, filter)).ToList();
            var covered = new bool[sequence.Count];
            var start = -1;
            for (var index = 0; index < sequence.Count; index++)
            {
                if (!sequence[index].FullTank)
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
                        volumeMl = checked(volumeMl + valid.VolumeMl);
                        cost = checked(cost + valid.Cost);
                        fuels.Add(sequence[start].Fuel);
                        coveredFrom = Min(coveredFrom, sequence[start].OccurredOn);
                        coveredTo = Max(coveredTo, sequence[index].OccurredOn);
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

        if (!anyValid)
        {
            return ConsumptionResult.Unavailable;
        }

        var comparable = fuels.Count == 1;
        var coverage = comparable && !anyInvalid && !anyUncovered ? Complete : Partial;
        var consumption = comparable
            ? DecimalIndicator.Format(distance * 1000m / volumeMl, ConsumptionScale)
            : null;
        var costPerKm = DecimalIndicator.Format(cost / 100m / distance, CostScale);
        return new ConsumptionResult(coverage, consumption, costPerKm, coveredFrom, coveredTo, distance, cost);
    }

    /// <summary>Intervalo de start (tanque cheio) até end (próximo tanque cheio), ou null quando inválido.</summary>
    private static (long Distance, long VolumeMl, long Cost)? Evaluate(List<FuelRecord> sequence, int start, int end)
    {
        var first = sequence[start];
        long volume = 0;
        long cost = 0;
        for (var index = start + 1; index <= end; index++)
        {
            var record = sequence[index];
            if (record.OdometerKm < sequence[index - 1].OdometerKm ||
                !string.Equals(record.Fuel, first.Fuel, StringComparison.Ordinal))
            {
                return null;
            }

            volume += record.VolumeMl;
            cost = checked(cost + record.AmountMinor);
        }

        long distance = sequence[end].OdometerKm - first.OdometerKm;
        return distance > 0 ? (distance, volume, cost) : null;
    }

    private static bool InPeriod(DateOnly date, ExpenseFilter filter) =>
        (filter.From is null || date >= filter.From) && (filter.To is null || date <= filter.To);

    private static DateOnly Min(DateOnly? current, DateOnly candidate) =>
        current is { } value && value <= candidate ? value : candidate;

    private static DateOnly Max(DateOnly? current, DateOnly candidate) =>
        current is { } value && value >= candidate ? value : candidate;
}
