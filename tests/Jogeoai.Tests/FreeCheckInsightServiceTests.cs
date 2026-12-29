using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>体检解读的生成流程：领取、两次调用、核对、保存与每一种失败。不连数据库、不触网；每个用例结束时核对日志里没有名称、回答和异常消息。</summary>
public sealed class FreeCheckInsightServiceTests : IDisposable
{
    private const string Secret = "secret-detail";
    private static readonly ResearchProviderConfiguration Configuration = new("openai-compatible", "model", "https://llm.test/v1/chat/completions", "key", true, 30, 1);
    private static readonly FreeCheckPortraitDraft Portrait = new([new("保暖受认可", [new("A1", "青山牌冬天很保暖"), new("A1", "编出来的原话")])], [], [], [], []);
    private static readonly FreeCheckNeedDraft[] Table = [new("预算有限", [new("云杉牌", "A2", "预算有限可以选云杉牌"), new("青山牌", "A1", "青山牌冬天很保暖")])];
    private readonly Guid check = Guid.NewGuid();
    private readonly Store store = new();
    private readonly Model model = new();
    private readonly Clock clock = new();
    private readonly AdminUsersSql.CapturingLogger<FreeCheckInsightService> log = new();
    private readonly FreeCheckOptions options = new() { InsightTimeoutSeconds = 90 };
    private readonly IResearchStore research;
    private readonly McpStoreProxy settings;

    public FreeCheckInsightServiceTests()
    {
        (research, settings) = McpStoreProxy.Create<IResearchStore>();
        settings.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = args =>
            Task.FromResult((string)args[0]! == "openai-compatible" ? Configuration : null);
    }

    public void Dispose() => Assert.All(log.Entries, entry =>
        Assert.All(["青山牌", "白鹭牌", "羽绒服", "保暖", Secret, "llm.test"], words => Assert.DoesNotContain(words, entry.Text, StringComparison.Ordinal)));

    [Fact]
    public async Task TheCheckedResultIsSavedWithItsModelAndPrompt()
    {
        Assert.True(await Ensure());
        Assert.Equal([$"begin {TimeSpan.FromSeconds(150)}", "save"], store.Calls);
        var (insight, modelVersion, promptVersion) = store.Saved!.Value;
        Assert.Equal(("说你好的：保暖受认可。", "model-x", "prompt-y"), (insight.Headline, modelVersion, promptVersion));
        Assert.Equal("青山牌冬天很保暖", insight.Praised.Single().Quotes.Single().Text);
        Assert.Equal(["青山牌", "云杉牌"], insight.Needs.Single().Brands);
        Assert.Equal(new FreeCheckInsightBrand("云杉牌", 1), insight.OtherBrands.Single());
        // Both calls get the same cleaned answers and the configured gateway.
        Assert.Equal(2, model.Calls.Count);
        Assert.All(model.Calls, call => Assert.Equal((Configuration, 3), (call.Configuration, call.Record.Answers.Count)));
        var entry = Assert.Single(log.Entries);
        Assert.Equal((LogLevel.Information, 4408), (entry.Level, entry.EventId.Id));
        Assert.Contains($"check={check} attempt=1 model=model-x prompt=prompt-y kept=4 dropped=QUOTE_NOT_FOUND:1 portrait=ok needs=ok", entry.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FreeCheckInsightClaim.Busy, false)]
    [InlineData(FreeCheckInsightClaim.Settled, true)]
    public async Task WhatAnotherInstanceDoesOrHasDoneIsNotDoneAgain(FreeCheckInsightClaim claim, bool settled)
    {
        store.Claim = claim;
        Assert.Equal(settled, await Ensure());
        Assert.Single(store.Calls);
        Assert.Empty(model.Calls);
        Assert.Empty(settings.Calls);
        Assert.Empty(log.Entries);
    }

    // PRD R6.8, R6.10: settled at once, and the model is not called.
    [Theory]
    [InlineData("DISABLED")]
    [InlineData("TOO_FEW_ANSWERS")]
    [InlineData("MODEL_NOT_CONFIGURED")]
    public async Task WithoutTheConditionsThereIsNoInterpretation(string reason)
    {
        if (reason == "DISABLED") options.InsightEnabled = false;
        if (reason == "MODEL_NOT_CONFIGURED") settings.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = args =>
            Task.FromResult((string)args[0]! == "openai-api" ? Configuration with { Credential = " " } : null);
        Assert.True(await Ensure(reason == "TOO_FEW_ANSWERS" ? 1 : 3));
        Assert.Equal($"give up {reason}", store.Calls[^1]);
        Assert.Empty(model.Calls);
        var entry = Assert.Single(log.Entries);
        Assert.Equal((LogLevel.Information, 4409), (entry.Level, entry.EventId.Id));
        Assert.Contains($"code={reason}", entry.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOtherConfiguredProviderIsUsedWhenTheFirstHasNoKey()
    {
        var other = Configuration with { Provider = "openai-api" };
        settings.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = args => Task.FromResult((string)args[0]! == "openai-api" ? other : null);
        Assert.True(await Ensure());
        Assert.Equal(2, model.Calls.Count);
        Assert.All(model.Calls, call => Assert.Same(other, call.Configuration));
    }

    // A part that failed is asked for once more, after a pause and in the same claim. What the first attempt brought is neither lost nor paid for twice.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheFailedPartIsAskedForAgain(bool portraitFails)
    {
        var failures = 1;
        SetFailing(portraitFails, () => failures-- > 0 ? new("MODEL_UNAVAILABLE", new HttpRequestException(Secret)) : null);
        Assert.True(await Ensure());
        Assert.Equal([$"begin {TimeSpan.FromSeconds(150)}", $"renew {TimeSpan.FromSeconds(150)}", "save"], store.Calls);
        Assert.Equal(portraitFails ? ["portrait", "needs", "portrait"] : ["portrait", "needs", "needs"], model.Calls.Select(call => call.Part));
        Assert.Equal([TimeSpan.FromSeconds(20)], clock.Delays);
        Assert.Equal((1, 1), (store.Saved!.Value.Insight.Praised.Count, store.Saved.Value.Insight.Needs.Count));
        Assert.Equal([(LogLevel.Warning, 4409), (LogLevel.Information, 4408)], log.Entries.Select(entry => (entry.Level, entry.EventId.Id)));
        Assert.Contains("attempt=1 code=MODEL_UNAVAILABLE error=HttpRequestException", log.Entries.First().Text, StringComparison.Ordinal);
        Assert.Contains("final=False", log.Entries.First().Text, StringComparison.Ordinal);
        Assert.Contains("attempt=2 model=model-x prompt=prompt-y kept=4 dropped=QUOTE_NOT_FOUND:1 portrait=ok needs=ok", log.Entries.Last().Text, StringComparison.Ordinal);
    }

    // The half is better than nothing: when the other part fails again, when it was refused, and when this is the last attempt of a check another process left behind.
    [Theory]
    [InlineData("MODEL_UNAVAILABLE", 1, 3)]
    [InlineData("MODEL_UNAVAILABLE", 2, 2)]
    [InlineData("MODEL_REJECTED", 1, 2)]
    [InlineData("MODEL_CONFIG_INVALID", 1, 2)]
    public async Task ThePartThatWasWrittenIsSaved(string code, int attempt, int calls)
    {
        foreach (var portraitFails in new[] { true, false })
        {
            (store.Attempt, store.Saved) = (attempt, null);
            model.Calls.Clear();
            log.Entries.Clear();
            SetFailing(portraitFails, () => new(code, new HttpRequestException(Secret)));
            Assert.True(await Ensure());
            Assert.Equal("save", store.Calls[^1]);
            Assert.Equal(calls, model.Calls.Count);
            var insight = store.Saved!.Value.Insight;
            Assert.Equal(portraitFails ? (0, 1) : (1, 0), (insight.Praised.Count, insight.Needs.Count));
            Assert.Contains(portraitFails ? $"portrait={code} needs=ok" : $"portrait=ok needs={code}", log.Entries.Last().Text, StringComparison.Ordinal);
        }
    }

    // Whether another attempt helps is a question of each part, not of the error that comes first.
    [Theory]
    [InlineData("MODEL_REJECTED", "MODEL_UNAVAILABLE", "portrait needs needs")]
    [InlineData("MODEL_UNAVAILABLE", "MODEL_REJECTED", "portrait needs portrait")]
    [InlineData("MODEL_REJECTED", "MODEL_CONFIG_INVALID", "portrait needs")]
    public async Task ARefusedPartIsNotAskedForAgain(string portrait, string needs, string parts)
    {
        model.Portrait = _ => throw new FreeCheckInsightException(portrait);
        model.Needs = _ => throw new FreeCheckInsightException(needs);
        Assert.True(await Ensure());
        Assert.Equal(parts, string.Join(' ', model.Calls.Select(call => call.Part)));
        Assert.Equal($"give up {portrait}", store.Calls[^1]);
    }

    [Fact]
    public async Task AnUnexpectedErrorOfOneCallDoesNotEscape()
    {
        store.Attempt = 2;
        model.Needs = _ => throw new InvalidOperationException(Secret);
        Assert.True(await Ensure());
        Assert.Contains("portrait=ok needs=MODEL_FAILED", log.Entries.Single().Text, StringComparison.Ordinal);
    }

    // A second attempt may help against a busy gateway or a poor answer, not against a wrong key.
    [Theory]
    [InlineData("MODEL_UNAVAILABLE", 1, 2)]
    [InlineData("MODEL_UNAVAILABLE", 2, 1)]
    [InlineData("MODEL_INVALID_OUTPUT", 1, 2)]
    [InlineData("MODEL_CONFIG_INVALID", 1, 1)]
    [InlineData("MODEL_REJECTED", 1, 1)]
    [InlineData("NOTHING_LEFT", 1, 2)]
    [InlineData("NOTHING_LEFT", 2, 1)]
    public async Task AFailureIsTriedOnceMoreWhenThatMayHelp(string code, int attempt, int attempts)
    {
        store.Attempt = attempt;
        model.Portrait = _ => code == "NOTHING_LEFT" ? Task.FromResult(new FreeCheckPortraitDraft([new("保暖", [new("A1", "编出来的原话")])], [], [], [], []))
            : throw new FreeCheckInsightException(code, new HttpRequestException(Secret));
        model.Needs = _ => code == "NOTHING_LEFT" ? Task.FromResult<IReadOnlyList<FreeCheckNeedDraft>>([]) : throw new FreeCheckInsightException(code);
        Assert.True(await Ensure());
        Assert.Equal($"give up {code}", store.Calls[^1]);
        Assert.Equal((attempts + 1, attempts * 2, attempts), (store.Calls.Count, model.Calls.Count, log.Entries.Count));
        Assert.All(log.Entries, entry => Assert.Equal((LogLevel.Warning, 4409), (entry.Level, entry.EventId.Id)));
        for (var index = 0; index < attempts; index++)
            Assert.Contains($"attempt={attempt + index} code={code}", log.Entries.ElementAt(index).Text, StringComparison.Ordinal);
        Assert.Contains("final=True", log.Entries.Last().Text, StringComparison.Ordinal);
        if (code == "NOTHING_LEFT") Assert.Contains("dropped=NO_QUOTE:1,QUOTE_NOT_FOUND:1", log.Entries.Last().Text, StringComparison.Ordinal);
    }

    // Held up for longer than its lease, this instance has been replaced. It must not say "settled": the mail would go out without what the other one is writing.
    [Theory]
    [InlineData("save", true)]
    [InlineData("give up", true)]
    [InlineData("give up", false)]
    [InlineData("renew", true)]
    public async Task AReplacedInstanceLeavesTheCheckToTheOther(string operation, bool enabled)
    {
        store.Refused = operation;
        options.InsightEnabled = enabled;
        if (operation != "save") model.Portrait = _ => throw new FreeCheckInsightException(operation == "renew" ? "MODEL_UNAVAILABLE" : "MODEL_REJECTED");
        if (operation == "give up") model.Needs = _ => throw new FreeCheckInsightException("MODEL_REJECTED");
        Assert.False(await Ensure());
        Assert.StartsWith(operation, store.Calls[^1], StringComparison.Ordinal);
        Assert.Contains("code=REPLACED", log.Entries.Last().Text, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Entries, entry => entry.EventId.Id == 4408);
    }

    // The settings cannot be read, for example: the check is given back at once instead of being blocked until the lease ends.
    [Fact]
    public async Task AnErrorBesideTheModelGivesTheCheckBack()
    {
        settings.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = _ => Task.FromException<ResearchProviderConfiguration?>(new TimeoutException(Secret));
        (store.Failing, store.Failures) = ("release", 1);
        await Assert.ThrowsAsync<TimeoutException>(() => Ensure());
        Assert.Equal([$"release {TimeSpan.FromSeconds(20)} counted", $"release {TimeSpan.FromSeconds(20)} counted"], store.Calls.Skip(1));
        Assert.Empty(model.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AModelThatDoesNotAnswerInTimeIsLeftBehind(bool portraitHangs)
    {
        options.InsightTimeoutSeconds = 1;
        store.Attempt = 2;
        if (portraitHangs) model.Portrait = async token => { await Task.Delay(Timeout.Infinite, token); return Portrait; };
        else model.Needs = async token => { await Task.Delay(Timeout.Infinite, token); return Table; };
        // The other call was finished in time.
        Assert.True(await Ensure().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(portraitHangs ? (0, 1) : (1, 0), (store.Saved!.Value.Insight.Praised.Count, store.Saved.Value.Insight.Needs.Count));
        Assert.Contains(portraitHangs ? "portrait=MODEL_TIMEOUT needs=ok" : "portrait=ok needs=MODEL_TIMEOUT", log.Entries.Single().Text, StringComparison.Ordinal);
    }

    // A gateway that never answers costs two limits and the pause between them, not more.
    [Fact]
    public async Task EveryAttemptHasItsLimit()
    {
        options.InsightTimeoutSeconds = 1;
        model.Needs = async token => { await Task.Delay(Timeout.Infinite, token); return Table; };
        Assert.True(await Ensure().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(["portrait", "needs", "needs"], model.Calls.Select(call => call.Part));
        Assert.Equal((1, 0), (store.Saved!.Value.Insight.Praised.Count, store.Saved.Value.Insight.Needs.Count));
    }

    // One after the other they would take twice as long, and so would the mail.
    [Fact]
    public async Task BothCallsRunAtTheSameTime()
    {
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        async Task<T> Meet<T>(T value)
        {
            if (Interlocked.Increment(ref started) == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return value;
        }
        model.Portrait = _ => Meet(Portrait);
        model.Needs = _ => Meet<IReadOnlyList<FreeCheckNeedDraft>>(Table);
        Assert.True(await Ensure());
        Assert.Equal("save", store.Calls[^1]);
    }

    // The database blinks: what the model has written is not lost for that, also not the half that waits for the second attempt. A database that stays away is the caller's business.
    [Theory]
    [InlineData("save", 2, true)]
    [InlineData("give up", 1, true)]
    [InlineData("renew", 3, true)]
    [InlineData("save", 9, false)]
    public async Task AFailedWriteIsRepeatedBriefly(string operation, int failures, bool succeeds)
    {
        if (operation == "give up")
        {
            store.Attempt = 2;
            model.Portrait = _ => throw new FreeCheckInsightException("MODEL_UNAVAILABLE");
            model.Needs = _ => throw new FreeCheckInsightException("MODEL_UNAVAILABLE");
        }
        var broken = operation == "renew" ? 1 : 0;
        if (operation == "renew") SetFailing(false, () => broken-- > 0 ? new("MODEL_UNAVAILABLE") : null);
        (store.Failing, store.Failures) = (succeeds ? operation : null, failures);
        if (!succeeds)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => Ensure());
            Assert.Equal(4, store.Calls.Count(call => call == "save"));
            Assert.Equal([TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)], clock.Delays.Take(3));
            return;
        }
        Assert.True(await Ensure());
        Assert.Equal(failures + 1, store.Calls.Count(call => call.StartsWith(operation, StringComparison.Ordinal)));
        if (operation == "renew") Assert.Equal((3, "save", 1), (model.Calls.Count, store.Calls[^1], store.Saved!.Value.Insight.Needs.Count));
    }

    // A shutdown costs no attempt, and the next process can start at once: while the model writes, and when the gateway reports it as an error of its own. In the pause the first attempt has already failed.
    [Theory]
    [InlineData("call")]
    [InlineData("second call")]
    [InlineData("pause")]
    [InlineData("error")]
    public async Task AShutdownGivesTheCheckBack(string moment)
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        if (moment.EndsWith("call", StringComparison.Ordinal)) model.Portrait = async token =>
        {
            if (moment == "second call" && calls++ == 0) throw new FreeCheckInsightException("MODEL_UNAVAILABLE");
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return Portrait;
        };
        else model.Portrait = async _ => { if (moment == "error") await stop.CancelAsync(); throw new FreeCheckInsightException("MODEL_UNAVAILABLE"); };
        clock.OnDelay = moment == "pause" ? stop.Cancel : null;
        // Giving it back is repeated like every other write.
        (store.Failing, store.Failures) = ("release", 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ensure(ct: stop.Token)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal($"release {TimeSpan.Zero} {(moment == "pause" ? "counted" : "not counted")}", store.Calls[^1]);
        Assert.Equal(moment == "second call" ? 4 : 3, store.Calls.Count);
        Assert.Equal(moment is "pause" or "second call" ? 1 : 0, log.Entries.Count);
    }

    // One answer to an open question makes no table; the call would only cost money.
    [Fact]
    public async Task TheTableIsNotAskedForWithoutTwoOpenAnswers()
    {
        var result = Result(3);
        result = result with { Prompts = ["青山牌羽绒服怎么样？", .. result.Prompts.Skip(1)] };
        Assert.True(await Service().EnsureAsync(check, result, default));
        Assert.Single(model.Calls);
        Assert.Empty(store.Saved!.Value.Insight.Needs);
        Assert.Contains("needs=skipped", log.Entries.Single().Text, StringComparison.Ordinal);
        // Nor when both attempts bring nothing.
        model.Calls.Clear();
        model.Portrait = _ => Task.FromResult(new FreeCheckPortraitDraft([], [], [], [], []));
        Assert.True(await Service().EnsureAsync(check, result, default));
        Assert.Equal(["portrait", "portrait"], model.Calls.Select(call => call.Part));
    }

    private Task<bool> Ensure(int answers = 3, CancellationToken ct = default) => Service().EnsureAsync(check, Result(answers), ct);

    private FreeCheckInsightService Service() => new(store, research, model, Options.Create(options), log, clock);

    private void SetFailing(bool portrait, Func<FreeCheckInsightException?> failure)
    {
        model.Portrait = _ => portrait && failure() is { } exception ? throw exception : Task.FromResult(Portrait);
        model.Needs = _ => !portrait && failure() is { } exception ? throw exception : Task.FromResult<IReadOnlyList<FreeCheckNeedDraft>>(Table);
    }

    /// <summary>每次等待都立即结束，并记下本来要等多久。</summary>
    private sealed class Clock : TimeProvider
    {
        internal List<TimeSpan> Delays { get; } = [];
        internal Action? OnDelay { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            OnDelay?.Invoke();
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private static FreeCheckResult Result(int answers)
    {
        string[] texts = ["青山牌冬天很保暖，做工扎实。", "预算有限可以选云杉牌，青山牌也行。", "青山牌和白鹭牌都不错。"];
        var cells = Enumerable.Range(0, 3).Select(index => new FreeCheckCell(index, "doubao", "豆包", index < answers ? "done" : "not_collected", true, null, false, 1, "摘要",
            index < answers ? texts[index] : null, null, null)).ToArray();
        return new("ready", "青山牌", "羽绒服", "白鹭牌", ["羽绒服有哪些值得推荐的品牌？", "想买羽绒服，哪个牌子口碑好、值得选？", "青山牌和白鹭牌相比怎么样，哪个更值得选？"], 3, 3, true,
            new(new(2, 0, 2), cells, null, [], answers < 3, 0, 0), [new("doubao", "豆包")], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(30));
    }

    /// <summary>记录调用。写入都要带着当前有效的凭据，而且不随停机取消。</summary>
    private sealed class Store : IFreeCheckInsightStore
    {
        internal int Failures { get; set; }
        /// <summary>只有这种写入会失败；省略时除领取和续期外都会。</summary>
        internal string? Failing { get; set; }
        /// <summary>这种写入发现凭据已经失效。</summary>
        internal string? Refused { get; set; }
        private FreeCheckInsightTicket? issued;
        internal List<string> Calls { get; } = [];
        internal FreeCheckInsightClaim Claim { get; set; } = FreeCheckInsightClaim.Started;
        internal int Attempt { get; set; } = 1;
        internal (FreeCheckInsight Insight, string Model, string Prompt)? Saved { get; set; }

        public Task<(FreeCheckInsightClaim Claim, FreeCheckInsightTicket? Ticket)> TryBeginAsync(Guid checkId, TimeSpan lease, CancellationToken ct)
        {
            Calls.Add($"begin {lease}");
            issued = Claim == FreeCheckInsightClaim.Started ? new(checkId, Attempt, new(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc)) : null;
            return Task.FromResult((Claim, issued));
        }

        public Task<FreeCheckInsightTicket?> TryRenewAsync(FreeCheckInsightTicket ticket, TimeSpan lease, CancellationToken ct)
        {
            Assert.Same(issued, ticket);
            Calls.Add($"renew {lease}");
            if (Failing == "renew" && Failures-- > 0) return Task.FromException<FreeCheckInsightTicket?>(new TimeoutException(Secret));
            issued = Refused == "renew" ? null : ticket with { Attempt = ticket.Attempt + 1, LeaseUntil = ticket.LeaseUntil.AddMinutes(3) };
            return Task.FromResult(issued);
        }

        public Task<bool> SaveAsync(FreeCheckInsightTicket ticket, FreeCheckInsight insight, string modelVersion, string promptVersion, CancellationToken ct)
        {
            Saved = (insight, modelVersion, promptVersion);
            return End(ticket, "save", ct);
        }

        public Task<bool> GiveUpAsync(FreeCheckInsightTicket ticket, string reasonCode, CancellationToken ct) => End(ticket, $"give up {reasonCode}", ct);

        public Task<bool> ReleaseAsync(FreeCheckInsightTicket ticket, TimeSpan retryAfter, bool countAttempt, CancellationToken ct)
            => End(ticket, $"release {retryAfter} {(countAttempt ? "counted" : "not counted")}", ct);

        private Task<bool> End(FreeCheckInsightTicket ticket, string call, CancellationToken ct)
        {
            Assert.Same(issued, ticket);
            Assert.False(ct.CanBeCanceled);
            Calls.Add(call);
            return (Failing is null || call.StartsWith(Failing, StringComparison.Ordinal)) && Failures-- > 0 ? Task.FromException<bool>(new TimeoutException(Secret)) : Task.FromResult(Refused is null || !call.StartsWith(Refused, StringComparison.Ordinal));
        }
    }

    private sealed class Model : IFreeCheckInsightProvider
    {
        internal List<(string Part, FreeCheckInsightRecord Record, ResearchProviderConfiguration Configuration)> Calls { get; } = [];
        internal Func<CancellationToken, Task<FreeCheckPortraitDraft>> Portrait { get; set; } = _ => Task.FromResult(FreeCheckInsightServiceTests.Portrait);
        internal Func<CancellationToken, Task<IReadOnlyList<FreeCheckNeedDraft>>> Needs { get; set; } = _ => Task.FromResult<IReadOnlyList<FreeCheckNeedDraft>>(Table);
        public string ModelVersion => "model-x";
        public string PromptVersion => "prompt-y";

        public Task<FreeCheckPortraitDraft> PortrayAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
        {
            Calls.Add(("portrait", record, configuration));
            return Portrait(ct);
        }

        public Task<IReadOnlyList<FreeCheckNeedDraft>> ListNeedsAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
        {
            Calls.Add(("needs", record, configuration));
            return Needs(ct);
        }
    }
}
