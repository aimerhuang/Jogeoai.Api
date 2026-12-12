using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 后台用户管理（<see cref="AdminUserStore"/>）与密码重置（<see cref="PasswordResetStore"/>）共用的 SQL 与事务骨架。
/// <list type="bullet">
/// <item>加锁顺序：每个事务先锁 <c>auth_users</c> 的行，再碰 <c>auth_sessions</c>、<c>mcp_access_tokens</c>、<c>auth_login_throttle</c>、
/// <c>auth_password_resets</c>、<c>admin_audit_events</c>；需要锁多个用户行时用一条语句按主键顺序加锁。</item>
/// <item>时间：重置行与登录频控用调用方传入的应用时钟（<see cref="TimeProvider"/>）；会话与 MCP 令牌的有效性沿用 <c>UTC_TIMESTAMP(6)</c>。</item>
/// </list>
/// </summary>
internal static class UserAccountSql
{
    /// <summary>整个事务遇到死锁（1213）或锁等待超时（1205）时的最大尝试次数。</summary>
    internal const int MaxDeadlockAttempts = 3;

    /// <summary>账号状态：启用。</summary>
    internal const string Active = "active";

    /// <summary>账号状态：已禁用。</summary>
    internal const string Disabled = "disabled";

    /// <summary>账号状态：待激活。</summary>
    internal const string Pending = "pending";

    /// <summary>吊销用户的全部有效会话（参数 @user）；不带结尾分号，调用方可以追加条件。</summary>
    internal const string RevokeActiveSessionsSql = """
        UPDATE auth_sessions SET revoked_at = UTC_TIMESTAMP(6)
        WHERE user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6)
        """;

    /// <summary>清除一个账号的登录锁定（参数 @scope、@hash、@now）；没有计数行或本来为零时不改动。</summary>
    internal const string ClearLoginThrottleSql = """
        UPDATE auth_login_throttle
        SET consecutive_failures = 0, locked_until = NULL, updated_at = @now
        WHERE scope = @scope AND subject_hash = @hash
          AND (consecutive_failures <> 0 OR locked_until IS NOT NULL);
        """;

    /// <summary>加锁读取的用户行（不含密码哈希）。</summary>
    /// <param name="UserId">用户标识。</param>
    /// <param name="Email">规范化邮箱；只用于计算登录频控哈希与发信，不得写入日志或审计。</param>
    /// <param name="Status">账号状态。</param>
    /// <param name="IsSystemAdmin">是否为系统管理员。</param>
    internal sealed record LockedUser(Guid UserId, string Email, string Status, bool IsSystemAdmin);

    /// <summary>以 <c>SELECT … FOR UPDATE</c> 锁住一个用户行；不存在时返回空。</summary>
    internal static async Task<LockedUser?> LockUserAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT BIN_TO_UUID(id), email, status, COALESCE(is_system_admin, FALSE)
            FROM auth_users WHERE id = UUID_TO_BIN(@user) FOR UPDATE;
            """, ("@user", userId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLockedUser(reader) : null;
    }

    /// <summary>从当前读取位置（列：id、email、status、is_system_admin）构造用户行。</summary>
    internal static LockedUser ReadLockedUser(MySqlDataReader reader)
        => new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));

    /// <summary>
    /// 在新连接与新事务内执行 <paramref name="body"/> 并提交；主体已自行回滚（无变化路径）时不再提交。
    /// 死锁（1213）或锁等待超时（1205）时整个事务已回滚（连接释放时回滚未提交的事务），重新执行，最多 <see cref="MaxDeadlockAttempts"/> 次。
    /// 主体抛出的其他异常原样抛出，未提交的改动随事务回滚。
    /// </summary>
    internal static async Task<T> InTransactionAsync<T>(MySqlDatabase database,
        Func<MySqlConnection, MySqlTransaction, Task<T>> body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = database.CreateConnection();
                await connection.OpenAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                var result = await body(connection, transaction);
                if (transaction.Connection is not null) await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (MySqlException exception) when (IsRetryable(exception) && attempt < MaxDeadlockAttempts)
            {
                // 整个事务已回滚，没有任何改动生效；重试不会重复写入。
            }
        }
    }

    /// <summary>构造带参数的命令；值为 null 时写入 DBNull。</summary>
    internal static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>执行一条写语句并返回匹配的行数（连接串未开启 UseAffectedRows，返回的是匹配行数；本模块的条件都保证匹配即改变）。</summary>
    internal static async Task<int> ExecuteAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>1213 死锁、1205 锁等待超时。</summary>
    internal static bool IsRetryable(MySqlException exception) => exception.Number is 1213 or 1205;

    /// <summary>登录频控迁移 045 未执行时的 503。</summary>
    internal static CollectorStoreException ThrottleNotMigrated()
        => new(LoginThrottleRules.SchemaNotMigratedCode, "登录频控所需迁移 045 尚未部署。", 503);

    /// <summary>用户不存在时的 404。</summary>
    internal static CollectorStoreException UserNotFound() => new("USER_NOT_FOUND", "用户不存在。", 404);

    /// <summary>目标账号不是 active 时的 409。</summary>
    internal static CollectorStoreException UserNotActive() => new("USER_NOT_ACTIVE", "该账号不是启用状态。", 409);

    /// <summary>DATETIME(6) 只保留微秒：写库前截断到微秒，写入值与返回给调用方的值一致。</summary>
    internal static DateTimeOffset Db(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % 10, TimeSpan.Zero);
    }

    /// <summary>作为 SQL 参数的 UTC DateTime（已截断到微秒）。</summary>
    internal static DateTime Param(DateTimeOffset value) => new(Db(value).UtcTicks, DateTimeKind.Utc);

    /// <summary>把库中读出的 UTC DATETIME 转为 <see cref="DateTimeOffset"/>。</summary>
    internal static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>读取可为空的 UTC DATETIME 列。</summary>
    internal static DateTimeOffset? Utc(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Utc(reader.GetDateTime(ordinal));
}
