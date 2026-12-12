using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>建采集时冻结进一期（<c>public_ranking_editions.questions_json</c>）的一个问题。</summary>
/// <param name="PromptId">提交采集的提问。</param>
/// <param name="Content">当时的问题文本。</param>
/// <param name="Category">当时的分类名。</param>
/// <param name="IsExample">当时是否作为公开示例。</param>
internal sealed record PublicRankingQuestionSnapshot(Guid PromptId, string Content, string Category, bool IsExample);

/// <summary>公开榜单（迁移 076）的共用 SQL：未迁移判定、行读取、采集时刻与一期的计算。</summary>
internal static class PublicRankingSql
{
    internal const string EditionColumns = """
        BIN_TO_UUID(id), BIN_TO_UUID(ranking_id), week_start, status, collect_attempt, BIN_TO_UUID(run_id), planned_checks,
        failure_code, failure_message, collect_started_at, computed_at, calc_version, mention_version, result_json, quality_json,
        published_at, BIN_TO_UUID(published_by), withdrawn_at, BIN_TO_UUID(withdrawn_by), withdraw_reason, row_version, created_at, updated_at
        """;

    internal const string RankingColumns = """
        BIN_TO_UUID(id), slug, name, industry, summary, BIN_TO_UUID(site_id), platforms_json, status, row_version, created_at, updated_at
        """;

    /// <summary>不在「全部」范围之外的分类：问题文本改过、本期用到的旧提问已不属于任何问题时归入这一类。</summary>
    internal const string UnmappedCategory = "其他";

    /// <summary>非终态（采集超时后仍未完成）的检测在错误码分布里的代码。</summary>
    internal const string NotFinishedCode = "NOT_FINISHED";

    /// <summary>采集成功但回答正文为空的检测在错误码分布里的代码。</summary>
    internal const string EmptyAnswerCode = "EMPTY_ANSWER";

    internal static CollectorStoreException NotMigrated()
        => new(PublicRankingErrorCodes.SchemaNotMigrated, "公开榜单的数据表尚未创建（迁移 076 未执行）。", 503);

    internal static CollectorStoreException NotFound(string what) => new("RESOURCE_NOT_FOUND", $"{what}不存在。", 404);

    internal static CollectorStoreException VersionConflict(string what)
        => new(PublicRankingErrorCodes.VersionConflict, $"{what}已被其他管理员修改，请刷新后重试。", 409);

    internal static CollectorStoreException InvalidState(string message) => new(PublicRankingErrorCodes.InvalidState, message, 409);

    internal static CollectorStoreException Invalid(string message) => new(PublicRankingErrorCodes.InvalidInput, message, 400);

    /// <summary>执行一段数据库操作；任一表不存在（1146）时抛出 503 <see cref="PublicRankingErrorCodes.SchemaNotMigrated"/>。</summary>
    internal static async Task<T> GuardAsync<T>(Func<Task<T>> body)
    {
        try { return await body(); }
        catch (MySqlException exception) when (exception.Number == 1146) { throw NotMigrated(); }
    }

    internal static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static async Task<int> ExecAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<object?> ScalarAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        var value = await command.ExecuteScalarAsync(ct);
        return value is DBNull ? null : value;
    }

    internal static async Task<List<T>> QueryAsync<T>(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        Func<MySqlDataReader, T> map, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    internal static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    internal static DateTimeOffset? NullableUtc(MySqlDataReader reader, int i) => reader.IsDBNull(i) ? null : Utc(reader.GetDateTime(i));

    internal static string? NullableString(MySqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    internal static Guid? NullableGuid(MySqlDataReader reader, int i) => reader.IsDBNull(i) ? null : Guid.Parse(reader.GetString(i));

    internal static int Int(MySqlDataReader reader, int i) => Convert.ToInt32(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

    internal static DateTime Date(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

    internal static PublicRanking ReadRanking(MySqlDataReader reader)
    {
        var providers = JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [];
        return new PublicRanking(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), Guid.Parse(reader.GetString(5)), providers, reader.GetString(7), Int(reader, 8), Utc(reader.GetDateTime(9)),
            Utc(reader.GetDateTime(10)));
    }

    internal static PublicRankingEdition ReadEdition(MySqlDataReader reader)
    {
        var result = NullableString(reader, 13);
        var quality = NullableString(reader, 14);
        return new PublicRankingEdition(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
            DateOnly.FromDateTime(reader.GetDateTime(2)), reader.GetString(3), Int(reader, 4), NullableGuid(reader, 5),
            reader.IsDBNull(6) ? null : Int(reader, 6), NullableString(reader, 7), NullableString(reader, 8), NullableUtc(reader, 9),
            NullableUtc(reader, 10), NullableString(reader, 11), NullableString(reader, 12),
            result is null ? null : PublicRankingJson.ReadResult(result), quality is null ? null : PublicRankingJson.ReadQuality(quality),
            NullableUtc(reader, 15), NullableGuid(reader, 16), NullableUtc(reader, 17), NullableGuid(reader, 18), NullableString(reader, 19),
            Int(reader, 20), Utc(reader.GetDateTime(21)), Utc(reader.GetDateTime(22)));
    }

    internal static async Task<PublicRanking?> ReadRankingAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid rankingId,
        bool forUpdate, CancellationToken ct)
        => (await QueryAsync(connection, transaction,
            $"SELECT {RankingColumns} FROM public_rankings WHERE id = UUID_TO_BIN(@id){(forUpdate ? " FOR UPDATE" : "")};",
            ReadRanking, ct, ("@id", rankingId.ToString()))).FirstOrDefault();

    internal static async Task<PublicRankingEdition?> ReadEditionAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid editionId,
        bool forUpdate, CancellationToken ct)
        => (await QueryAsync(connection, transaction,
            $"SELECT {EditionColumns} FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id){(forUpdate ? " FOR UPDATE" : "")};",
            ReadEdition, ct, ("@id", editionId.ToString()))).FirstOrDefault();

    // ---- 采集时刻 ----

    /// <summary>当前时间所在统计周的周一，以及这一周的采集时刻（UTC）。</summary>
    internal static (DateOnly WeekStart, DateTimeOffset CollectAt) CurrentWeek(PublicRankingOptions options, DateTimeOffset now)
    {
        var zone = options.ResolveTimeZone();
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var weekStart = PublicRankingRules.WeekStartOf(DateOnly.FromDateTime(local.DateTime));
        return (weekStart, CollectAt(options, weekStart));
    }

    /// <summary>某一统计周的采集时刻（UTC）：周一加上配置的星期几与当地时刻。</summary>
    internal static DateTimeOffset CollectAt(PublicRankingOptions options, DateOnly weekStart)
    {
        var zone = options.ResolveTimeZone();
        var time = options.ParseCollectTime() ?? new TimeOnly(2, 0);
        var day = weekStart.AddDays(((int)options.CollectDayOfWeek + 6) % 7);
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        // 夏令时跳过的当地时刻顺延一小时（Asia/Shanghai 没有夏令时）。
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>下一次自动采集的时间：榜单未启用时为空；本周还没有这一期时是本周的采集时刻（可能已过，Worker 下一轮会建期），否则是下周的。</summary>
    internal static DateTimeOffset? NextCollectAt(PublicRankingOptions options, string rankingStatus, bool hasCurrentWeekEdition, DateTimeOffset now)
    {
        if (rankingStatus != PublicRankingStatuses.Active) return null;
        var (weekStart, collectAt) = CurrentWeek(options, now);
        return hasCurrentWeekEdition ? CollectAt(options, weekStart.AddDays(7)) : collectAt;
    }

    // ---- 计算 ----

    private sealed record CheckRow(Guid CheckId, string? Provider, Guid PromptId, string Status, string? ErrorCode, bool Eligible,
        string? Answer, DateTimeOffset CollectedAt);

    private static readonly JsonSerializerOptions QuestionJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 把建采集时冻结的问题写成 <c>questions_json</c>（JSON 数组，属性名小驼峰：promptId、content、category、isExample）。
    /// </summary>
    internal static string SerializeQuestions(IReadOnlyList<PublicRankingQuestionSnapshot> questions)
        => JsonSerializer.Serialize(questions, QuestionJsonOptions);

    /// <summary>读取一期冻结的问题快照；旧数据没有快照时返回空值。</summary>
    internal static async Task<IReadOnlyList<PublicRankingQuestionSnapshot>?> ReadQuestionSnapshotAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid editionId, CancellationToken ct)
    {
        var json = await ScalarAsync(connection, transaction,
            "SELECT questions_json FROM public_ranking_editions WHERE id = UUID_TO_BIN(@id);", ct, ("@id", editionId.ToString()));
        return json is string text ? JsonSerializer.Deserialize<PublicRankingQuestionSnapshot[]>(text, QuestionJsonOptions) : null;
    }

    /// <summary>
    /// 计算一期的结果快照与质量提示（design.md 4.2）：只读榜单租户、只读这一期的采集轮次；用当前参与排名的品牌、它们的词与排除词。
    /// 分类与示例按这一期冻结的问题快照（<c>questions_json</c>）取，采集后再改问题不影响这一期；旧数据没有快照时退回读当前问题集。
    /// 不写库。
    /// </summary>
    internal static async Task<(PublicRankingResult Result, PublicRankingQuality Quality)> BuildAsync(MySqlConnection connection,
        MySqlTransaction? transaction, PublicRankingEdition edition, PublicRankingOptions options, CancellationToken ct)
    {
        if (edition.RunId is not { } runId) throw InvalidState("这一期还没有采集轮次，不能计算。");
        var ranking = await ReadRankingAsync(connection, transaction, edition.RankingId, false, ct) ?? throw NotFound("榜单");
        var platforms = PublicRankingDefinition.Platforms.Where(p => ranking.Providers.Contains(p.Provider, StringComparer.Ordinal)).ToArray();
        var slugs = platforms.Select(p => p.Slug).ToArray();
        var brands = await ReadActiveBrandTermsAsync(connection, transaction, ranking.Id, ct);
        var exclusions = (await ReadTermsAsync(connection, transaction, ranking.Id, ct))
            .Where(t => t.Kind == PublicRankingTermKinds.Exclusion).Select(t => t.NormalizedKey).ToArray();
        var checks = await ReadChecksAsync(connection, transaction, runId, ct);
        var questions = await ReadQuestionSnapshotAsync(connection, transaction, edition.Id, ct)
            ?? await QueryAsync(connection, transaction, """
                SELECT BIN_TO_UUID(q.prompt_id), p.content, q.category, q.is_example
                FROM public_ranking_questions q JOIN prompts p ON p.id = q.prompt_id
                WHERE q.ranking_id = UUID_TO_BIN(@ranking)
                ORDER BY q.created_at, q.id;
                """, r => new PublicRankingQuestionSnapshot(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetBoolean(3)), ct,
                ("@ranking", ranking.Id.ToString()));

        var configuration = PublicRankingMentions.Configuration(brands, exclusions);
        var eligible = new List<(CheckRow Check, string Platform)>();
        foreach (var check in checks)
            if (check.Eligible && PublicRankingDefinition.TryGetByProvider(check.Provider) is { } platform
                && slugs.Contains(platform.Slug, StringComparer.Ordinal))
                eligible.Add((check, platform.Slug));
        var answers = eligible.Select(e => new PublicRankingAnswer(e.Platform, e.Check.PromptId,
            PublicRankingMentions.FirstOffsets(e.Check.Answer ?? "", configuration))).ToArray();
        var scopes = PublicRankingProjector.Compute(answers, brands, slugs, options.MinEligiblePerPlatform, options.MinEligibleTotal);

        // 本期实际用到的问题：按问题快照（或问题集）的顺序；不在快照里的提问（旧数据里问题文本改过的）归入「其他」。
        var usedPrompts = checks.Select(c => c.PromptId).ToHashSet();
        var byPrompt = questions.ToDictionary(q => q.PromptId);
        var used = questions.Where(q => usedPrompts.Contains(q.PromptId)).ToList();
        var unmapped = usedPrompts.Count(id => !byPrompt.ContainsKey(id));
        var categories = used.GroupBy(q => q.Category, StringComparer.Ordinal)
            .Select(g => new PublicRankingCategoryCount(g.Key, g.Count())).ToList();
        if (unmapped > 0)
        {
            var other = categories.FindIndex(c => c.Name == UnmappedCategory);
            if (other >= 0) categories[other] = categories[other] with { QuestionCount = categories[other].QuestionCount + unmapped };
            else categories.Add(new PublicRankingCategoryCount(UnmappedCategory, unmapped));
        }
        var examples = used.Where(q => q.IsExample).Select(q => q.Content).Take(PublicRankingRules.MaxExamples).ToArray();
        var collected = eligible.Select(e => e.Check.CollectedAt).ToArray();
        var result = new PublicRankingResult(PublicRankingDefinition.CalcVersion, MentionMatcher.Version, edition.WeekStart,
            collected.Length == 0 ? null : collected.Min(), collected.Length == 0 ? null : collected.Max(), usedPrompts.Count, categories,
            examples, brands, exclusions, scopes);

        var present = checks.Select(c => PublicRankingDefinition.TryGetByProvider(c.Provider)?.Slug).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var errors = checks.Where(c => !c.Eligible)
            .Select(c => c.Status switch
            {
                "succeeded" => EmptyAnswerCode,
                "failed" or "cancelled" => c.ErrorCode,
                _ => NotFinishedCode,
            })
            .GroupBy(code => code ?? "", StringComparer.Ordinal)
            .Select(g => new PublicRankingErrorCount(g.Key.Length == 0 ? null : g.Key, g.Count()))
            .OrderByDescending(e => e.Count).ThenBy(e => e.Code, StringComparer.Ordinal).ToArray();
        var shifts = await RankShiftsAsync(connection, transaction, ranking.Id, edition.WeekStart, scopes[0], ct);
        var quality = new PublicRankingQuality(slugs.Where(s => !present.Contains(s)).ToArray(), scopes[0].Insufficient,
            scopes.Skip(1).Where(s => s.Insufficient).Select(s => s.Platform!).ToArray(), edition.PlannedChecks ?? checks.Count,
            checks.Count - eligible.Count, errors, shifts);
        return (result, quality);
    }

    /// <summary>条件写入计算结果并把状态改为 <c>ready</c>；已发布的期不会被这条更新命中。返回是否写入。</summary>
    internal static async Task<bool> WriteResultAsync(MySqlConnection connection, MySqlTransaction? transaction, PublicRankingEdition edition,
        PublicRankingResult result, PublicRankingQuality quality, DateTimeOffset now, CancellationToken ct)
        => await ExecAsync(connection, transaction, """
            UPDATE public_ranking_editions
            SET status = 'ready', result_json = CAST(@result AS JSON), quality_json = CAST(@quality AS JSON), computed_at = @now,
                calc_version = @calc, mention_version = @mention, row_version = row_version + 1, updated_at = @now
            WHERE id = UUID_TO_BIN(@id) AND status IN ('collecting', 'ready', 'withdrawn') AND row_version = @version;
            """, ct, ("@result", PublicRankingJson.Serialize(result)), ("@quality", PublicRankingJson.Serialize(quality)),
            ("@now", now.UtcDateTime), ("@calc", result.CalcVersion), ("@mention", result.MentionVersion), ("@id", edition.Id.ToString()),
            ("@version", edition.RowVersion)) == 1;

    /// <summary>这一期轮次里还没到终态的检测数。</summary>
    internal static async Task<int> PendingChecksAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid runId, CancellationToken ct)
        => Convert.ToInt32(await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM visibility_checks
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND run_id = UUID_TO_BIN(@run) AND status NOT IN ('succeeded', 'failed', 'cancelled');
            """, ct, ("@tenant", PublicRankingDefinition.TenantId.ToString()), ("@run", runId.ToString())));

    private static async Task<List<CheckRow>> ReadChecksAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid runId,
        CancellationToken ct)
        // 合格回答与现有口径一致（ReputationStore / AnalysisStore）：采集成功且回答正文非空。只读榜单租户、只读这一个轮次。
        => await QueryAsync(connection, transaction, """
            SELECT BIN_TO_UUID(c.id), c.provider, BIN_TO_UUID(c.prompt_id), c.status, c.error_code, eligible,
                   CASE WHEN eligible THEN c.answer END, COALESCE(c.captured_at, c.updated_at)
            FROM (
                SELECT c.*, (c.status = 'succeeded' AND COALESCE(c.answer_present, c.answer IS NOT NULL AND TRIM(c.answer) <> '')) AS eligible
                FROM visibility_checks c
                WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.run_id = UUID_TO_BIN(@run)
            ) c
            ORDER BY c.created_at, c.id;
            """, r => new CheckRow(Guid.Parse(r.GetString(0)), NullableString(r, 1), Guid.Parse(r.GetString(2)), r.GetString(3),
                NullableString(r, 4), !r.IsDBNull(5) && Convert.ToInt64(r.GetValue(5), System.Globalization.CultureInfo.InvariantCulture) != 0,
                NullableString(r, 6), Utc(r.GetDateTime(7))), ct,
            ("@tenant", PublicRankingDefinition.TenantId.ToString()), ("@run", runId.ToString()));

    /// <summary>一期的合格回答（命中片段用）：检测标识、Provider、问题快照、回答正文。</summary>
    internal static async Task<List<(Guid CheckId, string? Provider, Guid PromptId, string Question, string Answer)>> ReadEligibleAnswersAsync(
        MySqlConnection connection, Guid runId, CancellationToken ct)
        => await QueryAsync(connection, null, """
            SELECT BIN_TO_UUID(c.id), c.provider, BIN_TO_UUID(c.prompt_id), c.prompt_snapshot, c.answer
            FROM visibility_checks c
            WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.run_id = UUID_TO_BIN(@run) AND c.status = 'succeeded'
              AND COALESCE(c.answer_present, c.answer IS NOT NULL AND TRIM(c.answer) <> '')
            ORDER BY c.created_at, c.id;
            """, r => (Guid.Parse(r.GetString(0)), NullableString(r, 1), Guid.Parse(r.GetString(2)), r.GetString(3),
                NullableString(r, 4) ?? ""), ct,
            ("@tenant", PublicRankingDefinition.TenantId.ToString()), ("@run", runId.ToString()));

    private static async Task<IReadOnlyList<PublicRankingRankShift>> RankShiftsAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid rankingId, DateOnly weekStart, PublicRankingScope all, CancellationToken ct)
    {
        var previous = await ScalarAsync(connection, transaction, """
            SELECT result_json FROM public_ranking_editions
            WHERE ranking_id = UUID_TO_BIN(@ranking) AND status = 'published' AND week_start < @week
            ORDER BY week_start DESC LIMIT 1;
            """, ct, ("@ranking", rankingId.ToString()), ("@week", Date(weekStart)));
        if (previous is not string json) return [];
        var before = PublicRankingJson.ReadResult(json).Scopes.FirstOrDefault(s => s.Platform is null);
        if (before is null) return [];
        var ranks = before.Rows.ToDictionary(r => r.BrandId, r => r.Rank);
        return all.Rows.Where(r => ranks.TryGetValue(r.BrandId, out var old) && Math.Abs(old - r.Rank) > 3)
            .Select(r => new PublicRankingRankShift(r.BrandId, ranks[r.BrandId], r.Rank)).ToArray();
    }

    // ---- 品牌与词 ----

    internal sealed record BrandRow(Guid Id, string DisplayName, string Status, int RowVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    internal static Task<List<BrandRow>> ReadBrandsAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid rankingId,
        CancellationToken ct)
        => QueryAsync(connection, transaction, """
            SELECT BIN_TO_UUID(id), display_name, status, row_version, created_at, updated_at
            FROM public_ranking_brands WHERE ranking_id = UUID_TO_BIN(@ranking) ORDER BY created_at, id;
            """, r => new BrandRow(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), Int(r, 3), Utc(r.GetDateTime(4)),
                Utc(r.GetDateTime(5))), ct, ("@ranking", rankingId.ToString()));

    /// <summary>榜单的全部词，按录入顺序（显示名在前）。</summary>
    internal static Task<List<PublicRankingTerm>> ReadTermsAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid rankingId,
        CancellationToken ct)
        => QueryAsync(connection, transaction, """
            SELECT BIN_TO_UUID(id), BIN_TO_UUID(ranking_id), BIN_TO_UUID(brand_id), kind, display_value, normalized_key
            FROM public_ranking_terms WHERE ranking_id = UUID_TO_BIN(@ranking)
            ORDER BY (kind = 'name') DESC, created_at, id;
            """, r => new PublicRankingTerm(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), NullableGuid(r, 2), r.GetString(3),
                r.GetString(4), r.GetString(5)), ct, ("@ranking", rankingId.ToString()));

    /// <summary>参与排名的品牌（状态 active，按创建顺序）及其规范化后的词（显示名在前）。</summary>
    internal static async Task<IReadOnlyList<PublicRankingResultBrand>> ReadActiveBrandTermsAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid rankingId, CancellationToken ct)
    {
        var brands = await ReadBrandsAsync(connection, transaction, rankingId, ct);
        var terms = await ReadTermsAsync(connection, transaction, rankingId, ct);
        return brands.Where(b => b.Status == PublicRankingBrandStatuses.Active)
            .Select(b => new PublicRankingResultBrand(b.Id, b.DisplayName,
                terms.Where(t => t.BrandId == b.Id).Select(t => t.NormalizedKey).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }
}
