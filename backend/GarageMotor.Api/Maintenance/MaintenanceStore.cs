using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Vehicles;
using Npgsql;
using NpgsqlTypes;

namespace GarageMotor.Api.Maintenance;

public sealed record MaintenanceInput(Guid? VehicleId, string? Kind, string? Description, DateOnly? CompletedOn, int? OdometerKm, long? AmountMinor, Guid? PlanId);

public sealed record MaintenanceRecord(
    Guid Id,
    Guid GarageId,
    Guid VehicleId,
    string Kind,
    string Description,
    DateOnly CompletedOn,
    int OdometerKm,
    long? AmountMinor,
    Guid? PlanId,
    Guid? ExpenseId,
    DateOnly? ExpenseDate,
    long Version);

/// <summary>Entrada de plano e de compromisso (Kind só no compromisso).</summary>
public sealed record ScheduleInput(Guid? VehicleId, string? Title, string? Kind, DateOnly? DueOn, int? DueKm, int? IntervalMonths, int? IntervalKm, string? State);

public sealed record PlanRecord(Guid Id, Guid GarageId, Guid VehicleId, string Title, DateOnly? DueOn, int? DueKm, int? IntervalMonths, int? IntervalKm, string State, long Version);

public sealed record CommitmentRecord(
    Guid Id,
    Guid GarageId,
    Guid VehicleId,
    string Title,
    string Kind,
    DateOnly? DueOn,
    int? DueKm,
    int? IntervalMonths,
    int? IntervalKm,
    DateOnly? CompletedOn,
    int? CompletedKm,
    string State,
    long Version);

public sealed record CompletionInput(DateOnly? CompletedOn, int? OdometerKm);

/// <summary>
/// Manutenção, planos e compromissos (T048). Owner/editor escrevem; reader consulta. Custo opcional de manutenção é uma
/// única despesa `maintenance`/`origin=maintenance`, criada, corrigida ou anulada junto com a manutenção. Manutenção
/// ligada a um plano ativo do mesmo veículo conclui o ciclo: cada limite com recorrência avança a partir da conclusão
/// (data + meses, fim de mês ajustado; odômetro + km) e os sem recorrência deixam de valer; sem recorrência alguma, o
/// plano fica concluído. Concluir compromisso grava data e odômetro e cria um único próximo ciclo a partir deles.
/// </summary>
public sealed class MaintenanceStore(GarageStore garages, OperationStore operations, AuditStore audit)
{
    public const int MaximumOdometerKm = 9_999_999;
    public const long MaximumAmountMinor = 999_999_999_999;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] MaintenanceKinds = ["preventive", "corrective"];
    private static readonly string[] CommitmentKinds = ["insurance", "licensing", "inspection", "other"];
    private static readonly string[] PlanStates = ["active", "paused", "completed"];
    private static readonly string[] CommitmentStates = ["active", "completed", "cancelled"];

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));
    private readonly OperationStore operations = operations ?? throw new ArgumentNullException(nameof(operations));
    private readonly AuditStore audit = audit ?? throw new ArgumentNullException(nameof(audit));

    public static MaintenanceInput? Normalize(MaintenanceInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var description = input.Description?.Trim();
        if (input.VehicleId is not { } vehicle || vehicle == Guid.Empty ||
            input.Kind is null || !MaintenanceKinds.Contains(input.Kind, StringComparer.Ordinal) ||
            description is not { Length: >= 1 and <= 500 } ||
            input.CompletedOn is null ||
            input.OdometerKm is not (>= 0 and <= MaximumOdometerKm) ||
            input.AmountMinor is not (null or (>= 1 and <= MaximumAmountMinor)) ||
            input.PlanId == Guid.Empty)
        {
            return null;
        }

        return input with { Description = description };
    }

    /// <summary>Plano (kind null) ou compromisso (kind obrigatório): limite, recorrência com o limite correspondente.</summary>
    public static ScheduleInput? Normalize(ScheduleInput input, bool commitment)
    {
        ArgumentNullException.ThrowIfNull(input);
        var title = input.Title?.Trim();
        var kindValid = commitment ? input.Kind is not null && CommitmentKinds.Contains(input.Kind, StringComparer.Ordinal) : input.Kind is null;
        var states = commitment ? CommitmentStates : PlanStates;
        if (input.VehicleId is not { } vehicle || vehicle == Guid.Empty ||
            title is not { Length: >= 1 and <= 200 } ||
            !kindValid ||
            (input.DueOn is null && input.DueKm is null) ||
            input.DueKm is not (null or (>= 0 and <= MaximumOdometerKm)) ||
            input.IntervalMonths is not (null or (>= 1 and <= 120)) ||
            input.IntervalKm is not (null or (>= 1 and <= 1_000_000)) ||
            (input.IntervalMonths is not null && input.DueOn is null) ||
            (input.IntervalKm is not null && input.DueKm is null) ||
            input.State is null || !states.Contains(input.State, StringComparer.Ordinal))
        {
            return null;
        }

        return input with { Title = title };
    }

    public static CompletionInput? Normalize(CompletionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.CompletedOn is null || input.OdometerKm is not (>= 0 and <= MaximumOdometerKm) ? null : input;
    }

    /// <summary>Próximos limites a partir de uma conclusão; null quando não há recorrência (ciclo encerrado).</summary>
    public static (DateOnly? DueOn, int? DueKm)? NextCycle(int? intervalMonths, int? intervalKm, DateOnly completedOn, int odometerKm)
    {
        if (intervalMonths is null && intervalKm is null)
        {
            return null;
        }

        return (
            intervalMonths is { } months ? completedOn.AddMonths(months) : null,
            intervalKm is { } km ? Math.Min(MaximumOdometerKm, odometerKm + km) : null);
    }

    // ---------------------------------------------------------------- manutenção

    public async Task<StoreResult<OperationResult>> CreateMaintenanceAsync(Guid actorId, Guid garageId, Guid key, MaintenanceInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return StoreResults.Fail<OperationResult>(StoreStatus.BadRequest);
        }

        return await RunCreateAsync(actorId, garageId, key, "createMaintenance", normalized, async (connection, transaction, token) =>
        {
            await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            PlanRecord? plan = null;
            if (normalized.PlanId is { } planId)
            {
                plan = await FindPlanAsync(connection, transaction, garageId, planId, forUpdate: true, token);
                if (plan is null || plan.State != "active" || plan.VehicleId != normalized.VehicleId)
                {
                    throw new Rejection(StoreStatus.Unprocessable);
                }
            }

            var id = Guid.CreateVersion7();
            Guid? expenseId = null;
            if (normalized.AmountMinor is { } amount)
            {
                expenseId = await InsertExpenseAsync(connection, transaction, garageId, id, normalized.VehicleId!.Value, normalized.CompletedOn!.Value, normalized.Description!, amount, actorId, token);
                await audit.AppendAsync(connection, transaction, garageId, actorId, "createExpense", expenseId.Value.ToString("D"), ExpenseFields, traceId, token);
            }

            var record = new MaintenanceRecord(id, garageId, normalized.VehicleId!.Value, normalized.Kind!, normalized.Description!, normalized.CompletedOn!.Value, normalized.OdometerKm!.Value,
                normalized.AmountMinor, normalized.PlanId, expenseId, expenseId is null ? null : normalized.CompletedOn, 1);
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO garagemotor.maintenance
                    (maintenance_id, garage_id, vehicle_id, kind, description, completed_on, odometer_km, plan_id, expense_id, expense_date, created_by_user_id, changed_by_user_id)
                VALUES (@id, @g, @v, @kind, @description, @completed_on, @odometer, @plan, @expense, @expense_date, @actor, @actor)
                """,
                connection,
                transaction))
            {
                AddMaintenanceParameters(insert, record);
                insert.Parameters.AddWithValue("actor", actorId);
                await insert.ExecuteNonQueryAsync(token);
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "createMaintenance", id.ToString("D"), MaintenanceFields, traceId, token);
            if (plan is not null)
            {
                await AdvancePlanAsync(connection, transaction, plan, record.CompletedOn, record.OdometerKm, actorId, traceId, token);
            }

            return new OperationResponse(201, id, 1, GarageResources.ETag(1), Serialize(record), garageId);
        }, cancellationToken);
    }

    public Task<StoreResult<MaintenanceRecord>> UpdateMaintenanceAsync(Guid actorId, Guid garageId, Guid id, long expectedVersion, MaintenanceInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return Task.FromResult(StoreResults.Fail<MaintenanceRecord>(StoreStatus.BadRequest));
        }

        return RunWriteAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var existing = await FindMaintenanceAsync(connection, transaction, garageId, id, forUpdate: true, token) ?? throw new Rejection(StoreStatus.NotFound);
            if (existing.Version != expectedVersion)
            {
                throw new Rejection(StoreStatus.Conflict);
            }

            // O plano da conclusão não muda; com plano, o veículo também não.
            if (normalized.PlanId != existing.PlanId || (existing.PlanId is not null && normalized.VehicleId != existing.VehicleId))
            {
                throw new Rejection(StoreStatus.Unprocessable);
            }

            if (normalized.VehicleId != existing.VehicleId)
            {
                await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            }

            // A manutenção muda primeiro, com o vínculo adiado; depois a despesa (criada, corrigida ou anulada).
            await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL DEFERRED", token);
            var newExpenseId = existing.ExpenseId is null && normalized.AmountMinor is not null ? Guid.CreateVersion7() : (Guid?)null;
            var (expenseId, expenseDate) = normalized.AmountMinor is null
                ? ((Guid?)null, (DateOnly?)null)
                : (existing.ExpenseId ?? newExpenseId, normalized.CompletedOn);
            var updated = new MaintenanceRecord(id, garageId, normalized.VehicleId!.Value, normalized.Kind!, normalized.Description!, normalized.CompletedOn!.Value, normalized.OdometerKm!.Value,
                normalized.AmountMinor, existing.PlanId, expenseId, expenseDate, existing.Version + 1);
            await using (var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.maintenance
                SET vehicle_id = @v, kind = @kind, description = @description, completed_on = @completed_on, odometer_km = @odometer,
                    expense_id = @expense, expense_date = @expense_date, changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @g AND maintenance_id = @id AND version = @expected
                """,
                connection,
                transaction))
            {
                AddMaintenanceParameters(command, updated);
                command.Parameters.AddWithValue("actor", actorId);
                command.Parameters.AddWithValue("expected", expectedVersion);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new Rejection(StoreStatus.Conflict);
                }
            }

            await ReconcileExpenseAsync(connection, transaction, existing, normalized, newExpenseId, actorId, traceId, token);
            await ExecuteAsync(connection, transaction, "SET CONSTRAINTS ALL IMMEDIATE", token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "updateMaintenance", id.ToString("D"), ChangedFields(existing, updated), traceId, token);

            // Corrigir a conclusão mais recente do plano recalcula o próximo ciclo a partir dela.
            if (existing.PlanId is { } planId && await IsLatestForPlanAsync(connection, transaction, garageId, planId, id, token))
            {
                var plan = await FindPlanAsync(connection, transaction, garageId, planId, forUpdate: true, token);
                if (plan is not null && plan.State == "active" && NextCycle(plan.IntervalMonths, plan.IntervalKm, updated.CompletedOn, updated.OdometerKm) is { } next)
                {
                    await SetPlanDueAsync(connection, transaction, plan, next.DueOn, next.DueKm, plan.State, actorId, traceId, token);
                }
            }

            return updated;
        }, cancellationToken);
    }

    public Task<StoreResult<Page<MaintenanceRecord>>> ListMaintenanceAsync(Guid actorId, Guid garageId, int limit, PageCursor? after, CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {MaintenanceColumns}
                FROM garagemotor.maintenance m
                LEFT JOIN garagemotor.expenses e ON e.garage_id = m.garage_id AND e.expense_id = m.expense_id AND e.spent_on = m.expense_date
                WHERE m.garage_id = @g AND (@after_on IS NULL OR (m.completed_on, m.maintenance_id) < (@after_on, @after_id))
                ORDER BY m.completed_on DESC, m.maintenance_id DESC
                LIMIT @limit
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            AddCursor(command, after);
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = await ReadAllAsync(command, ReadMaintenance, token);
            var page = rows.Take(size).ToList();
            return StoreResults.Ok(new Page<MaintenanceRecord>(page, rows.Count > size ? Cursor(page[^1].CompletedOn, page[^1].Id) : null));
        }, cancellationToken);

    // ---------------------------------------------------------------- planos

    public async Task<StoreResult<OperationResult>> CreatePlanAsync(Guid actorId, Guid garageId, Guid key, ScheduleInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, commitment: false);
        if (normalized is null)
        {
            return StoreResults.Fail<OperationResult>(StoreStatus.BadRequest);
        }

        return await RunCreateAsync(actorId, garageId, key, "createPlan", normalized, async (connection, transaction, token) =>
        {
            await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            var plan = new PlanRecord(Guid.CreateVersion7(), garageId, normalized.VehicleId!.Value, normalized.Title!, normalized.DueOn, normalized.DueKm, normalized.IntervalMonths, normalized.IntervalKm, normalized.State!, 1);
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO garagemotor.maintenance_plans (plan_id, garage_id, vehicle_id, title, due_on, due_km, interval_months, interval_km, state, created_by_user_id, changed_by_user_id)
                VALUES (@id, @g, @v, @title, @due_on, @due_km, @months, @km, @state, @actor, @actor)
                """,
                connection,
                transaction))
            {
                AddPlanParameters(insert, plan);
                insert.Parameters.AddWithValue("actor", actorId);
                await insert.ExecuteNonQueryAsync(token);
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "createPlan", plan.Id.ToString("D"), ScheduleFields, traceId, token);
            return new OperationResponse(201, plan.Id, 1, GarageResources.ETag(1), Serialize(plan), garageId);
        }, cancellationToken);
    }

    public Task<StoreResult<PlanRecord>> UpdatePlanAsync(Guid actorId, Guid garageId, Guid id, long expectedVersion, ScheduleInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, commitment: false);
        if (normalized is null)
        {
            return Task.FromResult(StoreResults.Fail<PlanRecord>(StoreStatus.BadRequest));
        }

        return RunWriteAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var existing = await FindPlanAsync(connection, transaction, garageId, id, forUpdate: true, token) ?? throw new Rejection(StoreStatus.NotFound);
            if (existing.Version != expectedVersion)
            {
                throw new Rejection(StoreStatus.Conflict);
            }

            if (normalized.VehicleId != existing.VehicleId)
            {
                await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            }

            var updated = new PlanRecord(id, garageId, normalized.VehicleId!.Value, normalized.Title!, normalized.DueOn, normalized.DueKm, normalized.IntervalMonths, normalized.IntervalKm, normalized.State!, existing.Version + 1);
            await using (var command = new NpgsqlCommand(
                """
                UPDATE garagemotor.maintenance_plans
                SET vehicle_id = @v, title = @title, due_on = @due_on, due_km = @due_km, interval_months = @months, interval_km = @km, state = @state,
                    changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @g AND plan_id = @id AND version = @expected
                """,
                connection,
                transaction))
            {
                AddPlanParameters(command, updated);
                command.Parameters.AddWithValue("actor", actorId);
                command.Parameters.AddWithValue("expected", expectedVersion);
                if (await command.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new Rejection(StoreStatus.Conflict);
                }
            }

            await audit.AppendAsync(connection, transaction, garageId, actorId, "updatePlan", id.ToString("D"), ChangedFields(existing, updated), traceId, token);
            return updated;
        }, cancellationToken);
    }

    public Task<StoreResult<Page<PlanRecord>>> ListPlansAsync(Guid actorId, Guid garageId, int limit, PageCursor? after, CancellationToken cancellationToken = default) =>
        ListByIdAsync(actorId, garageId, $"SELECT {PlanColumns} FROM garagemotor.maintenance_plans", "plan_id", ReadPlan, plan => plan.Id, limit, after, cancellationToken);

    // ---------------------------------------------------------------- compromissos

    public async Task<StoreResult<OperationResult>> CreateCommitmentAsync(Guid actorId, Guid garageId, Guid key, ScheduleInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, commitment: true);
        if (normalized is null || normalized.State == "completed")
        {
            // Concluir é pela operação de conclusão, que registra data e odômetro.
            return StoreResults.Fail<OperationResult>(normalized is null ? StoreStatus.BadRequest : StoreStatus.Unprocessable);
        }

        return await RunCreateAsync(actorId, garageId, key, "createCommitment", normalized, async (connection, transaction, token) =>
        {
            await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            var commitment = new CommitmentRecord(Guid.CreateVersion7(), garageId, normalized.VehicleId!.Value, normalized.Title!, normalized.Kind!, normalized.DueOn, normalized.DueKm,
                normalized.IntervalMonths, normalized.IntervalKm, null, null, normalized.State!, 1);
            await InsertCommitmentAsync(connection, transaction, commitment, null, actorId, token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "createCommitment", commitment.Id.ToString("D"), CommitmentFields, traceId, token);
            return new OperationResponse(201, commitment.Id, 1, GarageResources.ETag(1), Serialize(commitment), garageId);
        }, cancellationToken);
    }

    public Task<StoreResult<CommitmentRecord>> UpdateCommitmentAsync(Guid actorId, Guid garageId, Guid id, long expectedVersion, ScheduleInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input, commitment: true);
        if (normalized is null)
        {
            return Task.FromResult(StoreResults.Fail<CommitmentRecord>(StoreStatus.BadRequest));
        }

        return RunWriteAsync(actorId, garageId, async (connection, transaction, token) =>
        {
            var existing = await FindCommitmentAsync(connection, transaction, garageId, id, forUpdate: true, token) ?? throw new Rejection(StoreStatus.NotFound);
            if (existing.Version != expectedVersion || existing.State != "active")
            {
                throw new Rejection(StoreStatus.Conflict);
            }

            if (normalized.State == "completed")
            {
                throw new Rejection(StoreStatus.Unprocessable);
            }

            if (normalized.VehicleId != existing.VehicleId)
            {
                await RequireActiveVehicleAsync(connection, transaction, garageId, normalized.VehicleId!.Value, token);
            }

            var updated = existing with
            {
                VehicleId = normalized.VehicleId!.Value,
                Title = normalized.Title!,
                Kind = normalized.Kind!,
                DueOn = normalized.DueOn,
                DueKm = normalized.DueKm,
                IntervalMonths = normalized.IntervalMonths,
                IntervalKm = normalized.IntervalKm,
                State = normalized.State!,
                Version = existing.Version + 1,
            };
            await UpdateCommitmentRowAsync(connection, transaction, updated, expectedVersion, actorId, token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "updateCommitment", id.ToString("D"), ChangedFields(existing, updated), traceId, token);
            return updated;
        }, cancellationToken);
    }

    /// <summary>Conclusão idempotente: a versão é conferida na primeira execução; o replay devolve o resultado original.</summary>
    public async Task<StoreResult<OperationResult>> CompleteCommitmentAsync(Guid actorId, Guid garageId, Guid id, long expectedVersion, Guid key, CompletionInput input, string? traceId = null, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(input);
        if (normalized is null)
        {
            return StoreResults.Fail<OperationResult>(StoreStatus.BadRequest);
        }

        var request = new { commitmentId = id, normalized.CompletedOn, normalized.OdometerKm };
        return await RunCreateAsync(actorId, garageId, key, "completeCommitment", request, async (connection, transaction, token) =>
        {
            var existing = await FindCommitmentAsync(connection, transaction, garageId, id, forUpdate: true, token) ?? throw new Rejection(StoreStatus.NotFound);
            if (existing.Version != expectedVersion || existing.State != "active")
            {
                throw new Rejection(StoreStatus.Conflict);
            }

            var completed = existing with { CompletedOn = normalized.CompletedOn, CompletedKm = normalized.OdometerKm, State = "completed", Version = existing.Version + 1 };
            await UpdateCommitmentRowAsync(connection, transaction, completed, expectedVersion, actorId, token);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "completeCommitment", id.ToString("D"), CompletionFields, traceId, token);
            if (NextCycle(existing.IntervalMonths, existing.IntervalKm, normalized.CompletedOn!.Value, normalized.OdometerKm!.Value) is { } next)
            {
                var cycle = existing with { Id = Guid.CreateVersion7(), DueOn = next.DueOn, DueKm = next.DueKm, CompletedOn = null, CompletedKm = null, State = "active", Version = 1 };
                await InsertCommitmentAsync(connection, transaction, cycle, existing.Id, actorId, token);
                await audit.AppendAsync(connection, transaction, garageId, actorId, "createCommitment", cycle.Id.ToString("D"), CommitmentFields, traceId, token);
            }

            return new OperationResponse(200, id, completed.Version, GarageResources.ETag(completed.Version), Serialize(completed), garageId);
        }, cancellationToken);
    }

    public Task<StoreResult<Page<CommitmentRecord>>> ListCommitmentsAsync(Guid actorId, Guid garageId, int limit, PageCursor? after, CancellationToken cancellationToken = default) =>
        ListByIdAsync(actorId, garageId, $"SELECT {CommitmentColumns} FROM garagemotor.commitments", "commitment_id", ReadCommitment, commitment => commitment.Id, limit, after, cancellationToken);

    /// <summary>Listagem em ordem de criação (ids v7), com cursor pelo id e vinculado à garagem pela camada HTTP.</summary>
    private Task<StoreResult<Page<T>>> ListByIdAsync<T>(Guid actorId, Guid garageId, string select, string idColumn, Func<NpgsqlDataReader, T> read, Func<T, Guid> idOf, int limit, PageCursor? after, CancellationToken cancellationToken) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var size = Math.Clamp(limit, 1, GarageStore.MaximumPageSize);
            await using var command = new NpgsqlCommand(
                $"{select} WHERE garage_id = @g AND (@after_id IS NULL OR {idColumn} > @after_id) ORDER BY {idColumn} LIMIT @limit",
                connection,
                transaction);
            command.Parameters.AddWithValue("g", garageId);
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Id });
            command.Parameters.AddWithValue("limit", size + 1);
            var rows = await ReadAllAsync(command, read, token);
            var page = rows.Take(size).ToList();
            return StoreResults.Ok(new Page<T>(page, rows.Count > size ? new PageCursor(DateTime.UnixEpoch, idOf(page[^1])) : null));
        }, cancellationToken);

    // ---------------------------------------------------------------- leitura para lembretes

    /// <summary>Planos e compromissos de toda a garagem, para os lembretes, na transação de quem consulta.</summary>
    public static async Task<(IReadOnlyList<PlanRecord> Plans, IReadOnlyList<CommitmentRecord> Commitments)> ListSchedulesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var plans = new NpgsqlCommand($"SELECT {PlanColumns} FROM garagemotor.maintenance_plans WHERE garage_id = @g", connection, transaction);
        plans.Parameters.AddWithValue("g", garageId);
        var planRows = await ReadAllAsync(plans, ReadPlan, cancellationToken);
        await using var commitments = new NpgsqlCommand($"SELECT {CommitmentColumns} FROM garagemotor.commitments WHERE garage_id = @g", connection, transaction);
        commitments.Parameters.AddWithValue("g", garageId);
        var commitmentRows = await ReadAllAsync(commitments, ReadCommitment, cancellationToken);
        return (planRows, commitmentRows);
    }

    // ---------------------------------------------------------------- serialização

    public static string Serialize(MaintenanceRecord record) => JsonSerializer.Serialize(
        new
        {
            id = record.Id,
            version = record.Version,
            kind = "maintenance",
            attributes = new
            {
                vehicleId = record.VehicleId,
                kind = record.Kind,
                description = record.Description,
                completedOn = Iso(record.CompletedOn),
                odometerKm = record.OdometerKm,
                amountMinor = record.AmountMinor,
                planId = record.PlanId,
                expenseId = record.ExpenseId,
                expenseDate = record.ExpenseDate is { } date ? Iso(date) : null,
            },
        },
        JsonOptions);

    public static string Serialize(PlanRecord plan) => JsonSerializer.Serialize(
        new
        {
            id = plan.Id,
            version = plan.Version,
            kind = "plan",
            attributes = new
            {
                vehicleId = plan.VehicleId,
                title = plan.Title,
                dueOn = plan.DueOn is { } date ? Iso(date) : null,
                dueKm = plan.DueKm,
                intervalMonths = plan.IntervalMonths,
                intervalKm = plan.IntervalKm,
                state = plan.State,
            },
        },
        JsonOptions);

    public static string Serialize(CommitmentRecord commitment) => JsonSerializer.Serialize(
        new
        {
            id = commitment.Id,
            version = commitment.Version,
            kind = "commitment",
            attributes = new
            {
                vehicleId = commitment.VehicleId,
                title = commitment.Title,
                kind = commitment.Kind,
                dueOn = commitment.DueOn is { } date ? Iso(date) : null,
                dueKm = commitment.DueKm,
                intervalMonths = commitment.IntervalMonths,
                intervalKm = commitment.IntervalKm,
                completedOn = commitment.CompletedOn is { } completed ? Iso(completed) : null,
                completedKm = commitment.CompletedKm,
                state = commitment.State,
            },
        },
        JsonOptions);

    public static IReadOnlyList<string> ChangedFields(MaintenanceRecord before, MaintenanceRecord after) => Changed(
        ("amountMinor", before.AmountMinor != after.AmountMinor),
        ("completedOn", before.CompletedOn != after.CompletedOn),
        ("description", before.Description != after.Description),
        ("kind", before.Kind != after.Kind),
        ("odometerKm", before.OdometerKm != after.OdometerKm),
        ("vehicleId", before.VehicleId != after.VehicleId));

    public static IReadOnlyList<string> ChangedFields(PlanRecord before, PlanRecord after) => Changed(
        ("dueKm", before.DueKm != after.DueKm),
        ("dueOn", before.DueOn != after.DueOn),
        ("intervalKm", before.IntervalKm != after.IntervalKm),
        ("intervalMonths", before.IntervalMonths != after.IntervalMonths),
        ("state", before.State != after.State),
        ("title", before.Title != after.Title),
        ("vehicleId", before.VehicleId != after.VehicleId));

    public static IReadOnlyList<string> ChangedFields(CommitmentRecord before, CommitmentRecord after) => Changed(
        ("dueKm", before.DueKm != after.DueKm),
        ("dueOn", before.DueOn != after.DueOn),
        ("intervalKm", before.IntervalKm != after.IntervalKm),
        ("intervalMonths", before.IntervalMonths != after.IntervalMonths),
        ("kind", before.Kind != after.Kind),
        ("state", before.State != after.State),
        ("title", before.Title != after.Title),
        ("vehicleId", before.VehicleId != after.VehicleId));

    // ---------------------------------------------------------------- internos

    private const string MaintenanceColumns =
        "m.maintenance_id, m.garage_id, m.vehicle_id, m.kind, m.description, m.completed_on, m.odometer_km, e.amount_minor, m.plan_id, m.expense_id, m.expense_date, m.version";

    private const string PlanColumns = "plan_id, garage_id, vehicle_id, title, due_on, due_km, interval_months, interval_km, state, version";

    private const string CommitmentColumns =
        "commitment_id, garage_id, vehicle_id, title, kind, due_on, due_km, interval_months, interval_km, completed_on, completed_km, state, version";

    private static readonly string[] MaintenanceFields = ["amountMinor", "completedOn", "description", "kind", "odometerKm", "planId", "vehicleId"];
    private static readonly string[] ScheduleFields = ["dueKm", "dueOn", "intervalKm", "intervalMonths", "state", "title", "vehicleId"];
    private static readonly string[] CommitmentFields = ["dueKm", "dueOn", "intervalKm", "intervalMonths", "kind", "state", "title", "vehicleId"];
    private static readonly string[] CompletionFields = ["completedKm", "completedOn", "state"];
    private static readonly string[] ExpenseFields = ["amountMinor", "category", "description", "spentOn", "vehicleId"];

    private static IReadOnlyList<string> Changed(params (string Name, bool Changed)[] fields) =>
        [.. fields.Where(field => field.Changed).Select(field => field.Name)];

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool CanWrite(GarageRole? role) => role is GarageRole.Owner or GarageRole.Editor;

    private static PageCursor Cursor(DateOnly date, Guid id) => new(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), id);

    /// <summary>Criação idempotente com papel conferido antes do recibo e dentro da operação; recusas não deixam recibo.</summary>
    private async Task<StoreResult<OperationResult>> RunCreateAsync<TRequest>(
        Guid actorId,
        Guid garageId,
        Guid key,
        string operationName,
        TRequest request,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<OperationResponse>> create,
        CancellationToken cancellationToken)
    {
        var access = await garages.ExecuteAsMemberAsync(actorId, garageId, (_, _, role, _) =>
            Task.FromResult(CanWrite(role) ? StoreResults.Ok(true) : StoreResults.Fail<bool>(StoreStatus.Forbidden)),
            cancellationToken);
        if (!access.IsOk)
        {
            return StoreResults.Fail<OperationResult>(access.Status);
        }

        try
        {
            var result = await operations.ExecuteAsync(
                actorId,
                key,
                operationName,
                new OperationScope(OperationScopeKind.Garage, garageId, garageId),
                JsonSerializer.SerializeToElement(request, JsonOptions),
                async (connection, transaction, token) =>
                {
                    if (!CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)))
                    {
                        throw new Rejection(StoreStatus.Forbidden);
                    }

                    if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
                    {
                        throw new Rejection(StoreStatus.Unprocessable);
                    }

                    return await create(connection, transaction, token);
                },
                async (connection, transaction, _, token) =>
                    CanWrite(await GarageStore.FindActiveRoleAsync(connection, transaction, garageId, actorId, token)),
                cancellationToken);
            return result.Response.StatusCode switch
            {
                409 => StoreResults.Fail<OperationResult>(StoreStatus.Conflict),
                404 => StoreResults.Fail<OperationResult>(StoreStatus.NotFound),
                _ => StoreResults.Ok(result),
            };
        }
        catch (Rejection rejection)
        {
            return StoreResults.Fail<OperationResult>(rejection.Status);
        }
    }

    private async Task<StoreResult<T>> RunWriteAsync<T>(Guid actorId, Guid garageId, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<T>> write, CancellationToken cancellationToken)
    {
        try
        {
            return await garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
            {
                if (!CanWrite(role))
                {
                    return StoreResults.Fail<T>(StoreStatus.Forbidden);
                }

                if (!await IsGarageActiveAsync(connection, transaction, garageId, token))
                {
                    return StoreResults.Fail<T>(StoreStatus.Unprocessable);
                }

                return StoreResults.Ok(await write(connection, transaction, token));
            }, cancellationToken);
        }
        catch (Rejection rejection)
        {
            return StoreResults.Fail<T>(rejection.Status);
        }
    }

    private static async Task RequireActiveVehicleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid vehicleId, CancellationToken cancellationToken)
    {
        if (await VehicleStore.RequireActiveVehicleAsync(connection, transaction, garageId, vehicleId, cancellationToken) != VehicleAvailability.Active)
        {
            throw new Rejection(StoreStatus.Unprocessable);
        }
    }

    private async Task AdvancePlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PlanRecord plan, DateOnly completedOn, int odometerKm, Guid actorId, string? traceId, CancellationToken cancellationToken)
    {
        // Sem recorrência o ciclo se encerra (limites guardados como histórico); com recorrência, cada limite avança ou deixa de valer.
        var (dueOn, dueKm, state) = NextCycle(plan.IntervalMonths, plan.IntervalKm, completedOn, odometerKm) is { } next
            ? (next.DueOn, next.DueKm, plan.State)
            : (plan.DueOn, plan.DueKm, "completed");
        await SetPlanDueAsync(connection, transaction, plan, dueOn, dueKm, state, actorId, traceId, cancellationToken);
    }

    private async Task SetPlanDueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PlanRecord plan, DateOnly? dueOn, int? dueKm, string state, Guid actorId, string? traceId, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(
            """
            UPDATE garagemotor.maintenance_plans
            SET due_on = @due_on, due_km = @due_km, state = @state, changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
            WHERE garage_id = @g AND plan_id = @id
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("g", plan.GarageId);
            command.Parameters.AddWithValue("id", plan.Id);
            command.Parameters.Add(new NpgsqlParameter("due_on", NpgsqlDbType.Date) { Value = (object?)dueOn ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("due_km", NpgsqlDbType.Integer) { Value = (object?)dueKm ?? DBNull.Value });
            command.Parameters.AddWithValue("state", state);
            command.Parameters.AddWithValue("actor", actorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var changed = ChangedFields(plan, plan with { DueOn = dueOn, DueKm = dueKm, State = state });
        await audit.AppendAsync(connection, transaction, plan.GarageId, actorId, "updatePlan", plan.Id.ToString("D"), changed, traceId, cancellationToken);
    }

    private static async Task<bool> IsLatestForPlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid planId, Guid maintenanceId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT maintenance_id FROM garagemotor.maintenance
            WHERE garage_id = @g AND plan_id = @p
            ORDER BY completed_on DESC, odometer_km DESC, maintenance_id DESC
            LIMIT 1
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("p", planId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid latest && latest == maintenanceId;
    }

    /// <summary>Despesa do custo: cria, corrige ou anula conforme o valor novo; devolve o vínculo resultante.</summary>
    private async Task ReconcileExpenseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRecord existing,
        MaintenanceInput updated,
        Guid? newExpenseId,
        Guid actorId,
        string? traceId,
        CancellationToken cancellationToken)
    {
        var garageId = existing.GarageId;
        if (existing.ExpenseId is { } expenseId && updated.AmountMinor is null)
        {
            await using var voiding = new NpgsqlCommand(
                """
                UPDATE garagemotor.expenses SET state = 'voided', changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
                WHERE garage_id = @g AND expense_id = @e AND spent_on = @d AND origin = 'maintenance' AND origin_id = @m AND state = 'active'
                """,
                connection,
                transaction);
            AddExpenseKey(voiding, garageId, expenseId, existing.ExpenseDate!.Value, existing.Id, actorId);
            await voiding.ExecuteNonQueryAsync(cancellationToken);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "voidExpense", expenseId.ToString("D"), ["state"], traceId, cancellationToken);
            return;
        }

        if (newExpenseId is { } created && updated.AmountMinor is { } amount)
        {
            await InsertExpenseAsync(connection, transaction, garageId, existing.Id, updated.VehicleId!.Value, updated.CompletedOn!.Value, updated.Description!, amount, actorId, cancellationToken, created);
            await audit.AppendAsync(connection, transaction, garageId, actorId, "createExpense", created.ToString("D"), ExpenseFields, traceId, cancellationToken);
            return;
        }

        if (existing.ExpenseId is { } linked)
        {
            var changes = Changed(
                ("amountMinor", existing.AmountMinor != updated.AmountMinor),
                ("description", existing.Description != updated.Description),
                ("spentOn", existing.CompletedOn != updated.CompletedOn),
                ("vehicleId", existing.VehicleId != updated.VehicleId));
            if (changes.Count > 0)
            {
                await using var correcting = new NpgsqlCommand(
                    """
                    UPDATE garagemotor.expenses
                    SET vehicle_id = @v, spent_on = @spent_on, description = @description, amount_minor = @amount,
                        changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
                    WHERE garage_id = @g AND expense_id = @e AND spent_on = @d AND origin = 'maintenance' AND origin_id = @m AND state = 'active'
                    """,
                    connection,
                    transaction);
                AddExpenseKey(correcting, garageId, linked, existing.ExpenseDate!.Value, existing.Id, actorId);
                correcting.Parameters.AddWithValue("v", updated.VehicleId!.Value);
                correcting.Parameters.Add(new NpgsqlParameter("spent_on", NpgsqlDbType.Date) { Value = updated.CompletedOn!.Value });
                correcting.Parameters.AddWithValue("description", updated.Description!);
                correcting.Parameters.AddWithValue("amount", updated.AmountMinor!.Value);
                await correcting.ExecuteNonQueryAsync(cancellationToken);
                await audit.AppendAsync(connection, transaction, garageId, actorId, "updateExpense", linked.ToString("D"), changes, traceId, cancellationToken);
            }
        }
    }

    private static void AddExpenseKey(NpgsqlCommand command, Guid garageId, Guid expenseId, DateOnly expenseDate, Guid maintenanceId, Guid actorId)
    {
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("e", expenseId);
        command.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Date) { Value = expenseDate });
        command.Parameters.AddWithValue("m", maintenanceId);
        command.Parameters.AddWithValue("actor", actorId);
    }

    private static async Task<Guid> InsertExpenseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid maintenanceId, Guid vehicleId, DateOnly spentOn, string description, long amount, Guid actorId, CancellationToken cancellationToken, Guid? id = null)
    {
        var expenseId = id ?? Guid.CreateVersion7();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO garagemotor.expenses
                (expense_id, garage_id, vehicle_id, spent_on, category, description, amount_minor, currency, origin, origin_id, state, created_by_user_id, changed_by_user_id)
            VALUES (@e, @g, @v, @spent_on, 'maintenance', @description, @amount, 'BRL', 'maintenance', @m, 'active', @actor, @actor)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("e", expenseId);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("v", vehicleId);
        command.Parameters.Add(new NpgsqlParameter("spent_on", NpgsqlDbType.Date) { Value = spentOn });
        command.Parameters.AddWithValue("description", description);
        command.Parameters.AddWithValue("amount", amount);
        command.Parameters.AddWithValue("m", maintenanceId);
        command.Parameters.AddWithValue("actor", actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return expenseId;
    }

    private static async Task InsertCommitmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CommitmentRecord commitment, Guid? previous, Guid actorId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO garagemotor.commitments
                (commitment_id, garage_id, vehicle_id, title, kind, due_on, due_km, interval_months, interval_km, state, previous_commitment_id, created_by_user_id, changed_by_user_id)
            VALUES (@id, @g, @v, @title, @kind, @due_on, @due_km, @months, @km, @state, @previous, @actor, @actor)
            """,
            connection,
            transaction);
        AddCommitmentParameters(command, commitment);
        command.Parameters.Add(new NpgsqlParameter("previous", NpgsqlDbType.Uuid) { Value = (object?)previous ?? DBNull.Value });
        command.Parameters.AddWithValue("actor", actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateCommitmentRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CommitmentRecord commitment, long expectedVersion, Guid actorId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE garagemotor.commitments
            SET vehicle_id = @v, title = @title, kind = @kind, due_on = @due_on, due_km = @due_km, interval_months = @months, interval_km = @km,
                completed_on = @completed_on, completed_km = @completed_km, state = @state,
                changed_by_user_id = @actor, version = version + 1, changed_utc = clock_timestamp()
            WHERE garage_id = @g AND commitment_id = @id AND version = @expected
            """,
            connection,
            transaction);
        AddCommitmentParameters(command, commitment);
        command.Parameters.Add(new NpgsqlParameter("completed_on", NpgsqlDbType.Date) { Value = (object?)commitment.CompletedOn ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("completed_km", NpgsqlDbType.Integer) { Value = (object?)commitment.CompletedKm ?? DBNull.Value });
        command.Parameters.AddWithValue("actor", actorId);
        command.Parameters.AddWithValue("expected", expectedVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new Rejection(StoreStatus.Conflict);
        }
    }

    private static void AddMaintenanceParameters(NpgsqlCommand command, MaintenanceRecord record)
    {
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("g", record.GarageId);
        command.Parameters.AddWithValue("v", record.VehicleId);
        command.Parameters.AddWithValue("kind", record.Kind);
        command.Parameters.AddWithValue("description", record.Description);
        command.Parameters.Add(new NpgsqlParameter("completed_on", NpgsqlDbType.Date) { Value = record.CompletedOn });
        command.Parameters.AddWithValue("odometer", record.OdometerKm);
        command.Parameters.Add(new NpgsqlParameter("plan", NpgsqlDbType.Uuid) { Value = (object?)record.PlanId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("expense", NpgsqlDbType.Uuid) { Value = (object?)record.ExpenseId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("expense_date", NpgsqlDbType.Date) { Value = (object?)record.ExpenseDate ?? DBNull.Value });
    }

    private static void AddPlanParameters(NpgsqlCommand command, PlanRecord plan)
    {
        command.Parameters.AddWithValue("id", plan.Id);
        command.Parameters.AddWithValue("g", plan.GarageId);
        command.Parameters.AddWithValue("v", plan.VehicleId);
        command.Parameters.AddWithValue("title", plan.Title);
        command.Parameters.Add(new NpgsqlParameter("due_on", NpgsqlDbType.Date) { Value = (object?)plan.DueOn ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("due_km", NpgsqlDbType.Integer) { Value = (object?)plan.DueKm ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("months", NpgsqlDbType.Integer) { Value = (object?)plan.IntervalMonths ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("km", NpgsqlDbType.Integer) { Value = (object?)plan.IntervalKm ?? DBNull.Value });
        command.Parameters.AddWithValue("state", plan.State);
    }

    private static void AddCommitmentParameters(NpgsqlCommand command, CommitmentRecord commitment)
    {
        command.Parameters.AddWithValue("id", commitment.Id);
        command.Parameters.AddWithValue("g", commitment.GarageId);
        command.Parameters.AddWithValue("v", commitment.VehicleId);
        command.Parameters.AddWithValue("title", commitment.Title);
        command.Parameters.AddWithValue("kind", commitment.Kind);
        command.Parameters.Add(new NpgsqlParameter("due_on", NpgsqlDbType.Date) { Value = (object?)commitment.DueOn ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("due_km", NpgsqlDbType.Integer) { Value = (object?)commitment.DueKm ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("months", NpgsqlDbType.Integer) { Value = (object?)commitment.IntervalMonths ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("km", NpgsqlDbType.Integer) { Value = (object?)commitment.IntervalKm ?? DBNull.Value });
        command.Parameters.AddWithValue("state", commitment.State);
    }

    private static async Task<MaintenanceRecord?> FindMaintenanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {MaintenanceColumns}
            FROM garagemotor.maintenance m
            LEFT JOIN garagemotor.expenses e ON e.garage_id = m.garage_id AND e.expense_id = m.expense_id AND e.spent_on = m.expense_date
            WHERE m.garage_id = @g AND m.maintenance_id = @id
            """ + (forUpdate ? " FOR UPDATE OF m" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("id", id);
        return (await ReadAllAsync(command, ReadMaintenance, cancellationToken)).FirstOrDefault();
    }

    private static async Task<PlanRecord?> FindPlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {PlanColumns} FROM garagemotor.maintenance_plans WHERE garage_id = @g AND plan_id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("id", id);
        return (await ReadAllAsync(command, ReadPlan, cancellationToken)).FirstOrDefault();
    }

    private static async Task<CommitmentRecord?> FindCommitmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {CommitmentColumns} FROM garagemotor.commitments WHERE garage_id = @g AND commitment_id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty),
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        command.Parameters.AddWithValue("id", id);
        return (await ReadAllAsync(command, ReadCommitment, cancellationToken)).FirstOrDefault();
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

    private static async Task<List<T>> ReadAllAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private static DateOnly? NullableDate(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetFieldValue<DateOnly>(index);

    private static int? NullableInt(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);

    private static MaintenanceRecord ReadMaintenance(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateOnly>(5), reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9), NullableDate(reader, 10), reader.GetInt64(11));

    private static PlanRecord ReadPlan(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), NullableDate(reader, 4), NullableInt(reader, 5), NullableInt(reader, 6), NullableInt(reader, 7), reader.GetString(8), reader.GetInt64(9));

    private static CommitmentRecord ReadCommitment(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4), NullableDate(reader, 5), NullableInt(reader, 6), NullableInt(reader, 7), NullableInt(reader, 8),
        NullableDate(reader, 9), NullableInt(reader, 10), reader.GetString(11), reader.GetInt64(12));

    private sealed class Rejection(StoreStatus status) : Exception
    {
        public StoreStatus Status { get; } = status;
    }
}
