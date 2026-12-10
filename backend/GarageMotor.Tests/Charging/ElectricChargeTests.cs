using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Charging;

/// <summary>
/// US8 (FR-013, FR-032, SC-002, SC-004, SC-010) pela borda HTTPS real com PostgreSQL real.
/// Escritos antes de T042/T043: devem falhar enquanto recargas e tarifas não existirem.
/// Decisões de comportamento fixadas aqui para a implementação:
/// <list type="bullet">
/// <item>Tarifa doméstica: histórico imutável por garagem, uma por `effectiveFrom` (repetir a data com outra chave dá
/// 409), listado da vigência mais recente para a mais antiga; owner/editor criam, reader 403; criação idempotente.</item>
/// <item>Recarga doméstica não envia valor (400 se enviar): custo = Wh × centavos/kWh ÷ 1000, arredondado uma vez para
/// longe do zero, com a tarifa de maior `effectiveFrom` ≤ data; sem tarifa vigente, ou custo abaixo de 1 centavo, 422.
/// A tarifa usada fica no snapshot `tariffRateMinorPerKwh`. Nova tarifa nunca reprecifica sessões gravadas; corrigir a
/// sessão mantendo a data reaproveita o snapshot, e mudar a data resolve a tarifa da nova data.</item>
/// <item>Recarga pública exige `amountMinor` ≥ 1 (R$ 0,01 sem cobrança, nunca zero) e tem snapshot null.</item>
/// <item>Energia em Wh inteiros de 1 a 1.000.000; veículo ativo, da garagem e elétrico, senão 422 sem recibo.</item>
/// <item>Cada sessão cria uma única despesa `fuel`/`origin=electric_charge`, com descrição "Recarga em casa",
/// "Recarga pública" ou "Recarga pública em {ponto}"; correção e anulação a acompanham; não é editável por despesas.</item>
/// <item>Eficiência: marcos consecutivos com `fullAtEnd` do mesmo veículo; energia das sessões depois do marco anterior
/// até o que fecha, distância positiva e odômetro não decrescente. `efficiencyKmPerKwh` (novo campo do Summary) com
/// duas casas; `costPerKm`, `distanceKm`, `coveredExpenseMinor` e a cobertura somam intervalos válidos de
/// abastecimento e de recarga; `consumptionKmPerLiter` continua só de combustível líquido.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class ElectricChargeTests
{
    private static readonly string[] ChargeAttributes =
        ["amountMinor", "energyWh", "expenseDate", "expenseId", "fullAtEnd", "occurredOn", "odometerKm", "source", "state", "station", "tariffRateMinorPerKwh", "vehicleId"];

    private static readonly string[] TariffAttributes = ["effectiveFrom", "rateMinorPerKwh"];

    private static readonly string[] ExpenseAttributes =
        ["amountMinor", "category", "currency", "description", "origin", "originId", "spentOn", "state", "vehicleId"];

    private static readonly string[] SummaryFields =
        ["byCategory", "consumptionKmPerLiter", "costPerKm", "coverage", "coveredExpenseMinor", "coveredFrom", "coveredTo", "distanceKm", "efficiencyKmPerKwh", "totalMinor"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TariffHistoryIsImmutablePerEffectiveDateWritableByOwnerAndEditorOnly()
    {
        using var owner = await ApiActor.CreateAsync("tariff-owner");
        using var editor = await ApiActor.CreateAsync("tariff-editor");
        using var reader = await ApiActor.CreateAsync("tariff-reader");
        using var stranger = await ApiActor.CreateAsync("tariff-stranger");
        var garage = await CreateGarageAsync(owner, "Família Tarifa");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var path = TariffPath(garage);

        AssertProblem(await reader.PostAsync(path, Tariff("2026-01-01", 89), Guid.NewGuid()), HttpStatusCode.Forbidden);
        var key = Guid.NewGuid();
        var first = await owner.PostAsync(path, Tariff("2026-01-01", 89), key);
        AssertResource(first, HttpStatusCode.Created, "electricity-tariff", TariffAttributes);
        Assert.Equal(("2026-01-01", 89L), (first.Attribute("effectiveFrom"), first.Json.GetProperty("attributes").GetProperty("rateMinorPerKwh").GetInt64()));
        var replay = await owner.PostAsync(path, Tariff("2026-01-01", 89), key);
        Assert.True(JsonElement.DeepEquals(first.Json, replay.Json));
        AssertProblem(await owner.PostAsync(path, Tariff("2026-01-01", 95), key), HttpStatusCode.Conflict);

        // Uma vigência por data: outra chave na mesma data é conflito e não sobrescreve.
        AssertProblem(await editor.PostAsync(path, Tariff("2026-01-01", 120), Guid.NewGuid()), HttpStatusCode.Conflict);
        var second = await editor.PostAsync(path, Tariff("2026-04-01", 102), Guid.NewGuid());
        AssertResource(second, HttpStatusCode.Created, "electricity-tariff", TariffAttributes);
        AssertResource(await owner.PostAsync(path, Tariff("2025-07-01", 75), Guid.NewGuid()), HttpStatusCode.Created, "electricity-tariff", TariffAttributes);

        var history = Items(await reader.GetAsync(path));
        Assert.All(history, item => AssertResourceShape(item, "electricity-tariff", TariffAttributes));
        Assert.Equal(
            ["2026-04-01:102", "2026-01-01:89", "2025-07-01:75"],
            history.Select(item => $"{item.GetProperty("attributes").GetProperty("effectiveFrom").GetString()}:{item.GetProperty("attributes").GetProperty("rateMinorPerKwh").GetInt64()}"));

        foreach (var invalid in new object[]
        {
            Tariff("2026-05-01", 0),
            Tariff("2026-05-01", 1_000_000_000_000),
            Tariff("2026-02-30", 10),
            Tariff("01/05/2026", 10),
            new { effectiveFrom = "2026-05-01", rateMinorPerKwh = 8.9 },
            new { effectiveFrom = "2026-05-01", rateMinorPerKwh = "89" },
            new { effectiveFrom = "2026-05-01" },
            new { effectiveFrom = "2026-05-01", rateMinorPerKwh = 89, currency = "BRL" },
        })
        {
            AssertProblem(await owner.PostAsync(path, invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        AssertProblem(await owner.PostAsync(path, Tariff("2026-05-01", 89)), HttpStatusCode.BadRequest);
        AssertProblem(await stranger.GetAsync(path), HttpStatusCode.NotFound);
        AssertProblem(await stranger.PostAsync(path, Tariff("2026-06-01", 1), Guid.NewGuid()), HttpStatusCode.NotFound);
        Assert.Equal(3, Items(await owner.GetAsync(path)).Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HomeChargeUsesTheTariffInEffectOnItsDateKeepsTheSnapshotAndIsNeverRepriced()
    {
        using var owner = await ApiActor.CreateAsync("charge-home");
        var garage = await CreateGarageAsync(owner, "Família Recarga");
        var ev = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;

        // Sem tarifa vigente na data: 422 sem recibo; a mesma chave funciona depois de cadastrar a tarifa.
        var key = Guid.NewGuid();
        AssertProblem(await owner.PostAsync(ChargePath(garage), Home(ev, "2026-03-10", 45_500, 20_000, true), key), HttpStatusCode.UnprocessableEntity);
        Assert.Empty(Items(await owner.GetAsync(ChargePath(garage))));
        await CreateTariffAsync(owner, garage, "2026-01-01", 89);
        await CreateTariffAsync(owner, garage, "2026-04-01", 102);

        // 45,5 kWh × R$ 0,89 = R$ 40,495 → R$ 40,50 (uma vez, para longe do zero).
        var created = await owner.PostAsync(ChargePath(garage), Home(ev, "2026-03-10", 45_500, 20_000, true), key);
        AssertResource(created, HttpStatusCode.Created, "electric-charge", ChargeAttributes);
        var attributes = created.Json.GetProperty("attributes");
        Assert.Equal(
            (45_500, 20_000, true, "home", 4_050L, 89L, "active", "2026-03-10"),
            (attributes.GetProperty("energyWh").GetInt32(), attributes.GetProperty("odometerKm").GetInt32(), attributes.GetProperty("fullAtEnd").GetBoolean(),
                attributes.GetProperty("source").GetString(), attributes.GetProperty("amountMinor").GetInt64(), attributes.GetProperty("tariffRateMinorPerKwh").GetInt64(),
                attributes.GetProperty("state").GetString(), attributes.GetProperty("expenseDate").GetString()));
        Assert.Equal(JsonValueKind.Null, attributes.GetProperty("station").ValueKind);

        // A tarifa da data seguinte à nova vigência é a nova: 12,345 kWh × R$ 1,02 = R$ 12,5919 → R$ 12,59.
        var april = await CreateChargeAsync(owner, garage, Home(ev, "2026-04-01", 12_345, 20_300, false));
        Assert.Equal((1_259L, 102L), (Amount(april), Rate(april)));

        // Uma vigência nova, anterior às sessões, não reprecifica nada já gravado.
        await CreateTariffAsync(owner, garage, "2026-02-01", 150);
        var history = Items(await owner.GetAsync(ChargePath(garage)));
        Assert.Equal([1_259L, 4_050L], history.Select(item => item.GetProperty("attributes").GetProperty("amountMinor").GetInt64()));
        Assert.Equal(4_050L, (await owner.GetAsync($"api/v1/garages/{garage}/expenses/{attributes.GetProperty("expenseId").GetGuid()}")).Json.GetProperty("attributes").GetProperty("amountMinor").GetInt64());

        // Corrigir mantendo a data reaproveita o snapshot (R$ 0,89): 50 kWh → R$ 44,50; mudar a data resolve a nova tarifa.
        var path = $"{ChargePath(garage)}/{created.Id}";
        var sameDate = await owner.PutAsync(path, Home(ev, "2026-03-10", 50_000, 20_000, true), created.Version);
        AssertResource(sameDate, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        Assert.Equal((4_450L, 89L), (Amount(sameDate), Rate(sameDate)));
        var otherDate = await owner.PutAsync(path, Home(ev, "2026-02-15", 50_000, 20_000, true), sameDate.Version);
        AssertResource(otherDate, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        Assert.Equal((7_500L, 150L, "2026-02-15"), (Amount(otherDate), Rate(otherDate), otherDate.Attribute("expenseDate")));
        var expense = await owner.GetAsync($"api/v1/garages/{garage}/expenses/{attributes.GetProperty("expenseId").GetGuid()}");
        Assert.Equal(("7500", "2026-02-15"), (expense.Attribute("amountMinor"), expense.Attribute("spentOn")));

        // Recarga doméstica não informa valor; custo abaixo de 1 centavo é recusado.
        var withAmount = new { vehicleId = ev, occurredOn = "2026-03-11", energyWh = 1_000, odometerKm = 20_400, fullAtEnd = false, source = "home", station = (string?)null, amountMinor = 1 };
        AssertProblem(await owner.PostAsync(ChargePath(garage), withAmount, Guid.NewGuid()), HttpStatusCode.BadRequest);
        await CreateTariffAsync(owner, garage, "2026-06-01", 1);
        AssertProblem(await owner.PostAsync(ChargePath(garage), Home(ev, "2026-06-02", 400, 21_000, false), Guid.NewGuid()), HttpStatusCode.UnprocessableEntity);
        Assert.Equal(2, Items(await owner.GetAsync(ChargePath(garage))).Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublicChargeRecordsTheInformedTotalWithOneCentMinimumAndRejectsInvalidInput()
    {
        using var owner = await ApiActor.CreateAsync("charge-public");
        using var stranger = await ApiActor.CreateAsync("charge-public-other");
        var garage = await CreateGarageAsync(owner, "Família Pública");
        var otherGarage = await CreateGarageAsync(stranger, "Outra família");
        var ev = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;

        var paid = await CreateChargeAsync(owner, garage, Public(ev, "2026-05-02", 30_000, 15_000, false, 6_990, "  Eletroposto Centro  "));
        Assert.Equal(("public", 6_990L, "Eletroposto Centro"), (paid.Attribute("source"), Amount(paid), paid.Attribute("station")));
        Assert.Equal(JsonValueKind.Null, paid.Json.GetProperty("attributes").GetProperty("tariffRateMinorPerKwh").ValueKind);
        var free = await CreateChargeAsync(owner, garage, Public(ev, "2026-05-03", 5_000, 15_100, false, 1));
        Assert.Equal(1L, Amount(free));

        var paidExpense = await owner.GetAsync($"api/v1/garages/{garage}/expenses/{paid.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()}");
        AssertResource(paidExpense, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal(
            ("fuel", "electric_charge", paid.Id.ToString("D"), "6990", "2026-05-02", "Recarga pública em Eletroposto Centro"),
            (paidExpense.Attribute("category"), paidExpense.Attribute("origin"), paidExpense.Attribute("originId"), paidExpense.Attribute("amountMinor"), paidExpense.Attribute("spentOn"), paidExpense.Attribute("description")));
        Assert.Equal("Recarga pública", (await owner.GetAsync($"api/v1/garages/{garage}/expenses/{free.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()}")).Attribute("description"));

        // A despesa derivada só muda pela recarga.
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/expenses/{paidExpense.Id}", new { vehicleId = ev, spentOn = "2026-05-02", category = "fuel", description = "Editada", amountMinor = 1 }, paidExpense.Version),
            HttpStatusCode.UnprocessableEntity);
        AssertProblem(await owner.DeleteAsync($"api/v1/garages/{garage}/expenses/{paidExpense.Id}", paidExpense.Version), HttpStatusCode.UnprocessableEntity);

        foreach (var invalid in new object[]
        {
            Public(ev, "2026-05-04", 1_000, 15_200, false, 0),
            Public(ev, "2026-05-04", 1_000, 15_200, false, 1_000_000_000_000),
            Public(ev, "2026-05-04", 0, 15_200, false, 100),
            Public(ev, "2026-05-04", 1_000_001, 15_200, false, 100),
            Public(ev, "2026-05-04", 1_000, -1, false, 100),
            Public(ev, "2026-05-04", 1_000, 10_000_000, false, 100),
            Public(ev, "2026-05-04", 1_000, 15_200, false, 100, new string('p', 201)),
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = 1_000, odometerKm = 15_200, fullAtEnd = false, source = "public" },
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = 1_000.5, odometerKm = 15_200, fullAtEnd = false, source = "public", amountMinor = 100 },
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = "1000", odometerKm = 15_200, fullAtEnd = false, source = "public", amountMinor = 100 },
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = 1_000, odometerKm = 15_200, fullAtEnd = "false", source = "public", amountMinor = 100 },
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = 1_000, odometerKm = 15_200, fullAtEnd = false, source = "workplace", amountMinor = 100 },
            new { vehicleId = ev, occurredOn = "2026-05-04", energyWh = 1_000, odometerKm = 15_200, fullAtEnd = false, source = "public", amountMinor = 100, batteryPercent = 80 },
            new { vehicleId = ev, occurredOn = "04/05/2026", energyWh = 1_000, odometerKm = 15_200, fullAtEnd = false, source = "public", amountMinor = 100 },
        })
        {
            AssertProblem(await owner.PostAsync(ChargePath(garage), invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        // Veículo a combustão, arquivado, de outra garagem ou inexistente: 422 sem recibo.
        var combustion = (await CreateVehicleAsync(owner, garage, "Flex")).Id;
        var archived = await CreateVehicleAsync(owner, garage, "Elétrico antigo", "electric");
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsync(
            $"api/v1/garages/{garage}/vehicles/{archived.Id}",
            new { label = "Elétrico antigo", kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "electric", plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "archived" },
            archived.Version)).Status);
        var foreign = (await CreateVehicleAsync(stranger, otherGarage, "Elétrico alheio secreto", "electric")).Id;
        var key = Guid.NewGuid();
        foreach (var vehicle in new[] { combustion, archived.Id, foreign, Guid.NewGuid() })
        {
            var refused = await owner.PostAsync(ChargePath(garage), Public(vehicle, "2026-05-04", 1_000, 15_200, false, 100), key);
            AssertProblem(refused, HttpStatusCode.UnprocessableEntity);
            Assert.DoesNotContain("secreto", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(2, Items(await owner.GetAsync(ChargePath(garage))).Length);
        AssertResource(await owner.PostAsync(ChargePath(garage), Public(ev, "2026-05-04", 1_000, 15_200, false, 100), key), HttpStatusCode.Created, "electric-charge", ChargeAttributes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EfficiencySumsPartialSessionsBetweenFullMarksAndCombinesWithFuelForCostPerKm()
    {
        using var owner = await ApiActor.CreateAsync("charge-efficiency");
        var garage = await CreateGarageAsync(owner, "Família Eficiência");
        var ev = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;
        var car = (await CreateVehicleAsync(owner, garage, "Carro", "gasoline")).Id;
        await CreateTariffAsync(owner, garage, "2026-01-01", 89);
        var evSummary = $"{SummaryPath(garage)}?vehicleId={ev}";

        await CreateChargeAsync(owner, garage, Home(ev, "2026-06-01", 40_000, 20_000, true));
        AssertSummary(await owner.GetAsync(evSummary), 3_560, "unavailable", null, null, null, null, null, null, null);

        // 400 km com 10 kWh (pública, R$ 25,00) + 30 kWh (casa, R$ 26,70) = 10,00 km/kWh; R$ 51,70 / 400 km = 0,12925 → 0,1293.
        var partial = await CreateChargeAsync(owner, garage, Public(ev, "2026-06-05", 10_000, 20_150, false, 2_500));
        AssertSummary(await owner.GetAsync(evSummary), 6_060, "unavailable", null, null, null, null, null, null, null);
        var closing = await CreateChargeAsync(owner, garage, Home(ev, "2026-06-10", 30_000, 20_400, true));
        AssertSummary(await owner.GetAsync(evSummary), 8_730, "complete", null, "10.00", "0.1293", "2026-06-01", "2026-06-10", 400, 5_170);

        // Sessão parcial depois do último marco: cobertura parcial, números do intervalo fechado.
        await CreateChargeAsync(owner, garage, Home(ev, "2026-06-12", 8_000, 20_480, false));
        AssertSummary(await owner.GetAsync(evSummary), 9_442, "partial", null, "10.00", "0.1293", "2026-06-01", "2026-06-10", 400, 5_170);

        // Combustível líquido no mesmo resumo: km/l só do carro, km/kWh só do elétrico, custo/km de ambos.
        await CreateFuelAsync(owner, garage, car, "2026-06-01", 50_000, 40_000, 24_000);
        await CreateFuelAsync(owner, garage, car, "2026-06-15", 50_550, 50_000, 30_000);
        AssertSummary(await owner.GetAsync($"{SummaryPath(garage)}?from=2026-06-01&to=2026-06-10&vehicleId={ev}"), 8_730, "complete", null, "10.00", "0.1293", "2026-06-01", "2026-06-10", 400, 5_170);
        // (51,70 + 300,00) / (400 + 550) km = 0,370210… → 0,3702; período inteiro tem a parcial elétrica aberta.
        AssertSummary(await owner.GetAsync(SummaryPath(garage)), 63_442, "partial", "11.00", "10.00", "0.3702", "2026-06-01", "2026-06-15", 950, 35_170);

        // Corrigir a parcial intermediária recalcula; anular o marco que fecha volta a indisponível.
        var partialPath = $"{ChargePath(garage)}/{partial.Id}";
        var corrected = await owner.PutAsync(partialPath, Public(ev, "2026-06-05", 20_000, 20_150, false, 5_000), partial.Version);
        AssertResource(corrected, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        AssertSummary(await owner.GetAsync($"{evSummary}&to=2026-06-10"), 11_230, "complete", null, "8.00", "0.1918", "2026-06-01", "2026-06-10", 400, 7_670);
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync($"{ChargePath(garage)}/{closing.Id}", closing.Version)).Status);
        AssertSummary(await owner.GetAsync($"{evSummary}&to=2026-06-10"), 8_560, "unavailable", null, null, null, null, null, null, null);

        // Distância zero e odômetro regressivo entre marcos cheios não viram eficiência.
        var still = (await CreateVehicleAsync(owner, garage, "Parado", "electric")).Id;
        await CreateChargeAsync(owner, garage, Home(still, "2026-07-01", 10_000, 5_000, true));
        await CreateChargeAsync(owner, garage, Home(still, "2026-07-02", 2_000, 5_000, true));
        await CreateChargeAsync(owner, garage, Home(still, "2026-07-03", 2_000, 4_900, true));
        AssertSummary(await owner.GetAsync($"{SummaryPath(garage)}?vehicleId={still}"), 1_246, "unavailable", null, null, null, null, null, null, null);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorrectionAndVoidUseVersionsAndKeepASingleLinkedExpense()
    {
        using var owner = await ApiActor.CreateAsync("charge-edit-owner");
        using var editor = await ApiActor.CreateAsync("charge-edit-editor");
        using var reader = await ApiActor.CreateAsync("charge-edit-reader");
        var garage = await CreateGarageAsync(owner, "Família Correção de Recarga");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var ev = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;
        await CreateTariffAsync(owner, garage, "2026-01-01", 100);
        var charge = await CreateChargeAsync(editor, garage, Home(ev, "2026-06-10", 20_000, 10_000, true));
        var expensePath = $"api/v1/garages/{garage}/expenses/{charge.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()}";
        var path = $"{ChargePath(garage)}/{charge.Id}";

        // Trocar para pública: o valor informado substitui o custo da tarifa e o snapshot fica null.
        var toPublic = Public(ev, "2026-06-10", 20_000, 10_000, true, 1_500, "Shopping");
        AssertProblem(await editor.PutAsync(path, toPublic, null), HttpStatusCode.BadRequest);
        AssertProblem(await reader.PutAsync(path, toPublic, charge.Version), HttpStatusCode.Forbidden);
        var corrected = await owner.PutAsync(path, toPublic, charge.Version);
        AssertResource(corrected, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        Assert.Equal((charge.Version + 1, 1_500L, "public"), (corrected.Version, Amount(corrected), corrected.Attribute("source")));
        Assert.Equal(JsonValueKind.Null, corrected.Json.GetProperty("attributes").GetProperty("tariffRateMinorPerKwh").ValueKind);
        var expense = await owner.GetAsync(expensePath);
        Assert.Equal(("1500", "Recarga pública em Shopping", "active"), (expense.Attribute("amountMinor"), expense.Attribute("description"), expense.Attribute("state")));
        AssertProblem(await editor.PutAsync(path, Public(ev, "2026-06-10", 1, 10_000, true, 1), charge.Version), HttpStatusCode.Conflict);
        Assert.Equal("1500", (await owner.GetAsync(expensePath)).Attribute("amountMinor"));

        AssertProblem(await editor.DeleteAsync(path), HttpStatusCode.BadRequest);
        AssertProblem(await reader.DeleteAsync(path, corrected.Version), HttpStatusCode.Forbidden);
        var voided = await editor.DeleteAsync(path, corrected.Version);
        AssertResource(voided, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        Assert.Equal(("voided", corrected.Version + 1), (voided.Attribute("state"), voided.Version));
        Assert.Equal("voided", (await owner.GetAsync(expensePath)).Attribute("state"));
        AssertProblem(await owner.PutAsync(path, toPublic, voided.Version), HttpStatusCode.Conflict);
        AssertProblem(await owner.DeleteAsync(path, voided.Version), HttpStatusCode.Conflict);
        var reread = await reader.GetAsync(path);
        AssertResource(reread, HttpStatusCode.OK, "electric-charge", ChargeAttributes);
        Assert.Equal("voided", reread.Attribute("state"));
        Assert.Equal(0L, (await owner.GetAsync(SummaryPath(garage))).Json.GetProperty("totalMinor").GetInt64());
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g AND origin::text = 'electric_charge' AND origin_id = @c",
            ("g", garage), ("c", charge.Id)));

        var target = charge.Id.ToString("D");
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'createElectricCharge'"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'updateElectricCharge' AND changed_fields @> ARRAY['amountMinor','source','station','tariffRateMinorPerKwh']::varchar[] AND cardinality(changed_fields) = 4"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'voidElectricCharge' AND changed_fields = ARRAY['state']::varchar[]"));
        Assert.Equal(0L, await AuditCountAsync(garage, target, "actor_id IN (@editor, @owner)", ("editor", editor.UserId.ToString("D")), ("owner", owner.UserId.ToString("D"))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatedChargeAndTariffDoNotDuplicateAndARevokedMemberCannotRecoverThem()
    {
        using var owner = await ApiActor.CreateAsync("charge-replay-owner");
        using var editor = await ApiActor.CreateAsync("charge-replay-editor");
        var garage = await CreateGarageAsync(owner, "Família Repetição de Recarga");
        await AddMemberAsync(owner, garage, editor, "editor");
        var ev = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;

        var tariffKey = Guid.NewGuid();
        var tariffs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => editor.PostAsync(TariffPath(garage), Tariff("2026-01-01", 89), tariffKey)));
        Assert.All(tariffs, response => AssertResource(response, HttpStatusCode.Created, "electricity-tariff", TariffAttributes));
        Assert.Single(tariffs.Select(response => response.Id).Distinct());
        Assert.Single(Items(await owner.GetAsync(TariffPath(garage))));

        var key = Guid.NewGuid();
        var input = Public(ev, "2026-08-15", 30_000, 1_000, true, 4_200, "Ponto sigiloso");
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => editor.PostAsync(ChargePath(garage), input, key)));
        Assert.All(concurrent, response => AssertResource(response, HttpStatusCode.Created, "electric-charge", ChargeAttributes));
        Assert.All(concurrent, response => Assert.True(JsonElement.DeepEquals(concurrent[0].Json, response.Json)));
        Assert.Single(Items(await owner.GetAsync(ChargePath(garage))));
        Assert.Equal(4_200L, (await owner.GetAsync(SummaryPath(garage))).Json.GetProperty("totalMinor").GetInt64());
        AssertProblem(await editor.PostAsync(ChargePath(garage), Public(ev, "2026-08-15", 30_000, 1_000, true, 4_201, "Ponto sigiloso"), key), HttpStatusCode.Conflict);
        AssertProblem(await editor.PostAsync(TariffPath(garage), Tariff("2026-09-01", 90), key), HttpStatusCode.Conflict);

        var created = concurrent[0];
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsync($"{ChargePath(garage)}/{created.Id}", Public(ev, "2026-08-15", 30_000, 1_000, true, 4_500), created.Version)).Status);
        var afterCorrection = await editor.PostAsync(ChargePath(garage), input, key);
        Assert.Equal((created.Id, created.Version), (afterCorrection.Id, afterCorrection.Version));
        Assert.Equal(4_500L, (await owner.GetAsync(SummaryPath(garage))).Json.GetProperty("totalMinor").GetInt64());

        await RevokeMemberAsync(owner, garage, editor.UserId);
        foreach (var revoked in new[] { await editor.PostAsync(ChargePath(garage), input, key), await editor.PostAsync(TariffPath(garage), Tariff("2026-01-01", 89), tariffKey) })
        {
            AssertProblem(revoked, HttpStatusCode.NotFound);
            Assert.DoesNotContain(created.Id.ToString("D"), revoked.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sigiloso", revoked.Body, StringComparison.Ordinal);
        }

        AssertProblem(await editor.GetAsync(ChargePath(garage)), HttpStatusCode.NotFound);
        Assert.Single(Items(await owner.GetAsync(ChargePath(garage))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChargesAndTariffsOfAnotherGarageAreNotFoundAndReadersOnlyRead()
    {
        using var alice = await ApiActor.CreateAsync("charge-isolation-alice");
        using var bruno = await ApiActor.CreateAsync("charge-isolation-bruno");
        var aliceGarage = await CreateGarageAsync(alice, "Família Alice");
        var brunoGarage = await CreateGarageAsync(bruno, "Família Bruno");
        var sharedGarage = await CreateGarageAsync(alice, "Família compartilhada");
        await AddMemberAsync(alice, sharedGarage, bruno, "reader");
        var aliceEv = (await CreateVehicleAsync(alice, aliceGarage, "Elétrico da Alice", "electric")).Id;
        var sharedEv = (await CreateVehicleAsync(alice, sharedGarage, "Elétrico compartilhado", "electric")).Id;
        var brunoEv = (await CreateVehicleAsync(bruno, brunoGarage, "Elétrico do Bruno", "electric")).Id;
        var aliceCharge = await CreateChargeAsync(alice, aliceGarage, Public(aliceEv, "2026-07-01", 7_777, 1_000, true, 7_777, "Ponto da Alice"));
        await CreateTariffAsync(alice, sharedGarage, "2026-01-01", 95);
        var sharedCharge = await CreateChargeAsync(alice, sharedGarage, Home(sharedEv, "2026-07-01", 10_000, 1_000, true));

        var probes = new[]
        {
            await bruno.GetAsync(ChargePath(aliceGarage)),
            await bruno.GetAsync($"{ChargePath(aliceGarage)}/{aliceCharge.Id}"),
            await bruno.GetAsync($"{ChargePath(brunoGarage)}/{aliceCharge.Id}"),
            await bruno.GetAsync(TariffPath(aliceGarage)),
            await bruno.PutAsync($"{ChargePath(brunoGarage)}/{aliceCharge.Id}", Public(brunoEv, "2026-07-01", 1, 1_000, true, 1), aliceCharge.Version),
            await bruno.DeleteAsync($"{ChargePath(brunoGarage)}/{aliceCharge.Id}", aliceCharge.Version),
            await bruno.PostAsync(ChargePath(aliceGarage), Public(aliceEv, "2026-07-02", 1, 1_100, false, 1), Guid.NewGuid()),
            await bruno.PostAsync(TariffPath(aliceGarage), Tariff("2026-02-01", 1), Guid.NewGuid()),
        };
        foreach (var probe in probes)
        {
            AssertProblem(probe, HttpStatusCode.NotFound);
            Assert.DoesNotContain("Alice", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("7777", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(aliceCharge.Id.ToString("D"), probe.Body, StringComparison.OrdinalIgnoreCase);
        }

        AssertProblem(await bruno.PostAsync(ChargePath(brunoGarage), Public(aliceEv, "2026-07-01", 1_000, 1_000, true, 1), Guid.NewGuid()), HttpStatusCode.UnprocessableEntity);

        // Leitor: consulta sessões, tarifas e resumo; não cria, corrige, anula nem altera tarifa.
        Assert.Equal([sharedCharge.Id], Items(await bruno.GetAsync(ChargePath(sharedGarage))).Select(item => item.GetProperty("id").GetGuid()));
        Assert.Single(Items(await bruno.GetAsync(TariffPath(sharedGarage))));
        Assert.Equal(950L, (await bruno.GetAsync(SummaryPath(sharedGarage))).Json.GetProperty("totalMinor").GetInt64());
        AssertProblem(await bruno.PostAsync(TariffPath(sharedGarage), Tariff("2026-03-01", 1), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PostAsync(ChargePath(sharedGarage), Home(sharedEv, "2026-07-02", 1_000, 1_100, false), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PutAsync($"{ChargePath(sharedGarage)}/{sharedCharge.Id}", Home(sharedEv, "2026-07-01", 1, 1_000, true), sharedCharge.Version), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.DeleteAsync($"{ChargePath(sharedGarage)}/{sharedCharge.Id}", sharedCharge.Version), HttpStatusCode.Forbidden);
        Assert.Single(Items(await alice.GetAsync(TariffPath(sharedGarage))));
        Assert.Equal(950L, Amount(await alice.GetAsync($"{ChargePath(sharedGarage)}/{sharedCharge.Id}")));
    }

    private static object Tariff(string effectiveFrom, long rateMinorPerKwh) => new { effectiveFrom, rateMinorPerKwh };

    private static object Home(Guid vehicleId, string occurredOn, int energyWh, int odometerKm, bool fullAtEnd, string? station = null) =>
        new { vehicleId, occurredOn, energyWh, odometerKm, fullAtEnd, source = "home", station };

    private static object Public(Guid vehicleId, string occurredOn, int energyWh, int odometerKm, bool fullAtEnd, long amountMinor, string? station = null) =>
        new { vehicleId, occurredOn, energyWh, odometerKm, fullAtEnd, source = "public", station, amountMinor };

    private static string ChargePath(Guid garage) => $"api/v1/garages/{garage}/charging-sessions";

    private static string TariffPath(Guid garage) => $"api/v1/garages/{garage}/electricity-tariffs";

    private static string SummaryPath(Guid garage) => $"api/v1/garages/{garage}/summary";

    private static long Amount(ApiResponse response) => response.Json.GetProperty("attributes").GetProperty("amountMinor").GetInt64();

    private static long Rate(ApiResponse response) => response.Json.GetProperty("attributes").GetProperty("tariffRateMinorPerKwh").GetInt64();

    private static async Task CreateTariffAsync(ApiActor actor, Guid garage, string effectiveFrom, long rate) =>
        AssertResource(await actor.PostAsync(TariffPath(garage), Tariff(effectiveFrom, rate), Guid.NewGuid()), HttpStatusCode.Created, "electricity-tariff", TariffAttributes);

    private static async Task<ApiResponse> CreateChargeAsync(ApiActor actor, Guid garage, object input)
    {
        var response = await actor.PostAsync(ChargePath(garage), input, Guid.NewGuid());
        AssertResource(response, HttpStatusCode.Created, "electric-charge", ChargeAttributes);
        return response;
    }

    private static async Task CreateFuelAsync(ApiActor actor, Guid garage, Guid vehicleId, string occurredOn, int odometerKm, int volumeMl, long amountMinor)
    {
        var response = await actor.PostAsync(
            $"api/v1/garages/{garage}/fuel-records",
            new { vehicleId, occurredOn, odometerKm, volumeMl, amountMinor, fuel = "gasoline", fullTank = true, station = (string?)null, historicalReason = (string?)null },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
    }

    /// <summary>Resumo fechado com o campo novo de eficiência; decimais comparados como texto.</summary>
    private static void AssertSummary(
        ApiResponse response,
        long fuelCategoryTotal,
        string coverage,
        string? consumption,
        string? efficiency,
        string? costPerKm,
        string? coveredFrom,
        string? coveredTo,
        long? distanceKm,
        long? coveredExpenseMinor)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var summary = response.Json;
        Assert.Equal(SummaryFields, summary.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(fuelCategoryTotal, summary.GetProperty("totalMinor").GetInt64());
        Assert.Equal(fuelCategoryTotal, summary.GetProperty("byCategory").TryGetProperty("fuel", out var fuel) ? fuel.GetInt64() : 0L);
        Assert.Equal(
            (coverage, consumption, efficiency, costPerKm, coveredFrom, coveredTo, distanceKm, coveredExpenseMinor),
            (summary.GetProperty("coverage").GetString(), Text(summary, "consumptionKmPerLiter"), Text(summary, "efficiencyKmPerKwh"), Text(summary, "costPerKm"),
                Text(summary, "coveredFrom"), Text(summary, "coveredTo"), Number(summary, "distanceKm"), Number(summary, "coveredExpenseMinor")));
    }

    private static string? Text(JsonElement summary, string name)
    {
        var value = summary.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        Assert.Equal(JsonValueKind.String, value.ValueKind);
        return value.GetString();
    }

    private static long? Number(JsonElement summary, string name)
    {
        var value = summary.GetProperty(name);
        return value.ValueKind == JsonValueKind.Null ? null : value.GetInt64();
    }

    private static Task<long> AuditCountAsync(Guid garage, string target, string condition, params (string Name, object Value)[] extra) =>
        GarageDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = @garage AND target_id = @target AND ({condition})",
            [("garage", garage), ("target", target), .. extra]);
}
