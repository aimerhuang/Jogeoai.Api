namespace Jogeoai.Domain;

/// <summary>
/// 套餐包含的采集模型（2026-12-14 用户确认）：体验版（free_trial，含已到期未降级的付费套餐）只含国内大模型，
/// 付费套餐含国内与国外全部大模型。不含的模型按租户叠加到 <see cref="CollectionExclusion"/>：目录不显示、写入不能新启用、
/// 时隙 / 立即采集 / App / 预估都剔除且不预留积分；已保存的配置保留，升级后自动恢复。没有订阅行的租户（系统租户）不受限制。
/// </summary>
public static class PlanModelRules
{
    /// <summary>写入试图新启用当前套餐不含的模型（或手动运行只选了这些模型）：400。</summary>
    public const string NotIncludedCode = "PLAN_MODEL_NOT_INCLUDED";

    /// <summary>错误与时隙说明里的原因短语（接在模型名称之后）。</summary>
    public const string NotIncludedReason = "不在当前套餐内（体验版只含国内大模型）";

    /// <summary>体验版套餐编码。</summary>
    public const string FreeTrialCode = "free_trial";

    /// <summary>国外大模型的引擎代码（目录中 <see cref="ModelGroup.International"/> 分组）。</summary>
    public static IReadOnlySet<string> InternationalEngines { get; } = ModelCatalog.All
        .Where(model => model.Group == ModelGroup.International).Select(model => model.Engine).ToHashSet(StringComparer.Ordinal);

    /// <summary>生效套餐不含的模型；付费套餐或没有订阅行（<paramref name="effectivePlanCode"/> 为空）时为空集合。</summary>
    /// <param name="effectivePlanCode">生效套餐编码（已到期的付费套餐按 free_trial）。</param>
    public static IReadOnlySet<string> ExcludedEngines(string? effectivePlanCode)
        => string.Equals(effectivePlanCode, FreeTrialCode, StringComparison.Ordinal) ? InternationalEngines : ModelVisibilityRules.NoneDisabled;
}
