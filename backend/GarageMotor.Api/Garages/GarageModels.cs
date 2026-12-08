using System.Text.Json;
using GarageMotor.Api.Operations;

namespace GarageMotor.Api.Garages;

public enum GarageRole
{
    Owner,
    Editor,
    Reader,
}

/// <summary>Resultado de domínio mapeado 1:1 para o contrato HTTP pela camada de endpoints.</summary>
public enum StoreStatus
{
    Ok,
    BadRequest,
    NotFound,
    Forbidden,
    Conflict,
    Unprocessable,
}

public readonly record struct StoreResult<T>(StoreStatus Status, T? Value)
{
    public bool IsOk => Status == StoreStatus.Ok;
}

public static class StoreResults
{
    public static StoreResult<T> Ok<T>(T value) => new(StoreStatus.Ok, value);

    public static StoreResult<T> Fail<T>(StoreStatus status) => new(status, default);
}

public sealed record GarageRecord(Guid Id, string Name, string Timezone, string State, Guid OwnerUserId, long Version);

public sealed record MemberRecord(Guid GarageId, Guid UserId, string DisplayName, string Role, string State, long Version);

public sealed record InviteRecord(
    Guid Id,
    Guid GarageId,
    string Email,
    string Role,
    string State,
    DateTimeOffset ExpiresUtc,
    long Version);

/// <summary>Código de convite revelado uma única vez; nunca persistido em claro, logado ou gravado em recibo.</summary>
public sealed record InviteCode(Guid InviteId, string Code, DateTimeOffset ExpiresUtc);

/// <summary>Criação idempotente de convite; Delivery só existe na criação original (para SMTP), nunca em replay.</summary>
public sealed record CreatedInvite(OperationResult Operation, InviteCode? Delivery);

public sealed record PageCursor(DateTime CreatedUtc, Guid Id);

public sealed record Page<T>(IReadOnlyList<T> Items, PageCursor? Next);

public static class GarageRoles
{
    public static string ToContract(GarageRole role) => role switch
    {
        GarageRole.Owner => "owner",
        GarageRole.Editor => "editor",
        _ => "reader",
    };

    public static GarageRole? Parse(string? value) => value switch
    {
        "owner" => GarageRole.Owner,
        "editor" => GarageRole.Editor,
        "reader" => GarageRole.Reader,
        _ => null,
    };
}

/// <summary>Serialização fechada dos recursos de `contracts/resources.schema.json`.</summary>
public static class GarageResources
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Garage(GarageRecord garage) => JsonSerializer.Serialize(
        new
        {
            id = garage.Id,
            version = garage.Version,
            kind = "garage",
            attributes = new { name = garage.Name, timezone = garage.Timezone, state = garage.State, ownerUserId = garage.OwnerUserId },
        },
        Options);

    public static string Member(MemberRecord member) => JsonSerializer.Serialize(
        new
        {
            id = member.UserId,
            version = member.Version,
            kind = "member",
            attributes = new { userId = member.UserId, displayName = member.DisplayName, role = member.Role, state = member.State },
        },
        Options);

    public static string Invite(InviteRecord invite) => JsonSerializer.Serialize(
        new
        {
            id = invite.Id,
            version = invite.Version,
            kind = "invite",
            attributes = new
            {
                email = invite.Email,
                role = invite.Role,
                state = invite.State,
                expiresUtc = invite.ExpiresUtc.UtcDateTime,
            },
        },
        Options);

    public static string ETag(long version) => $"\"{version}\"";
}
