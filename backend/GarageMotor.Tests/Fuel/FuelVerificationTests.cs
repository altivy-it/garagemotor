using System.Globalization;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Fuel;

/// <summary>
/// T039: verificação da US3 além dos exemplos da spec. (1) Replay idempotente depois de uma virada de partição real,
/// em que recibo, despesa e abastecimento saem da default; (2) resumo comparado com um cálculo de referência sobre
/// uma sequência gerada (semente fixa) e lida de volta do PostgreSQL, com parciais, combustíveis distintos, distância
/// zero, leitura regressiva justificada e anulações.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class FuelVerificationTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly FuelStore fuel;
    private readonly SummaryService summaries;

    public FuelVerificationTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        fuel = new FuelStore(garages, operations, new AuditStore());
        summaries = new SummaryService(garages);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplayAfterAPartitionRolloverReturnsTheOriginalResultWithoutDuplicates()
    {
        var (owner, garageId) = await CreateGarageAsync("fuel-verify-rollover");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var key = Guid.NewGuid();
        var input = new FuelInput(car, new DateOnly(today.Year, today.Month, 5), 10_000, 30_000, 18_000, "gasoline", true, "Posto", null);
        var created = await fuel.CreateFuelRecordAsync(owner, garageId, key, input);
        Assert.Equal(StoreStatus.Ok, created.Status);
        var recordId = created.Value!.Response.ResourceId!.Value;
        var expenseId = (await fuel.GetFuelRecordAsync(owner, garageId, recordId)).Value!.ExpenseId;

        // Um mês além da janela de partições: o recibo e os dados caem na default, como num mês sem partição criada.
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(PartitionManager.FutureMonths + 4);
        var suffix = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
        try
        {
            var moved = await fuel.UpdateFuelRecordAsync(owner, garageId, recordId, 1, input with { OccurredOn = month.AddDays(14) });
            Assert.Equal(StoreStatus.Ok, moved.Status);
            // Recibos são só leitura para a role de migrations pela tabela pai; como o próprio PartitionManager, a linha
            // é movida diretamente entre partições (sem RLS), para um instante do mês que ainda não tem partição.
            const string ReceiptColumns =
                "operation_key, created_utc, actor_id, operation_name, scope_kind, scope_id, garage_id, request_hash, status, " +
                "resource_id, response_status, response_version, response_etag, response_payload";
            await ExecuteAsMigrationsAsync(
                $"WITH moved AS (DELETE FROM garagemotor.operation_receipts_{today:yyyyMM} WHERE operation_key = @k AND actor_id = @a RETURNING *) " +
                $"INSERT INTO garagemotor.operation_receipts_default ({ReceiptColumns}) " +
                $"SELECT {ReceiptColumns.Replace("created_utc", "@at::timestamptz", StringComparison.Ordinal)} FROM moved",
                ("at", new DateTimeOffset(month.AddDays(14).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero)), ("k", key), ("a", owner));
            Assert.Equal(
                ("operation_receipts_default", "expenses_default", "fuel_records_default"),
                (await PartitionAsync("operation_receipts", "operation_key", key), await PartitionAsync("expenses", "expense_id", expenseId), await PartitionAsync("fuel_records", "fuel_record_id", recordId)));

            // Virada real e confirmada: cria as partições do mês e move as linhas da default (DELETE/INSERT).
            await using (var dataSource = RealEnvironment.CreateMigrationDataSource())
            await using (var connection = await dataSource.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var definition in PartitionManager.ManagedPartitions.Where(item => item.TableName is "operation_receipts" or "expenses" or "fuel_records"))
                {
                    await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, PartitionManager.SchemaName, definition.TableName, definition.PartitionColumn, month);
                }

                await transaction.CommitAsync();
            }

            Assert.Equal(
                ($"operation_receipts_{suffix}", $"expenses_{suffix}", $"fuel_records_{suffix}"),
                (await PartitionAsync("operation_receipts", "operation_key", key), await PartitionAsync("expenses", "expense_id", expenseId), await PartitionAsync("fuel_records", "fuel_record_id", recordId)));

            // Replay devolve o resultado original (id, versão 1 e corpo), sem novo registro nem nova despesa.
            var replay = await fuel.CreateFuelRecordAsync(owner, garageId, key, input);
            Assert.Equal(StoreStatus.Ok, replay.Status);
            Assert.True(replay.Value!.IsReplay);
            var (original, again) = (created.Value.Response, replay.Value.Response);
            Assert.Equal((original.StatusCode, original.ResourceId, original.Version, original.ETag), (again.StatusCode, again.ResourceId, again.Version, again.ETag));
            Assert.True(System.Text.Json.JsonElement.DeepEquals(
                System.Text.Json.JsonDocument.Parse(original.JsonPayload!).RootElement,
                System.Text.Json.JsonDocument.Parse(again.JsonPayload!).RootElement));
            Assert.Equal(StoreStatus.Conflict, (await fuel.CreateFuelRecordAsync(owner, garageId, key, input with { VolumeMl = 30_001 })).Status);
            Assert.Equal((1L, 1L), (await CountAsync("fuel_records", garageId), await CountAsync("expenses", garageId)));
            var current = (await fuel.GetFuelRecordAsync(owner, garageId, recordId)).Value!;
            Assert.Equal((2L, month.AddDays(14), expenseId), (current.Version, current.OccurredOn, current.ExpenseId));
        }
        finally
        {
            // Limpeza: remove as linhas das garagens deste teste (inclusive de execuções interrompidas) e as partições
            // do mês, que só existem por causa dele.
            const string OwnGarages = "SELECT garage_id FROM garagemotor.garages WHERE name LIKE 'Família fuel-verify-rollover%'";
            await ExecuteAsMigrationsAsync($"DELETE FROM garagemotor.fuel_records WHERE garage_id IN ({OwnGarages})");
            await ExecuteAsMigrationsAsync($"DELETE FROM garagemotor.expenses WHERE garage_id IN ({OwnGarages})");
            foreach (var partition in new[] { $"operation_receipts_{suffix}", "operation_receipts_default" })
            {
                await ExecuteAsMigrationsAsync(
                    $"DO $$ BEGIN IF to_regclass('garagemotor.{partition}') IS NOT NULL THEN " +
                    $"EXECUTE 'DELETE FROM garagemotor.{partition} WHERE operation_name = ''createFuelRecord'' AND garage_id IN ({OwnGarages.Replace("'", "''", StringComparison.Ordinal)})'; END IF; END $$");
            }
            await DropEmptyPartitionsAsync(month);
        }

        // A limpeza não deixa partições do mês futuro nem linhas do teste.
        foreach (var table in new[] { "fuel_records", "expenses", "operation_receipts" })
        {
            Assert.Equal(0L, await ScalarAsMigrationsAsync($"SELECT count(*) FROM pg_class WHERE relname = '{table}_{suffix}'"));
        }

        Assert.Equal(0L, await ScalarAsMigrationsAsync($"SELECT count(*) FROM garagemotor.operation_receipts WHERE operation_key = '{key:D}'"));
    }

    private static async Task<long> ScalarAsMigrationsAsync(string sql)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SummaryMatchesAReferenceComputationOverAGeneratedSequenceReadBackFromTheDatabase()
    {
        var (owner, garageId) = await CreateGarageAsync("fuel-verify-oracle");
        var random = new Random(20261209);
        var vehicleIds = new[] { await CreateVehicleAsync(owner, garageId, "Flex A"), await CreateVehicleAsync(owner, garageId, "Flex B") };
        var created = new List<Guid>();
        foreach (var vehicle in vehicleIds)
        {
            var date = new DateOnly(2026, 1, 3);
            var odometer = random.Next(1_000, 90_000);
            for (var index = 0; index < 18; index++)
            {
                date = date.AddDays(random.Next(1, 9));
                // Distância zero ocasional; combustível troca às vezes; ~60% tanque cheio.
                odometer += random.Next(0, 10) == 0 ? 0 : random.Next(40, 700);
                var input = new FuelInput(
                    vehicle,
                    date,
                    odometer,
                    random.Next(3_000, 55_000),
                    random.Next(1_500, 40_000),
                    random.Next(0, 6) == 0 ? "ethanol" : "gasoline",
                    random.Next(0, 10) < 6,
                    null,
                    null);
                var result = await fuel.CreateFuelRecordAsync(owner, garageId, Guid.NewGuid(), input);
                Assert.Equal(StoreStatus.Ok, result.Status);
                created.Add(result.Value!.Response.ResourceId!.Value);
            }
        }

        // Leitura regressiva justificada no meio do segundo veículo e duas anulações.
        var regressive = await fuel.CreateFuelRecordAsync(owner, garageId, Guid.NewGuid(),
            new FuelInput(vehicleIds[1], new DateOnly(2026, 2, 20), 500, 20_000, 12_000, "gasoline", true, null, "Painel substituído"));
        Assert.Equal(StoreStatus.Ok, regressive.Status);
        foreach (var voided in new[] { created[4], created[25] })
        {
            Assert.Equal(StoreStatus.Ok, (await fuel.VoidFuelRecordAsync(owner, garageId, voided, 1)).Status);
        }

        var rows = await ReadBackAsync(garageId);
        Assert.Equal(37, rows.Count);
        var filters = new List<ExpenseFilter>
        {
            ExpenseFilter.None,
            new(null, null, vehicleIds[0]),
            new(null, null, vehicleIds[1]),
            new(new DateOnly(2026, 1, 20), new DateOnly(2026, 3, 10), null),
            new(new DateOnly(2026, 2, 1), null, vehicleIds[0]),
        };
        var coverages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var filter in filters)
        {
            var expected = Reference(rows, filter);
            var summary = (await summaries.GetSummaryAsync(owner, garageId, filter)).Value!;
            Assert.Equal(expected, (summary.Coverage, summary.ConsumptionKmPerLiter, summary.CostPerKm, summary.CoveredFrom, summary.CoveredTo, summary.DistanceKm, summary.CoveredExpenseMinor));
            Assert.Equal(rows.Where(row => row.State == "active" && Matches(row, filter)).Sum(row => row.AmountMinor), summary.TotalMinor);
            coverages.Add(summary.Coverage);
        }

        // A sequência gerada precisa exercitar indicador parcial com número (não só o caso completo do exemplo).
        Assert.Contains("partial", coverages);
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private sealed record Row(Guid Id, Guid VehicleId, DateOnly OccurredOn, int OdometerKm, int VolumeMl, long AmountMinor, string Fuel, bool FullTank, string State);

    private static bool Matches(Row row, ExpenseFilter filter) =>
        (filter.VehicleId is null || row.VehicleId == filter.VehicleId) &&
        (filter.From is null || row.OccurredOn >= filter.From) &&
        (filter.To is null || row.OccurredOn <= filter.To);

    /// <summary>
    /// Referência escrita a partir das regras de `api.md`, por pares de tanques cheios e somas por LINQ, com
    /// arredondamento por Math.Round sobre decimal; não reutiliza o ConsumptionService.
    /// </summary>
    private static (string, string?, string?, DateOnly?, DateOnly?, long?, long?) Reference(IReadOnlyList<Row> all, ExpenseFilter filter)
    {
        var valid = new List<(Row Start, Row End, long Distance, long Volume, long Cost)>();
        var invalid = 0;
        var covered = new HashSet<Guid>();
        var scoped = all.Where(row => row.State == "active" && Matches(row, filter)).ToList();
        foreach (var group in all.Where(row => row.State == "active" && (filter.VehicleId is null || row.VehicleId == filter.VehicleId)).GroupBy(row => row.VehicleId))
        {
            var ordered = group.OrderBy(row => row.OccurredOn).ThenBy(row => row.OdometerKm).ThenBy(row => row.Id).ToArray();
            var fullPositions = Enumerable.Range(0, ordered.Length).Where(position => ordered[position].FullTank).ToArray();
            foreach (var (start, end) in fullPositions.Zip(fullPositions.Skip(1)))
            {
                if (!Matches(ordered[start], filter) || !Matches(ordered[end], filter))
                {
                    continue;
                }

                var segment = ordered[start..(end + 1)];
                var sameFuel = segment.All(row => row.Fuel == segment[0].Fuel);
                var nonDecreasing = segment.Zip(segment.Skip(1)).All(pair => pair.Second.OdometerKm >= pair.First.OdometerKm);
                long distance = ordered[end].OdometerKm - ordered[start].OdometerKm;
                if (sameFuel && nonDecreasing && distance > 0)
                {
                    valid.Add((ordered[start], ordered[end], distance, segment.Skip(1).Sum(row => (long)row.VolumeMl), segment.Skip(1).Sum(row => row.AmountMinor)));
                    covered.UnionWith(segment.Select(row => row.Id));
                }
                else
                {
                    invalid++;
                }
            }
        }

        if (valid.Count == 0)
        {
            return ("unavailable", null, null, null, null, null, null);
        }

        var totalDistance = valid.Sum(item => item.Distance);
        var totalVolume = valid.Sum(item => item.Volume);
        var totalCost = valid.Sum(item => item.Cost);
        var comparable = valid.Select(item => item.Start.Fuel).Distinct().Count() == 1;
        var complete = comparable && invalid == 0 && scoped.All(row => covered.Contains(row.Id));
        var consumption = comparable
            ? Math.Round((decimal)totalDistance / (totalVolume / 1000m), 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture)
            : null;
        var cost = Math.Round(totalCost / 100m / totalDistance, 4, MidpointRounding.AwayFromZero).ToString("0.0000", CultureInfo.InvariantCulture);
        return (complete ? "complete" : "partial", consumption, cost, valid.Min(item => item.Start.OccurredOn), valid.Max(item => item.End.OccurredOn), totalDistance, totalCost);
    }

    private static async Task<IReadOnlyList<Row>> ReadBackAsync(Guid garageId)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT f.fuel_record_id, f.vehicle_id, f.occurred_on, f.odometer_km, f.volume_ml, e.amount_minor, f.fuel, f.full_tank, f.state
            FROM garagemotor.fuel_records f
            JOIN garagemotor.expenses e ON (e.expense_id, e.spent_on, e.garage_id) = (f.expense_id, f.expense_date, f.garage_id)
            WHERE f.garage_id = @g
            """,
            connection);
        command.Parameters.AddWithValue("g", garageId);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetString(6), reader.GetBoolean(7), reader.GetString(8)));
        }

        return rows;
    }

    private async Task<Guid> CreateVehicleAsync(Guid actor, Guid garageId, string label)
    {
        var created = await vehicles.CreateVehicleAsync(actor, garageId, Guid.NewGuid(),
            new VehicleInput(label, "car", "Marca", "Modelo", 2020, "flex", null, null, null, "active"));
        Assert.Equal(StoreStatus.Ok, created.Status);
        return created.Value!.Response.ResourceId!.Value;
    }

    private async Task<(Guid Owner, Guid Garage)> CreateGarageAsync(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        var owner = await identity.RegisterAccountAsync(email, $"Pessoa {prefix}", Password);
        var garageId = (await garages.CreateGarageAsync(owner, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        return (owner, garageId);
    }

    private static async Task<string> PartitionAsync(string table, string idColumn, Guid id)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT (SELECT relname::text FROM pg_class WHERE oid = t.tableoid) FROM garagemotor.{table} t WHERE {idColumn} = @id",
            connection);
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountAsync(string table, Guid garageId)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM garagemotor.{table} WHERE garage_id = @g", connection);
        command.Parameters.AddWithValue("g", garageId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropEmptyPartitionsAsync(DateOnly month)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        foreach (var table in new[] { "fuel_records", "expenses", "operation_receipts" })
        {
            var partition = $"garagemotor.{table}_{month.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
            await using var exists = new NpgsqlCommand($"SELECT to_regclass('{partition}') IS NOT NULL", connection);
            if (await exists.ExecuteScalarAsync() is not true)
            {
                continue;
            }

            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {partition}", connection);
            if ((long)(await count.ExecuteScalarAsync())! != 0)
            {
                continue;
            }

            await using var detach = new NpgsqlCommand($"ALTER TABLE garagemotor.{table} DETACH PARTITION {partition}", connection);
            await detach.ExecuteNonQueryAsync();
            await using var drop = new NpgsqlCommand($"DROP TABLE {partition}", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
