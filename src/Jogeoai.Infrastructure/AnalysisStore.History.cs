using System.Text.Json;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>历史补算 release 的发布规则（064）：重试耗尽的回答记为无法恢复，口碑到终态后才原子发布。</summary>
public sealed partial class AnalysisStore
{
    internal const string RetryExhausted = "ANALYSIS_RETRY_EXHAUSTED";
    internal const string RetryExhaustedPreviousKept = "ANALYSIS_RETRY_EXHAUSTED_PREVIOUS_KEPT";

    /// <summary>补算 release 当前的发布判定结果。</summary>
    public enum HistoryPublishOutcome { NotHistory, Analyzing, AwaitingReputation, Published, Failed }

    /// <summary>
    /// 历史补算 release：<c>analysis_jobs.scope_json</c> 带 <c>repairCandidateCount</c>。返回发起时的已发布版本，
    /// 普通重算返回 null。
    /// </summary>
    private static async Task<Guid?> HistoryPreviousReleaseAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            SELECT scope_json FROM analysis_jobs WHERE release_id = UUID_TO_BIN(@release)
              AND JSON_CONTAINS_PATH(scope_json, 'one', '$.repairCandidateCount');
            """, connection, transaction);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        if (await command.ExecuteScalarAsync(cancellationToken) is not string json) return null;
        using var scope = JsonDocument.Parse(json);
        return scope.RootElement.GetProperty("previousReleaseId").GetGuid();
    }

    /// <summary>
    /// 补算 release 的进度刷新（调用方已持有 site_analysis_state 行锁）。
    /// 重试耗尽的回答不使整批失败：旧版本有完整事实时原样带入，否则保持分析失败；两者都在批次明细记为无法恢复。
    /// 全部回答到终态后登记口碑工作，口碑也到终态才发布。
    /// </summary>
    private static async Task<HistoryPublishOutcome> RefreshHistoryJobAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid siteId, Guid releaseId, Guid previousReleaseId, CancellationToken cancellationToken)
    {
        if (await ReleaseStatusAsync(connection, transaction, releaseId, cancellationToken) != "building")
            return HistoryPublishOutcome.NotHistory;
        await CarryForwardExhaustedAsync(connection, transaction, releaseId, previousReleaseId, cancellationToken);
        await using var summary = new MySqlCommand("""
            SELECT COUNT(*), SUM(status = 'completed'), SUM(status = 'failed' AND attempt_count >= 5)
            FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release);
            """, connection, transaction);
        summary.Parameters.AddWithValue("@release", releaseId.ToString());
        int total, completed, failed;
        await using (var reader = await summary.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            total = reader.GetInt32(0);
            completed = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            failed = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
        }
        var done = completed + failed == total;
        await using (var job = new MySqlCommand("""
            UPDATE analysis_jobs SET total_checks = @total, completed_checks = @completed, failed_checks = @failed,
                status = CASE WHEN @done THEN 'completed' ELSE 'processing' END,
                error_summary = CASE WHEN @failed > 0 THEN '部分回答分析重试耗尽，已记为无法恢复；其余回答照常发布。' ELSE NULL END,
                updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND status NOT IN ('published','failed');
            """, connection, transaction))
        {
            job.Parameters.AddWithValue("@total", total);
            job.Parameters.AddWithValue("@completed", completed);
            job.Parameters.AddWithValue("@failed", failed);
            job.Parameters.AddWithValue("@done", done);
            job.Parameters.AddWithValue("@release", releaseId.ToString());
            await job.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!done) return HistoryPublishOutcome.Analyzing;
        // INSERT IGNORE：重复刷新只补登记尚无工作项的回答。
        await QueueHistoryReputationAsync(connection, transaction, releaseId, cancellationToken);
        return await TryPublishHistoryCoreAsync(connection, transaction, siteId, releaseId, false, cancellationToken);
    }

    private static async Task<string?> ReleaseStatusAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("SELECT status FROM analysis_releases WHERE id = UUID_TO_BIN(@release);",
            connection, transaction);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>重试耗尽且旧版本有完整事实（分析完成 + detail-v2 完成凭据）的回答：带入旧事实与口碑，工作项转为完成。</summary>
    private static async Task CarryForwardExhaustedAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, Guid previousReleaseId, CancellationToken cancellationToken)
    {
        const string exhaustedWithPrevious = """
            SELECT w.check_id FROM analysis_check_work w
            JOIN check_analysis old ON old.check_id = w.check_id AND old.release_id = UUID_TO_BIN(@old) AND old.status = 'completed'
            JOIN check_detailed_completions proof ON proof.release_id = old.release_id
                AND proof.check_id = old.check_id AND proof.tenant_id = old.tenant_id AND proof.site_id = old.site_id
                AND proof.completed_event_id = old.completed_event_id AND proof.detail_version = 'detail-v2'
                AND proof.url_normalization_version = 'url-v2' AND proof.completion_version = 'detailed-completion-v1'
            WHERE w.release_id = UUID_TO_BIN(@release) AND w.status = 'failed' AND w.attempt_count >= 5
            """;
        await using (var any = new MySqlCommand($"SELECT EXISTS ({exhaustedWithPrevious}) OR EXISTS (SELECT 1 FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'failed' AND attempt_count >= 5);",
            connection, transaction))
        {
            any.Parameters.AddWithValue("@release", releaseId.ToString());
            any.Parameters.AddWithValue("@old", previousReleaseId.ToString());
            if (Convert.ToInt64(await any.ExecuteScalarAsync(cancellationToken)) == 0) return;
        }
        var batches = await HistoryBatchSchema.ExistsAsync(connection, transaction, cancellationToken);
        if (batches)
        {
            // 先按是否保留了旧事实区分原因，再把带入的工作项转为完成。
            await using var record = new MySqlCommand($"""
                INSERT INTO analytics_history_batch_items (batch_id, check_id, kind, outcome, reason_code, created_at, updated_at)
                SELECT b.id, w.check_id, 'rebuild', 'unrecoverable',
                       CASE WHEN w.check_id IN ({exhaustedWithPrevious}) THEN '{RetryExhaustedPreviousKept}' ELSE '{RetryExhausted}' END,
                       UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM analysis_check_work w JOIN analytics_history_batches b ON b.release_id = w.release_id
                WHERE w.release_id = UUID_TO_BIN(@release) AND w.status = 'failed' AND w.attempt_count >= 5
                ON DUPLICATE KEY UPDATE outcome = 'unrecoverable', reason_code = VALUES(reason_code), updated_at = UTC_TIMESTAMP(6);
                """, connection, transaction);
            record.Parameters.AddWithValue("@release", releaseId.ToString());
            record.Parameters.AddWithValue("@old", previousReleaseId.ToString());
            await record.ExecuteNonQueryAsync(cancellationToken);
        }
        await CopyFactsAsync(connection, transaction, releaseId, previousReleaseId, exhaustedWithPrevious,
            copyReputation: true, cancellationToken);
        await using (var complete = new MySqlCommand("""
            UPDATE analysis_check_work w JOIN check_analysis a ON a.release_id = w.release_id AND a.check_id = w.check_id
            SET w.status = 'completed', w.updated_at = UTC_TIMESTAMP(6)
            WHERE w.release_id = UUID_TO_BIN(@release) AND w.status = 'failed' AND w.attempt_count >= 5;
            """, connection, transaction))
        {
            complete.Parameters.AddWithValue("@release", releaseId.ToString());
            await complete.ExecuteNonQueryAsync(cancellationToken);
        }
        if (batches) await RecountUnrecoverableAsync(connection, transaction, releaseId, cancellationToken);
    }

    private static async Task RecountUnrecoverableAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            UPDATE analytics_history_batches b SET unrecoverable_checks = (SELECT COUNT(DISTINCT i.check_id)
                FROM analytics_history_batch_items i WHERE i.batch_id = b.id AND i.outcome = 'unrecoverable'),
                updated_at = UTC_TIMESTAMP(6)
            WHERE b.release_id = UUID_TO_BIN(@release);
            """, connection, transaction);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// 分析已全部终态的补算 release：本版本口碑工作全部终态（或口碑未迁移、或显式接受待判定）时原子发布。
    /// 调用方已持有 site_analysis_state 行锁。
    /// </summary>
    private static async Task<HistoryPublishOutcome> TryPublishHistoryCoreAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid siteId, Guid releaseId, bool acceptPendingReputation, CancellationToken cancellationToken)
    {
        await using (var state = new MySqlCommand("""
            SELECT r.status, j.status FROM analysis_releases r JOIN analysis_jobs j ON j.release_id = r.id
            WHERE r.id = UUID_TO_BIN(@release) AND r.site_id = UUID_TO_BIN(@site)
              AND JSON_CONTAINS_PATH(j.scope_json, 'one', '$.repairCandidateCount');
            """, connection, transaction))
        {
            state.Parameters.AddWithValue("@release", releaseId.ToString());
            state.Parameters.AddWithValue("@site", siteId.ToString());
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return HistoryPublishOutcome.NotHistory;
            var release = reader.GetString(0);
            var job = reader.GetString(1);
            if (release == "published") return HistoryPublishOutcome.Published;
            if (release == "failed" || job == "failed") return HistoryPublishOutcome.Failed;
            if (job != "completed") return HistoryPublishOutcome.Analyzing;
        }
        var batches = await HistoryBatchSchema.ExistsAsync(connection, transaction, cancellationToken);
        if (!acceptPendingReputation && await HistoryBatchSchema.ReputationExistsAsync(connection, transaction, cancellationToken))
        {
            await using var pending = new MySqlCommand("""
                SELECT EXISTS (SELECT 1 FROM reputation_check_work WHERE release_id = UUID_TO_BIN(@release)
                               AND status IN ('pending','processing','retry'));
                """, connection, transaction);
            pending.Parameters.AddWithValue("@release", releaseId.ToString());
            if (Convert.ToInt64(await pending.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                if (batches) await SetBatchStatusAsync(connection, transaction, releaseId, "awaiting_reputation", cancellationToken);
                return HistoryPublishOutcome.AwaitingReputation;
            }
        }
        // The state row serializes publication with capture completion enqueueing.
        await using (var publish = new MySqlCommand("""
            UPDATE site_analysis_state s JOIN analysis_releases r ON r.site_id = s.site_id
            SET s.published_release_id = r.id, s.updated_at = UTC_TIMESTAMP(6),
                r.status = 'published', r.published_at = UTC_TIMESTAMP(6)
            WHERE s.site_id = UUID_TO_BIN(@site) AND r.id = UUID_TO_BIN(@release) AND r.status = 'building';
            UPDATE analysis_jobs SET status = 'published', published_at = UTC_TIMESTAMP(6),
                updated_at = UTC_TIMESTAMP(6) WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed';
            """, connection, transaction))
        {
            publish.Parameters.AddWithValue("@site", siteId.ToString());
            publish.Parameters.AddWithValue("@release", releaseId.ToString());
            await publish.ExecuteNonQueryAsync(cancellationToken);
        }
        if (batches)
        {
            await using var items = new MySqlCommand("""
                UPDATE analytics_history_batch_items i JOIN analytics_history_batches b ON b.id = i.batch_id
                SET i.outcome = 'done', i.updated_at = UTC_TIMESTAMP(6)
                WHERE b.release_id = UUID_TO_BIN(@release) AND i.kind = 'rebuild' AND i.outcome = 'pending';
                """, connection, transaction);
            items.Parameters.AddWithValue("@release", releaseId.ToString());
            await items.ExecuteNonQueryAsync(cancellationToken);
            await SetBatchStatusAsync(connection, transaction, releaseId, "published", cancellationToken);
        }
        return HistoryPublishOutcome.Published;
    }

    private static async Task SetBatchStatusAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, string status, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            UPDATE analytics_history_batches SET status = @status, updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND status IN ('rebuilding','awaiting_reputation');
            """, connection, transaction);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// 再检查一个补算 release 能否发布（口碑工作完成或终态失败后、过期扫描后、运维命令调用）。
    /// <paramref name="acceptPendingReputation"/> 只由运维 publish 命令显式传入：接受尚待判定的口碑并立即发布。
    /// </summary>
    public async Task<HistoryPublishOutcome> TryPublishHistoryReleaseAsync(Guid siteId, Guid releaseId,
        bool acceptPendingReputation = false, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await using (var state = new MySqlCommand("SELECT published_release_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site) FOR UPDATE;", connection, transaction))
        {
            state.Parameters.AddWithValue("@site", siteId.ToString());
            await state.ExecuteScalarAsync(cancellationToken);
        }
        var outcome = await TryPublishHistoryCoreAsync(connection, transaction, siteId, releaseId, acceptPendingReputation, cancellationToken);
        // 作业仍在分析：最后一次失败后进程若未刷新（如崩溃），重跑 repair 时在这里补做进度刷新与重试耗尽带入。
        if (outcome == HistoryPublishOutcome.Analyzing
            && await HistoryPreviousReleaseAsync(connection, transaction, releaseId, cancellationToken) is { } previous)
        {
            outcome = await RefreshHistoryJobAsync(connection, transaction, siteId, releaseId, previous, cancellationToken);
            if (acceptPendingReputation && outcome == HistoryPublishOutcome.AwaitingReputation)
                outcome = await TryPublishHistoryCoreAsync(connection, transaction, siteId, releaseId, true, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    /// <summary>口碑过期扫描后：发布所有分析已完成、口碑已全部终态的补算 release。</summary>
    public async Task<int> PublishReadyHistoryReleasesAsync(CancellationToken cancellationToken = default)
    {
        var candidates = new List<(Guid Site, Guid Release)>();
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand("""
                SELECT BIN_TO_UUID(r.site_id), BIN_TO_UUID(r.id) FROM analysis_releases r
                JOIN analysis_jobs j ON j.release_id = r.id
                WHERE r.status = 'building' AND j.status = 'completed'
                  AND JSON_CONTAINS_PATH(j.scope_json, 'one', '$.repairCandidateCount')
                LIMIT 100;
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))));
        }
        var published = 0;
        foreach (var (site, release) in candidates)
            if (await TryPublishHistoryReleaseAsync(site, release, false, cancellationToken) == HistoryPublishOutcome.Published)
                published++;
        return published;
    }

    /// <summary>补算批次建重建作业前的范围判定：已发布版本的配置、识别器、URL 或明细版本漂移时，按窗口补算会变成整站重算。</summary>
    internal async Task<(bool CanReuse, string EffectiveScope, Guid PublishedReleaseId)> HistoryRebuildScopeAsync(Guid tenantId,
        Guid siteId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(s.published_release_id), b.subject_config_version, a.subject_config_version,
                   a.detail_version, a.url_normalization_version, a.extractor_version
            FROM site_analysis_state s JOIN site_brand_settings b ON b.site_id = s.site_id
            JOIN analysis_releases a ON a.id = s.published_release_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.site_id = UUID_TO_BIN(@site);
            """, connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
        var configVersion = reader.GetInt32(1);
        var oldConfig = reader.GetInt32(2);
        var detail = reader.GetString(3);
        var url = reader.GetString(4);
        var extractor = reader.GetString(5);
        var effective = EffectiveScope(true, configVersion, oldConfig, url, extractor);
        if (effective == "requested_scope_with_reuse")
            effective = detail == "detail-v2" ? "historical_evidence_repair" : "detail_version_changed";
        return (CanReuseOutsideScope(true, configVersion, oldConfig, detail, url, extractor), effective,
            Guid.Parse(reader.GetString(0)));
    }

    /// <summary>
    /// 历史补算范围内的回答：复制旧版本已终态的口碑工作、判定（含 model_quote）与情感因子到新版本。
    /// 读取调用方准备好的 history_copy_set；口碑表未迁移时跳过。
    /// </summary>
    private static async Task CopyReputationAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, Guid previousReleaseId, CancellationToken cancellationToken)
    {
        if (!await HistoryBatchSchema.ReputationExistsAsync(connection, transaction, cancellationToken)) return;
        var quote = await ReputationSchema.ModelQuoteColumnExistsAsync(connection, transaction, cancellationToken);
        var quoteColumn = quote ? ", model_quote" : "";
        await using var command = new MySqlCommand($"""
            INSERT IGNORE INTO reputation_check_work (release_id, check_id, tenant_id, site_id, status, attempt_count,
                error_code, created_at, updated_at)
            SELECT UUID_TO_BIN(@release), old.check_id, old.tenant_id, old.site_id, old.status, old.attempt_count,
                   old.error_code, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM reputation_check_work old JOIN history_copy_set h ON h.id = old.check_id
            WHERE old.release_id = UUID_TO_BIN(@old) AND old.status IN ('completed','failed');
            INSERT IGNORE INTO reputation_check_sentiments (release_id, check_id, brand_subject_id, tenant_id, site_id, state,
                confidence, rationale_code, classifier_version, model_version, evidence_start, evidence_end{quoteColumn},
                input_hash, classified_at)
            SELECT UUID_TO_BIN(@release), s.check_id, s.brand_subject_id, s.tenant_id, s.site_id, s.state,
                   s.confidence, s.rationale_code, s.classifier_version, s.model_version, s.evidence_start, s.evidence_end{quoteColumn},
                   s.input_hash, s.classified_at
            FROM reputation_check_sentiments s JOIN history_copy_set h ON h.id = s.check_id
            WHERE s.release_id = UUID_TO_BIN(@old);
            INSERT IGNORE INTO reputation_term_facts (release_id, check_id, brand_subject_id, tenant_id, site_id,
                term_hash, term_key, term_text, polarity, occurrence_count)
            SELECT UUID_TO_BIN(@release), t.check_id, t.brand_subject_id, t.tenant_id, t.site_id,
                   t.term_hash, t.term_key, t.term_text, t.polarity, t.occurrence_count
            FROM reputation_term_facts t JOIN history_copy_set h ON h.id = t.check_id
            WHERE t.release_id = UUID_TO_BIN(@old);
            """, connection, transaction);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        command.Parameters.AddWithValue("@old", previousReleaseId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>064 与 038 表是否存在；只用于补算路径，带事务参数以便在已开启的事务内查询。迁移只加表，确认存在后长期缓存。</summary>
internal static class HistoryBatchSchema
{
    internal const string MissingCode = "ANALYTICS_HISTORY_SCHEMA_NOT_MIGRATED";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Ready = new(StringComparer.Ordinal);

    internal static Task<bool> ExistsAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
        => TablesAsync(connection, transaction, "064", ["analytics_history_batches", "analytics_history_batch_items"], ct);

    internal static Task<bool> ReputationExistsAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
        => TablesAsync(connection, transaction, "038",
            ["reputation_check_work", "reputation_check_sentiments", "reputation_term_facts"], ct);

    private static async Task<bool> TablesAsync(MySqlConnection connection, MySqlTransaction? transaction, string tag,
        string[] tables, CancellationToken ct)
    {
        var key = $"{connection.DataSource}/{connection.Database}/{tag}";
        if (Ready.ContainsKey(key)) return true;
        await using var command = new MySqlCommand($"""
            SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
              AND table_name IN ({string.Join(',', tables.Select(t => $"'{t}'"))});
            """, connection, transaction);
        var exists = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == tables.Length;
        if (exists) Ready[key] = true;
        return exists;
    }
}
