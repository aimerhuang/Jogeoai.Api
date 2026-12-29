using Jogeoai.Api;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.FreeCheckFakes;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>体检解读（迁移 096 的 free_check_insights）的 SQL 用例，以及从两条真实入库的回答到报告、PDF 的完整过程。只有模型、发信与 PDF 是替身。</summary>
[Collection("FreeCheck SQL")]
public sealed class FreeCheckInsightStoreSqlTests : IAsyncLifetime
{
    private static readonly FreeCheckInput Input = new("青山牌", "羽绒服", "白鹭牌");
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly List<Fixture> created = [];

    public Task InitializeAsync() => Task.CompletedTask;

    // Same as FreeCheckEmailStoreSqlTests: no open mail and no check to archive stays behind for the other cases on this database.
    public async Task DisposeAsync()
    {
        foreach (var fixture in created)
        {
            await new FreeCheckEmailStore(fixture.Pool.Database).FailAsync(fixture.Id, "TEST", default);
            await fixture.ExecAsync("UPDATE free_checks SET site_archived_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);");
        }
    }

    private sealed record Fixture(AppLeaseSqlTests.Pool Pool, FreeCheckInsightStore Store, FreeCheckCreated Order, Guid Id, Guid Run, IOptions<FreeCheckOptions> Options)
    {
        internal FreeCheckReportService Reports { get; } = new(Pool.Database, new AnalyticsQueryStore(Pool.Database, new AnalysisStore(Pool.Database)), Options);

        internal Task ExecAsync(string sql) => Pool.ExecAsync(sql, ("@id", Id.ToString()), ("@run", Run.ToString()));

        internal Task SetAsync(string assignments) => ExecAsync($"UPDATE free_check_insights SET {assignments} WHERE check_id = UUID_TO_BIN(@id);");

        /// <summary>状态、次数、原因码，以及租约和内容是否存在。</summary>
        internal Task<string> StateAsync() => Pool.RowAsync("""
            SELECT status, attempt_count, COALESCE(reason_code, '-'), lease_until IS NOT NULL, insight IS NOT NULL FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);
            """, ("@id", Id.ToString()));

        internal async Task<long> LeaseSecondsAsync() => long.Parse(await Pool.RowAsync(
            "SELECT TIMESTAMPDIFF(SECOND, UTC_TIMESTAMP(6), lease_until) FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);", ("@id", Id.ToString())));

        /// <summary>最近一次领取的凭据。</summary>
        internal FreeCheckInsightTicket Ticket { get; private set; } = null!;

        internal async Task<(FreeCheckInsightClaim Claim, int Attempt)> BeginAsync()
        {
            var (claim, ticket) = await Store.TryBeginAsync(Id, Lease, default);
            Assert.Equal(claim == FreeCheckInsightClaim.Started, ticket is not null);
            if (ticket is not null) Ticket = ticket;
            return (claim, ticket?.Attempt ?? 0);
        }

        /// <summary>收集窗口结束：剩余任务记为未采集，报告就绪。</summary>
        internal async Task FinishAsync()
        {
            await ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE run_id = UUID_TO_BIN(@run);");
            await ExpireAsync(Pool, Run);
        }
    }

    private async Task<Fixture> CreateAsync()
    {
        var pool = new AppLeaseSqlTests.Pool(FreeCheckStoreSqlTests.ConnectionString());
        var options = Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = 10000, SentimentGraceMinutes = 0 });
        var order = await new FreeCheckStore(pool.Database, options, new Mail()).CreateAsync(Input, Contact(), null, default);
        var ids = (await RowsAsync(pool.Cs, "SELECT BIN_TO_UUID(id), BIN_TO_UUID(run_id) FROM free_checks WHERE token_hash = @hash;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))))[0];
        var fixture = new Fixture(pool, new FreeCheckInsightStore(pool.Database), order, Guid.Parse(ids[0]!), Guid.Parse(ids[1]!), options);
        created.Add(fixture);
        return fixture;
    }

    private static FreeCheckInsight Insight(string headline = "认可“保暖”。") => new(headline,
        [new("保暖受认可", [new("doubao", "豆包", 0, "青山牌\U0001F525冬天很保暖")])], [], [], [],
        [new("预算有限", ["青山牌", "云杉牌"])], [new("云杉牌", 2)], 2, [new("写场景", "写清适合谁。", ["豆包", "DeepSeek"])]);

    [FreeCheckMySqlFact]
    public async Task ACheckIsClaimedOnceAndItsResultNeverChangesAgain()
    {
        var f = await CreateAsync();
        Assert.Equal((FreeCheckInsightClaim.Started, 1), await f.BeginAsync());
        Assert.Equal("running|1|-|1|0", await f.StateAsync());
        Assert.InRange(await f.LeaseSecondsAsync(), 115, 120);
        Assert.Equal((FreeCheckInsightClaim.Busy, 0), await f.BeginAsync());

        Assert.True(await f.Store.SaveAsync(f.Ticket, Insight(), "model-x", "prompt-y", default));
        Assert.Equal("ready|1|-|0|1", await f.StateAsync());
        Assert.Equal((FreeCheckInsightClaim.Settled, 0), await f.BeginAsync());
        // A straggler whose lease ran out while the model answered.
        await AssertRefusedAsync(f, f.Ticket);
        Assert.Equal("ready|1|-|0|1", await f.StateAsync());
        Assert.Equal("model-x|prompt-y", await f.Pool.RowAsync("SELECT model_version, prompt_version FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);", ("@id", f.Id.ToString())));
        // Every word comes back as it was, and Chinese is stored readable.
        var json = await f.Pool.RowAsync("SELECT CAST(insight AS CHAR) FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);", ("@id", f.Id.ToString()));
        Assert.Contains("认可“保暖”。", json, StringComparison.Ordinal);
        Assert.Equivalent(Insight(), FreeCheckInsightStore.Read(json), strict: true);
    }

    [FreeCheckMySqlFact]
    public async Task ExactlyOneOfEightInstancesCallsTheModel()
    {
        var f = await CreateAsync();
        async Task<FreeCheckInsightClaim[]> RaceAsync() => [.. (await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => f.BeginAsync())))).Select(result => result.Claim)];
        var first = await RaceAsync();
        Assert.Equal((1, 7), (first.Count(claim => claim == FreeCheckInsightClaim.Started), first.Count(claim => claim == FreeCheckInsightClaim.Busy)));
        // The same when the second attempt is due.
        await f.Store.ReleaseAsync(f.Ticket, TimeSpan.Zero, true, default);
        var second = await RaceAsync();
        Assert.Equal((1, 7), (second.Count(claim => claim == FreeCheckInsightClaim.Started), second.Count(claim => claim == FreeCheckInsightClaim.Busy)));
        Assert.Equal("running|2|-|1|0", await f.StateAsync());
    }

    // PRD R6.9: two attempts in all. A shutdown gives its attempt back.
    [FreeCheckMySqlFact]
    public async Task AFailedAttemptIsRepeatedOnceAfterItsDelay()
    {
        var f = await CreateAsync();
        await f.BeginAsync();
        await f.Store.ReleaseAsync(f.Ticket, TimeSpan.Zero, countAttempt: false, default);
        Assert.Equal("running|0|-|1|0", await f.StateAsync());
        Assert.Equal((FreeCheckInsightClaim.Started, 1), await f.BeginAsync());

        await f.Store.ReleaseAsync(f.Ticket, TimeSpan.FromSeconds(20), countAttempt: true, default);
        Assert.InRange(await f.LeaseSecondsAsync(), 15, 20);
        Assert.Equal((FreeCheckInsightClaim.Busy, 0), await f.BeginAsync());
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6)");
        Assert.Equal((FreeCheckInsightClaim.Started, 2), await f.BeginAsync());
        Assert.True(await f.Store.GiveUpAsync(f.Ticket, "MODEL_TIMEOUT", default));
        Assert.Equal("none|2|MODEL_TIMEOUT|0|0", await f.StateAsync());
        Assert.Equal((FreeCheckInsightClaim.Settled, 0), await f.BeginAsync());
    }

    // The process died: whoever comes after its lease goes on, and a check that kills every process is not tried for ever.
    [FreeCheckMySqlFact]
    public async Task AnAbandonedAttemptIsTakenOverAndTheLastOneEndsTheCheck()
    {
        var f = await CreateAsync();
        await f.BeginAsync();
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND");
        Assert.Equal((FreeCheckInsightClaim.Started, 2), await f.BeginAsync());
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND");
        Assert.Equal((FreeCheckInsightClaim.Settled, 0), await f.BeginAsync());
        Assert.Equal("none|2|INTERRUPTED|0|0", await f.StateAsync());
    }

    // An instance that was held up longer than its lease has been replaced: nothing it writes may touch the attempt of the other one.
    [FreeCheckMySqlFact]
    public async Task OnlyTheClaimInForceCanWrite()
    {
        var f = await CreateAsync();
        await f.BeginAsync();
        var late = f.Ticket;
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND");
        Assert.Equal((FreeCheckInsightClaim.Started, 2), await f.BeginAsync());
        await AssertRefusedAsync(f, late);
        Assert.Equal("running|2|-|1|0", await f.StateAsync());
        Assert.InRange(await f.LeaseSecondsAsync(), 115, 120);
        await f.Store.SaveAsync(f.Ticket, Insight(), "model-x", "prompt-y", default);
        Assert.Equal("ready|2|-|0|1", await f.StateAsync());
    }

    // The second attempt of the same instance: counted, with a full lease of its own, and the first ticket is no longer worth anything.
    [FreeCheckMySqlFact]
    public async Task AClaimCanGoOnToItsNextAttempt()
    {
        var f = await CreateAsync();
        await f.BeginAsync();
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6) + INTERVAL 5 SECOND");
        Assert.Null(await f.Store.TryRenewAsync(f.Ticket, Lease, default));
        await f.SetAsync("lease_until = UTC_TIMESTAMP(6), attempt_count = 0");
        await f.BeginAsync();
        var next = Assert.IsType<FreeCheckInsightTicket>(await f.Store.TryRenewAsync(f.Ticket, Lease * 2, default));
        Assert.Equal((f.Id, 2), (next.CheckId, next.Attempt));
        Assert.Equal("running|2|-|1|0", await f.StateAsync());
        Assert.InRange(await f.LeaseSecondsAsync(), 235, 240);
        await AssertRefusedAsync(f, f.Ticket);
        Assert.True(await f.Store.SaveAsync(next, Insight(), "model-x", "prompt-y", default));
        Assert.Equal("ready|2|-|0|1", await f.StateAsync());
    }

    private static async Task AssertRefusedAsync(Fixture f, FreeCheckInsightTicket ticket)
    {
        Assert.False(await f.Store.SaveAsync(ticket, Insight("迟到的。"), "model-z", "prompt-z", default));
        Assert.False(await f.Store.GiveUpAsync(ticket, "LATE", default));
        Assert.False(await f.Store.ReleaseAsync(ticket, TimeSpan.Zero, countAttempt: false, default));
        Assert.Null(await f.Store.TryRenewAsync(ticket, Lease, default));
    }

    [FreeCheckMySqlFact]
    public async Task TheDatabaseRefusesStatesThatContradictThemselvesAndDeletesWithTheCheck()
    {
        var f = await CreateAsync();
        await f.BeginAsync();
        foreach (var assignments in new[] { "status = 'done'", "status = 'ready', lease_until = NULL", "status = 'none', lease_until = NULL", "lease_until = NULL", "reason_code = 'X'", "insight = '{}'" })
            Assert.Equal(3819, (await Assert.ThrowsAsync<MySqlException>(() => f.SetAsync(assignments))).Number);
        Assert.Equal("CASCADE", await f.Pool.RowAsync("""
            SELECT delete_rule FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE() AND constraint_name = 'fk_free_check_insights_check';
            """));
    }

    // PRD R6.10: what the page needs to decide whether to go on waiting.
    [FreeCheckMySqlFact]
    public async Task TheReportSaysWhetherAnInterpretationIsStillComing()
    {
        var f = await CreateAsync();
        async Task<string?> StatusAsync()
        {
            var (guest, member) = (await f.Reports.GetAsync(f.Order.Token, false, default), await f.Reports.GetAsync(f.Order.Token, true, default));
            Assert.Equal(guest.InsightStatus, member.InsightStatus);
            Assert.Equal(guest.InsightStatus == "ready", guest.Insight is not null);
            Assert.Equivalent(guest.Insight, member.Insight, strict: true);
            return guest.InsightStatus;
        }
        // Not before the report itself, and not when no answer can be interpreted: the mail job does not even ask the model then.
        Assert.Null(await StatusAsync());
        await f.FinishAsync();
        Assert.Equal("none", await StatusAsync());

        f = await CreateAsync();
        await CollectAsync(f, "doubao", "青山牌冬天很保暖。");
        await CollectAsync(f, "deepseek", "青山牌的门店多。");
        await f.FinishAsync();
        Assert.True(await new AnalysisStore(f.Pool.Database).ProcessPendingAsync("free-check-insight", 100) > 0);
        Assert.Equal("pending", await StatusAsync());
        f.Options.Value.InsightEnabled = false;
        Assert.Equal("none", await StatusAsync());
        f.Options.Value.InsightEnabled = true;
        // A page does not wait for ever, for example because the mail settings are gone.
        await f.ExecAsync("UPDATE free_checks SET ready_at = UTC_TIMESTAMP(6) - INTERVAL 31 MINUTE WHERE id = UUID_TO_BIN(@id);");
        Assert.Equal("none", await StatusAsync());
        await f.ExecAsync("UPDATE free_checks SET ready_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@id);");
        await f.BeginAsync();
        Assert.Equal("pending", await StatusAsync());
        await f.Store.SaveAsync(f.Ticket, Insight(), "model-x", "prompt-y", default);
        Assert.Equal("ready", await StatusAsync());
        // Something else in the column costs the interpretation, not the report.
        await f.SetAsync("insight = '[1]'");
        Assert.Equal("none", await StatusAsync());
        await f.SetAsync("status = 'none', insight = NULL, reason_code = 'MODEL_TIMEOUT'");
        Assert.Equal("none", await StatusAsync());

        // Once the mail has ended nobody writes one any more. While it is being sent the page still says so.
        await f.ExecAsync("DELETE FROM free_check_insights WHERE check_id = UUID_TO_BIN(@id);");
        Assert.Equal("pending", await StatusAsync());
        var mails = new FreeCheckEmailStore(f.Pool.Database);
        await f.ExecAsync("UPDATE free_check_emails SET next_attempt_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE check_id = UUID_TO_BIN(@id);");
        Assert.NotNull(await mails.TryClaimAsync(f.Id, Lease, default));
        Assert.Equal("pending", await StatusAsync());
        await mails.FailAsync(f.Id, "FREE_CHECK_NOT_FOUND", default);
        Assert.Equal("none", await StatusAsync());
        // A check from before this migration has no email row.
        await f.ExecAsync("DELETE FROM free_check_emails WHERE check_id = UUID_TO_BIN(@id);");
        Assert.Equal("none", await StatusAsync());
    }

    // AC12: nobody opens the page; two answers come in, the interpretation is written once, and page and PDF show the same.
    [FreeCheckMySqlFact]
    public async Task TheMailJobWritesTheInterpretationThatPageAndPdfShow()
    {
        var f = await CreateAsync();
        await CollectAsync(f, "doubao", "先看青山牌。\n**青山牌**\n冬天很保暖，做工扎实。\n白鹭牌设计轻便。");
        await CollectAsync(f, "deepseek", "青山牌的门店多，预算有限可以看云杉牌。");
        await f.FinishAsync();
        Assert.True(await new AnalysisStore(f.Pool.Database).ProcessPendingAsync("free-check-insight", 100) > 0);
        var model = new Model();
        var (research, settings) = McpStoreProxy.Create<IResearchStore>();
        settings.Handlers[nameof(IResearchStore.GetProviderConfigurationAsync)] = _ =>
            Task.FromResult<ResearchProviderConfiguration?>(new("openai-compatible", "model", "https://llm.test/v1/chat/completions", "key", true, 30, 1));
        var insights = new FreeCheckInsightService(f.Store, research, model, f.Options, NullLogger<FreeCheckInsightService>.Instance);
        var (mail, renderer) = (new Mail(), new Renderer());
        var job = new FreeCheckEmailService(new FreeCheckEmailStore(f.Pool.Database), f.Reports, insights, renderer, mail,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<FreeCheckEmailService>.Instance);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await f.ExecAsync("""
                UPDATE free_check_emails SET next_attempt_at = IF(check_id = UUID_TO_BIN(@id), UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, GREATEST(next_attempt_at, UTC_TIMESTAMP(6) + INTERVAL 1 DAY))
                WHERE status = 'waiting';
                """);
            await job.RunCycleAsync(default);
        }

        Assert.Single(mail.Sent);
        Assert.Equal((1, 1), (model.Portraits, model.Tables));
        // Cleaned, numbered and with the analysis of the product; the category answers of both platforms are open questions.
        Assert.Equal([("A1", "doubao", true, true), ("A2", "deepseek", true, false)],
            model.Record!.Answers.Select(answer => (answer.Id, answer.Engine, answer.BrandMentioned == true, answer.CompetitorMentioned == true)));
        Assert.Equal("先看青山牌。\n青山牌\n冬天很保暖，做工扎实。\n白鹭牌设计轻便。", model.Record.Answers[0].Text);
        Assert.Equal("ready|1|-|0|1", await f.StateAsync());
        var page = await f.Reports.GetAsync(f.Order.Token, false, default);
        var printed = Assert.Single(renderer.Results);
        Assert.False(printed.Unlocked);
        Assert.Equal("ready", page.InsightStatus);
        Assert.Equivalent(page.Insight, printed.Insight, strict: true);
        Assert.Equal(["冬天很保暖，做工扎实"], page.Insight!.Praised.Single().Quotes.Select(quote => quote.Text));
        Assert.Equal(["云杉牌"], page.Insight.Needs.Single().Brands);
        Assert.Equal([new("云杉牌", 1)], page.Insight.OtherBrands);
        // The interpretation is not a way around the registration: quotes are short, the answers themselves stay hidden.
        Assert.All(page.Report!.Matrix, cell => Assert.Null(cell.Answer));
    }

    private static async Task CollectAsync(Fixture f, string platform, string answer)
    {
        var (node, _) = await f.Pool.NodeAsync("free-check-insight");
        var binding = await f.Pool.BindAsync(node, "AI_Apps_4KB", platform);
        await f.Pool.AgePlatformAsync(platform, 600);
        // First among this tenant's rank-one tasks, whatever other cases left in the queue.
        await f.Pool.ExecAsync("UPDATE collector_tasks SET created_at = '1998-01-01' WHERE run_id = UUID_TO_BIN(@run) AND platform_code = @platform AND question_snapshot = @question;",
            ("@run", f.Run.ToString()), ("@platform", platform), ("@question", FreeCheckRules.Prompts(Input)[0]));
        var store = f.Pool.Store(FreeCheckDefinition.TenantId);
        var task = Assert.IsType<AppLeasedTask>((await store.LeaseAsync(new AppLeaseCommand(node, binding, 90))).Task);
        Assert.Equal((f.Run, platform), (task.RunId, task.PlatformCode));
        var result = await store.SubmitResultAsync(Result(node, task, answer: answer, citations: [new("产品参考", "测试来源", "https://example.test/detail", "cited")]));
        Assert.Equal(CollectorResultDisposition.Accepted, result.Disposition);
    }

    private sealed class Renderer : IFreeCheckPdfRenderer
    {
        internal List<FreeCheckResult> Results { get; } = [];

        public byte[] Render(FreeCheckResult result, string reportUrl)
        {
            Results.Add(result);
            return [1];
        }
    }

    private sealed class Model : IFreeCheckInsightProvider
    {
        internal int Portraits { get; private set; }
        internal int Tables { get; private set; }
        internal FreeCheckInsightRecord? Record { get; private set; }
        public string ModelVersion => "model-x";
        public string PromptVersion => "prompt-y";

        public Task<FreeCheckPortraitDraft> PortrayAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
        {
            (Portraits, Record) = (Portraits + 1, record);
            return Task.FromResult(new FreeCheckPortraitDraft(
                [new("保暖受认可", [new("A1", "冬天很保暖，做工扎实。"), new("A2", "编出来的原话")])], [], [new("轻便", [new("A1", "白鹭牌设计轻便。")])], [], []));
        }

        public Task<IReadOnlyList<FreeCheckNeedDraft>> ListNeedsAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
        {
            Tables++;
            return Task.FromResult<IReadOnlyList<FreeCheckNeedDraft>>([new("预算有限", [new("云杉牌", "A2", "预算有限可以看云杉牌")])]);
        }
    }
}
