using System.Text.Json;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Garages;
using Npgsql;

namespace GarageMotor.Api.Expenses;

/// <summary>Resumo público (Summary): totais em centavos e indicadores com cobertura explícita.</summary>
public sealed record SummaryRecord(
    long TotalMinor,
    IReadOnlyDictionary<string, long> ByCategory,
    string Coverage,
    string? ConsumptionKmPerLiter,
    string? CostPerKm,
    DateOnly? CoveredFrom,
    DateOnly? CoveredTo,
    long? DistanceKm,
    long? CoveredExpenseMinor);

/// <summary>
/// Agregação de getSummary (T031) sobre a tabela de despesas, a única fonte de valores: despesas derivadas de
/// abastecimento, recarga ou manutenção já são linhas de <c>expenses</c>, então nenhum custo entra duas vezes.
/// Anuladas ficam fora. Os filtros são os mesmos da listagem (datas inclusivas e veículo).
/// Consumo, custo/km e cobertura vêm dos abastecimentos ativos (<see cref="ConsumptionService"/>, T037), lidos na mesma
/// transação; sem intervalo válido a cobertura é "unavailable" e os indicadores são null, sem divisão por zero.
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
            var consumption = ConsumptionService.Calculate(records, filter);
            return StoreResults.Ok(new SummaryRecord(
                total,
                byCategory,
                consumption.Coverage,
                consumption.ConsumptionKmPerLiter,
                consumption.CostPerKm,
                consumption.CoveredFrom,
                consumption.CoveredTo,
                consumption.DistanceKm,
                consumption.CoveredExpenseMinor));
        }, cancellationToken);
    }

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
                costPerKm = summary.CostPerKm,
                coveredFrom = summary.CoveredFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                coveredTo = summary.CoveredTo?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                distanceKm = summary.DistanceKm,
                coveredExpenseMinor = summary.CoveredExpenseMinor,
            },
            JsonOptions);
    }
}
