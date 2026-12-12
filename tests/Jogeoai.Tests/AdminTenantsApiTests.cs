using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 后台租户管理与全局品牌目录（Trellis 12-11-admin-tenant-brand-directory）不连数据库的契约：6 个接口的 401 / 403 先于任何存储调用（AC1）、
/// 稳定错误码透传、操作人与请求体的传递、Swagger 中文说明（AC27）、两个存储在打开连接之前完成的校验（分页参数、取值、原因、
/// 系统租户保护），以及到期状态的规则。
/// </summary>
public sealed class AdminTenantsApiTests
{
    private const string ClientIp = "198.51.100.7";
    private const string UserAgent = "AdminTenantsTest/1.0";
    private const string NeverConnected = "Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody;Connection Timeout=1";

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryActionRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        AssertError((await f.Tenants.List(null, null, null, null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Tenants.List("q", tenant, "bad", "bogus", "none", "soon", 0, true, "???", 0)).Result!, status, code);
        AssertError((await f.Tenants.Get(tenant, default)).Result!, status, code);
        AssertError((await f.Tenants.SetStatus(tenant, new("frozen", "原因"), default)).Result!, status, code);
        AssertError((await f.Tenants.UpdateMember(tenant, user, new("viewer", null, "原因"), default)).Result!, status, code);
        AssertError((await f.Tenants.AddMember(tenant, new(user, null, "member", "原因"), default)).Result!, status, code);
        AssertError((await f.Sites.List(null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Sites.List("q", tenant, "bogus", true, false, "???", 0)).Result!, status, code);
        Assert.Empty(f.TenantCalls.Calls);
        Assert.Empty(f.SiteCalls.Calls);
    }

    [Theory]
    [InlineData("TENANT_NOT_FOUND", 404)]
    [InlineData("INVALID_CURSOR", 400)]
    [InlineData("TENANT_PROTECTED", 409)]
    [InlineData("LAST_TENANT_OWNER", 409)]
    [InlineData("LAST_ACTIVE_MEMBERSHIP", 409)]
    [InlineData("SUBSCRIPTION_SCHEMA_NOT_MIGRATED", 503)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        object Fail(object?[] _) => throw new CollectorStoreException(code, "failure", status);
        foreach (var method in new[]
                 {
                     nameof(IAdminTenantStore.ListAsync), nameof(IAdminTenantStore.GetAsync), nameof(IAdminTenantStore.SetStatusAsync),
                     nameof(IAdminTenantStore.UpdateMemberAsync), nameof(IAdminTenantStore.AddMemberAsync),
                 })
            f.TenantCalls.Handlers[method] = Fail;
        f.SiteCalls.Handlers[nameof(IAdminSiteDirectoryStore.ListAsync)] = Fail;

        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        AssertError((await f.Tenants.List(null, null, null, null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Tenants.Get(tenant, default)).Result!, status, code);
        AssertError((await f.Tenants.SetStatus(tenant, new("frozen", "原因"), default)).Result!, status, code);
        AssertError((await f.Tenants.UpdateMember(tenant, user, new(null, "suspended", "原因"), default)).Result!, status, code);
        AssertError((await f.Tenants.AddMember(tenant, new(user, null, "member", "原因"), default)).Result!, status, code);
        AssertError((await f.Sites.List(null, null, null, null, null, null, null)).Result!, status, code);
    }

    [Fact]
    public async Task MemberLimitRejectionKeepsItsStructuredDetails()
    {
        var f = new Fixture();
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.AddMemberAsync)] =
            _ => throw new PlanLimitExceededException("free_trial", "免费体验版", PlanLimitKind.Members, 1, 1);

        var result = Assert.IsAssignableFrom<ObjectResult>(
            (await f.Tenants.AddMember(Guid.NewGuid(), new(Guid.NewGuid(), null, "member", "原因"), default)).Result);
        Assert.Equal(409, result.StatusCode);
        var error = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("error");
        Assert.Equal("PLAN_LIMIT_EXCEEDED", error.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Object, error.GetProperty("details").ValueKind);
    }

    [Fact]
    public async Task AdministratorCallsPassTheActorAndTheRequestToTheStores()
    {
        var f = new Fixture();
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.ListAsync)] = _ => Task.FromResult(new AdminTenantPage([], null));
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.GetAsync)] = args => Task.FromResult(Detail((Guid)args[0]!));
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.SetStatusAsync)] =
            args => Task.FromResult(new AdminTenantStatusResult((Guid)args[0]!, "frozen", true));
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.UpdateMemberAsync)] =
            args => Task.FromResult(new AdminTenantMemberResult((Guid)args[0]!, (Guid)args[1]!, "viewer", "active", true, 0, false));
        f.TenantCalls.Handlers[nameof(IAdminTenantStore.AddMemberAsync)] =
            args => Task.FromResult(new AdminTenantMemberResult((Guid)args[0]!, user, "member", "active", true, 0, true));
        f.SiteCalls.Handlers[nameof(IAdminSiteDirectoryStore.ListAsync)] = _ => Task.FromResult(new AdminSitePage([], null));
        var actor = new AdminActor(f.AdminId, ClientIp, UserAgent);

        Assert.IsType<OkObjectResult>((await f.Tenants.List(" Ab ", tenant, "A@Example.test", "frozen", "pro", "expiring", 14, true, "cursor", 20)).Result);
        Assert.Equal(new AdminTenantListQuery(" Ab ", tenant, "A@Example.test", "frozen", "pro", "expiring", 14, true, "cursor", 20),
            Args(f.TenantCalls, nameof(IAdminTenantStore.ListAsync))[0]);

        Assert.IsType<OkObjectResult>((await f.Tenants.Get(tenant, default)).Result);
        Assert.Equal(tenant, (Guid)Args(f.TenantCalls, nameof(IAdminTenantStore.GetAsync))[0]!);

        // A missing body reaches the store as an empty request, so the store answers with its own error codes.
        Assert.IsType<OkObjectResult>((await f.Tenants.SetStatus(tenant, null!, default)).Result);
        var status = Args(f.TenantCalls, nameof(IAdminTenantStore.SetStatusAsync));
        Assert.Equal((tenant, new AdminTenantStatusRequest(null, null), actor), ((Guid)status[0]!, (AdminTenantStatusRequest)status[1]!, (AdminActor)status[2]!));
        Assert.IsType<OkObjectResult>((await f.Tenants.SetStatus(tenant, new("frozen", " 欠费 "), default)).Result);
        Assert.Equal(new AdminTenantStatusRequest("frozen", " 欠费 "), Args(f.TenantCalls, nameof(IAdminTenantStore.SetStatusAsync))[1]);

        Assert.IsType<OkObjectResult>((await f.Tenants.UpdateMember(tenant, user, null!, default)).Result);
        var update = Args(f.TenantCalls, nameof(IAdminTenantStore.UpdateMemberAsync));
        Assert.Equal((tenant, user, new AdminTenantMemberUpdateRequest(null, null, null), actor),
            ((Guid)update[0]!, (Guid)update[1]!, (AdminTenantMemberUpdateRequest)update[2]!, (AdminActor)update[3]!));
        Assert.IsType<OkObjectResult>((await f.Tenants.UpdateMember(tenant, user, new(null, "active", "恢复", true), default)).Result);
        Assert.Equal(new AdminTenantMemberUpdateRequest(null, "active", "恢复", true), Args(f.TenantCalls, nameof(IAdminTenantStore.UpdateMemberAsync))[2]);

        Assert.IsType<OkObjectResult>((await f.Tenants.AddMember(tenant, null!, default)).Result);
        var add = Args(f.TenantCalls, nameof(IAdminTenantStore.AddMemberAsync));
        Assert.Equal((tenant, new AdminTenantMemberAddRequest(null, null, null, null), actor),
            ((Guid)add[0]!, (AdminTenantMemberAddRequest)add[1]!, (AdminActor)add[2]!));
        var added = Assert.IsType<OkObjectResult>((await f.Tenants.AddMember(tenant, new(null, "b@example.test", "admin", "协助排查", true), default)).Result);
        Assert.Equal(new AdminTenantMemberResult(tenant, user, "member", "active", true, 0, true), added.Value);
        Assert.Equal(new AdminTenantMemberAddRequest(null, "b@example.test", "admin", "协助排查", true),
            Args(f.TenantCalls, nameof(IAdminTenantStore.AddMemberAsync))[1]);

        Assert.IsType<OkObjectResult>((await f.Sites.List(" 品牌 ", tenant, "archived", false, true, "cursor", 30)).Result);
        Assert.Equal(new AdminSiteListQuery(" 品牌 ", tenant, "archived", false, true, "cursor", 30),
            Args(f.SiteCalls, nameof(IAdminSiteDirectoryStore.ListAsync))[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task BothListsRejectLimitOutsideOneToHundredWithoutConnecting(int limit)
    {
        await AssertCodeAsync("INVALID_LIMIT", 400, () => OfflineTenants().ListAsync(new AdminTenantListQuery(Limit: limit)));
        await AssertCodeAsync("INVALID_LIMIT", 400, () => OfflineSites().ListAsync(new AdminSiteListQuery(Limit: limit)));
    }

    [Fact]
    public async Task TenantListRejectsInvalidFiltersWithoutConnecting()
    {
        var store = OfflineTenants();
        var tooLong = new string('x', 201);
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Q: tooLong)));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Status: "bogus")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Status: "Active")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Status: "deleted")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Expiry: "soon")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Expiry: "none")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Expiry: "expiring", ExpiringWithinDays: 0)));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(Expiry: "expiring", ExpiringWithinDays: 91)));
        // The window is validated whenever it is given, even though it only takes effect with expiry=expiring.
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(ExpiringWithinDays: -3)));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(MemberEmail: "not-an-email")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminTenantListQuery(PlanCode: new string('p', 33))));
        await AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new AdminTenantListQuery(Cursor: "%%%")));
        await AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new AdminTenantListQuery(Cursor: "djE6MTox"))); // v1:1:1
        await AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new AdminTenantListQuery(Cursor: new string('A', 129))));
    }

    [Fact]
    public async Task SiteListRejectsInvalidFiltersWithoutConnecting()
    {
        var store = OfflineSites();
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminSiteListQuery(Q: new string('x', 201))));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminSiteListQuery(Status: "frozen")));
        await AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new AdminSiteListQuery(Status: "Active")));
        await AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new AdminSiteListQuery(Cursor: "%%%")));
        await AssertCodeAsync("INVALID_CURSOR", 400, () => store.ListAsync(new AdminSiteListQuery(Cursor: "djE6MTox")));
    }

    [Fact]
    public async Task WriteValidationAndSystemTenantProtectionHappenBeforeConnecting()
    {
        var store = OfflineTenants();
        var actor = new AdminActor(Guid.NewGuid(), ClientIp, UserAgent);
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        var tooLong = new string('因', 501);

        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(tenant, new(null, "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(tenant, new("deleted", "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.SetStatusAsync(tenant, new("FROZEN", "原因"), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(tenant, new("frozen", null), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(tenant, new("frozen", "   "), actor));
        await AssertCodeAsync("INVALID_REASON", 400, () => store.SetStatusAsync(tenant, new("active", tooLong), actor));

        await AssertCodeAsync("INVALID_REASON", 400, () => store.UpdateMemberAsync(tenant, user, new("viewer", null, null), actor));
        await AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, user, new("viewer", "suspended", "原因"), actor));
        await AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, user, new(null, null, "原因"), actor));
        await AssertCodeAsync("INVALID_MEMBER_UPDATE", 400, () => store.UpdateMemberAsync(tenant, user, new(" ", "", "原因"), actor));
        await AssertCodeAsync("INVALID_ROLE", 400, () => store.UpdateMemberAsync(tenant, user, new("superuser", null, "原因"), actor));
        await AssertCodeAsync("INVALID_ROLE", 400, () => store.UpdateMemberAsync(tenant, user, new("Owner", null, "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.UpdateMemberAsync(tenant, user, new(null, "invited", "原因"), actor));
        await AssertCodeAsync("INVALID_STATUS", 400, () => store.UpdateMemberAsync(tenant, user, new(null, "disabled", "原因"), actor));

        await AssertCodeAsync("INVALID_REASON", 400, () => store.AddMemberAsync(tenant, new(user, null, "member", " "), actor));
        await AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(user, "a@example.test", "member", "原因"), actor));
        await AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, null, "member", "原因"), actor));
        await AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, "  ", "member", "原因"), actor));
        await AssertCodeAsync("INVALID_MEMBER_TARGET", 400, () => store.AddMemberAsync(tenant, new(null, "not-an-email", "member", "原因"), actor));
        await AssertCodeAsync("INVALID_ROLE", 400, () => store.AddMemberAsync(tenant, new(user, null, null, "原因"), actor));
        await AssertCodeAsync("INVALID_ROLE", 400, () => store.AddMemberAsync(tenant, new(user, null, "guest", "原因"), actor));

        // AC16：全部系统租户（059 免费体检、071 网页采集验证、076 公开榜单）都拒绝这三类写操作，并且在打开任何连接之前就拒绝。
        Assert.Equal(3, SystemTenants.All.Count);
        Assert.Contains(PublicRankingDefinition.TenantId, SystemTenants.All);
        Assert.True(SystemTenants.IsSystem(PublicRankingDefinition.TenantId));
        foreach (var system in SystemTenants.All)
        {
            await AssertCodeAsync("TENANT_PROTECTED", 409, () => store.SetStatusAsync(system, new("frozen", "原因"), actor));
            await AssertCodeAsync("TENANT_PROTECTED", 409, () => store.SetStatusAsync(system, new("active", "原因"), actor));
            await AssertCodeAsync("TENANT_PROTECTED", 409, () => store.UpdateMemberAsync(system, user, new("viewer", null, "原因"), actor));
            await AssertCodeAsync("TENANT_PROTECTED", 409, () => store.UpdateMemberAsync(system, user, new(null, "suspended", "原因"), actor));
            await AssertCodeAsync("TENANT_PROTECTED", 409, () => store.AddMemberAsync(system, new(user, null, "member", "原因"), actor));
        }
    }

    [Fact]
    public void ExpiryStateFollowsTheRuleOfTheExpiryFilter()
    {
        var now = new DateTimeOffset(2026, 12, 11, 4, 0, 0, TimeSpan.Zero);
        string State(string plan, string source, DateTimeOffset? expiresAt, int days = 7) => AdminTenantStore.ExpiryState(plan, source, expiresAt, now, days);

        // Never paid.
        Assert.Equal("none", State("free_trial", "registration", null));
        // Downgraded by the worker: free trial again, source expiry.
        Assert.Equal("expired", State("free_trial", "expiry", null));
        // Paid plan past its expiry, not yet downgraded; the instant of expiry itself already counts.
        Assert.Equal("expired", State("pro", "redeem", now.AddSeconds(-1)));
        Assert.Equal("expired", State("pro", "redeem", now));
        // Paid plan inside the window: the upper bound is inclusive.
        Assert.Equal("expiring", State("pro", "admin", now.AddTicks(10)));
        Assert.Equal("expiring", State("pro", "admin", now.AddDays(7)));
        Assert.Equal("none", State("pro", "admin", now.AddDays(7).AddTicks(10)));
        Assert.Equal("expiring", State("pro", "admin", now.AddDays(30), days: 30));
        // A paid plan without an expiry never expires.
        Assert.Equal("none", State("pro", "admin", null));
    }

    [Fact]
    public void SearchTermsAndCursorsFollowTheSharedDirectoryRules()
    {
        Assert.Null(AdminDirectorySql.Search(null));
        Assert.Null(AdminDirectorySql.Search(" \t "));
        Assert.Equal("Acme", AdminDirectorySql.Search("  Acme "));
        Assert.NotNull(AdminDirectorySql.Search(new string('q', 200)));
        // LIKE wildcards and the escape character itself are matched literally.
        Assert.Equal("%50!%!_OFF!!%", AdminDirectorySql.Like("50%_OFF!"));
        Assert.Equal(50, AdminDirectorySql.Limit(null));
        Assert.Equal(100, AdminDirectorySql.Limit(100));

        // Same cursor format as the admin user list (M2): one encoder, one decoder.
        var at = new DateTime(2026, 12, 11, 1, 2, 3, DateTimeKind.Utc).AddTicks(1_234_560);
        var id = Guid.NewGuid();
        var cursor = AdminDirectorySql.EncodeCursor(at, id);
        Assert.Equal(AdminUserStore.EncodeCursor(at, id), cursor);
        Assert.Equal((at, id), AdminDirectorySql.DecodeCursor(cursor)!.Value);
        Assert.Null(AdminDirectorySql.DecodeCursor(null));
    }

    [Fact]
    public void TenantWritesAreExemptFromTheFreezeGateAndTheBrandDirectoryHasNoWrites()
    {
        // An administrator whose own tenant is frozen must still be able to use the back office.
        Assert.Equal(TenantFreezeExemption.SystemAdministrator,
            typeof(AdminTenantsController).GetCustomAttribute<TenantFreezeExemptAttribute>()?.Reason);
        var siteActions = typeof(AdminSitesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.All(siteActions, action => Assert.NotNull(action.GetCustomAttribute<HttpGetAttribute>()));
        Assert.Null(typeof(AdminSitesController).GetCustomAttribute<TenantFreezeExemptAttribute>());
    }

    [Fact]
    public async Task SwaggerDocumentsTheNewContractInChineseAndMalformedValuesNeverReachTheStores()
    {
        var (tenants, tenantCalls) = McpStoreProxy.Create<IAdminTenantStore>();
        var (sites, siteCalls) = McpStoreProxy.Create<IAdminSiteDirectoryStore>();
        tenantCalls.Handlers[nameof(IAdminTenantStore.ListAsync)] = _ => Task.FromResult(new AdminTenantPage([], null));
        tenantCalls.Handlers[nameof(IAdminTenantStore.SetStatusAsync)] =
            args => Task.FromResult(new AdminTenantStatusResult((Guid)args[0]!, "frozen", true));
        siteCalls.Handlers[nameof(IAdminSiteDirectoryStore.ListAsync)] = _ => Task.FromResult(new AdminSitePage([], null));
        var admin = Guid.NewGuid();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminTenantsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminTenantsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(tenants);
        builder.Services.AddSingleton(sites);
        builder.Services.AddSingleton(AdminResearch(admin: true));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.OperationFilter<AnalyticsOpenApiOperationFilter>();
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application", "Jogeoai.Providers.Abstractions" })
                options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"),
                    includeControllerXmlComments: assembly == "Jogeoai.Api");
        });
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(admin, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            await next();
        });
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AdminTenantsHost/1.0");
            var tenant = Guid.NewGuid();

            // The real pipeline binds the query string into the store query and the JSON body into the request.
            using (var response = await client.GetAsync($"/api/v1/admin/tenants?q=acme&tenantId={tenant}&appChannelOpen=true&expiringWithinDays=30&limit=5"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new AdminTenantListQuery("acme", tenant, AppChannelOpen: true, ExpiringWithinDays: 30, Limit: 5),
                tenantCalls.Calls.Last(call => call.Method == nameof(IAdminTenantStore.ListAsync)).Args[0]);
            using (var response = await client.GetAsync($"/api/v1/admin/sites?tenantId={tenant}&monitoringEnabled=false&hasFailure24h=true"))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new AdminSiteListQuery(TenantId: tenant, MonitoringEnabled: false, HasFailure24h: true),
                siteCalls.Calls.Last(call => call.Method == nameof(IAdminSiteDirectoryStore.ListAsync)).Args[0]);
            using (var response = await client.PutAsync($"/api/v1/admin/tenants/{tenant}/status",
                       new StringContent("{\"status\":\"frozen\",\"reason\":\"欠费\"}", System.Text.Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var status = tenantCalls.Calls.Last(call => call.Method == nameof(IAdminTenantStore.SetStatusAsync)).Args;
            Assert.Equal((tenant, new AdminTenantStatusRequest("frozen", "欠费"), new AdminActor(admin, "127.0.0.1", "AdminTenantsHost/1.0")),
                ((Guid)status[0]!, (AdminTenantStatusRequest)status[1]!, (AdminActor)status[2]!));

            // Malformed route / query values are rejected before any store call: the route constraint answers 404, binding answers 400.
            var callsBefore = tenantCalls.Calls.Count + siteCalls.Calls.Count;
            using (var response = await client.GetAsync("/api/v1/admin/tenants/not-a-guid"))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await client.PostAsync($"/api/v1/admin/tenants/{tenant}/members/not-a-guid", null))
                Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
            foreach (var path in new[]
                     {
                         "/api/v1/admin/tenants?tenantId=not-a-guid", "/api/v1/admin/tenants?limit=ten", "/api/v1/admin/tenants?appChannelOpen=maybe",
                         "/api/v1/admin/tenants?expiringWithinDays=soon", "/api/v1/admin/sites?tenantId=not-a-guid",
                         "/api/v1/admin/sites?monitoringEnabled=maybe", "/api/v1/admin/sites?hasFailure24h=2", "/api/v1/admin/sites?limit=ten",
                     })
                using (var response = await client.GetAsync(path))
                    Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{path} 应返回 400，实际 {(int)response.StatusCode}");
            Assert.Equal(callsBefore, tenantCalls.Calls.Count + siteCalls.Calls.Count);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var operations = new (string Path, string Method, string[] Parameters, int[] Responses)[]
            {
                ("/api/v1/admin/tenants", "get",
                    ["q", "tenantId", "memberEmail", "status", "planCode", "expiry", "expiringWithinDays", "appChannelOpen", "cursor", "limit"],
                    [200, 400, 401, 403, 503]),
                ("/api/v1/admin/tenants/{tenantId}", "get", ["tenantId"], [200, 401, 403, 404, 503]),
                ("/api/v1/admin/tenants/{tenantId}/status", "put", ["tenantId"], [200, 400, 401, 403, 404, 409, 503]),
                ("/api/v1/admin/tenants/{tenantId}/members/{userId}", "patch", ["tenantId", "userId"], [200, 400, 401, 403, 404, 409, 503]),
                ("/api/v1/admin/tenants/{tenantId}/members", "post", ["tenantId"], [200, 400, 401, 403, 404, 409, 503]),
                ("/api/v1/admin/sites", "get", ["q", "tenantId", "status", "monitoringEnabled", "hasFailure24h", "cursor", "limit"],
                    [200, 400, 401, 403, 503]),
            };
            foreach (var (path, method, parameters, responses) in operations)
            {
                var operation = paths.GetProperty(path).GetProperty(method);
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), $"{method} {path} 缺少中文摘要");
                var documentedParameters = operation.GetProperty("parameters").EnumerateArray().ToArray();
                Assert.Equal(parameters.Order(), documentedParameters.Select(p => p.GetProperty("name").GetString()!).Order());
                foreach (var parameter in documentedParameters)
                    Assert.True(AdminUsersApiTests.HasChinese(parameter.GetProperty("description").GetString()),
                        $"{method} {path} 参数 {parameter.GetProperty("name").GetString()} 缺少中文说明");
                var documented = operation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).Order().ToArray();
                Assert.Equal(responses, documented);
                if (operation.TryGetProperty("requestBody", out var body))
                    Assert.True(AdminUsersApiTests.HasChinese(body.GetProperty("description").GetString()), $"{method} {path} 请求体缺少中文说明");
                else
                    Assert.Equal("get", method);
            }
            // The new routes sit next to the existing subscription route under the same tenant prefix without replacing it.
            Assert.True(paths.TryGetProperty("/api/v1/admin/tenants/{tenantId}/subscription", out _));

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            var dtos = new[]
            {
                nameof(AdminTenantPage), nameof(AdminTenantListItem), nameof(AdminTenantOwnerView), nameof(AdminTenantPlanView),
                nameof(AdminTenantDetailView), nameof(AdminTenantBaseView), nameof(AdminTenantFreezeView), nameof(AdminTenantMembersView),
                nameof(AdminTenantMemberView), nameof(AdminTenantCreditsView), nameof(AdminTenantLedgerEntryView),
                nameof(AdminTenantBrandsView), nameof(AdminTenantBrandView), nameof(AdminTenantFeaturesView),
                nameof(AdminTenantStatusRequest), nameof(AdminTenantMemberUpdateRequest), nameof(AdminTenantMemberAddRequest),
                nameof(AdminTenantStatusResult), nameof(AdminTenantMemberResult), nameof(AdminSitePage), nameof(AdminSiteListItem),
                nameof(AdminSiteTodayChecksView),
            };
            foreach (var dto in dtos)
            {
                Assert.True(schemas.TryGetProperty(dto, out var schema), $"Swagger 缺少 {dto}");
                Assert.True(AdminUsersApiTests.HasChinese(schema.GetProperty("description").GetString()), $"{dto} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                // Every positional member of the record is in the schema, and each one is described in Chinese.
                var expected = typeof(AdminTenantPage).Assembly.GetType($"Jogeoai.Domain.{dto}")!.GetProperties()
                    .Where(p => p.Name != "EqualityContract").Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
                Assert.Equal(expected, properties.Select(p => p.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(AdminUsersApiTests.HasChinese(AdminUsersApiTests.FindDescription(property.Value)), $"{dto}.{property.Name} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    // 两个新 Store 只在 API 进程注册（Worker 不使用）。Program.cs 是顶层语句，无法单独构建宿主：按源码断言注册语句及其依赖都在
    // builder.Build() 之前，再用同样的注册语句建一个容器，确认连同全部依赖能把两个 Store 建出来。
    [Fact]
    public void BothStoresAreRegisteredInTheApiProcessOnlyAndResolveWithTheirDependencies()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var api = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Api", "Program.cs"));
        var worker = File.ReadAllText(Path.Combine(directory.FullName, "src", "Jogeoai.Worker", "Program.cs"));
        var build = api.IndexOf("var app = builder.Build();", StringComparison.Ordinal);
        Assert.True(build > 0, "Program.cs 里找不到 builder.Build()");

        foreach (var registration in new[]
        {
            "builder.Services.AddSingleton<IAdminTenantStore, AdminTenantStore>();",
            "builder.Services.AddSingleton<IAdminSiteDirectoryStore, AdminSiteDirectoryStore>();",
        })
        {
            var at = api.IndexOf(registration, StringComparison.Ordinal);
            Assert.True(at > 0 && at < build, $"{registration} 必须在 builder.Build() 之前");
            Assert.Equal(at, api.LastIndexOf(registration, StringComparison.Ordinal));
            Assert.DoesNotContain(registration, worker, StringComparison.Ordinal);
        }
        // 两个 Store 构造函数要的东西都已在 API 进程登记。
        foreach (var dependency in new[]
        {
            "builder.Services.AddSingleton(database);", "builder.Services.AddSingleton<AdminAuditWriter>();",
            "builder.Services.TryAddSingleton(TimeProvider.System);", "builder.Services.AddSingleton<ISubscriptionStore, SubscriptionStore>();",
            "builder.Services.Configure<AppChannelOptions>(",
        })
        {
            var at = api.IndexOf(dependency, StringComparison.Ordinal);
            Assert.True(at > 0 && at < build, $"{dependency} 必须在 builder.Build() 之前");
        }

        var open = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new MySqlDatabase(NeverConnected));
        services.AddSingleton<AdminAuditWriter>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISubscriptionStore, SubscriptionStore>();
        services.Configure<AppChannelOptions>(options => options.AppTenantIds = [open.ToString()]);
        services.AddSingleton<IAdminTenantStore, AdminTenantStore>();
        services.AddSingleton<IAdminSiteDirectoryStore, AdminSiteDirectoryStore>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.IsType<AdminTenantStore>(provider.GetRequiredService<IAdminTenantStore>());
        Assert.IsType<AdminSiteDirectoryStore>(provider.GetRequiredService<IAdminSiteDirectoryStore>());
    }

    private static AdminTenantStore OfflineTenants()
        => new(new MySqlDatabase(NeverConnected), TestAudit.Writer, TimeProvider.System, McpStoreProxy.Create<ISubscriptionStore>().Store);

    private static AdminSiteDirectoryStore OfflineSites() => new(new MySqlDatabase(NeverConnected), TimeProvider.System);

    private static AdminTenantDetailView Detail(Guid tenant)
        => new(new(tenant, "租户", "active", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null), new([], 0), null,
            new(0, 0, 0, 0, []), new([], 0), new(null, false, false, 0));

    private static object?[] Args(McpStoreProxy proxy, string method) => proxy.Calls.Last(call => call.Method == method).Args;

    private static async Task AssertCodeAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    private static IResearchStore AdminResearch(bool admin)
    {
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return research;
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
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
                context.Request.Headers.UserAgent = UserAgent;
            }
            var (tenants, tenantProxy) = McpStoreProxy.Create<IAdminTenantStore>();
            var (sites, siteProxy) = McpStoreProxy.Create<IAdminSiteDirectoryStore>();
            TenantCalls = tenantProxy;
            SiteCalls = siteProxy;
            Tenants = new AdminTenantsController(tenants, AdminResearch(admin)) { ControllerContext = new() { HttpContext = context } };
            Sites = new AdminSitesController(sites, AdminResearch(admin)) { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid AdminId { get; } = Guid.NewGuid();
        internal McpStoreProxy TenantCalls { get; }
        internal McpStoreProxy SiteCalls { get; }
        internal AdminTenantsController Tenants { get; }
        internal AdminSitesController Sites { get; }
    }
}
