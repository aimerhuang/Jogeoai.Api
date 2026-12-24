using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>共用运行表的租户边界查询。</summary>
public sealed class VisibilityRunQueryStore(MySqlDatabase database) : IVisibilityRunQueryStore
{
    private static readonly HashSet<string> Statuses = ["queued", "running", "succeeded", "partial_failed", "failed", "cancelled"];
    private sealed record RunCursor(DateTimeOffset SnapshotAt, DateTimeOffset LastAt, Guid LastId, string Scope);

    /// <inheritdoc />
    public async Task<VisibilityRunReplay?> FindReplayAsync(Guid tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), BIN_TO_UUID(site_id), status, total_checks, created_at,
                   succeeded_checks, failed_checks, http_request_hash, BIN_TO_UUID(collection_preview_id), requested_by,
                   (SELECT JSON_UNQUOTE(JSON_EXTRACT(re.request_options,'$.requiredWebExecutor')) FROM run_engines re
                    WHERE re.run_id=visibility_runs.id AND re.provider='domestic_collector' LIMIT 1)
            FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;
            """, connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var run = new VisibilityRunCreated(Guid.Parse(reader.GetString(0)), reader.GetString(2), reader.GetInt32(3),
            Utc(reader.GetDateTime(4)), reader.GetInt32(5), reader.GetInt32(6), reader.IsDBNull(10) ? null : reader.GetString(10));
        return new VisibilityRunReplay(run, Guid.Parse(reader.GetString(1)),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : Guid.Parse(reader.GetString(8)),
            reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    /// <inheritdoc />
    public async Task<CursorPage<VisibilityRunSummary>> ListSiteRunsAsync(Guid tenantId, Guid siteId, string? status,
        DateTimeOffset? from, DateTimeOffset? to, string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw Error("INVALID_LIMIT", "limit 必须在 1–100。", 400);
        status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (status is not null && !Statuses.Contains(status)) throw Error("INVALID_STATUS", "运行状态无效。", 400);
        if (from > to) throw Error("INVALID_TIME_RANGE", "from 不能晚于 to。", 400);
        var fromUtc = from?.ToUniversalTime();
        var toUtc = to?.ToUniversalTime();
        var scope = Hash(JsonSerializer.Serialize(new { tenantId, siteId, status, fromUtc, toUtc }));
        RunCursor? position = null;
        if (cursor is not null)
        {
            try
            {
                if (cursor.Length > 2048) throw new FormatException();
                position = JsonSerializer.Deserialize<RunCursor>(Convert.FromBase64String(cursor));
                if (position is null || position.Scope != scope || position.LastId == Guid.Empty
                    || position.LastAt > position.SnapshotAt || position.SnapshotAt > DateTimeOffset.UtcNow.AddMinutes(1))
                    throw new FormatException();
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
            { throw Error("INVALID_CURSOR", "游标与当前运行筛选条件不匹配。", 400); }
        }
        var snapshotAt = position?.SnapshotAt ?? DateTimeOffset.UtcNow;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using (var site = new MySqlCommand("SELECT 1 FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);", connection))
        {
            site.Parameters.AddWithValue("@tenant", tenantId.ToString());
            site.Parameters.AddWithValue("@site", siteId.ToString());
            if (await site.ExecuteScalarAsync(cancellationToken) is null)
                throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        }
        var sql = new StringBuilder("""
            SELECT BIN_TO_UUID(r.id), r.status, r.total_checks, r.succeeded_checks, r.failed_checks,
                   r.created_at, r.started_at, r.completed_at, r.error_code, r.error_message,
                   (SELECT e.provider FROM run_engines e WHERE e.run_id = r.id ORDER BY e.sort_order LIMIT 1),
                   (SELECT JSON_UNQUOTE(JSON_EXTRACT(re.request_options,'$.requiredWebExecutor')) FROM run_engines re
                    WHERE re.run_id=r.id AND re.provider='domestic_collector' LIMIT 1)
            FROM visibility_runs r
            WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site)
              AND r.created_at <= @snapshot
            """);
        // The administrator's web node test runs are not the brand's runs (design 9.2); the task monitor lists them.
        sql.Append(" AND ").Append(TestRunSql.ExcludeRun("r"));
        if (status is not null) sql.Append(" AND r.status = @status");
        if (fromUtc is not null) sql.Append(" AND r.created_at >= @from");
        if (toUtc is not null) sql.Append(" AND r.created_at <= @to");
        if (position is not null) sql.Append(" AND (r.created_at > @last OR (r.created_at = @last AND r.id > UUID_TO_BIN(@lastId)))");
        sql.Append(" ORDER BY r.created_at, r.id LIMIT @limit;");
        await using var command = new MySqlCommand(sql.ToString(), connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        command.Parameters.AddWithValue("@snapshot", snapshotAt.UtcDateTime);
        command.Parameters.AddWithValue("@limit", limit + 1);
        if (status is not null) command.Parameters.AddWithValue("@status", status);
        if (fromUtc is not null) command.Parameters.AddWithValue("@from", fromUtc.Value.UtcDateTime);
        if (toUtc is not null) command.Parameters.AddWithValue("@to", toUtc.Value.UtcDateTime);
        if (position is not null)
        {
            command.Parameters.AddWithValue("@last", position.LastAt.UtcDateTime);
            command.Parameters.AddWithValue("@lastId", position.LastId.ToString());
        }
        var rows = new List<(VisibilityRunSummary Summary, DateTimeOffset CreatedAt)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var createdAt = Utc(reader.GetDateTime(5));
                var summary = new VisibilityRunSummary(Guid.Parse(reader.GetString(0)), siteId, reader.GetString(1),
                    reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), createdAt,
                    reader.IsDBNull(6) ? null : Utc(reader.GetDateTime(6)),
                    reader.IsDBNull(7) ? null : Utc(reader.GetDateTime(7)),
                    PublicReasonCodes.Code(reader.IsDBNull(8) ? null : reader.GetString(8)),
                    PublicReasonCodes.Message(PublicReasonCodes.Code(reader.IsDBNull(8) ? null : reader.GetString(8))),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    RequiredWebExecutor: reader.IsDBNull(11) ? null : reader.GetString(11));
                rows.Add((summary, createdAt));
            }
        }
        var platforms = await PlatformKeysAsync(connection, rows.Select(row => row.Summary.RunId).ToArray(), cancellationToken);
        // 只有国内平台的周期 Run 会有未采集的检测：只为它们多读一次。
        var notCollected = await AppCollectionStore.CountNotCollectedAsync(connection, tenantId, rows
            .Where(row => MonitoringProviders.IsPlatformChannel(row.Summary.Provider)).Select(row => row.Summary.RunId).ToArray(), cancellationToken);
        for (var i = 0; i < rows.Count; i++)
            rows[i] = (rows[i].Summary with
            {
                PlatformKeys = platforms.GetValueOrDefault(rows[i].Summary.RunId, []),
                CancelledChecks = notCollected.GetValueOrDefault(rows[i].Summary.RunId),
            }, rows[i].CreatedAt);
        var androidRuns = rows.Where(row => row.Summary.RequiredWebExecutor == "android_browser").Select(row => row.Summary.RunId).ToArray();
        if (androidRuns.Length > 0)
        {
            var analyzed = await CountAndroidAnalyzedAsync(connection, tenantId, androidRuns, cancellationToken);
            for (var i = 0; i < rows.Count; i++)
                if (analyzed.TryGetValue(rows[i].Summary.RunId, out var work))
                    rows[i] = (ApplyAndroidAnalysis(rows[i].Summary, work), rows[i].CreatedAt);
        }
        var next = rows.Count > limit
            ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new RunCursor(snapshotAt,
                rows[limit - 1].CreatedAt, rows[limit - 1].Summary.RunId, scope)))
            : null;
        return new CursorPage<VisibilityRunSummary>(rows.Take(limit).Select(row => row.Summary).ToArray(), next);
    }

    /// <summary>每个运行包含的平台标识（目录顺序，不重复）。运行标识须已按租户核对。</summary>
    internal static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> PlatformKeysAsync(MySqlConnection connection,
        IReadOnlyList<Guid> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0) return new Dictionary<Guid, IReadOnlyList<string>>();
        var rows = await DomesticCollectorStore.QueryRowsAsync(connection, null, $"""
            SELECT DISTINCT BIN_TO_UUID(e.run_id), e.engine FROM run_engines e
            WHERE e.run_id IN ({string.Join(",", runIds.Select((_, i) => $"UUID_TO_BIN(@run{i})"))});
            """, ct, runIds.Select((id, i) => (object)($"@run{i}", id.ToString())).ToArray());
        return rows.GroupBy(row => Guid.Parse(row[0])).ToDictionary(group => group.Key,
            group => (IReadOnlyList<string>)PlatformIdentity.InOrder(group.Select(row => PlatformIdentity.Key(row[1])).Distinct(StringComparer.Ordinal)).ToArray());
    }

    internal static VisibilityRunSummary ApplyAndroidAnalysis(VisibilityRunSummary run, (int Completed, int Failed) work)
        => run with { AnalyzedChecks = work.Completed, AnalysisStatus = work.Failed > 0 ? "failed"
            : work.Completed == run.SucceededChecks && run.CompletedAt is not null ? "completed" : "in_progress" };

    internal static async Task<Dictionary<Guid, (int Completed, int Failed)>> CountAndroidAnalyzedAsync(MySqlConnection connection, Guid tenantId,
        IReadOnlyList<Guid> runIds, CancellationToken ct)
    {
        var args = runIds.Select((id, i) => (object)($"@run{i}", id.ToString())).ToList();
        args.Add(("@tenant", tenantId.ToString()));
        var rows = await DomesticCollectorStore.QueryRowsAsync(connection, null, $"""
            SELECT BIN_TO_UUID(c.run_id), SUM(w.status='completed'), SUM(w.status='failed') FROM visibility_checks c
            JOIN site_analysis_state st ON st.site_id=c.site_id
            JOIN analysis_check_work w ON w.release_id=st.published_release_id AND w.check_id=c.id
            WHERE c.tenant_id=UUID_TO_BIN(@tenant) AND c.status='succeeded'
              AND c.run_id IN ({string.Join(",", runIds.Select((_, i) => $"UUID_TO_BIN(@run{i})"))})
            GROUP BY c.run_id;
            """, ct, args.ToArray());
        return rows.ToDictionary(r => Guid.Parse(r[0]), r => (int.Parse(r[1]), int.Parse(r[2])));
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static CollectorStoreException Error(string code, string message, int status) => new(code, message, status);
}
