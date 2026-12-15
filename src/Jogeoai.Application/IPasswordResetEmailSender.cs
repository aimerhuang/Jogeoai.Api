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

    /// <summary>不发信、只检查发件配置是否齐全；缺失时抛出 503 EMAIL_NOT_CONFIGURED。供自助申请接口在同步阶段使用（与账号无关）。</summary>
    void EnsureConfigured();

    /// <summary>
    /// 向用户自己申请重置时的注册邮箱发送含一次性重置链接的邮件（文案为「你申请了重置密码」，并说明不是本人操作时可以忽略）。
    /// 错误同 <see cref="SendLinkAsync"/>。
    /// </summary>
    /// <param name="email">收件邮箱（用户的注册邮箱）。</param>
    /// <param name="link">重置链接。</param>
    /// <param name="expiresAt">链接过期时间（UTC）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendSelfServiceLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>密码修改成功后向注册邮箱发送「密码已修改」通知。错误同 <see cref="SendLinkAsync"/>；调用方只记日志，不影响改密结果。</summary>
    /// <param name="email">收件邮箱（用户的注册邮箱）。</param>
    /// <param name="changedAt">修改时间（UTC），正文按北京时间显示。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default);
}
