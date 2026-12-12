using System.Net;
using System.Reflection;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Tests;

/// <summary>后台「来源域名审核」接口不连数据库的契约：401 / 403 先于任何存储调用、缺少版本 400、状态筛选校验、存储错误码透传、操作人传递。</summary>
public sealed class AdminCitationDomainCandidatesApiTests
{
    private const string ClientIp = "198.51.100.12";

    private static IEnumerable<(string Name, Func<AdminCitationDomainCandidatesController, Task<IActionResult>> Call)> AllActions()
    {
        yield return ("Overview", async c => (await c.Overview(default)).Result!);
        yield return ("List", async c => (await c.List("pending_review", "qq", null, 20, default)).Result!);
        yield return ("Get", c => c.Get("insize.cn", default));
        yield return ("Approve", async c => (await c.Approve("insize.cn", new(3), default)).Result!);
        yield return ("BatchApprove", async c => (await c.BatchApprove(new([new("insize.cn", 3)]), default)).Result!);
        yield return ("Reject", async c => (await c.Reject("insize.cn", new(3, "不是网站"), default)).Result!);
        yield return ("Requeue", async c => (await c.Requeue("insize.cn", new(3), default)).Result!);
    }

    private static readonly string[] StoreMethods =
    [
        nameof(ICitationDomainCandidateAdminStore.OverviewAsync), nameof(ICitationDomainCandidateAdminStore.ListAsync),
        nameof(ICitationDomainCandidateAdminStore.GetAsync), nameof(ICitationDomainCandidateAdminStore.ApproveAsync),
        nameof(ICitationDomainCandidateAdminStore.BatchApproveAsync), nameof(ICitationDomainCandidateAdminStore.RejectAsync),
        nameof(ICitationDomainCandidateAdminStore.RequeueAsync),
    ];

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryActionRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        foreach (var (name, call) in AllActions()) AssertError(await call(f.Controller), status, code, name);
        Assert.Empty(f.StoreCalls.Calls);
    }

    [Theory]
    [InlineData(CitationDomainCandidateRules.SchemaNotMigrated, 503)]
    [InlineData("CITATION_DOMAIN_VERSION_CONFLICT", 409)]
    [InlineData("CITATION_DOMAIN_RULE_CONFLICT", 409)]
    [InlineData("CITATION_DOMAIN_INVALID_STATE", 409)]
    [InlineData("CITATION_DOMAIN_INVALID_INPUT", 400)]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        foreach (var method in StoreMethods) f.StoreCalls.Handlers[method] = _ => throw new CollectorStoreException(code, "失败原因", status);
        foreach (var (name, call) in AllActions()) AssertError(await call(f.Controller), status, code, name);
    }

    [Fact]
    public async Task WritesWithoutExpectedVersionAndUnknownStatusFiltersAreRejectedBeforeAnyStoreCall()
    {
        var f = new Fixture();
        var calls = new (string Name, Func<Task<IActionResult>> Call)[]
        {
            ("Approve", async () => (await f.Controller.Approve("insize.cn", new(null), default)).Result!),
            ("Approve(null)", async () => (await f.Controller.Approve("insize.cn", null!, default)).Result!),
            ("BatchApprove", async () => (await f.Controller.BatchApprove(new([new("insize.cn", null)]), default)).Result!),
            ("Reject", async () => (await f.Controller.Reject("insize.cn", new(null), default)).Result!),
            ("Requeue", async () => (await f.Controller.Requeue("insize.cn", null!, default)).Result!),
        };
        foreach (var (name, call) in calls) AssertError(await call(), 400, "CITATION_DOMAIN_INVALID_INPUT", name);
        AssertError((await f.Controller.List("waiting", null, null, 20, default)).Result!, 400, "INVALID_FILTER", "List");
        Assert.Empty(f.StoreCalls.Calls);
    }

    [Fact]
    public async Task WritesPassTheRequestAndTheAuditActor()
    {
        var f = new Fixture();
        f.StoreCalls.Handlers[nameof(ICitationDomainCandidateAdminStore.ApproveAsync)] = _ => Task.FromResult(View());
        var request = new ApproveCitationDomainCandidateRequest(3, "insize.cn", true, CitationWebsiteCategory.Corporate);
        var result = await f.Controller.Approve("insize.cn", request, default);
        Assert.Equal("insize.cn", result.Value?.Domain ?? ((CitationDomainCandidateView)((ObjectResult)result.Result!).Value!).Domain);
        var args = f.StoreCalls.Calls.Single().Args;
        Assert.Equal(("insize.cn", request), ((string)args[0]!, (ApproveCitationDomainCandidateRequest)args[1]!));
        var actor = (AdminActor)args[2]!;
        Assert.Equal((f.AdminId, ClientIp), (actor.UserId, actor.ClientIp));

        f.StoreCalls.Handlers[nameof(ICitationDomainCandidateAdminStore.ListAsync)] = _ =>
            Task.FromResult(new CursorPage<CitationDomainCandidateView>([View()], null));
        await f.Controller.List("Pending_Review", null, null, 20, default);
        Assert.Equal(CitationDomainCandidateStatus.PendingReview, f.StoreCalls.Calls.Last().Args[0]);
    }

    [Fact]
    public void ViewSerializesStableWireNames()
    {
        var json = JsonSerializer.Serialize(View(), new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        Assert.Contains("\"status\":\"pending_review\"", json);
        Assert.Contains("\"siteType\":\"brand_site\"", json);
        Assert.Contains("\"websiteCategory\":\"corporate\"", json);
    }

    private static CitationDomainCandidateView View() => new("insize.cn", CitationDomainCandidateStatus.PendingReview, 7,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null,
        new CitationDomainSuggestionView("insize.cn", true, CitationDomainSiteType.BrandSite, CitationWebsiteCategory.Corporate, 0.9, "官网",
            "gpt-test", DateTimeOffset.UtcNow),
        new CitationDomainEvidenceView("INSIZE", null, null, []), null, 3, DateTimeOffset.UtcNow);

    private static JsonElement ErrorBody(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value).GetProperty("error");

    private static void AssertError(IActionResult result, int status, string code, string action)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.True(objectResult.StatusCode == status, $"{action}：期望 {status}，实际 {objectResult.StatusCode}");
        Assert.Equal(code, ErrorBody(result).GetProperty("code").GetString());
    }

    private static IResearchStore AdminResearch(bool admin)
    {
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return research;
    }

    private sealed class Fixture
    {
        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
            {
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(AdminId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
                context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:" + ClientIp);
            }
            var (store, proxy) = McpStoreProxy.Create<ICitationDomainCandidateAdminStore>();
            StoreCalls = proxy;
            Controller = new AdminCitationDomainCandidatesController(store, AdminResearch(admin))
                { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid AdminId { get; } = Guid.NewGuid();
        internal McpStoreProxy StoreCalls { get; }
        internal AdminCitationDomainCandidatesController Controller { get; }
    }
}
