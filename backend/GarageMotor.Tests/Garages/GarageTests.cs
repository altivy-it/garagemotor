using System.Net;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;

namespace GarageMotor.Tests.Garages;

/// <summary>
/// US1 (FR-002–FR-005, FR-013, SC-003, SC-004) pela borda HTTPS real com PostgreSQL real.
/// Escritos antes de T023–T025: devem falhar enquanto garagens, membros, convites e veículos não existirem.
/// O código de convite é obtido pela API (`issueInviteCode`), conforme a decisão de entrega de 2026-12-08.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class GarageTests
{
    private static readonly string[] GarageAttributes = ["name", "ownerUserId", "state", "timezone"];
    private static readonly string[] MemberAttributes = ["displayName", "role", "state", "userId"];
    private static readonly string[] InviteAttributes = ["email", "expiresUtc", "role", "state"];
    private static readonly string[] VehicleAttributes =
        ["brand", "chassis", "fuel", "kind", "label", "model", "plate", "renavam", "state", "year"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateGarageReplaysByActorBeforeGarageExistsAndRejectsChangedContent()
    {
        using var owner = await ApiActor.CreateAsync("garage-replay");
        var key = Guid.NewGuid();
        var input = new { name = "Família Replay", timezone = "America/Sao_Paulo" };

        var first = await owner.PostAsync("api/v1/garages", input, key);
        AssertResource(first, HttpStatusCode.Created, "garage", GarageAttributes);
        Assert.Equal("\"1\"", first.ETag);
        Assert.Equal(owner.UserId.ToString("D"), first.Attribute("ownerUserId"));
        Assert.Equal("active", first.Attribute("state"));
        Assert.Equal("America/Sao_Paulo", first.Attribute("timezone"));

        var replay = await owner.PostAsync("api/v1/garages", input, key);
        AssertResource(replay, HttpStatusCode.Created, "garage", GarageAttributes);
        Assert.Equal((first.Id, first.Version), (replay.Id, replay.Version));

        var list = await owner.GetAsync("api/v1/garages");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Single(Items(list), item => item.GetProperty("id").GetGuid() == first.Id);
        Assert.Single(Items(list));

        var receiptScope = await GarageDatabase.ScalarAsync<string>(
            "SELECT scope_kind || ':' || scope_id::text || ':' || garage_id::text FROM garagemotor.operation_receipts " +
            "WHERE actor_id = @actor AND operation_key = @key AND operation_name = 'createGarage'",
            ("actor", owner.UserId), ("key", key));
        Assert.Equal($"actor:{owner.UserId:D}:{first.Id:D}", receiptScope);

        var changed = await owner.PostAsync("api/v1/garages", new { name = "Outro nome", timezone = "America/Sao_Paulo" }, key);
        AssertProblem(changed, HttpStatusCode.Conflict);
        AssertProblem(await owner.PostAsync("api/v1/garages", input), HttpStatusCode.BadRequest);
        AssertProblem(
            await owner.PostAsync("api/v1/garages", new { name = "Fuso inválido", timezone = "Mars/Base" }, Guid.NewGuid()),
            HttpStatusCode.BadRequest);
        AssertProblem(
            await owner.PostAsync("api/v1/garages", new { name = new string('x', 101), timezone = "America/Sao_Paulo" }, Guid.NewGuid()),
            HttpStatusCode.BadRequest);
        Assert.Single(Items(await owner.GetAsync("api/v1/garages")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InvitesExpireIn72HoursAreSingleUseAndRequireTheMatchingAccount()
    {
        using var owner = await ApiActor.CreateAsync("invite-owner");
        using var invitee = await ApiActor.CreateAsync("invite-target");
        using var stranger = await ApiActor.CreateAsync("invite-stranger");
        var garage = await CreateGarageAsync(owner, "Família Convites");

        var key = Guid.NewGuid();
        var input = new { email = invitee.Email.ToUpperInvariant(), role = "editor" };
        var before = DateTimeOffset.UtcNow;
        var invite = await owner.PostAsync($"api/v1/garages/{garage}/invites", input, key);
        AssertResource(invite, HttpStatusCode.Created, "invite", InviteAttributes);
        Assert.Equal("pending", invite.Attribute("state"));
        Assert.Equal("editor", invite.Attribute("role"));
        Assert.DoesNotContain("token", invite.Body, StringComparison.OrdinalIgnoreCase);
        var expires = DateTimeOffset.Parse(invite.Attribute("expiresUtc"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires, before.AddHours(72).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(72).AddMinutes(1));

        var replay = await owner.PostAsync($"api/v1/garages/{garage}/invites", input, key);
        AssertResource(replay, HttpStatusCode.Created, "invite", InviteAttributes);
        Assert.Equal((invite.Id, invite.Version), (replay.Id, replay.Version));
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.invites WHERE garage_id = @garage", ("garage", garage)));
        Assert.Equal(32, (await GarageDatabase.ScalarAsync<byte[]>(
            "SELECT token_hash FROM garagemotor.invites WHERE invite_id = @id", ("id", invite.Id)))!.Length);
        AssertProblem(
            await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = invitee.Email, role = "reader" }, key),
            HttpStatusCode.Conflict);
        AssertProblem(
            await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = stranger.Email, role = "owner" }, Guid.NewGuid()),
            HttpStatusCode.BadRequest);

        using var editor = await ApiActor.CreateAsync("invite-editor");
        await AddMemberAsync(owner, garage, editor, "editor");
        AssertProblem(await editor.PostAsync($"api/v1/garages/{garage}/invites/{invite.Id}/code", null), HttpStatusCode.Forbidden);
        AssertProblem(await stranger.PostAsync($"api/v1/garages/{garage}/invites/{invite.Id}/code", null), HttpStatusCode.NotFound);
        var firstCode = await IssueCodeAsync(owner, garage, invite.Id);
        var token = await IssueCodeAsync(owner, garage, invite.Id);
        Assert.NotEqual(firstCode, token);
        Assert.Equal(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)),
            await GarageDatabase.ScalarAsync<byte[]>("SELECT token_hash FROM garagemotor.invites WHERE invite_id = @id", ("id", invite.Id)));
        AssertProblem(await invitee.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token = firstCode }), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await stranger.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token }), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await stranger.GetAsync($"api/v1/garages/{garage}"), HttpStatusCode.NotFound);
        AssertProblem(
            await invitee.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token = token + "x" }),
            HttpStatusCode.UnprocessableEntity);

        var accepted = await invitee.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token });
        AssertResource(accepted, HttpStatusCode.OK, "invite", InviteAttributes);
        Assert.Equal("accepted", accepted.Attribute("state"));
        Assert.Equal(HttpStatusCode.OK, (await invitee.GetAsync($"api/v1/garages/{garage}")).Status);
        AssertProblem(await invitee.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token }), HttpStatusCode.UnprocessableEntity);
        AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/invites/{invite.Id}/code", null), HttpStatusCode.UnprocessableEntity);
        var member = Items(await owner.GetAsync($"api/v1/garages/{garage}/members"))
            .Single(item => item.GetProperty("id").GetGuid() == invitee.UserId);
        Assert.Equal("editor", member.GetProperty("attributes").GetProperty("role").GetString());

        var expiring = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = stranger.Email, role = "reader" }, Guid.NewGuid());
        var expiringToken = await IssueCodeAsync(owner, garage, expiring.Id);
        await GarageDatabase.ExpireInviteAsync(expiring.Id);
        AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/invites/{expiring.Id}/code", null), HttpStatusCode.UnprocessableEntity);
        AssertProblem(
            await stranger.PostAsync($"api/v1/invites/{expiring.Id}/accept", new { token = expiringToken }),
            HttpStatusCode.UnprocessableEntity);

        var revoked = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = stranger.Email, role = "reader" }, Guid.NewGuid());
        var revokedToken = await IssueCodeAsync(owner, garage, revoked.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"api/v1/garages/{garage}/invites/{revoked.Id}")).Status);
        AssertProblem(
            await stranger.PostAsync($"api/v1/invites/{revoked.Id}/accept", new { token = revokedToken }),
            HttpStatusCode.UnprocessableEntity);
        AssertProblem(await stranger.GetAsync($"api/v1/garages/{garage}/vehicles"), HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RolesAreCheckedOnEveryOperationInsideTheGarage()
    {
        using var owner = await ApiActor.CreateAsync("roles-owner");
        using var editor = await ApiActor.CreateAsync("roles-editor");
        using var reader = await ApiActor.CreateAsync("roles-reader");
        var garage = await CreateGarageAsync(owner, "Família Papéis");
        await AddMemberAsync(owner, garage, editor, "editor");
        await AddMemberAsync(owner, garage, reader, "reader");

        var vehicle = await editor.PostAsync($"api/v1/garages/{garage}/vehicles", VehicleInput("Carro do editor"), Guid.NewGuid());
        AssertResource(vehicle, HttpStatusCode.Created, "vehicle", VehicleAttributes);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"api/v1/garages/{garage}/vehicles/{vehicle.Id}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"api/v1/garages/{garage}/members")).Status);

        AssertProblem(await reader.PostAsync($"api/v1/garages/{garage}/vehicles", VehicleInput("Leitor"), Guid.NewGuid()), HttpStatusCode.Forbidden);
        AssertProblem(
            await reader.PutAsync($"api/v1/garages/{garage}/vehicles/{vehicle.Id}", VehicleInput("Leitor edita"), vehicle.Version),
            HttpStatusCode.Forbidden);
        var garageVersion = (await owner.GetAsync($"api/v1/garages/{garage}")).Version;
        AssertProblem(
            await editor.PutAsync($"api/v1/garages/{garage}", new { name = "Editor renomeia", timezone = "America/Sao_Paulo" }, garageVersion),
            HttpStatusCode.Forbidden);
        AssertProblem(
            await editor.PostAsync($"api/v1/garages/{garage}/invites", new { email = $"x-{Guid.NewGuid():N}@example.test", role = "reader" }, Guid.NewGuid()),
            HttpStatusCode.Forbidden);
        var readerMember = await GetMemberAsync(owner, garage, reader.UserId);
        AssertProblem(
            await editor.PutAsync($"api/v1/garages/{garage}/members/{reader.UserId}", new { role = "editor" }, readerMember.Version),
            HttpStatusCode.Forbidden);
        AssertProblem(await editor.DeleteAsync($"api/v1/garages/{garage}/members/{reader.UserId}", readerMember.Version), HttpStatusCode.Forbidden);
        AssertProblem(await editor.DeleteAsync($"api/v1/garages/{garage}", garageVersion), HttpStatusCode.Forbidden);
        Assert.Equal("reader", (await GetMemberAsync(owner, garage, reader.UserId)).Role);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MemberIdIsTheUserIdAndPathChangesOrRevokesOnlyThatMember()
    {
        using var owner = await ApiActor.CreateAsync("member-owner");
        using var first = await ApiActor.CreateAsync("member-first");
        using var second = await ApiActor.CreateAsync("member-second");
        using var otherOwner = await ApiActor.CreateAsync("member-other");
        var garage = await CreateGarageAsync(owner, "Família Membros");
        var otherGarage = await CreateGarageAsync(otherOwner, "Outra família");
        await AddMemberAsync(owner, garage, first, "reader");
        await AddMemberAsync(owner, garage, second, "reader");

        var list = await owner.GetAsync($"api/v1/garages/{garage}/members");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        foreach (var item in Items(list))
        {
            AssertResourceShape(item, "member", MemberAttributes);
            var id = item.GetProperty("id").GetGuid();
            Assert.Equal(id, item.GetProperty("attributes").GetProperty("userId").GetGuid());
            Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
                "SELECT count(*) FROM garagemotor.members WHERE garage_id = @garage AND user_id = @user",
                ("garage", garage), ("user", id)));
        }

        Assert.Equal(
            new[] { owner.UserId, first.UserId, second.UserId }.Order(),
            Items(list).Select(item => item.GetProperty("id").GetGuid()).Order());

        var secondBefore = await GetMemberAsync(owner, garage, second.UserId);
        var firstBefore = await GetMemberAsync(owner, garage, first.UserId);
        var changed = await owner.PutAsync($"api/v1/garages/{garage}/members/{first.UserId}", new { role = "editor" }, firstBefore.Version);
        AssertResource(changed, HttpStatusCode.OK, "member", MemberAttributes);
        Assert.Equal(first.UserId, changed.Id);
        Assert.Equal("editor", changed.Attribute("role"));
        Assert.Equal(firstBefore.Version + 1, changed.Version);
        Assert.Equal(secondBefore, await GetMemberAsync(owner, garage, second.UserId));
        Assert.Equal("editor", await GarageDatabase.ScalarAsync<string>(
            "SELECT role::text FROM garagemotor.members WHERE garage_id = @garage AND user_id = @user",
            ("garage", garage), ("user", first.UserId)));

        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/members/{first.UserId}", new { role = "reader" }, firstBefore.Version),
            HttpStatusCode.Conflict);
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/members/{first.UserId}", new { role = "reader" }, null),
            HttpStatusCode.BadRequest);
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/members/{otherOwner.UserId}", new { role = "reader" }, 1),
            HttpStatusCode.NotFound);
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{otherGarage}/members/{otherOwner.UserId}", new { role = "reader" }, 1),
            HttpStatusCode.NotFound);
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/members/{first.UserId}", new { role = "owner" }, changed.Version),
            HttpStatusCode.BadRequest);

        Assert.Equal(
            HttpStatusCode.NoContent,
            (await owner.DeleteAsync($"api/v1/garages/{garage}/members/{second.UserId}", secondBefore.Version)).Status);
        AssertProblem(await second.GetAsync($"api/v1/garages/{garage}"), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync($"api/v1/garages/{garage}")).Status);
        Assert.Equal("revoked", await GarageDatabase.ScalarAsync<string>(
            "SELECT state::text FROM garagemotor.members WHERE garage_id = @garage AND user_id = @user",
            ("garage", garage), ("user", second.UserId)));
        Assert.Equal("active", await GarageDatabase.ScalarAsync<string>(
            "SELECT state::text FROM garagemotor.members WHERE garage_id = @garage AND user_id = @user",
            ("garage", garage), ("user", first.UserId)));
        Assert.Equal(HttpStatusCode.OK, (await otherOwner.GetAsync($"api/v1/garages/{otherGarage}")).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OwnershipTransferIsAtomicAndTheLastOwnerCannotLeave()
    {
        using var owner = await ApiActor.CreateAsync("transfer-owner");
        using var heir = await ApiActor.CreateAsync("transfer-heir");
        using var outsider = await ApiActor.CreateAsync("transfer-outsider");
        var garage = await CreateGarageAsync(owner, "Família Transferência");
        await AddMemberAsync(owner, garage, heir, "editor");

        var ownerMember = await GetMemberAsync(owner, garage, owner.UserId);
        AssertProblem(
            await owner.DeleteAsync($"api/v1/garages/{garage}/members/{owner.UserId}", ownerMember.Version),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal("owner", (await GetMemberAsync(owner, garage, owner.UserId)).Role);

        var version = (await owner.GetAsync($"api/v1/garages/{garage}")).Version;
        AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = heir.UserId }), HttpStatusCode.BadRequest);
        AssertProblem(
            await owner.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = outsider.UserId }, ifMatch: version),
            HttpStatusCode.NotFound);
        AssertProblem(
            await heir.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = heir.UserId }, ifMatch: version),
            HttpStatusCode.Forbidden);

        var transferred = await owner.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = heir.UserId }, ifMatch: version);
        AssertResource(transferred, HttpStatusCode.OK, "garage", GarageAttributes);
        Assert.Equal(heir.UserId.ToString("D"), transferred.Attribute("ownerUserId"));
        Assert.Equal(version + 1, transferred.Version);
        AssertProblem(
            await owner.PostAsync($"api/v1/garages/{garage}/ownership", new { memberId = owner.UserId }, ifMatch: version),
            HttpStatusCode.Forbidden);

        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.members WHERE garage_id = @garage AND role::text = 'owner' AND state::text = 'active'",
            ("garage", garage)));
        Assert.Equal("owner", (await GetMemberAsync(heir, garage, heir.UserId)).Role);
        Assert.NotEqual("owner", (await GetMemberAsync(heir, garage, owner.UserId)).Role);
        AssertProblem(
            await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = outsider.Email, role = "reader" }, Guid.NewGuid()),
            HttpStatusCode.Forbidden);
        Assert.Equal(
            HttpStatusCode.Created,
            (await heir.PostAsync($"api/v1/garages/{garage}/invites", new { email = outsider.Email, role = "reader" }, Guid.NewGuid())).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ResourcesOfAnotherGarageAreNotFoundEvenForAMemberOfBoth()
    {
        using var alice = await ApiActor.CreateAsync("isolation-alice");
        using var bruno = await ApiActor.CreateAsync("isolation-bruno");
        var aliceGarage = await CreateGarageAsync(alice, "Família Alice");
        var brunoGarage = await CreateGarageAsync(bruno, "Família Bruno");
        var sharedGarage = await CreateGarageAsync(alice, "Família compartilhada");
        await AddMemberAsync(alice, sharedGarage, bruno, "reader");
        var aliceVehicle = await alice.PostAsync($"api/v1/garages/{aliceGarage}/vehicles", VehicleInput("Carro da Alice"), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, aliceVehicle.Status);

        var probes = new[]
        {
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}"),
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/vehicles"),
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/vehicles/{aliceVehicle.Id}"),
            await bruno.GetAsync($"api/v1/garages/{aliceGarage}/members"),
            await bruno.GetAsync($"api/v1/garages/{brunoGarage}/vehicles/{aliceVehicle.Id}"),
            await bruno.GetAsync($"api/v1/garages/{sharedGarage}/vehicles/{aliceVehicle.Id}"),
            await bruno.PutAsync($"api/v1/garages/{brunoGarage}/vehicles/{aliceVehicle.Id}", VehicleInput("Sequestro"), aliceVehicle.Version),
            await bruno.PostAsync($"api/v1/garages/{aliceGarage}/vehicles", VehicleInput("Intruso"), Guid.NewGuid()),
            await bruno.PostAsync($"api/v1/garages/{aliceGarage}/invites", new { email = bruno.Email, role = "editor" }, Guid.NewGuid()),
            await bruno.GetAsync($"api/v1/garages/{Guid.NewGuid()}"),
        };
        foreach (var probe in probes)
        {
            AssertProblem(probe, HttpStatusCode.NotFound);
            Assert.DoesNotContain("Alice", probe.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(aliceVehicle.Id.ToString("D"), probe.Body, StringComparison.OrdinalIgnoreCase);
        }

        var brunoGarages = Items(await bruno.GetAsync("api/v1/garages")).Select(item => item.GetProperty("id").GetGuid()).Order();
        Assert.Equal(new[] { brunoGarage, sharedGarage }.Order(), brunoGarages);
        Assert.Empty(Items(await bruno.GetAsync($"api/v1/garages/{sharedGarage}/vehicles")));
        Assert.Equal("Carro da Alice", (await alice.GetAsync($"api/v1/garages/{aliceGarage}/vehicles/{aliceVehicle.Id}")).Attribute("label"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task VehiclesValidateInputUseVersionsAndArchiveWithoutDisappearing()
    {
        using var owner = await ApiActor.CreateAsync("vehicle-owner");
        var garage = await CreateGarageAsync(owner, "Família Veículos");

        var car = await owner.PostAsync($"api/v1/garages/{garage}/vehicles", VehicleInput("Carro"), Guid.NewGuid());
        AssertResource(car, HttpStatusCode.Created, "vehicle", VehicleAttributes);
        Assert.Equal("\"1\"", car.ETag);
        foreach (var optional in new[] { "plate", "renavam", "chassis" })
        {
            Assert.Equal(JsonValueKind.Null, car.Json.GetProperty("attributes").GetProperty(optional).ValueKind);
        }

        var motorcycle = await owner.PostAsync(
            $"api/v1/garages/{garage}/vehicles",
            VehicleInput("Moto", kind: "motorcycle", fuel: "gasoline", plate: "ABC1D23", renavam: "12345678901", chassis: "9BWZZZ377VT004251"),
            Guid.NewGuid());
        AssertResource(motorcycle, HttpStatusCode.Created, "vehicle", VehicleAttributes);
        Assert.Equal("12345678901", motorcycle.Attribute("renavam"));

        var nextYear = DateTime.UtcNow.Year + 1;
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync($"api/v1/garages/{garage}/vehicles", VehicleInput("Lançamento", year: nextYear), Guid.NewGuid())).Status);
        foreach (var invalid in new object[]
        {
            VehicleInput("Futuro", year: nextYear + 1),
            VehicleInput("Antigo", year: 1899),
            VehicleInput("Renavam", renavam: "123"),
            VehicleInput("Placa", plate: "ABCDEFGHIJK"),
            VehicleInput("Chassi", chassis: "123456789012345678"),
            VehicleInput(new string('x', 101)),
            VehicleInput("Caminhão", kind: "truck"),
            VehicleInput("Hidrogênio", fuel: "hydrogen"),
            VehicleInput(""),
        })
        {
            AssertProblem(await owner.PostAsync($"api/v1/garages/{garage}/vehicles", invalid, Guid.NewGuid()), HttpStatusCode.BadRequest);
        }

        AssertProblem(await owner.PutAsync($"api/v1/garages/{garage}/vehicles/{car.Id}", VehicleInput("Carro", state: "archived"), null), HttpStatusCode.BadRequest);
        var archived = await owner.PutAsync($"api/v1/garages/{garage}/vehicles/{car.Id}", VehicleInput("Carro", state: "archived"), car.Version);
        AssertResource(archived, HttpStatusCode.OK, "vehicle", VehicleAttributes);
        Assert.Equal("archived", archived.Attribute("state"));
        Assert.Equal(car.Version + 1, archived.Version);
        Assert.Equal($"\"{archived.Version}\"", archived.ETag);
        AssertProblem(
            await owner.PutAsync($"api/v1/garages/{garage}/vehicles/{car.Id}", VehicleInput("Sobrescrita", state: "archived"), car.Version),
            HttpStatusCode.Conflict);

        var reread = await owner.GetAsync($"api/v1/garages/{garage}/vehicles/{car.Id}");
        AssertResource(reread, HttpStatusCode.OK, "vehicle", VehicleAttributes);
        Assert.Equal(("archived", "Carro", archived.Version), (reread.Attribute("state"), reread.Attribute("label"), reread.Version));
        Assert.Contains(Items(await owner.GetAsync($"api/v1/garages/{garage}/vehicles")), item => item.GetProperty("id").GetGuid() == car.Id);
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.vehicles WHERE garage_id = @garage AND vehicle_id = @vehicle AND state::text = 'archived'",
            ("garage", garage), ("vehicle", car.Id)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepeatedVehicleAndInviteCreationDoNotDuplicateAndRevokedMembershipHidesTheReplay()
    {
        using var owner = await ApiActor.CreateAsync("replay-owner");
        using var editor = await ApiActor.CreateAsync("replay-editor");
        var garage = await CreateGarageAsync(owner, "Família Repetição");
        await AddMemberAsync(owner, garage, editor, "editor");

        var key = Guid.NewGuid();
        var input = VehicleInput("Carro repetido");
        var created = await editor.PostAsync($"api/v1/garages/{garage}/vehicles", input, key);
        AssertResource(created, HttpStatusCode.Created, "vehicle", VehicleAttributes);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => editor.PostAsync($"api/v1/garages/{garage}/vehicles", input, key)));
        foreach (var replay in concurrent)
        {
            AssertResource(replay, HttpStatusCode.Created, "vehicle", VehicleAttributes);
            Assert.Equal((created.Id, created.Version), (replay.Id, replay.Version));
        }

        Assert.Single(Items(await editor.GetAsync($"api/v1/garages/{garage}/vehicles")));
        AssertProblem(await editor.PostAsync($"api/v1/garages/{garage}/vehicles", VehicleInput("Outro conteúdo"), key), HttpStatusCode.Conflict);
        AssertProblem(
            await editor.PostAsync($"api/v1/garages/{garage}/invites", new { email = owner.Email, role = "reader" }, key),
            HttpStatusCode.Forbidden);

        var updated = await editor.PutAsync($"api/v1/garages/{garage}/vehicles/{created.Id}", VehicleInput("Carro corrigido"), created.Version);
        Assert.Equal(HttpStatusCode.OK, updated.Status);
        var afterUpdate = await editor.PostAsync($"api/v1/garages/{garage}/vehicles", input, key);
        AssertResource(afterUpdate, HttpStatusCode.Created, "vehicle", VehicleAttributes);
        Assert.Equal((created.Id, created.Version), (afterUpdate.Id, afterUpdate.Version));

        var inviteKey = Guid.NewGuid();
        var inviteInput = new { email = $"replay-invite-{Guid.NewGuid():N}@example.test", role = "reader" };
        var invites = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => owner.PostAsync($"api/v1/garages/{garage}/invites", inviteInput, inviteKey)));
        Assert.All(invites, invite => AssertResource(invite, HttpStatusCode.Created, "invite", InviteAttributes));
        Assert.Single(invites.Select(invite => invite.Id).Distinct());
        Assert.Equal(1L, await GarageDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM garagemotor.invites WHERE garage_id = @garage AND email_normalized = @email",
            ("garage", garage), ("email", inviteInput.email)));

        var editorMember = await GetMemberAsync(owner, garage, editor.UserId);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"api/v1/garages/{garage}/members/{editor.UserId}", editorMember.Version)).Status);
        var revokedReplay = await editor.PostAsync($"api/v1/garages/{garage}/vehicles", input, key);
        AssertProblem(revokedReplay, HttpStatusCode.NotFound);
        Assert.DoesNotContain(created.Id.ToString("D"), revokedReplay.Body, StringComparison.OrdinalIgnoreCase);
        AssertProblem(await editor.GetAsync($"api/v1/garages/{garage}/vehicles/{created.Id}"), HttpStatusCode.NotFound);
        Assert.Single(Items(await owner.GetAsync($"api/v1/garages/{garage}/vehicles")));
    }

    private static object VehicleInput(
        string label,
        string kind = "car",
        string fuel = "flex",
        int year = 2020,
        string? plate = null,
        string? renavam = null,
        string? chassis = null,
        string state = "active") =>
        new { label, kind, brand = "Marca", model = "Modelo", year, fuel, plate, renavam, chassis, state };

    private static async Task<Guid> CreateGarageAsync(ApiActor owner, string name)
    {
        var response = await owner.PostAsync("api/v1/garages", new { name, timezone = "America/Sao_Paulo" }, Guid.NewGuid());
        AssertResource(response, HttpStatusCode.Created, "garage", GarageAttributes);
        return response.Id;
    }

    private static async Task AddMemberAsync(ApiActor owner, Guid garage, ApiActor member, string role)
    {
        var invite = await owner.PostAsync($"api/v1/garages/{garage}/invites", new { email = member.Email, role }, Guid.NewGuid());
        AssertResource(invite, HttpStatusCode.Created, "invite", InviteAttributes);
        var token = await IssueCodeAsync(owner, garage, invite.Id);
        var accepted = await member.PostAsync($"api/v1/invites/{invite.Id}/accept", new { token });
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
    }

    private static async Task<string> IssueCodeAsync(ApiActor owner, Guid garage, Guid invite)
    {
        var response = await owner.PostAsync($"api/v1/garages/{garage}/invites/{invite}/code", null);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("application/json", response.MediaType);
        Assert.Contains("no-store", response.CacheControl ?? string.Empty, StringComparison.Ordinal);
        var body = response.Json;
        Assert.Equal(["code", "expiresUtc", "inviteId"], body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(invite, body.GetProperty("inviteId").GetGuid());
        var code = body.GetProperty("code").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{22}$", code);
        Assert.Equal(32, (await GarageDatabase.ScalarAsync<byte[]>(
            "SELECT token_hash FROM garagemotor.invites WHERE invite_id = @id", ("id", invite)))!.Length);
        return code;
    }

    private static async Task<MemberSnapshot> GetMemberAsync(ApiActor actor, Guid garage, Guid userId)
    {
        var list = await actor.GetAsync($"api/v1/garages/{garage}/members");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        var item = Items(list).Single(member => member.GetProperty("id").GetGuid() == userId);
        var attributes = item.GetProperty("attributes");
        return new MemberSnapshot(
            item.GetProperty("version").GetInt32(),
            attributes.GetProperty("role").GetString()!,
            attributes.GetProperty("state").GetString()!);
    }

    private static JsonElement[] Items(ApiResponse response)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var root = response.Json;
        Assert.Equal(["items", "nextCursor"], root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        return [.. root.GetProperty("items").EnumerateArray()];
    }

    private static void AssertResource(ApiResponse response, HttpStatusCode status, string kind, string[] attributes)
    {
        Assert.Equal(status, response.Status);
        Assert.Equal("application/json", response.MediaType);
        AssertResourceShape(response.Json, kind, attributes);
        Assert.Equal($"\"{response.Version}\"", response.ETag);
    }

    private static void AssertResourceShape(JsonElement resource, string kind, string[] attributes)
    {
        Assert.Equal(["attributes", "id", "kind", "version"], resource.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(kind, resource.GetProperty("kind").GetString());
        Assert.True(resource.GetProperty("version").GetInt32() >= 1);
        Assert.Equal(attributes, resource.GetProperty("attributes").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    private static void AssertProblem(ApiResponse response, HttpStatusCode status)
    {
        Assert.Equal(status, response.Status);
        Assert.Equal("application/problem+json", response.MediaType);
        var problem = response.Json;
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("traceId").GetString()));
    }

    private sealed record MemberSnapshot(int Version, string Role, string State);
}
