using System.Runtime.ExceptionServices;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 密码重置（迁移 073 auth_password_resets；084 增加 origin 与自助申请）的显式 SQL 实现。库内只保存令牌的 SHA-256；令牌、链接、邮箱不进入日志与审计。
/// <list type="bullet">
/// <item>自助申请（<see cref="RequestSelfServiceAsync"/>，由 API 的后台队列调用）与管理员触发共用「登记 → 发送 → 标记送达」三段与 60 秒间隔；
/// 自助另有滚动 24 小时内 5 封已送达的上限、插入时写 origin = self、不写审计，每次处理写一条只含结果与用户标识的日志（4205）。</item>
/// <item>触发（<see cref="RequestAsync"/>）分三段，发邮件时不持有连接、事务或任何行锁：事务 1 登记一条未送达的行 → 发送 →
/// 事务 2 标记送达、作废该用户其他未使用的行并写审计；发送失败时尽力作废新行并抛出原错误，不写审计，此前的链接不受影响。
/// 事务 2 发现账号已不是 active 返回 409 USER_NOT_ACTIVE；账号仍是 active 但新行已被作废（用户用旧链接改了密码，或禁用后又启用）
/// 返回 409 <see cref="PasswordResetRules.SupersededCode"/>；两种情况都回滚、不写审计。尽力作废是单行自动提交语句，不先锁用户行，
/// 只持有这一行的锁，不会参与死锁。</item>
/// <item>确认（<see cref="ConfirmAsync"/>）：不读库的校验 → 不加锁地按令牌哈希查一次 → 事务外计算 PBKDF2 → 事务内先锁用户行、再锁重置行，
/// 复核后改密码、吊销会话、清除登录锁定、标记已使用并作废其他行。不写后台审计。</item>
/// <item>时间：重置行的各时间列、60 秒间隔与可用性判断都用注入的 <see cref="TimeProvider"/>；会话有效性沿用 UTC_TIMESTAMP(6)。</item>
/// <item>迁移 073 未执行（1146）：两个方法都抛出 503 <see cref="PasswordResetRules.SchemaNotMigratedCode"/>。确认时前置迁移 045
/// （登录频控）缺失则抛出 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED，事务整体回滚。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="emailSender">重置邮件发送。</param>
/// <param name="options">链接站点地址（Auth:PasswordReset:SiteUrl）。</param>
/// <param name="audit">后台审计写入（迁移 072）。</param>
/// <param name="timeProvider">应用时钟。</param>
/// <param name="logger">日志（可选）：只记录作废失败的异常类型。</param>
public sealed class PasswordResetStore(MySqlDatabase database, IPasswordResetEmailSender emailSender,
    IOptions<PasswordResetOptions> options, AdminAuditWriter audit, TimeProvider timeProvider,
    ILogger<PasswordResetStore>? logger = null) : IPasswordResetStore
{
    private static readonly EventId VoidFailedEvent = new(4204, "PasswordResetVoidFailed");
    private static readonly EventId SelfRequestEvent = new(4205, "PasswordResetSelfRequest");

    /// <inheritdoc />
    public async Task<AdminUserPasswordResetResult> RequestAsync(Guid userId, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var auditReason = AdminAuditReason.NormalizeOptional(reason);
        var token = IdentityStore.CreateToken();
        if (!options.Value.TryBuildLink(token, out var link))
            throw new CollectorStoreException(PasswordResetRules.NotConfiguredCode,
                "重置链接的站点地址（Auth:PasswordReset:SiteUrl）未配置或无效，请联系管理员。", 503);

        Issue issue;
        try
        {
            issue = await IssueAsync(userId, token, link, PasswordResetRules.OriginAdmin, emailSender.SendLinkAsync,
                (connection, transaction, expiresAt) => audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor,
                    AdminAuditActions.UserPasswordResetSend, AdminAuditTargetTypes.User, userId.ToString("D"), null, auditReason, null,
                    new UserPasswordResetSendAuditSummary(expiresAt)), CancellationToken.None), cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }

        return issue.Outcome switch
        {
            IssueOutcome.Delivered => new AdminUserPasswordResetResult(issue.ExpiresAt),
            IssueOutcome.UserMissing => throw UserNotFound(),
            IssueOutcome.Inactive or IssueOutcome.InactiveAfterSend => throw UserNotActive(),
            IssueOutcome.Interval => throw new CollectorStoreException(PasswordResetRules.RateLimitedCode,
                "同一用户 60 秒内只能发送一次重置链接，请稍后再试。", 429),
            IssueOutcome.SendFailed => Rethrow(issue.SendError!),
            // The account is active but the new row was voided in between (the user completed an older link, or the account was
            // disabled and enabled again): the new link stays unusable and the admin may resend at once.
            IssueOutcome.Superseded => throw new CollectorStoreException(PasswordResetRules.SupersededCode,
                "发送期间该用户的重置链接已失效（用户已用旧链接设置新密码，或账号状态发生过变化），刚发出的链接不可用，可以重新发送。", 409),
            _ => throw new InvalidOperationException($"Unexpected reset issue outcome {issue.Outcome}."),
        };
    }

    /// <inheritdoc />
    public async Task<PasswordResetSelfRequestOutcome> RequestSelfServiceAsync(string normalizedEmail,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(normalizedEmail);
        Guid? userId = null;
        PasswordResetSelfRequestOutcome outcome;
        string? errorType = null;
        try
        {
            outcome = await HandleSelfServiceAsync(normalizedEmail, id => userId = id, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MySqlException exception) when (exception.Number is 1146 or 1054 or 3819)
        {
            // 1146: 073 missing; 1054: the origin column (084) missing; 3819: the origin CHECK rejected 'self' (half-applied schema).
            outcome = PasswordResetSelfRequestOutcome.SchemaNotMigrated;
        }
        catch (Exception exception)
        {
            outcome = PasswordResetSelfRequestOutcome.Failed;
            errorType = exception.GetType().Name;
        }

        // Only the outcome, the user id and the error type: never the email, the token, its hash or the link.
        var level = outcome is PasswordResetSelfRequestOutcome.SendFailed or PasswordResetSelfRequestOutcome.NotConfigured
            or PasswordResetSelfRequestOutcome.SchemaNotMigrated or PasswordResetSelfRequestOutcome.Failed
            ? LogLevel.Warning : LogLevel.Information;
        logger?.Log(level, SelfRequestEvent, "PasswordResetSelfRequest outcome={Outcome} user={UserId} error={ErrorType}",
            outcome, userId?.ToString("D") ?? string.Empty, errorType ?? string.Empty);
        return outcome;
    }

    private async Task<PasswordResetSelfRequestOutcome> HandleSelfServiceAsync(string normalizedEmail, Action<Guid> foundUser,
        CancellationToken cancellationToken)
    {
        var token = IdentityStore.CreateToken();
        if (!options.Value.TryBuildLink(token, out var link)) return PasswordResetSelfRequestOutcome.NotConfigured;

        // 1. Unlocked lookup by the normalized email (the unique login key).
        Guid userId;
        await using (var connection = database.CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var lookup = Command(connection, null, "SELECT BIN_TO_UUID(id) FROM auth_users WHERE email = @email;",
                ("@email", normalizedEmail));
            if (await lookup.ExecuteScalarAsync(cancellationToken) is not string id) return PasswordResetSelfRequestOutcome.SkippedUnknown;
            userId = Guid.Parse(id);
        }
        foundUser(userId);

        var issue = await IssueAsync(userId, token, link, PasswordResetRules.OriginSelf, emailSender.SendSelfServiceLinkAsync, null,
            cancellationToken);
        return issue.Outcome switch
        {
            IssueOutcome.Delivered => PasswordResetSelfRequestOutcome.Sent,
            IssueOutcome.UserMissing => PasswordResetSelfRequestOutcome.SkippedUnknown,
            IssueOutcome.Inactive => PasswordResetSelfRequestOutcome.SkippedInactive,
            IssueOutcome.Interval => PasswordResetSelfRequestOutcome.SkippedInterval,
            IssueOutcome.DailyCap => PasswordResetSelfRequestOutcome.SkippedDailyCap,
            IssueOutcome.SendFailed => PasswordResetSelfRequestOutcome.SendFailed,
            IssueOutcome.InactiveAfterSend or IssueOutcome.Superseded => PasswordResetSelfRequestOutcome.Superseded,
            _ => throw new InvalidOperationException($"Unexpected reset issue outcome {issue.Outcome}."),
        };
    }

    /// <summary>
    /// 管理员发起与自助申请共用的「登记 → 发送 → 标记送达」三段。发邮件时不持有连接、事务或任何行锁。
    /// <list type="number">
    /// <item>事务 1：锁用户行 → 读 60 秒内未作废的行（不分来源）→ 状态不是 active / 间隔未到 / （仅自助）滚动 24 小时内已送达 5 封自助邮件
    /// 时不登记；否则插入一条未送达的行。管理员来源的 INSERT 不写 origin 列（走默认值 admin），迁移 084 执行前照常工作。</item>
    /// <item>发送；失败时尽力作废新行并带回原异常。</item>
    /// <item>事务 2（不再响应取消）：锁用户行 → 标记送达 → 作废该用户其他未使用的行 → （仅管理员）写审计。</item>
    /// </list>
    /// 缺表等 MySQL 异常原样抛出，由调用方映射。
    /// </summary>
    private async Task<Issue> IssueAsync(Guid userId, string token, string link, string origin,
        Func<string, string, DateTimeOffset, CancellationToken, Task> send,
        Func<MySqlConnection, MySqlTransaction, DateTimeOffset, Task>? appendAudit, CancellationToken cancellationToken)
    {
        var self = origin == PasswordResetRules.OriginSelf;
        var tokenHash = IdentityStore.TokenHash(token);
        var resetId = Guid.NewGuid();
        var createdAt = Db(timeProvider.GetUtcNow());
        var expiresAt = createdAt + PasswordResetRules.LinkLifetime;

        // 1. Register an undelivered (unusable) row under the user row lock; concurrent triggers serialize on that lock.
        var (registered, email) = await InTransactionAsync<(IssueOutcome, string?)>(database, async (connection, transaction) =>
        {
            var user = await LockUserAsync(connection, transaction, userId, cancellationToken);
            if (user is null) return (IssueOutcome.UserMissing, (string?)null);
            // Read before judging the status so that a missing 073 table answers 503 for any existing user.
            // The first consistent read of this transaction happens after the user lock, so it sees a concurrent trigger's row.
            bool recent;
            await using (var check = Command(connection, transaction, """
                SELECT EXISTS (SELECT 1 FROM auth_password_resets
                    WHERE user_id = UUID_TO_BIN(@user) AND voided_at IS NULL AND created_at > @since);
                """, ("@user", userId.ToString()), ("@since", Param(createdAt - PasswordResetRules.MinInterval))))
                recent = Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) != 0;
            if (user.Status != Active) return (IssueOutcome.Inactive, null);
            if (recent) return (IssueOutcome.Interval, null);
            if (self)
            {
                long delivered;
                await using (var count = Command(connection, transaction, """
                    SELECT COUNT(*) FROM auth_password_resets
                    WHERE user_id = UUID_TO_BIN(@user) AND origin = @origin AND delivered_at IS NOT NULL AND created_at > @since;
                    """, ("@user", userId.ToString()), ("@origin", PasswordResetRules.OriginSelf),
                    ("@since", Param(PasswordResetRules.SelfDailyWindowStart(createdAt)))))
                    delivered = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
                if (PasswordResetRules.SelfDailyCapReached(delivered)) return (IssueOutcome.DailyCap, null);
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO auth_password_resets (id, user_id, token_hash, created_at, expires_at, origin)
                    VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @token_hash, @created_at, @expires_at, @origin);
                    """, cancellationToken, ("@id", resetId.ToString()), ("@user", userId.ToString()), ("@token_hash", tokenHash),
                    ("@created_at", Param(createdAt)), ("@expires_at", Param(expiresAt)), ("@origin", PasswordResetRules.OriginSelf));
            }
            else
            {
                // The administrator path never names the origin column (default 'admin'), so it keeps working before 084 is applied.
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO auth_password_resets (id, user_id, token_hash, created_at, expires_at)
                    VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @token_hash, @created_at, @expires_at);
                    """, cancellationToken, ("@id", resetId.ToString()), ("@user", userId.ToString()), ("@token_hash", tokenHash),
                    ("@created_at", Param(createdAt)), ("@expires_at", Param(expiresAt)));
            }
            return (IssueOutcome.Delivered, user.Email);
        }, cancellationToken);
        if (registered != IssueOutcome.Delivered) return new Issue(registered, expiresAt, null);

        // 2. Send without holding any connection, transaction or lock (SMTP may take up to 20 s).
        try
        {
            await send(email!, link, expiresAt, cancellationToken);
        }
        catch (Exception exception)
        {
            // The new row never becomes usable; voided rows do not count towards the 60 s interval nor the daily cap.
            await VoidUndeliveredQuietlyAsync(resetId);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return new Issue(IssueOutcome.SendFailed, expiresAt, ExceptionDispatchInfo.Capture(exception));
        }

        // 3. The mail is out: finish even if the caller has gone away, otherwise the link it carries could never be used.
        var finished = await InTransactionAsync(database, async (connection, transaction) =>
        {
            var user = await LockUserAsync(connection, transaction, userId, CancellationToken.None);
            if (user is null) return IssueOutcome.UserMissing;
            // Disabling voids the undelivered row as well, so the update below would match nothing; say so explicitly.
            if (user.Status != Active) return IssueOutcome.InactiveAfterSend;
            var deliveredAt = Param(timeProvider.GetUtcNow());
            var marked = await ExecuteAsync(connection, transaction, """
                UPDATE auth_password_resets SET delivered_at = @now
                WHERE id = UUID_TO_BIN(@id) AND delivered_at IS NULL AND voided_at IS NULL;
                """, CancellationToken.None, ("@now", deliveredAt), ("@id", resetId.ToString()));
            if (marked == 0) return IssueOutcome.Superseded;
            await ExecuteAsync(connection, transaction, """
                UPDATE auth_password_resets SET voided_at = @now
                WHERE user_id = UUID_TO_BIN(@user) AND id <> UUID_TO_BIN(@id) AND consumed_at IS NULL AND voided_at IS NULL;
                """, CancellationToken.None, ("@now", deliveredAt), ("@user", userId.ToString()), ("@id", resetId.ToString()));
            if (appendAudit is not null) await appendAudit(connection, transaction, expiresAt);
            return IssueOutcome.Delivered;
        }, CancellationToken.None);
        return new Issue(finished, expiresAt, null);
    }

    private static AdminUserPasswordResetResult Rethrow(ExceptionDispatchInfo error)
    {
        error.Throw();
        throw new InvalidOperationException("unreachable");
    }

    private enum IssueOutcome { Delivered, UserMissing, Inactive, Interval, DailyCap, SendFailed, InactiveAfterSend, Superseded }

    private sealed record Issue(IssueOutcome Outcome, DateTimeOffset ExpiresAt, ExceptionDispatchInfo? SendError);

    /// <inheritdoc />
    public async Task ConfirmAsync(PasswordResetConfirmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // 1. Checks that do not touch the database; the token has not been looked at, so it stays usable.
        var token = request.Token;
        if (string.IsNullOrEmpty(token) || token.Length > PasswordResetRules.MaxTokenLength) throw TokenInvalid();
        var password = IdentityStore.ValidatePassword(request.NewPassword ?? string.Empty);
        var tokenHash = IdentityStore.TokenHash(token);

        try
        {
            // 2. One unlocked lookup by the unique token hash (a hash comparison, no byte-by-byte timing on the token).
            Guid resetId, userId;
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync(cancellationToken);
                await using var lookup = Command(connection, null, """
                    SELECT BIN_TO_UUID(id), BIN_TO_UUID(user_id) FROM auth_password_resets
                    WHERE token_hash = @token_hash AND delivered_at IS NOT NULL AND consumed_at IS NULL AND voided_at IS NULL
                      AND expires_at > @now;
                    """, ("@token_hash", tokenHash), ("@now", Param(timeProvider.GetUtcNow())));
                await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) throw TokenInvalid();
                resetId = Guid.Parse(reader.GetString(0));
                userId = Guid.Parse(reader.GetString(1));
            }

            // 3. PBKDF2 only after the token was found, and never while holding a row lock.
            var passwordHash = IdentityStore.HashPassword(password);

            // 4. User row first, then the reset row (design §5.2 lock order); re-check both on the latest committed values.
            await InTransactionAsync(database, async (connection, transaction) =>
            {
                var user = await LockUserAsync(connection, transaction, userId, cancellationToken);
                var now = Db(timeProvider.GetUtcNow());
                bool usable;
                await using (var read = Command(connection, transaction, """
                    SELECT delivered_at, consumed_at, voided_at, expires_at FROM auth_password_resets
                    WHERE id = UUID_TO_BIN(@id) AND user_id = UUID_TO_BIN(@user) FOR UPDATE;
                    """, ("@id", resetId.ToString()), ("@user", userId.ToString())))
                await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
                    usable = await reader.ReadAsync(cancellationToken)
                        && PasswordResetRules.IsUsable(Utc(reader, 0), Utc(reader, 1), Utc(reader, 2), Utc(reader.GetDateTime(3)), now);
                if (user is null || user.Status != Active || !usable) throw TokenInvalid();

                await ExecuteAsync(connection, transaction,
                    "UPDATE auth_users SET password_hash = @password_hash, updated_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@user);",
                    cancellationToken, ("@password_hash", passwordHash), ("@user", userId.ToString()));
                await ExecuteAsync(connection, transaction, RevokeActiveSessionsSql + ";", cancellationToken, ("@user", userId.ToString()));
                try
                {
                    await ExecuteAsync(connection, transaction, ClearLoginThrottleSql, cancellationToken, ("@now", Param(now)),
                        ("@scope", LoginThrottleRules.AccountScope), ("@hash", LoginThrottleRules.AccountSubjectHash(user.Email)));
                }
                catch (MySqlException exception) when (exception.Number == 1146)
                {
                    // 045 is a prerequisite of the current API (login fails closed without it); report that table, not 073.
                    throw ThrottleNotMigrated();
                }
                await ExecuteAsync(connection, transaction,
                    "UPDATE auth_password_resets SET consumed_at = @now WHERE id = UUID_TO_BIN(@id);",
                    cancellationToken, ("@now", Param(now)), ("@id", resetId.ToString()));
                await ExecuteAsync(connection, transaction, """
                    UPDATE auth_password_resets SET voided_at = @now
                    WHERE user_id = UUID_TO_BIN(@user) AND id <> UUID_TO_BIN(@id) AND consumed_at IS NULL AND voided_at IS NULL;
                    """, cancellationToken, ("@now", Param(now)), ("@user", userId.ToString()), ("@id", resetId.ToString()));
                return true;
            }, cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
    }

    /// <summary>尽力作废一条尚未送达的新行（用 <see cref="CancellationToken.None"/>）；失败只记异常类型，不掩盖原错误。</summary>
    private async Task VoidUndeliveredQuietlyAsync(Guid resetId)
    {
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(CancellationToken.None);
            await ExecuteAsync(connection, null, """
                UPDATE auth_password_resets SET voided_at = @now
                WHERE id = UUID_TO_BIN(@id) AND delivered_at IS NULL AND voided_at IS NULL;
                """, CancellationToken.None, ("@now", Param(timeProvider.GetUtcNow())), ("@id", resetId.ToString()));
        }
        catch (Exception exception)
        {
            // The row stays undelivered and therefore unusable; it only delays the next trigger until 60 s have passed.
            logger?.LogWarning(VoidFailedEvent, "PasswordResetVoidFailed error={ErrorType}", exception.GetType().Name);
        }
    }

    private static CollectorStoreException TokenInvalid()
        => new(PasswordResetRules.TokenInvalidCode, PasswordResetRules.TokenInvalidMessage, 400);

    private static CollectorStoreException SchemaNotMigrated()
        => new(PasswordResetRules.SchemaNotMigratedCode, "密码重置所需迁移 073 尚未部署。", 503);
}
