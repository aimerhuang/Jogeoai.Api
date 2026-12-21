namespace Jogeoai.Domain;

/// <summary>
/// 可见度分析的「监测问题 × 平台」矩阵：同一分析快照下，每个监测问题在每个平台（Provider + 引擎 + 采集模式）上的曝光分与排名。
/// 单元格取值是所选时间范围内单条回答指标（与回答记录列表行同一口径）的平均值，并附逐日的代表回答，用于跳转到回答记录。
/// </summary>
/// <param name="Meta">统一快照元数据。</param>
/// <param name="Summary">矩阵范围内的汇总指标。</param>
/// <param name="Platforms">矩阵列：品牌当前监控目标与范围内有回答的平台的并集，按渠道（App、网页、API）再按引擎排序。</param>
/// <param name="Rows">矩阵行：范围内有回答或正在采集的监测问题，按提问分组（「用户提问」页顺序，「未分组」在最后）再按问题正文排序。</param>
public sealed record PromptMatrixView(AnalyticsMeta Meta, PromptMatrixSummary Summary,
    IReadOnlyList<PromptMatrixPlatform> Platforms, IReadOnlyList<PromptMatrixRow> Rows);

/// <summary>矩阵范围内的汇总指标；与品牌概览使用同一事实集合。</summary>
/// <param name="BrandMentionRate">提及率：提及本品牌的合格回答数 / 合格回答数（同品牌概览）。</param>
/// <param name="FirstPositionRate">首位率：本品牌名次为第 1 的合格回答数 / 合格回答数（同品牌概览）。</param>
/// <param name="Exposure">聚合曝光分（exposure-v2，同品牌概览）。</param>
/// <param name="AverageRanking">平均名次：已提及且可确定名次的回答的单条名次平均值（与单元格同一口径，回答只提及本品牌时记第 1 名）；没有样本时取值为空。</param>
/// <param name="EligibleChecks">合格回答数。</param>
public sealed record PromptMatrixSummary(MetricRatio BrandMentionRate, MetricRatio FirstPositionRate,
    ExposureScore Exposure, MetricMean AverageRanking, long EligibleChecks);

/// <summary>矩阵的一列平台。</summary>
/// <param name="Key">平台身份键 provider|engine|captureMode，与单元格的 PlatformKey 对应。</param>
/// <param name="Provider">接入方。</param>
/// <param name="Engine">回答引擎。</param>
/// <param name="CaptureMode">回答保存的采集模式。</param>
/// <param name="Configured">是否为品牌当前启用的监控目标；为 false 时只是范围内有历史回答。</param>
public sealed record PromptMatrixPlatform(string Key, string Provider, string Engine, string CaptureMode, bool Configured)
{
    /// <summary>采集渠道，由 Provider 推导：app_collector 为 app，web_collector（网页端）与 domestic_collector（旧桌面网页）为 web，其余为 api。</summary>
    public CollectionChannel Channel => MonitoringProviders.Channel(Provider);
}

/// <summary>矩阵的一行监测问题。</summary>
/// <param name="PromptId">监测问题标识。</param>
/// <param name="PromptText">范围内最近一条回答保存的问题正文快照。</param>
/// <param name="GroupId">提问当前所属分组；未分组为空。</param>
/// <param name="GroupName">分组名称；未分组为空。</param>
/// <param name="Cells">与 Platforms 一一对应、顺序相同的单元格。</param>
public sealed record PromptMatrixRow(Guid PromptId, string PromptText, Guid? GroupId, string? GroupName,
    IReadOnlyList<PromptMatrixCell> Cells);

/// <summary>某个监测问题在某个平台上的范围内表现。</summary>
/// <param name="PlatformKey">平台身份键。</param>
/// <param name="State">
/// mentioned：范围内至少一条回答提及本品牌；not_mentioned：有已完成分析的回答但均未提及；pending：有回答但分析尚未完成；
/// running：范围内还没有回答、但当前有该问题在该平台上的采集正在排队或执行；no_data：平台已配置但范围内没有回答；
/// not_configured：平台不是当前启用的监控目标且范围内没有回答。
/// </param>
/// <param name="Exposure">范围内单条回答曝光分（0–100）的平均值；没有可计分回答时为空（例如未配置竞品）。</param>
/// <param name="Ranking">范围内已提及且可确定名次的单条回答名次的平均值；没有时为空。</param>
/// <param name="AnswerCount">范围内回答数。</param>
/// <param name="MentionedCount">其中提及本品牌的回答数。</param>
/// <param name="Running">当前是否有该问题在该平台上的采集正在排队或执行（与范围无关，是此刻的状态）。</param>
/// <param name="Days">有回答的当地日期，按日期倒序；每天给出当天最近一条回答，用于跳转到回答记录。</param>
public sealed record PromptMatrixCell(string PlatformKey, string State, double? Exposure, double? Ranking,
    long AnswerCount, long MentionedCount, bool Running, IReadOnlyList<PromptMatrixDay> Days);

/// <summary>单元格在某个当地日期的代表回答。</summary>
/// <param name="Date">当地日期（品牌时区或请求时区）。</param>
/// <param name="CheckId">当天最近一条回答的检测标识，可在回答记录中打开。</param>
/// <param name="MentionState">该回答的品牌提及状态：mentioned、not_mentioned、unknown 或 not_applicable。</param>
/// <param name="Exposure">该回答的曝光分；不可用时为空。</param>
/// <param name="Ranking">该回答中本品牌的名次；未提及或不可用时为空。</param>
/// <param name="AnswerCount">当天该问题在该平台上的回答数。</param>
public sealed record PromptMatrixDay(DateOnly Date, Guid CheckId, string MentionState, double? Exposure,
    int? Ranking, long AnswerCount);

/// <summary>正在排队或执行的检测，按监测问题与平台计数；不对外序列化。</summary>
/// <param name="PromptId">监测问题标识。</param>
/// <param name="PlatformKey">平台身份键。</param>
public readonly record struct PromptMatrixLiveCheck(Guid PromptId, string PlatformKey);

/// <summary>矩阵列候选（品牌监控目标）；不对外序列化。</summary>
/// <param name="Provider">接入方。</param>
/// <param name="Engine">回答引擎。</param>
/// <param name="CaptureMode">与回答口径对齐后的采集模式。</param>
/// <param name="Enabled">是否启用。</param>
public readonly record struct PromptMatrixTarget(string Provider, string Engine, string CaptureMode, bool Enabled);

/// <summary>「监测问题 × 平台」矩阵的纯函数投影。</summary>
public static class PromptMatrixProjector
{
    private static readonly CollectionChannel[] ChannelOrder = [CollectionChannel.App, CollectionChannel.Web, CollectionChannel.Api];

    /// <summary>
    /// 由回答事实构建矩阵。单元格的曝光分与名次逐条复用 <see cref="DashboardAnalyticsProjector.CheckBrandMetrics"/>（与回答记录列表行一致）再取平均。
    /// </summary>
    /// <param name="meta">快照元数据。</param>
    /// <param name="facts">范围内可在回答记录中打开的回答事实（已排除采集失败与未采集）。</param>
    /// <param name="configuration">快照冻结的主体配置。</param>
    /// <param name="stats">按 Check 的主体统计。</param>
    /// <param name="zone">日界时区。</param>
    /// <param name="targets">品牌监控目标（已按快照筛选）。</param>
    /// <param name="live">正在排队或执行的检测（已按快照筛选）。</param>
    /// <param name="groups">提问当前所属分组。</param>
    public static PromptMatrixView Build(AnalyticsMeta meta, IReadOnlyList<AnalyticsCheckFact> facts,
        SubjectConfiguration configuration, IReadOnlyDictionary<Guid, IReadOnlyDictionary<Guid, SubjectStats>> stats,
        TimeZoneInfo zone, IReadOnlyList<PromptMatrixTarget> targets, IReadOnlyList<PromptMatrixLiveCheck> live,
        IReadOnlyDictionary<Guid, PromptGroupAssignment> groups)
    {
        var brand = configuration.BrandId;
        var metrics = facts.ToDictionary(f => f.CheckId,
            f => DashboardAnalyticsProjector.CheckBrandMetrics(f, configuration, stats.GetValueOrDefault(f.CheckId)));

        // 列：启用的目标 + 有回答的平台；同一平台的多行目标（地区、回答模式）任一启用即为已配置。
        var platforms = new Dictionary<string, PromptMatrixPlatform>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var key = PlatformIdentity.Key(target.Provider, target.Engine, target.CaptureMode);
            if (platforms.TryGetValue(key, out var existing))
            {
                if (target.Enabled && !existing.Configured) platforms[key] = existing with { Configured = true };
            }
            else if (target.Enabled)
                platforms[key] = new PromptMatrixPlatform(key, target.Provider, target.Engine, target.CaptureMode, true);
        }
        foreach (var fact in facts)
        {
            var key = PlatformIdentity.Key(fact.Provider, fact.Engine, fact.CaptureMode);
            if (!platforms.ContainsKey(key))
                platforms[key] = new PromptMatrixPlatform(key, fact.Provider, fact.Engine, fact.CaptureMode, false);
        }
        var columns = platforms.Values
            .OrderBy(p => Array.IndexOf(ChannelOrder, p.Channel) is var i && i < 0 ? ChannelOrder.Length : i)
            .ThenBy(p => p.Engine, StringComparer.Ordinal).ThenBy(p => p.Provider, StringComparer.Ordinal)
            .ThenBy(p => p.CaptureMode, StringComparer.Ordinal)
            .ToArray();

        var running = live.Where(l => platforms.ContainsKey(l.PlatformKey)).ToHashSet();
        var byPrompt = facts.GroupBy(f => f.PromptId).ToDictionary(g => g.Key, g => g.ToArray());
        var promptIds = byPrompt.Keys.Concat(running.Select(l => l.PromptId)).Distinct().ToArray();

        var rows = promptIds.Select(promptId =>
        {
            var promptFacts = byPrompt.GetValueOrDefault(promptId) ?? [];
            var latest = promptFacts.OrderByDescending(f => f.CapturedAt).ThenByDescending(f => f.CheckId).FirstOrDefault();
            var group = groups.GetValueOrDefault(promptId);
            var byPlatform = promptFacts.GroupBy(f => PlatformIdentity.Key(f.Provider, f.Engine, f.CaptureMode))
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var cells = columns.Select(column => Cell(column, byPlatform.GetValueOrDefault(column.Key) ?? [],
                running.Contains(new PromptMatrixLiveCheck(promptId, column.Key)), metrics, brand, zone)).ToArray();
            return (Row: new PromptMatrixRow(promptId, latest?.PromptSnapshot ?? "", group?.GroupId, group?.Name, cells),
                GroupOrder: group?.CreatedAt);
        })
            // 分组顺序与「用户提问」页一致：按分组创建时间，「未分组」在最后；组内按问题正文。
            .OrderBy(r => r.GroupOrder is null).ThenBy(r => r.GroupOrder).ThenBy(r => r.Row.GroupId)
            .ThenBy(r => r.Row.PromptText, StringComparer.Ordinal).ThenBy(r => r.Row.PromptId)
            .Select(r => r.Row).ToArray();

        var ranks = metrics.Values.Select(m => m.Ranking.Value).OfType<double>().ToArray();
        var projection = AnalyticsProjector.Compute(facts, configuration);
        var placement = DashboardAnalyticsProjector.PlacementRates(facts, configuration, stats);
        var summary = new PromptMatrixSummary(projection.Metrics.Visibility, placement.First,
            DashboardAnalyticsProjector.AggregateExposure(facts, configuration, stats),
            MetricMean.Of(ranks.Sum(), ranks.Length), projection.Metrics.EligibleChecks);
        return new PromptMatrixView(meta, summary, columns, rows);
    }

    private static PromptMatrixCell Cell(PromptMatrixPlatform column, IReadOnlyList<AnalyticsCheckFact> facts, bool running,
        IReadOnlyDictionary<Guid, CheckBrandMetrics> metrics, Guid brand, TimeZoneInfo zone)
    {
        if (facts.Count == 0)
            return new PromptMatrixCell(column.Key, running ? "running" : column.Configured ? "no_data" : "not_configured",
                null, null, 0, 0, running, []);
        var states = facts.Select(f => MentionState(f, brand)).ToArray();
        var mentioned = states.LongCount(s => s == "mentioned");
        var state = mentioned > 0 ? "mentioned" : states.Contains("not_mentioned") ? "not_mentioned" : "pending";
        var exposures = facts.Select(f => metrics[f.CheckId].Exposure.Value).OfType<double>().ToArray();
        var ranks = facts.Select(f => metrics[f.CheckId].Ranking.Value).OfType<double>().ToArray();
        var days = facts.Where(f => f.CapturedAt is not null)
            .GroupBy(f => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(f.CapturedAt!.Value, zone).DateTime))
            .OrderByDescending(g => g.Key)
            .Select(g =>
            {
                var pick = g.OrderByDescending(f => f.CapturedAt).ThenByDescending(f => f.CheckId).First();
                var m = metrics[pick.CheckId];
                return new PromptMatrixDay(g.Key, pick.CheckId, MentionState(pick, brand), m.Exposure.Value,
                    m.Ranking.Value is double rank ? (int)rank : null, g.LongCount());
            }).ToArray();
        return new PromptMatrixCell(column.Key, state, exposures.Length == 0 ? null : exposures.Average(),
            ranks.Length == 0 ? null : ranks.Average(), facts.Count, mentioned, running, days);
    }

    /// <summary>与回答记录列表相同的提及状态判定。</summary>
    private static string MentionState(AnalyticsCheckFact fact, Guid brand)
        => fact.Status != "succeeded" || !fact.AnswerPresent ? "not_applicable"
            : fact.AnalysisStatus != "completed" || fact.ConfigurationMissing ? "unknown"
            : fact.MentionedSubjects.Contains(brand) ? "mentioned" : "not_mentioned";
}
