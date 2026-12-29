using System.Diagnostics.CodeAnalysis;

namespace Jogeoai.Application;

/// <summary>
/// 邮件里前端链接的站点配置（配置节 <c>Auth:PasswordReset</c>），密码重置链接与体检报告链接共用。<see cref="SiteUrl"/> 没有默认值：未配置或无效时发送重置链接返回
/// 503 PASSWORD_RESET_NOT_CONFIGURED，不发邮件，免费体检的入口也不可用。不复用默认指向生产域名的 <c>Blog:SiteUrl</c>，避免本机或测试环境把链接发到生产站点。
/// </summary>
public sealed class PasswordResetOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "Auth:PasswordReset";

    /// <summary>
    /// 前端站点的绝对地址（如 http://localhost:3000），不带查询或片段；重置链接为 <c>{SiteUrl}/reset-password#token={令牌}</c>，
    /// 体检报告链接为 <c>{SiteUrl}/check/{令牌}</c>。
    /// </summary>
    public string? SiteUrl { get; set; }

    /// <summary>
    /// 生成重置链接。令牌放在 URL 片段里：片段不会发送给服务器，不进入前端站点的访问日志，也不会出现在 Referer 中。
    /// 站点地址无效（见 <see cref="TryBuildPageLink"/>）或令牌为空时返回 false。
    /// </summary>
    /// <param name="token">重置令牌（base64url）。</param>
    /// <param name="link">生成的链接；失败时为空。</param>
    public bool TryBuildLink(string token, [NotNullWhen(true)] out string? link)
    {
        link = null;
        return !string.IsNullOrEmpty(token) && TryBuildPageLink($"/reset-password#token={Uri.EscapeDataString(token)}", out link);
    }

    /// <summary>
    /// 生成前端页面的地址 <c>{SiteUrl}{path}</c>。站点地址缺失、不是带主机名的绝对 http(s) 地址、带查询或片段时返回 false。
    /// </summary>
    /// <param name="path">以 / 开头的页面路径，可以带片段；其中的变量由调用方转义。</param>
    /// <param name="link">生成的地址；失败时为空。</param>
    public bool TryBuildPageLink(string path, [NotNullWhen(true)] out string? link)
    {
        link = null;
        var baseUrl = (SiteUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.Length == 0 || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        link = baseUrl + path;
        return true;
    }
}
