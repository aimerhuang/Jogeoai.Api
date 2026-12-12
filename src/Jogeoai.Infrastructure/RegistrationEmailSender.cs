using Jogeoai.Application;
using Jogeoai.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Jogeoai.Infrastructure;

/// <summary>163 SMTP 配置；Password 为邮箱 SMTP 授权码。</summary>
public sealed class RegistrationEmailOptions
{
    public string Host { get; set; } = "smtp.163.com";
    public int Port { get; set; } = 465;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string FromName { get; set; } = "Jogeo AI";
}

/// <summary>
/// 通过 SMTP 隐式 TLS 发送注册验证邮件与密码重置邮件（配置节 <c>Email</c>，两种邮件共用连接、认证与发送逻辑）；
/// 不记录验证码、重置链接、收件地址、授权码或协议内容。错误码统一为 503 EMAIL_NOT_CONFIGURED / EMAIL_SEND_FAILED。
/// </summary>
public sealed class RegistrationEmailSender(IOptions<RegistrationEmailOptions> options) : IRegistrationEmailSender, IPasswordResetEmailSender
{
    private const string RegistrationNotConfiguredMessage = "验证邮件服务尚未配置，请联系管理员。";
    private const string RegistrationSendFailedMessage = "验证邮件发送失败，请稍后重试或联系管理员。";
    private const string PasswordResetNotConfiguredMessage = "邮件服务尚未配置，暂时无法发送重置密码邮件，请联系管理员。";
    private const string PasswordResetSendFailedMessage = "重置密码邮件发送失败，请稍后重试。";

    /// <inheritdoc />
    public void EnsureConfigured() => EnsureConfigured(RegistrationNotConfiguredMessage);

    /// <inheritdoc />
    public Task SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        => SendAsync(email, "Jogeo AI 注册邮箱验证码",
            $"你的 Jogeo AI 注册验证码是：{code}\n\n验证码 10 分钟内有效，仅可使用一次。请勿将验证码转发给他人。\n如果你没有发起注册，请忽略此邮件。",
            RegistrationNotConfiguredMessage, RegistrationSendFailedMessage, cancellationToken);

    /// <inheritdoc />
    public Task SendLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var minutes = (int)PasswordResetRules.LinkLifetime.TotalMinutes;
        return SendAsync(email, "Jogeo AI 重置密码",
            $"你好：\n\n管理员为你的 Jogeo AI 账号发起了密码重置。请打开下面的链接设置新密码：\n\n{link}\n\n"
            + $"链接 {minutes} 分钟内有效，且只能使用一次。设置新密码后，你在所有设备上的登录都会失效，需要使用新密码重新登录。\n"
            + "如果不是你本人请求，请忽略此邮件，密码不会改变。",
            PasswordResetNotConfiguredMessage, PasswordResetSendFailedMessage, cancellationToken);
    }

    private void EnsureConfigured(string message)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.Host) || settings.Port != 465
            || !MailboxAddress.TryParse(settings.Username, out _)
            || string.IsNullOrWhiteSpace(settings.Password))
            throw new CollectorStoreException("EMAIL_NOT_CONFIGURED", message, 503);
    }

    // Shared connect / authenticate / send. The 20 s timeout and the "accepted means sent" rule are unchanged.
    private async Task SendAsync(string email, string subject, string text, string notConfiguredMessage, string sendFailedMessage,
        CancellationToken cancellationToken)
    {
        EnsureConfigured(notConfiguredMessage);
        var settings = options.Value;
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(settings.FromName, settings.Username));
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = text };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var client = new SmtpClient();
            await client.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.SslOnConnect, timeout.Token);
            await client.AuthenticateAsync(settings.Username, settings.Password, timeout.Token);
            await client.SendAsync(message, timeout.Token);
            // 邮件已被服务端接受；QUIT 失败不能把已发送邮件误报为失败。
            try { await client.DisconnectAsync(true, timeout.Token); }
            catch { /* Dispose 负责关闭连接。 */ }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CollectorStoreException("EMAIL_SEND_FAILED", sendFailedMessage, 503);
        }
    }
}
