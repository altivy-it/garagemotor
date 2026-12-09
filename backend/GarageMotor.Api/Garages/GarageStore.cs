using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using Npgsql;

namespace GarageMotor.Api.Garages;

/// <summary>
/// Garagens, membros, convites e propriedade (T023). Toda operação abre transação com contexto RLS da garagem
/// e revalida a membership ativa do ator; nenhuma garagem é acessível sem membership, e recurso de outra garagem
/// é indistinguível de inexistente (NotFound).
/// </summary>
public sealed class GarageStore(Database database, OperationStore operations)
{
    public const string DefaultTimezone = "America/Sao_Paulo";
    public const int DefaultPageSize = 50;
    public const int MaximumPageSize = 100;
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(72);

    private const string EffectiveInviteState =
        "CASE WHEN i.state = 'pending' AND i.expires_utc <= clock_timestamp() THEN 'expired' ELSE i.state END";

    private readonly Database database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));

    public async Task<StoreResult<OperationResult>> CreateGarageAsync(
        Guid actorId,
        Guid operationKey,
        string name,
        string? timezone,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        var normalizedTimezone = string.IsNullOrWhiteSpace(timezone) ? DefaultTimezone : timezone.Trim();
        if (normalizedName is null || !await IsValidTimezoneAsync(actorId, normalizedTimezone, cancellationToken))
        {
            return StoreResults.Fail<OperationResult>(StoreStatus.BadRequest);
        }

        var request = JsonSerializer.SerializeToElement(new { name = normalizedName, timezone = normalizedTimezone });
        var result = await operations.ExecuteAsync(
            actorId,
            operationKey,
            "createGarage",
            new OperationScope(OperationScopeKind.Actor, actorId, null),
            request,
            async (connection, transaction, token) =>
            {
                var garageId = Guid.CreateVersion7();
                await SetGarageContextAsync(connection, transaction, garageId, token);
                await using (var insert = new NpgsqlCommand(
                    """
                    INSERT INTO garagemotor.garages (garage_id, name, timezone, owner_user_id)
                    VALUES (@garage_id, @name, @timezone, @actor_id);
                    INSERT INTO garagemotor.members (garage_id, user_id, role)
                    VALUES (@garage_id, @actor_id, 'owner');
                    """,
                    connection,
                    transaction))
                {
                    insert.Parameters.AddWithValue("garage_id", garageId);
                    insert.Parameters.AddWithValue("name", normalizedName);
                    insert.Parameters.AddWithValue("timezone", normalizedTimezone);
                    insert.Parameters.AddWithValue("actor_id", actorId);
                    await insert.ExecuteNonQueryAsync(token);
                }

                var garage = new GarageRecord(garageId, normalizedName, normalizedTimezone, "active", actorId, 1);
                return new OperationResponse(201, garageId, 1, GarageResources.ETag(1), GarageResources.Garage(garage), garageId);
            },
            (connection, transaction, response, token) =>
                IsActiveMemberAsync(connection, transaction, response.GarageId!.Value, actorId, token),
            cancellationToken);
        return FromOperation(result);
    }

    public async Task<Page<GarageRecord>> ListGaragesAsync(
        Guid actorId,
        int limit = DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default)
    {
        var size = ClampPageSize(limit);
        return await database.ExecuteInTransactionAsync(actorId, null, async (connection, transaction, token) =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT g.garage_id, g.name, g.timezone, g.state, g.owner_user_id, g.version, g.created_utc
                FROM garagemotor.garages g
                JOIN garagemotor.members m ON m.garage_id = g.garage_id
                WHERE m.user_id = @actor_id AND m.state = 'active' AND g.state = 'active'
                  AND (@after_created IS NULL OR (g.created_utc, g.garage_id) > (@after_created, @after_id))
                ORDER BY g.created_utc, g.garage_id
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("actor_id", actorId);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var items = new List<(GarageRecord Garage, DateTime CreatedUtc)>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                items.Add((ReadGarage(reader), reader.GetDateTime(6)));
            }

            return ToPage(items, size, item => item.Garage, item => new PageCursor(item.CreatedUtc, item.Garage.Id));
        }, cancellationToken);
    }

    public Task<StoreResult<(GarageRecord Garage, GarageRole Role)>> GetGarageAsync(
        Guid actorId,
        Guid garageId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var garage = await FindGarageAsync(connection, transaction, garageId, forUpdate: false, token);
            return garage is null
                ? StoreResults.Fail<(GarageRecord, GarageRole)>(StoreStatus.NotFound)
                : StoreResults.Ok<(GarageRecord, GarageRole)>((garage, role));
        }, cancellationToken);

    public async Task<StoreResult<GarageRecord>> UpdateGarageAsync(
        Guid actorId,
        Guid garageId,
        long expectedVersion,
        string name,
        string? timezone,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        var normalizedTimezone = string.IsNullOrWhiteSpace(timezone) ? DefaultTimezone : timezone.Trim();
        if (normalizedName is null || !await IsValidTimezoneAsync(actorId, normalizedTimezone, cancellationToken))
        {
            return StoreResults.Fail<GarageRecord>(StoreStatus.BadRequest);
        }

        return await ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (role != GarageRole.Owner)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Forbidden);
            }

            var garage = await FindGarageAsync(connection, transaction, garageId, forUpdate: true, token);
            if (garage is null)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.NotFound);
            }

            if (garage.Version != expectedVersion)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Conflict);
            }

            if (garage.State != "active")
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Unprocessable);
            }

            await using var update = new NpgsqlCommand(
                """
                UPDATE garagemotor.garages
                SET name = @name, timezone = @timezone, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id
                """,
                connection,
                transaction);
            update.Parameters.AddWithValue("name", normalizedName);
            update.Parameters.AddWithValue("timezone", normalizedTimezone);
            update.Parameters.AddWithValue("garage_id", garageId);
            await update.ExecuteNonQueryAsync(token);
            return StoreResults.Ok<GarageRecord>(garage with
            {
                Name = normalizedName,
                Timezone = normalizedTimezone,
                Version = garage.Version + 1,
            });
        }, cancellationToken);
    }

    /// <summary>
    /// `requestGarageDeletion` (US6): owner com If-Match. Marca a garagem `deleting` (some para todos e não aceita
    /// escritas) e registra o pedido uma única vez com prazo absoluto de 30 dias; o worker remove dados e arquivos.
    /// </summary>
    public Task<StoreResult<GarageRecord>> RequestDeletionAsync(
        Guid actorId,
        Guid garageId,
        long expectedVersion,
        CancellationToken cancellationToken = default) =>
        ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var garage = await FindGarageAsync(connection, transaction, garageId, forUpdate: true, token);
            if (garage is null || garage.State != "active")
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.NotFound);
            }

            if (garage.Version != expectedVersion)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Conflict);
            }

            await using (var update = new NpgsqlCommand(
                "UPDATE garagemotor.garages SET state = 'deleting', version = version + 1, changed_utc = clock_timestamp() WHERE garage_id = @garage_id",
                connection,
                transaction))
            {
                update.Parameters.AddWithValue("garage_id", garageId);
                await update.ExecuteNonQueryAsync(token);
            }

            await Operations.DeletionAuthorityStore.RecordRequestAsync(connection, transaction, garageId, token);
            return StoreResults.Ok(garage with { State = "deleting", Version = garage.Version + 1 });
        }, cancellationToken);

    public Task<StoreResult<Page<MemberRecord>>> ListMembersAsync(
        Guid actorId,
        Guid garageId,
        int limit = DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = ClampPageSize(limit);
            await using var command = new NpgsqlCommand(
                """
                SELECT m.garage_id, m.user_id, u.display_name, m.role, m.state, m.version, m.created_utc
                FROM garagemotor.members m
                JOIN garagemotor.users u ON u.user_id = m.user_id
                WHERE m.garage_id = @garage_id
                  AND (@after_created IS NULL OR (m.created_utc, m.user_id) > (@after_created, @after_id))
                ORDER BY m.created_utc, m.user_id
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var items = new List<(MemberRecord Member, DateTime CreatedUtc)>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                items.Add((ReadMember(reader), reader.GetDateTime(6)));
            }

            return StoreResults.Ok<Page<MemberRecord>>(
                ToPage(items, size, item => item.Member, item => new PageCursor(item.CreatedUtc, item.Member.UserId)));
        }, cancellationToken);

    /// <summary>Altera somente o membro cujo user_id é {id}; owner não muda de papel por esta operação.</summary>
    public Task<StoreResult<MemberRecord>> ChangeMemberRoleAsync(
        Guid actorId,
        Guid garageId,
        Guid memberUserId,
        long expectedVersion,
        GarageRole newRole,
        CancellationToken cancellationToken = default)
    {
        if (newRole == GarageRole.Owner)
        {
            return Task.FromResult(StoreResults.Fail<MemberRecord>(StoreStatus.BadRequest));
        }

        return ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var member = await FindMemberAsync(connection, transaction, garageId, memberUserId, token);
            if (member is null)
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.NotFound);
            }

            if (member.Version != expectedVersion)
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.Conflict);
            }

            if (member.Role == "owner" || member.State != "active")
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.Unprocessable);
            }

            var role = GarageRoles.ToContract(newRole);
            await UpdateMemberAsync(connection, transaction, garageId, memberUserId, role, "active", token);
            return StoreResults.Ok<MemberRecord>(member with { Role = role, Version = member.Version + 1 });
        }, cancellationToken);
    }

    /// <summary>Revoga somente o membro {id}; o owner (último e único) não pode ser revogado nem sair.</summary>
    public Task<StoreResult<MemberRecord>> RevokeMemberAsync(
        Guid actorId,
        Guid garageId,
        Guid memberUserId,
        long expectedVersion,
        CancellationToken cancellationToken = default) =>
        ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var member = await FindMemberAsync(connection, transaction, garageId, memberUserId, token);
            if (member is null)
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.NotFound);
            }

            if (member.Version != expectedVersion)
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.Conflict);
            }

            if (member.Role == "owner" || member.State != "active")
            {
                return StoreResults.Fail<MemberRecord>(StoreStatus.Unprocessable);
            }

            await UpdateMemberAsync(connection, transaction, garageId, memberUserId, member.Role, "revoked", token);
            return StoreResults.Ok<MemberRecord>(member with { State = "revoked", Version = member.Version + 1 });
        }, cancellationToken);

    /// <summary>
    /// Transferência atômica: o owner anterior vira editor e o membro ativo indicado vira o único owner,
    /// com garages.owner_user_id coerente (verificado também pelo trigger deferido no commit).
    /// </summary>
    public Task<StoreResult<GarageRecord>> TransferOwnershipAsync(
        Guid actorId,
        Guid garageId,
        long expectedGarageVersion,
        Guid newOwnerUserId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var garage = await FindGarageAsync(connection, transaction, garageId, forUpdate: true, token);
            if (garage is null)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.NotFound);
            }

            if (newOwnerUserId == actorId)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Unprocessable);
            }

            var heir = await FindMemberAsync(connection, transaction, garageId, newOwnerUserId, token);
            if (heir is null || heir.State != "active")
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.NotFound);
            }

            if (garage.Version != expectedGarageVersion)
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Conflict);
            }

            if (garage.State != "active")
            {
                return StoreResults.Fail<GarageRecord>(StoreStatus.Unprocessable);
            }

            // Ordem importa: o índice único de owner não é deferível.
            await UpdateMemberAsync(connection, transaction, garageId, actorId, "editor", "active", token);
            await UpdateMemberAsync(connection, transaction, garageId, newOwnerUserId, "owner", "active", token);
            await using (var update = new NpgsqlCommand(
                """
                UPDATE garagemotor.garages
                SET owner_user_id = @owner, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id
                """,
                connection,
                transaction))
            {
                update.Parameters.AddWithValue("owner", newOwnerUserId);
                update.Parameters.AddWithValue("garage_id", garageId);
                await update.ExecuteNonQueryAsync(token);
            }

            return StoreResults.Ok<GarageRecord>(garage with { OwnerUserId = newOwnerUserId, Version = garage.Version + 1 });
        }, cancellationToken);

    /// <summary>
    /// Convite idempotente por ator/garagem/chave/conteúdo. O papel é verificado antes do recibo (403 não vira 409)
    /// e revalidado no replay. O código gerado na criação só é devolvido como Delivery para envio SMTP.
    /// </summary>
    public async Task<StoreResult<CreatedInvite>> CreateInviteAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        string email,
        GarageRole role,
        CancellationToken cancellationToken = default)
    {
        if (role == GarageRole.Owner || string.IsNullOrWhiteSpace(email))
        {
            return StoreResults.Fail<CreatedInvite>(StoreStatus.BadRequest);
        }

        var normalizedEmail = IdentityStore.NormalizeEmail(email);
        if (normalizedEmail.Length is < 3 or > 254)
        {
            return StoreResults.Fail<CreatedInvite>(StoreStatus.BadRequest);
        }

        var access = await RequireOwnerAsync(actorId, garageId, cancellationToken);
        if (access != StoreStatus.Ok)
        {
            return StoreResults.Fail<CreatedInvite>(access);
        }

        var roleName = GarageRoles.ToContract(role);
        InviteCode? delivery = null;
        var request = JsonSerializer.SerializeToElement(new { email = normalizedEmail, role = roleName });
        OperationResult result;
        try
        {
            result = await operations.ExecuteAsync(
                actorId,
                operationKey,
                "createInvite",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                request,
                async (connection, transaction, token) =>
                {
                    if (await FindActiveRoleAsync(connection, transaction, garageId, actorId, token) != GarageRole.Owner)
                    {
                        throw new StoreRejection(StoreStatus.Forbidden);
                    }

                    var inviteId = Guid.CreateVersion7();
                    var code = GenerateCode();
                    await using var insert = new NpgsqlCommand(
                        """
                        WITH now_utc AS (SELECT clock_timestamp() AS ts)
                        INSERT INTO garagemotor.invites
                            (invite_id, garage_id, email_normalized, role, token_hash, created_by_user_id, created_utc, expires_utc)
                        SELECT @invite_id, @garage_id, @email, @role, @token_hash, @actor_id, ts, ts + @lifetime
                        FROM now_utc
                        RETURNING expires_utc
                        """,
                        connection,
                        transaction);
                    insert.Parameters.AddWithValue("invite_id", inviteId);
                    insert.Parameters.AddWithValue("garage_id", garageId);
                    insert.Parameters.AddWithValue("email", normalizedEmail);
                    insert.Parameters.AddWithValue("role", roleName);
                    insert.Parameters.AddWithValue("token_hash", HashCode(code));
                    insert.Parameters.AddWithValue("actor_id", actorId);
                    insert.Parameters.AddWithValue("lifetime", InviteLifetime);
                    var expires = new DateTimeOffset((DateTime)(await insert.ExecuteScalarAsync(token))!, TimeSpan.Zero);
                    delivery = new InviteCode(inviteId, code, expires);
                    var invite = new InviteRecord(inviteId, garageId, normalizedEmail, roleName, "pending", expires, 1);
                    return new OperationResponse(201, inviteId, 1, GarageResources.ETag(1), GarageResources.Invite(invite), garageId);
                },
                async (connection, transaction, _, token) =>
                    await FindActiveRoleAsync(connection, transaction, garageId, actorId, token) == GarageRole.Owner,
                cancellationToken);
        }
        catch (StoreRejection rejection)
        {
            return StoreResults.Fail<CreatedInvite>(rejection.Status);
        }

        var mapped = FromOperation(result);
        return mapped.IsOk
            ? StoreResults.Ok<CreatedInvite>(new CreatedInvite(result, result.IsReplay ? null : delivery))
            : StoreResults.Fail<CreatedInvite>(mapped.Status);
    }

    /// <summary>Convites da garagem para o owner, mais recentes primeiro, com estado efetivo; sem código ou hash.</summary>
    public async Task<StoreResult<Page<InviteRecord>>> ListInvitesAsync(
        Guid actorId,
        Guid garageId,
        int limit = DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default)
    {
        var size = ClampPageSize(limit);
        return await ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (role != GarageRole.Owner)
            {
                return StoreResults.Fail<Page<InviteRecord>>(StoreStatus.Forbidden);
            }

            await using var command = new NpgsqlCommand(
                $"""
                SELECT i.invite_id, i.garage_id, i.email_normalized, i.role, {EffectiveInviteState}, i.expires_utc, i.version, i.created_utc
                FROM garagemotor.invites i
                WHERE i.garage_id = @garage_id
                  AND (@after_created IS NULL OR (i.created_utc, i.invite_id) < (@after_created, @after_id))
                ORDER BY i.created_utc DESC, i.invite_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var items = new List<(InviteRecord Invite, DateTime CreatedUtc)>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                items.Add((ReadInvite(reader), reader.GetDateTime(7)));
            }

            return StoreResults.Ok(ToPage(items, size, item => item.Invite, item => new PageCursor(item.CreatedUtc, item.Invite.Id)));
        }, cancellationToken);
    }

    /// <summary>Gera novo código para convite pendente e não expirado, invalidando o anterior, sem prorrogar o prazo.</summary>
    public Task<StoreResult<InviteCode>> IssueInviteCodeAsync(
        Guid actorId,
        Guid garageId,
        Guid inviteId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var invite = await FindInviteAsync(connection, transaction, garageId, inviteId, token);
            if (invite is null)
            {
                return StoreResults.Fail<InviteCode>(StoreStatus.NotFound);
            }

            if (invite.State != "pending")
            {
                return StoreResults.Fail<InviteCode>(StoreStatus.Unprocessable);
            }

            var code = GenerateCode();
            await using var update = new NpgsqlCommand(
                """
                UPDATE garagemotor.invites SET token_hash = @token_hash, changed_utc = clock_timestamp()
                WHERE invite_id = @invite_id AND garage_id = @garage_id
                """,
                connection,
                transaction);
            update.Parameters.AddWithValue("token_hash", HashCode(code));
            update.Parameters.AddWithValue("invite_id", inviteId);
            update.Parameters.AddWithValue("garage_id", garageId);
            await update.ExecuteNonQueryAsync(token);
            return StoreResults.Ok<InviteCode>(new InviteCode(inviteId, code, invite.ExpiresUtc));
        }, cancellationToken);

    public Task<StoreResult<InviteRecord>> RevokeInviteAsync(
        Guid actorId,
        Guid garageId,
        Guid inviteId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsOwnerAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var invite = await FindInviteAsync(connection, transaction, garageId, inviteId, token);
            if (invite is null)
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.NotFound);
            }

            if (invite.State != "pending")
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
            }

            await using var update = new NpgsqlCommand(
                """
                UPDATE garagemotor.invites SET state = 'revoked', version = version + 1, changed_utc = clock_timestamp()
                WHERE invite_id = @invite_id AND garage_id = @garage_id
                """,
                connection,
                transaction);
            update.Parameters.AddWithValue("invite_id", inviteId);
            update.Parameters.AddWithValue("garage_id", garageId);
            await update.ExecuteNonQueryAsync(token);
            return StoreResults.Ok<InviteRecord>(invite with { State = "revoked", Version = invite.Version + 1 });
        }, cancellationToken);

    /// <summary>
    /// Aceite de uso único pela conta cujo e-mail normalizado corresponde ao convite. Convite inexistente, de outra
    /// conta, expirado, revogado, já aceito ou código divergente são recusados igualmente (Unprocessable).
    /// </summary>
    public Task<StoreResult<InviteRecord>> AcceptInviteAsync(
        Guid actorId,
        Guid inviteId,
        string code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 64)
        {
            return Task.FromResult(StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable));
        }

        return database.ExecuteInTransactionAsync(actorId, null, async (connection, transaction, token) =>
        {
            Guid? garageId;
            await using (var lookup = new NpgsqlCommand("SELECT garagemotor.invite_garage(@invite_id)", connection, transaction))
            {
                lookup.Parameters.AddWithValue("invite_id", inviteId);
                var value = await lookup.ExecuteScalarAsync(token);
                garageId = value is Guid id ? id : null;
            }

            if (garageId is null)
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
            }

            await SetGarageContextAsync(connection, transaction, garageId.Value, token);
            byte[] storedHash;
            InviteRecord invite;
            await using (var select = new NpgsqlCommand(
                $"""
                SELECT i.invite_id, i.garage_id, i.email_normalized, i.role, {EffectiveInviteState}, i.expires_utc, i.version, i.token_hash
                FROM garagemotor.invites i
                WHERE i.invite_id = @invite_id
                FOR UPDATE
                """,
                connection,
                transaction))
            {
                select.Parameters.AddWithValue("invite_id", inviteId);
                await using var reader = await select.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token))
                {
                    return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
                }

                invite = ReadInvite(reader);
                storedHash = (byte[])reader[7];
            }

            if (await FindGarageAsync(connection, transaction, garageId.Value, forUpdate: false, token) is not { State: "active" })
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
            }

            var email = await FindActorEmailAsync(connection, transaction, actorId, token);
            var codeMatches = CryptographicOperations.FixedTimeEquals(storedHash, HashCode(code));
            if (!codeMatches || invite.State != "pending" || !string.Equals(email, invite.Email, StringComparison.Ordinal))
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
            }

            var existing = await FindMemberAsync(connection, transaction, garageId.Value, actorId, token);
            if (existing is { State: "active" })
            {
                return StoreResults.Fail<InviteRecord>(StoreStatus.Unprocessable);
            }

            if (existing is null)
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO garagemotor.members (garage_id, user_id, role) VALUES (@garage_id, @user_id, @role)",
                    connection,
                    transaction);
                insert.Parameters.AddWithValue("garage_id", garageId.Value);
                insert.Parameters.AddWithValue("user_id", actorId);
                insert.Parameters.AddWithValue("role", invite.Role);
                await insert.ExecuteNonQueryAsync(token);
            }
            else
            {
                await UpdateMemberAsync(connection, transaction, garageId.Value, actorId, invite.Role, "active", token);
            }

            await using (var accept = new NpgsqlCommand(
                """
                UPDATE garagemotor.invites
                SET state = 'accepted', accepted_by_user_id = @user_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE invite_id = @invite_id AND state = 'pending'
                """,
                connection,
                transaction))
            {
                accept.Parameters.AddWithValue("user_id", actorId);
                accept.Parameters.AddWithValue("invite_id", inviteId);
                if (await accept.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new InvalidOperationException("Invite acceptance lost its row lock.");
                }
            }

            return StoreResults.Ok<InviteRecord>(invite with { State = "accepted", Version = invite.Version + 1 });
        }, cancellationToken);
    }

    /// <summary>
    /// Executa a operação com contexto RLS da garagem após revalidar a membership ativa do ator.
    /// Sem membership ativa (ou garagem inexistente), devolve NotFound sem executar nada.
    /// Usado também pelas stores de recursos da garagem (veículos e seguintes).
    /// </summary>
    public Task<StoreResult<T>> ExecuteAsMemberAsync<T>(
        Guid actorId,
        Guid garageId,
        Func<NpgsqlConnection, NpgsqlTransaction, GarageRole, CancellationToken, Task<StoreResult<T>>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return database.ExecuteInTransactionAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var role = await FindActiveRoleAsync(connection, transaction, garageId, actorId, token);
            return role is null ? StoreResults.Fail<T>(StoreStatus.NotFound) : await operation(connection, transaction, role.Value, token);
        }, cancellationToken);
    }

    /// <summary>Papel ativo do ator na garagem do contexto atual, ou null.</summary>
    public static async Task<GarageRole?> FindActiveRoleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT m.role FROM garagemotor.members m
            JOIN garagemotor.garages g ON g.garage_id = m.garage_id
            WHERE m.garage_id = @garage_id AND m.user_id = @user_id AND m.state = 'active' AND g.state = 'active'
            FOR SHARE OF m
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("user_id", actorId);
        return GarageRoles.Parse(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    public static string GenerateCode() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] HashCode(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    private Task<StoreResult<T>> ExecuteAsOwnerAsync<T>(
        Guid actorId,
        Guid garageId,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<StoreResult<T>>> operation,
        CancellationToken cancellationToken) =>
        ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (role != GarageRole.Owner)
            {
                return StoreResults.Fail<T>(StoreStatus.Forbidden);
            }

            // Serializa mudanças de membership/propriedade da mesma garagem.
            await using (var lockGarage = new NpgsqlCommand(
                "SELECT 1 FROM garagemotor.garages WHERE garage_id = @garage_id FOR UPDATE",
                connection,
                transaction))
            {
                lockGarage.Parameters.AddWithValue("garage_id", garageId);
                await lockGarage.ExecuteNonQueryAsync(token);
            }

            if (await FindActiveRoleAsync(connection, transaction, garageId, actorId, token) != GarageRole.Owner)
            {
                return StoreResults.Fail<T>(StoreStatus.Forbidden);
            }

            return await operation(connection, transaction, token);
        }, cancellationToken);

    private async Task<StoreStatus> RequireOwnerAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(role == GarageRole.Owner ? StoreResults.Ok<bool>(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)),
            cancellationToken);
        return result.Status;
    }

    private Task<bool> IsValidTimezoneAsync(Guid actorId, string timezone, CancellationToken cancellationToken)
    {
        if (timezone.Length > 100)
        {
            return Task.FromResult(false);
        }

        return database.ExecuteInTransactionAsync(actorId, null, async (connection, transaction, token) =>
        {
            // Somente nomes IANA de região (Area/Local); abreviações e offsets POSIX são recusados.
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_timezone_names WHERE name = @name AND name LIKE '%/%' AND name NOT LIKE 'Etc/%' AND name NOT LIKE 'posix/%' AND name NOT LIKE 'right/%')",
                connection,
                transaction);
            command.Parameters.AddWithValue("name", timezone);
            return (bool)(await command.ExecuteScalarAsync(token))!;
        }, cancellationToken);
    }

    private static async Task<bool> IsActiveMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT garagemotor.is_active_member(@garage_id, @user_id)", connection, transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("user_id", actorId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task SetGarageContextAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('app.garage_id', @garage_id, true)", connection, transaction);
        command.Parameters.AddWithValue("garage_id", garageId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<GarageRecord?> FindGarageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT garage_id, name, timezone, state, owner_user_id, version FROM garagemotor.garages WHERE garage_id = @garage_id" +
            (forUpdate ? " FOR UPDATE" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadGarage(reader) : null;
    }

    private static async Task<MemberRecord?> FindMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT m.garage_id, m.user_id, u.display_name, m.role, m.state, m.version
            FROM garagemotor.members m
            JOIN garagemotor.users u ON u.user_id = m.user_id
            WHERE m.garage_id = @garage_id AND m.user_id = @user_id
            FOR UPDATE OF m
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadMember(reader) : null;
    }

    private static async Task<InviteRecord?> FindInviteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid inviteId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT i.invite_id, i.garage_id, i.email_normalized, i.role, {EffectiveInviteState}, i.expires_utc, i.version
            FROM garagemotor.invites i
            WHERE i.garage_id = @garage_id AND i.invite_id = @invite_id
            FOR UPDATE
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("invite_id", inviteId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadInvite(reader) : null;
    }

    private static async Task<string?> FindActorEmailAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT email_normalized FROM garagemotor.users WHERE user_id = @user_id AND state = 'active'",
            connection,
            transaction);
        command.Parameters.AddWithValue("user_id", actorId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task UpdateMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid userId,
        string role,
        string state,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE garagemotor.members
            SET role = @role, state = @state, version = version + 1, changed_utc = clock_timestamp()
            WHERE garage_id = @garage_id AND user_id = @user_id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("user_id", userId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Membership update did not match exactly one row.");
        }
    }

    private static GarageRecord ReadGarage(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetGuid(4), reader.GetInt64(5));

    private static MemberRecord ReadMember(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5));

    private static InviteRecord ReadInvite(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero),
        reader.GetInt64(6));

    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: >= 1 and <= 100 } ? trimmed : null;
    }

    private static int ClampPageSize(int limit) => Math.Clamp(limit, 1, MaximumPageSize);

    private static void AddCursor(NpgsqlCommand command, PageCursor? after)
    {
        command.Parameters.Add(new NpgsqlParameter("after_created", NpgsqlTypes.NpgsqlDbType.TimestampTz)
        {
            Value = after is null ? DBNull.Value : DateTime.SpecifyKind(after.CreatedUtc, DateTimeKind.Utc),
        });
        command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = after is null ? DBNull.Value : after.Id,
        });
    }

    private static Page<TItem> ToPage<TRow, TItem>(
        List<TRow> rows,
        int size,
        Func<TRow, TItem> select,
        Func<TRow, PageCursor> cursor)
    {
        var hasMore = rows.Count > size;
        var page = rows.Take(size).ToList();
        return new Page<TItem>(page.Select(select).ToList(), hasMore ? cursor(page[^1]) : null);
    }

    private static StoreResult<OperationResult> FromOperation(OperationResult result) => result.Response.StatusCode switch
    {
        409 => StoreResults.Fail<OperationResult>(StoreStatus.Conflict),
        404 => StoreResults.Fail<OperationResult>(StoreStatus.NotFound),
        _ => StoreResults.Ok<OperationResult>(result),
    };

    private sealed class StoreRejection(StoreStatus status) : Exception
    {
        public StoreStatus Status { get; } = status;
    }
}
