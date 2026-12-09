using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Maintenance;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Maintenance;

public sealed class MaintenanceValidationTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("2026-01-31", 1, "2026-02-28")]
    [InlineData("2026-08-31", 6, "2027-02-28")]
    [InlineData("2028-01-31", 1, "2028-02-29")]
    [InlineData("2026-03-25", 12, "2027-03-25")]
    public void NextCycleStartsFromTheCompletionAndClampsTheMonthEnd(string completedOn, int months, string expected)
    {
        var next = MaintenanceStore.NextCycle(months, null, DateOnly.Parse(completedOn, System.Globalization.CultureInfo.InvariantCulture), 1_000);
        Assert.Equal((DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), (int?)null), (next!.Value.DueOn, next.Value.DueKm));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NextCycleByKmIsCappedAndWithoutRecurrenceTheCycleEnds()
    {
        Assert.Equal(((DateOnly?)null, (int?)30_350), MaintenanceStore.NextCycle(null, 10_000, new DateOnly(2026, 3, 25), 20_350)!.Value);
        Assert.Equal(9_999_999, MaintenanceStore.NextCycle(null, 1_000_000, new DateOnly(2026, 3, 25), 9_500_000)!.Value.DueKm);
        Assert.Null(MaintenanceStore.NextCycle(null, null, new DateOnly(2026, 3, 25), 1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SchedulesNeedALimitAndRecurrenceNeedsTheMatchingLimit()
    {
        var vehicle = Guid.NewGuid();
        var plan = new ScheduleInput(vehicle, "  Óleo ", null, new DateOnly(2026, 3, 1), 15_000, 6, 10_000, "active");
        Assert.Equal(plan with { Title = "Óleo" }, MaintenanceStore.Normalize(plan, commitment: false));
        foreach (var invalid in new[]
        {
            plan with { DueOn = null, DueKm = null, IntervalMonths = null, IntervalKm = null },
            plan with { DueOn = null },
            plan with { DueKm = null },
            plan with { IntervalMonths = 0 }, plan with { IntervalMonths = 121 }, plan with { IntervalKm = 0 }, plan with { IntervalKm = 1_000_001 },
            plan with { DueKm = -1 }, plan with { Title = "  " }, plan with { Title = new string('t', 201) },
            plan with { State = "cancelled" }, plan with { Kind = "insurance" },
        })
        {
            Assert.Null(MaintenanceStore.Normalize(invalid, commitment: false));
        }

        var commitment = plan with { Kind = "licensing", State = "active" };
        Assert.NotNull(MaintenanceStore.Normalize(commitment, commitment: true));
        Assert.Null(MaintenanceStore.Normalize(commitment with { Kind = null }, commitment: true));
        Assert.Null(MaintenanceStore.Normalize(commitment with { State = "paused" }, commitment: true));
        Assert.Null(MaintenanceStore.Normalize(new MaintenanceInput(vehicle, "preventive", "Óleo", new DateOnly(2026, 3, 1), 1, 0, null)));
        Assert.NotNull(MaintenanceStore.Normalize(new MaintenanceInput(vehicle, "corrective", "Óleo", new DateOnly(2026, 3, 1), 1, null, null)));
    }
}

public sealed class ReminderClassificationTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0, null, null, "due")]
    [InlineData(-1, null, null, "due")]
    [InlineData(30, null, null, "upcoming")]
    [InlineData(31, null, null, null)]
    [InlineData(null, 10_100, 9_600, "upcoming")]
    [InlineData(null, 10_101, 9_600, null)]
    [InlineData(null, 9_600, 9_600, "due")]
    [InlineData(null, 1_000, null, "unknown")]
    [InlineData(90, 9_500, 9_600, "due")]
    [InlineData(10, 99_999, 1_000, "upcoming")]
    [InlineData(90, 1_000, null, null)]
    public void FirstLimitReachedWinsAndTheWindowIsThirtyDaysOrFiveHundredKm(int? dueInDays, int? dueKm, int? readingKm, string? expected)
    {
        var reading = readingKm is { } km ? new OdometerReading(Today.AddDays(-200), km) : null;
        Assert.Equal(expected, ReminderService.Classify(dueInDays is { } days ? Today.AddDays(days) : null, dueKm, reading, Today));
    }
}

/// <summary>T048 contra PostgreSQL real: restrições da 005, um único próximo ciclo sob conclusões concorrentes e papéis.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class MaintenanceStoreTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly MaintenanceStore store;

    public MaintenanceStoreTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        store = new MaintenanceStore(garages, operations, new AuditStore());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentCompletionsWithDifferentKeysCreateExactlyOneNextCycle()
    {
        var (owner, garageId, car) = await CreateGarageAsync("maintenance-store-concurrency");
        var created = await store.CreateCommitmentAsync(owner, garageId, Guid.NewGuid(),
            new ScheduleInput(car, "Seguro", "insurance", new DateOnly(2026, 6, 30), null, 12, null, "active"));
        var id = created.Value!.Response.ResourceId!.Value;
        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            store.CompleteCommitmentAsync(owner, garageId, id, 1, Guid.NewGuid(), new CompletionInput(new DateOnly(2026, 6, 30), 5_000))));
        Assert.Single(attempts, attempt => attempt.IsOk);
        Assert.All(attempts.Where(attempt => !attempt.IsOk), attempt => Assert.Equal(StoreStatus.Conflict, attempt.Status));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.commitments WHERE garage_id = @g AND previous_commitment_id = @c", ("g", garageId), ("c", id)));
        var all = (await store.ListCommitmentsAsync(owner, garageId, 50, null)).Value!.Items;
        Assert.Equal([("completed", (DateOnly?)new DateOnly(2026, 6, 30)), ("active", new DateOnly(2027, 6, 30))], all.Select(item => (item.State, item.State == "completed" ? item.CompletedOn : item.DueOn)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseEnforcesLimitsCompletionAndTheExpenseLinkAndTheRuntimeCannotDelete()
    {
        var (owner, garageId, car) = await CreateGarageAsync("maintenance-store-db");
        foreach (var (values, sqlState) in new[]
        {
            ("NULL, NULL, NULL, NULL, 'active'", PostgresErrorCodes.CheckViolation),
            ("NULL, 1000, 6, NULL, 'active'", PostgresErrorCodes.CheckViolation),
            ("DATE '2026-01-01', NULL, NULL, 1000, 'active'", PostgresErrorCodes.CheckViolation),
            ("DATE '2026-01-01', NULL, 0, NULL, 'active'", PostgresErrorCodes.CheckViolation),
            ("DATE '2026-01-01', NULL, NULL, NULL, 'cancelled'", PostgresErrorCodes.CheckViolation),
        })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
                $"INSERT INTO garagemotor.maintenance_plans (plan_id, garage_id, vehicle_id, title, due_on, due_km, interval_months, interval_km, state) VALUES (gen_random_uuid(), @g, @v, 'Plano', {values})",
                ("g", garageId), ("v", car)));
            Assert.Equal(sqlState, violation.SqlState);
        }

        var completedWithoutDate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.commitments (commitment_id, garage_id, vehicle_id, title, kind, due_on, state) VALUES (gen_random_uuid(), @g, @v, 'Seguro', 'insurance', DATE '2026-01-01', 'completed')",
            ("g", garageId), ("v", car)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, completedWithoutDate.SqlState);
        var halfLink = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.maintenance (maintenance_id, garage_id, vehicle_id, kind, description, completed_on, odometer_km, expense_id) VALUES (gen_random_uuid(), @g, @v, 'preventive', 'Óleo', DATE '2026-01-01', 1, gen_random_uuid())",
            ("g", garageId), ("v", car)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, halfLink.SqlState);
        var dangling = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.maintenance (maintenance_id, garage_id, vehicle_id, kind, description, completed_on, odometer_km, expense_id, expense_date) VALUES (gen_random_uuid(), @g, @v, 'preventive', 'Óleo', DATE '2026-01-01', 1, gen_random_uuid(), DATE '2026-01-01')",
            ("g", garageId), ("v", car)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, dangling.SqlState);

        var maintenance = await store.CreateMaintenanceAsync(owner, garageId, Guid.NewGuid(), new MaintenanceInput(car, "preventive", "Óleo", new DateOnly(2026, 2, 10), 10_000, 20_000, null));
        Assert.Equal(StoreStatus.Ok, maintenance.Status);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND confrelid = 'garagemotor.expenses'::regclass AND conrelid = 'garagemotor.maintenance'::regclass"));

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        foreach (var table in new[] { "maintenance", "maintenance_plans", "commitments" })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var context = new NpgsqlCommand("SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)", connection, transaction))
            {
                context.Parameters.AddWithValue("a", owner.ToString());
                context.Parameters.AddWithValue("g", garageId.ToString());
                await context.ExecuteNonQueryAsync();
            }

            await using var delete = new NpgsqlCommand($"DELETE FROM garagemotor.{table} WHERE garage_id = @g", connection, transaction);
            delete.Parameters.AddWithValue("g", garageId);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await transaction.RollbackAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationIsIdempotent()
    {
        var path = FindMigration("005_maintenance.sql");
        var sql = await File.ReadAllTextAsync(path);
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var check = new NpgsqlCommand(
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'garagemotor' AND c.relname IN ('maintenance', 'maintenance_plans', 'commitments') AND c.relrowsecurity AND c.relforcerowsecurity",
            connection);
        Assert.Equal(3L, (long)(await check.ExecuteScalarAsync())!);
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private async Task<(Guid Owner, Guid Garage, Guid Vehicle)> CreateGarageAsync(string prefix)
    {
        var owner = await identity.RegisterAccountAsync($"{prefix}-{Guid.NewGuid():N}@example.test", $"Pessoa {prefix}", Password);
        var garageId = (await garages.CreateGarageAsync(owner, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        var vehicle = await vehicles.CreateVehicleAsync(owner, garageId, Guid.NewGuid(), new VehicleInput("Carro", "car", "Marca", "Modelo", 2020, "flex", null, null, null, "active"));
        return (owner, garageId, vehicle.Value!.Response.ResourceId!.Value);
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

    private static async Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (long)(await command.ExecuteScalarAsync())!;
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
