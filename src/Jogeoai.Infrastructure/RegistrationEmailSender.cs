using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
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
/// 通过 SMTP 隐式 TLS 发送注册验证邮件、密码重置邮件（管理员发起 / 自助申请）、「密码已修改」通知、谷歌账号绑定 / 解绑通知与体检报告邮件（可带 PDF 附件；
/// 配置节 <c>Email</c>，共用连接、认证与发送逻辑）；不记录验证码、重置链接、报告链接、收件地址、附件、授权码或协议内容。错误码统一为 503 EMAIL_NOT_CONFIGURED / EMAIL_SEND_FAILED；
/// 真实原因只以异常类型与 SMTP 状态码写进日志 4407。
/// </summary>
/// <param name="options">SMTP 配置。</param>
/// <param name="site">链接的站点地址；省略时体检报告邮件视为未配置。</param>
/// <param name="logger">可选日志；只记录发送失败的原因类型。</param>
public sealed class RegistrationEmailSender(IOptions<RegistrationEmailOptions> options, IOptions<PasswordResetOptions>? site = null,
    ILogger<RegistrationEmailSender>? logger = null)
    : IRegistrationEmailSender, IPasswordResetEmailSender, IExternalIdentityEmailSender, IFreeCheckEmailSender
{
    private static readonly EventId DeliveryFailedEvent = new(4407, "EmailDeliveryFailed");
    private const string ExternalIdentityNotifyFailedMessage = "谷歌账号绑定通知邮件发送失败。";
    private const string RegistrationNotConfiguredMessage = "验证邮件服务尚未配置，请联系管理员。";
    private const string RegistrationSendFailedMessage = "验证邮件发送失败，请稍后重试或联系管理员。";
    private const string PasswordResetNotConfiguredMessage = "邮件服务尚未配置，暂时无法发送重置密码邮件，请联系管理员。";
    private const string PasswordResetSendFailedMessage = "重置密码邮件发送失败，请稍后重试。";
    private const string PasswordChangedSendFailedMessage = "密码已修改通知邮件发送失败。";
    private const string FreeCheckNotConfiguredMessage = "邮件服务尚未配置，暂时无法发送体检报告。";
    private const string FreeCheckSendFailedMessage = "体检报告邮件发送失败。";
    private const string FreeCheckPdfName = "ai-visibility-report.pdf";
    private const string FreeCheckClosing = "这封邮件只用来发送你提交的体检报告，报告里的品牌、品类和竞品名称由提交的人填写，我们没有核实。如果不是你本人提交的，请忽略这封邮件。";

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

    /// <inheritdoc />
    void IPasswordResetEmailSender.EnsureConfigured() => EnsureConfigured(PasswordResetNotConfiguredMessage);

    /// <inheritdoc />
    public Task SendSelfServiceLinkAsync(string email, string link, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var minutes = (int)PasswordResetRules.LinkLifetime.TotalMinutes;
        return SendAsync(email, "Jogeo AI 重置密码",
            $"你好：\n\n你申请了重置 Jogeo AI 账号的密码。请打开下面的链接设置新密码：\n\n{link}\n\n"
            + $"链接 {minutes} 分钟内有效，且只能使用一次。设置新密码后，你在所有设备上的登录都会失效，需要使用新密码重新登录。\n"
            + "如果不是你本人操作，请忽略此邮件，密码不会改变。",
            PasswordResetNotConfiguredMessage, PasswordResetSendFailedMessage, cancellationToken);
    }

    /// <inheritdoc />
    public Task SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default)
    {
        // China has no daylight saving time: a fixed +08:00 offset avoids depending on the container's time zone data.
        var beijing = changedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return SendAsync(email, "Jogeo AI 密码已修改",
            $"你好：\n\n你的 Jogeo AI 账号密码已于 {beijing}（北京时间）修改成功。除修改密码时使用的设备外，其他设备上的登录都已退出。\n\n"
            + "如果不是你本人操作，请立即在登录页通过「忘记密码」重置密码，并联系管理员。",
            PasswordResetNotConfiguredMessage, PasswordChangedSendFailedMessage, cancellationToken);
    }

    /// <inheritdoc />
    public Task SendGoogleLinkedAsync(string email, DateTimeOffset linkedAt, CancellationToken cancellationToken = default)
        => SendAsync(email, "Jogeo AI 已绑定谷歌账号",
            $"你好：\n\n你的 Jogeo AI 账号已于 {Beijing(linkedAt)}（北京时间）绑定谷歌账号，之后可以使用「使用谷歌账号登录」直接登录。\n\n"
            + "如果不是你本人操作，请立即登录后在「账号与安全」里解绑谷歌账号、修改密码，并联系管理员。",
            PasswordResetNotConfiguredMessage, ExternalIdentityNotifyFailedMessage, cancellationToken);

    /// <inheritdoc />
    public Task SendGoogleUnlinkedAsync(string email, DateTimeOffset unlinkedAt, CancellationToken cancellationToken = default)
        => SendAsync(email, "Jogeo AI 已解绑谷歌账号",
            $"你好：\n\n你的 Jogeo AI 账号已于 {Beijing(unlinkedAt)}（北京时间）解绑谷歌账号，之后请使用邮箱和密码登录。\n\n"
            + "如果不是你本人操作，请立即修改密码，并联系管理员。",
            PasswordResetNotConfiguredMessage, ExternalIdentityNotifyFailedMessage, cancellationToken);

    /// <inheritdoc />
    bool IFreeCheckEmailSender.IsConfigured => HasSmtpSettings() && site?.Value.TryBuildPageLink("/", out _) == true;

    /// <inheritdoc />
    bool IFreeCheckEmailSender.TryBuildReportUrl(string token, [NotNullWhen(true)] out string? url)
    {
        url = null;
        return site is not null && site.Value.TryBuildPageLink($"/check/{Uri.EscapeDataString(token)}", out url);
    }

    /// <inheritdoc />
    Task IFreeCheckEmailSender.SendReportAsync(string email, string reportUrl, DateTimeOffset expiresAt, byte[]? pdf, CancellationToken cancellationToken)
        => SendFreeCheckAsync(email, () => BuildReport(email, reportUrl, expiresAt, pdf), cancellationToken);

    /// <inheritdoc />
    Task IFreeCheckEmailSender.SendNoAnswerAsync(string email, string reportUrl, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        => SendFreeCheckAsync(email, () => BuildNoAnswer(email, reportUrl, expiresAt), cancellationToken);

    private async Task SendFreeCheckAsync(string email, Func<MimeMessage> build, CancellationToken cancellationToken)
    {
        EnsureConfigured(FreeCheckNotConfiguredMessage);
        // The form refuses such addresses (FreeCheckStore.NormalizeEmail); a row written by hand must still end as a failed delivery.
        if (!MailboxAddress.TryParse(email, out _)) throw new CollectorStoreException("EMAIL_SEND_FAILED", FreeCheckSendFailedMessage, 503);
        await DeliverAsync(build(), FreeCheckSendFailedMessage, cancellationToken);
    }

    /// <summary>报告已完成的邮件；<paramref name="pdf"/> 为空时只给链接。标题与正文固定，不含访客填写的品牌、品类或竞品。</summary>
    internal MimeMessage BuildReport(string email, string reportUrl, DateTimeOffset expiresAt, byte[]? pdf)
        => Build(email, "你的 AI 搜索品牌可见度体检报告", "你好：\n\n"
            + (pdf is null
                ? "你在 Jogeo AI 提交的品牌可见度体检已经完成，报告可以在网页查看。\n\n注册后能看到每条回答的全文和引用链接："
                : "你在 Jogeo AI 提交的品牌可见度体检已经完成，报告见附件（PDF）。\n\n也可以在网页查看，注册后能看到每条回答的全文和引用链接：")
            + $"\n\n{reportUrl}\n\n链接在 {Beijing(expiresAt, "yyyy-MM-dd")} 前有效。\n\n{FreeCheckClosing}", pdf);

    /// <summary>一条回答都没有取得时的邮件，不带附件。</summary>
    internal MimeMessage BuildNoAnswer(string email, string reportUrl, DateTimeOffset expiresAt)
        => Build(email, "你的 AI 搜索品牌可见度体检结果",
            "你好：\n\n你在 Jogeo AI 提交的品牌可见度体检已经结束，但这次没有从 AI 平台取得可用的回答，所以没有报告。\n\n"
            + $"这不代表 AI 不了解你的品牌。检测明细可以在网页查看：\n\n{reportUrl}\n\n链接在 {Beijing(expiresAt, "yyyy-MM-dd")} 前有效。你也可以改天再提交一次。\n\n{FreeCheckClosing}");

    // China has no daylight saving time: a fixed +08:00 offset avoids depending on the container's time zone data.
    private static string Beijing(DateTimeOffset value, string format = "yyyy-MM-dd HH:mm")
        => value.ToOffset(TimeSpan.FromHours(8)).ToString(format, CultureInfo.InvariantCulture);

    private bool HasSmtpSettings()
    {
        var settings = options.Value;
        return !string.IsNullOrWhiteSpace(settings.Host) && settings.Port == 465
            && MailboxAddress.TryParse(settings.Username, out _)
            && !string.IsNullOrWhiteSpace(settings.Password);
    }

    private void EnsureConfigured(string message)
    {
        if (!HasSmtpSettings()) throw new CollectorStoreException("EMAIL_NOT_CONFIGURED", message, 503);
    }

    private async Task SendAsync(string email, string subject, string text, string notConfiguredMessage, string sendFailedMessage,
        CancellationToken cancellationToken)
    {
        EnsureConfigured(notConfiguredMessage);
        await DeliverAsync(Build(email, subject, text), sendFailedMessage, cancellationToken);
    }

    /// <summary>每封邮件共用的组装：纯文本正文；带 PDF 时正文之后加一个附件。</summary>
    internal MimeMessage Build(string email, string subject, string text, byte[]? pdf = null)
    {
        var settings = options.Value;
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(settings.FromName, settings.Username));
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = subject;
        var body = new TextPart("plain") { Text = text };
        message.Body = pdf is null ? body : new Multipart("mixed")
        {
            body,
            new MimePart("application", "pdf")
            {
                Content = new MimeContent(new MemoryStream(pdf, writable: false)),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = FreeCheckPdfName
            }
        };
        return message;
    }

    /// <summary>测试用：代替 SMTP 接收组装好的邮件；为空时正常发信。</summary>
    internal Func<MimeMessage, Task>? Outbox { get; init; }

    // Shared connect / authenticate / send. The 20 s timeout and the "accepted means sent" rule apply to every mail.
    private async Task DeliverAsync(MimeMessage message, string sendFailedMessage, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (Outbox is not null)
            {
                await Outbox(message);
                return;
            }
            using var client = new SmtpClient();
            await client.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.SslOnConnect, timeout.Token);
            await client.AuthenticateAsync(settings.Username, settings.Password, timeout.Token);
            await client.SendAsync(message, timeout.Token);
            // 邮件已被服务端接受；QUIT 失败不能把已发送邮件误报为失败。
            try { await client.DisconnectAsync(true, timeout.Token); }
            catch { /* Dispose 负责关闭连接。 */ }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Callers and visitors get one error code for everything. The type and the SMTP status tell a wrong password, a certificate problem and a refused
            // recipient apart; the message is left out because servers quote the address in it.
            logger?.LogWarning(DeliveryFailedEvent, "EmailDeliveryFailed error={ErrorType} smtpStatus={SmtpStatus}", exception.GetType().Name,
                (int?)(exception as SmtpCommandException)?.StatusCode);
            throw new CollectorStoreException("EMAIL_SEND_FAILED", sendFailedMessage, 503);
        }
    }
}
