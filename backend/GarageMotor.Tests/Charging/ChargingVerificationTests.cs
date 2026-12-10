using GarageMotor.Api.Charging;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Charging;

/// <summary>T045: partição mensal de recarga e despesa e a troca das duas ao corrigir a data, com o store real.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class ChargingVerificationTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly ElectricChargeStore charging;

    public ChargingVerificationTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        charging = new ElectricChargeStore(garages, operations, new AuditStore());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChargeAndExpenseLandInTheMonthlyPartitionAndMoveTogetherWhenTheDateIsCorrected()
    {
        var email = $"charging-verify-{Guid.NewGuid():N}@example.test";
        var owner = await identity.RegisterAccountAsync(email, "Pessoa verificação", Password);
        var garageId = (await garages.CreateGarageAsync(owner, Guid.NewGuid(), "Família verificação elétrica", null)).Value!.Response.ResourceId!.Value;
        var ev = (await vehicles.CreateVehicleAsync(owner, garageId, Guid.NewGuid(),
            new VehicleInput("Elétrico", "car", "Marca", "Modelo", 2024, "electric", null, null, null, "active"))).Value!.Response.ResourceId!.Value;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 8);
        var previous = current.AddMonths(-1);
        Assert.Equal(StoreStatus.Ok, (await charging.CreateTariffAsync(owner, garageId, Guid.NewGuid(), new ElectricityTariffInput(previous.AddMonths(-1), 89))).Status);

        var created = await charging.CreateChargeAsync(owner, garageId, Guid.NewGuid(), new ElectricChargeInput(ev, current, 20_000, 1_000, true, "home", null, null));
        Assert.Equal(StoreStatus.Ok, created.Status);
        var chargeId = created.Value!.Response.ResourceId!.Value;
        var charge = (await charging.GetChargeAsync(owner, garageId, chargeId)).Value!;
        Assert.Equal(($"electric_charges_{current:yyyyMM}", $"expenses_{current:yyyyMM}"), (await PartitionAsync("electric_charges", "charge_id", chargeId), await PartitionAsync("expenses", "expense_id", charge.ExpenseId)));

        var moved = await charging.UpdateChargeAsync(owner, garageId, chargeId, 1, new ElectricChargeInput(ev, previous, 20_000, 1_000, true, "home", null, null));
        Assert.Equal(StoreStatus.Ok, moved.Status);
        Assert.Equal((charge.ExpenseId, previous, 1_780L, 89L), (moved.Value!.ExpenseId, moved.Value.ExpenseDate, moved.Value.AmountMinor, moved.Value.TariffRateMinorPerKwh));
        Assert.Equal(($"electric_charges_{previous:yyyyMM}", $"expenses_{previous:yyyyMM}"), (await PartitionAsync("electric_charges", "charge_id", chargeId), await PartitionAsync("expenses", "expense_id", charge.ExpenseId)));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", garageId));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.electric_charges WHERE garage_id = @g", garageId));
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private static async Task<string> PartitionAsync(string table, string idColumn, Guid id)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT (SELECT relname::text FROM pg_class WHERE oid = t.tableoid) FROM garagemotor.{table} t WHERE {idColumn} = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountAsync(string sql, Guid garageId)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("g", garageId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
