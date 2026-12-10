using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>运维盘点的一条回答。只输出身份、水位与质量状态，不包含提问、正文、URL 或搜索词。</summary>
public sealed record AnalyticsHistoryRow(Guid TenantId, Guid SiteId, Guid CheckId, Guid? ReleaseId, DateOnly? LocalDay,
    string Channel, string Arrival, string Analysis, string Detail, string Queries, string Sources,
    string QueryFacts, string CitationFacts, string Reputation, bool BrandMentioned, long QueryEvents, long StoredExternalCitationEvents, bool HasConfiguration, bool NeedsQueue, bool NeedsRebuild);

/// <summary>一个补算批次的进度与计数（064）。不含提问、正文、URL 或搜索词。</summary>
public sealed record AnalyticsHistoryBatchView(Guid BatchId, Guid TenantId, Guid SiteId, string BatchKey,
    DateTimeOffset From, DateTimeOffset To, DateTimeOffset EvidenceAsOf, string Status, DateTimeOffset? CursorAt, Guid? CursorCheckId,
    long ScannedChecks, long ReadyChecks, long QueuedChecks, long RebuildChecks, long ReputationChecks, long UnrecoverableChecks,
    Guid? PreviousReleaseId, string? EffectiveScope, Guid? AnalysisJobId, Guid? ReleaseId,
    IReadOnlyDictionary<string, long> UnrecoverableByReason);

/// <summary>补算命令的结果：批次、对应的重建作业（如有）及给运维的提示。</summary>
public sealed record AnalyticsHistoryRepairResult(AnalyticsHistoryBatchView Batch, AnalysisJobView? Job, string? Notice);

/// <summary>补算选项：每段条数；已发布版本漂移时是否允许整站重算。</summary>
public sealed record AnalyticsHistoryRepairOptions(int SegmentSize = AnalyticsHistoryStore.DefaultSegmentSize, bool AllowSiteRebuild = false);

/// <summary>补算命令的可预期拒绝（批次冲突、版本切换、范围扩大、未迁移等），带稳定错误码。</summary>
public sealed class AnalyticsHistoryException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>稳定错误码。</summary>
    public string Code { get; } = code;
}

/// <summary>按原始观测核对已发布事实；修复入口只登记分析工作，不创建采集任务。</summary>
public sealed class AnalyticsHistoryStore(MySqlDatabase database)
{
    /// <summary>补算与盘点每段默认读取的回答数。</summary>
    public const int DefaultSegmentSize = 500;

    /// <summary>
    /// 流式盘点指定的左闭右开 UTC 窗口。采集时间缺失的记录按创建时间定位，归日标记为空。
    /// 不带租户时盘点全部租户，但不含安卓网页验证题的系统租户（<see cref="CollectorVerificationDefinition.TenantId"/>）；显式指定该租户时照常盘点。
    /// 按 (COALESCE(captured_at, created_at), id) 键集分段读取，每段一条带 LIMIT 的语句，避免大窗口单语句超时。
    /// </summary>
    public async IAsyncEnumerable<AnalyticsHistoryRow> AuditAsync(Guid? tenantId, Guid? siteId, DateTimeOffset from,
        DateTimeOffset to, [EnumeratorCancellation] CancellationToken ct = default, int segmentSize = DefaultSegmentSize)
    {
        if (from >= to || siteId is not null && tenantId is null) throw new ArgumentException("盘点范围无效。");
        var evidenceAsOf = DateTime.UtcNow;
        HistoryCursor? cursor = null;
        while (true)
        {
            var segment = await ReadSegmentAsync(tenantId, siteId, from, to, evidenceAsOf, cursor, segmentSize, ct);
            foreach (var item in segment) yield return item.Row;
            if (segment.Count < segmentSize) yield break;
            cursor = segment[^1].Cursor;
        }
    }

    private sealed record HistoryCursor(DateTime At, Guid CheckId);
    private sealed record SegmentRow(AnalyticsHistoryRow Row, HistoryCursor Cursor);

    private async Task<List<SegmentRow>> ReadSegmentAsync(Guid? tenantId, Guid? siteId, DateTimeOffset from,
        DateTimeOffset to, DateTime evidenceAsOf, HistoryCursor? cursor, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 5000) throw new ArgumentException("HistorySegmentSize 需在 1–5000。");
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(c.tenant_id), BIN_TO_UUID(c.site_id), BIN_TO_UUID(c.id), BIN_TO_UUID(r.id),
                   c.captured_at, b.time_zone, c.provider, c.capture_mode,
                   ar.id IS NOT NULL, {AnalyticsChannelSql.AnswerPresent("c", "all")},
                   a.status, a.configuration_missing, w.status, w.attempt_count,
                   r.detail_version, r.url_normalization_version, proof.check_id IS NOT NULL,
                   c.prompt_snapshot, c.search_queries, {AppAnswerMetadataCodec.QueryAvailabilitySql("all")},
                   (SELECT JSON_ARRAYAGG(ci.normalized_url) FROM citations ci WHERE ci.check_id=c.id),
                   (SELECT JSON_ARRAYAGG(q.query_hash) FROM check_query_events q WHERE q.check_id=c.id AND q.release_id=r.id),
                   (SELECT JSON_ARRAYAGG(e.url_hash) FROM citation_events e WHERE e.check_id=c.id AND e.release_id=r.id),
                   (SELECT JSON_ARRAYAGG(g.url_hash) FROM google_internal_events g WHERE g.check_id=c.id AND g.release_id=r.id),
                   recovered.citations, recovered.provider_metadata, c.result_metadata,
                   rw.status, (SELECT s.state FROM reputation_check_sentiments s
                     WHERE s.release_id=r.id AND s.check_id=c.id AND s.brand_subject_id=
                       CASE WHEN IS_UUID(r.subject_snapshot->>'$.brandId') THEN UUID_TO_BIN(r.subject_snapshot->>'$.brandId') ELSE c.site_id END),
                   cfg.site_id IS NOT NULL,
                   EXISTS(SELECT 1 FROM check_subject_presence p WHERE p.check_id=c.id AND p.release_id=r.id AND p.subject_type='brand'),
                   (SELECT COUNT(*) FROM check_query_events q WHERE q.check_id=c.id AND q.release_id=r.id AND q.included),
                   NOT EXISTS(SELECT 1 FROM citation_events e WHERE e.check_id=c.id AND e.release_id=r.id
                     AND e.url_hash<>SHA2(e.normalized_url,256)),
                   c.locale,
                   (SELECT JSON_ARRAYAGG(CONCAT(t.query_hash,'/',t.term_hash,'/',t.relation))
                    FROM query_term_facts t WHERE t.release_id=r.id AND t.check_id=c.id),
                   NOT EXISTS(SELECT 1 FROM citation_events e LEFT JOIN citation_classifications k
                     ON k.release_id=e.release_id AND k.check_id=e.check_id AND k.url_hash=e.url_hash
                     WHERE e.release_id=r.id AND e.check_id=c.id AND k.url_hash IS NULL),
                   COALESCE(c.captured_at, c.created_at)
            FROM visibility_checks c
            LEFT JOIN site_brand_settings b ON b.site_id=c.site_id AND b.tenant_id=c.tenant_id
            LEFT JOIN subject_config_revisions cfg ON cfg.site_id=c.site_id AND cfg.tenant_id=c.tenant_id AND cfg.version=b.subject_config_version
            LEFT JOIN site_analysis_state st ON st.site_id=c.site_id AND st.tenant_id=c.tenant_id
            LEFT JOIN analysis_releases r ON r.id=st.published_release_id
            LEFT JOIN analytics_check_arrivals ar ON ar.check_id=c.id
            LEFT JOIN analysis_check_work w ON w.release_id=r.id AND w.check_id=c.id
            LEFT JOIN check_analysis a ON a.release_id=r.id AND a.check_id=c.id
            LEFT JOIN check_detailed_completions proof ON proof.release_id=r.id AND proof.check_id=c.id
              AND proof.completed_event_id=a.completed_event_id AND proof.detail_version=r.detail_version
              AND proof.url_normalization_version=r.url_normalization_version AND proof.completion_version='detailed-completion-v1'
            LEFT JOIN reputation_check_work rw ON rw.release_id=r.id AND rw.check_id=c.id
            {CollectorEvidenceRecovery.AcceptedJoin}
            WHERE c.status='succeeded' AND ((c.captured_at>=@from AND c.captured_at<@to)
                    OR (c.captured_at IS NULL AND c.created_at>=@from AND c.created_at<@to))
              {(tenantId.HasValue ? "AND c.tenant_id=UUID_TO_BIN(@tenant)"
                  // 不带租户的全局盘点不扫描安卓网页验证题的系统租户（迁移 071）：验证题按设计不登记到达和分析，计入会被误报为缺到达。
                  : "AND c.tenant_id<>UUID_TO_BIN(@verificationTenant)")}
              {(siteId.HasValue ? "AND c.site_id=UUID_TO_BIN(@site)" : "")}
              {(cursor is null ? "" : """
                AND (COALESCE(c.captured_at, c.created_at) > @cursorAt
                     OR (COALESCE(c.captured_at, c.created_at) = @cursorAt AND c.id > UUID_TO_BIN(@cursorId)))
                """)}
            ORDER BY COALESCE(c.captured_at, c.created_at), c.id
            LIMIT @limit
            """, c);
        command.Parameters.AddWithValue("@evidenceAsOf", evidenceAsOf);
        command.Parameters.AddWithValue("@from", from.UtcDateTime);
        command.Parameters.AddWithValue("@to", to.UtcDateTime);
        command.Parameters.AddWithValue("@limit", limit);
        if (cursor is not null)
        {
            command.Parameters.AddWithValue("@cursorAt", cursor.At);
            command.Parameters.AddWithValue("@cursorId", cursor.CheckId.ToString());
        }
        if (tenantId.HasValue) command.Parameters.AddWithValue("@tenant", tenantId.Value.ToString());
        else command.Parameters.AddWithValue("@verificationTenant", CollectorVerificationDefinition.TenantId.ToString());
        if (siteId.HasValue) command.Parameters.AddWithValue("@site", siteId.Value.ToString());
        command.CommandTimeout = 300;
        var rows = new List<SegmentRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = ReadRow(reader);
            rows.Add(new(row, new(DateTime.SpecifyKind(reader.GetDateTime(36), DateTimeKind.Utc), row.CheckId)));
        }
        return rows;
    }

    private static AnalyticsHistoryRow ReadRow(MySqlDataReader r)
    {
        string? Str(int index) => r.IsDBNull(index) ? null : r.GetString(index);
        string[] List(int index) => Str(index) is { } json ? JsonSerializer.Deserialize<string[]>(json) ?? [] : [];
        var provider = Str(6) ?? "unknown";
        var accepted = CollectorEvidenceRecovery.Decode(provider, Str(24), Str(25));
        var terms = List(18);
        var rawQueries = accepted.CompleteQueries(terms);
        var prompt = Str(17) ?? "";
        var events = DetailedAnalyticsRules.Queries(rawQueries, prompt);
        var expectedQueries = events.Select(q => Hash(q.Key));
        var knownTerms = List(34).ToHashSet(StringComparer.Ordinal);
        var locale = Str(33) ?? "";
        var expectedTerms = events.Where(q => q.Included).SelectMany(q =>
            (DetailedAnalyticsRules.CompareTerms(q.Original, prompt, locale) ?? []).Select(t =>
                $"{Hash(q.Key)}/{Hash(t.Text.Length > 256 ? t.Text[..256] : t.Text)}/{t.Relation}"));
        var storedUrls = List(20);
        var rawUrls = storedUrls.Concat(accepted.LinkedSources.Select(l => l.Url));
        var urlVersion = Str(15);
        var expectedUrls = rawUrls.Select(url => DetailedAnalyticsRules.NormalizeUrl(url,
            urlVersion == DetailedAnalyticsRules.UrlV1 ? DetailedAnalyticsRules.UrlV1 : DetailedAnalyticsRules.UrlV2))
            .OfType<string>().Select(Hash);
        var knownQueries = List(21).ToHashSet(StringComparer.Ordinal);
        var knownUrls = List(22).Concat(List(23)).ToHashSet(StringComparer.Ordinal);
        var queryGap = !expectedQueries.All(knownQueries.Contains) || !expectedTerms.All(knownTerms.Contains);
        var citationGap = !expectedUrls.All(knownUrls.Contains) || !r.GetBoolean(35);
        var hasBody = r.GetBoolean(9);
        var arrived = r.GetBoolean(8);
        var availableConfig = !r.IsDBNull(3) || r.GetBoolean(29);
        var work = Str(12);
        var analysis = !hasBody ? "no_answer" : !availableConfig ? "missing_configuration"
            : Str(10) == "completed" ? (r.GetBoolean(11) ? "missing_configuration" : "ready")
            : work == "failed" && r.GetInt32(13) >= 5 ? "failed"
            : work is "pending" or "processing" or "failed" ? "pending" : "missing";
        var proof = Str(14) switch
        {
            "detail-v1" => r.GetBoolean(32),
            "detail-v2" => r.GetBoolean(16),
            _ => false
        };
        var detail = analysis switch
        {
            "ready" => proof && !queryGap && !citationGap ? "ready" : "needs_rebuild",
            "pending" or "missing" => "pending",
            _ => analysis
        };
        var metadata = Str(26);
        var (app, _) = AppAnswerMetadataCodec.Decode(metadata);
        var queries = rawQueries.Count > 0 ? "available" : Str(19) is { } reported && reported != "unknown" ? reported : accepted.QueryAvailability;
        if (!r.IsDBNull(24) || !r.IsDBNull(25)) app ??= accepted.App;
        var quality = app is null ? ResultQualityCodec.Decode(metadata)?.Citations : null;
        var web = AppAnswerMetadataCodec.ReadWebEvidence(metadata);
        var sources = storedUrls.Length > 0 || accepted.LinkedSources.Count > 0 ? "linked"
            : app?.CitationsTotal > 0 || accepted.UnlinkedSources.Count > 0 ? "unlinked"
            : app is not null ? AppContractNames.ToStorage(app.CitationsStatus)
            : web.SourceStatus == "empty" || web.Total == 0 || quality?.Availability == "empty" ? "absent"
            : web.SourceStatus == "partial" || web.Total > 0 ? "filtered_or_partial"
            : web.SourceStatus == "not_exposed" ? "not_exposed"
            : quality?.Completeness == "partial" ? "filtered_or_partial"
            : quality?.Availability == "not_exposed" ? "not_exposed" : "unknown";
        string FactState(bool gap, string evidence) => analysis switch
        {
            "ready" when !proof || gap => "needs_rebuild",
            "ready" => evidence,
            "missing" => "pending",
            _ => analysis
        };
        var reputation = analysis != "ready" ? "not_eligible" : Str(28) ?? (Str(27) switch
        {
            "completed" => "missing_fact", "failed" => "failed", null => "missing", _ => "pending"
        });
        DateOnly? day = null;
        if (!r.IsDBNull(4))
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(Str(5) ?? "UTC");
            day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc), zone));
        }
        return new(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), Guid.Parse(r.GetString(2)),
            Str(3) is { } release ? Guid.Parse(release) : null, day, AnalyticsCollectionScope.Classify(provider, Str(7)),
            arrived ? "ready" : "missing", analysis, detail, queries, sources, FactState(queryGap, queries), FactState(citationGap, sources),
            reputation, r.GetBoolean(30), r.GetInt64(31), List(22).Length, availableConfig,
            !arrived || (availableConfig && work is null && hasBody),
            analysis == "failed" || (work == "completed" && analysis == "missing") ||
            detail == "needs_rebuild" || reputation is "failed" or "missing_fact");
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// 为一个品牌和窗口按批次补算（064）：分段登记尚缺的到达、分析与口碑工作并推进游标；扫描结束后把需重建的回答
    /// 交给一次补算 release。中断后用同一批次键重跑，从游标继续；同一键换窗口被拒绝。不创建采集任务、不写账单或积分。
    /// </summary>
    public async Task<AnalyticsHistoryRepairResult> RepairAsync(Guid tenantId, Guid siteId, DateTimeOffset from, DateTimeOffset to,
        string batchKey, AnalyticsHistoryRepairOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        if (string.IsNullOrWhiteSpace(batchKey) || batchKey.Length > 128) throw new ArgumentException("需提供固定的批次标识（最多 128 字符）。");
        if (from >= to) throw new ArgumentException("补算窗口无效。");
        var batch = await LoadOrCreateBatchAsync(tenantId, siteId, batchKey, from, to, ct);
        var analysis = new AnalysisStore(database);
        if (batch.Status == "scanning")
        {
            while (true)
            {
                var cursor = batch.CursorAt is { } at && batch.CursorCheckId is { } id ? new HistoryCursor(at.UtcDateTime, id) : null;
                var segment = await ReadSegmentAsync(tenantId, siteId, from, to, batch.EvidenceAsOf.UtcDateTime, cursor,
                    options.SegmentSize, ct);
                if (segment.Count > 0) await ApplySegmentAsync(batch, cursor, segment, ct);
                batch = (await ReadBatchAsync(tenantId, siteId, batchKey, ct))!;
                if (segment.Count < options.SegmentSize) break;
            }
            var rebuild = await RebuildCandidatesAsync(batch.BatchId, ct);
            if (rebuild.Count == 0 || batch.PreviousReleaseId is null)
            {
                await SetStatusAsync(batch.BatchId, "completed", ct);
                return new((await ReadBatchAsync(tenantId, siteId, batchKey, ct))!, null, null);
            }
            var scope = await analysis.HistoryRebuildScopeAsync(tenantId, siteId, ct);
            if (scope.PublishedReleaseId != batch.PreviousReleaseId)
                throw new AnalyticsHistoryException("HISTORY_RELEASE_CHANGED", "盘点后的已发布分析版本已切换，请换一个批次键重新执行。");
            if (!scope.CanReuse && !options.AllowSiteRebuild)
                throw new AnalyticsHistoryException("HISTORY_SITE_REBUILD_REQUIRED",
                    $"已发布版本与当前配置或版本不一致（实际范围 {scope.EffectiveScope}），按窗口补算会重算整个品牌的历史。"
                    + "确认后加 --HistoryAllowSiteRebuild=true 重跑同一批次。");
            var job = await analysis.RepairHistoryAsync(tenantId, siteId, "channel-history:" + Hash(batch.BatchId.ToString("D")),
                new AnalysisJobRequest(from, to), rebuild, batch.PreviousReleaseId.Value, ct);
            await using (var c = database.CreateConnection())
            {
                await c.OpenAsync(ct);
                await using var update = new MySqlCommand("""
                    UPDATE analytics_history_batches SET status = 'rebuilding', analysis_job_id = UUID_TO_BIN(@job),
                        release_id = UUID_TO_BIN(@release), effective_scope = @scope, rebuild_checks = @rebuild,
                        updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@batch) AND status = 'scanning';
                    """, c);
                update.Parameters.AddWithValue("@job", job.JobId.ToString());
                update.Parameters.AddWithValue("@release", job.ReleaseId.ToString());
                update.Parameters.AddWithValue("@scope", job.EffectiveScope);
                update.Parameters.AddWithValue("@rebuild", rebuild.Count);
                update.Parameters.AddWithValue("@batch", batch.BatchId.ToString());
                await update.ExecuteNonQueryAsync(ct);
            }
            // 新 release 的分析可能在建作业时已全部复用完成：再刷新一次发布判定。
            await analysis.TryPublishHistoryReleaseAsync(siteId, job.ReleaseId, false, ct);
        }
        else if (batch.Status is "rebuilding" or "awaiting_reputation" && batch.ReleaseId is { } release)
            await analysis.TryPublishHistoryReleaseAsync(siteId, release, false, ct);
        return await ResultAsync(tenantId, siteId, batchKey, ct);
    }

    /// <summary>只读查看批次进度、计数与对应分析作业。</summary>
    public async Task<AnalyticsHistoryRepairResult?> StatusAsync(Guid tenantId, Guid siteId, string batchKey, CancellationToken ct = default)
    {
        await RequireSchemaAsync(ct);
        return await ReadBatchAsync(tenantId, siteId, batchKey, ct) is null ? null : await ResultAsync(tenantId, siteId, batchKey, ct);
    }

    /// <summary>
    /// 运维显式发布：口碑 Worker 未运行等原因使补算 release 停在等待口碑时，接受尚待判定的口碑立即发布。
    /// 只有 <paramref name="acceptPendingReputation"/> 为真才会跳过口碑终态检查。
    /// </summary>
    public async Task<AnalyticsHistoryRepairResult> PublishAsync(Guid tenantId, Guid siteId, string batchKey,
        bool acceptPendingReputation, CancellationToken ct = default)
    {
        await RequireSchemaAsync(ct);
        var batch = await ReadBatchAsync(tenantId, siteId, batchKey, ct)
            ?? throw new AnalyticsHistoryException("HISTORY_BATCH_NOT_FOUND", "批次不存在。");
        if (batch.Status is not ("rebuilding" or "awaiting_reputation") || batch.ReleaseId is not { } release)
            throw new AnalyticsHistoryException("HISTORY_BATCH_NOT_PUBLISHABLE", $"批次状态为 {batch.Status}，无需发布。");
        await new AnalysisStore(database).TryPublishHistoryReleaseAsync(siteId, release, acceptPendingReputation, ct);
        return await ResultAsync(tenantId, siteId, batchKey, ct);
    }

    /// <summary>批次内记为无法恢复的回答（只输出回答 ID 与原因码），供 reconcile-analytics-history.py --unrecoverable 使用。</summary>
    public async IAsyncEnumerable<(Guid CheckId, string ReasonCode)> UnrecoverableAsync(Guid tenantId, Guid siteId, string batchKey,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await RequireSchemaAsync(ct);
        var batch = await ReadBatchAsync(tenantId, siteId, batchKey, ct)
            ?? throw new AnalyticsHistoryException("HISTORY_BATCH_NOT_FOUND", "批次不存在。");
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(check_id), MIN(COALESCE(reason_code, 'UNKNOWN')) FROM analytics_history_batch_items
            WHERE batch_id = UUID_TO_BIN(@batch) AND outcome = 'unrecoverable' GROUP BY check_id ORDER BY check_id;
            """, c);
        command.Parameters.AddWithValue("@batch", batch.BatchId.ToString());
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) yield return (Guid.Parse(r.GetString(0)), r.GetString(1));
    }

    private async Task<AnalyticsHistoryRepairResult> ResultAsync(Guid tenantId, Guid siteId, string batchKey, CancellationToken ct)
    {
        var batch = (await ReadBatchAsync(tenantId, siteId, batchKey, ct))!;
        var job = batch.AnalysisJobId is { } jobId ? await new AnalysisStore(database).GetJobAsync(tenantId, siteId, jobId, ct) : null;
        var notice = batch.Status switch
        {
            "awaiting_reputation" => "分析已完成，等待本版本口碑判定全部到终态后自动发布；口碑 Worker 未运行时，可用 publish 并加 --HistoryAcceptPendingReputation=true 接受待判定后发布。",
            "rebuilding" => "补算版本的分析仍在进行，需要正常 Worker 运行；完成后自动进入口碑等待或发布。",
            _ => null
        };
        return new(batch, job, notice);
    }

    private async Task RequireSchemaAsync(CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        if (!await HistoryBatchSchema.ExistsAsync(c, null, ct))
            throw new AnalyticsHistoryException(HistoryBatchSchema.MissingCode, "补算批次需要先执行迁移 064_analytics_history_batches.sql。");
    }

    private async Task<AnalyticsHistoryBatchView> LoadOrCreateBatchAsync(Guid tenantId, Guid siteId, string batchKey,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        await using (var c = database.CreateConnection())
        {
            await c.OpenAsync(ct);
            await using var site = new MySqlCommand("SELECT 1 FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND id = UUID_TO_BIN(@site);", c);
            site.Parameters.AddWithValue("@tenant", tenantId.ToString());
            site.Parameters.AddWithValue("@site", siteId.ToString());
            if (await site.ExecuteScalarAsync(ct) is null) throw new ArgumentException("品牌不属于该租户。");
            await using var insert = new MySqlCommand("""
                INSERT IGNORE INTO analytics_history_batches (id, tenant_id, site_id, batch_key, window_from, window_to,
                    evidence_as_of, status, previous_release_id, created_at, updated_at)
                SELECT UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @key, @from, @to,
                       UTC_TIMESTAMP(6), 'scanning',
                       (SELECT published_release_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site)),
                       UTC_TIMESTAMP(6), UTC_TIMESTAMP(6);
                """, c);
            insert.Parameters.AddWithValue("@tenant", tenantId.ToString());
            insert.Parameters.AddWithValue("@site", siteId.ToString());
            insert.Parameters.AddWithValue("@key", batchKey);
            insert.Parameters.AddWithValue("@from", from.UtcDateTime);
            insert.Parameters.AddWithValue("@to", to.UtcDateTime);
            await insert.ExecuteNonQueryAsync(ct);
        }
        var batch = (await ReadBatchAsync(tenantId, siteId, batchKey, ct))!;
        if (batch.From != from.ToUniversalTime() || batch.To != to.ToUniversalTime())
            throw new AnalyticsHistoryException("HISTORY_BATCH_CONFLICT",
                $"批次键 {batchKey} 已用于窗口 {batch.From:O}–{batch.To:O}，请换一个批次键。");
        return batch;
    }

    private async Task<AnalyticsHistoryBatchView?> ReadBatchAsync(Guid tenantId, Guid siteId, string batchKey, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), window_from, window_to, evidence_as_of, status, cursor_at, BIN_TO_UUID(cursor_check_id),
                   scanned_checks, ready_checks, queued_checks, rebuild_checks, reputation_checks, unrecoverable_checks,
                   BIN_TO_UUID(previous_release_id), effective_scope, BIN_TO_UUID(analysis_job_id), BIN_TO_UUID(release_id)
            FROM analytics_history_batches
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site) AND batch_key = @key;
            """, c);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        command.Parameters.AddWithValue("@key", batchKey);
        Guid id;
        AnalyticsHistoryBatchView view;
        await using (var r = await command.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            DateTimeOffset At(int i) => new(DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc));
            Guid? G(int i) => r.IsDBNull(i) ? null : Guid.Parse(r.GetString(i));
            id = Guid.Parse(r.GetString(0));
            view = new(id, tenantId, siteId, batchKey, At(1), At(2), At(3), r.GetString(4),
                r.IsDBNull(5) ? null : At(5), G(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10),
                r.GetInt64(11), r.GetInt64(12), G(13), r.IsDBNull(14) ? null : r.GetString(14), G(15), G(16),
                new Dictionary<string, long>());
        }
        await using var reasons = new MySqlCommand("""
            SELECT COALESCE(reason_code, 'UNKNOWN'), COUNT(DISTINCT check_id) FROM analytics_history_batch_items
            WHERE batch_id = UUID_TO_BIN(@batch) AND outcome = 'unrecoverable' GROUP BY 1 ORDER BY 1;
            """, c);
        reasons.Parameters.AddWithValue("@batch", id.ToString());
        var byReason = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var r = await reasons.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) byReason[r.GetString(0)] = r.GetInt64(1);
        return view with { UnrecoverableByReason = byReason };
    }

    /// <summary>
    /// 一段回答在一个事务里处理：补登记到达与分析工作、口碑工作，写批次明细，推进游标与计数。
    /// 批次行加锁并核对游标，防止同一批次被两个进程同时推进；中途失败整段回滚，重跑时从同一游标重做。
    /// </summary>
    private async Task ApplySegmentAsync(AnalyticsHistoryBatchView batch, HistoryCursor? expected,
        IReadOnlyList<SegmentRow> segment, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var lockBatch = new MySqlCommand("""
            SELECT status, cursor_at, BIN_TO_UUID(cursor_check_id) FROM analytics_history_batches
            WHERE id = UUID_TO_BIN(@batch) FOR UPDATE;
            """, c, t))
        {
            lockBatch.Parameters.AddWithValue("@batch", batch.BatchId.ToString());
            await using var r = await lockBatch.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var at = r.IsDBNull(1) ? (DateTime?)null : DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
            var id = r.IsDBNull(2) ? (Guid?)null : Guid.Parse(r.GetString(2));
            if (r.GetString(0) != "scanning" || at != expected?.At || id != expected?.CheckId)
                throw new AnalyticsHistoryException("HISTORY_BATCH_BUSY", "同一批次正在被另一个进程推进，请等待其结束后再重跑。");
        }
        long queued = 0, rebuild = 0, reputationCount = 0, ready = 0;
        var reputation = new List<Guid>();
        var items = new List<(Guid Check, string Kind, string Outcome)>();
        foreach (var (row, _) in segment)
        {
            if (row.ReleaseId is { } release && release != batch.PreviousReleaseId)
                throw new AnalyticsHistoryException("HISTORY_RELEASE_CHANGED", "盘点后的已发布分析版本已切换，请换一个批次键重新执行。");
            if (row.NeedsQueue)
            {
                await AnalysisEnqueue.QueueAsync(c, t, row.CheckId, ct);
                items.Add((row.CheckId, "queue", "done"));
                queued++;
            }
            if (row.NeedsRebuild)
            {
                items.Add((row.CheckId, "rebuild", "pending"));
                rebuild++;
            }
            if (row.Reputation == "missing" && batch.PreviousReleaseId is not null)
            {
                reputation.Add(row.CheckId);
                items.Add((row.CheckId, "reputation", "done"));
                reputationCount++;
            }
            if (!row.NeedsQueue && !row.NeedsRebuild && row.Reputation != "missing") ready++;
        }
        if (reputation.Count > 0)
        {
            await using var insert = new MySqlCommand($"""
                INSERT IGNORE INTO reputation_check_work (release_id,check_id,tenant_id,site_id,status,created_at,updated_at)
                SELECT a.release_id,a.check_id,a.tenant_id,a.site_id,'pending',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
                {ReputationStore.EligibleAnalysisSql}
                AND a.release_id=UUID_TO_BIN(@release) AND a.tenant_id=UUID_TO_BIN(@tenant) AND a.site_id=UUID_TO_BIN(@site)
                AND a.check_id IN (SELECT UUID_TO_BIN(j.id) FROM JSON_TABLE(@ids, '$[*]' COLUMNS(id CHAR(36) PATH '$')) j)
                """, c, t);
            insert.Parameters.AddWithValue("@tenant", batch.TenantId.ToString());
            insert.Parameters.AddWithValue("@site", batch.SiteId.ToString());
            insert.Parameters.AddWithValue("@release", batch.PreviousReleaseId!.Value.ToString());
            insert.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(reputation));
            await insert.ExecuteNonQueryAsync(ct);
        }
        if (items.Count > 0)
        {
            await using var record = new MySqlCommand("""
                INSERT IGNORE INTO analytics_history_batch_items (batch_id, check_id, kind, outcome, created_at, updated_at)
                SELECT UUID_TO_BIN(@batch), UUID_TO_BIN(j.check_id), j.kind, j.outcome, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM JSON_TABLE(@items, '$[*]' COLUMNS(check_id CHAR(36) PATH '$[0]', kind VARCHAR(16) PATH '$[1]',
                    outcome VARCHAR(16) PATH '$[2]')) j;
                """, c, t);
            record.Parameters.AddWithValue("@batch", batch.BatchId.ToString());
            record.Parameters.AddWithValue("@items", JsonSerializer.Serialize(items.Select(i => new[] { i.Check.ToString(), i.Kind, i.Outcome })));
            await record.ExecuteNonQueryAsync(ct);
        }
        var last = segment[^1].Cursor;
        await using (var advance = new MySqlCommand("""
            UPDATE analytics_history_batches SET cursor_at = @at, cursor_check_id = UUID_TO_BIN(@check),
                scanned_checks = scanned_checks + @scanned, ready_checks = ready_checks + @ready,
                queued_checks = queued_checks + @queued, rebuild_checks = rebuild_checks + @rebuild,
                reputation_checks = reputation_checks + @reputation, updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@batch);
            """, c, t))
        {
            advance.Parameters.AddWithValue("@at", last.At);
            advance.Parameters.AddWithValue("@check", last.CheckId.ToString());
            advance.Parameters.AddWithValue("@scanned", segment.Count);
            advance.Parameters.AddWithValue("@ready", ready);
            advance.Parameters.AddWithValue("@queued", queued);
            advance.Parameters.AddWithValue("@rebuild", rebuild);
            advance.Parameters.AddWithValue("@reputation", reputationCount);
            advance.Parameters.AddWithValue("@batch", batch.BatchId.ToString());
            await advance.ExecuteNonQueryAsync(ct);
        }
        await t.CommitAsync(ct);
    }

    private async Task<IReadOnlyList<Guid>> RebuildCandidatesAsync(Guid batchId, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(check_id) FROM analytics_history_batch_items
            WHERE batch_id = UUID_TO_BIN(@batch) AND kind = 'rebuild' ORDER BY check_id;
            """, c);
        command.Parameters.AddWithValue("@batch", batchId.ToString());
        var ids = new List<Guid>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(Guid.Parse(r.GetString(0)));
        return ids;
    }

    private async Task SetStatusAsync(Guid batchId, string status, CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await using var command = new MySqlCommand(
            "UPDATE analytics_history_batches SET status = @status, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@batch);", c);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@batch", batchId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }
}
