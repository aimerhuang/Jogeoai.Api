using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Jogeoai.Tests;

/// <summary>体检报告邮件的标题、正文、附件、报告链接与配置检查。只组装邮件；唯一的连接尝试指向本机没有服务的端口。</summary>
public sealed class FreeCheckEmailSenderTests
{
    private const string Email = "buyer@example.test";
    private const string Url = "https://site.example.test/check/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    // Already the 24th in Beijing.
    private static readonly DateTimeOffset Expires = new(2027, 1, 23, 16, 30, 0, TimeSpan.Zero);

    private static RegistrationEmailSender Sender(string? site = "https://site.example.test", Action<RegistrationEmailOptions>? change = null,
        ILogger<RegistrationEmailSender>? logger = null, Func<MimeMessage, Task>? outbox = null)
    {
        var options = new RegistrationEmailOptions { Username = "sender@163.com", Password = "test-only" };
        change?.Invoke(options);
        return new(Options.Create(options), Options.Create(new PasswordResetOptions { SiteUrl = site }), logger) { Outbox = outbox };
    }

    // What the receiving side sees: written out and parsed again.
    private static MimeMessage Delivered(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        stream.Position = 0;
        return MimeMessage.Load(stream);
    }

    private static string Text(MimeMessage message) => message.TextBody!.ReplaceLineEndings("\n").TrimEnd('\n');

    // PRD R1.4: the PDF is attached; the text holds the link and its last day in Beijing time.
    [Fact]
    public void TheReportMailCarriesTheLinkItsLastDayAndThePdf()
    {
        var pdf = Encoding.UTF8.GetBytes("%PDF-1.7\r\n.\r\n\0中文\n--boundary\n");
        var mail = Delivered(Sender().BuildReport(Email, Url, Expires, pdf));
        Assert.Equal("你的 AI 搜索品牌可见度体检报告", mail.Subject);
        var from = Assert.IsType<MailboxAddress>(Assert.Single(mail.From));
        Assert.Equal(("Jogeo AI", "sender@163.com"), (from.Name, from.Address));
        Assert.Equal(Email, Assert.IsType<MailboxAddress>(Assert.Single(mail.To)).Address);
        Assert.Equal($"""
            你好：

            你在 Jogeo AI 提交的品牌可见度体检已经完成，报告见附件（PDF）。

            也可以在网页查看，注册后能看到每条回答的全文和引用链接：

            {Url}

            链接在 2027-01-24 前有效。

            这封邮件只用来发送你提交的体检报告，报告里的品牌、品类和竞品名称由提交的人填写，我们没有核实。如果不是你本人提交的，请忽略这封邮件。
            """.ReplaceLineEndings("\n"), Text(mail));

        var attachment = Assert.IsType<MimePart>(Assert.Single(mail.Attachments));
        Assert.Equal(("application/pdf", "ai-visibility-report.pdf", ContentEncoding.Base64),
            (attachment.ContentType.MimeType, attachment.FileName, attachment.ContentTransferEncoding));
        Assert.Equal(ContentDisposition.Attachment, attachment.ContentDisposition!.Disposition);
        using var content = new MemoryStream();
        attachment.Content!.DecodeTo(content);
        Assert.Equal(pdf, content.ToArray());
    }

    // PRD R1.6: without a PDF the mail does not mention one.
    [Fact]
    public void WithoutAPdfTheReportMailOnlyPointsToTheWebPage()
    {
        var mail = Delivered(Sender().BuildReport(Email, Url, Expires, null));
        Assert.Equal("你的 AI 搜索品牌可见度体检报告", mail.Subject);
        Assert.Equal($"""
            你好：

            你在 Jogeo AI 提交的品牌可见度体检已经完成，报告可以在网页查看。

            注册后能看到每条回答的全文和引用链接：

            {Url}

            链接在 2027-01-24 前有效。

            这封邮件只用来发送你提交的体检报告，报告里的品牌、品类和竞品名称由提交的人填写，我们没有核实。如果不是你本人提交的，请忽略这封邮件。
            """.ReplaceLineEndings("\n"), Text(mail));
        Assert.IsType<TextPart>(mail.Body);
    }

    [Fact]
    public void WithoutAnyAnswerTheMailSaysSoAndHasNoAttachment()
    {
        var mail = Delivered(Sender().BuildNoAnswer(Email, Url, Expires));
        Assert.Equal("你的 AI 搜索品牌可见度体检结果", mail.Subject);
        Assert.Equal($"""
            你好：

            你在 Jogeo AI 提交的品牌可见度体检已经结束，但这次没有从 AI 平台取得可用的回答，所以没有报告。

            这不代表 AI 不了解你的品牌。检测明细可以在网页查看：

            {Url}

            链接在 2027-01-24 前有效。你也可以改天再提交一次。

            这封邮件只用来发送你提交的体检报告，报告里的品牌、品类和竞品名称由提交的人填写，我们没有核实。如果不是你本人提交的，请忽略这封邮件。
            """.ReplaceLineEndings("\n"), Text(mail));
        Assert.IsType<TextPart>(mail.Body);
    }

    // The mails that existed before the report (codes, password links, notices) go through the same assembly: still one plain-text part.
    // The way the mail job sends: through the interface, which must pass everything on.
    [Fact]
    public async Task WhatTheMailJobHandsOverIsWhatIsDelivered()
    {
        var delivered = new List<MimeMessage>();
        IFreeCheckEmailSender sender = Sender(outbox: message => { delivered.Add(Delivered(message)); return Task.CompletedTask; });
        await sender.SendReportAsync(Email, Url, Expires, [1, 2, 3]);
        await sender.SendReportAsync(Email, Url, Expires, null);
        await sender.SendNoAnswerAsync(Email, Url, Expires);
        Assert.Equal(["你的 AI 搜索品牌可见度体检报告", "你的 AI 搜索品牌可见度体检报告", "你的 AI 搜索品牌可见度体检结果"], delivered.Select(message => message.Subject));
        Assert.All(delivered, message => Assert.Equal((Email, true, true), (message.To.Mailboxes.Single().Address, Text(message).Contains(Url), Text(message).Contains("2027-01-24"))));
        Assert.Equal([1, 0, 0], delivered.Select(message => message.Attachments.Count()));
        using var content = new MemoryStream();
        ((MimePart)delivered[0].Attachments.Single()).Content!.DecodeTo(content);
        Assert.Equal([1, 2, 3], content.ToArray());
    }

    [Fact]
    public void AMailWithoutAnAttachmentStaysOnePlainTextPart()
    {
        var mail = Sender().Build("user@example.test", "Jogeo AI 重置密码", "你好：\n\n第二行");
        var body = Assert.IsType<TextPart>(mail.Body);
        Assert.Equal(("text/plain", "utf-8", "你好：\n\n第二行"), (body.ContentType.MimeType, body.ContentType.Charset, body.Text));
        Assert.Equal(["From", "Date", "Subject", "Message-Id", "To"], mail.Headers.Select(header => header.Field));
        Assert.Empty(mail.Attachments);
    }

    [Theory]
    [InlineData("http://localhost:3000", "http://localhost:3000/check/")]
    [InlineData("  https://app.example.test/  ", "https://app.example.test/check/")]
    [InlineData("https://example.test/console", "https://example.test/console/check/")]
    public void TheReportLinkIsThePageOfTheConfiguredSite(string site, string page)
    {
        IFreeCheckEmailSender sender = Sender(site);
        var token = FreeCheckDefinition.NewToken();
        Assert.True(sender.IsConfigured);
        Assert.True(sender.TryBuildReportUrl(token, out var url));
        Assert.Equal(page + token, url);
    }

    // PRD R1.1: an address is only accepted when a report could really be sent.
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("site.example.test")]
    [InlineData("ftp://site.example.test")]
    [InlineData("https://site.example.test?from=mail")]
    [InlineData("https://site.example.test#top")]
    public void WithoutAUsableSiteAddressNothingCanBeSent(string? site)
    {
        IFreeCheckEmailSender sender = Sender(site);
        Assert.False(sender.IsConfigured);
        Assert.False(sender.TryBuildReportUrl(FreeCheckDefinition.NewToken(), out var url));
        Assert.Null(url);
        IFreeCheckEmailSender noSite = new RegistrationEmailSender(Options.Create(new RegistrationEmailOptions { Username = "sender@163.com", Password = "test-only" }));
        Assert.False(noSite.IsConfigured);
        Assert.False(noSite.TryBuildReportUrl(FreeCheckDefinition.NewToken(), out _));
    }

    [Theory]
    [InlineData("", 465, "sender@163.com", "test-only")]
    [InlineData("smtp.163.com", 587, "sender@163.com", "test-only")]
    [InlineData("smtp.163.com", 465, "", "test-only")]
    [InlineData("smtp.163.com", 465, "sender@163.com", " ")]
    public async Task IncompleteMailSettingsAreReportedBeforeAnyConnection(string host, int port, string username, string password)
    {
        IFreeCheckEmailSender sender = Sender(change: options => (options.Host, options.Port, options.Username, options.Password) = (host, port, username, password));
        Assert.False(sender.IsConfigured);
        foreach (var send in new[] { () => sender.SendReportAsync(Email, Url, Expires, [1]), () => sender.SendNoAnswerAsync(Email, Url, Expires) })
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(send);
            Assert.Equal(("EMAIL_NOT_CONFIGURED", 503, "邮件服务尚未配置，暂时无法发送体检报告。"), (error.Code, error.StatusCode, error.Message));
        }
    }

    [Theory]
    [InlineData(Email, true)]
    // The registration rule accepts this address, but the mail library cannot read it: the form refuses it, and a row that has it anyway ends as a
    // failed delivery instead of an exception.
    [InlineData("buyer.@example.test", false)]
    public async Task AnUnreachableServerOrAnUnreadableAddressIsASendFailureForBothMails(string email, bool acceptedByTheForm)
    {
        // Nothing listens on this local port; a refused connection comes back at once.
        var logger = new AppLeaseSqlTests.ListLogger<RegistrationEmailSender>();
        IFreeCheckEmailSender sender = Sender(change: options => options.Host = "127.0.0.1", logger: logger);
        Assert.Equal(email, IdentityStore.NormalizeEmail(email));
        if (acceptedByTheForm) Assert.Equal(email, FreeCheckStore.NormalizeEmail(email));
        else Assert.Equal("email", Assert.Throws<FreeCheckInputException>(() => FreeCheckStore.NormalizeEmail(email)).Field);
        foreach (var send in new[] { () => sender.SendReportAsync(email, Url, Expires, [1]), () => sender.SendNoAnswerAsync(email, Url, Expires) })
        {
            var error = await Assert.ThrowsAsync<CollectorStoreException>(send);
            Assert.Equal(("EMAIL_SEND_FAILED", 503, "体检报告邮件发送失败。"), (error.Code, error.StatusCode, error.Message));
            Assert.Null(error.InnerException);
        }
        // Why it failed is only in the log, as a type and an SMTP status: nothing that could name the recipient.
        Assert.Equal(acceptedByTheForm ? 2 : 0, logger.Warnings.Count);
        Assert.All(logger.Warnings, line => Assert.Matches("EmailDeliveryFailed error=\\w*(Socket|IO)Exception smtpStatus=\\(null\\)$", line));
    }
}
