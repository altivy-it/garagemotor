using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Documents;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Search;

/// <summary>
/// US7 (FR-031, SC-009) pela borda HTTPS real com PostgreSQL real. Escritos antes de T071/T072: devem falhar enquanto a
/// busca não existir. Decisões fixadas aqui:
/// <list type="bullet">
/// <item>`searchGarageRecords` (`GET .../search?q=`) devolve recursos fechados `searchResult` (id e versão do registro
/// encontrado) com `recordKind` (garage, vehicle, expense, fuel, maintenance, plan, commitment), `text` (somente o campo
/// descritivo pesquisável: nome; label, marca e modelo; descrição; posto; título), `occurredOn` (data do registro ou
/// null) e `vehicleId` (ou null). Nunca placa, Renavam, chassi, valores, nomes de comprovantes ou outros campos.</item>
/// <item>Full-text em português, sem diferença de caixa ou acento e com radicais (`estacionamentos` encontra
/// `estacionamento`); sintaxe web: termos, frases entre aspas, `OR` e exclusão por `-`. `q` com 1–200 caracteres;
/// consulta vazia depois da normalização (só stopwords ou sinais) é 400. Limite padrão 50, de 1 a 100.</item>
/// <item>Ordem por relevância, com desempate por tipo e id; cursor opaco vinculado à garagem e à consulta (400 em
/// outra garagem ou outra consulta). Qualquer membro ativo pesquisa registros; não membro ou revogado recebe 404.</item>
/// <item>`searchGarageAudit` (`GET .../audit/search?q=`) é só para owner ativo (editor/reader 403): eventos dos últimos
/// 90 dias, pesquisáveis por ação, ator pseudonimizado, alvo e nomes dos campos alterados, sem valores, do mais recente
/// para o mais antigo.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class SearchTests
{
    private static readonly string[] ResultAttributes = ["occurredOn", "recordKind", "text", "vehicleId"];
    private static readonly string[] AuditFields = ["action", "actorId", "changedFields", "id", "occurredUtc", "targetId"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MembersFindOnlyTheDescriptiveFieldsOfTheirOwnGarage()
    {
        using var owner = await ApiActor.CreateAsync("search-fields");
        using var reader = await ApiActor.CreateAsync("search-fields-reader");
        using var stranger = await ApiActor.CreateAsync("search-fields-other");
        var garage = await CreateGarageAsync(owner, "Família Andrade");
        var otherGarage = await CreateGarageAsync(stranger, "Família Andrade Vizinha");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = await CreateVehicleAsync(owner, garage, "Fusca Azul", "Volkswagen", "Fusquinha", "ABC1D23", "12345678901", "9BWZZZ377VT004251");
        var otherCar = await CreateVehicleAsync(stranger, otherGarage, "Carro vizinho", "Fiat", "Uno", null, null, null);
        var expense = await PostAsync(owner, $"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-03-15", category = "other", description = "Estacionamento no shopping", amountMinor = 12_345 });
        await PostAsync(stranger, $"api/v1/garages/{otherGarage}/expenses",
            new { vehicleId = otherCar, spentOn = "2026-03-15", category = "other", description = "Estacionamento vizinho", amountMinor = 999 });
        var fuel = await PostAsync(owner, $"api/v1/garages/{garage}/fuel-records",
            new { vehicleId = car, occurredOn = "2026-03-10", odometerKm = 10_000, volumeMl = 30_000, amountMinor = 18_000, fuel = "gasoline", fullTank = true, station = "Posto Ipiranga Centro", historicalReason = (string?)null });
        var maintenance = await PostAsync(owner, $"api/v1/garages/{garage}/maintenance",
            new { vehicleId = car, kind = "preventive", description = "Troca de óleo e filtro", completedOn = "2026-03-20", odometerKm = 10_200, planId = (Guid?)null });
        var plan = await PostAsync(owner, $"api/v1/garages/{garage}/plans",
            new { vehicleId = car, title = "Revisão anual", dueOn = "2027-03-20", dueKm = (int?)null, intervalMonths = 12, intervalKm = (int?)null, state = "active" });
        var commitment = await PostAsync(owner, $"api/v1/garages/{garage}/commitments",
            new { vehicleId = car, title = "Seguro obrigatório", kind = "insurance", dueOn = "2027-01-10", dueKm = (int?)null, intervalMonths = (int?)null, intervalKm = (int?)null, state = "active" });
        var upload = await DocumentTests.UploadAsync(owner, garage, "expense", expense.Id, SyntheticFiles.Pdf("busca"), "comprovante-sigiloso.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Created, upload.Status);

        // Cada campo permitido localiza o seu registro, com o tipo, o texto descritivo, a data e o veículo.
        foreach (var (q, kind, id, text, occurredOn, vehicle) in new (string, string, Guid, string, string?, Guid?)[]
        {
            ("andrade", "garage", garage, "Família Andrade", null, null),
            ("volkswagen", "vehicle", car, "Fusca Azul Volkswagen Fusquinha", null, car),
            ("fusquinha", "vehicle", car, "Fusca Azul Volkswagen Fusquinha", null, car),
            ("estacionamento", "expense", expense.Id, "Estacionamento no shopping", "2026-03-15", car),
            ("ipiranga", "fuel", fuel.Id, "Posto Ipiranga Centro", "2026-03-10", car),
            ("filtro", "maintenance", maintenance.Id, "Troca de óleo e filtro", "2026-03-20", car),
            ("anual", "plan", plan.Id, "Revisão anual", null, car),
            ("obrigatório", "commitment", commitment.Id, "Seguro obrigatório", null, car),
        })
        {
            // O posto também está na descrição da despesa derivada ("Abastecimento em ..."), que é campo permitido.
            var found = await SearchAsync(reader, garage, q);
            Assert.Equal(kind == "fuel" ? 2 : 1, found.Length);
            var item = Assert.Single(found, hit => hit.GetProperty("attributes").GetProperty("recordKind").GetString() == kind);
            AssertResourceShape(item, "searchResult", ResultAttributes);
            var attributes = item.GetProperty("attributes");
            Assert.Equal((id, kind, text, occurredOn, vehicle),
                (item.GetProperty("id").GetGuid(), attributes.GetProperty("recordKind").GetString(), attributes.GetProperty("text").GetString(),
                    attributes.GetProperty("occurredOn").ValueKind == JsonValueKind.Null ? null : attributes.GetProperty("occurredOn").GetString(),
                    attributes.GetProperty("vehicleId").ValueKind == JsonValueKind.Null ? (Guid?)null : attributes.GetProperty("vehicleId").GetGuid()));
        }

        // Caixa, acentos e radicais em português.
        Assert.Equal(maintenance.Id, Assert.Single(await SearchAsync(owner, garage, "ÓLEO")).GetProperty("id").GetGuid());
        Assert.Equal(maintenance.Id, Assert.Single(await SearchAsync(owner, garage, "oleo")).GetProperty("id").GetGuid());
        Assert.Equal(plan.Id, Assert.Single(await SearchAsync(owner, garage, "revisao")).GetProperty("id").GetGuid());
        Assert.Equal(expense.Id, Assert.Single(await SearchAsync(owner, garage, "estacionamentos")).GetProperty("id").GetGuid());

        // Sintaxe web: frase, OR e exclusão.
        Assert.Equal(maintenance.Id, Assert.Single(await SearchAsync(owner, garage, "\"troca de óleo\"")).GetProperty("id").GetGuid());
        Assert.Empty(await SearchAsync(owner, garage, "\"óleo de troca\""));
        Assert.Equal(new[] { commitment.Id, maintenance.Id }.Order(), (await SearchAsync(owner, garage, "óleo OR seguro")).Select(item => item.GetProperty("id").GetGuid()).Order());
        Assert.Empty(await SearchAsync(owner, garage, "estacionamento -shopping"));
        Assert.Single(await SearchAsync(owner, garage, "estacionamento -centro"));

        // Campos excluídos não localizam e não aparecem: placa, Renavam, chassi, valores, comprovante, categoria e tipo.
        foreach (var q in new[] { "ABC1D23", "abc1d23", "12345678901", "9BWZZZ377VT004251", "12345", "123,45", "18000", "sigiloso", "comprovante", "gasoline", "insurance", "preventive", "other" })
        {
            var response = await owner.GetAsync(SearchPath(garage, q));
            Assert.Empty(Items(response));
        }

        var everything = await owner.GetAsync(SearchPath(garage, "andrade OR fusca OR estacionamento OR ipiranga OR óleo OR revisão OR seguro"));
        Assert.Equal(8, Items(everything).Length);
        foreach (var hidden in new[] { "ABC1D23", "12345678901", "9BWZZZ377VT004251", "12345", "sigiloso", "storage" })
        {
            Assert.DoesNotContain(hidden, everything.Body, StringComparison.OrdinalIgnoreCase);
        }

        // Isolamento: os mesmos termos da outra garagem nunca aparecem; consulta direta de outra garagem é 404.
        Assert.DoesNotContain("vizinho", everything.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await SearchAsync(owner, garage, "estacionamento"));
        AssertProblem(await owner.GetAsync(SearchPath(otherGarage, "estacionamento")), HttpStatusCode.NotFound);
        AssertProblem(await stranger.GetAsync(SearchPath(garage, "estacionamento")), HttpStatusCode.NotFound);

        // Membership revalidada a cada consulta.
        await RevokeMemberAsync(owner, garage, reader.UserId);
        AssertProblem(await reader.GetAsync(SearchPath(garage, "estacionamento")), HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task QueriesAreValidatedAndHostileInputIsOnlyText()
    {
        using var owner = await ApiActor.CreateAsync("search-input");
        var garage = await CreateGarageAsync(owner, "Família Entrada");
        var car = await CreateVehicleAsync(owner, garage, "Carro", "Marca", "Modelo", null, null, null);
        await PostAsync(owner, $"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-03-15", category = "other", description = "Lavagem completa", amountMinor = 5_000 });

        foreach (var path in new[]
        {
            $"api/v1/garages/{garage}/search",
            $"api/v1/garages/{garage}/search?q=",
            $"api/v1/garages/{garage}/search?q=%20%20",
            $"api/v1/garages/{garage}/search?q={new string('a', 201)}",
            $"api/v1/garages/{garage}/search?q=de",
            $"api/v1/garages/{garage}/search?q=%22%22%20-",
            $"api/v1/garages/{garage}/search?q=lavagem&q=carro",
            $"api/v1/garages/{garage}/search?q=lavagem&limit=0",
            $"api/v1/garages/{garage}/search?q=lavagem&limit=101",
            $"api/v1/garages/{garage}/search?q=lavagem&limit=abc",
            $"api/v1/garages/{garage}/search?q=lavagem&cursor=bad",
            $"api/v1/garages/{garage}/search?q=lavagem&extra=1",
        })
        {
            AssertProblem(await owner.GetAsync(path), HttpStatusCode.BadRequest);
        }

        Assert.Single(await SearchAsync(owner, garage, new string('a', 189) + " OR lavagem"));
        foreach (var hostile in new[] { "'; DROP TABLE garagemotor.expenses; --", "lavagem') OR ('1'='1", "lavagem & !carro | x:*", "<script>alert(1)</script>", "\\x00 lavagem" })
        {
            var response = await owner.GetAsync(SearchPath(garage, hostile));
            Assert.True(response.Status is HttpStatusCode.OK or HttpStatusCode.BadRequest, hostile);
            Assert.Equal(response.Status == HttpStatusCode.OK ? "application/json" : "application/problem+json", response.MediaType);
        }

        Assert.Single(await SearchAsync(owner, garage, "lavagem"));
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor.expenses WHERE garage_id = @g", ("g", garage)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PagesAreStableCompleteAndTheCursorIsBoundToGarageAndQuery()
    {
        using var owner = await ApiActor.CreateAsync("search-pages");
        var garage = await CreateGarageAsync(owner, "Família Páginas");
        var otherGarage = await CreateGarageAsync(owner, "Família Páginas Dois");
        var car = await CreateVehicleAsync(owner, garage, "Carro", "Marca", "Modelo", null, null, null);
        var created = new List<Guid>();
        for (var index = 0; index < 7; index++)
        {
            var description = index % 2 == 0 ? $"Pedágio da rodovia {index}" : $"Pedágio pedágio da rodovia {index}";
            created.Add((await PostAsync(owner, $"api/v1/garages/{garage}/expenses",
                new { vehicleId = car, spentOn = $"2026-0{1 + (index % 6)}-1{index}", category = "other", description, amountMinor = 100 + index })).Id);
        }

        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var response = await owner.GetAsync(SearchPath(garage, "pedágio", 3, cursor));
            var page = Items(response);
            Assert.True(page.Length <= 3);
            seen.AddRange(page.Select(item => item.GetProperty("id").GetGuid()));
            var next = response.Json.GetProperty("nextCursor");
            cursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
            if (cursor is not null)
            {
                AssertProblem(await owner.GetAsync(SearchPath(garage, "rodovia", 3, cursor)), HttpStatusCode.BadRequest);
                AssertProblem(await owner.GetAsync(SearchPath(otherGarage, "pedágio", 3, cursor)), HttpStatusCode.BadRequest);
            }

            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(created.Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());

        // Mais relevantes primeiro (o termo repetido), e a mesma consulta devolve sempre a mesma ordem.
        var all = (await SearchAsync(owner, garage, "pedágio")).Select(item => item.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(seen, all);
        Assert.Equal(all, (await SearchAsync(owner, garage, "pedágio")).Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(created.Where((_, index) => index % 2 == 1).Order(), all.Take(3).Order());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AuditSearchIsForTheActiveOwnerOnlyAndNeverReturnsValues()
    {
        using var owner = await ApiActor.CreateAsync("search-audit");
        using var editor = await ApiActor.CreateAsync("search-audit-editor");
        using var reader = await ApiActor.CreateAsync("search-audit-reader");
        using var stranger = await ApiActor.CreateAsync("search-audit-other");
        var garage = await CreateGarageAsync(owner, "Família Auditoria");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = await CreateVehicleAsync(owner, garage, "Carro", "Marca", "Modelo", "XYZ9K87", null, null);
        var expense = await PostAsync(editor, $"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-03-15", category = "other", description = "Estacionamento sigiloso", amountMinor = 4_321 });
        var updated = await editor.PutAsync($"api/v1/garages/{garage}/expenses/{expense.Id}",
            new { vehicleId = car, spentOn = "2026-03-15", category = "other", description = "Estacionamento corrigido", amountMinor = 4_322 }, expense.Version);
        Assert.Equal(HttpStatusCode.OK, updated.Status);

        var created = await AuditAsync(owner, garage, "createExpense");
        var event_ = Assert.Single(created);
        Assert.Equal(AuditFields, event_.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("createExpense", expense.Id.ToString("D")), (event_.GetProperty("action").GetString(), event_.GetProperty("targetId").GetString()));
        Assert.Matches("^[a-f0-9]{64}$", event_.GetProperty("actorId").GetString()!);
        Assert.Contains("amountMinor", event_.GetProperty("changedFields").EnumerateArray().Select(field => field.GetString()));

        // Pelos nomes dos campos alterados, pelo alvo e pelo ator pseudonimizado; mais recente primeiro.
        var byField = await AuditAsync(owner, garage, "description");
        Assert.Equal(["updateExpense", "createExpense"], byField.Select(item => item.GetProperty("action").GetString()));
        Assert.Equal(2, (await AuditAsync(owner, garage, expense.Id.ToString("D"))).Length);
        var actor = event_.GetProperty("actorId").GetString()!;
        Assert.All(await AuditAsync(owner, garage, actor), item => Assert.Equal(actor, item.GetProperty("actorId").GetString()));

        // Valores não são indexados nem devolvidos.
        foreach (var q in new[] { "sigiloso", "corrigido", "4321", "XYZ9K87", editor.Email })
        {
            Assert.Empty(await AuditAsync(owner, garage, q));
        }

        var page = await owner.GetAsync(AuditPath(garage, "createExpense OR updateExpense"));
        foreach (var hidden in new[] { "sigiloso", "corrigido", "4321", "XYZ9K87", editor.Email, "trace" })
        {
            Assert.DoesNotContain(hidden, page.Body, StringComparison.OrdinalIgnoreCase);
        }

        // Retenção de 90 dias: evento mais antigo não aparece.
        await InsertOldAuditAsync(garage, "retentionProbe");
        Assert.Empty(await AuditAsync(owner, garage, "retentionProbe"));

        // Somente owner ativo; outros papéis 403 e não membro 404.
        AssertProblem(await editor.GetAsync(AuditPath(garage, "createExpense")), HttpStatusCode.Forbidden);
        AssertProblem(await reader.GetAsync(AuditPath(garage, "createExpense")), HttpStatusCode.Forbidden);
        AssertProblem(await stranger.GetAsync(AuditPath(garage, "createExpense")), HttpStatusCode.NotFound);
        AssertProblem(await owner.GetAsync(AuditPath(garage, "\"\" -")), HttpStatusCode.BadRequest);

        // Paginação do mais recente para o mais antigo, sem repetição.
        var first = await owner.GetAsync(AuditPath(garage, "createExpense OR updateExpense", 1));
        var firstItems = Items(first);
        Assert.Single(firstItems);
        var second = await owner.GetAsync(AuditPath(garage, "createExpense OR updateExpense", 1, first.Json.GetProperty("nextCursor").GetString()));
        var secondItems = Items(second);
        Assert.Single(secondItems);
        Assert.Equal(JsonValueKind.Null, second.Json.GetProperty("nextCursor").ValueKind);
        var times = firstItems.Concat(secondItems).Select(item => item.GetProperty("occurredUtc").GetDateTimeOffset()).ToArray();
        Assert.Equal(times.OrderDescending(), times);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GinIndexesCoverEveryPartitionUseOnlyAllowedFieldsAndNeedNoExtension()
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();

        // Cada relação pesquisável tem índice GIN sobre o documento de busca; nas particionadas, em todas as filhas.
        foreach (var table in new[] { "garages", "vehicles", "expenses", "fuel_records", "maintenance", "maintenance_plans", "commitments", "audit_events" })
        {
            var relations = await ListAsync(connection,
                "SELECT c.oid::regclass::text FROM pg_class c WHERE c.oid = @t::regclass OR c.oid IN (SELECT inhrelid FROM pg_inherits WHERE inhparent = @t::regclass)",
                ("t", $"garagemotor.{table}"));
            Assert.NotEmpty(relations);
            foreach (var relation in relations)
            {
                var definitions = await ListAsync(connection,
                    "SELECT pg_get_indexdef(i.indexrelid) FROM pg_index i JOIN pg_class x ON x.oid = i.indexrelid JOIN pg_am a ON a.oid = x.relam WHERE i.indrelid = @r::regclass AND a.amname = 'gin'",
                    ("r", relation));
                var definition = Assert.Single(definitions, item => item.Contains("search_document", StringComparison.Ordinal));
                foreach (var excluded in new[] { "plate", "renavam", "chassis", "amount", "original_name", "storage_key", "trace_id", "volume", "odometer" })
                {
                    Assert.DoesNotContain(excluded, definition, StringComparison.Ordinal);
                }
            }
        }

        // O planner consegue usar os índices: a expressão consultada é a mesma indexada.
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync();
        }

        foreach (var (table, document) in new[]
        {
            ("expenses", "garagemotor.search_document(description)"),
            ("audit_events", "garagemotor.audit_search_document(action, actor_id, target_id, changed_fields)"),
        })
        {
            var plan = string.Join('\n', await ListAsync(connection,
                $"EXPLAIN SELECT 1 FROM garagemotor.{table} WHERE {document} @@ garagemotor.search_query('{(table == "audit_events" ? "simple" : "portuguese")}', 'teste')"));
            Assert.Contains("Bitmap Index Scan", plan, StringComparison.Ordinal);
        }

        Assert.Equal(["plpgsql"], await ListAsync(connection, "SELECT extname::text FROM pg_extension ORDER BY 1"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationIsIdempotent()
    {
        string? path = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null && path is null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "GarageMotor.Api", "Migrations", "009_search_indexes.sql");
            path = File.Exists(candidate) ? candidate : null;
        }

        var sql = await File.ReadAllTextAsync(path ?? throw new FileNotFoundException("009_search_indexes.sql"));
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(["audit_search_document", "search_document", "search_normalize", "search_query"],
            await ListAsync(connection, "SELECT p.proname::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'garagemotor' AND p.proname LIKE '%search%' AND p.provolatile = 'i' ORDER BY 1"));
    }

    internal static string SearchPath(Guid garage, string q, int? limit = null, string? cursor = null) =>
        $"api/v1/garages/{garage}/search?q={Uri.EscapeDataString(q)}{(limit is null ? string.Empty : $"&limit={limit}")}{(cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}")}";

    internal static string AuditPath(Guid garage, string q, int? limit = null, string? cursor = null) =>
        $"api/v1/garages/{garage}/audit/search?q={Uri.EscapeDataString(q)}{(limit is null ? string.Empty : $"&limit={limit}")}{(cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}")}";

    private static async Task<JsonElement[]> SearchAsync(ApiActor actor, Guid garage, string q) => Items(await actor.GetAsync(SearchPath(garage, q)));

    private static async Task<JsonElement[]> AuditAsync(ApiActor actor, Guid garage, string q)
    {
        var response = await actor.GetAsync(AuditPath(garage, q));
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal(["items", "nextCursor"], response.Json.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        return [.. response.Json.GetProperty("items").EnumerateArray()];
    }

    private static async Task<ApiResponse> PostAsync(ApiActor actor, string path, object body)
    {
        var response = await actor.PostAsync(path, body, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response;
    }

    private static async Task<Guid> CreateVehicleAsync(ApiActor owner, Guid garage, string label, string brand, string model, string? plate, string? renavam, string? chassis)
    {
        var response = await owner.PostAsync($"api/v1/garages/{garage}/vehicles",
            new { label, kind = "car", brand, model, year = 2020, fuel = "flex", plate, renavam, chassis, state = "active" }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Id;
    }

    private static async Task InsertOldAuditAsync(Guid garage, string action)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO garagemotor.audit_events (garage_id, occurred_utc, actor_id, action, target_id, changed_fields) VALUES (@g, clock_timestamp() - interval '91 days', repeat('a', 64), @action, NULL, ARRAY['state']::varchar(100)[])",
            connection);
        command.Parameters.AddWithValue("g", garage);
        command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
