using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using Npgsql;

namespace GarageMotor.Api.Documents;

public sealed record AttachmentParent(string? Kind, Guid? Id);

public sealed record AttachmentRecord(
    Guid Id,
    Guid GarageId,
    string ParentKind,
    Guid ParentId,
    DateOnly? ParentDate,
    string OriginalName,
    string MediaType,
    long SizeBytes,
    string? Sha256,
    string StorageKey,
    string State,
    long Version);

/// <summary>Conteúdo conferido pronto para envio; quem recebe fecha o stream.</summary>
public sealed record AttachmentDownload(AttachmentRecord Record, Stream Content);

/// <summary>Motivo de recusa de domínio que o cliente precisa distinguir (422 tipado).</summary>
public enum AttachmentProblem
{
    None,
    Limit,
}

/// <summary>
/// Comprovantes (T054). Owner/editor enviam e removem; reader lista e baixa. A criação é idempotente: dentro da
/// operação, o pai (despesa ativa ou manutenção da garagem) é bloqueado, o limite de cinco é conferido, a linha é
/// inserida como `ready` e o arquivo sai do staging para o lugar final antes do commit. Falha antes do commit não deixa
/// linha nem recibo; o arquivo já movido é removido quando o banco confirma que não há linha, e o que sobrar (queda do
/// processo) é coletado pela reconciliação após 24 horas. Remover marca `deleting` e coleta o arquivo depois do commit.
/// </summary>
public sealed class DocumentStore(GarageStore garages, OperationStore operations, AuditStore audit, PrivateFileStore files)
{
    public const int MaximumPerParent = 5;

    private static readonly string[] ParentKinds = ["expense", "maintenance"];
    private static readonly string[] Fields = ["mediaType", "originalName", "parentId", "parentKind", "sizeBytes"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string Columns =
        "attachment_id, garage_id, parent_kind, COALESCE(expense_id, maintenance_id), expense_date, original_name, media_type, size_bytes, sha256, storage_key, state, version";

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly AuditStore audit = audit ?? throw new ArgumentNullException(nameof(audit));
    private readonly PrivateFileStore files = files ?? throw new ArgumentNullException(nameof(files));

    public static AttachmentParent? Normalize(AttachmentParent parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return parent.Kind is not null && ParentKinds.Contains(parent.Kind, StringComparer.Ordinal) && parent.Id is { } id && id != Guid.Empty ? parent : null;
    }

    /// <summary>Papel de escrita conferido antes de receber o arquivo, para recusar cedo sem staging.</summary>
    public Task<StoreResult<bool>> RequireWriterAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(CanWrite(role) ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)), cancellationToken);

    public async Task<StoreResult<OperationResult>> CreateAsync(Guid actorId, Guid garageId, Guid key, AttachmentParent parent, StagedFile staged, string? traceId = null, CancellationToken cancellationToken = default) =>
        (await CreateDetailedAsync(actorId, garageId, key, parent, staged, traceId, cancellationToken)).Result;

    /// <summary>Cria a partir do staging; o staging é sempre descartado ao final (movido ou removido).</summary>
    public async Task<(StoreResult<OperationResult> Result, AttachmentProblem Problem)> CreateDetailedAsync(
        Guid actorId, Guid garageId, Guid key, AttachmentParent parent, StagedFile staged, string? traceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staged);
        string? promotedKey = null;
        try
        {
            var normalized = Normalize(parent);
            if (normalized is null)
            {
                return (StoreResults.Fail<OperationResult>(StoreStatus.BadRequest), AttachmentProblem.None);
            }

            var access = await RequireWriterAsync(actorId, garageId, cancellationToken);
            if (!access.IsOk)
            {
                return (StoreResults.Fail<OperationResult>(access.Status), AttachmentProblem.None);
            }

            // O conteúdo entra no hash pela integridade: mesma chave com outro arquivo ou outro nome é conflito.
            var request = new { parentKind = normalized.Kind, parentId = normalized.Id, staged.OriginalName, staged.MediaType, staged.SizeBytes, staged.Sha256 };
            var result = await operations.ExecuteAsync(
                actorId,
                key,
                "createAttachment",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(request, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)))
                    {
                        throw new Rejection(StoreStatus.Forbidden);
                    }

                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
                    {
                        throw new Rejection(StoreStatus.Unprocessable);
                    }

                    var parentDate = await LockParentAsync(connection, transaction, garageId, normalized, token);
                    if (await CountActiveAsync(connection, transaction, garageId, normalized, token) >= MaximumPerParent)
                    {
                        throw new Rejection(StoreStatus.Unprocessable, AttachmentProblem.Limit);
                    }

                    var record = new AttachmentRecord(Guid.CreateVersion7(), garageId, normalized.Kind!, normalized.Id!.Value, parentDate, staged.OriginalName, staged.MediaType,
                        staged.SizeBytes, staged.Sha256, PrivateFileStore.NewStorageKey(), "ready", 1);
                    await InsertAsync(connection, transaction, record, actorId, token);
                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createAttachment", record.Id.ToString("D"), Fields, traceId, token);
                    promotedKey = record.StorageKey;
                    files.Promote(staged, garageId, record.StorageKey);
                    return new OperationResponse(201, record.Id, 1, GarageResources.ETag(1), Serialize(record), garageId);
                },
                async (connection, transaction, response, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)) &&
                    response.ResourceId is { } id &&
                    await FindAsync(connection, transaction, garageId, id, forUpdate: false, token) is { State: "ready" },
                cancellationToken);
            promotedKey = null;
            return result.Response.StatusCode switch
            {
                409 => (StoreResults.Fail<OperationResult>(StoreStatus.Conflict), AttachmentProblem.None),
                404 => (StoreResults.Fail<OperationResult>(StoreStatus.NotFound), AttachmentProblem.None),
                _ => (StoreResults.Ok(result), AttachmentProblem.None),
            };
        }
        catch (Rejection rejection)
        {
            return (StoreResults.Fail<OperationResult>(rejection.Status), rejection.Problem);
        }
        finally
        {
            files.Discard(staged);
            if (promotedKey is not null)
            {
                await RemoveIfUnreferencedAsync(actorId, garageId, promotedKey);
            }
        }
    }

    public Task<StoreResult<IReadOnlyList<AttachmentRecord>>> ListAsync(Guid actorId, Guid garageId, AttachmentParent parent, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(parent);
        if (normalized is null)
        {
            return Task.FromResult(StoreResults.Fail<IReadOnlyList<AttachmentRecord>>(StoreStatus.BadRequest));
        }

        return garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {Columns} FROM garagemotor.attachments
                WHERE garage_id = @g AND parent_kind = @kind AND COALESCE(expense_id, maintenance_id) = @parent AND state <> 'deleting'
                ORDER BY created_utc, attachment_id
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            command.Parameters.AddWithValue("kind", normalized.Kind!);
            command.Parameters.AddWithValue("parent", normalized.Id!.Value);
            return StoreResults.Ok<IReadOnlyList<AttachmentRecord>>(await ReadAllAsync(command, token));
        }, cancellationToken);
    }

    /// <summary>Todos os comprovantes prontos da garagem, para a exportação familiar (o chamador confere o papel).</summary>
    public Task<StoreResult<IReadOnlyList<AttachmentRecord>>> ListReadyAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT {Columns} FROM garagemotor.attachments WHERE garage_id = @g AND state = 'ready' ORDER BY created_utc, attachment_id",
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            return StoreResults.Ok<IReadOnlyList<AttachmentRecord>>(await ReadAllAsync(command, token));
        }, cancellationToken);

    /// <summary>
    /// Download autorizado a cada chamada: membership ativa e linha `ready`. O arquivo é conferido (tamanho e SHA-256)
    /// antes de ser entregue; divergência ou ausência é conflito e nada é servido.
    /// </summary>
    public async Task<StoreResult<AttachmentDownload>> OpenAsync(Guid actorId, Guid garageId, Guid id, CancellationToken cancellationToken = default)
    {
        var found = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
            await FindAsync(connection, transaction, garageId, id, forUpdate: false, token) is { State: "ready" } record
                ? StoreResults.Ok(record)
                : StoreResults.Fail<AttachmentRecord>(StoreStatus.NotFound), cancellationToken);
        if (!found.IsOk)
        {
            return StoreResults.Fail<AttachmentDownload>(found.Status);
        }

        var record = found.Value!;
        var stream = files.OpenRead(garageId, record.StorageKey);
        if (stream is null)
        {
            return StoreResults.Fail<AttachmentDownload>(StoreStatus.Conflict);
        }

        try
        {
            if (stream.Length != record.SizeBytes)
            {
                await stream.DisposeAsync();
                return StoreResults.Fail<AttachmentDownload>(StoreStatus.Conflict);
            }

            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!string.Equals(hash, record.Sha256, StringComparison.Ordinal))
            {
                await stream.DisposeAsync();
                return StoreResults.Fail<AttachmentDownload>(StoreStatus.Conflict);
            }

            stream.Position = 0;
            return StoreResults.Ok(new AttachmentDownload(record, stream));
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Marca `deleting` (If-Match) e coleta o arquivo após o commit; falha na coleta fica para a reconciliação.</summary>
    public async Task<StoreResult<AttachmentRecord>> DeleteAsync(Guid actorId, Guid garageId, Guid id, long expectedVersion, string? traceId = null, CancellationToken cancellationToken = default)
    {
        StoreResult<AttachmentRecord> result;
        try
        {
            result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
            {
                if (!CanWrite(role))
                {
                    return StoreResults.Fail<AttachmentRecord>(StoreStatus.Forbidden);
                }

                if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
                {
                    return StoreResults.Fail<AttachmentRecord>(StoreStatus.Unprocessable);
                }

                var existing = await FindAsync(connection, transaction, garageId, id, forUpdate: true, token);
                if (existing is null || existing.State == "deleting")
                {
                    return StoreResults.Fail<AttachmentRecord>(StoreStatus.NotFound);
                }

                if (existing.Version != expectedVersion)
                {
                    return StoreResults.Fail<AttachmentRecord>(StoreStatus.Conflict);
                }

                await using (var update = new NpgsqlCommand(
                    """
                    UPDATE garagemotor.attachments
                    SET state = 'deleting', version = version + 1, changed_by_user_id = @actor, changed_utc = clock_timestamp()
                    WHERE garage_id = @g AND attachment_id = @id AND version = @version
                    """,
                    connection,
                    transaction))
                {
                    update.Parameters.AddWithValue("actor", actorId);
                    update.Parameters.AddWithValue("g", garageId);
                    update.Parameters.AddWithValue("id", id);
                    update.Parameters.AddWithValue("version", expectedVersion);
                    if (await update.ExecuteNonQueryAsync(token) != 1)
                    {
                        throw new Rejection(StoreStatus.Conflict);
                    }
                }

                await audit.AppendAsync(connection, transaction, garageId, actorId, "deleteAttachment", id.ToString("D"), ["state"], traceId, token);
                return StoreResults.Ok(existing with { State = "deleting", Version = existing.Version + 1 });
            }, cancellationToken);
        }
        catch (Rejection rejection)
        {
            return StoreResults.Fail<AttachmentRecord>(rejection.Status);
        }

        if (result.IsOk)
        {
            files.Remove(garageId, result.Value!.StorageKey);
        }

        return result;
    }

    public static string Serialize(AttachmentRecord record) => JsonSerializer.Serialize(
        new
        {
            id = record.Id,
            version = record.Version,
            kind = "attachment",
            attributes = new
            {
                parentKind = record.ParentKind,
                parentId = record.ParentId,
                parentDate = record.ParentDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                originalName = record.OriginalName,
                mediaType = record.MediaType,
                sizeBytes = record.SizeBytes,
                sha256 = record.Sha256,
                state = record.State,
            },
        },
        JsonOptions);

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    /// <summary>Bloqueia o pai no contexto da garagem; despesa precisa estar ativa. Devolve a data da despesa.</summary>
    private static async Task<DateOnly?> LockParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, AttachmentParent parent, CancellationToken cancellationToken)
    {
        var sql = parent.Kind == "expense"
            ? "SELECT spent_on FROM garagemotor.expenses WHERE garage_id = @g AND expense_id = @id AND state = 'active' FOR UPDATE"
            : "SELECT NULL::date FROM garagemotor.maintenance WHERE garage_id = @g AND maintenance_id = @id FOR UPDATE";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("id", parent.Id!.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new Rejection(StoreStatus.Unprocessable);
        }

        return reader.IsDBNull(0) ? null : reader.GetFieldValue<DateOnly>(0);
    }

    private static async Task<long> CountActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, AttachmentParent parent, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM garagemotor.attachments WHERE garage_id = @g AND parent_kind = @kind AND COALESCE(expense_id, maintenance_id) = @parent AND state <> 'deleting'",
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("kind", parent.Kind!);
        command.Parameters.AddWithValue("parent", parent.Id!.Value);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AttachmentRecord record, Guid actorId, CancellationToken cancellationToken)
    {
        var isExpense = record.ParentKind == "expense";
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO garagemotor.attachments
                (attachment_id, garage_id, parent_kind, expense_id, expense_date, maintenance_id, original_name, media_type, size_bytes, sha256, storage_key, state,
                 created_by_user_id, changed_by_user_id)
            VALUES (@id, @g, @kind, @expense, @expense_date, @maintenance, @name, @type, @size, @sha, @key, @state, @actor, @actor)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("g", record.GarageId);
        command.Parameters.AddWithValue("kind", record.ParentKind);
        command.Parameters.Add(new NpgsqlParameter("expense", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = isExpense ? record.ParentId : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("expense_date", NpgsqlTypes.NpgsqlDbType.Date) { Value = isExpense ? record.ParentDate! : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("maintenance", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = isExpense ? DBNull.Value : record.ParentId });
        command.Parameters.AddWithValue("name", record.OriginalName);
        command.Parameters.AddWithValue("type", record.MediaType);
        command.Parameters.AddWithValue("size", checked((int)record.SizeBytes));
        command.Parameters.AddWithValue("sha", record.Sha256!);
        command.Parameters.AddWithValue("key", record.StorageKey);
        command.Parameters.AddWithValue("state", record.State);
        command.Parameters.AddWithValue("actor", actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Remove o arquivo movido numa criação que falhou, somente se o banco confirmar que nenhuma linha o usa.</summary>
    private async Task RemoveIfUnreferencedAsync(Guid actorId, Guid garageId, string storageKey)
    {
        try
        {
            var referenced = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
            {
                await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM garagemotor.attachments WHERE garage_id = @g AND storage_key = @key)", connection, transaction);
                command.Parameters.AddWithValue("g", garageId);
                command.Parameters.AddWithValue("key", storageKey);
                return StoreResults.Ok(await command.ExecuteScalarAsync(token) is true);
            }, CancellationToken.None);
            if (referenced is { IsOk: true, Value: false })
            {
                files.Remove(garageId, storageKey);
            }
        }
        catch (NpgsqlException)
        {
            // Sem confirmação do banco o arquivo fica; a reconciliação decide depois de 24 horas.
        }
    }

    internal static async Task<AttachmentRecord?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM garagemotor.attachments WHERE garage_id = @g AND attachment_id = @id{(forUpdate ? " FOR UPDATE" : string.Empty)}",
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("id", id);
        return (await ReadAllAsync(command, cancellationToken)).FirstOrDefault();
    }

    private static async Task<bool> IsGarageActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state = 'active' FROM garagemotor.garages WHERE garage_id = @g", connection, transaction);
        command.Parameters.AddWithValue("g", garageId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<AttachmentRecord>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<AttachmentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AttachmentRecord(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
                reader.GetString(5), reader.GetString(6), reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetInt64(11)));
        }

        return rows;
    }

    private sealed class Rejection(StoreStatus status, AttachmentProblem problem = AttachmentProblem.None) : Exception
    {
        public StoreStatus Status { get; } = status;

        public AttachmentProblem Problem { get; } = problem;
    }
}
