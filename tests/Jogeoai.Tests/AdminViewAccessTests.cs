using System.Runtime.CompilerServices;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Providers.Abstractions;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>
/// F4.1 只读视角下的统一入口与第二道防线：直接构造，不起宿主、不连数据库。在 <see cref="HttpContext.Items"/> 里放好
/// <see cref="AdminViewContextMiddleware"/> 会算出的状态，绕过入口层（授权要求），证明即使入口层失守，
/// <see cref="TenantContextResolver"/>、<see cref="TenantWriteAccess"/>、内容基类与 5 处角色判断也都把只读视角判为不可写。
/// </summary>
public sealed class AdminViewAccessTests
{
    private static readonly Guid Target = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000001");
    private static readonly Guid Own = Guid.Parse("bbbbbbbb-2222-0000-0000-000000000002");
    private static readonly Guid Admin = Guid.Parse("cccccccc-3333-0000-0000-000000000003");
    private static readonly Guid ViewSession = Guid.Parse("dddddddd-4444-0000-0000-000000000004");
    private static readonly Guid Site = Guid.Parse("eeeeeeee-5555-0000-0000-000000000005");

    // ---- 统一入口 ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireAccessReturnsTheTargetTenantTheAdminAndViewer(bool adminOwnsTheTarget)
    {
        var context = Granted(adminOwnsTheTarget);

        foreach (var development in new[] { false, true })
        {
            var access = Resolver(development).RequireAccess(context);
            Assert.Equal(TenantAccessKind.AdminView, access.Kind);
            Assert.Equal(Target, access.TenantId);
            Assert.Equal(Admin, access.UserId);
            Assert.Equal("viewer", access.Role);
            Assert.Null(access.MemberStatus);
            Assert.Equal(TenantStatuses.Active, access.TenantStatus);
            Assert.True(access.IsAdminView);
            Assert.True(access.IsViewer);
            Assert.Equal(Target, Resolver(development).Resolve(context));
            Assert.Equal(access, Resolver(development).RequireAccess(context, requireSession: true));
        }
    }

    [Fact]
    public void RequireAccessCarriesTheFrozenTargetStatus()
    {
        var context = Granted(tenantStatus: TenantStatuses.Frozen);
        Assert.Equal(TenantStatuses.Frozen, Resolver(false).RequireAccess(context).TenantStatus);
    }

    [Theory]
    [InlineData(AdminViewSessionRules.AuthenticationRequiredCode, 401)]
    [InlineData(AdminViewSessionRules.AdminRequiredCode, 403)]
    [InlineData(AdminViewSessionRules.TenantHeaderConflictCode, 400)]
    [InlineData(AdminViewSessionRules.InvalidTenantCode, 400)]
    [InlineData(AdminViewSessionRules.SchemaNotMigratedCode, 503)]
    [InlineData(AdminViewSessionRules.TenantNotFoundCode, 404)]
    [InlineData(AdminViewSessionRules.SessionRequiredCode, 403)]
    public void RejectedStateThrowsTheSameCode(string code, int status)
    {
        var context = WithHeader(WithAdminIdentity(new DefaultHttpContext(), ownsTarget: true));
        context.Items[AdminViewContext.ItemKey] = new AdminViewState(null, AdminViewRejection.For(code));

        var error = Assert.Throws<CollectorStoreException>(() => Resolver(true).RequireAccess(context));
        Assert.Equal(code, error.Code);
        Assert.Equal(status, error.StatusCode);
        Assert.Null(TenantContextResolver.TryResolveAccess(context));
    }

    /// <summary>状态缺失（中间件没有运行）时拒绝；带只读头时不回退到成员关系（管理员是目标租户 owner），也不回退到兼容桥。</summary>
    [Fact]
    public void MissingStateIsRejectedWithoutFallingBackToMembershipOrBridge()
    {
        var member = WithHeader(WithAdminIdentity(new DefaultHttpContext(), ownsTarget: true));
        member.Request.Headers["X-Tenant-Id"] = Target.ToString();
        AssertSessionRequired(() => Resolver(false).RequireAccess(member));
        Assert.Null(TenantContextResolver.TryResolveAccess(member));

        var bridge = WithHeader(new DefaultHttpContext());
        bridge.Request.Headers["X-Tenant-Id"] = Target.ToString();
        AssertSessionRequired(() => Resolver(true).RequireAccess(bridge));

        // 键存在但值为空白也算带了只读头。
        var blank = WithAdminIdentity(new DefaultHttpContext(), ownsTarget: true);
        blank.Request.Headers[AdminViewContext.HeaderName] = "";
        AssertSessionRequired(() => Resolver(false).RequireAccess(blank));
    }

    [Fact]
    public void MembershipReadsAreEmptyInTheAdminView()
    {
        var context = Granted(adminOwnsTheTarget: true);

        Assert.Null(TenantContextResolver.TryResolveMembership(context));
        Assert.Null(TenantContextResolver.FindMembership(context, Target));
        Assert.Null(TenantContextResolver.FindMembership(context, Own));
        Assert.Empty(TenantContextResolver.Memberships(context));
        var access = TenantContextResolver.TryResolveAccess(context);
        Assert.NotNull(access);
        Assert.Equal(TenantAccessKind.AdminView, access.Kind);
        Assert.Equal(Target, access.TenantId);
    }

    [Fact]
    public void FreezeGateDoesNotHandleTheAdminView()
    {
        var context = Granted(adminOwnsTheTarget: true, tenantStatus: TenantStatuses.Frozen);
        context.Request.Method = HttpMethods.Post;
        // 只读视角的写入由 AdminViewHandler 以 ADMIN_VIEW_READ_ONLY 拒绝，冻结拦截不重复拒绝。
        Assert.False(TenantFreezeHandler.IsBlocked(context));
    }

    /// <summary>判定表最后一行（H6）：有效状态、GET、带放行特性的 endpoint 通过；同样的请求换成写方法或去掉特性被拒绝。</summary>
    [Fact]
    public void HandlerPassesOnlyARegisteredReadWithAValidGrant()
    {
        var context = Granted();
        context.Request.Method = HttpMethods.Get;
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AdminViewReadableAttribute(AdminViewArea.Analytics)), "readable"));
        Assert.Null(AdminViewHandler.RejectionCode(context));
        context.Request.Method = HttpMethods.Head;
        Assert.Null(AdminViewHandler.RejectionCode(context));

        context.Request.Method = HttpMethods.Post;
        Assert.Equal(AdminViewSessionRules.ReadOnlyCode, AdminViewHandler.RejectionCode(context));

        context.Request.Method = HttpMethods.Get;
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(), "plain"));
        Assert.Equal(AdminViewSessionRules.NotAvailableCode, AdminViewHandler.RejectionCode(context));

        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AdminViewSessionEndpointAttribute()), "session"));
        context.Request.Method = HttpMethods.Post;
        Assert.Null(AdminViewHandler.RejectionCode(context));

        var noHeader = new DefaultHttpContext();
        noHeader.Request.Method = HttpMethods.Post;
        Assert.Null(AdminViewHandler.RejectionCode(noHeader));
    }

    // ---- 第二道防线 ----

    [Fact]
    public void TenantWriteAccessRefusesTheAdminView()
    {
        var context = Granted(adminOwnsTheTarget: true);
        var error = Assert.Throws<CollectorStoreException>(() => TenantWriteAccess.Require(context, Target));
        Assert.Equal(AdminViewSessionRules.ReadOnlyCode, error.Code);
        Assert.Equal(403, error.StatusCode);
        // 只要带了只读头就拒绝，不看状态与成员关系。
        var stateless = WithHeader(WithAdminIdentity(new DefaultHttpContext(), ownsTarget: true));
        Assert.Equal(AdminViewSessionRules.ReadOnlyCode,
            Assert.Throws<CollectorStoreException>(() => TenantWriteAccess.Require(stateless, Target, requireSession: true)).Code);
    }

    [Fact]
    public void ContentBaseReturnsViewerAndRefusesWriters()
    {
        var controller = new ContentProbeController(Resolver(false)) { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        Assert.Equal((Target, Admin, "viewer"), controller.CurrentUser());
        var error = Assert.Throws<CollectorStoreException>(() => controller.Writer());
        Assert.Equal("CONTENT_FORBIDDEN", error.Code);
        Assert.Equal(403, error.StatusCode);
    }

    [Fact]
    public async Task VisibilityRunCreateIsRefusedBeforeAnyStore()
    {
        var proxies = new List<McpStoreProxy>();
        T Stub<T>() where T : class
        {
            var (store, proxy) = McpStoreProxy.Create<T>();
            proxies.Add(proxy);
            return store;
        }
        var controller = new VisibilityRunsController(Stub<IVisibilityCollectorStore>(), Stub<ICloroVisibilityStore>(),
            Stub<ICloroSettingsStore>(), Stub<ICloroKeyPool>(), Stub<IAnswerProviderSettingsStore>(), Stub<IManagementStore>(),
            Stub<IVisibilityRunQueryStore>(), Resolver(false), Stub<IAppCollectionStore>(), new TestEnvironment(), Stub<IResearchStore>(),
            Stub<IModelVisibilityStore>())
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        var result = await controller.Create(Blank<CreateVisibilityRunRequest>(), CancellationToken.None);

        AssertForbidden(result.Result, "CONTENT_FORBIDDEN");
        Assert.All(proxies, proxy => Assert.Empty(proxy.Calls));
    }

    [Fact]
    public async Task KnowledgeWriteIsRefusedBeforeTheStore()
    {
        var (store, proxy) = McpStoreProxy.Create<IKnowledgeStore>();
        var controller = new KnowledgeController(store, StudioFakes.Unused<IKnowledgeRetrievalService>(), Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        var result = await controller.CreateTenantFolder(new KnowledgeFolderWrite("资料"), CancellationToken.None);

        AssertForbidden(result, "KNOWLEDGE_FORBIDDEN");
        Assert.Empty(proxy.Calls);
    }

    [Fact]
    public async Task CollectionScheduleCreateAndUpdateAreRefusedBeforeTheStore()
    {
        var (store, proxy) = McpStoreProxy.Create<ICollectionScheduleStore>();
        var controller = new CollectionSchedulesController(store, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        AssertForbidden((await controller.Create(Site, Blank<CreateCollectionScheduleRequest>(), CancellationToken.None)).Result, "CONTENT_FORBIDDEN");
        AssertForbidden((await controller.Update(Site, Guid.NewGuid(), new UpdateCollectionScheduleRequest(1, Enabled: true),
            CancellationToken.None)).Result, "CONTENT_FORBIDDEN");
        Assert.Empty(proxy.Calls);
    }

    [Fact]
    public async Task PromptMonitoringEstimateIsRefusedBeforeTheService()
    {
        var (service, proxy) = McpStoreProxy.Create<IPromptMonitoringService>();
        var controller = new PromptMonitoringController(service, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        var result = await controller.Estimate(Site, new PromptMonitoringEstimateRequest(1), CancellationToken.None);

        AssertForbidden(result.Result, "CONTENT_FORBIDDEN");
        Assert.Empty(proxy.Calls);
    }

    [Fact]
    public async Task CollectionCoverageBackfillIsRefusedAndTheReadHidesCredits()
    {
        var (service, proxy) = McpStoreProxy.Create<ICollectionCoverageService>();
        proxy.Handlers[nameof(ICollectionCoverageService.GetAsync)] = _ => Task.FromResult(new CollectionCoverageView(DateTimeOffset.UnixEpoch,
            new CollectionCoverageApiView(CollectionCoverageApiState.Active, new DateOnly(2026, 12, 7), "Asia/Shanghai",
                new(CollectionCoverageSlotStatus.Completed, null), new CollectionCoverageCounts(6, 4, 0, 1, 1, 0), [], 20m),
            new CollectionCoverageAppView([], 30m)));
        var controller = new CollectionCoverageController(service, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        AssertForbidden((await controller.Backfill(Site, "idempotency-key-1", CancellationToken.None)).Result, AdminViewSessionRules.ReadOnlyCode);
        Assert.Empty(proxy.Calls);

        var view = Assert.IsType<CollectionCoverageView>(Assert.IsType<OkObjectResult>((await controller.Get(Site, CancellationToken.None)).Result).Value);
        Assert.Null(view.Api?.EstimatedBackfillCredits);
        Assert.Null(view.App?.EstimatedBackfillCredits);
        var call = Assert.Single(proxy.Calls);
        Assert.Equal(Target, call.Args[0]);
    }

    /// <summary>
    /// 设计第 10 节其余的第二道防线：团队默认配置的保存与预估、卡密兑换按角色 viewer 拒绝（管理员同时是目标租户 owner 也一样），
    /// 在任何 Store / Service 调用之前；文章创作准备把「可写」传为假（不建素材预览）。
    /// </summary>
    [Fact]
    public async Task TeamSubscriptionAndArticleStudioTreatTheAdminViewAsViewer()
    {
        var (management, managementProxy) = McpStoreProxy.Create<IManagementStore>();
        var (monitoring, monitoringProxy) = McpStoreProxy.Create<IPromptMonitoringService>();
        var (summary, summaryProxy) = McpStoreProxy.Create<ITeamSummaryQuery>();
        var team = new TeamController(summary, Resolver(false), management, monitoring)
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        AssertForbidden(await team.PutMonitoringConfig(new TeamMonitoringConfigWrite(1, []), CancellationToken.None), "CONTENT_FORBIDDEN");
        AssertForbidden(await team.EstimateMonitoringConfig(new TeamMonitoringEstimateRequest([]), CancellationToken.None), "CONTENT_FORBIDDEN");
        Assert.Empty(managementProxy.Calls);
        Assert.Empty(monitoringProxy.Calls);
        Assert.Empty(summaryProxy.Calls);

        var (subscriptions, subscriptionProxy) = McpStoreProxy.Create<ISubscriptionStore>();
        var subscription = new SubscriptionController(subscriptions, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };
        AssertForbidden(await subscription.Redeem(new RedeemPlanCodeRequest("CODE"), CancellationToken.None), "CONTENT_FORBIDDEN");
        Assert.Empty(subscriptionProxy.Calls);

        var (studio, studioProxy) = McpStoreProxy.Create<IArticleStudioService>();
        studioProxy.Handlers[nameof(IArticleStudioService.PrepareAsync)] = _ => Task.FromResult(Blank<ArticleStudioPrepareView>());
        var articles = new ArticleStudioController(studio, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };
        Assert.IsType<OkObjectResult>(await articles.Prepare(Site, null, CancellationToken.None));
        var prepare = Assert.Single(studioProxy.Calls);
        Assert.Equal((Target, Site, Admin, false), ((Guid)prepare.Args[0]!, (Guid)prepare.Args[1]!, (Guid)prepare.Args[2]!, (bool)prepare.Args[3]!));
    }

    // ---- 读取层：prompt-monitoring 纯读（波次 4） ----

    [Fact]
    public async Task PromptMonitoringGetAndStartOnlyReadInTheAdminView()
    {
        var (service, proxy) = McpStoreProxy.Create<IPromptMonitoringService>();
        proxy.Handlers[nameof(IPromptMonitoringService.ReadAsync)] = _ => Task.FromResult(MonitoringView());
        var controller = new PromptMonitoringController(service, Resolver(false))
        { ControllerContext = new() { HttpContext = Granted(adminOwnsTheTarget: true) } };

        var get = OkValue(await controller.Get(Site, CancellationToken.None));
        var start = OkValue(await controller.Start(Site, CancellationToken.None));

        Assert.Null(get.Billing);
        Assert.Null(start.Billing);
        Assert.Equal(2, proxy.Calls.Count);
        Assert.All(proxy.Calls, call =>
        {
            Assert.Equal(nameof(IPromptMonitoringService.ReadAsync), call.Method);
            Assert.Equal(Target, call.Args[0]);
            Assert.Equal(Site, call.Args[1]);
        });
    }

    [Theory]
    [InlineData("owner", false)]
    [InlineData("viewer", true)]
    public async Task MemberGetStillUsesTheReconcilingRead(string role, bool billingHidden)
    {
        var (service, proxy) = McpStoreProxy.Create<IPromptMonitoringService>();
        proxy.Handlers[nameof(IPromptMonitoringService.GetAsync)] = _ => Task.FromResult(MonitoringView());
        var context = new DefaultHttpContext();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new AuthUserView(Admin, "member@example.test", null, "active", [new(Target, "目标团队", role, "active")]), Guid.NewGuid(), "member");
        var controller = new PromptMonitoringController(service, Resolver(false)) { ControllerContext = new() { HttpContext = context } };

        var view = OkValue(await controller.Get(Site, CancellationToken.None));

        Assert.Equal(billingHidden, view.Billing is null);
        var call = Assert.Single(proxy.Calls);
        Assert.Equal(nameof(IPromptMonitoringService.GetAsync), call.Method);
        Assert.Equal(Target, call.Args[0]);
    }

    private static PromptMonitoringView OkValue(ActionResult<PromptMonitoringView> result)
        => Assert.IsType<PromptMonitoringView>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static PromptMonitoringView MonitoringView()
        => new([], null, null, new PromptMonitoringBillingView(1, 1, 1, 10m, 10m, 100m, 0m, 0m, 0m, "active"));

    // ---- 工具 ----

    private static void AssertSessionRequired(Action action)
    {
        var error = Assert.Throws<CollectorStoreException>(action);
        Assert.Equal(AdminViewSessionRules.SessionRequiredCode, error.Code);
        Assert.Equal(403, error.StatusCode);
    }

    private static void AssertForbidden(IActionResult? result, string code)
    {
        Assert.NotNull(result);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value);
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>带只读头、有效状态的管理员请求；<paramref name="adminOwnsTheTarget"/> 为真时管理员同时是目标租户的 owner。</summary>
    internal static DefaultHttpContext Granted(bool adminOwnsTheTarget = false, string tenantStatus = TenantStatuses.Active)
    {
        var context = WithHeader(WithAdminIdentity(new DefaultHttpContext(), adminOwnsTheTarget));
        context.Items[AdminViewContext.ItemKey] = new AdminViewState(
            new AdminViewGrant(ViewSession, Target, tenantStatus, Admin, DateTimeOffset.UtcNow.AddMinutes(30)), null);
        return context;
    }

    private static DefaultHttpContext WithHeader(DefaultHttpContext context)
    {
        context.Request.Headers[AdminViewContext.HeaderName] = Target.ToString();
        return context;
    }

    private static DefaultHttpContext WithAdminIdentity(DefaultHttpContext context, bool ownsTarget)
    {
        TenantMembershipView[] memberships = ownsTarget
            ? [new(Own, "自己的团队", "owner", "active"), new(Target, "目标团队", "owner", "active")]
            : [new(Own, "自己的团队", "owner", "active")];
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new AuthUserView(Admin, "admin@example.test", "Admin", "active", memberships, IsSystemAdmin: true), Guid.NewGuid(), "admin-session");
        return context;
    }

    private static TenantContextResolver Resolver(bool development)
        => new(new TestEnvironment { EnvironmentName = development ? Environments.Development : Environments.Production });

    // 请求对象只用于让 action 进入角色判断；角色判断先于读取它的任何字段。
    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    /// <summary>暴露内容基类的两个受保护方法。</summary>
    private sealed class ContentProbeController(TenantContextResolver resolver) : ContentControllerBase(resolver)
    {
        internal (Guid TenantId, Guid UserId, string Role) CurrentUser() => RequireUser();

        internal (Guid TenantId, Guid UserId, string Role) Writer() => RequireWriter();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
