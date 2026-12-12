using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台审计日志（迁移 072 admin_audit_events）的只读查询。写入只在各业务 Store 的事务内经 AdminAuditWriter 追加，
/// 没有任何修改或删除审计记录的接口。
/// </summary>
public interface IAdminAuditStore
{
    /// <summary>
    /// 按条件倒序分页查询审计记录。参数非法时抛出 400（INVALID_LIMIT / INVALID_CURSOR / INVALID_TIME_RANGE / INVALID_TARGET_TYPE）；
    /// 未执行迁移 072 时抛出 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminAuditLogPage> ListAsync(AdminAuditLogQuery query, CancellationToken cancellationToken = default);
}
