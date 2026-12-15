namespace Jogeoai.Application;

/// <summary>
/// 迁移 084 的结构探测：<c>auth_password_resets.origin</c> 列存在，且 <c>ck_auth_login_throttle_scope</c> 的子句包含 <c>pwd_change</c>。
/// 两项都满足时永久缓存为已迁移；任一项不满足时缓存 60 秒后再查。探测与请求里的邮箱无关，不影响自助申请响应的一致性。
/// </summary>
public interface IPasswordSelfServiceSchema
{
    /// <summary>迁移 084 是否已执行。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> IsMigratedAsync(CancellationToken cancellationToken = default);
}
