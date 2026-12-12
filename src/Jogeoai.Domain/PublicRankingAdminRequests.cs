namespace Jogeoai.Domain;

/// <summary>后台榜单列表。</summary>
/// <param name="Items">全部榜单，按创建顺序。</param>
public sealed record PublicRankingListView(IReadOnlyList<PublicRankingListItem> Items);

/// <summary>一张榜单的各期列表。</summary>
/// <param name="Items">各期，按统计周倒序（最新的在前）。</param>
public sealed record PublicRankingEditionListView(IReadOnlyList<PublicRankingEditionListItem> Items);

/// <summary>启用或暂停榜单。</summary>
/// <param name="Status">目标状态：<c>active</c> 启用（至少 1 个启用的问题和 2 个品牌），<c>paused</c> 暂停。</param>
/// <param name="ExpectedVersion">榜单当前的版本（<c>ranking.rowVersion</c>）；不一致时返回 409 PUBLIC_RANKING_VERSION_CONFLICT。</param>
public sealed record PublicRankingStatusRequest(string? Status, int? ExpectedVersion);

/// <summary>新增品牌。</summary>
/// <param name="DisplayName">公开显示的文字名，1–60 个字符。</param>
/// <param name="Aliases">别名，每个 1–100 个字符，最多 20 个；为空表示没有别名。</param>
/// <param name="ExpectedVersion">榜单当前的版本（<c>ranking.rowVersion</c>）。</param>
public sealed record PublicRankingBrandCreateRequest(string? DisplayName, IReadOnlyList<string>? Aliases, int? ExpectedVersion);

/// <summary>修改品牌：改显示名、整体替换别名、移出或恢复；为空的字段保持不变。</summary>
/// <param name="DisplayName">新的显示名，1–60 个字符。</param>
/// <param name="Aliases">新的完整别名清单（整体替换），最多 20 个；传空数组表示清空别名。</param>
/// <param name="Status">新的状态：<c>removed</c> 移出（不参与之后各期，词仍被占用），<c>active</c> 恢复。</param>
/// <param name="ExpectedVersion">这个品牌当前的版本（<c>brands[].rowVersion</c>）。</param>
public sealed record PublicRankingBrandUpdateRequest(string? DisplayName, IReadOnlyList<string>? Aliases, string? Status, int? ExpectedVersion);

/// <summary>整体替换排除词。</summary>
/// <param name="Exclusions">新的完整排除词清单，每个 1–100 个字符，最多 100 个；传空数组表示清空。</param>
/// <param name="ExpectedVersion">榜单当前的版本（<c>ranking.rowVersion</c>）。</param>
public sealed record PublicRankingExclusionsRequest(IReadOnlyList<string>? Exclusions, int? ExpectedVersion);

/// <summary>新增问题。</summary>
/// <param name="Content">问题文本，1–500 个字符，单行；与已有问题（含已停用的）重复时返回 409 PUBLIC_RANKING_QUESTION_DUPLICATE。</param>
/// <param name="Category">分类名，1–32 个字符（公开显示）。</param>
/// <param name="IsExample">是否作为公开示例（每张榜单最多 6 个）；不传为否。</param>
/// <param name="ExpectedVersion">榜单当前的版本（<c>ranking.rowVersion</c>）。</param>
public sealed record PublicRankingQuestionCreateRequest(string? Content, string? Category, bool? IsExample, int? ExpectedVersion);

/// <summary>修改问题：改文本、分类、示例标记，或停用、恢复；为空的字段保持不变。</summary>
/// <param name="Content">新的问题文本：停用旧的提问并新建一条，之后各期使用新文本；已采集的各期不受影响。</param>
/// <param name="Category">新的分类名，1–32 个字符。</param>
/// <param name="IsExample">是否作为公开示例。</param>
/// <param name="Status">新的状态：<c>disabled</c> 停用，<c>active</c> 恢复。</param>
/// <param name="ExpectedVersion">这个问题当前的版本（<c>questions[].rowVersion</c>）。</param>
public sealed record PublicRankingQuestionUpdateRequest(string? Content, string? Category, bool? IsExample, string? Status,
    int? ExpectedVersion);

/// <summary>对一期的操作（重新计算、发布、重新采集、放弃）。</summary>
/// <param name="ExpectedVersion">这一期当前的版本（<c>rowVersion</c>）；不一致时返回 409 PUBLIC_RANKING_VERSION_CONFLICT。</param>
public sealed record PublicRankingEditionActionRequest(int? ExpectedVersion);

/// <summary>下线一期。</summary>
/// <param name="ExpectedVersion">这一期当前的版本（<c>rowVersion</c>）。</param>
/// <param name="Reason">下线原因，必填，1–500 个字符；写入审计记录与这一期的下线原因。</param>
public sealed record PublicRankingWithdrawRequest(int? ExpectedVersion, string? Reason);
