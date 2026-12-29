using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 未分类引用域名识别候选（迁移 078）的 MySQL 实现：Worker 侧的每日运行互斥、引用计数、候选同步与识别结果写入，
/// 以及后台审核（<c>CitationDomainCandidateStore.Admin.cs</c>）。<c>version</c> 只在状态或建议变化时 +1，
/// 每日刷新引用数不改版本，不会让管理员正在审核的条目冲突。任一表不存在时抛出 503。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入。</param>
public sealed partial class CitationDomainCandidateStore(MySqlDatabase database, AdminAuditWriter audit)
    : ICitationDomainCandidateStore, ICitationDomainCandidateAdminStore
{
    private const int MaxTitleLength = 200;

    // 免费体检的回答不参与：访客可以要求删除自己的体检，而候选会留下引用标题、网页摘录和模型写的理由，里面常有品牌名。
    private static readonly string NotFreeCheck = $"c.tenant_id <> UUID_TO_BIN('{FreeCheckDefinition.TenantId}')";

    // 重新入队时清空上一轮的建议、证据与审核结果（引用数与首次发现时间保留）。
    private const string ResetColumns = """
        status = 'queued', attempts = 0, last_attempt_at = NULL, last_error_code = NULL,
        suggested_rule_domain = NULL, suggested_include_subdomains = NULL, suggested_site_type = NULL, suggested_category = NULL,
        confidence = NULL, reason = NULL, page_title = NULL, page_excerpt = NULL, fetch_error_code = NULL, cited_titles = NULL,
        model = NULL, classified_at = NULL, reviewed_by = NULL, reviewed_at = NULL, review_note = NULL,
        final_rule_domain = NULL, final_category = NULL, superseded_by = NULL, version = version + 1
        """;

    /// <inheritdoc />
    public Task<bool> TryStartRunAsync(DateOnly runDate, DateTimeOffset staleBefore, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                var rows = await QueryAsync(connection, transaction, """
                    SELECT status, started_at, finished_at FROM citation_domain_classifier_runs WHERE run_date = @date FOR UPDATE;
                    """, r => (Status: r.GetString(0), StartedAt: Utc(r.GetDateTime(1)),
                        FinishedAt: r.IsDBNull(2) ? (DateTimeOffset?)null : Utc(r.GetDateTime(2))),
                    cancellationToken, ("@date", runDate.ToDateTime(TimeOnly.MinValue)));
                var now = DateTimeOffset.UtcNow;
                if (rows.Count == 0)
                {
                    await ExecAsync(connection, transaction, """
                        INSERT INTO citation_domain_classifier_runs (run_date, status, started_at) VALUES (@date, 'running', @now);
                        """, cancellationToken, ("@date", runDate.ToDateTime(TimeOnly.MinValue)), ("@now", now.UtcDateTime));
                }
                else
                {
                    var row = rows[0];
                    // 进程崩溃留下的运行中记录超时后接管；失败的运行 1 小时后允许当天重试；完成的不再运行。
                    var retake = row.Status == "running" && row.StartedAt < staleBefore
                        || row.Status == "failed" && row.FinishedAt < now.AddHours(-1);
                    if (!retake) { await transaction.RollbackAsync(cancellationToken); return false; }
                    await ExecAsync(connection, transaction, """
                        UPDATE citation_domain_classifier_runs SET status = 'running', started_at = @now, finished_at = NULL,
                            provider_configured = 0, discovered = 0, newly_queued = 0, superseded = 0, classified = 0, failed = 0,
                            unresolved = 0, error_code = NULL
                        WHERE run_date = @date;
                        """, cancellationToken, ("@date", runDate.ToDateTime(TimeOnly.MinValue)), ("@now", now.UtcDateTime));
                }
                await transaction.CommitAsync(cancellationToken);
                return true;
            }
            // 两个 Worker 同时登记同一天：后到的一方放弃。
            catch (MySqlException exception) when (exception.Number is 1062 or 1213)
            {
                return false;
            }
        });

    /// <inheritdoc />
    public Task FinishRunAsync(DateOnly runDate, CitationDomainRunResult result, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            ArgumentNullException.ThrowIfNull(result);
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await ExecAsync(connection, null, """
                UPDATE citation_domain_classifier_runs SET status = @status, finished_at = UTC_TIMESTAMP(6),
                    provider_configured = @provider, discovered = @discovered, newly_queued = @queued, superseded = @superseded,
                    classified = @classified, failed = @failed, unresolved = @unresolved, error_code = @error
                WHERE run_date = @date;
                """, cancellationToken, ("@date", runDate.ToDateTime(TimeOnly.MinValue)), ("@status", result.Status),
                ("@provider", result.ProviderConfigured), ("@discovered", result.Discovered), ("@queued", result.NewlyQueued),
                ("@superseded", result.Superseded), ("@classified", result.Classified), ("@failed", result.Failed),
                ("@unresolved", result.Unresolved), ("@error", result.ErrorCode));
            return true;
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<CitationDomainHostCount>> ReadRecentHostCountsAsync(DateTimeOffset since,
        CancellationToken cancellationToken = default) => Guard(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 同一回答可能有多个分析版本，按回答去重；只计成功回答，不计管理员的网页节点测试回答和免费体检。
        var rows = await QueryAsync(connection, null, $"""
            SELECT e.domain, COUNT(DISTINCT e.check_id)
            FROM citation_events e
            JOIN visibility_checks c ON c.id = e.check_id
            WHERE c.captured_at >= @since AND c.status = 'succeeded' AND {NotFreeCheck} AND {TestRunSql.Exclude("c")}
            GROUP BY e.domain;
            """, r => (Domain: r.GetString(0), Answers: Convert.ToInt32(r.GetInt64(1))), cancellationToken, ("@since", since.UtcDateTime));
        var merged = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (domain, answers) in rows)
        {
            if (CitationDomainRules.CanonicalHost(domain) is not { } host || CitationDomainRules.IsPlaceholder(host)) continue;
            merged[host] = merged.GetValueOrDefault(host) + answers;
        }
        return (IReadOnlyList<CitationDomainHostCount>)merged.Select(pair => new CitationDomainHostCount(pair.Key, pair.Value))
            .OrderBy(item => item.Domain, StringComparer.Ordinal).ToArray();
    });

    /// <inheritdoc />
    public Task<IReadOnlyList<CitationDomainCandidateState>> ReadStatesAsync(CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var rows = await QueryAsync(connection, null, "SELECT domain, status, reviewed_at FROM citation_domain_candidates;",
                r => new CitationDomainCandidateState(r.GetString(0), ParseStatus(r.GetString(1)),
                    r.IsDBNull(2) ? null : Utc(r.GetDateTime(2))), cancellationToken);
            return (IReadOnlyList<CitationDomainCandidateState>)rows;
        });

    /// <inheritdoc />
    public Task<CitationDomainSyncResult> SyncAsync(IReadOnlyList<CitationDomainDiscovered> discovered,
        IReadOnlyDictionary<string, string> supersede, DateTimeOffset rejectedBefore, DateTimeOffset now,
        CancellationToken cancellationToken = default) => Guard(async () =>
    {
        ArgumentNullException.ThrowIfNull(discovered);
        ArgumentNullException.ThrowIfNull(supersede);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var states = (await QueryAsync(connection, transaction,
                "SELECT domain, status, reviewed_at FROM citation_domain_candidates FOR UPDATE;",
                r => new CitationDomainCandidateState(r.GetString(0), ParseStatus(r.GetString(1)),
                    r.IsDBNull(2) ? null : Utc(r.GetDateTime(2))), cancellationToken))
            .ToDictionary(state => state.Domain, StringComparer.Ordinal);
        int queued = 0, superseded = 0;
        foreach (var item in discovered)
        {
            var parameters = new (string, object?)[]
            {
                ("@domain", item.Domain), ("@answers", item.Answers), ("@existing", item.ExistingRuleDomain), ("@now", now.UtcDateTime)
            };
            if (!states.TryGetValue(item.Domain, out var state))
            {
                await ExecAsync(connection, transaction, """
                    INSERT INTO citation_domain_candidates (domain, status, citation_answers, first_seen_at, last_seen_at,
                        existing_rule_domain, version, updated_at)
                    VALUES (@domain, 'queued', @answers, @now, @now, @existing, 1, @now);
                    """, cancellationToken, parameters);
                queued++;
                continue;
            }
            var requeue = state.Status is CitationDomainCandidateStatus.Approved or CitationDomainCandidateStatus.Superseded
                || state.Status == CitationDomainCandidateStatus.Rejected && (state.ReviewedAt is null || state.ReviewedAt < rejectedBefore);
            await ExecAsync(connection, transaction, $"""
                UPDATE citation_domain_candidates SET citation_answers = @answers, last_seen_at = @now,
                    existing_rule_domain = @existing, updated_at = @now{(requeue ? ", " + ResetColumns : "")}
                WHERE domain = @domain;
                """, cancellationToken, parameters);
            if (requeue) queued++;
        }
        foreach (var (domain, rule) in supersede.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!states.TryGetValue(domain, out var state) || !CitationDomainCandidateRules.OpenStatuses.Contains(state.Status)) continue;
            superseded += await ExecAsync(connection, transaction, """
                UPDATE citation_domain_candidates SET status = 'superseded', superseded_by = @rule, reviewed_by = NULL,
                    reviewed_at = @now, version = version + 1, updated_at = @now
                WHERE domain = @domain AND status IN ('queued', 'pending_review', 'unresolved');
                """, cancellationToken, ("@domain", domain), ("@rule", Truncate(rule, 253)), ("@now", now.UtcDateTime));
        }
        await transaction.CommitAsync(cancellationToken);
        return new CitationDomainSyncResult(queued, superseded);
    });

    /// <inheritdoc />
    public Task<IReadOnlyList<CitationDomainQueuedCandidate>> ReadQueuedAsync(int limit, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var rows = await QueryAsync(connection, null, """
                SELECT domain, existing_rule_domain, attempts FROM citation_domain_candidates
                WHERE status = 'queued' ORDER BY citation_answers DESC, domain LIMIT @limit;
                """, r => new CitationDomainQueuedCandidate(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetByte(2)),
                cancellationToken, ("@limit", Math.Clamp(limit, 1, 1000)));
            return (IReadOnlyList<CitationDomainQueuedCandidate>)rows;
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ReadCitedTitlesAsync(string domain, DateTimeOffset since, int limit,
        CancellationToken cancellationToken = default) => Guard(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 经 analysis_releases 进入 citation_events，以便使用 (release_id, domain, check_id) 索引。
        var rows = await QueryAsync(connection, null, $"""
            SELECT e.title, MAX(c.captured_at) AS latest
            FROM analysis_releases r
            JOIN citation_events e ON e.release_id = r.id AND e.domain = @domain
            JOIN visibility_checks c ON c.id = e.check_id
            WHERE c.captured_at >= @since AND e.title IS NOT NULL AND TRIM(e.title) <> '' AND {NotFreeCheck} AND {TestRunSql.Exclude("c")}
            GROUP BY e.title ORDER BY latest DESC, e.title LIMIT @limit;
            """, r => r.GetString(0), cancellationToken, ("@domain", domain), ("@since", since.UtcDateTime),
            ("@limit", Math.Clamp(limit, 1, 20)));
        return (IReadOnlyList<string>)rows.Select(title => Clean(title, MaxTitleLength)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
    });

    /// <inheritdoc />
    public Task<bool> SaveSuggestionAsync(string domain, CitationDomainSuggestion suggestion, CitationDomainEvidence evidence, string model,
        DateTimeOffset now, CancellationToken cancellationToken = default) => Guard(async () =>
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(evidence);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var changed = await ExecAsync(connection, null, """
            UPDATE citation_domain_candidates SET status = 'pending_review', attempts = attempts + 1, last_attempt_at = @now,
                last_error_code = NULL, suggested_rule_domain = @rule, suggested_include_subdomains = @include,
                suggested_site_type = @site_type, suggested_category = @category, confidence = @confidence, reason = @reason,
                page_title = @title, page_excerpt = @excerpt, fetch_error_code = @fetch_error, cited_titles = CAST(@titles AS JSON),
                model = @model, classified_at = @now, version = version + 1, updated_at = @now
            WHERE domain = @domain AND status = 'queued';
            """, cancellationToken, [("@domain", domain), ("@now", now.UtcDateTime), ("@rule", suggestion.RuleDomain),
                ("@include", suggestion.IncludeSubdomains), ("@site_type", AppContractNames.ToStorage(suggestion.SiteType)),
                ("@category", AppContractNames.ToStorage(suggestion.WebsiteCategory)), ("@confidence", (decimal)suggestion.Confidence),
                ("@reason", suggestion.Reason), ("@model", Truncate(model, 128)), .. EvidenceParameters(evidence)]);
        return changed > 0;
    });

    /// <inheritdoc />
    public Task<CitationDomainCandidateStatus?> RecordFailureAsync(string domain, string errorCode, CitationDomainEvidence evidence,
        int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default) => Guard(async () =>
    {
        ArgumentNullException.ThrowIfNull(evidence);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // MySQL 按书写顺序求值 SET：先用旧的 attempts 决定状态，再自增。
        var changed = await ExecAsync(connection, transaction, """
            UPDATE citation_domain_candidates SET status = IF(attempts + 1 >= @max, 'unresolved', 'queued'),
                attempts = attempts + 1, last_attempt_at = @now, last_error_code = @error,
                page_title = @title, page_excerpt = @excerpt, fetch_error_code = @fetch_error, cited_titles = CAST(@titles AS JSON),
                version = version + 1, updated_at = @now
            WHERE domain = @domain AND status = 'queued';
            """, cancellationToken, [("@domain", domain), ("@now", now.UtcDateTime), ("@error", Truncate(errorCode, 48)),
                ("@max", Math.Max(1, maxAttempts)), .. EvidenceParameters(evidence)]);
        CitationDomainCandidateStatus? status = null;
        if (changed > 0)
            status = ParseStatus((string)(await ScalarAsync(connection, transaction,
                "SELECT status FROM citation_domain_candidates WHERE domain = @domain;", cancellationToken, ("@domain", domain)))!);
        await transaction.CommitAsync(cancellationToken);
        return status;
    });

    private static (string, object?)[] EvidenceParameters(CitationDomainEvidence evidence) =>
    [
        ("@title", Clean(evidence.PageTitle, 300)), ("@excerpt", Clean(evidence.PageExcerpt, 600)),
        ("@fetch_error", Truncate(evidence.FetchErrorCode, 48)),
        ("@titles", JsonSerializer.Serialize(evidence.CitedTitles.Take(5).Select(title => Clean(title, MaxTitleLength)).OfType<string>()))
    ];

    internal static CitationDomainCandidateStatus ParseStatus(string value)
        => AppContractNames.TryParse<CitationDomainCandidateStatus>(value, out var status)
            ? status : throw new InvalidOperationException($"Unknown citation domain candidate status '{value}'.");

    private static async Task<T> Guard<T>(Func<Task<T>> body)
    {
        try { return await body(); }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw new CollectorStoreException(CitationDomainCandidateRules.SchemaNotMigrated, "未分类域名审核尚未部署（缺少迁移 078）。", 503);
        }
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>去掉控制字符、合并空白并截断（不拆开代理对）；空串视为空。</summary>
    internal static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = string.Join(' ', new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length == 0 ? null : Truncate(cleaned, max);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max) return value;
        var cut = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..cut];
    }
}
