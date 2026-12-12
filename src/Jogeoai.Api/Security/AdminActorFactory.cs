namespace Jogeoai.Api.Security;

/// <summary>
/// 从当前请求构造后台审计的操作人上下文。只能在 <see cref="SystemAdministratorAccess"/> 通过之后调用（此时一定有服务端会话）。
/// 客户端 IP 只读 <c>Connection.RemoteIpAddress</c>：受信转发头已由 <c>UseJogeoaiForwardedHeaders</c> 改写，这里不自行解析 X-Forwarded-For。
/// </summary>
public static class AdminActorFactory
{
    /// <summary>当前请求的操作人上下文。</summary>
    /// <param name="httpContext">请求上下文。</param>
    public static AdminActor From(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var session = SessionAuthenticationMiddleware.GetContext(httpContext)
            ?? throw new InvalidOperationException("AdminActorFactory requires an authenticated session.");
        return new AdminActor(session.User.UserId, ClientIp(httpContext.Connection.RemoteIpAddress),
            AdminAuditWriter.SanitizeUserAgent(httpContext.Request.Headers.UserAgent.ToString()));
    }

    /// <summary>客户端 IP 文本；IPv4 映射的 IPv6 地址（::ffff:a.b.c.d）转回 IPv4。</summary>
    /// <param name="address">连接地址。</param>
    public static string? ClientIp(IPAddress? address)
        => address is null ? null : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
}
