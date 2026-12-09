using System.Globalization;
using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Maintenance;

/// <summary>
/// US4 (FR-014–FR-017, SC-002) pela borda HTTPS real com PostgreSQL real.
/// Escritos antes de T048/T049: devem falhar enquanto manutenção, planos, compromissos e lembretes não existirem.
/// Decisões de comportamento fixadas aqui para a implementação:
/// <list type="bullet">
/// <item>Manutenção com `amountMinor` cria uma única despesa `maintenance`/`origin=maintenance` com a descrição, o
/// veículo e a data da manutenção; sem valor, `amountMinor`, `expenseId` e `expenseDate` são null. Na correção, valor
/// novo cria a despesa, valor retirado anula a despesa e valor alterado a corrige; a despesa não é editável por
/// despesas (422). Veículo ativo da garagem, senão 422 sem recibo. Lista da conclusão mais recente para a mais antiga.</item>
/// <item>Plano e compromisso exigem `dueOn` ou `dueKm`; a recorrência (`intervalMonths`/`intervalKm`) exige o limite
/// correspondente (400 sem ele). Manutenção com `planId` (plano ativo do mesmo veículo, senão 422) conclui o ciclo:
/// o próximo vencimento parte da conclusão (data + meses, ajustada ao fim do mês; odômetro + km) e, sem recorrência, o
/// plano fica `completed`. Corrigir a manutenção mais recente do plano recalcula o vencimento. `planId` não muda na
/// correção (422).</item>
/// <item>`completeCommitment` (Idempotency-Key e If-Match) marca o compromisso como `completed` com data e odômetro e,
/// com recorrência, cria o próximo ciclo a partir da conclusão (fim de mês ajustado); repetir a mesma chave devolve
/// o mesmo resultado sem novo ciclo. Concluir compromisso já concluído ou cancelado dá 409.</item>
/// <item>Lembretes são projeções de planos ativos e compromissos ativos ou concluídos. Última leitura: o registro ativo
/// mais recente por data (e odômetro) entre abastecimentos, recargas e manutenções do veículo, sem estimativa.
/// "Hoje" é a data no fuso da garagem. `due` quando `dueOn` ≤ hoje ou leitura ≥ `dueKm` (o primeiro limite atingido);
/// `upcoming` dentro de 30 dias ou de 500 km; `unknown` para limite só por km sem leitura; `completed` para concluídos;
/// fora da janela o item não aparece. O id do lembrete é o da referência.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class MaintenanceTests
{
    private static readonly string[] MaintenanceAttributes =
        ["amountMinor", "completedOn", "description", "expenseDate", "expenseId", "kind", "odometerKm", "planId", "vehicleId"];

    private static readonly string[] PlanAttributes = ["dueKm", "dueOn", "intervalKm", "intervalMonths", "state", "title", "vehicleId"];

    private static readonly string[] CommitmentAttributes =
        ["completedKm", "completedOn", "dueKm", "dueOn", "intervalKm", "intervalMonths", "kind", "state", "title", "vehicleId"];

    private static readonly string[] ReminderAttributes =
        ["dueKm", "dueOn", "lastReadingKm", "lastReadingOn", "referenceId", "referenceKind", "state", "title", "vehicleId"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MaintenanceCostIsASingleExpenseThatFollowsCorrectionsAndInvalidInputIsRejected()
    {
        using var owner = await ApiActor.CreateAsync("maintenance-cost");
        using var stranger = await ApiActor.CreateAsync("maintenance-cost-other");
        var garage = await CreateGarageAsync(owner, "Família Oficina");
        var otherGarage = await CreateGarageAsync(stranger, "Outra família");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;

        var created = await owner.PostAsync(MaintenancePath(garage), Maintenance(car, "preventive", "  Troca de óleo  ", "2026-03-15", 15_000, 25_990), Guid.NewGuid());
        AssertResource(created, HttpStatusCode.Created, "maintenance", MaintenanceAttributes);
        var attributes = created.Json.GetProperty("attributes");
        Assert.Equal(("Troca de óleo", "2026-03-15", 15_000, 25_990L, "2026-03-15"),
            (attributes.GetProperty("description").GetString(), attributes.GetProperty("completedOn").GetString(), attributes.GetProperty("odometerKm").GetInt32(),
                attributes.GetProperty("amountMinor").GetInt64(), attributes.GetProperty("expenseDate").GetString()));
        var expensePath = $"api/v1/garages/{garage}/expenses/{attributes.GetProperty("expenseId").GetGuid()}";
        var expense = await owner.GetAsync(expensePath);
        Assert.Equal(("maintenance", "maintenance", created.Id.ToString("D"), "25990", "Troca de óleo", "2026-03-15"),
            (expense.Attribute("category"), expense.Attribute("origin"), expense.Attribute("originId"), expense.Attribute("amountMinor"), expense.Attribute("description"), expense.Attribute("spentOn")));
        AssertProblem(await owner.PutAsync(expensePath, new { vehicleId = car, spentOn = "2026-03-15", category = "maintenance", description = "Editada", amountMinor = 1 }, expense.Version), HttpStatusCode.UnprocessableEntity);

        var free = await owner.PostAsync(MaintenancePath(garage), Maintenance(car, "corrective", "Aperto da correia", "2026-03-20", 15_200), Guid.NewGuid());
        AssertResource(free, HttpStatusCode.Created, "maintenance", MaintenanceAttributes);
        foreach (var name in new[] { "amountMinor", "expenseId", "expenseDate", "planId" })
        {
            Assert.Equal(JsonValueKind.Null, free.Json.GetProperty("attributes").GetProperty(name).ValueKind);
        }

        Assert.Equal(25_990L, Total(await owner.GetAsync(SummaryPath(garage))));

        // Correção: valor alterado corrige a despesa; valor retirado a anula; valor novo cria uma.
        var path = $"{MaintenancePath(garage)}/{created.Id}";
        AssertProblem(await owner.PutAsync(path, Maintenance(car, "preventive", "Troca de óleo e filtro", "2026-03-15", 15_000, 29_990), null), HttpStatusCode.BadRequest);
        var corrected = await owner.PutAsync(path, Maintenance(car, "preventive", "Troca de óleo e filtro", "2026-03-15", 15_000, 29_990), created.Version);
        AssertResource(corrected, HttpStatusCode.OK, "maintenance", MaintenanceAttributes);
        Assert.Equal(("29990", "Troca de óleo e filtro"), ((await owner.GetAsync(expensePath)).Attribute("amountMinor"), (await owner.GetAsync(expensePath)).Attribute("description")));
        AssertProblem(await owner.PutAsync(path, Maintenance(car, "preventive", "Sobrescrita", "2026-03-15", 15_000, 1), created.Version), HttpStatusCode.Conflict);
        var withoutCost = await owner.PutAsync(path, Maintenance(car, "preventive", "Troca de óleo e filtro", "2026-03-15", 15_000), corrected.Version);
        AssertResource(withoutCost, HttpStatusCode.OK, "maintenance", MaintenanceAttributes);
        Assert.Equal(JsonValueKind.Null, withoutCost.Json.GetProperty("attributes").GetProperty("expenseId").ValueKind);
        Assert.Equal("voided", (await owner.GetAsync(expensePath)).Attribute("state"));
        var freePath = $"{MaintenancePath(garage)}/{free.Id}";
        var withCost = await owner.PutAsync(freePath, Maintenance(car, "corrective", "Aperto da correia", "2026-03-20", 15_200, 8_000), free.Version);
        AssertResource(withCost, HttpStatusCode.OK, "maintenance", MaintenanceAttributes);
        Assert.Equal(8_000L, withCost.Json.GetProperty("attributes").GetProperty("amountMinor").GetInt64());
        Assert.Equal(8_000L, Total(await owner.GetAsync(SummaryPath(garage))));
        Assert.Equal(2L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g AND origin::text = 'maintenance'", ("g", garage)));

        var listed = Items(await owner.GetAsync(MaintenancePath(garage)));
        Assert.Equal([free.Id, created.Id], listed.Select(item => item.GetProperty("id").GetGuid()));

        foreach (var invalid in new object[]
        {
            Maintenance(car, "repair", "Tipo", "2026-03-15", 1),
            Maintenance(car, "preventive", "   ", "2026-03-15", 1),
            Maintenance(car, "preventive", new string('x', 501), "2026-03-15", 1),
            Maintenance(car, "preventive", "Data", "15/03/2026", 1),
            Maintenance(car, "preventive", "Odômetro", "2026-03-15", -1),
            Maintenance(car, "preventive", "Odômetro", "2026-03-15", 10_000_000),
            Maintenance(car, "preventive", "Zero", "2026-03-15", 1, 0),
            new { vehicleId = car, kind = "preventive", description = "Texto", completedOn = "2026-03-15", odometerKm = 1, amountMinor = "100", planId = (Guid?)null },
            new { vehicleId = car, kind = "preventive", description = "Extra", completedOn = "2026-03-15", odometerKm = 1, planId = (Guid?)null, nextDue = "2026-09-15" },
            new { kind = "preventive", description = "Sem veículo", completedOn = "2026-03-15", odometerKm = 1 },
        })
        {
            AssertProblem(await owner.PostAsync(MaintenancePath(garage), invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        var foreign = (await CreateVehicleAsync(stranger, otherGarage, "Carro alheio")).Id;
        AssertProblem(await owner.PostAsync(MaintenancePath(garage), Maintenance(foreign, "preventive", "Alheia", "2026-03-15", 1, 100), Guid.NewGuid()), HttpStatusCode.UnprocessableEntity);
        Assert.Equal(2, Items(await owner.GetAsync(MaintenancePath(garage))).Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemindersUseTheFirstLimitReachedTheProximityWindowAndTheLastReadingWithoutEstimating()
    {
        using var owner = await ApiActor.CreateAsync("maintenance-reminders");
        var garage = await CreateGarageAsync(owner, "Família Lembretes");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var quiet = (await CreateVehicleAsync(owner, garage, "Sem leitura")).Id;
        var maintained = (await CreateVehicleAsync(owner, garage, "Só oficina")).Id;
        var today = TodayInSaoPaulo();

        // Leitura defasada: a última é de 200 dias atrás, e é ela que vale (sem estimar a quilometragem de hoje).
        await CreateFuelAsync(owner, garage, car, today.AddDays(-260), 9_000);
        await CreateFuelAsync(owner, garage, car, today.AddDays(-200), 9_600);
        await CreatedAsync(owner, MaintenancePath(garage), Maintenance(maintained, "corrective", "Revisão", Iso(today.AddDays(-5)), 50_000), "maintenance", MaintenanceAttributes);

        var plans = new Dictionary<string, Guid>
        {
            ["data em 30 dias"] = await CreatePlanAsync(owner, garage, Plan(car, "data em 30 dias", Iso(today.AddDays(30)), null)),
            ["data em 31 dias"] = await CreatePlanAsync(owner, garage, Plan(car, "data em 31 dias", Iso(today.AddDays(31)), null)),
            ["data hoje"] = await CreatePlanAsync(owner, garage, Plan(car, "data hoje", Iso(today), null)),
            ["data vencida"] = await CreatePlanAsync(owner, garage, Plan(car, "data vencida", Iso(today.AddDays(-1)), null)),
            ["km a 500"] = await CreatePlanAsync(owner, garage, Plan(car, "km a 500", null, 10_100)),
            ["km a 501"] = await CreatePlanAsync(owner, garage, Plan(car, "km a 501", null, 10_101)),
            ["km atingido"] = await CreatePlanAsync(owner, garage, Plan(car, "km atingido", null, 9_600)),
            ["km sem leitura"] = await CreatePlanAsync(owner, garage, Plan(quiet, "km sem leitura", null, 1_000)),
            ["primeiro limite"] = await CreatePlanAsync(owner, garage, Plan(car, "primeiro limite", Iso(today.AddDays(90)), 9_500)),
            ["leitura da oficina"] = await CreatePlanAsync(owner, garage, Plan(maintained, "leitura da oficina", null, 50_400)),
            ["pausado"] = await CreatePlanAsync(owner, garage, Plan(car, "pausado", Iso(today.AddDays(-10)), null, state: "paused")),
        };
        var insurance = await CreatedAsync(owner, CommitmentPath(garage), Commitment(car, "insurance", "Seguro anual", Iso(today.AddDays(10)), null), "commitment", CommitmentAttributes);

        var reminders = Items(await owner.GetAsync(RemindersPath(garage)));
        Assert.All(reminders, item => AssertResourceShape(item, "reminder", ReminderAttributes));
        var byTitle = reminders.ToDictionary(item => item.GetProperty("attributes").GetProperty("title").GetString()!, item => item.GetProperty("attributes"));
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["data em 30 dias"] = "upcoming",
                ["data hoje"] = "due",
                ["data vencida"] = "due",
                ["km a 500"] = "upcoming",
                ["km atingido"] = "due",
                ["km sem leitura"] = "unknown",
                ["primeiro limite"] = "due",
                ["leitura da oficina"] = "upcoming",
                ["Seguro anual"] = "upcoming",
            }.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            byTitle.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.GetProperty("state").GetString()!)).OrderBy(pair => pair.Key, StringComparer.Ordinal));

        var stale = byTitle["km a 500"];
        Assert.Equal((Iso(today.AddDays(-200)), 9_600, 10_100), (stale.GetProperty("lastReadingOn").GetString(), stale.GetProperty("lastReadingKm").GetInt32(), stale.GetProperty("dueKm").GetInt32()));
        Assert.Equal((plans["km a 500"], "plan", car), (Guid.Parse(reminders.Single(item => item.GetProperty("attributes").GetProperty("title").GetString() == "km a 500").GetProperty("id").GetString()!), stale.GetProperty("referenceKind").GetString(), stale.GetProperty("vehicleId").GetGuid()));
        foreach (var field in new[] { "lastReadingOn", "lastReadingKm" })
        {
            Assert.Equal(JsonValueKind.Null, byTitle["km sem leitura"].GetProperty(field).ValueKind);
        }

        Assert.Equal((Iso(today.AddDays(-5)), 50_000), (byTitle["leitura da oficina"].GetProperty("lastReadingOn").GetString(), byTitle["leitura da oficina"].GetProperty("lastReadingKm").GetInt32()));
        Assert.Equal(("commitment", insurance.Id), (byTitle["Seguro anual"].GetProperty("referenceKind").GetString(), byTitle["Seguro anual"].GetProperty("referenceId").GetGuid()));

        // Vencidos primeiro, depois próximos, desconhecidos e concluídos.
        var order = reminders.Select(item => item.GetProperty("attributes").GetProperty("state").GetString()).ToArray();
        Assert.Equal(order.OrderBy(state => Array.IndexOf(["due", "upcoming", "unknown", "completed"], state)), order);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CompletingACommitmentStartsTheNextCycleFromTheCompletionOnceAndClampsTheMonthEnd()
    {
        using var owner = await ApiActor.CreateAsync("commitment-complete");
        using var reader = await ApiActor.CreateAsync("commitment-complete-reader");
        var garage = await CreateGarageAsync(owner, "Família Compromissos");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;

        var licensing = await CreatedAsync(owner, CommitmentPath(garage), Commitment(car, "licensing", "Licenciamento", "2026-01-31", null, intervalMonths: 1), "commitment", CommitmentAttributes);
        var completion = $"{CommitmentPath(garage)}/{licensing.Id}/completion";
        var key = Guid.NewGuid();
        AssertProblem(await owner.PostAsync(completion, Completion("2026-01-31", 12_000), key), HttpStatusCode.BadRequest);
        AssertProblem(await reader.PostAsync(completion, Completion("2026-01-31", 12_000), Guid.NewGuid(), licensing.Version), HttpStatusCode.Forbidden);
        AssertProblem(await owner.PostAsync(completion, Completion("2026-01-31", 12_000), key, licensing.Version + 1), HttpStatusCode.Conflict);

        var completed = await owner.PostAsync(completion, Completion("2026-01-31", 12_000), key, licensing.Version);
        AssertResource(completed, HttpStatusCode.OK, "commitment", CommitmentAttributes);
        Assert.Equal(("completed", "2026-01-31", 12_000), (completed.Attribute("state"), completed.Attribute("completedOn"), completed.Json.GetProperty("attributes").GetProperty("completedKm").GetInt32()));

        // Repetir a mesma conclusão devolve o mesmo resultado sem novo ciclo; conteúdo diferente com a chave é 409.
        var replay = await owner.PostAsync(completion, Completion("2026-01-31", 12_000), key, licensing.Version);
        Assert.True(JsonElement.DeepEquals(completed.Json, replay.Json));
        AssertProblem(await owner.PostAsync(completion, Completion("2026-02-01", 12_000), key, licensing.Version), HttpStatusCode.Conflict);
        AssertProblem(await owner.PostAsync(completion, Completion("2026-02-01", 12_000), Guid.NewGuid(), completed.Version), HttpStatusCode.Conflict);

        var all = Items(await owner.GetAsync(CommitmentPath(garage)));
        Assert.Equal(2, all.Length);
        var next = all.Single(item => item.GetProperty("id").GetGuid() != licensing.Id).GetProperty("attributes");
        Assert.Equal(("active", "2026-02-28", "Licenciamento", "licensing", 1), (next.GetProperty("state").GetString(), next.GetProperty("dueOn").GetString(), next.GetProperty("title").GetString(), next.GetProperty("kind").GetString(), next.GetProperty("intervalMonths").GetInt32()));

        // A recorrência parte da conclusão registrada, não do vencimento original; por km, do odômetro da conclusão.
        var inspection = await CreatedAsync(owner, CommitmentPath(garage), Commitment(car, "inspection", "Vistoria", "2026-03-10", 20_000, intervalMonths: 12, intervalKm: 10_000), "commitment", CommitmentAttributes);
        var late = await owner.PostAsync($"{CommitmentPath(garage)}/{inspection.Id}/completion", Completion("2026-03-25", 20_350), Guid.NewGuid(), inspection.Version);
        Assert.Equal(HttpStatusCode.OK, late.Status);
        var nextInspection = Items(await owner.GetAsync(CommitmentPath(garage)))
            .Select(item => item.GetProperty("attributes"))
            .Single(item => item.GetProperty("title").GetString() == "Vistoria" && item.GetProperty("state").GetString() == "active");
        Assert.Equal(("2027-03-25", 30_350), (nextInspection.GetProperty("dueOn").GetString(), nextInspection.GetProperty("dueKm").GetInt32()));

        // Sem recorrência: conclui sem próximo ciclo. Cancelado não pode ser concluído.
        var once = await CreatedAsync(owner, CommitmentPath(garage), Commitment(car, "other", "Troca de placa", "2026-04-01", null), "commitment", CommitmentAttributes);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"{CommitmentPath(garage)}/{once.Id}/completion", Completion("2026-04-02", 20_500), Guid.NewGuid(), once.Version)).Status);
        var cancelled = await CreatedAsync(owner, CommitmentPath(garage), Commitment(car, "other", "Cancelado", "2026-05-01", null), "commitment", CommitmentAttributes);
        var cancel = await owner.PutAsync($"{CommitmentPath(garage)}/{cancelled.Id}", Commitment(car, "other", "Cancelado", "2026-05-01", null, state: "cancelled"), cancelled.Version);
        AssertResource(cancel, HttpStatusCode.OK, "commitment", CommitmentAttributes);
        AssertProblem(await owner.PostAsync($"{CommitmentPath(garage)}/{cancelled.Id}/completion", Completion("2026-05-01", 20_600), Guid.NewGuid(), cancel.Version), HttpStatusCode.Conflict);
        Assert.Equal(6, Items(await owner.GetAsync(CommitmentPath(garage))).Length);

        // Concluídos aparecem como lembretes concluídos; cancelados não aparecem.
        var reminders = Items(await owner.GetAsync(RemindersPath(garage))).Select(item => item.GetProperty("attributes")).ToArray();
        Assert.Contains(reminders, item => item.GetProperty("referenceId").GetGuid() == licensing.Id && item.GetProperty("state").GetString() == "completed");
        Assert.DoesNotContain(reminders, item => item.GetProperty("referenceId").GetGuid() == cancelled.Id);

        foreach (var invalid in new object[]
        {
            Commitment(car, "insurance", "Sem limite", null, null),
            Commitment(car, "parking", "Tipo", "2026-06-01", null),
            Commitment(car, "insurance", new string('t', 201), "2026-06-01", null),
            Commitment(car, "insurance", "Meses sem data", null, 1_000, intervalMonths: 6),
            Commitment(car, "insurance", "Km sem km", "2026-06-01", null, intervalKm: 1_000),
            Commitment(car, "insurance", "Meses fora", "2026-06-01", null, intervalMonths: 121),
            Commitment(car, "insurance", "Estado", "2026-06-01", null, state: "paused"),
        })
        {
            AssertProblem(await owner.PostAsync(CommitmentPath(garage), invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MaintenanceAgainstAPlanAdvancesTheCycleFromTheCompletionOnlyOnce()
    {
        using var owner = await ApiActor.CreateAsync("maintenance-plan");
        var garage = await CreateGarageAsync(owner, "Família Plano");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var other = (await CreateVehicleAsync(owner, garage, "Moto")).Id;
        var oil = await CreatePlanAsync(owner, garage, Plan(car, "Troca de óleo", "2026-03-01", 15_000, intervalMonths: 6, intervalKm: 10_000));

        var key = Guid.NewGuid();
        var input = Maintenance(car, "preventive", "Troca de óleo", "2026-08-31", 14_800, 30_000, oil);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => owner.PostAsync(MaintenancePath(garage), input, key)));
        Assert.All(concurrent, response => AssertResource(response, HttpStatusCode.Created, "maintenance", MaintenanceAttributes));
        Assert.Single(concurrent.Select(response => response.Id).Distinct());
        Assert.Single(Items(await owner.GetAsync(MaintenancePath(garage))));
        Assert.Equal(30_000L, Total(await owner.GetAsync(SummaryPath(garage))));

        // O próximo ciclo parte da conclusão: 31/08 + 6 meses = 28/02 (fim do mês) e 14.800 + 10.000 km.
        var plan = PlanAttributesOf(await owner.GetAsync(PlansPath(garage)), oil);
        Assert.Equal(("2027-02-28", 24_800, "active"), (plan.GetProperty("dueOn").GetString(), plan.GetProperty("dueKm").GetInt32(), plan.GetProperty("state").GetString()));
        var replay = await owner.PostAsync(MaintenancePath(garage), input, key);
        Assert.Equal(concurrent[0].Id, replay.Id);
        Assert.Equal("2027-02-28", PlanAttributesOf(await owner.GetAsync(PlansPath(garage)), oil).GetProperty("dueOn").GetString());

        // Corrigir a conclusão mais recente do plano recalcula o vencimento; trocar o plano é recusado.
        var path = $"{MaintenancePath(garage)}/{concurrent[0].Id}";
        var corrected = await owner.PutAsync(path, Maintenance(car, "preventive", "Troca de óleo", "2026-09-10", 15_100, 30_000, oil), concurrent[0].Version);
        AssertResource(corrected, HttpStatusCode.OK, "maintenance", MaintenanceAttributes);
        plan = PlanAttributesOf(await owner.GetAsync(PlansPath(garage)), oil);
        Assert.Equal(("2027-03-10", 25_100), (plan.GetProperty("dueOn").GetString(), plan.GetProperty("dueKm").GetInt32()));
        var otherPlan = await CreatePlanAsync(owner, garage, Plan(car, "Filtro de ar", "2026-12-01", null));
        AssertProblem(await owner.PutAsync(path, Maintenance(car, "preventive", "Troca de óleo", "2026-09-10", 15_100, 30_000, otherPlan), corrected.Version), HttpStatusCode.UnprocessableEntity);

        // Plano sem recorrência fica concluído; plano de outro veículo ou inexistente é recusado sem recibo.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync(MaintenancePath(garage), Maintenance(car, "preventive", "Filtro de ar", "2026-11-20", 16_000, null, otherPlan), Guid.NewGuid())).Status);
        Assert.Equal("completed", PlanAttributesOf(await owner.GetAsync(PlansPath(garage)), otherPlan).GetProperty("state").GetString());
        foreach (var target in new[] { await CreatePlanAsync(owner, garage, Plan(other, "Da moto", "2026-12-01", null)), Guid.NewGuid(), otherPlan })
        {
            AssertProblem(await owner.PostAsync(MaintenancePath(garage), Maintenance(car, "preventive", "Recusada", "2026-11-21", 16_100, 100, target), Guid.NewGuid()), HttpStatusCode.UnprocessableEntity);
        }

        Assert.Equal(2, Items(await owner.GetAsync(MaintenancePath(garage))).Length);

        foreach (var invalid in new object[]
        {
            Plan(car, "Sem limite", null, null),
            Plan(car, new string('t', 201), "2026-12-01", null),
            Plan(car, "Meses sem data", null, 1_000, intervalMonths: 6),
            Plan(car, "Km sem km", "2026-12-01", null, intervalKm: 5_000),
            Plan(car, "Km zero", null, 1_000, intervalKm: 0),
            Plan(car, "Estado", "2026-12-01", null, state: "cancelled"),
        })
        {
            AssertProblem(await owner.PostAsync(PlansPath(garage), invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        // Plano editável com versão: pausar.
        var plans = Items(await owner.GetAsync(PlansPath(garage)));
        var oilResource = plans.Single(item => item.GetProperty("id").GetGuid() == oil);
        var paused = await owner.PutAsync($"{PlansPath(garage)}/{oil}", Plan(car, "Troca de óleo", "2027-03-10", 25_100, intervalMonths: 6, intervalKm: 10_000, state: "paused"), oilResource.GetProperty("version").GetInt32());
        AssertResource(paused, HttpStatusCode.OK, "plan", PlanAttributes);
        AssertProblem(await owner.PutAsync($"{PlansPath(garage)}/{oil}", Plan(car, "Troca", "2027-03-10", null, state: "active"), oilResource.GetProperty("version").GetInt32()), HttpStatusCode.Conflict);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARevokedMemberCannotRecoverACompletionAndReadersAndOtherGaragesCannotWrite()
    {
        using var alice = await ApiActor.CreateAsync("maintenance-isolation-alice");
        using var bruno = await ApiActor.CreateAsync("maintenance-isolation-bruno");
        var aliceGarage = await CreateGarageAsync(alice, "Família Alice");
        var sharedGarage = await CreateGarageAsync(alice, "Família compartilhada");
        await AddMemberAsync(alice, sharedGarage, bruno, "reader");
        var aliceCar = (await CreateVehicleAsync(alice, aliceGarage, "Carro da Alice")).Id;
        var sharedCar = (await CreateVehicleAsync(alice, sharedGarage, "Carro compartilhado")).Id;
        var maintenance = await CreatedAsync(alice, MaintenancePath(aliceGarage), Maintenance(aliceCar, "preventive", "Revisão da Alice", "2026-06-01", 7_777, 77_777), "maintenance", MaintenanceAttributes);
        var plan = await CreatePlanAsync(alice, aliceGarage, Plan(aliceCar, "Plano da Alice", "2026-12-01", null));
        var commitment = await CreatedAsync(alice, CommitmentPath(aliceGarage), Commitment(aliceCar, "insurance", "Seguro da Alice", "2026-12-01", null), "commitment", CommitmentAttributes);

        var probes = new[]
        {
            await bruno.GetAsync(MaintenancePath(aliceGarage)),
            await bruno.GetAsync(PlansPath(aliceGarage)),
            await bruno.GetAsync(CommitmentPath(aliceGarage)),
            await bruno.GetAsync(RemindersPath(aliceGarage)),
            await bruno.PutAsync($"{MaintenancePath(aliceGarage)}/{maintenance.Id}", Maintenance(aliceCar, "preventive", "Sequestro", "2026-06-01", 1, 1), maintenance.Version),
            await bruno.PutAsync($"{PlansPath(aliceGarage)}/{plan}", Plan(aliceCar, "Sequestro", "2026-12-01", null), 1),
            await bruno.PostAsync($"{CommitmentPath(aliceGarage)}/{commitment.Id}/completion", Completion("2026-12-01", 1), Guid.NewGuid(), commitment.Version),
            await bruno.PostAsync(MaintenancePath(aliceGarage), Maintenance(aliceCar, "preventive", "Intrusa", "2026-06-02", 1), Guid.NewGuid()),
        };
        foreach (var probe in probes)
        {
            AssertProblem(probe, HttpStatusCode.NotFound);
            Assert.DoesNotContain("Alice", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("77777", probe.Body, StringComparison.Ordinal);
        }

        // Leitor consulta tudo e não escreve.
        var sharedCommitment = await CreatedAsync(alice, CommitmentPath(sharedGarage), Commitment(sharedCar, "insurance", "Seguro compartilhado", Iso(TodayInSaoPaulo().AddDays(5)), null), "commitment", CommitmentAttributes);
        Assert.Single(Items(await bruno.GetAsync(CommitmentPath(sharedGarage))));
        Assert.Single(Items(await bruno.GetAsync(RemindersPath(sharedGarage))));
        Assert.Empty(Items(await bruno.GetAsync(MaintenancePath(sharedGarage))));
        Assert.Empty(Items(await bruno.GetAsync(PlansPath(sharedGarage))));
        AssertProblem(await bruno.PostAsync(MaintenancePath(sharedGarage), Maintenance(sharedCar, "preventive", "Leitor", "2026-06-01", 1), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PostAsync(PlansPath(sharedGarage), Plan(sharedCar, "Leitor", "2026-12-01", null), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PostAsync(CommitmentPath(sharedGarage), Commitment(sharedCar, "insurance", "Leitor", "2026-12-01", null), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PostAsync($"{CommitmentPath(sharedGarage)}/{sharedCommitment.Id}/completion", Completion("2026-12-01", 1), Guid.NewGuid(), sharedCommitment.Version), HttpStatusCode.Forbidden);

        // Conclusão repetida depois da revogação não devolve o resultado anterior.
        using var editor = await ApiActor.CreateAsync("maintenance-isolation-editor");
        await AddMemberAsync(alice, sharedGarage, editor, "editor");
        var key = Guid.NewGuid();
        var completed = await editor.PostAsync($"{CommitmentPath(sharedGarage)}/{sharedCommitment.Id}/completion", Completion("2026-12-05", 2_000), key, sharedCommitment.Version);
        Assert.Equal(HttpStatusCode.OK, completed.Status);
        await RevokeMemberAsync(alice, sharedGarage, editor.UserId);
        var revoked = await editor.PostAsync($"{CommitmentPath(sharedGarage)}/{sharedCommitment.Id}/completion", Completion("2026-12-05", 2_000), key, sharedCommitment.Version);
        AssertProblem(revoked, HttpStatusCode.NotFound);
        Assert.DoesNotContain("Seguro compartilhado", revoked.Body, StringComparison.Ordinal);
        Assert.Equal("Revisão da Alice", (await alice.GetAsync(MaintenancePath(aliceGarage))).Json.GetProperty("items")[0].GetProperty("attributes").GetProperty("description").GetString());
    }

    private static object Maintenance(Guid vehicleId, string kind, string description, string completedOn, int odometerKm, long? amountMinor = null, Guid? planId = null) =>
        amountMinor is null
            ? new { vehicleId, kind, description, completedOn, odometerKm, planId }
            : new { vehicleId, kind, description, completedOn, odometerKm, amountMinor, planId };

    private static object Plan(Guid vehicleId, string title, string? dueOn, int? dueKm, int? intervalMonths = null, int? intervalKm = null, string state = "active") =>
        new { vehicleId, title, dueOn, dueKm, intervalMonths, intervalKm, state };

    private static object Commitment(Guid vehicleId, string kind, string title, string? dueOn, int? dueKm, int? intervalMonths = null, int? intervalKm = null, string state = "active") =>
        new { vehicleId, title, kind, dueOn, dueKm, intervalMonths, intervalKm, state };

    private static object Completion(string completedOn, int odometerKm) => new { completedOn, odometerKm };

    private static string MaintenancePath(Guid garage) => $"api/v1/garages/{garage}/maintenance";

    private static string PlansPath(Guid garage) => $"api/v1/garages/{garage}/plans";

    private static string CommitmentPath(Guid garage) => $"api/v1/garages/{garage}/commitments";

    private static string RemindersPath(Guid garage) => $"api/v1/garages/{garage}/reminders";

    private static string SummaryPath(Guid garage) => $"api/v1/garages/{garage}/summary";

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly TodayInSaoPaulo() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo")).DateTime);

    private static long Total(ApiResponse summary) => summary.Json.GetProperty("totalMinor").GetInt64();

    private static JsonElement PlanAttributesOf(ApiResponse plans, Guid id) =>
        Items(plans).Single(item => item.GetProperty("id").GetGuid() == id).GetProperty("attributes");

    private static async Task<ApiResponse> CreatedAsync(ApiActor actor, string path, object input, string kind, string[] attributes)
    {
        var response = await actor.PostAsync(path, input, Guid.NewGuid());
        AssertResource(response, HttpStatusCode.Created, kind, attributes);
        return response;
    }

    private static async Task<Guid> CreatePlanAsync(ApiActor actor, Guid garage, object input) =>
        (await CreatedAsync(actor, PlansPath(garage), input, "plan", PlanAttributes)).Id;

    private static async Task CreateFuelAsync(ApiActor actor, Guid garage, Guid vehicleId, DateOnly occurredOn, int odometerKm)
    {
        var response = await actor.PostAsync(
            $"api/v1/garages/{garage}/fuel-records",
            new { vehicleId, occurredOn = Iso(occurredOn), odometerKm, volumeMl = 30_000, amountMinor = 18_000, fuel = "gasoline", fullTank = true, station = (string?)null, historicalReason = (string?)null },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
    }
}
