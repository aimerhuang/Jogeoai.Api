using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>立即采集的处理状态。</summary>
public enum InstantCollectionStatus
{
    /// <summary>已开始采集：已建立立即采集运行（品牌尚无监控计划时为首轮运行）。</summary>
    [JsonStringEnumMemberName("started")]
    Started,

    /// <summary>当天已采集：要采集的「提问 × 模型单元格」当天都已有排队、进行中或成功的监控检测，未重复建立运行。</summary>
    [JsonStringEnumMemberName("already_collected")]
    AlreadyCollected,

    /// <summary>未立即采集：原因见 ReasonCode 与 Message；提问的创建或平台范围保存不受影响。</summary>
    [JsonStringEnumMemberName("skipped")]
    Skipped,
}

/// <summary>新增提问或给提问新增模型后的立即采集结果；只附在写接口响应中，立即采集失败不影响写操作本身。</summary>
/// <param name="Status">处理状态：started（已开始采集）、already_collected（当天已采集）或 skipped（未立即采集）。</param>
/// <param name="RunId">已建立的采集运行标识；未建立运行时为空。</param>
/// <param name="CheckCount">本次立即采集的检测次数（提问 × 模型单元格 × 采样数）；未建立运行时为本次预计的检测次数，无法计算时为 0。</param>
/// <param name="EstimatedCredits">本次立即采集预计积分（每次检测 10 积分，与每日监控同价）。</param>
/// <param name="ReasonCode">未立即采集的原因码：CREDIT_INSUFFICIENT（余额不足）、TARGET_UNAVAILABLE / CLORO_KEY_POOL_EXHAUSTED（采集服务未配置或 Key 池耗尽）、
/// MONITORING_PAUSED（监控计划已暂停）、MONITORING_TARGETS_REQUIRED（提问没有有效模型）、MONITORING_BUSY（品牌监控正忙）、
/// MONITORING_TOO_LARGE（超过每轮 1000 次检测）、INSTANT_COLLECTION_FAILED（未预期的错误）或其他业务错误码；已开始或当天已采集时为空。</param>
/// <param name="Message">面向用户的中文说明。</param>
/// <param name="Shortfall">余额不足时的积分缺口（预计积分 − 可用积分）；其他情况为空。</param>
public sealed record InstantCollectionView(InstantCollectionStatus Status, Guid? RunId, int CheckCount,
    decimal EstimatedCredits, string? ReasonCode = null, string? Message = null, decimal? Shortfall = null);

/// <summary>所选问题的每日监控状态；任务状态由真实采集运行提供。</summary>
/// <param name="PromptIds">每日监控计划（Schedule）覆盖的问题标识；没有每日监控计划时为空列表。</param>
/// <param name="Schedule">每日监控计划（API 渠道的主计划，在每日监控时刻执行：默认 12:01，可在后台系统设置修改）；尚未启动、或品牌只启用了 App 目标时为空。</param>
/// <param name="Run">当前正在执行或最近结束的监控运行（只含 API 渠道的运行）。</param>
/// <param name="Billing">当前轮次的服务端费用估算与结算摘要（只含 API 渠道的每日监控，不含 App 检测）。</param>
/// <param name="AppSchedule">App 渠道的采集计划（每天每日监控时刻检查按各自采集频率到期的 App 目标，默认 12:01，可在后台系统设置修改）；品牌没有 App 采集计划、
/// 或团队未开放 App 渠道时为空。只启用了 App 目标的品牌 Schedule 为空而本字段有值，表示监控已开启。
/// 暂停与恢复：品牌有 Schedule 时操作 Schedule，App 计划与网页端计划随之暂停或恢复；没有 Schedule 而有 AppSchedule 时操作 AppSchedule，网页端计划随之暂停或恢复；
/// 两者都没有、只有 WebSchedule 时操作 WebSchedule。</param>
/// <param name="WebSchedule">网页端的采集计划（国内大模型网页版，由网页节点采集；每天每日监控时刻检查按各自采集频率到期的网页端目标）；品牌没有网页端采集计划时为空。
/// 网页端面向全部租户，不受 App 开放名单影响。只启用了网页端目标（例如只有文心网页端）的品牌 Schedule 与 AppSchedule 都为空而本字段有值，表示监控已开启。
/// 启停状态跟随 Schedule（没有 Schedule 时跟随 AppSchedule）。</param>
public sealed record PromptMonitoringView(IReadOnlyList<Guid> PromptIds,
    CollectionScheduleView? Schedule, VisibilityRunSummary? Run,
    PromptMonitoringBillingView? Billing = null, CollectionScheduleView? AppSchedule = null, CollectionScheduleView? WebSchedule = null);

/// <summary>每日监控积分摘要。每个问题、目标模型和采样占用 10 积分。</summary>
/// <param name="ActivePromptCount">本轮有效问题数。</param>
/// <param name="TargetCount">本轮目标模型数。</param>
/// <param name="SampleCount">每个模型的采样数。</param>
/// <param name="UnitPrice">每个 Check 的积分单价。</param>
/// <param name="EstimatedCredits">本轮预计积分。</param>
/// <param name="AvailableCredits">当前团队可用积分。</param>
/// <param name="HeldCredits">仍在预留中的积分。</param>
/// <param name="CapturedCredits">已结算的积分。</param>
/// <param name="ReleasedCredits">已释放的积分。</param>
/// <param name="Status">费用状态。</param>
/// <param name="Reason">余额不足或未知提交等状态说明。</param>
/// <param name="CheckCount">本轮检测次数：按每条提问 × 它的有效目标 × 采样数累加；未设置平台范围时等于问题数 × 目标数 × 采样数。</param>
public sealed record PromptMonitoringBillingView(
    int ActivePromptCount, int TargetCount, int SampleCount, decimal UnitPrice,
    decimal EstimatedCredits, decimal AvailableCredits, decimal HeldCredits,
    decimal CapturedCredits, decimal ReleasedCredits, string Status, string? Reason = null, long CheckCount = 0);

/// <summary>新增监测问题的每轮检测与积分预估请求。</summary>
/// <param name="NewPromptCount">本次准备新增的启用问题数，范围 0–200。</param>
/// <param name="TargetKeys">新增问题使用的 AI 平台范围（采集目标键）；省略表示全部平台（all），非空时须为品牌当前启用且可监控的 1–20 个不重复目标键。
/// 已开放 App 渠道的团队还可以带上该品牌已启用的 App 目标键；它们不计入本预估的任何检测数。</param>
public sealed record PromptMonitoringEstimateRequest(int NewPromptCount, IReadOnlyList<string>? TargetKeys = null);

/// <summary>新增监测问题的每轮检测与积分预估；计算与每日监控预留使用同一检测矩阵。余额不足只体现在 Shortfall，不作为阻断项。</summary>
/// <param name="UnitPrice">每次检测的积分单价。</param>
/// <param name="SampleCount">每日监控每个检测对的采样数。</param>
/// <param name="CurrentPromptCount">品牌当前启用且未归档的问题数。</param>
/// <param name="CurrentChecksPerRound">当前每轮检测次数。</param>
/// <param name="CurrentCreditsPerRound">当前每轮积分。</param>
/// <param name="AddedChecksPerRound">本次新增带来的每轮检测次数。</param>
/// <param name="AddedCreditsPerRound">本次新增带来的每轮积分。</param>
/// <param name="TotalChecksPerRound">创建后品牌每轮检测次数。</param>
/// <param name="TotalCreditsPerRound">创建后品牌每轮积分。</param>
/// <param name="AvailableCredits">团队当前可用积分。</param>
/// <param name="Shortfall">创建后下一轮的积分差额，max(0, TotalCreditsPerRound − AvailableCredits)；只提示，不阻止创建。</param>
/// <param name="Blockers">阻止创建的原因码：MONITORING_TOO_LARGE（每品牌超过 200 个问题、每轮超过 1000 次检测或超过 20 个目标）、
/// PLAN_LIMIT_EXCEEDED（超出套餐提问额度）、MONITORING_TARGETS_REQUIRED（没有可用于每日监控的平台；品牌没有 API 目标但已启用 App 目标时不报告）。</param>
public sealed record PromptMonitoringEstimateView(decimal UnitPrice, int SampleCount,
    int CurrentPromptCount, long CurrentChecksPerRound, decimal CurrentCreditsPerRound,
    long AddedChecksPerRound, decimal AddedCreditsPerRound,
    long TotalChecksPerRound, decimal TotalCreditsPerRound,
    decimal AvailableCredits, decimal Shortfall, IReadOnlyList<string> Blockers);

/// <summary>品牌监控目标草稿（模型 × 回答模式 × 采集频率）的预估请求；只计算，不保存。</summary>
/// <param name="Targets">草稿目标集合，校验规则与保存站点目标（PUT）相同；只有已启用且可参与每日监控的目标计入预估，
/// 国内网页采集等不参与每日监控的目标与停用目标被忽略。</param>
public sealed record MonitoringTargetsEstimateRequest(IReadOnlyList<SiteTargetWrite> Targets);

/// <summary>预估中的一个已启用监控单元格（模型 × 回答模式）。</summary>
/// <param name="TargetKey">目标键（含回答模式段；默认模式与旧键一致）。</param>
/// <param name="Engine">模型（引擎）标识。</param>
/// <param name="AnswerMode">实际回答模式（省略时为 Provider 默认模式）。</param>
/// <param name="Frequency">采集频率。</param>
/// <param name="WeeklyRuns">每周采集轮数：1天1次 7、3天1次 7/3（约 2.33）、1周1次 1。</param>
/// <param name="PromptCount">按提问平台范围取交集后，会采集该单元格的启用提问数。App 单元格只数通过进入 App 渠道检查的提问；
/// 网页端单元格只数通过同一静态检查的提问（App 的人工排除不作用于网页端）。</param>
/// <param name="Channel">单元格所属渠道：api、app 或 web（网页端）。只在草稿含已启用的 App 或网页端单元格时出现（此时每个单元格都带）；两种都没有时不出现，
/// 响应与引入 App 渠道之前完全相同。</param>
/// <param name="Device">Cloro 采集设备，desktop 表示网页端，android 表示安卓手机移动版网页。其他来源省略。</param>
public sealed record MonitoringTargetCellEstimate(string TargetKey, string Engine, AnswerMode AnswerMode,
    MonitoringFrequency Frequency, decimal WeeklyRuns, int PromptCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CollectionChannel? Channel = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Device = null);

/// <summary>
/// 品牌监控目标草稿的每周与下一轮检测、积分预估；与每日监控使用同一检测矩阵、提问平台范围交集与积分单价。
/// 余额不足只体现在 Shortfall，不作为阻断项。
/// </summary>
/// <param name="PromptCount">品牌当前启用且未归档的提问数。</param>
/// <param name="WeeklyChecks">每周检测次数：Σ 提问 × 有效单元格 × 采样数 × 每周轮数（3天1次按 7/3，可能带小数；合计保留 2 位小数）。</param>
/// <param name="WeeklyCredits">每周积分：WeeklyChecks × 单价；草稿含开启深度思考的 App 单元格时，这些单元格的检测按每次 15 积分计
/// （见 Channels 中 App 的 weeklyCredits）。网页端单元格每次 10 积分。</param>
/// <param name="NextSlotChecks">下一轮时隙（下一个每日监控时刻，品牌时区；默认 12:01，可在后台系统设置修改）按采集频率过滤后的实际检测次数。</param>
/// <param name="NextSlotCredits">下一轮时隙的积分。</param>
/// <param name="Cells">已启用且可参与每日监控的单元格明细，按目标键排序。</param>
/// <param name="Balance">团队当前可用积分。</param>
/// <param name="Shortfall">下一轮的积分差额 max(0, NextSlotCredits − Balance)；只提示，不阻止保存。</param>
/// <param name="Blockers">阻止保存或采集的原因码：MONITORING_TOO_LARGE（启用单元格超过 20 个、提问超过 200 个或一轮全部单元格到期时超过 1000 次检测）、
/// MONITORING_TARGETS_REQUIRED（没有启用可监控的单元格，或提问平台范围与启用单元格没有交集；草稿启用了 App 或网页端目标且这些渠道会采集到提问时不报告）、
/// ANSWER_MODE_UNSUPPORTED（Provider 当前全局配置无法按该回答模式采集，例如豆包非 messages 模式下的快速回答）。</param>
/// <param name="UnitPrice">每次检测的基础积分单价（10）；App 开启深度思考的检测每次另加 5，不体现在这个字段。</param>
/// <param name="SampleCount">每日监控每个检测对的采样数。</param>
/// <param name="NextSlotAt">下一轮时隙的 UTC 时间。</param>
/// <param name="NextSlotKind">下一轮时隙种类：每天只有一轮，固定为 main（每日监控时刻）。</param>
/// <param name="Channels">渠道分项（API、App 与网页端）。只在草稿含已启用的 App 或网页端单元格时出现，此时顶层 WeeklyChecks / WeeklyCredits 是 API、App
/// 与网页端三部分之和，Cells 在 API 单元格之后按目录顺序依次列出 App 单元格与网页端单元格；NextSlot*、Shortfall、Blockers 仍只指 API 的每日监控
/// （App 与网页端的积分在各自时隙展开时单独判断）。两种单元格都没有时不出现，响应与引入 App 渠道之前完全相同。</param>
public sealed record MonitoringTargetsEstimateView(int PromptCount, decimal WeeklyChecks, decimal WeeklyCredits,
    long NextSlotChecks, decimal NextSlotCredits, IReadOnlyList<MonitoringTargetCellEstimate> Cells,
    decimal Balance, decimal Shortfall, IReadOnlyList<string> Blockers,
    decimal UnitPrice, int SampleCount, DateTimeOffset NextSlotAt, MonitoringSlotKind NextSlotKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MonitoringEstimateChannels? Channels = null);

/// <summary>监控每个 Check 的固定积分单价。</summary>
public static class PromptMonitoringPricing
{
    /// <summary>每个问题、目标模型和采样的固定积分单价。</summary>
    public const decimal UnitPrice = 10m;

    /// <summary>按问题、模型和采样数计算一轮监控预计积分。</summary>
    public static decimal Estimate(int promptCount, int targetCount, int sampleCount) =>
        Math.Max(0, promptCount) * Math.Max(0, targetCount) * Math.Max(0, sampleCount) * UnitPrice;

    /// <summary>按检测次数（<see cref="MonitoringMatrix.CountChecks(CollectionScheduleSelection)"/>）计算一轮监控预计积分。</summary>
    public static decimal Estimate(long checkCount) => Math.Max(0L, checkCount) * UnitPrice;
}

/// <summary>自动监控的稳定身份，刷新或多个浏览器进入时复用首轮运行。</summary>
public static class PromptMonitoringIdentity
{
    /// <summary>保留给自动监控的计划名称。</summary>
    public const string ScheduleName = "jogeoai:auto-prompt-monitoring:v1";

    /// <summary>
    /// 已停用的凌晨计划名称（原「1天2次」API 第二轮）。每天只有一轮监控后不再新建、启用或运行：对账与 Worker 领取到它时停用；
    /// 名称继续保留（租户不能占用），停用前已物化的时隙按原路径收尾，历史时隙照常显示。
    /// </summary>
    public const string NightScheduleName = "jogeoai:auto-prompt-monitoring:night:v1";

    /// <summary>
    /// 保留给 App 渠道计划（只包含 App 目标，每天每日监控时刻一个时隙，目标按各自频率到期）的计划名称。主计划与 App 计划都在每日监控时刻
    /// （<see cref="MonitoringRoundTimes.Main"/>，默认 12:01，可在后台系统设置修改）开始，两个渠道这一轮的积分合并判断。
    /// </summary>
    public const string AppScheduleName = "jogeoai:auto-prompt-monitoring:app:v1";

    /// <summary>
    /// 已停用的 App 晚间计划名称（原「1天2次」App 第二轮）。处理方式与 <see cref="NightScheduleName"/> 相同：不再新建、启用或运行，
    /// 名称继续保留，停用前已物化的时隙按 App 路径收尾。
    /// </summary>
    public const string AppEveningScheduleName = "jogeoai:auto-prompt-monitoring:app-evening:v1";

    /// <summary>
    /// 保留给网页端计划（只包含网页端目标 web_collector，每天每日监控时刻一个时隙，目标按各自频率到期）的计划名称。
    /// 与 App 计划平行、互不影响：时隙、覆盖、积分判断（单独判断并让位于同轮主计划与 App）、补采都按网页端渠道处理。
    /// </summary>
    public const string WebScheduleName = "jogeoai:auto-prompt-monitoring:web:v1";

    /// <summary>已停用的系统计划名称（凌晨计划、App 晚间计划）。</summary>
    public static IReadOnlyList<string> RetiredScheduleNames { get; } = [NightScheduleName, AppEveningScheduleName];

    /// <summary>
    /// 全部系统保留的计划名称（主计划、凌晨计划、App 计划、App 晚间计划、网页端计划，含已停用的两个）。按名称识别自定义计划、拒绝租户占用保留名称的 SQL
    /// 都从这里取参数，不再各自写死。
    /// </summary>
    public static IReadOnlyList<string> ReservedScheduleNames { get; } = [ScheduleName, NightScheduleName, AppScheduleName, AppEveningScheduleName, WebScheduleName];

    /// <summary>是否为网页端计划。网页端计划有自己的时隙处理路径，主计划与 App 计划的分支都不会把它当作自己的时隙。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsWebSchedule(string? scheduleName) => scheduleName == WebScheduleName;

    /// <summary>是否为已停用的系统计划（凌晨计划或 App 晚间计划）：不能再启用或修改，到期时由 Worker 停用并跳过。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsRetiredSchedule(string? scheduleName) => scheduleName is NightScheduleName or AppEveningScheduleName;

    /// <summary>
    /// 是否为 App 渠道的计划（每日监控时刻）。App 计划有自己的时隙处理路径：<see cref="SlotKind"/> 对它返回 null，
    /// <see cref="IsAutomaticSchedule"/> 对它返回 false，主计划的任何分支都不会把它当作自己的时隙。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsAppSchedule(string? scheduleName) => scheduleName == AppScheduleName;

    /// <summary>
    /// 时隙是否走 App 渠道的处理路径（App 计划与已停用的 App 晚间计划）：停用前已物化的 App 晚间时隙仍按 App 路径建周期运行与 App 任务，
    /// 不会被当作自建计划走 API 路径。也用于拒绝把自建计划命名或改名为这两个名称（400 INVALID_SCHEDULE_NAME）。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsAppChannelPlan(string? scheduleName) => scheduleName is AppScheduleName or AppEveningScheduleName;

    /// <summary>
    /// 时隙运行是否按每日监控方式处理（品牌监控锁、按提问的平台范围展开）：主计划与已停用的凌晨计划
    /// （其停用前已物化的时隙按原路径收尾）。只用于处理已存在的时隙，不决定计划是否由系统维护。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsMonitoringRunPlan(string? scheduleName) => scheduleName is ScheduleName or NightScheduleName;

    /// <summary>
    /// App 渠道计划对应的时隙种类：App 计划 → <see cref="MonitoringSlotKind.App"/>，其他计划（包括已停用的 App 晚间计划）返回 null。
    /// 与 <see cref="SlotKind"/> 分开，使 <see cref="IsAutomaticSchedule"/> 对 App 渠道计划仍为 false。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static MonitoringSlotKind? AppSlotKind(string? scheduleName) => scheduleName == AppScheduleName ? MonitoringSlotKind.App : null;

    /// <summary>自动监控计划（每日监控时刻的主计划）对应的时隙种类；其他计划（包括 App 计划与已停用的凌晨计划）返回 null。</summary>
    /// <param name="scheduleName">计划名称。</param>
    public static MonitoringSlotKind? SlotKind(string? scheduleName) => scheduleName == ScheduleName ? MonitoringSlotKind.Main : null;

    /// <summary>
    /// 是否为自动监控计划（主计划）：按自动选择重算时隙、按提问的平台范围展开。是否预占积分与计划名称无关，所有计划的时隙运行都预占。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsAutomaticSchedule(string? scheduleName) => SlotKind(scheduleName) is not null;

    /// <summary>
    /// 名称是否与系统保留的计划名称（每日监控主计划、App 采集计划，以及已停用的凌晨计划、App 晚间计划）冲突。除完全相同外，仅大小写、全角 / 半角、
    /// 重音符号、数字写法或不可见字符不同的写法也算冲突：计划名称列使用不区分大小写与重音的排序规则，这些写法在按名称查询计划时
    /// 与保留名称相等。只用于拒绝自定义计划使用这些名称；判断一个计划是否由系统维护仍用
    /// <see cref="IsAutomaticSchedule"/> 与 <see cref="IsAppSchedule"/> 的精确比较。
    /// 本方法是不访问数据库的近似判断，可能漏掉排序规则视为相等的个别写法（例如没有 Unicode 分解的带删除线字母）；
    /// 计划存储在写入后还会让数据库按名称列自身的排序规则再比较一次，以那次比较为准。
    /// </summary>
    /// <param name="scheduleName">计划名称。</param>
    public static bool IsReservedScheduleName(string? scheduleName)
    {
        if (string.IsNullOrEmpty(scheduleName)) return false;
        string folded;
        try { folded = FoldScheduleName(scheduleName); }
        // Not valid Unicode (a lone surrogate): it cannot equal an ASCII reserved name.
        catch (ArgumentException) { return false; }
        return ReservedScheduleNames.Contains(folded, StringComparer.Ordinal);
    }

    // Compatibility decomposition (full-width and styled letters), then drop combining marks and invisible characters,
    // fold every decimal digit to ASCII and lower-case the rest. The reserved names are lower-case ASCII.
    private static string FoldScheduleName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
                    or UnicodeCategory.Format or UnicodeCategory.Control:
                    continue;
                case UnicodeCategory.DecimalDigitNumber:
                    builder.Append((char)('0' + (int)Rune.GetNumericValue(rune)));
                    continue;
                default:
                    builder.Append(Rune.ToLowerInvariant(rune).ToString());
                    continue;
            }
        }
        return builder.ToString();
    }

    /// <summary>问题版本、采集目标或品牌分析配置变化后创建新的首轮运行。</summary>
    public static string InitialRunKey(Guid siteId, uint subjectConfigVersion,
        IReadOnlyList<PromptView> prompts, CollectionScheduleSelection selection)
    {
        var versions = string.Join("|", prompts.OrderBy(p => p.PromptId)
            .Select(p => $"{p.PromptId:N}:{p.Version}"));
        var selectionHash = CollectionIdentity.SelectionHash(selection);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{subjectConfigVersion}|{versions}|{selectionHash}"))).ToLowerInvariant();
        return $"prompt-monitor:{siteId:N}:{digest}";
    }

    /// <summary>首轮监控运行的发起人（requested_by）。</summary>
    /// <param name="siteId">品牌标识。</param>
    public static string InitialRequestedBy(Guid siteId) => $"prompt-monitor:{siteId:N}";

    /// <summary>新增提问或新增模型后立即采集运行的发起人（requested_by）。</summary>
    /// <param name="siteId">品牌标识。</param>
    public static string InstantRequestedBy(Guid siteId) => $"prompt-instant:{siteId:N}";

    /// <summary>
    /// 立即采集运行的幂等键：<c>prompt-instant:{siteId:N}:{yyyyMMdd}:{digest}</c>。日期是主计划时区的本地日期；
    /// digest 为 SHA-256(<c>sampleCount|</c> + 按序数排序的 <c>promptId:targetKey</c> 列表)，与检测对的输入顺序无关。
    /// </summary>
    /// <param name="siteId">品牌标识。</param>
    /// <param name="localDate">主计划时区的本地日期。</param>
    /// <param name="pairs">本次要采集的「提问 × 目标键」。</param>
    /// <param name="sampleCount">采样数。</param>
    public static string InstantRunKey(Guid siteId, DateOnly localDate, IEnumerable<PromptTargetPair> pairs, int sampleCount)
    {
        var list = string.Join("|", pairs.Select(p => $"{p.PromptId:N}:{p.TargetKey}").Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sampleCount}|{list}"))).ToLowerInvariant();
        return $"{InstantRequestedBy(siteId)}:{localDate.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}:{digest}";
    }
}

/// <summary>
/// 首次自动监控的默认目标（系统基线）：租户目录中全部可用的 App 国内平台、网页端国内平台与 Cloro 模型，地区来自服务目录而非品牌所在地区。
/// 与团队默认配置在 baseline 来源下的单元格（<see cref="TeamMonitoringRules.BaselineCells"/>）是同一规则。
/// </summary>
public static class PromptMonitoringDefaults
{
    /// <summary>
    /// 按租户目录生成默认目标：<see cref="TeamMonitoringRules.BaselineCells"/> 选出的每个单元格写成站点目标。
    /// Cloro 行使用目录明确支持的采集地区（避免向 ChatGPT 等发送不支持的 CN）并保留提问语言，Provider 默认模式、1次/天，安卓行带设备；
    /// App 行固定为 CN / zh-CN / app、快速回答、1次/天；网页端行固定为 CN / zh-CN / consumer_web、快速回答、1次/天。
    /// 永不包含国内 API Provider 与旧桌面网页采集（domestic_collector）行。
    /// 没有任何可用行时抛出 503 MONITORING_PROVIDER_UNAVAILABLE。
    /// </summary>
    /// <param name="catalog">租户的 Provider 目标目录（已按套餐、全系统模型开关与渠道开关剔除；只有已开放 App 渠道的租户含 App 行；
    /// 「网页采集」渠道开启时全部租户都含网页端行）。</param>
    /// <param name="locale">品牌的提问语言（Cloro 行使用）。</param>
    public static IReadOnlyList<SiteTargetWrite> Targets(IReadOnlyList<CollectionTargetView> catalog, string locale)
    {
        var cells = TeamMonitoringRules.BaselineCells(catalog);
        if (cells.Count == 0)
            throw new CollectorStoreException("MONITORING_PROVIDER_UNAVAILABLE", "监控服务尚未配置或不可用，请联系管理员。", 503);
        return cells.Select(cell => Write(cell, catalog, locale)).ToArray();
    }

    private static SiteTargetWrite Write(TeamMonitoringCellWrite cell, IReadOnlyList<CollectionTargetView> catalog, string locale)
    {
        // The App surface is fixed; it never takes the brand's region or locale.
        if (MonitoringProviders.IsApp(cell.Provider))
            return new SiteTargetWrite(AppChannelDefinition.Provider, cell.Engine, AppChannelDefinition.CaptureMode, AppChannelDefinition.Country,
                AppChannelDefinition.Locale, true, cell.AnswerMode, cell.Frequency);
        // The web surface is fixed as well (fast only).
        if (MonitoringProviders.IsWeb(cell.Provider))
            return new SiteTargetWrite(WebChannelDefinition.Provider, cell.Engine, WebChannelDefinition.CaptureMode, WebChannelDefinition.Country,
                WebChannelDefinition.Locale, true, null, cell.Frequency);
        // Every cell comes from a catalog row of the same provider, engine and device.
        var row = catalog.First(t => t.Provider == cell.Provider && t.Engine == cell.Engine
            && CloroDeviceRules.IsAndroid(t.Device) == CloroDeviceRules.IsAndroid(cell.Device));
        return new SiteTargetWrite(row.Provider, row.Engine, row.CaptureMode, row.Country, locale, true, cell.AnswerMode, cell.Frequency, cell.Device);
    }
}

