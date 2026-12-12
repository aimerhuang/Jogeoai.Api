namespace Jogeoai.Domain;

/// <summary>创建（或续期）系统管理员只读视角的视图会话。</summary>
/// <param name="TenantId">要查看的租户；必填，不能是全零 GUID。冻结的租户、系统租户都可以查看。</param>
/// <param name="SiteId">进入时所在的品牌（可选）；只记录入口，不限制可看的品牌，给了就必须属于该租户。</param>
/// <param name="Reason">查看原因，必填，去掉首尾空白后 1–500 字符；写入审计记录。</param>
public sealed record AdminViewSessionCreateRequest(Guid? TenantId, Guid? SiteId, string? Reason);

/// <summary>视图会话所查看的租户。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="Name">租户名称。</param>
/// <param name="Status">租户状态：active（正常）或 frozen（已冻结；只读视角照常可读）。</param>
/// <param name="IsSystemTenant">是否为内部流程使用的系统租户（首页免费体检、网页采集验证题、公开榜单）。</param>
public sealed record AdminViewSessionTenantView(Guid TenantId, string Name, string Status, bool IsSystemTenant);

/// <summary>创建或续期得到的视图会话。之后带请求头 X-Admin-View-Tenant-Id（值为该租户标识）读取目标租户的放行接口。</summary>
/// <param name="ViewSessionId">视图会话标识，结束时使用；也是审计记录的目标标识。</param>
/// <param name="Tenant">被查看的租户。</param>
/// <param name="SiteId">进入时所在的品牌；未提供时为空。</param>
/// <param name="ExpiresAt">到期时间（UTC），创建后固定 60 分钟，不随请求延长；到期后需要重新创建（续期）。</param>
public sealed record AdminViewSessionView(Guid ViewSessionId, AdminViewSessionTenantView Tenant, Guid? SiteId, DateTimeOffset ExpiresAt);

/// <summary>结束视图会话的结果。</summary>
/// <param name="ViewSessionId">视图会话标识。</param>
/// <param name="Changed">本次是否结束了一条有效的会话；会话已经结束或已经到期时为 false，且不写审计。</param>
/// <param name="EndedAt">会话失效的时间（UTC）：本次或之前主动结束、被续期取代的时间；因到期失效而未被关闭的会话为到期时间。</param>
public sealed record AdminViewSessionEndResult(Guid ViewSessionId, bool Changed, DateTimeOffset EndedAt);

/// <summary>
/// 一次只读视角请求的查库结果（不是接口契约）：目标租户是否存在、状态，以及操作的管理员对它是否有有效的视图会话。
/// </summary>
/// <param name="TenantFound">租户存在且没有被删除。</param>
/// <param name="TenantStatus">租户状态；租户不存在时为空。</param>
/// <param name="ViewSessionId">有效视图会话的标识；没有有效会话时为空。</param>
/// <param name="ExpiresAt">有效视图会话的到期时间；没有有效会话时为空。</param>
public sealed record AdminViewGrantLookup(bool TenantFound, string? TenantStatus, Guid? ViewSessionId, DateTimeOffset? ExpiresAt)
{
    /// <summary>租户不存在或已删除。</summary>
    public static AdminViewGrantLookup TenantMissing { get; } = new(false, null, null, null);

    /// <summary>是否有有效的视图会话。</summary>
    public bool Granted => TenantFound && ViewSessionId is not null;
}

/// <summary>系统管理员只读视角（迁移 077）的固定规则：有效期、结束原因、错误码与文案。中间件、授权处理器与 Store 共用，不重复书写。</summary>
public static class AdminViewSessionRules
{
    /// <summary>视图会话的有效期：固定 60 分钟，不随请求延长，不做成配置项。</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

    /// <summary>结束原因：管理员主动结束。</summary>
    public const string EndReasonEnded = "ended";

    /// <summary>结束原因：被同一管理员对同一租户的新会话取代（续期）。</summary>
    public const string EndReasonRenewed = "renewed";

    /// <summary>结束原因：已过期，在下一次创建时顺手关闭。</summary>
    public const string EndReasonExpired = "expired";

    /// <summary>未登录。</summary>
    public const string AuthenticationRequiredCode = "AUTHENTICATION_REQUIRED";

    /// <summary>不是系统管理员（或账号已停用）。</summary>
    public const string AdminRequiredCode = "ADMIN_REQUIRED";

    /// <summary>同时带了 X-Tenant-Id。</summary>
    public const string TenantHeaderConflictCode = "TENANT_HEADER_CONFLICT";

    /// <summary>租户标识缺失、不是 GUID 或是全零 GUID。</summary>
    public const string InvalidTenantCode = "INVALID_ADMIN_VIEW_TENANT";

    /// <summary>视图会话表（迁移 077）不存在。</summary>
    public const string SchemaNotMigratedCode = "ADMIN_VIEW_SCHEMA_NOT_MIGRATED";

    /// <summary>租户不存在或已删除。</summary>
    public const string TenantNotFoundCode = "TENANT_NOT_FOUND";

    /// <summary>品牌不属于该租户。</summary>
    public const string SiteNotFoundCode = "RESOURCE_NOT_FOUND";

    /// <summary>没有有效的视图会话。</summary>
    public const string SessionRequiredCode = "ADMIN_VIEW_SESSION_REQUIRED";

    /// <summary>结束的会话不存在，或不是自己的。</summary>
    public const string SessionNotFoundCode = "ADMIN_VIEW_SESSION_NOT_FOUND";

    /// <summary>只读视角下的非读请求。</summary>
    public const string ReadOnlyCode = "ADMIN_VIEW_READ_ONLY";

    /// <summary>接口不在只读视角的放行清单内。</summary>
    public const string NotAvailableCode = "ADMIN_VIEW_NOT_AVAILABLE";

    /// <summary>错误码 → （HTTP 状态码, 中文文案）。</summary>
    public static IReadOnlyDictionary<string, (int Status, string Message)> Errors { get; } = new Dictionary<string, (int, string)>
    {
        [AuthenticationRequiredCode] = (401, "请先登录。"),
        [AdminRequiredCode] = (403, "需要系统管理员权限。"),
        [TenantHeaderConflictCode] = (400, "只读视角的请求不能同时携带 X-Tenant-Id。"),
        [InvalidTenantCode] = (400, "请提供有效的租户标识。"),
        [SchemaNotMigratedCode] = (503, "只读视角所需迁移 077 尚未部署。"),
        [TenantNotFoundCode] = (404, "租户不存在。"),
        [SiteNotFoundCode] = (404, "品牌不存在或不属于该租户。"),
        [SessionRequiredCode] = (403, "没有有效的只读视角会话，请先进入或续期。"),
        [SessionNotFoundCode] = (404, "视图会话不存在。"),
        [ReadOnlyCode] = (403, "只读视角下不能执行写操作。"),
        [NotAvailableCode] = (403, "该接口在只读视角下不可用。"),
    };

    /// <summary>按错误码构造业务异常；状态码与文案取自 <see cref="Errors"/>。</summary>
    /// <param name="code">错误码，必须在 <see cref="Errors"/> 里。</param>
    public static CollectorStoreException Error(string code)
    {
        var (status, message) = Errors[code];
        return new CollectorStoreException(code, message, status);
    }
}
