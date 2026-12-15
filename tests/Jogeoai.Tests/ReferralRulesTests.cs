using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>邀请奖励的纯规则与接口权限（不连库，迁移 082）。</summary>
public sealed class ReferralRulesTests
{
    [Theory]
    [InlineData(" abcd-2345 ", "ABCD2345")]
    [InlineData("K7MX3QPA", "K7MX3QPA")]
    [InlineData("abc", null)]
    [InlineData("ABCD234!", null)]
    [InlineData("１２３４５６７８", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void InviteCodesAreNormalizedOrIgnored(string? input, string? expected)
        => Assert.Equal(expected, ReferralRules.NormalizeCode(input));

    [Fact]
    public void GeneratedCodesSurviveNormalization()
    {
        for (var i = 0; i < 200; i++)
        {
            var code = ReferralRules.GenerateCode();
            Assert.Equal(ReferralRules.CodeLength, code.Length);
            Assert.Equal(code, ReferralRules.NormalizeCode(code));
            Assert.DoesNotContain(code, c => c is 'O' or '0' or 'I' or '1' or 'L');
        }
    }

    [Theory]
    [InlineData("alice@example.com", "a***@example.com")]
    [InlineData("b@x.cn", "b***@x.cn")]
    [InlineData("broken", "***")]
    public void EmailsAreMasked(string email, string expected) => Assert.Equal(expected, ReferralRules.MaskEmail(email));

    [Fact]
    public void OnlyTheSwitchAndANewKnownIpDecideTheReward()
    {
        Assert.Equal(ReferralReason.RewardDisabled, ReferralRules.Decide(0, false, true));
        Assert.Equal(ReferralReason.IpUnknown, ReferralRules.Decide(500, false, false));
        Assert.Equal(ReferralReason.IpNotNew, ReferralRules.Decide(500, true, true));
        Assert.Null(ReferralRules.Decide(500, true, false));
        Assert.Null(ReferralRules.TenantIneligibility(500));
        Assert.Equal(ReferralReason.RewardDisabled, ReferralRules.TenantIneligibility(0));
    }

    [Fact]
    public void ReasonCodesRoundTrip()
    {
        foreach (var reason in Enum.GetValues<ReferralReason>())
            Assert.Equal(reason, ReferralRules.ParseReason(ReferralRules.ToCode(reason)));
        Assert.Null(ReferralRules.ParseReason("other"));
    }

    [Theory]
    [InlineData("member")]
    [InlineData("viewer")]
    public async Task OnlyOwnerOrAdminCanReadReferrals(string role)
    {
        var (controller, store) = Controller(role);
        AssertError(await controller.Summary(default), 403, "CONTENT_FORBIDDEN");
        AssertError(await controller.Invitations(null, 20, default), 403, "CONTENT_FORBIDDEN");
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    public async Task OwnerAndAdminReadTheirOwnTenant(string role)
    {
        var (controller, store) = Controller(role);
        Assert.IsType<OkObjectResult>(await controller.Summary(default));
        Assert.IsType<OkObjectResult>(await controller.Invitations(null, 20, default));
        Assert.Equal([("summary", store.TenantId), ("list", store.TenantId)], store.Calls);
    }

    [Fact]
    public async Task MissingSchemaIsReportedAs503()
    {
        var (controller, store) = Controller("owner");
        store.Failure = new CollectorStoreException(ReferralRules.SchemaNotMigratedCode, "未迁移", 503);
        AssertError(await controller.Summary(default), 503, ReferralRules.SchemaNotMigratedCode);
    }

    [Fact]
    public async Task AnonymousRequestsAreRejected()
    {
        var store = new FakeReferralStore();
        var controller = new ReferralsController(store, Resolver()) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        AssertError(await controller.Summary(default), 401, "AUTHENTICATION_REQUIRED");
        Assert.Empty(store.Calls);
    }

    private static (ReferralsController Controller, FakeReferralStore Store) Controller(string role)
    {
        var store = new FakeReferralStore();
        var context = new DefaultHttpContext();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new(Guid.NewGuid(), "user@example.test", "User", "active", [new TenantMembershipView(store.TenantId, "团队", role, "active")]),
            Guid.NewGuid(), "session");
        return (new ReferralsController(store, Resolver()) { ControllerContext = new() { HttpContext = context } }, store);
    }

    private static TenantContextResolver Resolver() => new(new TestEnvironment());

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static void AssertError(IActionResult result, int status, string code)
    {
        var response = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(response.Value, Json).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class FakeReferralStore : IReferralStore
    {
        public Guid TenantId { get; } = Guid.NewGuid();
        public List<(string, Guid)> Calls { get; } = [];
        public Exception? Failure { get; set; }

        public Task<ReferralSummaryView> GetSummaryAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            Calls.Add(("summary", tenantId));
            return Task.FromResult(new ReferralSummaryView("ABCD2345", true, null, 500, 0, 0, 0));
        }

        public Task<ReferralInvitationPage> ListInvitationsAsync(Guid tenantId, string? cursor, int limit, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            Calls.Add(("list", tenantId));
            return Task.FromResult(new ReferralInvitationPage([], null));
        }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
