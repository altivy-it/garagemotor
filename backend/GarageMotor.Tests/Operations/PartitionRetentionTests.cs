using System.Globalization;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Operations.Backup;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Documents;
using GarageMotor.Tests.Fixtures;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Operations;

/// <summary>
/// T076: qualificação de partições, retenção e restauração no cluster efêmero do perfil `restore` (o relógio da manutenção
/// de partições pode avançar e recuar sem afetar o banco compartilhado).
/// <list type="bullet">
/// <item>Janela 12 meses anteriores/3 futuros/default em toda tabela gerida, idempotente em 10 execuções após o rollover,
/// com cada índice do pai (inclusive o GIN de busca) anexado em toda partição filha; o attach move linhas da default sem
/// quebrar FKs e a cópia restaurada continua idêntica.</item>
/// <item>O catálogo leva o prazo do pedido às cópias anteriores e às criadas durante o processamento, e nem o prazo do
/// pedido nem o efetivo da cópia podem ser estendidos ou reiniciados.</item>
/// <item>A restauração exige que a própria cópia esteja catalogada e disponível, e que toda cópia vencida tenha remoção
/// confirmada; nenhuma restauração reintroduz garagem concluída.</item>
/// <item>A retenção de 90 dias remove só auditoria antiga, sem apagar finanças por idade nem dados de outra garagem.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class PartitionRetentionTests : IAsyncLifetime
{
    private const string Password = "GarageMotor-Partition-Test-Password-2026!";
    private readonly TemporaryDirectory workspace = RealEnvironment.CreateTemporaryDirectory();
    private readonly NpgsqlDataSource source = NpgsqlDataSource.Create(Required("ConnectionStrings__GarageMotorMigrations"));
    private readonly NpgsqlDataSource target = NpgsqlDataSource.Create(Required("ConnectionStrings__GarageMotorRestoreTarget"));
    private readonly Database runtime = new(Required("ConnectionStrings__GarageMotor"));
    private IDataProtectionProvider protection = null!;
    private PrivateFileStore sourceFiles = null!;

    private string Backups => Path.Combine(workspace.Path, "backups");

    private string TargetFiles => Path.Combine(workspace.Path, "target-files");

    public async ValueTask InitializeAsync()
    {
        protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(workspace.Path, "keys")));
        sourceFiles = new PrivateFileStore(Path.Combine(workspace.Path, "source-files"));
        await ResetAsync(source);
        await ResetAsync(target);
    }

    public async ValueTask DisposeAsync()
    {
        await runtime.DisposeAsync();
        await source.DisposeAsync();
        await target.DisposeAsync();
        workspace.Dispose();
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task WindowIsIdempotentAfterRolloverAttachesSafelyAndKeepsEverySearchIndexOnEveryChild()
    {
        var seed = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        var manager = new PartitionManager(source, NullLogger<PartitionManager>.Instance, clock);
        var month = new DateOnly(now.Year, now.Month, 1);

        await manager.EnsureAllMonthlyPartitionsAsync();
        await AssertWindowAsync(month);

        // Rollover seguido de 10 execuções: a primeira cria o mês novo, as seguintes não mudam nada.
        clock.UtcNow = now.AddMonths(1);
        await manager.EnsureAllMonthlyPartitionsAsync();
        var afterRollover = await PartitionInventoryAsync();
        for (var run = 0; run < 10; run++)
        {
            await manager.EnsureAllMonthlyPartitionsAsync();
        }

        Assert.Equal(afterRollover, await PartitionInventoryAsync());
        await AssertWindowAsync(month.AddMonths(1));
        await AssertEveryParentIndexIsAttachedOnEveryChildAsync();

        // A despesa antiga (fora da janela) está na default; uma janela que alcança o mês dela cria a partição e move a
        // linha com o comprovante ainda vinculado (FK composta), sem perder nem duplicar dados.
        var oldMonth = new DateOnly(seed.OldSpentOn.Year, seed.OldSpentOn.Month, 1);
        var oldPartition = $"expenses_{oldMonth.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.expenses_default WHERE expense_id = '{seed.OldExpense}'"));
        var before = await DomainRowsAsync(source, except: "audit_events");
        clock.UtcNow = new DateTimeOffset(oldMonth.AddMonths(PartitionManager.PreviousMonths).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        await manager.EnsureAllMonthlyPartitionsAsync();
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.{oldPartition} WHERE expense_id = '{seed.OldExpense}'"));
        Assert.Equal(0L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.expenses_default WHERE expense_id = '{seed.OldExpense}'"));
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.attachments a JOIN garagemotor.expenses e ON e.expense_id = a.expense_id WHERE e.expense_id = '{seed.OldExpense}'"));
        Assert.Equal(before, await DomainRowsAsync(source, except: "audit_events"));
        await AssertEveryParentIndexIsAttachedOnEveryChildAsync();

        // A busca full-text continua encontrando a despesa movida pela partição nova.
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.{oldPartition} WHERE garagemotor.search_document(description) @@ garagemotor.search_query('pg_catalog.portuguese', 'antiga')"));

        var (_, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "particoes", TimeSpan.FromDays(30));
        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        await SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options());
        Assert.Equal(await DomainRowsAsync(source), await DomainRowsAsync(target));
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task CatalogDeadlineCoversCopiesBeforeAndDuringDeletionAndCannotBeExtendedOrRestarted()
    {
        var seed = await SeedAsync();
        var (before, _) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "antes", TimeSpan.FromDays(90));
        Assert.Contains(seed.GarageA, before.GarageIds);

        await RequestAsync(seed.Owner, seed.GarageA);
        var (requested, deadline) = await DeletionAsync(seed.GarageA);
        Assert.Equal(requested.AddDays(30), deadline);
        Assert.Equal(deadline, await EffectiveDeadlineAsync(before.BackupId));

        // Uma cópia registrada durante o processamento (por exemplo, por outra ferramenta do operador) herda o prazo.
        var during = Guid.NewGuid();
        await ExecuteAsync(
            source,
            $"""
            INSERT INTO garagemotor_ops.backup_catalog (backup_id, created_utc, expires_utc, manifest_sha256, location_key, garage_ids, state, effective_deadline_utc)
            VALUES ('{during}', clock_timestamp(), clock_timestamp() + interval '90 days', sha256('durante'::bytea), 'durante', ARRAY['{seed.GarageA}', '{seed.GarageB}']::uuid[], 'ready', clock_timestamp() + interval '90 days')
            """);
        Assert.Equal(deadline, await EffectiveDeadlineAsync(during));

        // Nenhum caminho estende o prazo: nem a cópia, nem o pedido, nem um segundo pedido.
        await ExecuteAsync(source, $"UPDATE garagemotor_ops.backup_catalog SET effective_deadline_utc = effective_deadline_utc + interval '60 days', expires_utc = expires_utc + interval '60 days' WHERE backup_id IN ('{before.BackupId}', '{during}')");
        Assert.Equal(deadline, await EffectiveDeadlineAsync(before.BackupId));
        Assert.Equal(deadline, await EffectiveDeadlineAsync(during));
        foreach (var change in new[]
                 {
                     "deadline_utc = deadline_utc + interval '1 day'",
                     "requested_utc = requested_utc + interval '1 day', deadline_utc = deadline_utc + interval '1 day'",
                     $"garage_id = '{Guid.NewGuid()}'",
                     "sequence = sequence + 100",
                 })
        {
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, $"UPDATE garagemotor_ops.deletion_authority SET {change} WHERE garage_id = '{seed.GarageA}'"));
        }

        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, $"DELETE FROM garagemotor_ops.deletion_authority WHERE garage_id = '{seed.GarageA}'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, $"INSERT INTO garagemotor_ops.deletion_authority (garage_id, requested_utc, deadline_utc) VALUES ('{seed.GarageA}', clock_timestamp(), clock_timestamp() + interval '30 days')"));
        Assert.Equal((requested, deadline), await DeletionAsync(seed.GarageA));

        // Concluída a exclusão, a conclusão não pode ser desfeita e o prazo segue o mesmo.
        Assert.Equal(1, await new DeletionAuthorityStore(source, sourceFiles).ProcessRequestedAsync());
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, $"UPDATE garagemotor_ops.deletion_authority SET state = 'requested', completed_utc = NULL WHERE garage_id = '{seed.GarageA}'"));
        Assert.Equal((requested, deadline), await DeletionAsync(seed.GarageA));
        Assert.Equal(deadline, await EffectiveDeadlineAsync(before.BackupId));
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task RestoreRequiresACataloguedAvailableCopyAndConfirmedRemovalOfEveryOverdueCopy()
    {
        var seed = await SeedAsync();
        var (kept, keptDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "mantida", TimeSpan.FromDays(60));
        var (_, withdrawnDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "retirada", TimeSpan.FromDays(60));
        var (overdue, _) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "vencida", TimeSpan.FromDays(1));
        var (stray, strayDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "avulsa", TimeSpan.FromDays(60));

        // Cópia fora do catálogo (o operador apagou o registro): sem confirmação de prazo, não é restaurável.
        await ExecuteAsync(source, $"DELETE FROM garagemotor_ops.backup_catalog WHERE backup_id = '{stray.BackupId}'");

        // Cópia guardada fora do destino gerenciado antes de o pruner retirá-la: a retirada confirmada vale para ela.
        var stash = Path.Combine(workspace.Path, "stash");
        CopyDirectory(withdrawnDirectory, stash);
        await RequestAsync(seed.Owner, seed.GarageA);
        Assert.Equal(1, await new DeletionAuthorityStore(source, sourceFiles).ProcessRequestedAsync());

        // Cópia vencida sem confirmação de remoção bloqueia qualquer restauração até o pruner confirmar.
        await ExecuteAsync(source, $"UPDATE garagemotor_ops.backup_catalog SET expires_utc = created_utc + interval '1 millisecond' WHERE backup_id = '{overdue.BackupId}'");
        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        await AssertBlockedAsync("catalog-overdue", keptDirectory, DeletionStateArtifact.Open(artifact, protection));

        var pruned = await BackupPruner.RunAsync(source, Backups, DateTime.UtcNow.AddSeconds(2));
        Assert.Equal(0, pruned.Overdue);
        (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        var authority = DeletionStateArtifact.Open(artifact, protection);
        await AssertBlockedAsync("snapshot-uncatalogued", strayDirectory, authority);
        await AssertBlockedAsync("snapshot-withdrawn", stash, authority);
        Assert.False(Directory.Exists(keptDirectory));

        // A cópia derivada (sem a garagem excluída) é a única disponível e restaura sem reintroduzir a garagem.
        var derived = await ScalarAsync<string>(source, $"SELECT location_key FROM garagemotor_ops.backup_catalog WHERE derived_from = '{kept.BackupId}' AND state = 'ready'");
        var summary = await SnapshotRestorer.RestoreAsync(target, TargetFiles, Path.Combine(Backups, derived!), authority, Options());
        Assert.Equal(0, summary.GaragesRemoved);
        Assert.Equal(0L, await ScalarAsync<long>(target, $"SELECT count(*) FROM garagemotor.garages WHERE garage_id = '{seed.GarageA}'"));
        Assert.Equal(1L, await ScalarAsync<long>(target, $"SELECT count(*) FROM garagemotor.garages WHERE garage_id = '{seed.GarageB}'"));
        Assert.Equal("completed", await ScalarAsync<string>(target, $"SELECT state FROM garagemotor_ops.deletion_authority WHERE garage_id = '{seed.GarageA}'"));
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task AuditRetentionRemovesOnlyEventsOlderThanNinetyDaysWithoutTouchingFinancesOrOtherGarages()
    {
        var seed = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var events = new (Guid Garage, int AgeDays, bool Kept)[]
        {
            (seed.GarageA, 91, false), (seed.GarageA, 89, true), (seed.GarageB, 400, false), (seed.GarageB, 1, true),
        };
        foreach (var (garage, age, _) in events)
        {
            await ExecuteAsync(
                source,
                $"INSERT INTO garagemotor.audit_events (garage_id, occurred_utc, actor_id, action) VALUES ('{garage}', '{now.AddDays(-age):O}'::timestamptz, 'retention-test', 'retention.{age}')");
        }

        var before = await DomainRowsAsync(source, except: "audit_events");
        await new PartitionManager(source, NullLogger<PartitionManager>.Instance, new MutableClock(now)).EnsureAllMonthlyPartitionsAsync();

        foreach (var (garage, age, kept) in events)
        {
            Assert.Equal(kept ? 1L : 0L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.audit_events WHERE garage_id = '{garage}' AND action = 'retention.{age}'"));
        }

        // As despesas antigas (dois anos) e todo o restante das duas garagens ficam intactos.
        Assert.Equal(before, await DomainRowsAsync(source, except: "audit_events"));
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.expenses WHERE expense_id = '{seed.OldExpense}'"));
        Assert.True(await ScalarAsync<long>(source, "SELECT count(*) FROM garagemotor.audit_events WHERE action <> 'retention.89' AND action <> 'retention.1'") > 0);
    }

    private static RestoreOptions Options() => new(DateTime.UtcNow, RestoreOptions.DefaultMaximumAuthorityAge);

    private async Task AssertBlockedAsync(string code, string directory, OperationalState authority)
    {
        var error = await Assert.ThrowsAsync<BackupException>(() => SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, authority, Options()));
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT count(*) FROM garagemotor.users"));
        Assert.False(Directory.Exists(Path.Combine(TargetFiles, "objects")) && Directory.EnumerateFiles(Path.Combine(TargetFiles, "objects"), "*", SearchOption.AllDirectories).Any());
    }

    private sealed record Seed(Guid Owner, Guid GarageA, Guid GarageB, Guid OldExpense, DateOnly OldSpentOn);

    private async Task<Seed> SeedAsync()
    {
        var identity = new IdentityStore(runtime);
        var operations = new OperationStore(runtime);
        var audit = new AuditStore();
        var garages = new GarageStore(runtime, operations);
        var vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        var expenses = new ExpenseStore(garages, operations, audit);
        var documents = new DocumentStore(garages, operations, audit, sourceFiles);
        var owner = await identity.RegisterAccountAsync($"partition-owner-{Guid.NewGuid():N}@example.test", "Dona Partições", Password);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var oldSpentOn = new DateOnly(today.Year, today.Month, 10).AddMonths(-24);
        var ids = new List<Guid>();
        var oldExpense = Guid.Empty;
        foreach (var name in new[] { "Família A", "Família B" })
        {
            var garage = Id((await garages.CreateGarageAsync(owner, Guid.NewGuid(), name, null)).Value);
            ids.Add(garage);
            var car = Id((await vehicles.CreateVehicleAsync(owner, garage, Guid.NewGuid(), new VehicleInput($"Carro {name}", "car", "Marca", "Modelo", 2020, "flex", null, null, null, "active"))).Value);
            Assert.True((await expenses.CreateExpenseAsync(owner, garage, Guid.NewGuid(), new ExpenseInput(car, today, "other", "Estacionamento atual", 1_500))).IsOk);
            if (ids.Count == 2)
            {
                oldExpense = Id((await expenses.CreateExpenseAsync(owner, garage, Guid.NewGuid(), new ExpenseInput(car, oldSpentOn, "other", "Despesa antiga de pedágio", 2_500))).Value);
                var staged = await sourceFiles.StageAsync(new MemoryStream(SyntheticFiles.Pdf(name)), "recibo.pdf", "application/pdf");
                Assert.True((await documents.CreateAsync(owner, garage, Guid.NewGuid(), new AttachmentParent("expense", oldExpense), staged)).IsOk);
            }
        }

        return new Seed(owner, ids[0], ids[1], oldExpense, oldSpentOn);
    }

    private async Task RequestAsync(Guid owner, Guid garage)
    {
        var garages = new GarageStore(runtime, new OperationStore(runtime));
        var current = await garages.GetGarageAsync(owner, garage);
        Assert.True((await garages.RequestDeletionAsync(owner, garage, current.Value.Garage.Version)).IsOk);
    }

    private async Task<(DateTime Requested, DateTime Deadline)> DeletionAsync(Guid garage)
    {
        await using var command = source.CreateCommand($"SELECT requested_utc, deadline_utc FROM garagemotor_ops.deletion_authority WHERE garage_id = '{garage}'");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetDateTime(0), reader.GetDateTime(1));
    }

    private async Task<DateTime> EffectiveDeadlineAsync(Guid backup) =>
        await ScalarAsync<DateTime>(source, $"SELECT effective_deadline_utc FROM garagemotor_ops.backup_catalog WHERE backup_id = '{backup}'");

    private async Task AssertWindowAsync(DateOnly month)
    {
        var inventory = await PartitionInventoryAsync();
        foreach (var definition in PartitionManager.ManagedPartitions)
        {
            Assert.Contains($"{definition.TableName}_default=DEFAULT", inventory);
            for (var offset = -PartitionManager.PreviousMonths; offset <= PartitionManager.FutureMonths; offset++)
            {
                var start = month.AddMonths(offset);
                var name = $"{definition.TableName}_{start.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
                Assert.Contains(inventory, entry => entry.StartsWith(name + "=FOR VALUES FROM ('" + start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal));
            }
        }
    }

    private async Task<List<string>> PartitionInventoryAsync()
    {
        await using var command = source.CreateCommand(
            """
            SET TIME ZONE 'UTC';
            SELECT child.relname || '=' || pg_get_expr(child.relpartbound, child.oid)
            FROM pg_inherits i
            JOIN pg_class parent ON parent.oid = i.inhparent AND parent.relkind = 'p'
            JOIN pg_namespace n ON n.oid = parent.relnamespace AND n.nspname = 'garagemotor'
            JOIN pg_class child ON child.oid = i.inhrelid
            ORDER BY 1
            """);
        var inventory = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            inventory.Add(reader.GetString(0));
        }

        return inventory;
    }

    /// <summary>Todo índice particionado de uma tabela gerida tem um filho válido anexado em cada partição, inclusive a default.</summary>
    private async Task AssertEveryParentIndexIsAttachedOnEveryChildAsync()
    {
        await using var command = source.CreateCommand(
            """
            SELECT parent.relname || ':' || parent_index.relname || ':' || child.relname
            FROM pg_class parent
            JOIN pg_namespace n ON n.oid = parent.relnamespace AND n.nspname = 'garagemotor'
            JOIN pg_index pi ON pi.indrelid = parent.oid
            JOIN pg_class parent_index ON parent_index.oid = pi.indexrelid
            JOIN pg_inherits i ON i.inhparent = parent.oid
            JOIN pg_class child ON child.oid = i.inhrelid
            WHERE parent.relkind = 'p' AND NOT EXISTS (
                SELECT 1 FROM pg_inherits ii
                JOIN pg_index ci ON ci.indexrelid = ii.inhrelid AND ci.indisvalid
                WHERE ii.inhparent = parent_index.oid AND ci.indrelid = child.oid)
            ORDER BY 1
            """);
        var missing = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                missing.Add(reader.GetString(0));
            }
        }

        Assert.Empty(missing);
        foreach (var definition in PartitionManager.ManagedPartitions)
        {
            Assert.True(await ScalarAsync<long>(source, $"SELECT count(*) FROM pg_inherits WHERE inhparent = 'garagemotor.{definition.TableName}'::regclass") >= PartitionManager.PreviousMonths + PartitionManager.FutureMonths + 2);
        }

        // As tabelas pesquisáveis têm GIN de busca no pai, portanto em cada filho.
        Assert.True(await ScalarAsync<long>(source, "SELECT count(*) FROM pg_index pi JOIN pg_class c ON c.oid = pi.indexrelid JOIN pg_am am ON am.oid = c.relam WHERE pi.indrelid = 'garagemotor.expenses'::regclass AND am.amname = 'gin'") >= 1);
    }

    /// <summary>Linhas de todas as tabelas de domínio como JSON ordenado (origem e destino comparados valor a valor).</summary>
    private static async Task<Dictionary<string, string?>> DomainRowsAsync(NpgsqlDataSource dataSource, string? except = null)
    {
        var tables = new List<string>();
        await using (var command = dataSource.CreateCommand(
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition ORDER BY 1"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var rows = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var table in tables.Where(table => table != except && !BackupFormat.ExcludedTables.Contains("garagemotor." + table) && !BackupFormat.ExcludedTables.Contains(table)))
        {
            rows[table] = await ScalarAsync<string>(dataSource, $"SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text), '[]'::jsonb)::text FROM garagemotor.\"{table}\" t");
        }

        return rows;
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    private static Guid Id(OperationResult? result) => result!.Response.ResourceId!.Value;

    private static async Task ResetAsync(NpgsqlDataSource dataSource)
    {
        var tables = new List<string>();
        await using (var command = dataSource.CreateCommand(
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add("garagemotor." + reader.GetString(0));
            }
        }

        await ExecuteAsync(dataSource, $"TRUNCATE {string.Join(", ", tables)}, garagemotor_ops.backup_removals, garagemotor_ops.backup_catalog, garagemotor_ops.deletion_authority RESTART IDENTITY CASCADE");
        await ExecuteAsync(dataSource, "UPDATE garagemotor_ops.maintenance SET requested_token = NULL, requested_utc = NULL, acknowledged_token = NULL, acknowledged_utc = NULL");
    }

    private static async Task<T?> ScalarAsync<T>(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{name} is required by the isolated restore profile.");

    private sealed class MutableClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
