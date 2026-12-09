using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace GarageMotor.Api.Operations.Backup;

/// <summary>Falha de backup/restauração com código estável e sem dados (ids, caminhos ou valores).</summary>
public sealed class BackupException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record BackupTable(string Name, string Path, long Rows, string Sha256, long SizeBytes);

public sealed record BackupFile(string Path, Guid GarageId, string StorageKey, string Sha256, long SizeBytes);

/// <summary>
/// Manifesto da cópia operacional. `AuthoritySequence` é a sequência da autoridade de exclusões no instante do snapshot
/// (cota inferior para o estado exigido na restauração); o próprio estado operacional nunca entra na cópia.
/// </summary>
public sealed record BackupManifest(
    string Format,
    int FormatVersion,
    Guid BackupId,
    DateTime CreatedUtc,
    Guid SourceInstanceId,
    long AuthoritySequence,
    string SchemaFingerprint,
    Guid[] GarageIds,
    Guid? DerivedFrom,
    BackupTable[] Tables,
    BackupFile[] Files);

/// <summary>Metadados de tabela do schema de domínio, lidos do catálogo do PostgreSQL.</summary>
public sealed record DomainTable(string Name, string[] Columns, bool HasGarageId, bool HasCreatedUtc, string[] PrimaryKey);

/// <summary>Formato, layout e utilidades comuns da cópia operacional (T064).</summary>
public static class BackupFormat
{
    public const string Format = "garagemotor-backup";
    public const int FormatVersion = 1;
    public const string ManifestName = "manifest.json";
    public const string ManifestHashName = "manifest.sha256";

    /// <summary>Fora da cópia: sessões, códigos e tentativas de recuperação (nunca reativados) e exportações de 24 h.</summary>
    public static readonly IReadOnlySet<string> ExcludedTables = new HashSet<string>(StringComparer.Ordinal)
    {
        "sessions", "recovery_batches", "recovery_codes", "recovery_attempts", "exports",
    };

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static async Task<(string Sha256, long Size)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return (Convert.ToHexStringLower(hash), stream.Length);
    }

    /// <summary>Tabelas de domínio copiadas, em ordem de dependência (pais antes dos filhos).</summary>
    public static async Task<IReadOnlyList<DomainTable>> ReadDomainTablesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var tables = new Dictionary<string, DomainTable>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(
            """
            SELECT c.relname,
                   array_agg(a.attname::text ORDER BY a.attnum),
                   COALESCE((SELECT array_agg(k.attname::text ORDER BY array_position(i.indkey::int2[], k.attnum))
                             FROM pg_index i JOIN pg_attribute k ON k.attrelid = i.indrelid AND k.attnum = ANY (i.indkey)
                             WHERE i.indrelid = c.oid AND i.indisprimary), ARRAY[]::text[])
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            GROUP BY c.oid, c.relname
            """,
            connection,
            transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                if (ExcludedTables.Contains(name))
                {
                    continue;
                }

                var columns = reader.GetFieldValue<string[]>(1);
                tables[name] = new DomainTable(name, columns, columns.Contains("garage_id"), columns.Contains("created_utc"), reader.GetFieldValue<string[]>(2));
            }
        }

        var edges = new List<(string Child, string Parent)>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT child.relname, parent.relname
            FROM pg_constraint f
            JOIN pg_class child ON child.oid = f.conrelid
            JOIN pg_class parent ON parent.oid = f.confrelid
            WHERE f.contype = 'f' AND f.connamespace = 'garagemotor'::regnamespace AND f.conparentid = 0
            """,
            connection,
            transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                edges.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        // Ordenação topológica estável; autorreferência (compromisso anterior) é atendida pela ordem de criação.
        var ordered = new List<DomainTable>();
        var remaining = new SortedSet<string>(tables.Keys, StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(name => !edges.Any(edge => edge.Child == name && edge.Parent != name && remaining.Contains(edge.Parent)))
                ?? throw new BackupException("schema-cycle");
            ordered.Add(tables[next]);
            remaining.Remove(next);
        }

        return ordered;
    }

    /// <summary>Impressão digital do schema copiado (tabelas, colunas e tipos), conferida antes de restaurar.</summary>
    public static async Task<string> SchemaFingerprintAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname || '|' || a.attname || ':' || format_type(a.atttypid, a.atttypmod) || ':' || a.attnotnull::text
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname = 'garagemotor' AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            ORDER BY c.relname, a.attnum
            """,
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var line = reader.GetString(0);
            if (!ExcludedTables.Contains(line[..line.IndexOf('|', StringComparison.Ordinal)]))
            {
                lines.Add(line);
            }
        }

        return Sha256Hex(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
    }

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>Lista literal de UUIDs (formatados pelo próprio tipo, sem entrada externa) para uso dentro de COPY.</summary>
    public static string UuidArrayLiteral(IEnumerable<Guid> ids) => "'{" + string.Join(',', ids.Select(id => id.ToString("D"))) + "}'::uuid[]";

    /// <summary>Lê o manifesto conferindo antes o hash registrado ao lado dele.</summary>
    public static async Task<(BackupManifest Manifest, byte[] ManifestSha256)> ReadManifestAsync(string directory, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(directory, ManifestName);
        var hashPath = Path.Combine(directory, ManifestHashName);
        if (!File.Exists(manifestPath) || !File.Exists(hashPath))
        {
            throw new BackupException("snapshot-incomplete");
        }

        var bytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
        var hash = SHA256.HashData(bytes);
        var recorded = (await File.ReadAllTextAsync(hashPath, cancellationToken)).Trim();
        if (!string.Equals(recorded, Convert.ToHexStringLower(hash), StringComparison.Ordinal))
        {
            throw new BackupException("snapshot-integrity");
        }

        BackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            throw new BackupException("snapshot-integrity");
        }

        if (manifest is null || manifest.Format != Format || manifest.FormatVersion != FormatVersion || manifest.Tables is null || manifest.Files is null || manifest.GarageIds is null)
        {
            throw new BackupException("snapshot-format");
        }

        return (manifest, hash);
    }

    /// <summary>
    /// Verificação completa: manifesto íntegro, cada arquivo listado presente com tamanho e SHA-256 corretos, caminhos
    /// relativos dentro da cópia e nenhum arquivo além dos listados.
    /// </summary>
    public static async Task<(BackupManifest Manifest, byte[] ManifestSha256)> VerifyAsync(string directory, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            throw new BackupException("snapshot-missing");
        }

        var (manifest, hash) = await ReadManifestAsync(root, cancellationToken);
        var expected = new Dictionary<string, (string Sha, long Size)>(StringComparer.Ordinal);
        foreach (var table in manifest.Tables)
        {
            expected[table.Path] = (table.Sha256, table.SizeBytes);
        }

        foreach (var file in manifest.Files)
        {
            expected[file.Path] = (file.Sha256, file.SizeBytes);
        }

        foreach (var (relative, (sha, size)) in expected)
        {
            var full = Resolve(root, relative);
            if (!File.Exists(full))
            {
                throw new BackupException("snapshot-incomplete");
            }

            var actual = await HashFileAsync(full, cancellationToken);
            if (actual.Size != size || !string.Equals(actual.Sha256, sha, StringComparison.Ordinal))
            {
                throw new BackupException("snapshot-integrity");
            }
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative is not ManifestName and not ManifestHashName && !expected.ContainsKey(relative))
            {
                throw new BackupException("snapshot-integrity");
            }
        }

        return (manifest, hash);
    }

    public static string Resolve(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative) || relative.Contains('\\', StringComparison.Ordinal) ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new BackupException("snapshot-format");
        }

        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new BackupException("snapshot-format");
        }

        return full;
    }

    public static async Task WriteManifestAsync(string directory, BackupManifest manifest, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        await WritePrivateFileAsync(Path.Combine(directory, ManifestName), bytes, cancellationToken);
        await WritePrivateFileAsync(Path.Combine(directory, ManifestHashName), Encoding.ASCII.GetBytes(Sha256Hex(bytes) + "\n"), cancellationToken);
    }

    public static FileStream CreatePrivateFile(string path)
    {
        Documents.PrivateFileStore.EnsureDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    public static async Task WritePrivateFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using var stream = CreatePrivateFile(path);
        await stream.WriteAsync(bytes, cancellationToken);
    }

    /// <summary>Copia conferindo tamanho e SHA-256 esperados; o destino parcial é removido na divergência.</summary>
    public static async Task CopyVerifiedAsync(string source, string target, string sha256, long size, string failureCode, CancellationToken cancellationToken)
    {
        if (!File.Exists(source))
        {
            throw new BackupException(failureCode);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long copied = 0;
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = CreatePrivateFile(target))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                copied += read;
            }
        }

        if (copied != size || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.Ordinal))
        {
            File.Delete(target);
            throw new BackupException(failureCode);
        }
    }

    /// <summary>
    /// Registros de um CSV do PostgreSQL (RFC 4180, campos com aspas podem conter quebras de linha). Cada item traz o
    /// texto bruto do registro, incluindo o terminador, e o valor sem aspas da coluna pedida.
    /// </summary>
    public static IEnumerable<(string Raw, string? Field)> ReadCsvRecords(TextReader reader, int fieldIndex)
    {
        var raw = new StringBuilder();
        var field = new StringBuilder();
        string? wanted = null;
        var index = 0;
        var inQuotes = false;
        var fieldWasQuoted = false;
        int next;
        while ((next = reader.Read()) >= 0)
        {
            var character = (char)next;
            raw.Append(character);
            if (inQuotes)
            {
                if (character == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        raw.Append((char)reader.Read());
                        field.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(character);
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inQuotes = true;
                    fieldWasQuoted = true;
                    break;
                case ',':
                    if (index == fieldIndex)
                    {
                        wanted = field.Length == 0 && !fieldWasQuoted ? null : field.ToString();
                    }

                    index++;
                    field.Clear();
                    fieldWasQuoted = false;
                    break;
                case '\n':
                    if (index == fieldIndex)
                    {
                        wanted = field.Length == 0 && !fieldWasQuoted ? null : field.ToString().TrimEnd('\r');
                    }

                    yield return (raw.ToString(), wanted);
                    raw.Clear();
                    field.Clear();
                    wanted = null;
                    index = 0;
                    fieldWasQuoted = false;
                    break;
                default:
                    field.Append(character);
                    break;
            }
        }

        if (raw.Length > 0)
        {
            if (index == fieldIndex)
            {
                wanted = field.Length == 0 && !fieldWasQuoted ? null : field.ToString();
            }

            yield return (raw.ToString(), wanted);
        }
    }
}
