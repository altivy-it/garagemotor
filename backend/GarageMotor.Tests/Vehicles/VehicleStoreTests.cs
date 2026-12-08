using System.Text.Json.Nodes;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using GarageMotor.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Vehicles;

public sealed class VehicleValidationTests
{
    private static readonly VehicleInput Valid = new("Carro", "car", "Fiat", "Argo", 2020, "flex", null, null, null, "active");

    [Fact]
    [Trait("Category", "Unit")]
    public void ValidInputIsTrimmedAndBlankOptionalsBecomeNull()
    {
        var normalized = VehicleStore.Normalize(
            Valid with { Label = "  Carro  ", Plate = "  ", Renavam = " 12345678901 ", Chassis = "" },
            2026);
        Assert.Equal(Valid with { Renavam = "12345678901" }, normalized);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(1900, true)]
    [InlineData(2027, true)]
    [InlineData(1899, false)]
    [InlineData(2028, false)]
    public void YearIsBetween1900AndNextYear(int year, bool valid)
    {
        Assert.Equal(valid, VehicleStore.Normalize(Valid with { Year = year }, currentYear: 2026) is not null);
    }

    public static TheoryData<VehicleInput> InvalidInputs => new()
    {
        Valid with { Label = null },
        Valid with { Label = "   " },
        Valid with { Label = new string('x', 101) },
        Valid with { Brand = new string('x', 101) },
        Valid with { Model = "" },
        Valid with { Kind = "truck" },
        Valid with { Kind = "Car" },
        Valid with { Fuel = "hydrogen" },
        Valid with { State = "deleted" },
        Valid with { Year = null },
        Valid with { Plate = "ABCDEFGHIJK" },
        Valid with { Renavam = "123" },
        Valid with { Renavam = "1234567890a" },
        Valid with { Renavam = "123456789012" },
        Valid with { Chassis = new string('9', 18) },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidInputIsRejected(VehicleInput input)
    {
        Assert.Null(VehicleStore.Normalize(input, 2026));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SerializedVehicleIsClosedAndKeepsNullOptionals()
    {
        var vehicle = new VehicleRecord(Guid.NewGuid(), Guid.NewGuid(), "Moto", "motorcycle", "Honda", "CG", 2021, "gasoline", null, null, null, "active", 3);
        var json = JsonNode.Parse(VehicleStore.Serialize(vehicle))!.AsObject();
        Assert.Equal(["attributes", "id", "kind", "version"], json.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.Equal("vehicle", (string?)json["kind"]);
        var attributes = json["attributes"]!.AsObject();
        Assert.Equal(
            ["brand", "chassis", "fuel", "kind", "label", "model", "plate", "renavam", "state", "year"],
            attributes.Select(property => property.Key).Order(StringComparer.Ordinal));
        Assert.True(attributes.ContainsKey("plate") && attributes["plate"] is null);
        Assert.DoesNotContain("garage", json.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>T024 contra PostgreSQL real com a role runtime: recibo transacional, papéis, versão e arquivo.</summary>
[Collection(TestCollectionNames.Integration)]
public sealed class VehicleStoreTests : IAsyncDisposable
{
    private const string Password = "GarageMotor-Test-Only-Password-2026!";
    private readonly Database database;
    private readonly IdentityStore identity;
    private readonly GarageStore garages;
    private readonly VehicleStore vehicles;

    public VehicleStoreTests()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor")
            ?? throw new InvalidOperationException("ConnectionStrings__GarageMotor is required.");
        database = new Database(connectionString);
        identity = new IdentityStore(database);
        var operations = new OperationStore(database);
        garages = new GarageStore(database, operations);
        vehicles = new VehicleStore(garages, operations, TimeProvider.System);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateVehicleReplaysTheOriginalVersionAndNeverDuplicatesUnderConcurrency()
    {
        var (owner, garageId, editor, _) = await CreateFamilyAsync("vehicle-replay");
        var key = Guid.NewGuid();
        var input = Input("Carro repetido");

        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => vehicles.CreateVehicleAsync(editor, garageId, key, input)));
        Assert.All(attempts, attempt => Assert.Equal(StoreStatus.Ok, attempt.Status));
        Assert.Single(attempts, attempt => !attempt.Value!.IsReplay);
        var vehicleId = Assert.Single(attempts.Select(attempt => attempt.Value!.Response.ResourceId).Distinct())!.Value;
        Assert.Equal(1L, await CountVehiclesAsync(garageId));

        var updated = await vehicles.UpdateVehicleAsync(editor, garageId, vehicleId, 1, Input("Carro corrigido"));
        Assert.Equal(2L, updated.Value!.Version);
        var replay = await vehicles.CreateVehicleAsync(editor, garageId, key, input with { Label = "  Carro repetido " });
        Assert.True(replay.Value!.IsReplay);
        Assert.Equal((vehicleId, 1L), (replay.Value.Response.ResourceId!.Value, replay.Value.Response.Version!.Value));
        Assert.Equal("Carro repetido", (string?)JsonNode.Parse(replay.Value.Response.JsonPayload!)!["attributes"]!["label"]);

        Assert.Equal(StoreStatus.Conflict, (await vehicles.CreateVehicleAsync(editor, garageId, key, Input("Outro"))).Status);
        Assert.Equal(StoreStatus.Ok, (await vehicles.CreateVehicleAsync(owner, garageId, key, input)).Status);
        Assert.Equal(2L, await CountVehiclesAsync(garageId));
        Assert.Equal($"garage:{garageId:D}:createVehicle", await ScalarAsync<string>(
            "SELECT scope_kind || ':' || scope_id::text || ':' || operation_name FROM garagemotor.operation_receipts WHERE actor_id = @a AND operation_key = @k",
            ("a", editor), ("k", key)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReaderOnlyReadsAndRevokedMembersLoseTheReplay()
    {
        var (owner, garageId, editor, reader) = await CreateFamilyAsync("vehicle-roles");
        var key = Guid.NewGuid();
        var created = await vehicles.CreateVehicleAsync(editor, garageId, key, Input("Carro do editor"));
        var vehicleId = created.Value!.Response.ResourceId!.Value;

        Assert.Equal(StoreStatus.Ok, (await vehicles.GetVehicleAsync(reader, garageId, vehicleId)).Status);
        Assert.Single((await vehicles.ListVehiclesAsync(reader, garageId)).Value!.Items);
        Assert.Equal(StoreStatus.Forbidden, (await vehicles.CreateVehicleAsync(reader, garageId, key, Input("Leitor"))).Status);
        Assert.Equal(StoreStatus.Forbidden, (await vehicles.UpdateVehicleAsync(reader, garageId, vehicleId, 1, Input("Leitor"))).Status);

        var editorMember = (await garages.ListMembersAsync(owner, garageId)).Value!.Items.Single(member => member.UserId == editor);
        Assert.Equal(StoreStatus.Ok, (await garages.RevokeMemberAsync(owner, garageId, editor, editorMember.Version)).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.CreateVehicleAsync(editor, garageId, key, Input("Carro do editor"))).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.GetVehicleAsync(editor, garageId, vehicleId)).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.ListVehiclesAsync(editor, garageId)).Status);
        Assert.Equal(1L, await CountVehiclesAsync(garageId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ArchivingUsesTheVersionKeepsTheVehicleAndBlocksNewRecords()
    {
        var (owner, garageId, _, _) = await CreateFamilyAsync("vehicle-archive");
        var created = await vehicles.CreateVehicleAsync(owner, garageId, Guid.NewGuid(),
            Input("Moto", kind: "motorcycle", plate: "ABC1D23", renavam: "12345678901", chassis: "9BWZZZ377VT004251"));
        var vehicleId = created.Value!.Response.ResourceId!.Value;

        Assert.Equal(StoreStatus.BadRequest, (await vehicles.UpdateVehicleAsync(owner, garageId, vehicleId, 1, Input("Moto", year: 1899))).Status);
        var archived = await vehicles.UpdateVehicleAsync(owner, garageId, vehicleId, 1,
            Input("Moto", kind: "motorcycle", plate: "ABC1D23", renavam: "12345678901", chassis: "9BWZZZ377VT004251", state: "archived"));
        Assert.Equal(("archived", 2L), (archived.Value!.State, archived.Value.Version));
        Assert.Equal(StoreStatus.Conflict, (await vehicles.UpdateVehicleAsync(owner, garageId, vehicleId, 1, Input("Sobrescrita"))).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.UpdateVehicleAsync(owner, garageId, Guid.NewGuid(), 1, Input("Fantasma"))).Status);

        var reread = (await vehicles.GetVehicleAsync(owner, garageId, vehicleId)).Value!;
        Assert.Equal(archived.Value, reread);
        Assert.Contains((await vehicles.ListVehiclesAsync(owner, garageId)).Value!.Items, vehicle => vehicle.Id == vehicleId);
        Assert.Equal(VehicleAvailability.Archived, await AvailabilityAsync(owner, garageId, vehicleId));

        var reactivated = await vehicles.UpdateVehicleAsync(owner, garageId, vehicleId, 2, Input("Moto", kind: "motorcycle"));
        Assert.Equal(("active", 3L, (string?)null), (reactivated.Value!.State, reactivated.Value.Version, reactivated.Value.Plate));
        Assert.Equal(VehicleAvailability.Active, await AvailabilityAsync(owner, garageId, vehicleId));
        Assert.Equal(VehicleAvailability.Missing, await AvailabilityAsync(owner, garageId, Guid.NewGuid()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task VehiclesOfAnotherGarageAreMissingEvenForAMemberOfBoth()
    {
        var (alice, aliceGarage, _, _) = await CreateFamilyAsync("vehicle-iso-a");
        var (bruno, brunoGarage, _, _) = await CreateFamilyAsync("vehicle-iso-b");
        var shared = (await garages.CreateGarageAsync(alice, Guid.NewGuid(), "Compartilhada", null)).Value!.Response.ResourceId!.Value;
        var brunoEmail = await ScalarAsync<string>("SELECT email_normalized FROM garagemotor.users WHERE user_id = @u", ("u", bruno));
        var invite = await garages.CreateInviteAsync(alice, shared, Guid.NewGuid(), brunoEmail, GarageRole.Editor);
        await garages.AcceptInviteAsync(bruno, invite.Value!.Operation.Response.ResourceId!.Value, invite.Value.Delivery!.Code);
        var aliceVehicle = (await vehicles.CreateVehicleAsync(alice, aliceGarage, Guid.NewGuid(), Input("Carro da Alice"))).Value!.Response.ResourceId!.Value;

        Assert.Equal(StoreStatus.NotFound, (await vehicles.GetVehicleAsync(bruno, aliceGarage, aliceVehicle)).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.GetVehicleAsync(bruno, shared, aliceVehicle)).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.GetVehicleAsync(bruno, brunoGarage, aliceVehicle)).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.UpdateVehicleAsync(bruno, shared, aliceVehicle, 1, Input("Sequestro"))).Status);
        Assert.Equal(StoreStatus.NotFound, (await vehicles.CreateVehicleAsync(bruno, aliceGarage, Guid.NewGuid(), Input("Intruso"))).Status);
        Assert.Equal(VehicleAvailability.Missing, await AvailabilityAsync(bruno, shared, aliceVehicle));
        Assert.Empty((await vehicles.ListVehiclesAsync(bruno, shared)).Value!.Items);
        Assert.Equal("Carro da Alice", (await vehicles.GetVehicleAsync(alice, aliceGarage, aliceVehicle)).Value!.Label);

        for (var index = 0; index < 3; index++)
        {
            await vehicles.CreateVehicleAsync(alice, aliceGarage, Guid.NewGuid(), Input($"Extra {index}"));
        }

        var first = (await vehicles.ListVehiclesAsync(alice, aliceGarage, limit: 2)).Value!;
        var second = (await vehicles.ListVehiclesAsync(alice, aliceGarage, limit: 2, after: first.Next)).Value!;
        Assert.Equal(4, first.Items.Concat(second.Items).Select(vehicle => vehicle.Id).Distinct().Count());
        Assert.Null(second.Next);
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private static VehicleInput Input(
        string label,
        string kind = "car",
        int year = 2020,
        string? plate = null,
        string? renavam = null,
        string? chassis = null,
        string state = "active") =>
        new(label, kind, "Marca", "Modelo", year, kind == "motorcycle" ? "gasoline" : "flex", plate, renavam, chassis, state);

    private async Task<(Guid Owner, Guid Garage, Guid Editor, Guid Reader)> CreateFamilyAsync(string prefix)
    {
        var owner = await CreateUserAsync($"{prefix}-owner");
        var editor = await CreateUserAsync($"{prefix}-editor");
        var reader = await CreateUserAsync($"{prefix}-reader");
        var garageId = (await garages.CreateGarageAsync(owner.Id, Guid.NewGuid(), $"Família {prefix}", null)).Value!.Response.ResourceId!.Value;
        foreach (var (member, role) in new[] { (editor, GarageRole.Editor), (reader, GarageRole.Reader) })
        {
            var invite = await garages.CreateInviteAsync(owner.Id, garageId, Guid.NewGuid(), member.Email, role);
            var accepted = await garages.AcceptInviteAsync(member.Id, invite.Value!.Operation.Response.ResourceId!.Value, invite.Value.Delivery!.Code);
            Assert.Equal(StoreStatus.Ok, accepted.Status);
        }

        return (owner.Id, garageId, editor.Id, reader.Id);
    }

    private async Task<(Guid Id, string Email)> CreateUserAsync(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        return (await identity.RegisterAccountAsync(email, $"Pessoa {prefix}", Password), IdentityStore.NormalizeEmail(email));
    }

    private async Task<VehicleAvailability> AvailabilityAsync(Guid actor, Guid garageId, Guid vehicleId)
    {
        var result = await garages.ExecuteAsMemberAsync(actor, garageId, async (connection, transaction, _, token) =>
            StoreResults.Ok(await VehicleStore.RequireActiveVehicleAsync(connection, transaction, garageId, vehicleId, token)));
        return result.IsOk ? result.Value : VehicleAvailability.Missing;
    }

    private static Task<long> CountVehiclesAsync(Guid garageId) =>
        ScalarAsync<long>("SELECT count(*) FROM garagemotor.vehicles WHERE garage_id = @g", ("g", garageId));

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
}
