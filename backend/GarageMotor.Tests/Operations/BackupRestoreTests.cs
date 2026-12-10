using GarageMotor.Api.Charging;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Maintenance;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Operations.Backup;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Documents;
using GarageMotor.Tests.Fixtures;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Operations;

/// <summary>
/// T059/T064 (FR-023, FR-024, SC-006): backup e restauração com PostgreSQL real e arquivos reais, num cluster efêmero e
/// isolado criado pelo perfil `restore` (`tools/scripts/test-restore.ps1`): banco de origem e banco de destino vazio, com
/// as migrations do produto e as roles sem superusuário. Nada aqui toca o banco compartilhado.
/// <list type="bullet">
/// <item>Restauração recupera 100% das linhas de domínio e dos comprovantes, sem sessões nem códigos de recuperação.</item>
/// <item>Pedido de exclusão posterior ao snapshot é reaplicado antes da promoção; cópias anteriores e reprocessadas não
/// reintroduzem a garagem e preservam as demais.</item>
/// <item>Cópia corrompida, destino existente e autoridade ausente, adulterada, de outra origem, antiga, sem cobertura ou
/// ultrapassada pela origem bloqueiam antes de qualquer escrita no destino.</item>
/// </list>
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class BackupRestoreTests : IAsyncLifetime
{
    private const string Password = "GarageMotor-Restore-Test-Password-2026!";
    private static readonly string[] ConnectionVariables = ["ConnectionStrings__GarageMotor", "ConnectionStrings__GarageMotorMigrations", "ConnectionStrings__GarageMotorRestoreTarget"];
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
    public async Task BackupRestoresEveryValueRelationAndFileIntoAnEmptyTargetWithoutSessionsOrCodes()
    {
        var seed = await SeedAsync();
        var (manifest, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "copia-completa", TimeSpan.FromDays(30));
        Assert.Equal(2, manifest.GarageIds.Length);
        Assert.Equal(2, manifest.Files.Length);
        Assert.DoesNotContain(manifest.Tables, table => BackupFormat.ExcludedTables.Contains(table.Name));
        Assert.Equal(1L, await ScalarAsync<long>(source, "SELECT count(*) FROM garagemotor_ops.backup_catalog WHERE location_key = 'copia-completa' AND state = 'ready'"));

        // A cópia não carrega sessões, códigos, controle operacional nem a configuração externa.
        var text = string.Join('\n', Directory.EnumerateFiles(directory, "*.csv", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain("garagemotor_ops", text, StringComparison.Ordinal);
        foreach (var secret in ConnectionSecrets())
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        var summary = await SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options());
        Assert.Equal((2, 0), (summary.Files, summary.GaragesRemoved));

        foreach (var table in manifest.Tables)
        {
            Assert.Equal(await RowsAsync(source, table.Name), await RowsAsync(target, table.Name));
        }

        var restoredFiles = new PrivateFileStore(TargetFiles);
        foreach (var file in manifest.Files)
        {
            Assert.Equal(await File.ReadAllBytesAsync(sourceFiles.ObjectPath(file.GarageId, file.StorageKey)), await File.ReadAllBytesAsync(restoredFiles.ObjectPath(file.GarageId, file.StorageKey)));
        }

        Assert.True(await ScalarAsync<long>(source, "SELECT count(*) FROM garagemotor.sessions") > 0);
        Assert.True(await ScalarAsync<long>(source, "SELECT count(*) FROM garagemotor.recovery_codes") > 0);
        foreach (var table in new[] { "sessions", "recovery_codes", "recovery_batches", "exports" })
        {
            Assert.Equal(0L, await ScalarAsync<long>(target, $"SELECT count(*) FROM garagemotor.{table}"));
        }

        Assert.Equal(await ScalarAsync<Guid>(source, "SELECT source_instance_id FROM garagemotor_ops.instance"), await ScalarAsync<Guid>(target, "SELECT source_instance_id FROM garagemotor_ops.instance"));
        Assert.Equal(1L, await ScalarAsync<long>(target, "SELECT count(*) FROM garagemotor_ops.backup_catalog WHERE location_key = 'copia-completa'"));
        Assert.Equal(seed.Owner, await ScalarAsync<Guid>(target, $"SELECT owner_user_id FROM garagemotor.garages WHERE garage_id = '{seed.GarageA}'"));
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task DeletionRequestedAfterTheSnapshotIsReappliedBeforeTheRestoredDataIsAvailable()
    {
        var seed = await SeedAsync();
        var (manifest, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "antes-do-pedido", TimeSpan.FromDays(30));
        Assert.Contains(seed.GarageA, manifest.GarageIds);

        await RequestAndPurgeAsync(seed.Owner, seed.GarageA);
        var (artifact, state) = await DeletionStateArtifact.CaptureAsync(source, protection);
        Assert.True(state.Sequence > manifest.AuthoritySequence);

        var summary = await SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options());
        Assert.Equal((1, 1), (summary.GaragesRemoved, summary.Files));
        foreach (var table in manifest.Tables)
        {
            Assert.Equal(await RowsAsync(source, table.Name), await RowsAsync(target, table.Name));
        }

        foreach (var table in await GarageTablesAsync(target))
        {
            Assert.Equal(0L, await ScalarAsync<long>(target, $"SELECT count(*) FROM garagemotor.{table} WHERE garage_id = '{seed.GarageA}'"));
        }

        Assert.False(Directory.Exists(new PrivateFileStore(TargetFiles).GarageDirectory(seed.GarageA)));
        Assert.True(Directory.Exists(new PrivateFileStore(TargetFiles).GarageDirectory(seed.GarageB)));
        Assert.Equal("completed", await ScalarAsync<string>(target, $"SELECT state FROM garagemotor_ops.deletion_authority WHERE garage_id = '{seed.GarageA}'"));

        // Cópia criada depois do pedido já não contém a garagem, nem a que ainda está em processamento.
        var (later, _) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "depois-do-pedido", TimeSpan.FromDays(30));
        Assert.DoesNotContain(seed.GarageA, later.GarageIds);
        await RequestOnlyAsync(seed.Owner, seed.GarageB);
        var (during, duringDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "durante-o-processamento", TimeSpan.FromDays(30));
        Assert.Empty(during.GarageIds);
        Assert.Empty(during.Files);
        Assert.True(await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor.expenses WHERE garage_id = '{seed.GarageB}'") > 0);
        var copied = string.Join('\n', Directory.EnumerateFiles(duringDirectory, "*.csv", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain(seed.GarageB.ToString("D"), copied, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task CorruptedOrIncompleteCopyIsRefusedBeforeTouchingTheTarget()
    {
        await SeedAsync();
        var (_, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "corrompida", TimeSpan.FromDays(30));
        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        var authority = DeletionStateArtifact.Open(artifact, protection);

        var table = Path.Combine(directory, "db", "expenses.csv");
        var original = await File.ReadAllBytesAsync(table);
        var tampered = (byte[])original.Clone();
        tampered[^3] ^= 0x01;
        await File.WriteAllBytesAsync(table, tampered);
        await AssertBlockedAsync("snapshot-integrity", directory, authority);
        await File.WriteAllBytesAsync(table, original);

        var extra = Path.Combine(directory, "files", "intruso.bin");
        await File.WriteAllBytesAsync(extra, [1, 2, 3]);
        await AssertBlockedAsync("snapshot-integrity", directory, authority);
        File.Delete(extra);

        var attachment = Directory.EnumerateFiles(Path.Combine(directory, "files"), "*", SearchOption.AllDirectories).First();
        var bytes = await File.ReadAllBytesAsync(attachment);
        File.Delete(attachment);
        await AssertBlockedAsync("snapshot-incomplete", directory, authority);
        await File.WriteAllBytesAsync(attachment, bytes);

        var manifest = Path.Combine(directory, BackupFormat.ManifestName);
        await File.AppendAllTextAsync(manifest, " ");
        await AssertBlockedAsync("snapshot-integrity", directory, authority);
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task ExistingTargetIsRefusedWithoutChangingIt()
    {
        await SeedAsync();
        var (_, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "destino-existente", TimeSpan.FromDays(30));
        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        await SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options());
        var before = await RowsAsync(target, "expenses");

        var error = await Assert.ThrowsAsync<BackupException>(() =>
            SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options()));
        Assert.Equal("target-not-empty", error.Code);
        Assert.Equal(before, await RowsAsync(target, "expenses"));

        // Banco vazio com volume de destino já ocupado também é destino existente.
        await ResetAsync(target);
        var error2 = await Assert.ThrowsAsync<BackupException>(() =>
            SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(artifact, protection), Options()));
        Assert.Equal("target-not-empty", error2.Code);
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT count(*) FROM garagemotor.garages"));
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task MissingTamperedForeignStaleUncoveredOrAdvancedAuthorityBlocksTheRestore()
    {
        var seed = await SeedAsync();
        var early = (await DeletionStateArtifact.CaptureAsync(source, protection)).State;
        var (_, directory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "autoridade", TimeSpan.FromDays(30));
        var (artifact, state) = await DeletionStateArtifact.CaptureAsync(source, protection);

        Assert.Equal("authority-missing", Assert.Throws<BackupException>(() => DeletionStateArtifact.Open(string.Empty, protection)).Code);
        var tampered = artifact[..^4] + (artifact[^4] == 'A' ? 'B' : 'A') + artifact[^3..];
        Assert.Equal("authority-unauthenticated", Assert.Throws<BackupException>(() => DeletionStateArtifact.Open(tampered, protection)).Code);
        var otherKeys = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(workspace.Path, "other-keys")));
        Assert.Equal("authority-unauthenticated", Assert.Throws<BackupException>(() => DeletionStateArtifact.Open(artifact, otherKeys)).Code);

        await AssertBlockedAsync("authority-provenance", directory, state with { SourceInstanceId = Guid.NewGuid() });
        await AssertBlockedAsync("authority-coverage", directory, early);
        await AssertBlockedAsync("authority-coverage", directory, state with { InstanceCreatedUtc = state.ReadUtc.AddMinutes(1) });
        await AssertBlockedAsync("authority-stale", directory, state, new RestoreOptions(state.ReadUtc.AddHours(1), RestoreOptions.DefaultMaximumAuthorityAge));
        await AssertBlockedAsync("authority-incomplete", directory, state with { Sequence = state.Sequence + 1 });

        // A origem ainda disponível avançou a sequência depois da captura: exige nova captura e reaplicação.
        await RequestAndPurgeAsync(seed.Owner, seed.GarageB);
        var current = await ScalarAsync<long>(source, "SELECT max(sequence) FROM garagemotor_ops.deletion_authority");
        await AssertBlockedAsync("authority-advanced", directory, state, Options() with { CurrentSourceSequence = current });

        var (fresh, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        var summary = await SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, DeletionStateArtifact.Open(fresh, protection), Options() with { CurrentSourceSequence = current });
        Assert.Equal(1, summary.GaragesRemoved);
    }

    [Fact]
    [Trait("Category", "Restore")]
    public async Task PrunerReprocessesMultiGarageCopiesKeepingOtherGaragesAndRemovesExpiredCopies()
    {
        var seed = await SeedAsync();
        var (shared, sharedDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "multi", TimeSpan.FromDays(60));
        var (expiring, expiringDirectory) = await SnapshotWriter.CreateAsync(source, sourceFiles, Backups, "vencida", TimeSpan.FromDays(1));
        await ExecuteAsync(source, $"UPDATE garagemotor_ops.backup_catalog SET expires_utc = created_utc + interval '1 millisecond' WHERE backup_id = '{expiring.BackupId}'");

        await RequestAndPurgeAsync(seed.Owner, seed.GarageA);
        var deadline = await ScalarAsync<DateTime>(source, $"SELECT deadline_utc FROM garagemotor_ops.deletion_authority WHERE garage_id = '{seed.GarageA}'");
        Assert.Equal(deadline, await ScalarAsync<DateTime>(source, $"SELECT effective_deadline_utc FROM garagemotor_ops.backup_catalog WHERE backup_id = '{shared.BackupId}'"));

        var summary = await BackupPruner.RunAsync(source, Backups, DateTime.UtcNow.AddSeconds(2));
        Assert.Equal(new PruneSummary(1, 1, 0, 0), summary);
        Assert.False(Directory.Exists(sharedDirectory));
        Assert.False(Directory.Exists(expiringDirectory));
        Assert.Equal("deleted", await ScalarAsync<string>(source, $"SELECT state FROM garagemotor_ops.backup_catalog WHERE backup_id = '{shared.BackupId}'"));
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor_ops.backup_removals WHERE backup_id = '{shared.BackupId}' AND garage_id = '{seed.GarageA}' AND reason = 'garage-deletion' AND replacement_id IS NOT NULL"));
        Assert.Equal(1L, await ScalarAsync<long>(source, $"SELECT count(*) FROM garagemotor_ops.backup_removals WHERE backup_id = '{expiring.BackupId}' AND reason = 'expired'"));

        var derivedLocation = await ScalarAsync<string>(source, $"SELECT location_key FROM garagemotor_ops.backup_catalog WHERE derived_from = '{shared.BackupId}' AND state = 'ready'");
        var derivedDirectory = Path.Combine(Backups, derivedLocation!);
        var (derived, _) = await BackupFormat.VerifyAsync(derivedDirectory, CancellationToken.None);
        Assert.Equal(shared.CreatedUtc, derived.CreatedUtc);
        Assert.Equal([seed.GarageB], derived.GarageIds);
        Assert.Equal(shared.BackupId, derived.DerivedFrom);
        Assert.True(await ScalarAsync<DateTime>(source, $"SELECT effective_deadline_utc FROM garagemotor_ops.backup_catalog WHERE location_key = '{derivedLocation}'") > deadline);

        // A garagem preservada é restaurada da derivada com todos os registros e arquivos.
        var (artifact, _) = await DeletionStateArtifact.CaptureAsync(source, protection);
        var restored = await SnapshotRestorer.RestoreAsync(target, TargetFiles, derivedDirectory, DeletionStateArtifact.Open(artifact, protection), Options());
        Assert.Equal((0, 1), (restored.GaragesRemoved, restored.Files));
        foreach (var table in derived.Tables)
        {
            Assert.Equal(await RowsAsync(source, table.Name), await RowsAsync(target, table.Name));
        }

        Assert.Equal(0L, await ScalarAsync<long>(source, "SELECT count(*) FROM garagemotor_ops.backup_catalog WHERE state <> 'deleted' AND effective_deadline_utc <= clock_timestamp()"));
    }

    private static RestoreOptions Options() => new(DateTime.UtcNow, RestoreOptions.DefaultMaximumAuthorityAge);

    private async Task AssertBlockedAsync(string code, string directory, OperationalState authority, RestoreOptions? options = null)
    {
        var error = await Assert.ThrowsAsync<BackupException>(() => SnapshotRestorer.RestoreAsync(target, TargetFiles, directory, authority, options ?? Options()));
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT count(*) FROM garagemotor.users"));
        Assert.False(Directory.Exists(Path.Combine(TargetFiles, "objects")) && Directory.EnumerateFiles(Path.Combine(TargetFiles, "objects"), "*", SearchOption.AllDirectories).Any());
    }

    private sealed record Seed(Guid Owner, Guid Member, Guid GarageA, Guid GarageB);

    /// <summary>Fixture completa pelas stores do produto (role runtime), com comprovante real no volume de origem.</summary>
    private async Task<Seed> SeedAsync()
    {
        var identity = new IdentityStore(runtime);
        var operations = new OperationStore(runtime);
        var audit = new AuditStore();
        var garages = new GarageStore(runtime, operations);
        var vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        var expenses = new ExpenseStore(garages, operations, audit);
        var fuel = new FuelStore(garages, operations, audit);
        var charging = new ElectricChargeStore(garages, operations, audit);
        var maintenance = new MaintenanceStore(garages, operations, audit);
        var documents = new DocumentStore(garages, operations, audit, sourceFiles);

        var ownerEmail = $"restore-owner-{Guid.NewGuid():N}@example.test";
        var memberEmail = $"restore-member-{Guid.NewGuid():N}@example.test";
        var owner = await identity.RegisterAccountAsync(ownerEmail, "Dona Restauração", Password);
        var member = await identity.RegisterAccountAsync(memberEmail, "Membro Restauração", Password);
        await identity.CreateSessionAsync(owner);
        await identity.RenewOfflineRecoveryCodesAsync(owner, Password);

        var ids = new List<Guid>();
        foreach (var name in new[] { "Família A", "Família B" })
        {
            var garage = Id((await garages.CreateGarageAsync(owner, Guid.NewGuid(), name, null)).Value);
            ids.Add(garage);
            var car = Id((await vehicles.CreateVehicleAsync(owner, garage, Guid.NewGuid(), new VehicleInput($"Carro {name}", "car", "Marca", "Modelo", 2020, "flex", "ABC1D23", null, null, "active"))).Value);
            var electric = Id((await vehicles.CreateVehicleAsync(owner, garage, Guid.NewGuid(), new VehicleInput($"Elétrico {name}", "car", "Marca", "Volt", 2024, "electric", null, null, null, "active"))).Value);
            var expense = Id((await expenses.CreateExpenseAsync(owner, garage, Guid.NewGuid(), new ExpenseInput(car, new DateOnly(2026, 3, 15), "other", "Estacionamento \"central\", com vírgula", 1_500))).Value);
            Assert.True((await fuel.CreateFuelRecordAsync(owner, garage, Guid.NewGuid(), new FuelInput(car, new DateOnly(2026, 3, 16), 10_000, 40_000, 25_000, "gasoline", true, "Posto Centro", null))).IsOk);
            Assert.True((await charging.CreateTariffAsync(owner, garage, Guid.NewGuid(), new ElectricityTariffInput(new DateOnly(2026, 1, 1), 89))).IsOk);
            Assert.True((await charging.CreateChargeAsync(owner, garage, Guid.NewGuid(), new ElectricChargeInput(electric, new DateOnly(2026, 3, 17), 40_000, 5_000, true, "home", null, null))).IsOk);
            Assert.True((await maintenance.CreateMaintenanceAsync(owner, garage, Guid.NewGuid(), new MaintenanceInput(car, "preventive", "Troca de óleo", new DateOnly(2026, 3, 20), 10_200, 30_000, null))).IsOk);
            Assert.True((await maintenance.CreatePlanAsync(owner, garage, Guid.NewGuid(), new ScheduleInput(car, "Revisão anual", null, new DateOnly(2027, 3, 20), null, 12, null, "active"))).IsOk);
            Assert.True((await maintenance.CreateCommitmentAsync(owner, garage, Guid.NewGuid(), new ScheduleInput(car, "Licenciamento", "licensing", new DateOnly(2026, 10, 1), null, 12, null, "active"))).IsOk);
            var staged = await sourceFiles.StageAsync(new MemoryStream(SyntheticFiles.Pdf(name)), "recibo.pdf", "application/pdf");
            Assert.True((await documents.CreateAsync(owner, garage, Guid.NewGuid(), new AttachmentParent("expense", expense), staged)).IsOk);
        }

        var invite = await garages.CreateInviteAsync(owner, ids[0], Guid.NewGuid(), memberEmail, GarageRole.Editor);
        var inviteId = invite.Value!.Operation.Response.ResourceId!.Value;
        var code = await garages.IssueInviteCodeAsync(owner, ids[0], inviteId);
        Assert.True((await garages.AcceptInviteAsync(member, inviteId, code.Value!.Code)).IsOk);
        return new Seed(owner, member, ids[0], ids[1]);
    }

    private async Task RequestOnlyAsync(Guid owner, Guid garage)
    {
        var garages = new GarageStore(runtime, new OperationStore(runtime));
        var current = await garages.GetGarageAsync(owner, garage);
        Assert.True((await garages.RequestDeletionAsync(owner, garage, current.Value.Garage.Version)).IsOk);
    }

    private async Task RequestAndPurgeAsync(Guid owner, Guid garage)
    {
        var garages = new GarageStore(runtime, new OperationStore(runtime));
        var current = await garages.GetGarageAsync(owner, garage);
        Assert.True((await garages.RequestDeletionAsync(owner, garage, current.Value.Garage.Version)).IsOk);
        Assert.Equal(1, await new DeletionAuthorityStore(source, sourceFiles).ProcessRequestedAsync());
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

    private static async Task<string[]> GarageTablesAsync(NpgsqlDataSource dataSource)
    {
        var tables = new List<string>();
        await using var command = dataSource.CreateCommand(
            """
            SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'garage_id'
            WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            """);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return [.. tables];
    }

    /// <summary>Todas as linhas da tabela como JSON ordenado, para comparar origem e destino valor a valor.</summary>
    private static Task<string?> RowsAsync(NpgsqlDataSource dataSource, string table) =>
        ScalarAsync<string>(dataSource, $"SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text), '[]'::jsonb)::text FROM garagemotor.\"{table}\" t");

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

    private static IEnumerable<string> ConnectionSecrets() =>
        ConnectionVariables
            .Select(name => new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(name)).Password)
            .Where(password => !string.IsNullOrEmpty(password))
            .Select(password => password!);

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{name} is required by the isolated restore profile.");
}
