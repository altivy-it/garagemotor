using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using Npgsql;
using NpgsqlTypes;

namespace GarageMotor.Api.Charging;

/// <summary>Entrada pública de recarga (Home/PublicElectricChargeInput): Wh, km e centavos inteiros.</summary>
public sealed record ElectricChargeInput(
    Guid? VehicleId,
    DateOnly? OccurredOn,
    int? EnergyWh,
    int? OdometerKm,
    bool? FullAtEnd,
    string? Source,
    string? Station,
    long? AmountMinor);

/// <summary>Recarga com o valor da despesa única (fonte dos totais) e o snapshot da tarifa doméstica usada.</summary>
public sealed record ElectricCharge(
    Guid Id,
    Guid GarageId,
    Guid VehicleId,
    DateOnly OccurredOn,
    int EnergyWh,
    int OdometerKm,
    bool FullAtEnd,
    string Source,
    string? Station,
    long AmountMinor,
    long? TariffRateMinorPerKwh,
    Guid ExpenseId,
    DateOnly ExpenseDate,
    string State,
    long Version);

public sealed record ElectricityTariffInput(DateOnly? EffectiveFrom, long? RateMinorPerKwh);

public sealed record ElectricityTariff(Guid Id, Guid GarageId, DateOnly EffectiveFrom, long RateMinorPerKwh, long Version);

/// <summary>Regra de domínio que motivou uma recusa 422, para a API orientar a correção.</summary>
public enum ChargeRule
{
    None,
    VehicleUnavailable,
    TariffMissing,
    CostOutOfRange,
}

public readonly record struct ChargeResult<T>(StoreStatus Status, T? Value, ChargeRule Rule = ChargeRule.None)
{
    public bool IsOk => Status == StoreStatus.Ok;
}

/// <summary>
/// Recargas e tarifa doméstica (T043). Cada recarga grava, corrige e anula na mesma transação a sua despesa única
/// (`category=fuel`, `origin=electric_charge`). Recarga em casa custa Wh × tarifa vigente na data ÷ 1000, arredondado
/// uma vez para longe do zero, e guarda o snapshot da tarifa; nova tarifa nunca reprecifica sessões gravadas, e
/// corrigir mantendo a data e o tipo reaproveita o snapshot. Recarga pública usa o total informado (mínimo R$ 0,01).
/// Tarifas formam um histórico imutável, uma por data de vigência. Owner/editor escrevem; reader consulta.
/// </summary>
public sealed class ElectricChargeStore(GarageStore garages, OperationStore operations, AuditStore audit)
{
    public const string Origin = "electric_charge";
    public const int MaximumEnergyWh = 1_000_000;
    public const int MaximumOdometerKm = 9_999_999;
    public const long MaximumMinor = 999_999_999_999;
    public const int MaximumStationLength = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly AuditStore audit = audit ?? throw new ArgumentNullException(nameof(audit));

    /// <summary>
    /// Normaliza (trim; ponto vazio vira null) e valida; null quando inválida. Casa não informa valor; pública exige
    /// valor de 1 centavo até o teto.
    /// </summary>
    public static ElectricChargeInput? Normalize(ElectricChargeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var station = input.Station?.Trim();
        station = string.IsNullOrEmpty(station) ? null : station;
        var amountValid = input.Source switch
        {
            "home" => input.AmountMinor is null,
            "public" => input.AmountMinor is >= 1 and <= MaximumMinor,
            _ => false,
        };
        if (input.VehicleId is not { } vehicleId || vehicleId == Guid.Empty ||
            input.OccurredOn is null ||
            input.EnergyWh is not (>= 1 and <= MaximumEnergyWh) ||
            input.OdometerKm is not (>= 0 and <= MaximumOdometerKm) ||
            input.FullAtEnd is null ||
            !amountValid ||
            station is { Length: > MaximumStationLength })
        {
            return null;
        }

        return input with { Station = station };
    }

    public static ElectricityTariffInput? Normalize(ElectricityTariffInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.EffectiveFrom is null || input.RateMinorPerKwh is not (>= 1 and <= MaximumMinor) ? null : input;
    }

    /// <summary>Custo doméstico em centavos: Wh × centavos/kWh ÷ 1000, arredondado uma vez para longe do zero.</summary>
    public static long HomeCostMinor(int energyWh, long rateMinorPerKwh) =>
        (long)decimal.Round((decimal)energyWh * rateMinorPerKwh / 1000m, 0, MidpointRounding.AwayFromZero);

    /// <summary>Descrição da despesa derivada.</summary>
    public static string ExpenseDescription(string source, string? station) => source == "home"
        ? "Recarga em casa"
        : station is null ? "Recarga pública" : $"Recarga pública em {station}";

    public async Task<ChargeResult<OperationResult>> CreateTariffAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        ElectricityTariffInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return new(StoreStatus.BadRequest, null);
        }

        var access = await RequireWriterAsync(actorId, garageId, cancellationToken);
        if (access != StoreStatus.Ok)
        {
            return new(access, null);
        }

        try
        {
            var result = await operations.ExecuteAsync(
                actorId,
                operationKey,
                "createElectricityTariff",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(normalized, JsonOptions),
                async (connection, transaction, token) =>
                {
                    await RequireWriterInTransactionAsync(connection, transaction, garageId, actorId, token);
                    // Uma vigência por data: conferida antes do INSERT para recusar sem abortar a transação do recibo.
                    await using (var exists = new NpgsqlCommand(
                        "SELECT EXISTS (SELECT 1 FROM garagemotor.electricity_tariffs WHERE garage_id = @g AND effective_from = @d)",
                        connection,
                        transaction))
                    {
                        exists.Parameters.AddWithValue("g", garageId);
                        exists.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Date) { Value = normalized.EffectiveFrom!.Value });
                        if (await exists.ExecuteScalarAsync(token) is true)
                        {
                            throw new ChargeRejection(StoreStatus.Conflict, ChargeRule.None);
                        }
                    }

                    var tariff = new ElectricityTariff(Guid.CreateVersion7(), garageId, normalized.EffectiveFrom!.Value, normalized.RateMinorPerKwh!.Value, 1);
                    await using (var insert = new NpgsqlCommand(
                        """
                        INSERT INTO garagemotor.electricity_tariffs (tariff_id, garage_id, effective_from, rate_minor_per_kwh, created_by_user_id)
                        VALUES (@id, @g, @d, @rate, @actor)
                        """,
                        connection,
                        transaction))
                    {
                        insert.Parameters.AddWithValue("id", tariff.Id);
                        insert.Parameters.AddWithValue("g", garageId);
                        insert.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Date) { Value = tariff.EffectiveFrom });
                        insert.Parameters.AddWithValue("rate", tariff.RateMinorPerKwh);
                        insert.Parameters.AddWithValue("actor", actorId);
                        await insert.ExecuteNonQueryAsync(token);
                    }

                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createElectricityTariff", tariff.Id.ToString("D"), TariffFields, traceId, token);
                    return new OperationResponse(201, tariff.Id, 1, GarageResources.ETag(1), Serialize(tariff), garageId);
                },
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
            return Outcome(result);
        }
        catch (ChargeRejection rejection)
        {
            return new(rejection.Status, null, rejection.Rule);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Duas chaves diferentes para a mesma data ao mesmo tempo: a segunda é conflito.
            return new(StoreStatus.Conflict, null);
        }
    }

    /// <summary>Histórico de tarifas, da vigência mais recente para a mais antiga.</summary>
    public async Task<ChargeResult<Page<ElectricityTariff>>> ListTariffsAsync(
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
                """
                SELECT tariff_id, garage_id, effective_from, rate_minor_per_kwh, version
                FROM garagemotor.electricity_tariffs
                WHERE garage_id = @g AND (@after_on IS NULL OR (effective_from, tariff_id) < (@after_on, @after_id))
                ORDER BY effective_from DESC, tariff_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = new List<ElectricityTariff>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                rows.Add(new ElectricityTariff(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2), reader.GetInt64(3), reader.GetInt64(4)));
            }

            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? new PageCursor(page[^1].EffectiveFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), page[^1].Id) : null;
            return StoreResults.Ok(new Page<ElectricityTariff>(page, next));
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    public async Task<ChargeResult<OperationResult>> CreateChargeAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        ElectricChargeInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return new(StoreStatus.BadRequest, null);
        }

        var access = await RequireWriterAsync(actorId, garageId, cancellationToken);
        if (access != StoreStatus.Ok)
        {
            return new(access, null);
        }

        try
        {
            var result = await operations.ExecuteAsync(
                actorId,
                operationKey,
                "createElectricCharge",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(normalized, JsonOptions),
                async (connection, transaction, token) =>
                {
                    await RequireWriterInTransactionAsync(connection, transaction, garageId, actorId, token);
                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token) ||
                        !await IsElectricVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token))
                    {
                        throw new ChargeRejection(StoreStatus.Unprocessable, ChargeRule.VehicleUnavailable);
                    }

                    var (amount, rate) = await PriceAsync(connection, transaction, garageId, normalized, snapshot: null, token);
                    var charge = ToCharge(Guid.CreateVersion7(), garageId, normalized, amount, rate, Guid.CreateVersion7(), "active", 1);
                    await InsertExpenseAsync(connection, transaction, charge, actorId, token);
                    await using (var insert = new NpgsqlCommand(
                        """
                        INSERT INTO garagemotor.electric_charges
                            (charge_id, garage_id, vehicle_id, occurred_on, energy_wh, odometer_km, full_at_end, source, station,
                             tariff_rate_minor_per_kwh, expense_id, expense_date, state, created_by_user_id, changed_by_user_id)
                        VALUES
                            (@charge_id, @garage_id, @vehicle_id, @occurred_on, @energy_wh, @odometer_km, @full_at_end, @source, @station,
                             @rate, @expense_id, @occurred_on, 'active', @actor_id, @actor_id)
                        """,
                        connection,
                        transaction))
                    {
                        AddChargeParameters(insert, charge);
                        insert.Parameters.AddWithValue("actor_id", actorId);
                        await insert.ExecuteNonQueryAsync(token);
                    }

                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createElectricCharge", charge.Id.ToString("D"), InputFields, traceId, token);
                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createExpense", charge.ExpenseId.ToString("D"), ExpenseFields, traceId, token);
                    return new OperationResponse(201, charge.Id, 1, GarageResources.ETag(1), Serialize(charge), garageId);
                },
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
            return Outcome(result);
        }
        catch (ChargeRejection rejection)
        {
            return new(rejection.Status, null, rejection.Rule);
        }
    }

    public async Task<ChargeResult<ElectricCharge>> GetChargeAsync(Guid actorId, Guid garageId, Guid chargeId, CancellationToken cancellationToken = default)
    {
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var charge = await FindAsync(connection, transaction, garageId, chargeId, forUpdate: false, token);
            return charge is null ? StoreResults.Fail<ElectricCharge>(StoreStatus.NotFound) : StoreResults.Ok(charge);
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    /// <summary>Ativas e anuladas, da mais recente para a mais antiga, com os filtros inclusivos de data e veículo.</summary>
    public async Task<ChargeResult<Page<ElectricCharge>>> ListChargesAsync(
        Guid actorId,
        Guid garageId,
        ExpenseFilter filter,
        int limit = GarageStore.DefaultPageSize,
        PageCursor? after = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!filter.IsValid)
        {
            return new(StoreStatus.BadRequest, null);
        }

        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {Columns}
                FROM garagemotor.electric_charges c
                JOIN garagemotor.expenses e ON e.garage_id = c.garage_id AND e.expense_id = c.expense_id AND e.spent_on = c.expense_date
                WHERE c.garage_id = @garage_id
                  AND (@from IS NULL OR c.occurred_on >= @from)
                  AND (@to IS NULL OR c.occurred_on <= @to)
                  AND (@vehicle_id IS NULL OR c.vehicle_id = @vehicle_id)
                  AND (@after_on IS NULL OR (c.occurred_on, c.charge_id) < (@after_on, @after_id))
                ORDER BY c.occurred_on DESC, c.charge_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            ExpenseStore.AddFilterParameters(command, filter);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = new List<ElectricCharge>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                rows.Add(Read(reader));
            }

            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? new PageCursor(page[^1].OccurredOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), page[^1].Id) : null;
            return StoreResults.Ok(new Page<ElectricCharge>(page, next));
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    /// <summary>Recargas ativas para a eficiência, na transação de quem consulta (o resumo).</summary>
    public static async Task<IReadOnlyList<ElectricCharge>> ListActiveForEfficiencyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid? vehicleId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM garagemotor.electric_charges c
            JOIN garagemotor.expenses e ON e.garage_id = c.garage_id AND e.expense_id = c.expense_id AND e.spent_on = c.expense_date
            WHERE c.garage_id = @garage_id AND c.state = 'active' AND (@vehicle_id IS NULL OR c.vehicle_id = @vehicle_id)
            ORDER BY c.vehicle_id, c.occurred_on, c.odometer_km, c.charge_id
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.Add(new NpgsqlParameter("vehicle_id", NpgsqlDbType.Uuid) { Value = (object?)vehicleId ?? DBNull.Value });
        var rows = new List<ElectricCharge>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>Correção (PUT) com If-Match: recarga e despesa mudam juntas (valor, veículo, data e partição).</summary>
    public async Task<ChargeResult<ElectricCharge>> UpdateChargeAsync(
        Guid actorId,
        Guid garageId,
        Guid chargeId,
        long expectedVersion,
        ElectricChargeInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return new(StoreStatus.BadRequest, null);
        }

        var rule = ChargeRule.None;
        try
        {
            var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
            {
                var current = await LockForChangeAsync(connection, transaction, garageId, chargeId, expectedVersion, role, token);
                if (!current.IsOk)
                {
                    return current;
                }

                var existing = current.Value!;
                if (normalized.VehicleId != existing.VehicleId &&
                    !await IsElectricVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token))
                {
                    rule = ChargeRule.VehicleUnavailable;
                    return StoreResults.Fail<ElectricCharge>(StoreStatus.Unprocessable);
                }

                // Mesma data e mesmo tipo doméstico: o snapshot gravado vale; nenhuma tarifa nova reprecifica a sessão.
                var snapshot = existing.Source == "home" && normalized.Source == "home" && existing.OccurredOn == normalized.OccurredOn
                    ? existing.TariffRateMinorPerKwh
                    : null;
                var (amount, rate) = await PriceAsync(connection, transaction, garageId, normalized, snapshot, token);
                var updated = ToCharge(chargeId, garageId, normalized, amount, rate, existing.ExpenseId, existing.State, existing.Version + 1);

                await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL DEFERRED", token);
                await using (var command = new NpgsqlCommand(
                    """
                    UPDATE garagemotor.electric_charges
                    SET vehicle_id = @vehicle_id, occurred_on = @occurred_on, energy_wh = @energy_wh, odometer_km = @odometer_km,
                        full_at_end = @full_at_end, source = @source, station = @station, tariff_rate_minor_per_kwh = @rate,
                        expense_date = @occurred_on, changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                    WHERE garage_id = @garage_id AND charge_id = @charge_id AND version = @expected_version
                    """,
                    connection,
                    transaction))
                {
                    AddChargeParameters(command, updated);
                    command.Parameters.AddWithValue("actor_id", actorId);
                    command.Parameters.AddWithValue("expected_version", expectedVersion);
                    if (await command.ExecuteNonQueryAsync(token) != 1)
                    {
                        return StoreResults.Fail<ElectricCharge>(StoreStatus.Conflict);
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
                          AND origin = 'electric_charge' AND origin_id = @charge_id AND state = 'active'
                        """,
                        connection,
                        transaction);
                    expense.Parameters.AddWithValue("garage_id", garageId);
                    expense.Parameters.AddWithValue("expense_id", existing.ExpenseId);
                    expense.Parameters.AddWithValue("charge_id", chargeId);
                    expense.Parameters.AddWithValue("vehicle_id", updated.VehicleId);
                    expense.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = updated.OccurredOn });
                    expense.Parameters.AddWithValue("description", ExpenseDescription(updated.Source, updated.Station));
                    expense.Parameters.AddWithValue("amount_minor", updated.AmountMinor);
                    expense.Parameters.AddWithValue("actor_id", actorId);
                    expense.Parameters.Add(new NpgsqlParameter("previous_date", NpgsqlDbType.Date) { Value = existing.ExpenseDate });
                    if (await expense.ExecuteNonQueryAsync(token) != 1)
                    {
                        throw new InvalidOperationException("The linked charge expense is missing or inconsistent.");
                    }
                }

                await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL IMMEDIATE", token);
                await audit.AppendAsync(connection, transaction, garageId, actorId, "updateElectricCharge", chargeId.ToString("D"), ChangedFields(existing, updated), traceId, token);
                if (expenseChanges.Count > 0)
                {
                    await audit.AppendAsync(connection, transaction, garageId, actorId, "updateExpense", existing.ExpenseId.ToString("D"), expenseChanges, traceId, token);
                }

                return StoreResults.Ok(updated);
            }, cancellationToken);
            return new(result.Status, result.Value, result.Status == StoreStatus.Unprocessable ? rule : ChargeRule.None);
        }
        catch (ChargeRejection rejection)
        {
            return new(rejection.Status, null, rejection.Rule);
        }
    }

    /// <summary>Anulação (DELETE) com If-Match: tombstone da recarga e da despesa.</summary>
    public async Task<ChargeResult<ElectricCharge>> VoidChargeAsync(
        Guid actorId,
        Guid garageId,
        Guid chargeId,
        long expectedVersion,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var result = await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var current = await LockForChangeAsync(connection, transaction, garageId, chargeId, expectedVersion, role, token);
            if (!current.IsOk)
            {
                return current;
            }

            var existing = current.Value!;
            await using (var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.electric_charges
                SET state = 'voided', changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND charge_id = @charge_id AND version = @expected_version AND state = 'active'
                """,
                connection,
                transaction))
            {
                command.Parameters.AddWithValue("garage_id", garageId);
                command.Parameters.AddWithValue("charge_id", chargeId);
                command.Parameters.AddWithValue("actor_id", actorId);
                command.Parameters.AddWithValue("expected_version", expectedVersion);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                {
                    return StoreResults.Fail<ElectricCharge>(StoreStatus.Conflict);
                }
            }

            await using (var expense = new NpgsqlCommand(
                """
                UPDATE garagemotor.expenses
                SET state = 'voided', changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND expense_id = @expense_id AND spent_on = @expense_date
                  AND origin = 'electric_charge' AND origin_id = @charge_id AND state = 'active'
                """,
                connection,
                transaction))
            {
                expense.Parameters.AddWithValue("garage_id", garageId);
                expense.Parameters.AddWithValue("expense_id", existing.ExpenseId);
                expense.Parameters.Add(new NpgsqlParameter("expense_date", NpgsqlDbType.Date) { Value = existing.ExpenseDate });
                expense.Parameters.AddWithValue("charge_id", chargeId);
                expense.Parameters.AddWithValue("actor_id", actorId);
                if (await expense.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new InvalidOperationException("The linked charge expense is missing or inconsistent.");
                }
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidElectricCharge", chargeId.ToString("D"), StateField, traceId, token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidExpense", existing.ExpenseId.ToString("D"), StateField, traceId, token);
            return StoreResults.Ok(existing with { State = "voided", Version = existing.Version + 1 });
        }, cancellationToken);
        return new(result.Status, result.Value);
    }

    public static string Serialize(ElectricCharge charge) => JsonSerializer.Serialize(
        new
        {
            id = charge.Id,
            version = charge.Version,
            kind = "electric-charge",
            attributes = new
            {
                vehicleId = charge.VehicleId,
                occurredOn = IsoDate(charge.OccurredOn),
                energyWh = charge.EnergyWh,
                odometerKm = charge.OdometerKm,
                fullAtEnd = charge.FullAtEnd,
                source = charge.Source,
                station = charge.Station,
                amountMinor = charge.AmountMinor,
                tariffRateMinorPerKwh = charge.TariffRateMinorPerKwh,
                expenseId = charge.ExpenseId,
                expenseDate = IsoDate(charge.ExpenseDate),
                state = charge.State,
            },
        },
        JsonOptions);

    public static string Serialize(ElectricityTariff tariff) => JsonSerializer.Serialize(
        new
        {
            id = tariff.Id,
            version = tariff.Version,
            kind = "electricity-tariff",
            attributes = new { effectiveFrom = IsoDate(tariff.EffectiveFrom), rateMinorPerKwh = tariff.RateMinorPerKwh },
        },
        JsonOptions);

    /// <summary>Nomes públicos (ElectricChargeAttributes) dos campos que mudaram, em ordem estável.</summary>
    public static IReadOnlyList<string> ChangedFields(ElectricCharge before, ElectricCharge after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var fields = new List<string>(9);
        Add(fields, "amountMinor", before.AmountMinor != after.AmountMinor);
        Add(fields, "energyWh", before.EnergyWh != after.EnergyWh);
        Add(fields, "fullAtEnd", before.FullAtEnd != after.FullAtEnd);
        Add(fields, "occurredOn", before.OccurredOn != after.OccurredOn);
        Add(fields, "odometerKm", before.OdometerKm != after.OdometerKm);
        Add(fields, "source", !string.Equals(before.Source, after.Source, StringComparison.Ordinal));
        Add(fields, "station", !string.Equals(before.Station, after.Station, StringComparison.Ordinal));
        Add(fields, "tariffRateMinorPerKwh", before.TariffRateMinorPerKwh != after.TariffRateMinorPerKwh);
        Add(fields, "vehicleId", before.VehicleId != after.VehicleId);
        return fields;
    }

    public static IReadOnlyList<string> ExpenseChangedFields(ElectricCharge before, ElectricCharge after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var fields = new List<string>(4);
        Add(fields, "amountMinor", before.AmountMinor != after.AmountMinor);
        Add(fields, "description", !string.Equals(ExpenseDescription(before.Source, before.Station), ExpenseDescription(after.Source, after.Station), StringComparison.Ordinal));
        Add(fields, "spentOn", before.OccurredOn != after.OccurredOn);
        Add(fields, "vehicleId", before.VehicleId != after.VehicleId);
        return fields;
    }

    private const string Columns =
        "c.charge_id, c.garage_id, c.vehicle_id, c.occurred_on, c.energy_wh, c.odometer_km, c.full_at_end, c.source, c.station, " +
        "e.amount_minor, c.tariff_rate_minor_per_kwh, c.expense_id, c.expense_date, c.state, c.version";

    private static readonly string[] InputFields =
        ["amountMinor", "energyWh", "fullAtEnd", "occurredOn", "odometerKm", "source", "station", "tariffRateMinorPerKwh", "vehicleId"];

    private static readonly string[] ExpenseFields = ["amountMinor", "category", "description", "spentOn", "vehicleId"];

    private static readonly string[] TariffFields = ["effectiveFrom", "rateMinorPerKwh"];

    private static readonly string[] StateField = ["state"];

    private static void Add(List<string> fields, string name, bool changed)
    {
        if (changed)
        {
            fields.Add(name);
        }
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    private static ChargeResult<OperationResult> Outcome(OperationResult result) => result.Response.StatusCode switch
    {
        409 => new(StoreStatus.Conflict, null),
        404 => new(StoreStatus.NotFound, null),
        _ => new(StoreStatus.Ok, result),
    };

    /// <summary>Papel antes do recibo: reader recebe 403 e não membro 404, mesmo reutilizando uma chave.</summary>
    private async Task<StoreStatus> RequireWriterAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken)
    {
        var access = await garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(CanWrite(role) ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)),
            cancellationToken);
        return access.Status;
    }

    private static async Task RequireWriterInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid actorId, CancellationToken cancellationToken)
    {
        if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, cancellationToken)))
        {
            throw new ChargeRejection(StoreStatus.Forbidden, ChargeRule.None);
        }
    }

    /// <summary>Valor e snapshot: casa usa o snapshot dado ou a tarifa vigente na data; pública usa o valor informado.</summary>
    private static async Task<(long Amount, long? Rate)> PriceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        ElectricChargeInput input,
        long? snapshot,
        CancellationToken cancellationToken)
    {
        if (input.Source != "home")
        {
            return (input.AmountMinor!.Value, null);
        }

        var rate = snapshot;
        if (rate is null)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT rate_minor_per_kwh FROM garagemotor.electricity_tariffs
                WHERE garage_id = @g AND effective_from <= @d
                ORDER BY effective_from DESC
                LIMIT 1
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            command.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Date) { Value = input.OccurredOn!.Value });
            rate = await command.ExecuteScalarAsync(cancellationToken) as long?;
            if (rate is null)
            {
                throw new ChargeRejection(StoreStatus.Unprocessable, ChargeRule.TariffMissing);
            }
        }

        var amount = HomeCostMinor(input.EnergyWh!.Value, rate.Value);
        if (amount is < 1 or > MaximumMinor)
        {
            throw new ChargeRejection(StoreStatus.Unprocessable, ChargeRule.CostOutOfRange);
        }

        return (amount, rate);
    }

    private static ElectricCharge ToCharge(Guid id, Guid garageId, ElectricChargeInput input, long amount, long? rate, Guid expenseId, string state, long version) => new(
        id,
        garageId,
        input.VehicleId!.Value,
        input.OccurredOn!.Value,
        input.EnergyWh!.Value,
        input.OdometerKm!.Value,
        input.FullAtEnd!.Value,
        input.Source!,
        input.Station,
        amount,
        rate,
        expenseId,
        input.OccurredOn!.Value,
        state,
        version);

    private static void AddChargeParameters(NpgsqlCommand command, ElectricCharge charge)
    {
        command.Parameters.AddWithValue("charge_id", charge.Id);
        command.Parameters.AddWithValue("garage_id", charge.GarageId);
        command.Parameters.AddWithValue("vehicle_id", charge.VehicleId);
        command.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = charge.OccurredOn });
        command.Parameters.AddWithValue("energy_wh", charge.EnergyWh);
        command.Parameters.AddWithValue("odometer_km", charge.OdometerKm);
        command.Parameters.AddWithValue("full_at_end", charge.FullAtEnd);
        command.Parameters.AddWithValue("source", charge.Source);
        command.Parameters.Add(new NpgsqlParameter("station", NpgsqlDbType.Varchar) { Value = (object?)charge.Station ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("rate", NpgsqlDbType.Bigint) { Value = (object?)charge.TariffRateMinorPerKwh ?? DBNull.Value });
        command.Parameters.AddWithValue("expense_id", charge.ExpenseId);
    }

    private static async Task InsertExpenseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ElectricCharge charge, Guid actorId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO garagemotor.expenses
                (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, currency,
                 origin, origin_id, state, created_by_user_id, changed_by_user_id)
            VALUES
                (@expense_id, @garage_id, @vehicle_id, @occurred_on, 'fuel', @description, @amount_minor, 'BRL',
                 'electric_charge', @charge_id, 'active', @actor_id, @actor_id)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("expense_id", charge.ExpenseId);
        command.Parameters.AddWithValue("garage_id", charge.GarageId);
        command.Parameters.AddWithValue("vehicle_id", charge.VehicleId);
        command.Parameters.Add(new NpgsqlParameter("occurred_on", NpgsqlDbType.Date) { Value = charge.OccurredOn });
        command.Parameters.AddWithValue("description", ExpenseDescription(charge.Source, charge.Station));
        command.Parameters.AddWithValue("amount_minor", charge.AmountMinor);
        command.Parameters.AddWithValue("charge_id", charge.Id);
        command.Parameters.AddWithValue("actor_id", actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<StoreResult<ElectricCharge>> LockForChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid chargeId,
        long expectedVersion,
        GarageRole role,
        CancellationToken cancellationToken)
    {
        if (!CanWrite(role))
        {
            return StoreResults.Fail<ElectricCharge>(StoreStatus.Forbidden);
        }

        var current = await FindAsync(connection, transaction, garageId, chargeId, forUpdate: true, cancellationToken);
        if (current is null)
        {
            return StoreResults.Fail<ElectricCharge>(StoreStatus.NotFound);
        }

        if (current.Version != expectedVersion || current.State != "active")
        {
            return StoreResults.Fail<ElectricCharge>(StoreStatus.Conflict);
        }

        return await IsGarageActiveAsync(connection, transaction, garageId, cancellationToken)
            ? StoreResults.Ok(current)
            : StoreResults.Fail<ElectricCharge>(StoreStatus.Unprocessable);
    }

    private static async Task<ElectricCharge?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid chargeId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM garagemotor.electric_charges c
            JOIN garagemotor.expenses e ON e.garage_id = c.garage_id AND e.expense_id = c.expense_id AND e.spent_on = c.expense_date
            WHERE c.garage_id = @garage_id AND c.charge_id = @charge_id
            """ + (forUpdate ? " FOR UPDATE OF c, e" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("charge_id", chargeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static async Task<bool> IsElectricVehicleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid vehicleId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT state = 'active' AND fuel = 'electric' FROM garagemotor.vehicles WHERE garage_id = @g AND vehicle_id = @v FOR SHARE",
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("v", vehicleId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<bool> IsGarageActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state = 'active' FROM garagemotor.garages WHERE garage_id = @g", connection, transaction);
        command.Parameters.AddWithValue("g", garageId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static void AddCursor(NpgsqlCommand command, PageCursor? after)
    {
        command.Parameters.Add(new NpgsqlParameter("after_on", NpgsqlDbType.Date) { Value = after is null ? DBNull.Value : DateOnly.FromDateTime(after.CreatedUtc) });
        command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Id });
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ElectricCharge Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetFieldValue<DateOnly>(3),
        reader.GetInt32(4),
        reader.GetInt32(5),
        reader.GetBoolean(6),
        reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetInt64(10),
        reader.GetGuid(11),
        reader.GetFieldValue<DateOnly>(12),
        reader.GetString(13),
        reader.GetInt64(14));

    private sealed class ChargeRejection(StoreStatus status, ChargeRule rule) : Exception
    {
        public StoreStatus Status { get; } = status;

        public ChargeRule Rule { get; } = rule;
    }
}
