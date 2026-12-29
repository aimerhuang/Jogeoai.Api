using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>从实际采集任务和同一监控快照生成免费体检报告。</summary>
public sealed class FreeCheckReportService(MySqlDatabase database, IAnalyticsQueryStore analytics,
    IOptions<FreeCheckOptions> options) : IFreeCheckReportService
{
    private const int MaxCacheBytes = 1_048_576;
    // The mail job writes the interpretation within minutes after the report is ready. A page that still waits after this long would wait for nothing,
    // for example because the mail settings are gone.
    private static readonly TimeSpan InsightWait = TimeSpan.FromMinutes(30);
    // This JSON is stored in MySQL, never embedded in HTML. Keep Chinese answers in UTF-8.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private sealed record Order(Guid Id, Guid Site, Guid Run, FreeCheckInput Input, int Total, DateTimeOffset Created, DateTimeOffset Expires,
        DateTimeOffset Now, DateTimeOffset? Collected, DateTimeOffset? Ready, string? Basis, string? Cache);
    private sealed record Check(Guid Id, int PromptIndex, string Prompt, string Engine, string Status, bool AnalysisFinished,
        bool SentimentPending, string Signature, int TaskAttempts, bool TaskInFlight, long TaskIdleSeconds);
    private sealed record CachedReport(FreeCheckReportView Report, string? SnapshotToken = null, DateTimeOffset? SnapshotExpiresAt = null);
    private sealed record Progress(Order Order, List<Check> Checks, bool Ready, bool Stalled, FreeCheckEmailDeliveryView? Email, string InsightStatus, FreeCheckInsight? Insight);

    /// <inheritdoc />
    public async Task<FreeCheckResult> GetAsync(string token, bool unlocked, CancellationToken ct)
    {
        if (!FreeCheckDefinition.IsToken(token)) throw FreeCheckStore.NotFound();
        var hash = FreeCheckDefinition.HashToken(token);
        var (order, checks, ready, stalled, email, insightStatus, insight) = await ReadProgressAsync(hash, ct);
        var prompts = checks.GroupBy(c => c.PromptIndex).OrderBy(g => g.Key).Select(g => g.First().Prompt).ToArray();
        var completed = checks.Count(c => c.Status is "succeeded" or "failed" or "cancelled");
        // The platforms this check really asked, whatever the current list is; same order as when it was created.
        var engines = checks.Select(c => c.Engine).ToHashSet(StringComparer.Ordinal);
        var platforms = AppChannelDefinition.Platforms.Where(p => engines.Contains(p.Code)).Select(p => new FreeCheckPlatform(p.Code, p.DisplayName)).ToArray();
        FreeCheckResult Result(FreeCheckReportView? report) => new(report is null ? "generating" : "ready", order.Input.BrandName,
            order.Input.Category, order.Input.CompetitorName, prompts, completed, order.Total, unlocked, report, platforms, order.Created,
            order.Expires, email, report is null ? null : insight, report is null ? null
                // The conditions under which the mail job does not even ask the model, known here already.
                : insightStatus == FreeCheckInsightStatuses.Pending && (!options.Value.InsightEnabled || report.Matrix.Count(cell => cell.Status == "done") < FreeCheckInsightRules.MinAnswers)
                    ? FreeCheckInsightStatuses.None : insightStatus);
        if (!ready)
        {
            // Nothing more can arrive: stop waiting for the collection window. The regular deadline pass turns these
            // tasks into "not collected" within its next round, and a later poll then finds the report ready.
            if (stalled) await EndStalledTasksAsync(order.Run, ct);
            return Result(null);
        }

        var basis = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', checks.Select(c => c.Signature)))));
        var cached = order.Basis == basis && order.Cache is not null ? JsonSerializer.Deserialize<CachedReport>(order.Cache, Json) : null;
        if (cached is not null && (!unlocked || cached.SnapshotToken is null))
            return Result(unlocked ? cached.Report : cached.Report.ForGuest());

        var (report, meta) = await BuildAsync(order, checks, cached, ct);
        await SaveAsync(hash, order.Basis, basis, report, meta, ct);
        return Result(unlocked ? report : report.ForGuest());
    }

    // Keep the order lock only while observing the state and stamping the first collection time. Building a monitoring
    // snapshot uses separate connections and takes the site's lock. Overlapping builds publish with a compare-and-swap.
    private async Task<Progress> ReadProgressAsync(string hash, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await FreeCheckSchema.RequireAsync(c, null, ct);
        var reputation = await ReputationSchema.ExistsAsync(c, ct);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var order = await LoadOrderAsync(c, t, hash, ct);
        var checks = await LoadChecksAsync(c, t, order, reputation, ct);
        if (checks.Count != order.Total || checks.Count == 0) throw Inconsistent();
        var analyzed = checks.All(check => check.Status is "failed" or "cancelled" || check.Status == "succeeded" && check.AnalysisFinished);
        if (analyzed && order.Collected is null)
            await ExecuteAsync(c, t, "UPDATE free_checks SET collected_at=@now WHERE token_hash=@hash;", ct,
                ("@now", order.Now.UtcDateTime), ("@hash", hash));
        var graceElapsed = order.Now >= (order.Collected ?? order.Now).AddMinutes(options.Value.SentimentGraceMinutes);
        var ready = order.Ready is not null || analyzed && (graceElapsed || !checks.Any(check => check.SentimentPending));
        // Checks from before migration 096 (and libraries without it) have no email row, and no interpretation: the mail job writes it on its way to the mail.
        var row = await FreeCheckSchema.HasEmailsAsync(c, t, ct) ? await QuerySingleAsync(c, t, """
            SELECT e.status, COALESCE(e.email_masked, ''), COALESCE(i.status, ''), COALESCE(CAST(i.insight AS CHAR), '')
            FROM free_check_emails e LEFT JOIN free_check_insights i ON i.check_id = e.check_id WHERE e.check_id = UUID_TO_BIN(@id);
            """, ct, ("@id", order.Id.ToString())) : null;
        var email = row is null ? null : new FreeCheckEmailDeliveryView(row[0], row[1].Length == 0 ? null : row[1]);
        var insight = row is null ? null : FreeCheckInsightStore.Read(row[3]);
        // Once the mail has ended nothing will write an interpretation any more.
        var insightStatus = insight is not null ? FreeCheckInsightStatuses.Ready
            : row is [FreeCheckEmailStatuses.Waiting or FreeCheckEmailStatuses.Sending, _, "" or "running", _] && order.Now < (order.Ready ?? order.Now) + InsightWait
                ? FreeCheckInsightStatuses.Pending : FreeCheckInsightStatuses.None;
        await t.CommitAsync(ct);
        var open = checks.Where(check => check.Status is "pending" or "running")
            .Select(check => new FreeCheckOpenTask(check.TaskAttempts, check.TaskInFlight)).ToArray();
        var stalled = !ready && FreeCheckRules.Stalled(open, checks.Min(check => check.TaskIdleSeconds), options.Value.StallMinutes);
        return new(order, checks, ready, stalled, email, insightStatus, insight);
    }

    // A device may lease a task it failed again after five minutes. When none has for longer than the stall limit, no device is left that can, and the
    // task would only end at the collection deadline. Moving that deadline to now hands it to the existing deadline pass,
    // which records the "not collected" reason, releases the reserved credits and closes the Run exactly as it does at
    // the end of the window. Tasks never attempted, or held by a live lease, keep their original deadline.
    private async Task EndStalledTasksAsync(Guid run, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await ExecuteAsync(c, null, """
            UPDATE collector_tasks SET deadline_at=UTC_TIMESTAMP(6)
            WHERE run_id=UUID_TO_BIN(@run) AND tenant_id=UUID_TO_BIN(@tenant) AND channel='consumer_app'
              AND attempt_count>=1 AND deadline_at>UTC_TIMESTAMP(6)
              AND (status IN ('pending','retryable_failed') OR (status IN ('leased','collecting') AND lease_until<=UTC_TIMESTAMP(6)));
            """, ct, ("@run", run.ToString()), ("@tenant", FreeCheckDefinition.TenantId.ToString()));
    }

    private static async Task<Order> LoadOrderAsync(MySqlConnection c, MySqlTransaction t, string hash, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("""
            SELECT BIN_TO_UUID(site_id), BIN_TO_UUID(run_id), brand_name, category, competitor_name, total_checks,
                   created_at, UTC_TIMESTAMP(6), collected_at, ready_at, report_basis, report_json,
                   expires_at <= UTC_TIMESTAMP(6), BIN_TO_UUID(id), expires_at
            FROM free_checks WHERE token_hash=@hash FOR UPDATE;
            """, c, t);
        cmd.Parameters.AddWithValue("@hash", hash);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw FreeCheckStore.NotFound();
        if (r.GetBoolean(12)) throw FreeCheckStore.Expired();
        DateTimeOffset Utc(int index) => new(DateTime.SpecifyKind(r.GetDateTime(index), DateTimeKind.Utc));
        return new(Guid.Parse(r.GetString(13)), Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), new(r.GetString(2), r.GetString(3), r.GetString(4)),
            r.GetInt32(5), Utc(6), Utc(14), Utc(7), r.IsDBNull(8) ? null : Utc(8), r.IsDBNull(9) ? null : Utc(9), r.IsDBNull(10) ? null : r.GetString(10),
            r.IsDBNull(11) ? null : r.GetString(11));
    }

    private static async Task<List<Check>> LoadChecksAsync(MySqlConnection c, MySqlTransaction t, Order order, bool reputation, CancellationToken ct)
    {
        // Match the release actually served by MonitoringRecords and use the prompt order frozen on this Run. Missing
        // reputation work is expected while the worker is disabled, before its first scan or before migration 038.
        var reputationJoin = reputation ? """
            LEFT JOIN reputation_check_work rw ON rw.check_id=v.id AND rw.release_id=s.published_release_id
            LEFT JOIN reputation_check_sentiments rs ON rs.check_id=v.id AND rs.release_id=s.published_release_id AND rs.brand_subject_id=v.site_id
            """ : "";
        var sentimentWork = reputation ? "rw.status" : "NULL";
        await using var cmd = new MySqlCommand($"""
            SELECT BIN_TO_UUID(v.id), p.ordinal - 1, v.prompt_snapshot, v.engine, v.status,
                   COALESCE(a.status='completed' OR (w.status='failed' AND w.attempt_count>=5), FALSE),
                   COALESCE(v.status='succeeded' AND COALESCE(v.answer_present, v.answer IS NOT NULL AND TRIM(v.answer)<>'')
                     AND a.status='completed' AND a.configuration_missing=FALSE AND COALESCE({sentimentWork}, '') NOT IN ('failed','completed'), FALSE),
                   CONCAT_WS('|', HEX(v.id), v.status, HEX(s.published_release_id), IFNULL(a.completed_event_id,0),
                     {(reputation ? "IFNULL(rs.state,'')" : "''")}),
                   COALESCE(ct.attempt_count, 0),
                   COALESCE(ct.status IN ('leased','collecting') AND ct.lease_until>UTC_TIMESTAMP(6), FALSE),
                   COALESCE(TIMESTAMPDIFF(SECOND, ct.updated_at, UTC_TIMESTAMP(6)), 0)
            FROM visibility_runs r
            JOIN JSON_TABLE(r.selection_snapshot, '$.promptIds[*]' COLUMNS (ordinal FOR ORDINALITY, prompt CHAR(36) PATH '$')) p
            JOIN visibility_checks v ON v.run_id=r.id AND v.site_id=r.site_id AND v.tenant_id=r.tenant_id AND v.prompt_id=UUID_TO_BIN(p.prompt)
            LEFT JOIN site_analysis_state s ON s.site_id=v.site_id AND s.tenant_id=v.tenant_id
            LEFT JOIN analysis_check_work w ON w.check_id=v.id AND w.release_id=s.published_release_id
            LEFT JOIN check_analysis a ON a.check_id=v.id AND a.release_id=s.published_release_id
            LEFT JOIN collector_tasks ct ON ct.check_id=v.id
            {reputationJoin}
            WHERE r.id=UUID_TO_BIN(@run) AND r.site_id=UUID_TO_BIN(@site) AND r.tenant_id=UUID_TO_BIN(@tenant)
            ORDER BY p.ordinal, v.engine, v.id;
            """, c, t);
        cmd.Parameters.AddWithValue("@run", order.Run.ToString());
        cmd.Parameters.AddWithValue("@site", order.Site.ToString());
        cmd.Parameters.AddWithValue("@tenant", FreeCheckDefinition.TenantId.ToString());
        var checks = new List<Check>(order.Total);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            checks.Add(new(Guid.Parse(r.GetString(0)), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetBoolean(5), r.GetBoolean(6), r.GetString(7), r.GetInt32(8), r.GetBoolean(9), r.GetInt64(10)));
        return checks;
    }

    private async Task<(FreeCheckReportView Report, AnalyticsMeta? Meta)> BuildAsync(Order order, List<Check> checks, CachedReport? cached, CancellationToken ct)
    {
        var tenant = FreeCheckDefinition.TenantId;
        var succeeded = checks.Where(c => c.Status == "succeeded").Select(c => c.Id).ToHashSet();
        var details = new Dictionary<Guid, MonitoringAnswerDetailView>();
        AnalyticsMeta? meta = null;
        if (succeeded.Count > 0)
        {
            var filter = new AnalyticsFilterRequest(From: order.Created, Providers: [AppChannelDefinition.Provider],
                CaptureModes: [AppChannelDefinition.CaptureMode], Statuses: ["succeeded"]);
            var reuse = cached?.SnapshotExpiresAt > order.Now.AddSeconds(5) ? cached.SnapshotToken : null;
            var page = await analytics.MonitoringRecordsAsync(tenant, order.Site, filter, reuse, null, 100, ct);
            meta = page.Meta;
            foreach (var row in page.Items.Where(row => succeeded.Contains(row.CheckId)))
            {
                var detail = await analytics.MonitoringAnswerDetailAsync(tenant, order.Site, row.CheckId, meta.SnapshotToken, null, ct);
                if (detail is null || detail.RunId != order.Run) throw Inconsistent();
                details.Add(row.CheckId, detail);
            }
            if (details.Count != succeeded.Count) throw Inconsistent();
        }
        // Within a question the platforms come in catalog order, like the platform list of the same result (the query sorts them by code).
        var facts = checks.OrderBy(check => AppChannelDefinition.Engines.TakeWhile(engine => engine != check.Engine).Count()).Select(check =>
        {
            var platform = AppChannelDefinition.TryGetPlatform(check.Engine) ?? throw Inconsistent();
            return new FreeCheckCheckFact(check.PromptIndex, new(platform.Code, platform.DisplayName), check.Status, details.GetValueOrDefault(check.Id));
        }).ToArray();
        return (FreeCheckReportProjector.Build(facts), meta);
    }

    private async Task SaveAsync(string hash, string? previousBasis, string basis, FreeCheckReportView report, AnalyticsMeta? meta, CancellationToken ct)
    {
        // One App answer alone may be 1 MiB. Keep the guest projection plus its reusable snapshot in that case;
        // authenticated readers can still retrieve every byte from the analytics store. Check the actual MySQL binary
        // representation too, since JSON_STORAGE_SIZE can exceed the serialized UTF-8 size.
        var full = JsonSerializer.Serialize(new CachedReport(report), Json);
        var small = JsonSerializer.Serialize(new CachedReport(report.ForGuest(), meta?.SnapshotToken, meta?.ExpiresAt), Json);
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await ExecuteAsync(c, null, """
            UPDATE free_checks SET report_json=IF(JSON_STORAGE_SIZE(CAST(@full AS JSON))<=1048576, CAST(@full AS JSON), CAST(@small AS JSON)),
              report_basis=@basis, report_built_at=UTC_TIMESTAMP(6), ready_at=COALESCE(ready_at, UTC_TIMESTAMP(6))
            WHERE token_hash=@hash AND expires_at>UTC_TIMESTAMP(6) AND report_basis <=> @previous;
            """, ct, ("@full", Encoding.UTF8.GetByteCount(full) <= MaxCacheBytes ? full : small), ("@small", small),
            ("@basis", basis), ("@previous", previousBasis), ("@hash", hash));
    }

    private static CollectorStoreException Inconsistent() => new("FREE_CHECK_UNAVAILABLE", "体检数据暂时无法读取，请稍后重试。", 503);
}
