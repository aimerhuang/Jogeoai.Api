namespace Jogeoai.Api.Authorization;

/// <summary>只读视角放行接口所属的分组，与放行清单的四组一致。</summary>
public enum AdminViewArea
{
    /// <summary>品牌与配置：品牌、提问、标签、竞品、监控目标、采集计划、监控进度、团队与订阅。</summary>
    Configuration,

    /// <summary>监控：任务状态、回答记录、可见性轮次与检测、采集覆盖、App 采集状态。</summary>
    Monitoring,

    /// <summary>分析：品牌看板、可见性、声量、口碑、查询扇出、引用来源等分析接口。</summary>
    Analytics,

    /// <summary>账号：当前登录用户自己的资料（不含目标租户的数据）。</summary>
    Account,
}

/// <summary>
/// 登记一个 GET 接口可以在系统管理员的只读视角下读取。只能标在 action 上，给已登记的 Controller 新增 GET 默认不放行。
/// 新增放行要同时改 action 上的特性、<c>AdminViewEndpointTests</c> 里的清单与 <c>authorization.md</c> 的表；
/// 会写库的 GET 加进清单之前，必须先写明它写什么、只读视角下怎么处理。标在非 GET 的 action 上不起作用（写请求先被拒绝）。
/// </summary>
/// <param name="area">所属分组。</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class AdminViewReadableAttribute(AdminViewArea area) : Attribute
{
    /// <summary>所属分组。</summary>
    public AdminViewArea Area { get; } = area;
}

/// <summary>标注视图会话自己的接口（创建、结束）：带只读头调用时请求头被忽略，会话到期后才能带着只读头续期。</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AdminViewSessionEndpointAttribute : Attribute;

/// <summary>默认会话策略的第三个授权要求：不带只读头，或只读视角下的请求是放行清单内的读取。</summary>
public sealed class AdminViewRequirement : IAuthorizationRequirement;

/// <summary>
/// 判定 <see cref="AdminViewRequirement"/>，命中即停：不带只读头 → 通过；endpoint 带 <see cref="AdminViewSessionEndpointAttribute"/> → 通过
/// （请求头被忽略）；<see cref="AdminViewContextMiddleware"/> 没有算出状态 → 拒绝 ADMIN_VIEW_SESSION_REQUIRED（漏挂中间件时只读视角完全不可用，
/// 而不是放行）；状态是拒绝 → 以该错误码拒绝；方法不是 GET / HEAD / OPTIONS → 拒绝 ADMIN_VIEW_READ_ONLY；endpoint 没有
/// <see cref="AdminViewReadableAttribute"/> → 拒绝 ADMIN_VIEW_NOT_AVAILABLE；其余通过。在授权中间件里执行，早于模型绑定和 Controller 激活，不读库。
/// 拒绝写成 <see cref="AuthorizationFailureReason"/>，消息为错误码，由 <see cref="SessionAuthorizationResultHandler"/> 写出统一错误结构。
/// </summary>
public sealed class AdminViewHandler : AuthorizationHandler<AdminViewRequirement>
{
    /// <summary>请求在只读视角下的拒绝错误码；放行时为空。</summary>
    /// <param name="httpContext">当前 HTTP 请求。</param>
    public static string? RejectionCode(HttpContext httpContext)
    {
        if (!AdminViewContext.IsRequested(httpContext)) return null;
        var endpoint = httpContext.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<AdminViewSessionEndpointAttribute>() is not null) return null;
        var state = AdminViewContext.Get(httpContext);
        if (state is null) return AdminViewSessionRules.SessionRequiredCode;
        if (state.Rejection is { } rejection) return rejection.Code;
        var method = httpContext.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
            return AdminViewSessionRules.ReadOnlyCode;
        if (endpoint?.Metadata.GetMetadata<AdminViewReadableAttribute>() is null) return AdminViewSessionRules.NotAvailableCode;
        return null;
    }

    /// <summary>放行时标记本要求成功；拒绝时以错误码为原因标记失败。资源不是 <see cref="HttpContext"/> 时标记成功。</summary>
    /// <param name="context">授权上下文。</param>
    /// <param name="requirement">只读视角要求。</param>
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminViewRequirement requirement)
    {
        if (context.Resource is HttpContext httpContext && RejectionCode(httpContext) is { } code)
            context.Fail(new AuthorizationFailureReason(this, code));
        else
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
