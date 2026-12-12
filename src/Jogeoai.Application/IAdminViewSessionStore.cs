using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 系统管理员只读视角的视图会话（迁移 077）。未执行 077 时三个方法都抛出 503 <see cref="AdminViewSessionRules.SchemaNotMigratedCode"/>。
/// </summary>
public interface IAdminViewSessionStore
{
    /// <summary>
    /// 创建视图会话：同一管理员对同一租户已有未结束的会话时把它关闭（未过期为续期 renewed，已过期为 expired）再新建，
    /// 同事务写审计 impersonation.view_start（续期时摘要带 renewedFrom）。事务内锁住操作人自己的账号行并复核系统管理员标记。
    /// </summary>
    /// <param name="request">租户、可选品牌与必填原因。</param>
    /// <param name="actor">操作人上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">
    /// 400 INVALID_REASON / INVALID_ADMIN_VIEW_TENANT（打开连接之前）；403 ADMIN_REQUIRED；404 TENANT_NOT_FOUND / RESOURCE_NOT_FOUND；
    /// 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。
    /// </exception>
    Task<AdminViewSessionView> StartAsync(AdminViewSessionCreateRequest request, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// 结束自己的视图会话，同事务写审计 impersonation.view_end。已经结束或已经到期时返回 Changed = false，不写审计。
    /// </summary>
    /// <param name="viewSessionId">视图会话标识。</param>
    /// <param name="actor">操作人上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">404 ADMIN_VIEW_SESSION_NOT_FOUND（不存在或不是自己的）；503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。</exception>
    Task<AdminViewSessionEndResult> EndAsync(Guid viewSessionId, AdminActor actor, CancellationToken cancellationToken = default);

    /// <summary>一次查询读出目标租户是否存在、状态，以及该管理员对它是否有有效的视图会话（按应用时钟判断到期）。不开事务、不缓存。</summary>
    /// <param name="adminUserId">系统管理员用户标识。</param>
    /// <param name="tenantId">目标租户。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="CollectorStoreException">503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED。</exception>
    Task<AdminViewGrantLookup> FindGrantAsync(Guid adminUserId, Guid tenantId, CancellationToken cancellationToken = default);
}
