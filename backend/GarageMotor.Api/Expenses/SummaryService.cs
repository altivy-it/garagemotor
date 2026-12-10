using System.Text.Json;
using GarageMotor.Api.Charging;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Garages;
using Npgsql;

namespace GarageMotor.Api.Expenses;

/// <summary>Resumo público (Summary): totais em centavos e indicadores com cobertura explícita.</summary>
public sealed record SummaryRecord(
    long TotalMinor,
    IReadOnlyDictionary<string, long> ByCategory,
    string Coverage,
    string? ConsumptionKmPerLiter,
    string? EfficiencyKmPerKwh,
    string? CostPerKm,
    DateOnly? CoveredFrom,
    DateOnly? CoveredTo,
    long? DistanceKm,
    long? CoveredExpenseMinor);

/// <summary>
/// Agregação de getSummary (T031) sobre a tabela de despesas, a única fonte de valores: despesas derivadas de
/// abastecimento, recarga ou manutenção já são linhas de <c>expenses</c>, então nenhum custo entra duas vezes.
/// Anuladas ficam fora. Os filtros são os mesmos da listagem (datas inclusivas e veículo).
/// Consumo (km/l) vem dos abastecimentos ativos e eficiência (km/kWh) das recargas ativas, lidos na mesma transação;
/// custo/km, distância, custo coberto, período e cobertura somam os intervalos válidos das duas fontes. Sem intervalo
/// válido a cobertura é "unavailable" e os indicadores são null, sem divisão por zero.
/// </summary>
public sealed class SummaryService(GarageStore garages)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));

    public Task<StoreResult<SummaryRecord>> GetSummaryAsync(
        Guid actorId,
        Guid garageId,
        ExpenseFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!filter.IsValid)
        {
            return Task.FromResult(StoreResults.Fail<SummaryRecord>(StoreStatus.BadRequest));
        }

        return garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT category, sum(amount_minor)::bigint
                FROM garagemotor.expenses
                WHERE garage_id = @garage_id
                  AND state = 'active'
                  AND (@from IS NULL OR spent_on >= @from)
                  AND (@to IS NULL OR spent_on <= @to)
                  AND (@vehicle_id IS NULL OR vehicle_id = @vehicle_id)
                GROUP BY category
                ORDER BY category
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            ExpenseStore.AddFilterParameters(command, filter);
            var byCategory = new SortedDictionary<string, long>(StringComparer.Ordinal);
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                while (await reader.ReadAsync(token))
                {
                    byCategory[reader.GetString(0)] = reader.GetInt64(1);
                }
            }

            // Soma em checked: o teto por despesa e a contagem realista não chegam perto de long.MaxValue.
            var total = byCategory.Values.Aggregate(0L, (sum, value) => checked(sum + value));
            var records = await FuelStore.ListActiveForConsumptionAsync(connection, transaction, garageId, filter.VehicleId, token);
            var charges = await ElectricChargeStore.ListActiveForEfficiencyAsync(connection, transaction, garageId, filter.VehicleId, token);
            var fuel = ConsumptionService.Measure(records.Select(ConsumptionService.ToPoint), filter);
            var electric = ChargingEfficiencyService.Measure(charges, filter);
            return StoreResults.Ok(Combine(total, byCategory, fuel, electric));
        }, cancellationToken);
    }

    /// <summary>
    /// Junta as duas fontes: "complete" só sem intervalo inválido, sem registro fora de intervalo válido e com um só
    /// combustível líquido entre os intervalos válidos; km/l só de combustível comparável e km/kWh só de recarga.
    /// </summary>
    public static SummaryRecord Combine(long total, IReadOnlyDictionary<string, long> byCategory, IntervalTotals fuel, IntervalTotals electric)
    {
        ArgumentNullException.ThrowIfNull(fuel);
        ArgumentNullException.ThrowIfNull(electric);
        if (!fuel.AnyValid && !electric.AnyValid)
        {
            return new SummaryRecord(total, byCategory, ConsumptionService.Unavailable, null, null, null, null, null, null, null);
        }

        var comparableFuel = fuel.DistinctKinds <= 1;
        var complete = comparableFuel && !fuel.AnyInvalid && !electric.AnyInvalid && !fuel.AnyUncovered && !electric.AnyUncovered;
        var distance = checked(fuel.DistanceKm + electric.DistanceKm);
        var cost = checked(fuel.CostMinor + electric.CostMinor);
        return new SummaryRecord(
            total,
            byCategory,
            complete ? ConsumptionService.Complete : ConsumptionService.Partial,
            fuel.AnyValid && comparableFuel ? ConsumptionService.FormatPerUnit(fuel) : null,
            ChargingEfficiencyService.EfficiencyKmPerKwh(electric),
            DecimalIndicator.Format(cost / 100m / distance, ConsumptionService.CostScale),
            Earliest(fuel.CoveredFrom, electric.CoveredFrom),
            Latest(fuel.CoveredTo, electric.CoveredTo),
            distance,
            cost);
    }

    private static DateOnly? Earliest(DateOnly? first, DateOnly? second) =>
        first is null ? second : second is null ? first : (first < second ? first : second);

    private static DateOnly? Latest(DateOnly? first, DateOnly? second) =>
        first is null ? second : second is null ? first : (first > second ? first : second);

    public static string Serialize(SummaryRecord summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return JsonSerializer.Serialize(
            new
            {
                totalMinor = summary.TotalMinor,
                byCategory = summary.ByCategory,
                coverage = summary.Coverage,
                consumptionKmPerLiter = summary.ConsumptionKmPerLiter,
                efficiencyKmPerKwh = summary.EfficiencyKmPerKwh,
                costPerKm = summary.CostPerKm,
                coveredFrom = summary.CoveredFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                coveredTo = summary.CoveredTo?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                distanceKm = summary.DistanceKm,
                coveredExpenseMinor = summary.CoveredExpenseMinor,
            },
            JsonOptions);
    }
}
