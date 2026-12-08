using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace GarageMotor.Api.Garages;

/// <summary>
/// Convenções HTTP dos recursos de domínio: If-Match com versão inteira entre aspas, Idempotency-Key UUID,
/// paginação com limite 1–100 e cursor opaco vinculado ao escopo (garagem ou ator), respostas fechadas com ETag.
/// </summary>
public static partial class ResourceHttp
{
    public static bool TryGetActor(HttpContext context, out Guid actorId)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out actorId) && actorId != Guid.Empty;
    }

    public static bool TryReadIfMatch(HttpContext context, out long version)
    {
        ArgumentNullException.ThrowIfNull(context);
        version = 0;
        var values = context.Request.Headers.IfMatch;
        return values.Count == 1 &&
            IfMatchPattern().Match(values[0] ?? string.Empty) is { Success: true } match &&
            long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    public static bool TryReadIdempotencyKey(HttpContext context, out Guid key)
    {
        ArgumentNullException.ThrowIfNull(context);
        key = Guid.Empty;
        var values = context.Request.Headers["Idempotency-Key"];
        return values.Count == 1 && Guid.TryParseExact(values[0], "D", out key) && key != Guid.Empty;
    }

    public static bool TryReadPage(HttpContext context, Guid scope, out int limit, out PageCursor? cursor)
    {
        ArgumentNullException.ThrowIfNull(context);
        limit = GarageStore.DefaultPageSize;
        cursor = null;
        var query = context.Request.Query;
        if (query.TryGetValue("limit", out var limitValues))
        {
            if (limitValues.Count != 1 ||
                !int.TryParse(limitValues[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > GarageStore.MaximumPageSize)
            {
                return false;
            }
        }

        if (!query.TryGetValue("cursor", out var cursorValues))
        {
            return true;
        }

        if (cursorValues.Count != 1 || string.IsNullOrEmpty(cursorValues[0]) || cursorValues[0]!.Length > 512)
        {
            return false;
        }

        cursor = DecodeCursor(scope, cursorValues[0]!);
        return cursor is not null;
    }

    public static string? EncodeCursor(Guid scope, PageCursor? cursor)
    {
        if (cursor is null)
        {
            return null;
        }

        var ticks = DateTime.SpecifyKind(cursor.CreatedUtc, DateTimeKind.Utc).Ticks.ToString(CultureInfo.InvariantCulture);
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes($"v1|{scope:N}|{ticks}|{cursor.Id:N}"));
    }

    /// <summary>Cursor de outro escopo, adulterado ou em formato desconhecido é inválido (400).</summary>
    public static PageCursor? DecodeCursor(Guid scope, string value)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(value)).Split('|');
            if (parts.Length == 4 && parts[0] == "v1" &&
                Guid.TryParseExact(parts[1], "N", out var cursorScope) && cursorScope == scope &&
                long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                ticks is > 0 && ticks <= DateTime.MaxValue.Ticks &&
                Guid.TryParseExact(parts[3], "N", out var id))
            {
                return new PageCursor(new DateTime(ticks, DateTimeKind.Utc), id);
            }
        }
        catch (FormatException)
        {
        }

        return null;
    }

    public static IResult Resource(HttpContext context, string json, long version, int statusCode = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.ETag = GarageResources.ETag(version);
        return Results.Text(json, "application/json", Encoding.UTF8, statusCode);
    }

    public static IResult Collection(IEnumerable<string> items, string? nextCursor)
    {
        var builder = new StringBuilder("{\"items\":[");
        builder.AppendJoin(',', items);
        builder.Append("],\"nextCursor\":");
        builder.Append(nextCursor is null ? "null" : System.Text.Json.JsonSerializer.Serialize(nextCursor));
        builder.Append('}');
        return Results.Text(builder.ToString(), "application/json", Encoding.UTF8);
    }

    public static IResult Problem(HttpContext context, StoreStatus status) => ProblemResponses.Create(context, status switch
    {
        StoreStatus.BadRequest => StatusCodes.Status400BadRequest,
        StoreStatus.Forbidden => StatusCodes.Status403Forbidden,
        StoreStatus.Conflict => StatusCodes.Status409Conflict,
        StoreStatus.Unprocessable => StatusCodes.Status422UnprocessableEntity,
        StoreStatus.NotFound => StatusCodes.Status404NotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(status), "Successful status is not a problem."),
    });

    public static IResult BadRequest(HttpContext context) => ProblemResponses.Create(context, StatusCodes.Status400BadRequest);

    public static IResult Unauthorized(HttpContext context) => ProblemResponses.Create(context, StatusCodes.Status401Unauthorized);

    [GeneratedRegex("^\"([1-9][0-9]{0,17})\"$", RegexOptions.CultureInvariant)]
    private static partial Regex IfMatchPattern();
}
