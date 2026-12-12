namespace Jogeoai.Application;

/// <summary>发送密码重置邮件，发件凭据仅由服务端配置（配置节 <c>Email</c>）提供；实现不得记录收件地址、链接或令牌。</summary>
public interface IPasswordResetEmailSender
{
    /// <summary>
    /// 向指定邮箱发送含一次性重置链接的邮件。发件配置缺失时抛出 503 EMAIL_NOT_CONFIGURED，发送失败时抛出 503 EMAIL_SEND_FAILED。
    /// </summary>
    /// <param name="email">收件邮箱（用户的注册邮箱）。</param>
    /// <param name="link">重置链接。</param>
    /// <param name="expiresAt">链接过期时间（UTC）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
}
