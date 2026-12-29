namespace Jogeoai.Api.Authorization;

/// <summary>写接口不受租户冻结拦截的理由。新增豁免必须同步 <c>TenantFreezeEndpointTests</c> 里的清单并说明理由。</summary>
public enum TenantFreezeExemption
{
    /// <summary>仅系统管理员可用的后台接口：操作对象不是调用者自己的租户，管理员自己的租户被冻结时后台仍要可用。</summary>
    SystemAdministrator,

    /// <summary>不涉及租户数据的用户级操作（认领免费体检结果）。</summary>
    UserScoped,

    /// <summary>
    /// 用 POST 传参的只读查询：不写库、不扣积分，只读页面会用到（3 个监控预估接口、引导的首轮采集预估、知识库检索）。
    /// 预估接口不调用外部模型；知识库检索在配置了真实向量模型时，每次检索调用一次向量模型把问题转成向量，属于读取本身的开销。
    /// </summary>
    ReadOnly,
}

/// <summary>
/// 标注一个写接口（POST / PUT / PATCH / DELETE）不受租户冻结拦截。可以标在 Controller 类或 action 上；
/// 两处都标时以 action 上的为准。没有这个标注的写接口在调用者所指向的租户被冻结时一律返回 403 TENANT_FROZEN。
/// </summary>
/// <param name="reason">豁免理由。</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class TenantFreezeExemptAttribute(TenantFreezeExemption reason) : Attribute
{
    /// <summary>豁免理由。</summary>
    public TenantFreezeExemption Reason { get; } = reason;
}

/// <summary>默认会话策略的第二个授权要求：本次请求所指向的租户没有被冻结，或者请求不是租户侧写入。</summary>
public sealed class TenantWritableRequirement : IAuthorizationRequirement;

/// <summary>
/// 判定 <see cref="TenantWritableRequirement"/>。以下条件全部成立才拒绝（403 TENANT_FROZEN），否则通过：
/// 请求方法不是 GET / HEAD / OPTIONS；endpoint 没有 <see cref="TenantFreezeExemptAttribute"/>；
/// <see cref="TenantContextResolver.TryResolveAccess"/> 解析出了成员关系（<see cref="TenantAccessKind.Member"/>）；该成员关系的租户状态是 frozen。
/// 在授权中间件里执行，早于模型绑定和 Controller 激活；不读库（租户状态随会话每次请求读出），不依赖任何业务服务。
/// 解析不出成员关系的请求（没有会话、请求头无效、多团队用户未带请求头）在这里放行，由 action 自己的租户解析按原有错误码响应。
/// 只拦 <see cref="TenantAccessKind.Member"/>：系统管理员的只读视角（<see cref="TenantAccessKind.AdminView"/>）不在这里拦，
/// 它的写请求一律由 <see cref="AdminViewHandler"/> 以 ADMIN_VIEW_READ_ONLY 拒绝，不会出现两个拒绝原因。
/// </summary>
public sealed class TenantFreezeHandler : AuthorizationHandler<TenantWritableRequirement>
{
    /// <summary>判定失败时写入 <see cref="AuthorizationFailureReason"/> 的消息，值为 <see cref="TenantFreeze.Code"/>；结果处理器据此识别冻结拒绝。</summary>
    public const string FailureMessage = TenantFreeze.Code;

    /// <summary>请求是否应被冻结拦截。</summary>
    /// <param name="httpContext">当前 HTTP 请求。</param>
    public static bool IsBlocked(HttpContext httpContext)
    {
        var method = httpContext.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return false;
        if (httpContext.GetEndpoint()?.Metadata.GetMetadata<TenantFreezeExemptAttribute>() is not null) return false;
        return TenantContextResolver.TryResolveAccess(httpContext) is { Kind: TenantAccessKind.Member } access
            && TenantStatuses.IsFrozen(access.TenantStatus);
    }

    /// <summary>被拦截时以 <see cref="FailureMessage"/> 为原因标记失败；其余情况（含资源不是 <see cref="HttpContext"/>）标记本要求成功。</summary>
    /// <param name="context">授权上下文。</param>
    /// <param name="requirement">租户可写要求。</param>
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, TenantWritableRequirement requirement)
    {
        if (context.Resource is HttpContext httpContext && IsBlocked(httpContext))
            context.Fail(new AuthorizationFailureReason(this, FailureMessage));
        else
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
