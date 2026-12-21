using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>
/// 信源管理「自有域名」接口：viewer 可读、写入（添加 / 备注 / 删除）403 CONTENT_FORBIDDEN 且 Store 零调用；同租户写入者原样转发，
/// 增删成功后返回刷新后的列表；外租户 X-Tenant-Id → 403 TENANT_FORBIDDEN；Store 业务错误按原状态码返回。直接构造 Controller，不连数据库。
/// </summary>
public sealed class OwnedDomainsApiTests
{
    private static readonly OwnedDomainListView EmptyList = new([], new(0, 0, 0), false, 3, false);

    public static TheoryData<string> Writes => new() { "add", "note", "remove" };

    [Fact]
    public async Task ViewerReadsTheList()
    {
        var fixture = new Fixture("viewer");
        fixture.Content.Handlers[nameof(IContentStore.ListOwnedDomainsAsync)] = _ => Task.FromResult(EmptyList);
        var result = Assert.IsType<OkObjectResult>(await fixture.InvokeAsync("list"));
        Assert.Same(EmptyList, result.Value);
        Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, "all", CancellationToken.None }, Assert.Single(fixture.Content.Calls).Args);
        Assert.Empty(fixture.Management.Calls);
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ViewerIsForbiddenBeforeAnyStoreCall(string action)
    {
        var fixture = new Fixture("viewer");
        AssertError(await fixture.InvokeAsync(action), StatusCodes.Status403Forbidden, "CONTENT_FORBIDDEN");
        Assert.Empty(fixture.Content.Calls);
        Assert.Empty(fixture.Management.Calls);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("add")]
    [InlineData("note")]
    [InlineData("remove")]
    public async Task ForeignTenantHeaderIsRejectedBeforeAnyStoreCall(string action)
    {
        var fixture = new Fixture("member");
        fixture.Context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();
        AssertError(await fixture.InvokeAsync(action), StatusCodes.Status403Forbidden, "TENANT_FORBIDDEN");
        Assert.Empty(fixture.Content.Calls);
        Assert.Empty(fixture.Management.Calls);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("admin")]
    [InlineData("owner")]
    public async Task WritersAreForwardedAndAddOrRemoveReturnTheRefreshedList(string role)
    {
        var fixture = new Fixture(role);
        fixture.Content.Handlers[nameof(IContentStore.ListOwnedDomainsAsync)] = _ => Task.FromResult(EmptyList);
        fixture.Management.Handlers[nameof(IManagementStore.AddOwnedDomainAsync)] = _ => Task.FromResult(new OwnedDomainWriteResult("blog.acme.com", 4, 2));
        fixture.Management.Handlers[nameof(IManagementStore.RemoveOwnedDomainAsync)] = _ => Task.FromResult(new OwnedDomainWriteResult("blog.acme.com", 5, 2));
        fixture.Management.Handlers[nameof(IManagementStore.SetOwnedDomainNoteAsync)] = _ => Task.FromResult(new OwnedDomainNoteView("acme.com", "官网"));

        Assert.Same(EmptyList, Assert.IsType<OkObjectResult>(await fixture.InvokeAsync("add")).Value);
        var note = Assert.IsType<OkObjectResult>(await fixture.InvokeAsync("note"));
        Assert.Equal(new OwnedDomainNoteView("acme.com", "官网"), note.Value);
        Assert.Same(EmptyList, Assert.IsType<OkObjectResult>(await fixture.InvokeAsync("remove")).Value);

        var calls = fixture.Management.Calls.ToArray();
        Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, new OwnedDomainCreateRequest("blog.acme.com", "博客", 3), CancellationToken.None },
            calls[0].Args);
        Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, "acme.com", "官网", CancellationToken.None }, calls[1].Args);
        Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, "blog.acme.com", (uint?)4, CancellationToken.None }, calls[2].Args);
        // Both list refreshes use the default collection scope.
        Assert.All(fixture.Content.Calls, call => Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, null, CancellationToken.None }, call.Args));
        Assert.Equal(2, fixture.Content.Calls.Count);
    }

    [Theory]
    [InlineData("PRIMARY_DOMAIN_LOCKED", 400)]
    [InlineData("INVALID_DOMAIN", 400)]
    [InlineData("OWNED_DOMAIN_EXISTS", 409)]
    [InlineData("CONFIG_VERSION_CONFLICT", 409)]
    [InlineData("OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED", 503)]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    public async Task StoreErrorsKeepTheirCodeAndStatusAndSkipTheRefresh(string code, int status)
    {
        var fixture = new Fixture("member");
        fixture.Management.Handlers[nameof(IManagementStore.AddOwnedDomainAsync)] = _ =>
            Task.FromException<OwnedDomainWriteResult>(new CollectorStoreException(code, "说明", status));
        fixture.Management.Handlers[nameof(IManagementStore.RemoveOwnedDomainAsync)] = _ =>
            Task.FromException<OwnedDomainWriteResult>(new CollectorStoreException(code, "说明", status));
        fixture.Management.Handlers[nameof(IManagementStore.SetOwnedDomainNoteAsync)] = _ =>
            Task.FromException<OwnedDomainNoteView>(new CollectorStoreException(code, "说明", status));
        foreach (var action in new[] { "add", "note", "remove" })
            AssertError(await fixture.InvokeAsync(action), status, code);
        Assert.Empty(fixture.Content.Calls);
    }

    [Fact]
    public void ResultEnumsUseTheirJsonNames()
    {
        var view = new OwnedDomainView("acme.com", OwnedDomainKind.Primary, null, 1, 2, null, null);
        var json = JsonSerializer.SerializeToElement(view, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        Assert.Equal("primary", json.GetProperty("kind").GetString());
        Assert.Equal(2, json.GetProperty("citationCount").GetInt64());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("note").ValueKind);
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        private readonly IContentStore content;
        private readonly IManagementStore management;

        internal Fixture(string role)
        {
            (content, Content) = McpStoreProxy.Create<IContentStore>();
            (management, Management) = McpStoreProxy.Create<IManagementStore>();
            Context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(User, "domains@example.test", "Domains", "active", [new TenantMembershipView(Tenant, "Team", role, "active")]),
                Guid.NewGuid(), "domains-session");
        }

        internal McpStoreProxy Content { get; }
        internal McpStoreProxy Management { get; }
        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid Site { get; } = Guid.NewGuid();
        internal Guid User { get; } = Guid.NewGuid();
        internal DefaultHttpContext Context { get; } = new();

        internal Task<IActionResult> InvokeAsync(string action)
        {
            var controller = new OwnedDomainsController(content, management, new TenantContextResolver(new TestEnvironment()))
            { ControllerContext = new ControllerContext { HttpContext = Context } };
            return action switch
            {
                "list" => controller.List(Site, "all", CancellationToken.None),
                "add" => controller.Add(Site, new OwnedDomainCreateRequest("blog.acme.com", "博客", 3), CancellationToken.None),
                "note" => controller.SetNote(Site, "acme.com", new OwnedDomainNoteRequest("官网"), CancellationToken.None),
                "remove" => controller.Remove(Site, "blog.acme.com", 4, CancellationToken.None),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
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
