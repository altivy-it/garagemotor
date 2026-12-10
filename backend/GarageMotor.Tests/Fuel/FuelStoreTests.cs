using System.Globalization;
using System.Text.Json.Nodes;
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

public sealed class FuelValidationTests
{
    private static readonly FuelInput Valid = new(Guid.NewGuid(), new DateOnly(2026, 2, 15), 100_550, 50_000, 30_000, "gasoline", true, null, null);

    [Fact]
    [Trait("Category", "Unit")]
    public void OptionalTextIsTrimmedOrNullAndLimitsAreInclusive()
    {
        Assert.Equal(Valid with { Station = "Posto", HistoricalReason = "Painel" }, FuelStore.Normalize(Valid with { Station = "  Posto ", HistoricalReason = "\tPainel " }));
        Assert.Equal(Valid, FuelStore.Normalize(Valid with { Station = "   ", HistoricalReason = "" }));
        foreach (var boundary in new[]
        {
            Valid with { OdometerKm = 0 }, Valid with { OdometerKm = 9_999_999 },
            Valid with { VolumeMl = 1 }, Valid with { VolumeMl = 1_000_000 },
            Valid with { AmountMinor = 1 }, Valid with { AmountMinor = 999_999_999_999 },
            Valid with { Station = new string('p', 200), HistoricalReason = new string('h', 500) },
            Valid with { Fuel = "ethanol", FullTank = false }, Valid with { Fuel = "diesel" }, Valid with { Fuel = "other" },
        })
        {
            Assert.NotNull(FuelStore.Normalize(boundary));
        }
    }

    public static TheoryData<FuelInput> InvalidInputs => new()
    {
        Valid with { VehicleId = null },
        Valid with { VehicleId = Guid.Empty },
        Valid with { OccurredOn = null },
        Valid with { OdometerKm = null },
        Valid with { OdometerKm = -1 },
        Valid with { OdometerKm = 10_000_000 },
        Valid with { VolumeMl = null },
        Valid with { VolumeMl = 0 },
        Valid with { VolumeMl = 1_000_001 },
        Valid with { AmountMinor = null },
        Valid with { AmountMinor = 0 },
        Valid with { AmountMinor = 1_000_000_000_000 },
        Valid with { Fuel = null },
        Valid with { Fuel = "flex" },
        Valid with { Fuel = "electric" },
        Valid with { Fuel = "Gasoline" },
        Valid with { FullTank = null },
        Valid with { Station = new string('p', 201) },
        Valid with { HistoricalReason = new string('h', 501) },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidInputIsRejected(FuelInput input)
    {
        Assert.Null(FuelStore.Normalize(input));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SerializedFuelRecordIsClosedWithIntegersAndIsoDates()
    {
        var record = new FuelRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 2, 15), 100_550, 50_000, 999_999_999_999, "ethanol", false, null, "Painel", Guid.NewGuid(), new DateOnly(2026, 2, 15), "active", 3);
        var json = JsonNode.Parse(FuelStore.Serialize(record))!.AsObject();
        Assert.Equal(["attributes", "id", "kind", "version"], json.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal("fuel", (string?)json["kind"]);
        var attributes = json["attributes"]!.AsObject();
        Assert.Equal(
            ["amountMinor", "expenseDate", "expenseId", "fuel", "fullTank", "historicalReason", "occurredOn", "odometerKm", "state", "station", "vehicleId", "volumeMl"],
            attributes.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal((100_550, 50_000, 999_999_999_999L), ((int)attributes["odometerKm"]!, (int)attributes["volumeMl"]!, (long)attributes["amountMinor"]!));
        Assert.Equal(("2026-02-15", "2026-02-15"), ((string?)attributes["occurredOn"], (string?)attributes["expenseDate"]));
        Assert.True(attributes.ContainsKey("station") && attributes["station"] is null);
        Assert.DoesNotContain("garage", json.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ChangedFieldsUsePublicNamesAndTheExpenseFollowsOnlyItsOwnFields()
    {
        var before = new FuelRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 2, 15), 100_550, 50_000, 30_000, "gasoline", true, null, null, Guid.NewGuid(), new DateOnly(2026, 2, 15), "active", 1);
        Assert.Empty(FuelStore.ChangedFields(before, before with { Version = 2 }));
        Assert.Equal(["amountMinor", "volumeMl"], FuelStore.ChangedFields(before, before with { VolumeMl = 55_000, AmountMinor = 33_000 }));
        Assert.Equal(["amountMinor"], FuelStore.ExpenseChangedFields(before, before with { VolumeMl = 55_000, AmountMinor = 33_000 }));
        Assert.Equal(["fullTank", "historicalReason", "odometerKm"], FuelStore.ChangedFields(before, before with { FullTank = false, HistoricalReason = "x", OdometerKm = 1 }));
        Assert.Empty(FuelStore.ExpenseChangedFields(before, before with { FullTank = false, HistoricalReason = "x", OdometerKm = 1, Fuel = "ethanol" }));
        var moved = before with { OccurredOn = new DateOnly(2026, 1, 1), VehicleId = Guid.NewGuid(), Station = "Posto" };
        Assert.Equal(["occurredOn", "station", "vehicleId"], FuelStore.ChangedFields(before, moved));
        Assert.Equal(["description", "spentOn", "vehicleId"], FuelStore.ExpenseChangedFields(before, moved));
        Assert.Equal(("Abastecimento", "Abastecimento em Posto"), (FuelStore.ExpenseDescription(null), FuelStore.ExpenseDescription("Posto")));
    }
}

/// <summary>
/// T036 contra PostgreSQL real com a role runtime: registro e despesa únicos e atômicos, sequência sob bloqueio,
/// partição por occurred_on, vínculo pela chave da despesa, RLS, tombstone, recibo e auditoria.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class FuelStoreTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly ExpenseStore expenses;
    private readonly FuelStore fuel;

    public FuelStoreTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        var audit = new AuditStore();
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        expenses = new ExpenseStore(garages, operations, audit);
        fuel = new FuelStore(garages, operations, audit);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateReplaysWithASingleLinkedExpenseAndRejectsUnavailableVehiclesWithoutAReceipt()
    {
        var (owner, garageId, editor, reader) = await CreateFamilyAsync("fuel-store-create");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var key = Guid.NewGuid();
        var input = Input(car, new DateOnly(2026, 2, 15), 100_550, 50_000, 30_000, station: "  Posto Central ");

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => fuel.CreateFuelRecordAsync(editor, garageId, key, input)));
        Assert.All(attempts, attempt => Assert.Equal(StoreStatus.Ok, attempt.Status));
        Assert.Single(attempts, attempt => !attempt.Value!.IsReplay);
        var recordId = Assert.Single(attempts.Select(attempt => attempt.Value!.Response.ResourceId).Distinct())!.Value;
        Assert.Equal((1L, 1L), (await CountAsync("SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", garageId)),
            await CountAsync("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", garageId))));

        var record = (await fuel.GetFuelRecordAsync(reader, garageId, recordId)).Value!;
        Assert.Equal((car, 100_550, 50_000, 30_000L, "gasoline", true, "Posto Central", (string?)null, "active", 1L, record.OccurredOn),
            (record.VehicleId, record.OdometerKm, record.VolumeMl, record.AmountMinor, record.Fuel, record.FullTank, record.Station, record.HistoricalReason, record.State, record.Version, record.ExpenseDate));
        var expense = (await expenses.GetExpenseAsync(reader, garageId, record.ExpenseId)).Value!;
        Assert.Equal(("fuel", "fuel", (Guid?)recordId, 30_000L, new DateOnly(2026, 2, 15), car, "Abastecimento em Posto Central", "active", 1L),
            (expense.Category, expense.Origin, expense.OriginId, expense.AmountMinor, expense.SpentOn, expense.VehicleId, expense.Description, expense.State, expense.Version));
        Assert.Equal(["createFuelRecord:amountMinor,fuel,fullTank,historicalReason,occurredOn,odometerKm,station,vehicleId,volumeMl"], await AuditTrailAsync(garageId, recordId));
        Assert.Equal(["createExpense:amountMinor,category,description,spentOn,vehicleId"], await AuditTrailAsync(garageId, record.ExpenseId));

        // A despesa derivada não é corrigida nem anulada pelas rotas de despesa.
        Assert.Equal(StoreStatus.Unprocessable, (await expenses.UpdateExpenseAsync(owner, garageId, record.ExpenseId, 1, new ExpenseInput(car, new DateOnly(2026, 2, 15), "fuel", "Editada", 1))).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await expenses.VoidExpenseAsync(owner, garageId, record.ExpenseId, 1)).Status);

        Assert.Equal(StoreStatus.Conflict, (await fuel.CreateFuelRecordAsync(editor, garageId, key, input with { VolumeMl = 50_001 })).Status);
        Assert.Equal(StoreStatus.Forbidden, (await fuel.CreateFuelRecordAsync(reader, garageId, Guid.NewGuid(), input)).Status);
        Assert.Equal(StoreStatus.BadRequest, (await fuel.CreateFuelRecordAsync(owner, garageId, Guid.NewGuid(), input with { VolumeMl = 0 })).Status);

        var electric = await CreateVehicleAsync(owner, garageId, "Elétrico", "electric");
        var archived = await CreateVehicleAsync(owner, garageId, "Arquivado");
        Assert.Equal(StoreStatus.Ok, (await vehicles.UpdateVehicleAsync(owner, garageId, archived, 1,
            new VehicleInput("Arquivado", "car", "Marca", "Modelo", 2020, "flex", null, null, null, "archived"))).Status);
        var (otherOwner, otherGarage, _, _) = await CreateFamilyAsync("fuel-store-create-other");
        var foreign = await CreateVehicleAsync(otherOwner, otherGarage, "Outra garagem");
        var failedKey = Guid.NewGuid();
        foreach (var target in new[] { electric, archived, foreign, Guid.NewGuid() })
        {
            var refused = await fuel.CreateFuelRecordAsync(owner, garageId, failedKey, Input(target, new DateOnly(2026, 3, 1), 1_000, 1_000, 100));
            Assert.Equal((StoreStatus.Unprocessable, FuelRule.VehicleUnavailable), (refused.Status, refused.Rule));
        }

        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM garagemotor.operation_receipts WHERE actor_id = @a AND operation_key = @k", ("a", owner), ("k", failedKey)));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", garageId)));
        Assert.Equal(StoreStatus.Ok, (await fuel.CreateFuelRecordAsync(owner, garageId, failedKey, Input(car, new DateOnly(2026, 3, 1), 101_000, 1_000, 100))).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OutOfSequenceReadingsNeedAJustificationAndConcurrentWritesAreSerializedPerVehicle()
    {
        var (owner, garageId, editor, _) = await CreateFamilyAsync("fuel-store-sequence");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var first = await CreateAsync(owner, garageId, Input(car, new DateOnly(2026, 1, 1), 100_000, 40_000, 24_000));
        await CreateAsync(owner, garageId, Input(car, new DateOnly(2026, 1, 20), 100_550, 50_000, 30_000));

        // Coerente com a sequência, inclusive retroativo e na mesma data: sem justificativa.
        await CreateAsync(owner, garageId, Input(car, new DateOnly(2026, 1, 10), 100_300, 10_000, 6_000, full: false));
        await CreateAsync(owner, garageId, Input(car, new DateOnly(2026, 1, 20), 100_500, 1_000, 600, full: false));

        foreach (var regressive in new[]
        {
            Input(car, new DateOnly(2026, 1, 25), 100_400, 55_000, 33_000),
            Input(car, new DateOnly(2026, 1, 5), 100_400, 5_000, 3_000, full: false),
            Input(car, new DateOnly(2026, 1, 25), 100_400, 55_000, 33_000, reason: "   "),
        })
        {
            var refused = await fuel.CreateFuelRecordAsync(editor, garageId, Guid.NewGuid(), regressive);
            Assert.Equal((StoreStatus.Unprocessable, FuelRule.OutOfSequence), (refused.Status, refused.Rule));
        }

        Assert.Equal(4L, await CountAsync("SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", garageId)));
        var justified = await CreateAsync(editor, garageId, Input(car, new DateOnly(2026, 1, 25), 100_400, 55_000, 33_000, reason: " Painel substituído "));
        Assert.Equal("Painel substituído", (await fuel.GetFuelRecordAsync(owner, garageId, justified)).Value!.HistoricalReason);

        // Correção fora de sequência sem justificativa: 422 sem mudar nada; o próprio registro não conta contra si.
        var outOfSequence = await fuel.UpdateFuelRecordAsync(owner, garageId, first, 1, Input(car, new DateOnly(2026, 1, 1), 100_600, 40_000, 24_000));
        Assert.Equal((StoreStatus.Unprocessable, FuelRule.OutOfSequence), (outOfSequence.Status, outOfSequence.Rule));
        Assert.Equal((100_000, 1L), ((await fuel.GetFuelRecordAsync(owner, garageId, first)).Value!.OdometerKm, (await fuel.GetFuelRecordAsync(owner, garageId, first)).Value!.Version));
        Assert.Equal(StoreStatus.Ok, (await fuel.UpdateFuelRecordAsync(owner, garageId, first, 1, Input(car, new DateOnly(2026, 1, 1), 99_900, 40_000, 24_000))).Status);

        // Anulado não conta na sequência.
        var voided = await fuel.VoidFuelRecordAsync(owner, garageId, justified, 1);
        Assert.Equal(StoreStatus.Ok, voided.Status);
        Assert.Equal(StoreStatus.Ok, (await fuel.CreateFuelRecordAsync(owner, garageId, Guid.NewGuid(), Input(car, new DateOnly(2026, 1, 25), 101_000, 50_000, 30_000))).Status);

        // Duas leituras compatíveis cada uma com o histórico, mas não entre si: o bloqueio por veículo aceita só uma.
        for (var round = 0; round < 5; round++)
        {
            var moto = await CreateVehicleAsync(owner, garageId, $"Moto {round}");
            var pair = await Task.WhenAll(
                fuel.CreateFuelRecordAsync(owner, garageId, Guid.NewGuid(), Input(moto, new DateOnly(2026, 2, 10), 1_000, 5_000, 3_000)),
                fuel.CreateFuelRecordAsync(editor, garageId, Guid.NewGuid(), Input(moto, new DateOnly(2026, 2, 5), 2_000, 5_000, 3_000)));
            Assert.Equal([StoreStatus.Ok, StoreStatus.Unprocessable], pair.Select(result => result.Status).Order());
            Assert.Equal(FuelRule.OutOfSequence, pair.Single(result => !result.IsOk).Rule);
            Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g AND vehicle_id = @v", ("g", garageId), ("v", moto)));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorrectionMovesRecordAndExpenseTogetherAndVoidRetiresBothWithAuditOfFieldNames()
    {
        var (owner, garageId, editor, reader) = await CreateFamilyAsync("fuel-store-edit");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var moto = await CreateVehicleAsync(owner, garageId, "Moto", "gasoline");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 10);
        var previous = current.AddMonths(-1);
        var recordId = await CreateAsync(owner, garageId, Input(car, current, 50_000, 40_000, 24_000));
        var expenseId = (await fuel.GetFuelRecordAsync(owner, garageId, recordId)).Value!.ExpenseId;
        Assert.Equal(($"garagemotor.fuel_records_{current:yyyyMM}", $"garagemotor.expenses_{current:yyyyMM}"), (await FuelPartitionAsync(recordId), await ExpensePartitionAsync(expenseId)));

        Assert.Equal(StoreStatus.Forbidden, (await fuel.UpdateFuelRecordAsync(reader, garageId, recordId, 1, Input(car, current, 50_000, 41_000, 24_600))).Status);
        var corrected = await fuel.UpdateFuelRecordAsync(editor, garageId, recordId, 1, Input(car, current, 50_000, 41_000, 24_600));
        Assert.Equal((StoreStatus.Ok, 2L, 24_600L), (corrected.Status, corrected.Value!.Version, corrected.Value.AmountMinor));
        Assert.Equal(StoreStatus.Conflict, (await fuel.UpdateFuelRecordAsync(owner, garageId, recordId, 1, Input(car, current, 50_000, 1, 1))).Status);

        // Data, veículo e posto: as duas linhas mudam de partição, com o mesmo id e um único vínculo.
        var moved = await fuel.UpdateFuelRecordAsync(owner, garageId, recordId, 2, Input(moto, previous, 50_000, 41_000, 24_600, station: "Posto Novo"));
        Assert.Equal(StoreStatus.Ok, moved.Status);
        Assert.Equal((recordId, expenseId, previous, previous, moto, 3L), (moved.Value!.Id, moved.Value.ExpenseId, moved.Value.OccurredOn, moved.Value.ExpenseDate, moved.Value.VehicleId, moved.Value.Version));
        Assert.Equal(($"garagemotor.fuel_records_{previous:yyyyMM}", $"garagemotor.expenses_{previous:yyyyMM}"), (await FuelPartitionAsync(recordId), await ExpensePartitionAsync(expenseId)));
        var expense = (await expenses.GetExpenseAsync(reader, garageId, expenseId)).Value!;
        Assert.Equal((previous, moto, 24_600L, "Abastecimento em Posto Novo", 3L), (expense.SpentOn, expense.VehicleId, expense.AmountMinor, expense.Description, expense.Version));
        Assert.Equal((1L, 1L), (await CountAsync("SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", garageId)),
            await CountAsync("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", garageId))));

        // Só a medição muda: a despesa fica como está.
        Assert.Equal(StoreStatus.Ok, (await fuel.UpdateFuelRecordAsync(owner, garageId, recordId, 3, Input(moto, previous, 50_100, 41_000, 24_600, station: "Posto Novo", full: false))).Status);
        Assert.Equal(3L, (await expenses.GetExpenseAsync(owner, garageId, expenseId)).Value!.Version);

        var voided = await fuel.VoidFuelRecordAsync(editor, garageId, recordId, 4);
        Assert.Equal((StoreStatus.Ok, "voided", 5L, 41_000), (voided.Status, voided.Value!.State, voided.Value.Version, voided.Value.VolumeMl));
        Assert.Equal(("voided", 24_600L), ((await expenses.GetExpenseAsync(owner, garageId, expenseId)).Value!.State, (await expenses.GetExpenseAsync(owner, garageId, expenseId)).Value!.AmountMinor));
        Assert.Equal(StoreStatus.Conflict, (await fuel.VoidFuelRecordAsync(owner, garageId, recordId, 5)).Status);
        Assert.Equal(StoreStatus.Conflict, (await fuel.UpdateFuelRecordAsync(owner, garageId, recordId, 5, Input(moto, previous, 50_100, 41_000, 24_600))).Status);
        var listed = (await fuel.ListFuelRecordsAsync(reader, garageId)).Value!;
        Assert.Equal([(recordId, "voided")], listed.Items.Select(item => (item.Id, item.State)));

        Assert.Equal(
            [
                "createFuelRecord:amountMinor,fuel,fullTank,historicalReason,occurredOn,odometerKm,station,vehicleId,volumeMl",
                "updateFuelRecord:amountMinor,volumeMl",
                "updateFuelRecord:occurredOn,station,vehicleId",
                "updateFuelRecord:fullTank,odometerKm",
                "voidFuelRecord:state",
            ],
            await AuditTrailAsync(garageId, recordId));
        Assert.Equal(
            ["createExpense:amountMinor,category,description,spentOn,vehicleId", "updateExpense:amountMinor", "updateExpense:description,spentOn,vehicleId", "voidExpense:state"],
            await AuditTrailAsync(garageId, expenseId));
        Assert.Equal(0L, await CountAsync(
            "SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = @g AND target_id IN (@r, @e) AND (actor_id = @owner OR actor_id = @editor)",
            ("g", garageId), ("r", recordId.ToString("D")), ("e", expenseId.ToString("D")), ("owner", owner.ToString()), ("editor", editor.ToString())));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ListIsNewestFirstAndPagesCompletely()
    {
        var (owner, garageId, _, reader) = await CreateFamilyAsync("fuel-store-list");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var ids = new List<Guid>();
        foreach (var (day, odometer) in new[] { (1, 1_000), (5, 1_200), (5, 1_300), (20, 1_600), (28, 2_000) })
        {
            ids.Add(await CreateAsync(owner, garageId, Input(car, new DateOnly(2026, 2, day), odometer, 10_000, 6_000)));
        }

        var all = (await fuel.ListFuelRecordsAsync(reader, garageId)).Value!;
        Assert.Equal(all.Items.OrderByDescending(item => item.OccurredOn).ThenByDescending(item => item.Id).Select(item => item.Id), all.Items.Select(item => item.Id));
        Assert.Equal(ids.Order(), all.Items.Select(item => item.Id).Order());
        var seen = new List<Guid>();
        PageCursor? cursor = null;
        do
        {
            var page = (await fuel.ListFuelRecordsAsync(owner, garageId, limit: 2, after: cursor)).Value!;
            seen.AddRange(page.Items.Select(item => item.Id));
            cursor = page.Next;
        }
        while (cursor is not null && seen.Count < 10);
        Assert.Equal(all.Items.Select(item => item.Id), seen);

        // Consumo lê só ativos, por veículo em ordem de sequência (data, odômetro).
        await fuel.VoidFuelRecordAsync(owner, garageId, ids[1], 1);
        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await SetContextAsync(connection, transaction, owner, garageId);
        var active = await FuelStore.ListActiveForConsumptionAsync(connection, transaction, garageId, car, CancellationToken.None);
        Assert.Equal([ids[0], ids[2], ids[3], ids[4]], active.Select(item => item.Id));
        Assert.Empty(await FuelStore.ListActiveForConsumptionAsync(connection, transaction, garageId, Guid.NewGuid(), CancellationToken.None));
        await transaction.RollbackAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RuntimeRoleIsConfinedToTheContextGarageAndTheDatabaseEnforcesTheLink()
    {
        var (alice, aliceGarage, _, _) = await CreateFamilyAsync("fuel-store-rls-a");
        var (bruno, brunoGarage, _, _) = await CreateFamilyAsync("fuel-store-rls-b");
        var aliceCar = await CreateVehicleAsync(alice, aliceGarage, "Carro A");
        var brunoCar = await CreateVehicleAsync(bruno, brunoGarage, "Carro B");
        var brunoRecord = await CreateAsync(bruno, brunoGarage, Input(brunoCar, new DateOnly(2026, 2, 10), 7_777, 10_000, 777));
        var brunoExpense = (await fuel.GetFuelRecordAsync(bruno, brunoGarage, brunoRecord)).Value!.ExpenseId;
        var aliceRecord = await CreateAsync(alice, aliceGarage, Input(aliceCar, new DateOnly(2026, 2, 10), 1_000, 10_000, 100));
        var aliceExpense = (await fuel.GetFuelRecordAsync(alice, aliceGarage, aliceRecord)).Value!.ExpenseId;

        Assert.Equal(StoreStatus.NotFound, (await fuel.GetFuelRecordAsync(alice, brunoGarage, brunoRecord)).Status);
        Assert.Equal(StoreStatus.NotFound, (await fuel.GetFuelRecordAsync(alice, aliceGarage, brunoRecord)).Status);
        Assert.Equal(StoreStatus.NotFound, (await fuel.UpdateFuelRecordAsync(alice, aliceGarage, brunoRecord, 1, Input(aliceCar, new DateOnly(2026, 2, 10), 7_777, 10_000, 1))).Status);
        Assert.Equal(StoreStatus.NotFound, (await fuel.VoidFuelRecordAsync(alice, aliceGarage, brunoRecord, 1)).Status);
        Assert.Equal(StoreStatus.NotFound, (await fuel.ListFuelRecordsAsync(alice, brunoGarage)).Status);

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await SetContextAsync(connection, transaction, alice, aliceGarage);
            Assert.Equal(0L, await ScalarAsync<long>(connection, transaction, "SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", brunoGarage)));
            var crossWrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "UPDATE garagemotor.fuel_records SET garage_id = @b WHERE garage_id = @a", ("a", aliceGarage), ("b", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossWrite.SqlState);
            await transaction.RollbackAsync();
        }

        foreach (var partition in new[] { "fuel_records_default", "fuel_records_202602" })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var direct = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<long>(connection, transaction, $"SELECT count(*) FROM garagemotor.{partition}"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, direct.SqlState);
            await transaction.RollbackAsync();
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await SetContextAsync(connection, transaction, bruno, brunoGarage);
            var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "DELETE FROM garagemotor.fuel_records WHERE garage_id = @g", ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, delete.SqlState);
            await transaction.RollbackAsync();
        }

        // Restrições do modelo e do vínculo valem para a role de migrations (sem passar pela API).
        const string Insert =
            "INSERT INTO garagemotor.fuel_records (fuel_record_id, garage_id, vehicle_id, occurred_on, odometer_km, volume_ml, fuel, full_tank, station, expense_id, expense_date) ";
        foreach (var (values, sqlState) in new[]
        {
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-10', -1, 1000, 'gasoline', true, NULL, @ae, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-10', 1, 0, 'gasoline', true, NULL, @ae, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-10', 1, 1000, 'flex', true, NULL, @ae, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-10', 1, 1000, 'gasoline', true, '  ', @ae, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-11', 1, 1000, 'gasoline', true, NULL, @ae, DATE '2026-02-10')", PostgresErrorCodes.CheckViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-11', 1, 1000, 'gasoline', true, NULL, @ae, DATE '2026-02-11')", PostgresErrorCodes.ForeignKeyViolation),
            ("VALUES (gen_random_uuid(), @a, @car, DATE '2026-02-10', 1, 1000, 'gasoline', true, NULL, @be, DATE '2026-02-10')", PostgresErrorCodes.ForeignKeyViolation),
            ("VALUES (gen_random_uuid(), @a, @bcar, DATE '2026-02-10', 1, 1000, 'gasoline', true, NULL, @ae, DATE '2026-02-10')", PostgresErrorCodes.ForeignKeyViolation),
        })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(Insert + values,
                ("a", aliceGarage), ("car", aliceCar), ("bcar", brunoCar), ("ae", aliceExpense), ("be", brunoExpense)));
            Assert.Equal(sqlState, violation.SqlState);
        }

        // Mudar só a data da despesa propaga ao vínculo e é barrado pela data do abastecimento; removê-la é barrado pelo vínculo.
        var dateOnlyOnExpense = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.expenses SET spent_on = DATE '2026-03-10' WHERE garage_id = @g AND expense_id = @e", ("g", brunoGarage), ("e", brunoExpense)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, dateOnlyOnExpense.SqlState);
        var removeExpense = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "DELETE FROM garagemotor.expenses WHERE garage_id = @g AND expense_id = @e", ("g", brunoGarage), ("e", brunoExpense)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, removeExpense.SqlState);
        Assert.Equal(777L, (await fuel.GetFuelRecordAsync(bruno, brunoGarage, brunoRecord)).Value!.AmountMinor);
    }

    /// <summary>
    /// Risco anotado na T030: criar a partição de um mês novo move as linhas da default com DELETE/INSERT. Com o vínculo
    /// abastecimento -> despesa, o DELETE da despesa não pode falhar pela referência. Roda numa transação desfeita ao fim.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatingTheMonthlyPartitionMovesReferencedExpensesAndFuelRecordsOutOfTheDefault()
    {
        var (owner, garageId, _, _) = await CreateFamilyAsync("fuel-store-rollover");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var future = new DateOnly(today.Year, today.Month, 15).AddMonths(PartitionManager.FutureMonths + 3);
        var recordId = await CreateAsync(owner, garageId, Input(car, future, 10_000, 30_000, 18_000));
        var expenseId = (await fuel.GetFuelRecordAsync(owner, garageId, recordId)).Value!.ExpenseId;
        Assert.Equal(("garagemotor.fuel_records_default", "garagemotor.expenses_default"), (await FuelPartitionAsync(recordId), await ExpensePartitionAsync(expenseId)));

        var month = new DateOnly(future.Year, future.Month, 1);
        await using (var dataSource = RealEnvironment.CreateMigrationDataSource())
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, PartitionManager.SchemaName, "expenses", "spent_on", month);
            await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, PartitionManager.SchemaName, "fuel_records", "occurred_on", month);
            var suffix = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
            Assert.Equal($"expenses_{suffix}", await ScalarAsync<string>(connection, transaction,
                "SELECT (SELECT relname::text FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @e", ("e", expenseId)));
            Assert.Equal($"fuel_records_{suffix}", await ScalarAsync<string>(connection, transaction,
                "SELECT (SELECT relname::text FROM pg_class WHERE oid = f.tableoid) FROM garagemotor.fuel_records f WHERE fuel_record_id = @r", ("r", recordId)));
            Assert.Equal(1L, await ScalarAsync<long>(connection, transaction,
                "SELECT count(*) FROM garagemotor.fuel_records f JOIN garagemotor.expenses e ON (e.expense_id, e.spent_on, e.garage_id) = (f.expense_id, f.expense_date, f.garage_id) WHERE f.fuel_record_id = @r",
                ("r", recordId)));

            // O vínculo continua imposto depois da troca de partição.
            var removal = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "DELETE FROM garagemotor.expenses WHERE expense_id = @e", ("e", expenseId)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, removal.SqlState);
            await transaction.RollbackAsync();
        }

        Assert.Equal(("garagemotor.fuel_records_default", "garagemotor.expenses_default"), (await FuelPartitionAsync(recordId), await ExpensePartitionAsync(expenseId)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FuelMigrationIsIdempotentAndKeepsTheDeferrableExpenseReference()
    {
        var sql = await File.ReadAllTextAsync(FindMigration("004_fuel.sql"));
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var check = new NpgsqlCommand(
            """
            SELECT c.relkind::text || ':' || c.relrowsecurity::text || ':' || c.relforcerowsecurity::text || ':' ||
                   pg_get_partkeydef(c.oid) || ':' ||
                   (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = c.oid AND contype = 'p') || ':' ||
                   (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = c.oid AND conname = 'fuel_records_expense')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'garagemotor' AND c.relname = 'fuel_records'
            """,
            connection);
        Assert.Equal(
            "p:true:true:RANGE (occurred_on):PRIMARY KEY (fuel_record_id, occurred_on, garage_id):" +
            "FOREIGN KEY (expense_id, expense_date, garage_id) REFERENCES expenses(expense_id, spent_on, garage_id) ON UPDATE CASCADE DEFERRABLE",
            ((string?)await check.ExecuteScalarAsync())?.Replace("garagemotor.", string.Empty, StringComparison.Ordinal));
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private static FuelInput Input(Guid vehicle, DateOnly occurredOn, int odometerKm, int volumeMl, long amountMinor, string fuelType = "gasoline", bool full = true, string? station = null, string? reason = null) =>
        new(vehicle, occurredOn, odometerKm, volumeMl, amountMinor, fuelType, full, station, reason);

    private async Task<Guid> CreateAsync(Guid actor, Guid garageId, FuelInput input)
    {
        var created = await fuel.CreateFuelRecordAsync(actor, garageId, Guid.NewGuid(), input);
        Assert.Equal(StoreStatus.Ok, created.Status);
        return created.Value!.Response.ResourceId!.Value;
    }

    private async Task<Guid> CreateVehicleAsync(Guid actor, Guid garageId, string label, string fuelType = "flex")
    {
        var created = await vehicles.CreateVehicleAsync(actor, garageId, Guid.NewGuid(),
            new VehicleInput(label, "car", "Marca", "Modelo", 2020, fuelType, null, null, null, "active"));
        Assert.Equal(StoreStatus.Ok, created.Status);
        return created.Value!.Response.ResourceId!.Value;
    }

    private async Task<(Guid Owner, Guid Garage, Guid Editor, Guid Reader)> CreateFamilyAsync(string prefix)
    {
        var owner = await CreateUserAsync($"{prefix}-owner");
        var editor = await CreateUserAsync($"{prefix}-editor");
        var reader = await CreateUserAsync($"{prefix}-reader");
        var garageId = (await garages.CreateGarageAsync(owner.Id, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        foreach (var (member, role) in new[] { (editor, GarageRole.Editor), (reader, GarageRole.Reader) })
        {
            var invite = await garages.CreateInviteAsync(owner.Id, garageId, Guid.NewGuid(), member.Email, role);
            var accepted = await garages.AcceptInviteAsync(member.Id, invite.Value!.Operation.Response.ResourceId!.Value, invite.Value.Delivery!.Code);
            Assert.Equal(StoreStatus.Ok, accepted.Status);
        }

        return (owner.Id, garageId, editor.Id, reader.Id);
    }

    private async Task<(Guid Id, string Email)> CreateUserAsync(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        return (await identity.RegisterAccountAsync(email, $"Pessoa {prefix}", Password), IdentityStore.NormalizeEmail(email));
    }

    private static Task<string> FuelPartitionAsync(Guid recordId) =>
        MigrationScalarAsync<string>("SELECT (SELECT relnamespace::regnamespace::text || '.' || relname FROM pg_class WHERE oid = f.tableoid) FROM garagemotor.fuel_records f WHERE fuel_record_id = @r", ("r", recordId));

    private static Task<string> ExpensePartitionAsync(Guid expenseId) =>
        MigrationScalarAsync<string>("SELECT (SELECT relnamespace::regnamespace::text || '.' || relname FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @e", ("e", expenseId));

    private static Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters) =>
        MigrationScalarAsync<long>(sql, parameters);

    private static async Task<string[]> AuditTrailAsync(Guid garageId, Guid target)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT action || ':' || array_to_string(changed_fields, ',') FROM garagemotor.audit_events WHERE garage_id = @g AND target_id = @t ORDER BY occurred_utc, event_id",
            connection);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("t", target.ToString("D"));
        var trail = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            trail.Add(reader.GetString(0));
        }

        return [.. trail];
    }

    private static async Task SetContextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid actor, Guid garageId) =>
        await ExecuteAsync(connection, transaction, "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
            ("a", actor.ToString()), ("g", garageId.ToString()));

    private static async Task<T> MigrationScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var value = await ScalarAsync<T>(connection, transaction, sql, parameters);
        await transaction.CommitAsync();
        return value;
    }

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, sql, parameters);
        await transaction.CommitAsync();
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
