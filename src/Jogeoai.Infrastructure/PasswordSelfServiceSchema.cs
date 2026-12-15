using Jogeoai.Application;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 迁移 084 的结构探测（单例）：一次读 <c>information_schema</c>，判断 <c>auth_password_resets.origin</c> 列存在且
/// <c>ck_auth_login_throttle_scope</c> 的子句包含 <c>pwd_change</c>。两项都满足时永久缓存为已迁移；否则缓存 60 秒后再查。
/// 回滚 084 前必须先回退或重启新版 API（缓存的「已迁移」不会自己失效）。探测本身的数据库异常原样抛出，不缓存。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="timeProvider">应用时钟（未迁移结果的 60 秒缓存）。</param>
public sealed class PasswordSelfServiceSchema(MySqlDatabase database, TimeProvider timeProvider) : IPasswordSelfServiceSchema
{
    /// <summary>未迁移结果的缓存时长。</summary>
    public static readonly TimeSpan NotMigratedCacheDuration = TimeSpan.FromSeconds(60);

    private volatile bool migrated;
    private long notMigratedUntilTicks;

    /// <inheritdoc />
    public async Task<bool> IsMigratedAsync(CancellationToken cancellationToken = default)
    {
        if (migrated) return true;
        var now = timeProvider.GetUtcNow().UtcTicks;
        if (now < Interlocked.Read(ref notMigratedUntilTicks)) return false;

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT
                EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
                    AND table_name = 'auth_password_resets' AND column_name = 'origin'),
                EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                    AND constraint_name = 'ck_auth_login_throttle_scope' AND check_clause LIKE '%pwd_change%');
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ok = await reader.ReadAsync(cancellationToken)
            && Convert.ToInt64(reader.GetValue(0)) != 0 && Convert.ToInt64(reader.GetValue(1)) != 0;
        if (ok)
        {
            migrated = true;
            return true;
        }
        Interlocked.Exchange(ref notMigratedUntilTicks, now + NotMigratedCacheDuration.Ticks);
        return false;
    }
}
