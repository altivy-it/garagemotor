using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using Npgsql;

namespace GarageMotor.Api.Vehicles;

public sealed record VehicleInput(
    string? Label,
    string? Kind,
    string? Brand,
    string? Model,
    int? Year,
    string? Fuel,
    string? Plate,
    string? Renavam,
    string? Chassis,
    string? State);

public sealed record VehicleRecord(
    Guid Id,
    Guid GarageId,
    string Label,
    string Kind,
    string Brand,
    string Model,
    int Year,
    string Fuel,
    string? Plate,
    string? Renavam,
    string? Chassis,
    string State,
    long Version);

public enum VehicleAvailability
{
    Missing,
    Archived,
    Active,
}

/// <summary>
/// Veículos da garagem (T024). Owner/editor criam e corrigem; reader apenas consulta. Arquivar é uma correção
/// de estado que preserva o histórico; registros novos em veículo arquivado são recusados pelas stores seguintes
/// via <see cref="RequireActiveVehicleAsync"/>.
/// </summary>
public sealed class VehicleStore(GarageStore garages, OperationStore operations, TimeProvider time)
{
    public const int MinimumYear = 1900;

    private static readonly string[] Kinds = ["car", "motorcycle"];
    private static readonly string[] Fuels = ["gasoline", "ethanol", "diesel", "flex", "electric", "other"];
    private static readonly string[] States = ["active", "archived"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>
    /// Normaliza (trim, opcionais vazios como null) e valida contra os limites do modelo de dados.
    /// O ano máximo é o ano UTC atual + 1. Retorna null quando a entrada é inválida.
    /// </summary>
    public static VehicleInput? Normalize(VehicleInput input, int currentYear)
    {
        ArgumentNullException.ThrowIfNull(input);
        var label = Required(input.Label);
        var brand = Required(input.Brand);
        var model = Required(input.Model);
        var plate = Optional(input.Plate, 10);
        var renavam = Optional(input.Renavam, 11);
        var chassis = Optional(input.Chassis, 17);
        if (label is null || brand is null || model is null ||
            input.Kind is null || !Kinds.Contains(input.Kind, StringComparer.Ordinal) ||
            input.Fuel is null || !Fuels.Contains(input.Fuel, StringComparer.Ordinal) ||
            input.State is null || !States.Contains(input.State, StringComparer.Ordinal) ||
            input.Year is not { } year || year < MinimumYear || year > currentYear + 1 ||
            plate.Invalid || chassis.Invalid || renavam.Invalid ||
            (renavam.Value is not null && !renavam.Value.All(char.IsAsciiDigit)) || renavam.Value is { Length: not 11 })
        {
            return null;
        }

        return new VehicleInput(label, input.Kind, brand, model, year, input.Fuel, plate.Value, renavam.Value, chassis.Value, input.State);
    }

    public async Task<StoreResult<OperationResult>> CreateVehicleAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        VehicleInput input,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, CurrentYear());
        if (normalized is null)
        {
            return StoreResults.Fail<OperationResult>(StoreStatus.BadRequest);
        }

        // Papel antes do recibo: reader recebe 403 e não membro 404, mesmo reutilizando uma chave.
        var access = await garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(CanWrite(role) ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)),
            cancellationToken);
        if (!access.IsOk)
        {
            return StoreResults.Fail<OperationResult>(access.Status);
        }

        OperationResult result;
        try
        {
            result = await operations.ExecuteAsync(
                actorId,
                operationKey,
                "createVehicle",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(normalized, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)))
                    {
                        throw new VehicleRejection(StoreStatus.Forbidden);
                    }

                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
                    {
                        throw new VehicleRejection(StoreStatus.Unprocessable);
                    }

                    var vehicle = ToRecord(Guid.CreateVersion7(), garageId, normalized, version: 1);
                    await using var insert = new NpgsqlCommand(
                        """
                        INSERT INTO garagemotor.vehicles
                            (vehicle_id, garage_id, label, kind, brand, model, year, fuel, plate, renavam, chassis, state)
                        VALUES
                            (@vehicle_id, @garage_id, @label, @kind, @brand, @model, @year, @fuel, @plate, @renavam, @chassis, @state)
                        """,
                        connection,
                        transaction);
                    AddVehicleParameters(insert, vehicle);
                    await insert.ExecuteNonQueryAsync(token);
                    return new OperationResponse(201, vehicle.Id, 1, GarageResources.ETag(1), Serialize(vehicle), garageId);
                },
                // Replay devolve status/id/version originais somente se o ator ainda pode escrever na garagem.
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
        }
        catch (VehicleRejection rejection)
        {
            return StoreResults.Fail<OperationResult>(rejection.Status);
        }

        return result.Response.StatusCode switch
        {
            409 => StoreResults.Fail<OperationResult>(StoreStatus.Conflict),
            404 => StoreResults.Fail<OperationResult>(StoreStatus.NotFound),
            _ => StoreResults.Ok(result),
        };
    }

    public Task<StoreResult<VehicleRecord>> GetVehicleAsync(
        Guid actorId,
        Guid garageId,
        Guid vehicleId,
        CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var vehicle = await FindVehicleAsync(connection, transaction, garageId, vehicleId, forUpdate: false, token);
            return vehicle is null ? StoreResults.Fail<VehicleRecord>(StoreStatus.NotFound) : StoreResults.Ok(vehicle);
        }, cancellationToken);

    public Task<StoreResult<Page<VehicleRecord>>> ListVehiclesAsync(
        Guid actorId,
        Guid garageId,
        int limit = GarageStore.DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {Columns}, created_utc
                FROM garagemotor.vehicles
                WHERE garage_id = @garage_id
                  AND (@after_created IS NULL OR (created_utc, vehicle_id) > (@after_created, @after_id))
                ORDER BY created_utc, vehicle_id
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            command.Parameters.Add(new NpgsqlParameter("after_created", NpgsqlTypes.NpgsqlDbType.TimestampTz)
            {
                Value = after is null ? DBNull.Value : DateTime.SpecifyKind(after.CreatedUtc, DateTimeKind.Utc),
            });
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlTypes.NpgsqlDbType.Uuid)
            {
                Value = after is null ? DBNull.Value : after.Id,
            });
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = new List<(VehicleRecord Vehicle, DateTime CreatedUtc)>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                rows.Add((ReadVehicle(reader), reader.GetDateTime(13)));
            }

            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? new PageCursor(page[^1].CreatedUtc, page[^1].Vehicle.Id) : null;
            return StoreResults.Ok(new Page<VehicleRecord>(page.Select(row => row.Vehicle).ToList(), next));
        }, cancellationToken);

    /// <summary>Substitui os campos editáveis (PUT) com If-Match; arquivar/reativar é a mudança de state.</summary>
    public async Task<StoreResult<VehicleRecord>> UpdateVehicleAsync(
        Guid actorId,
        Guid garageId,
        Guid vehicleId,
        long expectedVersion,
        VehicleInput input,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, CurrentYear());
        if (normalized is null)
        {
            return StoreResults.Fail<VehicleRecord>(StoreStatus.BadRequest);
        }

        return await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (!CanWrite(role))
            {
                return StoreResults.Fail<VehicleRecord>(StoreStatus.Forbidden);
            }

            var current = await FindVehicleAsync(connection, transaction, garageId, vehicleId, forUpdate: true, token);
            if (current is null)
            {
                return StoreResults.Fail<VehicleRecord>(StoreStatus.NotFound);
            }

            if (current.Version != expectedVersion)
            {
                return StoreResults.Fail<VehicleRecord>(StoreStatus.Conflict);
            }

            if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
            {
                return StoreResults.Fail<VehicleRecord>(StoreStatus.Unprocessable);
            }

            var updated = ToRecord(vehicleId, garageId, normalized, current.Version + 1);
            await using var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.vehicles
                SET label = @label, kind = @kind, brand = @brand, model = @model, year = @year, fuel = @fuel,
                    plate = @plate, renavam = @renavam, chassis = @chassis, state = @state,
                    version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND vehicle_id = @vehicle_id
                """,
                connection,
                transaction);
            AddVehicleParameters(command, updated);
            await command.ExecuteNonQueryAsync(token);
            return StoreResults.Ok(updated);
        }, cancellationToken);
    }

    /// <summary>
    /// Para stores de registros (despesas, abastecimentos, manutenção): veículo inexistente ou de outra garagem é
    /// Missing; arquivado recusa novos registros. Deve ser chamado dentro da transação/contexto da garagem.
    /// </summary>
    public static async Task<VehicleAvailability> RequireActiveVehicleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid vehicleId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT state FROM garagemotor.vehicles WHERE garage_id = @garage_id AND vehicle_id = @vehicle_id FOR SHARE",
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("vehicle_id", vehicleId);
        return await command.ExecuteScalarAsync(cancellationToken) switch
        {
            "active" => VehicleAvailability.Active,
            "archived" => VehicleAvailability.Archived,
            _ => VehicleAvailability.Missing,
        };
    }

    public static string Serialize(VehicleRecord vehicle) => JsonSerializer.Serialize(
        new
        {
            id = vehicle.Id,
            version = vehicle.Version,
            kind = "vehicle",
            attributes = new
            {
                label = vehicle.Label,
                kind = vehicle.Kind,
                brand = vehicle.Brand,
                model = vehicle.Model,
                year = vehicle.Year,
                fuel = vehicle.Fuel,
                plate = vehicle.Plate,
                renavam = vehicle.Renavam,
                chassis = vehicle.Chassis,
                state = vehicle.State,
            },
        },
        JsonOptions);

    private const string Columns =
        "vehicle_id, garage_id, label, kind, brand, model, year, fuel, plate, renavam, chassis, state, version";

    private int CurrentYear() => time.GetUtcNow().Year;

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    private static string? Required(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: >= 1 and <= 100 } ? trimmed : null;
    }

    private static (string? Value, bool Invalid) Optional(string? value, int maximumLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, false);
        }

        return trimmed.Length <= maximumLength ? (trimmed, false) : (null, true);
    }

    private static VehicleRecord ToRecord(Guid id, Guid garageId, VehicleInput input, long version) => new(
        id,
        garageId,
        input.Label!,
        input.Kind!,
        input.Brand!,
        input.Model!,
        input.Year!.Value,
        input.Fuel!,
        input.Plate,
        input.Renavam,
        input.Chassis,
        input.State!,
        version);

    private static void AddVehicleParameters(NpgsqlCommand command, VehicleRecord vehicle)
    {
        command.Parameters.AddWithValue("vehicle_id", vehicle.Id);
        command.Parameters.AddWithValue("garage_id", vehicle.GarageId);
        command.Parameters.AddWithValue("label", vehicle.Label);
        command.Parameters.AddWithValue("kind", vehicle.Kind);
        command.Parameters.AddWithValue("brand", vehicle.Brand);
        command.Parameters.AddWithValue("model", vehicle.Model);
        command.Parameters.AddWithValue("year", (short)vehicle.Year);
        command.Parameters.AddWithValue("fuel", vehicle.Fuel);
        command.Parameters.AddWithValue("plate", (object?)vehicle.Plate ?? DBNull.Value);
        command.Parameters.AddWithValue("renavam", (object?)vehicle.Renavam ?? DBNull.Value);
        command.Parameters.AddWithValue("chassis", (object?)vehicle.Chassis ?? DBNull.Value);
        command.Parameters.AddWithValue("state", vehicle.State);
    }

    private static async Task<VehicleRecord?> FindVehicleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid vehicleId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM garagemotor.vehicles WHERE garage_id = @garage_id AND vehicle_id = @vehicle_id" +
            (forUpdate ? " FOR UPDATE" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("vehicle_id", vehicleId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadVehicle(reader) : null;
    }

    private static async Task<bool> IsGarageActiveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT state = 'active' FROM garagemotor.garages WHERE garage_id = @garage_id",
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static VehicleRecord ReadVehicle(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt16(6),
        reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetString(11),
        reader.GetInt64(12));

    private sealed class VehicleRejection(StoreStatus status) : Exception
    {
        public StoreStatus Status { get; } = status;
    }
}
