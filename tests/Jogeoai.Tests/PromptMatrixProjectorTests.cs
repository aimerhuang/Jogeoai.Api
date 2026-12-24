using Jogeoai.Domain;

namespace Jogeoai.Tests;

public sealed class PromptMatrixProjectorTests
{
    private static readonly Guid Brand = Guid.NewGuid();
    private static readonly Guid Rival = Guid.NewGuid();
    private static readonly SubjectConfiguration Configuration = new(Brand, 1,
        [new AnalysisSubject(Brand, "brand", "Acme"), new AnalysisSubject(Rival, "competitor", "Rival")], [], true);
    private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    private static AnalyticsCheckFact Fact(Guid prompt, string provider, string engine, string captureMode,
        DateTimeOffset capturedAt, IReadOnlyList<Guid> mentioned, string analysis = "completed", string text = "问题")
        => new(Guid.NewGuid(), Guid.NewGuid(), prompt, null, null, 1, capturedAt, "succeeded", true, analysis,
            false, false, false, mentioned, provider, engine, "CN", "zh-CN", captureMode, "observed_surface", [], null,
            PromptSnapshot: text);

    private static Dictionary<Guid, IReadOnlyDictionary<Guid, SubjectStats>> Stats(
        params (AnalyticsCheckFact Fact, (Guid Subject, int Offset)[] Offsets)[] values)
        => values.ToDictionary(v => v.Fact.CheckId,
            v => (IReadOnlyDictionary<Guid, SubjectStats>)v.Offsets.ToDictionary(o => o.Subject, o => new SubjectStats(o.Offset, 1)));

    [Fact]
    public void Build_AveragesSingleAnswerMetricsPerCellAndKeepsLatestAnswerPerLocalDay()
    {
        var prompt = Guid.NewGuid();
        // 北京时间 12/11 23:30 与 12/12 00:30 分属两个当地日期；12/12 当天两条取较晚的一条。
        var first = Fact(prompt, "app_collector", "doubao", "app", new DateTimeOffset(2026, 12, 11, 15, 30, 0, TimeSpan.Zero),
            [Brand, Rival]);
        var second = Fact(prompt, "app_collector", "doubao", "app", new DateTimeOffset(2026, 12, 11, 16, 30, 0, TimeSpan.Zero),
            [Brand, Rival]);
        var third = Fact(prompt, "app_collector", "doubao", "app", new DateTimeOffset(2026, 12, 12, 2, 0, 0, TimeSpan.Zero),
            [Rival], text: "最新问题");
        var stats = Stats((first, [(Brand, 1), (Rival, 9)]), (second, [(Rival, 1), (Brand, 9)]), (third, [(Rival, 1)]));

        var view = PromptMatrixProjector.Build(null!, [first, second, third], Configuration, stats, Shanghai,
            [new PromptMatrixTarget("doubao", true)], [],
            new Dictionary<Guid, PromptGroupAssignment>());

        var row = Assert.Single(view.Rows);
        Assert.Equal("最新问题", row.PromptText);
        var cell = Assert.Single(row.Cells);
        Assert.Equal("mentioned", cell.State);
        Assert.Equal(3, cell.AnswerCount);
        Assert.Equal(2, cell.MentionedCount);
        // 名次只计提及本品牌的回答：(1 + 2) / 2。
        Assert.Equal(1.5, cell.Ranking);
        var exposures = new[] { first, second, third }.Select(f =>
            DashboardAnalyticsProjector.CheckBrandMetrics(f, Configuration, stats[f.CheckId]).Exposure.Value!.Value);
        Assert.Equal(exposures.Average(), cell.Exposure!.Value, 6);
        Assert.Equal([new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 11)], cell.Days.Select(d => d.Date));
        Assert.Equal(third.CheckId, cell.Days[0].CheckId);
        Assert.Equal(2, cell.Days[0].AnswerCount);
        Assert.Equal("not_mentioned", cell.Days[0].MentionState);
        Assert.Null(cell.Days[0].Ranking);
        Assert.Equal(first.CheckId, cell.Days[1].CheckId);
        Assert.Equal(1, cell.Days[1].Ranking);
        Assert.Equal(1.5, view.Summary.AverageRanking.Value);
        Assert.Equal(MetricRatio.Of(2, 3), view.Summary.BrandMentionRate);
    }

    [Fact]
    public void Build_ColumnsUnionEnabledTargetsAndAnsweredPlatformsAndMarksEmptyCells()
    {
        var answered = Guid.NewGuid();
        var runningOnly = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 12, 2, 0, 0, TimeSpan.Zero);
        var api = Fact(answered, "deepseek_api", "deepseek", "api", at, [], analysis: "pending");
        var history = Fact(answered, "cloro", "chatgpt", "scraped", at, [Rival]);

        var view = PromptMatrixProjector.Build(null!, [api, history], Configuration,
            Stats((api, []), (history, [(Rival, 1)])), Shanghai,
            [
                new PromptMatrixTarget("chatgpt", false),
                new PromptMatrixTarget("deepseek", false),
                new PromptMatrixTarget("deepseek", true),
                new PromptMatrixTarget("doubao", true),
            ],
            [new PromptMatrixLiveCheck(runningOnly, "doubao"), new PromptMatrixLiveCheck(answered, "unknown")],
            new Dictionary<Guid, PromptGroupAssignment>());

        // 目录顺序（design 9.5）；停用的平台只因有历史回答才成为列，且标为未配置；同一平台任一目标启用即为已配置。
        Assert.Equal(["doubao", "deepseek", "chatgpt"], view.Platforms.Select(p => p.PlatformKey));
        Assert.Equal(["豆包", "DeepSeek", "ChatGPT"], view.Platforms.Select(p => p.DisplayName));
        Assert.Equal([true, true, false], view.Platforms.Select(p => p.Configured));

        var answeredRow = view.Rows.Single(r => r.PromptId == answered);
        Assert.Equal(["no_data", "pending", "not_mentioned"], answeredRow.Cells.Select(c => c.State));
        Assert.All(answeredRow.Cells, c => Assert.False(c.Running));
        var runningRow = view.Rows.Single(r => r.PromptId == runningOnly);
        Assert.Equal(["running", "no_data", "not_configured"], runningRow.Cells.Select(c => c.State));
        Assert.True(runningRow.Cells[0].Running);
    }

    // PRD 3.3 / AC2: App, web, API and old desktop answers of one platform are one column; a platform that left the catalog is last.
    [Fact]
    public void Build_MergesEveryChannelOfAPlatformIntoOneColumn()
    {
        var prompt = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 12, 2, 0, 0, TimeSpan.Zero);
        AnalyticsCheckFact[] facts =
        [
            Fact(prompt, "app_collector", "qwen", "app", at, [Brand]), Fact(prompt, "web_collector", "qwen", "scraped", at.AddMinutes(1), []),
            Fact(prompt, "packy_qwen", "qwen", "api", at.AddMinutes(2), []), Fact(prompt, "domestic_collector", "qwen", "scraped", at.AddMinutes(3), []),
            Fact(prompt, "retired", "old-engine", "scraped", at, []), Fact(prompt, "cloro", "gemini", "scraped", at, []),
        ];
        var view = PromptMatrixProjector.Build(null!, facts, Configuration, Stats([.. facts.Select(f => (f, new (Guid, int)[] { (Brand, 1) }))]),
            Shanghai, [new PromptMatrixTarget("qwen", true)], [], new Dictionary<Guid, PromptGroupAssignment>());

        Assert.Equal([("qwen", true), ("gemini", false), ("old-engine", false)], view.Platforms.Select(p => (p.PlatformKey, p.Configured)));
        var cells = Assert.Single(view.Rows).Cells;
        Assert.Equal([4L, 1L, 1L], cells.Select(c => c.AnswerCount));
        Assert.Equal(("mentioned", 1L), (cells[0].State, cells[0].MentionedCount));
    }

    [Fact]
    public void Build_OrdersRowsByGroupCreationWithUngroupedLast()
    {
        var at = new DateTimeOffset(2026, 12, 12, 2, 0, 0, TimeSpan.Zero);
        var ungrouped = Fact(Guid.NewGuid(), "cloro", "chatgpt", "scraped", at, [], text: "A");
        var late = Fact(Guid.NewGuid(), "cloro", "chatgpt", "scraped", at, [], text: "B");
        var early = Fact(Guid.NewGuid(), "cloro", "chatgpt", "scraped", at, [], text: "C");
        var groups = new Dictionary<Guid, PromptGroupAssignment>
        {
            [late.PromptId] = new(Guid.NewGuid(), "后建", at),
            [early.PromptId] = new(Guid.NewGuid(), "先建", at.AddDays(-1)),
            [ungrouped.PromptId] = new(null, null, null),
        };

        var view = PromptMatrixProjector.Build(null!, [ungrouped, late, early], Configuration,
            Stats((ungrouped, []), (late, []), (early, [])), Shanghai, [], [], groups);

        Assert.Equal(["C", "B", "A"], view.Rows.Select(r => r.PromptText));
        Assert.Equal(["先建", "后建", null], view.Rows.Select(r => r.GroupName));
    }
}
