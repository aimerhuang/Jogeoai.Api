using System.Diagnostics;
using System.Net;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>
/// 官网 AI 可读性诊断：最多读 13 个文件（首页、robots.txt 两次、网站地图、llms.txt、6 个内页、2 个详情页），另在 https 连不上时用 http 重试首页一次。
/// 读完先做技术检查，再由模型分析内容。并发、缓存、每日名额与同地址合并都在进程内，与客户文章读取互不影响。
/// 完整的诊断先存成快照，再以锁定版公开（<see cref="SiteCheckLock"/>）。付费报告走 <see cref="ISiteDiagnosisRunner"/>：每次重新诊断，只与首页共用并发上限。
/// </summary>
public sealed class SiteCheckService : ISiteCheckService, ISiteDiagnosisRunner, IDisposable
{
    /// <summary>命名 HttpClient。必须用 <see cref="CreateHandler"/>，并去掉自带的请求日志（会记下网址）。</summary>
    public const string ClientName = "site-check";

    private static readonly EventId CompletedEvent = new(4420, "SiteCheckCompleted");
    private static readonly EventId FailedEvent = new(4421, "SiteCheckFailed");
    private const int MaxCached = 500;

    private static readonly EventId AnalyzedEvent = new(4423, "SiteAnalysisCompleted");
    // A check in progress; once it is done the time is set anew.
    private static readonly TimeSpan RunningLifetime = TimeSpan.FromMinutes(8);

    private readonly SiteCheckOptions options;
    private readonly SiteCheckFetcher fetcher;
    private readonly SiteAnalyst analyst;
    private readonly Func<CancellationToken, Task<ResearchProviderConfiguration?>> configure;
    private readonly ISiteCheckSnapshotStore? snapshots;
    private readonly ILogger<SiteCheckService> logger;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim slots;
    private readonly SemaphoreSlim analysisSlots;
    // Every check is kept under its address and under its number.
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 3 * MaxCached });
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> analysesByClient = new(StringComparer.Ordinal);
    private (DateOnly Day, int Count) analyses;

    private sealed class Job(string key)
    {
        private volatile SiteCheckView view = new(Guid.NewGuid(), "reading", 0, 0, 0, null, null);
        internal string Key { get; } = key;
        // Everything that is known. Only Public leaves this class.
        internal SiteCheckView View { get => view; set { view = value; Changed?.Invoke(value); } }
        // Set before the view is done, when the whole diagnosis has been saved.
        internal volatile SiteCheckView? Locked;
        // A paid run: outside the daily numbers, watched by its report.
        internal Action<SiteCheckView>? Changed { get; init; }
        internal bool Paid => Changed is not null;
        // The view is read once: a second look could already find the check done.
        internal SiteCheckView Public => view is var current && current.Stage == "done" ? Locked ?? current : SiteCheckLock.Progress(current);
        internal TaskCompletionSource<SiteCheckResult> Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Tests shorten them to see the effect at once.
    internal TimeSpan CacheUnit { get; init; } = TimeSpan.FromMinutes(1);
    internal TimeSpan SlotWait { get; init; } = TimeSpan.FromSeconds(3);
    internal TimeSpan QueueWait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>生产用：地址规则与 <see cref="ClientName"/> 客户端的连接校验共用同一实例。</summary>
    /// <param name="clients">提供命名客户端 <see cref="ClientName"/> 与模型网关使用的 <c>research</c>。</param>
    /// <param name="addressPolicy">允许访问的地址。</param>
    /// <param name="research">模型网关配置的来源。</param>
    /// <param name="options">开关与上限。</param>
    /// <param name="logger">只记录结果、用时和项数，不记录网址和页面内容。</param>
    /// <param name="snapshots">完整诊断的快照；没有时结果不锁定。</param>
    public SiteCheckService(IHttpClientFactory clients, ArticleSourceAddressPolicy addressPolicy, IResearchStore research, IOptions<SiteCheckOptions> options, ILogger<SiteCheckService> logger, ISiteCheckSnapshotStore? snapshots = null)
        : this(clients, (url, ct) => ArticleSourceReader.ValidatePublicHostAsync(url, address => IsAllowed(addressPolicy, address), ct), options.Value, logger, configure: async ct =>
            await research.GetProviderConfigurationAsync(SiteAnalyst.ProviderName, ct) ?? await research.GetProviderConfigurationAsync("openai-api", ct), snapshots: snapshots) { }

    /// <summary>
    /// <see cref="ClientName"/> 的处理器：连接时再次校验地址；不共用 Cookie（否则一个网站写下的 Cookie 会带进别的访客的检测）；443 端口没有响应时尽早改用 http。
    /// </summary>
    /// <param name="addressPolicy">允许访问的地址。</param>
    public static SocketsHttpHandler CreateHandler(ArticleSourceAddressPolicy addressPolicy)
    {
        var handler = ArticleSourceReader.CreatePinnedHandler(address => IsAllowed(addressPolicy, address));
        handler.UseCookies = false;
        handler.ConnectTimeout = TimeSpan.FromSeconds(5);
        return handler;
    }

    // Addresses that carry an IPv4 address inside (NAT64, 6to4, Teredo, IPv4-compatible) could lead a gateway to an internal host.
    private static readonly IPNetwork[] Transition =
        [IPNetwork.Parse("64:ff9b::/96"), IPNetwork.Parse("64:ff9b:1::/48"), IPNetwork.Parse("2002::/16"), IPNetwork.Parse("2001::/32"), IPNetwork.Parse("::/96")];

    internal static bool IsAllowed(ArticleSourceAddressPolicy addressPolicy, IPAddress address) =>
        addressPolicy.IsAllowed(address) && !Transition.Any(network => network.Contains(address));

    internal SiteCheckService(IHttpClientFactory clients, Func<string, CancellationToken, Task<string?>> validateHost, SiteCheckOptions options,
        ILogger<SiteCheckService> logger, TimeProvider? clock = null, TimeSpan? fileTimeout = null, Func<CancellationToken, Task<ResearchProviderConfiguration?>>? configure = null,
        ISiteCheckSnapshotStore? snapshots = null)
    {
        this.options = options;
        this.snapshots = snapshots;
        this.logger = logger;
        this.clock = clock ?? TimeProvider.System;
        this.configure = configure ?? (_ => Task.FromResult<ResearchProviderConfiguration?>(null));
        fetcher = new SiteCheckFetcher(clients, validateHost, fileTimeout ?? TimeSpan.FromSeconds(options.FileTimeoutSeconds));
        analyst = new SiteAnalyst(clients, this.clock, logger);
        slots = new SemaphoreSlim(options.MaxConcurrency);
        analysisSlots = new SemaphoreSlim(options.AnalysisConcurrency);
    }

    /// <inheritdoc />
    public async Task<SiteCheckView> StartAsync(string? url, string? client, CancellationToken cancellationToken) => (await BeginAsync(url, client, cancellationToken)).Public;

    /// <inheritdoc />
    public async Task<SiteCheckView?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return null;
        if (cache.TryGetValue(id, out Job? job)) return job!.Public;
        return snapshots is not null && await snapshots.FindAsync(id, cancellationToken) is { } snapshot ? SiteCheckLock.Locked(id, snapshot.Result, snapshot.Diagnosis) : null;
    }

    /// <inheritdoc />
    public bool AnalysisEnabled => options.AnalysisEnabled;

    /// <inheritdoc />
    public async Task<SiteDiagnosisOutcome> RunAsync(string host, Action<SiteReportProgress> progress, CancellationToken cancellationToken)
    {
        if (SiteCheckFetcher.Normalize(host, out var assumedHttps) is not { } address) return new(null, null, SiteReportErrorCodes.SiteUnreachable);
        // Nobody waits in front of the page, so a paid run queues longer than a visitor.
        if (!await slots.WaitAsync(QueueWait, cancellationToken)) return new(null, null, "QUEUE_FULL");
        var job = new Job(string.Empty) { Changed = view => { if (view.Stage != "done") progress(new(view.Stage, view.PagesRead, view.TextLength, view.DimensionsAnalyzed)); } };
        var (facts, result) = await InspectAsync(job, address, assumedHttps, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Reachable) return new(result, null, SiteReportErrorCodes.SiteUnreachable);
        var (diagnosis, code) = await AnalyzeAsync(job, facts, result, null, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return SiteCheckLock.IsComplete(result, diagnosis) ? new(result, diagnosis, null) : new(result, null, code == "OK" ? "INCOMPLETE" : code);
    }

    /// <summary>发起并等到技术检查完成（校准与测试用）。</summary>
    internal async Task<SiteCheckResult> CheckAsync(string? url, CancellationToken cancellationToken) => await (await BeginAsync(url, null, cancellationToken)).Read.Task.WaitAsync(cancellationToken);

    /// <summary>发起并等到诊断完成（校准与测试用）。</summary>
    internal async Task<SiteCheckView> DiagnoseAsync(string? url, string? client, CancellationToken cancellationToken)
    {
        var job = await BeginAsync(url, client, cancellationToken);
        await job.Done.Task.WaitAsync(cancellationToken);
        return job.View;
    }

    private async Task<Job> BeginAsync(string? url, string? client, CancellationToken cancellationToken)
    {
        if (!options.Enabled) throw new CollectorStoreException("SITE_CHECK_DISABLED", "官网检测暂未开放。", 404);
        var address = SiteCheckFetcher.Normalize(url, out var assumedHttps)
            ?? throw new CollectorStoreException("INVALID_SITE_URL", "请填写公开的官网地址，例如 example.com。", 400);
        // "http://example.com" and "example.com" may end differently, so the two are not the same entry.
        var key = (assumedHttps ? "?" : string.Empty) + address.AbsoluteUri;
        if (cache.TryGetValue(key, out Job? known)) return known!;
        if (!await slots.WaitAsync(SlotWait, cancellationToken)) throw Busy();
        Job job;
        lock (gate)
        {
            if (cache.TryGetValue(key, out known)) { slots.Release(); return known!; }
            job = new Job(key);
            Keep(job, RunningLifetime);
            // A full cache takes nothing in; the visitor could never ask for the result.
            if (!cache.TryGetValue(key, out _) || !cache.TryGetValue(job.View.Id, out _)) { Forget(job); slots.Release(); throw Busy(); }
        }
        // The check belongs to everyone who asks for this address, so a visitor who leaves does not end it.
        _ = Task.Run(() => RunAsync(job, address, assumedHttps, client), CancellationToken.None);
        return job;
    }

    private static CollectorStoreException Busy() => new("SITE_CHECK_BUSY", "现在检测的人比较多，请稍后再试。", 429);

    private void Keep(Job job, TimeSpan lifetime)
    {
        cache.Set(job.Key, job, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
        cache.Set(job.View.Id, job, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
    }

    private void Forget(Job job)
    {
        cache.Remove(job.Key);
        cache.Remove(job.View.Id);
    }

    private async Task RunAsync(Job job, Uri address, bool assumedHttps, string? client)
    {
        try
        {
            var (facts, result) = await InspectAsync(job, address, assumedHttps, CancellationToken.None);
            job.Read.TrySetResult(result);
            if (!result.Reachable) { Keep(job, CacheUnit); return; }

            // Other spellings of the address end at the same page: one analysis serves them all.
            Job? twin;
            var place = "=" + facts.FinalUrl!.AbsoluteUri;
            lock (gate)
                if (!cache.TryGetValue(place, out twin)) cache.Set(place, job, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = RunningLifetime });
            if (twin is not null && twin != job)
            {
                job.View = job.View with { Stage = "analyzing" };
                await twin.Done.Task;
                if (twin.View is { Stage: "done", Diagnosis: { Note: null } shared })
                {
                    await LockAsync(job, result, shared);
                    job.View = job.View with { Stage = "done", DimensionsAnalyzed = twin.View.DimensionsAnalyzed, Diagnosis = shared };
                    Keep(job, CacheUnit * options.CacheMinutes);
                    return;
                }
            }

            var (diagnosis, code) = await AnalyzeAsync(job, facts, result, client, CancellationToken.None);
            await LockAsync(job, result, diagnosis);
            job.View = job.View with { Stage = "done", Diagnosis = diagnosis };
            // What failed for a reason that passes may be tried again soon.
            var lasting = code is "OK" or "TOO_LITTLE_TEXT" or "DISABLED";
            Keep(job, lasting ? CacheUnit * options.CacheMinutes : CacheUnit);
            if (lasting) cache.Set(place, job, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = CacheUnit * options.CacheMinutes });
            else cache.Remove(place);
        }
        catch (Exception exception)
        {
            // The message may quote the page, so only the type is recorded.
            logger.LogError(FailedEvent, "SiteCheckFailed error={ErrorType}", exception.GetType().Name);
            job.View = job.View with { Stage = "failed" };
            job.Read.TrySetException(exception);
            // Not observed by anyone when nobody waits for it.
            _ = job.Read.Task.Exception;
            cache.Remove(job.Key);
        }
        finally { job.Done.TrySetResult(); }
    }

    /// <summary>读取并做技术检查；调用方已占一个并发名额，这里归还。</summary>
    private async Task<(SiteCheckFacts Facts, SiteCheckResult Result)> InspectAsync(Job job, Uri address, bool assumedHttps, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        SiteCheckFacts facts;
        SiteCheckResult result;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(options.TotalTimeoutSeconds));
            facts = await ReadAsync(address, assumedHttps, limit.Token);
            result = SiteCheckRules.Evaluate(facts, clock.GetUtcNow());
        }
        finally { slots.Release(); }
        var read = result.Pages.Where(page => page.Status == "read").ToArray();
        job.View = job.View with { Stage = result.Reachable ? "technical" : "done", PagesRead = read.Length, TextLength = read.Sum(page => page.TextLength ?? 0), Result = result };
        logger.LogInformation(CompletedEvent, "SiteCheckCompleted reachable={Reachable} passed={Passed} issues={Issues} unread={Unread} pages={Pages} elapsedMs={ElapsedMs}",
            result.Reachable, result.Passed, result.Issues, result.Unread, read.Length, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return (facts, result);
    }

    private async Task<(SiteDiagnosis Diagnosis, string Code)> AnalyzeAsync(Job job, SiteCheckFacts facts, SiteCheckResult result, string? client, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var (diagnosis, code) = await DiagnoseAsync(job, facts, SiteTechnicalRules.Evaluate(facts, result), client, cancellationToken);
        logger.LogInformation(AnalyzedEvent, "SiteAnalysisCompleted code={Code} dimensions={Dimensions} improvements={Improvements} elapsedMs={ElapsedMs}",
            code, diagnosis.Dimensions.Count, diagnosis.Dimensions.Sum(dimension => dimension.Improvements.Count), (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return (diagnosis, code);
    }

    // Locking promises that the rest can be read after signing in, so only what has been saved is locked.
    private async Task LockAsync(Job job, SiteCheckResult result, SiteDiagnosis diagnosis)
    {
        if (snapshots is null || !SiteCheckLock.IsComplete(result, diagnosis)) return;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (await snapshots.SaveAsync(new(job.View.Id, result, diagnosis), limit.Token)) job.Locked = SiteCheckLock.Locked(job.View.Id, result, diagnosis);
        }
        catch (Exception exception)
        {
            // The visitor keeps the whole result. The message may quote the content, so only the type is recorded.
            logger.LogWarning(FailedEvent, "SiteCheckFailed error={ErrorType} part=snapshot", exception.GetType().Name);
        }
    }

    private async Task<(SiteDiagnosis Diagnosis, string Code)> DiagnoseAsync(Job job, SiteCheckFacts facts, SiteDimension technical, string? client, CancellationToken cancellationToken)
    {
        SiteDiagnosis Only(string note) => new(technical.Conclusion, null, [], [technical], [.. technical.Improvements.Take(SiteDiagnosisRules.MaxPriorities)], note);
        if (!options.AnalysisEnabled) return (Only("这次只做了技术检查。"), "DISABLED");
        var pages = SiteDiagnosisRules.Digest(facts);
        if (pages.Sum(page => page.Text.Length) < SiteCheckRules.MinHomeText) return (Only("不运行脚本时读到的正文太少，没有内容可以分析。先解决技术基础里的问题，再重新检测。"), "TOO_LITTLE_TEXT");
        if (await ConfigurationAsync() is not { } configuration) return (Only("内容分析暂时不能用，这次只有技术检查。"), "MODEL_NOT_CONFIGURED");
        const string failed = "内容分析这次没有完成，下面只有技术检查。可以过几分钟再试。";
        job.View = job.View with { Stage = "analyzing" };
        // Waiting costs nothing: the time limit and the daily number start when it is this check's turn.
        if (!await analysisSlots.WaitAsync(QueueWait, cancellationToken)) return (Only("现在诊断的人比较多，这次只有技术检查，可以过几分钟再试。"), "QUEUE_FULL");
        // Given back only when the gateway failed: a page that makes every answer unusable has still cost the calls.
        var outage = false;
        try
        {
            if (!job.Paid && !TakeAnalysis(client)) { return (Only("今天的内容分析名额已用完，这次只有技术检查，明天可以再来。"), "DAILY_LIMIT"); }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(options.AnalysisTimeoutSeconds), clock);
            using var stop = cancellationToken.Register(limit.Cancel);
            var analyzed = 0;
            var drafts = await Task.WhenAll(SiteDiagnosisRules.Dimensions.Select(async dimension =>
            {
                var attempt = await AttemptAsync(() => analyst.AnalyzeAsync(dimension.Key, pages, configuration, limit.Token));
                lock (gate) job.View = job.View with { DimensionsAnalyzed = ++analyzed };
                return attempt;
            }));
            var dimensions = SiteDiagnosisRules.Check(pages, drafts.Select(attempt => attempt.Draft?.Dimension).OfType<DimensionDraft>());
            if (dimensions.Count == 0)
            {
                outage = drafts.All(attempt => IsOutage(attempt.Code));
                return (Only(failed), drafts.Select(attempt => attempt.Code).FirstOrDefault(code => code is not null) ?? "NOTHING_LEFT");
            }
            var portrait = drafts.Select(attempt => attempt.Draft).FirstOrDefault(draft => draft?.Introduction is not null);
            // Figures in it are left to the review: "740 多万" stands for a number written differently on the page.
            var introduction = SiteDiagnosisRules.Accepted(portrait?.Introduction, pages, 320, figures: false);
            string[] unclear = [.. (portrait?.Unclear ?? []).Select(text => SiteDiagnosisRules.Accepted(text, pages, 60)).OfType<string>().Take(5)];

            job.View = job.View with { Stage = "verifying" };
            var claims = SiteDiagnosisRules.Claims(dimensions, unclear);
            var statements = SiteDiagnosisRules.Statements(dimensions, introduction);
            // One dimension at a time: with thirty claims at once the model overlooks what the pages say.
            var refuting = Task.WhenAll(claims.GroupBy(claim => claim.Dimension).Select(async group =>
            {
                var part = group.ToArray();
                var attempt = await AttemptAsync(() => analyst.RefuteAsync(pages, [.. part.Select(claim => claim.Text)], configuration, limit.Token));
                return (attempt.Code, Claims: part, Rows: attempt.Draft);
            }));
            var reviewing = AttemptAsync(async () => await analyst.ReviewAsync(pages, [.. statements.Select(statement => statement.Text)], configuration, limit.Token));
            await Task.WhenAll(refuting, reviewing);
            // What nobody has checked is not shown.
            if (refuting.Result.Any(part => part.Rows is null) || reviewing.Result.Draft is not { } wrong)
            {
                var code = refuting.Result.Select(part => part.Code).FirstOrDefault(code => code is not null) ?? reviewing.Result.Code!;
                outage = IsOutage(code);
                return (Only(failed), code);
            }
            var removed = refuting.Result.SelectMany(part => SiteDiagnosisRules.Refuted(part.Claims, dimensions, part.Rows!, pages)).Concat(SiteDiagnosisRules.Wrong(statements, wrong, pages)).ToHashSet(StringComparer.Ordinal);
            // What the review found in the old words of an idea is settled by the new ones only when both are about the same items, so its verdict still counts.
            foreach (var part in refuting.Result)
            {
                (dimensions, var unusable) = SiteDiagnosisRules.Trim(dimensions, part.Claims, part.Rows!, pages);
                removed.UnionWith(unusable);
            }
            dimensions = SiteDiagnosisRules.Without(dimensions, removed);
            unclear = [.. unclear.Where((_, index) => !removed.Contains($"u{index}"))];
            if (removed.Contains("introduction")) introduction = null;
            if (dimensions.Count == 0) return (Only(failed), "NOTHING_LEFT");

            job.View = job.View with { Stage = "concluding" };
            dimensions.Add(technical);
            var all = dimensions.SelectMany(dimension => dimension.Improvements).ToArray();
            var summary = (await AttemptAsync(() => analyst.ConcludeAsync(new
            {
                dimensions = dimensions.Select(dimension => new { dimension.Key, dimension.Title, dimension.Level, dimension.Conclusion, findings = dimension.Factors.Select(factor => $"{factor.Name}（{factor.Level}）：{factor.Finding}") }),
                improvements = all.Select((item, index) => new { number = index + 1, dimension = dimensions.First(dimension => dimension.Key == item.Dimension).Title, item.Title, item.Why, item.How, item.Impact }),
            }, configuration, limit.Token))).Draft;
            dimensions = [.. dimensions.Select(dimension => dimension.Conclusion.Length > 0 ? dimension : dimension with
            {
                Conclusion = SiteDiagnosisRules.Accepted(summary?.Written.GetValueOrDefault(dimension.Key), pages, 260) ?? SiteDiagnosisRules.Compose(dimension.Factors),
            })];
            var repeated = (summary?.Repeated ?? []).Where(number => number <= all.Length).Select(number => all[number - 1]).ToHashSet();
            // Every dimension keeps at least one idea.
            dimensions = [.. dimensions.Select(dimension => dimension.Improvements.All(repeated.Contains) ? dimension with { Improvements = [.. dimension.Improvements.Take(1)] }
                : dimension with { Improvements = [.. dimension.Improvements.Where(item => !repeated.Contains(item))] })];
            // Nothing else helps while the pages cannot be read.
            var first = technical.Improvements.Where(item => item is { Factor: SiteTechnicalRules.Readable });
            // Stable sorting keeps what cannot be read ahead of what is as severe.
            var ordered = SiteDiagnosisRules.Arrange(first.Concat((summary?.Order ?? []).Where(number => number <= all.Length).Select(number => all[number - 1]))
                .Concat(all.OrderBy(item => item.Impact == "high" ? 0 : 1)).Where(item => !repeated.Contains(item)).Distinct().Take(SiteDiagnosisRules.MaxPriorities), dimensions);
            // Too little left after the checks is said as well: without a note it would pass for a finished diagnosis.
            var partial = drafts.Any(attempt => attempt.Draft is null) || dimensions.Count < SiteCheckLock.MinDimensions;
            return (new SiteDiagnosis(SiteDiagnosisRules.Accepted(summary?.Conclusion, pages, 320) ?? SiteDiagnosisRules.Fallback(dimensions), introduction, unclear, dimensions, ordered,
                partial ? "有一部分内容分析没有完成，可以过几分钟再试。" : null), partial ? "PARTIAL" : "OK");
        }
        catch (OperationCanceledException) { return (Only(failed), "MODEL_TIMEOUT"); }
        finally
        {
            analysisSlots.Release();
            if (outage && !job.Paid) ReturnAnalysis(client);
        }
    }

    private async Task<ResearchProviderConfiguration?> ConfigurationAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var configuration = await configure(limit.Token);
            return LunaGatewayClient.IsConfigured(configuration, SiteAnalyst.ProviderName) ? configuration : null;
        }
        catch (Exception exception)
        {
            // The settings are in the database; without it the technical part is still worth showing.
            logger.LogWarning(FailedEvent, "SiteCheckFailed error={ErrorType} part=settings", exception.GetType().Name);
            return null;
        }
    }

    private static async Task<(T? Draft, string? Code)> AttemptAsync<T>(Func<Task<T>> call) where T : class
    {
        try { return (await call(), null); }
        catch (SiteAnalysisException exception) { return (null, exception.Code); }
        catch (OperationCanceledException) { return (null, "MODEL_TIMEOUT"); }
    }

    private static bool IsOutage(string? code) => code is "MODEL_UNAVAILABLE" or "MODEL_CONFIG_INVALID";

    private bool TakeAnalysis(string? client)
    {
        var today = Today;
        lock (gate)
        {
            if (analyses.Day != today) { analyses = (today, 0); analysesByClient.Clear(); }
            var key = Visitor(client);
            var used = key is null ? 0 : analysesByClient.GetValueOrDefault(key);
            if (analyses.Count >= options.AnalysisDailyLimit || used >= options.AnalysisPerClientDailyLimit) return false;
            analyses.Count++;
            if (key is not null) analysesByClient[key] = used + 1;
            return true;
        }
    }

    // An outage of the model must not use up the day.
    private void ReturnAnalysis(string? client)
    {
        lock (gate)
        {
            if (analyses.Day != Today) return;
            analyses.Count = Math.Max(0, analyses.Count - 1);
            if (Visitor(client) is { } key && analysesByClient.TryGetValue(key, out var used)) analysesByClient[key] = Math.Max(0, used - 1);
        }
    }

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime.AddHours(8));

    // One household or office has a whole /64 of IPv6 addresses.
    private static string? Visitor(string? client) => IPAddress.TryParse(client, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6
        ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8)) : client;

    private async Task<SiteCheckFacts> ReadAsync(Uri address, bool assumedHttps, CancellationToken cancellationToken)
    {
        var robotsTask = fetcher.GetAsync(new Uri(address, "/robots.txt"), RobotsTxt.MaxLength, cancellationToken);
        var home = await fetcher.GetAsync(address, SiteCheckFetcher.MaxBytes, cancellationToken);
        var httpOnly = false;
        if (assumedHttps && home.Outcome is SiteFetchOutcome.Failed or SiteFetchOutcome.TimedOut && home.Url.Scheme == "https")
        {
            var plain = await fetcher.GetAsync(new UriBuilder(address) { Scheme = "http", Port = 80 }.Uri, SiteCheckFetcher.MaxBytes, cancellationToken);
            if (plain.Outcome == SiteFetchOutcome.Response) (home, httpOnly) = (plain, plain.Url.Scheme == "http");
        }
        var robots = await robotsTask;
        // The rules of the address that finally answers are the ones that count.
        if (home.Outcome == SiteFetchOutcome.Response && home.Url.GetLeftPart(UriPartial.Authority) != address.GetLeftPart(UriPartial.Authority))
            robots = await fetcher.GetAsync(new Uri(home.Url, "/robots.txt"), RobotsTxt.MaxLength, cancellationToken);
        var robotsState = StateOf(robots, robots is { Ok: true, IsHtml: false });
        var rules = robotsState == SiteFileState.Found ? RobotsTxt.Parse(robots.Text) : RobotsTxt.Empty;
        var failure = FailureOf(home);
        var facts = new SiteCheckFacts
        {
            Url = address.AbsoluteUri, HomeFailure = failure, HttpOnly = httpOnly, RobotsState = robotsState, Robots = rules,
            FinalUrl = failure is null ? home.Url : null,
        };
        // A site that did not answer once is not asked again.
        if (home.Outcome != SiteFetchOutcome.Response) return facts;

        var sitemapUrl = rules.Sitemaps.Count > 0 && Uri.TryCreate(home.Url, rules.Sitemaps[0], out var declared) ? declared : new Uri(home.Url, "/sitemap.xml");
        var sitemapTask = fetcher.GetAsync(sitemapUrl, SiteCheckFetcher.MaxPrefix, cancellationToken);
        var llmsTask = fetcher.GetAsync(new Uri(home.Url, "/llms.txt"), SiteCheckFetcher.MaxPrefix, cancellationToken);
        var page = failure is null ? SiteCheckPage.Read(home.Text) : null;
        var innerTasks = page is null ? [] : SiteCheckLinks.Pick(page, home.Url).Select(target => ReadPageAsync(target, home.Url, robotsState, rules, cancellationToken)).ToArray();
        var inner = (await Task.WhenAll(innerTasks)).ToList();
        // A list of products names them; what is known about one of them stands on its own page.
        foreach (var kind in new[] { SiteCheckLinks.Product, SiteCheckLinks.Article })
            if (inner.FirstOrDefault(entry => entry.Kind == kind) is { Page: { } list } entry && SiteCheckLinks.PickDetail(list, new Uri(entry.Url), page!, home.Url) is { } detail
                && inner.All(other => other.Url != detail.AbsoluteUri))
                inner.Add(await ReadPageAsync(new SiteCheckLinks.Target(kind == SiteCheckLinks.Product ? SiteCheckLinks.Detail : SiteCheckLinks.Post, detail, false), home.Url, robotsState, rules, cancellationToken));
        var (sitemap, llms) = (await sitemapTask, await llmsTask);
        return facts with
        {
            Home = page, HomeTruncated = home.Truncated, NoIndexHeader = home.NoIndex ?? [], Pages = inner, SitemapState = StateOf(sitemap, IsSitemap(sitemap)),
            HasLlmsTxt = StateOf(llms, llms is { Ok: true, IsHtml: false } && !string.IsNullOrWhiteSpace(llms.Text)) switch
            {
                SiteFileState.Found => true, SiteFileState.Absent => false, _ => null,
            },
        };
    }

    private async Task<SiteCheckInnerPage> ReadPageAsync(SiteCheckLinks.Target target, Uri home, SiteFileState robotsState, RobotsTxt rules, CancellationToken cancellationToken)
    {
        // "www." may be missing in a link; that host has rules of its own, but it is the same site.
        var url = target.OtherHost ? target.Url : new UriBuilder(target.Url) { Scheme = home.Scheme, Host = home.IdnHost, Port = home.Port }.Uri;
        // RFC 9309: rules that could not be read forbid everything. A refusal (4xx) does not.
        if (target.OtherHost || robotsState is SiteFileState.ServerError or SiteFileState.Unread || !rules.IsAllowed(SiteCheckFetcher.AgentToken, url.PathAndQuery))
            return new(target.Kind, url.AbsoluteUri, "skipped", null);
        // Sent back to the homepage or to a different site: that is not the page the link promised.
        var result = await fetcher.GetAsync(url, SiteCheckFetcher.MaxBytes, cancellationToken, stayOn: home);
        if (FailureOf(result) is not null || result.Url == home) return new(target.Kind, url.AbsoluteUri, "failed", null);
        return new(target.Kind, result.Url.AbsoluteUri, "read", SiteCheckPage.Read(result.Text));
    }

    private static SiteFileState StateOf(SiteFetchResult result, bool usable) => result.Outcome switch
    {
        SiteFetchOutcome.Response when usable => SiteFileState.Found,
        SiteFetchOutcome.Response when result.Status is 401 or 403 or 429 => SiteFileState.Refused,
        SiteFetchOutcome.Response when result.Status is >= 500 and < 600 => SiteFileState.ServerError,
        SiteFetchOutcome.Response => SiteFileState.Absent,
        // RFC 9309: a robots.txt that keeps redirecting may be treated as missing.
        SiteFetchOutcome.TooManyRedirects => SiteFileState.Absent,
        _ => SiteFileState.Unread,
    };

    private static bool IsSitemap(SiteFetchResult result)
    {
        if (!result.Ok) return false;
        if (result.GZip) return true;
        var start = result.Text.AsSpan().TrimStart(" \t\r\n\uFEFF");
        if (result.Text.Contains("<urlset", StringComparison.OrdinalIgnoreCase) || result.Text.Contains("<sitemapindex", StringComparison.OrdinalIgnoreCase)) return true;
        // A plain list with one address per line is a sitemap too.
        return !result.IsHtml && (start.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || start.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>页面没有读到的原因；读到时为空。</summary>
    private static string? FailureOf(SiteFetchResult result) => result.Outcome switch
    {
        // The same words for a name that does not exist and for one that points inside a network.
        SiteFetchOutcome.NotPublic => "域名没有解析到公网地址。",
        SiteFetchOutcome.BadRedirect => "网站跳转到了我们不访问的地址（内网、带端口或过长的地址）。",
        SiteFetchOutcome.TimedOut => "等待太久没有响应。",
        SiteFetchOutcome.Failed => "连接失败。",
        SiteFetchOutcome.TooManyRedirects => "跳转次数过多。",
        _ when result.Status is 401 or 403 or 429 => $"服务器拒绝了访问（状态码 {result.Status}）。",
        _ when !result.Ok => $"服务器返回了错误（状态码 {result.Status}）。",
        _ when result.ContentType is not (null or "text/html" or "application/xhtml+xml") => "返回的内容不是网页。",
        _ when string.IsNullOrWhiteSpace(result.Text) => "返回的页面是空的。",
        _ => null,
    };

    /// <inheritdoc />
    public void Dispose()
    {
        cache.Dispose();
        slots.Dispose();
        analysisSlots.Dispose();
    }
}
