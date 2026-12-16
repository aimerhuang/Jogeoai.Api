using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Providers.Abstractions;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 系统管理员只读视角的宿主级测试（F4.1）：进程内宿主，使用与 Program.cs 相同的会话中间件、<see cref="AdminViewContextMiddleware"/>、
/// <c>AddJogeoaiSessionAuthorization()</c> / <c>RequireJogeoaiSession()</c>；视图会话 Store 用 <see cref="McpStoreProxy"/> 桩。
/// 覆盖 R2 判定表每一行、表未迁移的 503 的位置、非管理员零 Store 调用、管理员标记撤销、黑盒（全部写路由、全部未登记的 GET）、
/// 两个视图会话接口忽略只读头、冻结的目标租户、匿名接口、Development 兼容桥、漏挂中间件与不带只读头的请求。不连数据库、不发出站请求。
/// </summary>
public sealed class AdminViewEndpointTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string AdminToken = "session-of-a-system-administrator";
    private const string MemberToken = "session-of-a-member-of-the-target";
    private const string RevokedToken = "session-whose-admin-flag-is-revoked-after-the-first-request";

    // 带这个请求头时，测试宿主在授权通过之后、Controller 激活之前直接返回 204：证明「授权没有拦」。
    private const string ProbeHeader = "X-Test-Authorization-Probe";

    // 测试宿主把路由选中的 action 写进这个响应头，确认按模板生成的 URL 命中了目标 endpoint。
    private const string MatchedHeader = "X-Test-Matched-Action";

    private static readonly Guid AdminUser = Guid.Parse("10000000-0000-0000-0000-00000000a001");
    private static readonly Guid MemberUser = Guid.Parse("10000000-0000-0000-0000-00000000b002");
    private static readonly Guid OwnTenant = Guid.Parse("20000000-0000-0000-0000-00000000c001");
    private static readonly Guid Target = Guid.Parse("20000000-0000-0000-0000-00000000c002");
    private static readonly Guid FrozenTarget = Guid.Parse("20000000-0000-0000-0000-00000000c003");
    private static readonly Guid MissingTenant = Guid.Parse("20000000-0000-0000-0000-00000000c004");
    private static readonly Guid NoSessionTenant = Guid.Parse("20000000-0000-0000-0000-00000000c005");
    private static readonly Guid ViewSession = Guid.Parse("30000000-0000-0000-0000-00000000d001");

    private readonly Guid site = Guid.NewGuid();
    private Host host = null!;

    public async Task InitializeAsync() => host = await Host.StartAsync(Environments.Production);

    public async Task DisposeAsync() => await host.DisposeAsync();

    // ---- R2 判定表 ----

    [Fact]
    public async Task Row1MissingSessionIs401()
    {
        foreach (var method in new[] { "GET", "POST" })
        {
            var reply = await host.SendAsync(method, Competitors, token: null, view: Target.ToString());
            AssertError(reply, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED", Matched(method));
        }
        Assert.Empty(host.Views.Calls);
    }

    [Fact]
    public async Task Row2NonAdministratorIs403WithoutAnyStoreCallEvenAsAMemberOfTheTarget()
    {
        foreach (var method in new[] { "GET", "POST" })
        {
            var reply = await host.SendAsync(method, Competitors, MemberToken, view: Target.ToString());
            AssertError(reply, HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, Matched(method));
        }
        // 请求头冲突、格式错误也排在管理员校验之后，不透露租户是否存在。
        AssertError(await host.SendAsync("GET", Competitors, MemberToken, tenantHeader: Target.ToString(), view: "not-a-guid"),
            HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, "ManagementController.Competitors");
        AssertOnlySessionValidation(3);
        Assert.Empty(host.Views.Calls);
    }

    [Fact]
    public async Task Row3TenantHeaderConflictIs400()
    {
        var reply = await host.SendAsync("GET", Competitors, AdminToken, tenantHeader: OwnTenant.ToString(), view: Target.ToString());
        AssertError(reply, HttpStatusCode.BadRequest, AdminViewSessionRules.TenantHeaderConflictCode, "ManagementController.Competitors");
        Assert.Empty(host.Views.Calls);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("")]
    [InlineData("TWO-VALUES")]
    public async Task Row4InvalidViewHeaderIs400(string value)
    {
        string[] values = value == "TWO-VALUES" ? [Target.ToString(), OwnTenant.ToString()] : [value];
        var reply = await host.SendAsync("GET", Competitors, AdminToken, views: values);
        AssertError(reply, HttpStatusCode.BadRequest, AdminViewSessionRules.InvalidTenantCode, "ManagementController.Competitors");
        Assert.Empty(host.Views.Calls);
    }

    [Fact]
    public async Task Row5MissingTenantIs404()
    {
        var reply = await host.SendAsync("GET", Competitors, AdminToken, view: MissingTenant.ToString());
        AssertError(reply, HttpStatusCode.NotFound, AdminViewSessionRules.TenantNotFoundCode, "ManagementController.Competitors");
        AssertGrantLookups(MissingTenant);
    }

    /// <summary>没有视图会话，以及会话已到期或已结束（Store 的查询按应用时钟排除它们，桩同样返回「没有有效会话」）。</summary>
    [Fact]
    public async Task Row6NoValidViewSessionIs403()
    {
        var reply = await host.SendAsync("GET", Competitors, AdminToken, view: NoSessionTenant.ToString());
        AssertError(reply, HttpStatusCode.Forbidden, AdminViewSessionRules.SessionRequiredCode, "ManagementController.Competitors");
        Assert.Equal(AdminViewSessionRules.Errors[AdminViewSessionRules.SessionRequiredCode].Message, reply.Message);
        AssertGrantLookups(NoSessionTenant);
        Assert.Empty(host.Management.Calls);
    }

    [Fact]
    public async Task Row7WriteIs403ReadOnly()
    {
        var reply = await host.SendAsync("POST", Competitors, AdminToken, view: Target.ToString(), body: new { name = "竞品" });
        AssertError(reply, HttpStatusCode.Forbidden, AdminViewSessionRules.ReadOnlyCode, "ManagementController.CreateCompetitor");
        Assert.Empty(host.Management.Calls);
    }

    [Fact]
    public async Task Row8UnregisteredReadIs403NotAvailable()
    {
        var reply = await host.SendAsync("GET", $"/api/v1/sites/{site}/analytics/evidence", AdminToken, view: Target.ToString());
        AssertError(reply, HttpStatusCode.Forbidden, AdminViewSessionRules.NotAvailableCode, "AnalyticsController.Evidence");
        AssertGrantLookups(Target);
    }

    // ---- 表未迁移的 503 排在不读库的 401 / 403 / 400 之后 ----

    [Fact]
    public async Task SchemaNotMigratedComesAfterTheChecksThatDoNotReadTheDatabase()
    {
        host.SchemaMissing = true;

        AssertError(await host.SendAsync("GET", Competitors, token: null, view: Target.ToString()),
            HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED", "ManagementController.Competitors");
        AssertError(await host.SendAsync("GET", Competitors, MemberToken, view: Target.ToString()),
            HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, "ManagementController.Competitors");
        AssertError(await host.SendAsync("GET", Competitors, AdminToken, tenantHeader: OwnTenant.ToString(), view: Target.ToString()),
            HttpStatusCode.BadRequest, AdminViewSessionRules.TenantHeaderConflictCode, "ManagementController.Competitors");
        AssertError(await host.SendAsync("GET", Competitors, AdminToken, view: "not-a-guid"),
            HttpStatusCode.BadRequest, AdminViewSessionRules.InvalidTenantCode, "ManagementController.Competitors");
        Assert.Empty(host.Views.Calls);

        var reply = await host.SendAsync("GET", Competitors, AdminToken, view: Target.ToString());
        AssertError(reply, HttpStatusCode.ServiceUnavailable, AdminViewSessionRules.SchemaNotMigratedCode, "ManagementController.Competitors");
        AssertGrantLookups(Target);
        Assert.Empty(host.Management.Calls);

        // 不带只读头的请求不查视图会话表，不受影响。
        var plain = await host.SendAsync("GET", Competitors, AdminToken);
        Assert.True(plain.Status == HttpStatusCode.OK, plain.ToString());
        Assert.Single(host.Views.Calls);
    }

    // ---- 管理员标记撤销 ----

    [Fact]
    public async Task RevokedAdministratorFlagIsRejectedOnTheNextRequest()
    {
        var path = $"/api/v1/sites/{site}/analytics/evidence";
        AssertError(await host.SendAsync("GET", path, RevokedToken, view: Target.ToString()),
            HttpStatusCode.Forbidden, AdminViewSessionRules.NotAvailableCode, "AnalyticsController.Evidence");
        AssertError(await host.SendAsync("GET", path, RevokedToken, view: Target.ToString()),
            HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, "AnalyticsController.Evidence");
        Assert.Single(host.Views.Calls);
    }

    // ---- 黑盒 ----

    [Fact]
    public async Task EveryWriteRouteIsReadOnlyInTheAdminView()
    {
        var routes = host.WriteRoutes().Where(route => route.Endpoint.Controller != nameof(AdminViewSessionsController)).ToArray();
        Assert.True(routes.Length >= 150, $"只发现 {routes.Length} 条写路由，枚举方式可能失效。");

        var failures = new List<string>();
        foreach (var (endpoint, method) in routes)
        {
            var reply = await host.SendAsync(method, Url(endpoint.Route), AdminToken, view: Target.ToString(), multipart: endpoint.Multipart);
            if (reply.Status != HttpStatusCode.Forbidden || reply.Code != AdminViewSessionRules.ReadOnlyCode || reply.Matched != endpoint.Name)
                failures.Add($"{method} {endpoint}: {reply}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"需要会话的写路由 {routes.Length} 条（{routes.Select(route => route.Endpoint.Key).Distinct().Count()} 个 action，"
            + "不含两个视图会话接口），只读视角下全部 403 ADMIN_VIEW_READ_ONLY。");
        AssertNoBusinessStoreCall();
        AssertOnlySessionValidation(routes.Length);
        Assert.Equal(routes.Length, host.Views.Count(nameof(IAdminViewSessionStore.FindGrantAsync)));
        Assert.Equal(routes.Length, host.Views.Calls.Count);
    }

    [Fact]
    public async Task EveryUnregisteredReadIsNotAvailableInTheAdminView()
    {
        var routes = host.ReadRoutes().Where(endpoint => !endpoint.Readable).ToArray();
        Assert.True(routes.Length >= 50, $"只发现 {routes.Length} 条未登记的 GET 路由，枚举方式可能失效。");

        var failures = new List<string>();
        foreach (var endpoint in routes)
        {
            var reply = await host.SendAsync("GET", Url(endpoint.Route), AdminToken, view: Target.ToString());
            if (reply.Status != HttpStatusCode.Forbidden || reply.Code != AdminViewSessionRules.NotAvailableCode || reply.Matched != endpoint.Name)
                failures.Add($"GET {endpoint}: {reply}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"未登记放行的 GET 路由 {routes.Length} 条（{routes.Select(route => route.Key).Distinct().Count()} 个 action），"
            + "只读视角下全部 403 ADMIN_VIEW_NOT_AVAILABLE。");
        AssertNoBusinessStoreCall();
        AssertOnlySessionValidation(routes.Length);
    }

    // ---- 两个视图会话接口忽略只读头 ----

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("missing")]
    [InlineData("no-session")]
    [InlineData("granted")]
    public async Task ViewSessionEndpointsPassAuthorizationWithTheViewHeader(string headerCase)
    {
        var value = headerCase switch
        {
            "missing" => MissingTenant.ToString(),
            "no-session" => NoSessionTenant.ToString(),
            "granted" => Target.ToString(),
            _ => headerCase,
        };
        var endpoints = host.ControllerEndpoints().Where(item => item.Controller == nameof(AdminViewSessionsController)).ToArray();
        Assert.Equal(["End", "Start"], endpoints.Select(item => item.Action).Order().ToArray());

        foreach (var endpoint in endpoints)
        {
            var reply = await host.SendAsync("POST", Url(endpoint.Route), AdminToken, view: value, probe: true);
            Assert.True(reply.Status == HttpStatusCode.NoContent && reply.Matched == endpoint.Name, $"{endpoint}: {reply}");
        }
    }

    /// <summary>会话到期后带着只读头续期：请求头被忽略，进入接口，Store 收到原样的请求。</summary>
    [Fact]
    public async Task RenewingWithTheViewHeaderAfterExpiryReachesTheStore()
    {
        var reply = await host.SendAsync("POST", "/api/v1/admin/view-sessions", AdminToken, view: NoSessionTenant.ToString(),
            body: new { tenantId = NoSessionTenant, reason = "续期排查" });

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        var start = Assert.Single(host.Views.Calls, call => call.Method == nameof(IAdminViewSessionStore.StartAsync));
        var request = Assert.IsType<AdminViewSessionCreateRequest>(start.Args[0]);
        Assert.Equal(NoSessionTenant, request.TenantId);
        Assert.Equal("续期排查", request.Reason);
        Assert.Equal(AdminUser, Assert.IsType<AdminActor>(start.Args[1]).UserId);

        var end = await host.SendAsync("POST", $"/api/v1/admin/view-sessions/{ViewSession}/end", AdminToken, view: "not-a-guid");
        Assert.True(end.Status == HttpStatusCode.OK, end.ToString());
        Assert.Equal(ViewSession, Assert.Single(host.Views.Calls, call => call.Method == nameof(IAdminViewSessionStore.EndAsync)).Args[0]);
    }

    /// <summary>请求头被忽略不等于放宽权限：普通成员带只读头调用两个视图会话接口，仍由接口自己的系统管理员校验拒绝，视图会话 Store 零调用。</summary>
    [Fact]
    public async Task ViewSessionEndpointsStillRequireASystemAdministratorWithTheViewHeader()
    {
        AssertError(await host.SendAsync("POST", "/api/v1/admin/view-sessions", MemberToken, view: Target.ToString(),
                body: new { tenantId = Target, reason = "越权尝试" }),
            HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, "AdminViewSessionsController.Start");
        AssertError(await host.SendAsync("POST", $"/api/v1/admin/view-sessions/{ViewSession}/end", MemberToken, view: Target.ToString()),
            HttpStatusCode.Forbidden, AdminViewSessionRules.AdminRequiredCode, "AdminViewSessionsController.End");
        AssertError(await host.SendAsync("POST", "/api/v1/admin/view-sessions", token: null, view: Target.ToString(),
                body: new { tenantId = Target, reason = "未登录" }),
            HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED", "AdminViewSessionsController.Start");
        Assert.Empty(host.Views.Calls);
    }

    // ---- 冻结的目标租户 ----

    [Fact]
    public async Task FrozenTargetWriteIsReadOnlyNotTenantFrozen()
    {
        var write = await host.SendAsync("POST", Competitors, AdminToken, view: FrozenTarget.ToString(), body: new { name = "竞品" });
        AssertError(write, HttpStatusCode.Forbidden, AdminViewSessionRules.ReadOnlyCode, "ManagementController.CreateCompetitor");

        var read = await host.SendAsync("GET", $"/api/v1/sites/{site}/analytics/evidence", AdminToken, view: FrozenTarget.ToString());
        AssertError(read, HttpStatusCode.Forbidden, AdminViewSessionRules.NotAvailableCode, "AnalyticsController.Evidence");
        Assert.Empty(host.Management.Calls);

        // 放行的读取照常进入接口，读到的是冻结的目标租户。
        var allowed = await host.SendAsync("GET", Competitors, AdminToken, view: FrozenTarget.ToString());
        Assert.True(allowed.Status == HttpStatusCode.OK && allowed.Matched == "ManagementController.Competitors", allowed.ToString());
        Assert.Equal(FrozenTarget, Assert.Single(host.Management.Calls).Args[0]);
    }

    // ---- 放行清单（波次 5） ----

    /// <summary>
    /// 只读视角的放行清单（Controller 类型名, 方法名）→ 分组，按 action 逐条列（设计 7.1–7.4，59 个）。新增放行必须同时改 action 上的
    /// <see cref="AdminViewReadableAttribute"/>、这里和 authorization.md 的表；会写库的 GET 加进来之前先写明它写什么。
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Controller, string Action), AdminViewArea> Readable = BuildReadable();

    private static Dictionary<(string Controller, string Action), AdminViewArea> BuildReadable()
    {
        var result = new Dictionary<(string Controller, string Action), AdminViewArea>();
        void Add(AdminViewArea area, string controller, params string[] actions)
        {
            foreach (var action in actions) result.Add((controller, action), area);
        }

        // 7.1 品牌与配置（16）；GetSite、PromptSummary、GetPrompt 为 2026-12-12 定稿补充。
        Add(AdminViewArea.Configuration, "ManagementController", "Sites", "GetSite", "Prompts", "PromptSummary", "GetPrompt", "PromptGroups", "Tags",
            "Competitors", "Targets", "TargetCatalog");
        Add(AdminViewArea.Configuration, "CollectionSchedulesController", "List");
        Add(AdminViewArea.Configuration, "PromptMonitoringController", "Get");
        Add(AdminViewArea.Configuration, "TeamController", "Summary", "MonitoringConfig");
        Add(AdminViewArea.Configuration, "SubscriptionController", "Current", "Plans");
        // 2026-12-16 登记（12-16-monitoring-round-time-api）：系统级的三个监控轮次时刻，不是租户数据，只读设置缓存或默认值，不写任何东西。
        Add(AdminViewArea.Configuration, "MonitoringRoundTimesController", "Get");
        // 7.2 监控（12）；MonitoringAnswerScreenshot 为 2026-12-16 登记（App 回答长截图原图，迁移 086，纯读：只读存证行与对象存储）。
        Add(AdminViewArea.Monitoring, "AnalyticsController", "MonitoringTaskStatus", "MonitoringSummary", "MonitoringModels", "MonitoringRecords",
            "MonitoringAnswerDetail", "MonitoringAnswerScreenshot");
        Add(AdminViewArea.Monitoring, "VisibilityRunsController", "ListSiteRuns", "Get", "Checks");
        Add(AdminViewArea.Monitoring, "VisibilityChecksController", "Get");
        Add(AdminViewArea.Monitoring, "CollectionCoverageController", "Get");
        Add(AdminViewArea.Monitoring, "AppCollectionStatusController", "Get");
        // 7.3 分析（29）；Prompts 为定稿补充，PromptMatrix 为 2026-12-12 补登记（洞察分析页调用，读路径同品牌概览）。
        Add(AdminViewArea.Analytics, "AnalyticsController", "Prompts", "BrandDashboard", "BrandDashboardBreakdowns", "PromptMatrix", "Overview", "Visibility",
            "ShareOfVoice", "Leaderboard", "Reputation", "FanOut", "FanOutQueries", "FanOutQueryDetail", "FanOutTerms", "FanOutEvidence", "Citations",
            "CitationUrls", "CitationUrlDetail", "CitationDomains", "CitationDomainDetail", "CitationChanges", "CompetitorCitationGaps",
            "GoogleInternal", "CitationEvidence", "CitationDomainSummary", "CitationDomainSummaryDomains", "CitationDomainSummaryUrls",
            "CitationDomainSummaryEvidence", "CitationDomainSummaryDetail", "CitationDomainSummaryUrlPrompts");
        // 7.4 账号（1）：只返回管理员自己的资料，不含目标租户数据。
        Add(AdminViewArea.Account, "AuthController", "Me");
        return result;
    }

    [Fact]
    public void ReadableEndpointsMatchTheReviewedList()
    {
        Assert.Equal(59, Readable.Count);
        var endpoints = host.ControllerEndpoints();
        var seen = new HashSet<(string Controller, string Action)>();
        var problems = new List<string>();
        foreach (var endpoint in endpoints)
        {
            if (endpoint.SessionEndpoint != (endpoint.Controller == nameof(AdminViewSessionsController)))
                problems.Add($"视图会话接口标注不一致：{endpoint}");
            if (endpoint.Area is not { } area) continue;
            seen.Add(endpoint.Key);
            if (!Readable.TryGetValue(endpoint.Key, out var expected))
                problems.Add($"未登记的放行：{endpoint}（{area}）。确认它不写业务数据后再加进清单。");
            else if (expected != area)
                problems.Add($"分组不一致：{endpoint} 标注为 {area}，清单为 {expected}。");
            if (endpoint.Anonymous) problems.Add($"放行接口不能是匿名接口：{endpoint}");
            if (endpoint.WriteMethods.Count > 0 || !endpoint.Reads) problems.Add($"放行接口只能接受 GET：{endpoint}");
            if (endpoint.Route.RoutePattern.RawText?.TrimStart('/').StartsWith("api/v1/admin/", StringComparison.OrdinalIgnoreCase) == true)
                problems.Add($"后台接口不能放行：{endpoint}");
        }
        problems.AddRange(Readable.Keys.Where(key => !seen.Contains(key))
            .Select(key => $"清单条目已过期（没有带放行标注的 endpoint）：{key.Controller}.{key.Action}"));
        Assert.Equal(new[] { "End", "Start" },
            endpoints.Where(item => item.SessionEndpoint).Select(item => item.Action).Order(StringComparer.Ordinal).ToArray());

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        output.WriteLine($"带放行标注的 action {seen.Count} 个，与清单 {Readable.Count} 条一致。");
    }

    [Fact]
    public async Task EveryReadableRoutePassesAuthorizationInTheAdminView()
    {
        var routes = host.ReadRoutes().Where(endpoint => endpoint.Readable).ToArray();
        Assert.Equal(Readable.Count, routes.Select(route => route.Key).Distinct().Count());

        var failures = new List<string>();
        foreach (var endpoint in routes)
        {
            var reply = await host.SendAsync("GET", Url(endpoint.Route), AdminToken, view: Target.ToString(), probe: true);
            if (reply.Status != HttpStatusCode.NoContent || reply.Matched != endpoint.Name)
                failures.Add($"GET {endpoint}: {reply}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"放行的 GET 路由 {routes.Length} 条（{Readable.Count} 个 action）在只读视角下通过授权。");
        AssertNoBusinessStoreCall();
    }

    /// <summary>一期不放行的 3 个 GET，以及后来新增的后台、榜单 GET，都在默认拒绝的范围里（提问矩阵已于 2026-12-12 补登记放行）。</summary>
    [Theory]
    [InlineData("AnalyticsController", "PromptDetail")]
    [InlineData("AnalyticsController", "Evidence")]
    [InlineData("AnalyticsController", "PromptChecks")]
    [InlineData("CreditsController", "Account")]
    public async Task NamedReadsStayNotAvailable(string controller, string action)
    {
        var endpoints = host.ReadRoutes().Where(item => item.Controller == controller && item.Action == action).ToArray();
        Assert.NotEmpty(endpoints);
        foreach (var endpoint in endpoints)
            AssertError(await host.SendAsync("GET", Url(endpoint.Route), AdminToken, view: Target.ToString()),
                HttpStatusCode.Forbidden, AdminViewSessionRules.NotAvailableCode, endpoint.Name);
    }

    [Fact]
    public void AdministrationReadsAreNeverReadable()
    {
        var admin = host.ReadRoutes()
            .Where(item => item.Route.RoutePattern.RawText?.TrimStart('/').StartsWith("api/v1/admin/", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        Assert.Contains(admin, item => item.Controller == "AdminMonitoringController");
        Assert.Contains(admin, item => item.Controller == "AdminPublicRankingsController");
        Assert.All(admin, item => Assert.False(item.Readable, $"{item} 不能放行。"));
    }

    /// <summary>
    /// 放行接口到达 Store 时用的是目标租户：每条放行路由（auth/me 与系统级的监控轮次时刻除外）带有效视图会话请求一次，记录这次请求里的业务 Store 调用，
    /// 每一次调用的参数里都有目标租户（直接是参数，或参数对象的 TenantId），没有管理员自己的租户。不断言状态码（桩没有返回值时是 500）。
    /// </summary>
    [Fact]
    public async Task ReadableRoutesReachTheStoresWithTheTargetTenant()
    {
        var routes = host.ReadRoutes().Where(endpoint => endpoint.Readable && endpoint.Controller is not ("AuthController" or "MonitoringRoundTimesController"))
            .ToArray();
        Assert.Equal(Readable.Count - 2, routes.Select(route => route.Key).Distinct().Count());

        var failures = new List<string>();
        foreach (var endpoint in routes)
        {
            host.ClearCalls();
            await host.SendAsync("GET", Url(endpoint.Route) + RequiredQuery(endpoint), AdminToken, view: Target.ToString());
            var calls = host.BusinessStores.SelectMany(item => item.Value.Calls.Select(call => (Store: item.Key.Name, call.Method, call.Args))).ToArray();
            if (calls.Length == 0) failures.Add($"{endpoint}: 没有到达任何 Store");
            foreach (var call in calls)
                if (!call.Args.Any(arg => HasTenant(arg, Target)) || call.Args.Any(arg => HasTenant(arg, OwnTenant)))
                    failures.Add($"{endpoint}: {call.Store}.{call.Method} 的租户参数不是目标租户");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"放行路由 {routes.Length} 条到达 Store 时都是目标租户。");
    }

    /// <summary>系统级的监控轮次时刻在只读视角下返回 200，只调用设置读取，不带任何租户参数。</summary>
    [Fact]
    public async Task MonitoringRoundTimesAreReadableInTheAdminViewWithoutATenant()
    {
        Handle<IMonitoringRoundSettingsStore>(nameof(IMonitoringRoundSettingsStore.GetAsync), _ => Task.FromResult(MonitoringRoundTimes.Default));
        host.ClearCalls();
        var viewed = await host.SendAsync("GET", "/api/v1/monitoring/round-times", AdminToken, view: Target.ToString());
        Assert.True(viewed.Status == HttpStatusCode.OK && viewed.Matched == "MonitoringRoundTimesController.Get", viewed.ToString());
        Assert.Contains("\"mainLocalTime\":\"12:01\"", viewed.Text, StringComparison.Ordinal);
        var calls = host.BusinessStores.SelectMany(item => item.Value.Calls.Select(call => (Store: item.Key, call.Method))).ToArray();
        Assert.Equal([(typeof(IMonitoringRoundSettingsStore), nameof(IMonitoringRoundSettingsStore.GetAsync))], calls);
    }

    [Fact]
    public async Task AuthMeReturnsTheAdministratorsOwnProfile()
    {
        var plain = await host.SendAsync("GET", "/api/v1/auth/me", AdminToken);
        var viewed = await host.SendAsync("GET", "/api/v1/auth/me", AdminToken, view: Target.ToString());

        Assert.True(viewed.Status == HttpStatusCode.OK && viewed.Matched == "AuthController.Me", viewed.ToString());
        Assert.Equal(plain.Text, viewed.Text);
        Assert.Contains(OwnTenant.ToString(), viewed.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Target.ToString(), viewed.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("目标团队", viewed.Text, StringComparison.Ordinal);
        AssertNoBusinessStoreCall();
    }

    /// <summary>每个放行 Controller 至少一个接口配上返回值，在只读视角下返回 200，Store 收到的是目标租户。</summary>
    [Fact]
    public async Task RepresentativeReadsReturn200()
    {
        Handle<IManagementStore>(nameof(IManagementStore.ListBrandsAsync), _ => Task.FromResult(new CursorPage<BrandView>([], null)));
        Handle<IAnalyticsQueryStore>(nameof(IAnalyticsQueryStore.MonitoringModelsAsync),
            _ => Task.FromResult<IReadOnlyList<MonitoringModelView>>([]));
        Handle<IAnalyticsQueryStore>(nameof(IAnalyticsQueryStore.CitationDomainsAsync), _ => Task.FromResult(Blank<AnalyticsPage<CitationDomainRow>>()));
        Handle<ICloroVisibilityStore>(nameof(ICloroVisibilityStore.GetRunProviderAsync), _ => Task.FromResult<string?>("cloro"));
        Handle<ICloroVisibilityStore>(nameof(ICloroVisibilityStore.GetRunAsync), _ => Task.FromResult<VisibilityRunSummary?>(Blank<VisibilityRunSummary>()));
        Handle<ICollectionCoverageService>(nameof(ICollectionCoverageService.GetAsync), _ => Task.FromResult(CoverageView()));
        Handle<IAppCollectionStatusQuery>(nameof(IAppCollectionStatusQuery.GetAsync), _ => Task.FromResult(Blank<AppCollectionStatusView>()));
        Handle<ICollectionScheduleStore>(nameof(ICollectionScheduleStore.ListAsync), _ => Task.FromResult(new CursorPage<CollectionScheduleView>([], null)));
        Handle<IPromptMonitoringService>(nameof(IPromptMonitoringService.ReadAsync), _ => Task.FromResult(new PromptMonitoringView([], null, null,
            new PromptMonitoringBillingView(1, 1, 1, 10m, 10m, 100m, 0m, 0m, 0m, "active"))));
        Handle<ITeamSummaryQuery>(nameof(ITeamSummaryQuery.SummaryAsync), _ => Task.FromResult(Blank<TeamSummaryView>()));
        Handle<IManagementStore>(nameof(IManagementStore.GetTeamMonitoringConfigAsync), _ => Task.FromResult(Blank<TeamMonitoringConfigView>()));
        Handle<ISubscriptionStore>(nameof(ISubscriptionStore.GetAsync), _ => Task.FromResult(Blank<TenantSubscriptionView>()));
        Handle<ISubscriptionStore>(nameof(ISubscriptionStore.ListPlansAsync), _ => Task.FromResult<IReadOnlyList<SubscriptionPlanView>>([]));

        var failures = new List<string>();
        foreach (var (path, action) in new[]
                 {
                     ("/api/v1/sites", "ManagementController.Sites"),
                     (Competitors, "ManagementController.Competitors"),
                     ($"/api/v1/sites/{site}/monitoring/models", "AnalyticsController.MonitoringModels"),
                     ($"/api/v1/sites/{site}/analytics/citations/domains", "AnalyticsController.CitationDomains"),
                     ($"/api/v1/visibility-runs/{Guid.NewGuid()}", "VisibilityRunsController.Get"),
                     ($"/api/v1/sites/{site}/collection-coverage", "CollectionCoverageController.Get"),
                     ($"/api/v1/sites/{site}/app-collection/status", "AppCollectionStatusController.Get"),
                     ($"/api/v1/sites/{site}/collection-schedules", "CollectionSchedulesController.List"),
                     ($"/api/v1/sites/{site}/prompt-monitoring", "PromptMonitoringController.Get"),
                     ("/api/v1/team/summary", "TeamController.Summary"),
                     ("/api/v1/team/monitoring-config", "TeamController.MonitoringConfig"),
                     ("/api/v1/subscription", "SubscriptionController.Current"),
                     ("/api/v1/plans", "SubscriptionController.Plans"),
                 })
        {
            host.ClearCalls();
            var reply = await host.SendAsync("GET", path, AdminToken, view: Target.ToString());
            if (reply.Status != HttpStatusCode.OK || reply.Matched != action) failures.Add($"GET {path}: {reply}");
            var calls = host.BusinessStores.SelectMany(item => item.Value.Calls).ToArray();
            if (calls.Length == 0 || !calls.All(call => call.Args.Any(arg => HasTenant(arg, Target))))
                failures.Add($"GET {path}: Store 没有收到目标租户");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>viewer 口径：计费、补采积分为空，团队配置不可编辑，积分接口不放行。</summary>
    [Fact]
    public async Task TheAdminViewFollowsTheViewerCaliber()
    {
        Handle<IPromptMonitoringService>(nameof(IPromptMonitoringService.ReadAsync), _ => Task.FromResult(new PromptMonitoringView([], null, null,
            new PromptMonitoringBillingView(1, 1, 1, 10m, 10m, 100m, 0m, 0m, 0m, "active"))));
        Handle<ICollectionCoverageService>(nameof(ICollectionCoverageService.GetAsync), _ => Task.FromResult(CoverageView()));
        Handle<IManagementStore>(nameof(IManagementStore.GetTeamMonitoringConfigAsync),
            _ => Task.FromResult(Blank<TeamMonitoringConfigView>() with { CanEdit = true }));

        using (var monitoring = JsonDocument.Parse((await host.SendAsync("GET", $"/api/v1/sites/{site}/prompt-monitoring", AdminToken, view: Target.ToString())).Text))
            Assert.Equal(JsonValueKind.Null, monitoring.RootElement.GetProperty("billing").ValueKind);
        Assert.Equal(nameof(IPromptMonitoringService.ReadAsync), Assert.Single(host.Stores[typeof(IPromptMonitoringService)].Calls).Method);

        using (var coverage = JsonDocument.Parse((await host.SendAsync("GET", $"/api/v1/sites/{site}/collection-coverage", AdminToken, view: Target.ToString())).Text))
        {
            Assert.Equal(JsonValueKind.Null, coverage.RootElement.GetProperty("api").GetProperty("estimatedBackfillCredits").ValueKind);
            Assert.Equal(JsonValueKind.Null, coverage.RootElement.GetProperty("app").GetProperty("estimatedBackfillCredits").ValueKind);
        }

        using (var config = JsonDocument.Parse((await host.SendAsync("GET", "/api/v1/team/monitoring-config", AdminToken, view: Target.ToString())).Text))
            Assert.False(config.RootElement.GetProperty("canEdit").GetBoolean());

        foreach (var path in new[] { "/api/v1/credits", "/api/v1/credits/ledger", "/api/v1/credits/usage" })
        {
            var reply = await host.SendAsync("GET", path, AdminToken, view: Target.ToString());
            Assert.True(reply.Status == HttpStatusCode.Forbidden && reply.Code == AdminViewSessionRules.NotAvailableCode, $"{path}: {reply}");
        }
    }

    private void Handle<T>(string method, Func<object?[], object?> handler) => host.Stores[typeof(T)].Handlers[method] = handler;

    private static CollectionCoverageView CoverageView() => new(DateTimeOffset.UnixEpoch,
        new CollectionCoverageApiView(CollectionCoverageApiState.Active, new DateOnly(2026, 12, 7), "Asia/Shanghai",
            new(CollectionCoverageSlotStatus.Completed, null), new CollectionCoverageCounts(6, 4, 0, 1, 1, 0), [], 20m),
        new CollectionCoverageAppView([], 30m));

    // 结果对象只用于让接口返回 200；不关心字段内容。
    private static T Blank<T>() where T : class => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

    // 参数里是否有该租户：直接是这个 Guid，或参数对象（命令、请求）的 TenantId 是它。
    private static bool HasTenant(object? arg, Guid tenant) => arg switch
    {
        Guid value => value == tenant,
        null or string or ValueType => false,
        _ => arg.GetType().GetProperty("TenantId")?.GetValue(arg) is Guid value && value == tenant,
    };

    // 少数接口在调用 Store 之前要求某个查询参数；给出能通过格式校验的占位值。
    private static string RequiredQuery(EndpointInfo endpoint) => endpoint.Action switch
    {
        _ => string.Empty,
    };

    // ---- 匿名接口、Development 兼容桥、漏挂中间件、不带只读头 ----

    [Fact]
    public async Task AnonymousEndpointsAreNotAffectedByTheViewHeader()
    {
        var routes = host.ControllerEndpoints().Where(item => item.Anonymous)
            .SelectMany(item => (item.Reads ? new[] { "GET" } : []).Concat(item.WriteMethods).Select(method => (item, method)))
            .ToArray();
        Assert.True(routes.Length >= 30, $"只发现 {routes.Length} 条匿名路由。");

        var failures = new List<string>();
        foreach (var (endpoint, method) in routes)
        {
            var reply = await host.SendAsync(method, Url(endpoint.Route), AdminToken, view: Target.ToString(), probe: true,
                multipart: endpoint.Multipart);
            if (reply.Status != HttpStatusCode.NoContent || reply.Matched != endpoint.Name)
                failures.Add($"{method} {endpoint}: {reply}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"匿名路由 {routes.Length} 条带只读头仍然通过。");
    }

    [Fact]
    public async Task DevelopmentBridgeCannotUseTheAdminView()
    {
        await using var development = await Host.StartAsync(Environments.Development);

        foreach (var method in new[] { "GET", "POST" })
        {
            var reply = await development.SendAsync(method, Competitors, token: null, tenantHeader: Target.ToString(), view: Target.ToString(),
                body: new { name = "竞品" });
            AssertError(reply, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED", Matched(method));
        }
        Assert.Empty(development.Management.Calls);
        Assert.Empty(development.Views.Calls);

        // 同一个宿主不带只读头时兼容桥照常。
        var bridge = await development.SendAsync("GET", Competitors, token: null, tenantHeader: Target.ToString());
        Assert.True(bridge.Status == HttpStatusCode.OK, bridge.ToString());
    }

    [Fact]
    public async Task MissingMiddlewareRejectsInsteadOfGranting()
    {
        await using var bare = await Host.StartAsync(Environments.Production, withMiddleware: false);

        foreach (var (method, path, action) in new[]
                 {
                     ("GET", Competitors, "ManagementController.Competitors"),
                     ("POST", Competitors, "ManagementController.CreateCompetitor"),
                     ("GET", $"/api/v1/sites/{site}/analytics/evidence", "AnalyticsController.Evidence"),
                 })
        {
            var reply = await bare.SendAsync(method, path, AdminToken, view: Target.ToString(), body: new { name = "竞品" });
            AssertError(reply, HttpStatusCode.Forbidden, AdminViewSessionRules.SessionRequiredCode, action);
        }
        Assert.Empty(bare.Management.Calls);
        Assert.Empty(bare.Views.Calls);
    }

    [Fact]
    public async Task WithoutTheViewHeaderTheAdministratorUsesTheOwnTeam()
    {
        var read = await host.SendAsync("GET", Competitors, AdminToken);
        Assert.True(read.Status == HttpStatusCode.OK, read.ToString());
        Assert.Equal(OwnTenant, Assert.Single(host.Management.Calls).Args[0]);

        var write = await host.SendAsync("POST", Competitors, AdminToken, body: new { name = "竞品" });
        Assert.True(write.Status == HttpStatusCode.Created, write.ToString());
        Assert.Equal(OwnTenant, host.Management.Calls.Last().Args[0]);
        Assert.Empty(host.Views.Calls);
    }

    // ---- 工具 ----

    private string Competitors => $"/api/v1/sites/{site}/competitors";

    private static string Matched(string method) => method == "GET" ? "ManagementController.Competitors" : "ManagementController.CreateCompetitor";

    private static void AssertError(Reply reply, HttpStatusCode status, string code, string matched)
        => Assert.True(reply.Status == status && reply.Code == code && reply.Matched == matched,
            $"期望 {(int)status} {code} matched={matched}，实际 {reply}");

    private void AssertGrantLookups(params Guid[] tenants)
    {
        Assert.Equal(tenants.Length, host.Views.Calls.Count);
        Assert.All(host.Views.Calls.Zip(tenants), pair =>
        {
            Assert.Equal(nameof(IAdminViewSessionStore.FindGrantAsync), pair.First.Method);
            Assert.Equal(AdminUser, pair.First.Args[0]);
            Assert.Equal(pair.Second, pair.First.Args[1]);
        });
    }

    private void AssertOnlySessionValidation(int requests)
    {
        Assert.Equal(requests, host.Identity.Calls.Count);
        Assert.All(host.Identity.Calls, call => Assert.Equal(nameof(IIdentityStore.ValidateSessionAsync), call.Method));
    }

    private void AssertNoBusinessStoreCall()
    {
        var called = host.BusinessStores.Where(item => !item.Value.Calls.IsEmpty)
            .Select(item => $"{item.Key.Name}: {string.Join(", ", item.Value.Calls.Select(call => call.Method))}").ToArray();
        Assert.True(called.Length == 0, "不应有业务 Store 调用：" + string.Join("；", called));
    }

    // 按路由模板生成 URL：guid 约束填随机 GUID，其余参数填占位值。
    private static string Url(RouteEndpoint endpoint)
        => "/" + string.Join('/', endpoint.RoutePattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => parameter.ParameterPolicies.Any(policy => policy.Content == "guid")
                ? Guid.NewGuid().ToString()
                : "placeholder",
            _ => throw new InvalidOperationException($"无法为路由 {endpoint.RoutePattern.RawText} 生成 URL。"),
        }))));

    /// <summary>一个 Controller endpoint 及其与只读视角有关的元数据。</summary>
    private sealed record EndpointInfo(RouteEndpoint Route, string Controller, string Action, bool Anonymous,
        IReadOnlyList<string> WriteMethods, bool Reads, bool Multipart, AdminViewArea? Area, bool SessionEndpoint)
    {
        public (string Controller, string Action) Key => (Controller, Action);

        public string Name => $"{Controller}.{Action}";

        public bool Readable => Area.HasValue;

        public override string ToString() => $"{Route.RoutePattern.RawText} ({Name})";
    }

    /// <summary>一次请求的结果：状态码、错误码与文案（没有统一错误结构时为空）、路由命中的 action、原始响应体。</summary>
    private sealed record Reply(HttpStatusCode Status, string? Code, string? Message, string? Matched, string Text)
    {
        public override string ToString() => $"{(int)Status} code={Code ?? "-"} matched={Matched ?? "-"} body={Text}";
    }

    /// <summary>进程内宿主：真实会话中间件 + 只读视角中间件（可省略）+ 默认会话策略 + 全部 Controller；只注册测试用到的 Store 桩。</summary>
    private sealed class Host : IAsyncDisposable
    {
        private Host(WebApplication app, IReadOnlyDictionary<Type, McpStoreProxy> stores, McpStoreProxy views)
        {
            App = app;
            Stores = stores;
            Views = views;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        }

        internal WebApplication App { get; }
        internal HttpClient Client { get; }
        internal IReadOnlyDictionary<Type, McpStoreProxy> Stores { get; }
        internal McpStoreProxy Views { get; }
        internal McpStoreProxy Management => Stores[typeof(IManagementStore)];
        internal McpStoreProxy Identity => Stores[typeof(IIdentityStore)];
        internal McpStoreProxy Collector => Stores[typeof(IVisibilityCollectorStore)];
        internal McpStoreProxy Throttle => Stores[typeof(ILoginThrottleStore)];
        internal McpStoreProxy Studio => Stores[typeof(IArticleStudioService)];
        internal McpStoreProxy Research => Stores[typeof(IResearchStore)];

        /// <summary>放行接口所在 Controller 的依赖里，除上面几个之外的接口。</summary>
        private static readonly Type[] ReadDependencies =
        [
            typeof(IPromptMonitoringService), typeof(ICollectionScheduleStore), typeof(ITeamSummaryQuery), typeof(ISubscriptionStore),
            typeof(IAnalyticsQueryStore), typeof(IAnalysisStore), typeof(ICloroVisibilityStore), typeof(ICloroSettingsStore), typeof(ICloroKeyPool),
            typeof(IAnswerProviderSettingsStore), typeof(IVisibilityRunQueryStore), typeof(IAppCollectionStore), typeof(IModelVisibilityStore),
            typeof(ICollectionCoverageService), typeof(IAppCollectionStatusQuery), typeof(IMonitoringRoundSettingsStore),
        ];

        /// <summary>除会话校验（<see cref="IIdentityStore"/>）之外的全部 Store 桩。</summary>
        internal IEnumerable<KeyValuePair<Type, McpStoreProxy>> BusinessStores => Stores.Where(item => item.Key != typeof(IIdentityStore));

        /// <summary>清空全部桩的调用记录。</summary>
        internal void ClearCalls()
        {
            foreach (var proxy in Stores.Values.Append(Views)) proxy.Calls.Clear();
        }

        /// <summary>为真时视图会话 Store 的每个方法抛出 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED（迁移 077 未执行）。</summary>
        internal bool SchemaMissing { get; set; }

        internal static async Task<Host> StartAsync(string environment, bool withMiddleware = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(HealthController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = environment
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            var stores = new Dictionary<Type, McpStoreProxy>();
            McpStoreProxy Register<T>() where T : class
            {
                var (store, proxy) = McpStoreProxy.Create<T>();
                builder.Services.AddSingleton(store);
                stores[typeof(T)] = proxy;
                return proxy;
            }

            var management = Register<IManagementStore>();
            management.Handlers[nameof(IManagementStore.ListCompetitorsAsync)] = _ => Task.FromResult(new CursorPage<CompetitorView>([], null));
            management.Handlers[nameof(IManagementStore.CreateCompetitorAsync)] = _ => Task.FromResult(
                new CompetitorView(Guid.NewGuid(), "竞品", [], [], "active", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

            var revokedCalls = 0;
            var identity = Register<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args =>
            {
                var token = (string)args[0]!;
                AuthUserView? user = token switch
                {
                    AdminToken => new(AdminUser, "admin@example.test", null, "active",
                        [new(OwnTenant, "自己的团队", "owner", "active")], IsSystemAdmin: true),
                    MemberToken => new(MemberUser, "member@example.test", null, "active",
                        [new(Target, "目标团队", "owner", "active")], IsSystemAdmin: false),
                    RevokedToken => new(AdminUser, "admin@example.test", null, "active",
                        [new(OwnTenant, "自己的团队", "owner", "active")], IsSystemAdmin: Interlocked.Increment(ref revokedCalls) == 1),
                    _ => null,
                };
                return Task.FromResult(user is null ? null : new AuthenticatedRequestContext(user, Guid.NewGuid(), token));
            };
            Register<IVisibilityCollectorStore>();
            Register<ILoginThrottleStore>();
            Register<IArticleStudioService>();
            var research = Register<IResearchStore>();
            research.Handlers[nameof(IResearchStore.IsSystemAdministratorAsync)] = args => Task.FromResult((Guid)args[0]! == AdminUser);
            // 放行接口所在 Controller 的其余依赖：只记录调用的桩（没有登记处理函数的方法被调用时抛出，响应 500），用来看到达 Store 的租户。
            var create = typeof(McpStoreProxy).GetMethod(nameof(McpStoreProxy.Create))!;
            foreach (var type in ReadDependencies)
            {
                var pair = (System.Runtime.CompilerServices.ITuple)create.MakeGenericMethod(type).Invoke(null, null)!;
                builder.Services.AddSingleton(type, pair[0]!);
                stores[type] = (McpStoreProxy)pair[1]!;
            }

            var (viewStore, views) = McpStoreProxy.Create<IAdminViewSessionStore>();
            builder.Services.AddSingleton(viewStore);

            builder.Services.AddSingleton(TimeProvider.System);
            // 只为激活 Controller 构造；测试路径不会打开连接。
            builder.Services.AddSingleton(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=unused;User ID=unused;Password=unused"));
            builder.Services.AddSingleton<TenantContextResolver>();
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddControllers().AddApplicationPart(typeof(HealthController).Assembly);

            var app = builder.Build();
            app.UseMiddleware<SessionAuthenticationMiddleware>();
            if (withMiddleware) app.UseMiddleware<AdminViewContextMiddleware>();
            app.Use((context, next) =>
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action)
                    context.Response.Headers[MatchedHeader] = $"{action.ControllerTypeInfo.Name}.{action.MethodInfo.Name}";
                return next(context);
            });
            app.UseAuthorization();
            app.Use((context, next) =>
            {
                if (!context.Request.Headers.ContainsKey(ProbeHeader)) return next(context);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            app.MapControllers().RequireJogeoaiSession();
            await app.StartAsync();

            var host = new Host(app, stores, views);
            views.Handlers[nameof(IAdminViewSessionStore.FindGrantAsync)] = args =>
            {
                if (host.SchemaMissing) throw AdminViewSessionRules.Error(AdminViewSessionRules.SchemaNotMigratedCode);
                var tenant = (Guid)args[1]!;
                var expires = DateTimeOffset.UtcNow.AddMinutes(30);
                return Task.FromResult(tenant switch
                {
                    _ when tenant == Target => new AdminViewGrantLookup(true, TenantStatuses.Active, ViewSession, expires),
                    _ when tenant == FrozenTarget => new AdminViewGrantLookup(true, TenantStatuses.Frozen, ViewSession, expires),
                    _ when tenant == NoSessionTenant => new AdminViewGrantLookup(true, TenantStatuses.Active, null, null),
                    _ => AdminViewGrantLookup.TenantMissing,
                });
            };
            views.Handlers[nameof(IAdminViewSessionStore.StartAsync)] = args =>
            {
                var request = (AdminViewSessionCreateRequest)args[0]!;
                return Task.FromResult(new AdminViewSessionView(ViewSession, new(request.TenantId!.Value, "租户", "active", false),
                    request.SiteId, DateTimeOffset.UtcNow.AddMinutes(60)));
            };
            views.Handlers[nameof(IAdminViewSessionStore.EndAsync)] = args =>
                Task.FromResult(new AdminViewSessionEndResult((Guid)args[0]!, true, DateTimeOffset.UtcNow));
            return host;
        }

        internal IReadOnlyList<EndpointInfo> ControllerEndpoints()
            => ((IEndpointRouteBuilder)App).DataSources.SelectMany(source => source.Endpoints)
                .Select(endpoint => (Endpoint: endpoint, Action: endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()))
                .Where(item => item.Action is not null)
                .Select(item =>
                {
                    // 没有声明方法的 endpoint 接受任意方法，按既可读又可写处理。
                    var methods = item.Endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } declared
                        ? declared : ["GET", "POST"];
                    return new EndpointInfo(Assert.IsType<RouteEndpoint>(item.Endpoint), item.Action!.ControllerTypeInfo.Name,
                        item.Action.MethodInfo.Name, item.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null,
                        methods.Where(method => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
                            .ToArray(),
                        methods.Any(HttpMethods.IsGet),
                        // 声明了 multipart 的上传接口：请求体类型不符时路由直接给 415，选不中这个 endpoint。
                        item.Endpoint.Metadata.GetMetadata<ConsumesAttribute>()?.ContentTypes
                            .Any(type => type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)) == true,
                        item.Endpoint.Metadata.GetMetadata<AdminViewReadableAttribute>()?.Area,
                        item.Endpoint.Metadata.GetMetadata<AdminViewSessionEndpointAttribute>() is not null);
                })
                .ToArray();

        /// <summary>需要会话的写路由（endpoint × 非安全方法）。</summary>
        internal IReadOnlyList<(EndpointInfo Endpoint, string Method)> WriteRoutes()
            => ControllerEndpoints().Where(item => !item.Anonymous)
                .SelectMany(item => item.WriteMethods.Select(method => (item, method)))
                .ToArray();

        /// <summary>需要会话的 GET 路由。</summary>
        internal IReadOnlyList<EndpointInfo> ReadRoutes() => ControllerEndpoints().Where(item => !item.Anonymous && item.Reads).ToArray();

        internal Task<Reply> SendAsync(string method, string path, string? token, string? tenantHeader = null, string? view = null,
            bool probe = false, object? body = null, bool multipart = false)
            => SendAsync(method, path, token, view is null ? null : new[] { view }, tenantHeader, probe, body, multipart);

        internal async Task<Reply> SendAsync(string method, string path, string? token, string[]? views, string? tenantHeader = null,
            bool probe = false, object? body = null, bool multipart = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (multipart)
                request.Content = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "upload.bin" } };
            else if (method is "POST" or "PUT" or "PATCH") request.Content = JsonContent.Create(body ?? new { });
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (tenantHeader is not null) request.Headers.Add("X-Tenant-Id", tenantHeader);
            if (views is not null)
                foreach (var value in views) Assert.True(request.Headers.TryAddWithoutValidation(AdminViewContext.HeaderName, value));
            if (probe) request.Headers.Add(ProbeHeader, "1");
            using var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var (code, message) = ReadError(text);
            return new Reply(response.StatusCode, code, message,
                response.Headers.TryGetValues(MatchedHeader, out var matched) ? matched.Single() : null, text);
        }

        private static (string? Code, string? Message) ReadError(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return (null, null);
            try
            {
                using var body = JsonDocument.Parse(text);
                if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object)
                    return (error.TryGetProperty("code", out var code) ? code.GetString() : null,
                        error.TryGetProperty("message", out var message) ? message.GetString() : null);
            }
            catch (JsonException)
            {
                // 不是统一错误结构（例如模型校验的 ProblemDetails 或空响应），按没有错误码处理。
            }
            return (null, null);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
