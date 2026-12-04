using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 模型可见性（057）质量评审修复的纯函数规则（不访问数据库）：品牌公开保存的隐藏行上限、团队保存与团队预估共用的隐藏单元格上限、
/// 预估阻断项合并，以及提问平台范围并回隐藏键后的大小复核。
/// </summary>
public sealed class ModelVisibilityLimitTests
{
    private static ManagementStore.NormalizedTeamCell Api(string engine = "chatgpt")
        => new("cloro", engine, null, AnswerMode.Fast, MonitoringFrequency.Daily);
    private static ManagementStore.NormalizedTeamCell App(string engine = "doubao")
        => new(AppChannelDefinition.Provider, engine, null, AppChannelDefinition.DefaultAnswerMode, MonitoringFrequency.Weekly);
    private static ManagementStore.NormalizedTeamCell[] Many(int count, Func<ManagementStore.NormalizedTeamCell> cell)
        => Enumerable.Range(0, count).Select(_ => cell()).ToArray();

    [Fact]
    public void BrandSaveCountsKeptHiddenRowsOnlyWhenThereAreAny()
    {
        var max = MonitoringMatrix.MaxTargets;
        Assert.Null(ManagementStore.BrandHiddenLimitError(max, 0));
        Assert.Null(ManagementStore.BrandHiddenLimitError(max - 2, 2));
        var error = ManagementStore.BrandHiddenLimitError(max - 1, 2);
        Assert.Equal(("MONITORING_TOO_LARGE", 400), (error!.Code, error.StatusCode));
        Assert.Contains("含 2 个因模型停用或渠道关闭", error.Message);
        Assert.StartsWith("每日监控", error.Message);
    }

    [Fact]
    public void TeamLimitCountsKeptHiddenCellsWithATeamLevelMessage()
    {
        var max = MonitoringMatrix.MaxTargets;
        // No kept hidden cell: the request's own size is ValidateTeamCells' business, never this rule's.
        Assert.Null(ManagementStore.TeamHiddenLimitError(Many(max + 5, () => Api()), []));
        Assert.Null(ManagementStore.TeamHiddenLimitError(Many(max - 3, () => Api()), Many(3, () => Api("gemini"))));
        var error = ManagementStore.TeamHiddenLimitError(Many(max - 2, () => Api()), Many(3, () => Api("gemini")));
        Assert.Equal(("MONITORING_TOO_LARGE", 400), (error!.Code, error.StatusCode));
        Assert.StartsWith("团队默认监控配置", error.Message);
        Assert.Contains("含 3 个因模型停用或渠道关闭而暂时隐藏、仍保留的单元格", error.Message);
    }

    [Fact]
    public void AppCellsNeverCountOnEitherSideOfTheTeamLimit()
    {
        var max = MonitoringMatrix.MaxTargets;
        // 19 API + 5 App visible, 1 API + 3 App kept hidden: 20 API cells, within the limit.
        Assert.Null(ManagementStore.TeamHiddenLimitError([.. Many(max - 1, () => Api()), .. Many(5, () => App())],
            [Api("gemini"), App("kimi"), App("qwen"), App("deepseek")]));
        // Only App cells kept hidden: nothing hidden to count.
        Assert.Null(ManagementStore.TeamHiddenLimitError(Many(max, () => Api()), [App("kimi")]));
        Assert.NotNull(ManagementStore.TeamHiddenLimitError([.. Many(max, () => Api()), App()], [Api("gemini"), App("kimi")]));
    }

    [Fact]
    public void TeamEstimateReportsTheTeamLimitAsAFirstBlockerWithoutDuplicates()
    {
        IReadOnlyList<string> none = [];
        IReadOnlyList<string> required = ["MONITORING_TARGETS_REQUIRED"];
        IReadOnlyList<string> already = ["MONITORING_TOO_LARGE", "MONITORING_TARGETS_REQUIRED"];
        Assert.Same(required, PromptMonitoringService.WithTeamLimit(required, false));
        Assert.Same(already, PromptMonitoringService.WithTeamLimit(already, true));
        Assert.Equal(["MONITORING_TOO_LARGE"], PromptMonitoringService.WithTeamLimit(none, true));
        Assert.Equal(["MONITORING_TOO_LARGE", "MONITORING_TARGETS_REQUIRED"], PromptMonitoringService.WithTeamLimit(required, true));
    }

    [Fact]
    public void PromptScopeIsRecheckedAfterMergingKeptHiddenKeys()
    {
        var max = PromptMonitoringScale.MaxScopeTargetKeys;
        var visible = Enumerable.Range(0, max).Select(i => $"v{i:D2}").ToArray();
        var hidden = new HashSet<string>(["h1", "h2"], StringComparer.Ordinal);
        // The request alone is at the limit; one kept hidden key takes the merged scope over it: the existing limit error.
        var error = Assert.Throws<CollectorStoreException>(() => PromptMonitoringScale.MergeHiddenKeys(visible, ["h1"], hidden));
        Assert.Equal((PromptMonitoringScale.TargetInvalidCode, 400), (error.Code, error.StatusCode));
        Assert.Equal("AI 平台范围必须为 1–20 个不重复的平台。", error.Message);
        // Within the limit the merge is unchanged: visible ∪ stored hidden, sorted.
        var merged = PromptMonitoringScale.MergeHiddenKeys(visible[..(max - 1)], ["h1", "x"], hidden);
        Assert.Equal(max, merged.Count);
        Assert.Equal("h1", merged[0]);
        // Only stored hidden keys left (every visible key deselected is impossible, but a hidden-only replay is valid).
        Assert.Equal(["h1"], PromptMonitoringScale.MergeHiddenKeys([], ["h1"], hidden));
    }
}
