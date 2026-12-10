using GarageMotor.Api.Garages;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Operations;

/// <summary>US6 (T063): `createExport`, `getExport` e `downloadExport`, somente para o owner que pediu a exportação.</summary>
public static class ExportEndpoints
{
    public static readonly (string Type, string Title, string Detail) NotReady = (
        "urn:garagemotor:problem:export-not-ready",
        "Exportação em preparo",
        "A exportação ainda está sendo preparada. Consulte o estado e baixe quando estiver pronta.");

    public static readonly (string Type, string Title, string Detail) Expired = (
        "urn:garagemotor:problem:export-expired",
        "Exportação expirada",
        "A exportação fica disponível por 24 horas. Peça uma nova exportação.");

    public static readonly (string Type, string Title, string Detail) Integrity = (
        "urn:garagemotor:problem:export-integrity",
        "Exportação indisponível",
        "O arquivo da exportação não passou na verificação de integridade. Peça uma nova exportação.");

    public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}/exports");
        api.MapPost("", CreateAsync).WithName("createExport");
        api.MapGet("/{id:guid}", GetAsync).WithName("getExport");
        api.MapGet("/{id:guid}/download", DownloadAsync).WithName("downloadExport");
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(HttpContext context, Guid garageId, ExportStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        // Sem corpo no contrato: qualquer conteúdo é recusado em vez de ignorado.
        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateAsync(actor, garageId, key, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> GetAsync(HttpContext context, Guid garageId, Guid id, ExportStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.GetAsync(actor, garageId, id, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, ExportStore.Serialize(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, Guid garageId, Guid id, ExportStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var (result, problem) = await store.OpenAsync(actor, garageId, id, cancellationToken);
        if (!result.IsOk)
        {
            return problem switch
            {
                ExportDownloadProblem.NotReady => ProblemResponses.Create(context, StatusCodes.Status409Conflict, NotReady.Type, NotReady.Title, NotReady.Detail),
                ExportDownloadProblem.Expired => ProblemResponses.Create(context, StatusCodes.Status410Gone, Expired.Type, Expired.Title, Expired.Detail),
                ExportDownloadProblem.Integrity => ProblemResponses.Create(context, StatusCodes.Status409Conflict, Integrity.Type, Integrity.Title, Integrity.Detail),
                _ => ResourceHttp.Problem(context, result.Status),
            };
        }

        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(result.Value!, "application/zip", $"garagemotor-exportacao-{id:N}.zip", enableRangeProcessing: false);
    }
}
