namespace Jogeoai.Domain;

/// <summary>
/// 安卓网页自动验证题的固定契约（迁移 071 的种子）：系统租户、系统品牌、验证提问及其当前版本，发起方、幂等键与失败退避。
/// 系统租户没有成员，品牌侧的统计、回答记录和运行列表都按品牌读取，看不到验证题；分析入队对系统租户跳过。
/// </summary>
public static class CollectorVerificationDefinition
{
    /// <summary>承载全部验证题的系统租户。</summary>
    public static readonly Guid TenantId = Guid.Parse("e01a0710-0000-4000-8000-000000000071");

    /// <summary>系统品牌（网页采集验证）。</summary>
    public static readonly Guid SiteId = Guid.Parse("e01a0710-0000-4000-8000-000000000072");

    /// <summary>验证提问：最近一周国内有哪些值得关注的科技新闻？请列出来源。</summary>
    public static readonly Guid PromptId = Guid.Parse("e01a0710-0000-4000-8000-000000000073");

    /// <summary>验证提问的当前版本。</summary>
    public static readonly Guid PromptVersionId = Guid.Parse("e01a0710-0000-4000-8000-000000000074");

    /// <summary>验证运行的发起方（visibility_runs.requested_by）。</summary>
    public const string RequestedBy = "web-verification";

    /// <summary>
    /// 验证运行的幂等键：web-verify:{绑定}:{validation_since}:{verify_attempts}。同一条绑定的同一次验证只建一次单；
    /// 声明值变化（validation_since 变化）或上一次失败（verify_attempts 加一）后换一个键。
    /// </summary>
    /// <param name="bindingId">被验证的绑定。</param>
    /// <param name="validationSince">绑定当前的验证起点，数据库按 %Y-%m-%dT%H:%i:%s.%fZ 格式化的文本。</param>
    /// <param name="attempts">绑定当前已失败的验证次数。</param>
    public static string IdempotencyKey(Guid bindingId, string validationSince, int attempts)
        => $"web-verify:{bindingId:D}:{validationSince}:{attempts}";

    /// <summary>验证失败后的退避：第 1 次 5 分钟，第 2 次 15 分钟，之后每 60 分钟一次。</summary>
    /// <param name="attempts">加上本次之后的失败次数（从 1 开始）。</param>
    public static TimeSpan Backoff(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromMinutes(5),
        2 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(60),
    };

    /// <summary>验证题止于哪个阶段：未开始、发题前、发题后、读取回答，以及回答已入库但证据不符（账号或契约与绑定当前值不同）。</summary>
    public static readonly IReadOnlyList<string> Stages = ["not_started", "before_send", "after_send", "read_answer", "result_mismatch"];

    /// <summary>
    /// 由验证任务的最终状态推断失败阶段。<paramref name="succeeded"/> 为真表示回答入库但没有通过证据核对。
    /// 没有尝试或排队到期未开始为 not_started；没登记发送意图为 before_send；读取或回传阶段失败为 read_answer；其余为 after_send。
    /// </summary>
    /// <param name="succeeded">任务是否成功入库。</param>
    /// <param name="lastErrorCode">任务的最后错误码。</param>
    /// <param name="attempted">最后一次租约是否有尝试记录。</param>
    /// <param name="intent">最后一次尝试是否登记了发送意图。</param>
    /// <param name="failurePhase">最后一次尝试上报的失败阶段（open、input、send、read、upload）。</param>
    public static string FailureStage(bool succeeded, string? lastErrorCode, bool attempted, bool intent, string? failurePhase)
    {
        if (succeeded) return "result_mismatch";
        if (!attempted || lastErrorCode == "WEB_ANDROID_NOT_STARTED") return "not_started";
        if (!intent) return "before_send";
        return failurePhase is "read" or "upload" ? "read_answer" : "after_send";
    }
}
