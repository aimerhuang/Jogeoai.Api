using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>任务当前使用的渠道在主备设置里的角色（collector_tasks.route_role）。</summary>
public enum PlatformRouteRole
{
    /// <summary>主渠道。</summary>
    [JsonStringEnumMemberName("primary")]
    Primary,

    /// <summary>备用渠道。</summary>
    [JsonStringEnumMemberName("backup")]
    Backup,
}

/// <summary>某平台的某个渠道不可用的原因；同时有多个时取声明顺序里的第一个。</summary>
public enum PlatformChannelUnavailableReason
{
    /// <summary>入口已停用。</summary>
    [JsonStringEnumMemberName("entry_disabled")]
    EntryDisabled,

    /// <summary>采集方式的全局开关已关闭。</summary>
    [JsonStringEnumMemberName("switch_off")]
    SwitchOff,

    /// <summary>该平台在这个渠道上已暂停。</summary>
    [JsonStringEnumMemberName("paused")]
    Paused,

    /// <summary>没有已启用的账号。</summary>
    [JsonStringEnumMemberName("no_account")]
    NoAccount,
}

/// <summary>一个国内平台的一版主备设置（platform_collection_routes 的一行）。</summary>
/// <param name="Platform">平台代码。</param>
/// <param name="Version">版本号，从 1 起递增。</param>
/// <param name="Primary">主渠道。</param>
/// <param name="Backup">备用渠道；没有备用时为空。</param>
/// <param name="Trial">是否试运行。</param>
/// <param name="ChangedAt">写入时间（UTC）。</param>
public sealed record PlatformRoute(string Platform, int Version, CycleChannel Primary, CycleChannel? Backup, bool Trial, DateTimeOffset ChangedAt);

/// <summary>一版切换设置（platform_collection_settings 的一行）。</summary>
/// <param name="Version">版本号，从 1 起递增。</param>
/// <param name="SwitchAfterHours">主渠道任务生成后多少小时仍未采到就转备用（1–12）。</param>
/// <param name="ChangedAt">写入时间（UTC）。</param>
public sealed record PlatformRouteSettings(int Version, int SwitchAfterHours, DateTimeOffset ChangedAt);

/// <summary>某平台的某个渠道此刻的状态（不含租户是否开放 App，那是租户条件）。</summary>
/// <param name="EntryEnabled">入口是否启用。</param>
/// <param name="SwitchOn">采集方式的全局开关是否打开。</param>
/// <param name="Paused">该平台在这个渠道上是否已暂停。</param>
/// <param name="EnabledAccounts">已启用的账号数（<see cref="PlatformRouteRules.IsEnabledAccount"/>）。</param>
public sealed record PlatformChannelState(bool EntryEnabled, bool SwitchOn, bool Paused, int EnabledAccounts)
{
    /// <summary>不可用的原因；可用时为空。</summary>
    public PlatformChannelUnavailableReason? UnavailableReason
        => !EntryEnabled ? PlatformChannelUnavailableReason.EntryDisabled
            : !SwitchOn ? PlatformChannelUnavailableReason.SwitchOff
            : Paused ? PlatformChannelUnavailableReason.Paused
            : EnabledAccounts < 1 ? PlatformChannelUnavailableReason.NoAccount
            : null;

    /// <summary>是否可用。</summary>
    public bool Available => UnavailableReason is null;
}

/// <summary>一个平台在一个时隙里的主备解析结果；同一时隙内该平台的全部提问共用。</summary>
/// <param name="Route">生效的主备设置，写入任务的版本与主备记录。</param>
/// <param name="Channel">采集使用的渠道；主备都不可用时为空，不建任务，也不计入预估、预留和余额判断。</param>
/// <param name="Role">所用渠道的角色；不建任务时为空。</param>
/// <param name="Reason">一开始就用备用渠道的原因（<see cref="PlatformRouteRules.PrimaryUnavailable"/>）；其余情况为空。</param>
public sealed record PlatformRouteDecision(PlatformRoute Route, CycleChannel? Channel, PlatformRouteRole? Role, string? Reason);

/// <summary>
/// 国内平台主备渠道的纯函数规则（Trellis 12-23-domestic-channel-unify）：设置版本的选取、渠道可用性、主备解析与切换时刻。
/// 每个平台只由一个渠道采集；主备设置由系统管理员修改，下一轮起生效。
/// </summary>
public static class PlatformRouteRules
{
    /// <summary>迁移 093 未执行时返回的错误码（503）。</summary>
    public const string SchemaNotMigratedCode = "PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED";

    /// <summary>旧配置还没有转换成平台配置（迁移 094）时返回的错误码（503）。</summary>
    public const string ConversionPendingCode = "PLATFORM_CONVERSION_PENDING";

    /// <summary>后台：平台代码不是国内平台（404）。</summary>
    public const string PlatformNotFoundCode = "PLATFORM_NOT_FOUND";

    /// <summary>后台：主备设置或切换时刻已被其他管理员修改（409）。</summary>
    public const string ConflictCode = "PLATFORM_ROUTE_CONFLICT";

    /// <summary>后台：主渠道与备用渠道相同（400）。</summary>
    public const string ChannelSameCode = "ROUTE_CHANNEL_SAME";

    /// <summary>后台：新选的渠道在该平台上入口已停用（400）。</summary>
    public const string EntryDisabledCode = "ROUTE_ENTRY_DISABLED";

    /// <summary>后台：新选的渠道的采集方式开关已关闭（400）。</summary>
    public const string ChannelSwitchOffCode = "ROUTE_CHANNEL_SWITCH_OFF";

    /// <summary>后台：切换时刻不是 1–12 的整数小时（400）。</summary>
    public const string InvalidSwitchHoursCode = "INVALID_SWITCH_HOURS";

    /// <summary>切换时刻的最小小时数。</summary>
    public const int MinSwitchHours = 1;

    /// <summary>切换时刻的最大小时数。</summary>
    public const int MaxSwitchHours = 12;

    /// <summary>观察指标与引用合格率提示的统计天数。</summary>
    public const int MetricsWindowDays = 7;

    /// <summary>引用合格率低于该值时提示。</summary>
    public const double LowCitationRate = 0.5;

    /// <summary>引用判定数不少于该值时才提示合格率过低，避免样本过小时误报。</summary>
    public const int LowCitationMinimumJudged = 10;

    /// <summary>是否提示引用合格率过低（PRD 6：低于 50%）；只提示，不自动切换渠道。</summary>
    /// <param name="qualified">合格数。</param>
    /// <param name="judged">有引用判定的尝试数。</param>
    public static bool IsLowCitationRate(long qualified, long judged) => judged >= LowCitationMinimumJudged && qualified < judged * LowCitationRate;

    /// <summary>切换时刻前约可完成的任务数：周容量按小时数折算，向下取整。</summary>
    /// <param name="weeklyCapacity">主渠道的周容量。</param>
    /// <param name="switchAfterHours">切换小时数。</param>
    public static long CapacityBeforeSwitch(long weeklyCapacity, int switchAfterHours) => weeklyCapacity * switchAfterHours / (7 * 24);

    /// <summary>时隙跳过码：按渠道的旧计划（App、网页端）在旧配置转换后退役，由国内平台计划采集。</summary>
    public const string PlanRetiredCode = "PLAN_RETIRED";

    /// <summary>任务原因：生成任务时主渠道不可用，直接使用备用渠道（collector_tasks.route_reason）。</summary>
    public const string PrimaryUnavailable = "primary_unavailable";

    /// <summary>转备用原因：主渠道明确失败，不会再重试；网页端为发题后失败或账号不能继续，且不能换账号。</summary>
    public const string TerminalFailure = "terminal_failure";

    /// <summary>转备用原因：主渠道采到了回答，但引用来源不合格（<see cref="CitationQualityRules"/>）。</summary>
    public const string CitationUnqualified = "citation_unqualified";

    /// <summary>转备用原因：主渠道的重试预算已用尽。</summary>
    public const string RetryPaused = "retry_paused";

    /// <summary>转备用原因：到切换时刻主渠道仍未采到。</summary>
    public const string SwitchDue = "switch_due";

    /// <summary>转备用原因：网页端的租约到期而没有任何上报，也不能换网页账号继续。</summary>
    public const string LeaseLost = "lease_lost";

    /// <summary>转备用原因：平台的全部可用网页账号都在避让期内问过这道题（<see cref="WebAccountRotationRules"/>）。</summary>
    public const string WebAccountsExhausted = "web_accounts_exhausted";

    /// <summary>渠道的存储代码：app 或 web。</summary>
    /// <param name="channel">渠道。</param>
    public static string ChannelCode(CycleChannel channel) => channel switch
    {
        CycleChannel.App => "app",
        CycleChannel.Web => "web",
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null),
    };

    /// <summary>解析渠道的存储代码（区分大小写）；空值或未知代码返回 false。</summary>
    /// <param name="code">渠道代码。</param>
    /// <param name="channel">解析出的渠道。</param>
    public static bool TryParseChannel(string? code, out CycleChannel channel)
    {
        channel = code == "web" ? CycleChannel.Web : CycleChannel.App;
        return code is "app" or "web";
    }

    /// <summary>
    /// 账号是否「已启用」（全项目唯一的判断）：已被批准、所在节点未停用，并且没有停止，或停止原因会在下一次正常上报时自动解除
    /// （<see cref="AppPoolRules.ClearsOnOkReport"/>：设备离线、版本不一致、契约未审阅、契约变化）。
    /// 需要人工恢复的停止（运营停用、需要登录、需要人工验证、App 拒绝模拟器）与待批准的账号不算。
    /// 不看此刻是否在线：否则展开任务时设备恰好离线，整轮都会改走备用渠道。
    /// </summary>
    /// <param name="approved">是否已被批准。</param>
    /// <param name="nodeActive">所在采集节点是否启用；停用的节点全部请求都被拒绝，不会自动恢复。</param>
    /// <param name="stopReason">停止原因；未停止时为空。</param>
    public static bool IsEnabledAccount(bool approved, bool nodeActive, AppBindingStopReason? stopReason)
        => approved && nodeActive && (stopReason is not { } reason || AppPoolRules.ClearsOnOkReport(reason));

    /// <summary>
    /// 某个时刻生效的主备设置：写入时间不晚于该时刻的最新版本；没有时为空。常规时隙传时隙的名义时刻，
    /// 即时采集与补采传该品牌最近一次轮次时刻（<see cref="LatestRoundAt"/>），所以管理员的修改从下一轮起生效。
    /// </summary>
    /// <param name="versions">同一平台的全部版本。</param>
    /// <param name="asOf">时刻。</param>
    public static PlatformRoute? EffectiveRoute(IEnumerable<PlatformRoute> versions, DateTimeOffset asOf)
        => versions.Where(version => version.ChangedAt <= asOf).MaxBy(version => version.Version);

    /// <summary>某个时刻生效的切换设置，口径同 <see cref="EffectiveRoute"/>。</summary>
    /// <param name="versions">全部版本。</param>
    /// <param name="asOf">时刻。</param>
    public static PlatformRouteSettings? EffectiveSettings(IEnumerable<PlatformRouteSettings> versions, DateTimeOffset asOf)
        => versions.Where(version => version.ChangedAt <= asOf).MaxBy(version => version.Version);

    /// <summary>不晚于 <paramref name="now"/> 的最近一次每日轮次时刻（UTC），按品牌计划的时区计算，夏令时处理与计划时隙相同。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="localTime">每日监控时刻。</param>
    /// <param name="zone">品牌计划的时区。</param>
    public static DateTimeOffset LatestRoundAt(DateTimeOffset now, TimeOnly localTime, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var round = CollectionScheduleCalendar.Resolve(today, localTime, zone);
        return round <= now ? round : CollectionScheduleCalendar.Resolve(today.AddDays(-1), localTime, zone);
    }

    /// <summary>
    /// 主备解析：主渠道可用时用主渠道；否则备用可用时一开始就用备用，原因为 <see cref="PrimaryUnavailable"/>；都不可用时不建任务。
    /// App 渠道另需租户在开放范围内。
    /// </summary>
    /// <param name="route">生效的主备设置。</param>
    /// <param name="state">取渠道状态。</param>
    /// <param name="appOpen">App 渠道是否对该租户开放。</param>
    public static PlatformRouteDecision Resolve(PlatformRoute route, Func<CycleChannel, PlatformChannelState> state, bool appOpen)
    {
        if (Available(route.Primary)) return new(route, route.Primary, PlatformRouteRole.Primary, null);
        return route.Backup is { } backup && Available(backup)
            ? new(route, backup, PlatformRouteRole.Backup, PrimaryUnavailable)
            : new(route, null, null, null);

        bool Available(CycleChannel channel) => (channel != CycleChannel.App || appOpen) && state(channel).Available;
    }

    /// <summary>
    /// 主渠道任务的切换时刻：生成时刻 + 切换小时数。没有备用渠道，或结果不早于截止时间时为空，此时只在主渠道明确失败时转备用。
    /// </summary>
    /// <param name="createdAt">任务生成时刻。</param>
    /// <param name="switchAfterHours">切换小时数。</param>
    /// <param name="backup">任务记下的备用渠道；没有备用时为空。</param>
    /// <param name="deadlineAt">任务截止时间。</param>
    public static DateTimeOffset? SwitchAt(DateTimeOffset createdAt, int switchAfterHours, CycleChannel? backup, DateTimeOffset deadlineAt)
        => backup is not null && createdAt.AddHours(switchAfterHours) is var at && at < deadlineAt ? at : null;
}
