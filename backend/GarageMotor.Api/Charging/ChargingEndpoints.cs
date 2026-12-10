using System.Globalization;
using System.Text.Json;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Charging;

/// <summary>
/// US8 (T043): recargas e tarifa doméstica. Membership revalidada por operação e no replay, Idempotency-Key nas criações,
/// If-Match na correção/anulação e recursos fechados ElectricChargeResource/ElectricityTariffResource. Corpo estrito:
/// inteiros JSON para Wh, km e centavos, booleano JSON, data ISO, UUID canônico, sem propriedades desconhecidas ou
/// duplicadas; recarga em casa não aceita `amountMinor` e a pública o exige. Recarga em casa sem tarifa vigente
/// responde 422 com o tipo <c>urn:garagemotor:problem:home-tariff-missing</c>.
/// </summary>
public static class ChargingEndpoints
{
    private const int MaximumBodyBytes = 16 * 1024;

    private static readonly HashSet<string> ChargeProperties = new(
        ["vehicleId", "occurredOn", "energyWh", "odometerKm", "fullAtEnd", "source", "station", "amountMinor"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> TariffProperties = new(["effectiveFrom", "rateMinorPerKwh"], StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapChargingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}");
        api.MapGet("/charging-sessions", ListChargesAsync).WithName("listElectricCharges");
        api.MapPost("/charging-sessions", CreateChargeAsync).WithName("createElectricCharge");
        api.MapGet("/charging-sessions/{id:guid}", GetChargeAsync).WithName("getElectricCharge");
        api.MapPut("/charging-sessions/{id:guid}", UpdateChargeAsync).WithName("updateElectricCharge");
        api.MapDelete("/charging-sessions/{id:guid}", VoidChargeAsync).WithName("voidElectricCharge");
        api.MapGet("/electricity-tariffs", ListTariffsAsync).WithName("listElectricityTariffs");
        api.MapPost("/electricity-tariffs", CreateTariffAsync).WithName("createElectricityTariff");
        return endpoints;
    }

    private static async Task<IResult> ListChargesAsync(HttpContext context, Guid garageId, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor) || !ExpenseEndpoints.TryReadFilter(context, out var filter))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListChargesAsync(actor, garageId, filter, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(ElectricChargeStore.Serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : Problem(context, result.Status, result.Rule);
    }

    private static async Task<IResult> CreateChargeAsync(HttpContext context, Guid garageId, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || await ReadAsync(context, ParseCharge, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateChargeAsync(actor, garageId, key, input, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : Problem(context, result.Status, result.Rule);
    }

    private static async Task<IResult> GetChargeAsync(HttpContext context, Guid garageId, Guid id, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        return Item(context, await store.GetChargeAsync(actor, garageId, id, cancellationToken));
    }

    private static async Task<IResult> UpdateChargeAsync(HttpContext context, Guid garageId, Guid id, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || await ReadAsync(context, ParseCharge, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        return Item(context, await store.UpdateChargeAsync(actor, garageId, id, version, input, context.TraceIdentifier, cancellationToken));
    }

    private static async Task<IResult> VoidChargeAsync(HttpContext context, Guid garageId, Guid id, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        return Item(context, await store.VoidChargeAsync(actor, garageId, id, version, context.TraceIdentifier, cancellationToken));
    }

    private static async Task<IResult> ListTariffsAsync(HttpContext context, Guid garageId, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListTariffsAsync(actor, garageId, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(ElectricChargeStore.Serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateTariffAsync(HttpContext context, Guid garageId, ElectricChargeStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || await ReadAsync(context, ParseTariff, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateTariffAsync(actor, garageId, key, input, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static IResult Item(HttpContext context, ChargeResult<ElectricCharge> result) => result.IsOk
        ? ResourceHttp.Resource(context, ElectricChargeStore.Serialize(result.Value!), result.Value!.Version)
        : Problem(context, result.Status, result.Rule);

    private static IResult Problem(HttpContext context, StoreStatus status, ChargeRule rule)
    {
        if (status == StoreStatus.Unprocessable && rule == ChargeRule.TariffMissing)
        {
            var (type, title, detail) = ProblemResponses.HomeTariffMissing;
            return ProblemResponses.Create(context, StatusCodes.Status422UnprocessableEntity, type, title, detail);
        }

        return ResourceHttp.Problem(context, status);
    }

    /// <summary>Lê Home/PublicElectricChargeInput com tipos exatos; null quando não é um objeto válido do contrato.</summary>
    public static ElectricChargeInput? ParseCharge(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Guid? vehicleId = null;
        DateOnly? occurredOn = null;
        int? energyWh = null;
        int? odometerKm = null;
        bool? fullAtEnd = null;
        string? source = null;
        string? station = null;
        long? amountMinor = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!ChargeProperties.Contains(property.Name))
            {
                return null;
            }

            var value = property.Value;
            switch (property.Name)
            {
                case "vehicleId" when value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var parsedVehicle):
                    vehicleId = parsedVehicle;
                    break;
                case "occurredOn" when value.ValueKind == JsonValueKind.String && TryParseDate(value.GetString(), out var parsedDate):
                    occurredOn = parsedDate;
                    break;
                case "energyWh" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsedEnergy):
                    energyWh = parsedEnergy;
                    break;
                case "odometerKm" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsedOdometer):
                    odometerKm = parsedOdometer;
                    break;
                case "fullAtEnd" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    fullAtEnd = value.GetBoolean();
                    break;
                case "source" when value.ValueKind == JsonValueKind.String:
                    source = value.GetString();
                    break;
                case "station" when value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                    station = value.GetString();
                    break;
                case "amountMinor" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsedAmount):
                    amountMinor = parsedAmount;
                    break;
                default:
                    return null;
            }
        }

        return new ElectricChargeInput(vehicleId, occurredOn, energyWh, odometerKm, fullAtEnd, source, station, amountMinor);
    }

    public static ElectricityTariffInput? ParseTariff(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        DateOnly? effectiveFrom = null;
        long? rate = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!TariffProperties.Contains(property.Name))
            {
                return null;
            }

            var value = property.Value;
            switch (property.Name)
            {
                case "effectiveFrom" when value.ValueKind == JsonValueKind.String && TryParseDate(value.GetString(), out var parsedDate):
                    effectiveFrom = parsedDate;
                    break;
                case "rateMinorPerKwh" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsedRate):
                    rate = parsedRate;
                    break;
                default:
                    return null;
            }
        }

        return new ElectricityTariffInput(effectiveFrom, rate);
    }

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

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
