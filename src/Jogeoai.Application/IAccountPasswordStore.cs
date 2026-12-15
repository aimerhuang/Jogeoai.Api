using Jogeoai.Domain;

namespace Jogeoai.Application;

/// <summary>已登录用户修改自己的密码（依赖迁移 045、073 与 084）。</summary>
public interface IAccountPasswordStore
{
    /// <summary>
    /// 校验当前密码后设置新密码。顺序：不查库的校验（新密码 8–128 个字符 → 400 INVALID_PASSWORD；与当前密码相同 → 400 PASSWORD_UNCHANGED）
    /// → 迁移 084 探测（未执行 → 503 PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED）→ 修改密码锁定检查（锁定期内返回
    /// <see cref="PasswordChangeResult.Locked"/>，不校验密码）→ 不加锁读取并在事务外校验当前密码（错误或没有可用密码 →
    /// 400 INVALID_CURRENT_PASSWORD 且失败计数 +1）→ 事务外计算新哈希 → 事务内先锁用户行并复核密码哈希未变（否则 409
    /// PASSWORD_CHANGED_CONCURRENTLY），更新密码、吊销该用户除当前会话以外的全部会话、作废未使用的重置链接、清零修改密码失败计数
    /// → 提交后发送「密码已修改」通知（失败只记日志）。账号不存在或不是 active 时抛出 401 AUTHENTICATION_REQUIRED。
    /// 当前会话保留，不签发新会话；不吊销 MCP 令牌；不动登录锁定。
    /// </summary>
    /// <param name="userId">当前会话的用户标识。</param>
    /// <param name="sessionId">当前会话标识（保留不吊销）。</param>
    /// <param name="request">当前密码与新密码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PasswordChangeResult> ChangeAsync(Guid userId, Guid sessionId, PasswordChangeRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>修改密码的结果：成功，或处于锁定期（附 Retry-After 秒数）。其他失败以 <see cref="CollectorStoreException"/> 抛出。</summary>
/// <param name="Changed">是否已修改。</param>
/// <param name="RetryAfterSeconds">锁定期剩余秒数（向上取整，至少 1）；成功时为 0。</param>
public sealed record PasswordChangeResult(bool Changed, int RetryAfterSeconds)
{
    /// <summary>修改成功。</summary>
    public static PasswordChangeResult Success { get; } = new(true, 0);

    /// <summary>处于锁定期。</summary>
    /// <param name="retryAfterSeconds">剩余秒数。</param>
    public static PasswordChangeResult Locked(int retryAfterSeconds) => new(false, retryAfterSeconds);
}
