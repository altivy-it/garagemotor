using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Tests.Documents;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Operations;

/// <summary>
/// US6 (FR-013, FR-021–FR-024, FR-027, SC-004, SC-006, SC-008) pela borda HTTPS real, com PostgreSQL real e o volume
/// privado da API. Escritos antes de T062/T063: devem falhar enquanto exportação e exclusão não existirem. Decisões:
/// <list type="bullet">
/// <item>`createExport` exige owner e Idempotency-Key, não tem corpo e devolve 202 com o recurso `export` (`pending`,
/// `expiresUtc = createdUtc + 24 h`, `sha256` nulo até ficar pronto). Replay devolve o mesmo recurso; outra role é 403,
/// fora da garagem 404, e acesso perdido impede o replay.</item>
/// <item>`getExport` e `downloadExport` exigem o owner atual que pediu a exportação. Pronto, o download é `application/zip`
/// com `attachment`, `nosniff` e `no-store`, e o SHA-256 dos bytes é o do recurso. O ZIP traz `manifest.json` com o
/// SHA-256 de cada arquivo, os recursos públicos da garagem em `data/` e os comprovantes em `attachments/`; nunca senhas,
/// tokens, códigos, chaves de armazenamento, e-mails ou o catálogo operacional. Antes de pronto, download é 409;
/// expirado, `getExport` mostra `expired` e o download é 410.</item>
/// <item>`requestGarageDeletion` (`DELETE /garages/{id}`) exige owner (403 para os demais) e If-Match (400 sem, 409
/// divergente) e responde 202 sem corpo. O pedido é registrado uma única vez em `garagemotor_ops.deletion_authority` com
/// prazo absoluto de 30 dias; a garagem some para todos os membros (404) e novas escritas são recusadas. O worker remove
/// dados ativos, recibos, auditoria, exportações e arquivos só dessa garagem e marca o pedido como concluído.</item>
/// <item>O catálogo de cópias gerenciadas aplica o prazo mais restritivo: cópias anteriores ao pedido e criadas depois
/// dele, se contêm a garagem, vencem no prazo do pedido; cópia de outra garagem mantém a própria expiração.</item>
/// <item>Durante a pausa de manutenção pedida pela ferramenta de backup, mutações respondem 503 com Retry-After e
/// leituras continuam; ao liberar, a escrita volta.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class RecoveryTests
{
    private static readonly string[] ExportAttributes = ["createdUtc", "expiresUtc", "sha256", "state"];
    private static readonly TimeSpan WorkerWait = TimeSpan.FromSeconds(90);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExportIsIdempotentOwnerOnlyAndContainsTheGarageWithoutCredentials()
    {
        using var owner = await ApiActor.CreateAsync("export-owner");
        using var editor = await ApiActor.CreateAsync("export-editor");
        using var reader = await ApiActor.CreateAsync("export-reader");
        using var stranger = await ApiActor.CreateAsync("export-stranger");
        var garage = await CreateGarageAsync(owner, "Família Exportação");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await owner.PostAsync($"api/v1/garages/{garage}/vehicles",
            new { label = "Carro exportado", kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "flex", plate = "ABC1D23", renavam = (string?)null, chassis = (string?)null, state = "active" },
            Guid.NewGuid())).Id;
        var expense = await DocumentTests.CreateExpenseAsync(owner, garage, car, "2026-03-15");
        var pdf = SyntheticFiles.Pdf("exportacao");
        Assert.Equal(HttpStatusCode.Created, (await DocumentTests.UploadAsync(owner, garage, "expense", expense, pdf, "recibo.pdf", "application/pdf")).Status);

        foreach (var member in new[] { editor, reader })
        {
            AssertProblem(await member.PostAsync(ExportsPath(garage), null, Guid.NewGuid()), HttpStatusCode.Forbidden);
        }

        AssertProblem(await stranger.PostAsync(ExportsPath(garage), null, Guid.NewGuid()), HttpStatusCode.NotFound);
        AssertProblem(await owner.PostAsync(ExportsPath(garage), null), HttpStatusCode.BadRequest);

        var key = Guid.NewGuid();
        var created = await owner.PostAsync(ExportsPath(garage), null, key);
        AssertResource(created, HttpStatusCode.Accepted, "export", ExportAttributes);
        Assert.Equal("pending", created.Attribute("state"));
        Assert.Equal(JsonValueKind.Null, created.Json.GetProperty("attributes").GetProperty("sha256").ValueKind);
        var createdUtc = created.Json.GetProperty("attributes").GetProperty("createdUtc").GetDateTimeOffset();
        Assert.Equal(createdUtc.AddHours(24), created.Json.GetProperty("attributes").GetProperty("expiresUtc").GetDateTimeOffset());

        var replay = await owner.PostAsync(ExportsPath(garage), null, key);
        Assert.Equal(HttpStatusCode.Accepted, replay.Status);
        Assert.Equal(created.Id, replay.Id);
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor.exports WHERE garage_id = @g", ("g", garage)));

        foreach (var member in new[] { editor, reader })
        {
            AssertProblem(await member.GetAsync(ExportPath(garage, created.Id)), HttpStatusCode.Forbidden);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.DownloadAsync(DownloadPath(garage, created.Id))).Status);
        }

        AssertProblem(await stranger.GetAsync(ExportPath(garage, created.Id)), HttpStatusCode.NotFound);

        var ready = await WaitForExportAsync(owner, garage, created.Id, "ready");
        AssertResource(ready, HttpStatusCode.OK, "export", ExportAttributes);
        var sha = ready.Attribute("sha256");
        Assert.Matches("^[a-f0-9]{64}$", sha);

        var download = await owner.DownloadAsync(DownloadPath(garage, created.Id));
        Assert.Equal(HttpStatusCode.OK, download.Status);
        Assert.Equal("application/zip", download.MediaType);
        Assert.Equal("attachment", download.Disposition?.DispositionType);
        Assert.Equal("nosniff", download.NoSniff);
        Assert.Contains("no-store", download.CacheControl, StringComparison.Ordinal);
        Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(download.Body)));

        using var archive = new ZipArchive(new MemoryStream(download.Body), ZipArchiveMode.Read);
        var entries = archive.Entries.ToDictionary(entry => entry.FullName, ReadEntry, StringComparer.Ordinal);
        Assert.All(entries.Keys, name => Assert.DoesNotContain("..", name, StringComparison.Ordinal));
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.Equal("garagemotor-export", manifest.RootElement.GetProperty("format").GetString());
        Assert.Equal(garage, manifest.RootElement.GetProperty("garageId").GetGuid());
        var listed = manifest.RootElement.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(entries.Keys.Where(name => name != "manifest.json").Order(StringComparer.Ordinal), listed.Select(file => file.GetProperty("path").GetString()!).Order(StringComparer.Ordinal));
        foreach (var file in listed)
        {
            var bytes = entries[file.GetProperty("path").GetString()!];
            Assert.Equal(file.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal(file.GetProperty("sizeBytes").GetInt64(), bytes.LongLength);
        }

        Assert.Equal(garage, JsonDocument.Parse(entries["data/garage.json"]).RootElement.GetProperty("id").GetGuid());
        var vehicles = JsonDocument.Parse(entries["data/vehicles.json"]).RootElement.GetProperty("items");
        Assert.Equal("ABC1D23", vehicles[0].GetProperty("attributes").GetProperty("plate").GetString());
        Assert.Equal(3, JsonDocument.Parse(entries["data/members.json"]).RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(expense, JsonDocument.Parse(entries["data/expenses.json"]).RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
        var attachment = JsonDocument.Parse(entries["data/attachments.json"]).RootElement.GetProperty("items")[0];
        Assert.Equal(pdf, entries[$"attachments/{attachment.GetProperty("id").GetGuid():D}.pdf"]);
        foreach (var name in new[] { "data/fuel-records.json", "data/charging-sessions.json", "data/electricity-tariffs.json", "data/maintenance.json", "data/plans.json", "data/commitments.json" })
        {
            Assert.True(entries.ContainsKey(name), name);
        }

        var text = string.Join('\n', entries.Values.Select(bytes => Encoding.UTF8.GetString(bytes)));
        foreach (var forbidden in new[] { owner.Email, editor.Email, "password", "token", "code_hash", "storage", "garagemotor_ops", "location", "csrf" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExportRequiresTheCurrentRequestingOwnerAndExpiresAfter24Hours()
    {
        using var owner = await ApiActor.CreateAsync("export-transfer");
        using var heir = await ApiActor.CreateAsync("export-heir");
        var garage = await CreateGarageAsync(owner, "Família Herança");
        await AddMemberAsync(owner, garage, heir, "editor");
        var key = Guid.NewGuid();
        var created = await owner.PostAsync(ExportsPath(garage), null, key);
        Assert.Equal(HttpStatusCode.Accepted, created.Status);
        await WaitForExportAsync(owner, garage, created.Id, "ready");

        // Exportação ainda em processamento (linha `running` recente, que o worker não reivindica) não é baixada.
        var running = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO garagemotor.exports (export_id, garage_id, requested_by_user_id, state, created_utc, expires_utc, started_utc)
            SELECT @id, @g, @u, 'running', t, t + interval '24 hours', t FROM (SELECT clock_timestamp() AS t) now
            """,
            ("id", running), ("g", garage), ("u", owner.UserId));
        Assert.Equal("running", (await owner.GetAsync(ExportPath(garage, running))).Attribute("state"));
        AssertProblem(await owner.GetAsync(DownloadPath(garage, running)), HttpStatusCode.Conflict);
        await ExecuteAsync("UPDATE garagemotor.exports SET state = 'failed' WHERE export_id = @id", ("id", running));

        var version = (await owner.GetAsync($"api/v1/garages/{garage}")).Version;
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = heir.UserId }, ifMatch: version)).Status);

        // O antigo owner perde exportação e replay; o novo owner não recebe a exportação pedida por outra pessoa.
        AssertProblem(await owner.GetAsync(ExportPath(garage, created.Id)), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.DownloadAsync(DownloadPath(garage, created.Id))).Status);
        AssertProblem(await owner.PostAsync(ExportsPath(garage), null, key), HttpStatusCode.Forbidden);
        AssertProblem(await heir.GetAsync(ExportPath(garage, created.Id)), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, (await heir.DownloadAsync(DownloadPath(garage, created.Id))).Status);
        Assert.Equal(2L, await GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor.exports WHERE garage_id = @g", ("g", garage)));

        var own = await heir.PostAsync(ExportsPath(garage), null, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Accepted, own.Status);
        await WaitForExportAsync(heir, garage, own.Id, "ready");
        await ExecuteAsync(
            "UPDATE garagemotor.exports SET created_utc = created_utc - interval '25 hours', expires_utc = expires_utc - interval '25 hours' WHERE export_id = @id",
            ("id", own.Id));
        var expired = await heir.GetAsync(ExportPath(garage, own.Id));
        Assert.Equal("expired", expired.Attribute("state"));
        Assert.Equal(JsonValueKind.Null, expired.Json.GetProperty("attributes").GetProperty("sha256").ValueKind);
        AssertProblem(await heir.GetAsync(DownloadPath(garage, own.Id)), HttpStatusCode.Gone);
        await WaitUntilAsync(async () => await GarageDatabase.ScalarAsync<string>(
            "SELECT state FROM garagemotor.exports WHERE export_id = @id AND storage_key IS NULL", ("id", own.Id)) == "expired");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GarageDeletionRequiresOwnerAndIfMatchAndAnswers202WithAFixedDeadline()
    {
        using var owner = await ApiActor.CreateAsync("delete-owner");
        using var editor = await ApiActor.CreateAsync("delete-editor");
        using var reader = await ApiActor.CreateAsync("delete-reader");
        var garage = await CreateGarageAsync(owner, "Família Exclusão");
        var kept = await CreateGarageAsync(owner, "Família Mantida");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var version = (await owner.GetAsync($"api/v1/garages/{garage}")).Version;

        foreach (var member in new[] { editor, reader })
        {
            AssertProblem(await member.DeleteAsync($"api/v1/garages/{garage}", version), HttpStatusCode.Forbidden);
        }

        AssertProblem(await owner.DeleteAsync($"api/v1/garages/{garage}"), HttpStatusCode.BadRequest);
        AssertProblem(await owner.DeleteAsync($"api/v1/garages/{garage}", version + 1), HttpStatusCode.Conflict);
        Assert.Equal(0L, await AuthorityCountAsync(garage));

        var before = DateTimeOffset.UtcNow;
        var accepted = await owner.DeleteAsync($"api/v1/garages/{garage}", version);
        Assert.Equal(HttpStatusCode.Accepted, accepted.Status);
        Assert.Equal(string.Empty, accepted.Body);
        var (requested, deadline) = await AuthorityAsync(garage);
        Assert.InRange(requested, before.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(requested.AddDays(30), deadline);

        // A garagem some para todos os membros e não aceita novas escritas nem um segundo pedido.
        foreach (var member in new[] { owner, editor, reader })
        {
            AssertProblem(await member.GetAsync($"api/v1/garages/{garage}"), HttpStatusCode.NotFound);
            Assert.DoesNotContain(Items(await member.GetAsync("api/v1/garages")), item => item.GetProperty("id").GetGuid() == garage);
        }

        AssertProblem(await owner.DeleteAsync($"api/v1/garages/{garage}", version + 1), HttpStatusCode.NotFound);
        AssertProblem(await editor.PostAsync($"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-03-15", category = "other", description = "Depois do pedido", amountMinor = 100 }, Guid.NewGuid()), HttpStatusCode.NotFound);
        AssertProblem(await owner.PostAsync(ExportsPath(garage), null, Guid.NewGuid()), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"api/v1/garages/{kept}")).Status);

        await WaitUntilAsync(async () => await GarageDatabase.ScalarAsync<string>(
            "SELECT state FROM garagemotor_ops.deletion_authority WHERE garage_id = @g", ("g", garage)) == "completed");
        var (requestedAfter, deadlineAfter) = await AuthorityAsync(garage);
        Assert.Equal((requested, deadline), (requestedAfter, deadlineAfter));
        Assert.Equal(1L, await AuthorityCountAsync(garage));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletionRemovesActiveDataReceiptsAuditAndFilesOfOnlyThatGarage()
    {
        using var owner = await ApiActor.CreateAsync("delete-data");
        var doomed = await CreateGarageAsync(owner, "Família Removida");
        var kept = await CreateGarageAsync(owner, "Família Preservada");
        var keptAttachment = Guid.Empty;
        var keptPdf = SyntheticFiles.Pdf("preservada");
        foreach (var garage in new[] { doomed, kept })
        {
            var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
            var expense = await DocumentTests.CreateExpenseAsync(owner, garage, car, "2026-03-15");
            await DocumentTests.CreateMaintenanceAsync(owner, garage, car);
            var upload = await DocumentTests.UploadAsync(owner, garage, "expense", expense, garage == kept ? keptPdf : SyntheticFiles.Pdf("removida"), "recibo.pdf", "application/pdf");
            Assert.Equal(HttpStatusCode.Created, upload.Status);
            if (garage == kept)
            {
                keptAttachment = upload.Id;
            }

            var export = await owner.PostAsync(ExportsPath(garage), null, Guid.NewGuid());
            await WaitForExportAsync(owner, garage, export.Id, "ready");
        }

        var tables = await GarageScopedTablesAsync();
        Assert.Contains("operation_receipts", tables);
        Assert.Contains("audit_events", tables);
        Assert.Contains("exports", tables);
        var keptCounts = await CountRowsAsync(tables, kept);
        var doomedCounts = await CountRowsAsync(tables, doomed);
        Assert.Equal((1L, 1L), (doomedCounts["attachments"], doomedCounts["exports"]));
        Assert.True(doomedCounts["operation_receipts"] > 0 && doomedCounts["audit_events"] > 0);

        var version = (await owner.GetAsync($"api/v1/garages/{doomed}")).Version;
        Assert.Equal(HttpStatusCode.Accepted, (await owner.DeleteAsync($"api/v1/garages/{doomed}", version)).Status);
        await WaitUntilAsync(async () => await GarageDatabase.ScalarAsync<string>(
            "SELECT state FROM garagemotor_ops.deletion_authority WHERE garage_id = @g", ("g", doomed)) == "completed");

        Assert.All(await CountRowsAsync(tables, doomed), count => Assert.Equal(0L, count.Value));
        Assert.Equal(keptCounts, await CountRowsAsync(tables, kept));
        var download = await owner.DownloadAsync(DocumentTests.ItemPath(kept, keptAttachment));
        Assert.Equal(HttpStatusCode.OK, download.Status);
        Assert.Equal(keptPdf, download.Body);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletionDeadlineIsTheEffectiveDeadlineOfEveryManagedCopyContainingTheGarage()
    {
        using var owner = await ApiActor.CreateAsync("delete-catalog");
        var doomed = await CreateGarageAsync(owner, "Família Catálogo");
        var other = await CreateGarageAsync(owner, "Família Outra Cópia");
        var now = DateTimeOffset.UtcNow;
        var before = Guid.NewGuid();
        var onlyOther = Guid.NewGuid();
        var during = Guid.NewGuid();
        try
        {
            await RegisterCopyAsync(before, now.AddDays(-1), now.AddDays(60), [doomed, other]);
            await RegisterCopyAsync(onlyOther, now.AddDays(-1), now.AddDays(60), [other]);
            Assert.Equal(now.AddDays(60), await EffectiveDeadlineAsync(before), TimeSpan.FromSeconds(1));

            var version = (await owner.GetAsync($"api/v1/garages/{doomed}")).Version;
            Assert.Equal(HttpStatusCode.Accepted, (await owner.DeleteAsync($"api/v1/garages/{doomed}", version)).Status);
            var (requested, deadline) = await AuthorityAsync(doomed);

            // Cópia criada durante o processamento herda o prazo original, sem reiniciar.
            await RegisterCopyAsync(during, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90), [doomed, other]);
            Assert.Equal(deadline, await EffectiveDeadlineAsync(before));
            Assert.Equal(deadline, await EffectiveDeadlineAsync(during));
            Assert.Equal(now.AddDays(60), await EffectiveDeadlineAsync(onlyOther), TimeSpan.FromSeconds(1));
            Assert.Equal((requested, deadline), await AuthorityAsync(doomed));
        }
        finally
        {
            await ExecuteAsync("DELETE FROM garagemotor_ops.backup_catalog WHERE backup_id = ANY(@ids)", ("ids", new[] { before, onlyOther, during }));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MaintenancePauseRefusesWritesWith503AndRetryAfterWhileReadsContinue()
    {
        using var owner = await ApiActor.CreateAsync("maintenance");
        var garage = await CreateGarageAsync(owner, "Família Manutenção");
        var token = Guid.NewGuid();
        try
        {
            await ExecuteAsync(
                "UPDATE garagemotor_ops.maintenance SET requested_token = @t, requested_utc = clock_timestamp(), acknowledged_token = NULL, acknowledged_utc = NULL",
                ("t", token));
            await WaitUntilAsync(async () => await GarageDatabase.ScalarAsync<Guid>("SELECT acknowledged_token FROM garagemotor_ops.maintenance") == token);

            var refused = await owner.PostAsync("api/v1/garages", new { name = "Durante a pausa", timezone = "America/Sao_Paulo" }, Guid.NewGuid());
            AssertProblem(refused, HttpStatusCode.ServiceUnavailable);
            Assert.False(string.IsNullOrWhiteSpace(refused.RetryAfter));
            AssertProblem(await owner.PostAsync(ExportsPath(garage), null, Guid.NewGuid()), HttpStatusCode.ServiceUnavailable);
            Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"api/v1/garages/{garage}")).Status);
        }
        finally
        {
            await ExecuteAsync("UPDATE garagemotor_ops.maintenance SET requested_token = NULL, requested_utc = NULL");
        }

        await WaitUntilAsync(async () =>
            (await owner.PostAsync("api/v1/garages", new { name = "Depois da pausa", timezone = "America/Sao_Paulo" }, Guid.NewGuid())).Status == HttpStatusCode.Created);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OfflineRecoveryRenewalRevokesPreviousCodesAndAUsedCodeIsRevoked()
    {
        const string password = "GarageMotor-Recovery-Renewal-2026!";
        await using var database = new Database(Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required."));
        var store = new IdentityStore(database);
        var email = $"renewal-{Guid.NewGuid():N}@example.test";
        var userId = await store.RegisterAccountAsync(email, "Renovação", password);
        try
        {
            var first = await store.RenewOfflineRecoveryCodesAsync(userId, password);
            var second = await store.RenewOfflineRecoveryCodesAsync(userId, password);
            Assert.Equal(10, first.Codes.Count);
            Assert.Equal(10, second.Codes.Count);
            Assert.Empty(first.Codes.Intersect(second.Codes, StringComparer.Ordinal));

            Assert.False(await store.ConfirmRecoveryAsync(email, first.Codes[0], "GarageMotor-Old-Batch-2026!"));
            Assert.True(await store.ConfirmRecoveryAsync(email, second.Codes[0], "GarageMotor-New-Password-2026!"));
            Assert.False(await store.ConfirmRecoveryAsync(email, second.Codes[0], "GarageMotor-Reused-Code-2026!"));
            Assert.True(store.VerifyPassword((await store.FindAccountByEmailAsync(email))!, "GarageMotor-New-Password-2026!"));
        }
        finally
        {
            await ExecuteAsync("DELETE FROM garagemotor.users WHERE user_id = @u", ("u", userId));
        }
    }

    internal static string ExportsPath(Guid garage) => $"api/v1/garages/{garage}/exports";

    internal static string ExportPath(Guid garage, Guid id) => $"{ExportsPath(garage)}/{id}";

    internal static string DownloadPath(Guid garage, Guid id) => $"{ExportPath(garage, id)}/download";

    internal static async Task<ApiResponse> WaitForExportAsync(ApiActor owner, Guid garage, Guid id, string state)
    {
        ApiResponse? last = null;
        await WaitUntilAsync(async () =>
        {
            last = await owner.GetAsync(ExportPath(garage, id));
            Assert.NotEqual("failed", last.Status == HttpStatusCode.OK ? last.Attribute("state") : null);
            return last.Status == HttpStatusCode.OK && last.Attribute("state") == state;
        });
        return last!;
    }

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + WorkerWait;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The API worker did not reach the expected state in time.");
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static Task<long> AuthorityCountAsync(Guid garage) =>
        GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor_ops.deletion_authority WHERE garage_id = @g", ("g", garage));

    private static async Task<(DateTimeOffset Requested, DateTimeOffset Deadline)> AuthorityAsync(Guid garage)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var command = dataSource.CreateCommand("SELECT requested_utc, deadline_utc FROM garagemotor_ops.deletion_authority WHERE garage_id = @g");
        command.Parameters.AddWithValue("g", garage);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetFieldValue<DateTimeOffset>(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task RegisterCopyAsync(Guid id, DateTimeOffset created, DateTimeOffset expires, Guid[] garages) => await ExecuteAsync(
        """
        INSERT INTO garagemotor_ops.backup_catalog (backup_id, created_utc, expires_utc, manifest_sha256, location_key, garage_ids, state, effective_deadline_utc)
        VALUES (@id, @created, @expires, @hash, @location, @garages, 'ready', @expires)
        """,
        ("id", id), ("created", created), ("expires", expires), ("hash", SHA256.HashData(id.ToByteArray())), ("location", $"test-{id:N}"), ("garages", garages));

    private static async Task<DateTimeOffset> EffectiveDeadlineAsync(Guid id)
    {
        var value = await GarageDatabase.ScalarAsync<DateTime>("SELECT effective_deadline_utc FROM garagemotor_ops.backup_catalog WHERE backup_id = @id", ("id", id));
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private static async Task<string[]> GarageScopedTablesAsync()
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var command = dataSource.CreateCommand(
            """
            SELECT c.relname FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'garage_id' AND NOT a.attisdropped
            WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            ORDER BY 1
            """);
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return [.. tables];
    }

    private static async Task<Dictionary<string, long>> CountRowsAsync(IEnumerable<string> tables, Guid garage)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            counts[table] = await GarageDatabase.ScalarAsync<long>($"SELECT count(*) FROM garagemotor.\"{table}\" WHERE garage_id = @g", ("g", garage));
        }

        return counts;
    }

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var command = dataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
