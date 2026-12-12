using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Jogeoai.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>每日识别 Worker 不连数据库的流程：发现与门槛、已被覆盖、证据回退、无证据与无效输出计失败、配置被拒停止、未配置只发现、运行时刻与互斥。</summary>
public sealed class CitationDomainClassificationWorkerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 20, 0, 0, TimeSpan.Zero); // 北京时间 12-13 04:00

    [Fact]
    public async Task DiscoversUnclassifiedHostsAboveTheThresholdAndSupersedesCoveredOpenCandidates()
    {
        var f = new Fixture();
        f.Store.Counts = [new("insize.cn", 3), new("rare.cn", 1), new("v.qq.com", 9), new("a.pending.cn", 2)];
        f.Store.States = [new("old.yiwugo.com", CitationDomainCandidateStatus.PendingReview, null),
            new("v.qq.com", CitationDomainCandidateStatus.Queued, null), new("done.cn", CitationDomainCandidateStatus.Approved, null)];
        f.Configured = false;

        var result = await f.Worker.RunAsync(f.Options, Now);

        Assert.Equal(["a.pending.cn", "insize.cn"], f.Store.Discovered.Select(d => d.Domain).Order().ToArray());
        Assert.Equal("pending.cn", f.Store.Discovered.Single(d => d.Domain == "a.pending.cn").ExistingRuleDomain);
        Assert.Equal(new Dictionary<string, string> { ["old.yiwugo.com"] = "dictionary:yiwugo.com", ["v.qq.com"] = "dictionary:v.qq.com" },
            f.Store.Supersede);
        Assert.Equal(Now.AddDays(-90), f.Store.RejectedBefore);
        // 未配置通用模型：只发现，不识别。
        Assert.Equal(new CitationDomainRunResult("completed", false, 2, 2, 2, 0, 0, 0, "PROVIDER_NOT_CONFIGURED"), result);
        Assert.Empty(f.Pages.Requests);
    }

    [Fact]
    public async Task ClassifiesQueuedCandidatesAndRecordsFailuresWithEvidence()
    {
        var f = new Fixture();
        f.Store.Queued = [new("insize.cn", null, 0), new("bozhou.cn", null, 2), new("noisy.cn", null, 0), new("blank.cn", null, 0)];
        f.Store.Titles["bozhou.cn"] = ["亳州中药材市场行情"];
        f.Pages.Ready["https://insize.cn/"] = ("INSIZE 英示测量", "专业测量工具制造商");
        f.Pages.Failed["https://bozhou.cn/"] = "SOURCE_TIMEOUT";
        f.Pages.Failed["http://bozhou.cn/"] = "SOURCE_UNREADABLE";
        f.Pages.Ready["https://noisy.cn/"] = ("Noisy", "正文");
        f.Pages.Failed["https://blank.cn/"] = "SOURCE_DNS_FAILED";
        f.Classifier.Outputs["insize.cn"] = new("corporate", "insize.cn", true, 0.95, "测量工具厂商官网");
        f.Classifier.Outputs["bozhou.cn"] = new("news_media", null, null, 0.4, "只有被引用标题");
        f.Classifier.Outputs["noisy.cn"] = new("not-a-category", null, null, 0.9, null);

        var result = await f.Worker.RunAsync(f.Options, Now);

        Assert.Equal(new CitationDomainRunResult("completed", true, 0, 0, 0, 2, 2, 0, null), result);
        var insize = f.Store.Saved["insize.cn"];
        Assert.Equal((CitationWebsiteCategory.Corporate, CitationDomainSiteType.BrandSite), (insize.Suggestion.WebsiteCategory, insize.Suggestion.SiteType));
        Assert.Equal("INSIZE 英示测量", insize.Evidence.PageTitle);
        Assert.Equal("gpt-test", insize.Model);
        // 首页读不到时用被引用标题识别，并保留读取错误码；https 失败后再试 http。
        var bozhou = f.Store.Saved["bozhou.cn"];
        Assert.Equal(("SOURCE_UNREADABLE", "亳州中药材市场行情"), (bozhou.Evidence.FetchErrorCode, bozhou.Evidence.CitedTitles.Single()));
        Assert.Contains("http://bozhou.cn/", f.Pages.Requests);
        // DNS 失败不换协议；没有任何证据记 NO_EVIDENCE，不调用模型。
        Assert.DoesNotContain("http://blank.cn/", f.Pages.Requests);
        Assert.Equal("NO_EVIDENCE", f.Store.Failures["blank.cn"]);
        Assert.DoesNotContain("blank.cn", f.Classifier.Calls);
        Assert.Equal(CitationDomainClassifierException.InvalidOutput, f.Store.Failures["noisy.cn"]);
        Assert.Equal(3, f.Store.MaxAttempts);
    }

    [Fact]
    public async Task FailuresThatExhaustAttemptsAreCountedAsUnresolved()
    {
        var f = new Fixture();
        f.Store.Queued = [new("blank.cn", null, 2)];
        f.Pages.Failed["https://blank.cn/"] = "SOURCE_DNS_FAILED";
        f.Store.FailureStatus = CitationDomainCandidateStatus.Unresolved;
        var result = await f.Worker.RunAsync(f.Options, Now);
        Assert.Equal((0, 0, 1), (result.Classified, result.Failed, result.Unresolved));
    }

    [Fact]
    public async Task RejectedCredentialsStopTheRunWithoutChargingAttempts()
    {
        var f = new Fixture();
        f.Store.Queued = [new("insize.cn", null, 0), new("lilai17.com", null, 0)];
        f.Pages.Ready["https://insize.cn/"] = ("INSIZE", "正文");
        f.Pages.Ready["https://lilai17.com/"] = ("利莱仪器", "正文");
        f.Classifier.Throw = new CitationDomainClassifierException(CitationDomainClassifierException.ProviderConfigInvalid, "x");

        var result = await f.Worker.RunAsync(f.Options, Now);

        Assert.Equal(CitationDomainClassifierException.ProviderConfigInvalid, result.ErrorCode);
        Assert.Single(f.Classifier.Calls);
        Assert.Empty(f.Store.Failures);
        Assert.Empty(f.Store.Saved);
    }

    [Fact]
    public async Task RunPassWaitsForTheLocalTimeAndRunsOncePerDay()
    {
        var early = new Fixture(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero)); // 北京时间 02:00
        Assert.Null(await early.Worker.RunPassAsync());
        Assert.Empty(early.Store.Runs);

        var f = new Fixture();
        f.Configured = false;
        var first = await f.Worker.RunPassAsync();
        Assert.NotNull(first);
        Assert.Equal([new DateOnly(2026, 12, 13)], f.Store.Runs);
        Assert.Equal("completed", f.Store.Finished.Single().Status);
        Assert.Null(await f.Worker.RunPassAsync());
        Assert.Single(f.Store.Runs);

        // 另一实例已登记当天：不运行，也不写结束记录。
        var other = new Fixture { };
        other.Store.StartResult = false;
        Assert.Null(await other.Worker.RunPassAsync());
        Assert.Empty(other.Store.Finished);
    }

    [Fact]
    public async Task MissingMigrationIsSkippedQuietly()
    {
        var f = new Fixture();
        f.Store.StartError = new CollectorStoreException(CitationDomainCandidateRules.SchemaNotMigrated, "x", 503);
        Assert.Null(await f.Worker.RunPassAsync());
        Assert.Null(await f.Worker.RunPassAsync());
        Assert.Empty(f.Store.Finished);
    }

    [Fact]
    public async Task UnexpectedErrorsFinishTheRunAsFailed()
    {
        var f = new Fixture();
        f.Store.CountsError = new InvalidOperationException("boom");
        var result = await f.Worker.RunPassAsync();
        Assert.Equal(("failed", "RUN_FAILED"), (result!.Status, result.ErrorCode));
        Assert.Equal("failed", f.Store.Finished.Single().Status);
    }

    private sealed class Fixture
    {
        internal Fixture(DateTimeOffset? now = null)
        {
            var (research, proxy) = McpStoreProxy.Create<IResearchStore>();
            proxy.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = args => Task.FromResult(
                Configured && (string)args[0]! == "openai-compatible"
                    ? new ResearchProviderConfiguration("openai-compatible", "gpt-test", "https://gateway.example/v1/chat", "secret", false, 60, 1)
                    : (ResearchProviderConfiguration?)null);
            Worker = new CitationDomainClassificationWorker(NullLogger<CitationDomainClassificationWorker>.Instance, Store, new FakeDictionary(),
                Pages, Classifier, research, Microsoft.Extensions.Options.Options.Create(Options), new FixedClock(now ?? Now));
        }

        internal bool Configured { get; set; } = true;
        internal CitationDomainClassificationOptions Options { get; } = new() { Enabled = true };
        internal FakeStore Store { get; } = new();
        internal FakePages Pages { get; } = new();
        internal FakeClassifier Classifier { get; } = new();
        internal CitationDomainClassificationWorker Worker { get; }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeDictionary : ICitationDomainTypeStore
    {
        private static readonly CitationDomainTypeIndex Index = new([
            new("yiwugo.com", true, CitationDomainSiteType.EcommerceB2b, null, null, null),
            new("v.qq.com", true, CitationDomainSiteType.MediaPlatform, null, null, null, CitationWebsiteCategory.Video),
            new("pending.cn", true, CitationDomainSiteType.MediaPlatform, null, null, null)]);

        public Task<CitationDomainTypeIndex> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Index);

        public Task<CitationDomainTypeIndex> LoadWebsiteCategoriesAsync(bool forceRefresh, CancellationToken cancellationToken = default)
            => Task.FromResult(Index);
    }

    internal sealed class FakeStore : ICitationDomainCandidateStore
    {
        public IReadOnlyList<CitationDomainHostCount> Counts { get; set; } = [];
        public Exception? CountsError { get; set; }
        public IReadOnlyList<CitationDomainCandidateState> States { get; set; } = [];
        public IReadOnlyList<CitationDomainQueuedCandidate> Queued { get; set; } = [];
        public Dictionary<string, IReadOnlyList<string>> Titles { get; } = [];
        public bool StartResult { get; set; } = true;
        public Exception? StartError { get; set; }
        public CitationDomainCandidateStatus FailureStatus { get; set; } = CitationDomainCandidateStatus.Queued;
        public List<DateOnly> Runs { get; } = [];
        public List<CitationDomainRunResult> Finished { get; } = [];
        public IReadOnlyList<CitationDomainDiscovered> Discovered { get; private set; } = [];
        public IReadOnlyDictionary<string, string> Supersede { get; private set; } = new Dictionary<string, string>();
        public DateTimeOffset RejectedBefore { get; private set; }
        public Dictionary<string, (CitationDomainSuggestion Suggestion, CitationDomainEvidence Evidence, string Model)> Saved { get; } = [];
        public Dictionary<string, string> Failures { get; } = [];
        public int MaxAttempts { get; private set; }

        public Task<bool> TryStartRunAsync(DateOnly runDate, DateTimeOffset staleBefore, CancellationToken cancellationToken = default)
        {
            if (StartError is not null) throw StartError;
            if (StartResult) Runs.Add(runDate);
            return Task.FromResult(StartResult);
        }

        public Task FinishRunAsync(DateOnly runDate, CitationDomainRunResult result, CancellationToken cancellationToken = default)
        {
            Finished.Add(result);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CitationDomainHostCount>> ReadRecentHostCountsAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
            => CountsError is not null ? throw CountsError : Task.FromResult(Counts);

        public Task<IReadOnlyList<CitationDomainCandidateState>> ReadStatesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(States);

        public Task<CitationDomainSyncResult> SyncAsync(IReadOnlyList<CitationDomainDiscovered> discovered, IReadOnlyDictionary<string, string> supersede,
            DateTimeOffset rejectedBefore, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            (Discovered, Supersede, RejectedBefore) = (discovered, supersede, rejectedBefore);
            return Task.FromResult(new CitationDomainSyncResult(discovered.Count, supersede.Count));
        }

        public Task<IReadOnlyList<CitationDomainQueuedCandidate>> ReadQueuedAsync(int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CitationDomainQueuedCandidate>>(Queued.Take(limit).ToArray());

        public Task<IReadOnlyList<string>> ReadCitedTitlesAsync(string domain, DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(Titles.GetValueOrDefault(domain) ?? []);

        public Task<bool> SaveSuggestionAsync(string domain, CitationDomainSuggestion suggestion, CitationDomainEvidence evidence, string model,
            DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Saved[domain] = (suggestion, evidence, model);
            return Task.FromResult(true);
        }

        public Task<CitationDomainCandidateStatus?> RecordFailureAsync(string domain, string errorCode, CitationDomainEvidence evidence, int maxAttempts,
            DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Failures[domain] = errorCode;
            MaxAttempts = maxAttempts;
            return Task.FromResult<CitationDomainCandidateStatus?>(FailureStatus);
        }
    }

    internal sealed class FakePages : IArticleSourceReader
    {
        public Dictionary<string, (string Title, string Body)> Ready { get; } = [];
        public Dictionary<string, string> Failed { get; } = [];
        public List<string> Requests { get; } = [];

        public Task<ArticleSourceReadResult> ReadAsync(string url, CancellationToken cancellationToken = default)
        {
            Requests.Add(url);
            if (Ready.TryGetValue(url, out var page))
                return Task.FromResult(new ArticleSourceReadResult(url, url, "h", "ready", page.Title, page.Body, null, [url], null, null));
            return Task.FromResult(new ArticleSourceReadResult(url, url, "h", "unreadable", null, null, null, [url],
                Failed.GetValueOrDefault(url, "SOURCE_UNREADABLE"), "x"));
        }
    }

    internal sealed class FakeClassifier : ICitationDomainClassifier
    {
        public Dictionary<string, CitationDomainClassifierOutput?> Outputs { get; } = [];
        public List<string> Calls { get; } = [];
        public Exception? Throw { get; set; }

        public Task<CitationDomainClassifierOutput?> ClassifyAsync(string domain, CitationDomainEvidence evidence, string? existingRuleDomain,
            ResearchProviderConfiguration configuration, CancellationToken cancellationToken = default)
        {
            Calls.Add(domain);
            if (Throw is not null) throw Throw;
            return Task.FromResult(Outputs.GetValueOrDefault(domain));
        }
    }
}
