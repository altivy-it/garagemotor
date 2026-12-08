using System.Net;
using GarageMotor.Tests.Fixtures;
using Xunit;

namespace GarageMotor.Tests.Garages;

/// <summary>T025: listInvites e convenções HTTP de paginação/cabeçalhos pela borda HTTPS real.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class GarageHttpConventionsTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task OwnerListsInvitesWithEffectiveStateAndNoSecrets()
    {
        using var owner = await ApiActor.CreateAsync("list-invites-owner");
        using var editor = await ApiActor.CreateAsync("list-invites-editor");
        var garage = (await owner.PostAsync("api/v1/garages", new { name = "Família Lista", timezone = "America/Sao_Paulo" }, Guid.NewGuid())).Id;
        var editorInvite = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = editor.Email, role = "editor" }, Guid.NewGuid());
        var code = (await owner.PostAsync($"api/v1/garages/{garage}/invites/{editorInvite.Id}/code", null)).Json.GetProperty("code").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await editor.PostAsync($"api/v1/invites/{editorInvite.Id}/accept", new { token = code })).Status);
        var pending = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = $"p-{Guid.NewGuid():N}@example.test", role = "reader" }, Guid.NewGuid());
        var expired = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = $"e-{Guid.NewGuid():N}@example.test", role = "reader" }, Guid.NewGuid());
        await GarageDatabase.ExpireInviteAsync(expired.Id);

        var list = await owner.GetAsync($"api/v1/garages/{garage}/invites");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Contains("no-store", list.CacheControl ?? string.Empty, StringComparison.Ordinal);
        var items = list.Json.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([expired.Id, pending.Id, editorInvite.Id], items.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(["expired", "pending", "accepted"], items.Select(item => item.GetProperty("attributes").GetProperty("state").GetString()));
        Assert.DoesNotContain(code, list.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("hash", list.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", list.Body, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync($"api/v1/garages/{garage}/invites")).Status);
        using var stranger = await ApiActor.CreateAsync("list-invites-stranger");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/v1/garages/{garage}/invites")).Status);

        var firstPage = await owner.GetAsync($"api/v1/garages/{garage}/invites?limit=2");
        var cursor = firstPage.Json.GetProperty("nextCursor").GetString()!;
        var secondPage = await owner.GetAsync($"api/v1/garages/{garage}/invites?limit=2&cursor={Uri.EscapeDataString(cursor)}");
        Assert.Equal(editorInvite.Id, Assert.Single(secondPage.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, secondPage.Json.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PaginationAndHeadersRejectMalformedOrForeignValues()
    {
        using var owner = await ApiActor.CreateAsync("http-conventions");
        var first = (await owner.PostAsync("api/v1/garages", new { name = "Família 1", timezone = "America/Sao_Paulo" }, Guid.NewGuid())).Id;
        var second = (await owner.PostAsync("api/v1/garages", new { name = "Família 2", timezone = "America/Sao_Paulo" }, Guid.NewGuid())).Id;
        foreach (var label in new[] { "A", "B", "C" })
        {
            Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync($"api/v1/garages/{first}/vehicles", Vehicle(label), Guid.NewGuid())).Status);
        }

        var page = await owner.GetAsync($"api/v1/garages/{first}/vehicles?limit=2");
        var cursor = Uri.EscapeDataString(page.Json.GetProperty("nextCursor").GetString()!);
        Assert.Single((await owner.GetAsync($"api/v1/garages/{first}/vehicles?limit=2&cursor={cursor}")).Json.GetProperty("items").EnumerateArray());

        foreach (var query in new[] { $"cursor={cursor}", "limit=0", "limit=101", "limit=abc", "limit=1&limit=2", "cursor=bm90LWEtY3Vyc29y" })
        {
            var response = await owner.GetAsync($"api/v1/garages/{second}/vehicles?{query}");
            Assert.Equal(HttpStatusCode.BadRequest, response.Status);
            Assert.Equal("application/problem+json", response.MediaType);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"api/v1/garages?cursor={cursor}")).Status);

        var created = await owner.PostAsync($"api/v1/garages/{second}/vehicles", Vehicle("D"), Guid.NewGuid());
        foreach (var ifMatch in new[] { "W/\"1\"", "1", "\"0\"", "\"01\"", "*", "\"1\", \"2\"" })
        {
            var response = await owner.SendAsync(HttpMethod.Put, $"api/v1/garages/{second}/vehicles/{created.Id}", Vehicle("D2"), rawIfMatch: ifMatch);
            Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        }

        var badKey = await owner.SendAsync(HttpMethod.Post, $"api/v1/garages/{second}/vehicles", Vehicle("E"), rawIdempotencyKey: "nao-e-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, badKey.Status);
        var emptyKey = await owner.SendAsync(HttpMethod.Post, $"api/v1/garages/{second}/vehicles", Vehicle("E"), rawIdempotencyKey: Guid.Empty.ToString("D"));
        Assert.Equal(HttpStatusCode.BadRequest, emptyKey.Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync($"api/v1/garages/{second}/vehicles", new { label = "Ano texto", kind = "car", brand = "B", model = "M", year = "2020", fuel = "flex", state = "active" }, Guid.NewGuid())).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync($"api/v1/garages/{second}/invites", new { email = "Nome <x@example.test>", role = "reader" }, Guid.NewGuid())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("api/v1/garages/nao-e-uuid")).Status);
    }

    private static object Vehicle(string label) =>
        new { label, kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel = "flex", plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "active" };
}
