using System.Text.Json.Nodes;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Expenses;

public sealed class ExpenseValidationTests
{
    private static readonly ExpenseInput Valid = new(Guid.NewGuid(), new DateOnly(2026, 3, 15), "insurance", "Seguro", 123456);

    [Fact]
    [Trait("Category", "Unit")]
    public void DescriptionIsTrimmedAndAmountLimitsAreInclusive()
    {
        Assert.Equal(Valid, ExpenseStore.Normalize(Valid with { Description = "  Seguro \t" }));
        Assert.NotNull(ExpenseStore.Normalize(Valid with { AmountMinor = 1 }));
        Assert.NotNull(ExpenseStore.Normalize(Valid with { AmountMinor = 999_999_999_999 }));
        Assert.NotNull(ExpenseStore.Normalize(Valid with { Description = new string('x', 500) }));
    }

    public static TheoryData<ExpenseInput> InvalidInputs => new()
    {
        Valid with { VehicleId = null },
        Valid with { VehicleId = Guid.Empty },
        Valid with { SpentOn = null },
        Valid with { Category = null },
        Valid with { Category = "parking" },
        Valid with { Category = "Fuel" },
        Valid with { Description = null },
        Valid with { Description = "   " },
        Valid with { Description = new string('x', 501) },
        Valid with { AmountMinor = null },
        Valid with { AmountMinor = 0 },
        Valid with { AmountMinor = -1 },
        Valid with { AmountMinor = 1_000_000_000_000 },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidInputIsRejected(ExpenseInput input)
    {
        Assert.Null(ExpenseStore.Normalize(input));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SerializedExpenseIsClosedWithIntegerCentsAndIsoDate()
    {
        var expense = new ExpenseRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 2, 1), "fuel", "Gasolina", 999_999_999_999, "BRL", "manual", null, "active", 2);
        var json = JsonNode.Parse(ExpenseStore.Serialize(expense))!.AsObject();
        Assert.Equal(["attributes", "id", "kind", "version"], json.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal("expense", (string?)json["kind"]);
        var attributes = json["attributes"]!.AsObject();
        Assert.Equal(
            ["amountMinor", "category", "currency", "description", "origin", "originId", "spentOn", "state", "vehicleId"],
            attributes.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal(System.Text.Json.JsonValueKind.Number, attributes["amountMinor"]!.GetValueKind());
        Assert.Equal(999_999_999_999L, (long)attributes["amountMinor"]!);
        Assert.Equal("2026-02-01", (string?)attributes["spentOn"]);
        Assert.True(attributes.ContainsKey("originId") && attributes["originId"] is null);
        Assert.DoesNotContain("garage", json.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ChangedFieldsUsePublicNamesOnlyForWhatChanged()
    {
        var before = new ExpenseRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 2, 1), "fuel", "Gasolina", 100, "BRL", "manual", null, "active", 1);
        Assert.Empty(ExpenseStore.ChangedFields(before, before with { Version = 2 }));
        Assert.Equal(["amountMinor", "description"], ExpenseStore.ChangedFields(before, before with { AmountMinor = 200, Description = "Etanol" }));
        Assert.Equal(
            ["amountMinor", "category", "description", "spentOn", "vehicleId"],
            ExpenseStore.ChangedFields(before, before with { AmountMinor = 1, Category = "tax", Description = "IPVA", SpentOn = new DateOnly(2025, 1, 1), VehicleId = Guid.NewGuid() }));
    }
}

/// <summary>T030 contra PostgreSQL real com a role runtime: partição por spent_on, RLS, tombstone, recibo e auditoria.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class ExpenseStoreTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly ExpenseStore expenses;

    public ExpenseStoreTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        expenses = new ExpenseStore(garages, operations, new AuditStore());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateReplaysWithoutDuplicatesAndRejectsInactiveVehiclesWithoutAReceipt()
    {
        var (owner, garageId, editor, reader) = await CreateFamilyAsync("expense-store-create");
        var vehicle = await CreateVehicleAsync(owner, garageId, "Carro");
        var key = Guid.NewGuid();
        var input = Input(vehicle, new DateOnly(2026, 3, 15), "  Seguro  ", 123456);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => expenses.CreateExpenseAsync(editor, garageId, key, input)));
        Assert.All(attempts, attempt => Assert.Equal(StoreStatus.Ok, attempt.Status));
        Assert.Single(attempts, attempt => !attempt.Value!.IsReplay);
        var expenseId = Assert.Single(attempts.Select(attempt => attempt.Value!.Response.ResourceId).Distinct())!.Value;
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", garageId)));
        var stored = (await expenses.GetExpenseAsync(reader, garageId, expenseId)).Value!;
        Assert.Equal(("Seguro", 123456L, "BRL", "manual", (Guid?)null, "active", 1L),
            (stored.Description, stored.AmountMinor, stored.Currency, stored.Origin, stored.OriginId, stored.State, stored.Version));
        Assert.Equal((editor, editor), await AuthorsAsync(garageId, expenseId));

        Assert.Equal(StoreStatus.Conflict, (await expenses.CreateExpenseAsync(editor, garageId, key, input with { AmountMinor = 1 })).Status);
        Assert.Equal(StoreStatus.Forbidden, (await expenses.CreateExpenseAsync(reader, garageId, Guid.NewGuid(), input)).Status);
        Assert.Equal(StoreStatus.BadRequest, (await expenses.CreateExpenseAsync(owner, garageId, Guid.NewGuid(), input with { AmountMinor = 0 })).Status);

        var archived = await CreateVehicleAsync(owner, garageId, "Arquivado");
        var archive = await vehicles.UpdateVehicleAsync(owner, garageId, archived, 1,
            new VehicleInput("Arquivado", "car", "Marca", "Modelo", 2020, "flex", null, null, null, "archived"));
        Assert.Equal(StoreStatus.Ok, archive.Status);
        var (_, otherGarage, _, _) = await CreateFamilyAsync("expense-store-create-other");
        var foreign = await CreateVehicleAsync((await OwnerOfAsync(otherGarage)), otherGarage, "Outra garagem");
        var failedKey = Guid.NewGuid();
        foreach (var target in new[] { archived, foreign, Guid.NewGuid() })
        {
            Assert.Equal(StoreStatus.Unprocessable, (await expenses.CreateExpenseAsync(owner, garageId, failedKey, Input(target, new DateOnly(2026, 3, 1), "Recusada", 100))).Status);
        }

        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM garagemotor.operation_receipts WHERE actor_id = @a AND operation_key = @k", ("a", owner), ("k", failedKey)));
        Assert.Equal(StoreStatus.Ok, (await expenses.CreateExpenseAsync(owner, garageId, failedKey, Input(vehicle, new DateOnly(2026, 3, 1), "Aceita", 100))).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SpentOnPicksThePartitionAndCorrectionMovesTheRowWithAuditOfFieldNames()
    {
        var (owner, garageId, editor, _) = await CreateFamilyAsync("expense-store-partition");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var moto = await CreateVehicleAsync(owner, garageId, "Moto");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 10);
        var created = await expenses.CreateExpenseAsync(owner, garageId, Guid.NewGuid(), Input(car, current, "Lavagem", 4000));
        var expenseId = created.Value!.Response.ResourceId!.Value;
        Assert.Equal($"garagemotor.expenses_{current:yyyyMM}", await PartitionOfAsync(expenseId));

        var previous = current.AddMonths(-1);
        var moved = await expenses.UpdateExpenseAsync(editor, garageId, expenseId, 1, Input(moto, previous, "Lavagem completa", 4500));
        Assert.Equal(StoreStatus.Ok, moved.Status);
        Assert.Equal((expenseId, previous, moto, 2L), (moved.Value!.Id, moved.Value.SpentOn, moved.Value.VehicleId, moved.Value.Version));
        Assert.Equal($"garagemotor.expenses_{previous:yyyyMM}", await PartitionOfAsync(expenseId));
        Assert.Equal((owner, editor), await AuthorsAsync(garageId, expenseId));

        var historical = current.AddYears(-5);
        Assert.Equal(StoreStatus.Ok, (await expenses.UpdateExpenseAsync(owner, garageId, expenseId, 2, Input(moto, historical, "Lavagem completa", 4500))).Status);
        Assert.Equal("garagemotor.expenses_default", await PartitionOfAsync(expenseId));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", garageId)));

        Assert.Equal(StoreStatus.Conflict, (await expenses.UpdateExpenseAsync(owner, garageId, expenseId, 2, Input(car, current, "Sobrescrita", 1))).Status);
        var voided = await expenses.VoidExpenseAsync(editor, garageId, expenseId, 3);
        Assert.Equal(("voided", 4L, 4500L), (voided.Value!.State, voided.Value.Version, voided.Value.AmountMinor));
        Assert.Equal(StoreStatus.Conflict, (await expenses.VoidExpenseAsync(owner, garageId, expenseId, 4)).Status);
        Assert.Equal(StoreStatus.Conflict, (await expenses.UpdateExpenseAsync(owner, garageId, expenseId, 4, Input(moto, historical, "Depois", 1))).Status);
        Assert.Equal(voided.Value, (await expenses.GetExpenseAsync(owner, garageId, expenseId)).Value);

        var target = expenseId.ToString("D");
        Assert.Equal(
            ["createExpense:amountMinor,category,description,spentOn,vehicleId", "updateExpense:amountMinor,description,spentOn,vehicleId", "updateExpense:spentOn", "voidExpense:state"],
            await AuditTrailAsync(garageId, target));
        Assert.Equal(0L, await CountAsync(
            "SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = @g AND target_id = @t AND (actor_id = @owner OR actor_id = @editor)",
            ("g", garageId), ("t", target), ("owner", owner.ToString()), ("editor", editor.ToString())));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ListIsNewestFirstFilteredInclusivelyAndPagesCompletely()
    {
        var (owner, garageId, _, reader) = await CreateFamilyAsync("expense-store-list");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var moto = await CreateVehicleAsync(owner, garageId, "Moto");
        var ids = new List<Guid>();
        foreach (var (vehicle, day) in new[] { (car, new DateOnly(2026, 1, 31)), (car, new DateOnly(2026, 2, 1)), (moto, new DateOnly(2026, 2, 28)), (moto, new DateOnly(2026, 2, 28)), (moto, new DateOnly(2026, 3, 1)) })
        {
            ids.Add((await expenses.CreateExpenseAsync(owner, garageId, Guid.NewGuid(), Input(vehicle, day, $"Despesa {day:yyyyMMdd}", 100))).Value!.Response.ResourceId!.Value);
        }

        await expenses.VoidExpenseAsync(owner, garageId, ids[0], 1);
        var all = (await expenses.ListExpensesAsync(reader, garageId, ExpenseFilter.None)).Value!;
        Assert.Equal(5, all.Items.Count);
        Assert.Equal(all.Items.OrderByDescending(item => item.SpentOn).ThenByDescending(item => item.Id).Select(item => item.Id), all.Items.Select(item => item.Id));
        Assert.Contains(all.Items, item => item.Id == ids[0] && item.State == "voided");

        var february = (await expenses.ListExpensesAsync(owner, garageId, new ExpenseFilter(new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), null))).Value!;
        Assert.Equal(ids[1..4].Order(), february.Items.Select(item => item.Id).Order());
        var motoFebruary = (await expenses.ListExpensesAsync(owner, garageId, new ExpenseFilter(new DateOnly(2026, 2, 1), null, moto))).Value!;
        Assert.Equal(ids[2..5].Order(), motoFebruary.Items.Select(item => item.Id).Order());
        Assert.Empty((await expenses.ListExpensesAsync(owner, garageId, new ExpenseFilter(null, null, Guid.NewGuid()))).Value!.Items);
        Assert.Equal(StoreStatus.BadRequest, (await expenses.ListExpensesAsync(owner, garageId, new ExpenseFilter(new DateOnly(2026, 3, 1), new DateOnly(2026, 2, 1), null))).Status);

        var seen = new List<Guid>();
        PageCursor? cursor = null;
        do
        {
            var page = (await expenses.ListExpensesAsync(owner, garageId, ExpenseFilter.None, limit: 2, after: cursor)).Value!;
            seen.AddRange(page.Items.Select(item => item.Id));
            cursor = page.Next;
        }
        while (cursor is not null && seen.Count < 10);
        Assert.Equal(all.Items.Select(item => item.Id), seen);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RuntimeRoleIsConfinedToTheContextGarageAndTheDatabaseEnforcesTheModel()
    {
        var (alice, aliceGarage, _, _) = await CreateFamilyAsync("expense-store-rls-a");
        var (bruno, brunoGarage, _, _) = await CreateFamilyAsync("expense-store-rls-b");
        var aliceCar = await CreateVehicleAsync(alice, aliceGarage, "Carro A");
        var brunoCar = await CreateVehicleAsync(bruno, brunoGarage, "Carro B");
        var brunoExpense = (await expenses.CreateExpenseAsync(bruno, brunoGarage, Guid.NewGuid(), Input(brunoCar, new DateOnly(2026, 2, 10), "Privada", 777))).Value!.Response.ResourceId!.Value;

        Assert.Equal(StoreStatus.NotFound, (await expenses.GetExpenseAsync(alice, brunoGarage, brunoExpense)).Status);
        Assert.Equal(StoreStatus.NotFound, (await expenses.GetExpenseAsync(alice, aliceGarage, brunoExpense)).Status);
        Assert.Equal(StoreStatus.NotFound, (await expenses.UpdateExpenseAsync(alice, aliceGarage, brunoExpense, 1, Input(aliceCar, new DateOnly(2026, 2, 10), "Sequestro", 1))).Status);
        Assert.Equal(StoreStatus.NotFound, (await expenses.VoidExpenseAsync(alice, aliceGarage, brunoExpense, 1)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await expenses.CreateExpenseAsync(alice, aliceGarage, Guid.NewGuid(), Input(brunoCar, new DateOnly(2026, 2, 10), "Veículo alheio", 1))).Status);

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, transaction, "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
                ("a", alice.ToString()), ("g", aliceGarage.ToString()));
            Assert.Equal(0L, await ScalarAsync<long>(connection, transaction, "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", brunoGarage)));
            var crossWrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "INSERT INTO garagemotor.expenses (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor) " +
                "VALUES (gen_random_uuid(), @g, @v, DATE '2026-02-10', 'other', 'Intrusa', 1)",
                ("g", brunoGarage), ("v", brunoCar)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossWrite.SqlState);
            await transaction.RollbackAsync();
        }

        // Partições não herdam a RLS: o runtime não pode lê-las diretamente, nem as de auditoria e recibos.
        foreach (var partition in new[] { "expenses_default", "expenses_202602", "audit_events_default", "operation_receipts_default" })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var direct = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<long>(connection, transaction, $"SELECT count(*) FROM garagemotor.{partition}"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, direct.SqlState);
            await transaction.RollbackAsync();
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, transaction, "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
                ("a", bruno.ToString()), ("g", brunoGarage.ToString()));
            var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "DELETE FROM garagemotor.expenses WHERE garage_id = @g", ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, delete.SqlState);
            await transaction.RollbackAsync();
        }

        // Restrições do modelo valem mesmo para a role de migrations (sem passar pela API).
        foreach (var (values, sqlState) in new[]
        {
            ("@v, DATE '2026-02-10', 'other', 'Zero', 0, 'manual', NULL", PostgresErrorCodes.CheckViolation),
            ("@v, DATE '2026-02-10', 'other', 'Teto', 1000000000000, 'manual', NULL", PostgresErrorCodes.CheckViolation),
            ("@v, DATE '2026-02-10', 'parking', 'Categoria', 1, 'manual', NULL", PostgresErrorCodes.CheckViolation),
            ("@v, DATE '2026-02-10', 'other', '   ', 1, 'manual', NULL", PostgresErrorCodes.CheckViolation),
            ("@v, DATE '2026-02-10', 'fuel', 'Sem vínculo', 1, 'fuel', NULL", PostgresErrorCodes.CheckViolation),
            ("@v, DATE '2026-02-10', 'other', 'Manual vinculada', 1, 'manual', gen_random_uuid()", PostgresErrorCodes.CheckViolation),
            ("@foreign, DATE '2026-02-10', 'other', 'Veículo de outra garagem', 1, 'manual', NULL", PostgresErrorCodes.ForeignKeyViolation),
        })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
                "INSERT INTO garagemotor.expenses (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, origin, origin_id) " +
                $"VALUES (gen_random_uuid(), @g, {values})",
                ("g", aliceGarage), ("v", aliceCar), ("foreign", brunoCar)));
            Assert.Equal(sqlState, violation.SqlState);
        }

        var currency = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.expenses SET currency = 'USD' WHERE garage_id = @g AND expense_id = @e", ("g", brunoGarage), ("e", brunoExpense)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, currency.SqlState);
    }

    /// <summary>
    /// T033: mover a data financeira atualiza na mesma transação quem referencia a despesa pela chave
    /// (expense_id, spent_on, garage_id), e o rollback devolve partição, vínculo, versão e auditoria ao estado anterior.
    /// A referência fica num schema descartável criado e desfeito dentro da própria transação.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task MovingTheFinancialDateCascadesToReferencesAndRollsBackCompletely()
    {
        var (owner, garageId, _, _) = await CreateFamilyAsync("expense-store-rollback");
        var car = await CreateVehicleAsync(owner, garageId, "Carro");
        var expenseId = (await expenses.CreateExpenseAsync(owner, garageId, Guid.NewGuid(), Input(car, new DateOnly(2026, 2, 10), "Abastecimento", 25000, "fuel"))).Value!.Response.ResourceId!.Value;
        var auditBefore = await AuditTrailAsync(garageId, expenseId.ToString("D"));
        var schema = $"gm_ref_{Guid.NewGuid():N}";

        await using (var dataSource = RealEnvironment.CreateMigrationDataSource())
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, transaction, $"""
                CREATE SCHEMA "{schema}";
                CREATE TABLE "{schema}".expense_refs (
                    ref_id uuid PRIMARY KEY,
                    expense_id uuid NOT NULL,
                    expense_date date NOT NULL,
                    garage_id uuid NOT NULL,
                    FOREIGN KEY (expense_id, expense_date, garage_id)
                        REFERENCES garagemotor.expenses (expense_id, spent_on, garage_id) ON UPDATE CASCADE
                );
                INSERT INTO "{schema}".expense_refs VALUES (gen_random_uuid(), @e, DATE '2026-02-10', @g);
                UPDATE garagemotor.expenses SET spent_on = DATE '2026-03-10', version = version + 1
                WHERE garage_id = @g AND expense_id = @e;
                """, ("e", expenseId), ("g", garageId));
            Assert.Equal("2026-03-10", await ScalarAsync<string>(connection, transaction,
                $"SELECT expense_date::text FROM \"{schema}\".expense_refs WHERE expense_id = @e", ("e", expenseId)));
            Assert.Equal("expenses_202603", await ScalarAsync<string>(connection, transaction,
                "SELECT (SELECT relname::text FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @e", ("e", expenseId)));

            // A chave composta impede um vínculo que não corresponda à data atual da despesa.
            var dangling = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                $"INSERT INTO \"{schema}\".expense_refs VALUES (gen_random_uuid(), @e, DATE '2026-02-10', @g)", ("e", expenseId), ("g", garageId)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, dangling.SqlState);
            await transaction.RollbackAsync();
        }

        Assert.Equal("garagemotor.expenses_202602", await PartitionOfAsync(expenseId));
        var reread = (await expenses.GetExpenseAsync(owner, garageId, expenseId)).Value!;
        Assert.Equal((new DateOnly(2026, 2, 10), 1L, 25000L), (reread.SpentOn, reread.Version, reread.AmountMinor));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM pg_namespace WHERE nspname = @s", ("s", schema)));
        Assert.Equal(auditBefore, await AuditTrailAsync(garageId, expenseId.ToString("D")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExpenseMigrationIsIdempotentAndKeepsTheReferenceKey()
    {
        var sql = await File.ReadAllTextAsync(FindMigration("003_expenses.sql"));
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
                   pg_get_partkeydef(c.oid) || ':' || pg_get_constraintdef(pk.oid)
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_constraint pk ON pk.conrelid = c.oid AND pk.contype = 'p'
            WHERE n.nspname = 'garagemotor' AND c.relname = 'expenses'
            """,
            connection);
        Assert.Equal("p:true:true:RANGE (spent_on):PRIMARY KEY (expense_id, spent_on, garage_id)", (string?)await check.ExecuteScalarAsync());
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private static ExpenseInput Input(Guid vehicle, DateOnly spentOn, string description, long amountMinor, string category = "other") =>
        new(vehicle, spentOn, category, description, amountMinor);

    private async Task<Guid> CreateVehicleAsync(Guid actor, Guid garageId, string label)
    {
        var created = await vehicles.CreateVehicleAsync(actor, garageId, Guid.NewGuid(),
            new VehicleInput(label, "car", "Marca", "Modelo", 2020, "flex", null, null, null, "active"));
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

    private static Task<Guid> OwnerOfAsync(Guid garageId) =>
        MigrationScalarAsync<Guid>("SELECT owner_user_id FROM garagemotor.garages WHERE garage_id = @g", ("g", garageId));

    private static Task<string> PartitionOfAsync(Guid expenseId) =>
        MigrationScalarAsync<string>("SELECT (SELECT relnamespace::regnamespace::text || '.' || relname FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @e", ("e", expenseId));

    private static Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters) =>
        MigrationScalarAsync<long>(sql, parameters);

    private static async Task<(Guid CreatedBy, Guid ChangedBy)> AuthorsAsync(Guid garageId, Guid expenseId)
    {
        var authors = await MigrationScalarAsync<Guid[]>(
            "SELECT ARRAY[created_by_user_id, changed_by_user_id] FROM garagemotor.expenses WHERE garage_id = @g AND expense_id = @e",
            ("g", garageId), ("e", expenseId));
        return (authors[0], authors[1]);
    }

    private static Task<string[]> AuditTrailAsync(Guid garageId, string target) =>
        MigrationScalarAsync<string[]>(
            "SELECT coalesce(array_agg(action || ':' || array_to_string(changed_fields, ',') ORDER BY occurred_utc, action), ARRAY[]::text[]) " +
            "FROM garagemotor.audit_events WHERE garage_id = @g AND target_id = @t",
            ("g", garageId), ("t", target));

    private static async Task<T> MigrationScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        AddParameters(command, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        AddParameters(command, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddParameters(command, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddParameters(command, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static void AddParameters(NpgsqlCommand command, (string Name, object Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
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

        throw new FileNotFoundException("Migration file not found from the test output directory.", name);
    }
}
