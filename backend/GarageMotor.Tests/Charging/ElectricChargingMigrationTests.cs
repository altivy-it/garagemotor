using System.Globalization;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Charging;

/// <summary>
/// T042 contra PostgreSQL real: estrutura idempotente da 008, restrições do modelo e do vínculo com a despesa, papéis
/// (tarifa imutável, recarga sem DELETE, partições negadas) e a virada de partição com duas FKs que referenciam despesas.
/// Sem store ainda: as linhas são gravadas pela role de migrations, que só serve para isso aqui.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class ElectricChargingMigrationTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;

    public ElectricChargingMigrationTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationIsIdempotentAndDeclaresPartitionKeysUniqueVigencyAndTheDeferrableReference()
    {
        var sql = await File.ReadAllTextAsync(FindMigration("008_electric_charging.sql"));
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(
            "p:true:true:RANGE (occurred_on):PRIMARY KEY (charge_id, occurred_on, garage_id):" +
            "FOREIGN KEY (expense_id, expense_date, garage_id) REFERENCES expenses(expense_id, spent_on, garage_id) ON UPDATE CASCADE DEFERRABLE",
            (await ScalarAsync<string>(connection,
                """
                SELECT c.relkind::text || ':' || c.relrowsecurity::text || ':' || c.relforcerowsecurity::text || ':' ||
                       pg_get_partkeydef(c.oid) || ':' ||
                       (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = c.oid AND contype = 'p') || ':' ||
                       (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = c.oid AND conname = 'electric_charges_expense')
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'garagemotor' AND c.relname = 'electric_charges'
                """)).Replace("garagemotor.", string.Empty, StringComparison.Ordinal));
        Assert.Equal(
            "r:true:true:UNIQUE (garage_id, effective_from)",
            await ScalarAsync<string>(connection,
                """
                SELECT c.relkind::text || ':' || c.relrowsecurity::text || ':' || c.relforcerowsecurity::text || ':' ||
                       (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = c.oid AND conname = 'electricity_tariffs_one_per_date')
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'garagemotor' AND c.relname = 'electricity_tariffs'
                """));

        // A origem electric_charge continua aceita, sem remover as existentes.
        Assert.Contains("electric_charge", await ScalarAsync<string>(connection,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = 'garagemotor.expenses'::regclass AND pg_get_constraintdef(oid) LIKE '%origin%manual%'"), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseEnforcesTheChargeModelTheTariffHistoryAndTheExpenseLink()
    {
        var (alice, aliceGarage, aliceEv) = await CreateGarageWithEvAsync("charging-db-a");
        var (_, brunoGarage, brunoEv) = await CreateGarageWithEvAsync("charging-db-b");
        var aliceExpense = await InsertExpenseAsync(aliceGarage, aliceEv, "2026-02-10", 500);
        var brunoExpense = await InsertExpenseAsync(brunoGarage, brunoEv, "2026-02-10", 500);
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh, created_by_user_id) VALUES (gen_random_uuid(), @g, DATE '2026-01-01', 89, @a)",
            ("g", aliceGarage), ("a", alice));

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh) VALUES (gen_random_uuid(), @g, DATE '2026-01-01', 95)", ("g", aliceGarage)));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        foreach (var rate in new[] { 0L, 1_000_000_000_000L })
        {
            var invalidRate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
                "INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh) VALUES (gen_random_uuid(), @g, DATE '2026-03-01', @r)", ("g", aliceGarage), ("r", rate)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidRate.SqlState);
        }

        const string Insert =
            "INSERT INTO garagemotor.electric_charges (charge_id, garage_id, vehicle_id, occurred_on, energy_wh, odometer_km, full_at_end, source, station, tariff_rate_minor_per_kwh, expense_id, expense_date) ";
        await ExecuteAsMigrationsAsync(Insert + "VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 40000, 1000, true, 'home', NULL, 89, @e, DATE '2026-02-10')",
            ("g", aliceGarage), ("v", aliceEv), ("e", aliceExpense));
        foreach (var (values, sqlState) in new[]
        {
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 0, 1000, true, 'public', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000001, 1000, true, 'public', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, -1, true, 'public', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, 1000, true, 'workplace', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, 1000, true, 'home', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, 1000, true, 'public', NULL, 89, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, 1000, true, 'public', '  ', NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-11', 1000, 1000, true, 'public', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-11', 1000, 1000, true, 'public', NULL, NULL, @e, DATE '2026-02-11')", PostgresErrorCodes.ForeignKeyViolation),
            ("VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 1000, 1000, true, 'public', NULL, NULL, @be, DATE '2026-02-10')", PostgresErrorCodes.ForeignKeyViolation),
            ("VALUES (gen_random_uuid(), @g, @bv, DATE '2026-02-10', 1000, 1000, true, 'public', NULL, NULL, @e, DATE '2026-02-10')", PostgresErrorCodes.ForeignKeyViolation),
        })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(Insert + values,
                ("g", aliceGarage), ("v", aliceEv), ("bv", brunoEv), ("e", aliceExpense), ("be", brunoExpense)));
            Assert.Equal(sqlState, violation.SqlState);
        }

        // A despesa vinculada não muda de data sozinha nem é removida enquanto a recarga a referencia.
        var dateOnly = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.expenses SET spent_on = DATE '2026-03-10' WHERE garage_id = @g AND expense_id = @e", ("g", aliceGarage), ("e", aliceExpense)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, dateOnly.SqlState);
        var removal = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "DELETE FROM garagemotor.expenses WHERE garage_id = @g AND expense_id = @e", ("g", aliceGarage), ("e", aliceExpense)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, removal.SqlState);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RuntimeCannotRewriteTariffsDeleteChargesReadOtherGaragesOrPartitionsDirectly()
    {
        var (alice, aliceGarage, aliceEv) = await CreateGarageWithEvAsync("charging-rls-a");
        var (bruno, brunoGarage, brunoEv) = await CreateGarageWithEvAsync("charging-rls-b");
        var brunoExpense = await InsertExpenseAsync(brunoGarage, brunoEv, "2026-06-10", 700);
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.electric_charges (charge_id, garage_id, vehicle_id, occurred_on, energy_wh, odometer_km, full_at_end, source, expense_id, expense_date) " +
            "VALUES (gen_random_uuid(), @g, @v, DATE '2026-06-10', 7000, 100, true, 'public', @e, DATE '2026-06-10')",
            ("g", brunoGarage), ("v", brunoEv), ("e", brunoExpense));
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh) VALUES (gen_random_uuid(), @g, DATE '2026-01-01', 89)", ("g", brunoGarage));

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await SetContextAsync(connection, transaction, alice, aliceGarage);
            Assert.Equal(0L, await ScalarAsync<long>(connection, transaction, "SELECT count(*) FROM garagemotor.electric_charges WHERE garage_id = @g", ("g", brunoGarage)));
            Assert.Equal(0L, await ScalarAsync<long>(connection, transaction, "SELECT count(*) FROM garagemotor.electricity_tariffs WHERE garage_id = @g", ("g", brunoGarage)));
            var crossWrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh) VALUES (gen_random_uuid(), @g, DATE '2026-02-01', 1)", ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossWrite.SqlState);
            await transaction.RollbackAsync();
        }

        foreach (var statement in new[]
        {
            "UPDATE garagemotor.electricity_tariffs SET rate_minor_per_kwh = 1 WHERE garage_id = @g",
            "DELETE FROM garagemotor.electricity_tariffs WHERE garage_id = @g",
            "DELETE FROM garagemotor.electric_charges WHERE garage_id = @g",
        })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await SetContextAsync(connection, transaction, bruno, brunoGarage);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction, statement, ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await transaction.RollbackAsync();
        }

        var month = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyyMM", CultureInfo.InvariantCulture);
        foreach (var partition in new[] { "electric_charges_default", $"electric_charges_{month}" })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var direct = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<long>(connection, transaction, $"SELECT count(*) FROM garagemotor.{partition}"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, direct.SqlState);
            await transaction.RollbackAsync();
        }

        Assert.NotEqual(Guid.Empty, aliceEv);
    }

    /// <summary>Várias FKs (abastecimento, recarga, manutenção) referenciam despesas: a virada retira e recria todas.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatingTheMonthlyPartitionMovesChargesAndTheirExpensesOutOfTheDefault()
    {
        var (_, garageId, ev) = await CreateGarageWithEvAsync("charging-rollover");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var future = new DateOnly(today.Year, today.Month, 20).AddMonths(PartitionManager.FutureMonths + 5);
        var day = future.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expense = await InsertExpenseAsync(garageId, ev, day, 900);
        var charge = Guid.NewGuid();
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.electric_charges (charge_id, garage_id, vehicle_id, occurred_on, energy_wh, odometer_km, full_at_end, source, expense_id, expense_date) " +
            "VALUES (@c, @g, @v, @d, 9000, 100, true, 'public', @e, @d)",
            ("c", charge), ("g", garageId), ("v", ev), ("d", future), ("e", expense));

        var month = new DateOnly(future.Year, future.Month, 1);
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal("electric_charges_default", await ScalarAsync<string>(connection, transaction,
            "SELECT (SELECT relname::text FROM pg_class WHERE oid = c.tableoid) FROM garagemotor.electric_charges c WHERE charge_id = @c", ("c", charge)));
        const string InboundForeignKeys =
            "SELECT string_agg(conrelid::regclass::text || ':' || conname, ',' ORDER BY conrelid::regclass::text, conname) FROM pg_constraint WHERE contype = 'f' AND confrelid = 'garagemotor.expenses'::regclass AND conparentid = 0";
        var before = await ScalarAsync<string>(connection, transaction, InboundForeignKeys);
        Assert.Contains("electric_charges_expense", before, StringComparison.Ordinal);
        Assert.Contains("fuel_records_expense", before, StringComparison.Ordinal);
        await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, PartitionManager.SchemaName, "expenses", "spent_on", month);
        await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, PartitionManager.SchemaName, "electric_charges", "occurred_on", month);
        var suffix = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
        Assert.Equal($"electric_charges_{suffix}", await ScalarAsync<string>(connection, transaction,
            "SELECT (SELECT relname::text FROM pg_class WHERE oid = c.tableoid) FROM garagemotor.electric_charges c WHERE charge_id = @c", ("c", charge)));
        Assert.Equal($"expenses_{suffix}", await ScalarAsync<string>(connection, transaction,
            "SELECT (SELECT relname::text FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @e", ("e", expense)));
        // Todas as FKs que referenciam despesas (abastecimento, recarga e manutenção) voltam depois da virada.
        Assert.Equal(before, await ScalarAsync<string>(connection, transaction, InboundForeignKeys));
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
            "DELETE FROM garagemotor.expenses WHERE expense_id = @e", ("e", expense)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, blocked.SqlState);
        await transaction.RollbackAsync();

        // Desfeita a transação, os dados do teste saem da default para não afetar outras viradas.
        await ExecuteAsMigrationsAsync("DELETE FROM garagemotor.electric_charges WHERE charge_id = @c", ("c", charge));
        await ExecuteAsMigrationsAsync("DELETE FROM garagemotor.expenses WHERE expense_id = @e", ("e", expense));
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private async Task<(Guid Owner, Guid Garage, Guid Vehicle)> CreateGarageWithEvAsync(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        var owner = await identity.RegisterAccountAsync(email, $"Pessoa {prefix}", Password);
        var garageId = (await garages.CreateGarageAsync(owner, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        var vehicle = await vehicles.CreateVehicleAsync(owner, garageId, Guid.NewGuid(),
            new VehicleInput("Elétrico", "car", "Marca", "Modelo", 2024, "electric", null, null, null, "active"));
        Assert.Equal(StoreStatus.Ok, vehicle.Status);
        return (owner, garageId, vehicle.Value!.Response.ResourceId!.Value);
    }

    private static async Task<Guid> InsertExpenseAsync(Guid garageId, Guid vehicleId, string spentOn, long amount)
    {
        var expense = Guid.NewGuid();
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.expenses (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, origin, origin_id) " +
            "VALUES (@e, @g, @v, @d::date, 'fuel', 'Recarga pública', @amount, 'electric_charge', gen_random_uuid())",
            ("e", expense), ("g", garageId), ("v", vehicleId), ("d", spentOn), ("amount", amount));
        return expense;
    }

    private static async Task SetContextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid actor, Guid garageId) =>
        await ExecuteAsync(connection, transaction, "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
            ("a", actor.ToString()), ("g", garageId.ToString()));

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, sql, parameters);
        await transaction.CommitAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static string FindMigration(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "GarageMotor.Api", "Migrations", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(name);
    }
}
