using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Charging;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Maintenance;
using GarageMotor.Api.Vehicles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace GarageMotor.Api.Operations;

/// <summary>Recusa da montagem: o requisitante deixou de ser owner ou um comprovante falhou na integridade.</summary>
public sealed class ExportRejectedException(string reason) : Exception(reason);

/// <summary>
/// Monta o ZIP da exportação familiar com os recursos públicos da garagem (mesma forma da API), os comprovantes prontos
/// e `manifest.json` com SHA-256 de cada arquivo. Lê pelas stores com o owner que pediu como ator, então o contexto RLS
/// é o da garagem do job e a permissão é revalidada na montagem. Não inclui convites, recibos, auditoria, e-mails,
/// hashes, chaves de armazenamento nem o catálogo operacional.
/// </summary>
public sealed class ExportBuilder(
    GarageStore garages,
    VehicleStore vehicles,
    ExpenseStore expenses,
    FuelStore fuel,
    ElectricChargeStore charging,
    MaintenanceStore maintenance,
    DocumentStore documents,
    PrivateFileStore files,
    TimeProvider timeProvider)
{
    public const string Format = "garagemotor-export";
    private const int Page = GarageStore.MaximumPageSize;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] NotIncluded = ["credenciais e senhas", "sessões e códigos de recuperação", "convites", "recibos de operação", "auditoria", "e-mails"];

    public async Task<(byte[] Sha256, long SizeBytes)> BuildAsync(Guid garageId, Guid requesterId, string storageKey, CancellationToken cancellationToken)
    {
        var garage = await garages.GetGarageAsync(requesterId, garageId, cancellationToken);
        if (!garage.IsOk || garage.Value.Role != GarageRole.Owner)
        {
            throw new ExportRejectedException("requester");
        }

        var documentsList = await documents.ListReadyAsync(requesterId, garageId, cancellationToken);
        if (!documentsList.IsOk)
        {
            throw new ExportRejectedException("requester");
        }

        var data = new List<(string Path, string Json)>
        {
            ("data/garage.json", GarageResources.Garage(garage.Value.Garage)),
            ("data/members.json", await CollectAsync(cursor => Wrap(garages.ListMembersAsync(requesterId, garageId, Page, cursor, cancellationToken)), GarageResources.Member)),
            ("data/vehicles.json", await CollectAsync(cursor => Wrap(vehicles.ListVehiclesAsync(requesterId, garageId, Page, cursor, cancellationToken)), VehicleStore.Serialize)),
            ("data/expenses.json", await CollectAsync(cursor => Wrap(expenses.ListExpensesAsync(requesterId, garageId, ExpenseFilter.None, Page, cursor, cancellationToken)), ExpenseStore.Serialize)),
            ("data/fuel-records.json", await CollectAsync(async cursor => { var r = await fuel.ListFuelRecordsAsync(requesterId, garageId, Page, cursor, cancellationToken); return (r.Status, r.Value); }, FuelStore.Serialize)),
            ("data/charging-sessions.json", await CollectAsync(async cursor => { var r = await charging.ListChargesAsync(requesterId, garageId, ExpenseFilter.None, Page, cursor, cancellationToken); return (r.Status, r.Value); }, ElectricChargeStore.Serialize)),
            ("data/electricity-tariffs.json", await CollectAsync(async cursor => { var r = await charging.ListTariffsAsync(requesterId, garageId, Page, cursor, cancellationToken); return (r.Status, r.Value); }, ElectricChargeStore.Serialize)),
            ("data/maintenance.json", await CollectAsync(cursor => Wrap(maintenance.ListMaintenanceAsync(requesterId, garageId, Page, cursor, cancellationToken)), MaintenanceStore.Serialize)),
            ("data/plans.json", await CollectAsync(cursor => Wrap(maintenance.ListPlansAsync(requesterId, garageId, Page, cursor, cancellationToken)), MaintenanceStore.Serialize)),
            ("data/commitments.json", await CollectAsync(cursor => Wrap(maintenance.ListCommitmentsAsync(requesterId, garageId, Page, cursor, cancellationToken)), MaintenanceStore.Serialize)),
            ("data/attachments.json", Items(documentsList.Value!.Select(DocumentStore.Serialize))),
        };

        var manifestFiles = new List<object>();
        await using (var output = files.CreateExportFile(garageId, storageKey))
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
            {
                foreach (var (path, json) in data)
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    await WriteEntryAsync(archive, path, bytes, cancellationToken);
                    manifestFiles.Add(new { path, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), sizeBytes = bytes.LongLength });
                }

                foreach (var attachment in documentsList.Value!)
                {
                    var path = $"attachments/{attachment.Id:D}{Extension(attachment.MediaType)}";
                    var (sha, size) = await CopyAttachmentAsync(archive, path, attachment, cancellationToken);
                    manifestFiles.Add(new { path, sha256 = sha, sizeBytes = size });
                }

                var manifest = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    format = Format,
                    formatVersion = 1,
                    garageId,
                    generatedUtc = timeProvider.GetUtcNow().UtcDateTime,
                    files = manifestFiles,
                    notIncluded = NotIncluded,
                }, JsonOptions);
                await WriteEntryAsync(archive, "manifest.json", manifest, cancellationToken);
            }

            await output.FlushAsync(cancellationToken);
            output.Position = 0;
            var hash = await SHA256.HashDataAsync(output, cancellationToken);
            var length = output.Length;
            await output.DisposeAsync();
            files.CompleteExport(garageId, storageKey);
            return (hash, length);
        }
    }

    private static async Task<(StoreStatus, Page<T>?)> Wrap<T>(Task<StoreResult<Page<T>>> task)
    {
        var result = await task;
        return (result.Status, result.Value);
    }

    private static async Task<string> CollectAsync<T>(Func<PageCursor?, Task<(StoreStatus Status, Page<T>? Page)>> fetch, Func<T, string> serialize)
    {
        var items = new List<string>();
        PageCursor? cursor = null;
        do
        {
            var (status, page) = await fetch(cursor);
            if (status != StoreStatus.Ok || page is null)
            {
                throw new ExportRejectedException("requester");
            }

            items.AddRange(page.Items.Select(serialize));
            cursor = page.Next;
        }
        while (cursor is not null);

        return Items(items);
    }

    private static string Items(IEnumerable<string> items) => "{\"items\":[" + string.Join(',', items) + "]}";

    private static string Extension(string mediaType) => mediaType switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => ".bin",
    };

    private static async Task WriteEntryAsync(ZipArchive archive, string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(bytes, cancellationToken);
    }

    private async Task<(string Sha256, long SizeBytes)> CopyAttachmentAsync(ZipArchive archive, string path, AttachmentRecord attachment, CancellationToken cancellationToken)
    {
        await using var source = files.OpenRead(attachment.GarageId, attachment.StorageKey) ?? throw new ExportRejectedException("integrity");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        long size = 0;
        await using (var target = entry.Open())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                size += read;
            }
        }

        var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (size != attachment.SizeBytes || !string.Equals(sha, attachment.Sha256, StringComparison.Ordinal))
        {
            throw new ExportRejectedException("integrity");
        }

        return (sha, size);
    }
}

/// <summary>Contagens de uma passada do worker, sem ids nem conteúdo.</summary>
public sealed record OperationsSummary(int DeletionsCompleted, int ExportsReady, int ExportsFailed, int ExportsExpired);

/// <summary>
/// Worker interno da mesma aplicação, sem broker (T063): conclui exclusões pedidas, prepara exportações pendentes, marca
/// como falhas as que ficaram presas e expira as de mais de 24 horas, coletando o arquivo. Descobre os jobs com a role
/// de migrations e monta cada exportação só com o contexto do job persistido. Cada etapa passa pelo gate de manutenção.
/// </summary>
public sealed class OperationsWorker(
    NpgsqlDataSource migrationDataSource,
    ExportBuilder builder,
    DeletionAuthorityStore deletions,
    MaintenanceGate gate,
    PrivateFileStore files,
    TimeProvider timeProvider,
    IConfiguration configuration,
    ILogger<OperationsWorker> logger) : BackgroundService
{
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);
    private const int ExportsPerPass = 3;

    private static readonly Action<ILogger, int, int, int, int, Exception?> LogSummary = LoggerMessage.Define<int, int, int, int>(
        LogLevel.Information,
        new EventId(5500, "OperationsWorkerPass"),
        "Operations worker: deletions {Deletions}, exports ready {Ready}, failed {Failed}, expired {Expired}.");

    private static readonly Action<ILogger, string, Exception?> LogFailure = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(5501, "OperationsWorkerFailed"),
        "Operations worker step failed: {ExceptionType}.");

    public async Task<OperationsSummary> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var completed = await GatedAsync(() => deletions.ProcessRequestedAsync(cancellationToken));
        var expired = await GatedAsync(() => ExpireAsync(cancellationToken));
        var failed = await GatedAsync(() => FailStuckAsync(cancellationToken));
        var ready = 0;
        for (var index = 0; index < ExportsPerPass; index++)
        {
            var outcome = await GatedAsync(() => ProcessNextExportAsync(cancellationToken));
            if (outcome == 0)
            {
                break;
            }

            if (outcome > 0)
            {
                ready++;
            }
            else
            {
                failed++;
            }
        }

        return new OperationsSummary(completed, ready, failed, expired);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue<int?>("Operations:WorkerIntervalSeconds") ?? 5, 1, 3600));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var summary = await RunOnceAsync(stoppingToken);
                if (summary != new OperationsSummary(0, 0, 0, 0))
                {
                    LogSummary(logger, summary.DeletionsCompleted, summary.ExportsReady, summary.ExportsFailed, summary.ExportsExpired, null);
                }
            }
            catch (Exception exception) when (exception is NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                LogFailure(logger, exception.GetType().Name, null);
            }

            try
            {
                await Task.Delay(interval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<int> GatedAsync(Func<Task<int>> step)
    {
        if (!gate.TryEnter())
        {
            return 0;
        }

        try
        {
            return await step();
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>1 = pronta, -1 = falhou, 0 = nenhuma pendente.</summary>
    private async Task<int> ProcessNextExportAsync(CancellationToken cancellationToken)
    {
        var storageKey = PrivateFileStore.NewStorageKey();
        await using var claim = migrationDataSource.CreateCommand(
            """
            UPDATE garagemotor.exports
            SET state = 'running', started_utc = clock_timestamp(), storage_key = @key, version = version + 1
            WHERE export_id = (
                SELECT export_id FROM garagemotor.exports
                WHERE state = 'pending' AND expires_utc > clock_timestamp()
                ORDER BY created_utc
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING export_id, garage_id, requested_by_user_id
            """);
        claim.Parameters.AddWithValue("key", storageKey);
        Guid exportId;
        Guid garageId;
        Guid requesterId;
        await using (var reader = await claim.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return 0;
            }

            (exportId, garageId, requesterId) = (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
        }

        try
        {
            var (sha, size) = await builder.BuildAsync(garageId, requesterId, storageKey, cancellationToken);
            await using var complete = migrationDataSource.CreateCommand(
                """
                UPDATE garagemotor.exports
                SET state = 'ready', sha256 = @sha, size_bytes = @size, completed_utc = clock_timestamp(), version = version + 1
                WHERE export_id = @id AND state = 'running' AND expires_utc > clock_timestamp()
                """);
            complete.Parameters.AddWithValue("sha", sha);
            complete.Parameters.AddWithValue("size", size);
            complete.Parameters.AddWithValue("id", exportId);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                return 1;
            }

            // Expirou, foi removida com a garagem ou marcada como falha durante a montagem: o arquivo não fica.
            files.RemoveExport(garageId, storageKey);
            return -1;
        }
        catch (Exception exception) when (exception is ExportRejectedException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            files.RemoveExport(garageId, storageKey);
            await using var fail = migrationDataSource.CreateCommand(
                "UPDATE garagemotor.exports SET state = 'failed', storage_key = NULL, completed_utc = clock_timestamp(), version = version + 1 WHERE export_id = @id AND state = 'running'");
            fail.Parameters.AddWithValue("id", exportId);
            await fail.ExecuteNonQueryAsync(cancellationToken);
            return -1;
        }
    }

    private async Task<int> ExpireAsync(CancellationToken cancellationToken)
    {
        await using var command = migrationDataSource.CreateCommand(
            """
            WITH due AS (
                SELECT export_id, garage_id, storage_key FROM garagemotor.exports
                WHERE state IN ('pending', 'running', 'ready') AND expires_utc <= clock_timestamp()
                FOR UPDATE SKIP LOCKED)
            UPDATE garagemotor.exports e
            SET state = 'expired', storage_key = NULL, sha256 = NULL, size_bytes = NULL, version = e.version + 1
            FROM due
            WHERE e.export_id = due.export_id
            RETURNING due.garage_id, due.storage_key
            """);
        var collected = new List<(Guid GarageId, string? Key)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                collected.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        foreach (var (garageId, key) in collected)
        {
            if (key is not null)
            {
                files.RemoveExport(garageId, key);
            }
        }

        return collected.Count;
    }

    private async Task<int> FailStuckAsync(CancellationToken cancellationToken)
    {
        await using var command = migrationDataSource.CreateCommand(
            """
            WITH stuck AS (
                SELECT export_id, garage_id, storage_key FROM garagemotor.exports
                WHERE state = 'running' AND started_utc < clock_timestamp() - @stuck
                FOR UPDATE SKIP LOCKED)
            UPDATE garagemotor.exports e
            SET state = 'failed', storage_key = NULL, completed_utc = clock_timestamp(), version = e.version + 1
            FROM stuck
            WHERE e.export_id = stuck.export_id
            RETURNING stuck.garage_id, stuck.storage_key
            """);
        command.Parameters.AddWithValue("stuck", StuckAfter);
        var failed = new List<(Guid GarageId, string? Key)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                failed.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        foreach (var (garageId, key) in failed)
        {
            if (key is not null)
            {
                files.RemoveExport(garageId, key);
            }
        }

        return failed.Count;
    }
}
