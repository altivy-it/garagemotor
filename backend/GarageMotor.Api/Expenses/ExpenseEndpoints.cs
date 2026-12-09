using System.Globalization;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Garages;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace GarageMotor.Api.Expenses;

/// <summary>
/// US2 (T031): despesas e resumo da garagem. Membership revalidada por operação, If-Match em correção/anulação,
/// criação idempotente e resposta fechada ExpenseResource/Summary.
/// O corpo é lido de forma estrita: tipos JSON exatos (centavos como inteiro, nunca texto ou fração), data ISO
/// yyyy-MM-dd, UUID canônico, sem propriedades duplicadas ou desconhecidas.
/// </summary>
public static class ExpenseEndpoints
{
    private const int MaximumBodyBytes = 16 * 1024;

    private static readonly HashSet<string> InputProperties =
        new(["vehicleId", "spentOn", "category", "description", "amountMinor"], StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapExpenseEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}");
        api.MapGet("/expenses", ListExpensesAsync).WithName("listExpenses");
        api.MapPost("/expenses", CreateExpenseAsync).WithName("createExpense");
        api.MapGet("/expenses/{id:guid}", GetExpenseAsync).WithName("getExpense");
        api.MapPut("/expenses/{id:guid}", UpdateExpenseAsync).WithName("updateExpense");
        api.MapDelete("/expenses/{id:guid}", VoidExpenseAsync).WithName("voidExpense");
        api.MapGet("/summary", GetSummaryAsync).WithName("getSummary");
        return endpoints;
    }

    private static async Task<IResult> ListExpensesAsync(HttpContext context, Guid garageId, ExpenseStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor) || !TryReadFilter(context, out var filter))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListExpensesAsync(actor, garageId, filter, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(ExpenseStore.Serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateExpenseAsync(HttpContext context, Guid garageId, ExpenseStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || await ReadInputAsync(context, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateExpenseAsync(actor, garageId, key, input, context.TraceIdentifier, cancellationToken);
        return result.IsOk ? GarageEndpoints.Replay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> GetExpenseAsync(HttpContext context, Guid garageId, Guid id, ExpenseStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.GetExpenseAsync(actor, garageId, id, cancellationToken);
        return Item(context, result);
    }

    private static async Task<IResult> UpdateExpenseAsync(HttpContext context, Guid garageId, Guid id, ExpenseStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || await ReadInputAsync(context, cancellationToken) is not { } input)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.UpdateExpenseAsync(actor, garageId, id, version, input, context.TraceIdentifier, cancellationToken);
        return Item(context, result);
    }

    private static async Task<IResult> VoidExpenseAsync(HttpContext context, Guid garageId, Guid id, ExpenseStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.VoidExpenseAsync(actor, garageId, id, version, context.TraceIdentifier, cancellationToken);
        return Item(context, result);
    }

    private static async Task<IResult> GetSummaryAsync(HttpContext context, Guid garageId, SummaryService summaries, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!TryReadFilter(context, out var filter))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await summaries.GetSummaryAsync(actor, garageId, filter, cancellationToken);
        return result.IsOk
            ? Results.Text(SummaryService.Serialize(result.Value!), "application/json", Encoding.UTF8)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static IResult Item(HttpContext context, StoreResult<ExpenseRecord> result) => result.IsOk
        ? ResourceHttp.Resource(context, ExpenseStore.Serialize(result.Value!), result.Value!.Version)
        : ResourceHttp.Problem(context, result.Status);

    /// <summary>Filtros from/to (yyyy-MM-dd, inclusivos) e vehicleId (UUID); valor repetido ou malformado é 400.</summary>
    public static bool TryReadFilter(HttpContext context, out ExpenseFilter filter)
    {
        ArgumentNullException.ThrowIfNull(context);
        filter = ExpenseFilter.None;
        var query = context.Request.Query;
        if (!TryReadOptional(query, "from", TryParseDate, out DateOnly? from) ||
            !TryReadOptional(query, "to", TryParseDate, out DateOnly? to) ||
            !TryReadOptional(query, "vehicleId", TryParseUuid, out Guid? vehicleId))
        {
            return false;
        }

        filter = new ExpenseFilter(from, to, vehicleId);
        return filter.IsValid;
    }

    /// <summary>Lê ExpenseInput com tipos exatos; null quando o corpo não é um objeto JSON válido do contrato.</summary>
    public static ExpenseInput? ParseInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Guid? vehicleId = null;
        DateOnly? spentOn = null;
        string? category = null;
        string? description = null;
        long? amountMinor = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!InputProperties.Contains(property.Name))
            {
                return null;
            }

            var value = property.Value;
            switch (property.Name)
            {
                case "vehicleId" when value.ValueKind == JsonValueKind.String && TryParseUuid(value.GetString(), out var parsedVehicle):
                    vehicleId = parsedVehicle;
                    break;
                case "spentOn" when value.ValueKind == JsonValueKind.String && TryParseDate(value.GetString(), out var parsedDate):
                    spentOn = parsedDate;
                    break;
                case "category" when value.ValueKind == JsonValueKind.String:
                    category = value.GetString();
                    break;
                case "description" when value.ValueKind == JsonValueKind.String:
                    description = value.GetString();
                    break;
                case "amountMinor" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsedAmount):
                    amountMinor = parsedAmount;
                    break;
                default:
                    return null;
            }
        }

        return new ExpenseInput(vehicleId, spentOn, category, description, amountMinor);
    }

    private static async Task<ExpenseInput?> ReadInputAsync(HttpContext context, CancellationToken cancellationToken)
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

    private delegate bool Parser<T>(string? value, out T result);

    private static bool TryReadOptional<T>(IQueryCollection query, string name, Parser<T> parse, out T? value)
        where T : struct
    {
        value = null;
        if (!query.TryGetValue(name, out StringValues values))
        {
            return true;
        }

        if (values.Count != 1 || !parse(values[0], out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryParseUuid(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id);
}
