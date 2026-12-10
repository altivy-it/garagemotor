using System.Globalization;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace GarageMotor.Tests.Foundation;

public sealed class PartitionMaintenanceLoopTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task MaintenanceRunsImmediatelyThenDailyAndSurvivesFailures()
    {
        using var stopping = new CancellationTokenSource();
        var runs = 0;
        var delays = new List<TimeSpan>();
        var failures = new List<Exception>();

        await PartitionManager.RunMaintenanceLoopAsync(
            _ =>
            {
                runs++;
                return runs == 2 ? throw new InvalidOperationException("falha sintética") : Task.CompletedTask;
            },
            (interval, _) =>
            {
                Assert.Equal(runs, delays.Count + 1);
                delays.Add(interval);
                if (delays.Count == 3)
                {
                    stopping.Cancel();
                    throw new OperationCanceledException(stopping.Token);
                }

                return Task.CompletedTask;
            },
            failures.Add,
            stopping.Token);

        Assert.Equal(3, runs);
        Assert.Equal([TimeSpan.FromDays(1), TimeSpan.FromDays(1), TimeSpan.FromDays(1)], delays);
        Assert.Single(failures);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancellationDuringMaintenanceStopsWithoutFailure()
    {
        using var stopping = new CancellationTokenSource();
        var failures = new List<Exception>();

        await PartitionManager.RunMaintenanceLoopAsync(
            cancellationToken =>
            {
                stopping.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            (_, _) => throw new InvalidOperationException("O job não deve aguardar após cancelamento."),
            failures.Add,
            stopping.Token);

        Assert.Empty(failures);
    }
}

[Collection(TestCollectionNames.Integration)]
public sealed class PartitionManagerTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryPartitionedTableIsManagedWithItsRangeKey()
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT parent.relname, attribute.attname
            FROM pg_partitioned_table AS part
            JOIN pg_class AS parent ON parent.oid = part.partrelid
            JOIN pg_namespace AS namespace ON namespace.oid = parent.relnamespace
            JOIN pg_attribute AS attribute ON attribute.attrelid = parent.oid AND attribute.attnum = part.partattrs[0]
            WHERE namespace.nspname = @schema_name AND part.partstrat = 'r' AND part.partnatts = 1
            ORDER BY parent.relname
            """,
            connection);
        command.Parameters.AddWithValue("schema_name", PartitionManager.SchemaName);
        var partitioned = new List<ManagedPartition>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                partitioned.Add(new ManagedPartition(reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.NotEmpty(partitioned);
        foreach (var table in partitioned)
        {
            Assert.Contains(table, PartitionManager.ManagedPartitions);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DailyMaintenanceKeepsTwelvePastThreeFutureAndDefaultForEveryManagedTable()
    {
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        var manager = new PartitionManager(dataSource, NullLogger<PartitionManager>.Instance, clock);
        var currentMonth = new DateOnly(now.Year, now.Month, 1);

        await manager.EnsureAllMonthlyPartitionsAsync();
        var firstRun = await AssertWindowAsync(dataSource, currentMonth);

        await manager.EnsureAllMonthlyPartitionsAsync();
        Assert.Equal(firstRun, await AssertWindowAsync(dataSource, currentMonth));

        clock.UtcNow = now.AddMonths(1);
        try
        {
            await manager.EnsureAllMonthlyPartitionsAsync();
            await AssertWindowAsync(dataSource, currentMonth.AddMonths(1));
        }
        finally
        {
            await DropEmptyPartitionsAsync(dataSource, currentMonth.AddMonths(PartitionManager.FutureMonths + 1));
        }
    }

    private static async Task DropEmptyPartitionsAsync(NpgsqlDataSource dataSource, DateOnly month)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        foreach (var definition in PartitionManager.ManagedPartitions)
        {
            var partition = $"{PartitionManager.SchemaName}.{definition.TableName}_{month.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
            if (await ScalarAsync<bool>(connection, $"SELECT to_regclass('{partition}') IS NOT NULL") &&
                await ScalarAsync<long>(connection, $"SELECT count(*) FROM {partition}") == 0)
            {
                // Desanexar antes: partições de tabelas referenciadas por FK (despesas) não podem ser removidas anexadas.
                await ExecuteAsync(connection, $"ALTER TABLE {PartitionManager.SchemaName}.{definition.TableName} DETACH PARTITION {partition}");
                await ExecuteAsync(connection, $"DROP TABLE {partition}");
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RolloverAttachesGinAndBtreeIndexesOnExistingFutureAndDefaultPartitions()
    {
        var schema = $"gm_partition_test_{Guid.NewGuid():N}";
        await using var dataSource = RealEnvironment.CreateMigrationDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();
        var month = new DateOnly(2031, 1, 1);
        var farMonth = month.AddMonths(12);

        try
        {
            await ExecuteAsync(
                connection,
                $"""
                CREATE SCHEMA "{schema}";
                CREATE TABLE "{schema}".items (
                    item_id uuid NOT NULL,
                    occurred_on date NOT NULL,
                    body text NOT NULL,
                    search tsvector GENERATED ALWAYS AS (to_tsvector('simple', body)) STORED,
                    PRIMARY KEY (item_id, occurred_on)
                ) PARTITION BY RANGE (occurred_on);
                CREATE TABLE "{schema}".items_default PARTITION OF "{schema}".items DEFAULT;
                CREATE INDEX items_search_idx ON "{schema}".items USING gin (search);
                INSERT INTO "{schema}".items (item_id, occurred_on, body) VALUES
                    ('{Guid.NewGuid()}', DATE '{month:yyyy-MM-dd}', 'revisão de freio'),
                    ('{Guid.NewGuid()}', DATE '{farMonth:yyyy-MM-dd}', 'troca de óleo');
                """);

            await EnsureMonthAsync(connection, schema, month);
            Assert.Equal(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM \"{schema}\".items_{month:yyyyMM}"));
            Assert.Equal(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM \"{schema}\".items_default"));
            Assert.Equal(
                1L,
                await ScalarAsync<long>(
                    connection,
                    $"SELECT count(*) FROM \"{schema}\".items WHERE search @@ to_tsquery('simple', 'freio')"));

            // Índice criado depois: deve alcançar a partição existente e a default, e a futura deve herdá-lo.
            await ExecuteAsync(
                connection,
                $"CREATE INDEX items_body_search_idx ON \"{schema}\".items USING gin (to_tsvector('simple', body))");
            await EnsureMonthAsync(connection, schema, month.AddMonths(1));

            foreach (var partition in new[] { $"items_{month:yyyyMM}", $"items_{month.AddMonths(1):yyyyMM}", "items_default" })
            {
                var attached = await AttachedIndexMethodsAsync(connection, schema, partition);
                Assert.Equal(["btree", "gin", "gin"], attached);
            }

            // Repetir o mesmo mês é idempotente e revalida os índices anexados.
            await EnsureMonthAsync(connection, schema, month);
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }

    private static async Task<int> AssertWindowAsync(NpgsqlDataSource dataSource, DateOnly currentMonth)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, "SET TIME ZONE 'UTC'");
        var totalPartitions = 0;
        var checkedTables = 0;
        foreach (var definition in PartitionManager.ManagedPartitions)
        {
            if (!await ScalarAsync<bool>(connection, $"SELECT to_regclass('{PartitionManager.SchemaName}.{definition.TableName}') IS NOT NULL"))
            {
                continue;
            }

            checkedTables++;
            await using var command = new NpgsqlCommand(
                """
                SELECT child.relname, pg_get_expr(child.relpartbound, child.oid)
                FROM pg_inherits AS inheritance
                JOIN pg_class AS parent ON parent.oid = inheritance.inhparent
                JOIN pg_namespace AS namespace ON namespace.oid = parent.relnamespace
                JOIN pg_class AS child ON child.oid = inheritance.inhrelid
                WHERE namespace.nspname = @schema_name AND parent.relname = @parent_table
                """,
                connection);
            command.Parameters.AddWithValue("schema_name", PartitionManager.SchemaName);
            command.Parameters.AddWithValue("parent_table", definition.TableName);
            var partitions = new Dictionary<string, string>(StringComparer.Ordinal);
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    partitions.Add(reader.GetString(0), reader.GetString(1));
                }
            }

            Assert.Equal("DEFAULT", partitions.GetValueOrDefault($"{definition.TableName}_default"));
            for (var offset = -PartitionManager.PreviousMonths; offset <= PartitionManager.FutureMonths; offset++)
            {
                var month = currentMonth.AddMonths(offset);
                var name = $"{definition.TableName}_{month.ToString("yyyyMM", CultureInfo.InvariantCulture)}";
                Assert.True(partitions.TryGetValue(name, out var bound), $"Partição ausente: {name}");
                Assert.StartsWith("FOR VALUES FROM ('" + month.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), bound);
            }

            totalPartitions += partitions.Count;
        }

        Assert.True(checkedTables >= 3, "As tabelas particionadas da fundação devem existir.");
        return totalPartitions;
    }

    private static async Task EnsureMonthAsync(NpgsqlConnection connection, string schema, DateOnly month)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await PartitionManager.EnsureMonthlyPartitionAsync(connection, transaction, schema, "items", "occurred_on", month);
        await transaction.CommitAsync();
    }

    private static async Task<List<string>> AttachedIndexMethodsAsync(NpgsqlConnection connection, string schema, string partition)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT access_method.amname
            FROM pg_index AS child_index
            JOIN pg_class AS index_class ON index_class.oid = child_index.indexrelid
            JOIN pg_am AS access_method ON access_method.oid = index_class.relam
            JOIN pg_inherits AS attachment ON attachment.inhrelid = child_index.indexrelid
            WHERE child_index.indrelid = to_regclass(@partition) AND child_index.indisvalid
            ORDER BY access_method.amname
            """,
            connection);
        command.Parameters.AddWithValue("partition", $"\"{schema}\".\"{partition}\"");
        var methods = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            methods.Add(reader.GetString(0));
        }

        return methods;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string commandText)
    {
        await using var command = new NpgsqlCommand(commandText, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string commandText)
    {
        await using var command = new NpgsqlCommand(commandText, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
