using GarageMotor.Api.Garages;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GarageMotor.Api.Vehicles;

/// <summary>US1 (T025): veículos da garagem com membership por operação, If-Match e criação idempotente.</summary>
public static class VehicleEndpoints
{
    public static IEndpointRouteBuilder MapVehicleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/garages/{garageId:guid}/vehicles");
        api.MapGet("", ListVehiclesAsync).WithName("listVehicles");
        api.MapPost("", CreateVehicleAsync).WithName("createVehicle");
        api.MapGet("/{id:guid}", GetVehicleAsync).WithName("getVehicle");
        api.MapPut("/{id:guid}", UpdateVehicleAsync).WithName("updateVehicle");
        return endpoints;
    }

    private static async Task<IResult> ListVehiclesAsync(HttpContext context, Guid garageId, VehicleStore store, CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadPage(context, garageId, out var limit, out var cursor))
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.ListVehiclesAsync(actor, garageId, limit, cursor, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Collection(result.Value!.Items.Select(VehicleStore.Serialize), ResourceHttp.EncodeCursor(garageId, result.Value.Next))
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> CreateVehicleAsync(
        HttpContext context,
        Guid garageId,
        [FromBody] VehicleInput? request,
        VehicleStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIdempotencyKey(context, out var key) || request is null)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.CreateVehicleAsync(actor, garageId, key, request, cancellationToken);
        return result.IsOk ? GarageEndpointsReplay(context, result.Value!) : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> GetVehicleAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        VehicleStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        var result = await store.GetVehicleAsync(actor, garageId, id, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, VehicleStore.Serialize(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static async Task<IResult> UpdateVehicleAsync(
        HttpContext context,
        Guid garageId,
        Guid id,
        [FromBody] VehicleInput? request,
        VehicleStore store,
        CancellationToken cancellationToken)
    {
        if (!ResourceHttp.TryGetActor(context, out var actor))
        {
            return ResourceHttp.Unauthorized(context);
        }

        if (!ResourceHttp.TryReadIfMatch(context, out var version) || request is null)
        {
            return ResourceHttp.BadRequest(context);
        }

        var result = await store.UpdateVehicleAsync(actor, garageId, id, version, request, cancellationToken);
        return result.IsOk
            ? ResourceHttp.Resource(context, VehicleStore.Serialize(result.Value!), result.Value!.Version)
            : ResourceHttp.Problem(context, result.Status);
    }

    private static IResult GarageEndpointsReplay(HttpContext context, Operations.OperationResult operation) =>
        GarageEndpoints.Replay(context, operation);
}
