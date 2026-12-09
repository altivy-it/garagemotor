using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Fuel;

/// <summary>
/// US3 (T037): abastecimentos da garagem. Membership revalidada por operação (inclusive no replay idempotente),
/// If-Match em correção/anulação e resposta fechada FuelResource. Corpo lido de forma estrita: inteiros JSON para km,
/// mL e centavos (nunca texto ou fração), booleano JSON para tanque cheio, data ISO yyyy-MM-dd, UUID canônico,
/// texto ou null nos opcionais e nenhuma propriedade duplicada ou desconhecida.
/// Leitura fora de sequência sem justificativa responde 422 com o tipo
/// <c>urn:garagemotor:problem:odometer-out-of-sequence</c>, para o cliente pedir a justificativa.
/// </summary>
public static class FuelEndpoints
{
    private const int MaximumBodyBytes = 16 * 1024;

    private static readonly HashSet<string> InputProperties = new(
        ["vehicleId", "occurredOn", "odometerKm", "volumeMl", "amountMinor", "fuel", "fullTank", "station", "historicalReason"],
        StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapFuelEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}");
        api.MapGet("/fuel-records", ListAsync).WithName("listFuelRecords");
        api.MapPost("/fuel-records", CreateAsync).WithName("createFuelRecord");
        api.MapGet("/fuel-records/{id:guid}", GetAsync).WithName("getFuelRecord");
        api.MapPut("/fuel-records/{id:guid}", UpdateAsync).WithName("updateFuelRecord");
        api.MapDelete("/fuel-records/{id:guid}", VoidAsync).WithName("voidFuelRecord");
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext context, Guid garageId, FuelStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListFuelRecordsAsync(actor, garageId, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(FuelStore.Serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : Problem(context, result.Status, result.Rule);
    }

    private static async Task<IResult> CreateAsync(HttpContext context, Guid garageId, FuelStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || await ReadInputAsync(context, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateFuelRecordAsync(actor, garageId, key, input, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : Problem(context, result.Status, result.Rule);
    }

    private static async Task<IResult> GetAsync(HttpContext context, Guid garageId, Guid id, FuelStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        return Item(context, await store.GetFuelRecordAsync(actor, garageId, id, cancellationToken));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, Guid garageId, Guid id, FuelStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || await ReadInputAsync(context, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        return Item(context, await store.UpdateFuelRecordAsync(actor, garageId, id, version, input, context.TraceIdentifier, cancellationToken));
    }

    private static async Task<IResult> VoidAsync(HttpContext context, Guid garageId, Guid id, FuelStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        return Item(context, await store.VoidFuelRecordAsync(actor, garageId, id, version, context.TraceIdentifier, cancellationToken));
    }

    private static IResult Item(HttpContext context, FuelResult<FuelRecord> result) => result.IsOk
        ? ResourceHttp.Resource(context, FuelStore.Serialize(result.Value!), result.Value!.Version)
        : Problem(context, result.Status, result.Rule);

    private static IResult Problem(HttpContext context, StoreStatus status, FuelRule rule)
    {
        if (status == StoreStatus.Unprocessable && rule == FuelRule.OutOfSequence)
        {
            var (type, title, detail) = ProblemResponses.OdometerOutOfSequence;
            return ProblemResponses.Create(context, StatusCodes.Status422UnprocessableEntity, type, title, detail);
        }

        return ResourceHttp.Problem(context, status);
    }

    /// <summary>Lê FuelInput com tipos exatos; null quando o corpo não é um objeto JSON válido do contrato.</summary>
    public static FuelInput? ParseInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Guid? vehicleId = null;
        DateOnly? occurredOn = null;
        int? odometerKm = null;
        int? volumeMl = null;
        long? amountMinor = null;
        string? fuel = null;
        bool? fullTank = null;
        string? station = null;
        string? historicalReason = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!InputProperties.Contains(property.Name))
            {
                return null;
            }

            var value = property.Value;
            switch (property.Name)
            {
                case "vehicleId" when value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var parsedVehicle):
                    vehicleId = parsedVehicle;
                    break;
                case "occurredOn" when value.ValueKind == JsonValueKind.String &&
                    DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate):
                    occurredOn = parsedDate;
                    break;
                case "odometerKm" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsedOdometer):
                    odometerKm = parsedOdometer;
                    break;
                case "volumeMl" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsedVolume):
                    volumeMl = parsedVolume;
                    break;
                case "amountMinor" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsedAmount):
                    amountMinor = parsedAmount;
                    break;
                case "fuel" when value.ValueKind == JsonValueKind.String:
                    fuel = value.GetString();
                    break;
                case "fullTank" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    fullTank = value.GetBoolean();
                    break;
                case "station" when value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                    station = value.GetString();
                    break;
                case "historicalReason" when value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                    historicalReason = value.GetString();
                    break;
                default:
                    return null;
            }
        }

        return new FuelInput(vehicleId, occurredOn, odometerKm, volumeMl, amountMinor, fuel, fullTank, station, historicalReason);
    }

    private static async Task<FuelInput?> ReadInputAsync(HttpContext context, CancellationToken cancellationToken)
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

            using var document = JsonDocument.Parse(
                buffer.ToArray(),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            return ParseInput(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
