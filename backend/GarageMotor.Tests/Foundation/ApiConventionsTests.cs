using System.Net;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Tests.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GarageMotor.Tests.Foundation;

public sealed class ApiConventionsUnitTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("12.3456", 2, "12.35")]
    [InlineData("12.345", 2, "12.35")]
    [InlineData("-12.345", 2, "-12.35")]
    [InlineData("-0.004", 2, "0.00")]
    [InlineData("1234567.5", 0, "1234568")]
    [InlineData("0.1", 3, "0.100")]
    public void IndicatorsAreInvariantDecimalStringsWithFixedScale(string input, int scale, string expected)
    {
        var value = decimal.Parse(input, System.Globalization.CultureInfo.InvariantCulture);
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // Formato localizado do processo (vírgula) não pode vazar para o contrato.
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("pt-BR");
            Assert.Equal(expected, DecimalIndicator.Format(value, scale));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("12,5")]
    [InlineData("1e3")]
    [InlineData("+1")]
    [InlineData(".5")]
    [InlineData("5.")]
    [InlineData("1.234,50")]
    [InlineData(" 1")]
    [InlineData("")]
    public void IndicatorParsingRejectsLocalizedOrNonCanonicalText(string input)
    {
        Assert.False(DecimalIndicator.TryParse(input, out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IndicatorJsonIsAStringAndNumbersAreRejected()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new DecimalIndicatorJsonConverter(2));
        Assert.Equal("\"9.88\"", JsonSerializer.Serialize(9.876m, options));
        Assert.Equal(9.876m, JsonSerializer.Deserialize<decimal>("\"9.876\"", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>("9.876", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>("\"9,876\"", options));
        Assert.Throws<ArgumentOutOfRangeException>(() => DecimalIndicator.Format(1m, DecimalIndicator.MaximumScale + 1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApiResponsesAreNotCachedOrSniffedButOtherPathsAreUntouched()
    {
        var api = CreateContext("/api/v1/instance");
        await new ApiResponseHeadersMiddleware(_ => Task.CompletedTask).InvokeAsync(api);
        Assert.Equal("nosniff", api.Response.Headers.XContentTypeOptions.ToString());
        Assert.Equal("no-store", api.Response.Headers.CacheControl.ToString());

        var web = CreateContext("/assets/app.js");
        await new ApiResponseHeadersMiddleware(_ => Task.CompletedTask).InvokeAsync(web);
        Assert.Equal(0, web.Response.Headers.CacheControl.Count);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(501)]
    public async Task BodylessApiStatusBecomesProblemWithTraceIdAndSameStatus(int status)
    {
        var context = CreateContext("/api/v1/missing");
        context.Response.StatusCode = status;
        await ApiConventions.WriteStatusProblemAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.StartsWith("application/problem+json", context.Response.ContentType, StringComparison.Ordinal);
        using var problem = await ReadBodyAsync(context);
        Assert.Equal(status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(context.TraceIdentifier, problem.RootElement.GetProperty("traceId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("title").GetString()));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NonApiStatusIsLeftForTheWebServer()
    {
        var context = CreateContext("/garagem");
        context.Response.StatusCode = 404;
        await ApiConventions.WriteStatusProblemAsync(context);
        Assert.Equal(0, context.Response.Body.Length);
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, TraceIdentifier = $"trace-{Guid.NewGuid():N}" };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}

[Collection(TestCollectionNames.Integration)]
public sealed class ApiConventionsIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task InstanceExposesClosedPublicIdentityWithMajorOne()
    {
        using var client = RealEnvironment.CreateProxyClient();
        using var response = await client.GetAsync(new Uri("api/v1/instance", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("nosniff", response.Headers.GetValues("X-Content-Type-Options"));

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = body.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["apiMajor", "minimumClientMajor", "name"], names);
        Assert.Equal(1, body.RootElement.GetProperty("apiMajor").GetInt32());
        Assert.True(body.RootElement.GetProperty("minimumClientMajor").GetInt32() >= 1);
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("name").GetString()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FrameworkFailuresUnderApiReturnProblemJsonWithoutInternals()
    {
        using var client = RealEnvironment.CreateProxyClient();
        using var missing = await client.GetAsync(new Uri("api/v1/instance-does-not-exist", UriKind.Relative));
        await AssertProblemAsync(missing, HttpStatusCode.Unauthorized);

        using var wrongMethod = await client.DeleteAsync(new Uri("api/v1/instance", UriKind.Relative));
        Assert.True(wrongMethod.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized,
            "Método não suportado deve falhar com problem+json.");
        await AssertProblemAsync(wrongMethod, wrongMethod.StatusCode);

        using var malformed = await client.PostAsync(
            new Uri("api/v1/accounts", UriKind.Relative),
            new StringContent("{\"email\":", Encoding.UTF8, "application/json"));
        await AssertProblemAsync(malformed, HttpStatusCode.BadRequest);

        using var wrongType = await client.PostAsync(
            new Uri("api/v1/accounts", UriKind.Relative),
            new StringContent("email=x", Encoding.UTF8, "application/x-www-form-urlencoded"));
        await AssertProblemAsync(wrongType, HttpStatusCode.UnsupportedMediaType);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(text);
        Assert.Equal((int)expected, problem.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
        foreach (var forbidden in new[] { "Exception", "Npgsql", "   at ", "/app/", "StackTrace" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
        }

        Assert.Contains("nosniff", response.Headers.GetValues("X-Content-Type-Options"));
    }
}
