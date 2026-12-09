using System.Text;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

public sealed record PruneSummary(int Expired, int Reprocessed, int Discarded, int Overdue);

/// <summary>
/// Retenção das cópias gerenciadas (FR-024, SC-006). Para cada cópia pronta do catálogo: vencida, é removida; se contém
/// garagem com pedido de exclusão, é reprocessada sem essa garagem, preservando o ponto de recuperação (mesmo instante),
/// os registros e os arquivos das demais, conferida e registrada como derivada; a original é removida e cada remoção é
/// confirmada no catálogo. Cópia corrompida que contém garagem excluída não pode ser reprocessada e é descartada inteira.
/// Executar ao menos diariamente; cópia disponível depois do prazo efetivo é incidente e aparece em `Overdue`.
/// </summary>
public static class BackupPruner
{
    public static async Task<PruneSummary> RunAsync(NpgsqlDataSource sourceMigrations, string backupsRoot, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceMigrations);
        var root = Path.GetFullPath(backupsRoot);
        OperationalState state;
        await using (var connection = await sourceMigrations.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            state = await DeletionAuthorityStore.ReadStateAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var deleted = state.Deletions.Select(entry => entry.GarageId).ToHashSet();
        var expired = 0;
        var reprocessed = 0;
        var discarded = 0;
        foreach (var copy in state.Catalog.Where(copy => copy.State == "ready"))
        {
            var directory = BackupFormat.Resolve(root, copy.LocationKey);
            if (copy.ExpiresUtc <= nowUtc)
            {
                await RemoveAsync(sourceMigrations, copy, directory, [(null, "expired")], null, cancellationToken);
                expired++;
                continue;
            }

            var remove = copy.GarageIds.Where(deleted.Contains).ToArray();
            if (remove.Length == 0)
            {
                continue;
            }

            BackupManifest manifest;
            try
            {
                (manifest, _) = await BackupFormat.VerifyAsync(directory, cancellationToken);
            }
            catch (BackupException)
            {
                await RemoveAsync(sourceMigrations, copy, directory, [.. remove.Select(garage => ((Guid?)garage, "garage-deletion"))], null, cancellationToken);
                discarded++;
                continue;
            }

            var location = DerivedLocation(copy.LocationKey);
            var derived = await WriteDerivedAsync(directory, BackupFormat.Resolve(root, location), manifest, copy.BackupId, remove.ToHashSet(), cancellationToken);
            await SnapshotWriter.RegisterAsync(sourceMigrations, derived, location, TimeSpan.Zero, cancellationToken, copy.ExpiresUtc);
            await RemoveAsync(sourceMigrations, copy, directory, [.. remove.Select(garage => ((Guid?)garage, "garage-deletion"))], derived.BackupId, cancellationToken);
            reprocessed++;
        }

        await using var overdue = sourceMigrations.CreateCommand(
            "SELECT count(*) FROM garagemotor_ops.backup_catalog WHERE state NOT IN ('deleted') AND effective_deadline_utc <= @now");
        overdue.Parameters.AddWithValue("now", DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc));
        return new PruneSummary(expired, reprocessed, discarded, (int)(long)(await overdue.ExecuteScalarAsync(cancellationToken))!);
    }

    /// <summary>Nome privado da derivada: o nome-base da cópia original (sem o sufixo de derivação anterior) e um sufixo novo.</summary>
    private static string DerivedLocation(string original)
    {
        var marker = original.IndexOf("--r", StringComparison.Ordinal);
        var baseKey = marker > 0 ? original[..marker] : original;
        return SnapshotWriter.ValidLocation($"{(baseKey.Length > 140 ? baseKey[..140] : baseKey)}--r{Guid.NewGuid():N}");
    }

    private static async Task<BackupManifest> WriteDerivedAsync(string source, string final, BackupManifest manifest, Guid originalId, HashSet<Guid> remove, CancellationToken cancellationToken)
    {
        var working = final + ".creating";
        if (Directory.Exists(final) || Directory.Exists(working))
        {
            throw new BackupException("destination-exists");
        }

        Documents.PrivateFileStore.EnsureDirectory(working);
        try
        {
            var tables = new List<BackupTable>();
            foreach (var table in manifest.Tables)
            {
                var target = BackupFormat.Resolve(working, table.Path);
                long rows = 0;
                using (var reader = new StreamReader(BackupFormat.Resolve(source, table.Path), new UTF8Encoding(false)))
                await using (var output = BackupFormat.CreatePrivateFile(target))
                await using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
                {
                    var header = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
                    await writer.WriteAsync(header + "\n");
                    var garageColumn = Array.IndexOf(header.Split(','), "garage_id");
                    foreach (var (raw, field) in BackupFormat.ReadCsvRecords(reader, Math.Max(garageColumn, 0)))
                    {
                        if (garageColumn >= 0 && field is not null && Guid.TryParse(field, out var garage) && remove.Contains(garage))
                        {
                            continue;
                        }

                        await writer.WriteAsync(raw);
                        rows++;
                    }
                }

                var (sha, size) = await BackupFormat.HashFileAsync(target, cancellationToken);
                tables.Add(table with { Rows = rows, Sha256 = sha, SizeBytes = size });
            }

            var files = new List<BackupFile>();
            foreach (var file in manifest.Files.Where(file => !remove.Contains(file.GarageId)))
            {
                await BackupFormat.CopyVerifiedAsync(BackupFormat.Resolve(source, file.Path), BackupFormat.Resolve(working, file.Path), file.Sha256, file.SizeBytes, "snapshot-integrity", cancellationToken);
                files.Add(file);
            }

            var derived = manifest with
            {
                BackupId = Guid.CreateVersion7(),
                DerivedFrom = originalId,
                GarageIds = [.. manifest.GarageIds.Where(garage => !remove.Contains(garage))],
                Tables = [.. tables],
                Files = [.. files],
            };
            await BackupFormat.WriteManifestAsync(working, derived, cancellationToken);
            Directory.Move(working, final);
            await BackupFormat.VerifyAsync(final, cancellationToken);
            return derived;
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

    private static async Task RemoveAsync(NpgsqlDataSource dataSource, CatalogEntry copy, string directory, (Guid? GarageId, string Reason)[] removals, Guid? replacement, CancellationToken cancellationToken)
    {
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using (var update = new NpgsqlCommand(
                "UPDATE garagemotor_ops.backup_catalog SET state = 'deleted', removed_utc = clock_timestamp() WHERE backup_id = @id AND state <> 'deleted'",
                connection,
                transaction))
            {
                update.Parameters.AddWithValue("id", copy.BackupId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var (garageId, reason) in removals)
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO garagemotor_ops.backup_removals (backup_id, garage_id, reason, replacement_id) VALUES (@backup, @garage, @reason, @replacement)",
                    connection,
                    transaction);
                insert.Parameters.AddWithValue("backup", copy.BackupId);
                insert.Parameters.AddWithValue("garage", garageId is { } garage ? garage : DBNull.Value);
                insert.Parameters.AddWithValue("reason", reason);
                insert.Parameters.AddWithValue("replacement", replacement is { } id ? id : DBNull.Value);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
