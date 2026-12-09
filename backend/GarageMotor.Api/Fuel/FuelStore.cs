using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using Npgsql;
using NpgsqlTypes;

namespace GarageMotor.Api.Fuel;

/// <summary>Entrada pública de abastecimento (FuelInput): mililitros, centavos BRL e quilômetros inteiros.</summary>
public sealed record FuelInput(
    Guid? VehicleId,
    DateOnly? OccurredOn,
    int? OdometerKm,
    int? VolumeMl,
    long? AmountMinor,
    string? Fuel,
    bool? FullTank,
    string? Station,
    string? HistoricalReason);

/// <summary>Abastecimento com o valor e o vínculo da despesa única (o valor é lido da despesa, fonte dos totais).</summary>
public sealed record FuelRecord(
    Guid Id,
    Guid GarageId,
    Guid VehicleId,
    DateOnly OccurredOn,
    int OdometerKm,
    int VolumeMl,
    long AmountMinor,
    string Fuel,
    bool FullTank,
    string? Station,
    string? HistoricalReason,
    Guid ExpenseId,
    DateOnly ExpenseDate,
    string State,
    long Version);

/// <summary>Regra de domínio que motivou uma recusa 422, para a API poder orientar a correção.</summary>
public enum FuelRule
{
    None,
    VehicleUnavailable,
    OutOfSequence,
}

public readonly record struct FuelResult<T>(StoreStatus Status, T? Value, FuelRule Rule = FuelRule.None)
{
    public bool IsOk => Status == StoreStatus.Ok;
}

/// <summary>
/// Abastecimentos (T036). Cada registro cria, corrige e anula na mesma transação a sua despesa única
/// (`category=fuel`, `origin=fuel`, `origin_id` do abastecimento), que é a única fonte do valor nos totais.
/// Sequência por veículo: (data, odômetro) entre registros ativos; leitura fora de sequência (odômetro maior que o de
/// uma data posterior ou menor que o de uma data anterior) exige justificativa, verificada sob bloqueio do veículo.
/// Owner/editor escrevem; reader consulta. Auditoria só com nomes públicos dos campos e ator pseudonimizado.
/// </summary>
public sealed class FuelStore(GarageStore garages, OperationStore operations, AuditStore audit)
{
    public const string Origin = "fuel";
    public const string Category = "fuel";
    public const int MaximumOdometerKm = 9_999_999;
    public const int MaximumVolumeMl = 1_000_000;
    public const long MaximumAmountMinor = 999_999_999_999;
    public const int MaximumStationLength = 200;
    public const int MaximumReasonLength = 500;

    public static IReadOnlyList<string> Fuels { get; } = ["gasoline", "ethanol", "diesel", "other"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly AuditStore audit = audit ?? throw new ArgumentNullException(nameof(audit));

    /// <summary>Normaliza (trim; posto e justificativa vazios viram null) e valida os limites; null quando inválida.</summary>
    public static FuelInput? Normalize(FuelInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var station = Optional(input.Station);
        var reason = Optional(input.HistoricalReason);
        if (input.VehicleId is not { } vehicleId || vehicleId == Guid.Empty ||
            input.OccurredOn is null ||
            input.OdometerKm is not (>= 0 and <= MaximumOdometerKm) ||
            input.VolumeMl is not (>= 1 and <= MaximumVolumeMl) ||
            input.AmountMinor is not (>= 1 and <= MaximumAmountMinor) ||
            input.Fuel is null || !Fuels.Contains(input.Fuel, StringComparer.Ordinal) ||
            input.FullTank is null ||
            station is { Length: > MaximumStationLength } ||
            reason is { Length: > MaximumReasonLength })
        {
            return null;
        }

        return input with { Station = station, HistoricalReason = reason };
    }

    /// <summary>Descrição da despesa derivada: "Abastecimento" ou "Abastecimento em {posto}".</summary>
    public static string ExpenseDescription(string? station) =>
        station is null ? "Abastecimento" : $"Abastecimento em {station}";

    public async Task<FuelResult<OperationResult>> CreateFuelRecordAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        FuelInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return new(StoreStatus.BadRequest, null);
        }

        // Papel antes do recibo: reader recebe 403 e não membro 404, mesmo reutilizando uma chave.
        var access = await garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(CanWrite(role) ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)),
            cancellationToken);
        if (!access.IsOk)
        {
            return new(access.Status, null);
        }

        OperationResult result;
        try
        {
            result = await operations.ExecuteAsync(
                actorId,
                operationKey,
                "createFuelRecord",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(normalized, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)))
                    {
                        throw new FuelRejection(StoreStatus.Forbidden, FuelRule.None);
                    }

                    var vehicleId = normalized.VehicleId!.Value;
                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token) ||
                        !await IsFuelVehicleAsync(connection, transaction, garageId, vehicleId, token))
                    {
                        throw new FuelRejection(StoreStatus.Unprocessable, FuelRule.VehicleUnavailable);
                    }

                    await LockVehicleSequenceAsync(connection, transaction, [vehicleId], token);
                    if (normalized.HistoricalReason is null &&
                        await IsOutOfSequenceAsync(connection, transaction, garageId, vehicleId, normalized.OccurredOn!.Value, normalized.OdometerKm!.Value, null, token))
                    {
                        throw new FuelRejection(StoreStatus.Unprocessable, FuelRule.OutOfSequence);
                    }

                    var record = ToRecord(Guid.CreateVersion7(), garageId, normalized, Guid.CreateVersion7(), "active", version: 1);
                    await InsertExpenseAsync(connection, transaction, record, actorId, token);
                    await using (var insert = new NpgsqlCommand(
                        """
                        INSERT INTO garagemotor.fuel_records
                            (fuel_record_id, garage_id, vehicle_id, occurred_on, odometer_km, volume_ml, fuel, full_tank,
                             station, historical_reason, expense_id, expense_date, state, created_by_user_id, changed_by_user_id)
                        VALUES
                            (@fuel_record_id, @garage_id, @vehicle_id, @occurred_on, @odometer_km, @volume_ml, @fuel, @full_tank,
                             @station, @historical_reason, @expense_id, @occurred_on, @state, @actor_id, @actor_id)
                        """,
                        connection,
                        transaction))
                    {
                        AddRecordParameters(insert, record);
                        insert.Parameters.AddWithValue("actor_id", actorId);
                        await insert.ExecuteNonQueryAsync(token);
                    }

                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createFuelRecord", record.Id.ToString("D"), InputFields, traceId, token);
                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createExpense", record.ExpenseId.ToString("D"), ExpenseFields, traceId, token);
                    return new OperationResponse(201, record.Id, 1, GarageResources.ETag(1), Serialize(record), garageId);
                },
                // Replay devolve status/id/version originais somente se o ator ainda pode escrever na garagem.
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
        }
        catch (FuelRejection rejection)
        {
            return new(rejection.Status, null, rejection.Rule);
        }

        return result.Response.StatusCode switch
        {
            409 => new(StoreStatus.Conflict, null),
            404 => new(StoreStatus.NotFound, null),
            _ => new(StoreStatus.Ok, result),
        };
    }

    public async Task<FuelResult<FuelRecord>> GetFuelRecordAsync(
        Guid actorId,
        Guid garageId,
        Guid fuelRecordId,
        CancellationToken cancellationToken = default)
    {
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var record = await FindAsync(connection, transaction, garageId, fuelRecordId, forUpdate: false, token);
            return record is null ? StoreResults.Fail<FuelRecord>(StoreStatus.NotFound) : StoreResults.Ok(record);
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    /// <summary>
    /// Lista ativos e anulados (evidência histórica) do mais recente para o mais antigo: occurred_on desc, id desc.
    /// O cursor reaproveita <see cref="PageCursor"/>: CreatedUtc carrega occurred_on à meia-noite UTC.
    /// </summary>
    public async Task<FuelResult<Page<FuelRecord>>> ListFuelRecordsAsync(
        Guid actorId,
        Guid garageId,
        int limit = GarageStore.DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default)
    {
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {Columns}
                FROM garagemotor.fuel_records f
                JOIN garagemotor.expenses e
                  ON e.garage_id = f.garage_id AND e.expense_id = f.expense_id AND e.spent_on = f.expense_date
                WHERE f.garage_id = @garage_id
                  AND (@after_on IS NULL OR (f.occurred_on, f.fuel_record_id) < (@after_on, @after_id))
                ORDER BY f.occurred_on DESC, f.fuel_record_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            command.Parameters.Add(new NpgsqlParameter("after_on", NpgsqlDbType.Date)
            {
                Value = after is null ? DBNull.Value : DateOnly.FromDateTime(after.CreatedUtc),
            });
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Id });
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = new List<FuelRecord>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                rows.Add(Read(reader));
            }

            var page = rows.Take(size).ToList();
            var next = rows.Count > size
                ? new PageCursor(page[^1].OccurredOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), page[^1].Id)
                : null;
            return StoreResults.Ok(new Page<FuelRecord>(page, next));
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    /// <summary>
    /// Registros ativos para o cálculo de consumo, em ordem estável de sequência por veículo: data, odômetro, id.
    /// Executa na transação de quem consulta (o resumo), já dentro do contexto da garagem.
    /// </summary>
    public static async Task<IReadOnlyList<FuelRecord>> ListActiveForConsumptionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid? vehicleId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM garagemotor.fuel_records f
            JOIN garagemotor.expenses e
              ON e.garage_id = f.garage_id AND e.expense_id = f.expense_id AND e.spent_on = f.expense_date
            WHERE f.garage_id = @garage_id AND f.state = 'active'
              AND (@vehicle_id IS NULL OR f.vehicle_id = @vehicle_id)
            ORDER BY f.vehicle_id, f.occurred_on, f.odometer_km, f.fuel_record_id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.Add(new NpgsqlParameter("vehicle_id", NpgsqlDbType.Uuid) { Value = (object?)vehicleId ?? DBNull.Value });
        var rows = new List<FuelRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>
    /// Correção (PUT) com If-Match: registro e despesa mudam juntos (valor, veículo, data e partição de ambos).
    /// Trocar de veículo exige veículo ativo a combustão da garagem; manter o atual é permitido mesmo se arquivado.
    /// </summary>
    public async Task<FuelResult<FuelRecord>> UpdateFuelRecordAsync(
        Guid actorId,
        Guid garageId,
        Guid fuelRecordId,
        long expectedVersion,
        FuelInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return new(StoreStatus.BadRequest, null);
        }

        var rule = FuelRule.None;
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var current = await LockForChangeAsync(connection, transaction, garageId, fuelRecordId, expectedVersion, role, token);
            if (!current.IsOk)
            {
                return current;
            }

            var existing = current.Value!;
            var vehicleId = normalized.VehicleId!.Value;
            if (vehicleId != existing.VehicleId && !await IsFuelVehicleAsync(connection, transaction, garageId, vehicleId, token))
            {
                rule = FuelRule.VehicleUnavailable;
                return StoreResults.Fail<FuelRecord>(StoreStatus.Unprocessable);
            }

            await LockVehicleSequenceAsync(connection, transaction, [existing.VehicleId, vehicleId], token);
            if (normalized.HistoricalReason is null &&
                await IsOutOfSequenceAsync(connection, transaction, garageId, vehicleId, normalized.OccurredOn!.Value, normalized.OdometerKm!.Value, fuelRecordId, token))
            {
                rule = FuelRule.OutOfSequence;
                return StoreResults.Fail<FuelRecord>(StoreStatus.Unprocessable);
            }

            var updated = ToRecord(fuelRecordId, garageId, normalized, existing.ExpenseId, existing.State, existing.Version + 1);

            // A data muda nos dois lados: o vínculo fica adiado até a despesa ter a nova data, nesta transação.
            await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL DEFERRED", token);
            await using (var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.fuel_records
                SET vehicle_id = @vehicle_id, occurred_on = @occurred_on, odometer_km = @odometer_km, volume_ml = @volume_ml,
                    fuel = @fuel, full_tank = @full_tank, station = @station, historical_reason = @historical_reason,
                    expense_date = @occurred_on, changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND fuel_record_id = @fuel_record_id AND version = @expected_version
                """,
                connection,
                transaction))
            {
                AddRecordParameters(command, updated);
                command.Parameters.AddWithValue("actor_id", actorId);
                command.Parameters.AddWithValue("expected_version", expectedVersion);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                {
                    return StoreResults.Fail<FuelRecord>(StoreStatus.Conflict);
                }
            }

            var expenseChanges = ExpenseChangedFields(existing, updated);
            if (expenseChanges.Count > 0)
            {
                await using var expense = new NpgsqlCommand(
                    """
                    UPDATE garagemotor.expenses
                    SET vehicle_id = @vehicle_id, spent_on = @occurred_on, description = @description, amount_minor = @amount_minor,
                        changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                    WHERE garage_id = @garage_id AND expense_id = @expense_id AND spent_on = @previous_date
                      AND origin = 'fuel' AND origin_id = @fuel_record_id AND state = 'active'
                    """,
                    connection,
                    transaction);
                expense.Parameters.AddWithValue("garage_id", garageId);
                expense.Parameters.AddWithValue("expense_id", existing.ExpenseId);
                expense.Parameters.AddWithValue("fuel_record_id", fuelRecordId);
                expense.Parameters.AddWithValue("vehicle_id", updated.VehicleId);
                expense.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = updated.OccurredOn });
                expense.Parameters.AddWithValue("description", ExpenseDescription(updated.Station));
                expense.Parameters.AddWithValue("amount_minor", updated.AmountMinor);
                expense.Parameters.AddWithValue("actor_id", actorId);
                expense.Parameters.Add(new NpgsqlParameter("previous_date", NpgsqlDbType.Date) { Value = existing.ExpenseDate });
                if (await expense.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new InvalidOperationException("The linked fuel expense is missing or inconsistent.");
                }
            }

            await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL IMMEDIATE", token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "updateFuelRecord", fuelRecordId.ToString("D"), ChangedFields(existing, updated), traceId, token);
            if (expenseChanges.Count > 0)
            {
                await audit.AppendAsync(connection, transaction, garageId, actorId, "updateExpense", existing.ExpenseId.ToString("D"), expenseChanges, traceId, token);
            }

            return StoreResults.Ok(updated);
        }, cancellationToken);
        return new(result.Status, result.Value, result.Status == StoreStatus.Unprocessable ? rule : FuelRule.None);
    }

    /// <summary>Anulação (DELETE) com If-Match: tombstone do registro e da despesa, que sai dos totais e do consumo.</summary>
    public async Task<FuelResult<FuelRecord>> VoidFuelRecordAsync(
        Guid actorId,
        Guid garageId,
        Guid fuelRecordId,
        long expectedVersion,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var current = await LockForChangeAsync(connection, transaction, garageId, fuelRecordId, expectedVersion, role, token);
            if (!current.IsOk)
            {
                return current;
            }

            var existing = current.Value!;
            await using (var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.fuel_records
                SET state = 'voided', changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND fuel_record_id = @fuel_record_id AND version = @expected_version AND state = 'active'
                """,
                connection,
                transaction))
            {
                command.Parameters.AddWithValue("garage_id", garageId);
                command.Parameters.AddWithValue("fuel_record_id", fuelRecordId);
                command.Parameters.AddWithValue("actor_id", actorId);
                command.Parameters.AddWithValue("expected_version", expectedVersion);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                {
                    return StoreResults.Fail<FuelRecord>(StoreStatus.Conflict);
                }
            }

            await using (var expense = new NpgsqlCommand(
                """
                UPDATE garagemotor.expenses
                SET state = 'voided', changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND expense_id = @expense_id AND spent_on = @expense_date
                  AND origin = 'fuel' AND origin_id = @fuel_record_id AND state = 'active'
                """,
                connection,
                transaction))
            {
                expense.Parameters.AddWithValue("garage_id", garageId);
                expense.Parameters.AddWithValue("expense_id", existing.ExpenseId);
                expense.Parameters.Add(new NpgsqlParameter("expense_date", NpgsqlDbType.Date) { Value = existing.ExpenseDate });
                expense.Parameters.AddWithValue("fuel_record_id", fuelRecordId);
                expense.Parameters.AddWithValue("actor_id", actorId);
                if (await expense.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new InvalidOperationException("The linked fuel expense is missing or inconsistent.");
                }
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidFuelRecord", fuelRecordId.ToString("D"), StateField, traceId, token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidExpense", existing.ExpenseId.ToString("D"), StateField, traceId, token);
            return StoreResults.Ok(existing with { State = "voided", Version = existing.Version + 1 });
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    /// <summary>Recurso fechado FuelResource; inteiros para km, mL e centavos, datas ISO yyyy-MM-dd.</summary>
    public static string Serialize(FuelRecord record) => JsonSerializer.Serialize(
        new
        {
            id = record.Id,
            version = record.Version,
            kind = "fuel",
            attributes = new
            {
                vehicleId = record.VehicleId,
                occurredOn = IsoDate(record.OccurredOn),
                odometerKm = record.OdometerKm,
                volumeMl = record.VolumeMl,
                amountMinor = record.AmountMinor,
                fuel = record.Fuel,
                fullTank = record.FullTank,
                station = record.Station,
                historicalReason = record.HistoricalReason,
                expenseId = record.ExpenseId,
                expenseDate = IsoDate(record.ExpenseDate),
                state = record.State,
            },
        },
        JsonOptions);

    /// <summary>Nomes públicos (FuelAttributes) dos campos editáveis que mudaram, em ordem estável.</summary>
    public static IReadOnlyList<string> ChangedFields(FuelRecord before, FuelRecord after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var fields = new List<string>(9);
        Add(fields, "amountMinor", before.AmountMinor != after.AmountMinor);
        Add(fields, "fuel", !string.Equals(before.Fuel, after.Fuel, StringComparison.Ordinal));
        Add(fields, "fullTank", before.FullTank != after.FullTank);
        Add(fields, "historicalReason", !string.Equals(before.HistoricalReason, after.HistoricalReason, StringComparison.Ordinal));
        Add(fields, "occurredOn", before.OccurredOn != after.OccurredOn);
        Add(fields, "odometerKm", before.OdometerKm != after.OdometerKm);
        Add(fields, "station", !string.Equals(before.Station, after.Station, StringComparison.Ordinal));
        Add(fields, "vehicleId", before.VehicleId != after.VehicleId);
        Add(fields, "volumeMl", before.VolumeMl != after.VolumeMl);
        return fields;
    }

    /// <summary>Campos públicos da despesa derivada (ExpenseAttributes) que mudam com a correção do abastecimento.</summary>
    public static IReadOnlyList<string> ExpenseChangedFields(FuelRecord before, FuelRecord after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var fields = new List<string>(4);
        Add(fields, "amountMinor", before.AmountMinor != after.AmountMinor);
        Add(fields, "description", !string.Equals(ExpenseDescription(before.Station), ExpenseDescription(after.Station), StringComparison.Ordinal));
        Add(fields, "spentOn", before.OccurredOn != after.OccurredOn);
        Add(fields, "vehicleId", before.VehicleId != after.VehicleId);
        return fields;
    }

    private const string Columns =
        "f.fuel_record_id, f.garage_id, f.vehicle_id, f.occurred_on, f.odometer_km, f.volume_ml, e.amount_minor, f.fuel, " +
        "f.full_tank, f.station, f.historical_reason, f.expense_id, f.expense_date, f.state, f.version";

    private static readonly string[] InputFields =
        ["amountMinor", "fuel", "fullTank", "historicalReason", "occurredOn", "odometerKm", "station", "vehicleId", "volumeMl"];

    private static readonly string[] ExpenseFields = ["amountMinor", "category", "description", "spentOn", "vehicleId"];

    private static readonly string[] StateField = ["state"];

    private static void Add(List<string> fields, string name, bool changed)
    {
        if (changed)
        {
            fields.Add(name);
        }
    }

    private static string? Optional(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    private static FuelRecord ToRecord(Guid id, Guid garageId, FuelInput input, Guid expenseId, string state, long version) => new(
        id,
        garageId,
        input.VehicleId!.Value,
        input.OccurredOn!.Value,
        input.OdometerKm!.Value,
        input.VolumeMl!.Value,
        input.AmountMinor!.Value,
        input.Fuel!,
        input.FullTank!.Value,
        input.Station,
        input.HistoricalReason,
        expenseId,
        input.OccurredOn!.Value,
        state,
        version);

    private static void AddRecordParameters(NpgsqlCommand command, FuelRecord record)
    {
        command.Parameters.AddWithValue("fuel_record_id", record.Id);
        command.Parameters.AddWithValue("garage_id", record.GarageId);
        command.Parameters.AddWithValue("vehicle_id", record.VehicleId);
        command.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = record.OccurredOn });
        command.Parameters.AddWithValue("odometer_km", record.OdometerKm);
        command.Parameters.AddWithValue("volume_ml", record.VolumeMl);
        command.Parameters.AddWithValue("fuel", record.Fuel);
        command.Parameters.AddWithValue("full_tank", record.FullTank);
        command.Parameters.Add(new NpgsqlParameter("station", NpgsqlDbType.Varchar) { Value = (object?)record.Station ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("historical_reason", NpgsqlDbType.Varchar) { Value = (object?)record.HistoricalReason ?? DBNull.Value });
        command.Parameters.AddWithValue("expense_id", record.ExpenseId);
        command.Parameters.AddWithValue("state", record.State);
    }

    private static async Task InsertExpenseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FuelRecord record,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO garagemotor.expenses
                (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, currency,
                 origin, origin_id, state, created_by_user_id, changed_by_user_id)
            VALUES
                (@expense_id, @garage_id, @vehicle_id, @occurred_on, @category, @description, @amount_minor, 'BRL',
                 @origin, @fuel_record_id, 'active', @actor_id, @actor_id)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("expense_id", record.ExpenseId);
        command.Parameters.AddWithValue("garage_id", record.GarageId);
        command.Parameters.AddWithValue("vehicle_id", record.VehicleId);
        command.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = record.OccurredOn });
        command.Parameters.AddWithValue("category", Category);
        command.Parameters.AddWithValue("description", ExpenseDescription(record.Station));
        command.Parameters.AddWithValue("amount_minor", record.AmountMinor);
        command.Parameters.AddWithValue("origin", Origin);
        command.Parameters.AddWithValue("fuel_record_id", record.Id);
        command.Parameters.AddWithValue("actor_id", actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Pré-condições comuns de correção e anulação, sob bloqueio da linha.</summary>
    private static async Task<StoreResult<FuelRecord>> LockForChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid fuelRecordId,
        long expectedVersion,
        GarageRole role,
        CancellationToken cancellationToken)
    {
        if (!CanWrite(role))
        {
            return StoreResults.Fail<FuelRecord>(StoreStatus.Forbidden);
        }

        var current = await FindAsync(connection, transaction, garageId, fuelRecordId, forUpdate: true, cancellationToken);
        if (current is null)
        {
            return StoreResults.Fail<FuelRecord>(StoreStatus.NotFound);
        }

        // Versão divergente ou registro já anulado: conflito, sem sobrescrever.
        if (current.Version != expectedVersion || current.State != "active")
        {
            return StoreResults.Fail<FuelRecord>(StoreStatus.Conflict);
        }

        return await IsGarageActiveAsync(connection, transaction, garageId, cancellationToken)
            ? StoreResults.Ok(current)
            : StoreResults.Fail<FuelRecord>(StoreStatus.Unprocessable);
    }

    private static async Task<FuelRecord?> FindAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid fuelRecordId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM garagemotor.fuel_records f
            JOIN garagemotor.expenses e
              ON e.garage_id = f.garage_id AND e.expense_id = f.expense_id AND e.spent_on = f.expense_date
            WHERE f.garage_id = @garage_id AND f.fuel_record_id = @fuel_record_id
            """ + (forUpdate ? " FOR UPDATE OF f, e" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("fuel_record_id", fuelRecordId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Veículo ativo da garagem e a combustão (elétrico usa recargas, US8). Bloqueio compartilhado da linha.</summary>
    private static async Task<bool> IsFuelVehicleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid vehicleId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT state = 'active' AND fuel <> 'electric'
            FROM garagemotor.vehicles
            WHERE garage_id = @garage_id AND vehicle_id = @vehicle_id
            FOR SHARE
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("vehicle_id", vehicleId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Serializa a verificação de sequência por veículo (ordem fixa de ids evita deadlock entre dois veículos).</summary>
    private static async Task LockVehicleSequenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<Guid> vehicleIds,
        CancellationToken cancellationToken)
    {
        foreach (var vehicleId in vehicleIds.Distinct().Order())
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('garagemotor.fuel_sequence:' || @vehicle_id::text, 0))",
                connection,
                transaction);
            command.Parameters.AddWithValue("vehicle_id", vehicleId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Fora de sequência: algum registro ativo do veículo com data anterior e odômetro maior, ou com data posterior e
    /// odômetro menor. Na mesma data a ordem é a do odômetro, então não há conflito.
    /// </summary>
    private static async Task<bool> IsOutOfSequenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid vehicleId,
        DateOnly occurredOn,
        int odometerKm,
        Guid? exceptRecordId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM garagemotor.fuel_records
                WHERE garage_id = @garage_id AND vehicle_id = @vehicle_id AND state = 'active'
                  AND (@except_id IS NULL OR fuel_record_id <> @except_id)
                  AND ((occurred_on < @occurred_on AND odometer_km > @odometer_km)
                    OR (occurred_on > @occurred_on AND odometer_km < @odometer_km)))
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("vehicle_id", vehicleId);
        command.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = occurredOn });
        command.Parameters.AddWithValue("odometer_km", odometerKm);
        command.Parameters.Add(new NpgsqlParameter("except_id", NpgsqlDbType.Uuid) { Value = (object?)exceptRecordId ?? DBNull.Value });
        return await command.ExecuteScalarAsync(cancellationToken) is true;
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

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static FuelRecord Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetFieldValue<DateOnly>(3),
        reader.GetInt32(4),
        reader.GetInt32(5),
        reader.GetInt64(6),
        reader.GetString(7),
        reader.GetBoolean(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetGuid(11),
        reader.GetFieldValue<DateOnly>(12),
        reader.GetString(13),
        reader.GetInt64(14));

    private sealed class FuelRejection(StoreStatus status, FuelRule rule) : Exception
    {
        public StoreStatus Status { get; } = status;

        public FuelRule Rule { get; } = rule;
    }
}
