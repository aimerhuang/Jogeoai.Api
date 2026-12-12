using System.Security.Claims;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 默认会话策略的单元测试：{会话有/无} × {Development/Production} × {X-Tenant-Id 有效/缺失/非法/空 GUID} 组合矩阵；
/// MCP 等非会话 principal 不算会话；结果处理器输出统一 401/403 JSON；扩展方法注册了策略与处理器。
/// 策略的第二个要求是租户冻结拦截（<see cref="TenantFreezeHandler"/>）：{方法} × {租户状态} × {X-Tenant-Id} × {豁免标注}，
/// 以及它与 <see cref="TenantContextResolver.Resolve"/> 选中同一个租户。不连数据库、不发请求。
/// </summary>
public sealed class SessionAuthorizationRequirementTests
{
    /// <summary>X-Tenant-Id 取值：有效 GUID / 缺失 / 非 GUID / 空 GUID。</summary>
    public enum Header { Valid, Missing, Malformed, EmptyGuid }

    /// <summary>完整组合矩阵与期望结果。</summary>
    public static TheoryData<bool, string, Header, bool> Matrix()
    {
        var data = new TheoryData<bool, string, Header, bool>();
        foreach (var session in new[] { true, false })
        foreach (var environment in new[] { Environments.Development, Environments.Production })
        foreach (var header in Enum.GetValues<Header>())
        {
            // 有会话一律通过；无会话只有 Development + 有效非空 GUID 头才通过（兼容桥）。
            var expected = session || (environment == Environments.Development && header == Header.Valid);
            data.Add(session, environment, header, expected);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task RequirementMatrix(bool session, string environment, Header header, bool expected)
    {
        var context = new DefaultHttpContext();
        if (session) context.Items[SessionAuthenticationMiddleware.ContextItemKey] = Identity();
        switch (header)
        {
            case Header.Valid: context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString(); break;
            case Header.Malformed: context.Request.Headers["X-Tenant-Id"] = "not-a-guid"; break;
            case Header.EmptyGuid: context.Request.Headers["X-Tenant-Id"] = Guid.Empty.ToString(); break;
        }

        Assert.Equal(expected, await EvaluateAsync(context, environment));
        Assert.Equal(expected, SessionAuthorization.IsSatisfied(context, new TestEnvironment(environment)));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task AuthenticatedNonSessionPrincipalIsNotASession(string environment)
    {
        // 例如 MCP 令牌 principal：User 已认证，但 HttpContext.Items 中没有会话身份。
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", Guid.NewGuid().ToString())], "Jogeoai.McpToken"))
        };
        Assert.False(await EvaluateAsync(context, environment));
    }

    [Fact]
    public async Task NonHttpContextResourceNeverSucceeds()
    {
        var requirement = new SessionOrDevelopmentBridgeRequirement();
        var handlerContext = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), resource: null);
        await new SessionOrDevelopmentBridgeHandler(new TestEnvironment(Environments.Development)).HandleAsync(handlerContext);
        Assert.False(handlerContext.HasSucceeded);
    }

    [Fact]
    public void ExtensionRegistersPolicyAndHandlers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(Environments.Production));
        services.AddJogeoaiSessionAuthorization();
        using var provider = services.BuildServiceProvider();

        var policy = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value.GetPolicy(SessionAuthorization.Policy);
        Assert.NotNull(policy);
        // 三个要求：会话或兼容桥，租户未冻结（或请求不是租户侧写入），以及只读视角的放行判断。
        Assert.Collection(policy.Requirements,
            requirement => Assert.IsType<SessionOrDevelopmentBridgeRequirement>(requirement),
            requirement => Assert.IsType<TenantWritableRequirement>(requirement),
            requirement => Assert.IsType<AdminViewRequirement>(requirement));
        Assert.Contains(provider.GetServices<IAuthorizationHandler>(), handler => handler is SessionOrDevelopmentBridgeHandler);
        Assert.Contains(provider.GetServices<IAuthorizationHandler>(), handler => handler is TenantFreezeHandler);
        Assert.Contains(provider.GetServices<IAuthorizationHandler>(), handler => handler is AdminViewHandler);
        Assert.IsType<SessionAuthorizationResultHandler>(provider.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
        Assert.Equal("JogeoaiSession", SessionAuthorization.Policy);
    }

    [Fact]
    public async Task ChallengeWrites401AuthenticationRequired()
    {
        var (status, code, nextCalled) = await RunResultHandlerAsync(PolicyAuthorizationResult.Challenge());
        Assert.Equal(401, status);
        Assert.Equal("AUTHENTICATION_REQUIRED", code);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task ForbidWrites403ContentForbidden()
    {
        var (status, code, nextCalled) = await RunResultHandlerAsync(PolicyAuthorizationResult.Forbid());
        Assert.Equal(403, status);
        Assert.Equal("CONTENT_FORBIDDEN", code);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task SuccessCallsNext()
    {
        var (status, code, nextCalled) = await RunResultHandlerAsync(PolicyAuthorizationResult.Success());
        Assert.True(nextCalled);
        Assert.Equal(200, status);
        Assert.Null(code);
    }

    // ---- 租户冻结拦截（TenantFreezeHandler） ----

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("post")]
    public async Task FrozenTenantWriteFailsWithTheFreezeReason(string method)
    {
        var handlerContext = await EvaluateFreezeAsync(FreezeContext(method, FrozenOnly()));

        Assert.True(handlerContext.HasFailed);
        Assert.False(handlerContext.HasSucceeded);
        var reason = Assert.Single(handlerContext.FailureReasons);
        Assert.IsType<TenantFreezeHandler>(reason.Handler);
        Assert.Equal("TENANT_FROZEN", reason.Message);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("get")]
    public async Task FrozenTenantSafeMethodsSucceed(string method)
        => AssertFreezePassed(await EvaluateFreezeAsync(FreezeContext(method, FrozenOnly())));

    [Fact]
    public async Task ActiveTenantWriteSucceeds()
        => AssertFreezePassed(await EvaluateFreezeAsync(FreezeContext("POST", [Membership(Guid.NewGuid(), TenantStatuses.Active)])));

    /// <summary>
    /// 拦截不看调用者是不是系统管理员：管理员以成员身份调用租户侧写接口同样被拒绝（PRD F3.3.1 第 2 条）。
    /// 后台接口靠 endpoint 上的豁免标注放行，而不是靠调用者身份。
    /// </summary>
    [Fact]
    public async Task SystemAdministratorIsBlockedLikeAnyOtherMember()
    {
        var context = FreezeContext("POST", FrozenOnly(), systemAdmin: true);
        Assert.True(SessionAuthenticationMiddleware.GetContext(context)!.User.IsSystemAdmin);

        var handlerContext = await EvaluateFreezeAsync(context);

        Assert.True(handlerContext.HasFailed);
        Assert.Equal(TenantFreeze.Code, Assert.Single(handlerContext.FailureReasons).Message);
    }

    /// <summary>没有会话（含 Development 兼容桥）就没有租户状态，拦截不处理；是否放行由会话要求决定。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteWithoutSessionIsNotTheFreezeHandlersConcern(bool header)
    {
        var context = FreezeContext("POST", memberships: null);
        if (header) context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();

        AssertFreezePassed(await EvaluateFreezeAsync(context));
    }

    [Theory]
    [InlineData(TenantFreezeExemption.SystemAdministrator)]
    [InlineData(TenantFreezeExemption.UserScoped)]
    [InlineData(TenantFreezeExemption.ReadOnly)]
    public async Task ExemptEndpointSucceedsForFrozenTenant(TenantFreezeExemption reason)
    {
        var context = FreezeContext("POST", FrozenOnly());
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new TenantFreezeExemptAttribute(reason)), "exempt"));

        AssertFreezePassed(await EvaluateFreezeAsync(context));
    }

    [Fact]
    public async Task EndpointWithoutExemptionIsBlockedForFrozenTenant()
    {
        var context = FreezeContext("POST", FrozenOnly());
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new object()), "plain"));

        Assert.True((await EvaluateFreezeAsync(context)).HasFailed);
    }

    [Fact]
    public async Task FreezeHandlerIgnoresNonHttpContextResource()
    {
        var handlerContext = new AuthorizationHandlerContext([new TenantWritableRequirement()], new ClaimsPrincipal(), resource: null);
        await new TenantFreezeHandler().HandleAsync(handlerContext);

        AssertFreezePassed(handlerContext);
    }

    /// <summary>X-Tenant-Id 取值：指向冻结租户 / 指向正常租户 / 缺失 / 全空白 / 不是成员的租户 / 非 GUID / 空 GUID。</summary>
    public enum FreezeHeader { Frozen, Active, Missing, Blank, NotMember, Malformed, EmptyGuid }

    /// <summary>
    /// {只属于冻结租户 / 同时属于冻结与正常租户} × {X-Tenant-Id}：是否拦截，以及 action 自己的租户解析（Production）报什么错误码
    /// （空表示解析成功）。拦截只在解析成功且选中的租户已冻结时发生。
    /// </summary>
    public static TheoryData<bool, FreezeHeader, bool, string?> FreezeMatrix() => new()
    {
        { false, FreezeHeader.Missing, true, null },
        { false, FreezeHeader.Blank, true, null },
        { false, FreezeHeader.Frozen, true, null },
        { false, FreezeHeader.NotMember, false, "TENANT_FORBIDDEN" },
        { false, FreezeHeader.Malformed, false, "TENANT_REQUIRED" },
        { false, FreezeHeader.EmptyGuid, false, "TENANT_REQUIRED" },
        { true, FreezeHeader.Frozen, true, null },
        { true, FreezeHeader.Active, false, null },
        { true, FreezeHeader.Missing, false, "TENANT_REQUIRED" },
        { true, FreezeHeader.Blank, false, "TENANT_REQUIRED" },
        { true, FreezeHeader.NotMember, false, "TENANT_FORBIDDEN" },
        { true, FreezeHeader.Malformed, false, "TENANT_REQUIRED" },
        { true, FreezeHeader.EmptyGuid, false, "TENANT_REQUIRED" },
    };

    [Theory]
    [MemberData(nameof(FreezeMatrix))]
    public async Task FreezeFollowsTheSameTenantSelectionAsResolve(bool multiTenant, FreezeHeader header, bool blocked, string? resolveError)
    {
        var (frozen, active) = (Guid.NewGuid(), Guid.NewGuid());
        IReadOnlyList<TenantMembershipView> memberships = multiTenant
            ? [Membership(frozen, TenantStatuses.Frozen), Membership(active, TenantStatuses.Active)]
            : [Membership(frozen, TenantStatuses.Frozen)];
        var context = FreezeContext("POST", memberships);
        var value = header switch
        {
            FreezeHeader.Frozen => frozen.ToString(),
            FreezeHeader.Active => active.ToString(),
            FreezeHeader.Blank => "   ",
            FreezeHeader.NotMember => Guid.NewGuid().ToString(),
            FreezeHeader.Malformed => "not-a-guid",
            FreezeHeader.EmptyGuid => Guid.Empty.ToString(),
            _ => null,
        };
        if (value is not null) context.Request.Headers["X-Tenant-Id"] = value;

        Assert.Equal(blocked, TenantFreezeHandler.IsBlocked(context));
        Assert.Equal(blocked, (await EvaluateFreezeAsync(context)).HasFailed);

        // 拦截看到的租户就是 action 将要写入的租户：两者同时解析成功且租户一致，或同时解析不出。
        var resolver = new TenantContextResolver(new TestEnvironment(Environments.Production));
        var membership = TenantContextResolver.TryResolveMembership(context);
        if (resolveError is null)
        {
            Assert.NotNull(membership);
            Assert.Equal(membership.TenantId, resolver.Resolve(context));
            Assert.Equal(blocked, membership.TenantStatus == TenantStatuses.Frozen);
        }
        else
        {
            Assert.Null(membership);
            Assert.Equal(resolveError, Assert.Throws<CollectorStoreException>(() => resolver.Resolve(context)).Code);
        }
    }

    /// <summary>完整策略（两个处理器）经 <see cref="IAuthorizationService"/> 评估：冻结租户的写入失败并带出冻结原因，结果处理器据此输出 403 TENANT_FROZEN。</summary>
    [Theory]
    [InlineData("POST", false)]
    [InlineData("GET", true)]
    public async Task PolicyEvaluationCarriesTheFreezeReasonToTheResultHandler(string method, bool expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(Environments.Production));
        services.AddJogeoaiSessionAuthorization();
        using var provider = services.BuildServiceProvider();
        var context = FreezeContext(method, FrozenOnly());

        var result = await provider.GetRequiredService<IAuthorizationService>().AuthorizeAsync(context.User, context, SessionAuthorization.Policy);

        Assert.Equal(expected, result.Succeeded);
        if (expected) return;
        var (status, code, message, nextCalled) = await RunResultHandlerBodyAsync(PolicyAuthorizationResult.Forbid(result.Failure));
        Assert.Equal((403, "TENANT_FROZEN", "团队已被冻结，暂时无法进行修改，请联系客服", false), (status, code, message, nextCalled));
    }

    [Fact]
    public async Task FreezeForbidWrites403TenantFrozen()
    {
        var failure = AuthorizationFailure.Failed([new AuthorizationFailureReason(new TenantFreezeHandler(), TenantFreezeHandler.FailureMessage)]);

        var (status, code, message, nextCalled) = await RunResultHandlerBodyAsync(PolicyAuthorizationResult.Forbid(failure));

        Assert.Equal((403, TenantFreeze.Code, TenantFreeze.Message, false), (status, code, message, nextCalled));
    }

    [Fact]
    public async Task ForbidFromAnotherHandlerStaysContentForbidden()
    {
        // 同样的文案，但不是冻结处理器写入的失败原因：不算冻结。
        var other = new SessionOrDevelopmentBridgeHandler(new TestEnvironment(Environments.Production));
        var failure = AuthorizationFailure.Failed([new AuthorizationFailureReason(other, TenantFreezeHandler.FailureMessage)]);

        var (status, code, nextCalled) = await RunResultHandlerAsync(PolicyAuthorizationResult.Forbid(failure));

        Assert.Equal((403, "CONTENT_FORBIDDEN", false), (status, code, nextCalled));
    }

    private static DefaultHttpContext FreezeContext(string method, IReadOnlyList<TenantMembershipView>? memberships, bool systemAdmin = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        if (memberships is not null)
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(Guid.NewGuid(), "session@example.test", null, "active", memberships, systemAdmin), Guid.NewGuid(), "session-token");
        return context;
    }

    private static TenantMembershipView Membership(Guid tenant, string tenantStatus) => new(tenant, "Team", "owner", "active", tenantStatus);

    private static IReadOnlyList<TenantMembershipView> FrozenOnly() => [Membership(Guid.NewGuid(), TenantStatuses.Frozen)];

    private static async Task<AuthorizationHandlerContext> EvaluateFreezeAsync(HttpContext context)
    {
        var handlerContext = new AuthorizationHandlerContext([new TenantWritableRequirement()], context.User, context);
        await new TenantFreezeHandler().HandleAsync(handlerContext);
        return handlerContext;
    }

    private static void AssertFreezePassed(AuthorizationHandlerContext handlerContext)
    {
        Assert.False(handlerContext.HasFailed);
        Assert.True(handlerContext.HasSucceeded);
        Assert.Empty(handlerContext.FailureReasons);
    }

    private static async Task<bool> EvaluateAsync(HttpContext context, string environment)
    {
        var requirement = new SessionOrDevelopmentBridgeRequirement();
        var handlerContext = new AuthorizationHandlerContext([requirement], context.User, context);
        await new SessionOrDevelopmentBridgeHandler(new TestEnvironment(environment)).HandleAsync(handlerContext);
        return handlerContext.HasSucceeded;
    }

    private static async Task<(int Status, string? Code, bool NextCalled)> RunResultHandlerAsync(PolicyAuthorizationResult result)
    {
        var (status, code, _, nextCalled) = await RunResultHandlerBodyAsync(result);
        return (status, code, nextCalled);
    }

    private static async Task<(int Status, string? Code, string? Message, bool NextCalled)> RunResultHandlerBodyAsync(PolicyAuthorizationResult result)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var nextCalled = false;
        var policy = new AuthorizationPolicyBuilder().AddRequirements(new SessionOrDevelopmentBridgeRequirement()).Build();
        await new SessionAuthorizationResultHandler().HandleAsync(_ => { nextCalled = true; return Task.CompletedTask; },
            context, policy, result);
        string? code = null;
        string? message = null;
        if (context.Response.Body.Length > 0)
        {
            context.Response.Body.Position = 0;
            using var body = await JsonDocument.ParseAsync(context.Response.Body);
            code = body.RootElement.GetProperty("error").GetProperty("code").GetString();
            message = body.RootElement.GetProperty("error").GetProperty("message").GetString();
            Assert.False(string.IsNullOrWhiteSpace(message));
        }
        return (context.Response.StatusCode, code, message, nextCalled);
    }

    private static AuthenticatedRequestContext Identity() => new(
        new(Guid.NewGuid(), "session@example.test", null, "active", [new(Guid.NewGuid(), "Team", "viewer", "active")]),
        Guid.NewGuid(), "session-token");

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
