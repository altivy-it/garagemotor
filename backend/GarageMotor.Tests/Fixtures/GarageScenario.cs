using System.Net;
using System.Text.Json;
using Xunit;

namespace GarageMotor.Tests.Fixtures;

/// <summary>
/// Fixture US1 pela borda HTTPS real para as histórias seguintes: garagem, membros por convite aceito e veículos,
/// além das asserções comuns de recurso fechado, coleção e problem+json.
/// </summary>
internal static class GarageScenario
{
    public static async Task<Guid> CreateGarageAsync(ApiActor owner, string name)
    {
        var response = await owner.PostAsync("api/v1/garages", new { name, timezone = "America/Sao_Paulo" }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Id;
    }

    public static async Task AddMemberAsync(ApiActor owner, Guid garage, ApiActor member, string role)
    {
        var invite = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = member.Email, role }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, invite.Status);
        var code = await owner.PostAsync($"api/v1/garages/{garage}/invites/{invite.Id}/code", null);
        Assert.Equal(HttpStatusCode.OK, code.Status);
        var accepted = await member.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token = code.Json.GetProperty("code").GetString() });
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
    }

    public static async Task RevokeMemberAsync(ApiActor owner, Guid garage, Guid userId)
    {
        var members = Items(await owner.GetAsync($"api/v1/garages/{garage}/members"));
        var version = members.Single(member => member.GetProperty("id").GetGuid() == userId).GetProperty("version").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"api/v1/garages/{garage}/members/{userId}", version)).Status);
    }

    public static async Task<ApiResponse> CreateVehicleAsync(ApiActor actor, Guid garage, string label, string fuel = "flex")
    {
        var response = await actor.PostAsync(
            $"api/v1/garages/{garage}/vehicles",
            new { label, kind = "car", brand = "Marca", model = "Modelo", year = 2020, fuel, plate = (string?)null, renavam = (string?)null, chassis = (string?)null, state = "active" },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response;
    }

    public static JsonElement[] Items(ApiResponse response)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var root = response.Json;
        Assert.Equal(["items", "nextCursor"], root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        return [.. root.GetProperty("items").EnumerateArray()];
    }

    public static void AssertResource(ApiResponse response, HttpStatusCode status, string kind, string[] attributes)
    {
        Assert.Equal(status, response.Status);
        Assert.Equal("application/json", response.MediaType);
        AssertResourceShape(response.Json, kind, attributes);
        Assert.Equal($"\"{response.Version}\"", response.ETag);
    }

    public static void AssertResourceShape(JsonElement resource, string kind, string[] attributes)
    {
        Assert.Equal(["attributes", "id", "kind", "version"], resource.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(kind, resource.GetProperty("kind").GetString());
        Assert.True(resource.GetProperty("version").GetInt32() >= 1);
        Assert.Equal(attributes, resource.GetProperty("attributes").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    public static void AssertProblem(ApiResponse response, HttpStatusCode status)
    {
        Assert.Equal(status, response.Status);
        Assert.Equal("application/problem+json", response.MediaType);
        var problem = response.Json;
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("traceId").GetString()));
    }
}
