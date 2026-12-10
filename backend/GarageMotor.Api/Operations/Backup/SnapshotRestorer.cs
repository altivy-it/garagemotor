using System.Security.Cryptography;
using GarageMotor.Api.Documents;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

/// <summary>
/// Regras de atualidade da autoridade. `CurrentSourceSequence` vem da origem ainda disponível no momento da promoção
/// (coordenação); sem origem, vale apenas a idade máxima do artefato.
/// </summary>
public sealed record RestoreOptions(DateTime NowUtc, TimeSpan MaximumAuthorityAge, long? CurrentSourceSequence = null)
{
    public static readonly TimeSpan DefaultMaximumAuthorityAge = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);
}

public sealed record RestoreSummary(int Tables, long Rows, int Files, int GaragesRemoved);

/// <summary>
/// Restauração em destino isolado e vazio (T064, FR-023, SC-006). Na ordem, e antes de qualquer escrita no destino:
/// confere a cópia (manifesto e checksums), a autoridade de exclusões (autenticidade, procedência, cobertura desde antes
/// do snapshot, atualidade e sequência), o destino vazio e o schema. Depois copia os arquivos das garagens que continuam,
/// carrega o banco numa transação, reaplica todos os pedidos de exclusão pertinentes (inclusive os posteriores ao
/// snapshot), invalida sessões e códigos e grava a autoridade e o catálogo vindos do artefato, nunca do dump. A promoção
/// para uso público é etapa separada da ferramenta, depois desta validação.
/// </summary>
public static class SnapshotRestorer
{
    public static async Task<(BackupManifest Manifest, OperationalState Authority)> ValidateAsync(
        string snapshotDirectory,
        OperationalState authority,
        RestoreOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(options);
        var (manifest, manifestSha256) = await BackupFormat.VerifyAsync(snapshotDirectory, cancellationToken);
        if (authority.SourceInstanceId != manifest.SourceInstanceId)
        {
            throw new BackupException("authority-provenance");
        }

        // Cobertura contínua: o registro já existia antes do snapshot e foi lido depois dele.
        if (authority.InstanceCreatedUtc > manifest.CreatedUtc || authority.ReadUtc < manifest.CreatedUtc)
        {
            throw new BackupException("authority-coverage");
        }

        if (options.NowUtc - authority.ReadUtc > options.MaximumAuthorityAge || authority.ReadUtc - options.NowUtc > RestoreOptions.ClockSkew)
        {
            throw new BackupException("authority-stale");
        }

        var sequences = authority.Deletions.Select(entry => entry.Sequence).ToArray();
        if (authority.Sequence < manifest.AuthoritySequence || sequences.Distinct().Count() != sequences.Length ||
            (sequences.Length == 0 ? authority.Sequence != 0 : sequences.Max() != authority.Sequence) ||
            authority.Deletions.Select(entry => entry.GarageId).Distinct().Count() != sequences.Length)
        {
            throw new BackupException("authority-incomplete");
        }

        if (options.CurrentSourceSequence is { } current && current != authority.Sequence)
        {
            throw new BackupException("authority-advanced");
        }

        // A própria cópia precisa constar do catálogo com o mesmo manifesto: cópia fora do inventário não tem prazo
        // confirmado. Retirada, vencida ou além do prazo efetivo não volta, mesmo que alguém tenha guardado os arquivos.
        var entry = authority.Catalog.FirstOrDefault(copy => copy.BackupId == manifest.BackupId);
        if (entry is null || !CryptographicOperations.FixedTimeEquals(entry.ManifestSha256, manifestSha256))
        {
            throw new BackupException("snapshot-uncatalogued");
        }

        if (entry.State != "ready" || entry.EffectiveDeadlineUtc <= authority.ReadUtc)
        {
            throw new BackupException("snapshot-withdrawn");
        }

        // Toda cópia além do prazo efetivo precisa ter a remoção confirmada antes de qualquer restauração.
        if (authority.Catalog.Any(copy => copy.State != "deleted" && copy.EffectiveDeadlineUtc <= authority.ReadUtc))
        {
            throw new BackupException("catalog-overdue");
        }

        return (manifest, authority);
    }

    public static async Task<RestoreSummary> RestoreAsync(
        NpgsqlDataSource targetMigrations,
        string targetFilesRoot,
        string snapshotDirectory,
        OperationalState authority,
        RestoreOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetMigrations);
        var (manifest, _) = await ValidateAsync(snapshotDirectory, authority, options, cancellationToken);
        var snapshotRoot = Path.GetFullPath(snapshotDirectory);
        var targetFiles = new PrivateFileStore(targetFilesRoot);
        await using var connection = await targetMigrations.OpenConnectionAsync(cancellationToken);
        var tables = await BackupFormat.ReadDomainTablesAsync(connection, null, cancellationToken);
        await RequireEmptyTargetAsync(connection, tables, targetFiles, cancellationToken);
        if (!string.Equals(await BackupFormat.SchemaFingerprintAsync(connection, null, cancellationToken), manifest.SchemaFingerprint, StringComparison.Ordinal) ||
            !manifest.Tables.Select(table => table.Name).Order(StringComparer.Ordinal).SequenceEqual(tables.Select(table => table.Name).Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            throw new BackupException("schema-mismatch");
        }

        var removed = authority.Deletions.Select(entry => entry.GarageId).Intersect(manifest.GarageIds).ToHashSet();
        var restoredFiles = 0;
        try
        {
            foreach (var file in manifest.Files.Where(file => !removed.Contains(file.GarageId)))
            {
                await BackupFormat.CopyVerifiedAsync(BackupFormat.Resolve(snapshotRoot, file.Path), targetFiles.ObjectPath(file.GarageId, file.StorageKey),
                    file.Sha256, file.SizeBytes, "snapshot-integrity", cancellationToken);
                restoredFiles++;
            }

            long rows = 0;
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL DEFERRED", cancellationToken);
            var byName = manifest.Tables.ToDictionary(table => table.Name, StringComparer.Ordinal);
            foreach (var table in tables)
            {
                var entry = byName[table.Name];
                var path = BackupFormat.Resolve(snapshotRoot, entry.Path);
                using var reader = new StreamReader(path, new System.Text.UTF8Encoding(false));
                var header = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
                var columns = header.Length == 0 ? [] : header.Split(',').Select(column => column.Trim('"')).ToArray();
                if (!columns.Order(StringComparer.Ordinal).SequenceEqual(table.Columns.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                {
                    throw new BackupException("schema-mismatch");
                }

                // COPY FROM não é aceito em tabela com RLS forçada: carrega numa tabela temporária e insere pelas policies
                // da role de migrations, com as mesmas constraints, FKs e gatilhos do destino.
                var relation = $"garagemotor.{BackupFormat.Quote(table.Name)}";
                var staging = BackupFormat.Quote("restore_" + table.Name);
                var columnList = string.Join(", ", columns.Select(BackupFormat.Quote));
                await ExecuteAsync(connection, transaction, $"CREATE TEMP TABLE {staging} (LIKE {relation}) ON COMMIT DROP", cancellationToken);
                await using (var import = await connection.BeginTextImportAsync($"COPY pg_temp.{staging} ({columnList}) FROM STDIN WITH (FORMAT csv)", cancellationToken))
                {
                    var buffer = new char[16384];
                    int read;
                    while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await import.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }

                await ExecuteAsync(connection, transaction, $"INSERT INTO {relation} ({columnList}) SELECT {columnList} FROM pg_temp.{staging}", cancellationToken);

                await using var count = new NpgsqlCommand($"SELECT count(*) FROM garagemotor.{BackupFormat.Quote(table.Name)}", connection, transaction);
                var loaded = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
                if (loaded != entry.Rows)
                {
                    throw new BackupException("snapshot-integrity");
                }

                rows += loaded;
            }

            foreach (var garageId in removed)
            {
                await DeletionAuthorityStore.DeleteGarageRowsAsync(connection, transaction, garageId, cancellationToken);
            }

            // Sessões e códigos não fazem parte da cópia; ainda assim, nada vindo de antes da restauração fica válido.
            await ExecuteAsync(connection, transaction, "UPDATE garagemotor.sessions SET revoked_utc = clock_timestamp() WHERE revoked_utc IS NULL", cancellationToken);
            await ExecuteAsync(connection, transaction, "UPDATE garagemotor.recovery_codes SET revoked_utc = clock_timestamp() WHERE revoked_utc IS NULL AND consumed_utc IS NULL", cancellationToken);
            await ExecuteAsync(connection, transaction, "UPDATE garagemotor.recovery_batches SET revoked_utc = clock_timestamp() WHERE revoked_utc IS NULL", cancellationToken);
            await WriteOperationalStateAsync(connection, transaction, authority, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new RestoreSummary(tables.Count, rows, restoredFiles, removed.Count);
        }
        catch
        {
            // Destino isolado nunca fica pela metade: arquivos copiados nesta tentativa são removidos.
            foreach (var file in manifest.Files)
            {
                PrivateFileStore.TryDelete(targetFiles.ObjectPath(file.GarageId, file.StorageKey));
            }

            throw;
        }
    }

    private static async Task RequireEmptyTargetAsync(NpgsqlConnection connection, IReadOnlyList<DomainTable> tables, PrivateFileStore files, CancellationToken cancellationToken)
    {
        var relations = tables.Select(table => $"garagemotor.{BackupFormat.Quote(table.Name)}")
            .Concat(["garagemotor.sessions", "garagemotor.exports", "garagemotor_ops.deletion_authority", "garagemotor_ops.backup_catalog", "garagemotor_ops.backup_removals"]);
        foreach (var relation in relations)
        {
            await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {relation})", connection);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
            {
                throw new BackupException("target-not-empty");
            }
        }

        foreach (var directory in new[] { files.ObjectsDirectory, files.ExportsDirectory, files.StagingDirectory })
        {
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            {
                throw new BackupException("target-not-empty");
            }
        }
    }

    private static async Task WriteOperationalStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OperationalState state, CancellationToken cancellationToken)
    {
        await using (var instance = new NpgsqlCommand(
            "UPDATE garagemotor_ops.instance SET source_instance_id = @id, created_utc = @created", connection, transaction))
        {
            instance.Parameters.AddWithValue("id", state.SourceInstanceId);
            instance.Parameters.AddWithValue("created", DateTime.SpecifyKind(state.InstanceCreatedUtc, DateTimeKind.Utc));
            await instance.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var entry in state.Deletions)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO garagemotor_ops.deletion_authority (sequence, garage_id, requested_utc, deadline_utc, state, completed_utc)
                OVERRIDING SYSTEM VALUE VALUES (@sequence, @garage, @requested, @deadline, @state, @completed)
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("sequence", entry.Sequence);
            insert.Parameters.AddWithValue("garage", entry.GarageId);
            insert.Parameters.AddWithValue("requested", DateTime.SpecifyKind(entry.RequestedUtc, DateTimeKind.Utc));
            insert.Parameters.AddWithValue("deadline", DateTime.SpecifyKind(entry.DeadlineUtc, DateTimeKind.Utc));
            // No destino a garagem já foi removida antes da promoção: o pedido fica concluído.
            insert.Parameters.AddWithValue("state", "completed");
            insert.Parameters.AddWithValue("completed", entry.CompletedUtc is { } completed ? DateTime.SpecifyKind(completed, DateTimeKind.Utc) : DateTime.UtcNow);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var copy in state.Catalog)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO garagemotor_ops.backup_catalog
                    (backup_id, created_utc, expires_utc, manifest_sha256, location_key, garage_ids, state, effective_deadline_utc, derived_from, removed_utc)
                VALUES (@id, @created, @expires, @hash, @location, @garages, @state, @deadline, @derived, @removed)
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("id", copy.BackupId);
            insert.Parameters.AddWithValue("created", DateTime.SpecifyKind(copy.CreatedUtc, DateTimeKind.Utc));
            insert.Parameters.AddWithValue("expires", DateTime.SpecifyKind(copy.ExpiresUtc, DateTimeKind.Utc));
            insert.Parameters.AddWithValue("hash", copy.ManifestSha256);
            insert.Parameters.AddWithValue("location", copy.LocationKey);
            insert.Parameters.AddWithValue("garages", copy.GarageIds);
            insert.Parameters.AddWithValue("state", copy.State);
            insert.Parameters.AddWithValue("deadline", DateTime.SpecifyKind(copy.EffectiveDeadlineUtc, DateTimeKind.Utc));
            insert.Parameters.AddWithValue("derived", copy.DerivedFrom is { } derived ? derived : DBNull.Value);
            insert.Parameters.AddWithValue("removed", copy.RemovedUtc is { } removed ? DateTime.SpecifyKind(removed, DateTimeKind.Utc) : DBNull.Value);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var removal in state.Removals)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO garagemotor_ops.backup_removals (removal_id, backup_id, garage_id, reason, replacement_id, confirmed_utc)
                OVERRIDING SYSTEM VALUE VALUES (@id, @backup, @garage, @reason, @replacement, @confirmed)
                """,
                connection,
                transaction);
            insert.Parameters.AddWithValue("id", removal.RemovalId);
            insert.Parameters.AddWithValue("backup", removal.BackupId);
            insert.Parameters.AddWithValue("garage", removal.GarageId is { } garage ? garage : DBNull.Value);
            insert.Parameters.AddWithValue("reason", removal.Reason);
            insert.Parameters.AddWithValue("replacement", removal.ReplacementId is { } replacement ? replacement : DBNull.Value);
            insert.Parameters.AddWithValue("confirmed", DateTime.SpecifyKind(removal.ConfirmedUtc, DateTimeKind.Utc));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, transaction,
            """
            SELECT setval(pg_get_serial_sequence('garagemotor_ops.deletion_authority', 'sequence'), GREATEST((SELECT max(sequence) FROM garagemotor_ops.deletion_authority), 1),
                          (SELECT max(sequence) IS NOT NULL FROM garagemotor_ops.deletion_authority));
            SELECT setval(pg_get_serial_sequence('garagemotor_ops.backup_removals', 'removal_id'), GREATEST((SELECT max(removal_id) FROM garagemotor_ops.backup_removals), 1),
                          (SELECT max(removal_id) IS NOT NULL FROM garagemotor_ops.backup_removals));
            """,
            cancellationToken);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
