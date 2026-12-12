using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;

namespace Jogeoai.Worker;

/// <summary>未分类引用域名每日识别的配置（配置节 CitationDomains:Classifier）。</summary>
public sealed class CitationDomainClassificationOptions
{
    /// <summary>配置节名称。</summary>
    public const string Section = "CitationDomains:Classifier";

    /// <summary>
    /// 是否注册每日识别任务；代码默认 false（配置节缺失时关闭），appsettings 默认启用。
    /// 回滚：置 CitationDomains__Classifier__Enabled=false 后重启 Worker；已入队的候选与已写入字典的规则保留，后台审核照常。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>每天运行的本地时刻，格式 HH:mm，默认 03:00；无法解析时按默认值。Worker 在该时刻之后才启动时当天补跑一次。</summary>
    public string LocalTime { get; set; } = "03:00";

    /// <summary>本地时刻所在时区（IANA 名称），默认 Asia/Shanghai；无法识别时按默认值。</summary>
    public string TimeZone { get; set; } = AppDailyReportRules.DefaultTimeZone;

    /// <summary>统计引用的回看天数，默认 30，取值 1–90。</summary>
    public int LookbackDays { get; set; } = 30;

    /// <summary>入队门槛：回看期内引用该域名的不同回答数，默认 2，取值 1–1000。</summary>
    public int MinCitationAnswers { get; set; } = 2;

    /// <summary>每天最多识别的候选数，默认 200，取值 1–1000。</summary>
    public int DailyLimit { get; set; } = 200;

    /// <summary>拿不到证据或模型输出无效时的最大尝试次数（每天最多一次），默认 3，取值 1–10；用完转为无法识别。</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>驳回后的冷却天数，默认 90，取值 1–3650；冷却期满且仍未分类时重新入队。</summary>
    public int RejectCooldownDays { get; set; } = 90;

    /// <summary>单个域名（读首页 + 调模型）的超时秒数，默认 90，取值 10–600。</summary>
    public int TimeoutSeconds { get; set; } = 90;

    /// <summary>检查是否到期的间隔，默认 1 分钟。</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 每天在固定的本地时刻识别一次未分类的引用域名：统计近 30 天全平台成功回答的引用域名 → 按引用域名汇总同一套全局规则找出未分类的 →
/// 达到门槛的入队、已被其他规则覆盖的标记 → 按引用数从多到少读取首页与被引用文章标题，调用通用模型给出建议，进入后台待审核。
/// 只写候选表，不写字典：规则只在系统管理员审核通过后生效。同一天的运行以 citation_domain_classifier_runs 的主键互斥（多实例安全）。
/// 078 未迁移时记一条警告并跳过；通用模型未配置时只做发现，不识别。日志只记录计数、域名与错误码，不记录网页内容或模型响应。
/// </summary>
public sealed class CitationDomainClassificationWorker(
    ILogger<CitationDomainClassificationWorker> logger,
    ICitationDomainCandidateStore store,
    ICitationDomainTypeStore dictionary,
    IArticleSourceReader pages,
    ICitationDomainClassifier classifier,
    IResearchStore research,
    IOptions<CitationDomainClassificationOptions> options,
    TimeProvider? clock = null) : BackgroundService
{
    private const int MaxCitedTitles = 5;
    private const int MaxExcerpt = 600;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private DateOnly? done;
    private bool notMigratedLogged;

    /// <summary>执行一次检查：到达当天运行时刻且本进程当天还没处理过时运行。返回运行结果；没有运行时为空。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<CitationDomainRunResult?> RunPassAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var now = time.GetUtcNow();
        var (zone, localTime) = Schedule(settings);
        if (AppDailyReportRules.DueDate(now, zone, localTime) is not { } date || date == done) return null;
        try
        {
            // 当天已完成或另一实例正在运行时返回 false；不标记本进程已处理，失败的运行 1 小时后可以被重新接手。
            if (!await store.TryStartRunAsync(date, now.AddHours(-3), cancellationToken)) return null;
        }
        catch (CollectorStoreException exception) when (exception.Code == CitationDomainCandidateRules.SchemaNotMigrated)
        {
            if (!notMigratedLogged) logger.LogWarning("Citation domain classification skipped: migration 078 is not applied.");
            notMigratedLogged = true;
            return null;
        }
        CitationDomainRunResult result;
        try
        {
            result = await RunAsync(settings, now, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Worker 停止：记为失败，重启 1 小时后当天可以重跑。
            await store.FinishRunAsync(date, new CitationDomainRunResult("failed", false, 0, 0, 0, 0, 0, 0, "CANCELLED"),
                CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Citation domain classification run {RunDate} failed with {ExceptionType}.",
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), exception.GetType().Name);
            result = new CitationDomainRunResult("failed", false, 0, 0, 0, 0, 0, 0,
                exception is CollectorStoreException store ? store.Code : "RUN_FAILED");
        }
        await store.FinishRunAsync(date, result, CancellationToken.None);
        done = date;
        logger.LogInformation(
            "Citation domain classification {RunDate}: {Status}, discovered {Discovered}, queued {Queued}, superseded {Superseded}, classified {Classified}, failed {Failed}, unresolved {Unresolved}, provider configured {Provider}.",
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Status, result.Discovered, result.NewlyQueued,
            result.Superseded, result.Classified, result.Failed, result.Unresolved, result.ProviderConfigured);
        return result;
    }

    /// <summary>发现、同步并识别；不检查运行时刻与互斥（由 <see cref="RunPassAsync"/> 负责）。</summary>
    /// <param name="settings">配置。</param>
    /// <param name="now">本次运行时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<CitationDomainRunResult> RunAsync(CitationDomainClassificationOptions settings, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var since = now.AddDays(-Math.Clamp(settings.LookbackDays, 1, 90));
        var threshold = Math.Clamp(settings.MinCitationAnswers, 1, 1000);
        var index = await dictionary.LoadWebsiteCategoriesAsync(forceRefresh: true, cancellationToken);
        var counts = await store.ReadRecentHostCountsAsync(since, cancellationToken);
        var discovered = new List<CitationDomainDiscovered>();
        foreach (var item in counts)
        {
            if (item.Answers < threshold) continue;
            var (unclassified, rule) = CitationDomainCandidateRules.Inspect(item.Domain, index);
            if (unclassified)
                discovered.Add(new(item.Domain, item.Answers,
                    rule is null ? null : Normalize(rule.Domain)));
        }
        // 已入队但现在有了类别的未结束候选：标为已被覆盖（例如审核通过了上级域名，或字典另行补充）。
        var supersede = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var state in await store.ReadStatesAsync(cancellationToken))
        {
            if (!CitationDomainCandidateRules.OpenStatuses.Contains(state.Status)) continue;
            var (_, basis) = CitationDomainRules.Category(state.Domain, GlobalScope, index);
            if (!CitationDomainCandidateRules.Inspect(state.Domain, index).Unclassified) supersede[state.Domain] = basis.RuleId;
        }
        var sync = await store.SyncAsync(discovered, supersede, now.AddDays(-Math.Clamp(settings.RejectCooldownDays, 1, 3650)), now,
            cancellationToken);

        var configuration = await ProviderAsync(cancellationToken);
        if (configuration is null)
        {
            logger.LogWarning("Citation domain classifier provider is not configured (PROVIDER_NOT_CONFIGURED); candidates stay queued.");
            return new("completed", false, discovered.Count, sync.NewlyQueued, sync.Superseded, 0, 0, 0, "PROVIDER_NOT_CONFIGURED");
        }
        int classified = 0, failed = 0, unresolved = 0;
        string? stopCode = null;
        var maxAttempts = Math.Clamp(settings.MaxAttempts, 1, 10);
        foreach (var candidate in await store.ReadQueuedAsync(Math.Clamp(settings.DailyLimit, 1, 1000), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 600)));
            var evidence = new CitationDomainEvidence(null, null, null, []);
            string? errorCode = null;
            try
            {
                evidence = await EvidenceAsync(candidate.Domain, since, timeout.Token);
                if (!evidence.HasContent) errorCode = "NO_EVIDENCE";
                else
                {
                    var output = await classifier.ClassifyAsync(candidate.Domain, evidence, candidate.ExistingRuleDomain, configuration,
                        timeout.Token);
                    var existing = candidate.ExistingRuleDomain is null ? null : index.Exact(candidate.ExistingRuleDomain);
                    var suggestion = output is null ? null
                        : CitationDomainCandidateRules.Evaluate(candidate.Domain, output, index, existing);
                    if (suggestion is null) errorCode = CitationDomainClassifierException.InvalidOutput;
                    else if (await store.SaveSuggestionAsync(candidate.Domain, suggestion, evidence, configuration.Model,
                                 time.GetUtcNow(), cancellationToken))
                        classified++;
                }
            }
            catch (CitationDomainClassifierException exception) when (exception.Code == CitationDomainClassifierException.ProviderConfigInvalid)
            {
                // 凭据被拒绝：本次停止识别，候选不计尝试次数。
                stopCode = exception.Code;
                logger.LogWarning("Citation domain classifier configuration rejected ({Code}); remaining candidates stay queued.", exception.Code);
                break;
            }
            catch (CitationDomainClassifierException exception)
            {
                errorCode = exception.Code;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                errorCode = "TIMEOUT";
            }
            if (errorCode is null) continue;
            var status = await store.RecordFailureAsync(candidate.Domain, errorCode, evidence, maxAttempts, time.GetUtcNow(), cancellationToken);
            if (status == CitationDomainCandidateStatus.Unresolved) unresolved++;
            else if (status is not null) failed++;
            logger.LogInformation("Citation domain {Domain} not classified ({Code}, attempt {Attempt}).",
                candidate.Domain, errorCode, candidate.Attempts + 1);
        }
        return new("completed", true, discovered.Count, sync.NewlyQueued, sync.Superseded, classified, failed, unresolved, stopCode);
    }

    /// <summary>读取首页（先 https 后 http）与被引用文章标题。首页读取失败只记录错误码。</summary>
    private async Task<CitationDomainEvidence> EvidenceAsync(string domain, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var titles = await store.ReadCitedTitlesAsync(domain, since, MaxCitedTitles, cancellationToken);
        ArticleSourceReadResult? page = null;
        foreach (var scheme in new[] { "https", "http" })
        {
            try { page = await pages.ReadAsync($"{scheme}://{domain}/", cancellationToken); }
            catch (CollectorStoreException exception) { return new CitationDomainEvidence(null, null, exception.Code, titles); }
            // 地址不允许、DNS 失败、需要登录或被拒绝时，换协议也没有意义。
            if (page.ReadStatus == "ready" || page.ErrorCode is "SOURCE_BLOCKED" or "SOURCE_LOGIN_REQUIRED" or "SOURCE_PRIVATE_HOST"
                    or "SOURCE_DNS_FAILED")
                break;
        }
        if (page is { ReadStatus: "ready" })
            return new CitationDomainEvidence(page.Title, Excerpt(page.BodyMarkdown), null, titles);
        return new CitationDomainEvidence(null, null, page?.ErrorCode ?? "SOURCE_UNREADABLE", titles);
    }

    private async Task<ResearchProviderConfiguration?> ProviderAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in OpenAiCitationDomainClassifierProviders)
        {
            var configuration = await research.GetProviderConfigurationAsync(provider, cancellationToken);
            if (configuration is not null && !string.IsNullOrWhiteSpace(configuration.Credential)) return configuration;
        }
        return null;
    }

    private static readonly string[] OpenAiCitationDomainClassifierProviders = ["openai-compatible", "openai-api"];

    private static readonly SubjectConfiguration GlobalScope = new(Guid.Empty, 0, [], [], false);

    private static string Normalize(string domain) => domain.Trim().TrimEnd('.').ToLowerInvariant();

    private static string? Excerpt(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var text = body.Trim();
        if (text.Length <= MaxExcerpt) return text;
        var cut = char.IsHighSurrogate(text[MaxExcerpt - 1]) ? MaxExcerpt - 1 : MaxExcerpt;
        return text[..cut];
    }

    /// <summary>解析配置里的时区和运行时刻；无法识别时退回 Asia/Shanghai、03:00。</summary>
    /// <param name="value">配置。</param>
    public static (TimeZoneInfo Zone, TimeOnly LocalTime) Schedule(CitationDomainClassificationOptions value)
    {
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(value.TimeZone) ? AppDailyReportRules.DefaultTimeZone : value.TimeZone); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(AppDailyReportRules.DefaultTimeZone);
        }
        var localTime = TimeOnly.TryParseExact(value.LocalTime?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : new TimeOnly(3, 0);
        return (zone, localTime);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.PollInterval > TimeSpan.Zero ? options.Value.PollInterval : TimeSpan.FromMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                // 登记或结束运行时的数据库错误：下一次检查重试，当天不标记为已处理。
                logger.LogWarning("Citation domain classification pass failed with {ExceptionType}.", exception.GetType().Name);
            }
            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }
}
