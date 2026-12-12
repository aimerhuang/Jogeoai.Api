using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台审核：通过（写入或补全字典规则）、批量通过、驳回、退回待识别。每个写操作在一个事务内：锁候选行 → 校验版本与状态 →
/// 锁字典行并写入 → 更新候选 → 把被新规则覆盖的其他未结束候选标为已被覆盖 → 追加审计。
/// 加锁顺序固定为 citation_domain_candidates → citation_domain_types → admin_audit_events；批量按请求顺序逐条进行。
/// </summary>
public sealed partial class CitationDomainCandidateStore
{
    /// <summary>请求无效。</summary>
    public const string InvalidInputCode = "CITATION_DOMAIN_INVALID_INPUT";
    /// <summary>版本冲突。</summary>
    public const string VersionConflictCode = "CITATION_DOMAIN_VERSION_CONFLICT";
    /// <summary>状态不允许该操作。</summary>
    public const string InvalidStateCode = "CITATION_DOMAIN_INVALID_STATE";
    /// <summary>字典里已有同名规则，或候选依据的无类别字典行已变化。</summary>
    public const string RuleConflictCode = "CITATION_DOMAIN_RULE_CONFLICT";

    private const string CandidateColumns = """
        c.domain, c.status, c.citation_answers, c.first_seen_at, c.last_seen_at, c.attempts, c.last_error_code, c.existing_rule_domain,
        c.suggested_rule_domain, c.suggested_include_subdomains, c.suggested_site_type, c.suggested_category, c.confidence, c.reason,
        c.page_title, c.page_excerpt, c.fetch_error_code, CAST(c.cited_titles AS CHAR), c.model, c.classified_at,
        BIN_TO_UUID(c.reviewed_by), c.reviewed_at, c.review_note, c.final_rule_domain, c.final_category, c.superseded_by,
        c.version, c.updated_at, u.display_name
        """;

    /// <inheritdoc />
    public Task<CitationDomainCandidateOverview> OverviewAsync(CancellationToken cancellationToken = default) => Guard(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var counts = (await QueryAsync(connection, null, "SELECT status, COUNT(*) FROM citation_domain_candidates GROUP BY status;",
                r => (Status: ParseStatus(r.GetString(0)), Count: Convert.ToInt32(r.GetInt64(1))), cancellationToken))
            .ToDictionary(row => row.Status, row => row.Count);
        var runs = await QueryAsync(connection, null, """
            SELECT run_date, status, started_at, finished_at, provider_configured, discovered, newly_queued, superseded, classified,
                failed, unresolved, error_code
            FROM citation_domain_classifier_runs ORDER BY run_date DESC LIMIT 1;
            """, r => new CitationDomainClassifierRunView(DateOnly.FromDateTime(r.GetDateTime(0)), r.GetString(1), Utc(r.GetDateTime(2)),
                r.IsDBNull(3) ? null : Utc(r.GetDateTime(3)), r.GetBoolean(4), Convert.ToInt32(r.GetUInt32(5)),
                Convert.ToInt32(r.GetUInt32(6)), Convert.ToInt32(r.GetUInt32(7)), Convert.ToInt32(r.GetUInt32(8)),
                Convert.ToInt32(r.GetUInt32(9)), Convert.ToInt32(r.GetUInt32(10)), r.IsDBNull(11) ? null : r.GetString(11)),
            cancellationToken);
        return new CitationDomainCandidateOverview(Enum.GetValues<CitationDomainCandidateStatus>()
            .Select(status => new CitationDomainCandidateStatusCount(status, counts.GetValueOrDefault(status))).ToArray(),
            runs.FirstOrDefault());
    });

    /// <inheritdoc />
    public Task<CursorPage<CitationDomainCandidateView>> ListAsync(CitationDomainCandidateStatus? status, string? query, string? cursor,
        int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw new CollectorStoreException("INVALID_LIMIT", "limit 必须在 1–100 之间。", 400);
        var search = query?.Trim().ToLowerInvariant();
        if (search is { Length: > 100 }) throw Invalid("搜索关键字最多 100 个字符。");
        var after = DecodeCursor(cursor);
        return Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var conditions = new List<string>();
            var parameters = new List<(string, object?)> { ("@limit", limit + 1) };
            if (status is { } s) { conditions.Add("c.status = @status"); parameters.Add(("@status", AppContractNames.ToStorage(s))); }
            if (!string.IsNullOrEmpty(search))
            {
                conditions.Add("c.domain LIKE @search ESCAPE '!'");
                parameters.Add(("@search", "%" + search.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%"));
            }
            if (after is { } position)
            {
                conditions.Add("(c.citation_answers < @after_answers OR c.citation_answers = @after_answers AND c.domain > @after_domain)");
                parameters.Add(("@after_answers", position.Answers));
                parameters.Add(("@after_domain", position.Domain));
            }
            var where = conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", conditions);
            var rows = await QueryAsync(connection, null, $"""
                SELECT {CandidateColumns}
                FROM citation_domain_candidates c LEFT JOIN auth_users u ON u.id = c.reviewed_by
                {where}
                ORDER BY c.citation_answers DESC, c.domain LIMIT @limit;
                """, ReadView, cancellationToken, [.. parameters]);
            var page = rows.Take(limit).ToArray();
            var next = rows.Count > limit ? EncodeCursor(page[^1].CitationAnswers, page[^1].Domain) : null;
            return new CursorPage<CitationDomainCandidateView>(page, next);
        });
    }

    /// <inheritdoc />
    public Task<CitationDomainCandidateView?> GetAsync(string domain, CancellationToken cancellationToken = default) => Guard(async () =>
    {
        if (CitationDomainRules.CanonicalHost(domain, alreadyCanonical: true) is not { } host) return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadAsync(connection, null, host, false, cancellationToken);
    });

    /// <inheritdoc />
    public Task<CitationDomainCandidateView> ApproveAsync(string domain, ApproveCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var host = RequireHost(domain);
        var expected = request.ExpectedVersion ?? throw Invalid("缺少 expectedVersion。");
        return WriteAsync(async (connection, transaction) =>
        {
            await ApproveCoreAsync(connection, transaction, host, expected, request, actor, requireSuggestion: false,
                new HashSet<string>(StringComparer.Ordinal), cancellationToken);
            return (await ReadAsync(connection, transaction, host, false, cancellationToken))!;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CitationDomainCandidateBatchResult> BatchApproveAsync(BatchApproveCitationDomainCandidatesRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.Items is not { Count: > 0 } items || items.Count > CitationDomainCandidateRules.MaxBatch)
            throw Invalid($"一次批量通过 1–{CitationDomainCandidateRules.MaxBatch} 条。");
        var refs = items.Select(item => (Host: RequireHost(item?.Domain),
            Version: item?.ExpectedVersion ?? throw Invalid("每一条都需要 expectedVersion。"))).ToArray();
        if (refs.Select(item => item.Host).Distinct(StringComparer.Ordinal).Count() != refs.Length) throw Invalid("批量通过的域名不能重复。");
        return WriteAsync(async (connection, transaction) =>
        {
            // 同一批里先通过的上级规则可能已经覆盖后面的条目：这些条目视为已处理，直接返回其当前状态。
            var supersededHere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (host, version) in refs)
            {
                if (supersededHere.Contains(host)) continue;
                await ApproveCoreAsync(connection, transaction, host, version, new ApproveCitationDomainCandidateRequest(version), actor,
                    requireSuggestion: true, supersededHere, cancellationToken);
            }
            var views = new List<CitationDomainCandidateView>();
            foreach (var (host, _) in refs) views.Add((await ReadAsync(connection, transaction, host, false, cancellationToken))!);
            return new CitationDomainCandidateBatchResult(views);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CitationDomainCandidateView> RejectAsync(string domain, RejectCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var host = RequireHost(domain);
        var expected = request.ExpectedVersion ?? throw Invalid("缺少 expectedVersion。");
        var note = AdminAuditReason.NormalizeOptional(request.Reason);
        return WriteAsync(async (connection, transaction) =>
        {
            var current = await LockAsync(connection, transaction, host, expected, cancellationToken);
            if (!CitationDomainCandidateRules.OpenStatuses.Contains(current.Status)) throw InvalidStateError("只有待识别、待审核或无法识别的域名可以驳回。");
            await ExecAsync(connection, transaction, """
                UPDATE citation_domain_candidates SET status = 'rejected', reviewed_by = UUID_TO_BIN(@actor), reviewed_at = UTC_TIMESTAMP(6),
                    review_note = @note, final_rule_domain = NULL, final_category = NULL, superseded_by = NULL,
                    version = version + 1, updated_at = UTC_TIMESTAMP(6)
                WHERE domain = @domain;
                """, cancellationToken, ("@domain", host), ("@actor", actor.UserId.ToString()), ("@note", note));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.CitationDomainReject,
                AdminAuditTargetTypes.CitationDomain, host, null, note, null,
                new CitationDomainStatusAuditSummary(AppContractNames.ToStorage(current.Status), "rejected", Category(current.Suggestion))),
                cancellationToken);
            return (await ReadAsync(connection, transaction, host, false, cancellationToken))!;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CitationDomainCandidateView> RequeueAsync(string domain, RequeueCitationDomainCandidateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var host = RequireHost(domain);
        var expected = request.ExpectedVersion ?? throw Invalid("缺少 expectedVersion。");
        return WriteAsync(async (connection, transaction) =>
        {
            var current = await LockAsync(connection, transaction, host, expected, cancellationToken);
            if (current.Status is not (CitationDomainCandidateStatus.PendingReview or CitationDomainCandidateStatus.Unresolved
                or CitationDomainCandidateStatus.Rejected))
                throw InvalidStateError("只有待审核、无法识别或已驳回的域名可以重新识别。");
            await ExecAsync(connection, transaction, $"""
                UPDATE citation_domain_candidates SET {ResetColumns}, updated_at = UTC_TIMESTAMP(6) WHERE domain = @domain;
                """, cancellationToken, ("@domain", host));
            await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.CitationDomainRequeue,
                AdminAuditTargetTypes.CitationDomain, host, null, null, null,
                new CitationDomainStatusAuditSummary(AppContractNames.ToStorage(current.Status), "queued", Category(current.Suggestion))),
                cancellationToken);
            return (await ReadAsync(connection, transaction, host, false, cancellationToken))!;
        }, cancellationToken);
    }

    private async Task ApproveCoreAsync(MySqlConnection connection, MySqlTransaction transaction, string host, int expected,
        ApproveCitationDomainCandidateRequest request, AdminActor actor, bool requireSuggestion, HashSet<string> supersededHere,
        CancellationToken cancellationToken)
    {
        var current = await LockAsync(connection, transaction, host, expected, cancellationToken);
        if (!CitationDomainCandidateRules.OpenStatuses.Contains(current.Status))
            throw InvalidStateError($"{host} 不是待识别、待审核或无法识别状态，不能通过。");
        var suggestion = current.Suggestion;
        if (requireSuggestion && (current.Status != CitationDomainCandidateStatus.PendingReview || suggestion is null))
            throw InvalidStateError($"{host} 没有模型建议，不能批量通过。");
        var category = request.WebsiteCategory ?? suggestion?.WebsiteCategory
            ?? throw Invalid("该域名没有模型建议，请选择类别。");
        if (category == CitationWebsiteCategory.Unclassified) throw Invalid("类别不能是未分类。");

        CitationDomainApprovedRule rule;
        if (current.ExistingRuleDomain is { } existingDomain)
        {
            // 无类别字典行：只补类别，规则域名、子域覆盖与站点粗类保持字典行原样。
            var existing = (await QueryAsync(connection, transaction, """
                SELECT include_subdomains, site_type, website_category FROM citation_domain_types WHERE domain = @domain FOR UPDATE;
                """, r => (Include: r.GetBoolean(0), SiteType: r.GetString(1), Category: r.IsDBNull(2) ? null : r.GetString(2)),
                cancellationToken, ("@domain", existingDomain))).FirstOrDefault();
            if (existing.SiteType is null || existing.Category is not null
                || CitationDomainTypeRule.ParseSiteType(existing.SiteType) is not { } existingType
                || existingType is CitationDomainSiteType.BrandSite or CitationDomainSiteType.EcommerceB2b)
                throw new CollectorStoreException(RuleConflictCode, $"字典规则 {existingDomain} 已变化，请重新识别 {host}。", 409);
            if (request.RuleDomain is { } requested && CitationDomainRules.CanonicalHost(requested) != existingDomain
                || request.IncludeSubdomains is { } include && include != existing.Include
                || request.SiteType is { } type && type != existingType)
                throw Invalid($"该域名命中已有字典规则 {existingDomain}，只能补充类别，不能修改规则域名、子域覆盖或站点粗类。");
            if (!CitationDomainCandidateRules.IsCompatible(existingType, category))
                throw Invalid("类别与字典规则的站点粗类不匹配。");
            rule = new(existingDomain, existing.Include, existingType, category, UpdatesExistingRule: true);
            await ExecAsync(connection, transaction, """
                UPDATE citation_domain_types SET website_category = @category, updated_at = UTC_TIMESTAMP(6)
                WHERE domain = @domain AND website_category IS NULL;
                """, cancellationToken, ("@domain", existingDomain), ("@category", AppContractNames.ToStorage(category)));
        }
        else
        {
            var ruleDomain = request.RuleDomain is { } requested
                ? CitationDomainRules.CanonicalHost(requested) ?? throw Invalid("规则域名不是有效的主机域名。")
                : suggestion?.RuleDomain ?? host;
            var include = request.IncludeSubdomains ?? (ruleDomain == suggestion?.RuleDomain ? suggestion.IncludeSubdomains : true);
            var siteType = request.SiteType ?? CitationDomainCandidateRules.DefaultSiteType(category);
            if (CitationDomainCandidateRules.RuleProblem(host, ruleDomain, include) is { } problem) throw Invalid(problem);
            if (!CitationDomainCandidateRules.IsCompatible(siteType, category))
                throw Invalid("站点粗类与类别不匹配：品牌官网只能是企业/品牌官网，电商B2B 只能是电商/B2B 平台。");
            var taken = await ScalarAsync(connection, transaction, "SELECT 1 FROM citation_domain_types WHERE domain = @domain FOR UPDATE;",
                cancellationToken, ("@domain", ruleDomain));
            if (taken is not null)
                throw new CollectorStoreException(RuleConflictCode, $"字典里已有 {ruleDomain} 的规则，不能覆盖已审核的规则；请改用更具体的规则域名。", 409);
            rule = new(ruleDomain, include, siteType, category, UpdatesExistingRule: false);
            await ExecAsync(connection, transaction, """
                INSERT INTO citation_domain_types (domain, include_subdomains, site_type, platform_key, platform_name, publish_url,
                    source, updated_at, website_category)
                VALUES (@domain, @include, @site_type, NULL, NULL, NULL, @source, UTC_TIMESTAMP(6), @category);
                """, cancellationToken, ("@domain", ruleDomain), ("@include", include),
                ("@site_type", AppContractNames.ToStorage(siteType)), ("@source", CitationDomainCandidateRules.DictionarySource),
                ("@category", AppContractNames.ToStorage(category)));
        }

        await ExecAsync(connection, transaction, """
            UPDATE citation_domain_candidates SET status = 'approved', reviewed_by = UUID_TO_BIN(@actor), reviewed_at = UTC_TIMESTAMP(6),
                review_note = NULL, final_rule_domain = @rule, final_category = @category, superseded_by = NULL,
                version = version + 1, updated_at = UTC_TIMESTAMP(6)
            WHERE domain = @domain;
            """, cancellationToken, ("@domain", host), ("@actor", actor.UserId.ToString()), ("@rule", rule.RuleDomain),
            ("@category", AppContractNames.ToStorage(rule.WebsiteCategory)));

        // 其他未结束候选：命中同一条补全的字典行，或者新规则比它们原先命中的无类别字典行更具体。
        var covered = await QueryAsync(connection, transaction, rule.UpdatesExistingRule
            ? """
              SELECT domain FROM citation_domain_candidates
              WHERE status IN ('queued', 'pending_review', 'unresolved') AND domain <> @domain AND existing_rule_domain = @rule
              ORDER BY domain FOR UPDATE;
              """
            : """
              SELECT domain FROM citation_domain_candidates
              WHERE status IN ('queued', 'pending_review', 'unresolved') AND domain <> @domain
                AND (domain = @rule OR @include AND domain LIKE CONCAT('%.', @rule))
                AND (existing_rule_domain IS NULL OR CHAR_LENGTH(existing_rule_domain) < CHAR_LENGTH(@rule))
              ORDER BY domain FOR UPDATE;
              """, r => r.GetString(0), cancellationToken, ("@domain", host), ("@rule", rule.RuleDomain), ("@include", rule.IncludeSubdomains));
        foreach (var other in covered)
        {
            await ExecAsync(connection, transaction, """
                UPDATE citation_domain_candidates SET status = 'superseded', superseded_by = @rule, reviewed_by = NULL,
                    reviewed_at = UTC_TIMESTAMP(6), version = version + 1, updated_at = UTC_TIMESTAMP(6)
                WHERE domain = @domain;
                """, cancellationToken, ("@domain", other), ("@rule", rule.RuleDomain));
            supersededHere.Add(other);
        }

        await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.CitationDomainApprove,
            AdminAuditTargetTypes.CitationDomain, host, null, null,
            current.Suggestion is null ? null : new CitationDomainApproveAuditSummary(current.Suggestion.RuleDomain,
                current.Suggestion.IncludeSubdomains, AppContractNames.ToStorage(current.Suggestion.SiteType),
                AppContractNames.ToStorage(current.Suggestion.WebsiteCategory), false, null, current.Suggestion.Confidence, 0),
            new CitationDomainApproveAuditSummary(rule.RuleDomain, rule.IncludeSubdomains, AppContractNames.ToStorage(rule.SiteType),
                AppContractNames.ToStorage(rule.WebsiteCategory), rule.UpdatesExistingRule, Category(current.Suggestion),
                current.Suggestion?.Confidence, covered.Count)), cancellationToken);
    }

    private async Task<T> WriteAsync<T>(Func<MySqlConnection, MySqlTransaction, Task<T>> body, CancellationToken cancellationToken)
        => await Guard(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var result = await body(connection, transaction);
            await transaction.CommitAsync(cancellationToken);
            return result;
        });

    private static async Task<CitationDomainCandidateView> LockAsync(MySqlConnection connection, MySqlTransaction transaction, string host,
        int expected, CancellationToken cancellationToken)
    {
        var current = await ReadAsync(connection, transaction, host, true, cancellationToken)
            ?? throw NotFound($"候选域名 {host} ");
        if (current.Version != expected)
            throw new CollectorStoreException(VersionConflictCode, $"{host} 已被其他管理员或每日任务修改，请刷新后重试。", 409);
        return current;
    }

    private static async Task<CitationDomainCandidateView?> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction, string host,
        bool forUpdate, CancellationToken cancellationToken)
    {
        // FOR UPDATE 只锁候选行（OF c），不锁审核人的用户行。
        var rows = await QueryAsync(connection, transaction, $"""
            SELECT {CandidateColumns}
            FROM citation_domain_candidates c LEFT JOIN auth_users u ON u.id = c.reviewed_by
            WHERE c.domain = @domain{(forUpdate ? " FOR UPDATE OF c" : "")};
            """, ReadView, cancellationToken, ("@domain", host));
        return rows.FirstOrDefault();
    }

    private static CitationDomainCandidateView ReadView(MySqlDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        DateTimeOffset? T(int i) => r.IsDBNull(i) ? null : Utc(r.GetDateTime(i));
        CitationDomainSuggestionView? suggestion = null;
        if (S(11) is { } category && AppContractNames.TryParse<CitationWebsiteCategory>(category, out var parsedCategory)
            && S(8) is { } ruleDomain && T(19) is { } classifiedAt)
        {
            var siteType = S(10) is { } type && CitationDomainTypeRule.ParseSiteType(type) is { } parsedType
                ? parsedType : CitationDomainCandidateRules.DefaultSiteType(parsedCategory);
            suggestion = new(ruleDomain, !r.IsDBNull(9) && r.GetBoolean(9), siteType, parsedCategory,
                r.IsDBNull(12) ? 0 : (double)r.GetDecimal(12), S(13), S(18), classifiedAt);
        }
        IReadOnlyList<string> titles = [];
        if (S(17) is { } json)
        {
            try { titles = JsonSerializer.Deserialize<string[]>(json) ?? []; }
            catch (JsonException) { titles = []; }
        }
        CitationDomainReviewView? review = null;
        if (T(21) is { } reviewedAt)
        {
            CitationWebsiteCategory? finalCategory = S(24) is { } final && AppContractNames.TryParse<CitationWebsiteCategory>(final, out var f)
                ? f : null;
            review = new(reviewedAt, S(20) is { } user ? Guid.Parse(user) : null, S(28), S(22), S(23), finalCategory, S(25));
        }
        return new CitationDomainCandidateView(r.GetString(0), ParseStatus(r.GetString(1)), Convert.ToInt32(r.GetUInt32(2)),
            Utc(r.GetDateTime(3)), Utc(r.GetDateTime(4)), r.GetByte(5), S(6), S(7), suggestion,
            new CitationDomainEvidenceView(S(14), S(15), S(16), titles), review, Convert.ToInt32(r.GetUInt32(26)), Utc(r.GetDateTime(27)));
    }

    private static string? Category(CitationDomainSuggestionView? suggestion)
        => suggestion is null ? null : AppContractNames.ToStorage(suggestion.WebsiteCategory);

    private static string RequireHost(string? domain)
        => CitationDomainRules.CanonicalHost(domain) ?? throw Invalid("域名格式无效。");

    private static CollectorStoreException Invalid(string message) => new(InvalidInputCode, message, 400);

    private static CollectorStoreException InvalidStateError(string message) => new(InvalidStateCode, message, 409);

    private static string EncodeCursor(int answers, string domain)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{answers}|{domain}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (int Answers, string Domain)? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor)) return null;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|');
            if (parts.Length == 2 && int.TryParse(parts[0], out var answers) && answers >= 0
                && CitationDomainRules.CanonicalHost(parts[1], alreadyCanonical: true) == parts[1])
                return (answers, parts[1]);
        }
        catch (FormatException) { }
        throw new CollectorStoreException("INVALID_CURSOR", "游标无效。", 400);
    }
}
