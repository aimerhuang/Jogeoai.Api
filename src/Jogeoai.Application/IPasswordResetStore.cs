using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 管理员触发的密码重置（迁移 073 auth_password_resets）：向用户注册邮箱发送一次性重置链接，用户凭链接设置新密码。
/// 库内只保存令牌的 SHA-256；令牌与链接不进入响应、审计记录和日志。迁移 073 未执行时两个方法都抛出
/// 503 <see cref="PasswordResetRules.SchemaNotMigratedCode"/>。
/// </summary>
public interface IPasswordResetStore
{
    /// <summary>
    /// 为 active 账号生成链接并发送邮件，成功后作废该用户此前未使用的链接，写一条后台审计记录（user.password_reset.send）。
    /// 只返回链接过期时间。错误：400 INVALID_REASON，404 USER_NOT_FOUND，409 USER_NOT_ACTIVE /
    /// <see cref="PasswordResetRules.SupersededCode"/>（发送期间新链接被作废，账号仍是 active），
    /// 429 PASSWORD_RESET_RATE_LIMITED（同一用户 60 秒内重复触发），503 PASSWORD_RESET_NOT_CONFIGURED（站点地址缺失或无效）/
    /// EMAIL_NOT_CONFIGURED / EMAIL_SEND_FAILED / PASSWORD_RESET_SCHEMA_NOT_MIGRATED。失败时不写审计、不留下可用的新链接，
    /// 此前的链接不受影响。
    /// </summary>
    /// <param name="userId">目标用户标识。</param>
    /// <param name="reason">操作原因（可选），最多 500 字符。</param>
    /// <param name="actor">操作的系统管理员上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<AdminUserPasswordResetResult> RequestAsync(Guid userId, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 用户凭令牌设置新密码：同一事务内更新密码、吊销该用户全部有效会话、清除登录锁定、把本链接标记为已使用并作废其他未使用的链接。
    /// 不写后台审计，不自动登录。令牌不存在、已过期、已使用、已作废或账号不是 active 时统一抛出
    /// 400 <see cref="PasswordResetRules.TokenInvalidCode"/>；新密码不合规抛出 400 INVALID_PASSWORD（令牌仍可使用）。
    /// 前置迁移 045 缺失时抛出 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED（整体回滚，令牌仍可使用）。
    /// </summary>
    /// <param name="request">令牌与新密码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task ConfirmAsync(PasswordResetConfirmRequest request, CancellationToken cancellationToken = default);
}
