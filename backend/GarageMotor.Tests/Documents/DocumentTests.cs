using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Documents;

/// <summary>
/// US5 (FR-018–FR-020, FR-013, SC-003, SC-004) pela borda HTTPS real, com PostgreSQL real e o volume privado da API.
/// Escritos antes de T054/T055: devem falhar enquanto comprovantes não existirem. Decisões fixadas aqui:
/// <list type="bullet">
/// <item>`createAttachment` é multipart com exatamente `parentKind`, `parentId` e um `file`; outra parte, parte repetida
/// ou ausente é 400. Idempotency-Key obrigatória. Pai é despesa ou manutenção ativa da própria garagem, senão 422 sem
/// recibo. O tipo vem do conteúdo, que precisa concordar com o tipo declarado e com a extensão: PDF, JPEG ou PNG.
/// Tipo/extensão fora da lista é 415; conteúdo que não corresponde (ou vazio/truncado) é 422
/// `urn:garagemotor:problem:attachment-content`; acima de 10 MiB é 413. O sexto comprovante do mesmo pai é 422
/// `urn:garagemotor:problem:attachment-limit`, mesmo sob envios concorrentes.</item>
/// <item>O nome original é só metadado: componentes de caminho são descartados (`../../x.pdf` vira `x.pdf`) e nunca
/// formam o caminho físico; `storageKey` não aparece em resposta alguma.</item>
/// <item>`listAttachments` (`GET .../attachments?parentKind=&amp;parentId=`) lista os comprovantes não removidos do pai.
/// `downloadAttachment` exige membership a cada acesso e devolve os bytes exatos como `application/octet-stream`,
/// `Content-Disposition: attachment` com o nome original, `nosniff` e `no-store`. Reader consulta e baixa; escrita é
/// de owner/editor (403 para reader). Outra garagem: 404.</item>
/// <item>`deleteAttachment` exige If-Match (400 sem, 409 divergente), devolve 202 e marca `deleting`: o comprovante
/// some da lista, o download dá 404 e a vaga do limite é liberada.</item>
/// <item>Replay com a mesma chave e o mesmo arquivo devolve o mesmo recurso; arquivo diferente na mesma chave é 409;
/// após a revogação da membership, o replay dá 404 e nada é criado.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class DocumentTests
{
    internal static readonly string[] AttachmentAttributes =
        ["mediaType", "originalName", "parentDate", "parentId", "parentKind", "sha256", "sizeBytes", "state"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PdfJpegAndPngAreStoredAndDownloadedByteForByteAsPrivateAttachments()
    {
        using var owner = await ApiActor.CreateAsync("documents-types");
        var garage = await CreateGarageAsync(owner, "Família Comprovantes");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-03-15");

        var files = new (byte[] Content, string Name, string Type)[]
        {
            (SyntheticFiles.Pdf("tipos"), "Recibo março.pdf", "application/pdf"),
            (SyntheticFiles.Jpeg("tipos"), "foto da nota.JPG", "image/jpeg"),
            (SyntheticFiles.Png("tipos"), "comprovante.png", "image/png"),
        };
        var created = new List<ApiResponse>();
        foreach (var (content, name, type) in files)
        {
            var response = await UploadAsync(owner, garage, "expense", expense, content, name, type);
            AssertResource(response, HttpStatusCode.Created, "attachment", AttachmentAttributes);
            var attributes = response.Json.GetProperty("attributes");
            Assert.Equal(("expense", expense.ToString("D"), "2026-03-15", name, type, content.Length, Sha(content), "ready"),
                (attributes.GetProperty("parentKind").GetString(), attributes.GetProperty("parentId").GetString(), attributes.GetProperty("parentDate").GetString(),
                    attributes.GetProperty("originalName").GetString(), attributes.GetProperty("mediaType").GetString(), attributes.GetProperty("sizeBytes").GetInt32(),
                    attributes.GetProperty("sha256").GetString(), attributes.GetProperty("state").GetString()));
            Assert.DoesNotContain("storage", response.Body, StringComparison.OrdinalIgnoreCase);
            created.Add(response);
        }

        var listed = Items(await owner.GetAsync(ListPath(garage, "expense", expense)));
        Assert.Equal(created.Select(item => item.Id).Order(), listed.Select(item => item.GetProperty("id").GetGuid()).Order());
        Assert.All(listed, item => AssertResourceShape(item, "attachment", AttachmentAttributes));

        for (var index = 0; index < files.Length; index++)
        {
            var download = await owner.DownloadAsync(ItemPath(garage, created[index].Id));
            Assert.Equal(HttpStatusCode.OK, download.Status);
            Assert.Equal(files[index].Content, download.Body);
            Assert.Equal("application/octet-stream", download.MediaType);
            Assert.Equal("attachment", download.Disposition?.DispositionType);
            Assert.Equal(files[index].Name, download.Disposition?.FileNameStar ?? download.Disposition?.FileName?.Trim('"'));
            Assert.Equal("nosniff", download.NoSniff);
            Assert.Contains("no-store", download.CacheControl, StringComparison.Ordinal);
        }

        // Manutenção também é pai válido, sem data financeira.
        var maintenance = await CreateMaintenanceAsync(owner, garage, car);
        var onMaintenance = await UploadAsync(owner, garage, "maintenance", maintenance, SyntheticFiles.Pdf("oficina"), "oficina.pdf", "application/pdf");
        AssertResource(onMaintenance, HttpStatusCode.Created, "attachment", AttachmentAttributes);
        Assert.Equal(JsonValueKind.Null, onMaintenance.Json.GetProperty("attributes").GetProperty("parentDate").ValueKind);
        Assert.Single(Items(await owner.GetAsync(ListPath(garage, "maintenance", maintenance))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LimitsAreFiveFilesPerParentUnderConcurrencyAndTenMebibytesPerFile()
    {
        using var owner = await ApiActor.CreateAsync("documents-limits");
        var garage = await CreateGarageAsync(owner, "Família Limites");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var maintenance = await CreateMaintenanceAsync(owner, garage, car);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            UploadAsync(owner, garage, "maintenance", maintenance, SyntheticFiles.Pdf($"limite-{index}"), $"nota-{index}.pdf", "application/pdf")));
        Assert.Equal(5, attempts.Count(attempt => attempt.Status == HttpStatusCode.Created));
        Assert.All(attempts.Where(attempt => attempt.Status != HttpStatusCode.Created), attempt =>
        {
            AssertProblem(attempt, HttpStatusCode.UnprocessableEntity);
            Assert.Equal("urn:garagemotor:problem:attachment-limit", attempt.Json.GetProperty("type").GetString());
        });
        Assert.Equal(5, Items(await owner.GetAsync(ListPath(garage, "maintenance", maintenance))).Length);

        // Exatamente 10 MiB passa pelo gateway e pela API; um byte a mais é 413.
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-04-01");
        var largest = SyntheticFiles.Pdf("maior", SyntheticFiles.MaximumBytes);
        var accepted = await UploadAsync(owner, garage, "expense", expense, largest, "grande.pdf", "application/pdf");
        AssertResource(accepted, HttpStatusCode.Created, "attachment", AttachmentAttributes);
        Assert.Equal(largest, (await owner.DownloadAsync(ItemPath(garage, accepted.Id))).Body);
        AssertProblem(await UploadAsync(owner, garage, "expense", expense, SyntheticFiles.Pdf("demais", SyntheticFiles.MaximumBytes + 1), "demais.pdf", "application/pdf"),
            HttpStatusCode.RequestEntityTooLarge);
        Assert.Single(Items(await owner.GetAsync(ListPath(garage, "expense", expense))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InvalidTypeContentShapeAndMaliciousNamesAreRejectedOrNeutralized()
    {
        using var owner = await ApiActor.CreateAsync("documents-invalid");
        var garage = await CreateGarageAsync(owner, "Família Validação");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-03-15");
        var pdf = SyntheticFiles.Pdf("valido");

        AssertProblem(await UploadAsync(owner, garage, "expense", expense, pdf, "script.exe", "application/x-msdownload"), HttpStatusCode.UnsupportedMediaType);
        AssertProblem(await UploadAsync(owner, garage, "expense", expense, pdf, "pagina.html", "text/html"), HttpStatusCode.UnsupportedMediaType);
        AssertProblem(await UploadAsync(owner, garage, "expense", expense, pdf, "recibo.png", "image/png"), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await UploadAsync(owner, garage, "expense", expense, pdf, "recibo.pdf", "image/png"), HttpStatusCode.UnsupportedMediaType);
        foreach (var (content, name, type) in new (byte[], string, string)[]
        {
            (SyntheticFiles.Png("disfarce"), "recibo.pdf", "application/pdf"),
            ("<html><script>alert(1)</script></html>"u8.ToArray(), "recibo.pdf", "application/pdf"),
            (pdf[..^7], "truncado.pdf", "application/pdf"),
            (SyntheticFiles.Jpeg("cortado")[..^2], "cortada.jpg", "image/jpeg"),
            ([], "vazio.pdf", "application/pdf"),
        })
        {
            var rejected = await UploadAsync(owner, garage, "expense", expense, content, name, type);
            AssertProblem(rejected, HttpStatusCode.UnprocessableEntity);
            Assert.Equal("urn:garagemotor:problem:attachment-content", rejected.Json.GetProperty("type").GetString());
        }

        // Forma do multipart: partes ausentes, repetidas ou desconhecidas e campos inválidos são 400.
        var key = Guid.NewGuid();
        foreach (var form in new Func<MultipartFormDataContent>[]
        {
            () => SyntheticFiles.Form(null, expense, pdf),
            () => SyntheticFiles.Form("expense", null, pdf),
            () => SyntheticFiles.Form("expense", expense, null),
            () => SyntheticFiles.Form("vehicle", expense, pdf),
            () => WithExtra(SyntheticFiles.Form("expense", expense, pdf), "storageKey", "../../etc/passwd"),
            () => WithExtra(SyntheticFiles.Form("expense", expense, pdf), "parentKind", "expense"),
            () => WithSecondFile(SyntheticFiles.Form("expense", expense, pdf)),
        })
        {
            AssertProblem(await owner.SendContentAsync(HttpMethod.Post, AttachmentsPath(garage), form(), key), HttpStatusCode.BadRequest);
        }

        AssertProblem(await owner.SendContentAsync(HttpMethod.Post, AttachmentsPath(garage), SyntheticFiles.Form("expense", expense, pdf)), HttpStatusCode.BadRequest);
        AssertProblem(await owner.SendContentAsync(HttpMethod.Post, AttachmentsPath(garage), new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Guid.NewGuid()),
            HttpStatusCode.UnsupportedMediaType);

        // Nome com caminho é só metadado: os componentes somem e o arquivo continua recuperável pelo id.
        foreach (var (name, expected) in new[] { ("../../../etc/passwd.pdf", "passwd.pdf"), ("..\\..\\Windows\\win.pdf", "win.pdf"), ("/var/lib/garagemotor/files/x.pdf", "x.pdf") })
        {
            var content = SyntheticFiles.Pdf(name);
            var stored = await UploadAsync(owner, garage, "expense", expense, content, name, "application/pdf");
            AssertResource(stored, HttpStatusCode.Created, "attachment", AttachmentAttributes);
            Assert.Equal(expected, stored.Attribute("originalName"));
            Assert.Equal(content, (await owner.DownloadAsync(ItemPath(garage, stored.Id))).Body);
        }

        Assert.Equal(3, Items(await owner.GetAsync(ListPath(garage, "expense", expense))).Length);
        AssertProblem(await owner.GetAsync($"{AttachmentsPath(garage)}/..%2F..%2Fetc%2Fpasswd"), HttpStatusCode.NotFound);
        AssertProblem(await owner.GetAsync(ListPath(garage, "vehicle", expense)), HttpStatusCode.BadRequest);
        AssertProblem(await owner.GetAsync(AttachmentsPath(garage)), HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ParentsAndFilesNeverCrossGaragesAndRolesAreEnforcedOnEveryAccess()
    {
        using var owner = await ApiActor.CreateAsync("documents-roles");
        using var reader = await ApiActor.CreateAsync("documents-roles-reader");
        using var stranger = await ApiActor.CreateAsync("documents-roles-other");
        var garage = await CreateGarageAsync(owner, "Família Papéis");
        var otherGarage = await CreateGarageAsync(stranger, "Outra família");
        await AddMemberAsync(owner, garage, reader, "reader");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var otherCar = (await CreateVehicleAsync(stranger, otherGarage, "Outro carro")).Id;
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-03-15");
        var otherExpense = await CreateExpenseAsync(stranger, otherGarage, otherCar, "2026-03-15");
        var otherMaintenance = await CreateMaintenanceAsync(stranger, otherGarage, otherCar);
        var content = SyntheticFiles.Pdf("papel");
        var stored = await UploadAsync(owner, garage, "expense", expense, content, "papel.pdf", "application/pdf");
        var foreign = await UploadAsync(stranger, otherGarage, "expense", otherExpense, SyntheticFiles.Pdf("alheio"), "alheio.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Created, foreign.Status);

        // Pai de outra garagem não é encontrado no contexto desta: 422, sem recibo nem arquivo.
        AssertProblem(await UploadAsync(owner, garage, "expense", otherExpense, content, "x.pdf", "application/pdf"), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await UploadAsync(owner, garage, "maintenance", otherMaintenance, content, "x.pdf", "application/pdf"), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await UploadAsync(owner, garage, "maintenance", expense, content, "x.pdf", "application/pdf"), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await UploadAsync(stranger, garage, "expense", expense, content, "x.pdf", "application/pdf"), HttpStatusCode.NotFound);

        // Arquivos de outra garagem: nem pelo caminho desta nem sem membership.
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DownloadAsync(ItemPath(garage, foreign.Id))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DownloadAsync(ItemPath(otherGarage, foreign.Id))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DownloadAsync(ItemPath(garage, stored.Id))).Status);
        AssertProblem(await stranger.GetAsync(ListPath(garage, "expense", expense)), HttpStatusCode.NotFound);
        Assert.Empty(Items(await owner.GetAsync(ListPath(garage, "expense", otherExpense))));
        AssertProblem(await owner.DeleteAsync(ItemPath(otherGarage, foreign.Id), foreign.Version), HttpStatusCode.NotFound);
        AssertProblem(await owner.DeleteAsync(ItemPath(garage, foreign.Id), foreign.Version), HttpStatusCode.NotFound);

        // Reader consulta e baixa; não envia nem remove.
        Assert.Single(Items(await reader.GetAsync(ListPath(garage, "expense", expense))));
        Assert.Equal(content, (await reader.DownloadAsync(ItemPath(garage, stored.Id))).Body);
        AssertProblem(await UploadAsync(reader, garage, "expense", expense, SyntheticFiles.Pdf("leitor"), "leitor.pdf", "application/pdf"), HttpStatusCode.Forbidden);
        AssertProblem(await reader.DeleteAsync(ItemPath(garage, stored.Id), stored.Version), HttpStatusCode.Forbidden);

        // A autorização é refeita a cada download: revogado, o mesmo id deixa de ser servido.
        await RevokeMemberAsync(owner, garage, reader.UserId);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.DownloadAsync(ItemPath(garage, stored.Id))).Status);
        Assert.Single(Items(await owner.GetAsync(ListPath(garage, "expense", expense))));
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor.attachments WHERE garage_id = @g", ("g", garage)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplayIsIdenticalDivergentContentConflictsAndRevokedMembershipGetsNothing()
    {
        using var owner = await ApiActor.CreateAsync("documents-replay");
        using var editor = await ApiActor.CreateAsync("documents-replay-editor");
        var garage = await CreateGarageAsync(owner, "Família Repetição");
        await AddMemberAsync(owner, garage, editor, "editor");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-03-15");
        var content = SyntheticFiles.Pdf("repetir");
        var key = Guid.NewGuid();

        var first = await UploadAsync(editor, garage, "expense", expense, content, "repetir.pdf", "application/pdf", key);
        AssertResource(first, HttpStatusCode.Created, "attachment", AttachmentAttributes);
        var replays = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => UploadAsync(editor, garage, "expense", expense, content, "repetir.pdf", "application/pdf", key)));
        Assert.All(replays, replay =>
        {
            Assert.Equal(HttpStatusCode.Created, replay.Status);
            Assert.Equal((first.Id, first.Version, first.ETag), (replay.Id, replay.Version, replay.ETag));
            Assert.True(JsonElement.DeepEquals(first.Json, replay.Json));
        });
        AssertProblem(await UploadAsync(editor, garage, "expense", expense, SyntheticFiles.Pdf("outro"), "repetir.pdf", "application/pdf", key), HttpStatusCode.Conflict);
        AssertProblem(await UploadAsync(editor, garage, "expense", expense, content, "outro-nome.pdf", "application/pdf", key), HttpStatusCode.Conflict);
        Assert.Single(Items(await owner.GetAsync(ListPath(garage, "expense", expense))));

        await RevokeMemberAsync(owner, garage, editor.UserId);
        AssertProblem(await UploadAsync(editor, garage, "expense", expense, content, "repetir.pdf", "application/pdf", key), HttpStatusCode.NotFound);
        Assert.Single(Items(await owner.GetAsync(ListPath(garage, "expense", expense))));
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>("SELECT count(*) FROM garagemotor.attachments WHERE garage_id = @g", ("g", garage)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovalNeedsIfMatchHidesTheFileFreesTheSlotAndExpenseCorrectionKeepsTheLink()
    {
        using var owner = await ApiActor.CreateAsync("documents-delete");
        var garage = await CreateGarageAsync(owner, "Família Remoção");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var expense = await CreateExpenseAsync(owner, garage, car, "2026-03-15");
        var stored = new List<ApiResponse>();
        for (var index = 0; index < 5; index++)
        {
            stored.Add(await UploadAsync(owner, garage, "expense", expense, SyntheticFiles.Pdf($"remover-{index}"), $"r{index}.pdf", "application/pdf"));
        }

        var target = ItemPath(garage, stored[0].Id);
        AssertProblem(await owner.DeleteAsync(target), HttpStatusCode.BadRequest);
        AssertProblem(await owner.DeleteAsync(target, stored[0].Version + 1), HttpStatusCode.Conflict);
        var removed = await owner.DeleteAsync(target, stored[0].Version);
        Assert.Equal(HttpStatusCode.Accepted, removed.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DownloadAsync(target)).Status);
        AssertProblem(await owner.DeleteAsync(target, stored[0].Version + 1), HttpStatusCode.NotFound);
        Assert.Equal(4, Items(await owner.GetAsync(ListPath(garage, "expense", expense))).Length);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(owner, garage, "expense", expense, SyntheticFiles.Pdf("vaga"), "vaga.pdf", "application/pdf")).Status);
        Assert.Equal("deleting", await GarageDatabase.ScalarAsync<string>("SELECT state FROM garagemotor.attachments WHERE attachment_id = @id", ("id", stored[0].Id)));

        // Corrigir a data da despesa (outra partição) leva o vínculo junto; o arquivo continua íntegro.
        var current = await owner.GetAsync($"api/v1/garages/{garage}/expenses/{expense}");
        var moved = await owner.PutAsync($"api/v1/garages/{garage}/expenses/{expense}",
            new { vehicleId = car, spentOn = "2026-05-20", category = "other", description = "Estacionamento", amountMinor = 1_500 }, current.Version);
        Assert.Equal(HttpStatusCode.OK, moved.Status);
        var after = Items(await owner.GetAsync(ListPath(garage, "expense", expense)));
        Assert.Equal(5, after.Length);
        Assert.All(after, item => Assert.Equal("2026-05-20", item.GetProperty("attributes").GetProperty("parentDate").GetString()));
        Assert.Equal(SyntheticFiles.Pdf("remover-1"), (await owner.DownloadAsync(ItemPath(garage, stored[1].Id))).Body);
    }

    internal static string AttachmentsPath(Guid garage) => $"api/v1/garages/{garage}/attachments";

    internal static string ItemPath(Guid garage, Guid id) => $"{AttachmentsPath(garage)}/{id}";

    internal static string ListPath(Guid garage, string parentKind, Guid parentId) => $"{AttachmentsPath(garage)}?parentKind={parentKind}&parentId={parentId}";

    internal static Task<ApiResponse> UploadAsync(ApiActor actor, Guid garage, string parentKind, Guid parentId, byte[] content, string name, string type, Guid? key = null) =>
        actor.SendContentAsync(HttpMethod.Post, AttachmentsPath(garage), SyntheticFiles.Form(parentKind, parentId, content, name, type), key ?? Guid.NewGuid());

    internal static async Task<Guid> CreateExpenseAsync(ApiActor owner, Guid garage, Guid vehicle, string spentOn)
    {
        var response = await owner.PostAsync($"api/v1/garages/{garage}/expenses",
            new { vehicleId = vehicle, spentOn, category = "other", description = "Estacionamento", amountMinor = 1_500 }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Id;
    }

    internal static async Task<Guid> CreateMaintenanceAsync(ApiActor owner, Guid garage, Guid vehicle)
    {
        var response = await owner.PostAsync($"api/v1/garages/{garage}/maintenance",
            new { vehicleId = vehicle, kind = "corrective", description = "Troca de lâmpada", completedOn = "2026-03-20", odometerKm = 12_000, planId = (Guid?)null },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Id;
    }

    internal static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static MultipartFormDataContent WithExtra(MultipartFormDataContent form, string name, string value)
    {
        form.Add(new StringContent(value), name);
        return form;
    }

    private static MultipartFormDataContent WithSecondFile(MultipartFormDataContent form)
    {
        var part = new ByteArrayContent(SyntheticFiles.Pdf("segundo"));
        part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        form.Add(part, "file", "segundo.pdf");
        return form;
    }
}
