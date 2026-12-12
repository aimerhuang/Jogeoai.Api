using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 密码重置与后台用户管理的纯规则（不连数据库）：链接状态的判断顺序与可用条件、重置链接的站点地址校验与令牌位置、
/// 必填原因的边界、有效期与触发间隔常量。
/// </summary>
public sealed class PasswordResetRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LifetimeIntervalAndTokenLimitAreTheDocumentedConstants()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), PasswordResetRules.LinkLifetime);
        Assert.Equal(TimeSpan.FromSeconds(60), PasswordResetRules.MinInterval);
        Assert.Equal(128, PasswordResetRules.MaxTokenLength);
        Assert.Equal(("pending", "used", "expired", "voided"),
            (PasswordResetRules.Pending, PasswordResetRules.Used, PasswordResetRules.Expired, PasswordResetRules.Voided));
        Assert.Equal(("PASSWORD_RESET_SCHEMA_NOT_MIGRATED", "PASSWORD_RESET_TOKEN_INVALID", "PASSWORD_RESET_NOT_CONFIGURED",
                "PASSWORD_RESET_RATE_LIMITED", "PASSWORD_RESET_SUPERSEDED"),
            (PasswordResetRules.SchemaNotMigratedCode, PasswordResetRules.TokenInvalidCode, PasswordResetRules.NotConfiguredCode,
                PasswordResetRules.RateLimitedCode, PasswordResetRules.SupersededCode));
    }

    [Fact]
    public void StatusIsDecidedInTheOrderUsedVoidedExpiredPending()
    {
        var past = Now.AddMinutes(-1);
        var future = Now.AddMinutes(1);
        // Used wins over everything, voided wins over expired.
        Assert.Equal(PasswordResetRules.Used, PasswordResetRules.Status(past, past, past, Now));
        Assert.Equal(PasswordResetRules.Used, PasswordResetRules.Status(past, null, future, Now));
        Assert.Equal(PasswordResetRules.Voided, PasswordResetRules.Status(null, past, past, Now));
        Assert.Equal(PasswordResetRules.Voided, PasswordResetRules.Status(null, past, future, Now));
        Assert.Equal(PasswordResetRules.Expired, PasswordResetRules.Status(null, null, past, Now));
        // The expiry instant itself is already expired.
        Assert.Equal(PasswordResetRules.Expired, PasswordResetRules.Status(null, null, Now, Now));
        Assert.Equal(PasswordResetRules.Pending, PasswordResetRules.Status(null, null, future, Now));
        Assert.Equal(PasswordResetRules.Pending, PasswordResetRules.Status(null, null, Now.AddTicks(10), Now));
    }

    [Fact]
    public void OnlyADeliveredPendingLinkIsUsable()
    {
        var past = Now.AddMinutes(-1);
        var future = Now.AddMinutes(1);
        Assert.True(PasswordResetRules.IsUsable(past, null, null, future, Now));
        Assert.False(PasswordResetRules.IsUsable(null, null, null, future, Now)); // registered, mail not confirmed
        Assert.False(PasswordResetRules.IsUsable(past, past, null, future, Now));
        Assert.False(PasswordResetRules.IsUsable(past, null, past, future, Now));
        Assert.False(PasswordResetRules.IsUsable(past, null, null, Now, Now));
        Assert.False(PasswordResetRules.IsUsable(past, null, null, past, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/reset")]
    [InlineData("localhost:3000")]
    [InlineData("example.test")]
    [InlineData("ftp://example.test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://")]
    [InlineData("https://example.test?env=test")]
    [InlineData("https://example.test/?env=test")]
    [InlineData("https://example.test#top")]
    [InlineData("https://example.test/app#top")]
    public void InvalidSiteUrlsBuildNoLink(string? siteUrl)
    {
        var options = new PasswordResetOptions { SiteUrl = siteUrl };
        Assert.False(options.TryBuildLink("token-value", out var link));
        Assert.Null(link);
    }

    [Fact]
    public void EmptyTokenBuildsNoLink()
    {
        var options = new PasswordResetOptions { SiteUrl = "http://localhost:3000" };
        Assert.False(options.TryBuildLink("", out var link));
        Assert.Null(link);
    }

    [Theory]
    [InlineData("http://localhost:3000", "http://localhost:3000/reset-password")]
    [InlineData("  https://app.example.test/  ", "https://app.example.test/reset-password")]
    [InlineData("https://example.test/console", "https://example.test/console/reset-password")]
    [InlineData("HTTPS://Staging.Example.Test", "HTTPS://Staging.Example.Test/reset-password")]
    public void TheTokenTravelsOnlyInTheFragmentOfTheConfiguredSite(string siteUrl, string page)
    {
        var options = new PasswordResetOptions { SiteUrl = siteUrl };
        const string token = "AbC-123_xyz";
        Assert.True(options.TryBuildLink(token, out var link));
        Assert.Equal($"{page}#token={token}", link);
        var uri = new Uri(link);
        Assert.Equal("", uri.Query);
        Assert.Equal($"#token={token}", uri.Fragment);
        Assert.DoesNotContain(token, uri.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void TokenCharactersOutsideBase64UrlAreEscapedInsideTheFragment()
    {
        var options = new PasswordResetOptions { SiteUrl = "http://localhost:3000" };
        Assert.True(options.TryBuildLink("a+b/c=&d#e", out var link));
        Assert.Equal("http://localhost:3000/reset-password#token=a%2Bb%2Fc%3D%26d%23e", link);
    }

    [Fact]
    public void RequiredReasonIsTrimmedAndMustBeOneToFiveHundredCharacters()
    {
        foreach (var missing in new[] { null, "", "   ", "\t\r\n" })
        {
            var error = Assert.Throws<CollectorStoreException>(() => AdminAuditReason.NormalizeRequired(missing));
            Assert.Equal(("INVALID_REASON", 400), (error.Code, error.StatusCode));
        }
        var tooLong = Assert.Throws<CollectorStoreException>(() => AdminAuditReason.NormalizeRequired(new string('因', 501)));
        Assert.Equal(("INVALID_REASON", 400), (tooLong.Code, tooLong.StatusCode));

        Assert.Equal("x", AdminAuditReason.NormalizeRequired("x"));
        Assert.Equal("客服工单", AdminAuditReason.NormalizeRequired("  客服工单 \n"));
        Assert.Equal(500, AdminAuditReason.NormalizeRequired(new string('因', 500)).Length);
        // Surrounding whitespace does not count towards the limit.
        Assert.Equal(500, AdminAuditReason.NormalizeRequired("  " + new string('因', 500) + "  ").Length);
    }
}
