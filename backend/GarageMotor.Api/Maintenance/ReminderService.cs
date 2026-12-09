using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using Npgsql;

namespace GarageMotor.Api.Maintenance;

/// <summary>Leitura de odômetro usada no lembrete: a última registrada, com a data, sem estimativa.</summary>
public sealed record OdometerReading(DateOnly On, int Km);

public sealed record Reminder(
    Guid ReferenceId,
    long Version,
    string ReferenceKind,
    Guid VehicleId,
    string Title,
    DateOnly? DueOn,
    int? DueKm,
    OdometerReading? LastReading,
    string State);

/// <summary>
/// Lembretes in-app (FR-016/FR-017, T049): projeções calculadas de planos ativos e compromissos ativos ou concluídos,
/// sem tabela de previsão nem push. "Hoje" é a data no fuso da garagem. A última leitura do veículo é o registro ativo
/// mais recente por data (e odômetro) entre abastecimentos, recargas e manutenções. Vence pelo primeiro limite atingido;
/// fica próximo dentro de 30 dias ou 500 km; sem leitura, um limite só por km é desconhecido; fora da janela, não aparece.
/// </summary>
public sealed class ReminderService(GarageStore garages)
{
    public const int ProximityDays = 30;
    public const int ProximityKm = 500;

    private static readonly string[] StateOrder = ["due", "upcoming", "unknown", "completed"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));

    public Task<StoreResult<IReadOnlyList<Reminder>>> ListAsync(Guid actorId, Guid garageId, CancellationToken cancellationToken = default) =>
        garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            var today = await TodayAsync(connection, transaction, garageId, token);
            var readings = await LatestReadingsAsync(connection, transaction, garageId, token);
            var (plans, commitments) = await MaintenanceStore.ListSchedulesAsync(connection, transaction, garageId, token);
            var reminders = new List<Reminder>();
            foreach (var plan in plans.Where(plan => plan.State != "paused"))
            {
                var reading = readings.GetValueOrDefault(plan.VehicleId);
                var state = plan.State == "completed" ? "completed" : Classify(plan.DueOn, plan.DueKm, reading, today);
                if (state is not null)
                {
                    reminders.Add(new Reminder(plan.Id, plan.Version, "plan", plan.VehicleId, plan.Title, plan.DueOn, plan.DueKm, reading, state));
                }
            }

            foreach (var commitment in commitments.Where(commitment => commitment.State != "cancelled"))
            {
                var reading = readings.GetValueOrDefault(commitment.VehicleId);
                var state = commitment.State == "completed" ? "completed" : Classify(commitment.DueOn, commitment.DueKm, reading, today);
                if (state is not null)
                {
                    reminders.Add(new Reminder(commitment.Id, commitment.Version, "commitment", commitment.VehicleId, commitment.Title, commitment.DueOn, commitment.DueKm, reading, state));
                }
            }

            IReadOnlyList<Reminder> ordered =
            [
                .. reminders
                    .OrderBy(reminder => Array.IndexOf(StateOrder, reminder.State))
                    .ThenBy(reminder => reminder.DueOn ?? DateOnly.MaxValue)
                    .ThenBy(reminder => reminder.DueKm ?? int.MaxValue)
                    .ThenBy(reminder => reminder.Title, StringComparer.Ordinal)
                    .ThenBy(reminder => reminder.ReferenceId),
            ];
            return StoreResults.Ok(ordered);
        }, cancellationToken);

    /// <summary>Situação pelo primeiro limite atingido; null quando o item está fora da janela de proximidade.</summary>
    public static string? Classify(DateOnly? dueOn, int? dueKm, OdometerReading? reading, DateOnly today)
    {
        if ((dueOn is { } date && date <= today) || (dueKm is { } km && reading is not null && reading.Km >= km))
        {
            return "due";
        }

        if ((dueOn is { } soon && soon <= today.AddDays(ProximityDays)) ||
            (dueKm is { } near && reading is not null && near - reading.Km <= ProximityKm))
        {
            return "upcoming";
        }

        return dueOn is null && dueKm is not null && reading is null ? "unknown" : null;
    }

    public static string Serialize(Reminder reminder)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        return JsonSerializer.Serialize(
            new
            {
                id = reminder.ReferenceId,
                version = reminder.Version,
                kind = "reminder",
                attributes = new
                {
                    referenceId = reminder.ReferenceId,
                    referenceKind = reminder.ReferenceKind,
                    vehicleId = reminder.VehicleId,
                    title = reminder.Title,
                    dueOn = reminder.DueOn is { } dueOn ? Iso(dueOn) : null,
                    dueKm = reminder.DueKm,
                    lastReadingOn = reminder.LastReading is { } reading ? Iso(reading.On) : null,
                    lastReadingKm = reminder.LastReading?.Km,
                    state = reminder.State,
                },
            },
            JsonOptions);
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<DateOnly> TodayAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT (clock_timestamp() AT TIME ZONE timezone)::date FROM garagemotor.garages WHERE garage_id = @g",
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        return (DateOnly)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<Dictionary<Guid, OdometerReading>> LatestReadingsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid garageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT ON (vehicle_id) vehicle_id, read_on, km
            FROM (
                SELECT vehicle_id, occurred_on AS read_on, odometer_km AS km FROM garagemotor.fuel_records WHERE garage_id = @g AND state = 'active'
                UNION ALL
                SELECT vehicle_id, occurred_on, odometer_km FROM garagemotor.electric_charges WHERE garage_id = @g AND state = 'active'
                UNION ALL
                SELECT vehicle_id, completed_on, odometer_km FROM garagemotor.maintenance WHERE garage_id = @g
            ) readings
            ORDER BY vehicle_id, read_on DESC, km DESC
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("g", garageId);
        var readings = new Dictionary<Guid, OdometerReading>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            readings[reader.GetGuid(0)] = new OdometerReading(reader.GetFieldValue<DateOnly>(1), reader.GetInt32(2));
        }

        return readings;
    }
}
