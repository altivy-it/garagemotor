using System.Text;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace GarageMotor.Api.Documents;

/// <summary>
/// US5 (T055): envio multipart para staging privado, listagem por pai, download autorizado a cada acesso e remoção
/// controlada. O cliente nunca informa caminho: o nome original é metadado, o destino é gerado pelo servidor e o
/// download é sempre `attachment` com `nosniff`, sem execução inline. A conferência de tipo e conteúdo não é antivírus.
/// </summary>
public static class DocumentEndpoints
{
    /// <summary>Envelope multipart além do arquivo: partes de texto, cabeçalhos e boundaries.</summary>
    public const long MaximumRequestBytes = AttachmentValidation.MaximumBytes + (64 * 1024);

    private const int MaximumFieldBytes = 64;

    public static readonly (string Type, string Title, string Detail) LimitReached = (
        "urn:garagemotor:problem:attachment-limit",
        "Limite de comprovantes atingido",
        "Este registro já tem cinco comprovantes. Remova um para enviar outro.");

    public static readonly (string Type, string Title, string Detail) ContentMismatch = (
        "urn:garagemotor:problem:attachment-content",
        "Conteúdo não corresponde ao tipo",
        "O arquivo não é um PDF, JPEG ou PNG válido do tipo informado. Esta conferência não substitui um antivírus.");

    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}/attachments");
        api.MapGet(string.Empty, ListAsync).WithName("listAttachments");
        api.MapPost(string.Empty, CreateAsync).WithName("createAttachment");
        api.MapGet("/{id:guid}", DownloadAsync).WithName("downloadAttachment");
        api.MapDelete("/{id:guid}", DeleteAsync).WithName("deleteAttachment");
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext context, Guid garageId, DocumentStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var query = context.Request.Query;
        if (query.Count != 2 || query["parentKind"].Count != 1 || query["parentId"].Count != 1 ||
            !Guid.TryParseExact(query["parentId"].ToString(), "D", out var parentId))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListAsync(actor, garageId, new AttachmentParent(query["parentKind"].ToString(), parentId), cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Select(DocumentStore.Serialize), null)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateAsync(HttpContext context, Guid garageId, DocumentStore store, PrivateFileStore files, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key))
        {
            return ResourceHttp.BadRequest(context);
        }

        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return ProblemResponses.Create(context, StatusCodes.Status415UnsupportedMediaType);
        }

        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70)
        {
            return ResourceHttp.BadRequest(context);
        }

        // Papel conferido antes de receber o arquivo: reader e não membros não chegam ao staging.
        var access = await store.RequireWriterAsync(actor, garageId, cancellationToken);
        if (!access.IsOk)
        {
            return ResourceHttp.Problem(context, access.Status);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaximumRequestBytes;
        }

        StagedFile? staged = null;
        try
        {
            string? parentKind = null;
            string? parentId = null;
            var reader = new MultipartReader(boundary, context.Request.Body) { HeadersCountLimit = 8, HeadersLengthLimit = 4 * 1024 };
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    return ResourceHttp.BadRequest(context);
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                var isFile = disposition.FileName.HasValue || disposition.FileNameStar.HasValue;
                switch (name)
                {
                    case "file" when isFile && staged is null:
                        var fileName = disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                        staged = await files.StageAsync(section.Body, fileName, section.ContentType, cancellationToken);
                        break;
                    case "parentKind" when !isFile && parentKind is null:
                        parentKind = await ReadFieldAsync(section.Body, cancellationToken);
                        break;
                    case "parentId" when !isFile && parentId is null:
                        parentId = await ReadFieldAsync(section.Body, cancellationToken);
                        break;
                    default:
                        return ResourceHttp.BadRequest(context);
                }

                if (name != "file" && (name == "parentKind" ? parentKind : parentId) is null)
                {
                    return ResourceHttp.BadRequest(context);
                }
            }

            if (staged is null || parentKind is null || !Guid.TryParseExact(parentId, "D", out var parent))
            {
                return ResourceHttp.BadRequest(context);
            }

            var (result, problem) = await store.CreateDetailedAsync(actor, garageId, key, new AttachmentParent(parentKind, parent), staged, context.TraceIdentifier, cancellationToken);
            staged = null;
            if (result.IsOk)
            {
                return GarageEndpoints.Replay(context, result.Value!);
            }

            return problem == AttachmentProblem.Limit
                ? ProblemResponses.Create(context, StatusCodes.Status422UnprocessableEntity, LimitReached.Type, LimitReached.Title, LimitReached.Detail)
                : ResourceHttp.Problem(context, result.Status);
        }
        catch (AttachmentRejectedException rejected)
        {
            return rejected.Reason switch
            {
                AttachmentRejection.TooLarge => ProblemResponses.Create(context, StatusCodes.Status413PayloadTooLarge),
                AttachmentRejection.UnsupportedType => ProblemResponses.Create(context, StatusCodes.Status415UnsupportedMediaType),
                AttachmentRejection.Content => ProblemResponses.Create(context, StatusCodes.Status422UnprocessableEntity, ContentMismatch.Type, ContentMismatch.Title, ContentMismatch.Detail),
                _ => ResourceHttp.BadRequest(context),
            };
        }
        catch (BadHttpRequestException badRequest) when (badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ProblemResponses.Create(context, StatusCodes.Status413PayloadTooLarge);
        }
        catch (InvalidDataException)
        {
            return ResourceHttp.BadRequest(context);
        }
        finally
        {
            files.Discard(staged);
        }
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, Guid garageId, Guid id, DocumentStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var opened = await store.OpenAsync(actor, garageId, id, cancellationToken);
        if (!opened.IsOk)
        {
            return ResourceHttp.Problem(context, opened.Status);
        }

        // Sempre download: tipo genérico, attachment com nome codificado pelo framework e sandbox se aberto mesmo assim.
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(opened.Value!.Content, "application/octet-stream", opened.Value.Record.OriginalName, enableRangeProcessing: false);
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, Guid garageId, Guid id, DocumentStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.DeleteAsync(actor, garageId, id, version, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? Results.StatusCode(StatusCodes.Status202Accepted) : ResourceHttp.Problem(context, result.Status);
    }

    /// <summary>Campo de texto curto; null quando passa do limite.</summary>
    private static async Task<string?> ReadFieldAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaximumFieldBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
        {
            total += read;
        }

        if (total > MaximumFieldBytes)
        {
            return null;
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(buffer, 0, total);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
