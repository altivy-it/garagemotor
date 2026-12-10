using System.Net;
using GarageMotor.Tests.Fixtures;
using Xunit;

namespace GarageMotor.Tests.Foundation;

/// <summary>getCurrentSession: restauração web após recarregar a página, sem expor token.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class CurrentSessionTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task CurrentSessionReturnsOnlyIdentityAndExpiryAndEndsWithLogout()
    {
        using var actor = await ApiActor.CreateAsync("current-session");
        var current = await actor.GetAsync("api/v1/sessions/current");
        Assert.Equal(HttpStatusCode.OK, current.Status);
        Assert.Contains("no-store", current.CacheControl ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(["expiresUtc", "userId"], current.Json.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(actor.UserId, current.Json.GetProperty("userId").GetGuid());
        var expires = current.Json.GetProperty("expiresUtc").GetDateTimeOffset();
        Assert.InRange(expires, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(12).AddMinutes(1));

        using var anonymous = RealEnvironment.CreateProxyClient(allowAutoRedirect: false, useCookies: false);
        using var unauthenticated = await anonymous.GetAsync(new Uri("api/v1/sessions/current", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await actor.DeleteAsync("api/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await actor.GetAsync("api/v1/sessions/current")).Status);
    }
}
