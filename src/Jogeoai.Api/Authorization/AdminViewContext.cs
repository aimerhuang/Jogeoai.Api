namespace Jogeoai.Api.Authorization;

/// <summary>只读视角的授予结果：请求带着有效的视图会话。</summary>
/// <param name="ViewSessionId">有效视图会话的标识。</param>
/// <param name="TenantId">目标租户。</param>
/// <param name="TenantStatus">目标租户的状态（active 或 frozen）。</param>
/// <param name="AdminUserId">发起请求的系统管理员。</param>
/// <param name="ExpiresAt">视图会话的到期时间（UTC）。</param>
public sealed record AdminViewGrant(Guid ViewSessionId, Guid TenantId, string TenantStatus, Guid AdminUserId, DateTimeOffset ExpiresAt);

/// <summary>只读视角的拒绝原因，状态码与文案取自 <see cref="AdminViewSessionRules.Errors"/>。</summary>
/// <param name="Status">HTTP 状态码。</param>
/// <param name="Code">稳定错误码。</param>
/// <param name="Message">中文文案。</param>
public sealed record AdminViewRejection(int Status, string Code, string Message)
{
    /// <summary>按错误码构造；错误码必须在 <see cref="AdminViewSessionRules.Errors"/> 里。</summary>
    /// <param name="code">错误码。</param>
    public static AdminViewRejection For(string code)
    {
        var (status, message) = AdminViewSessionRules.Errors[code];
        return new AdminViewRejection(status, code, message);
    }
}

/// <summary>本次请求的只读视角状态：<see cref="Grant"/> 与 <see cref="Rejection"/> 恰好一个不为空。</summary>
/// <param name="Grant">授予结果。</param>
/// <param name="Rejection">拒绝原因。</param>
public sealed record AdminViewState(AdminViewGrant? Grant, AdminViewRejection? Rejection);

/// <summary>
/// 系统管理员只读视角（迁移 077）的请求识别：请求头常量与 <see cref="HttpContext.Items"/> 里的状态。
/// 「带只读头」按请求头的键是否存在判断，键存在但值为空白也算带了（之后按格式错误拒绝），不当作没带。
/// </summary>
public static class AdminViewContext
{
    /// <summary>指明目标租户的只读视角请求头。</summary>
    public const string HeaderName = "X-Admin-View-Tenant-Id";

    /// <summary><see cref="HttpContext.Items"/> 中保存 <see cref="AdminViewState"/> 的键。</summary>
    public const string ItemKey = "Jogeoai.AdminViewState";

    /// <summary>请求是否带只读头（键存在即算）。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static bool IsRequested(HttpContext context) => context.Request.Headers.ContainsKey(HeaderName);

    /// <summary>读取 <see cref="AdminViewContextMiddleware"/> 算出的状态；不带只读头或中间件没有运行时为空。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static AdminViewState? Get(HttpContext context)
        => context.Items.TryGetValue(ItemKey, out var value) ? value as AdminViewState : null;
}

/// <summary>
/// 紧跟 <see cref="SessionAuthenticationMiddleware"/>：为带只读头的请求算出 <see cref="AdminViewState"/> 并放进
/// <see cref="HttpContext.Items"/>，命中即停：没有会话 401 AUTHENTICATION_REQUIRED → 不是系统管理员 403 ADMIN_REQUIRED →
/// 同时带非空白的 X-Tenant-Id 400 TENANT_HEADER_CONFLICT → 只读头不是恰好一个有效的非空 GUID 400 INVALID_ADMIN_VIEW_TENANT →
/// 查库一次（视图会话表不存在 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED、租户不存在或已删除 404 TENANT_NOT_FOUND、
/// 没有有效视图会话 403 ADMIN_VIEW_SESSION_REQUIRED）→ 授予。前四步不读库，非管理员除会话校验外没有任何 Store 调用。
/// 只计算状态，不读 endpoint 元数据、不写响应；放行或拒绝由 <see cref="AdminViewHandler"/> 决定。
/// 不带只读头、或路径不加载会话（<see cref="SessionAuthenticationMiddleware.SkipsSession"/>）时不写状态、不读库。
/// 其他数据库错误照常抛出。
/// </summary>
/// <param name="next">后续管道。</param>
public sealed class AdminViewContextMiddleware(RequestDelegate next)
{
    /// <summary>计算只读视角状态后继续管道。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        if (AdminViewContext.IsRequested(context) && !SessionAuthenticationMiddleware.SkipsSession(context.Request.Path))
            context.Items[AdminViewContext.ItemKey] = await EvaluateAsync(context);
        await next(context);
    }

    private static async Task<AdminViewState> EvaluateAsync(HttpContext context)
    {
        var identity = SessionAuthenticationMiddleware.GetContext(context);
        if (identity is null) return Reject(AdminViewSessionRules.AuthenticationRequiredCode);
        // 管理员标记随会话校验的同一次读库得出（账号须为 active），撤销在下一次请求生效。
        if (!identity.User.IsSystemAdmin) return Reject(AdminViewSessionRules.AdminRequiredCode);
        if (!string.IsNullOrWhiteSpace(context.Request.Headers[SessionAuthorization.TenantHeader].ToString()))
            return Reject(AdminViewSessionRules.TenantHeaderConflictCode);
        var values = context.Request.Headers[AdminViewContext.HeaderName];
        if (values.Count != 1 || !Guid.TryParse(values[0], out var tenantId) || tenantId == Guid.Empty)
            return Reject(AdminViewSessionRules.InvalidTenantCode);

        // 只有通过前四步才解析 Store（未注册时也不影响前四步）。
        var store = context.RequestServices.GetRequiredService<IAdminViewSessionStore>();
        AdminViewGrantLookup lookup;
        try
        {
            lookup = await store.FindGrantAsync(identity.User.UserId, tenantId, context.RequestAborted);
        }
        catch (CollectorStoreException exception) when (exception.Code == AdminViewSessionRules.SchemaNotMigratedCode)
        {
            return Reject(AdminViewSessionRules.SchemaNotMigratedCode);
        }

        if (!lookup.TenantFound) return Reject(AdminViewSessionRules.TenantNotFoundCode);
        if (!lookup.Granted || lookup.ViewSessionId is not { } viewSessionId || lookup.ExpiresAt is not { } expiresAt)
            return Reject(AdminViewSessionRules.SessionRequiredCode);
        return new AdminViewState(new AdminViewGrant(viewSessionId, tenantId, lookup.TenantStatus ?? TenantStatuses.Active,
            identity.User.UserId, expiresAt), null);
    }

    private static AdminViewState Reject(string code) => new(null, AdminViewRejection.For(code));
}
