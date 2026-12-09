using System.Globalization;
using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Expenses;

/// <summary>
/// US2 (FR-006–FR-009, FR-013, SC-002–SC-004) pela borda HTTPS real com PostgreSQL real.
/// Escritos antes de T030/T031: devem falhar enquanto despesas e totais não existirem.
/// Decisões de comportamento fixadas aqui para a implementação:
/// entrada inválida dá 400; veículo inexistente, de outra garagem ou arquivado dá 422 sem distinção;
/// corrigir ou anular despesa já anulada dá 409; a lista inclui anuladas (evidência histórica);
/// filtro por veículo desconhecido devolve coleção vazia; auditoria usa os nomes públicos dos campos;
/// sem distância registrada (antes da US3), custo/km e consumo são indisponíveis e os campos de cobertura são null.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class ExpenseTests
{
    private static readonly string[] ExpenseAttributes =
        ["amountMinor", "category", "currency", "description", "origin", "originId", "spentOn", "state", "vehicleId"];

    private static readonly string[] Categories = ["fuel", "maintenance", "insurance", "tax", "other"];

    private static readonly string[] SummaryFields =
        ["byCategory", "consumptionKmPerLiter", "costPerKm", "coverage", "coveredExpenseMinor", "coveredFrom", "coveredTo", "distanceKm", "efficiencyKmPerKwh", "totalMinor"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateExpenseStoresIntegerCentsAsAClosedManualResourceAndRejectsInvalidInput()
    {
        using var owner = await ApiActor.CreateAsync("expense-create");
        var garage = await CreateGarageAsync(owner, "Família Despesas");
        var vehicle = (await CreateVehicleAsync(owner, garage, "Carro")).Id;

        var created = await owner.PostAsync(
            $"api/v1/garages/{garage}/expenses",
            Expense(vehicle, "2026-03-15", "insurance", "  Seguro anual  ", 123456),
            Guid.NewGuid());
        AssertResource(created, HttpStatusCode.Created, "expense", ExpenseAttributes);
        Assert.Equal("\"1\"", created.ETag);
        var attributes = created.Json.GetProperty("attributes");
        Assert.Equal(JsonValueKind.Number, attributes.GetProperty("amountMinor").ValueKind);
        Assert.Equal(123456L, attributes.GetProperty("amountMinor").GetInt64());
        Assert.Equal("BRL", attributes.GetProperty("currency").GetString());
        Assert.Equal("manual", attributes.GetProperty("origin").GetString());
        Assert.Equal(JsonValueKind.Null, attributes.GetProperty("originId").ValueKind);
        Assert.Equal("active", attributes.GetProperty("state").GetString());
        Assert.Equal("Seguro anual", attributes.GetProperty("description").GetString());
        Assert.Equal("2026-03-15", attributes.GetProperty("spentOn").GetString());
        Assert.Equal(vehicle, attributes.GetProperty("vehicleId").GetGuid());

        var reread = await owner.GetAsync($"api/v1/garages/{garage}/expenses/{created.Id}");
        AssertResource(reread, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.True(JsonElement.DeepEquals(created.Json, reread.Json));
        Assert.Equal(123456L, await GarageDatabase.ScalarAsync<long>(
            "SELECT amount_minor FROM garagemotor.expenses WHERE garage_id = @garage AND expense_id = @id",
            ("garage", garage), ("id", created.Id)));

        foreach (var amount in new[] { 1L, 999_999_999_999L })
        {
            var boundary = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, "2026-03-16", "other", "Limite", amount), Guid.NewGuid());
            AssertResource(boundary, HttpStatusCode.Created, "expense", ExpenseAttributes);
            Assert.Equal(amount, boundary.Json.GetProperty("attributes").GetProperty("amountMinor").GetInt64());
        }

        foreach (var category in new[] { "fuel", "maintenance", "tax" })
        {
            AssertResource(
                await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, "2026-03-17", category, category, 100), Guid.NewGuid()),
                HttpStatusCode.Created,
                "expense",
                ExpenseAttributes);
        }

        var before = await CountExpensesAsync(garage);
        foreach (var invalid in new object[]
        {
            Expense(vehicle, "2026-03-15", "other", "Zero", 0),
            Expense(vehicle, "2026-03-15", "other", "Negativo", -1),
            Expense(vehicle, "2026-03-15", "other", "Acima do teto", 1_000_000_000_000),
            new { vehicleId = vehicle, spentOn = "2026-03-15", category = "other", description = "Fração", amountMinor = 12.5 },
            new { vehicleId = vehicle, spentOn = "2026-03-15", category = "other", description = "Texto", amountMinor = "1000" },
            new { vehicleId = vehicle, spentOn = "2026-03-15", category = "other", description = "Nulo", amountMinor = (long?)null },
            Expense(vehicle, "2026-03-15", "other", string.Empty, 100),
            Expense(vehicle, "2026-03-15", "other", "   ", 100),
            Expense(vehicle, "2026-03-15", "other", new string('x', 501), 100),
            Expense(vehicle, "2026-03-15", "parking", "Categoria", 100),
            Expense(vehicle, "2026-02-30", "other", "Data inexistente", 100),
            Expense(vehicle, "15/03/2026", "other", "Data local", 100),
            new { spentOn = "2026-03-15", category = "other", description = "Sem veículo", amountMinor = 100 },
            new { vehicleId = "carro", spentOn = "2026-03-15", category = "other", description = "Veículo inválido", amountMinor = 100 },
        })
        {
            AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/expenses", invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, "2026-03-15", "other", "Sem chave", 100)), HttpStatusCode.BadRequest);
        Assert.Equal(before, await CountExpensesAsync(garage));
        Assert.Equal(new string('x', 500), (await owner.PostAsync(
            $"api/v1/garages/{garage}/expenses",
            Expense(vehicle, "2026-03-15", "other", new string('x', 500), 100),
            Guid.NewGuid())).Attribute("description"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExpenseRequiresAnActiveVehicleOfTheSameGarageAndAFailedCreateKeepsNoReceipt()
    {
        using var owner = await ApiActor.CreateAsync("expense-vehicle");
        using var stranger = await ApiActor.CreateAsync("expense-vehicle-other");
        var garage = await CreateGarageAsync(owner, "Família Referência");
        var otherGarage = await CreateGarageAsync(stranger, "Outra família");
        var active = (await CreateVehicleAsync(owner, garage, "Ativo")).Id;
        var archivedVehicle = await CreateVehicleAsync(owner, garage, "Arquivado");
        var archive = await owner.PutAsync(
            $"api/v1/garages/{garage}/vehicles/{archivedVehicle.Id}",
            new { label = "Arquivado", kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "flex", plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "archived" },
            archivedVehicle.Version);
        Assert.Equal(HttpStatusCode.OK, archive.Status);
        var foreign = (await CreateVehicleAsync(stranger, otherGarage, "Veículo alheio secreto")).Id;

        var key = Guid.NewGuid();
        foreach (var vehicle in new[] { archivedVehicle.Id, foreign, Guid.NewGuid() })
        {
            var refused = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, "2026-04-01", "tax", "IPVA", 50000), key);
            AssertProblem(refused, HttpStatusCode.UnprocessableEntity);
            Assert.DoesNotContain("secreto", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(0L, await CountExpensesAsync(garage));
        Assert.Equal(0L, await CountExpensesAsync(otherGarage));

        // A recusa não deixou recibo: a mesma chave cria a despesa corrigida, sem 409.
        var created = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(active, "2026-04-01", "tax", "IPVA", 50000), key);
        AssertResource(created, HttpStatusCode.Created, "expense", ExpenseAttributes);
        Assert.Equal(1L, await CountExpensesAsync(garage));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorrectionAndVoidUseVersionsKeepTheEvidenceAndAuditOnlyFieldNames()
    {
        using var owner = await ApiActor.CreateAsync("expense-edit-owner");
        using var editor = await ApiActor.CreateAsync("expense-edit-editor");
        using var reader = await ApiActor.CreateAsync("expense-edit-reader");
        var garage = await CreateGarageAsync(owner, "Família Correção");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var vehicle = (await CreateVehicleAsync(owner, garage, "Carro")).Id;

        var created = await editor.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, "2026-05-10", "maintenance", "Troca de óleo", 18990), Guid.NewGuid());
        AssertResource(created, HttpStatusCode.Created, "expense", ExpenseAttributes);
        var path = $"api/v1/garages/{garage}/expenses/{created.Id}";
        var correction = Expense(vehicle, "2026-05-10", "maintenance", "Troca de óleo e filtro", 23990);

        AssertProblem(await editor.PutAsync(path, correction, null), HttpStatusCode.BadRequest);
        AssertProblem(await reader.PutAsync(path, correction, created.Version), HttpStatusCode.Forbidden);
        var corrected = await owner.PutAsync(path, correction, created.Version);
        AssertResource(corrected, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal((created.Id, created.Version + 1, "23990", "Troca de óleo e filtro"), (corrected.Id, corrected.Version, corrected.Attribute("amountMinor"), corrected.Attribute("description")));

        AssertProblem(await editor.PutAsync(path, Expense(vehicle, "2026-05-10", "maintenance", "Sobrescrita", 1), created.Version), HttpStatusCode.Conflict);
        Assert.Equal("23990", (await owner.GetAsync(path)).Attribute("amountMinor"));

        AssertProblem(await editor.DeleteAsync(path), HttpStatusCode.BadRequest);
        AssertProblem(await reader.DeleteAsync(path, corrected.Version), HttpStatusCode.Forbidden);
        AssertProblem(await editor.DeleteAsync(path, created.Version), HttpStatusCode.Conflict);
        var voided = await editor.DeleteAsync(path, corrected.Version);
        AssertResource(voided, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal(("voided", corrected.Version + 1, "23990"), (voided.Attribute("state"), voided.Version, voided.Attribute("amountMinor")));

        AssertProblem(await owner.PutAsync(path, correction, voided.Version), HttpStatusCode.Conflict);
        AssertProblem(await owner.DeleteAsync(path, voided.Version), HttpStatusCode.Conflict);
        var afterVoid = await reader.GetAsync(path);
        AssertResource(afterVoid, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal(("voided", voided.Version), (afterVoid.Attribute("state"), afterVoid.Version));
        Assert.Contains(Items(await reader.GetAsync($"api/v1/garages/{garage}/expenses")), item => item.GetProperty("id").GetGuid() == created.Id);
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @garage AND expense_id = @id AND state::text = 'voided'",
            ("garage", garage), ("id", created.Id)));

        var target = created.Id.ToString("D");
        Assert.Equal(3L, await AuditCountAsync(garage, target, "true"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "changed_fields @> ARRAY['amountMinor','description']::varchar[] AND cardinality(changed_fields) = 2"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "changed_fields = ARRAY['state']::varchar[]"));
        Assert.Equal(0L, await AuditCountAsync(garage, target, "actor_id IN (@editor, @owner)", ("editor", editor.UserId.ToString("D")), ("owner", owner.UserId.ToString("D"))));
        Assert.Equal(2L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(DISTINCT actor_id) FROM garagemotor.audit_events WHERE garage_id = @garage AND target_id = @target",
            ("garage", garage), ("target", target)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SpentOnSelectsTheMonthlyPartitionAndMovingTheDateKeepsTheSameExpense()
    {
        using var owner = await ApiActor.CreateAsync("expense-partition");
        var garage = await CreateGarageAsync(owner, "Família Partição");
        var vehicle = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 10);
        var previous = current.AddMonths(-1);
        var outsideWindow = current.AddYears(-5);

        var created = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(vehicle, Iso(current), "other", "Lavagem", 4000), Guid.NewGuid());
        AssertResource(created, HttpStatusCode.Created, "expense", ExpenseAttributes);
        Assert.Equal($"garagemotor.expenses_{current:yyyyMM}", await PartitionOfAsync(created.Id));

        var path = $"api/v1/garages/{garage}/expenses/{created.Id}";
        var moved = await owner.PutAsync(path, Expense(vehicle, Iso(previous), "other", "Lavagem", 4000), created.Version);
        AssertResource(moved, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal((created.Id, Iso(previous)), (moved.Id, moved.Attribute("spentOn")));
        Assert.Equal($"garagemotor.expenses_{previous:yyyyMM}", await PartitionOfAsync(created.Id));

        var historical = await owner.PutAsync(path, Expense(vehicle, Iso(outsideWindow), "other", "Lavagem", 4000), moved.Version);
        AssertResource(historical, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal("garagemotor.expenses_default", await PartitionOfAsync(created.Id));
        Assert.Equal(1L, await CountExpensesAsync(garage));

        var reread = await owner.GetAsync(path);
        Assert.Equal((Iso(outsideWindow), historical.Version), (reread.Attribute("spentOn"), reread.Version));
        Assert.Empty(Items(await owner.GetAsync($"api/v1/garages/{garage}/expenses?from={Iso(previous)}&to={Iso(current)}")));
        Assert.Single(Items(await owner.GetAsync($"api/v1/garages/{garage}/expenses?from={Iso(outsideWindow)}&to={Iso(outsideWindow)}")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ListFiltersAreInclusiveAndPaginationIsCompleteAndBoundToTheGarage()
    {
        using var owner = await ApiActor.CreateAsync("expense-list");
        var garage = await CreateGarageAsync(owner, "Família Filtros");
        var otherGarage = await CreateGarageAsync(owner, "Família Outra");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var motorcycle = (await CreateVehicleAsync(owner, garage, "Moto")).Id;
        var otherVehicle = (await CreateVehicleAsync(owner, otherGarage, "Outro")).Id;
        var january = await CreateExpenseAsync(owner, garage, Expense(car, "2026-01-31", "other", "Janeiro", 100));
        var februaryFirst = await CreateExpenseAsync(owner, garage, Expense(car, "2026-02-01", "other", "Início de fevereiro", 200));
        var februaryLast = await CreateExpenseAsync(owner, garage, Expense(motorcycle, "2026-02-28", "other", "Fim de fevereiro", 300));
        var march = await CreateExpenseAsync(owner, garage, Expense(motorcycle, "2026-03-01", "other", "Março", 400));
        await CreateExpenseAsync(owner, otherGarage, Expense(otherVehicle, "2026-02-15", "other", "Outra garagem", 999));

        var basePath = $"api/v1/garages/{garage}/expenses";
        Assert.Equal(
            new[] { january, februaryFirst, februaryLast, march }.Order(),
            Ids(await owner.GetAsync(basePath)).Order());
        Assert.Equal(
            new[] { februaryFirst, februaryLast }.Order(),
            Ids(await owner.GetAsync($"{basePath}?from=2026-02-01&to=2026-02-28")).Order());
        Assert.Equal(
            new[] { februaryLast, march }.Order(),
            Ids(await owner.GetAsync($"{basePath}?vehicleId={motorcycle}")).Order());
        Assert.Equal([februaryFirst], Ids(await owner.GetAsync($"{basePath}?from=2026-02-01&to=2026-02-28&vehicleId={car}")));
        Assert.Equal([january], Ids(await owner.GetAsync($"{basePath}?to=2026-01-31")));
        Assert.Equal([march], Ids(await owner.GetAsync($"{basePath}?from=2026-03-01")));
        Assert.Empty(Ids(await owner.GetAsync($"{basePath}?vehicleId={otherVehicle}")));
        Assert.Empty(Ids(await owner.GetAsync($"{basePath}?vehicleId={Guid.NewGuid()}")));

        foreach (var query in new[] { "from=2026-03-01&to=2026-02-01", "from=2026-02-30", "to=01/02/2026", "vehicleId=moto", "limit=0", "limit=101", "cursor=invalido" })
        {
            AssertProblem(await owner.GetAsync($"{basePath}?{query}"), HttpStatusCode.BadRequest);
        }

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await owner.GetAsync(cursor is null ? $"{basePath}?limit=1" : $"{basePath}?limit=1&cursor={Uri.EscapeDataString(cursor)}");
            var items = Items(page);
            Assert.True(items.Length <= 1);
            seen.AddRange(items.Select(item => item.GetProperty("id").GetGuid()));
            var next = page.Json.GetProperty("nextCursor");
            cursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
            if (cursor is not null && seen.Count == 1)
            {
                AssertProblem(
                    await owner.GetAsync($"api/v1/garages/{otherGarage}/expenses?limit=1&cursor={Uri.EscapeDataString(cursor)}"),
                    HttpStatusCode.BadRequest);
            }
        }
        while (cursor is not null && seen.Count < 10);

        Assert.Equal(new[] { january, februaryFirst, februaryLast, march }.Order(), seen.Order());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatedCreateExpenseReturnsTheOriginalAndARevokedMemberCannotRecoverIt()
    {
        using var owner = await ApiActor.CreateAsync("expense-replay-owner");
        using var editor = await ApiActor.CreateAsync("expense-replay-editor");
        var garage = await CreateGarageAsync(owner, "Família Repetição");
        var otherGarage = await CreateGarageAsync(owner, "Família Repetição 2");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, otherGarage, editor, "editor");
        var vehicle = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var otherVehicle = (await CreateVehicleAsync(owner, otherGarage, "Carro 2")).Id;

        var key = Guid.NewGuid();
        var input = Expense(vehicle, "2026-06-05", "fuel", "Posto da esquina sigiloso", 25000);
        var path = $"api/v1/garages/{garage}/expenses";
        var created = await editor.PostAsync(path, input, key);
        AssertResource(created, HttpStatusCode.Created, "expense", ExpenseAttributes);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => editor.PostAsync(path, input, key)));
        foreach (var replay in concurrent)
        {
            AssertResource(replay, HttpStatusCode.Created, "expense", ExpenseAttributes);
            Assert.True(JsonElement.DeepEquals(created.Json, replay.Json));
        }

        Assert.Equal(1L, await CountExpensesAsync(garage));
        Assert.Equal(25000L, (await owner.GetAsync($"api/v1/garages/{garage}/summary")).Json.GetProperty("totalMinor").GetInt64());

        AssertProblem(await editor.PostAsync(path, Expense(vehicle, "2026-06-05", "fuel", "Posto da esquina sigiloso", 25001), key), HttpStatusCode.Conflict);
        AssertProblem(
            await editor.PostAsync(
                $"api/v1/garages/{garage}/vehicles",
                new { label = "Reuso", kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "flex", plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "active" },
                key),
            HttpStatusCode.Conflict);
        Assert.Equal(1L, await CountExpensesAsync(garage));

        // Chave é por ator e contexto: a mesma chave em outra garagem é outra operação.
        var elsewhere = await editor.PostAsync($"api/v1/garages/{otherGarage}/expenses", Expense(otherVehicle, "2026-06-05", "fuel", "Outra", 100), key);
        AssertResource(elsewhere, HttpStatusCode.Created, "expense", ExpenseAttributes);
        Assert.NotEqual(created.Id, elsewhere.Id);

        var corrected = await owner.PutAsync($"{path}/{created.Id}", Expense(vehicle, "2026-06-05", "fuel", "Corrigida", 26000), created.Version);
        Assert.Equal(HttpStatusCode.OK, corrected.Status);
        var afterCorrection = await editor.PostAsync(path, input, key);
        AssertResource(afterCorrection, HttpStatusCode.Created, "expense", ExpenseAttributes);
        Assert.Equal((created.Id, created.Version), (afterCorrection.Id, afterCorrection.Version));

        await RevokeMemberAsync(owner, garage, editor.UserId);
        var revokedReplay = await editor.PostAsync(path, input, key);
        AssertProblem(revokedReplay, HttpStatusCode.NotFound);
        Assert.DoesNotContain(created.Id.ToString("D"), revokedReplay.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sigiloso", revokedReplay.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("25000", revokedReplay.Body, StringComparison.Ordinal);
        AssertProblem(await editor.GetAsync($"{path}/{created.Id}"), HttpStatusCode.NotFound);
        AssertProblem(await editor.GetAsync(path), HttpStatusCode.NotFound);
        Assert.Equal(1L, await CountExpensesAsync(garage));
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"api/v1/garages/{otherGarage}/expenses/{elsewhere.Id}")).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SummaryTotalsExcludeVoidedExpensesFollowFiltersAndCostPerKmIsUnavailableWithoutDistance()
    {
        using var owner = await ApiActor.CreateAsync("expense-summary-owner");
        using var reader = await ApiActor.CreateAsync("expense-summary-reader");
        using var stranger = await ApiActor.CreateAsync("expense-summary-stranger");
        var garage = await CreateGarageAsync(owner, "Família Totais");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var motorcycle = (await CreateVehicleAsync(owner, garage, "Moto")).Id;

        await CreateExpenseAsync(owner, garage, Expense(car, "2026-01-20", "insurance", "Seguro", 100000));
        await CreateExpenseAsync(owner, garage, Expense(car, "2026-02-10", "tax", "IPVA", 25050));
        var motorcycleOther = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(motorcycle, "2026-02-28", "other", "Estacionamento", 999), Guid.NewGuid());
        var voided = await owner.PostAsync($"api/v1/garages/{garage}/expenses", Expense(car, "2026-02-15", "other", "Lançada por engano", 500), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync($"api/v1/garages/{garage}/expenses/{voided.Id}", voided.Version)).Status);
        await CreateExpenseAsync(owner, garage, Expense(motorcycle, "2026-03-01", "maintenance", "Revisão", 30000));

        var summaryPath = $"api/v1/garages/{garage}/summary";
        AssertSummary(await reader.GetAsync(summaryPath), 156049, new() { ["insurance"] = 100000, ["tax"] = 25050, ["other"] = 999, ["maintenance"] = 30000 });
        AssertSummary(await owner.GetAsync($"{summaryPath}?from=2026-02-01&to=2026-02-28"), 26049, new() { ["tax"] = 25050, ["other"] = 999 });
        AssertSummary(await owner.GetAsync($"{summaryPath}?vehicleId={car}"), 125050, new() { ["insurance"] = 100000, ["tax"] = 25050 });
        AssertSummary(await owner.GetAsync($"{summaryPath}?from=2026-02-01&to=2026-02-28&vehicleId={motorcycle}"), 999, new() { ["other"] = 999 });
        AssertSummary(await owner.GetAsync($"{summaryPath}?from=2025-01-01&to=2025-12-31"), 0, []);

        var corrected = await owner.PutAsync(
            $"api/v1/garages/{garage}/expenses/{motorcycleOther.Id}",
            Expense(motorcycle, "2026-02-28", "other", "Estacionamento", 1999),
            motorcycleOther.Version);
        Assert.Equal(HttpStatusCode.OK, corrected.Status);
        AssertSummary(await owner.GetAsync($"{summaryPath}?from=2026-02-01&to=2026-02-28"), 27049, new() { ["tax"] = 25050, ["other"] = 1999 });

        foreach (var query in new[] { "from=2026-03-01&to=2026-02-01", "from=2026-13-01", "vehicleId=carro" })
        {
            AssertProblem(await owner.GetAsync($"{summaryPath}?{query}"), HttpStatusCode.BadRequest);
        }

        AssertProblem(await stranger.GetAsync(summaryPath), HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExpensesOfAnotherGarageAreNotFoundAndReadersCannotWrite()
    {
        using var alice = await ApiActor.CreateAsync("expense-isolation-alice");
        using var bruno = await ApiActor.CreateAsync("expense-isolation-bruno");
        var aliceGarage = await CreateGarageAsync(alice, "Família Alice");
        var brunoGarage = await CreateGarageAsync(bruno, "Família Bruno");
        var sharedGarage = await CreateGarageAsync(alice, "Família compartilhada");
        await AddMemberAsync(alice, sharedGarage, bruno, "reader");
        var aliceVehicle = (await CreateVehicleAsync(alice, aliceGarage, "Carro da Alice")).Id;
        var sharedVehicle = (await CreateVehicleAsync(alice, sharedGarage, "Carro compartilhado")).Id;
        var brunoVehicle = (await CreateVehicleAsync(bruno, brunoGarage, "Carro do Bruno")).Id;
        var aliceExpense = await alice.PostAsync($"api/v1/garages/{aliceGarage}/expenses", Expense(aliceVehicle, "2026-07-01", "insurance", "Seguro da Alice", 77777), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, aliceExpense.Status);
        var sharedExpense = await alice.PostAsync($"api/v1/garages/{sharedGarage}/expenses", Expense(sharedVehicle, "2026-07-01", "other", "Compartilhada", 100), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, sharedExpense.Status);

        var probes = new[]
        {
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/expenses"),
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/expenses/{aliceExpense.Id}"),
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/summary"),
            await bruno.GetAsync($"api/v1/garages/{brunoGarage}/expenses/{aliceExpense.Id}"),
            await bruno.GetAsync($"api/v1/garages/{sharedGarage}/expenses/{aliceExpense.Id}"),
            await bruno.PutAsync($"api/v1/garages/{brunoGarage}/expenses/{aliceExpense.Id}", Expense(brunoVehicle, "2026-07-01", "other", "Sequestro", 1), aliceExpense.Version),
            await bruno.DeleteAsync($"api/v1/garages/{brunoGarage}/expenses/{aliceExpense.Id}", aliceExpense.Version),
            await bruno.PostAsync($"api/v1/garages/{aliceGarage}/expenses", Expense(aliceVehicle, "2026-07-01", "other", "Intruso", 1), Guid.NewGuid()),
            await bruno.GetAsync($"api/v1/garages/{Guid.NewGuid()}/expenses"),
        };
        foreach (var probe in probes)
        {
            AssertProblem(probe, HttpStatusCode.NotFound);
            Assert.DoesNotContain("Alice", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("77777", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(aliceExpense.Id.ToString("D"), probe.Body, StringComparison.OrdinalIgnoreCase);
        }

        AssertProblem(
            await bruno.PostAsync($"api/v1/garages/{brunoGarage}/expenses", Expense(aliceVehicle, "2026-07-01", "other", "Veículo alheio", 1), Guid.NewGuid()),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal(0L, await CountExpensesAsync(brunoGarage));
        Assert.Equal(0L, (await bruno.GetAsync($"api/v1/garages/{brunoGarage}/summary")).Json.GetProperty("totalMinor").GetInt64());

        // Leitor da garagem compartilhada consulta, mas não escreve, nem reutilizando a chave de quem criou.
        Assert.Equal([sharedExpense.Id], Ids(await bruno.GetAsync($"api/v1/garages/{sharedGarage}/expenses")));
        Assert.Equal(100L, (await bruno.GetAsync($"api/v1/garages/{sharedGarage}/summary")).Json.GetProperty("totalMinor").GetInt64());
        AssertProblem(
            await bruno.PostAsync($"api/v1/garages/{sharedGarage}/expenses", Expense(sharedVehicle, "2026-07-02", "other", "Leitor", 1), Guid.NewGuid()),
            HttpStatusCode.Forbidden);
        AssertProblem(
            await bruno.PutAsync($"api/v1/garages/{sharedGarage}/expenses/{sharedExpense.Id}", Expense(sharedVehicle, "2026-07-01", "other", "Leitor edita", 1), sharedExpense.Version),
            HttpStatusCode.Forbidden);
        AssertProblem(await bruno.DeleteAsync($"api/v1/garages/{sharedGarage}/expenses/{sharedExpense.Id}", sharedExpense.Version), HttpStatusCode.Forbidden);
        Assert.Equal(1L, await CountExpensesAsync(sharedGarage));
        Assert.Equal("Seguro da Alice", (await alice.GetAsync($"api/v1/garages/{aliceGarage}/expenses/{aliceExpense.Id}")).Attribute("description"));
    }

    private static object Expense(Guid vehicleId, string spentOn, string category, string description, long amountMinor) =>
        new { vehicleId, spentOn, category, description, amountMinor };

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<Guid> CreateExpenseAsync(ApiActor actor, Guid garage, object input)
    {
        var response = await actor.PostAsync($"api/v1/garages/{garage}/expenses", input, Guid.NewGuid());
        AssertResource(response, HttpStatusCode.Created, "expense", ExpenseAttributes);
        return response.Id;
    }

    private static Guid[] Ids(ApiResponse response) =>
        [.. Items(response).Select(item =>
        {
            AssertResourceShape(item, "expense", ExpenseAttributes);
            return item.GetProperty("id").GetGuid();
        })];

    private static void AssertSummary(ApiResponse response, long total, Dictionary<string, long> byCategory)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("application/json", response.MediaType);
        var summary = response.Json;
        Assert.Equal(SummaryFields, summary.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(total, summary.GetProperty("totalMinor").GetInt64());
        var categories = summary.GetProperty("byCategory").EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetInt64());
        Assert.All(categories.Keys, key => Assert.Contains(key, Categories));
        Assert.Equal(
            byCategory.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            categories.Where(pair => pair.Value != 0).OrderBy(pair => pair.Key, StringComparer.Ordinal));

        // Sem distância registrada não há indicador completo nem divisão por zero.
        Assert.Equal("unavailable", summary.GetProperty("coverage").GetString());
        foreach (var field in new[] { "consumptionKmPerLiter", "efficiencyKmPerKwh", "costPerKm", "coveredFrom", "coveredTo", "distanceKm", "coveredExpenseMinor" })
        {
            Assert.Equal(JsonValueKind.Null, summary.GetProperty(field).ValueKind);
        }
    }

    private static Task<long> CountExpensesAsync(Guid garage) => GarageDatabase.ScalarAsync<long>(
        "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @garage",
        ("garage", garage));

    private static async Task<string> PartitionOfAsync(Guid expense) =>
        (await GarageDatabase.ScalarAsync<string>(
            "SELECT (SELECT relnamespace::regnamespace::text || '.' || relname FROM pg_class WHERE oid = e.tableoid) FROM garagemotor.expenses e WHERE expense_id = @id",
            ("id", expense)))!;

    private static Task<long> AuditCountAsync(Guid garage, string target, string condition, params (string Name, object Value)[] extra) =>
        GarageDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = @garage AND target_id = @target AND ({condition})",
            [("garage", garage), ("target", target), .. extra]);
}
