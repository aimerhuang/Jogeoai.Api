namespace Jogeoai.Domain;

/// <summary>
/// 一次时隙或立即采集按模型可见性剔除后的结果：<see cref="Selection"/> 为剔除后的选择（没有命中时与输入是同一个实例）；
/// <see cref="SkipCode"/> 非空表示全部被剔除、本次应跳过；<see cref="NoteCode"/> 非空表示部分模型被剔除、其余照常采集。
/// </summary>
/// <param name="Selection">剔除后的冻结选择。</param>
/// <param name="SkipCode">全部被剔除时的跳过代码（MONITORING_SELECTION_EMPTY）。</param>
/// <param name="SkipMessage">跳过说明。</param>
/// <param name="NoteCode">部分被剔除时的说明代码（MODEL_TARGETS_SKIPPED；有已关闭渠道的目标被剔除时为 CHANNEL_TARGETS_SKIPPED，见 <see cref="CollectionChannelRules.Trim"/>）。</param>
/// <param name="NoteMessage">说明文字。</param>
public sealed record ModelSelectionTrim(CollectionScheduleSelection Selection, string? SkipCode, string? SkipMessage,
    string? NoteCode, string? NoteMessage);

/// <summary>
/// 模型可见性（全系统开关，迁移 057）的纯函数规则。禁用的模型对用户隐藏、所有采集入口自动剔除、指标不计；
/// 品牌已勾选的配置（站点目标、团队默认单元格、提问平台范围）保持原样，写入时把被隐藏的已存条目并回，重新启用即恢复。
/// 禁用集合中没有的引擎（包括目录外的引擎与缺行的模型）都视为启用。
/// </summary>
public static class ModelVisibilityRules
{
    /// <summary>写入试图新启用一个已禁用的模型（站点目标、提问平台范围、团队默认单元格、手动运行只选了禁用模型）：400。</summary>
    public const string DisabledCode = "MODEL_DISABLED";

    /// <summary>全系统停用的原因短语（接在模型名称之后）。</summary>
    public const string DisabledReason = "已在全系统停用";

    /// <summary>迁移 057 未执行时管理接口返回的错误码（503）；其余读取视同全部启用。</summary>
    public const string SchemaNotMigratedCode = "MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED";

    /// <summary>时隙说明码（非错误）：已禁用模型的目标被剔除，其余模型照常采集，时隙状态为 completed。</summary>
    public const string TargetsSkippedCode = "MODEL_TARGETS_SKIPPED";

    /// <summary>管理接口里的模型不在目录中：404。</summary>
    public const string ModelNotFoundCode = "MODEL_NOT_FOUND";

    /// <summary>管理接口带的 expectedUpdatedAt 与当前最后修改时间不一致：409。</summary>
    public const string VersionConflictCode = "MODEL_VISIBILITY_CONFLICT";

    /// <summary>全部被剔除时的跳过代码，与自动监控「无可采集目标」一致。</summary>
    public const string SelectionEmptyCode = "MONITORING_SELECTION_EMPTY";

    /// <summary>空的禁用集合。</summary>
    public static IReadOnlySet<string> NoneDisabled { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>由引擎代码构造禁用集合（规范化为小写、去重）。</summary>
    /// <param name="engines">被禁用的引擎代码。</param>
    public static IReadOnlySet<string> DisabledSet(IEnumerable<string?> engines)
    {
        var set = engines.Select(ModelCatalog.Normalize).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal);
        return set.Count == 0 ? NoneDisabled : set;
    }

    /// <summary>引擎是否已被禁用；<paramref name="disabled"/> 为空或不含该引擎时为 false。</summary>
    /// <param name="disabled">禁用集合。</param>
    /// <param name="engine">引擎代码（忽略首尾空白与大小写）。</param>
    public static bool IsDisabled(IReadOnlySet<string>? disabled, string? engine)
        => disabled is { Count: > 0 } && disabled.Contains(ModelCatalog.Normalize(engine));

    /// <summary>保留可见（未禁用）的条目；没有任何条目被去掉时原样返回同一个列表实例。</summary>
    /// <param name="items">条目。</param>
    /// <param name="engine">取条目的引擎代码。</param>
    /// <param name="disabled">禁用集合。</param>
    public static IReadOnlyList<T> Visible<T>(IReadOnlyList<T> items, Func<T, string?> engine, IReadOnlySet<string>? disabled)
    {
        if (disabled is not { Count: > 0 } || !items.Any(item => IsDisabled(disabled, engine(item)))) return items;
        return items.Where(item => !IsDisabled(disabled, engine(item))).ToArray();
    }

    /// <summary>
    /// 从冻结选择中剔除已禁用模型的目标（规则同 <see cref="MonitoringMatrix.WithoutTargets"/>：all 提问仍为 all，custom 提问的范围只去掉这些目标键）。
    /// 没有命中任何目标时原样返回同一个选择实例，冻结快照与选择哈希逐字节不变。
    /// </summary>
    /// <param name="selection">冻结选择。</param>
    /// <param name="disabled">禁用集合。</param>
    public static CollectionScheduleSelection WithoutDisabled(CollectionScheduleSelection selection, IReadOnlySet<string>? disabled)
        => disabled is not { Count: > 0 } ? selection : MonitoringMatrix.WithoutTargets(selection, t => IsDisabled(disabled, t.Engine));

    /// <summary>
    /// 时隙 / 立即采集的剔除决定：没有命中时选择不变、没有说明；剔除后仍有检测时附 <see cref="TargetsSkippedCode"/> 说明；
    /// 什么都不剩时返回 <see cref="SelectionEmptyCode"/> 跳过（不提交、不预留积分）。剔除必须发生在 Provider 可用性判定之前，
    /// 这样一个已禁用模型的连接问题不会让整个时隙按 TARGET_UNAVAILABLE 跳过。
    /// </summary>
    /// <param name="selection">冻结选择。</param>
    /// <param name="disabled">禁用集合。</param>
    /// <param name="subject">说明里的主语（如「本时隙」）。</param>
    /// <param name="reason">原因短语，默认「已在全系统停用」；只因套餐不含而剔除时为 <see cref="PlanModelRules.NotIncludedReason"/>。</param>
    public static ModelSelectionTrim Trim(CollectionScheduleSelection selection, IReadOnlySet<string>? disabled, string subject = "本时隙",
        string reason = DisabledReason)
    {
        var trimmed = WithoutDisabled(selection, disabled);
        if (ReferenceEquals(trimmed, selection)) return new(selection, null, null, null, null);
        var names = string.Join("、", selection.Targets.Where(t => IsDisabled(disabled, t.Engine))
            .Select(t => ModelCatalog.TryGet(t.Engine)?.DisplayName ?? t.Engine).Distinct(StringComparer.Ordinal));
        if (trimmed.Targets.Count == 0 || trimmed.PromptIds.Count == 0 || MonitoringMatrix.CountChecks(trimmed) == 0)
            return new(selection, SelectionEmptyCode, $"所选模型（{names}）{reason}，{subject}没有可采集的模型，未提交，也未预留积分。", null, null);
        return new(trimmed, null, null, TargetsSkippedCode,
            $"模型（{names}）{reason}，{subject}跳过这些模型（未提交、未预留其积分），其余模型照常采集。");
    }

    /// <summary>
    /// 请求里要新启用、但已被禁用（隐藏）的键：在 <paramref name="hidden"/> 中、且不在保存前已启用的 <paramref name="stored"/> 中。
    /// 原本就启用的隐藏键被旧页面重放时不算新启用。
    /// </summary>
    /// <param name="requested">请求里要启用的键。</param>
    /// <param name="stored">保存前已启用的键；为空表示没有。</param>
    /// <param name="hidden">属于已禁用模型的键。</param>
    public static IReadOnlyList<string> NewlyEnabledHidden(IEnumerable<string> requested, IEnumerable<string>? stored, IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0) return [];
        var before = (stored ?? []).ToHashSet(StringComparer.Ordinal);
        return requested.Where(key => hidden.Contains(key) && !before.Contains(key)).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 范围替换时把隐藏的已存条目并回：结果 = 请求中可见的键 ∪ 已存键中属于已禁用模型的键（不论请求是否带上），按序数排序、去重。
    /// 请求里带上的隐藏键只在已存时保留（新启用由 <see cref="NewlyEnabledHidden"/> 拒绝），因此隐藏条目永远不会被新增或删除。
    /// </summary>
    /// <param name="requested">请求的键。</param>
    /// <param name="stored">保存前的键；为空表示没有。</param>
    /// <param name="hidden">属于已禁用模型的键。</param>
    public static IReadOnlyList<string> MergeHidden(IEnumerable<string> requested, IEnumerable<string>? stored, IReadOnlySet<string> hidden)
    {
        var storedHidden = (stored ?? []).Where(hidden.Contains);
        return requested.Where(key => !hidden.Contains(key)).Concat(storedHidden)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>已禁用模型的中文名称列表（用于错误文案），目录外的引擎用其代码。</summary>
    /// <param name="engines">引擎代码。</param>
    public static string DisplayNames(IEnumerable<string?> engines)
        => string.Join("、", engines.Select(ModelCatalog.Normalize).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal)
            .Select(e => ModelCatalog.TryGet(e)?.DisplayName ?? e));
}
