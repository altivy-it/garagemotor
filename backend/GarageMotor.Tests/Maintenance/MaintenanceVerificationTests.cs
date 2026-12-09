using System.Globalization;
using System.Net;
using GarageMotor.Tests.Fixtures;
using Xunit;
using static GarageMotor.Tests.Fixtures.GarageScenario;

namespace GarageMotor.Tests.Maintenance;

/// <summary>
/// T051: "hoje" dos lembretes é a data no fuso da garagem. Duas garagens com fusos separados por 25 horas veem o mesmo
/// vencimento de formas diferentes; e o custo da manutenção entra uma única vez no total por categoria.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class MaintenanceVerificationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TodayIsTheDateInTheGarageTimeZone()
    {
        using var owner = await ApiActor.CreateAsync("maintenance-timezone");
        var east = await CreateGarageInAsync(owner, "Família Leste", "Pacific/Kiritimati");
        var west = await CreateGarageInAsync(owner, "Família Oeste", "Pacific/Pago_Pago");
        var eastToday = Today("Pacific/Kiritimati");
        var westToday = Today("Pacific/Pago_Pago");
        Assert.True(eastToday > westToday);

        // Vence "hoje" no leste: vencido lá; no oeste ainda é futuro (próximo).
        foreach (var garage in new[] { east, west })
        {
            var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
            var created = await owner.PostAsync(
                $"api/v1/garages/{garage}/commitments",
                new { vehicleId = car, title = "Seguro", kind = "insurance", dueOn = Iso(eastToday), dueKm = (int?)null, intervalMonths = (int?)null, intervalKm = (int?)null, state = "active" },
                Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Created, created.Status);
        }

        Assert.Equal("due", State(await owner.GetAsync($"api/v1/garages/{east}/reminders")));
        Assert.Equal("upcoming", State(await owner.GetAsync($"api/v1/garages/{west}/reminders")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MaintenanceCostCountsOnceInTheMaintenanceCategory()
    {
        using var owner = await ApiActor.CreateAsync("maintenance-category");
        var garage = await CreateGarageAsync(owner, "Família Categoria");
        var car = (await CreateVehicleAsync(owner, garage, "Carro")).Id;
        var key = Guid.NewGuid();
        var input = new { vehicleId = car, kind = "preventive", description = "Revisão", completedOn = "2026-07-10", odometerKm = 30_000, amountMinor = 45_000, planId = (Guid?)null };
        foreach (var _ in Enumerable.Range(0, 3))
        {
            Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync($"api/v1/garages/{garage}/maintenance", input, key)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsync(
            $"api/v1/garages/{garage}/expenses",
            new { vehicleId = car, spentOn = "2026-07-11", category = "maintenance", description = "Peça avulsa", amountMinor = 5_000 },
            Guid.NewGuid())).Status);
        var summary = (await owner.GetAsync($"api/v1/garages/{garage}/summary")).Json;
        Assert.Equal((50_000L, 50_000L), (summary.GetProperty("totalMinor").GetInt64(), summary.GetProperty("byCategory").GetProperty("maintenance").GetInt64()));
    }

    private static async Task<Guid> CreateGarageInAsync(ApiActor owner, string name, string timezone)
    {
        var response = await owner.PostAsync("api/v1/garages", new { name, timezone }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Id;
    }

    private static DateOnly Today(string timezone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timezone)).DateTime);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string State(ApiResponse reminders) =>
        Items(reminders).Single().GetProperty("attributes").GetProperty("state").GetString()!;
}
