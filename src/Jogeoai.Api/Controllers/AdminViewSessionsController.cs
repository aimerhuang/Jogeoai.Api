namespace Jogeoai.Api.Controllers;

/// <summary>
/// 系统管理员的跨租户只读视角：创建（含续期）与结束视图会话（迁移 077）。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读写之前完成。
/// 创建成功后，在有效期（固定 60 分钟，不随请求延长）内给租户侧的放行接口（GET）带请求头 X-Admin-View-Tenant-Id（值为目标租户标识）
/// 即可按 viewer 口径读取该租户的数据（积分与计费字段同样隐藏）；同一请求不能再带 X-Tenant-Id。带只读头的请求自上而下取第一个命中的结果：
/// 未登录 401 AUTHENTICATION_REQUIRED；非系统管理员 403 ADMIN_REQUIRED（不回退到成员身份）；同时带 X-Tenant-Id 400 TENANT_HEADER_CONFLICT；
/// 请求头不是有效的非空 GUID 400 INVALID_ADMIN_VIEW_TENANT；未执行迁移 077 时 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED；租户不存在或已删除 404 TENANT_NOT_FOUND；
/// 没有有效会话 403 ADMIN_VIEW_SESSION_REQUIRED；写请求 403 ADMIN_VIEW_READ_ONLY；不在放行清单内的接口 403 ADMIN_VIEW_NOT_AVAILABLE。
/// 各业务接口的 OpenAPI 不逐个声明这个请求头，放行清单见 docx/admin-cross-tenant-view.md。
/// 到期后再次创建即为续期；同一管理员对同一租户同时只有一条有效会话。每次创建写审计 impersonation.view_start，主动结束写
/// impersonation.view_end（目标类型 impersonation，目标为视图会话）。未执行迁移 077 时两个接口返回 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。
/// 管理员自己的租户被冻结时这两个接口仍然可用。这两个接口带不带 X-Admin-View-Tenant-Id 结果相同（请求头被忽略），会话到期后可以带着只读头续期。
/// </summary>
/// <param name="store">视图会话存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/view-sessions")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
[AdminViewSessionEndpoint]
public sealed class AdminViewSessionsController(IAdminViewSessionStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 进入或续期某个租户的只读视角：新建一条 60 分钟的视图会话，返回会话标识、租户信息与到期时间。同一管理员对同一租户已有
    /// 未结束的会话时先将其关闭（未到期记为续期，审计摘要带 renewedFrom）。冻结的租户、系统租户可以查看；管理员自己是该租户成员时也可以，
    /// 查看期间同样只读。错误：400 INVALID_REASON（原因去掉首尾空白后不是 1–500 字符）、INVALID_ADMIN_VIEW_TENANT（tenantId 缺失或为全零）；
    /// 404 TENANT_NOT_FOUND（租户不存在或已删除）、RESOURCE_NOT_FOUND（siteId 不属于该租户）；503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="request">目标租户、可选的入口品牌与必填原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost, ProducesResponseType<AdminViewSessionView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminViewSessionView>> Start([FromBody] AdminViewSessionCreateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.StartAsync(request ?? new AdminViewSessionCreateRequest(null, null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 主动结束自己的视图会话，之后带只读请求头的请求返回 403 ADMIN_VIEW_SESSION_REQUIRED。会话已经结束或已经到期时返回 200、
    /// changed 为 false，不写审计。错误：404 ADMIN_VIEW_SESSION_NOT_FOUND（会话不存在或不是自己的）；503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="viewSessionId">视图会话标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{viewSessionId:guid}/end"), ProducesResponseType<AdminViewSessionEndResult>(200), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminViewSessionEndResult>> End(Guid viewSessionId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.EndAsync(viewSessionId, AdminActorFactory.From(HttpContext), cancellationToken));
    }
}
