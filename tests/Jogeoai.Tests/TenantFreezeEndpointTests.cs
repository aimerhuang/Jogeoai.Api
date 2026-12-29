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
/// 租户冻结拦截的宿主级测试：进程内宿主，使用与 Program.cs 相同的 <c>AddJogeoaiSessionAuthorization()</c> /
/// <c>RequireJogeoaiSession()</c>，搭建方式与 <see cref="SessionAuthorizationEndpointTests"/> 相同。
/// 1) 清单对账：带 <see cref="TenantFreezeExemptAttribute"/> 的写 endpoint 必须逐条出现在写死的豁免清单里、理由一致、清单无过期条目；
/// 2) 黑盒：每一个未豁免的写 endpoint，用「唯一成员关系所在租户已冻结」的会话请求，都是 403 TENANT_FROZEN，Store 零调用；
/// 3) 不误伤：同一批 endpoint 换成正常租户的会话能通过授权；冻结租户的 GET、豁免的写入、匿名入口不被拦；
///    属于两个租户的用户只有请求头指向冻结租户时才被拦。不连数据库、不发出站请求。
/// </summary>
public sealed class TenantFreezeEndpointTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string FrozenToken = "session-of-a-frozen-tenant-only";
    private const string ActiveToken = "session-of-an-active-tenant-only";
    private const string BothToken = "session-of-a-frozen-and-an-active-tenant";

    // 带这个请求头时，测试宿主在授权通过之后、Controller 激活之前直接返回 204：用来证明「授权没有拦」，而不必注册各 Controller 的业务服务。
    private const string ProbeHeader = "X-Test-Authorization-Probe";

    // 测试宿主把路由选中的 action 写进这个响应头，用来确认按模板生成的 URL 确实命中了目标 endpoint。
    private const string MatchedHeader = "X-Test-Matched-Action";

    /// <summary>
    /// 冻结拦截的豁免清单（Controller 类型名, 方法名）→ 理由，按 action 逐条列。新增 <see cref="TenantFreezeExemptAttribute"/>，
    /// 或给已经类级豁免的 Controller 新增写 action，都必须同步修改这里，作为评审闸门。
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Controller, string Action), TenantFreezeExemption> Exemptions = BuildExemptions();

    private static Dictionary<(string Controller, string Action), TenantFreezeExemption> BuildExemptions()
    {
        var result = new Dictionary<(string Controller, string Action), TenantFreezeExemption>();
        void Add(TenantFreezeExemption reason, string controller, params string[] actions)
        {
            foreach (var action in actions) result.Add((controller, action), reason);
        }

        // 只允许系统管理员调用，操作对象不是调用者自己的租户；管理员自己的租户被冻结时后台仍要可用。
        const TenantFreezeExemption admin = TenantFreezeExemption.SystemAdministrator;
        Add(admin, "AdminMonitoringController", "BackfillToday");
        Add(admin, "AdminTenantsController", "SetStatus", "UpdateMember", "AddMember");
        Add(admin, "AdminUsersController", "SetStatus", "RevokeSessions", "UnlockLogin", "SendPasswordReset", "SetSystemAdmin");
        Add(admin, "AdminViewSessionsController", "Start", "End");
        Add(admin, "AppCollectorAdminController", "RegisterNode", "RotateNodeToken", "DisableNode", "ResumeNode", "SetNodeMaxDevices",
            "DisableBinding", "ResumeBinding", "SetBindingLimits", "PausePlatform", "ResumePlatform", "SetPlatformLimits",
            "RestorePlatformEntry", "SetPlatformAnswerModeControl", "ExcludePrompt", "RevokePromptExclusion");
        Add(admin, "AppCollectorTerminalAdminController", "Enroll", "Reauthorize", "RevokeCode", "Rename", "RevokeCredential");
        Add(admin, "ArticleModelsController", "Create", "Update", "Delete");
        Add(admin, "BlogArticlesAdminController", "Create", "Update", "Publish", "Unpublish", "Delete", "UploadImage", "UploadVideo");
        Add(admin, "BlogCategoriesAdminController", "Create", "Update", "Delete");
        Add(admin, "CloroController", "SaveSettings", "Test");
        Add(admin, "CloroKeysController", "Create", "Update", "Archive", "RefreshCredits", "RefreshAllCredits");
        Add(admin, "CollectionChannelsController", "Update");
        Add(admin, "CollectorPoolAdminController", "RegisterProfile", "SetProfileStatus", "ConfigurePlatform", "ResumePlatform");
        Add(admin, "CollectorRuntimeSettingsController", "Update");
        Add(admin, "DeepSeekProviderController", "SaveSettings", "Test");
        Add(admin, "DoubaoProviderController", "SaveSettings", "Test");
        Add(admin, "ModelVisibilityController", "Update");
        Add(admin, "PackyProviderController", "SaveSettings", "Test");
        // 国内平台的主备设置（093）：全局设置，不属于调用者的租户。
        Add(admin, "PlatformRoutesController", "Update", "UpdateSettings");
        Add(admin, "ResearchProvidersController", "Save");
        Add(admin, "SubscriptionAdminController", "CreateBatch", "RevokeCode", "AssignTenantSubscription", "UpdatePlan");
        Add(admin, "CreditsController", "Grant");
        // 公开榜单的后台管理（全局榜单，不属于调用者的租户；Trellis 12-12-public-geo-brand-ranking）。
        Add(admin, "AdminPublicRankingsController", "SetStatus", "CreateBrand", "UpdateBrand", "SetExclusions", "CreateQuestion",
            "UpdateQuestion", "Recompute", "Publish", "Withdraw", "Recollect", "Discard");
        // 来源域名审核（078）：写全局来源域名字典与候选表，不属于调用者的租户。
        Add(admin, "AdminCitationDomainCandidatesController", "Approve", "BatchApprove", "Reject", "Requeue");
        // 后台「登录方式」（085）：全局的谷歌登录配置，不属于调用者的租户。
        Add(admin, "AdminAuthProvidersController", "Update");
        // 后台「系统告警」（095）：全局告警的处理状态，不属于调用者的租户。
        Add(admin, "AdminSystemAlertsController", "SetStatus");

        // 只写调用者本人的数据，不解析租户。
        Add(TenantFreezeExemption.UserScoped, "FreeCheckController", "Claim");
        // 修改调用者本人的密码（12-15-password-selfservice）：只改自己的账号，不涉及租户数据。
        Add(TenantFreezeExemption.UserScoped, "AuthController", "ChangePassword");
        // 绑定 / 解绑调用者本人的谷歌账号（085，12-15-google-login）：只写调用者自己的外部身份，不涉及租户数据。
        Add(TenantFreezeExemption.UserScoped, "ExternalAuthController", "StartLink", "Unlink");

        // 用 POST 传参的只读接口：页面加载时会调用，拦了会让只读页面报错。
        const TenantFreezeExemption readOnly = TenantFreezeExemption.ReadOnly;
        Add(readOnly, "MonitoringTargetsEstimateController", "Estimate");
        Add(readOnly, "PromptMonitoringController", "Estimate");
        Add(readOnly, "TeamController", "EstimateMonitoringConfig");
        Add(readOnly, "KnowledgeController", "Search");
        // 引导完成前的首轮采集预估（12-25-homepage-lead-check-p1-api）：只计算，不保存提问和平台，不建计划。
        Add(readOnly, "OnboardingController", "EstimateFirstRound");
        return result;
    }

    private readonly Guid frozenTenant = Guid.NewGuid();
    private readonly Guid activeTenant = Guid.NewGuid();
    private readonly Guid site = Guid.NewGuid();
    private Host host = null!;

    public async Task InitializeAsync() => host = await Host.StartAsync(Environments.Production, frozenTenant, activeTenant);

    public async Task DisposeAsync() => await host.DisposeAsync();

    // ---- 1) 清单对账 ----

    [Fact]
    public void ExemptWriteEndpointsMatchTheReviewedList()
    {
        var endpoints = host.ControllerEndpoints();
        Assert.True(endpoints.Count > 100, $"只发现 {endpoints.Count} 个 Controller endpoint，宿主未加载全部 Controller。");

        var seen = new HashSet<(string Controller, string Action)>();
        var problems = new List<string>();
        foreach (var endpoint in endpoints.Where(item => !item.Anonymous && item.WriteMethods.Count > 0))
        {
            if (endpoint.Exemption is not { } reason) continue;
            seen.Add(endpoint.Key);
            if (!Exemptions.TryGetValue(endpoint.Key, out var expected))
                problems.Add($"未登记的豁免：{endpoint}（{reason}）。确认它不是租户侧写入后再加进清单。");
            else if (expected != reason)
                problems.Add($"豁免理由不一致：{endpoint} 标注为 {reason}，清单为 {expected}。");
        }
        problems.AddRange(Exemptions.Keys.Where(key => !seen.Contains(key))
            .Select(key => $"清单条目已过期（没有带豁免标注的写 endpoint）：{key.Controller}.{key.Action}"));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        output.WriteLine($"带豁免标注的写 action {seen.Count} 个，与清单 {Exemptions.Count} 条一致。");
    }

    // ---- 2) 黑盒：全部未豁免的写 endpoint ----

    [Fact]
    public async Task FrozenTenantIsRejectedOnEveryNonExemptWriteEndpoint()
    {
        var routes = host.WriteRoutes(exempt: false);
        Assert.True(routes.Count >= 80, $"只发现 {routes.Count} 条未豁免的写路由，枚举方式可能失效。");

        var failures = new List<string>();
        foreach (var (endpoint, method) in routes)
        {
            var reply = await host.SendAsync(method, Url(endpoint.Route), FrozenToken, multipart: endpoint.Multipart);
            if (reply.Status != HttpStatusCode.Forbidden || reply.Code != TenantFreeze.Code || reply.Message != TenantFreeze.Message
                || reply.Matched != endpoint.Name)
                failures.Add($"{method} {endpoint}: {reply}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"未豁免的写路由 {routes.Count} 条（{routes.Select(route => route.Endpoint.Key).Distinct().Count()} 个 action），全部 403 TENANT_FROZEN。");
        // 拒绝发生在 Controller 激活之前：除会话校验外没有任何 Store 调用。
        Assert.Empty(host.Management.Calls);
        Assert.Empty(host.Collector.Calls);
        Assert.Empty(host.Throttle.Calls);
        Assert.Empty(host.Studio.Calls);
        Assert.Equal(routes.Count, host.Identity.Calls.Count);
        Assert.All(host.Identity.Calls, call => Assert.Equal(nameof(IIdentityStore.ValidateSessionAsync), call.Method));
    }

    // ---- 3) 不误伤 ----

    [Fact]
    public async Task ActiveTenantPassesAuthorizationOnTheSameEndpoints()
        => await AssertAuthorizedAsync(host.WriteRoutes(exempt: false), ActiveToken, minimum: 80);

    [Fact]
    public async Task FrozenTenantPassesAuthorizationOnEveryRead()
        => await AssertAuthorizedAsync(host.ControllerEndpoints().Where(item => !item.Anonymous && item.Reads)
            .Select(item => (item, "GET")).ToArray(), FrozenToken, minimum: 50);

    [Fact]
    public async Task FrozenTenantPassesAuthorizationOnExemptEndpoints()
        => await AssertAuthorizedAsync(host.WriteRoutes(exempt: true), FrozenToken, minimum: Exemptions.Count);

    [Fact]
    public async Task FrozenTenantSessionDoesNotAffectAnonymousEndpoints()
        => await AssertAuthorizedAsync(host.ControllerEndpoints().Where(item => item.Anonymous)
            .SelectMany(item => item.WriteMethods.Select(method => (item, method))).ToArray(), FrozenToken, minimum: 15);

    [Fact]
    public async Task FrozenTenantReadReachesTheControllerAndTheStore()
    {
        var reply = await host.SendAsync("GET", $"/api/v1/sites/{site}/competitors", FrozenToken);

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        var call = Assert.Single(host.Management.Calls);
        Assert.Equal(nameof(IManagementStore.ListCompetitorsAsync), call.Method);
        Assert.Equal(frozenTenant, call.Args[0]);
    }

    /// <summary>
    /// GET 不经过拦截；创作准备接口在可写时会建素材预览和知识上下文行，冻结的团队按只读角色处理：
    /// 传给服务的「可写」标志为假。按本次请求解析出的租户判断，而不是用户名下有没有冻结的团队。
    /// </summary>
    [Theory]
    [InlineData(FrozenToken, null, false)]
    [InlineData(ActiveToken, null, true)]
    [InlineData(BothToken, "frozen", false)]
    [InlineData(BothToken, "active", true)]
    public async Task ArticleStudioPrepareIsReadOnlyForFrozenTenant(string token, string? header, bool canWrite)
    {
        var tenantHeader = header switch { "frozen" => frozenTenant.ToString(), "active" => activeTenant.ToString(), _ => null };

        var reply = await host.SendAsync("GET", $"/api/v1/sites/{site}/article-studio/prepare?promptId={Guid.NewGuid()}", token, tenantHeader);

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        var call = Assert.Single(host.Studio.Calls);
        Assert.Equal(nameof(IArticleStudioService.PrepareAsync), call.Method);
        Assert.Equal(canWrite ? activeTenant : frozenTenant, call.Args[0]);
        Assert.Equal(canWrite, Assert.IsType<bool>(call.Args[3]));
    }

    [Fact]
    public async Task MultiTenantUserIsRejectedWhenTheHeaderPointsAtTheFrozenTenant()
    {
        var reply = await CreateCompetitorAsync(BothToken, frozenTenant.ToString());

        AssertError(reply, HttpStatusCode.Forbidden, TenantFreeze.Code);
        Assert.Equal(TenantFreeze.Message, reply.Message);
        Assert.Empty(host.Management.Calls);
    }

    [Fact]
    public async Task MultiTenantUserWritesToTheActiveTenant()
    {
        var reply = await CreateCompetitorAsync(BothToken, activeTenant.ToString());

        Assert.True(reply.Status == HttpStatusCode.Created, reply.ToString());
        var call = Assert.Single(host.Management.Calls);
        Assert.Equal(nameof(IManagementStore.CreateCompetitorAsync), call.Method);
        Assert.Equal(activeTenant, call.Args[0]);
    }

    /// <summary>拦截解析不出成员关系时放行，由 action 自己的租户解析按原有错误码响应；这些请求本来就到不了任何租户的数据。</summary>
    [Theory]
    [InlineData(BothToken, null, HttpStatusCode.BadRequest, "TENANT_REQUIRED")]
    [InlineData(BothToken, "not-a-guid", HttpStatusCode.BadRequest, "TENANT_REQUIRED")]
    [InlineData(BothToken, "5f0c3c0e-3a45-4d0b-9c59-0d3b6c7a1e11", HttpStatusCode.Forbidden, "TENANT_FORBIDDEN")]
    [InlineData(FrozenToken, "not-a-guid", HttpStatusCode.BadRequest, "TENANT_REQUIRED")]
    [InlineData(FrozenToken, "5f0c3c0e-3a45-4d0b-9c59-0d3b6c7a1e11", HttpStatusCode.Forbidden, "TENANT_FORBIDDEN")]
    public async Task UnresolvedTenantIsLeftToTheAction(string token, string? header, HttpStatusCode status, string code)
    {
        var reply = await CreateCompetitorAsync(token, header);

        AssertError(reply, status, code);
        Assert.Equal("ManagementController.CreateCompetitor", reply.Matched);
        Assert.Empty(host.Management.Calls);
    }

    /// <summary>
    /// Development 兼容桥没有会话，也就没有租户状态，拦截不处理；冻结租户在这条路径上由 Store 事务内的检查兜底
    /// （CloroVisibilityStore.CreateRunAsync、ManagementStore.CreateBrandAsync）。
    /// </summary>
    [Fact]
    public async Task DevelopmentBridgeWithoutSessionIsNotIntercepted()
    {
        await using var development = await Host.StartAsync(Environments.Development, frozenTenant, activeTenant);

        var reply = await development.SendAsync("POST", $"/api/v1/sites/{site}/competitors", token: null,
            tenantHeader: frozenTenant.ToString(), body: new { name = "竞品" });

        Assert.True(reply.Status == HttpStatusCode.Created, reply.ToString());
        Assert.Equal(frozenTenant, Assert.Single(development.Management.Calls).Args[0]);
    }

    private Task<Reply> CreateCompetitorAsync(string token, string? tenantHeader)
        => host.SendAsync("POST", $"/api/v1/sites/{site}/competitors", token, tenantHeader, body: new { name = "竞品" });

    // 授权通过的判据：探针在授权之后返回 204，并且路由命中的就是目标 action。
    private async Task AssertAuthorizedAsync(IReadOnlyList<(EndpointInfo Endpoint, string Method)> routes, string token, int minimum)
    {
        Assert.True(routes.Count >= minimum, $"只发现 {routes.Count} 条路由（至少应有 {minimum} 条），枚举方式可能失效。");

        var failures = new List<string>();
        foreach (var (endpoint, method) in routes)
        {
            var reply = await host.SendAsync(method, Url(endpoint.Route), token, probe: true, multipart: endpoint.Multipart);
            if (reply.Status != HttpStatusCode.NoContent || reply.Matched != endpoint.Name)
                failures.Add($"{method} {endpoint}: {reply}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        output.WriteLine($"{routes.Count} 条路由（{routes.Select(route => route.Endpoint.Key).Distinct().Count()} 个 action）通过授权。");
        Assert.Empty(host.Management.Calls);
    }

    private static void AssertError(Reply reply, HttpStatusCode status, string code)
        => Assert.True(reply.Status == status && reply.Code == code, $"期望 {(int)status} {code}，实际 {reply}");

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

    /// <summary>一个 Controller endpoint 及其与冻结拦截有关的元数据。</summary>
    private sealed record EndpointInfo(RouteEndpoint Route, string Controller, string Action, bool Anonymous,
        TenantFreezeExemption? Exemption, IReadOnlyList<string> WriteMethods, bool Reads, bool Multipart)
    {
        public (string Controller, string Action) Key => (Controller, Action);

        public string Name => $"{Controller}.{Action}";

        public override string ToString() => $"{Route.RoutePattern.RawText} ({Name})";
    }

    /// <summary>一次请求的结果：状态码、错误码与文案（没有统一错误结构时为空）、路由命中的 action、原始响应体。</summary>
    private sealed record Reply(HttpStatusCode Status, string? Code, string? Message, string? Matched, string Text)
    {
        public override string ToString() => $"{(int)Status} code={Code ?? "-"} matched={Matched ?? "-"} body={Text}";
    }

    /// <summary>进程内宿主：真实会话中间件 + 默认会话策略 + 全部 Controller；只注册测试用到的 Store 桩。</summary>
    private sealed class Host : IAsyncDisposable
    {
        private Host(WebApplication app, McpStoreProxy management, McpStoreProxy identity, McpStoreProxy collector, McpStoreProxy throttle,
            McpStoreProxy studio)
        {
            App = app;
            Studio = studio;
            Management = management;
            Identity = identity;
            Collector = collector;
            Throttle = throttle;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        }

        internal WebApplication App { get; }
        internal HttpClient Client { get; }
        internal McpStoreProxy Management { get; }
        internal McpStoreProxy Identity { get; }
        internal McpStoreProxy Collector { get; }
        internal McpStoreProxy Throttle { get; }
        internal McpStoreProxy Studio { get; }

        internal static async Task<Host> StartAsync(string environment, Guid frozenTenant, Guid activeTenant)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(HealthController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = environment
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            var (managementStore, management) = McpStoreProxy.Create<IManagementStore>();
            management.Handlers[nameof(IManagementStore.ListCompetitorsAsync)] = _ =>
                Task.FromResult(new CursorPage<CompetitorView>([], null));
            management.Handlers[nameof(IManagementStore.CreateCompetitorAsync)] = _ => Task.FromResult(
                new CompetitorView(Guid.NewGuid(), "竞品", [], [], "active", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

            TenantMembershipView frozen = new(frozenTenant, "已冻结团队", "owner", "active", TenantStatuses.Frozen);
            TenantMembershipView active = new(activeTenant, "正常团队", "owner", "active", TenantStatuses.Active);
            var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args =>
            {
                var token = (string)args[0]!;
                IReadOnlyList<TenantMembershipView>? memberships = token switch
                {
                    FrozenToken => [frozen],
                    ActiveToken => [active],
                    BothToken => [frozen, active],
                    _ => null,
                };
                return Task.FromResult(memberships is null ? null : new AuthenticatedRequestContext(
                    new(Guid.NewGuid(), "member@example.test", null, "active", memberships), Guid.NewGuid(), token));
            };
            var (collectorStore, collector) = McpStoreProxy.Create<IVisibilityCollectorStore>();
            var (throttleStore, throttle) = McpStoreProxy.Create<ILoginThrottleStore>();
            var (studioService, studio) = McpStoreProxy.Create<IArticleStudioService>();
            studio.Handlers[nameof(IArticleStudioService.PrepareAsync)] = _ =>
                Task.FromResult(new ArticleStudioPrepareView([], null, 100m, 0m, true, 5000));

            builder.Services.AddSingleton(managementStore);
            builder.Services.AddSingleton(identityStore);
            builder.Services.AddSingleton(collectorStore);
            builder.Services.AddSingleton(throttleStore);
            builder.Services.AddSingleton(studioService);
            builder.Services.AddSingleton(TimeProvider.System);
            // 只为激活 Controller 构造；测试路径不会打开连接。
            builder.Services.AddSingleton(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=unused;User ID=unused;Password=unused"));
            builder.Services.AddSingleton<TenantContextResolver>();
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddControllers().AddApplicationPart(typeof(HealthController).Assembly);

            var app = builder.Build();
            app.UseMiddleware<SessionAuthenticationMiddleware>();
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
            return new Host(app, management, identity, collector, throttle, studio);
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
                        item.Endpoint.Metadata.GetMetadata<TenantFreezeExemptAttribute>()?.Reason,
                        methods.Where(method => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
                            .ToArray(),
                        methods.Any(HttpMethods.IsGet),
                        // 声明了 multipart 的上传接口：请求体类型不符时路由直接给 415，选不中这个 endpoint。
                        item.Endpoint.Metadata.GetMetadata<ConsumesAttribute>()?.ContentTypes
                            .Any(type => type.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)) == true);
                })
                .ToArray();

        /// <summary>需要会话的写路由（endpoint × 非安全方法），按是否带豁免标注筛选。</summary>
        internal IReadOnlyList<(EndpointInfo Endpoint, string Method)> WriteRoutes(bool exempt)
            => ControllerEndpoints().Where(item => !item.Anonymous && item.Exemption.HasValue == exempt)
                .SelectMany(item => item.WriteMethods.Select(method => (item, method)))
                .ToArray();

        internal async Task<Reply> SendAsync(string method, string path, string? token, string? tenantHeader = null, bool probe = false,
            object? body = null, bool multipart = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (multipart)
                request.Content = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "upload.bin" } };
            else if (method is "POST" or "PUT" or "PATCH") request.Content = JsonContent.Create(body ?? new { });
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (tenantHeader is not null) request.Headers.Add("X-Tenant-Id", tenantHeader);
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
