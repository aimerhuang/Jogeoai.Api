using System.Data;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 公开榜单的建期、采集与计算（design.md 4.1、4.2 与第 11 节第 1–3 条）。
/// <list type="bullet">
/// <item>建期：锁榜单行后插入一期，唯一键（ranking_id, week_start）保证多个 Worker 实例只有一个成功。</item>
/// <item>建采集：按时隙的顺序裁剪目标（模型显示开关与渠道开关 → Provider 是否已配置），再以幂等键
/// <c>public-ranking:{rankingId}:{weekStart}:{attempt}</c> 调用 <see cref="ICloroVisibilityStore.CreateRunAsync"/>；
/// 同一个键的请求不同（409 RUN_IDEMPOTENCY_CONFLICT）时按（榜单租户，幂等键）取回已有轮次。建不了时这一期记为 failed。
/// 从读这一期到写回 run_id 全程持有这一期的行锁，与放弃、重新采集串行。问题快照超过 1MB 时在建轮次之前记为 failed。</item>
/// <item>逐期隔离：建期、建采集、计算里一期抛出的异常（取消与未迁移除外）只记一条错误日志，不影响其他期，下一轮重试。</item>
/// <item>计算：只读榜单租户、只读这一期的轮次；条件更新，已发布的期不会被改写。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="runs">采集轮次存储。</param>
/// <param name="options">公开榜单配置。</param>
/// <param name="providerSettings">API 回答 Provider 设置；未配置的 Provider 的目标在建采集前去掉。不提供时视为全部已配置。</param>
/// <param name="clock">时钟；不提供时用系统时间。</param>
/// <param name="logger">日志。</param>
public sealed class PublicRankingCollector(MySqlDatabase database, ICloroVisibilityStore runs, IOptions<PublicRankingOptions> options,
    IAnswerProviderSettingsStore? providerSettings = null, TimeProvider? clock = null, ILogger<PublicRankingCollector>? logger = null)
    : IPublicRankingCollector
{
    /// <summary>采集轮次的发起人标识（<c>visibility_runs.requested_by</c>）。</summary>
    public const string RequestedBy = "public-ranking";

    private const string Subject = "本期榜单";

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    /// <summary>一期采集轮次的幂等键。</summary>
    /// <param name="rankingId">榜单标识。</param>
    /// <param name="weekStart">统计周的周一。</param>
    /// <param name="attempt">采集次数。</param>
    public static string IdempotencyKey(Guid rankingId, DateOnly weekStart, int attempt)
        => $"public-ranking:{rankingId:D}:{PublicRankingRules.FormatWeek(weekStart)}:{attempt}";

    /// <inheritdoc />
    public Task<int> StartDueAsync(CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        var now = Now;
        var (weekStart, collectAt) = CurrentWeek(options.Value, now);
        if (now >= collectAt)
        {
            List<Guid> active;
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync(cancellationToken);
                active = await QueryAsync(connection, null, "SELECT BIN_TO_UUID(id) FROM public_rankings WHERE status = 'active';",
                    r => Guid.Parse(r.GetString(0)), cancellationToken);
            }
            foreach (var rankingId in active)
            {
                try { await CreateEditionAsync(rankingId, weekStart, cancellationToken); }
                catch (Exception exception) when (!IsFatal(exception, cancellationToken))
                {
                    LogIsolated(exception, "creating the edition", rankingId, null);
                }
            }
        }
        // 刚建的、重新采集的、上次在建采集前中断的：凡是采集中而没有轮次的期都在这里发起（同一个幂等键，重试不会建出第二轮）。
        List<Guid> pending;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            pending = await QueryAsync(connection, null, """
                SELECT BIN_TO_UUID(id) FROM public_ranking_editions WHERE status = 'collecting' AND run_id IS NULL ORDER BY week_start, id;
                """, r => Guid.Parse(r.GetString(0)), cancellationToken);
        }
        // 逐期隔离：一期出错（不是取消、不是未迁移）只记一条错误日志，这一期保持「采集中、无轮次」，下一轮重试，不挡后面的期。
        var started = 0;
        foreach (var editionId in pending)
        {
            try
            {
                if (await StartCoreAsync(editionId, cancellationToken)) started++;
            }
            catch (Exception exception) when (!IsFatal(exception, cancellationToken))
            {
                LogIsolated(exception, "starting the collection", null, editionId);
            }
        }
        return started;
    });

    /// <inheritdoc />
    public Task<PublicRankingEdition?> StartCollectionAsync(Guid editionId, CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        await StartCoreAsync(editionId, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadEditionAsync(connection, null, editionId, false, cancellationToken);
    });

    /// <inheritdoc />
    public Task<int> ComputeDueAsync(CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        List<(Guid Id, Guid RunId, DateTimeOffset? StartedAt)> collecting;
        var due = new List<Guid>();
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            collecting = await QueryAsync(connection, null, """
                SELECT BIN_TO_UUID(id), BIN_TO_UUID(run_id), collect_started_at FROM public_ranking_editions
                WHERE status = 'collecting' AND run_id IS NOT NULL ORDER BY week_start, id;
                """, r => (Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), NullableUtc(r, 2)), cancellationToken);
            var deadline = TimeSpan.FromHours(options.Value.MaxCollectHours);
            foreach (var (id, runId, startedAt) in collecting)
            {
                try
                {
                    if (startedAt is { } at && Now - at >= deadline || await PendingChecksAsync(connection, null, runId, cancellationToken) == 0)
                        due.Add(id);
                }
                catch (Exception exception) when (!IsFatal(exception, cancellationToken))
                {
                    LogIsolated(exception, "checking the collection", null, id);
                }
            }
        }
        // 逐期隔离：一期算不出来只记一条错误日志，保持采集中，下一轮再试，不挡后面的期。
        var computed = 0;
        foreach (var id in due)
        {
            try
            {
                if (await ComputeCoreAsync(id, cancellationToken)) computed++;
            }
            catch (Exception exception) when (!IsFatal(exception, cancellationToken))
            {
                LogIsolated(exception, "computing the edition", null, id);
            }
        }
        return computed;
    });

    /// <inheritdoc />
    public Task<bool> ComputeAsync(Guid editionId, CancellationToken cancellationToken = default)
        => GuardAsync(() => ComputeCoreAsync(editionId, cancellationToken));

    /// <inheritdoc />
    public Task<PublicRankingMentionPage> GetMentionsAsync(Guid editionId, Guid brandId, int offset, int limit,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || limit is < 1 or > PublicRankingAdminLimits.MaxMentionPageSize)
            throw Invalid($"offset 不能为负，limit 必须为 1–{PublicRankingAdminLimits.MaxMentionPageSize}。");
        return GuardAsync(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var edition = await ReadEditionAsync(connection, null, editionId, false, cancellationToken) ?? throw NotFound("这一期");
            if (edition.Result is not { } result || edition.RunId is not { } runId) throw NotFound("这一期的计算结果");
            var brand = result.Brands.FirstOrDefault(b => b.Id == brandId) ?? throw NotFound("这一期结果里的品牌");
            // 用结果快照里冻结的品牌与词现算，保证与这一期的数字一致（不受之后的名单改动影响）。
            var configuration = PublicRankingMentions.Configuration(result.Brands, result.Exclusions);
            var platformOrder = PublicRankingDefinition.Platforms.Select((p, i) => (p.Provider, i)).ToDictionary(x => x.Provider, x => x.i);
            var snippets = new List<PublicRankingMentionSnippet>();
            var answers = (await ReadEligibleAnswersAsync(connection, runId, cancellationToken))
                .Where(a => PublicRankingDefinition.TryGetByProvider(a.Provider) is not null)
                .OrderBy(a => platformOrder[a.Provider!]).ThenBy(a => a.Question, StringComparer.Ordinal).ThenBy(a => a.CheckId);
            foreach (var answer in answers)
            {
                var platform = PublicRankingDefinition.TryGetByProvider(answer.Provider)!.Slug;
                foreach (var match in PublicRankingMentions.BrandMatches(answer.Answer, configuration))
                    if (match.SubjectId == brand.Id)
                        snippets.Add(new PublicRankingMentionSnippet(answer.CheckId, platform, answer.Question, match.MatchedText, match.Snippet,
                            match.OffsetStart));
            }
            return new PublicRankingMentionPage(snippets.Skip(offset).Take(limit).ToArray(), snippets.Count, offset, limit);
        });
    }

    // ---- 逐期隔离 ----

    // 不能逐期吞掉的异常：调用方取消；表不存在（未迁移，GuardAsync 把 1146 翻译成 503，Worker 据此停用本任务）。
    private static bool IsFatal(Exception exception, CancellationToken ct)
        => exception is OperationCanceledException && ct.IsCancellationRequested
            || exception is CollectorStoreException { Code: PublicRankingErrorCodes.SchemaNotMigrated }
            || exception is MySqlException { Number: 1146 };

    // 只记标识、异常类型与业务错误码，不记异常文案（可能带 SQL 片段或回答内容）。
    private void LogIsolated(Exception exception, string step, Guid? rankingId, Guid? editionId)
        => logger?.LogError("Public ranking failed while {Step} (ranking {RankingId}, edition {EditionId}) with {ExceptionType} {Code}; "
            + "other editions continue and this one is retried next pass.", step, rankingId, editionId, exception.GetType().Name,
            (exception as CollectorStoreException)?.Code);

    // ---- 建期 ----

    private async Task CreateEditionAsync(Guid rankingId, DateOnly weekStart, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var ranking = await ReadRankingAsync(connection, transaction, rankingId, forUpdate: true, ct);
        if (ranking?.Status != PublicRankingStatuses.Active) return;
        // 已有本周这一期，或还有采集中的期（上一期还没算完、或正在重新采集）时不建。
        var blocking = Convert.ToInt32(await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM public_ranking_editions
            WHERE ranking_id = UUID_TO_BIN(@ranking) AND (week_start = @week OR status = 'collecting');
            """, ct, ("@ranking", rankingId.ToString()), ("@week", Date(weekStart))));
        if (blocking > 0) return;
        var now = Now;
        try
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO public_ranking_editions (id, ranking_id, week_start, status, collect_attempt, row_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@ranking), @week, 'collecting', 1, 1, @now, @now);
                """, ct, ("@id", Guid.NewGuid().ToString()), ("@ranking", rankingId.ToString()), ("@week", Date(weekStart)),
                ("@now", now.UtcDateTime));
            await transaction.CommitAsync(ct);
        }
        // 另一个实例刚建了同一周（唯一键兜底）：不是错误。
        catch (MySqlException exception) when (exception.Number == 1062) { }
    }

    // ---- 建采集 ----

    private async Task<bool> StartCoreAsync(Guid editionId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        // 锁住这一期直到写回 run_id（或记为 failed）再提交：放弃（PublicRankingAdminStore.DiscardAsync）、重新采集同样先锁这一行，
        // 所以放弃要么排在前面（这里读到 discarded，不建轮次），要么排在后面（读到已有轮次，409）；多个 Worker 实例也不会同时建采集。
        // CreateRunAsync 用自己的连接和事务，不碰 public_ranking_editions，不会与这把锁互等。
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var edition = await ReadEditionAsync(connection, transaction, editionId, forUpdate: true, ct);
        if (edition is not { Status: PublicRankingEditionStatuses.Collecting, RunId: null }) return false;
        var ranking = await ReadRankingAsync(connection, transaction, edition.RankingId, false, ct);
        if (ranking is null) return false;
        // 启用的问题连同文本、分类与示例标记一起读出：建采集成功后整体冻结进这一期（questions_json），计算时按它取分类与示例。
        var questions = await QueryAsync(connection, transaction, """
            SELECT BIN_TO_UUID(q.prompt_id), p.content, q.category, q.is_example
            FROM public_ranking_questions q JOIN prompts p ON p.id = q.prompt_id
            WHERE q.ranking_id = UUID_TO_BIN(@ranking) AND q.status = 'active' ORDER BY q.created_at, q.id;
            """, r => new PublicRankingQuestionSnapshot(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetBoolean(3)), ct,
            ("@ranking", ranking.Id.ToString()));
        var promptIds = questions.Select(q => q.PromptId).ToArray();
        if (promptIds.Length == 0)
            return await FailAsync(connection, transaction, edition, PublicRankingErrorCodes.NotReady,
                "榜单没有启用的问题，本期未提交采集，也未预留积分。", ct);
        var platforms = PublicRankingDefinition.Platforms.Where(p => ranking.Providers.Contains(p.Provider, StringComparer.Ordinal)).ToArray();
        if (platforms.Length == 0)
            return await FailAsync(connection, transaction, edition, "TARGET_UNAVAILABLE", "榜单没有可采集的平台，本期未提交采集，也未预留积分。", ct);
        var requested = new CollectionScheduleSelection(promptIds, platforms.Select(p => new CloroVisibilityTarget(p.Provider, p.Engine)).ToArray());

        // 与时隙同样的顺序（design.md 第 11 节第 2 条）：先按模型显示开关与渠道开关剔除，再去掉未配置的 Provider。
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(connection, transaction, ct);
        var visibility = CollectionChannelRules.Trim(requested, exclusion, Subject);
        if (visibility.SkipCode is { } skipCode)
            return await FailAsync(connection, transaction, edition, skipCode, visibility.SkipMessage ?? "本期没有可采集的平台。", ct);
        var preflight = await CollectionScheduleStore.PreflightAsync(visibility.Selection, null, providerSettings, ct, Subject);
        if (preflight.Skip is { } unavailable) return await FailAsync(connection, transaction, edition, unavailable.Code, unavailable.Message, ct);
        var selection = preflight.Selection;

        // 冻结本次使用的问题（只含提交采集的提问）。取回已有轮次时它可能用的是当时的问题集：不在快照里的提问计算时归入「其他」。
        // 在建采集之前按数据库自己的口径（JSON_STORAGE_SIZE，与约束 ck_public_ranking_editions_questions_size 相同）检查大小：
        // 超过上限时这一期记为 failed，不建轮次、不预留积分（否则轮次建出来之后写回会被约束拒绝）。
        var used = selection.PromptIds.ToHashSet();
        var snapshot = SerializeQuestions(questions.Where(q => used.Contains(q.PromptId)).ToArray());
        var snapshotBytes = Convert.ToInt64(await ScalarAsync(connection, transaction, "SELECT JSON_STORAGE_SIZE(CAST(@questions AS JSON));", ct,
            ("@questions", snapshot)), System.Globalization.CultureInfo.InvariantCulture);
        if (snapshotBytes > PublicRankingAdminLimits.MaxQuestionSnapshotBytes)
            return await FailAsync(connection, transaction, edition, PublicRankingErrorCodes.QuestionLimit,
                $"问题集过大：本期问题快照 {snapshotBytes} 字节，超过 {PublicRankingAdminLimits.MaxQuestionSnapshotBytes} 字节（1MB）上限，"
                + "本期未提交采集，也未预留积分。请停用部分问题或缩短问题文本后重新采集。", ct);

        var command = new CreateCloroVisibilityRunCommand(PublicRankingDefinition.TenantId, ranking.SiteId, selection.PromptIds,
            selection.Targets, IdempotencyKey(ranking.Id, edition.WeekStart, edition.CollectAttempt), RequestedBy, SampleCount: 1,
            RequireEnabledTargets: false, ChargeMonitoringCredits: true);
        Guid runId;
        int planned;
        try
        {
            var run = await runs.CreateRunAsync(command, ct);
            (runId, planned) = (run.RunId, run.TotalChecks);
        }
        catch (CollectorStoreException exception) when (exception.Code == "RUN_IDEMPOTENCY_CONFLICT")
        {
            // 同一个键第一次建出的轮次用的是当时的问题集或平台：取回它并写回这一期（design.md 第 11 节第 1 条）。
            var existing = (await QueryAsync(connection, transaction, """
                SELECT BIN_TO_UUID(id), total_checks FROM visibility_runs WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;
                """, r => (Id: Guid.Parse(r.GetString(0)), Total: Int(r, 1)), ct,
                ("@tenant", PublicRankingDefinition.TenantId.ToString()), ("@key", command.IdempotencyKey))).FirstOrDefault();
            if (existing.Id == Guid.Empty) throw;
            (runId, planned) = (existing.Id, existing.Total);
        }
        catch (CollectorStoreException exception)
        {
            return await FailAsync(connection, transaction, edition, exception.Code, exception.Message, ct);
        }

        // 被剔除的平台先记进质量提示；计算时按实际回答重新生成。
        var kept = selection.Targets.Select(t => t.Provider).ToHashSet(StringComparer.Ordinal);
        var missing = platforms.Where(p => !kept.Contains(p.Provider)).Select(p => p.Slug).ToArray();
        string? quality = missing.Length == 0 ? null
            : PublicRankingJson.Serialize(new PublicRankingQuality(missing, false, [], planned, 0, [], []));
        var now = Now;
        // 条件只是兜底（这一行已在锁内确认过）：不命中时什么都不改，绝不会把这一期改成别的状态。
        var updated = await ExecAsync(connection, transaction, """
            UPDATE public_ranking_editions
            SET run_id = UUID_TO_BIN(@run), planned_checks = @planned, collect_started_at = @now, quality_json = CAST(@quality AS JSON),
                questions_json = CAST(@questions AS JSON),
                failure_code = NULL, failure_message = NULL, row_version = row_version + 1, updated_at = @now
            WHERE id = UUID_TO_BIN(@id) AND status = 'collecting' AND run_id IS NULL AND collect_attempt = @attempt;
            """, ct, ("@run", runId.ToString()), ("@planned", planned), ("@now", now.UtcDateTime), ("@quality", quality),
            ("@questions", snapshot), ("@id", edition.Id.ToString()), ("@attempt", edition.CollectAttempt));
        await transaction.CommitAsync(ct);
        if (updated == 1 && missing.Length > 0 && logger is not null)
            logger.LogInformation("Public ranking edition {EditionId} started without platforms {Platforms}.", edition.Id, string.Join(",", missing));
        return updated == 1;
    }

    private async Task<bool> FailAsync(MySqlConnection connection, MySqlTransaction transaction, PublicRankingEdition edition, string code,
        string message, CancellationToken ct)
    {
        var updated = await ExecAsync(connection, transaction, """
            UPDATE public_ranking_editions
            SET status = 'failed', failure_code = @code, failure_message = @message, row_version = row_version + 1, updated_at = @now
            WHERE id = UUID_TO_BIN(@id) AND status = 'collecting' AND run_id IS NULL AND collect_attempt = @attempt;
            """, ct, ("@code", code.Length > 64 ? code[..64] : code), ("@message", message.Length > 500 ? message[..500] : message),
            ("@now", Now.UtcDateTime), ("@id", edition.Id.ToString()), ("@attempt", edition.CollectAttempt));
        await transaction.CommitAsync(ct);
        if (updated == 1 && logger is not null)
            logger.LogWarning("Public ranking edition {EditionId} could not start collecting: {Code}.", edition.Id, code);
        return false;
    }

    // ---- 计算 ----

    private async Task<bool> ComputeCoreAsync(Guid editionId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var edition = await ReadEditionAsync(connection, null, editionId, false, ct);
        if (edition is null || edition.RunId is null
            || edition.Status is not (PublicRankingEditionStatuses.Collecting or PublicRankingEditionStatuses.Ready or PublicRankingEditionStatuses.Withdrawn))
            return false;
        var (result, quality) = await BuildAsync(connection, null, edition, options.Value, ct);
        // 条件更新：状态与版本都没变才写入；已发布的期不会被命中。
        return await WriteResultAsync(connection, null, edition, result, quality, Now, ct);
    }
}
