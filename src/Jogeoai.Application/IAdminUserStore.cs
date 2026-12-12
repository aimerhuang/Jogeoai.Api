using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 后台用户管理（仅系统管理员）：用户列表、详情、禁用 / 启用、踢下线、解除登录锁定、授予 / 撤销系统管理员。
/// 调用方必须先完成系统管理员校验。每个真正产生变更的写操作在同一事务内写一条后台审计记录（目标类型 user，迁移 072）；
/// 无变化与校验失败不写审计。<c>userId</c> 不存在时抛出 404 USER_NOT_FOUND。
/// 读取登录频控记录时迁移 045 缺失抛出 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。
/// </summary>
public interface IAdminUserStore
{
    /// <summary>
    /// 按注册时间倒序分页查询用户。参数非法时抛出 400：status 取值非法为 INVALID_STATUS，q 超过 200 字符为 INVALID_QUERY，
    /// limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR。
    /// </summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserPage> ListAsync(AdminUserListQuery query, CancellationToken cancellationToken = default);

    /// <summary>读取用户详情；不存在时抛出 404 USER_NOT_FOUND。</summary>
    /// <param name="userId">用户标识。</param>
    /// <param name="currentSessionId">操作者当前使用的会话标识，用于标记 <see cref="AdminUserSessionView.IsCurrent"/>；没有时为空。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserDetailView> GetAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 禁用或启用账号。禁用时在同一事务内吊销该用户全部有效会话、其创建的全部有效 MCP 令牌，并作废未使用的密码重置链接；
    /// 启用只改回 active，不恢复已吊销的会话与令牌。错误：400 INVALID_STATUS / INVALID_REASON，404 USER_NOT_FOUND，
    /// 409 CANNOT_MODIFY_SELF（禁用自己）/ USER_STATUS_NOT_SWITCHABLE（pending 账号）/ LAST_SYSTEM_ADMIN（禁用后没有启用状态的系统管理员）。
    /// </summary>
    /// <param name="userId">目标用户标识。</param>
    /// <param name="request">目标状态与必填原因。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserStatusResult> SetStatusAsync(Guid userId, AdminUserStatusRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 强制踢下线：吊销该用户的全部有效会话，或指定的一个会话；不改变账号状态。没有会话被吊销时返回 0 且不写审计。
    /// 错误：400 INVALID_SCOPE / SESSION_ID_REQUIRED / INVALID_REASON，404 USER_NOT_FOUND / SESSION_NOT_FOUND（会话不属于该用户）。
    /// </summary>
    /// <param name="userId">目标用户标识。</param>
    /// <param name="request">范围、指定会话与可选原因。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserSessionsRevokeResult> RevokeSessionsAsync(Guid userId, AdminUserSessionsRevokeRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 解除登录锁定：把该用户邮箱对应的频控记录的连续失败次数清零并清除锁定截止时间；不改变账号状态。
    /// 没有记录或本来未锁定时返回 Changed = false 且不写审计。错误：400 INVALID_REASON，404 USER_NOT_FOUND，
    /// 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。
    /// </summary>
    /// <param name="userId">目标用户标识。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserUnlockResult> UnlockLoginAsync(Guid userId, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 授予或撤销系统管理员；目标用户的下一次请求即生效，不吊销会话。错误：400 IS_SYSTEM_ADMIN_REQUIRED / INVALID_REASON，
    /// 404 USER_NOT_FOUND，409 CANNOT_MODIFY_SELF（撤销自己）/ USER_NOT_ACTIVE（授予非 active 账号）/ LAST_SYSTEM_ADMIN。
    /// </summary>
    /// <param name="userId">目标用户标识。</param>
    /// <param name="request">目标值与必填原因。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserSystemAdminResult> SetSystemAdminAsync(Guid userId, AdminUserSystemAdminRequest request, AdminActor actor,
        CancellationToken cancellationToken = default);
}
