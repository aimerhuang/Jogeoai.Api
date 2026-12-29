using System.Diagnostics.CodeAnalysis;

namespace Jogeoai.Application;

/// <summary>
/// 发送体检报告邮件。发件凭据只由服务端配置（配置节 <c>Email</c>）提供，链接的站点地址取 <c>Auth:PasswordReset:SiteUrl</c>；
/// 实现不得记录收件地址、链接、令牌或附件内容。
/// </summary>
public interface IFreeCheckEmailSender
{
    /// <summary>发件配置与站点地址是否都齐全；不齐全时体检入口不可用，避免收了邮箱却发不出报告。</summary>
    bool IsConfigured { get; }

    /// <summary>生成报告页地址 <c>{站点}/check/{令牌}</c>；站点地址未配置或无效时返回 false。</summary>
    bool TryBuildReportUrl(string token, [NotNullWhen(true)] out string? url);

    /// <summary>
    /// 发送报告已完成的邮件，正文含报告链接与到期日；<paramref name="pdf"/> 为空（生成失败）时只发链接。
    /// 未配置时抛出 503 EMAIL_NOT_CONFIGURED，发送失败时抛出 503 EMAIL_SEND_FAILED。
    /// </summary>
    Task SendReportAsync(string email, string reportUrl, DateTimeOffset expiresAt, byte[]? pdf, CancellationToken cancellationToken = default);

    /// <summary>一条回答都没有取得时发送的邮件：如实说明本次没有取得回答，不附 PDF。错误同 <see cref="SendReportAsync"/>。</summary>
    Task SendNoAnswerAsync(string email, string reportUrl, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
}
