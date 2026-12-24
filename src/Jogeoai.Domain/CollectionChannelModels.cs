using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>后台可控制的采集来源。</summary>
public enum CollectionChannelSwitch
{
    /// <summary>国内官方接口。</summary>
    [JsonStringEnumMemberName("api")] Api,
    /// <summary>国内原生应用。</summary>
    [JsonStringEnumMemberName("app")] App,
    /// <summary>Cloro 安卓移动网页。</summary>
    [JsonStringEnumMemberName("cloro_android")] CloroAndroid,
    /// <summary>国内大模型网页端（web_collector，网页节点采集；迁移 091，默认关闭）。</summary>
    [JsonStringEnumMemberName("web")] Web,
}

/// <summary>一个采集渠道的全局开关（系统管理员视图）。</summary>
/// <param name="Channel">渠道：api（国内 API 提问，不含经 Cloro 接入的国际模型）、app（App 采集）、cloro_android（Cloro 安卓移动网页）或 web（网页采集：国内大模型网页端，迁移 091）。</param>
/// <param name="DisplayName">中文显示名称。</param>
/// <param name="Description">中文说明，说明该开关覆盖的范围。</param>
/// <param name="Enabled">是否开启：false 表示该渠道对用户隐藏、所有采集入口剔除（不建任务、不扣费）、指标不计（回答记录列表与详情仍可见）。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）；从未有记录时为空（国内 API 与网页采集视同关闭，其余视同开启）。</param>
/// <param name="UpdatedBy">最后修改的系统管理员用户标识；迁移种子行为空。</param>
/// <param name="UpdatedByName">最后修改人的显示名（没有显示名时为邮箱）；用户不存在或从未修改时为空。</param>
/// <param name="AffectedBrands">受该开关影响的活动品牌数，用于关闭前的确认提示：App 与网页采集为启用了以该渠道为主渠道或备用渠道的国内平台的品牌，其余为已启用该渠道目标的品牌（API 渠道不计 Cloro 目标）。</param>
public sealed record CollectionChannelView(CollectionChannelSwitch Channel, string DisplayName, string Description, bool Enabled,
    DateTimeOffset? UpdatedAt, Guid? UpdatedBy, string? UpdatedByName, int AffectedBrands);

/// <summary>当前已迁移的采集渠道开关列表。</summary>
/// <param name="Items">按展示顺序排列：国内 API 提问、App 采集、Cloro 手机 App（安卓）、网页采集（网页采集只在执行迁移 091 后出现）。</param>
public sealed record CollectionChannelListView(IReadOnlyList<CollectionChannelView> Items);

/// <summary>修改一个采集渠道的开关。</summary>
/// <param name="Enabled">true 开启（重新显示并于下一次计划时隙起恢复采集与扣费）；false 关闭（隐藏并停止新采集，已在途的任务按现有流程结束）。</param>
/// <param name="ExpectedUpdatedAt">可选：页面读取时的最后修改时间；与当前值不一致时返回 409 COLLECTION_CHANNEL_CONFLICT，省略则不检查。</param>
/// <param name="Reason">修改原因（可选），最多 500 字符，写入后台审计记录。</param>
public sealed record CollectionChannelUpdateRequest(bool Enabled, DateTimeOffset? ExpectedUpdatedAt = null, string? Reason = null);
