using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 文章创作六阶段管线（pipeline = studio_v1）。阶段 1–5 失败或无数据只记录 skipped / failed 及原因，不阻断生成；阶段 3 与阶段 6 按文章模型列表经
/// <see cref="ArticleModelFallback"/> 依次回退；阶段 4 联网搜索使用 deepseek-article 研究配置。阶段 6 失败抛出异常，由 Worker 按现有规则重试或释放积分。
/// 重试时跳过已完成的阶段并复用其持久化产物。引用源正文与联网搜索结果全部作为不可信内容进入生成。
/// <para>三种文章类型走单独的短流程：文章结构由该类型的 skill 决定，不做结构提取；参考文章只保留读得到正文的，读不到的立即跳过并从来源里去掉；
/// 不为竞品补读网页，也不核对参考文章的细节。整个任务（含重试）不超过 <see cref="TypedBudget"/>。</para>
/// </summary>
public sealed class ArticleStudioPipeline(
    IArticleStudioStore store,
    IAnalyticsQueryStore analytics,
    IArticleSourceReader reader,
    IArticleStructureExtractor structure,
    IArticleWebResearchService webResearch,
    IArticleGenerationProvider provider,
    TimeProvider? clock = null,
    ILogger<ArticleStudioPipeline>? logger = null)
{
    private const int FetchConcurrency = 4;
    private const int MaxPagesPerSite = 2;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);
    /// <summary>阶段 3 结构提取的总时长（含模型间回退）。</summary>
    internal static readonly TimeSpan StructureBudget = TimeSpan.FromSeconds(120);

    /// <summary>三种文章类型从第一个阶段开始到写完的总时长，含重试：找资料约 40 秒，写作最多 6 分钟（由模型自己的超时决定），其余留给备用模型。</summary>
    internal TimeSpan TypedBudget { get; init; } = TimeSpan.FromSeconds(480);
    /// <summary>剩余时间少于这个值就不再开始写作：写不完，只会让用户多等。</summary>
    internal TimeSpan MinimumComposeTime { get; init; } = TimeSpan.FromSeconds(45);
    // What the next model needs when the first one hangs.
    private static readonly TimeSpan BackupReserve = TimeSpan.FromSeconds(75);
    /// <summary>三种文章类型读一个网页最多等多久，超时就跳过。</summary>
    internal TimeSpan PageTimeout { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>三种文章类型读一批网页的总时长，到时只用已经读到的。</summary>
    internal TimeSpan PagesBudget { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>三种文章类型等待联网搜索结果的最长时间。</summary>
    internal TimeSpan SearchBudget { get; init; } = TimeSpan.FromSeconds(45);

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;
    private readonly ArticleModelFallback fallback = new((ILogger?)logger);

    private sealed record StageOutcome(ArticleStudioStageStatus Status, ArticleStudioStageDetail? Detail = null, string? Output = null)
    {
        public static StageOutcome Skip(string reason, int? items = null)
            => new(ArticleStudioStageStatus.Skipped, new ArticleStudioStageDetail(ItemCount: items, Reason: reason, ReasonLabel: ArticleStudioRules.ReasonLabel(reason)));
        public static StageOutcome Fail(string reason, string errorCode)
            => new(ArticleStudioStageStatus.Failed, new ArticleStudioStageDetail(Reason: reason, ReasonLabel: ArticleStudioRules.ReasonLabel(reason), ErrorCode: errorCode));
    }

    // What both flows read before the first stage.
    private sealed record Run(ArticleGenerationWorkItem Task, IReadOnlyList<ArticleModelConfiguration> Models, ResearchProviderConfiguration? WebSearch,
        IReadOnlyList<KnowledgeEvidenceView> Evidence, Guid? PromptId, ArticleOptimizationGoal Goal, IReadOnlyList<ArticleStudioFrozenCompetitor> Competitors,
        string Question, IReadOnlyDictionary<ArticleStudioStageKey, ArticleStudioStageRecord> Existing);

    /// <summary>执行（或续跑）六个阶段并返回阶段 6 的生成结果。</summary>
    /// <param name="task">已认领的 studio 任务。</param>
    /// <param name="models">可用的文章模型（按优先级排序），用于阶段 3 与阶段 6。</param>
    /// <param name="webSearch">deepseek-article 研究配置，仅供阶段 4 联网搜索；为空时阶段 4 跳过（provider_not_configured）。</param>
    /// <param name="evidence">提交时冻结的知识依据。</param>
    /// <param name="cancellationToken">执行令牌（含租约丢失与 15 分钟期限）。</param>
    public async Task<ArticleGenerationResult> RunAsync(ArticleGenerationWorkItem task, IReadOnlyList<ArticleModelConfiguration> models,
        ResearchProviderConfiguration? webSearch, IReadOnlyList<KnowledgeEvidenceView> evidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        var snapshot = await store.GetStudioSnapshotAsync(task.TenantId, task.BatchId, cancellationToken);
        var existing = (await store.ListStagesAsync(task.TenantId, task.TaskId, cancellationToken))
            .GroupBy(stage => stage.Key).ToDictionary(group => group.Key, group => group.Last());
        var run = new Run(task, models, webSearch, evidence, task.PromptId ?? snapshot?.PromptId,
            task.OptimizationGoal ?? snapshot?.Goal ?? ArticleOptimizationGoal.Mention,
            task.IncludeCompetitors && snapshot is not null ? snapshot.Competitors : [], QuestionText(task.PromptSnapshot), existing);
        return ArticleWritingRules.IsStudioStrategy(task.Strategy)
            ? await RunTypedAsync(run, cancellationToken) : await RunLegacyAsync(run, cancellationToken);
    }

    /// <summary>三种文章类型：读得到的参考文章加上该类型的 skill，直接写作。</summary>
    private async Task<ArticleGenerationResult> RunTypedAsync(Run run, CancellationToken cancellationToken)
    {
        var (task, existing) = (run.Task, run.Existing);
        // A retry continues on the clock of the first attempt, so the limit holds for the task and not for each attempt.
        var started = existing.Values.Min(stage => stage.StartedAt) ?? time.GetUtcNow();
        if (Left() < MinimumComposeTime) throw TimeLimit();

        // 1. citations
        var (citations, chainRerun) = await CitationsAsync(run, cancellationToken);
        // Also the addresses that turn out to be unreadable: a search result must not bring them back.
        var cited = citations.Select(source => source.Url).ToArray();

        // 2. fetch — a page that cannot be opened is dropped here and appears nowhere after this stage.
        if (chainRerun || !Reusable(existing, ArticleStudioStageKey.Fetch))
        {
            var input = citations;
            citations = [];
            await ExecuteAsync(task, ArticleStudioStageKey.Fetch, async token =>
            {
                if (input.Count == 0) return StageOutcome.Skip("no_sources", 0);
                var fetched = await FetchAllAsync(input, true, PageTimeout, PagesBudget, token);
                citations = Readable(fetched);
                EnsureLease(await store.ReplaceSourcesAsync(task, ArticleStudioSourceKind.Citation, citations, token));
                var blocked = fetched.Count(source => source.FetchStatus == ArticleStudioFetchStatus.Blocked);
                var detail = new ArticleStudioStageDetail(ItemCount: fetched.Count, FetchedCount: citations.Count, BlockedCount: blocked,
                    FailedCount: fetched.Count - citations.Count - blocked);
                return citations.Count > 0 ? new StageOutcome(ArticleStudioStageStatus.Succeeded, detail)
                    : new StageOutcome(ArticleStudioStageStatus.Skipped, detail with
                    { Reason = "all_sources_unreadable", ReasonLabel = ArticleStudioRules.ReasonLabel("all_sources_unreadable") });
            }, "all_sources_unreadable", cancellationToken);
        }

        // 3. structure — the skill of the article type decides the structure.
        if (!Reusable(existing, ArticleStudioStageKey.Structure))
            await ExecuteAsync(task, ArticleStudioStageKey.Structure, _ => Task.FromResult(StageOutcome.Skip("template_structure")), "structure_failed", cancellationToken);

        // 4. web_research — finds more pages to read; pages that cannot be opened are dropped like in stage 2.
        IReadOnlyList<ArticleStudioSourceRecord> searched = [];
        if (Reusable(existing, ArticleStudioStageKey.WebResearch))
            searched = Readable(await store.ListSourcesAsync(task.TenantId, task.TaskId, ArticleStudioSourceKind.WebSearch, cancellationToken));
        // Only a late retry has less time than this; it writes from the pages it already has.
        else if (Left() >= SearchBudget + PagesBudget + MinimumComposeTime + BackupReserve)
            await ExecuteAsync(task, ArticleStudioStageKey.WebResearch, async token =>
            {
                if (run.WebSearch is null) return StageOutcome.Skip("provider_not_configured");
                var result = await SearchAsync(new ArticleWebResearchRequest(run.Question, task.Language, run.Goal, [], PagesOnly: true, BrandName(task)), token);
                if (result.Skipped) return StageOutcome.Skip(result.SkipReason ?? "provider_not_configured");
                var pages = SearchPages(result, cited).Select((item, index) => new ArticleStudioSourceRecord(ArticleStudioSourceKind.WebSearch, item.Url, item.Domain,
                    item.Title, [], 0, null, run.Competitors.Any(competitor => ArticleBrandContent.MatchesDomain(item.Domain, competitor.Domains)),
                    ArticleStudioFetchStatus.Pending, null, null, index + 1)).ToArray();
                searched = Readable(await FetchAllAsync(pages, true, PageTimeout, PagesBudget, token));
                EnsureLease(await store.ReplaceSourcesAsync(task, ArticleStudioSourceKind.WebSearch, searched, token));
                return new StageOutcome(ArticleStudioStageStatus.Succeeded, new ArticleStudioStageDetail(ItemCount: searched.Count, SearchCount: result.SearchCount));
            }, "provider_failed", cancellationToken);

        // 5. requirements — assembly only.
        // Filtered again because a task that started on an older version may have stored unreadable pages.
        ArticleStudioSourceRecord[] articles = [.. Readable(citations), .. searched];
        var identity = articles.Length == 0 ? ArticleStudioBrandIdentity.Empty
            : await ReadBrandIdentityAsync(task, articles.Select(article => article.Url).ToArray(), cancellationToken);
        var ownUrls = identity.OwnUrls.ToHashSet(StringComparer.Ordinal);
        var sources = articles.Select(article => new ArticleStudioUntrustedSource(article.Kind, article.Url, article.Title, article.Content,
            article.Ownership == ArticleLinkMonitoringStore.OwnedClassification || ownUrls.Contains(article.Url)
                || ArticleBrandContent.IsAuthoredBy(article.Title, article.Content, identity.Names))).ToArray();
        if (!Reusable(existing, ArticleStudioStageKey.Requirements)) await RequirementsAsync(task, cancellationToken);
        var compose = new ArticleStudioComposeInput(run.Goal, null, MentionedCompetitors(run, identity, sources), sources, null);

        // 6. compose
        var left = Left();
        if (left < MinimumComposeTime) throw TimeLimit();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(left);
        var half = left / 2;
        // A single model has no limit of its own here: of two equal timers the wrong one could go off first and have the task retried.
        TimeSpan? perModel = run.Models.Count < 2 ? null : left - BackupReserve > half ? left - BackupReserve : half;
        try { return await ComposeAsync(run, compose, perModel, limit.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw TimeLimit(); }

        TimeSpan Left() => TypedBudget - (time.GetUtcNow() - started);
        // Below 500: not worth a retry, the credits are released at once.
        static CollectorStoreException TimeLimit() => new("ARTICLE_GENERATION_TIMEOUT", "文章没有在规定时间内写完，已停止并退回积分，请重新生成。", 422);

        async Task<ArticleWebResearchResult> SearchAsync(ArticleWebResearchRequest request, CancellationToken token)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(SearchBudget);
            try { return await webResearch.ResearchAsync(run.WebSearch!, request, budget.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new CollectorStoreException("WEB_RESEARCH_TIMEOUT", "联网搜索超时。", 503); }
        }
    }

    /// <summary>提交时已冻结旧四种策略的在途任务：行为与引入文章类型之前相同。</summary>
    private async Task<ArticleGenerationResult> RunLegacyAsync(Run run, CancellationToken cancellationToken)
    {
        var (task, existing) = (run.Task, run.Existing);
        var competitorNames = run.Competitors.Select(competitor => competitor.Name).ToArray();

        // Stages 1→2→3 form a chain: once one is (re)executed every later chain stage is executed again.
        var (citations, chainRerun) = await CitationsAsync(run, cancellationToken);

        // 2. fetch
        if (chainRerun || !Reusable(existing, ArticleStudioStageKey.Fetch))
        {
            chainRerun = true;
            var input = citations;
            var fetched = input;
            await ExecuteAsync(task, ArticleStudioStageKey.Fetch, async token =>
            {
                if (input.Count == 0) return StageOutcome.Skip("no_sources", 0);
                fetched = await FetchAllAsync(input, false, FetchTimeout, null, token);
                EnsureLease(await store.ReplaceSourcesAsync(task, ArticleStudioSourceKind.Citation, fetched, token));
                var ok = fetched.Count(source => source.FetchStatus == ArticleStudioFetchStatus.Fetched);
                var blocked = fetched.Count(source => source.FetchStatus == ArticleStudioFetchStatus.Blocked);
                var failed = fetched.Count(source => source.FetchStatus == ArticleStudioFetchStatus.Failed);
                var detail = new ArticleStudioStageDetail(ItemCount: fetched.Count, FetchedCount: ok, BlockedCount: blocked, FailedCount: failed);
                return ok == 0
                    ? new StageOutcome(ArticleStudioStageStatus.Failed, detail with
                    {
                        Reason = "all_sources_unreadable", ReasonLabel = ArticleStudioRules.ReasonLabel("all_sources_unreadable"),
                        ErrorCode = "SOURCES_UNREADABLE"
                    })
                    : new StageOutcome(ArticleStudioStageStatus.Succeeded, detail);
            }, "all_sources_unreadable", cancellationToken);
            citations = fetched;
        }
        var readable = citations.Where(source => source.FetchStatus == ArticleStudioFetchStatus.Fetched && !string.IsNullOrWhiteSpace(source.Content))
            .Select(source => new ArticleStudioUntrustedSource(ArticleStudioSourceKind.Citation, source.Url, source.Title, source.Content,
                source.Ownership == ArticleLinkMonitoringStore.OwnedClassification)).ToArray();

        // 3. structure
        string? insights = null;
        if (!chainRerun && Reusable(existing, ArticleStudioStageKey.Structure))
            insights = existing[ArticleStudioStageKey.Structure].Output;
        else
            await ExecuteAsync(task, ArticleStudioStageKey.Structure, async token =>
            {
                if (readable.Length == 0) return StageOutcome.Skip("no_fetched_content", 0);
                var request = new ArticleStructureRequest(run.Question, task.Language, readable, competitorNames);
                // One 120-second budget covers every model tried; when it runs out the stage fails (never blocks compose).
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(StructureBudget);
                try
                {
                    insights = (await fallback.RunAsync(run.Models, (model, modelToken) => structure.ExtractAsync(model, request, modelToken),
                        StructureBudget, ArticleModelFallback.StructureOperation, task.TaskId, budget.Token)).Value;
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // The shared budget ran out (not the Worker deadline or lease): record the stage-specific timeout code.
                    throw new CollectorStoreException("STRUCTURE_TIMEOUT", "结构提取超时。", 503);
                }
                return new StageOutcome(ArticleStudioStageStatus.Succeeded, new ArticleStudioStageDetail(ItemCount: readable.Length), insights);
            }, "structure_failed", cancellationToken);

        // 4. web_research — independent of the chain; a completed or skipped search is never repeated.
        string? summary = null;
        IReadOnlyList<ArticleStudioSourceRecord> webSources = [];
        if (Reusable(existing, ArticleStudioStageKey.WebResearch))
        {
            summary = existing[ArticleStudioStageKey.WebResearch].Output;
            webSources = await store.ListSourcesAsync(task.TenantId, task.TaskId, ArticleStudioSourceKind.WebSearch, cancellationToken);
        }
        else
            await ExecuteAsync(task, ArticleStudioStageKey.WebResearch, async token =>
            {
                if (run.WebSearch is null) return StageOutcome.Skip("provider_not_configured");
                var result = await webResearch.ResearchAsync(run.WebSearch,
                    new ArticleWebResearchRequest(run.Question, task.Language, run.Goal, competitorNames), token);
                if (result.Skipped) return StageOutcome.Skip(result.SkipReason ?? "provider_not_configured");
                webSources = result.Results.Take(ArticleStudioLimits.MaxSearchResults).Select((item, index) =>
                    new ArticleStudioSourceRecord(ArticleStudioSourceKind.WebSearch, item.Url, item.Domain, item.Title, [], 0, null,
                        run.Competitors.Any(competitor => ArticleBrandContent.MatchesDomain(item.Domain, competitor.Domains)),
                        ArticleStudioFetchStatus.Skipped, null, null, index + 1)).ToArray();
                EnsureLease(await store.ReplaceSourcesAsync(task, ArticleStudioSourceKind.WebSearch, webSources, token));
                summary = result.Summary;
                return new StageOutcome(ArticleStudioStageStatus.Succeeded,
                    new ArticleStudioStageDetail(ItemCount: webSources.Count, SearchCount: result.SearchCount), summary);
            }, "provider_failed", cancellationToken);

        // 5. requirements
        if (!Reusable(existing, ArticleStudioStageKey.Requirements)) await RequirementsAsync(task, cancellationToken);
        var compose = new ArticleStudioComposeInput(run.Goal, insights,
            [.. run.Competitors.Select(competitor => new ArticleStudioCompetitorInput(competitor.Name, [.. webSources
                .Where(source => ArticleBrandContent.MatchesDomain(source.Domain, competitor.Domains)).Select(source => source.Url).Distinct(StringComparer.Ordinal).Take(5)]))],
            [.. readable, .. webSources.Select(source => new ArticleStudioUntrustedSource(ArticleStudioSourceKind.WebSearch, source.Url, source.Title, null))], summary);

        // 6. compose
        return await ComposeAsync(run, compose, null, cancellationToken);
    }

    /// <summary>阶段 1：读取或复用高频引用源；第二个值表示本次重新执行过。</summary>
    private async Task<(IReadOnlyList<ArticleStudioSourceRecord> Sources, bool Executed)> CitationsAsync(Run run, CancellationToken cancellationToken)
    {
        var task = run.Task;
        if (Reusable(run.Existing, ArticleStudioStageKey.Citations))
            return (await store.ListSourcesAsync(task.TenantId, task.TaskId, ArticleStudioSourceKind.Citation, cancellationToken), false);
        IReadOnlyList<ArticleStudioSourceRecord> found = [];
        await ExecuteAsync(task, ArticleStudioStageKey.Citations, async token =>
        {
            if (run.PromptId is not { } id) return StageOutcome.Skip("no_citation_data");
            PromptCitedSourcesView sources;
            try
            {
                var now = time.GetUtcNow();
                sources = await analytics.TopCitedUrlsForPromptAsync(task.TenantId, task.SiteId, id, now.AddDays(-30), now,
                    ArticleStudioLimits.MaxCitationSources, token, "all");
            }
            catch (CollectorStoreException exception) when (exception.Code is "ANALYSIS_VERSION_NOT_READY" or "RESOURCE_NOT_FOUND")
            {
                return StageOutcome.Skip("analysis_not_ready");
            }
            if (sources.Items.Count == 0) return StageOutcome.Skip("no_citation_data", 0);
            found = sources.Items.Select((row, index) => new ArticleStudioSourceRecord(ArticleStudioSourceKind.Citation,
                row.Url, row.Domain, row.Title, row.Engines, row.CitationCount, row.Ownership, row.Ownership == "competitor",
                ArticleStudioFetchStatus.Pending, null, null, index + 1)).ToArray();
            EnsureLease(await store.ReplaceSourcesAsync(task, ArticleStudioSourceKind.Citation, found, token));
            return new StageOutcome(ArticleStudioStageStatus.Succeeded, new ArticleStudioStageDetail(ItemCount: found.Count));
        }, "citations_failed", cancellationToken);
        return (found, true);
    }

    /// <summary>阶段 5：只记录写作要求的字数。</summary>
    private Task RequirementsAsync(ArticleGenerationWorkItem task, CancellationToken cancellationToken)
        => ExecuteAsync(task, ArticleStudioStageKey.Requirements, _ => Task.FromResult(new StageOutcome(ArticleStudioStageStatus.Succeeded,
            new ArticleStudioStageDetail(ItemCount: task.ExtraRequirements?.Length ?? 0))), "compose_failed", cancellationToken);

    /// <summary>阶段 6：失败原样抛给 Worker，按现有规则重试或释放积分。</summary>
    private async Task<ArticleGenerationResult> ComposeAsync(Run run, ArticleStudioComposeInput compose, TimeSpan? perModel, CancellationToken cancellationToken)
    {
        ArticleGenerationResult? generated = null;
        await ExecuteAsync(run.Task, ArticleStudioStageKey.Compose, async token =>
        {
            generated = (await fallback.RunAsync(run.Models, (model, modelToken) => provider.GenerateStudioAsync(run.Task, model, run.Evidence, compose, modelToken),
                perModel, ArticleModelFallback.GenerationOperation, run.Task.TaskId, token)).Value;
            return new StageOutcome(ArticleStudioStageStatus.Succeeded);
        }, "compose_failed", cancellationToken, propagate: true);
        return generated!;
    }

    /// <summary>要读的搜索结果：先是搜索给出的推荐链接，再在各次搜索之间轮流取；去掉重复的和引用源里已有的，同一网站最多两页。</summary>
    private static ArticleWebResearchSource[] SearchPages(ArticleWebResearchResult result, IEnumerable<string> cited)
    {
        var seen = cited.Select(UrlKey).ToHashSet(StringComparer.Ordinal);
        var perSite = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var linked = LinkedPages(result.Summary);
        return [.. result.Results.GroupBy(item => item.Search).SelectMany(search => search.Select((item, turn) => (Item: item, Turn: turn)))
            .OrderBy(entry => linked.Contains(UrlKey(entry.Item.Url)) ? 0 : 1).ThenBy(entry => entry.Turn).ThenBy(entry => entry.Item.Search).Select(entry => entry.Item)
            .Where(item => seen.Add(UrlKey(item.Url)) && (perSite[item.Domain] = perSite.GetValueOrDefault(item.Domain) + 1) <= MaxPagesPerSite)
            .Take(ArticleStudioLimits.MaxSearchPages)];
    }

    // When the links cannot be read in time, the pages are taken in the order of the results.
    private static HashSet<string> LinkedPages(string? summary)
    {
        try { return ArticleBodyLinks.Find(summary ?? string.Empty).Select(UrlKey).ToHashSet(StringComparer.Ordinal); }
        catch (RegexMatchTimeoutException) { return []; }
    }

    private static string UrlKey(string url) => DetailedAnalyticsRules.NormalizeUrl(url) ?? url;

    /// <summary>参考文章或主问题里写到的已配置竞品；其余竞品没有内容可写，不交给写作模型。</summary>
    private static ArticleStudioCompetitorInput[] MentionedCompetitors(Run run, ArticleStudioBrandIdentity identity, IReadOnlyList<ArticleStudioUntrustedSource> sources)
    {
        if (run.Competitors.Count == 0) return [];
        string[] texts = [ArticleBrandContent.Fold(run.Question), .. sources.Select(source => ArticleBrandContent.Fold(source.Title + "\n" + source.Content))];
        return [.. run.Competitors.Where(competitor =>
        {
            string[] names = [competitor.Name, .. identity.CompetitorAliases.GetValueOrDefault(competitor.SubjectId, [])];
            return texts.Any(text => ArticleBrandContent.Mentions(text, names));
        }).Select(competitor => new ArticleStudioCompetitorInput(competitor.Name, []))];
    }

    /// <summary>读取品牌叫法与自家发布的网页；读取失败时只用提交时冻结的品牌名称，网页按不是自家发布处理，不影响生成。</summary>
    private async Task<ArticleStudioBrandIdentity> ReadBrandIdentityAsync(ArticleGenerationWorkItem task, IReadOnlyCollection<string> urls,
        CancellationToken cancellationToken)
    {
        var identity = ArticleStudioBrandIdentity.Empty;
        try { identity = await store.GetBrandIdentityAsync(task.TenantId, task.SiteId, urls, cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            log.LogWarning("Brand identity could not be read for task {TaskId}: {Type}", task.TaskId, exception.GetType().Name);
        }
        return BrandName(task) is not { } frozen ? identity : identity with { Names = identity.Names.Prepend(frozen).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    // The name frozen at submission.
    private static string? BrandName(ArticleGenerationWorkItem task)
    {
        try { return ArticleWritingMaterialsSnapshot.Read(task.KnowledgeSelectionSnapshot)?.Brand?.Name; }
        catch (CollectorStoreException) { return null; /* a damaged snapshot is reported by the compose stage */ }
    }

    /// <summary>读到正文的网页，重新编号；只有标题或导航的页面不算读到。</summary>
    private static ArticleStudioSourceRecord[] Readable(IEnumerable<ArticleStudioSourceRecord> sources)
        => [.. sources.Where(source => source.FetchStatus == ArticleStudioFetchStatus.Fetched && source.Content is not null
            && source.Content.Count(character => !char.IsWhiteSpace(character)) >= ArticleStudioLimits.ReadablePageMinLength)
            .Select((source, index) => source with { Position = index + 1 })];

    private static bool Reusable(IReadOnlyDictionary<ArticleStudioStageKey, ArticleStudioStageRecord> existing, ArticleStudioStageKey key)
        => existing.TryGetValue(key, out var stage) && stage.Status is ArticleStudioStageStatus.Succeeded or ArticleStudioStageStatus.Skipped;

    private async Task ExecuteAsync(ArticleGenerationWorkItem task, ArticleStudioStageKey key,
        Func<CancellationToken, Task<StageOutcome>> body, string failureReason, CancellationToken cancellationToken, bool propagate = false)
    {
        var started = time.GetUtcNow();
        // The write is fenced by the task lease.  A Worker that no longer owns the task must stop before it
        // spends another paid model / web-search call; the Worker's failure write is fenced the same way.
        EnsureLease(await store.SaveStageAsync(task, new ArticleStudioStageRecord(key, ArticleStudioStageStatus.Running, started, null, null, null), cancellationToken));
        StageOutcome outcome;
        Exception? failure = null;
        try { outcome = await body(cancellationToken); }
        catch (ArticleStudioLeaseLostException) { throw; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Deadline or lost lease: record the interruption (fenced by the lease, so a new owner is never
            // overwritten) and let the Worker decide between retry and fencing.
            try
            {
                await store.SaveStageAsync(task, new ArticleStudioStageRecord(key, ArticleStudioStageStatus.Failed, started, time.GetUtcNow(),
                    StageOutcome.Fail(failureReason, "STAGE_INTERRUPTED").Detail, null), CancellationToken.None);
            }
            catch (Exception) { /* best effort; the original cancellation is what matters */ }
            throw;
        }
        catch (Exception exception)
        {
            var code = exception is CollectorStoreException storeException ? storeException.Code
                : exception is HttpRequestException ? "PROVIDER_REQUEST_FAILED"
                : exception is OperationCanceledException ? "STAGE_TIMEOUT" : "STAGE_FAILED";
            log.LogWarning("Article studio stage {Stage} failed for task {TaskId}: {Code}", key, task.TaskId, code);
            outcome = StageOutcome.Fail(failureReason, code);
            failure = exception;
        }
        await store.SaveStageAsync(task, new ArticleStudioStageRecord(key, outcome.Status, started, time.GetUtcNow(), outcome.Detail, outcome.Output),
            CancellationToken.None);
        if (propagate && failure is not null) throw failure;
    }

    private static void EnsureLease(bool owned)
    {
        if (!owned) throw new ArticleStudioLeaseLostException();
    }

    /// <param name="sources">来源。</param>
    /// <param name="layout">是否保存带换行的网页文字；旧四种策略继续保存原来的正文。</param>
    /// <param name="pageTimeout">单个网页的时长。</param>
    /// <param name="total">整批的时长；到时还没读到的按超时处理，不影响已经读到的。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task<IReadOnlyList<ArticleStudioSourceRecord>> FetchAllAsync(IReadOnlyList<ArticleStudioSourceRecord> sources,
        bool layout, TimeSpan pageTimeout, TimeSpan? total, CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(FetchConcurrency);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (total is { } limit) budget.CancelAfter(limit);
        var tasks = sources.Select(async source =>
        {
            try { await gate.WaitAsync(budget.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return TimedOut(source); }
            try { return await FetchOneAsync(source, layout, pageTimeout, budget.Token, cancellationToken); }
            finally { gate.Release(); }
        }).ToArray();
        return await Task.WhenAll(tasks);
    }

    private static ArticleStudioSourceRecord TimedOut(ArticleStudioSourceRecord source)
        => source with { FetchStatus = ArticleStudioFetchStatus.Failed, ErrorCode = "SOURCE_TIMEOUT", Content = null };

    private async Task<ArticleStudioSourceRecord> FetchOneAsync(ArticleStudioSourceRecord source, bool layout, TimeSpan pageTimeout,
        CancellationToken budget, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget);
        timeout.CancelAfter(pageTimeout);
        try
        {
            var result = await reader.ReadAsync(source.Url, timeout.Token);
            // Stored addresses have lost their "www.", and some sites answer only with it. Without this second try an open page would be dropped.
            if (layout && result.ErrorCode is "SOURCE_UNREADABLE" or "SOURCE_DNS_FAILED" && BrandRecognitionService.AlternateHostUrl(source.Url) is { } alternate)
            {
                result = await reader.ReadAsync(alternate, timeout.Token);
                // The article links to its sources, so the address that opens is the one to keep. Comparisons use the normalized form anyway.
                source = source with { Url = alternate };
            }
            var ready = string.Equals(result.ReadStatus, "ready", StringComparison.OrdinalIgnoreCase);
            // A page inside one big form has layout text although its body counts as empty.
            var text = layout && (ready || result.ErrorCode == "SOURCE_EMPTY") && !string.IsNullOrWhiteSpace(result.LayoutText) ? result.LayoutText : ready ? result.BodyMarkdown : null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                var body = text.Length <= ArticleStudioLimits.SourceContentMaxLength ? text : text[..ArticleStudioLimits.SourceContentMaxLength];
                return source with
                {
                    FetchStatus = ArticleStudioFetchStatus.Fetched, ErrorCode = null, Content = body,
                    // The title says whose page it is. A page inside one big form is returned without it, but its text starts with it.
                    Title = !string.IsNullOrWhiteSpace(source.Title) ? source.Title : ready ? result.Title : Heading(body)
                };
            }
            var code = result.ErrorCode ?? "SOURCE_UNREADABLE";
            return source with
            {
                FetchStatus = code == "SOURCE_BLOCKED" ? ArticleStudioFetchStatus.Blocked : ArticleStudioFetchStatus.Failed,
                ErrorCode = code, Content = null
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TimedOut(source);
        }
        catch (CollectorStoreException exception)
        {
            return source with { FetchStatus = ArticleStudioFetchStatus.Failed, ErrorCode = exception.Code, Content = null };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // One unreadable page never fails the whole fetch stage (the reader's SSRF / size guards may throw).
            return source with { FetchStatus = ArticleStudioFetchStatus.Failed, ErrorCode = "SOURCE_UNREADABLE", Content = null };
        }
    }

    private static string? Heading(string text) => text.Split('\n', 2)[0] is { Length: <= 200 } line ? line : null;

    private static string QuestionText(string promptSnapshot)
    {
        if (string.IsNullOrWhiteSpace(promptSnapshot)) return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(promptSnapshot);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals("content", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString() ?? string.Empty;
        }
        catch (JsonException) { }
        return promptSnapshot.Length <= 2_000 ? promptSnapshot : promptSnapshot[..2_000];
    }
}

/// <summary>阶段或来源写入时发现任务租约已不属于当前 Worker：停止管线，不再调用付费模型或联网搜索。</summary>
public sealed class ArticleStudioLeaseLostException()
    : CollectorStoreException("ARTICLE_GENERATION_LEASE_LOST", "文章生成任务已由其他 Worker 接管。", 409);
