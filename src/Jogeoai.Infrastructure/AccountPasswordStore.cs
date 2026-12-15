using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 已登录用户修改密码的显式 SQL 实现（依赖 045、073、084）。PBKDF2 与发信都不在事务内、也不在持有连接时执行。
/// <list type="bullet">
/// <item>频控：<c>auth_login_throttle</c> 的 scope = <c>pwd_change</c>、subject_hash = <see cref="PasswordChangeRules.SubjectHash"/>，
/// 规则复用 <see cref="LoginThrottleRules"/>，参数来自 <see cref="PasswordChangeThrottleOptions"/>；与登录计数互不影响。</item>
/// <item>乐观复核：事务内锁住用户行后，密码哈希必须与事务外校验时读到的值完全相同，否则 409 PASSWORD_CHANGED_CONCURRENTLY
/// （期间别的设备改了密码或用重置链接设置了新密码），不用已经失效的旧密码完成改密，也不吊销刚建立的会话。</item>
/// <item>加锁顺序（spec authorization §12）：auth_users → auth_sessions → auth_password_resets → auth_login_throttle。</item>
/// <item>日志：4206 PasswordChangedNotifyFailed（只记异常类型）、4207 PasswordChangeRejected（只记用户标识与原因）；
/// 不记录邮箱、密码或密码哈希。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="emailSender">「密码已修改」通知邮件。</param>
/// <param name="schema">迁移 084 探测。</param>
/// <param name="options">修改密码频控参数（Auth:PasswordChange）。</param>
/// <param name="timeProvider">应用时钟：频控时间与通知里的修改时间。</param>
/// <param name="logger">日志（可选）。</param>
public sealed class AccountPasswordStore(MySqlDatabase database, IPasswordResetEmailSender emailSender, IPasswordSelfServiceSchema schema,
    IOptions<PasswordChangeThrottleOptions> options, TimeProvider timeProvider, ILogger<AccountPasswordStore>? logger = null)
    : IAccountPasswordStore
{
    private static readonly EventId NotifyFailedEvent = new(4206, "PasswordChangedNotifyFailed");
    private static readonly EventId RejectedEvent = new(4207, "PasswordChangeRejected");

    /// <inheritdoc />
    public async Task<PasswordChangeResult> ChangeAsync(Guid userId, Guid sessionId, PasswordChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // 1. Checks that do not touch the database (no failure is counted for them).
        var newPassword = IdentityStore.ValidatePassword(request.NewPassword ?? string.Empty);
        var currentPassword = request.CurrentPassword ?? string.Empty;
        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
            throw new CollectorStoreException(PasswordChangeRules.PasswordUnchangedCode, "新密码不能与当前密码相同。", 400);
        if (currentPassword.Length is 0 or > 128) throw InvalidCurrentPassword();

        // 2. 084 must be in place: the pwd_change scope is rejected by the 045 CHECK otherwise.
        if (!await schema.IsMigratedAsync(cancellationToken))
            throw new CollectorStoreException(PasswordResetRules.SelfServiceSchemaNotMigratedCode, "修改密码所需迁移 084 尚未部署。", 503);

        var subject = PasswordChangeRules.SubjectHash(userId);
        try
        {
            // 3. Locked: refuse without looking at the password.
            var decision = await MySqlLoginThrottleStore.CheckScopeAsync(database, PasswordChangeRules.ThrottleScope, subject,
                timeProvider.GetUtcNow(), cancellationToken);
            if (!decision.IsAllowed)
            {
                LogRejected(userId, "locked");
                return PasswordChangeResult.Locked(decision.RetryAfterSeconds);
            }

            // 4. Unlocked read, then PBKDF2 outside any transaction and with the connection closed.
            string snapshotHash;
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync(cancellationToken);
                await using var read = Command(connection, null, "SELECT status, password_hash FROM auth_users WHERE id = UUID_TO_BIN(@user);",
                    ("@user", userId.ToString()));
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != Active) throw AuthenticationRequired();
                snapshotHash = reader.GetString(1);
            }
            // An account without a password (placeholder hash) runs the dummy PBKDF2, so its timing matches a wrong password.
            if (!IdentityStore.VerifyStoredPassword(currentPassword, snapshotHash, IdentityStore.VerifyPassword))
            {
                // Count even when the caller has gone away: a disconnect must not be a free guess.
                await MySqlLoginThrottleStore.RecordScopeFailureAsync(database, PasswordChangeRules.ThrottleScope, subject,
                    timeProvider.GetUtcNow(), options.Value.AsThrottleOptions(), CancellationToken.None);
                LogRejected(userId, "invalid_current_password");
                throw InvalidCurrentPassword();
            }

            // 5. New hash outside the transaction.
            var newHash = IdentityStore.HashPassword(newPassword);

            // 6. User row first; re-check the hash read in step 4 (optimistic lock), then sessions, reset links, the counter.
            var email = await InTransactionAsync(database, async (connection, transaction) =>
            {
                string status, currentHash, address;
                await using (var lockUser = Command(connection, transaction, """
                    SELECT status, password_hash, email FROM auth_users WHERE id = UUID_TO_BIN(@user) FOR UPDATE;
                    """, ("@user", userId.ToString())))
                await using (var reader = await lockUser.ExecuteReaderAsync(cancellationToken))
                {
                    if (!await reader.ReadAsync(cancellationToken)) throw AuthenticationRequired();
                    (status, currentHash, address) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                }
                if (status != Active) throw AuthenticationRequired();
                if (!string.Equals(currentHash, snapshotHash, StringComparison.Ordinal))
                {
                    LogRejected(userId, "changed_concurrently");
                    throw new CollectorStoreException(PasswordChangeRules.ChangedConcurrentlyCode,
                        "密码刚刚已被修改，请使用最新的密码重试。", 409);
                }

                var now = Param(timeProvider.GetUtcNow());
                await ExecuteAsync(connection, transaction,
                    "UPDATE auth_users SET password_hash = @password_hash, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@user);",
                    cancellationToken, ("@password_hash", newHash), ("@user", userId.ToString()));
                // Keep the current session; every other live session of this user is revoked.
                await ExecuteAsync(connection, transaction, RevokeActiveSessionsSql + " AND id <> UUID_TO_BIN(@session);", cancellationToken,
                    ("@user", userId.ToString()), ("@session", sessionId.ToString()));
                try
                {
                    await ExecuteAsync(connection, transaction, """
                        UPDATE auth_password_resets SET voided_at = @now
                        WHERE user_id = UUID_TO_BIN(@user) AND consumed_at IS NULL AND voided_at IS NULL;
                        """, cancellationToken, ("@now", now), ("@user", userId.ToString()));
                }
                catch (MySqlException exception) when (exception.Number == 1146)
                {
                    // 073 missing (only possible when the probe cached an earlier state): there are no links to void.
                }
                await ExecuteAsync(connection, transaction, ClearLoginThrottleSql, cancellationToken, ("@now", now),
                    ("@scope", PasswordChangeRules.ThrottleScope), ("@hash", subject));
                return address;
            }, cancellationToken);

            // 7. Notify after the commit, without the request's cancellation; a failure only logs the error type.
            try
            {
                await emailSender.SendPasswordChangedAsync(email, timeProvider.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(NotifyFailedEvent, "PasswordChangedNotifyFailed user={UserId} error={ErrorType}",
                    userId.ToString("D"), exception.GetType().Name);
            }
            return PasswordChangeResult.Success;
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            // auth_login_throttle (045) is a prerequisite of the current API; nothing was changed.
            throw ThrottleNotMigrated();
        }
    }

    private void LogRejected(Guid userId, string reason)
        => logger?.LogWarning(RejectedEvent, "PasswordChangeRejected user={UserId} reason={Reason}", userId.ToString("D"), reason);

    private static CollectorStoreException InvalidCurrentPassword()
        => new(PasswordChangeRules.InvalidCurrentPasswordCode, PasswordChangeRules.InvalidCurrentPasswordMessage, 400);

    private static CollectorStoreException AuthenticationRequired() => new("AUTHENTICATION_REQUIRED", "请先登录。", 401);
}
