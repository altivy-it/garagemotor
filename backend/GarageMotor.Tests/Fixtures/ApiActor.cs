using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Fixtures;

/// <summary>
/// Conta web real autenticada pelo gateway HTTPS: cookie de sessão, Origin e X-CSRF-Token em mutações,
/// Idempotency-Key e If-Match opcionais. Não usa mocks nem identidade administrativa.
/// </summary>
internal sealed class ApiActor : IDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly string csrfToken;

    private ApiActor(HttpClient client, string email, Guid userId, string csrfToken)
    {
        Client = client;
        Email = email;
        UserId = userId;
        this.csrfToken = csrfToken;
    }

    public HttpClient Client { get; }

    public string Email { get; }

    public Guid UserId { get; }

    public static async Task<ApiActor> CreateAsync(string prefix, string? email = null)
    {
        email ??= $"{prefix}-{Guid.NewGuid():N}@example.test";
        var client = RealEnvironment.CreateProxyClient(allowAutoRedirect: false, useCookies: false);
        using (var registration = await client.PostAsJsonAsync(
            "api/v1/accounts",
            new { email, name = $"Pessoa {prefix}", password = Password }))
        {
            Assert.Equal(HttpStatusCode.Accepted, registration.StatusCode);
        }

        using var session = await client.PostAsJsonAsync(
            "api/v1/sessions",
            new { email, password = Password, channel = "web" });
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        CaptureCookies(client, session);
        using var sessionBody = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        var userId = sessionBody.RootElement.GetProperty("userId").GetGuid();

        using var csrf = await client.GetAsync("api/v1/csrf");
        Assert.Equal(HttpStatusCode.OK, csrf.StatusCode);
        CaptureCookies(client, csrf);
        using var csrfBody = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        return new ApiActor(client, email, userId, csrfBody.RootElement.GetProperty("requestToken").GetString()!);
    }

    public Task<ApiResponse> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public Task<ApiResponse> PostAsync(string path, object? body, Guid? idempotencyKey = null, int? ifMatch = null) =>
        SendAsync(HttpMethod.Post, path, body, idempotencyKey, ifMatch);

    public Task<ApiResponse> PutAsync(string path, object body, int? ifMatch) =>
        SendAsync(HttpMethod.Put, path, body, ifMatch: ifMatch);

    public Task<ApiResponse> DeleteAsync(string path, int? ifMatch = null) =>
        SendAsync(HttpMethod.Delete, path, ifMatch: ifMatch);

    public async Task<ApiResponse> SendAsync(
        HttpMethod method,
        string path,
        object? body = null,
        Guid? idempotencyKey = null,
        int? ifMatch = null,
        string? rawIfMatch = null,
        string? rawIdempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        if (method != HttpMethod.Get)
        {
            request.Headers.Add("Origin", Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("X-CSRF-Token", csrfToken);
        }

        if (idempotencyKey is { } key)
        {
            request.Headers.Add("Idempotency-Key", key.ToString("D"));
        }

        if (ifMatch is { } version)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        }

        if (rawIfMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", rawIfMatch);
        }

        if (rawIdempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", rawIdempotencyKey);
        }

        using var response = await Client.SendAsync(request);
        CaptureCookies(Client, response);
        var text = await response.Content.ReadAsStringAsync();
        return new ApiResponse(
            response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            response.Headers.ETag?.ToString(),
            text,
            response.Headers.CacheControl?.ToString(),
            response.Headers.RetryAfter?.ToString());
    }

    /// <summary>Mutação com corpo arbitrário (multipart dos comprovantes), com Origin/CSRF e cabeçalhos opcionais.</summary>
    public async Task<ApiResponse> SendContentAsync(HttpMethod method, string path, HttpContent? content, Guid? idempotencyKey = null, int? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("Origin", Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("X-CSRF-Token", csrfToken);
        if (idempotencyKey is { } key)
        {
            request.Headers.Add("Idempotency-Key", key.ToString("D"));
        }

        if (ifMatch is { } version)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        }

        using var response = await Client.SendAsync(request);
        CaptureCookies(Client, response);
        var text = await response.Content.ReadAsStringAsync();
        return new ApiResponse(
            response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            response.Headers.ETag?.ToString(),
            text,
            response.Headers.CacheControl?.ToString());
    }

    /// <summary>Download binário com os cabeçalhos que o contrato exige (attachment, nosniff, sem cache).</summary>
    public async Task<ApiDownload> DownloadAsync(string path)
    {
        using var response = await Client.GetAsync(path);
        CaptureCookies(Client, response);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return new ApiDownload(
            response.StatusCode,
            bytes,
            response.Content.Headers.ContentType?.MediaType,
            response.Content.Headers.ContentDisposition,
            response.Headers.TryGetValues("X-Content-Type-Options", out var sniff) ? string.Join(',', sniff) : null,
            response.Headers.CacheControl?.ToString());
    }

    public void Dispose() => Client.Dispose();

    private static void CaptureCookies(HttpClient client, HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (client.DefaultRequestHeaders.TryGetValues("Cookie", out var existing))
        {
            foreach (var cookie in existing.SelectMany(header => header.Split(';', StringSplitOptions.RemoveEmptyEntries)))
            {
                var separator = cookie.IndexOf('=', StringComparison.Ordinal);
                if (separator > 0)
                {
                    cookies[cookie[..separator].Trim()] = cookie.Trim();
                }
            }
        }

        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var setCookie in setCookies)
            {
                var cookie = setCookie.Split(';', 2)[0].Trim();
                var separator = cookie.IndexOf('=', StringComparison.Ordinal);
                if (separator > 0)
                {
                    cookies[cookie[..separator]] = cookie;
                }
            }
        }

        client.DefaultRequestHeaders.Remove("Cookie");
        if (cookies.Count > 0)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Values));
        }
    }
}

internal sealed record ApiDownload(
    HttpStatusCode Status,
    byte[] Body,
    string? MediaType,
    System.Net.Http.Headers.ContentDispositionHeaderValue? Disposition,
    string? NoSniff,
    string? CacheControl);

internal sealed record ApiResponse(HttpStatusCode Status, string? MediaType, string? ETag, string Body, string? CacheControl = null, string? RetryAfter = null)
{
    public JsonElement Json
    {
        get
        {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }
    }

    public Guid Id => Json.GetProperty("id").GetGuid();

    public int Version => Json.GetProperty("version").GetInt32();

    public string Attribute(string name) => Json.GetProperty("attributes").GetProperty(name).ToString();
}

/// <summary>
/// Acesso direto ao PostgreSQL real somente para verificar persistência e simular o relógio (expiração),
/// usando a role de migrations e as colunas definidas para T023 em `invites`/`members`/`vehicles`.
/// </summary>
internal static class GarageDatabase
{
    public static Task ExpireInviteAsync(Guid inviteId) => ExecuteAsync(
        "UPDATE garagemotor.invites SET expires_utc = clock_timestamp() - interval '1 minute' WHERE invite_id = @invite_id",
        ("invite_id", inviteId));

    public static async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
