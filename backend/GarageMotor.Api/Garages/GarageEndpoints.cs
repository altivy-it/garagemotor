using System.Net.Mail;
using GarageMotor.Api.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GarageMotor.Api.Garages;

/// <summary>Envio opcional do código de convite por SMTP; sem implementação registrada, o owner usa issueInviteCode.</summary>
public interface IInviteMessageSender
{
    Task SendInviteCodeAsync(string email, InviteCode code, CancellationToken cancellationToken);
}

/// <summary>
/// US1 (T025): garagens, membros, propriedade e convites. Toda rota exige sessão (middleware), revalida a membership
/// na store e responde com recursos fechados de `contracts/resources.schema.json`.
/// </summary>
public static class GarageEndpoints
{
    private static readonly Action<ILogger, string, Exception?> LogInviteDeliveryFailed = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(5100, "InviteDeliveryFailed"),
        "Invite code delivery failed: {ExceptionType}; the owner can issue a new code.");

    public static IEndpointRouteBuilder MapGarageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1");
        api.MapGet("/garages", ListGaragesAsync).WithName("listGarages");
        api.MapPost("/garages", CreateGarageAsync).WithName("createGarage");
        api.MapGet("/garages/{garageId:guid}", GetGarageAsync).WithName("getGarage");
        api.MapPut("/garages/{garageId:guid}", UpdateGarageAsync).WithName("updateGarage");
        api.MapDelete("/garages/{garageId:guid}", RequestDeletionAsync).WithName("requestGarageDeletion");
        api.MapGet("/garages/{garageId:guid}/members", ListMembersAsync).WithName("listMembers");
        api.MapPut("/garages/{garageId:guid}/members/{id:guid}", ChangeMemberRoleAsync).WithName("changeMemberRole");
        api.MapDelete("/garages/{garageId:guid}/members/{id:guid}", RevokeMemberAsync).WithName("revokeMember");
        api.MapPost("/garages/{garageId:guid}/ownership", TransferOwnershipAsync).WithName("transferOwnership");
        api.MapGet("/garages/{garageId:guid}/invites", ListInvitesAsync).WithName("listInvites");
        api.MapPost("/garages/{garageId:guid}/invites", CreateInviteAsync).WithName("createInvite");
        api.MapDelete("/garages/{garageId:guid}/invites/{id:guid}", RevokeInviteAsync).WithName("revokeInvite");
        api.MapPost("/garages/{garageId:guid}/invites/{id:guid}/code", IssueInviteCodeAsync).WithName("issueInviteCode");
        api.MapPost("/invites/{id:guid}/accept", AcceptInviteAsync).WithName("acceptInvite");
        return endpoints;
    }

    private static async Task<IResult> ListGaragesAsync(HttpContext context, GarageStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, actor, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var page = await store.ListGaragesAsync(actor, limit, cursor, cancellationToken);
        return ResourceHttp.Collection(page.Items.Select(GarageResources.Garage), ResourceHttp.EncodeCursor(actor, page.Next));
    }

    private static async Task<IResult> CreateGarageAsync(
        HttpContext context,
        [FromBody] GarageRequest? request,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || request?.Name is null)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateGarageAsync(actor, key, request.Name, request.Timezone, cancellationToken);
        return result.IsOk ? Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> GetGarageAsync(HttpContext context, Guid garageId, GarageStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.GetGarageAsync(actor, garageId, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, GarageResources.Garage(result.Value.Garage), result.Value.Garage.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> UpdateGarageAsync(
        HttpContext context,
        Guid garageId,
        [FromBody] GarageRequest? request,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || request?.Name is null)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.UpdateGarageAsync(actor, garageId, version, request.Name, request.Timezone, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, GarageResources.Garage(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> RequestDeletionAsync(HttpContext context, Guid garageId, GarageStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.RequestDeletionAsync(actor, garageId, version, cancellationToken);
        return result.IsOk ? Results.StatusCode(StatusCodes.Status202Accepted) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> ListMembersAsync(HttpContext context, Guid garageId, GarageStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListMembersAsync(actor, garageId, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(GarageResources.Member), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    /// <summary>{id} é o user_id do membro: somente aquele membro desta garagem é alterado.</summary>
    private static async Task<IResult> ChangeMemberRoleAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        [FromBody] RoleRequest? request,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var role = GarageRoles.Parse(request?.Role);
        if (!ResourceHttp.TryReadIfMatch(context, out var version) || role is null or GarageRole.Owner)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ChangeMemberRoleAsync(actor, garageId, id, version, role.Value, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, GarageResources.Member(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> RevokeMemberAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.RevokeMemberAsync(actor, garageId, id, version, cancellationToken);
        return result.IsOk ? Results.NoContent() : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> TransferOwnershipAsync(
        HttpContext context,
        Guid garageId,
        [FromBody] TransferRequest? request,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || request?.MemberId is not { } memberId || memberId == Guid.Empty)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.TransferOwnershipAsync(actor, garageId, version, memberId, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, GarageResources.Garage(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> ListInvitesAsync(HttpContext context, Guid garageId, GarageStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListInvitesAsync(actor, garageId, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(GarageResources.Invite), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateInviteAsync(
        HttpContext context,
        Guid garageId,
        [FromBody] InviteRequest? request,
        GarageStore store,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var role = GarageRoles.Parse(request?.Role);
        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || !IsValidEmail(request?.Email) || role is null or GarageRole.Owner)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateInviteAsync(actor, garageId, key, request!.Email!, role.Value, cancellationToken);
        if (!result.IsOk)
        {
            return ResourceHttp.Problem(context, result.Status);
        }

        // Somente a criação original entrega o código ao e-mail convidado; replay nunca reenvia.
        if (result.Value!.Delivery is { } delivery && context.RequestServices.GetService<IInviteMessageSender>() is { } sender)
        {
            try
            {
                await sender.SendInviteCodeAsync(request.Email!.Trim(), delivery, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogInviteDeliveryFailed(loggers.CreateLogger("GarageMotor.Invites"), exception.GetType().Name, null);
            }
        }

        return Replay(context, result.Value.Operation);
    }

    private static async Task<IResult> RevokeInviteAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.RevokeInviteAsync(actor, garageId, id, cancellationToken);
        return result.IsOk ? Results.NoContent() : ResourceHttp.Problem(context, result.Status);
    }

    /// <summary>Código revelado uma única vez; a resposta herda no-store das convenções da API e nunca é logada.</summary>
    private static async Task<IResult> IssueInviteCodeAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.IssueInviteCodeAsync(actor, garageId, id, cancellationToken);
        if (!result.IsOk)
        {
            return ResourceHttp.Problem(context, result.Status);
        }

        context.Response.Headers.CacheControl = "no-store";
        var code = result.Value!;
        return Results.Json(new InviteCodeResponse(code.InviteId, code.Code, code.ExpiresUtc.UtcDateTime));
    }

    private static async Task<IResult> AcceptInviteAsync(
        HttpContext context,
        Guid id,
        [FromBody] AcceptRequest? request,
        GarageStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (request?.Token is null)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.AcceptInviteAsync(actor, id, request.Token, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, GarageResources.Invite(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    /// <summary>Replay devolve status, id, versão e corpo originais do recibo.</summary>
    internal static IResult Replay(HttpContext context, OperationResult operation)
    {
        var response = operation.Response;
        if (response.ETag is not null)
        {
            context.Response.Headers.ETag = response.ETag;
        }

        return Results.Text(response.JsonPayload ?? "{}", "application/json", System.Text.Encoding.UTF8, response.StatusCode);
    }

    private static bool IsValidEmail(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: >= 3 and <= 254 } &&
            MailAddress.TryCreate(trimmed, out var address) &&
            string.Equals(address.Address, trimmed, StringComparison.Ordinal) &&
            address.DisplayName.Length == 0;
    }

    private sealed record GarageRequest(string? Name, string? Timezone);

    private sealed record RoleRequest(string? Role);

    private sealed record TransferRequest(Guid? MemberId);

    private sealed record InviteRequest(string? Email, string? Role);

    private sealed record AcceptRequest(string? Token);

    private sealed record InviteCodeResponse(Guid InviteId, string Code, DateTime ExpiresUtc);
}
