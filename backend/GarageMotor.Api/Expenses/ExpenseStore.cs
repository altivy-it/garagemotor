using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using Npgsql;
using NpgsqlTypes;

namespace GarageMotor.Api.Expenses;

/// <summary>Entrada pública de despesa (ExpenseInput). Moeda, origem e estado não são informados pelo cliente.</summary>
public sealed record ExpenseInput(
    Guid? VehicleId,
    DateOnly? SpentOn,
    string? Category,
    string? Description,
    long? AmountMinor);

public sealed record ExpenseRecord(
    Guid Id,
    Guid GarageId,
    Guid VehicleId,
    DateOnly SpentOn,
    string Category,
    string Description,
    long AmountMinor,
    string Currency,
    string Origin,
    Guid? OriginId,
    string State,
    long Version);

/// <summary>Filtros inclusivos de listagem; null significa sem limite.</summary>
public sealed record ExpenseFilter(DateOnly? From, DateOnly? To, Guid? VehicleId)
{
    public static ExpenseFilter None { get; } = new(null, null, null);

    public bool IsValid => From is null || To is null || From <= To;
}

/// <summary>
/// Despesas da garagem (T030). Owner/editor registram, corrigem e anulam; reader apenas consulta.
/// Valor em centavos inteiros BRL; anulação é tombstone (state=voided, sem remoção física) e sai dos totais.
/// Só despesas manuais são corrigidas/anuladas por aqui: as derivadas de abastecimento, recarga ou manutenção
/// mudam junto com o registro de origem, na transação do respectivo store.
/// A auditoria guarda somente os nomes públicos dos campos alterados, com o ator pseudonimizado.
/// </summary>
public sealed class ExpenseStore(GarageStore garages, OperationStore operations, AuditStore audit)
{
    public const string Currency = "BRL";
    public const string ManualOrigin = "manual";
    public const long MinimumAmountMinor = 1;
    public const long MaximumAmountMinor = 999_999_999_999;
    public const int MaximumDescriptionLength = 500;

    public static IReadOnlyList<string> Categories { get; } = ["fuel", "maintenance", "insurance", "tax", "other"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly AuditStore audit = audit ?? throw new ArgumentNullException(nameof(audit));

    /// <summary>Normaliza (trim da descrição) e valida contra o modelo de dados; null quando inválida.</summary>
    public static ExpenseInput? Normalize(ExpenseInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var description = input.Description?.Trim();
        if (input.VehicleId is not { } vehicleId || vehicleId == Guid.Empty ||
            input.SpentOn is null ||
            input.Category is null || !Categories.Contains(input.Category, StringComparer.Ordinal) ||
            description is not { Length: >= 1 and <= MaximumDescriptionLength } ||
            input.AmountMinor is not (>= MinimumAmountMinor and <= MaximumAmountMinor))
        {
            return null;
        }

        return input with { Description = description };
    }

    public async Task<StoreResult<OperationResult>> CreateExpenseAsync(
        Guid actorId,
        Guid garageId,
        Guid operationKey,
        ExpenseInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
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
                "createExpense",
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(normalized, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)))
                    {
                        throw new ExpenseRejection(StoreStatus.Forbidden);
                    }

                    // Veículo inexistente, de outra garagem ou arquivado: 422 sem distinção e sem recibo.
                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token) ||
                        await VehicleStore.RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token)
                            != VehicleAvailability.Active)
                    {
                        throw new ExpenseRejection(StoreStatus.Unprocessable);
                    }

                    var expense = ToRecord(Guid.CreateVersion7(), garageId, normalized, ManualOrigin, null, "active", version: 1);
                    await using var insert = new NpgsqlCommand(
                        """
                        INSERT INTO garagemotor.expenses
                            (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, currency,
                             origin, origin_id, state, created_by_user_id, changed_by_user_id)
                        VALUES
                            (@expense_id, @garage_id, @vehicle_id, @spent_on, @category, @description, @amount_minor, @currency,
                             @origin, @origin_id, @state, @actor_id, @actor_id)
                        """,
                        connection,
                        transaction);
                    AddExpenseParameters(insert, expense);
                    insert.Parameters.AddWithValue("origin", expense.Origin);
                    insert.Parameters.Add(new NpgsqlParameter("origin_id", NpgsqlDbType.Uuid) { Value = (object?)expense.OriginId ?? DBNull.Value });
                    insert.Parameters.AddWithValue("currency", expense.Currency);
                    insert.Parameters.AddWithValue("actor_id", actorId);
                    await insert.ExecuteNonQueryAsync(token);
                    await audit.AppendAsync(connection, transaction, garageId, actorId, "createExpense", expense.Id.ToString("D"), InputFields, traceId, token);
                    return new OperationResponse(201, expense.Id, 1, GarageResources.ETag(1), Serialize(expense), garageId);
                },
                // Replay devolve status/id/version originais somente se o ator ainda pode escrever na garagem.
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
        }
        catch (ExpenseRejection rejection)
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

    public Task<StoreResult<ExpenseRecord>> GetExpenseAsync(
        Guid actorId,
        Guid garageId,
        Guid expenseId,
        CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var expense = await FindExpenseAsync(connection, transaction, garageId, expenseId, forUpdate: false, token);
            return expense is null ? StoreResults.Fail<ExpenseRecord>(StoreStatus.NotFound) : StoreResults.Ok(expense);
        }, cancellationToken);

    /// <summary>
    /// Lista ativas e anuladas (evidência histórica) da mais recente para a mais antiga: spent_on desc, id desc.
    /// O cursor reaproveita <see cref="PageCursor"/>: CreatedUtc carrega spent_on à meia-noite UTC.
    /// </summary>
    public Task<StoreResult<Page<ExpenseRecord>>> ListExpensesAsync(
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
            return Task.FromResult(StoreResults.Fail<Page<ExpenseRecord>>(StoreStatus.BadRequest));
        }

        return garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {Columns}
                FROM garagemotor.expenses
                WHERE garage_id = @garage_id
                  AND (@from IS NULL OR spent_on >= @from)
                  AND (@to IS NULL OR spent_on <= @to)
                  AND (@vehicle_id IS NULL OR vehicle_id = @vehicle_id)
                  AND (@after_spent IS NULL OR (spent_on, expense_id) < (@after_spent, @after_id))
                ORDER BY spent_on DESC, expense_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            AddFilterParameters(command, filter);
            command.Parameters.Add(new NpgsqlParameter("after_spent", NpgsqlDbType.Date)
            {
                Value = after is null ? DBNull.Value : DateOnly.FromDateTime(after.CreatedUtc),
            });
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Id });
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = new List<ExpenseRecord>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                rows.Add(ReadExpense(reader));
            }

            var page = rows.Take(size).ToList();
            var next = rows.Count > size
                ? new PageCursor(page[^1].SpentOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), page[^1].Id)
                : null;
            return StoreResults.Ok(new Page<ExpenseRecord>(page, next));
        }, cancellationToken);
    }

    /// <summary>
    /// Correção (PUT) com If-Match. Mudar spent_on move a linha de partição mantendo id, version e auditoria.
    /// Trocar de veículo exige veículo ativo da garagem; manter o veículo atual é permitido mesmo se arquivado.
    /// </summary>
    public async Task<StoreResult<ExpenseRecord>> UpdateExpenseAsync(
        Guid actorId,
        Guid garageId,
        Guid expenseId,
        long expectedVersion,
        ExpenseInput input,
        string? traceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return StoreResults.Fail<ExpenseRecord>(StoreStatus.BadRequest);
        }

        return await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var current = await LockForChangeAsync(connection, transaction, garageId, expenseId, expectedVersion, role, token);
            if (!current.IsOk)
            {
                return current;
            }

            var existing = current.Value!;
            if (normalized.VehicleId != existing.VehicleId &&
                await VehicleStore.RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token)
                    != VehicleAvailability.Active)
            {
                return StoreResults.Fail<ExpenseRecord>(StoreStatus.Unprocessable);
            }

            var updated = ToRecord(expenseId, garageId, normalized, existing.Origin, existing.OriginId, existing.State, existing.Version + 1);
            await using var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.expenses
                SET vehicle_id = @vehicle_id, spent_on = @spent_on, category = @category, description = @description,
                    amount_minor = @amount_minor, changed_by_user_id = @actor_id,
                    version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND expense_id = @expense_id AND version = @expected_version
                """,
                connection,
                transaction);
            AddExpenseParameters(command, updated);
            command.Parameters.AddWithValue("actor_id", actorId);
            command.Parameters.AddWithValue("expected_version", expectedVersion);
            if (await command.ExecuteNonQueryAsync(token) != 1)
            {
                return StoreResults.Fail<ExpenseRecord>(StoreStatus.Conflict);
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "updateExpense", expenseId.ToString("D"), ChangedFields(existing, updated), traceId, token);
            return StoreResults.Ok(updated);
        }, cancellationToken);
    }

    /// <summary>Anulação (DELETE) com If-Match: tombstone que preserva valor e dados e retira dos totais.</summary>
    public Task<StoreResult<ExpenseRecord>> VoidExpenseAsync(
        Guid actorId,
        Guid garageId,
        Guid expenseId,
        long expectedVersion,
        string? traceId = null,
        CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            var current = await LockForChangeAsync(connection, transaction, garageId, expenseId, expectedVersion, role, token);
            if (!current.IsOk)
            {
                return current;
            }

            await using var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.expenses
                SET state = 'voided', changed_by_user_id = @actor_id, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @garage_id AND expense_id = @expense_id AND version = @expected_version AND state = 'active'
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("garage_id", garageId);
            command.Parameters.AddWithValue("expense_id", expenseId);
            command.Parameters.AddWithValue("actor_id", actorId);
            command.Parameters.AddWithValue("expected_version", expectedVersion);
            if (await command.ExecuteNonQueryAsync(token) != 1)
            {
                return StoreResults.Fail<ExpenseRecord>(StoreStatus.Conflict);
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidExpense", expenseId.ToString("D"), StateField, traceId, token);
            return StoreResults.Ok(current.Value! with { State = "voided", Version = current.Value.Version + 1 });
        }, cancellationToken);

    /// <summary>Recurso fechado ExpenseResource; valores monetários como inteiros e data ISO yyyy-MM-dd.</summary>
    public static string Serialize(ExpenseRecord expense) => JsonSerializer.Serialize(
        new
        {
            id = expense.Id,
            version = expense.Version,
            kind = "expense",
            attributes = new
            {
                vehicleId = expense.VehicleId,
                spentOn = expense.SpentOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                category = expense.Category,
                description = expense.Description,
                amountMinor = expense.AmountMinor,
                currency = expense.Currency,
                origin = expense.Origin,
                originId = expense.OriginId,
                state = expense.State,
            },
        },
        JsonOptions);

    /// <summary>Nomes públicos (ExpenseAttributes) dos campos editáveis que mudaram, em ordem estável.</summary>
    public static IReadOnlyList<string> ChangedFields(ExpenseRecord before, ExpenseRecord after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var fields = new List<string>(5);
        if (before.AmountMinor != after.AmountMinor)
        {
            fields.Add("amountMinor");
        }

        if (!string.Equals(before.Category, after.Category, StringComparison.Ordinal))
        {
            fields.Add("category");
        }

        if (!string.Equals(before.Description, after.Description, StringComparison.Ordinal))
        {
            fields.Add("description");
        }

        if (before.SpentOn != after.SpentOn)
        {
            fields.Add("spentOn");
        }

        if (before.VehicleId != after.VehicleId)
        {
            fields.Add("vehicleId");
        }

        return fields;
    }

    internal static void AddFilterParameters(NpgsqlCommand command, ExpenseFilter filter)
    {
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = (object?)filter.From ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = (object?)filter.To ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("vehicle_id", NpgsqlDbType.Uuid) { Value = (object?)filter.VehicleId ?? DBNull.Value });
    }

    private const string Columns =
        "expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, currency, origin, origin_id, state, version";

    private static readonly string[] InputFields = ["amountMinor", "category", "description", "spentOn", "vehicleId"];

    private static readonly string[] StateField = ["state"];

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    /// <summary>Pré-condições comuns de correção e anulação, sob bloqueio da linha.</summary>
    private static async Task<StoreResult<ExpenseRecord>> LockForChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid expenseId,
        long expectedVersion,
        GarageRole role,
        CancellationToken cancellationToken)
    {
        if (!CanWrite(role))
        {
            return StoreResults.Fail<ExpenseRecord>(StoreStatus.Forbidden);
        }

        var current = await FindExpenseAsync(connection, transaction, garageId, expenseId, forUpdate: true, cancellationToken);
        if (current is null)
        {
            return StoreResults.Fail<ExpenseRecord>(StoreStatus.NotFound);
        }

        // Versão divergente ou despesa já anulada: conflito, sem sobrescrever.
        if (current.Version != expectedVersion || current.State != "active")
        {
            return StoreResults.Fail<ExpenseRecord>(StoreStatus.Conflict);
        }

        if (current.Origin != ManualOrigin || !await IsGarageActiveAsync(connection, transaction, garageId, cancellationToken))
        {
            return StoreResults.Fail<ExpenseRecord>(StoreStatus.Unprocessable);
        }

        return StoreResults.Ok(current);
    }

    private static ExpenseRecord ToRecord(
        Guid id,
        Guid garageId,
        ExpenseInput input,
        string origin,
        Guid? originId,
        string state,
        long version) => new(
        id,
        garageId,
        input.VehicleId!.Value,
        input.SpentOn!.Value,
        input.Category!,
        input.Description!,
        input.AmountMinor!.Value,
        Currency,
        origin,
        originId,
        state,
        version);

    private static void AddExpenseParameters(NpgsqlCommand command, ExpenseRecord expense)
    {
        command.Parameters.AddWithValue("expense_id", expense.Id);
        command.Parameters.AddWithValue("garage_id", expense.GarageId);
        command.Parameters.AddWithValue("vehicle_id", expense.VehicleId);
        command.Parameters.Add(new NpgsqlParameter("spent_on", NpgsqlDbType.Date) { Value = expense.SpentOn });
        command.Parameters.AddWithValue("category", expense.Category);
        command.Parameters.AddWithValue("description", expense.Description);
        command.Parameters.AddWithValue("amount_minor", expense.AmountMinor);
        command.Parameters.AddWithValue("state", expense.State);
    }

    private static async Task<ExpenseRecord?> FindExpenseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid garageId,
        Guid expenseId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM garagemotor.expenses WHERE garage_id = @garage_id AND expense_id = @expense_id" +
            (forUpdate ? " FOR UPDATE" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("garage_id", garageId);
        command.Parameters.AddWithValue("expense_id", expenseId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadExpense(reader) : null;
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

    private static ExpenseRecord ReadExpense(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetFieldValue<DateOnly>(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt64(6),
        reader.GetString(7),
        reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.GetString(10),
        reader.GetInt64(11));

    private sealed class ExpenseRejection(StoreStatus status) : Exception
    {
        public StoreStatus Status { get; } = status;
    }
}
