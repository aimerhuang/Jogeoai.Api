namespace Jogeoai.Api;

/// <summary>
/// 公开榜单页面（/rankings 下的 HTML）的瞬时限流，做法同 <see cref="FreeCheckRateLimit"/>：1 分钟固定窗口、不排队。
/// 只有经受信代理转发的请求才按客户端 IP 分桶；不能确定 IP 时全部来源共用一个较宽的桶。
/// 数值来自 <c>PublicRanking:RateLimit</c>（默认每 IP 120 次、共用 1,200 次），超出返回 429。
/// </summary>
public static class PublicRankingRateLimit
{
    /// <summary>公开榜单页面的限流策略。</summary>
    public const string Read = "public-ranking-read";

    /// <summary>注册公开榜单页面的限流策略。</summary>
    /// <param name="options">限流配置。</param>
    public static void AddPublicRankingPolicies(this RateLimiterOptions options)
        => options.AddPolicy(Read, Partition);

    private static RateLimitPartition<string> Partition(HttpContext context)
    {
        var limits = context.RequestServices.GetService<IOptions<PublicRankingOptions>>()?.Value.RateLimit ?? new PublicRankingRateLimitOptions();
        var ip = FreeCheckRateLimit.ClientIp(context);
        // "unknown" 不会与地址冲突：真实的键总是解析过的 IP 字面量。
        return RateLimitPartition.GetFixedWindowLimiter(ip ?? "unknown", _ => new FixedWindowRateLimiterOptions
            { PermitLimit = ip is null ? limits.SharedPerMinute : limits.PerIpPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }
}
