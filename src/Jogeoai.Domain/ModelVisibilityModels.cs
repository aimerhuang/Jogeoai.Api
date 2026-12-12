namespace Jogeoai.Domain;

/// <summary>一个采集模型的全系统可见性（系统管理员视图）。</summary>
/// <param name="Engine">引擎代码，如 doubao、ernie、chatgpt；一个开关同时作用于该模型的 API、网页与 App 全部渠道。</param>
/// <param name="DisplayName">中文显示名称。</param>
/// <param name="Group">分组：domestic（国内）或 international（国际）。</param>
/// <param name="Order">展示顺序（从 1 开始，国内在前）。</param>
/// <param name="Enabled">是否启用：false 表示对用户隐藏、所有采集入口剔除、指标不计（回答记录列表与详情仍可见）。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；从未有记录时为空（视同启用）。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；迁移种子行为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；用户不存在或从未修改时为空。</param>
/// <param name="AffectedBrands">已启用该模型目标的活动品牌数（任一渠道），用于禁用前的确认提示。</param>
public sealed record ModelVisibilityView(string Engine, string DisplayName, ModelGroup Group, int Order, bool Enabled,
    DateTimeOffset? UpdatedAt, Guid? UpdatedBy, string? UpdatedByName, int AffectedBrands);

/// <summary>全部 13 个采集模型的可见性列表。</summary>
/// <param name="Items">按展示顺序排列的模型；国内 7 个在前，国际 6 个在后。</param>
public sealed record ModelVisibilityListView(IReadOnlyList<ModelVisibilityView> Items);

/// <summary>修改一个模型的可见性。</summary>
/// <param name="Enabled">true 启用（重新在全系统显示并于下一次计划时隙起恢复采集）；false 禁用（隐藏并停止新采集，已在途的任务按现有流程结束）。</param>
/// <param name="ExpectedUpdatedAt">可选：页面读取时的最后修改时间；与当前值不一致时返回 409 MODEL_VISIBILITY_CONFLICT，省略则不检查。</param>
/// <param name="Reason">修改原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record ModelVisibilityUpdateRequest(bool Enabled, DateTimeOffset? ExpectedUpdatedAt = null, string? Reason = null);
