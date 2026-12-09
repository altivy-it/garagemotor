using System.Globalization;
using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Fuel;

/// <summary>
/// US3 (FR-010–FR-013, SC-002–SC-004) pela borda HTTPS real com PostgreSQL real.
/// Escritos antes de T036/T037: devem falhar enquanto abastecimentos e consumo não existirem.
/// Decisões de comportamento fixadas aqui para a implementação:
/// <list type="bullet">
/// <item>Cada abastecimento cria uma única despesa `fuel`/`origin=fuel` com `originId` do abastecimento, o mesmo valor,
/// veículo e data; descrição "Abastecimento" ou "Abastecimento em {posto}". Correção e anulação seguem para a despesa
/// na mesma transação; a despesa derivada não é editável pelas rotas de despesas (422).</item>
/// <item>Sequência por veículo: registros ativos ordenados por (data, odômetro). Uma leitura está fora de sequência
/// quando há registro de data anterior com odômetro maior ou de data posterior com odômetro menor. Fora de sequência
/// exige `historicalReason` não vazio (senão 422, sem recibo); inclusão retroativa coerente não exige justificativa.</item>
/// <item>Intervalo: dois tanques cheios consecutivos A e B do mesmo veículo. Volume e custo são os dos registros depois
/// de A até B, inclusive (parciais intermediários somados). É válido somente com distância B−A maior que zero,
/// odômetro não decrescente dentro do intervalo e o mesmo combustível em todos os registros, incluindo A.</item>
/// <item>Escopo do resumo: o filtro de veículo restringe os registros; um intervalo entra no período quando A e B estão
/// dentro de [from, to]. `coverage` é `unavailable` sem intervalo válido; `complete` quando todo abastecimento do escopo
/// é início ou parte de um intervalo válido e nenhum intervalo do escopo é inválido; `partial` nos demais casos
/// (parciais sem fechamento, intervalo inválido ou combustíveis distintos entre os intervalos válidos).</item>
/// <item>Indicadores somente dos intervalos válidos: `distanceKm` somado, `coveredExpenseMinor` com o custo desses
/// registros, `coveredFrom`/`coveredTo` da data de A do primeiro até a de B do último; `consumptionKmPerLiter` é a
/// distância pelos litros com duas casas e `costPerKm` são reais por km com quatro casas, ambos arredondados para longe
/// do zero e sempre com as casas fixas. Com combustíveis distintos entre intervalos válidos, km/l não é comparável e fica
/// null, enquanto o custo/km continua calculado. Despesas manuais de combustível não geram consumo.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class FuelTests
{
    private static readonly string[] FuelAttributes =
        ["amountMinor", "expenseDate", "expenseId", "fuel", "fullTank", "historicalReason", "occurredOn", "odometerKm", "state", "station", "vehicleId", "volumeMl"];

    private static readonly string[] ExpenseAttributes =
        ["amountMinor", "category", "currency", "description", "origin", "originId", "spentOn", "state", "vehicleId"];

    private static readonly string[] SummaryFields =
        ["byCategory", "consumptionKmPerLiter", "costPerKm", "coverage", "coveredExpenseMinor", "coveredFrom", "coveredTo", "distanceKm", "efficiencyKmPerKwh", "totalMinor"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFuelRecordStoresTheMeasurementWithASingleLinkedFuelExpenseAndRejectsInvalidInput()
    {
        using var owner = await ApiActor.CreateAsync("fuel-create");
        using var stranger = await ApiActor.CreateAsync("fuel-create-other");
        var garage = await CreateGarageAsync(owner, "Família Abastecimento");
        var otherGarage = await CreateGarageAsync(stranger, "Outra família");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = Iso(new DateOnly(today.Year, today.Month, 5));

        var created = await owner.PostAsync(
            FuelPath(garage),
            Fuel(car, current, 45120, 41250, 25990, "gasoline", true, station: "  Posto Central  "),
            Guid.NewGuid());
        AssertResource(created, HttpStatusCode.Created, "fuel", FuelAttributes);
        Assert.Equal("\"1\"", created.ETag);
        var attributes = created.Json.GetProperty("attributes");
        Assert.Equal(
            (car, current, 45120, 41250, 25990L, "gasoline", true, "Posto Central", "active"),
            (attributes.GetProperty("vehicleId").GetGuid(), attributes.GetProperty("occurredOn").GetString(),
                attributes.GetProperty("odometerKm").GetInt32(), attributes.GetProperty("volumeMl").GetInt32(),
                attributes.GetProperty("amountMinor").GetInt64(), attributes.GetProperty("fuel").GetString(),
                attributes.GetProperty("fullTank").GetBoolean(), attributes.GetProperty("station").GetString(),
                attributes.GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.Null, attributes.GetProperty("historicalReason").ValueKind);
        Assert.Equal(current, attributes.GetProperty("expenseDate").GetString());

        // Despesa única derivada: mesma data, veículo e valor, categoria e origem de combustível.
        var expense = await owner.GetAsync($"api/v1/garages/{garage}/expenses/{attributes.GetProperty("expenseId").GetGuid()}");
        AssertResource(expense, HttpStatusCode.OK, "expense", ExpenseAttributes);
        Assert.Equal(
            ("fuel", "fuel", created.Id.ToString("D"), "25990", current, car.ToString("D"), "Abastecimento em Posto Central", "active"),
            (expense.Attribute("category"), expense.Attribute("origin"), expense.Attribute("originId"), expense.Attribute("amountMinor"),
                expense.Attribute("spentOn"), expense.Attribute("vehicleId"), expense.Attribute("description"), expense.Attribute("state")));
        Assert.Equal(1L, await LinkedExpensesAsync(garage, created.Id));
        Assert.Equal($"garagemotor.fuel_records_{current[..7].Replace("-", string.Empty, StringComparison.Ordinal)}", await FuelPartitionAsync(created.Id));
        AssertSummary(await owner.GetAsync(SummaryPath(garage)), 25990, "unavailable", null, null, null, null, null, null);

        var withoutStation = await owner.PostAsync(FuelPath(garage), Fuel(car, current, 45500, 10000, 6000, "gasoline", false, station: "   "), Guid.NewGuid());
        AssertResource(withoutStation, HttpStatusCode.Created, "fuel", FuelAttributes);
        Assert.Equal(JsonValueKind.Null, withoutStation.Json.GetProperty("attributes").GetProperty("station").ValueKind);
        Assert.Equal(
            "Abastecimento",
            (await owner.GetAsync($"api/v1/garages/{garage}/expenses/{withoutStation.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()}")).Attribute("description"));

        // Limites aceitos, num veículo próprio para não interferir na sequência do carro.
        var bounds = (await CreateVehicleAsync(owner, garage, "Limites")).Id;
        foreach (var (date, odometer, volume, amount) in new[] { ("2026-03-01", 0, 1, 1L), ("2026-03-02", 9_999_999, 1_000_000, 999_999_999_999L) })
        {
            var boundary = await owner.PostAsync(FuelPath(garage), Fuel(bounds, date, odometer, volume, amount, "diesel", true), Guid.NewGuid());
            AssertResource(boundary, HttpStatusCode.Created, "fuel", FuelAttributes);
            Assert.Equal((odometer, volume, amount), (
                boundary.Json.GetProperty("attributes").GetProperty("odometerKm").GetInt32(),
                boundary.Json.GetProperty("attributes").GetProperty("volumeMl").GetInt32(),
                boundary.Json.GetProperty("attributes").GetProperty("amountMinor").GetInt64()));
        }

        var before = (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage));
        foreach (var invalid in new object[]
        {
            Fuel(car, "2026-06-10", 40000, 0, 100, "gasoline", true),
            Fuel(car, "2026-06-10", 40000, 1_000_001, 100, "gasoline", true),
            Fuel(car, "2026-06-10", -1, 1000, 100, "gasoline", true),
            Fuel(car, "2026-06-10", 10_000_000, 1000, 100, "gasoline", true),
            Fuel(car, "2026-06-10", 40000, 1000, 0, "gasoline", true),
            Fuel(car, "2026-06-10", 40000, 1000, 1_000_000_000_000, "gasoline", true),
            Fuel(car, "2026-06-10", 40000, 1000, 100, "flex", true),
            Fuel(car, "2026-06-10", 40000, 1000, 100, "electric", true),
            Fuel(car, "2026-06-10", 40000, 1000, 100, "gasoline", true, station: new string('p', 201)),
            Fuel(car, "2026-06-10", 40000, 1000, 100, "gasoline", true, historicalReason: new string('h', 501)),
            Fuel(car, "2026-02-30", 40000, 1000, 100, "gasoline", true),
            Fuel(car, "10/06/2026", 40000, 1000, 100, "gasoline", true),
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000.5, amountMinor = 100, fuel = "gasoline", fullTank = true },
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = "40000", volumeMl = 1000, amountMinor = 100, fuel = "gasoline", fullTank = true },
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000, amountMinor = "100", fuel = "gasoline", fullTank = true },
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000, amountMinor = 100, fuel = "gasoline", fullTank = "true" },
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000, amountMinor = 100, fuel = "gasoline" },
            new { vehicleId = car, occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000, amountMinor = 100, fuel = "gasoline", fullTank = true, liters = 1 },
            new { occurredOn = "2026-06-10", odometerKm = 40000, volumeMl = 1000, amountMinor = 100, fuel = "gasoline", fullTank = true },
        })
        {
            AssertProblem(await owner.PostAsync(FuelPath(garage), invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        AssertProblem(await owner.PostAsync(FuelPath(garage), Fuel(car, "2026-06-10", 40000, 1000, 100, "gasoline", true)), HttpStatusCode.BadRequest);
        Assert.Equal(before, (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));

        // Veículo elétrico, arquivado, de outra garagem ou inexistente: 422 sem recibo, sem registro e sem despesa.
        var electric = (await CreateVehicleAsync(owner, garage, "Elétrico", "electric")).Id;
        var archived = await CreateVehicleAsync(owner, garage, "Arquivado");
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsync(
            $"api/v1/garages/{garage}/vehicles/{archived.Id}",
            new { label = "Arquivado", kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "flex", plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "archived" },
            archived.Version)).Status);
        var foreign = (await CreateVehicleAsync(stranger, otherGarage, "Veículo alheio secreto")).Id;
        var key = Guid.NewGuid();
        foreach (var vehicle in new[] { electric, archived.Id, foreign, Guid.NewGuid() })
        {
            var refused = await owner.PostAsync(FuelPath(garage), Fuel(vehicle, "2026-06-10", 40000, 1000, 100, "gasoline", true), key);
            AssertProblem(refused, HttpStatusCode.UnprocessableEntity);
            Assert.DoesNotContain("secreto", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(before, (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));
        Assert.Equal(0L, await CountFuelRecordsAsync(otherGarage));
        AssertResource(
            await owner.PostAsync(FuelPath(garage), Fuel(car, "2026-06-10", 40000, 1000, 100, "gasoline", true), key),
            HttpStatusCode.Created,
            "fuel",
            FuelAttributes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FullToFullIntervalGivesElevenKmPerLiterAndPartialsBetweenFullTanksAreSummed()
    {
        using var owner = await ApiActor.CreateAsync("fuel-interval");
        var garage = await CreateGarageAsync(owner, "Família Consumo");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var other = (await CreateVehicleAsync(owner, garage, "Moto")).Id;
        var summary = SummaryPath(garage);
        var carSummary = $"{summary}?vehicleId={car}";

        await CreateFuelAsync(owner, garage, Fuel(car, "2026-02-01", 100_000, 40_000, 24_000, "gasoline", true));
        AssertSummary(await owner.GetAsync(carSummary), 24_000, "unavailable", null, null, null, null, null, null);

        // Cenário da spec: cheio em 100.000 km e cheio em 100.550 km com 50 L = 11 km/l.
        await CreateFuelAsync(owner, garage, Fuel(car, "2026-02-15", 100_550, 50_000, 30_000, "gasoline", true));
        AssertSummary(await owner.GetAsync(carSummary), 54_000, "complete", "11.00", "0.5455", "2026-02-01", "2026-02-15", 550, 30_000);

        // Parciais sem fechamento não viram consumo: os números continuam os do intervalo fechado, agora parciais.
        await CreateFuelAsync(owner, garage, Fuel(car, "2026-03-01", 100_750, 20_000, 12_000, "gasoline", false));
        await CreateFuelAsync(owner, garage, Fuel(car, "2026-03-10", 100_950, 15_000, 9_000, "gasoline", false));
        AssertSummary(await owner.GetAsync(carSummary), 75_000, "partial", "11.00", "0.5455", "2026-02-01", "2026-02-15", 550, 30_000);

        // O fechamento soma os parciais: 700 km com 20 + 15 + 25 L.
        await CreateFuelAsync(owner, garage, Fuel(car, "2026-03-20", 101_250, 25_000, 15_000, "gasoline", true));
        AssertSummary(await owner.GetAsync(carSummary), 90_000, "complete", "11.36", "0.5280", "2026-02-01", "2026-03-20", 1_250, 66_000);
        AssertSummary(await owner.GetAsync($"{carSummary}&from=2026-02-15"), 66_000, "complete", "11.67", "0.5143", "2026-02-15", "2026-03-20", 700, 36_000);
        AssertSummary(await owner.GetAsync($"{carSummary}&to=2026-02-28"), 54_000, "complete", "11.00", "0.5455", "2026-02-01", "2026-02-15", 550, 30_000);

        // O intervalo só entra no período com as duas pontas dentro dele.
        AssertSummary(await owner.GetAsync($"{carSummary}&from=2026-03-01&to=2026-03-31"), 36_000, "unavailable", null, null, null, null, null, null);

        // Outro veículo só com parciais: indisponível sozinho, e deixa a garagem como cobertura parcial.
        await CreateFuelAsync(owner, garage, Fuel(other, "2026-03-05", 20_000, 8_000, 5_000, "gasoline", false));
        await CreateFuelAsync(owner, garage, Fuel(other, "2026-03-12", 20_300, 7_000, 4_500, "gasoline", false));
        AssertSummary(await owner.GetAsync($"{summary}?vehicleId={other}"), 9_500, "unavailable", null, null, null, null, null, null);
        AssertSummary(await owner.GetAsync(summary), 99_500, "partial", "11.36", "0.5280", "2026-02-01", "2026-03-20", 1_250, 66_000);

        // Despesa manual de combustível entra nos totais, mas não gera medição.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync(
            $"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-03-21", category = "fuel", description = "Galão avulso", amountMinor = 3_000 },
            Guid.NewGuid())).Status);
        AssertSummary(await owner.GetAsync(carSummary), 93_000, "complete", "11.36", "0.5280", "2026-02-01", "2026-03-20", 1_250, 66_000);
        Assert.Equal(7L, await CountFuelRecordsAsync(garage));
        Assert.Equal(8L, await CountExpensesAsync(garage));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DistinctFuelsAreNeverComparedAndZeroDistanceIsUnavailableWithoutDivision()
    {
        using var owner = await ApiActor.CreateAsync("fuel-comparable");
        var garage = await CreateGarageAsync(owner, "Família Flex");
        var flex = (await CreateVehicleAsync(owner, garage, "Flex")).Id;
        var parked = (await CreateVehicleAsync(owner, garage, "Parado")).Id;
        var mixed = (await CreateVehicleAsync(owner, garage, "Misturado")).Id;

        await CreateFuelAsync(owner, garage, Fuel(flex, "2026-04-01", 100_000, 45_000, 27_000, "gasoline", true));
        await CreateFuelAsync(owner, garage, Fuel(flex, "2026-04-10", 100_500, 50_000, 30_000, "gasoline", true));
        await CreateFuelAsync(owner, garage, Fuel(flex, "2026-04-20", 100_900, 50_000, 22_500, "ethanol", true));
        await CreateFuelAsync(owner, garage, Fuel(flex, "2026-04-30", 101_250, 50_000, 22_500, "ethanol", true));

        // Gasolina→etanol é inválido; os intervalos válidos têm combustíveis distintos, então km/l não é somado.
        var flexSummary = $"{SummaryPath(garage)}?vehicleId={flex}";
        AssertSummary(await owner.GetAsync(flexSummary), 102_000, "partial", null, "0.6176", "2026-04-01", "2026-04-30", 850, 52_500);
        AssertSummary(await owner.GetAsync($"{flexSummary}&to=2026-04-10"), 57_000, "complete", "10.00", "0.6000", "2026-04-01", "2026-04-10", 500, 30_000);
        AssertSummary(await owner.GetAsync($"{flexSummary}&from=2026-04-20"), 45_000, "complete", "7.00", "0.6429", "2026-04-20", "2026-04-30", 350, 22_500);
        AssertSummary(await owner.GetAsync($"{flexSummary}&from=2026-04-10&to=2026-04-20"), 52_500, "unavailable", null, null, null, null, null, null);

        // Distância zero entre dois cheios: indisponível, sem erro de divisão.
        await CreateFuelAsync(owner, garage, Fuel(parked, "2026-05-01", 50_000, 40_000, 24_000, "gasoline", true));
        await CreateFuelAsync(owner, garage, Fuel(parked, "2026-05-02", 50_000, 5_000, 3_000, "gasoline", true));
        AssertSummary(await owner.GetAsync($"{SummaryPath(garage)}?vehicleId={parked}"), 27_000, "unavailable", null, null, null, null, null, null);

        // Parcial de outro combustível dentro do intervalo também o invalida.
        await CreateFuelAsync(owner, garage, Fuel(mixed, "2026-05-01", 20_000, 40_000, 24_000, "gasoline", true));
        await CreateFuelAsync(owner, garage, Fuel(mixed, "2026-05-05", 20_200, 10_000, 4_500, "ethanol", false));
        await CreateFuelAsync(owner, garage, Fuel(mixed, "2026-05-09", 20_500, 30_000, 18_000, "gasoline", true));
        AssertSummary(await owner.GetAsync($"{SummaryPath(garage)}?vehicleId={mixed}"), 46_500, "unavailable", null, null, null, null, null, null);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OutOfSequenceOdometerRequiresAJustificationAndCorrectionsRecalculateTheIntervals()
    {
        using var owner = await ApiActor.CreateAsync("fuel-sequence");
        var garage = await CreateGarageAsync(owner, "Família Hodômetro");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var carSummary = $"{SummaryPath(garage)}?vehicleId={car}";

        await CreateFuelAsync(owner, garage, Fuel(car, "2026-01-01", 100_000, 40_000, 24_000, "gasoline", true));
        await CreateFuelAsync(owner, garage, Fuel(car, "2026-01-20", 100_550, 50_000, 30_000, "gasoline", true));
        AssertSummary(await owner.GetAsync(carSummary), 54_000, "complete", "11.00", "0.5455", "2026-01-01", "2026-01-20", 550, 30_000);

        // Inclusão retroativa coerente com a sequência não exige justificativa e recalcula: 550 km com 60 L.
        var late = await CreateFuelAsync(owner, garage, Fuel(car, "2026-01-10", 100_300, 10_000, 6_000, "gasoline", false));
        Assert.Equal(JsonValueKind.Null, late.Json.GetProperty("attributes").GetProperty("historicalReason").ValueKind);
        AssertSummary(await owner.GetAsync(carSummary), 60_000, "complete", "9.17", "0.6545", "2026-01-01", "2026-01-20", 550, 36_000);

        // Odômetro regressivo sem justificativa: 422 sem recibo, registro ou despesa; justificativa vazia não conta.
        var key = Guid.NewGuid();
        var before = (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage));
        foreach (var reason in new string?[] { null, "   " })
        {
            AssertProblem(
                await owner.PostAsync(FuelPath(garage), Fuel(car, "2026-01-25", 100_500, 55_000, 33_000, "gasoline", true, historicalReason: reason), key),
                HttpStatusCode.UnprocessableEntity);
        }

        // Leitura de data anterior com odômetro maior que um registro posterior também está fora de sequência.
        AssertProblem(
            await owner.PostAsync(FuelPath(garage), Fuel(car, "2026-01-05", 100_400, 5_000, 3_000, "gasoline", false), Guid.NewGuid()),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal(before, (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));
        AssertSummary(await owner.GetAsync(carSummary), 60_000, "complete", "9.17", "0.6545", "2026-01-01", "2026-01-20", 550, 36_000);

        // Com justificativa é aceito, mas o intervalo regressivo não vira consumo: cobertura explicitamente parcial.
        var justified = await owner.PostAsync(
            FuelPath(garage),
            Fuel(car, "2026-01-25", 100_500, 55_000, 33_000, "gasoline", true, historicalReason: "  Painel substituído na oficina  "),
            key);
        AssertResource(justified, HttpStatusCode.Created, "fuel", FuelAttributes);
        Assert.Equal("Painel substituído na oficina", justified.Attribute("historicalReason"));
        AssertSummary(await owner.GetAsync(carSummary), 93_000, "partial", "9.17", "0.6545", "2026-01-01", "2026-01-20", 550, 36_000);

        // Corrigir para fora de sequência sem justificativa é recusado e não altera nada.
        var path = $"{FuelPath(garage)}/{justified.Id}";
        AssertProblem(
            await owner.PutAsync(path, Fuel(car, "2026-01-25", 100_400, 55_000, 33_000, "gasoline", true), justified.Version),
            HttpStatusCode.UnprocessableEntity);

        // Corrigir a leitura recalcula: 1.100 km com 60 + 55 L; a justificativa deixa de ser necessária.
        var corrected = await owner.PutAsync(path, Fuel(car, "2026-01-25", 101_100, 55_000, 33_000, "gasoline", true), justified.Version);
        AssertResource(corrected, HttpStatusCode.OK, "fuel", FuelAttributes);
        Assert.Equal((justified.Version + 1, 101_100), (corrected.Version, corrected.Json.GetProperty("attributes").GetProperty("odometerKm").GetInt32()));
        Assert.Equal(JsonValueKind.Null, corrected.Json.GetProperty("attributes").GetProperty("historicalReason").ValueKind);
        AssertSummary(await owner.GetAsync(carSummary), 93_000, "complete", "9.57", "0.6273", "2026-01-01", "2026-01-25", 1_100, 69_000);

        // Anular o parcial retroativo recalcula de novo: 1.100 km com 50 + 55 L.
        var lateVoided = await owner.DeleteAsync($"{FuelPath(garage)}/{late.Id}", late.Version);
        AssertResource(lateVoided, HttpStatusCode.OK, "fuel", FuelAttributes);
        AssertSummary(await owner.GetAsync(carSummary), 87_000, "complete", "10.48", "0.5727", "2026-01-01", "2026-01-25", 1_100, 63_000);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorrectionAndVoidUseVersionsMoveTheSingleLinkedExpenseAndAuditOnlyFieldNames()
    {
        using var owner = await ApiActor.CreateAsync("fuel-edit-owner");
        using var editor = await ApiActor.CreateAsync("fuel-edit-editor");
        using var reader = await ApiActor.CreateAsync("fuel-edit-reader");
        var garage = await CreateGarageAsync(owner, "Família Correção de Abastecimento");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var carSummary = $"{SummaryPath(garage)}?vehicleId={car}";

        await CreateFuelAsync(editor, garage, Fuel(car, "2026-06-01", 100_000, 40_000, 24_000, "gasoline", true));
        var record = await CreateFuelAsync(editor, garage, Fuel(car, "2026-06-15", 100_550, 50_000, 30_000, "gasoline", true));
        var expenseId = record.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid();
        var expensePath = $"api/v1/garages/{garage}/expenses/{expenseId}";
        var path = $"{FuelPath(garage)}/{record.Id}";

        var correction = Fuel(car, "2026-06-15", 100_550, 55_000, 33_000, "gasoline", true);
        AssertProblem(await editor.PutAsync(path, correction, null), HttpStatusCode.BadRequest);
        AssertProblem(await reader.PutAsync(path, correction, record.Version), HttpStatusCode.Forbidden);
        var corrected = await owner.PutAsync(path, correction, record.Version);
        AssertResource(corrected, HttpStatusCode.OK, "fuel", FuelAttributes);
        Assert.Equal((record.Id, record.Version + 1, expenseId), (corrected.Id, corrected.Version, corrected.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()));
        Assert.Equal(("33000", "2026-06-15", "active"), ((await owner.GetAsync(expensePath)).Attribute("amountMinor"), (await owner.GetAsync(expensePath)).Attribute("spentOn"), (await owner.GetAsync(expensePath)).Attribute("state")));
        Assert.Equal(1L, await LinkedExpensesAsync(garage, record.Id));
        AssertSummary(await owner.GetAsync(carSummary), 57_000, "complete", "10.00", "0.6000", "2026-06-01", "2026-06-15", 550, 33_000);

        // Versão divergente não sobrescreve a correção.
        AssertProblem(await editor.PutAsync(path, Fuel(car, "2026-06-15", 100_550, 1_000, 1, "gasoline", true), record.Version), HttpStatusCode.Conflict);
        Assert.Equal("33000", (await owner.GetAsync(expensePath)).Attribute("amountMinor"));

        // A despesa derivada só muda pelo abastecimento.
        var expense = await owner.GetAsync(expensePath);
        AssertProblem(
            await owner.PutAsync(expensePath, new { vehicleId = car, spentOn = "2026-06-15", category = "fuel", description = "Editada", amountMinor = 1 }, expense.Version),
            HttpStatusCode.UnprocessableEntity);
        AssertProblem(await owner.DeleteAsync(expensePath, expense.Version), HttpStatusCode.UnprocessableEntity);

        // Mudar a data leva a despesa para a nova data e partição, mantendo o mesmo id.
        var moved = await editor.PutAsync(path, Fuel(car, "2026-07-02", 100_550, 55_000, 33_000, "gasoline", true), corrected.Version);
        AssertResource(moved, HttpStatusCode.OK, "fuel", FuelAttributes);
        Assert.Equal(("2026-07-02", "2026-07-02", expenseId), (moved.Attribute("occurredOn"), moved.Attribute("expenseDate"), moved.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()));
        Assert.Equal("2026-07-02", (await owner.GetAsync(expensePath)).Attribute("spentOn"));
        Assert.Equal(1L, await LinkedExpensesAsync(garage, record.Id));
        Assert.Equal("garagemotor.fuel_records_202607", await FuelPartitionAsync(record.Id));
        AssertSummary(await owner.GetAsync($"{carSummary}&from=2026-06-01&to=2026-06-30"), 24_000, "unavailable", null, null, null, null, null, null);

        AssertProblem(await editor.DeleteAsync(path), HttpStatusCode.BadRequest);
        AssertProblem(await reader.DeleteAsync(path, moved.Version), HttpStatusCode.Forbidden);
        AssertProblem(await editor.DeleteAsync(path, corrected.Version), HttpStatusCode.Conflict);
        var voided = await editor.DeleteAsync(path, moved.Version);
        AssertResource(voided, HttpStatusCode.OK, "fuel", FuelAttributes);
        Assert.Equal(("voided", moved.Version + 1, 55_000), (voided.Attribute("state"), voided.Version, voided.Json.GetProperty("attributes").GetProperty("volumeMl").GetInt32()));
        Assert.Equal(("voided", "33000"), ((await owner.GetAsync(expensePath)).Attribute("state"), (await owner.GetAsync(expensePath)).Attribute("amountMinor")));
        AssertSummary(await owner.GetAsync(carSummary), 24_000, "unavailable", null, null, null, null, null, null);

        AssertProblem(await owner.PutAsync(path, correction, voided.Version), HttpStatusCode.Conflict);
        AssertProblem(await owner.DeleteAsync(path, voided.Version), HttpStatusCode.Conflict);
        var listed = Items(await reader.GetAsync(FuelPath(garage)));
        Assert.All(listed, item => AssertResourceShape(item, "fuel", FuelAttributes));
        Assert.Equal(2, listed.Length);
        Assert.Equal("voided", listed.Single(item => item.GetProperty("id").GetGuid() == record.Id).GetProperty("attributes").GetProperty("state").GetString());
        Assert.Equal(2L, await CountFuelRecordsAsync(garage));
        Assert.Equal(2L, await CountExpensesAsync(garage));

        var target = record.Id.ToString("D");
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'createFuelRecord'"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'updateFuelRecord' AND changed_fields @> ARRAY['amountMinor','volumeMl']::varchar[] AND cardinality(changed_fields) = 2"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'updateFuelRecord' AND changed_fields = ARRAY['occurredOn']::varchar[]"));
        Assert.Equal(1L, await AuditCountAsync(garage, target, "action = 'voidFuelRecord' AND changed_fields = ARRAY['state']::varchar[]"));
        Assert.Equal(4L, await AuditCountAsync(garage, target, "true"));
        Assert.Equal(0L, await AuditCountAsync(garage, target, "actor_id IN (@editor, @owner)", ("editor", editor.UserId.ToString("D")), ("owner", owner.UserId.ToString("D"))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatedCreateFuelRecordDoesNotDuplicateValueOrMeasurementAndARevokedMemberCannotRecoverIt()
    {
        using var owner = await ApiActor.CreateAsync("fuel-replay-owner");
        using var editor = await ApiActor.CreateAsync("fuel-replay-editor");
        var garage = await CreateGarageAsync(owner, "Família Repetição de Abastecimento");
        var otherGarage = await CreateGarageAsync(owner, "Família Repetição de Abastecimento 2");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, otherGarage, editor, "editor");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var otherCar = (await CreateVehicleAsync(owner, otherGarage, "Carro 2")).Id;

        await CreateFuelAsync(owner, garage, Fuel(car, "2026-08-01", 100_000, 40_000, 24_000, "gasoline", true));
        var key = Guid.NewGuid();
        var input = Fuel(car, "2026-08-15", 100_550, 50_000, 30_000, "gasoline", true, station: "Posto sigiloso");
        var created = await editor.PostAsync(FuelPath(garage), input, key);
        AssertResource(created, HttpStatusCode.Created, "fuel", FuelAttributes);

        // Repetições após reconexão, inclusive concorrentes, devolvem o mesmo resultado.
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => editor.PostAsync(FuelPath(garage), input, key)));
        foreach (var replay in concurrent)
        {
            AssertResource(replay, HttpStatusCode.Created, "fuel", FuelAttributes);
            Assert.True(JsonElement.DeepEquals(created.Json, replay.Json));
        }

        Assert.Equal((2L, 2L), (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));
        Assert.Equal(1L, await LinkedExpensesAsync(garage, created.Id));
        AssertSummary(await owner.GetAsync(SummaryPath(garage)), 54_000, "complete", "11.00", "0.5455", "2026-08-01", "2026-08-15", 550, 30_000);

        AssertProblem(await editor.PostAsync(FuelPath(garage), Fuel(car, "2026-08-15", 100_550, 50_001, 30_000, "gasoline", true, station: "Posto sigiloso"), key), HttpStatusCode.Conflict);
        AssertProblem(
            await editor.PostAsync(
                $"api/v1/garages/{garage}/expenses",
                new { vehicleId = car, spentOn = "2026-08-15", category = "fuel", description = "Reuso", amountMinor = 30_000 },
                key),
            HttpStatusCode.Conflict);
        Assert.Equal((2L, 2L), (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));

        var elsewhere = await editor.PostAsync(FuelPath(otherGarage), Fuel(otherCar, "2026-08-15", 1_000, 30_000, 18_000, "gasoline", true), key);
        AssertResource(elsewhere, HttpStatusCode.Created, "fuel", FuelAttributes);
        Assert.NotEqual(created.Id, elsewhere.Id);

        var corrected = await owner.PutAsync($"{FuelPath(garage)}/{created.Id}", Fuel(car, "2026-08-15", 100_550, 55_000, 33_000, "gasoline", true), created.Version);
        Assert.Equal(HttpStatusCode.OK, corrected.Status);
        var afterCorrection = await editor.PostAsync(FuelPath(garage), input, key);
        AssertResource(afterCorrection, HttpStatusCode.Created, "fuel", FuelAttributes);
        Assert.Equal((created.Id, created.Version), (afterCorrection.Id, afterCorrection.Version));
        Assert.Equal((2L, 2L), (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));
        AssertSummary(await owner.GetAsync(SummaryPath(garage)), 57_000, "complete", "10.00", "0.6000", "2026-08-01", "2026-08-15", 550, 33_000);

        await RevokeMemberAsync(owner, garage, editor.UserId);
        var revokedReplay = await editor.PostAsync(FuelPath(garage), input, key);
        AssertProblem(revokedReplay, HttpStatusCode.NotFound);
        Assert.DoesNotContain(created.Id.ToString("D"), revokedReplay.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sigiloso", revokedReplay.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("30000", revokedReplay.Body, StringComparison.Ordinal);
        AssertProblem(await editor.GetAsync(FuelPath(garage)), HttpStatusCode.NotFound);
        Assert.Equal((2L, 2L), (await CountFuelRecordsAsync(garage), await CountExpensesAsync(garage)));
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync(FuelPath(otherGarage))).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FuelRecordsOfAnotherGarageAreNotFoundAndReadersCannotWrite()
    {
        using var alice = await ApiActor.CreateAsync("fuel-isolation-alice");
        using var bruno = await ApiActor.CreateAsync("fuel-isolation-bruno");
        var aliceGarage = await CreateGarageAsync(alice, "Família Alice");
        var brunoGarage = await CreateGarageAsync(bruno, "Família Bruno");
        var sharedGarage = await CreateGarageAsync(alice, "Família compartilhada");
        await AddMemberAsync(alice, sharedGarage, bruno, "reader");
        var aliceCar = (await CreateVehicleAsync(alice, aliceGarage, "Carro da Alice")).Id;
        var sharedCar = (await CreateVehicleAsync(alice, sharedGarage, "Carro compartilhado")).Id;
        var brunoCar = (await CreateVehicleAsync(bruno, brunoGarage, "Carro do Bruno")).Id;
        var aliceRecord = await CreateFuelAsync(alice, aliceGarage, Fuel(aliceCar, "2026-07-01", 77_777, 40_000, 24_000, "gasoline", true, station: "Posto da Alice"));
        var sharedRecord = await CreateFuelAsync(alice, sharedGarage, Fuel(sharedCar, "2026-07-01", 10_000, 30_000, 100, "ethanol", true));

        var probes = new[]
        {
            await bruno.GetAsync(FuelPath(aliceGarage)),
            await bruno.GetAsync(SummaryPath(aliceGarage)),
            await bruno.PutAsync($"{FuelPath(aliceGarage)}/{aliceRecord.Id}", Fuel(aliceCar, "2026-07-01", 77_777, 40_000, 1, "gasoline", true), aliceRecord.Version),
            await bruno.PutAsync($"{FuelPath(brunoGarage)}/{aliceRecord.Id}", Fuel(brunoCar, "2026-07-01", 77_777, 40_000, 1, "gasoline", true), aliceRecord.Version),
            await bruno.DeleteAsync($"{FuelPath(brunoGarage)}/{aliceRecord.Id}", aliceRecord.Version),
            await bruno.PostAsync(FuelPath(aliceGarage), Fuel(aliceCar, "2026-07-02", 78_000, 1_000, 1, "gasoline", false), Guid.NewGuid()),
            await bruno.GetAsync(FuelPath(Guid.NewGuid())),
        };
        foreach (var probe in probes)
        {
            AssertProblem(probe, HttpStatusCode.NotFound);
            Assert.DoesNotContain("Alice", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("77777", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(aliceRecord.Id.ToString("D"), probe.Body, StringComparison.OrdinalIgnoreCase);
        }

        AssertProblem(
            await bruno.PostAsync(FuelPath(brunoGarage), Fuel(aliceCar, "2026-07-01", 1_000, 1_000, 1, "gasoline", true), Guid.NewGuid()),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal(0L, await CountFuelRecordsAsync(brunoGarage));
        Assert.Equal(1L, await CountFuelRecordsAsync(aliceGarage));

        // O leitor da garagem compartilhada consulta registros e resumo, mas não escreve.
        var listed = Items(await bruno.GetAsync(FuelPath(sharedGarage)));
        Assert.Equal([sharedRecord.Id], listed.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(100L, (await bruno.GetAsync(SummaryPath(sharedGarage))).Json.GetProperty("totalMinor").GetInt64());
        AssertProblem(await bruno.PostAsync(FuelPath(sharedGarage), Fuel(sharedCar, "2026-07-05", 10_400, 30_000, 100, "ethanol", true), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.PutAsync($"{FuelPath(sharedGarage)}/{sharedRecord.Id}", Fuel(sharedCar, "2026-07-01", 10_000, 30_000, 1, "ethanol", true), sharedRecord.Version), HttpStatusCode.Forbidden);
        AssertProblem(await bruno.DeleteAsync($"{FuelPath(sharedGarage)}/{sharedRecord.Id}", sharedRecord.Version), HttpStatusCode.Forbidden);
        Assert.Equal((1L, 1L), (await CountFuelRecordsAsync(sharedGarage), await CountExpensesAsync(sharedGarage)));
        Assert.Equal("24000", (await alice.GetAsync($"api/v1/garages/{aliceGarage}/expenses/{aliceRecord.Json.GetProperty("attributes").GetProperty("expenseId").GetGuid()}")).Attribute("amountMinor"));
    }

    private static object Fuel(
        Guid vehicleId,
        string occurredOn,
        int odometerKm,
        int volumeMl,
        long amountMinor,
        string fuel,
        bool fullTank,
        string? station = null,
        string? historicalReason = null) =>
        new { vehicleId, occurredOn, odometerKm, volumeMl, amountMinor, fuel, fullTank, station, historicalReason };

    private static string FuelPath(Guid garage) => $"api/v1/garages/{garage}/fuel-records";

    private static string SummaryPath(Guid garage) => $"api/v1/garages/{garage}/summary";

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<ApiResponse> CreateFuelAsync(ApiActor actor, Guid garage, object input)
    {
        var response = await actor.PostAsync(FuelPath(garage), input, Guid.NewGuid());
        AssertResource(response, HttpStatusCode.Created, "fuel", FuelAttributes);
        return response;
    }

    /// <summary>Resumo fechado; números decimais comparados como texto, com as casas fixas do contrato.</summary>
    private static void AssertSummary(
        ApiResponse response,
        long fuelTotal,
        string coverage,
        string? consumption,
        string? costPerKm,
        string? coveredFrom,
        string? coveredTo,
        long? distanceKm,
        long? coveredExpenseMinor)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("application/json", response.MediaType);
        var summary = response.Json;
        Assert.Equal(SummaryFields, summary.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(fuelTotal, summary.GetProperty("totalMinor").GetInt64());
        var byCategory = summary.GetProperty("byCategory");
        Assert.Equal(fuelTotal, byCategory.TryGetProperty("fuel", out var fuel) ? fuel.GetInt64() : 0L);
        Assert.Equal(
            (coverage, consumption, costPerKm, coveredFrom, coveredTo, distanceKm, coveredExpenseMinor),
            (summary.GetProperty("coverage").GetString(),
                Text(summary, "consumptionKmPerLiter"),
                Text(summary, "costPerKm"),
                Text(summary, "coveredFrom"),
                Text(summary, "coveredTo"),
                Number(summary, "distanceKm"),
                Number(summary, "coveredExpenseMinor")));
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
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        Assert.Equal(JsonValueKind.Number, value.ValueKind);
        return value.GetInt64();
    }

    private static Task<long> CountFuelRecordsAsync(Guid garage) => GarageDatabase.ScalarAsync<long>(
        "SELECT count(*) FROM garagemotor.fuel_records WHERE garage_id = @garage",
        ("garage", garage));

    private static Task<long> CountExpensesAsync(Guid garage) => GarageDatabase.ScalarAsync<long>(
        "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @garage",
        ("garage", garage));

    private static Task<long> LinkedExpensesAsync(Guid garage, Guid fuelRecord) => GarageDatabase.ScalarAsync<long>(
        "SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @garage AND origin::text = 'fuel' AND origin_id = @record",
        ("garage", garage), ("record", fuelRecord));

    private static async Task<string> FuelPartitionAsync(Guid fuelRecord) =>
        (await GarageDatabase.ScalarAsync<string>(
            "SELECT (SELECT relnamespace::regnamespace::text || '.' || relname FROM pg_class WHERE oid = f.tableoid) FROM garagemotor.fuel_records f WHERE fuel_record_id = @id",
            ("id", fuelRecord)))!;

    private static Task<long> AuditCountAsync(Guid garage, string target, string condition, params (string Name, object Value)[] extra) =>
        GarageDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = @garage AND target_id = @target AND ({condition})",
            [("garage", garage), ("target", target), .. extra]);
}
