using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Infrastructure;

public static class ApiConventions
{
    public const string BasePath = "/api/v1";

    /// <summary>
    /// Respostas da API v1: sem cache compartilhado, sem sniffing e, quando o framework encerra sem corpo
    /// (rota inexistente, método, JSON inválido, limite), sempre application/problem+json com traceId.
    /// </summary>
    public static IApplicationBuilder UseGarageMotorApiConventions(this IApplicationBuilder application)
    {
        ArgumentNullException.ThrowIfNull(application);
        application.UseStatusCodePages(statusContext => WriteStatusProblemAsync(statusContext.HttpContext));
        return application.UseMiddleware<ApiResponseHeadersMiddleware>();
    }

    public static bool IsApiRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Path.StartsWithSegments(BasePath);
    }

    public static async Task WriteStatusProblemAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsApiRequest(context) || context.Response.HasStarted)
        {
            return;
        }

        var status = context.Response.StatusCode;
        if (ProblemResponses.IsPublicStatus(status))
        {
            await ProblemResponses.Create(context, status).ExecuteAsync(context);
            return;
        }

        // Status sem mensagem pública mantém o código, com título genérico e sem detalhe interno.
        await Results.Problem(
            type: "about:blank",
            title: "Falha na requisição",
            statusCode: status,
            extensions: new Dictionary<string, object?> { ["traceId"] = context.TraceIdentifier }).ExecuteAsync(context);
    }
}

public sealed class ApiResponseHeadersMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ApiConventions.IsApiRequest(context))
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            headers.Pragma = "no-cache";
        }

        return next(context);
    }
}
