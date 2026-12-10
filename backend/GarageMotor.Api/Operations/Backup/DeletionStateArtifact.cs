using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

/// <summary>
/// Artefato operacional independente da autoridade de exclusões e do catálogo (FR-023). É capturado da origem atual,
/// fora do snapshot, e autenticado pelo Data Protection da instância (chaves no volume privado, protegidas pelo
/// certificado externo): alteração, troca de chave ou origem diferente invalidam o artefato. Traz a identidade da origem,
/// o início da cobertura (criação do registro), o instante e a sequência da leitura, base da verificação de atualidade.
/// Não contém dados da garagem nem localização das cópias além da chave privada do catálogo.
/// </summary>
public static class DeletionStateArtifact
{
    public const string Purpose = "GarageMotor.Operations.DeletionAuthority.v1";
    private const string Prefix = "gm-deletion-state-v1:";

    /// <summary>Lê o estado atual da origem numa transação somente leitura e devolve o artefato protegido.</summary>
    public static async Task<(string Artifact, OperationalState State)> CaptureAsync(NpgsqlDataSource sourceMigrations, IDataProtectionProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceMigrations);
        await using var connection = await sourceMigrations.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var state = await DeletionAuthorityStore.ReadStateAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (Protect(state, provider), state);
    }

    public static string Protect(OperationalState state, IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, BackupFormat.JsonOptions);
        return Prefix + Convert.ToBase64String(provider.CreateProtector(Purpose).Protect(payload));
    }

    /// <summary>Autentica e lê o artefato; qualquer falha bloqueia a restauração.</summary>
    public static OperationalState Open(string artifact, IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(artifact) || !artifact.Trim().StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new BackupException("authority-missing");
        }

        try
        {
            var bytes = provider.CreateProtector(Purpose).Unprotect(Convert.FromBase64String(artifact.Trim()[Prefix.Length..]));
            return JsonSerializer.Deserialize<OperationalState>(bytes, BackupFormat.JsonOptions) ?? throw new BackupException("authority-unauthenticated");
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            throw new BackupException("authority-unauthenticated");
        }
    }

    public static async Task WriteAsync(string path, string artifact, CancellationToken cancellationToken) =>
        await BackupFormat.WritePrivateFileAsync(path, Encoding.ASCII.GetBytes(artifact + "\n"), cancellationToken);
}
