using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台租户管理（仅系统管理员）：租户列表、详情、冻结 / 恢复、调整成员角色或状态、把已有注册用户加入租户。
/// 调用方必须先完成系统管理员校验。每个真正产生变更的写操作在同一事务内写一条后台审计记录（目标类型 tenant，迁移 072）；
/// 无变化与校验失败不写审计。<c>tenantId</c> 不存在或租户已删除时抛出 404 TENANT_NOT_FOUND；
/// 三个写操作的原因必填（400 INVALID_REASON），对系统租户一律抛出 409 TENANT_PROTECTED。
/// </summary>
public interface IAdminTenantStore
{
    /// <summary>
    /// 按创建时间倒序分页查询租户（不含已删除的租户）。参数非法时抛出 400：limit 超出 1–100 为 INVALID_LIMIT，
    /// 游标无法解析为 INVALID_CURSOR，其余（q 超过 200 字符、status / expiry 取值非法、expiringWithinDays 超出 1–90、
    /// planCode 不存在）为 INVALID_QUERY。
    /// </summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminTenantPage> ListAsync(AdminTenantListQuery query, CancellationToken cancellationToken = default);

    /// <summary>读取租户详情；租户不存在或已删除时抛出 404 TENANT_NOT_FOUND。各部分分别读取，不要求来自同一个快照。</summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminTenantDetailView> GetAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 冻结或恢复租户，只改租户状态一列，在目标租户成员的下一次请求生效。目标状态等于当前状态时返回 Changed = false 且不写审计。
    /// 错误：400 INVALID_STATUS / INVALID_REASON，404 TENANT_NOT_FOUND，409 TENANT_PROTECTED（系统租户）/
    /// TENANT_STATUS_NOT_SWITCHABLE（当前状态既不是 active 也不是 frozen）。
    /// </summary>
    /// <param name="tenantId">目标租户标识。</param>
    /// <param name="request">目标状态与必填原因。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminTenantStatusResult> SetStatusAsync(Guid tenantId, AdminTenantStatusRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 调整成员的角色或状态（一次只改一项）。停用成员时在同一事务内吊销该用户在这个租户创建的全部有效 MCP 令牌，恢复后不还原；
    /// 恢复成员重新占用名额，受成员上限约束。提交值等于当前值时返回 Changed = false 且不写审计。
    /// 错误：400 INVALID_MEMBER_UPDATE / INVALID_ROLE / INVALID_STATUS / INVALID_REASON，404 TENANT_NOT_FOUND / MEMBER_NOT_FOUND，
    /// 409 TENANT_PROTECTED / LAST_TENANT_OWNER（降级或停用最后一个 active owner）/ LAST_ACTIVE_MEMBERSHIP（停用用户唯一可用的成员关系）/
    /// PLAN_LIMIT_EXCEEDED（恢复时超出成员上限且未声明允许超限），503 SUBSCRIPTION_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="tenantId">目标租户标识。</param>
    /// <param name="userId">成员的用户标识。</param>
    /// <param name="request">新角色或新状态、必填原因与可选的超限声明。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminTenantMemberResult> UpdateMemberAsync(Guid tenantId, Guid userId, AdminTenantMemberUpdateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 把已有注册用户加入租户，直接成为 active 成员，不发邮件；冻结的租户也可以加成员。
    /// 错误：400 INVALID_MEMBER_TARGET / INVALID_ROLE / INVALID_REASON，404 TENANT_NOT_FOUND / USER_NOT_FOUND，
    /// 409 TENANT_PROTECTED / USER_NOT_ACTIVE / MEMBER_ALREADY_EXISTS（任何状态的已有成员）/
    /// PLAN_LIMIT_EXCEEDED（超出成员上限且未声明允许超限），503 SUBSCRIPTION_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="tenantId">目标租户标识。</param>
    /// <param name="request">目标用户（标识或邮箱二选一）、角色、必填原因与可选的超限声明。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminTenantMemberResult> AddMemberAsync(Guid tenantId, AdminTenantMemberAddRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);
}
