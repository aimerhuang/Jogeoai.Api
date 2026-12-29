using Jogeoai.Domain;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>公开接口的锁定版（纯函数）。逐项挑出允许公开的内容重新组成，不在完整结果上删字段：以后新增的字段默认不会外泄。</summary>
internal static class SiteCheckLock
{
    /// <summary>完整显示的优先提升条数。</summary>
    internal const int OpenPriorities = 2;

    /// <summary>至少要有的维度数。核对有时会去掉一个维度的全部内容，重新诊断多半还是这样，所以少一个仍算完整，报告里写明是哪一个；少得更多就不算。</summary>
    internal static int MinDimensions => SiteDiagnosisRules.Dimensions.Length;

    /// <summary>是否完整：首页读到了，内容分析没有中断，六个维度最多缺一个。只有完整的诊断才锁定、保存和收费。</summary>
    internal static bool IsComplete(SiteCheckResult? result, SiteDiagnosis? diagnosis) =>
        result is { Reachable: true } && diagnosis is { Note: null } && diagnosis.Dimensions.Count >= MinDimensions;

    /// <summary>锁定版。</summary>
    internal static SiteCheckView Locked(Guid id, SiteCheckResult result, SiteDiagnosis diagnosis)
    {
        var read = result.Pages.Where(page => page.Status == "read").ToArray();
        return new SiteCheckView(id, "done", read.Length, read.Sum(page => page.TextLength ?? 0), SiteDiagnosisRules.Dimensions.Length,
            new SiteCheckResult(result.Url, result.FinalUrl, result.CheckedAt, result.Reachable, 0, 0, 0, [], [], [], null),
            new SiteDiagnosis(diagnosis.Conclusion, null, [],
                [.. diagnosis.Dimensions.Select(dimension => new SiteDimension(dimension.Key, dimension.Title, dimension.Level, string.Empty, [], []) { FactorLevels = dimension.FactorLevels })],
                [.. diagnosis.Priorities.Take(OpenPriorities)], null) { PriorityCount = diagnosis.PriorityCount },
            Locked: true);
    }

    /// <summary>还没有完成（或中途出错）时只公开阶段和计数，不带技术检查。</summary>
    internal static SiteCheckView Progress(SiteCheckView view) => new(view.Id, view.Stage, view.PagesRead, view.TextLength, view.DimensionsAnalyzed, null, null);
}
