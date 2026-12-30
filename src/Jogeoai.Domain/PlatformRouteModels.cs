using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>国内平台的采集渠道。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlatformRouteChannel>))]
public enum PlatformRouteChannel
{
    /// <summary>手机 App。</summary>
    [JsonStringEnumMemberName("app")]
    App,

    /// <summary>网页端。</summary>
    [JsonStringEnumMemberName("web")]
    Web,
}

/// <summary>主备设置的修改人。</summary>
/// <param name="UserId">系统管理员用户标识。</param>
/// <param name="Name">显示名，没有显示名时为邮箱；用户已删除时为空。</param>
public sealed record PlatformRouteEditor(Guid UserId, string? Name);

/// <summary>一个国内平台的一个渠道此刻的状态。</summary>
/// <param name="Channel">渠道：app 或 web。</param>
/// <param name="Available">新任务此刻能否使用该渠道；不含租户是否开放 App。</param>
/// <param name="UnavailableReason">不可用的原因；同时有多个时按「入口停用、开关关闭、已暂停、没有账号」取第一个，可用时为空。</param>
/// <param name="UnavailableDetail">入口停用的原因码（例如 APP_CONTENT_UNREADABLE）；其他情况为空。</param>
/// <param name="Accounts">已启用的账号数；暂时离线、会自动恢复的也计入，需要人工恢复的和待批准的不计。</param>
public sealed record PlatformRouteChannelView(PlatformRouteChannel Channel, bool Available, PlatformChannelUnavailableReason? UnavailableReason,
    string? UnavailableDetail, int Accounts);

/// <summary>一个国内平台当前的主备设置，以及两个渠道此刻的状态。</summary>
/// <param name="PlatformKey">平台代码，例如 doubao。</param>
/// <param name="DisplayName">平台中文名。</param>
/// <param name="Version">当前版本号；修改时作为 expectedVersion 提交。</param>
/// <param name="Trial">是否试运行；只作标记，不影响采集。</param>
/// <param name="PrimaryChannel">主渠道。</param>
/// <param name="BackupChannel">备用渠道；没有备用时为空。</param>
/// <param name="ChangedAt">这一版的写入时间（UTC）；初始设置为 2000-01-01。</param>
/// <param name="ChangedBy">修改人；初始设置为空。</param>
/// <param name="Channels">两个渠道的状态，固定为 app、web 两项。</param>
public sealed record PlatformRouteView(string PlatformKey, string DisplayName, int Version, bool Trial, PlatformRouteChannel PrimaryChannel,
    PlatformRouteChannel? BackupChannel, DateTimeOffset ChangedAt, PlatformRouteEditor? ChangedBy, IReadOnlyList<PlatformRouteChannelView> Channels);

/// <summary>切换时刻的设置，全部国内平台共用。</summary>
/// <param name="Version">当前版本号；修改时作为 expectedVersion 提交。</param>
/// <param name="SwitchAfterHours">主渠道任务生成后多少小时仍未采到就转备用（1–12）。</param>
/// <param name="ChangedAt">这一版的写入时间（UTC）；初始设置为 2000-01-01。</param>
/// <param name="ChangedBy">修改人；初始设置为空。</param>
public sealed record PlatformRouteSettingsView(int Version, int SwitchAfterHours, DateTimeOffset ChangedAt, PlatformRouteEditor? ChangedBy);

/// <summary>全部国内平台的主备设置与切换时刻。</summary>
/// <param name="Settings">切换时刻。</param>
/// <param name="Platforms">每个国内平台一项，按平台目录顺序。</param>
public sealed record PlatformRouteListView(PlatformRouteSettingsView Settings, IReadOnlyList<PlatformRouteView> Platforms);

/// <summary>修改一个平台的主备设置。</summary>
/// <param name="ExpectedVersion">读取时的版本号；必填。</param>
/// <param name="PrimaryChannel">主渠道；必填。</param>
/// <param name="BackupChannel">备用渠道；必填，null 表示没有备用。</param>
/// <param name="Trial">是否标记为试运行；必填。</param>
public sealed record PlatformRouteUpdateRequest([property: JsonRequired] int ExpectedVersion, [property: JsonRequired] PlatformRouteChannel PrimaryChannel,
    [property: JsonRequired] PlatformRouteChannel? BackupChannel, [property: JsonRequired] bool Trial);

/// <summary>修改切换时刻。</summary>
/// <param name="ExpectedVersion">读取时的版本号；必填。</param>
/// <param name="SwitchAfterHours">主渠道任务生成后多少小时仍未采到就转备用（1–12 的整数）；必填。</param>
public sealed record PlatformRouteSettingsUpdateRequest([property: JsonRequired] int ExpectedVersion, [property: JsonRequired] int SwitchAfterHours);

/// <summary>一个平台的一个渠道近 7 天的指标，按每次采集尝试计算；不含管理员测试运行。比率为 0–1，没有样本时为空。</summary>
/// <param name="Channel">渠道。</param>
/// <param name="Attempts">已有结论的尝试数：采到、失败，或租约到期而没有上报。</param>
/// <param name="Succeeded">采到并被接受的尝试数。</param>
/// <param name="SuccessRate">成功率 = 采到 ÷ 已有结论的尝试数。</param>
/// <param name="CitationJudged">有引用判定的尝试数。</param>
/// <param name="CitationRate">引用合格率 = 合格 ÷ 有引用判定的尝试数。</param>
/// <param name="NoCitations">没有引用来源的尝试数。</param>
/// <param name="BelowMinimum">可用来源不足 80% 的尝试数。</param>
/// <param name="TotalsNotReported">采集端没有上报条数的尝试数：只提交了部分来源而没有展示总数的，按提交的条数判定，合格率可能偏高；
/// 旧版采集端自行判为不合格且没有给出条数的，分不清是无引用还是不足 80%，只计在这里，不计入前两项。</param>
/// <param name="LowCitationAlert">是否提示引用合格率过低：低于 50%，且至少有 10 次引用判定。</param>
/// <param name="DuplicateSends">重复发题次数：同一任务在该渠道已发送（含无法确认是否发出）超过一次的部分。</param>
public sealed record PlatformRouteChannelMetrics(PlatformRouteChannel Channel, long Attempts, long Succeeded, double? SuccessRate, long CitationJudged,
    double? CitationRate, long NoCitations, long BelowMinimum, long TotalsNotReported, bool LowCitationAlert, long DuplicateSends);

/// <summary>使用备用渠道的一种原因。</summary>
/// <param name="Reason">原因：primary_unavailable（生成任务时主渠道不可用）、terminal_failure（主渠道明确失败）、citation_unqualified（引用不合格）、
/// retry_paused（重试次数用尽）、switch_due（到切换时刻）、lease_lost（采集中断）或 web_accounts_exhausted（2026-12-30 之前的旧记录：可用网页账号 3 天内都问过这条提问）。</param>
/// <param name="Count">任务数。</param>
public sealed record PlatformBackupReason(string Reason, long Count);

/// <summary>近 7 天的备用补采。</summary>
/// <param name="Tasks">由备用渠道采集的任务数。</param>
/// <param name="Total">该平台按主备设置生成的任务总数。</param>
/// <param name="Share">备用补采占比；没有任务时为空。</param>
/// <param name="Reasons">各原因的任务数，从多到少；数量为 0 的不列。</param>
public sealed record PlatformBackupMetrics(long Tasks, long Total, double? Share, IReadOnlyList<PlatformBackupReason> Reasons);

/// <summary>一个平台的观察指标；只供参考，不限制主备设置。</summary>
/// <param name="PlatformKey">平台代码。</param>
/// <param name="CapacityBeforeSwitch">按主渠道当前的产能，切换时刻前约可完成的任务数。</param>
/// <param name="MaxRoundTasks">单轮最多的任务数：全部正在监控的品牌在同一轮到期时的合计。</param>
/// <param name="Backup">备用补采。</param>
/// <param name="Channels">两个渠道的指标，固定为 app、web 两项。</param>
public sealed record PlatformRoutePlatformMetrics(string PlatformKey, long CapacityBeforeSwitch, long MaxRoundTasks, PlatformBackupMetrics Backup,
    IReadOnlyList<PlatformRouteChannelMetrics> Channels);

/// <summary>全部国内平台的观察指标。</summary>
/// <param name="WindowDays">统计天数。</param>
/// <param name="Platforms">每个国内平台一项，按平台目录顺序。</param>
public sealed record PlatformRouteMetricsView(int WindowDays, IReadOnlyList<PlatformRoutePlatformMetrics> Platforms);

/// <summary>引用判定明细的查询条件；省略的条件不筛选。</summary>
/// <param name="PlatformKey">平台代码；必填。</param>
/// <param name="Channel">渠道：app 或 web。</param>
/// <param name="Verdict">判定结论：qualified、none 或 below_minimum；省略时只列不合格的。</param>
/// <param name="From">领取时间下限（含）；省略时为 <paramref name="To"/> 之前 7 天。</param>
/// <param name="To">领取时间上限（不含）；省略时为现在。</param>
/// <param name="Cursor">上一页返回的游标。</param>
/// <param name="Limit">每页数量，1–100，默认 50。</param>
public sealed record CitationCheckQueryOptions(string? PlatformKey, string? Channel = null, string? Verdict = null, DateTimeOffset? From = null,
    DateTimeOffset? To = null, string? Cursor = null, int? Limit = null);

/// <summary>引用判定明细里的租户或品牌。</summary>
/// <param name="Id">标识。</param>
/// <param name="Name">名称。</param>
public sealed record CitationCheckOwner(Guid Id, string Name);

/// <summary>引用判定明细的一行：一次采集尝试。不含回答正文。</summary>
/// <param name="TaskId">采集任务标识。</param>
/// <param name="CheckId">检测标识。</param>
/// <param name="Tenant">所属租户。</param>
/// <param name="Site">所属品牌。</param>
/// <param name="PromptId">提问标识。</param>
/// <param name="PromptText">生成任务时的提问原文。</param>
/// <param name="PlatformKey">平台代码。</param>
/// <param name="Channel">执行这次尝试的渠道；转备用后仍能看到主渠道那次。</param>
/// <param name="LeasedAt">领取时间（UTC）。</param>
/// <param name="CitationsDisplayed">平台展示的来源总数；采集端没有上报、也没有读到来源时为空。</param>
/// <param name="CitationsUsable">能拿到可用网址的来源数；采集端没有上报时为空。</param>
/// <param name="Verdict">判定结论；basis 为 collector 且没有展示总数时，below_minimum 也可能是没有引用。</param>
/// <param name="Basis">来源总数的依据；submitted_partial 表示采集端没有上报展示总数，按提交的条数计算。</param>
/// <param name="TransferredToBackup">这次尝试之后任务是否转到了备用渠道。</param>
/// <param name="CheckStatus">检测当前的状态。</param>
public sealed record CitationCheckItem(Guid TaskId, Guid CheckId, CitationCheckOwner Tenant, CitationCheckOwner Site, Guid PromptId, string PromptText,
    string PlatformKey, PlatformRouteChannel Channel, DateTimeOffset LeasedAt, int? CitationsDisplayed, int? CitationsUsable, CitationVerdict Verdict,
    CitationBasis? Basis, bool TransferredToBackup, string CheckStatus);

/// <summary>引用判定明细的一页，按领取时间倒序。</summary>
/// <param name="Items">本页记录。</param>
/// <param name="NextCursor">下一页游标；没有更多时为空。</param>
public sealed record CitationCheckPage(IReadOnlyList<CitationCheckItem> Items, string? NextCursor);
