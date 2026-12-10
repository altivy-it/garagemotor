using System.Data;
using System.Text;
using GarageMotor.Api.Documents;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

/// <summary>
/// Snapshot operacional consistente do banco e do volume (T064). Com a escrita já pausada pela ferramenta, lê tudo numa
/// transação `REPEATABLE READ READ ONLY` (um único instante do banco) e copia os comprovantes prontos conferindo o
/// SHA-256 de cada um. Garagens com pedido de exclusão nunca entram: uma cópia criada durante o processamento já não as
/// contém. Grava em `&lt;local&gt;.creating` e só renomeia para o nome final depois do manifesto; registra a cópia no
/// catálogo, cujo gatilho aplica o prazo mais restritivo.
/// </summary>
public static class SnapshotWriter
{
    private static readonly string[] CreatedOrder = ["created_utc"];

    public static async Task<(BackupManifest Manifest, string Directory)> CreateAsync(
        NpgsqlDataSource migrationDataSource,
        PrivateFileStore files,
        string destinationRoot,
        string locationKey,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(migrationDataSource);
        ArgumentNullException.ThrowIfNull(files);
        if (retention <= TimeSpan.Zero)
        {
            throw new BackupException("retention-invalid");
        }

        var root = Path.GetFullPath(destinationRoot);
        var final = BackupFormat.Resolve(root, ValidLocation(locationKey));
        var working = final + ".creating";
        if (Directory.Exists(final) || Directory.Exists(working) || File.Exists(final))
        {
            throw new BackupException("destination-exists");
        }

        PrivateFileStore.EnsureDirectory(root);
        PrivateFileStore.EnsureDirectory(working);
        try
        {
            var manifest = await WriteAsync(migrationDataSource, files, working, cancellationToken);
            Directory.Move(working, final);
            await RegisterAsync(migrationDataSource, manifest, locationKey, retention, cancellationToken);
            return (manifest, final);
        }
        catch
        {
            if (Directory.Exists(working))
            {
                Directory.Delete(working, recursive: true);
            }

            throw;
        }
    }

    public static string ValidLocation(string locationKey) =>
        locationKey is { Length: > 0 and <= 180 } && locationKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') &&
        char.IsAsciiLetterOrDigit(locationKey[0]) && !locationKey.EndsWith(".creating", StringComparison.Ordinal)
            ? locationKey
            : throw new BackupException("location-invalid");

    private static async Task<BackupManifest> WriteAsync(NpgsqlDataSource dataSource, PrivateFileStore files, string directory, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }

        Guid source;
        DateTime created;
        long sequence;
        var excluded = new List<Guid>();
        await using (var head = new NpgsqlCommand(
            """
            SELECT i.source_instance_id, transaction_timestamp(),
                   COALESCE((SELECT max(sequence) FROM garagemotor_ops.deletion_authority), 0),
                   COALESCE((SELECT array_agg(garage_id) FROM garagemotor_ops.deletion_authority), ARRAY[]::uuid[])
            FROM garagemotor_ops.instance i
            """,
            connection,
            transaction))
        await using (var reader = await head.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new BackupException("instance-missing");
            }

            (source, created, sequence) = (reader.GetGuid(0), reader.GetDateTime(1), reader.GetInt64(2));
            excluded.AddRange(reader.GetFieldValue<Guid[]>(3));
        }

        var filter = excluded.Count == 0 ? string.Empty : $" WHERE garage_id IS NULL OR garage_id <> ALL ({BackupFormat.UuidArrayLiteral(excluded)})";
        var fingerprint = await BackupFormat.SchemaFingerprintAsync(connection, transaction, cancellationToken);
        var tables = new List<BackupTable>();
        foreach (var table in await BackupFormat.ReadDomainTablesAsync(connection, transaction, cancellationToken))
        {
            var where = table.HasGarageId ? filter : string.Empty;
            var columns = string.Join(", ", table.Columns.Select(BackupFormat.Quote));
            var order = string.Join(", ", (table.HasCreatedUtc ? CreatedOrder : []).Concat(table.PrimaryKey).Distinct().Select(BackupFormat.Quote));
            var relation = $"garagemotor.{BackupFormat.Quote(table.Name)}";
            long rows;
            await using (var count = new NpgsqlCommand($"SELECT count(*) FROM {relation}{where}", connection, transaction))
            {
                rows = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
            }

            var relative = $"db/{table.Name}.csv";
            var path = BackupFormat.Resolve(directory, relative);
            var query = $"COPY (SELECT {columns} FROM {relation}{where}{(order.Length > 0 ? " ORDER BY " + order : string.Empty)}) TO STDOUT WITH (FORMAT csv, HEADER true)";
            await using (var output = BackupFormat.CreatePrivateFile(path))
            await using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
            using (var export = await connection.BeginTextExportAsync(query, cancellationToken))
            {
                var buffer = new char[16384];
                int read;
                while ((read = await export.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            var (sha, size) = await BackupFormat.HashFileAsync(path, cancellationToken);
            tables.Add(new BackupTable(table.Name, relative, rows, sha, size));
        }

        var garages = new List<Guid>();
        await using (var command = new NpgsqlCommand($"SELECT garage_id FROM garagemotor.garages{filter} ORDER BY garage_id", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                garages.Add(reader.GetGuid(0));
            }
        }

        var attachments = new List<(Guid GarageId, string Key, long Size, string Sha)>();
        await using (var command = new NpgsqlCommand(
            $"SELECT garage_id, storage_key, size_bytes, sha256 FROM garagemotor.attachments WHERE state = 'ready'{(excluded.Count == 0 ? string.Empty : " AND garage_id <> ALL (" + BackupFormat.UuidArrayLiteral(excluded) + ")")} ORDER BY garage_id, storage_key",
            connection,
            transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                attachments.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3)));
            }
        }

        var copied = new List<BackupFile>();
        foreach (var (garageId, key, size, sha) in attachments)
        {
            var relative = $"files/{garageId:N}/{key}";
            await BackupFormat.CopyVerifiedAsync(files.ObjectPath(garageId, key), BackupFormat.Resolve(directory, relative), sha, size, "attachment-integrity", cancellationToken);
            copied.Add(new BackupFile(relative, garageId, key, sha, size));
        }

        await transaction.CommitAsync(cancellationToken);
        var manifest = new BackupManifest(BackupFormat.Format, BackupFormat.FormatVersion, Guid.CreateVersion7(), DateTime.SpecifyKind(created, DateTimeKind.Utc), source,
            sequence, fingerprint, [.. garages], null, [.. tables], [.. copied]);
        await BackupFormat.WriteManifestAsync(directory, manifest, cancellationToken);
        return manifest;
    }

    /// <summary>Registra (ou registra a derivada de) uma cópia no catálogo; o gatilho calcula o prazo efetivo.</summary>
    public static async Task RegisterAsync(NpgsqlDataSource dataSource, BackupManifest manifest, string locationKey, TimeSpan retention, CancellationToken cancellationToken, DateTime? expiresUtc = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(manifest);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, BackupFormat.JsonOptions);
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO garagemotor_ops.backup_catalog
                (backup_id, created_utc, expires_utc, manifest_sha256, location_key, garage_ids, state, effective_deadline_utc, derived_from)
            VALUES (@id, @created, @expires, @hash, @location, @garages, 'ready', @expires, @derived)
            """);
        var expires = expiresUtc ?? manifest.CreatedUtc + retention;
        command.Parameters.AddWithValue("id", manifest.BackupId);
        command.Parameters.AddWithValue("created", DateTime.SpecifyKind(manifest.CreatedUtc, DateTimeKind.Utc));
        command.Parameters.AddWithValue("expires", DateTime.SpecifyKind(expires, DateTimeKind.Utc));
        command.Parameters.AddWithValue("hash", System.Security.Cryptography.SHA256.HashData(bytes));
        command.Parameters.AddWithValue("location", locationKey);
        command.Parameters.AddWithValue("garages", manifest.GarageIds);
        command.Parameters.AddWithValue("derived", manifest.DerivedFrom is { } derived ? derived : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
