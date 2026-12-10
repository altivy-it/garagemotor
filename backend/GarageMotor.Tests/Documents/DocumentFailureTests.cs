using System.Text;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Documents;

/// <summary>Validação pura do nome, do conteúdo e da chave de armazenamento (sem banco nem disco).</summary>
public sealed class AttachmentValidationTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("recibo.pdf", "recibo.pdf")]
    [InlineData("  Nota fiscal.PDF ", "Nota fiscal.PDF")]
    [InlineData("../../../etc/passwd.pdf", "passwd.pdf")]
    [InlineData("..\\..\\Windows\\win.png", "win.png")]
    [InlineData("C:\\fotos\\a.jpg", "a.jpg")]
    [InlineData("a\u0000b\u001F.pdf", "ab.pdf")]
    [InlineData("", null)]
    [InlineData("..", null)]
    [InlineData("pasta/", null)]
    [InlineData(".pdf", ".pdf")]
    public void OriginalNameKeepsOnlyTheLastSegmentWithoutControlCharacters(string name, string? expected)
    {
        Assert.Equal(expected, AttachmentValidation.NormalizeName(name));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LongNamesAreShortenedKeepingTheExtension()
    {
        var name = AttachmentValidation.NormalizeName(new string('n', 400) + ".jpeg");
        Assert.Equal(255, name!.Length);
        Assert.EndsWith("n.jpeg", name, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("recibo.pdf", "application/pdf", "application/pdf")]
    [InlineData("foto.JPG", "image/jpeg", "image/jpeg")]
    [InlineData("foto.jpeg", "image/jpeg", "image/jpeg")]
    [InlineData("nota.png", "image/png", "image/png")]
    [InlineData("nota.png", "image/jpeg", null)]
    [InlineData("nota", "application/pdf", null)]
    [InlineData("nota.pdf", "application/octet-stream", null)]
    [InlineData("nota.svg", "image/svg+xml", null)]
    public void DeclaredTypeMustBeAllowedAndAgreeWithTheExtension(string name, string declared, string? expected)
    {
        Assert.Equal(expected, AttachmentValidation.DeclaredType(name, declared));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ContentSignatureAndEndMarkerDecideTheType()
    {
        Assert.True(AttachmentValidation.MatchesContent("application/pdf", SyntheticFiles.Pdf()));
        Assert.True(AttachmentValidation.MatchesContent("image/png", SyntheticFiles.Png()));
        Assert.True(AttachmentValidation.MatchesContent("image/jpeg", SyntheticFiles.Jpeg()));
        Assert.False(AttachmentValidation.MatchesContent("application/pdf", SyntheticFiles.Png()));
        Assert.False(AttachmentValidation.MatchesContent("image/png", SyntheticFiles.Jpeg()));
        Assert.False(AttachmentValidation.MatchesContent("image/jpeg", SyntheticFiles.Pdf()));
        Assert.False(AttachmentValidation.MatchesContent("application/pdf", SyntheticFiles.Pdf().AsSpan(..^7)));
        Assert.False(AttachmentValidation.MatchesContent("image/png", SyntheticFiles.Png().AsSpan(..^12)));
        Assert.False(AttachmentValidation.MatchesContent("image/jpeg", SyntheticFiles.Jpeg().AsSpan(..^2)));
        Assert.False(AttachmentValidation.MatchesContent("application/pdf", "<html>%PDF-</html>"u8.ToArray()));
        Assert.False(AttachmentValidation.MatchesContent("application/pdf", []));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StorageKeysAreOpaqueServerValuesAndPathsStayUnderTheRoot()
    {
        using var directory = RealEnvironment.CreateTemporaryDirectory();
        var files = new PrivateFileStore(directory.Path);
        var key = PrivateFileStore.NewStorageKey();
        Assert.Matches("^[a-f0-9]{32}$", key);
        Assert.NotEqual(key, PrivateFileStore.NewStorageKey());
        var garage = Guid.NewGuid();
        var path = files.ObjectPath(garage, key);
        Assert.StartsWith(Path.GetFullPath(directory.Path) + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
        Assert.DoesNotContain("..", path, StringComparison.Ordinal);
        foreach (var invalid in new[] { "../../etc/passwd", "ABCDEF0123456789ABCDEF0123456789", "a/b", string.Empty, new string('a', 31) })
        {
            Assert.Throws<ArgumentException>(() => files.ObjectPath(garage, invalid));
        }
    }
}

/// <summary>
/// T052 contra PostgreSQL real e filesystem real (diretório temporário próprio): falha entre disco e banco, limite sob
/// bloqueio do pai, reconciliação e coleta sem perda de arquivo referenciado.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class DocumentFailureTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;
    private readonly ExpenseStore expenses;
    private readonly OperationStore operations;
    private readonly TemporaryDirectory directory = RealEnvironment.CreateTemporaryDirectory();

    public DocumentFailureTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
        expenses = new ExpenseStore(garages, operations, new AuditStore());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailureBetweenDiskAndDatabaseLeavesNoPartialAttachmentAndTheRetrySucceeds(bool failAfterTheFileIsInPlace, bool cleanupAlsoFails)
    {
        // (true, true) equivale a uma queda do processo depois do arquivo final e antes do commit.
        var (owner, garageId, expenseId) = await CreateExpenseAsync("documents-failure");
        var faulty = new FaultyFileStore(directory.Path, failAfterTheFileIsInPlace) { FailRemoval = cleanupAlsoFails };
        var store = Store(faulty);
        var content = SyntheticFiles.Pdf("falha");
        var key = Guid.NewGuid();

        await Assert.ThrowsAsync<IOException>(async () => await store.CreateAsync(owner, garageId, key, new AttachmentParent("expense", expenseId), await StageAsync(faulty, content)));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM garagemotor.attachments WHERE garage_id = @g", garageId));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM garagemotor.operation_receipts WHERE scope_id = @g AND operation_name = 'createAttachment'", garageId));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(directory.Path, "staging")));
        var orphans = ObjectFiles(garageId);
        Assert.Equal(cleanupAlsoFails ? 1 : 0, orphans.Length);

        // A mesma chave pode ser repetida: nenhuma resposta foi registrada para a tentativa que falhou.
        faulty.Fail = false;
        faulty.FailRemoval = false;
        var retried = await store.CreateAsync(owner, garageId, key, new AttachmentParent("expense", expenseId), await StageAsync(faulty, content));
        Assert.True(retried.IsOk);
        Assert.False(retried.Value!.IsReplay);
        var id = retried.Value.Response.ResourceId!.Value;
        var opened = await store.OpenAsync(owner, garageId, id);
        Assert.True(opened.IsOk);
        await using (var stream = opened.Value!.Content)
        {
            Assert.Equal(content, await ReadAllAsync(stream));
        }

        // A reconciliação coleta só o órfão antigo da tentativa falha; o arquivo referenciado permanece.
        Age(orphans);
        var summary = await Reconciler(faulty).RunOnceAsync([garageId]);
        Assert.Equal(cleanupAlsoFails ? 1 : 0, summary.OrphansRemoved);
        Assert.Single(ObjectFiles(garageId));
        Assert.True((await store.OpenAsync(owner, garageId, id)).IsOk);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentUploadsRespectTheLimitUnderTheParentLock()
    {
        var (owner, garageId, expenseId) = await CreateExpenseAsync("documents-race");
        var files = new PrivateFileStore(directory.Path);
        var store = Store(files);
        var staged = await Task.WhenAll(Enumerable.Range(0, 9).Select(index => StageAsync(files, SyntheticFiles.Pdf($"corrida-{index}"))));
        var attempts = await Task.WhenAll(staged.Select(file => store.CreateAsync(owner, garageId, Guid.NewGuid(), new AttachmentParent("expense", expenseId), file)));
        Assert.Equal(5, attempts.Count(attempt => attempt.IsOk));
        Assert.All(attempts.Where(attempt => !attempt.IsOk), attempt => Assert.Equal(StoreStatus.Unprocessable, attempt.Status));
        Assert.Equal(5, ObjectFiles(garageId).Length);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(directory.Path, "staging")));
        Assert.Equal(5L, await CountAsync("SELECT count(*) FROM garagemotor.attachments WHERE garage_id = @g AND state = 'ready'", garageId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReconcilerRecoversPendingCollectsDeletingAndNeverRemovesReferencedFiles()
    {
        var (owner, garageId, expenseId) = await CreateExpenseAsync("documents-reconcile");
        var files = new PrivateFileStore(directory.Path);
        var store = Store(files);
        var kept = await store.CreateAsync(owner, garageId, Guid.NewGuid(), new AttachmentParent("expense", expenseId), await StageAsync(files, SyntheticFiles.Pdf("mantido")));
        var removed = await store.CreateAsync(owner, garageId, Guid.NewGuid(), new AttachmentParent("expense", expenseId), await StageAsync(files, SyntheticFiles.Pdf("removido")));
        var keptId = kept.Value!.Response.ResourceId!.Value;
        var removedId = removed.Value!.Response.ResourceId!.Value;
        var removedKey = await KeyAsync(removedId);

        // Coleta imediata falhou (simulada): a linha está `deleting` e o arquivo ainda existe.
        var faulty = new FaultyFileStore(directory.Path, failAfterTheFileIsInPlace: false) { FailRemoval = true };
        Assert.True((await Store(faulty).DeleteAsync(owner, garageId, removedId, 1)).IsOk);
        Assert.True(File.Exists(files.ObjectPath(garageId, removedKey)));

        // Pendentes antigos: um com o arquivo íntegro no lugar fica `ready`; outro sem arquivo é descartado.
        var pendingContent = SyntheticFiles.Png("pendente");
        var pendingKey = PrivateFileStore.NewStorageKey();
        Directory.CreateDirectory(Path.GetDirectoryName(files.ObjectPath(garageId, pendingKey))!);
        await File.WriteAllBytesAsync(files.ObjectPath(garageId, pendingKey), pendingContent);
        var pendingOk = await InsertPendingAsync(garageId, expenseId, pendingKey, pendingContent, hoursAgo: 25);
        var pendingLost = await InsertPendingAsync(garageId, expenseId, PrivateFileStore.NewStorageKey(), SyntheticFiles.Png("perdido"), hoursAgo: 25);
        var pendingFresh = await InsertPendingAsync(garageId, expenseId, PrivateFileStore.NewStorageKey(), SyntheticFiles.Png("recente"), hoursAgo: 0);

        // Staging e órfãos: antigos saem, recentes ficam (podem pertencer a um envio em andamento).
        var staging = Path.Combine(directory.Path, "staging");
        Directory.CreateDirectory(staging);
        var oldStaging = Path.Combine(staging, $"{Guid.NewGuid():N}.part");
        var freshStaging = Path.Combine(staging, $"{Guid.NewGuid():N}.part");
        var oldOrphan = files.ObjectPath(garageId, PrivateFileStore.NewStorageKey());
        var freshOrphan = files.ObjectPath(garageId, PrivateFileStore.NewStorageKey());
        foreach (var path in new[] { oldStaging, freshStaging, oldOrphan, freshOrphan })
        {
            await File.WriteAllBytesAsync(path, Encoding.ASCII.GetBytes("x"));
        }

        Age([oldStaging, oldOrphan, files.ObjectPath(garageId, await KeyAsync(keptId))]);

        var reconciler = Reconciler(files);
        var first = await reconciler.RunOnceAsync([garageId]);
        Assert.Equal(new ReconcileSummary(StagingRemoved: 1, OrphansRemoved: 1, Collected: 1, PendingReady: 1, PendingDiscarded: 1, MissingReady: 0), first);
        Assert.Equal("ready", await StateAsync(pendingOk));
        Assert.Equal("deleting", await StateAsync(pendingLost));
        Assert.Equal("pending", await StateAsync(pendingFresh));
        Assert.False(File.Exists(files.ObjectPath(garageId, removedKey)));
        Assert.False(File.Exists(oldStaging) || File.Exists(oldOrphan));
        Assert.True(File.Exists(freshStaging) && File.Exists(freshOrphan));

        // Arquivos referenciados por linhas ready continuam íntegros e baixáveis, mesmo antigos.
        await using (var stream = (await store.OpenAsync(owner, garageId, keptId)).Value!.Content)
        {
            Assert.Equal(SyntheticFiles.Pdf("mantido"), await ReadAllAsync(stream));
        }

        await using (var stream = (await store.OpenAsync(owner, garageId, pendingOk)).Value!.Content)
        {
            Assert.Equal(pendingContent, await ReadAllAsync(stream));
        }

        // Repetir é idempotente; um ready sem arquivo é só reportado, nunca apagado.
        Assert.Equal(new ReconcileSummary(0, 0, 0, 0, 0, 0), await reconciler.RunOnceAsync([garageId]));
        File.Delete(files.ObjectPath(garageId, await KeyAsync(keptId)));
        Assert.Equal(1, (await reconciler.RunOnceAsync([garageId])).MissingReady);
        Assert.Equal("ready", await StateAsync(keptId));
        Assert.Equal(StoreStatus.Conflict, (await store.OpenAsync(owner, garageId, keptId)).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorruptedContentIsNeverServed()
    {
        var (owner, garageId, expenseId) = await CreateExpenseAsync("documents-integrity");
        var files = new PrivateFileStore(directory.Path);
        var store = Store(files);
        var created = await store.CreateAsync(owner, garageId, Guid.NewGuid(), new AttachmentParent("expense", expenseId), await StageAsync(files, SyntheticFiles.Pdf("integro")));
        var id = created.Value!.Response.ResourceId!.Value;
        var path = files.ObjectPath(garageId, await KeyAsync(id));
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[10] ^= 0x20;
        await File.WriteAllBytesAsync(path, bytes);
        Assert.Equal(StoreStatus.Conflict, (await store.OpenAsync(owner, garageId, id)).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseEnforcesTheShapeAndTheRuntimeCannotDelete()
    {
        var (owner, garageId, expenseId) = await CreateExpenseAsync("documents-db");
        foreach (var (columns, values) in new[]
        {
            ("parent_kind, expense_id, expense_date", "'maintenance', @e, DATE '2026-03-15'"),
            ("parent_kind, maintenance_id", "'expense', gen_random_uuid()"),
            ("parent_kind", "'vehicle'"),
        })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
                $"INSERT INTO garagemotor.attachments (attachment_id, garage_id, {columns}, original_name, media_type, size_bytes, sha256, storage_key, state) " +
                $"VALUES (gen_random_uuid(), @g, {values}, 'a.pdf', 'application/pdf', 10, repeat('a', 64), md5(random()::text), 'ready')",
                ("g", garageId), ("e", expenseId)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, violation.SqlState);
        }

        foreach (var (column, value) in new[] { ("size_bytes", "10485761"), ("size_bytes", "0"), ("media_type", "'image/svg+xml'"), ("storage_key", "'../x'"), ("sha256", "'XYZ'") })
        {
            var violation = await Assert.ThrowsAsync<PostgresException>(() => ReplaceAsync(column, value, garageId, expenseId));
            Assert.Equal(PostgresErrorCodes.CheckViolation, violation.SqlState);
        }

        var dangling = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.attachments (attachment_id, garage_id, parent_kind, expense_id, expense_date, original_name, media_type, size_bytes, sha256, storage_key, state) " +
            "VALUES (gen_random_uuid(), @g, 'expense', gen_random_uuid(), DATE '2026-03-15', 'a.pdf', 'application/pdf', 10, repeat('a', 64), md5(random()::text), 'ready')",
            ("g", garageId)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, dangling.SqlState);

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var context = new NpgsqlCommand("SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)", connection, transaction))
        {
            context.Parameters.AddWithValue("a", owner.ToString());
            context.Parameters.AddWithValue("g", garageId.ToString());
            await context.ExecuteNonQueryAsync();
        }

        await using var delete = new NpgsqlCommand("DELETE FROM garagemotor.attachments WHERE garage_id = @g", connection, transaction);
        delete.Parameters.AddWithValue("g", garageId);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationIsIdempotent()
    {
        var sql = await File.ReadAllTextAsync(FindMigration("006_documents.sql"));
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var check = new NpgsqlCommand(
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'garagemotor' AND c.relname = 'attachments' AND c.relrowsecurity AND c.relforcerowsecurity",
            connection);
        Assert.Equal(1L, (long)(await check.ExecuteScalarAsync())!);
    }

    public async ValueTask DisposeAsync()
    {
        directory.Dispose();
        await database.DisposeAsync();
    }

    private DocumentStore Store(PrivateFileStore files) => new(garages, operations, new AuditStore(), files);

    private static FileReconciler Reconciler(PrivateFileStore files) =>
        new(RealEnvironment.CreateMigrationDataSource(), files, TimeProvider.System, NullLogger<FileReconciler>.Instance);

    private static async Task<StagedFile> StageAsync(PrivateFileStore files, byte[] content)
    {
        await using var stream = new MemoryStream(content);
        return await files.StageAsync(stream, "recibo.pdf", content[0] == 0x89 ? "image/png" : "application/pdf");
    }

    private string[] ObjectFiles(Guid garageId)
    {
        var folder = Path.GetDirectoryName(new PrivateFileStore(directory.Path).ObjectPath(garageId, PrivateFileStore.NewStorageKey()))!;
        return Directory.Exists(folder) ? Directory.GetFiles(folder) : [];
    }

    private static void Age(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-25));
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private async Task<(Guid Owner, Guid Garage, Guid Expense)> CreateExpenseAsync(string prefix)
    {
        var owner = await identity.RegisterAccountAsync($"{prefix}-{Guid.NewGuid():N}@example.test", $"Pessoa {prefix}", Password);
        var garageId = (await garages.CreateGarageAsync(owner, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        var vehicle = (await vehicles.CreateVehicleAsync(owner, garageId, Guid.NewGuid(), new VehicleInput("Carro", "car", "Marca", "Modelo", 2020, "flex", null, null, null, "active"))).Value!.Response.ResourceId!.Value;
        var expense = await expenses.CreateExpenseAsync(owner, garageId, Guid.NewGuid(), new ExpenseInput(vehicle, new DateOnly(2026, 3, 15), "other", "Estacionamento", 1_500));
        return (owner, garageId, expense.Value!.Response.ResourceId!.Value);
    }

    private static async Task<Guid> InsertPendingAsync(Guid garageId, Guid expenseId, string storageKey, byte[] content, int hoursAgo)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.attachments (attachment_id, garage_id, parent_kind, expense_id, expense_date, original_name, media_type, size_bytes, sha256, storage_key, state, created_utc, changed_utc) " +
            "VALUES (@id, @g, 'expense', @e, DATE '2026-03-15', 'pendente.png', 'image/png', @size, @sha, @key, 'pending', clock_timestamp() - make_interval(hours => @hours), clock_timestamp() - make_interval(hours => @hours))",
            ("id", id), ("g", garageId), ("e", expenseId), ("size", content.Length), ("sha", DocumentTests.Sha(content)), ("key", storageKey), ("hours", hoursAgo));
        return id;
    }

    private static Task<string> KeyAsync(Guid id) => ScalarAsync<string>("SELECT storage_key FROM garagemotor.attachments WHERE attachment_id = @id", ("id", id));

    private static Task<string> StateAsync(Guid id) => ScalarAsync<string>("SELECT state FROM garagemotor.attachments WHERE attachment_id = @id", ("id", id));

    private static Task<long> CountAsync(string sql, Guid garageId) => ScalarAsync<long>(sql, ("g", garageId));

    private static Task ReplaceAsync(string column, string value, Guid garageId, Guid expenseId) =>
        ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.attachments (attachment_id, garage_id, parent_kind, expense_id, expense_date, original_name, media_type, size_bytes, sha256, storage_key, state) " +
            $"VALUES (gen_random_uuid(), @g, 'expense', @e, DATE '2026-03-15', 'a.pdf', {(column == "media_type" ? value : "'application/pdf'")}, {(column == "size_bytes" ? value : "10")}, " +
            $"{(column == "sha256" ? value : "repeat('a', 64)")}, {(column == "storage_key" ? value : "md5(random()::text)")}, 'ready')",
            ("g", garageId), ("e", expenseId));

    private static async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static string FindMigration(string name)
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "backend", "GarageMotor.Api", "Migrations", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(name);
    }

    /// <summary>Falha de disco simulada: antes de mover o arquivo para o lugar final ou depois (antes do commit).</summary>
    private sealed class FaultyFileStore(string root, bool failAfterTheFileIsInPlace) : PrivateFileStore(root)
    {
        public bool Fail { get; set; } = true;

        public bool FailRemoval { get; set; }

        public override void Promote(StagedFile staged, Guid garageId, string storageKey)
        {
            if (Fail && !failAfterTheFileIsInPlace)
            {
                throw new IOException("Falha simulada antes do arquivo final.");
            }

            base.Promote(staged, garageId, storageKey);
            if (Fail && failAfterTheFileIsInPlace)
            {
                throw new IOException("Falha simulada depois do arquivo final e antes do commit.");
            }
        }

        public override bool Remove(Guid garageId, string storageKey) => !FailRemoval && base.Remove(garageId, storageKey);
    }
}
