using System.Threading.RateLimiting;
using Jogeoai.Api.Security;
using Microsoft.AspNetCore.RateLimiting;

namespace Jogeoai.Api;

/// <summary>
/// 公开体检的瞬时限流：能确定访客地址（经受信代理还原）时按地址分桶；不能确定时全部请求共用一个较宽的桶，
/// 让匿名接口在任何部署下都有突发上限。每日名额另由数据库判定，访客地址不可确定时不做每 IP 的日限额。
/// </summary>
public static class FreeCheckRateLimit
{
    /// <summary>发起体检的限流策略。</summary>
    public const string Create = "free-check-create";
    /// <summary>查询体检的限流策略。</summary>
    public const string Read = "free-check-read";

    /// <summary>返回受信代理转发的客户端地址，无法确定时返回空。</summary>
    public static string? ClientIp(HttpContext context)
    {
        if (!context.Items.ContainsKey(ForwardedHeadersSetup.TrustedPeerKey)) return null;
        var settings = context.RequestServices.GetService<ForwardedHeadersSettings>();
        var ip = CollectorRateLimit.LimitedClient(settings, context.Connection.RemoteIpAddress);
        return (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString();
    }

    /// <summary>访客地址可确定时，每个地址每分钟的创建次数。</summary>
    public const int CreatePerClient = 5;
    /// <summary>访客地址可确定时，每个地址每分钟的读取次数。</summary>
    public const int ReadPerClient = 60;
    /// <summary>访客地址不可确定时，全部来源每分钟合计的创建次数。</summary>
    public const int CreateShared = 30;
    /// <summary>访客地址不可确定时，全部来源每分钟合计的读取次数（一张打开的报告页每分钟轮询 6 次）。</summary>
    public const int ReadShared = 600;

    /// <summary>创建与读取各自独立计算，固定窗口 1 分钟、不排队。</summary>
    public static void AddFreeCheckPolicies(this RateLimiterOptions options)
    {
        options.AddPolicy(Create, context => Partition(context, CreatePerClient, CreateShared));
        options.AddPolicy(Read, context => Partition(context, ReadPerClient, ReadShared));
    }

    private static RateLimitPartition<string> Partition(HttpContext context, int perClient, int shared)
    {
        var ip = ClientIp(context);
        // "unknown" cannot collide with an address: a real key is always a parsed IP literal.
        return RateLimitPartition.GetFixedWindowLimiter(ip ?? "unknown", _ => new FixedWindowRateLimiterOptions
            { PermitLimit = ip is null ? shared : perClient, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }
}
