using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Garages;

/// <summary>T023: schema 002, RLS e GarageStore contra PostgreSQL 18 real (role runtime sem BYPASSRLS).</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class GarageStoreTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore store;

    public GarageStoreTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        store = new GarageStore(database, new OperationStore(database));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateGarageIsAtomicWithOneOwnerAndReplaysOnlyForTheSameActor()
    {
        var (actor, _) = await CreateUserAsync("store-create");
        var (other, _) = await CreateUserAsync("store-create-other");
        var key = Guid.NewGuid();

        var created = await store.CreateGarageAsync(actor, key, "  Família Store  ", null);
        Assert.Equal(StoreStatus.Ok, created.Status);
        Assert.False(created.Value!.IsReplay);
        var garageId = created.Value.Response.ResourceId!.Value;
        Assert.Equal(garageId, created.Value.Response.GarageId);

        var replay = await store.CreateGarageAsync(actor, key, "Família Store", "America/Sao_Paulo");
        Assert.True(replay.Value!.IsReplay);
        // O recibo guarda o payload em jsonb: o replay é JSON equivalente, não necessariamente o mesmo texto.
        Assert.Equal(created.Value.Response with { JsonPayload = null }, replay.Value.Response with { JsonPayload = null });
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(created.Value.Response.JsonPayload!),
            System.Text.Json.Nodes.JsonNode.Parse(replay.Value.Response.JsonPayload!)));
        Assert.Equal(StoreStatus.Conflict, (await store.CreateGarageAsync(actor, key, "Outro nome", null)).Status);
        var otherGarage = await store.CreateGarageAsync(other, key, "Família Store", null);
        Assert.NotEqual(garageId, otherGarage.Value!.Response.ResourceId);

        Assert.Equal($"Família Store|America/Sao_Paulo|active|{actor:D}|1", await ScalarAsync<string>(
            "SELECT name || '|' || timezone || '|' || state || '|' || owner_user_id || '|' || version FROM garagemotor.garages WHERE garage_id = @g",
            ("g", garageId)));
        Assert.Equal("owner|active", await ScalarAsync<string>(
            "SELECT role || '|' || state FROM garagemotor.members WHERE garage_id = @g AND user_id = @u", ("g", garageId), ("u", actor)));

        foreach (var timezone in new[] { "Mars/Base", "UTC", "EST", "Etc/GMT+3", new string('a', 101) })
        {
            Assert.Equal(StoreStatus.BadRequest, (await store.CreateGarageAsync(actor, Guid.NewGuid(), "Fuso", timezone)).Status);
        }

        Assert.Equal(StoreStatus.BadRequest, (await store.CreateGarageAsync(actor, Guid.NewGuid(), new string('x', 101), null)).Status);
        Assert.Equal(StoreStatus.BadRequest, (await store.CreateGarageAsync(actor, Guid.NewGuid(), "   ", null)).Status);
        Assert.Equal(StoreStatus.Ok, (await store.CreateGarageAsync(actor, Guid.NewGuid(), "Lisboa", "Europe/Lisbon")).Status);

        var listed = await store.ListGaragesAsync(actor);
        Assert.Equal(2, listed.Items.Count);
        Assert.Contains(listed.Items, garage => garage.Id == garageId);
        var firstPage = await store.ListGaragesAsync(actor, limit: 1);
        Assert.NotNull(firstPage.Next);
        var secondPage = await store.ListGaragesAsync(actor, limit: 1, after: firstPage.Next);
        Assert.Null(secondPage.Next);
        Assert.NotEqual(firstPage.Items[0].Id, secondPage.Items[0].Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseRejectsASecondOwnerAndAnOwnerThatDoesNotMatchTheMembership()
    {
        var (owner, _) = await CreateUserAsync("store-owner-db");
        var (editor, editorEmail) = await CreateUserAsync("store-editor-db");
        var garageId = await CreateGarageAsync(owner, "Família Constraint");
        await AddMemberAsync(owner, garageId, editor, editorEmail, GarageRole.Editor);

        var secondOwner = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.members SET role = 'owner' WHERE garage_id = @g AND user_id = @u", ("g", garageId), ("u", editor)));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, secondOwner.SqlState);

        var mismatch = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.garages SET owner_user_id = @u WHERE garage_id = @g", ("g", garageId), ("u", editor)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, mismatch.SqlState);

        var revokedOwner = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.members SET state = 'revoked' WHERE garage_id = @g AND user_id = @u", ("g", garageId), ("u", owner)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, revokedOwner.SqlState);

        var tooLong = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.invites SET expires_utc = created_utc + interval '72 hours 1 second' WHERE garage_id = @g",
            ("g", garageId)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, tooLong.SqlState);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OwnershipTransferIsAtomicAndTheOwnerCannotBeRevokedOrDemoted()
    {
        var (owner, _) = await CreateUserAsync("store-transfer");
        var (heir, heirEmail) = await CreateUserAsync("store-heir");
        var (reader, readerEmail) = await CreateUserAsync("store-reader");
        var garageId = await CreateGarageAsync(owner, "Família Herança");
        await AddMemberAsync(owner, garageId, heir, heirEmail, GarageRole.Editor);
        await AddMemberAsync(owner, garageId, reader, readerEmail, GarageRole.Reader);

        Assert.Equal(StoreStatus.Unprocessable, (await store.RevokeMemberAsync(owner, garageId, owner, 1)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.ChangeMemberRoleAsync(owner, garageId, owner, 1, GarageRole.Editor)).Status);
        Assert.Equal(StoreStatus.BadRequest, (await store.ChangeMemberRoleAsync(owner, garageId, heir, 1, GarageRole.Owner)).Status);
        Assert.Equal(StoreStatus.Forbidden, (await store.TransferOwnershipAsync(heir, garageId, 1, heir)).Status);
        Assert.Equal(StoreStatus.Conflict, (await store.TransferOwnershipAsync(owner, garageId, 7, heir)).Status);
        Assert.Equal(StoreStatus.NotFound, (await store.TransferOwnershipAsync(owner, garageId, 1, Guid.NewGuid())).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.TransferOwnershipAsync(owner, garageId, 1, owner)).Status);

        var transferred = await store.TransferOwnershipAsync(owner, garageId, 1, heir);
        Assert.Equal(StoreStatus.Ok, transferred.Status);
        Assert.Equal((heir, 2L), (transferred.Value!.OwnerUserId, transferred.Value.Version));
        var members = (await store.ListMembersAsync(heir, garageId)).Value!.Items.ToDictionary(member => member.UserId);
        Assert.Equal("owner", members[heir].Role);
        Assert.Equal("editor", members[owner].Role);
        Assert.Equal("reader", members[reader].Role);
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.members WHERE garage_id = @g AND role = 'owner'", ("g", garageId)));
        Assert.Equal(StoreStatus.Forbidden, (await store.RevokeMemberAsync(owner, garageId, reader, members[reader].Version)).Status);

        var revoked = await store.RevokeMemberAsync(heir, garageId, reader, members[reader].Version);
        Assert.Equal(("revoked", members[reader].Version + 1), (revoked.Value!.State, revoked.Value.Version));
        Assert.Equal(StoreStatus.NotFound, (await store.GetGarageAsync(reader, garageId)).Status);
        Assert.Equal(StoreStatus.NotFound, (await store.ListMembersAsync(reader, garageId)).Status);
        Assert.DoesNotContain((await store.ListGaragesAsync(reader)).Items, garage => garage.Id == garageId);
        Assert.Equal(StoreStatus.Conflict, (await store.ChangeMemberRoleAsync(heir, garageId, owner, members[owner].Version - 1, GarageRole.Reader)).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InvitesAreIdempotentRotateCodesAndAcceptOnceForTheMatchingAccount()
    {
        var (owner, _) = await CreateUserAsync("store-invite");
        var (invitee, inviteeEmail) = await CreateUserAsync("store-invitee");
        var (stranger, strangerEmail) = await CreateUserAsync("store-stranger");
        var garageId = await CreateGarageAsync(owner, "Família Convite");
        var key = Guid.NewGuid();

        var created = await store.CreateInviteAsync(owner, garageId, key, inviteeEmail.ToUpperInvariant(), GarageRole.Reader);
        Assert.Equal(StoreStatus.Ok, created.Status);
        var inviteId = created.Value!.Operation.Response.ResourceId!.Value;
        var delivered = created.Value.Delivery!;
        Assert.Matches("^[A-Za-z0-9_-]{22}$", delivered.Code);
        Assert.DoesNotContain(delivered.Code, created.Value.Operation.Response.JsonPayload!, StringComparison.Ordinal);
        Assert.InRange(delivered.ExpiresUtc - DateTimeOffset.UtcNow, TimeSpan.FromHours(71.9), TimeSpan.FromHours(72).Add(TimeSpan.FromMinutes(1)));

        var replay = await store.CreateInviteAsync(owner, garageId, key, inviteeEmail, GarageRole.Reader);
        Assert.True(replay.Value!.Operation.IsReplay);
        Assert.Null(replay.Value.Delivery);
        Assert.Equal(inviteId, replay.Value.Operation.Response.ResourceId);
        Assert.Equal(StoreStatus.Conflict, (await store.CreateInviteAsync(owner, garageId, key, inviteeEmail, GarageRole.Editor)).Status);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM garagemotor.invites WHERE garage_id = @g", ("g", garageId)));
        Assert.Equal(StoreStatus.NotFound, (await store.CreateInviteAsync(stranger, garageId, Guid.NewGuid(), strangerEmail, GarageRole.Reader)).Status);

        var rotated = await store.IssueInviteCodeAsync(owner, garageId, inviteId);
        Assert.NotEqual(delivered.Code, rotated.Value!.Code);
        Assert.Equal(delivered.ExpiresUtc, rotated.Value.ExpiresUtc);
        Assert.Equal(GarageStore.HashCode(rotated.Value.Code), await ScalarAsync<byte[]>(
            "SELECT token_hash FROM garagemotor.invites WHERE invite_id = @i", ("i", inviteId)));
        Assert.Equal(StoreStatus.NotFound, (await store.IssueInviteCodeAsync(stranger, garageId, inviteId)).Status);

        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(invitee, inviteId, delivered.Code)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(stranger, inviteId, rotated.Value.Code)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(invitee, Guid.NewGuid(), rotated.Value.Code)).Status);
        var accepted = await store.AcceptInviteAsync(invitee, inviteId, rotated.Value.Code);
        Assert.Equal(("accepted", 2L), (accepted.Value!.State, accepted.Value.Version));
        Assert.Equal(GarageRole.Reader, (await store.GetGarageAsync(invitee, garageId)).Value.Role);
        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(invitee, inviteId, rotated.Value.Code)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.IssueInviteCodeAsync(owner, garageId, inviteId)).Status);
        Assert.Equal(StoreStatus.Forbidden, (await store.CreateInviteAsync(invitee, garageId, key, strangerEmail, GarageRole.Reader)).Status);

        var expiring = await store.CreateInviteAsync(owner, garageId, Guid.NewGuid(), strangerEmail, GarageRole.Editor);
        var expiringId = expiring.Value!.Operation.Response.ResourceId!.Value;
        await ExecuteAsMigrationsAsync(
            "UPDATE garagemotor.invites SET expires_utc = clock_timestamp() - interval '1 second' WHERE invite_id = @i", ("i", expiringId));
        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(stranger, expiringId, expiring.Value.Delivery!.Code)).Status);
        Assert.Equal(StoreStatus.Unprocessable, (await store.IssueInviteCodeAsync(owner, garageId, expiringId)).Status);

        var revoking = await store.CreateInviteAsync(owner, garageId, Guid.NewGuid(), strangerEmail, GarageRole.Reader);
        var revokingId = revoking.Value!.Operation.Response.ResourceId!.Value;
        Assert.Equal("revoked", (await store.RevokeInviteAsync(owner, garageId, revokingId)).Value!.State);
        Assert.Equal(StoreStatus.Unprocessable, (await store.AcceptInviteAsync(stranger, revokingId, revoking.Value.Delivery!.Code)).Status);
        Assert.Equal(StoreStatus.NotFound, (await store.GetGarageAsync(stranger, garageId)).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RuntimeRoleSeesAndWritesOnlyTheContextGarage()
    {
        var (alice, _) = await CreateUserAsync("store-rls-a");
        var (bruno, _) = await CreateUserAsync("store-rls-b");
        var aliceGarage = await CreateGarageAsync(alice, "Família RLS A");
        var brunoGarage = await CreateGarageAsync(bruno, "Família RLS B");
        await store.CreateInviteAsync(bruno, brunoGarage, Guid.NewGuid(), $"rls-{Guid.NewGuid():N}@example.test", GarageRole.Reader);
        await ExecuteAsMigrationsAsync(
            "INSERT INTO garagemotor.vehicles (vehicle_id, garage_id, label, kind, brand, model, year, fuel) " +
            "VALUES (gen_random_uuid(), @g, 'Carro B', 'car', 'Marca', 'Modelo', 2020, 'flex')",
            ("g", brunoGarage));

        await using var runtime = RealEnvironment.CreateDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        foreach (var garageContext in new[] { aliceGarage.ToString(), string.Empty })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await ExecuteAsync(connection, transaction,
                "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
                ("a", alice.ToString()), ("g", garageContext));
            foreach (var table in new[] { "garages", "members", "invites", "vehicles" })
            {
                Assert.Equal(0L, await ScalarAsync<long>(connection, transaction,
                    $"SELECT count(*) FROM garagemotor.{table} WHERE garage_id = @g", ("g", brunoGarage)));
            }

            Assert.False(await ScalarAsync<bool>(connection, transaction,
                "SELECT garagemotor.is_active_member(@g, @a)", ("g", brunoGarage), ("a", alice)));
            await transaction.RollbackAsync();
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, transaction,
                "SELECT set_config('app.actor_id', @a, true), set_config('app.garage_id', @g, true)",
                ("a", alice.ToString()), ("g", aliceGarage.ToString()));
            var crossWrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "INSERT INTO garagemotor.vehicles (vehicle_id, garage_id, label, kind, brand, model, year, fuel) " +
                "VALUES (gen_random_uuid(), @g, 'Intruso', 'car', 'Marca', 'Modelo', 2020, 'flex')",
                ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossWrite.SqlState);
            await transaction.RollbackAsync();
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                "DELETE FROM garagemotor.vehicles WHERE garage_id = @g", ("g", brunoGarage)));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, delete.SqlState);
            await transaction.RollbackAsync();
        }

        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM garagemotor.vehicles WHERE garage_id = @g", ("g", brunoGarage)));
        Assert.Equal(StoreStatus.NotFound, (await store.GetGarageAsync(alice, brunoGarage)).Status);
        Assert.DoesNotContain((await store.ListGaragesAsync(alice)).Items, garage => garage.Id == brunoGarage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GarageMigrationIsIdempotent()
    {
        var sql = await File.ReadAllTextAsync(FindMigration("002_garages_vehicles.sql"));
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var check = new NpgsqlCommand(
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = 'garagemotor' AND c.relname IN ('garages','members','invites','vehicles') AND c.relrowsecurity AND c.relforcerowsecurity",
            connection);
        Assert.Equal(4L, (long)(await check.ExecuteScalarAsync())!);
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private async Task<(Guid UserId, string Email)> CreateUserAsync(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        return (await identity.RegisterAccountAsync(email, $"Pessoa {prefix}", Password), IdentityStore.NormalizeEmail(email));
    }

    private async Task<Guid> CreateGarageAsync(Guid owner, string name) =>
        (await store.CreateGarageAsync(owner, Guid.NewGuid(), name, null)).Value!.Response.ResourceId!.Value;

    private async Task AddMemberAsync(Guid owner, Guid garageId, Guid member, string email, GarageRole role)
    {
        var invite = await store.CreateInviteAsync(owner, garageId, Guid.NewGuid(), email, role);
        var accepted = await store.AcceptInviteAsync(member, invite.Value!.Operation.Response.ResourceId!.Value, invite.Value.Delivery!.Code);
        Assert.Equal(StoreStatus.Ok, accepted.Status);
    }

    private static string FindMigration(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "GarageMotor.Api", "Migrations", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("Migration file not found from the test output directory.", name);
    }

    private static async Task ExecuteAsMigrationsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, sql, parameters);
        await transaction.CommitAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        return await ScalarAsync<T>(connection, transaction, sql, parameters);
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
