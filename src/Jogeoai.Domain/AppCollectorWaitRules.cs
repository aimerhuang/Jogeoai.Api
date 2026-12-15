using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>App 采集终端与控制面之间协商的能力名（绑定上报响应的 capabilities）。</summary>
public static class AppCollectorCapabilities
{
    /// <summary>候选等待：POST tasks/wait。只在 AppChannel:CandidateWait:Enabled=true 时返回。</summary>
    public const string CandidateWait = "candidate-wait-v1";

    /// <summary>终端轻心跳：POST terminal/heartbeat。只在 AppChannel:CandidateWait:Enabled=true 时返回。</summary>
    public const string TerminalHeartbeat = "terminal-heartbeat-v1";

    /// <summary>失败细因与新失败码（citation_incomplete、recording_failed）：迁移 079 已执行时返回，与开关无关。</summary>
    public const string FailureDetail = "failure-detail-v1";

    /// <summary>按开关与迁移状态得出的能力列表；为空时返回 null（响应里省略该字段，与旧版逐字节一致）。</summary>
    /// <param name="candidateWait">AppChannel:CandidateWait:Enabled。</param>
    /// <param name="failureDetailSchema">迁移 079 是否已执行。</param>
    public static IReadOnlyList<string>? For(bool candidateWait, bool failureDetailSchema)
    {
        var list = new List<string>(3);
        if (candidateWait) list.AddRange([CandidateWait, TerminalHeartbeat]);
        if (failureDetailSchema) list.Add(FailureDetail);
        return list.Count == 0 ? null : list;
    }
}

/// <summary>候选提示的种类。</summary>
public enum AppCandidateKind
{
    /// <summary>绑定可用、设备空闲且该平台有该设备可领的任务：采集端检查设备后调用 /leases。</summary>
    [JsonStringEnumMemberName("lease")]
    Lease,

    /// <summary>绑定因 device_offline 停止（可自动恢复）且该平台有可领任务：采集端只检查设备是否在线并重新上报，不调用 /leases。</summary>
    [JsonStringEnumMemberName("recheck")]
    Recheck,
}

/// <summary>一条候选（探测查询的一行）：某节点的一个绑定此刻可能领到任务。</summary>
/// <param name="NodeId">节点标识。</param>
/// <param name="BindingId">绑定标识。</param>
/// <param name="DeviceId">设备标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Kind">提示种类。</param>
public sealed record AppCandidate(string NodeId, Guid BindingId, string DeviceId, string PlatformCode, AppCandidateKind Kind);

/// <summary>终端声明暂不可用的范围：整台设备（平台为空）或设备上的一个平台。</summary>
/// <param name="DeviceId">设备标识。</param>
/// <param name="PlatformCode">平台代码；为空表示整台设备。</param>
public sealed record AppCandidateUnavailable(string DeviceId, string? PlatformCode);

/// <summary>一次探测的结果：各节点的候选行与每个平台此刻可领的任务数（上限 <see cref="AppCandidateWaitRules.MaxPlatformTaskCount"/>）。</summary>
/// <param name="Candidates">候选行。</param>
/// <param name="PlatformTaskCounts">平台 → 可领任务数（只用于裁剪）。</param>
public sealed record AppCandidateSnapshot(IReadOnlyList<AppCandidate> Candidates, IReadOnlyDictionary<string, int> PlatformTaskCounts);

/// <summary>候选等待的纯规则：请求取值范围与按容量、不可用范围、每平台任务数、每设备一条的裁剪。</summary>
public static class AppCandidateWaitRules
{
    /// <summary>等待秒数的上限与缺省值。</summary>
    public const int MaxWaitSeconds = 25;

    /// <summary>容量上限。</summary>
    public const int MaxCapacity = 64;

    /// <summary>unavailable 的最多条数。</summary>
    public const int MaxUnavailable = 256;

    /// <summary>每平台可领任务数的计数上限（只用于裁剪）。</summary>
    public const int MaxPlatformTaskCount = 64;

    /// <summary>
    /// 从一个节点的候选里选出本次返回的提示：跳过 <paramref name="unavailable"/> 覆盖的设备或设备上的平台；每台设备最多一条；
    /// 同一平台的条数不超过该平台可领的任务数；总条数不超过 <paramref name="capacity"/>。lease 优先于 recheck，其余按设备、平台排序，结果稳定。
    /// </summary>
    /// <param name="candidates">该节点的候选行。</param>
    /// <param name="platformTaskCounts">平台 → 可领任务数；缺失按 0。</param>
    /// <param name="capacity">终端可接单容量（0–64）。</param>
    /// <param name="unavailable">终端声明暂不可用的范围。</param>
    public static IReadOnlyList<AppCandidate> Select(IEnumerable<AppCandidate> candidates, IReadOnlyDictionary<string, int> platformTaskCounts,
        int capacity, IReadOnlyCollection<AppCandidateUnavailable> unavailable)
    {
        if (capacity <= 0) return [];
        var wholeDevices = unavailable.Where(item => item.PlatformCode is null).Select(item => item.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = unavailable.Where(item => item.PlatformCode is not null)
            .Select(item => (item.DeviceId.ToUpperInvariant(), item.PlatformCode!.ToLowerInvariant())).ToHashSet();
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var perPlatform = new Dictionary<string, int>(StringComparer.Ordinal);
        var selected = new List<AppCandidate>();
        foreach (var candidate in candidates.OrderBy(c => c.Kind).ThenBy(c => c.DeviceId, StringComparer.Ordinal)
                     .ThenBy(c => c.PlatformCode, StringComparer.Ordinal).ThenBy(c => c.BindingId))
        {
            if (selected.Count >= capacity) break;
            if (wholeDevices.Contains(candidate.DeviceId)
                || pairs.Contains((candidate.DeviceId.ToUpperInvariant(), candidate.PlatformCode.ToLowerInvariant()))
                || devices.Contains(candidate.DeviceId)) continue;
            var used = perPlatform.GetValueOrDefault(candidate.PlatformCode);
            if (used >= platformTaskCounts.GetValueOrDefault(candidate.PlatformCode)) continue;
            perPlatform[candidate.PlatformCode] = used + 1;
            devices.Add(candidate.DeviceId);
            selected.Add(candidate);
        }
        return selected;
    }

    /// <summary>实际等待秒数：缺省 25，超过 25 按 25；小于 1 为无效（返回 null）。</summary>
    /// <param name="requested">请求里的 waitSeconds。</param>
    public static int? EffectiveWaitSeconds(int? requested)
        => requested switch { null => MaxWaitSeconds, < 1 => null, > MaxWaitSeconds => MaxWaitSeconds, var value => value };
}

/// <summary>
/// 终端绑定清单摘要（collector_app_nodes.inventory_revision，迁移 079）。API 与采集端使用同一算法：
/// 每条绑定取 (deviceId, platformCode, accountLabel, appPackage, reviewedAppVersion) 五个字段（null 记为空串，不去空白、不改大小写），
/// 字段之间用 U+001F 连接成一行；各行按 (deviceId, platformCode, accountLabel, appPackage, reviewedAppVersion) 逐字段序数（ordinal）升序排序后
/// 用 U+001E 连接；对整串的 UTF-8 字节取 SHA-256，结果取前 16 个小写十六进制字符。空清单得到空串的摘要。
/// </summary>
public static class AppInventoryRevision
{
    /// <summary>摘要长度（字符）。</summary>
    public const int Length = 16;

    /// <summary>计算一份绑定清单的摘要。</summary>
    /// <param name="bindings">绑定上报里的 bindings 数组（原样，null 项被忽略）。</param>
    public static string Compute(IEnumerable<AppBindingReport?> bindings)
    {
        var rows = bindings.OfType<AppBindingReport>()
            .Select(b => new[] { b.DeviceId ?? "", b.PlatformCode ?? "", b.AccountLabel ?? "", b.AppPackage ?? "", b.ReviewedAppVersion ?? "" })
            .OrderBy(r => r[0], StringComparer.Ordinal).ThenBy(r => r[1], StringComparer.Ordinal).ThenBy(r => r[2], StringComparer.Ordinal)
            .ThenBy(r => r[3], StringComparer.Ordinal).ThenBy(r => r[4], StringComparer.Ordinal)
            .Select(r => string.Join('\u001f', r));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001e', rows)));
        return Convert.ToHexStringLower(hash)[..Length];
    }

    /// <summary>是否是合法的摘要形式：16 个小写十六进制字符。</summary>
    /// <param name="value">请求里的 inventoryRevision。</param>
    public static bool IsWellFormed(string? value) => value is { Length: Length } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>失败重试预算的取值（AppChannel:RetryPolicy:*）。<see cref="Enabled"/> 为 false 时全部规则与引入本功能之前相同。</summary>
/// <param name="Enabled">总开关，默认 false。</param>
/// <param name="NotSentPerDevice">同任务同设备确认未发题（not_sent）的最多次数（含首次），默认 2。</param>
/// <param name="NotSentGapSeconds">同任务同设备两次未发题尝试之间至少间隔的秒数，默认 60。</param>
/// <param name="BindingContractStreak">同一绑定连续发题前 contract_changed 达到多少次暂停绑定，默认 3。</param>
/// <param name="BindingContractWindowMinutes">连续次数的时间窗口（分钟），默认 10。</param>
/// <param name="BindingContractPauseMinutes">绑定暂停（冷却）分钟数，默认 15。</param>
/// <param name="TaskContractBudget">同一任务累计发题前 contract_changed 的上限，达到后停到截止；0 = 不限，默认 4。</param>
public sealed record AppRetryPolicy(bool Enabled, int NotSentPerDevice = 2, int NotSentGapSeconds = 60, int BindingContractStreak = 3,
    int BindingContractWindowMinutes = 10, int BindingContractPauseMinutes = 15, int TaskContractBudget = 4)
{
    /// <summary>关闭状态（全部旧规则）。</summary>
    public static AppRetryPolicy Disabled { get; } = new(false);

    /// <summary>领取时同任务同设备 not_sent 次数的上限：开启时取 <see cref="NotSentPerDevice"/>，关闭时为 <see cref="AppPoolRules.MaxNotSentAttemptsPerDevice"/>。</summary>
    public int NotSentCap => Enabled ? NotSentPerDevice : AppPoolRules.MaxNotSentAttemptsPerDevice;

    /// <summary>领取时两次 not_sent 尝试之间的最小间隔秒数：关闭时为 0（不限制）。</summary>
    public int NotSentGap => Enabled ? NotSentGapSeconds : 0;

    /// <summary>任务预算是否已用尽：开启、预算大于 0 且发题前契约异常次数达到预算。</summary>
    /// <param name="preSendContractFailures">该任务（跨设备）累计的发题前 contract_changed 次数，含本次。</param>
    public bool TaskBudgetExhausted(int preSendContractFailures)
        => Enabled && TaskContractBudget > 0 && preSendContractFailures >= TaskContractBudget;

    /// <summary>
    /// 一次失败上报之后对绑定的处置（只在开启时，且本次是发题前 contract_changed、绑定仍为 active 时才可能不是 None）：
    /// 上次清零（成功或运营恢复）之后已暂停过一次 → Stop（期满后的那一次试探又失败）；否则最近 <see cref="BindingContractStreak"/> 条已结束的尝试
    /// 都是窗口内的发题前契约异常 → Pause；其余 None。
    /// </summary>
    /// <param name="currentIsPreSendContract">本次上报是否是发题前 contract_changed。</param>
    /// <param name="bindingActive">绑定此刻是否为 active（更严格的停止原因不被覆盖）。</param>
    /// <param name="pausedSinceReset">上次清零之后是否已有 contract_paused 事件。</param>
    /// <param name="latest">最近的已失败尝试（新的在前，含本次，只取清零之后的）：是否是发题前契约异常、是否在窗口内。</param>
    public AppBindingContractAction BindingAction(bool currentIsPreSendContract, bool bindingActive, bool pausedSinceReset,
        IReadOnlyList<(bool PreSendContract, bool InWindow)> latest)
    {
        if (!Enabled || !currentIsPreSendContract || !bindingActive) return AppBindingContractAction.None;
        if (pausedSinceReset) return AppBindingContractAction.Stop;
        return latest.Count >= BindingContractStreak && latest.Take(BindingContractStreak).All(item => item.PreSendContract && item.InWindow)
            ? AppBindingContractAction.Pause
            : AppBindingContractAction.None;
    }
}

/// <summary>连续契约异常时对绑定的处置。</summary>
public enum AppBindingContractAction
{
    /// <summary>不处理。</summary>
    None,

    /// <summary>冷却一段时间（contract_paused）。</summary>
    Pause,

    /// <summary>停止，停止原因 contract_changed，需要运营恢复（contract_review_required）。</summary>
    Stop,
}

/// <summary>截止前补齐阻塞原因的纯规则（等待模式下不再有空领取替任务写下原因）。</summary>
public static class AppDeadlineBlockRules
{
    /// <summary>
    /// 一条仍无阻塞原因、即将截止的等待中任务此刻的阻塞原因，按优先级：平台暂停 → 入口不可用 → 无可用绑定（含带要求模式而没有可领它的绑定）
    /// → 余额不足；都不满足时为空（截止时按容量不足）。
    /// </summary>
    /// <param name="platformPaused">平台被暂停。</param>
    /// <param name="entryEnabled">平台的 App 入口开启。</param>
    /// <param name="usableBinding">平台有可用的绑定（已批准、active、15 分钟内出现过；带要求模式的任务还要求声明了模式切换且平台开关已打开）。</param>
    /// <param name="creditBlocked">检测没有预留且租户的可用积分不够。</param>
    public static string? Resolve(bool platformPaused, bool entryEnabled, bool usableBinding, bool creditBlocked)
        => platformPaused ? AppTaskBlockReasons.PlatformPaused
            : !entryEnabled ? AppTaskBlockReasons.PlatformUnavailable
            : !usableBinding ? AppTaskBlockReasons.BindingStopped
            : creditBlocked ? AppTaskBlockReasons.CreditInsufficient
            : null;
}
