namespace Jogeoai.Api;

/// <summary>
/// 官网诊断的瞬时限流：能确定访客地址（经受信代理还原）时按地址分桶，否则全部请求共用一个较宽的桶；分区方式与免费体检一致。
/// </summary>
public static class SiteCheckRateLimit
{
    /// <summary>发起诊断的限流策略。</summary>
    public const string Policy = "site-check";
    /// <summary>轮询进度的限流策略。</summary>
    public const string ReadPolicy = "site-check-read";
    /// <summary>访客地址可确定时，每个地址每分钟的发起次数。</summary>
    public const int PerClient = 5;
    /// <summary>访客地址不可确定时，全部来源每分钟合计的发起次数。</summary>
    public const int Shared = 30;
    /// <summary>访客地址可确定时，每个地址每分钟的轮询次数（一个页面每分钟约 40 次）。</summary>
    public const int ReadPerClient = 150;
    /// <summary>访客地址不可确定时，全部来源每分钟合计的轮询次数。</summary>
    public const int ReadShared = 1_200;

    /// <summary>注册两个策略：固定窗口 1 分钟、不排队。</summary>
    public static void AddSiteCheckPolicy(this RateLimiterOptions options)
    {
        options.AddPolicy(Policy, context => Partition(context, PerClient, Shared));
        options.AddPolicy(ReadPolicy, context => Partition(context, ReadPerClient, ReadShared));
    }

    private static RateLimitPartition<string> Partition(HttpContext context, int perClient, int shared)
    {
        var ip = FreeCheckRateLimit.ClientIp(context);
        return RateLimitPartition.GetFixedWindowLimiter(ip ?? "unknown", _ => new FixedWindowRateLimiterOptions
            { PermitLimit = ip is null ? shared : perClient, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }
}
