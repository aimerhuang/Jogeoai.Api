using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>
/// 密码重置（迁移 073 auth_password_resets；084 增加来源与自助申请）：管理员或用户本人向注册邮箱发送一次性重置链接，用户凭链接设置新密码。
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

    /// <summary>
    /// 处理一条自助申请（由 API 进程内的后台队列调用，不在 HTTP 请求里执行）：按规范化邮箱查用户 → 锁用户行判断 active、60 秒间隔
    /// （与管理员发起的共用）与滚动 24 小时内 5 封的上限 → 登记一条 origin = self 的未送达行 → 不持有连接时发信 → 标记送达并作废该用户
    /// 其他未使用的链接。不写后台审计；每次处理写一条结构化日志（EventId 4205），只含结果与用户标识，不含邮箱、令牌或链接。
    /// 不抛业务异常，返回结果只用于日志与测试；只有取消会抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    /// <param name="normalizedEmail">已规范化的邮箱（<c>IdentityStore.NormalizeEmail</c>）。</param>
    /// <param name="cancellationToken">取消令牌（进程停止）；邮件发出后的收尾不再响应取消。</param>
    Task<PasswordResetSelfRequestOutcome> RequestSelfServiceAsync(string normalizedEmail, CancellationToken cancellationToken = default);
}

/// <summary>一条自助重置申请的处理结果（只用于服务端日志与测试，不返回给申请人）。</summary>
public enum PasswordResetSelfRequestOutcome
{
    /// <summary>邮件已发出，新链接可用，旧链接已作废。</summary>
    Sent,

    /// <summary>邮箱没有对应的账号，不发信。</summary>
    SkippedUnknown,

    /// <summary>账号不是 active（disabled 或 pending），不发信。</summary>
    SkippedInactive,

    /// <summary>该账号 60 秒内已有未作废的重置记录（不分来源），不发信。</summary>
    SkippedInterval,

    /// <summary>该账号滚动 24 小时内已送达 5 封自助重置邮件，不发信。</summary>
    SkippedDailyCap,

    /// <summary>发信失败；新行已尽力作废，不占每日名额，此前的链接不受影响。</summary>
    SendFailed,

    /// <summary>邮件发出期间账号不再是 active，或新行已被作废（用户用旧链接改了密码等）；新链接不可用，不重试。</summary>
    Superseded,

    /// <summary>链接站点地址 <c>Auth:PasswordReset:SiteUrl</c> 缺失或无效，不发信。</summary>
    NotConfigured,

    /// <summary>迁移 073 或 084 未执行，不发信。</summary>
    SchemaNotMigrated,

    /// <summary>内存队列已满，申请被丢弃（只由接口记录，Store 不会返回）。</summary>
    Dropped,

    /// <summary>其他意外错误（只记异常类型），不发信或发信后未能标记送达。</summary>
    Failed,
}

