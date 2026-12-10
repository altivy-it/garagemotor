using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using GarageMotor.Tests.Fixtures;
using Xunit;

namespace GarageMotor.Tests.Performance;

/// <summary>
/// T075 (SC-005): workload reproduzível de histórico e totais pelo gateway HTTPS real, com parâmetros fixados em
/// `history-workload.json`. Contas, garagens, veículos e as 10.000 despesas são criados pela API pública (nada é
/// inserido direto no banco); dados e sequência de consultas derivam de seeds fixos. O aquecimento é excluído; na
/// medição, cada operação (e cada termo de busca) tem o P95 registrado e verificado contra o limite, e qualquer resposta
/// diferente de 200 é erro inesperado. O resultado sanitizado (sem ids, e-mails ou tokens) vai para
/// `load-results/` ao lado dos binários do teste.
/// </summary>
[Collection(TestCollectionNames.Integration)]
public sealed class HistoryLoadTests
{
    private static readonly string[] Categories = ["fuel", "maintenance", "insurance", "tax", "other"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    [Trait("Category", "Load")]
    public async Task TenUsersKeepEveryHistoryAndTotalsOperationWithinTheP95Limit()
    {
        var workload = Workload.Load();
        var overrides = workload.ApplyOverrides();
        var users = await SeedAsync(workload);

        var samples = new List<Sample>();
        var errors = new List<string>();
        var gate = new object();
        var start = Stopwatch.GetTimestamp();
        var warmupEnd = TimeSpan.FromSeconds(workload.WarmupSeconds);
        var end = warmupEnd + TimeSpan.FromSeconds(workload.MeasureSeconds);
        await Task.WhenAll(users.Select((user, index) => Task.Run(async () =>
        {
            var random = new Random(workload.Seed + 1000 + index);
            var cursors = new Dictionary<Guid, string>();
            while (Stopwatch.GetElapsedTime(start) < end)
            {
                var (operation, path) = Choose(workload, user, random, cursors);
                var startedAt = Stopwatch.GetElapsedTime(start);
                var watch = Stopwatch.StartNew();
                var response = await user.Actor.GetAsync(path);
                watch.Stop();
                if (response.Status != HttpStatusCode.OK)
                {
                    lock (gate)
                    {
                        errors.Add($"{operation}: {(int)response.Status}");
                    }
                }
                else if (operation.StartsWith("listExpenses", StringComparison.Ordinal))
                {
                    RememberCursor(response, user, path, cursors);
                }

                if (startedAt >= warmupEnd && startedAt < end)
                {
                    lock (gate)
                    {
                        samples.Add(new Sample(operation, watch.Elapsed.TotalMilliseconds));
                    }
                }

                await Task.Delay(random.Next(workload.ThinkTimeMilliseconds.Min, workload.ThinkTimeMilliseconds.Max + 1));
            }
        })));

        var report = Report(workload, overrides, samples, errors);
        var directory = Path.Combine(AppContext.BaseDirectory, "load-results");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, $"sc005-{DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture)}.json"),
            JsonSerializer.Serialize(report, JsonOptions));

        Assert.Empty(errors);
        foreach (var operation in report.Operations)
        {
            Assert.True(operation.Count >= 20, $"{operation.Operation}: amostra insuficiente ({operation.Count}).");
            Assert.True(operation.P95Milliseconds <= workload.P95LimitMilliseconds, $"{operation.Operation}: P95 {operation.P95Milliseconds:F0} ms acima de {workload.P95LimitMilliseconds} ms.");
        }

        foreach (var expected in workload.Mix.Select(entry => entry.Operation).Concat(workload.SearchTerms.Select(term => $"searchGarageRecords:{term}")))
        {
            Assert.Contains(report.Operations, operation => operation.Operation == expected);
        }
    }

    private static (string Operation, string Path) Choose(Workload workload, LoadUser user, Random random, Dictionary<Guid, string> cursors)
    {
        var roll = random.Next(workload.Mix.Sum(entry => entry.Weight));
        var operation = workload.Mix.First(entry => (roll -= entry.Weight) < 0).Operation;
        var garage = user.Garages[random.Next(user.Garages.Length)];
        var prefix = $"api/v1/garages/{garage.Id}";
        switch (operation)
        {
            case "listExpenses":
                return (operation, $"{prefix}/expenses?limit={workload.PageLimit}");
            case "listExpensesFiltered":
                {
                    var vehicle = garage.Vehicles[random.Next(garage.Vehicles.Length)];
                    var month = workload.FirstMonth.AddMonths(random.Next(workload.Months - 2));
                    return (operation, $"{prefix}/expenses?limit={workload.PageLimit}&vehicleId={vehicle}&from={month:yyyy-MM-dd}&to={month.AddMonths(3).AddDays(-1):yyyy-MM-dd}");
                }

            case "listExpensesNextPage":
                return cursors.TryGetValue(garage.Id, out var cursor)
                    ? (operation, $"{prefix}/expenses?limit={workload.PageLimit}&cursor={Uri.EscapeDataString(cursor)}")
                    : ("listExpenses", $"{prefix}/expenses?limit={workload.PageLimit}");
            case "searchGarageRecords":
                {
                    var term = workload.SearchTerms[random.Next(workload.SearchTerms.Length)];
                    return ($"searchGarageRecords:{term}", $"{prefix}/search?q={Uri.EscapeDataString(term)}");
                }

            case "getSummary":
                return (operation, $"{prefix}/summary");
            default:
                throw new InvalidOperationException($"Operação desconhecida no workload: {operation}");
        }
    }

    private static void RememberCursor(ApiResponse response, LoadUser user, string path, Dictionary<Guid, string> cursors)
    {
        var garage = user.Garages.First(candidate => path.Contains(candidate.Id.ToString(), StringComparison.Ordinal));
        if (path.Contains("vehicleId=", StringComparison.Ordinal))
        {
            return;
        }

        if (response.Json.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String)
        {
            cursors[garage.Id] = next.GetString()!;
        }
        else
        {
            cursors.Remove(garage.Id);
        }
    }

    /// <summary>Cria 10 contas, 20 garagens, 60 veículos e as despesas pela API, e confere o total pelo histórico.</summary>
    private static async Task<LoadUser[]> SeedAsync(Workload workload)
    {
        var perGarage = workload.Expenses / (workload.Users * workload.GaragesPerUser);
        var users = new LoadUser[workload.Users];
        await Parallel.ForEachAsync(Enumerable.Range(0, workload.Users), new ParallelOptions { MaxDegreeOfParallelism = workload.SeedParallelism }, async (index, _) =>
        {
            var actor = await ApiActor.CreateAsync($"load-{index:D2}");
            var garages = new List<LoadGarage>();
            for (var g = 0; g < workload.GaragesPerUser; g++)
            {
                var garageIndex = (index * workload.GaragesPerUser) + g;
                var random = new Random(workload.Seed + garageIndex);
                var garage = await GarageScenario.CreateGarageAsync(actor, $"Garagem de carga {garageIndex + 1:D2}");
                var vehicles = new Guid[workload.VehiclesPerGarage];
                for (var v = 0; v < vehicles.Length; v++)
                {
                    var created = await GarageScenario.CreateVehicleAsync(actor, garage, $"Veículo {garageIndex + 1:D2}-{v + 1}");
                    Assert.Equal(HttpStatusCode.Created, created.Status);
                    vehicles[v] = created.Id;
                }

                for (var e = 0; e < perGarage; e++)
                {
                    var month = workload.FirstMonth.AddMonths(e % workload.Months);
                    var description = $"{workload.Descriptions[random.Next(workload.Descriptions.Length)]} {e + 1}";
                    var response = await actor.PostAsync(
                        $"api/v1/garages/{garage}/expenses",
                        new
                        {
                            vehicleId = vehicles[random.Next(vehicles.Length)],
                            spentOn = month.AddDays(random.Next(28)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            category = Categories[random.Next(Categories.Length)],
                            description,
                            amountMinor = random.Next(workload.AmountMinor.Min, workload.AmountMinor.Max + 1),
                        },
                        Guid.NewGuid());
                    Assert.Equal(HttpStatusCode.Created, response.Status);
                }

                garages.Add(new LoadGarage(garage, vehicles));
            }

            users[index] = new LoadUser(actor, [.. garages]);
        });

        // O conjunto existe inteiro e só para os donos: cada garagem tem exatamente a sua parte pelo histórico paginado.
        foreach (var user in users)
        {
            foreach (var garage in user.Garages)
            {
                var count = 0;
                string? cursor = null;
                do
                {
                    var page = await user.Actor.GetAsync($"api/v1/garages/{garage.Id}/expenses?limit=100{(cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}")}");
                    Assert.Equal(HttpStatusCode.OK, page.Status);
                    count += GarageScenario.Items(page).Length;
                    cursor = page.Json.GetProperty("nextCursor").ValueKind == JsonValueKind.String ? page.Json.GetProperty("nextCursor").GetString() : null;
                }
                while (cursor is not null);
                Assert.Equal(perGarage, count);
            }
        }

        var outsider = users[0].Actor;
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"api/v1/garages/{users[1].Garages[0].Id}/expenses")).Status);
        return users;
    }

    private static LoadReport Report(Workload workload, string[] overrides, List<Sample> samples, List<string> errors)
    {
        static double Percentile(double[] sorted, double percentile) =>
            sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1)];

        OperationResult Summarize(string name, IEnumerable<Sample> group)
        {
            var values = group.Select(sample => sample.Milliseconds).Order().ToArray();
            return new OperationResult(name, values.Length, Percentile(values, 0.50), Percentile(values, 0.95), Percentile(values, 0.99), values.Length == 0 ? 0 : values[^1]);
        }

        var operations = samples.GroupBy(sample => sample.Operation).Select(group => Summarize(group.Key, group)).ToList();
        operations.Add(Summarize("searchGarageRecords", samples.Where(sample => sample.Operation.StartsWith("searchGarageRecords:", StringComparison.Ordinal))));
        operations.Add(Summarize("slice:history", samples.Where(sample => sample.Operation != "getSummary")));
        operations.Add(Summarize("slice:totals", samples.Where(sample => sample.Operation == "getSummary")));
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return new LoadReport(
            workload.Scenario,
            overrides.Length == 0,
            overrides,
            DateTime.UtcNow,
            new HostInfo(Environment.ProcessorCount, Math.Round(memory / 1024d / 1024 / 1024, 1), RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription),
            workload,
            samples.Count,
            errors.GroupBy(error => error).ToDictionary(group => group.Key, group => group.Count()),
            [.. operations.OrderBy(operation => operation.Operation, StringComparer.Ordinal)]);
    }

    private sealed record Sample(string Operation, double Milliseconds);

    private sealed record LoadGarage(Guid Id, Guid[] Vehicles);

    private sealed record LoadUser(ApiActor Actor, LoadGarage[] Garages);

    private sealed record OperationResult(string Operation, int Count, double P50Milliseconds, double P95Milliseconds, double P99Milliseconds, double MaxMilliseconds);

    private sealed record HostInfo(int ProcessorCount, double MemoryGiB, string Os, string Runtime);

    private sealed record LoadReport(
        string Scenario,
        bool Qualifying,
        string[] Overrides,
        DateTime CompletedUtc,
        HostInfo Host,
        Workload Workload,
        int MeasuredRequests,
        Dictionary<string, int> UnexpectedErrors,
        OperationResult[] Operations);

    private sealed record Range(int Min, int Max);

    private sealed record MixEntry(string Operation, int Weight, string Slice);

    private sealed record Matrix(int Vcpu, int MemoryGiB, string Storage);

    private sealed record Workload(
        string Scenario,
        string Description,
        int Seed,
        int Users,
        int GaragesPerUser,
        int VehiclesPerGarage,
        int Expenses,
        int Months,
        DateOnly FirstMonth,
        int SeedParallelism,
        int WarmupSeconds,
        int MeasureSeconds,
        Range ThinkTimeMilliseconds,
        int PageLimit,
        MixEntry[] Mix,
        string[] SearchTerms,
        string[] Descriptions,
        Range AmountMinor,
        int P95LimitMilliseconds,
        Matrix Matrix)
    {
        public int WarmupSeconds { get; private set; } = WarmupSeconds;

        public int MeasureSeconds { get; private set; } = MeasureSeconds;

        public static Workload Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Performance", "history-workload.json");
            var workload = JsonSerializer.Deserialize<Workload>(File.ReadAllText(path), JsonOptions)!;
            Assert.Equal(10, workload.Users);
            Assert.Equal(10_000, workload.Expenses);
            Assert.Equal(20, workload.Users * workload.GaragesPerUser);
            Assert.Equal(60, workload.Users * workload.GaragesPerUser * workload.VehiclesPerGarage);
            Assert.Equal(80, workload.Mix.Where(entry => entry.Slice == "history").Sum(entry => entry.Weight));
            Assert.Equal(20, workload.Mix.Where(entry => entry.Slice == "totals").Sum(entry => entry.Weight));
            return workload;
        }

        /// <summary>Só para ensaio do harness: durações reduzidas tornam o resultado não qualificável para SC-005.</summary>
        public string[] ApplyOverrides()
        {
            var applied = new List<string>();
            if (int.TryParse(Environment.GetEnvironmentVariable("GARAGEMOTOR_LOAD_WARMUP_SECONDS"), out var warmup))
            {
                WarmupSeconds = warmup;
                applied.Add($"warmupSeconds={warmup}");
            }

            if (int.TryParse(Environment.GetEnvironmentVariable("GARAGEMOTOR_LOAD_MEASURE_SECONDS"), out var measure))
            {
                MeasureSeconds = measure;
                applied.Add($"measureSeconds={measure}");
            }

            return [.. applied];
        }
    }
}
