using System.Runtime.CompilerServices;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>
/// F4.1 波次 1：统一入口 <see cref="TenantContextResolver"/> 在不带只读头时与改造前的行为等价。
/// 期望值是改造前 <c>Resolve</c> 的结果（逐项写死，不拿 <c>Resolve</c> 自己对比自己）；另有 viewer 口径、
/// <c>TryResolveAccess</c>、<c>FindMembership</c>、<c>Memberships</c> 的取值，三个此前没有直接用例的调用点
/// （知识库写入角色判断、引导摘要的成员关系、文章创作的冻结判定），以及「只有 SessionAuthenticationMiddleware.cs 读 User.Memberships」的源码扫描。
/// 直接构造，不起宿主、不连数据库。
/// </summary>
public sealed class TenantAccessTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid Stranger = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid User = Guid.Parse("dddddddd-0000-0000-0000-000000000004");

    /// <summary>请求头情形。</summary>
    public enum HeaderCase
    {
        /// <summary>X-Tenant-Id 指向用户所在的 A（有会话时用户在 A、B 两个团队）。</summary>
        Valid,
        /// <summary>不带请求头，用户只有 A 一个团队。</summary>
        MissingSingle,
        /// <summary>不是 GUID。</summary>
        Invalid,
        /// <summary>全零 GUID。</summary>
        AllZero,
        /// <summary>指向用户不在的团队。</summary>
        NotMember,
        /// <summary>不带请求头，用户在 A、B 两个团队。</summary>
        MissingMultiple,
    }

    /// <summary>矩阵：{有会话 / 无会话} × {Development / Production} × 6 种请求头。</summary>
    public static TheoryData<bool, bool, HeaderCase> Matrix()
    {
        var data = new TheoryData<bool, bool, HeaderCase>();
        foreach (var session in new[] { true, false })
            foreach (var development in new[] { true, false })
                foreach (var header in Enum.GetValues<HeaderCase>())
                    data.Add(session, development, header);
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void RequireAccessMatchesThePreviousResolveOutcome(bool session, bool development, HeaderCase header)
    {
        var context = Context(session, header);
        var resolver = Resolver(development);
        var (expectedTenant, expectedKind, expectedStatus, expectedCode) = Expected(session, development, header);

        if (expectedCode is null)
        {
            var access = resolver.RequireAccess(context);
            Assert.Equal(expectedTenant, access.TenantId);
            Assert.Equal(expectedKind, access.Kind);
            Assert.Equal(expectedTenant, resolver.Resolve(context));
            if (access.Kind == TenantAccessKind.Member)
            {
                Assert.Equal(User, access.UserId);
                Assert.Equal("member", access.Role);
                Assert.Equal("active", access.MemberStatus);
                Assert.Equal(TenantStatuses.Active, access.TenantStatus);
            }
            else
            {
                Assert.Null(access.UserId);
                Assert.Null(access.Role);
                Assert.Null(access.MemberStatus);
                Assert.Null(access.TenantStatus);
            }
        }
        else
        {
            var error = Assert.Throws<CollectorStoreException>(() => resolver.RequireAccess(context));
            Assert.Equal(expectedCode, error.Code);
            Assert.Equal(expectedStatus, error.StatusCode);
            var resolveError = Assert.Throws<CollectorStoreException>(() => resolver.Resolve(context));
            Assert.Equal(expectedCode, resolveError.Code);
            Assert.Equal(expectedStatus, resolveError.StatusCode);
        }
    }

    [Theory]
    [InlineData(true, HeaderCase.Valid)]
    [InlineData(true, HeaderCase.MissingSingle)]
    [InlineData(true, HeaderCase.Invalid)]
    [InlineData(false, HeaderCase.Valid)]
    [InlineData(false, HeaderCase.Invalid)]
    public void RequireSessionRejectsMissingSessionBeforeAnyHeaderCheck(bool development, HeaderCase header)
    {
        var error = Assert.Throws<CollectorStoreException>(
            () => Resolver(development).RequireAccess(Context(false, header), requireSession: true));
        Assert.Equal("AUTHENTICATION_REQUIRED", error.Code);
        Assert.Equal(401, error.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequireSessionKeepsTheMemberResultWhenASessionExists(bool development)
    {
        var access = Resolver(development).RequireAccess(Context(true, HeaderCase.Valid), requireSession: true);
        Assert.Equal(TenantAccessKind.Member, access.Kind);
        Assert.Equal(TenantA, access.TenantId);
    }

    [Theory]
    [InlineData("owner", false)]
    [InlineData("admin", false)]
    [InlineData("member", false)]
    [InlineData("viewer", true)]
    [InlineData("Viewer", true)]
    [InlineData("VIEWER", true)]
    public void IsViewerFollowsTheMemberRole(string role, bool expected)
    {
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, role, "active", TenantStatuses.Active));
        Assert.Equal(expected, Resolver(false).RequireAccess(context).IsViewer);
    }

    [Fact]
    public void DevelopmentBridgeIsNeverViewer()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Tenant-Id"] = TenantA.ToString();
        var access = Resolver(true).RequireAccess(context);
        Assert.Equal(TenantAccessKind.DevelopmentBridge, access.Kind);
        Assert.False(access.IsViewer);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void TryResolveAccessPicksTheSameTenantAsRequireAccessOrNothing(bool session, bool development, HeaderCase header)
    {
        var context = Context(session, header);
        var (expectedTenant, expectedKind, _, expectedCode) = Expected(session, development, header);
        var access = TenantContextResolver.TryResolveAccess(context);
        var membership = TenantContextResolver.TryResolveMembership(context);
        if (expectedCode is null && expectedKind == TenantAccessKind.Member)
        {
            Assert.NotNull(access);
            Assert.Equal(TenantAccessKind.Member, access.Kind);
            Assert.Equal(expectedTenant, access.TenantId);
            Assert.Equal(Resolver(development).RequireAccess(context), access);
            Assert.NotNull(membership);
            Assert.Equal(expectedTenant, membership.TenantId);
        }
        else
        {
            // 解析不出成员关系（含 Development 兼容桥）时都为空，不依赖宿主环境。
            Assert.Null(access);
            Assert.Null(membership);
        }
    }

    [Fact]
    public void TryResolveAccessCarriesTheFrozenTenantStatus()
    {
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, "owner", "active", TenantStatuses.Frozen));
        var access = TenantContextResolver.TryResolveAccess(context);
        Assert.NotNull(access);
        Assert.Equal(TenantStatuses.Frozen, access.TenantStatus);
    }

    [Fact]
    public void FindMembershipReturnsOnlyTheCurrentUsersMembershipInThatTenant()
    {
        var context = Context(true, HeaderCase.MissingMultiple);
        Assert.Equal(TenantA, TenantContextResolver.FindMembership(context, TenantA)?.TenantId);
        Assert.Equal(TenantB, TenantContextResolver.FindMembership(context, TenantB)?.TenantId);
        Assert.Equal("viewer", TenantContextResolver.FindMembership(context, TenantB)?.Role);
        Assert.Null(TenantContextResolver.FindMembership(context, Stranger));
        Assert.Null(TenantContextResolver.FindMembership(new DefaultHttpContext(), TenantA));
    }

    [Fact]
    public void MembershipsListsTheSessionMembershipsOrNothing()
    {
        Assert.Equal(new[] { TenantA, TenantB }, TenantContextResolver.Memberships(Context(true, HeaderCase.MissingMultiple)).Select(m => m.TenantId));
        Assert.Empty(TenantContextResolver.Memberships(new DefaultHttpContext()));
    }

    [Fact]
    public void FreezeGateStillBlocksAWriteToTheFrozenMemberTenant()
    {
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, "owner", "active", TenantStatuses.Frozen));
        context.Request.Method = HttpMethods.Post;
        Assert.True(TenantFreezeHandler.IsBlocked(context));
        context.Request.Method = HttpMethods.Get;
        Assert.False(TenantFreezeHandler.IsBlocked(context));
        var bridge = new DefaultHttpContext();
        bridge.Request.Method = HttpMethods.Post;
        bridge.Request.Headers["X-Tenant-Id"] = TenantA.ToString();
        Assert.False(TenantFreezeHandler.IsBlocked(bridge));
    }

    [Theory]
    [InlineData("owner", null)]
    [InlineData("member", null)]
    [InlineData("viewer", "CONTENT_FORBIDDEN")]
    public void TenantWriteAccessKeepsTheWriterWhitelist(string role, string? expectedCode)
    {
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, role, "active", TenantStatuses.Active));
        if (expectedCode is null)
        {
            TenantWriteAccess.Require(context, TenantA);
            return;
        }
        Assert.Equal(expectedCode, Assert.Throws<CollectorStoreException>(() => TenantWriteAccess.Require(context, TenantA)).Code);
    }

    [Fact]
    public void TenantWriteAccessRejectsATenantTheUserIsNotIn()
    {
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, "owner", "active", TenantStatuses.Active));
        Assert.Equal("CONTENT_FORBIDDEN", Assert.Throws<CollectorStoreException>(() => TenantWriteAccess.Require(context, Stranger)).Code);
    }

    [Theory]
    [InlineData("viewer", 403)]
    [InlineData("Viewer", 403)]
    [InlineData("member", 201)]
    [InlineData("owner", 201)]
    public async Task KnowledgeWriterRoleCheckRefusesViewersBeforeTheStore(string role, int expectedStatus)
    {
        var (store, proxy) = McpStoreProxy.Create<IKnowledgeStore>();
        proxy.Handlers[nameof(IKnowledgeStore.CreateFolderAsync)] = _ => Task.FromResult(Blank<KnowledgeFolderView>());
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, role, "active", TenantStatuses.Active));
        var controller = new KnowledgeController(store, StudioFakes.Unused<IKnowledgeRetrievalService>(), Resolver(false))
        { ControllerContext = new() { HttpContext = context } };

        var result = await controller.CreateTenantFolder(new KnowledgeFolderWrite("资料"), CancellationToken.None);

        Assert.Equal(expectedStatus, Status(result));
        if (expectedStatus == 403)
        {
            AssertCode(result, "KNOWLEDGE_FORBIDDEN");
            Assert.Empty(proxy.Calls);
        }
        else
        {
            var call = Assert.Single(proxy.Calls);
            Assert.Equal(TenantA, call.Args[0]);
        }
    }

    [Fact]
    public async Task KnowledgeWriterInDevelopmentBridgeStaysWritable()
    {
        var (store, proxy) = McpStoreProxy.Create<IKnowledgeStore>();
        proxy.Handlers[nameof(IKnowledgeStore.CreateFolderAsync)] = _ => Task.FromResult(Blank<KnowledgeFolderView>());
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Tenant-Id"] = TenantA.ToString();
        var controller = new KnowledgeController(store, StudioFakes.Unused<IKnowledgeRetrievalService>(), Resolver(true))
        { ControllerContext = new() { HttpContext = context } };

        Assert.Equal(201, Status(await controller.CreateTenantFolder(new KnowledgeFolderWrite("资料"), CancellationToken.None)));
        Assert.Equal(TenantA, Assert.Single(proxy.Calls).Args[0]);
    }

    [Fact]
    public async Task OnboardingSummaryReturnsTheMembershipOfTheResolvedTenant()
    {
        var (management, _) = McpStoreProxy.Create<IManagementStore>();
        var (progress, progressProxy) = McpStoreProxy.Create<IOnboardingProgressStore>();
        progressProxy.Handlers[nameof(IOnboardingProgressStore.GetWorkspaceAsync)] =
            _ => Task.FromResult(new OnboardingWorkspaceState(true, true, null));
        var context = Context(true, HeaderCase.MissingMultiple);
        context.Request.Headers["X-Tenant-Id"] = TenantB.ToString();
        var controller = new OnboardingController(management, progress, Resolver(false)) { ControllerContext = new() { HttpContext = context } };

        var result = await controller.Get(CancellationToken.None);

        var summary = Assert.IsType<OnboardingSummaryView>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(TenantB, summary.TenantId);
        Assert.Equal(TenantB, summary.Tenant?.TenantId);
        Assert.Equal("viewer", summary.Tenant?.Role);
    }

    [Theory]
    [InlineData("owner", "active", true)]
    [InlineData("member", "active", true)]
    [InlineData("owner", "frozen", false)]
    [InlineData("viewer", "active", false)]
    public async Task ArticleStudioPrepareWritesOnlyForAWriterInAnActiveTenant(string role, string tenantStatus, bool expectedCanWrite)
    {
        var (studio, proxy) = McpStoreProxy.Create<IArticleStudioService>();
        proxy.Handlers[nameof(IArticleStudioService.PrepareAsync)] = _ => Task.FromResult(Blank<ArticleStudioPrepareView>());
        var context = WithIdentity(new DefaultHttpContext(), (TenantA, role, "active", tenantStatus));
        var controller = new ArticleStudioController(studio, Resolver(false)) { ControllerContext = new() { HttpContext = context } };

        Assert.Equal(200, Status(await controller.Prepare(Guid.NewGuid(), null, CancellationToken.None)));

        var call = Assert.Single(proxy.Calls);
        Assert.Equal(TenantA, call.Args[0]);
        Assert.Equal(User, call.Args[2]);
        Assert.Equal(expectedCanWrite, call.Args[3]);
    }

    [Fact]
    public void OnlyTheSessionMiddlewareFileReadsUserMemberships()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var root = Path.Combine(directory.FullName, "src", "Jogeoai.Api");
        var separator = Path.DirectorySeparatorChar;
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file).Contains("User.Memberships", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file))
            .ToArray();
        Assert.Equal(new[] { "SessionAuthenticationMiddleware.cs" }, offenders);
    }

    // 改造前 Resolve 的结果：(租户, 来源, 状态码, 错误码)。错误码为空表示成功。
    private static (Guid Tenant, TenantAccessKind Kind, int Status, string? Code) Expected(bool session, bool development, HeaderCase header)
    {
        if (!session && !development) return (Guid.Empty, default, 401, "AUTHENTICATION_REQUIRED");
        if (session)
            return header switch
            {
                HeaderCase.Valid or HeaderCase.MissingSingle => (TenantA, TenantAccessKind.Member, 0, null),
                HeaderCase.Invalid or HeaderCase.AllZero => (Guid.Empty, default, 400, "TENANT_REQUIRED"),
                HeaderCase.NotMember => (Guid.Empty, default, 403, "TENANT_FORBIDDEN"),
                _ => (Guid.Empty, default, 400, "TENANT_REQUIRED"),
            };
        // Development 兼容桥：只看请求头是不是有效的非零 GUID，不校验成员关系。
        return header switch
        {
            HeaderCase.Valid => (TenantA, TenantAccessKind.DevelopmentBridge, 0, null),
            HeaderCase.NotMember => (Stranger, TenantAccessKind.DevelopmentBridge, 0, null),
            _ => (Guid.Empty, default, 400, "TENANT_REQUIRED"),
        };
    }

    private static DefaultHttpContext Context(bool session, HeaderCase header)
    {
        var context = new DefaultHttpContext();
        switch (header)
        {
            case HeaderCase.Valid: context.Request.Headers["X-Tenant-Id"] = TenantA.ToString(); break;
            case HeaderCase.Invalid: context.Request.Headers["X-Tenant-Id"] = "not-a-guid"; break;
            case HeaderCase.AllZero: context.Request.Headers["X-Tenant-Id"] = Guid.Empty.ToString(); break;
            case HeaderCase.NotMember: context.Request.Headers["X-Tenant-Id"] = Stranger.ToString(); break;
        }
        if (!session) return context;
        return header == HeaderCase.MissingSingle
            ? WithIdentity(context, (TenantA, "member", "active", TenantStatuses.Active))
            : WithIdentity(context, (TenantA, "member", "active", TenantStatuses.Active), (TenantB, "viewer", "active", TenantStatuses.Active));
    }

    private static DefaultHttpContext WithIdentity(DefaultHttpContext context,
        params (Guid Tenant, string Role, string Status, string TenantStatus)[] memberships)
    {
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new AuthUserView(User, "access@example.test", "Access", "active",
                memberships.Select(item => new TenantMembershipView(item.Tenant, "Team", item.Role, item.Status, item.TenantStatus)).ToArray()),
            Guid.NewGuid(), "access-session");
        return context;
    }

    private static TenantContextResolver Resolver(bool development)
        => new(new TestEnvironment { EnvironmentName = development ? Environments.Development : Environments.Production });

    private static int Status(IActionResult result) => result switch
    {
        IStatusCodeActionResult { StatusCode: { } code } => code,
        _ => throw new InvalidOperationException($"无法读取状态码：{result.GetType().Name}"),
    };

    private static void AssertCode(IActionResult result, string code)
    {
        var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value);
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
    }

    // 结果对象只用于构造 ActionResult，不会被序列化。
    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
