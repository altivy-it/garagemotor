using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GarageMotor.Api.Garages;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using NpgsqlTypes;

namespace GarageMotor.Api.Search;

public sealed record SearchHit(string RecordKind, Guid Id, long Version, string Text, DateOnly? OccurredOn, Guid? VehicleId, float Rank);

public sealed record AuditHit(Guid Id, DateTime OccurredUtc, string Action, string ActorId, string? TargetId, string[] ChangedFields);

public sealed record SearchPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>
/// Busca textual (T072). Registros: membros ativos, só campos descritivos de FR-031, sempre filtrados pela garagem do
/// contexto (RLS e `garage_id`), em ordem de relevância com desempate por tipo e id. Auditoria: owner ativo, eventos dos
/// últimos 90 dias por ação, ator pseudonimizado, alvo e nomes de campos, do mais recente para o mais antigo. A consulta
/// vai sempre como parâmetro para `websearch_to_tsquery`; cursores são opacos e vinculados à garagem e à consulta.
/// </summary>
public sealed class SearchStore(GarageStore garages)
{
    public const int MaximumQueryLength = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Cada ramo lê só o campo descritivo permitido; o documento é a mesma expressão dos índices GIN da 009.
    private const string RecordsSql =
        """
        WITH q AS (SELECT garagemotor.search_query('pg_catalog.portuguese', @q) AS query),
        hits AS (
            SELECT 'commitment'::text AS kind, c.commitment_id AS id, c.version, c.title::text AS text, NULL::date AS occurred_on, c.vehicle_id,
                   ts_rank(garagemotor.search_document(c.title), q.query) AS rank
            FROM garagemotor.commitments c, q WHERE c.garage_id = @g AND garagemotor.search_document(c.title) @@ q.query
            UNION ALL
            SELECT 'expense', e.expense_id, e.version, e.description::text, e.spent_on, e.vehicle_id,
                   ts_rank(garagemotor.search_document(e.description), q.query)
            FROM garagemotor.expenses e, q WHERE e.garage_id = @g AND garagemotor.search_document(e.description) @@ q.query
            UNION ALL
            SELECT 'fuel', f.fuel_record_id, f.version, f.station::text, f.occurred_on, f.vehicle_id,
                   ts_rank(garagemotor.search_document(f.station), q.query)
            FROM garagemotor.fuel_records f, q WHERE f.garage_id = @g AND garagemotor.search_document(f.station) @@ q.query
            UNION ALL
            SELECT 'garage', g.garage_id, g.version, g.name::text, NULL::date, NULL::uuid,
                   ts_rank(garagemotor.search_document(g.name), q.query)
            FROM garagemotor.garages g, q WHERE g.garage_id = @g AND garagemotor.search_document(g.name) @@ q.query
            UNION ALL
            SELECT 'maintenance', m.maintenance_id, m.version, m.description::text, m.completed_on, m.vehicle_id,
                   ts_rank(garagemotor.search_document(m.description), q.query)
            FROM garagemotor.maintenance m, q WHERE m.garage_id = @g AND garagemotor.search_document(m.description) @@ q.query
            UNION ALL
            SELECT 'plan', p.plan_id, p.version, p.title::text, NULL::date, p.vehicle_id,
                   ts_rank(garagemotor.search_document(p.title), q.query)
            FROM garagemotor.maintenance_plans p, q WHERE p.garage_id = @g AND garagemotor.search_document(p.title) @@ q.query
            UNION ALL
            SELECT 'vehicle', v.vehicle_id, v.version, (v.label || ' ' || v.brand || ' ' || v.model)::text, NULL::date, v.vehicle_id,
                   ts_rank(garagemotor.search_document(v.label || ' ' || v.brand || ' ' || v.model), q.query)
            FROM garagemotor.vehicles v, q WHERE v.garage_id = @g AND garagemotor.search_document(v.label || ' ' || v.brand || ' ' || v.model) @@ q.query
        )
        SELECT kind, id, version, text, occurred_on, vehicle_id, rank::real
        FROM hits
        WHERE @after_rank::real IS NULL OR rank::real < @after_rank OR (rank::real = @after_rank AND (kind, id) > (@after_kind::text, @after_id::uuid))
        ORDER BY rank::real DESC, kind, id
        LIMIT @take
        """;

    private const string AuditSql =
        """
        SELECT event_id, occurred_utc, action, actor_id, target_id, changed_fields
        FROM garagemotor.audit_events
        WHERE garage_id = @g
          AND occurred_utc >= clock_timestamp() - interval '90 days'
          AND garagemotor.audit_search_document(action, actor_id, target_id, changed_fields) @@ garagemotor.search_query('pg_catalog.simple', @q)
          AND (@after_time::timestamptz IS NULL OR (occurred_utc, event_id) < (@after_time, @after_id::uuid))
        ORDER BY occurred_utc DESC, event_id DESC
        LIMIT @take
        """;

    private readonly GarageStore garages = garages ?? throw new ArgumentNullException(nameof(garages));

    public static bool IsValidQuery(string? q) => q is { Length: >= 1 and <= MaximumQueryLength } && !string.IsNullOrWhiteSpace(q) && !q.Contains('\0', StringComparison.Ordinal);

    public Task<StoreResult<SearchPage<SearchHit>>> SearchRecordsAsync(Guid actorId, Guid garageId, string q, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        (float Rank, string Kind, Guid Id)? after = null;
        if (!IsValidQuery(q) || (cursor is not null && (after = DecodeRecordCursor(garageId, q, cursor)) is null))
        {
            return Task.FromResult(StoreResults.Fail<SearchPage<SearchHit>>(StoreStatus.BadRequest));
        }

        return garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, _, token) =>
        {
            if (await IsEmptyAsync(connection, transaction, "pg_catalog.portuguese", q, token))
            {
                return StoreResults.Fail<SearchPage<SearchHit>>(StoreStatus.BadRequest);
            }

            await using var command = new NpgsqlCommand(RecordsSql, connection, transaction);
            command.Parameters.AddWithValue("q", q);
            command.Parameters.AddWithValue("g", garageId);
            command.Parameters.Add(new NpgsqlParameter("after_rank", NpgsqlDbType.Real) { Value = after is null ? DBNull.Value : after.Value.Rank });
            command.Parameters.Add(new NpgsqlParameter("after_kind", NpgsqlDbType.Text) { Value = after is null ? DBNull.Value : after.Value.Kind });
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Value.Id });
            command.Parameters.AddWithValue("take", limit + 1);
            var rows = new List<SearchHit>();
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                while (await reader.ReadAsync(token))
                {
                    rows.Add(new SearchHit(reader.GetString(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4), reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetFloat(6)));
                }
            }

            var page = rows.Take(limit).ToArray();
            var next = rows.Count > limit ? EncodeRecordCursor(garageId, q, page[^1]) : null;
            return StoreResults.Ok(new SearchPage<SearchHit>(page, next));
        }, cancellationToken);
    }

    public Task<StoreResult<SearchPage<AuditHit>>> SearchAuditAsync(Guid actorId, Guid garageId, string q, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        (DateTime Time, Guid Id)? after = null;
        if (!IsValidQuery(q) || (cursor is not null && (after = DecodeAuditCursor(garageId, q, cursor)) is null))
        {
            return Task.FromResult(StoreResults.Fail<SearchPage<AuditHit>>(StoreStatus.BadRequest));
        }

        return garages.ExecuteAsMemberAsync(actorId, garageId, async (connection, transaction, role, token) =>
        {
            if (role != GarageRole.Owner)
            {
                return StoreResults.Fail<SearchPage<AuditHit>>(StoreStatus.Forbidden);
            }

            if (await IsEmptyAsync(connection, transaction, "pg_catalog.simple", q, token))
            {
                return StoreResults.Fail<SearchPage<AuditHit>>(StoreStatus.BadRequest);
            }

            await using var command = new NpgsqlCommand(AuditSql, connection, transaction);
            command.Parameters.AddWithValue("q", q);
            command.Parameters.AddWithValue("g", garageId);
            command.Parameters.Add(new NpgsqlParameter("after_time", NpgsqlDbType.TimestampTz) { Value = after is null ? DBNull.Value : after.Value.Time });
            command.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = after is null ? DBNull.Value : after.Value.Id });
            command.Parameters.AddWithValue("take", limit + 1);
            var rows = new List<AuditHit>();
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                while (await reader.ReadAsync(token))
                {
                    rows.Add(new AuditHit(reader.GetGuid(0), reader.GetDateTime(1), reader.GetString(2), reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<string[]>(5)));
                }
            }

            var page = rows.Take(limit).ToArray();
            var next = rows.Count > limit ? EncodeAuditCursor(garageId, q, page[^1]) : null;
            return StoreResults.Ok(new SearchPage<AuditHit>(page, next));
        }, cancellationToken);
    }

    /// <summary>Recurso fechado do resultado: só o texto descritivo pesquisado, a data e o veículo do registro.</summary>
    public static string Serialize(SearchHit hit) => JsonSerializer.Serialize(
        new
        {
            id = hit.Id,
            version = hit.Version,
            kind = "searchResult",
            attributes = new
            {
                recordKind = hit.RecordKind,
                text = hit.Text,
                occurredOn = hit.OccurredOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                vehicleId = hit.VehicleId,
            },
        },
        JsonOptions);

    public static string Serialize(AuditHit hit) => JsonSerializer.Serialize(
        new
        {
            id = hit.Id,
            occurredUtc = DateTime.SpecifyKind(hit.OccurredUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
            action = hit.Action,
            actorId = hit.ActorId,
            targetId = hit.TargetId,
            changedFields = hit.ChangedFields,
        },
        JsonOptions);

    private static async Task<bool> IsEmptyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string config, string q, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT numnode(garagemotor.search_query(@config::regconfig, @q))", connection, transaction);
        command.Parameters.AddWithValue("config", config);
        command.Parameters.AddWithValue("q", q);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0;
    }

    private static string QueryHash(string q) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(q)).AsSpan(0, 16));

    private static string EncodeRecordCursor(Guid garageId, string q, SearchHit last) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(
        $"s1|{garageId:N}|{QueryHash(q)}|{BitConverter.SingleToInt32Bits(last.Rank).ToString(CultureInfo.InvariantCulture)}|{last.RecordKind}|{last.Id:N}"));

    private static (float, string, Guid)? DecodeRecordCursor(Guid garageId, string q, string value)
    {
        var parts = Decode(value, "s1", garageId, q, 6);
        return parts is not null &&
            int.TryParse(parts[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var bits) &&
            parts[4] is "commitment" or "expense" or "fuel" or "garage" or "maintenance" or "plan" or "vehicle" &&
            Guid.TryParseExact(parts[5], "N", out var id) &&
            BitConverter.Int32BitsToSingle(bits) is var rank && float.IsFinite(rank)
            ? (rank, parts[4], id)
            : null;
    }

    private static string EncodeAuditCursor(Guid garageId, string q, AuditHit last) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(
        $"a1|{garageId:N}|{QueryHash(q)}|{DateTime.SpecifyKind(last.OccurredUtc, DateTimeKind.Utc).Ticks.ToString(CultureInfo.InvariantCulture)}|{last.Id:N}"));

    private static (DateTime, Guid)? DecodeAuditCursor(Guid garageId, string q, string value)
    {
        var parts = Decode(value, "a1", garageId, q, 5);
        return parts is not null &&
            long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks is > 0 && ticks <= DateTime.MaxValue.Ticks &&
            Guid.TryParseExact(parts[4], "N", out var id)
            ? (new DateTime(ticks, DateTimeKind.Utc), id)
            : null;
    }

    private static string[]? Decode(string value, string version, Guid garageId, string q, int count)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(value)).Split('|');
            return parts.Length == count && parts[0] == version &&
                Guid.TryParseExact(parts[1], "N", out var scope) && scope == garageId &&
                string.Equals(parts[2], QueryHash(q), StringComparison.Ordinal)
                ? parts
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
