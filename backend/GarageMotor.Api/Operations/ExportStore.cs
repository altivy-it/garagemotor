using System.Security.Cryptography;
using System.Text.Json;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Garages;
using Npgsql;

namespace GarageMotor.Api.Operations;

/// <summary>Exportação familiar (ExportJob). `Sha256` só existe enquanto o arquivo pronto existe.</summary>
public sealed record ExportRecord(
    Guid Id,
    Guid GarageId,
    Guid RequestedBy,
    string State,
    DateTime CreatedUtc,
    DateTime ExpiresUtc,
    byte[]? Sha256,
    long? SizeBytes,
    string? StorageKey,
    long Version);

public enum ExportDownloadProblem
{
    None,
    NotReady,
    Expired,
    Integrity,
}

/// <summary>
/// Pedido, consulta e download da exportação familiar (FR-023). Só o owner atual que pediu a exportação a consulta e
/// baixa; editor e reader recebem 403, fora da garagem 404. A criação usa recibo idempotente (FR-013) e o arquivo é
/// produzido pelo <see cref="OperationsWorker"/>. Expira 24 horas após o pedido; o estado expirado é calculado na
/// leitura, antes de o worker coletar o arquivo.
/// </summary>
public sealed class ExportStore(GarageStore garages, OperationStore operations, PrivateFileStore files)
{
    private const string Columns =
        "export_id, garage_id, requested_by_user_id, " +
        "CASE WHEN state IN ('pending', 'running', 'ready') AND expires_utc <= clock_timestamp() THEN 'expired' ELSE state END, " +
        "created_utc, expires_utc, sha256, size_bytes, storage_key, version";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly PrivateFileStore files = files ?? throw new ArgumentNullException(nameof(files));

    public async Task<StoreResult<OperationResult>> CreateAsync(Guid actorId, Guid garageId, Guid key, CancellationToken cancellationToken = default)
    {
        // Papel conferido antes do recibo: quem deixou de ser owner recebe 403, também no replay.
        var access = await RequireOwnerAsync(actorId, garageId, cancellationToken);
        if (!access.IsOk)
        {
            return StoreResults.Fail<OperationResult>(access.Status);
        }

        try
        {
            var result = await operations.ExecuteAsync(
                actorId,
                key,
                "createExport",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(new { }, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token) != GarageRole.Owner)
                    {
                        throw new Rejection(StoreStatus.Forbidden);
                    }

                    await using var insert = new NpgsqlCommand(
                        $"""
                        INSERT INTO garagemotor.exports (export_id, garage_id, requested_by_user_id, state, created_utc, expires_utc)
                        SELECT @id, @garage_id, @actor_id, 'pending', t, t + interval '24 hours'
                        FROM (SELECT date_trunc('milliseconds', clock_timestamp()) AS t) now
                        RETURNING {Columns}
                        """,
                        connection,
                        transaction);
                    insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
                    insert.Parameters.AddWithValue("garage_id", garageId);
                    insert.Parameters.AddWithValue("actor_id", actorId);
                    await using var reader = await insert.ExecuteReaderAsync(token);
                    await reader.ReadAsync(token);
                    var record = Read(reader);
                    return new OperationResponse(202, record.Id, record.Version, GarageResources.ETag(record.Version), Serialize(record), garageId);
                },
                async (connection, transaction, response, token) =>
                    await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token) == GarageRole.Owner &&
                    response.ResourceId is { } id &&
                    await FindAsync(connection, transaction, id, token) is { } existing &&
                    existing.RequestedBy == actorId,
                cancellationToken);
            return result.Response.StatusCode switch
            {
                409 => StoreResults.Fail<OperationResult>(StoreStatus.Conflict),
                404 => StoreResults.Fail<OperationResult>(StoreStatus.NotFound),
                _ => StoreResults.Ok(result),
            };
        }
        catch (Rejection rejection)
        {
            return StoreResults.Fail<OperationResult>(rejection.Status);
        }
    }

    public Task<StoreResult<ExportRecord>> GetAsync(Guid actorId, Guid garageId, Guid id, CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (role != GarageRole.Owner)
            {
                return StoreResults.Fail<ExportRecord>(StoreStatus.Forbidden);
            }

            var record = await FindAsync(connection, transaction, id, token);
            return record is not null && record.RequestedBy == actorId
                ? StoreResults.Ok(record)
                : StoreResults.Fail<ExportRecord>(StoreStatus.NotFound);
        }, cancellationToken);

    /// <summary>Abre o ZIP pronto depois de conferir tamanho e SHA-256; arquivo divergente ou ausente nunca é servido.</summary>
    public async Task<(StoreResult<Stream> Result, ExportDownloadProblem Problem)> OpenAsync(Guid actorId, Guid garageId, Guid id, CancellationToken cancellationToken = default)
    {
        var found = await GetAsync(actorId, garageId, id, cancellationToken);
        if (!found.IsOk)
        {
            return (StoreResults.Fail<Stream>(found.Status), ExportDownloadProblem.None);
        }

        var record = found.Value!;
        if (record.State == "expired")
        {
            return (StoreResults.Fail<Stream>(StoreStatus.NotFound), ExportDownloadProblem.Expired);
        }

        if (record.State != "ready" || record.StorageKey is null || record.Sha256 is null)
        {
            return (StoreResults.Fail<Stream>(StoreStatus.Conflict), ExportDownloadProblem.NotReady);
        }

        var stream = files.OpenExport(garageId, record.StorageKey);
        if (stream is null)
        {
            return (StoreResults.Fail<Stream>(StoreStatus.Conflict), ExportDownloadProblem.Integrity);
        }

        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        if (stream.Length != record.SizeBytes || !CryptographicOperations.FixedTimeEquals(hash, record.Sha256))
        {
            await stream.DisposeAsync();
            return (StoreResults.Fail<Stream>(StoreStatus.Conflict), ExportDownloadProblem.Integrity);
        }

        stream.Position = 0;
        return (StoreResults.Ok<Stream>(stream), ExportDownloadProblem.None);
    }

    public static string Serialize(ExportRecord record) => JsonSerializer.Serialize(
        new
        {
            id = record.Id,
            version = record.Version,
            kind = "export",
            attributes = new
            {
                state = record.State,
                createdUtc = DateTime.SpecifyKind(record.CreatedUtc, DateTimeKind.Utc),
                expiresUtc = DateTime.SpecifyKind(record.ExpiresUtc, DateTimeKind.Utc),
                sha256 = record.State == "ready" && record.Sha256 is not null ? Convert.ToHexStringLower(record.Sha256) : null,
            },
        },
        JsonOptions);

    private async Task<StoreResult<bool>> RequireOwnerAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken) =>
        await garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(role == GarageRole.Owner ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)), cancellationToken);

    private static async Task<ExportRecord?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        // RLS restringe à garagem do contexto da transação.
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM garagemotor.exports WHERE export_id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static ExportRecord Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetString(3),
        reader.GetDateTime(4),
        reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<byte[]>(6),
        reader.IsDBNull(7) ? null : reader.GetInt64(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.GetInt64(9));

    private sealed class Rejection(StoreStatus status) : Exception
    {
        public StoreStatus Status { get; } = status;
    }
}
