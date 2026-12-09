using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GarageMotor.Api.Documents;

public enum AttachmentRejection
{
    TooLarge,
    UnsupportedType,
    Content,
    InvalidName,
}

/// <summary>Recusa de um arquivo enviado, sem eco do nome ou do conteúdo.</summary>
public sealed class AttachmentRejectedException(AttachmentRejection reason) : Exception
{
    public AttachmentRejection Reason { get; } = reason;
}

/// <summary>Arquivo recebido no staging privado, já medido, conferido e com hash; nunca servido daqui.</summary>
public sealed record StagedFile(string Path, string OriginalName, string MediaType, long SizeBytes, string Sha256);

/// <summary>
/// Regras puras do comprovante: nome original como metadado, tipo declarado/extensão permitidos e conteúdo
/// estruturalmente compatível (assinatura e marcador final). Esta conferência não é antivírus nem garante que o
/// arquivo seja seguro para abrir no dispositivo.
/// </summary>
public static partial class AttachmentValidation
{
    public const long MaximumBytes = 10 * 1024 * 1024;
    public const int MaximumNameLength = 255;

    private static readonly Dictionary<string, string[]> Extensions = new(StringComparer.Ordinal)
    {
        ["application/pdf"] = [".pdf"],
        ["image/jpeg"] = [".jpg", ".jpeg"],
        ["image/png"] = [".png"],
    };

    private static readonly byte[] JpegStart = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] JpegEnd = [0xFF, 0xD9];
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngHeader = [0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
    private static readonly byte[] PngEnd = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    /// <summary>Último segmento do nome, sem caracteres de controle, em NFC e com no máximo 255 caracteres.</summary>
    public static string? NormalizeName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var segment = name.Replace('\\', '/');
        segment = segment[(segment.LastIndexOf('/') + 1)..];
        var cleaned = new StringBuilder(segment.Length);
        foreach (var character in segment.Normalize(NormalizationForm.FormC))
        {
            var category = char.GetUnicodeCategory(character);
            if (category is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                cleaned.Append(character);
            }
        }

        var result = cleaned.ToString().Trim();
        if (result.Length == 0 || result is "." or "..")
        {
            return null;
        }

        if (result.Length > MaximumNameLength)
        {
            var extension = Path.GetExtension(result);
            extension = extension.Length is > 0 and <= 10 ? extension : string.Empty;
            var stem = result[..(MaximumNameLength - extension.Length)];
            if (char.IsHighSurrogate(stem[^1]))
            {
                stem = stem[..^1];
            }

            result = stem + extension;
        }

        return result;
    }

    /// <summary>Tipo aceito quando o declarado está na lista e a extensão corresponde a ele; senão null.</summary>
    public static string? DeclaredType(string name, string? declared)
    {
        ArgumentNullException.ThrowIfNull(name);
        var type = declared?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return type is not null && Extensions.TryGetValue(type, out var extensions) &&
            extensions.Contains(Path.GetExtension(name).ToLowerInvariant(), StringComparer.Ordinal)
            ? type
            : null;
    }

    /// <summary>Assinatura inicial e marcador final do tipo; arquivo vazio ou truncado não corresponde.</summary>
    public static bool MatchesContent(string mediaType, ReadOnlySpan<byte> content) =>
        MatchesContent(mediaType, content[..Math.Min(content.Length, 64)], content[Math.Max(0, content.Length - 1024)..], content.Length);

    public static bool MatchesContent(string mediaType, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, long length)
    {
        return mediaType switch
        {
            "application/pdf" => length >= 16 && head.StartsWith("%PDF-"u8) && TrimEnd(tail).EndsWith("%%EOF"u8),
            "image/png" => length >= PngSignature.Length + 25 + PngEnd.Length && head.StartsWith(PngSignature) &&
                head[PngSignature.Length..].StartsWith(PngHeader) && tail.EndsWith(PngEnd),
            "image/jpeg" => length >= 6 && head.StartsWith(JpegStart) && tail.EndsWith(JpegEnd),
            _ => false,
        };
    }

    private static ReadOnlySpan<byte> TrimEnd(ReadOnlySpan<byte> value)
    {
        var end = value.Length;
        while (end > 0 && value[end - 1] is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t' or 0)
        {
            end--;
        }

        return value[..end];
    }
}

/// <summary>
/// Volume privado dos comprovantes: `staging/` recebe o envio e `objects/{garagem}/{chave}` guarda o conteúdo
/// aceito, movido do staging no mesmo filesystem. Caminhos derivam só de UUID e de chave hexadecimal gerada pelo
/// servidor e são conferidos sob a raiz; nada vem do cliente. Arquivos ficam com modo 0600.
/// </summary>
public partial class PrivateFileStore
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public PrivateFileStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        StagingDirectory = Path.Combine(Root, "staging");
        ObjectsDirectory = Path.Combine(Root, "objects");
        ExportsDirectory = Path.Combine(Root, "exports");
    }

    public string Root { get; }

    public string StagingDirectory { get; }

    public string ObjectsDirectory { get; }

    /// <summary>Exportações familiares prontas (24 horas), fora do backup operacional.</summary>
    public string ExportsDirectory { get; }

    public static string NewStorageKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static bool IsStorageKey(string? value) => value is not null && StorageKeyPattern().IsMatch(value);

    public string GarageDirectory(Guid garageId) => Under(Path.Combine(ObjectsDirectory, garageId.ToString("N")));

    public string ObjectPath(Guid garageId, string storageKey)
    {
        if (!IsStorageKey(storageKey))
        {
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        }

        return Under(Path.Combine(GarageDirectory(garageId), storageKey));
    }

    public string ExportPath(Guid garageId, string storageKey)
    {
        if (!IsStorageKey(storageKey))
        {
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        }

        return Under(Path.Combine(ExportsDirectory, garageId.ToString("N"), storageKey + ".zip"));
    }

    /// <summary>Cria o arquivo temporário (0600) de uma exportação; o nome final só existe depois de `CompleteExport`.</summary>
    public FileStream CreateExportFile(Guid garageId, string storageKey)
    {
        var target = ExportPath(garageId, storageKey);
        EnsureDirectory(ExportsDirectory);
        EnsureDirectory(Path.GetDirectoryName(target)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFile;
        }

        return new FileStream(target + ".part", options);
    }

    public void CompleteExport(Guid garageId, string storageKey)
    {
        var target = ExportPath(garageId, storageKey);
        File.Move(target + ".part", target, overwrite: false);
    }

    public FileStream? OpenExport(Guid garageId, string storageKey)
    {
        try
        {
            return new FileStream(ExportPath(garageId, storageKey), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void RemoveExport(Guid garageId, string storageKey)
    {
        var target = ExportPath(garageId, storageKey);
        TryDelete(target);
        TryDelete(target + ".part");
    }

    /// <summary>Remove comprovantes e exportações de uma garagem excluída; true quando nada mais existe.</summary>
    public bool RemoveGarage(Guid garageId)
    {
        var removed = true;
        foreach (var directory in new[] { GarageDirectory(garageId), Under(Path.Combine(ExportsDirectory, garageId.ToString("N"))) })
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
                removed = false;
            }
            catch (UnauthorizedAccessException)
            {
                removed = false;
            }
        }

        return removed;
    }

    /// <summary>
    /// Copia o envio para o staging com limite de 10 MiB, hash SHA-256 e conferência de nome, tipo e conteúdo; em
    /// qualquer recusa o staging é removido antes de lançar.
    /// </summary>
    public async Task<StagedFile> StageAsync(Stream content, string? originalName, string? declaredType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var name = AttachmentValidation.NormalizeName(originalName) ?? throw new AttachmentRejectedException(AttachmentRejection.InvalidName);
        var mediaType = AttachmentValidation.DeclaredType(name, declaredType) ?? throw new AttachmentRejectedException(AttachmentRejection.UnsupportedType);
        EnsureDirectory(StagingDirectory);
        var path = Under(Path.Combine(StagingDirectory, $"{Guid.NewGuid():N}.part"));
        try
        {
            long length = 0;
            var head = new byte[64];
            var headLength = 0;
            var tail = new byte[1024];
            var tailLength = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = PrivateFile;
            }

            await using (var output = new FileStream(path, options))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    length += read;
                    if (length > AttachmentValidation.MaximumBytes)
                    {
                        throw new AttachmentRejectedException(AttachmentRejection.TooLarge);
                    }

                    var chunk = buffer.AsSpan(0, read);
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(head.Length - headLength, read);
                        chunk[..take].CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }

                    AppendTail(tail, ref tailLength, chunk);
                    hash.AppendData(chunk);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                output.Flush(flushToDisk: true);
            }

            if (!AttachmentValidation.MatchesContent(mediaType, head.AsSpan(0, headLength), tail.AsSpan(0, tailLength), length))
            {
                throw new AttachmentRejectedException(AttachmentRejection.Content);
            }

            return new StagedFile(path, name, mediaType, length, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>Move o staging para o lugar final (rename atômico no mesmo volume); falha se o destino já existir.</summary>
    public virtual void Promote(StagedFile staged, Guid garageId, string storageKey)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var source = Under(staged.Path);
        if (!source.StartsWith(StagingDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("Staged file is outside the staging area.", nameof(staged));
        }

        var target = ObjectPath(garageId, storageKey);
        EnsureDirectory(ObjectsDirectory);
        EnsureDirectory(GarageDirectory(garageId));
        File.Move(source, target, overwrite: false);
    }

    /// <summary>Abre somente leitura; null quando o arquivo não existe.</summary>
    public FileStream? OpenRead(Guid garageId, string storageKey)
    {
        var path = ObjectPath(garageId, storageKey);
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Remove o conteúdo final; true quando ele não existe mais (idempotente).</summary>
    public virtual bool Remove(Guid garageId, string storageKey)
    {
        try
        {
            File.Delete(ObjectPath(garageId, storageKey));
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Discard(StagedFile? staged)
    {
        if (staged is not null)
        {
            TryDelete(Under(staged.Path));
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AppendTail(byte[] tail, ref int tailLength, ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length >= tail.Length)
        {
            chunk[^tail.Length..].CopyTo(tail);
            tailLength = tail.Length;
            return;
        }

        var keep = Math.Min(tailLength, tail.Length - chunk.Length);
        tail.AsSpan(tailLength - keep, keep).CopyTo(tail);
        chunk.CopyTo(tail.AsSpan(keep));
        tailLength = keep + chunk.Length;
    }

    internal static void EnsureDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, PrivateDirectory);
        }
    }

    private string Under(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("Path is outside the private file root.", nameof(path));
        }

        return full;
    }

    [GeneratedRegex("^[a-f0-9]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex StorageKeyPattern();
}
