using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 公开榜单后台存储的 MySQL 实现（迁移 076，design.md 第 3、5 节）：配置读写与各期的状态流转。
/// 配置写操作先锁榜单行（同一张榜单的配置写入串行，词冲突与示例数上限在锁内校验），再靠唯一键兜底；
/// 每个有实际变化的写操作在提交前写一条后台审计（目标类型 <c>public_ranking</c>）。表不存在时抛出 503。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入。</param>
/// <param name="options">公开榜单配置（采集时刻、样本量门槛、申诉邮箱）。</param>
/// <param name="clock">时钟；不提供时用系统时间。</param>
public sealed partial class PublicRankingAdminStore(MySqlDatabase database, AdminAuditWriter audit, IOptions<PublicRankingOptions> options,
    TimeProvider? clock = null) : IPublicRankingAdminStore
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    /// <inheritdoc />
    public Task<IReadOnlyList<PublicRankingListItem>> ListAsync(CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var now = Now;
        var (week, _) = CurrentWeek(options.Value, now);
        var rows = await QueryAsync(connection, null, $"""
            SELECT {RankingColumns},
                (SELECT COUNT(*) FROM public_ranking_brands b WHERE b.ranking_id = public_rankings.id AND b.status = 'active'),
                (SELECT COUNT(*) FROM public_ranking_questions q WHERE q.ranking_id = public_rankings.id AND q.status = 'active'),
                (SELECT e.week_start FROM public_ranking_editions e WHERE e.ranking_id = public_rankings.id ORDER BY e.week_start DESC LIMIT 1),
                (SELECT e.status FROM public_ranking_editions e WHERE e.ranking_id = public_rankings.id ORDER BY e.week_start DESC LIMIT 1),
                EXISTS (SELECT 1 FROM public_ranking_editions e WHERE e.ranking_id = public_rankings.id AND e.week_start = @week)
            FROM public_rankings ORDER BY created_at, slug;
            """, r => (Ranking: ReadRanking(r), Brands: Int(r, 11), Questions: Int(r, 12),
                LatestWeek: r.IsDBNull(13) ? (DateOnly?)null : DateOnly.FromDateTime(r.GetDateTime(13)), LatestStatus: NullableString(r, 14),
                HasCurrent: Int(r, 15) != 0), cancellationToken, ("@week", Date(week)));
        return (IReadOnlyList<PublicRankingListItem>)rows.Select(row => new PublicRankingListItem(row.Ranking.Id, row.Ranking.Slug,
            row.Ranking.Name, row.Ranking.Industry, row.Ranking.Status, row.Ranking.RowVersion, row.Brands, row.Questions, row.LatestWeek,
            row.LatestStatus, NextCollectAt(options.Value, row.Ranking.Status, row.HasCurrent, now))).ToArray();
    });

    /// <inheritdoc />
    public Task<PublicRankingConfiguration?> GetAsync(Guid rankingId, CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadConfigurationAsync(connection, rankingId, cancellationToken);
    });

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> SetStatusAsync(Guid rankingId, string status, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var target = status?.Trim();
        if (target is not (PublicRankingStatuses.Active or PublicRankingStatuses.Paused))
            throw Invalid("榜单状态只能改为 active（启用）或 paused（暂停）。");
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            EnsureVersion(ranking.RowVersion, expectedVersion, "榜单");
            if (ranking.Status == target) return false;
            if (target == PublicRankingStatuses.Active)
            {
                var counts = (await QueryAsync(connection, transaction, """
                    SELECT (SELECT COUNT(*) FROM public_ranking_questions WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'active'),
                           (SELECT COUNT(*) FROM public_ranking_brands WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'active');
                    """, r => (Questions: Int(r, 0), Brands: Int(r, 1)), cancellationToken, ("@ranking", rankingId.ToString())))[0];
                if (counts.Questions < 1 || counts.Brands < 2)
                    throw new CollectorStoreException(PublicRankingErrorCodes.NotReady,
                        $"启用榜单至少需要 1 个启用的问题和 2 个品牌（当前 {counts.Questions} 个问题、{counts.Brands} 个品牌）。", 409);
            }
            await BumpRankingAsync(connection, transaction, ranking, cancellationToken, ("status", target));
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingStatusSet, rankingId,
                new PublicRankingStatusAuditSummary(ranking.Status), new PublicRankingStatusAuditSummary(target), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> CreateBrandAsync(Guid rankingId, PublicRankingBrandCreate request, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);
        EnsureAliasCount(request.Aliases);
        var terms = PublicRankingRules.BrandTerms(request.DisplayName, request.Aliases);
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            EnsureVersion(ranking.RowVersion, expectedVersion, "榜单");
            var brandId = Guid.NewGuid();
            var (brands, exclusions) = await ReadConflictInputAsync(connection, transaction, rankingId, null, cancellationToken);
            brands.Add(new PublicRankingBrandTerms(brandId, terms[0].Display, terms));
            PublicRankingRules.EnsureNoTermConflicts(brands, exclusions);
            var now = Now;
            await ExecAsync(connection, transaction, """
                INSERT INTO public_ranking_brands (id, ranking_id, display_name, status, row_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), @name, 'active', 1, @now, @now);
                """, cancellationToken, ("@id", brandId.ToString()), ("@ranking", rankingId.ToString()), ("@name", terms[0].Display),
                ("@now", now.UtcDateTime));
            await InsertTermsAsync(connection, transaction, rankingId, brandId, terms, now, cancellationToken);
            await BumpRankingAsync(connection, transaction, ranking, cancellationToken);
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingBrandCreate, rankingId, null,
                BrandSummary(brandId, terms, PublicRankingBrandStatuses.Active), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> UpdateBrandAsync(Guid rankingId, Guid brandId, PublicRankingBrandUpdate request, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);
        var status = request.Status?.Trim();
        if (status is not (null or PublicRankingBrandStatuses.Active or PublicRankingBrandStatuses.Removed))
            throw Invalid("品牌状态只能改为 active（恢复）或 removed（移出）。");
        EnsureAliasCount(request.Aliases);
        if (request.DisplayName is not null) PublicRankingRules.DisplayName(request.DisplayName);
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            var brand = (await QueryAsync(connection, transaction, """
                SELECT display_name, status, row_version FROM public_ranking_brands
                WHERE id = UUID_TO_BIN(@id) AND ranking_id = UUID_TO_BIN(@ranking) FOR UPDATE;
                """, r => (Name: r.GetString(0), Status: r.GetString(1), Version: Int(r, 2)), cancellationToken,
                ("@id", brandId.ToString()), ("@ranking", rankingId.ToString()))).FirstOrDefault();
            if (brand.Name is null) throw NotFound("品牌");
            EnsureVersion(brand.Version, expectedVersion, "品牌");
            var (brands, exclusions) = await ReadConflictInputAsync(connection, transaction, rankingId, null, cancellationToken);
            var current = brands.First(b => b.BrandId == brandId).Terms;
            var aliases = request.Aliases ?? current.Skip(1).Select(t => t.Display).ToArray();
            var terms = PublicRankingRules.BrandTerms(request.DisplayName ?? brand.Name, aliases);
            var newStatus = status ?? brand.Status;
            var termsChanged = !terms.SequenceEqual(current);
            var nameChanged = terms[0].Display != brand.Name;
            if (!termsChanged && !nameChanged && newStatus == brand.Status) return false;
            if (termsChanged)
            {
                var others = brands.Where(b => b.BrandId != brandId).ToList();
                others.Add(new PublicRankingBrandTerms(brandId, terms[0].Display, terms));
                PublicRankingRules.EnsureNoTermConflicts(others, exclusions);
                await ExecAsync(connection, transaction,
                    "DELETE FROM public_ranking_terms WHERE ranking_id = UUID_TO_BIN(@ranking) AND brand_id = UUID_TO_BIN(@brand);",
                    cancellationToken, ("@ranking", rankingId.ToString()), ("@brand", brandId.ToString()));
                await InsertTermsAsync(connection, transaction, rankingId, brandId, terms, Now, cancellationToken);
            }
            var updated = await ExecAsync(connection, transaction, """
                UPDATE public_ranking_brands SET display_name = @name, status = @status, row_version = row_version + 1, updated_at = @now
                WHERE id = UUID_TO_BIN(@id) AND row_version = @version;
                """, cancellationToken, ("@name", terms[0].Display), ("@status", newStatus), ("@now", Now.UtcDateTime),
                ("@id", brandId.ToString()), ("@version", brand.Version));
            if (updated != 1) throw VersionConflict("品牌");
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingBrandUpdate, rankingId,
                BrandSummary(brandId, current, brand.Status), BrandSummary(brandId, terms, newStatus), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> SetExclusionsAsync(Guid rankingId, IReadOnlyList<string> exclusions, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var values = PublicRankingRules.Exclusions(exclusions);
        if (values.Count > PublicRankingAdminLimits.MaxExclusions)
            throw Invalid($"排除词最多 {PublicRankingAdminLimits.MaxExclusions} 个。");
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            EnsureVersion(ranking.RowVersion, expectedVersion, "榜单");
            var (brands, current) = await ReadConflictInputAsync(connection, transaction, rankingId, null, cancellationToken);
            if (values.SequenceEqual(current)) return false;
            PublicRankingRules.EnsureNoTermConflicts(brands, values);
            await ExecAsync(connection, transaction,
                "DELETE FROM public_ranking_terms WHERE ranking_id = UUID_TO_BIN(@ranking) AND kind = 'exclusion';",
                cancellationToken, ("@ranking", rankingId.ToString()));
            await InsertTermsAsync(connection, transaction, rankingId, null, values, Now, cancellationToken);
            await BumpRankingAsync(connection, transaction, ranking, cancellationToken);
            var before = current.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            var after = values.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            var added = values.Where(t => !before.Contains(t.Key)).Select(t => t.Display).ToArray();
            var removed = current.Where(t => !after.Contains(t.Key)).Select(t => t.Display).ToArray();
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingExclusionsSet, rankingId,
                new PublicRankingExclusionsBeforeAuditSummary(current.Count),
                new PublicRankingExclusionsAfterAuditSummary(values.Count, added.Take(PublicRankingExclusionsAfterAuditSummary.MaxListed).ToArray(),
                    added.Length, removed.Take(PublicRankingExclusionsAfterAuditSummary.MaxListed).ToArray(), removed.Length), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> CreateQuestionAsync(Guid rankingId, PublicRankingQuestionCreate request, int expectedVersion,
        AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);
        var content = PublicRankingRules.QuestionText(request.Content);
        var category = PublicRankingRules.Category(request.Category);
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            EnsureVersion(ranking.RowVersion, expectedVersion, "榜单");
            await EnsureActiveQuestionRoomAsync(connection, transaction, rankingId, cancellationToken);
            if (request.IsExample)
                PublicRankingRules.EnsureExampleLimit(await CountExamplesAsync(connection, transaction, rankingId, null, cancellationToken) + 1);
            var promptId = await CreatePromptAsync(connection, transaction, ranking.SiteId, content, cancellationToken);
            var questionId = Guid.NewGuid();
            var now = Now;
            await ExecAsync(connection, transaction, """
                INSERT INTO public_ranking_questions (id, ranking_id, prompt_id, category, is_example, status, row_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), UUID_TO_BIN(@prompt), @category, @example, 'active', 1, @now, @now);
                """, cancellationToken, ("@id", questionId.ToString()), ("@ranking", rankingId.ToString()), ("@prompt", promptId.ToString()),
                ("@category", category), ("@example", request.IsExample), ("@now", now.UtcDateTime));
            await BumpRankingAsync(connection, transaction, ranking, cancellationToken);
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingQuestionCreate, rankingId, null,
                new PublicRankingQuestionAuditSummary(questionId, promptId, content, category, request.IsExample,
                    PublicRankingQuestionStatuses.Active), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingConfiguration> UpdateQuestionAsync(Guid rankingId, Guid questionId, PublicRankingQuestionUpdate request,
        int expectedVersion, AdminActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);
        var status = request.Status?.Trim();
        if (status is not (null or PublicRankingQuestionStatuses.Active or PublicRankingQuestionStatuses.Disabled))
            throw Invalid("问题状态只能改为 active（恢复）或 disabled（停用）。");
        var content = request.Content is null ? null : PublicRankingRules.QuestionText(request.Content);
        var category = request.Category is null ? null : PublicRankingRules.Category(request.Category);
        return WriteConfigurationAsync(rankingId, async (connection, transaction, ranking) =>
        {
            var question = (await QueryAsync(connection, transaction, """
                SELECT BIN_TO_UUID(q.prompt_id), p.content, q.category, q.is_example, q.status, q.row_version
                FROM public_ranking_questions q JOIN prompts p ON p.id = q.prompt_id
                WHERE q.id = UUID_TO_BIN(@id) AND q.ranking_id = UUID_TO_BIN(@ranking) FOR UPDATE;
                """, r => new { PromptId = Guid.Parse(r.GetString(0)), Content = r.GetString(1), Category = r.GetString(2),
                    IsExample = r.GetBoolean(3), Status = r.GetString(4), Version = Int(r, 5) }, cancellationToken,
                ("@id", questionId.ToString()), ("@ranking", rankingId.ToString()))).FirstOrDefault() ?? throw NotFound("问题");
            EnsureVersion(question.Version, expectedVersion, "问题");
            var newContent = content ?? question.Content;
            var newCategory = category ?? question.Category;
            var newExample = request.IsExample ?? question.IsExample;
            var newStatus = status ?? question.Status;
            var contentChanged = !string.Equals(newContent, question.Content, StringComparison.Ordinal);
            if (!contentChanged && newCategory == question.Category && newExample == question.IsExample && newStatus == question.Status)
                return false;
            // 从停用恢复为启用：启用的问题数不能超过上限（单轮采集最多 200 个提问）。
            if (newStatus == PublicRankingQuestionStatuses.Active && question.Status != PublicRankingQuestionStatuses.Active)
                await EnsureActiveQuestionRoomAsync(connection, transaction, rankingId, cancellationToken);
            var countsNow = question.IsExample && question.Status == PublicRankingQuestionStatuses.Active;
            var countsAfter = newExample && newStatus == PublicRankingQuestionStatuses.Active;
            if (countsAfter && !countsNow)
                PublicRankingRules.EnsureExampleLimit(await CountExamplesAsync(connection, transaction, rankingId, questionId, cancellationToken) + 1);
            var promptId = question.PromptId;
            var now = Now;
            if (contentChanged)
            {
                // 不改写已被采集引用的提问：停用并归档旧行，新建一条并改指向（design.md 3.1）。
                await ExecAsync(connection, transaction, """
                    UPDATE prompts SET enabled = FALSE, archived_at = @now, updated_at = @now
                    WHERE id = UUID_TO_BIN(@prompt) AND site_id = UUID_TO_BIN(@site);
                    """, cancellationToken, ("@now", now.UtcDateTime), ("@prompt", promptId.ToString()), ("@site", ranking.SiteId.ToString()));
                promptId = await CreatePromptAsync(connection, transaction, ranking.SiteId, newContent, cancellationToken);
            }
            var updated = await ExecAsync(connection, transaction, """
                UPDATE public_ranking_questions SET prompt_id = UUID_TO_BIN(@prompt), category = @category, is_example = @example,
                    status = @status, row_version = row_version + 1, updated_at = @now
                WHERE id = UUID_TO_BIN(@id) AND row_version = @version;
                """, cancellationToken, ("@prompt", promptId.ToString()), ("@category", newCategory), ("@example", newExample),
                ("@status", newStatus), ("@now", now.UtcDateTime), ("@id", questionId.ToString()), ("@version", question.Version));
            if (updated != 1) throw VersionConflict("问题");
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingQuestionUpdate, rankingId,
                new PublicRankingQuestionAuditSummary(questionId, question.PromptId, question.Content, question.Category, question.IsExample,
                    question.Status),
                new PublicRankingQuestionAuditSummary(questionId, promptId, newContent, newCategory, newExample, newStatus), cancellationToken);
            return true;
        }, cancellationToken);
    }

    // ---- 共用 ----

    private Task<PublicRankingConfiguration> WriteConfigurationAsync(Guid rankingId,
        Func<MySqlConnection, MySqlTransaction, PublicRanking, Task<bool>> body, CancellationToken ct) => GuardAsync(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var ranking = await ReadRankingAsync(connection, transaction, rankingId, forUpdate: true, ct) ?? throw NotFound("榜单");
            bool changed;
            try { changed = await body(connection, transaction, ranking); }
            catch (MySqlException exception) when (exception.Number == 1062)
            {
                // 规则校验之后仍撞上唯一键（并发写入或规范化差异）：同一张榜单内一个词只能属于一个品牌，且不能与排除词相同。
                throw new CollectorStoreException(PublicRankingErrorCodes.TermConflict, "这个词已被其他品牌或排除词使用。", 409);
            }
            if (changed) await transaction.CommitAsync(ct);
            else await transaction.RollbackAsync(ct);
        }
        return await ReadConfigurationAsync(connection, rankingId, ct) ?? throw NotFound("榜单");
    });

    private async Task<PublicRankingConfiguration?> ReadConfigurationAsync(MySqlConnection connection, Guid rankingId, CancellationToken ct)
    {
        var ranking = await ReadRankingAsync(connection, null, rankingId, false, ct);
        if (ranking is null) return null;
        var brands = await ReadBrandsAsync(connection, null, rankingId, ct);
        var terms = await ReadTermsAsync(connection, null, rankingId, ct);
        var questions = await QueryAsync(connection, null, """
            SELECT BIN_TO_UUID(q.id), BIN_TO_UUID(q.ranking_id), BIN_TO_UUID(q.prompt_id), p.content, q.category, q.is_example, q.status,
                   q.row_version, q.created_at, q.updated_at
            FROM public_ranking_questions q JOIN prompts p ON p.id = q.prompt_id
            WHERE q.ranking_id = UUID_TO_BIN(@ranking) ORDER BY q.created_at, q.id;
            """, r => new PublicRankingQuestion(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), Guid.Parse(r.GetString(2)),
                r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetString(6), Int(r, 7), Utc(r.GetDateTime(8)), Utc(r.GetDateTime(9))),
            ct, ("@ranking", rankingId.ToString()));
        var now = Now;
        var (week, _) = CurrentWeek(options.Value, now);
        var hasCurrent = Convert.ToInt32(await ScalarAsync(connection, null,
            "SELECT COUNT(*) FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@ranking) AND week_start = @week;", ct,
            ("@ranking", rankingId.ToString()), ("@week", Date(week)))) > 0;
        return new PublicRankingConfiguration(ranking,
            brands.Select(b => new PublicRankingBrandView(b.Id, b.DisplayName,
                terms.Where(t => t.BrandId == b.Id && t.Kind == PublicRankingTermKinds.Alias).Select(t => t.DisplayValue).ToArray(),
                b.Status, b.RowVersion, b.CreatedAt, b.UpdatedAt)).ToArray(),
            terms.Where(t => t.Kind == PublicRankingTermKinds.Exclusion).Select(t => t.DisplayValue).ToArray(),
            questions, NextCollectAt(options.Value, ranking.Status, hasCurrent, now));
    }

    // 整张榜单的词：全部品牌（含已移出的，它们的词仍占用唯一键），以及排除词。
    private static async Task<(List<PublicRankingBrandTerms> Brands, IReadOnlyList<PublicRankingTermValue> Exclusions)> ReadConflictInputAsync(
        MySqlConnection connection, MySqlTransaction transaction, Guid rankingId, Guid? skipBrand, CancellationToken ct)
    {
        var brands = await ReadBrandsAsync(connection, transaction, rankingId, ct);
        var terms = await ReadTermsAsync(connection, transaction, rankingId, ct);
        var list = brands.Where(b => b.Id != skipBrand).Select(b => new PublicRankingBrandTerms(b.Id, b.DisplayName,
            terms.Where(t => t.BrandId == b.Id).Select(t => new PublicRankingTermValue(t.DisplayValue, t.NormalizedKey)).ToArray())).ToList();
        var exclusions = terms.Where(t => t.Kind == PublicRankingTermKinds.Exclusion)
            .Select(t => new PublicRankingTermValue(t.DisplayValue, t.NormalizedKey)).ToArray();
        return (list, exclusions);
    }

    // brandId 为空时写排除词；否则第一项是显示名，其后是别名。created_at 逐项加 1 微秒，读出时保持录入顺序。
    private static async Task InsertTermsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid rankingId, Guid? brandId,
        IReadOnlyList<PublicRankingTermValue> terms, DateTimeOffset now, CancellationToken ct)
    {
        for (var i = 0; i < terms.Count; i++)
        {
            var kind = brandId is null ? PublicRankingTermKinds.Exclusion : i == 0 ? PublicRankingTermKinds.Name : PublicRankingTermKinds.Alias;
            await ExecAsync(connection, transaction, """
                INSERT INTO public_ranking_terms (id, ranking_id, brand_id, kind, display_value, normalized_key, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), UUID_TO_BIN(@brand), @kind, @display, @key, @at);
                """, ct, ("@id", Guid.NewGuid().ToString()), ("@ranking", rankingId.ToString()), ("@brand", brandId?.ToString()),
                ("@kind", kind), ("@display", terms[i].Display), ("@key", terms[i].Key), ("@at", now.UtcDateTime.AddTicks(i * 10L)));
        }
    }

    private async Task BumpRankingAsync(MySqlConnection connection, MySqlTransaction transaction, PublicRanking ranking, CancellationToken ct,
        (string Column, string Value)? set = null)
    {
        var assignment = set is { Column: "status" } ? "status = @value, " : "";
        await ExecAsync(connection, transaction, $"""
            UPDATE public_rankings SET {assignment}row_version = row_version + 1, updated_at = @now
            WHERE id = UUID_TO_BIN(@id) AND row_version = @version;
            """, ct, ("@value", set?.Value), ("@now", Now.UtcDateTime), ("@id", ranking.Id.ToString()), ("@version", ranking.RowVersion));
    }

    private static async Task<int> CountExamplesAsync(MySqlConnection connection, MySqlTransaction transaction, Guid rankingId, Guid? exclude,
        CancellationToken ct)
        => Convert.ToInt32(await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM public_ranking_questions
            WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'active' AND is_example = TRUE
              AND (@exclude IS NULL OR id <> UUID_TO_BIN(@exclude));
            """, ct, ("@ranking", rankingId.ToString()), ("@exclude", exclude?.ToString())));

    // 再启用一个问题之前调用（在榜单行锁内）：启用的问题已达上限时 409，不写库、不留审计。
    private static async Task EnsureActiveQuestionRoomAsync(MySqlConnection connection, MySqlTransaction transaction, Guid rankingId,
        CancellationToken ct)
    {
        var active = Convert.ToInt32(await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM public_ranking_questions WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'active';", ct,
            ("@ranking", rankingId.ToString())), System.Globalization.CultureInfo.InvariantCulture);
        if (active >= PublicRankingAdminLimits.MaxActiveQuestions)
            throw new CollectorStoreException(PublicRankingErrorCodes.QuestionLimit,
                $"每张榜单最多启用 {PublicRankingAdminLimits.MaxActiveQuestions} 个问题（单轮采集的提问上限），请先停用部分问题。", 409);
    }

    private static async Task<Guid> CreatePromptAsync(MySqlConnection connection, MySqlTransaction transaction, Guid siteId, string content,
        CancellationToken ct)
    {
        try
        {
            return await ManagementStore.CreatePublicRankingPromptAsync(connection, transaction, PublicRankingDefinition.TenantId, siteId,
                content, ct);
        }
        catch (CollectorStoreException exception) when (exception.Code == "PROMPT_DUPLICATE")
        {
            throw new CollectorStoreException(PublicRankingErrorCodes.QuestionDuplicate,
                "问题集中已有相同的问题（含已停用的问题），请修改或恢复原有问题。", 409);
        }
    }

    private Task AuditAsync(MySqlConnection connection, MySqlTransaction transaction, AdminActor actor, string action, Guid targetId,
        object? before, object? after, CancellationToken ct, string? reason = null)
        => audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, action, AdminAuditTargetTypes.PublicRanking,
            targetId.ToString("D"), null, reason, before, after), ct);

    private static PublicRankingBrandAuditSummary BrandSummary(Guid brandId, IReadOnlyList<PublicRankingTermValue> terms, string status)
        => new(brandId, terms[0].Display, terms.Skip(1).Select(t => t.Display).ToArray(), status);

    private static void EnsureVersion(int current, int expected, string what)
    {
        if (current != expected) throw VersionConflict(what);
    }

    private static void EnsureAliasCount(IReadOnlyList<string>? aliases)
    {
        if (aliases is { Count: > PublicRankingAdminLimits.MaxAliasesPerBrand })
            throw Invalid($"每个品牌最多 {PublicRankingAdminLimits.MaxAliasesPerBrand} 个别名。");
    }
}
