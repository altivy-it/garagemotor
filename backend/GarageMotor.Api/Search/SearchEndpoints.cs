using System.Globalization;
using GarageMotor.Api.Garages;
using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Search;

/// <summary>
/// US7 (T072): `searchGarageRecords` para membros ativos e `searchGarageAudit` só para owner ativo, com autorização
/// revalidada em cada consulta. Parâmetros estritos: `q` (1–200, uma vez), `limit` (1–100, padrão 50) e `cursor`
/// opaco; qualquer outro parâmetro é 400.
/// </summary>
public static class SearchEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaximumLimit = 100;
    private static readonly HashSet<string> Allowed = new(["q", "limit", "cursor"], StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}");
        api.MapGet("/search", SearchRecordsAsync).WithName("searchGarageRecords");
        api.MapGet("/audit/search", SearchAuditAsync).WithName("searchGarageAudit");
        return endpoints;
    }

    private static async Task<IResult> SearchRecordsAsync(HttpContext context, Guid garageId, SearchStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!TryReadQuery(context, out var q, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.SearchRecordsAsync(actor, garageId, q, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(SearchStore.Serialize), result.Value.NextCursor)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> SearchAuditAsync(HttpContext context, Guid garageId, SearchStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!TryReadQuery(context, out var q, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.SearchAuditAsync(actor, garageId, q, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(SearchStore.Serialize), result.Value.NextCursor)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static bool TryReadQuery(HttpContext context, out string q, out int limit, out string? cursor)
    {
        var query = context.Request.Query;
        q = string.Empty;
        limit = DefaultLimit;
        cursor = null;
        if (query.Keys.Any(key => !Allowed.Contains(key)) || query["q"].Count != 1 || query["limit"].Count > 1 || query["cursor"].Count > 1)
        {
            return false;
        }

        q = query["q"].ToString();
        if (!SearchStore.IsValidQuery(q))
        {
            return false;
        }

        if (query["limit"].Count == 1 &&
            (!int.TryParse(query["limit"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaximumLimit))
        {
            return false;
        }

        if (query["cursor"].Count == 1)
        {
            cursor = query["cursor"].ToString();
            if (cursor.Length is 0 or > 512)
            {
                return false;
            }
        }

        return true;
    }
}
