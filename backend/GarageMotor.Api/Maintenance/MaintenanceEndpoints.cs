using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Maintenance;

/// <summary>
/// US4 (T049): manutenção, planos, compromissos, conclusão e lembretes, com membership revalidada por operação e no
/// replay, Idempotency-Key em toda criação e na conclusão, If-Match nas correções e na conclusão e recursos fechados.
/// Corpo estrito: tipos JSON exatos, datas ISO, UUID canônico, opcionais como null, sem propriedades desconhecidas.
/// </summary>
public static class MaintenanceEndpoints
{
    private const int MaximumBodyBytes = 16 * 1024;

    private static readonly HashSet<string> MaintenanceProperties = new(["vehicleId", "kind", "description", "completedOn", "odometerKm", "amountMinor", "planId"], StringComparer.Ordinal);
    private static readonly HashSet<string> PlanProperties = new(["vehicleId", "title", "dueOn", "dueKm", "intervalMonths", "intervalKm", "state"], StringComparer.Ordinal);
    private static readonly HashSet<string> CommitmentProperties = new(["vehicleId", "title", "kind", "dueOn", "dueKm", "intervalMonths", "intervalKm", "state"], StringComparer.Ordinal);
    private static readonly HashSet<string> CompletionProperties = new(["completedOn", "odometerKm"], StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapMaintenanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}");
        api.MapGet("/maintenance", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            ListAsync(context, garageId, (actor, limit, cursor) => store.ListMaintenanceAsync(actor, garageId, limit, cursor, token), MaintenanceStore.Serialize)).WithName("listMaintenance");
        api.MapPost("/maintenance", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            CreateAsync(context, ParseMaintenance, (actor, key, input) => store.CreateMaintenanceAsync(actor, garageId, key, input, context.TraceIdentifier, token), token)).WithName("createMaintenance");
        api.MapPut("/maintenance/{id:guid}", (HttpContext context, Guid garageId, Guid id, MaintenanceStore store, CancellationToken token) =>
            UpdateAsync(context, ParseMaintenance, (actor, version, input) => store.UpdateMaintenanceAsync(actor, garageId, id, version, input, context.TraceIdentifier, token), MaintenanceStore.Serialize, record => record.Version, token)).WithName("updateMaintenance");

        api.MapGet("/plans", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            ListAsync(context, garageId, (actor, limit, cursor) => store.ListPlansAsync(actor, garageId, limit, cursor, token), MaintenanceStore.Serialize)).WithName("listPlans");
        api.MapPost("/plans", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            CreateAsync(context, ParsePlan, (actor, key, input) => store.CreatePlanAsync(actor, garageId, key, input, context.TraceIdentifier, token), token)).WithName("createPlan");
        api.MapPut("/plans/{id:guid}", (HttpContext context, Guid garageId, Guid id, MaintenanceStore store, CancellationToken token) =>
            UpdateAsync(context, ParsePlan, (actor, version, input) => store.UpdatePlanAsync(actor, garageId, id, version, input, context.TraceIdentifier, token), MaintenanceStore.Serialize, plan => plan.Version, token)).WithName("updatePlan");

        api.MapGet("/commitments", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            ListAsync(context, garageId, (actor, limit, cursor) => store.ListCommitmentsAsync(actor, garageId, limit, cursor, token), MaintenanceStore.Serialize)).WithName("listCommitments");
        api.MapPost("/commitments", (HttpContext context, Guid garageId, MaintenanceStore store, CancellationToken token) =>
            CreateAsync(context, ParseCommitment, (actor, key, input) => store.CreateCommitmentAsync(actor, garageId, key, input, context.TraceIdentifier, token), token)).WithName("createCommitment");
        api.MapPut("/commitments/{id:guid}", (HttpContext context, Guid garageId, Guid id, MaintenanceStore store, CancellationToken token) =>
            UpdateAsync(context, ParseCommitment, (actor, version, input) => store.UpdateCommitmentAsync(actor, garageId, id, version, input, context.TraceIdentifier, token), MaintenanceStore.Serialize, commitment => commitment.Version, token)).WithName("updateCommitment");
        api.MapPost("/commitments/{id:guid}/completion", CompleteAsync).WithName("completeCommitment");

        api.MapGet("/reminders", ListRemindersAsync).WithName("listReminders");
        return endpoints;
    }

    private static async Task<IResult> ListAsync<T>(HttpContext context, Guid garageId, Func<Guid, int, PageCursor?, Task<StoreResult<Page<T>>>> list, Func<T, string> serialize)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await list(actor, limit, cursor);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateAsync<TInput>(HttpContext context, Func<JsonElement, TInput?> parse, Func<Guid, Guid, TInput, Task<StoreResult<Operations.OperationResult>>> create, CancellationToken cancellationToken)
        where TInput : class
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || await ReadAsync(context, parse, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await create(actor, key, input);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> UpdateAsync<TInput, TRecord>(HttpContext context, Func<JsonElement, TInput?> parse, Func<Guid, long, TInput, Task<StoreResult<TRecord>>> update, Func<TRecord, string> serialize, Func<TRecord, long> versionOf, CancellationToken cancellationToken)
        where TInput : class
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || await ReadAsync(context, parse, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await update(actor, version, input);
        return result.IsOk ? ResourceHttp.Resource(context, serialize(result.Value!), versionOf(result.Value!)) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CompleteAsync(HttpContext context, Guid garageId, Guid id, MaintenanceStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || !ResourceHttp.TryReadIfMatch(context, out var version) ||
            await ReadAsync(context, ParseCompletion, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CompleteCommitmentAsync(actor, garageId, id, version, key, input, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> ListRemindersAsync(HttpContext context, Guid garageId, ReminderService reminders, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await reminders.ListAsync(actor, garageId, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Select(ReminderService.Serialize), null)
            : ResourceHttp.Problem(context, result.Status);
    }

    public static MaintenanceInput? ParseMaintenance(JsonElement root)
    {
        Guid? vehicleId = null;
        Guid? planId = null;
        string? kind = null;
        string? description = null;
        DateOnly? completedOn = null;
        int? odometer = null;
        long? amount = null;
        return Read(root, MaintenanceProperties, (name, value) => name switch
        {
            "vehicleId" => TryUuid(value, out vehicleId),
            "planId" => value.ValueKind == JsonValueKind.Null || TryUuid(value, out planId),
            "kind" => TryString(value, out kind),
            "description" => TryString(value, out description),
            "completedOn" => TryDate(value, out completedOn),
            "odometerKm" => TryInt(value, out odometer),
            "amountMinor" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed) && Set(out amount, parsed),
            _ => false,
        })
            ? new MaintenanceInput(vehicleId, kind, description, completedOn, odometer, amount, planId)
            : null;
    }

    public static ScheduleInput? ParsePlan(JsonElement root) => ParseSchedule(root, PlanProperties);

    public static ScheduleInput? ParseCommitment(JsonElement root) => ParseSchedule(root, CommitmentProperties);

    public static CompletionInput? ParseCompletion(JsonElement root)
    {
        DateOnly? completedOn = null;
        int? odometer = null;
        return Read(root, CompletionProperties, (name, value) => name switch
        {
            "completedOn" => TryDate(value, out completedOn),
            "odometerKm" => TryInt(value, out odometer),
            _ => false,
        })
            ? new CompletionInput(completedOn, odometer)
            : null;
    }

    private static ScheduleInput? ParseSchedule(JsonElement root, HashSet<string> allowed)
    {
        Guid? vehicleId = null;
        string? title = null;
        string? kind = null;
        string? state = null;
        DateOnly? dueOn = null;
        int? dueKm = null;
        int? months = null;
        int? km = null;
        return Read(root, allowed, (name, value) => name switch
        {
            "vehicleId" => TryUuid(value, out vehicleId),
            "title" => TryString(value, out title),
            "kind" => TryString(value, out kind),
            "state" => TryString(value, out state),
            "dueOn" => value.ValueKind == JsonValueKind.Null || TryDate(value, out dueOn),
            "dueKm" => value.ValueKind == JsonValueKind.Null || TryInt(value, out dueKm),
            "intervalMonths" => value.ValueKind == JsonValueKind.Null || TryInt(value, out months),
            "intervalKm" => value.ValueKind == JsonValueKind.Null || TryInt(value, out km),
            _ => false,
        })
            ? new ScheduleInput(vehicleId, title, kind, dueOn, dueKm, months, km, state)
            : null;
    }

    private static bool Read(JsonElement root, HashSet<string> allowed, Func<string, JsonElement, bool> accept)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !accept(property.Name, property.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Set<T>(out T? target, T value)
        where T : struct
    {
        target = value;
        return true;
    }

    private static bool TryUuid(JsonElement value, out Guid? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var parsed))
        {
            result = parsed;
            return true;
        }

        return false;
    }

    private static bool TryString(JsonElement value, out string? result)
    {
        result = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return result is not null;
    }

    private static bool TryDate(JsonElement value, out DateOnly? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            result = parsed;
            return true;
        }

        return false;
    }

    private static bool TryInt(JsonElement value, out int? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed))
        {
            result = parsed;
            return true;
        }

        return false;
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context, Func<JsonElement, T?> parse, CancellationToken cancellationToken)
        where T : class
    {
        var request = context.Request;
        if (!request.HasJsonContentType() || request.ContentLength is > MaximumBodyBytes)
        {
            return null;
        }

        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MaximumBodyBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            return parse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
