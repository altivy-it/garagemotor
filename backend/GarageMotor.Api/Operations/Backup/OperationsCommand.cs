using System.Text.Json;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

/// <summary>
/// Ferramenta de administração (`GarageMotor.Api ops ...`), executada pelos scripts em containers, nunca por endpoint
/// HTTP. Lê a configuração do ambiente do container (o arquivo externo é passado pelo engine, sem ser lido ou exibido
/// aqui), imprime só um resumo JSON com contagens e um código de erro estável, sem ids, caminhos ou credenciais.
/// <list type="bullet">
/// <item>`backup --destination D --location L [--retention-days N] [--api-stopped]`: pausa a escrita (espera a API
/// confirmar a drenagem, salvo com a API parada), grava o snapshot e registra no catálogo; a pausa é sempre liberada.</item>
/// <item>`verify --snapshot S`: confere manifesto e checksums.</item>
/// <item>`deletion-state --output F`: captura o artefato autenticado da autoridade de exclusões da origem atual.</item>
/// <item>`restore --snapshot S --deletion-state F --target-database B --target-files D [--max-authority-age-minutes M]
/// [--coordinate-with-source]`: restaura no banco isolado e vazio B; com a origem disponível, exige que a sequência
/// atual seja a do artefato.</item>
/// <item>`prune --destination D`: aplica retenção e prazos de exclusão às cópias gerenciadas.</item>
/// </list>
/// </summary>
public static class OperationsCommand
{
    public static readonly TimeSpan PauseTimeout = TimeSpan.FromSeconds(120);

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        var configuration = BuildConfiguration();
        try
        {
            if (args.Length == 0)
            {
                throw new BackupException("command-missing");
            }

            var options = Parse(args[1..]);
            object summary = args[0] switch
            {
                "backup" => await BackupAsync(configuration, options, cancellationToken),
                "verify" => (await BackupFormat.VerifyAsync(Required(options, "snapshot"), cancellationToken)) is var (manifest, _)
                    ? new { tables = manifest.Tables.Length, rows = manifest.Tables.Sum(table => table.Rows), files = manifest.Files.Length, garages = manifest.GarageIds.Length }
                    : null!,
                "deletion-state" => await DeletionStateAsync(configuration, options, cancellationToken),
                "restore" => await RestoreAsync(configuration, options, cancellationToken),
                "prune" => await PruneAsync(configuration, options, cancellationToken),
                _ => throw new BackupException("command-unknown"),
            };
            Console.Out.WriteLine(JsonSerializer.Serialize(new { status = "ok", command = args[0], summary }));
            return 0;
        }
        catch (BackupException exception)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(new { status = "failed", error = exception.Code }));
            return 2;
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(new { status = "failed", error = exception.GetType().Name }));
            return 3;
        }
    }

    /// <summary>
    /// Ambiente do container mais os nomes do arquivo externo usados pelo compose (o engine injeta o arquivo; nada é lido
    /// ou mapeado pelo script). Caminhos padrão são os volumes privados da imagem.
    /// </summary>
    private static IConfiguration BuildConfiguration()
    {
        var environment = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var defaults = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Storage:AttachmentsPath"] = "/var/lib/garagemotor/files",
            ["Security:DataProtection:KeysPath"] = "/var/lib/garagemotor/keys",
            ["ConnectionStrings:GarageMotorMigrations"] = environment["GARAGEMOTOR_MIGRATIONS_CONNECTION_STRING"],
            ["Security:DataProtection:CertificateBase64"] = environment["GARAGEMOTOR_DATA_PROTECTION_CERTIFICATE_BASE64"],
            ["Security:DataProtection:CertificatePassword"] = environment["GARAGEMOTOR_DATA_PROTECTION_CERTIFICATE_PASSWORD"],
        };
        return new ConfigurationBuilder().AddInMemoryCollection(defaults).AddEnvironmentVariables().Build();
    }

    private static Dictionary<string, string?> Parse(string[] args)
    {
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[index][2..], null))
            {
                throw new BackupException("arguments-invalid");
            }

            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                options[args[index][2..]] = args[++index];
            }
        }

        return options;
    }

    private static string Required(Dictionary<string, string?> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new BackupException("arguments-invalid");

    private static NpgsqlDataSource Migrations(IConfiguration configuration, string? database = null)
    {
        var value = configuration.GetConnectionString("GarageMotorMigrations");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BackupException("configuration-missing");
        }

        var builder = new NpgsqlConnectionStringBuilder(value);
        if (database is not null)
        {
            if (!database.StartsWith("garagemotor_restore_", StringComparison.Ordinal) || database.Length > 63 ||
                !database.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_'))
            {
                throw new BackupException("target-invalid");
            }

            builder.Database = database;
        }

        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private static IDataProtectionProvider Protection(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddGarageMotorDataProtection(configuration);
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    private static PrivateFileStore Files(IConfiguration configuration) =>
        configuration["Storage:AttachmentsPath"] is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            ? new PrivateFileStore(path)
            : throw new BackupException("configuration-missing");

    private static async Task<object> BackupAsync(IConfiguration configuration, Dictionary<string, string?> options, CancellationToken cancellationToken)
    {
        var retention = TimeSpan.FromDays(options.TryGetValue("retention-days", out var days) && int.TryParse(days, out var parsed) ? parsed : 30);
        if (retention <= TimeSpan.Zero || retention > TimeSpan.FromDays(3650))
        {
            throw new BackupException("retention-invalid");
        }

        await using var dataSource = Migrations(configuration);
        var token = Guid.NewGuid();
        await ExecuteAsync(dataSource, "UPDATE garagemotor_ops.maintenance SET requested_token = @t, requested_utc = clock_timestamp(), acknowledged_token = NULL, acknowledged_utc = NULL", token, cancellationToken);
        try
        {
            if (!options.ContainsKey("api-stopped"))
            {
                var deadline = DateTime.UtcNow + PauseTimeout;
                while (true)
                {
                    await using var check = dataSource.CreateCommand("SELECT acknowledged_token = @t FROM garagemotor_ops.maintenance");
                    check.Parameters.AddWithValue("t", token);
                    if (await check.ExecuteScalarAsync(cancellationToken) is true)
                    {
                        break;
                    }

                    if (DateTime.UtcNow > deadline)
                    {
                        throw new BackupException("maintenance-not-acknowledged");
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
            }

            var (manifest, _) = await SnapshotWriter.CreateAsync(dataSource, Files(configuration), Required(options, "destination"), Required(options, "location"), retention, cancellationToken);
            return new { tables = manifest.Tables.Length, rows = manifest.Tables.Sum(table => table.Rows), files = manifest.Files.Length, garages = manifest.GarageIds.Length };
        }
        finally
        {
            await ExecuteAsync(dataSource, "UPDATE garagemotor_ops.maintenance SET requested_token = NULL, requested_utc = NULL WHERE requested_token = @t", token, CancellationToken.None);
        }
    }

    private static async Task<object> DeletionStateAsync(IConfiguration configuration, Dictionary<string, string?> options, CancellationToken cancellationToken)
    {
        var output = Required(options, "output");
        await using var dataSource = Migrations(configuration);
        var (artifact, state) = await DeletionStateArtifact.CaptureAsync(dataSource, Protection(configuration), cancellationToken);
        await DeletionStateArtifact.WriteAsync(output, artifact, cancellationToken);
        return new { sequence = state.Sequence, deletions = state.Deletions.Count, copies = state.Catalog.Count };
    }

    private static async Task<object> RestoreAsync(IConfiguration configuration, Dictionary<string, string?> options, CancellationToken cancellationToken)
    {
        var authority = DeletionStateArtifact.Open(await File.ReadAllTextAsync(Required(options, "deletion-state"), cancellationToken), Protection(configuration));
        var age = options.TryGetValue("max-authority-age-minutes", out var minutes) && int.TryParse(minutes, out var parsed) && parsed is > 0 and <= 60
            ? TimeSpan.FromMinutes(parsed)
            : RestoreOptions.DefaultMaximumAuthorityAge;
        long? current = null;
        if (options.ContainsKey("coordinate-with-source"))
        {
            await using var source = Migrations(configuration);
            await using var command = source.CreateCommand("SELECT COALESCE(max(sequence), 0) FROM garagemotor_ops.deletion_authority");
            current = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        await using var target = Migrations(configuration, Required(options, "target-database"));
        var summary = await SnapshotRestorer.RestoreAsync(target, Required(options, "target-files"), Required(options, "snapshot"), authority,
            new RestoreOptions(DateTime.UtcNow, age, current), cancellationToken);
        return new { tables = summary.Tables, rows = summary.Rows, files = summary.Files, garagesRemoved = summary.GaragesRemoved };
    }

    private static async Task<object> PruneAsync(IConfiguration configuration, Dictionary<string, string?> options, CancellationToken cancellationToken)
    {
        await using var dataSource = Migrations(configuration);
        var summary = await BackupPruner.RunAsync(dataSource, Required(options, "destination"), DateTime.UtcNow, cancellationToken);
        if (summary.Overdue > 0)
        {
            throw new BackupException("copies-overdue");
        }

        return summary;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql, Guid token, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("t", token);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
