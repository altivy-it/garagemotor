using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace GarageMotor.Api.Documents;

/// <summary>Contagens de uma passada, sem ids, nomes, caminhos ou conteúdo.</summary>
public sealed record ReconcileSummary(int StagingRemoved, int OrphansRemoved, int Collected, int PendingReady, int PendingDiscarded, int MissingReady);

/// <summary>
/// Reconciliação entre o volume privado e o banco (T056), idempotente e segura para repetir:
/// <list type="bullet">
/// <item>staging com mais de 24 horas é removido (envio interrompido);</item>
/// <item>arquivo final sem linha que o referencie, com mais de 24 horas, é removido; a referência é conferida no banco
/// imediatamente antes de cada remoção;</item>
/// <item>linha `deleting` tem o arquivo coletado (ausente conta como já coletado);</item>
/// <item>linha `pending` com mais de 24 horas vira `ready` se o arquivo estiver no lugar com tamanho e SHA-256 da linha,
/// senão vira `deleting` e o arquivo, se houver, é coletado;</item>
/// <item>linha `ready` sem arquivo ou com tamanho divergente só é contada; nunca é apagada.</item>
/// </list>
/// Usa a role de migrations (atravessa garagens). O log registra apenas o resumo de contagens.
/// </summary>
public sealed class FileReconciler(NpgsqlDataSource migrationDataSource, PrivateFileStore files, TimeProvider timeProvider, ILogger<FileReconciler> logger, Operations.MaintenanceGate? gate = null) : BackgroundService
{
    public static readonly TimeSpan Grace = TimeSpan.FromHours(24);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private static readonly Action<ILogger, int, int, int, int, int, int, Exception?> LogSummary = LoggerMessage.Define<int, int, int, int, int, int>(
        LogLevel.Information,
        new EventId(5300, "AttachmentReconciliation"),
        "Attachment reconciliation: staging {Staging}, orphans {Orphans}, collected {Collected}, pending ready {Ready}, pending discarded {Discarded}, missing ready {Missing}.");

    private static readonly Action<ILogger, string, Exception?> LogFailure = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(5301, "AttachmentReconciliationFailed"),
        "Attachment reconciliation failed: {ExceptionType}.");

    private readonly NpgsqlDataSource migrationDataSource = migrationDataSource ?? throw new ArgumentNullException(nameof(migrationDataSource));
    private readonly PrivateFileStore files = files ?? throw new ArgumentNullException(nameof(files));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ILogger<FileReconciler> logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>Uma passada. `garageScope` restringe linhas e pastas finais a essas garagens (null: todas).</summary>
    public async Task<ReconcileSummary> RunOnceAsync(IReadOnlyCollection<Guid>? garageScope = null, CancellationToken cancellationToken = default)
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime - Grace;
        var stagingRemoved = RemoveOldStaging(cutoff);
        await using var connection = await migrationDataSource.OpenConnectionAsync(cancellationToken);

        var collected = 0;
        foreach (var (garageId, key) in await RowsAsync(connection, "state = 'deleting'", garageScope, null, cancellationToken))
        {
            if (File.Exists(files.ObjectPath(garageId, key)) && files.Remove(garageId, key))
            {
                collected++;
            }
        }

        var pendingReady = 0;
        var pendingDiscarded = 0;
        foreach (var row in await PendingAsync(connection, garageScope, cutoff, cancellationToken))
        {
            var intact = await IsIntactAsync(row.GarageId, row.StorageKey, row.SizeBytes, row.Sha256, cancellationToken);
            if (await MarkAsync(connection, row.Id, intact ? "ready" : "deleting", cancellationToken))
            {
                if (intact)
                {
                    pendingReady++;
                }
                else
                {
                    pendingDiscarded++;
                    files.Remove(row.GarageId, row.StorageKey);
                }
            }
        }

        var missingReady = 0;
        foreach (var (garageId, key, size) in await ReadyAsync(connection, garageScope, cancellationToken))
        {
            var path = files.ObjectPath(garageId, key);
            if (!File.Exists(path) || new FileInfo(path).Length != size)
            {
                missingReady++;
            }
        }

        var orphansRemoved = 0;
        foreach (var garageDirectory in GarageDirectories(garageScope))
        {
            if (!Guid.TryParseExact(Path.GetFileName(garageDirectory), "N", out var garageId))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(garageDirectory))
            {
                var key = Path.GetFileName(path);
                if (!PrivateFileStore.IsStorageKey(key) || File.GetLastWriteTimeUtc(path) > cutoff)
                {
                    continue;
                }

                if (!await IsReferencedAsync(connection, garageId, key, cancellationToken) && files.Remove(garageId, key))
                {
                    orphansRemoved++;
                }
            }
        }

        return new ReconcileSummary(stagingRemoved, orphansRemoved, collected, pendingReady, pendingDiscarded, missingReady);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            // Durante a pausa de backup a reconciliação espera a próxima passada (não remove arquivos do snapshot).
            if (gate is not null && !gate.TryEnter())
            {
                continue;
            }

            try
            {
                var summary = await RunOnceAsync(null, stoppingToken);
                LogSummary(logger, summary.StagingRemoved, summary.OrphansRemoved, summary.Collected, summary.PendingReady, summary.PendingDiscarded, summary.MissingReady, null);
            }
            catch (Exception exception) when (exception is NpgsqlException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                LogFailure(logger, exception.GetType().Name, null);
            }
            finally
            {
                gate?.Exit();
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private int RemoveOldStaging(DateTime cutoff)
    {
        if (!Directory.Exists(files.StagingDirectory))
        {
            return 0;
        }

        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(files.StagingDirectory, "*.part"))
        {
            if (File.GetLastWriteTimeUtc(path) <= cutoff)
            {
                PrivateFileStore.TryDelete(path);
                removed += File.Exists(path) ? 0 : 1;
            }
        }

        return removed;
    }

    private string[] GarageDirectories(IReadOnlyCollection<Guid>? garageScope)
    {
        if (garageScope is not null)
        {
            return garageScope.Select(files.GarageDirectory).Where(Directory.Exists).ToArray();
        }

        return Directory.Exists(files.ObjectsDirectory) ? Directory.GetDirectories(files.ObjectsDirectory) : [];
    }

    private async Task<bool> IsIntactAsync(Guid garageId, string key, long size, string? sha256, CancellationToken cancellationToken)
    {
        if (sha256 is null)
        {
            return false;
        }

        await using var stream = files.OpenRead(garageId, key);
        if (stream is null || stream.Length != size)
        {
            return false;
        }

        return string.Equals(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)), sha256, StringComparison.Ordinal);
    }

    private static async Task<List<(Guid GarageId, string Key)>> RowsAsync(NpgsqlConnection connection, string condition, IReadOnlyCollection<Guid>? scope, DateTime? cutoff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT garage_id, storage_key FROM garagemotor.attachments WHERE {condition} AND (@scope::uuid[] IS NULL OR garage_id = ANY(@scope))",
            connection);
        AddScope(command, scope);
        var rows = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return rows;
    }

    private static async Task<List<(Guid Id, Guid GarageId, string StorageKey, long SizeBytes, string? Sha256)>> PendingAsync(
        NpgsqlConnection connection, IReadOnlyCollection<Guid>? scope, DateTime cutoff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT attachment_id, garage_id, storage_key, size_bytes, sha256 FROM garagemotor.attachments " +
            "WHERE state = 'pending' AND created_utc <= @cutoff AND (@scope::uuid[] IS NULL OR garage_id = ANY(@scope))",
            connection);
        command.Parameters.AddWithValue("cutoff", cutoff);
        AddScope(command, scope);
        var rows = new List<(Guid, Guid, string, long, string?)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }

    private static async Task<List<(Guid GarageId, string Key, long Size)>> ReadyAsync(NpgsqlConnection connection, IReadOnlyCollection<Guid>? scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT garage_id, storage_key, size_bytes FROM garagemotor.attachments WHERE state = 'ready' AND (@scope::uuid[] IS NULL OR garage_id = ANY(@scope))",
            connection);
        AddScope(command, scope);
        var rows = new List<(Guid, string, long)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        }

        return rows;
    }

    /// <summary>Transição condicional: só sai de `pending`, para não sobrescrever uma mudança concorrente.</summary>
    private static async Task<bool> MarkAsync(NpgsqlConnection connection, Guid id, string state, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE garagemotor.attachments SET state = @state, version = version + 1, changed_utc = clock_timestamp() WHERE attachment_id = @id AND state = 'pending'",
            connection);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<bool> IsReferencedAsync(NpgsqlConnection connection, Guid garageId, string key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM garagemotor.attachments WHERE storage_key = @key AND (garage_id <> @g OR state <> 'deleting'))",
            connection);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("g", garageId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static void AddScope(NpgsqlCommand command, IReadOnlyCollection<Guid>? scope) =>
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = scope is null ? DBNull.Value : scope.ToArray() });
}
