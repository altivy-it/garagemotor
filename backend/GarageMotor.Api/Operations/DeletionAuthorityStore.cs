using GarageMotor.Api.Documents;
using Npgsql;

namespace GarageMotor.Api.Operations;

/// <summary>Pedido de exclusão registrado (DeletionAuthority), sem dados da garagem.</summary>
public sealed record DeletionEntry(long Sequence, Guid GarageId, DateTime RequestedUtc, DateTime DeadlineUtc, string State, DateTime? CompletedUtc);

/// <summary>Cópia gerenciada do catálogo (BackupCatalog). `LocationKey` é privado do operador.</summary>
public sealed record CatalogEntry(
    Guid BackupId,
    DateTime CreatedUtc,
    DateTime ExpiresUtc,
    byte[] ManifestSha256,
    string LocationKey,
    Guid[] GarageIds,
    string State,
    DateTime EffectiveDeadlineUtc,
    Guid? DerivedFrom,
    DateTime? RemovedUtc);

/// <summary>Confirmação de remoção por cópia (inteira ou de uma garagem reprocessada).</summary>
public sealed record RemovalEntry(long RemovalId, Guid BackupId, Guid? GarageId, string Reason, Guid? ReplacementId, DateTime ConfirmedUtc);

/// <summary>Estado operacional completo, lido de `garagemotor_ops` (nunca do snapshot de domínio).</summary>
public sealed record OperationalState(
    Guid SourceInstanceId,
    DateTime InstanceCreatedUtc,
    DateTime ReadUtc,
    long Sequence,
    IReadOnlyList<DeletionEntry> Deletions,
    IReadOnlyList<CatalogEntry> Catalog,
    IReadOnlyList<RemovalEntry> Removals);

/// <summary>
/// Autoridade de exclusões (T062/T063). O pedido entra na transação do runtime que marca a garagem `deleting`, uma única
/// vez, com prazo absoluto de 30 dias (o gatilho do catálogo antecipa o prazo das cópias que a contêm). A remoção dos
/// dados ativos e arquivos é feita pelo worker com a role de migrations: recibos e auditoria (sem FK) e a linha da
/// garagem, que leva o restante em cascata, e por fim os comprovantes e exportações no volume.
/// </summary>
public sealed class DeletionAuthorityStore(NpgsqlDataSource migrationDataSource, PrivateFileStore files)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromDays(30);

    private readonly NpgsqlDataSource migrationDataSource = migrationDataSource ?? throw new ArgumentNullException(nameof(migrationDataSource));
    private readonly PrivateFileStore files = files ?? throw new ArgumentNullException(nameof(files));

    /// <summary>Registra o pedido na transação do runtime; não repete um pedido existente (o prazo nunca reinicia).</summary>
    public static async Task RecordRequestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM garagemotor_ops.deletion_authority WHERE garage_id = @g)", connection, transaction);
        exists.Parameters.AddWithValue("g", garageId);
        if ((bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
        {
            return;
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO garagemotor_ops.deletion_authority (garage_id, requested_utc, deadline_utc)
            SELECT @g, t, t + interval '30 days' FROM (SELECT date_trunc('milliseconds', clock_timestamp()) AS t) now
            """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("g", garageId);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Remove as garagens com pedido pendente; devolve quantas foram concluídas nesta passada.</summary>
    public async Task<int> ProcessRequestedAsync(CancellationToken cancellationToken = default)
    {
        var pending = new List<Guid>();
        await using (var list = migrationDataSource.CreateCommand("SELECT garage_id FROM garagemotor_ops.deletion_authority WHERE state = 'requested' ORDER BY sequence"))
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add(reader.GetGuid(0));
            }
        }

        var completed = 0;
        foreach (var garageId in pending)
        {
            if (await PurgeAsync(garageId, cancellationToken))
            {
                completed++;
            }
        }

        return completed;
    }

    /// <summary>Lê o estado operacional completo com o relógio do banco, numa transação somente leitura.</summary>
    public static async Task<OperationalState> ReadStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Guid source;
        DateTime instanceCreated;
        DateTime readUtc;
        long sequence;
        await using (var head = new NpgsqlCommand(
            """
            SELECT i.source_instance_id, i.created_utc, clock_timestamp(),
                   COALESCE((SELECT max(sequence) FROM garagemotor_ops.deletion_authority), 0)
            FROM garagemotor_ops.instance i
            """,
            connection,
            transaction))
        await using (var reader = await head.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Operational instance identity is missing.");
            }

            (source, instanceCreated, readUtc, sequence) = (reader.GetGuid(0), reader.GetDateTime(1), reader.GetDateTime(2), reader.GetInt64(3));
        }

        var deletions = new List<DeletionEntry>();
        await using (var command = new NpgsqlCommand(
            "SELECT sequence, garage_id, requested_utc, deadline_utc, state, completed_utc FROM garagemotor_ops.deletion_authority ORDER BY sequence", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                deletions.Add(new DeletionEntry(reader.GetInt64(0), reader.GetGuid(1), reader.GetDateTime(2), reader.GetDateTime(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5)));
            }
        }

        return new OperationalState(source, instanceCreated, readUtc, sequence, deletions,
            await ReadCatalogAsync(connection, transaction, cancellationToken), await ReadRemovalsAsync(connection, transaction, cancellationToken));
    }

    public static async Task<IReadOnlyList<CatalogEntry>> ReadCatalogAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var catalog = new List<CatalogEntry>();
        await using var command = new NpgsqlCommand(
            """
            SELECT backup_id, created_utc, expires_utc, manifest_sha256, location_key, garage_ids, state, effective_deadline_utc, derived_from, removed_utc
            FROM garagemotor_ops.backup_catalog ORDER BY registered_utc, backup_id
            """,
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            catalog.Add(new CatalogEntry(reader.GetGuid(0), reader.GetDateTime(1), reader.GetDateTime(2), reader.GetFieldValue<byte[]>(3), reader.GetString(4),
                reader.GetFieldValue<Guid[]>(5), reader.GetString(6), reader.GetDateTime(7), reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetDateTime(9)));
        }

        return catalog;
    }

    private static async Task<IReadOnlyList<RemovalEntry>> ReadRemovalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var removals = new List<RemovalEntry>();
        await using var command = new NpgsqlCommand(
            "SELECT removal_id, backup_id, garage_id, reason, replacement_id, confirmed_utc FROM garagemotor_ops.backup_removals ORDER BY removal_id", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            removals.Add(new RemovalEntry(reader.GetInt64(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetDateTime(5)));
        }

        return removals;
    }

    /// <summary>Remove dados ativos de uma garagem numa transação (role de migrations); usado também pela restauração.</summary>
    public static async Task DeleteGarageRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        foreach (var sql in new[]
        {
            "DELETE FROM garagemotor.operation_receipts WHERE garage_id = @g",
            "DELETE FROM garagemotor.audit_events WHERE garage_id = @g",
            "DELETE FROM garagemotor.garages WHERE garage_id = @g",
        })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("g", garageId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task<bool> PurgeAsync(Guid garageId, CancellationToken cancellationToken)
    {
        // Arquivos antes e depois: um envio em curso que promova um arquivo depois da primeira passada é coletado na segunda.
        files.RemoveGarage(garageId);
        await using (var connection = await migrationDataSource.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await DeleteGarageRowsAsync(connection, transaction, garageId, cancellationToken);
            await using var complete = new NpgsqlCommand(
                "UPDATE garagemotor_ops.deletion_authority SET state = 'completed', completed_utc = clock_timestamp() WHERE garage_id = @g AND state = 'requested'",
                connection,
                transaction);
            complete.Parameters.AddWithValue("g", garageId);
            await complete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return files.RemoveGarage(garageId);
    }
}
