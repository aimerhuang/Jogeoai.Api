namespace Jogeoai.Api;

/// <summary>从 Cookie 或 Bearer 令牌加载服务端会话身份。</summary>
public sealed class SessionAuthenticationMiddleware(RequestDelegate next)
{
    /// <summary>HttpContext.Items 中保存已验证身份的键。</summary>
    public const string ContextItemKey = "Jogeoai.AuthenticatedRequestContext";

    /// <summary>
    /// 请求路径是否不加载用户会话：<c>/internal</c>（采集接口，由节点令牌或服务令牌鉴权）与 <c>/mcp</c>（由 MCP 令牌鉴权）
    /// 及其子路径，按路径段匹配、不区分大小写。这些路径上的 Bearer 不是会话令牌，不为它查询 auth_sessions。
    /// 官网文章的对外页面（<c>/blog</c> 及其子路径、<c>/sitemap.xml</c>、<c>/robots.txt</c>、<c>/llms.txt</c>）对所有访客相同，也不查会话。
    /// </summary>
    /// <param name="path">请求路径。</param>
    public static bool SkipsSession(PathString path)
        => path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/blog", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/sitemap.xml", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/robots.txt", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/llms.txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>执行当前请求的会话验证。</summary>
    public async Task InvokeAsync(HttpContext context, IIdentityStore identityStore, IHostEnvironment environment)
    {
        // 这些路径不使用用户会话：不读取令牌，也不查库。要求会话的 Controller 不能放在这些前缀下（否则一律 401）。
        if (SkipsSession(context.Request.Path))
        {
            await next(context);
            return;
        }

        var token = ReadToken(context);
        if (token is not null)
        {
            var identity = await identityStore.ValidateSessionAsync(token, context.RequestAborted);
            if (identity is not null)
            {
                context.Items[ContextItemKey] = identity;
                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, identity.User.UserId.ToString()),
                    new Claim(ClaimTypes.Email, identity.User.Email),
                    new Claim(ClaimTypes.Name, identity.User.DisplayName ?? identity.User.Email),
                };
                foreach (var membership in identity.User.Memberships)
                {
                    claims.Add(new Claim("tenant_id", membership.TenantId.ToString()));
                    claims.Add(new Claim("tenant_role", membership.Role));
                }
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Jogeoai.Session"));

                // 会话已滑动续期且令牌来自 Cookie：同步刷新浏览器 Cookie 的过期时间，否则浏览器会在登录时写入的期限丢弃 Cookie。
                // Bearer 令牌由调用方自行保存，不写 Cookie。
                if (identity.RenewedExpiresAt is { } renewed
                    && context.Request.Cookies.TryGetValue(AuthController.CookieName, out var cookie) && cookie == token)
                    context.Response.Cookies.Append(AuthController.CookieName, token,
                        AuthController.SessionCookieOptions(environment, renewed));
            }
        }

        await next(context);
    }

    /// <summary>读取请求中的 Cookie 或 Bearer 会话令牌。</summary>
    public static string? ReadToken(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authorization)
            && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearer = authorization[7..].Trim();
            if (bearer.Length > 0) return bearer;
        }

        return context.Request.Cookies.TryGetValue(AuthController.CookieName, out var cookie)
            && !string.IsNullOrWhiteSpace(cookie) ? cookie : null;
    }

    /// <summary>读取当前请求已经验证的身份。</summary>
    public static AuthenticatedRequestContext? GetContext(HttpContext context) =>
        context.Items.TryGetValue(ContextItemKey, out var value) ? value as AuthenticatedRequestContext : null;
}

/// <summary>本次请求指向的租户、用户与角色的来源。</summary>
public enum TenantAccessKind
{
    /// <summary>已登录用户在该租户的成员关系。</summary>
    Member,

    /// <summary>系统管理员的只读视角（请求头 X-Admin-View-Tenant-Id 且有有效的视图会话，迁移 077）：角色恒为 viewer。</summary>
    AdminView,

    /// <summary>Development 兼容桥：没有会话，只有 X-Tenant-Id；没有用户和角色，不校验成员关系。</summary>
    DevelopmentBridge,
}

/// <summary>本次请求指向的租户、用户与角色，由 <see cref="TenantContextResolver"/> 统一得出。</summary>
/// <param name="Kind">来源。</param>
/// <param name="TenantId">目标租户。</param>
/// <param name="UserId">当前用户（只读视角下是管理员自己）；兼容桥为空。</param>
/// <param name="Role">成员角色（owner、admin、member、viewer）；只读视角恒为 viewer；兼容桥为空。</param>
/// <param name="MemberStatus">成员状态；只读视角与兼容桥为空。</param>
/// <param name="TenantStatus">租户状态（active 或 frozen）；兼容桥为空。</param>
public sealed record TenantAccess(TenantAccessKind Kind, Guid TenantId, Guid? UserId, string? Role,
    string? MemberStatus, string? TenantStatus)
{
    /// <summary>是否为系统管理员的只读视角。</summary>
    public bool IsAdminView => Kind == TenantAccessKind.AdminView;

    /// <summary>viewer 口径：只读视角，或成员角色为 viewer（不区分大小写）。兼容桥没有角色，不算 viewer。</summary>
    public bool IsViewer => IsAdminView
        || (Kind == TenantAccessKind.Member && string.Equals(Role, "viewer", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 将当前请求解析为有成员关系的租户。src/Jogeoai.Api 里读取成员关系或角色的唯一入口：
/// 其他文件不直接读 <c>User.Memberships</c>，改用 <see cref="RequireAccess"/>、<see cref="TryResolveAccess"/>、
/// <see cref="FindMembership"/> 或 <see cref="Memberships"/>（由 <c>TenantAccessTests</c> 的源码扫描守住）。
/// </summary>
public sealed class TenantContextResolver(IHostEnvironment environment)
{
    /// <summary>解析租户；开发环境保留无会话的 X-Tenant-Id 兼容桥。等价于 <see cref="RequireAccess"/> 的租户。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public Guid Resolve(HttpContext context) => RequireAccess(context).TenantId;

    /// <summary>
    /// 解析本次请求指向的租户、用户与角色。带只读头（X-Admin-View-Tenant-Id，键存在即算）时只走只读视角这一支，不回退到成员关系
    /// 或兼容桥：<see cref="AdminViewContextMiddleware"/> 授予时返回 <see cref="TenantAccessKind.AdminView"/>（目标租户、管理员自己的用户 ID、
    /// 角色 viewer），拒绝时抛出同一个错误码，状态缺失时抛 403 ADMIN_VIEW_SESSION_REQUIRED。
    /// 不带只读头时：有会话按 <see cref="SelectMembership"/> 选出成员关系，选不出时按原有错误码抛出
    /// （400 TENANT_REQUIRED、403 TENANT_FORBIDDEN）；没有会话时，非 Development 环境或 <paramref name="requireSession"/> 为真先抛 401，
    /// Development 环境按 X-Tenant-Id 走兼容桥。有会话时要么返回一条成员关系，要么返回只读视角，要么抛异常，不存在「有会话、没有成员关系」的返回值。
    /// </summary>
    /// <param name="context">当前 HTTP 请求。</param>
    /// <param name="requireSession">为真时不接受 Development 兼容桥：没有会话一律 401。</param>
    /// <exception cref="CollectorStoreException">未登录（401）、请求头无效或多团队未带请求头（400）、不是成员（403），或只读视角的拒绝。</exception>
    public TenantAccess RequireAccess(HttpContext context, bool requireSession = false)
    {
        if (AdminViewContext.IsRequested(context)) return RequireAdminView(context);
        var identity = SessionAuthenticationMiddleware.GetContext(context);
        var header = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
        var hasHeader = !string.IsNullOrWhiteSpace(header);
        // Production requests must authenticate before any tenant-header
        // validation.  A malformed compatibility header must not turn an
        // anonymous production request into a misleading tenant 400 response.
        if (identity is null && (requireSession || !environment.IsDevelopment()))
            throw new CollectorStoreException("AUTHENTICATION_REQUIRED", "请先登录。", 401);

        if (identity is not null)
            return SelectMembership(identity, header, out var membership) switch
            {
                MembershipSelection.Resolved => MemberAccess(identity, membership!),
                MembershipSelection.InvalidHeader => throw new CollectorStoreException("TENANT_REQUIRED", "请提供有效的 X-Tenant-Id。", 400),
                MembershipSelection.NotMember => throw new CollectorStoreException("TENANT_FORBIDDEN", "当前用户不是该租户成员。", 403),
                _ => throw new CollectorStoreException("TENANT_REQUIRED", "当前用户属于多个租户，请提供 X-Tenant-Id。", 400),
            };

        // 无会话：只有 Development 兼容桥能走到这里，按请求头取租户，不校验成员关系。
        if (hasHeader && Guid.TryParse(header, out var bridgeTenant) && bridgeTenant != Guid.Empty)
            return new TenantAccess(TenantAccessKind.DevelopmentBridge, bridgeTenant, null, null, null, null);
        throw new CollectorStoreException("TENANT_REQUIRED", "请提供有效的 X-Tenant-Id。", 400);
    }

    /// <summary>
    /// <see cref="RequireAccess"/> 的不抛异常版本，两者共用同一段解析逻辑：带只读头时只看只读视角状态（授予时返回
    /// <see cref="TenantAccessKind.AdminView"/>，否则为空，不回退到成员关系）；不带时按 <see cref="SelectMembership"/>，请求头优先，否则取唯一的成员关系。
    /// 只返回 <see cref="TenantAccessKind.Member"/> 或 <see cref="TenantAccessKind.AdminView"/>；没有会话（含 Development 兼容桥）、请求头无法解析、
    /// 用户不是请求头所指租户的成员、或未带请求头且成员关系不是恰好一条时返回空，这些情况由 action 自己的租户解析按原有错误码响应。
    /// 不读库，不依赖宿主环境。供冻结拦截使用（冻结拦截只拦 Member）。
    /// </summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static TenantAccess? TryResolveAccess(HttpContext context)
    {
        if (AdminViewContext.IsRequested(context))
            return AdminViewContext.Get(context)?.Grant is { } grant ? AdminViewAccess(grant) : null;
        var identity = SessionAuthenticationMiddleware.GetContext(context);
        if (identity is null) return null;
        var header = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
        return SelectMembership(identity, header, out var membership) == MembershipSelection.Resolved
            ? MemberAccess(identity, membership!) : null;
    }

    /// <summary>
    /// 本次请求所指向的成员关系（含租户状态），由 <see cref="TryResolveAccess"/> 得出；解析不出时为空，只读视角下恒为空。不读库，不依赖宿主环境。
    /// </summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static TenantMembershipView? TryResolveMembership(HttpContext context)
        => TryResolveAccess(context) is { Kind: TenantAccessKind.Member } access ? FindMembership(context, access.TenantId) : null;

    /// <summary>按明确的租户 ID 找当前用户的成员关系；没有会话或不是成员时为空。带只读头时恒为空（管理员自己的成员关系不参与）。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    /// <param name="tenantId">租户 ID。</param>
    public static TenantMembershipView? FindMembership(HttpContext context, Guid tenantId)
        => AdminViewContext.IsRequested(context) ? null
            : SessionAuthenticationMiddleware.GetContext(context)?.User.Memberships.FirstOrDefault(item => item.TenantId == tenantId);

    /// <summary>当前用户的全部成员关系；没有会话时为空列表。带只读头时为空列表。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static IReadOnlyList<TenantMembershipView> Memberships(HttpContext context)
        => AdminViewContext.IsRequested(context) ? [] : SessionAuthenticationMiddleware.GetContext(context)?.User.Memberships ?? [];

    // 带只读头时的唯一分支：授予 → 只读视角；拒绝 → 同一个错误码；状态缺失（中间件没有运行）→ ADMIN_VIEW_SESSION_REQUIRED。
    private static TenantAccess RequireAdminView(HttpContext context)
    {
        var state = AdminViewContext.Get(context);
        if (state?.Grant is { } grant) return AdminViewAccess(grant);
        if (state?.Rejection is { } rejection)
            throw new CollectorStoreException(rejection.Code, rejection.Message, rejection.Status);
        throw AdminViewSessionRules.Error(AdminViewSessionRules.SessionRequiredCode);
    }

    private static TenantAccess AdminViewAccess(AdminViewGrant grant)
        => new(TenantAccessKind.AdminView, grant.TenantId, grant.AdminUserId, "viewer", null, grant.TenantStatus);

    private static TenantAccess MemberAccess(AuthenticatedRequestContext identity, TenantMembershipView membership)
        => new(TenantAccessKind.Member, membership.TenantId, identity.User.UserId, membership.Role, membership.Status, membership.TenantStatus);

    /// <summary>有会话时的租户选择规则，<see cref="RequireAccess"/> 与 <see cref="TryResolveAccess"/> 的唯一出处。</summary>
    /// <param name="identity">已验证的会话身份。</param>
    /// <param name="header">原始的 X-Tenant-Id 请求头；缺失或全空白视为未提供。</param>
    /// <param name="membership">选中的成员关系；结果不是 <see cref="MembershipSelection.Resolved"/> 时为空。</param>
    private static MembershipSelection SelectMembership(AuthenticatedRequestContext identity, string? header,
        out TenantMembershipView? membership)
    {
        membership = null;
        var memberships = identity.User.Memberships;
        if (!string.IsNullOrWhiteSpace(header))
        {
            if (!Guid.TryParse(header, out var requestedTenant) || requestedTenant == Guid.Empty)
                return MembershipSelection.InvalidHeader;
            membership = memberships.FirstOrDefault(m => m.TenantId == requestedTenant);
            return membership is null ? MembershipSelection.NotMember : MembershipSelection.Resolved;
        }

        if (memberships.Count != 1) return MembershipSelection.Ambiguous;
        membership = memberships[0];
        return MembershipSelection.Resolved;
    }

    /// <summary><see cref="SelectMembership"/> 的结果。</summary>
    private enum MembershipSelection
    {
        /// <summary>已选中一条成员关系。</summary>
        Resolved,

        /// <summary>请求头不是有效的非空 GUID。</summary>
        InvalidHeader,

        /// <summary>用户不是请求头所指租户的成员。</summary>
        NotMember,

        /// <summary>未带请求头，且成员关系不是恰好一条。</summary>
        Ambiguous,
    }
}
