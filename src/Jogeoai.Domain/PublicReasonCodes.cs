namespace Jogeoai.Domain;

/// <summary>
/// 采集原因码与说明的对外投影（Trellis 12-23-domestic-channel-unify，design §9.4）：库内旧码与原文不改写，客户接口、错误提示与 MCP 只返回这里的取值，
/// 不出现采集渠道与服务商。后台任务监控仍读原码。纯函数。
/// </summary>
public static class PublicReasonCodes
{
    /// <summary>未获取到足够的引用来源。</summary>
    public const string Citations = "NOT_COLLECTED_CITATIONS";

    /// <summary>采集容量不足，没有排到。</summary>
    public const string Capacity = "NOT_COLLECTED_CAPACITY";

    /// <summary>积分不足。</summary>
    public const string Credit = "NOT_COLLECTED_CREDIT";

    /// <summary>平台的采集账号不可用。</summary>
    public const string Binding = "NOT_COLLECTED_BINDING";

    /// <summary>平台的采集被暂停或停用。</summary>
    public const string Platform = "NOT_COLLECTED_PLATFORM";

    /// <summary>尝试采集但没有成功。</summary>
    public const string Failed = "NOT_COLLECTED_FAILED";

    /// <summary>平台暂不可用，与保存配置时的错误码相同。</summary>
    public const string PlatformUnavailable = PlatformConfigRules.UnavailableCode;

    /// <summary>全部对外取值。</summary>
    public static IReadOnlyList<string> All { get; } = [Citations, Capacity, Credit, Binding, Platform, Failed, PlatformUnavailable];

    /// <summary>检测或运行上保存的错误码：为空时返回空，不认识的一律为 <see cref="Failed"/>。</summary>
    /// <param name="stored">visibility_checks.error_code 或 visibility_runs.error_code。</param>
    public static string? Code(string? stored) => string.IsNullOrWhiteSpace(stored) ? null : stored switch
    {
        AppNotCollectedCodes.Citations => Citations,
        AppNotCollectedCodes.Capacity => Capacity,
        AppNotCollectedCodes.Credit => Credit,
        AppNotCollectedCodes.Binding => Binding,
        AppNotCollectedCodes.Platform => Platform,
        _ => Slot(stored) ?? Failed,
    };

    /// <summary>计划时隙的跳过原因码或说明码：积分不足、平台暂不可用有对外取值，其余（未到期、已采集、内容为空等）返回空。</summary>
    /// <param name="stored">schedule_slots.skip_code。</param>
    public static string? Slot(string? stored) => stored switch
    {
        "CREDIT_INSUFFICIENT" or "CREDIT_PARTIAL" => Credit,
        CollectionChannelRules.DisabledCode or CollectionChannelRules.TargetsSkippedCode or ModelVisibilityRules.DisabledCode
            or ModelVisibilityRules.TargetsSkippedCode or "APP_PLATFORM_UNAVAILABLE" or "APP_CHANNEL_NOT_OPEN" or "TARGET_UNAVAILABLE"
            or "CLORO_KEY_POOL_EXHAUSTED" or "CLORO_TARGETS_SKIPPED" or "PROVIDER_TARGETS_SKIPPED" => PlatformUnavailable,
        _ => null,
    };

    /// <summary>对外原因码的中文说明；为空时返回空。</summary>
    /// <param name="code">对外原因码。</param>
    public static string? Message(string? code) => code switch
    {
        null => null,
        Citations => "未获取到足够的引用来源。",
        Capacity => "本周期内没有排到采集。",
        Credit => "积分不足，未采集。",
        Binding or Platform or PlatformUnavailable => "该平台暂不可用，未采集。",
        _ => "多次尝试未成功，未采集到回答。",
    };

    /// <summary>
    /// 一条检测对外的错误码与说明：只有失败与未采集的检测才有；还没结束的检测可能带着上一次尝试的错误，不对外返回。
    /// </summary>
    /// <param name="status">检测状态。</param>
    /// <param name="stored">库内错误码；没有错误码的失败按 <see cref="Failed"/>。</param>
    public static (string? Code, string? Message) Check(string status, string? stored)
    {
        if (status is not ("failed" or "cancelled")) return (null, null);
        var code = Code(stored) ?? Failed;
        return (code, Message(code));
    }

    /// <summary>
    /// 积分流水的说明：每日监控的流水（external_reference 以 monitoring: 开头）不分渠道，预留、结算各用一种说法，退回按未采集原因说明；
    /// 其他流水原样返回。历史流水库内保留原文。
    /// </summary>
    /// <param name="entryType">流水类型。</param>
    /// <param name="externalReference">流水的业务引用。</param>
    /// <param name="stored">库内说明。</param>
    public static string? LedgerReason(CreditLedgerEntryType entryType, string externalReference, string? stored)
    {
        if (!externalReference.StartsWith("monitoring:", StringComparison.Ordinal)) return stored;
        return entryType switch
        {
            CreditLedgerEntryType.Reserve => "AI 回答采集预留",
            CreditLedgerEntryType.Capture => "AI 回答采集",
            CreditLedgerEntryType.Release => ReleaseReason(stored),
            _ => stored,
        };
    }

    // Matched by the wording every version of AppNotCollectedRules.Message has used for the reason; anything else is a plain return.
    private static string ReleaseReason(string? stored) => stored switch
    {
        null => "AI 回答未采集，积分已退回",
        _ when stored.Contains("引用来源", StringComparison.Ordinal) => AppNotCollectedRules.Message(AppNotCollectedCodes.Citations),
        _ when stored.Contains("容量不足", StringComparison.Ordinal) => AppNotCollectedRules.Message(AppNotCollectedCodes.Capacity),
        _ when stored.Contains("积分不足", StringComparison.Ordinal) => AppNotCollectedRules.Message(AppNotCollectedCodes.Credit),
        _ when stored.StartsWith("未采集", StringComparison.Ordinal) && stored.Contains("暂停", StringComparison.Ordinal)
            => AppNotCollectedRules.Message(AppNotCollectedCodes.Platform),
        _ when stored.StartsWith("未采集", StringComparison.Ordinal) && stored.Contains("不可用", StringComparison.Ordinal)
            => AppNotCollectedRules.Message(AppNotCollectedCodes.Binding),
        _ when stored.StartsWith("未采集", StringComparison.Ordinal) && stored.Contains("失败", StringComparison.Ordinal)
            => AppNotCollectedRules.Message(AppNotCollectedCodes.Failed),
        _ => "AI 回答未采集，积分已退回",
    };
}
