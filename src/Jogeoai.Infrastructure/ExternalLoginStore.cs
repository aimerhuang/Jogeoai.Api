using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 谷歌登录的显式 SQL 实现（迁移 085，design §5 / §6）：授权流程行、回调后的账号匹配、解绑与绑定状态。不做任何 HTTP 调用。
/// <list type="bullet">
/// <item>流程行：只存 state / nonce / 浏览器绑定值的 SHA-256 与 PKCE code_verifier；取出时用一条条件 UPDATE 标记已使用，保证只能用一次；
/// 浏览器绑定值不符时不消耗该流程。</item>
/// <item>账号匹配在一个事务里完成，规则在 <see cref="ExternalLoginRules.Decide"/>。加锁顺序沿用 spec authorization §12：先 auth_users，
/// 再 auth_external_identities，最后 auth_sessions。新建账号与邮箱注册共用 <see cref="IdentityStore.CreateAccountAsync"/>（占位密码）。
/// 同一个谷歌账号两次回调同时新建时由唯一键（1062）或死锁（1213）兜底，回滚后整体重来一次。事务是 REPEATABLE READ：判定之后要读的
/// 成员关系与绑定都用加锁读（FOR SHARE / FOR UPDATE），看到并发回调刚提交的数据，而不是事务第一次读取时的快照。</item>
/// <item>绑定 / 解绑通知在提交之后发送，失败只记 4213（异常类型）。日志只有用户标识与原因：不记邮箱、谷歌 sub、令牌或任何哈希。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="emailSender">绑定 / 解绑通知。</param>
/// <param name="timeProvider">应用时钟：流程行的时间与通知里的时间。</param>
/// <param name="logger">日志（可选）。</param>
public sealed class ExternalLoginStore(MySqlDatabase database, IExternalIdentityEmailSender emailSender, TimeProvider timeProvider,
    ILogger<ExternalLoginStore>? logger = null) : IExternalLoginStore
{
    private static readonly EventId LinkedEvent = new(4211, "ExternalIdentityLinked");
    private static readonly EventId UnlinkedEvent = new(4212, "ExternalIdentityUnlinked");
    private static readonly EventId NotifyFailedEvent = new(4213, "ExternalIdentityNotifyFailed");

    /// <summary>过期多久之后的流程行会在发起授权时被顺手删除。</summary>
    internal static readonly TimeSpan CleanupAge = TimeSpan.FromDays(1);

    /// <summary>每次顺手删除的最大行数。</summary>
    internal const int CleanupBatch = 200;

    private const int MaxEmailLength = 320;
    private const int MaxSubjectLength = 255;
    private const int MaxFlowValueLength = 128;

    /// <inheritdoc />
    public async Task<OAuthFlowStart> StartFlowAsync(OAuthFlowRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Intent == ExternalLoginIntent.Link && request.UserId is null)
            throw new ArgumentException("A link flow needs the user.", nameof(request));
        var state = ExternalLoginRules.RandomToken();
        var nonce = ExternalLoginRules.RandomToken();
        var verifier = ExternalLoginRules.RandomToken();
        var browser = ExternalLoginRules.RandomToken();
        var now = Db(timeProvider.GetUtcNow());
        var expiresAt = now + ExternalLoginRules.FlowLifetime;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            if (request.Intent == ExternalLoginIntent.Link && (await ReadLinkAsync(connection, request.UserId!.Value, cancellationToken, throwOnMissing: true)).Linked)
                throw new CollectorStoreException(ExternalLoginCodes.AlreadyLinked, "当前账号已经绑定了谷歌账号。", 409);
            await ExecuteAsync(connection, null, "DELETE FROM auth_oauth_flows WHERE expires_at < @cutoff LIMIT @batch;", cancellationToken,
                ("@cutoff", Param(now - CleanupAge)), ("@batch", CleanupBatch));
            await ExecuteAsync(connection, null, """
                INSERT INTO auth_oauth_flows (id, state_hash, browser_hash, provider, intent, user_id, nonce_hash, code_verifier, redirect_uri,
                    return_to, invite_code, client_ip, created_at, expires_at)
                VALUES (UUID_TO_BIN(@id), @state_hash, @browser_hash, @provider, @intent, UUID_TO_BIN(@user), @nonce_hash, @verifier, @redirect,
                    @return_to, @invite, @ip, @now, @expires);
                """, cancellationToken, ("@id", Guid.NewGuid().ToString()), ("@state_hash", ExternalLoginRules.Sha256Hex(state)),
                ("@browser_hash", ExternalLoginRules.Sha256Hex(browser)), ("@provider", ExternalLoginRules.GoogleProvider),
                ("@intent", IntentText(request.Intent)), ("@user", request.UserId?.ToString()), ("@nonce_hash", ExternalLoginRules.Sha256Hex(nonce)),
                ("@verifier", verifier), ("@redirect", request.RedirectUri), ("@return_to", request.ReturnTo),
                ("@invite", ExternalLoginRules.TruncateInviteCode(request.InviteCode)), ("@ip", Truncate(request.ClientIp, 64)),
                ("@now", Param(now)), ("@expires", Param(expiresAt)));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
        return new OAuthFlowStart(state, nonce, ExternalLoginRules.CodeChallenge(verifier), browser, expiresAt);
    }

    /// <inheritdoc />
    public async Task<OAuthFlow?> ConsumeFlowAsync(string state, string? browserBinding, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(state) || state.Length > MaxFlowValueLength || string.IsNullOrEmpty(browserBinding)
            || browserBinding.Length > MaxFlowValueLength) return null;
        var stateHash = ExternalLoginRules.Sha256Hex(state);
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            // One conditional UPDATE: of two concurrent callbacks with the same state exactly one matches; a wrong browser does not consume it.
            var consumed = await ExecuteAsync(connection, null, """
                UPDATE auth_oauth_flows SET consumed_at = @now
                WHERE state_hash = @state_hash AND browser_hash = @browser_hash AND consumed_at IS NULL AND expires_at > @now;
                """, cancellationToken, ("@now", Param(timeProvider.GetUtcNow())), ("@state_hash", stateHash),
                ("@browser_hash", ExternalLoginRules.Sha256Hex(browserBinding)));
            if (consumed == 0) return null;
            await using var read = Command(connection, null, """
                SELECT BIN_TO_UUID(id), intent, BIN_TO_UUID(user_id), nonce_hash, code_verifier, redirect_uri, return_to, invite_code
                FROM auth_oauth_flows WHERE state_hash = @state_hash;
                """, ("@state_hash", stateHash));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
            return new OAuthFlow(Guid.Parse(reader.GetString(0)),
                reader.GetString(1) == "link" ? ExternalLoginIntent.Link : ExternalLoginIntent.Login,
                Text(2) is { } user ? Guid.Parse(user) : null, reader.GetString(3), reader.GetString(4), reader.GetString(5), Text(6), Text(7));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
    }

    /// <inheritdoc />
    public async Task<ExternalLoginResult> CompleteAsync(OAuthFlow flow, GoogleIdentityClaims claims, Guid? sessionUserId,
        SessionMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(metadata);
        if (string.IsNullOrEmpty(claims.Subject) || claims.Subject.Length > MaxSubjectLength)
            return Rejected(ExternalLoginCodes.Failed);
        if (flow.Intent == ExternalLoginIntent.Link && (flow.UserId is null || sessionUserId != flow.UserId))
            return Rejected(ExternalLoginCodes.Expired);

        Outcome outcome;
        try
        {
            outcome = await WithOneRestartAsync(() => InTransactionAsync(database, (connection, transaction) => flow.Intent == ExternalLoginIntent.Link
                ? LinkAsync(connection, transaction, flow, claims, sessionUserId, cancellationToken)
                : LoginAsync(connection, transaction, flow, claims, metadata, cancellationToken), cancellationToken), cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }

        if (outcome.Notify is { } notify)
        {
            logger?.LogInformation(LinkedEvent, "ExternalIdentityLinked user={UserId}", notify.UserId.ToString("D"));
            await NotifyAsync(() => emailSender.SendGoogleLinkedAsync(notify.Email, timeProvider.GetUtcNow(), CancellationToken.None));
        }
        return outcome.Result;
    }

    /// <inheritdoc />
    public async Task UnlinkAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        string email;
        try
        {
            email = await InTransactionAsync(database, async (connection, transaction) =>
            {
                var user = await LockUserByIdAsync(connection, transaction, userId, cancellationToken);
                if (user is null || user.Status != Active)
                    throw new CollectorStoreException("AUTHENTICATION_REQUIRED", "请先登录。", 401);
                bool linked;
                await using (var command = Command(connection, transaction, """
                    SELECT 1 FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider FOR UPDATE;
                    """, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider)))
                    linked = await command.ExecuteScalarAsync(cancellationToken) is not null;
                if (!linked) throw new CollectorStoreException(ExternalLoginCodes.NotLinked, "当前账号没有绑定谷歌账号。", 404);
                if (!ExternalLoginRules.HasPassword(user.PasswordHash))
                    throw new CollectorStoreException(ExternalLoginCodes.UnlinkRequiresPassword,
                        "账号还没有设置密码，解绑后将无法登录。请先通过「忘记密码」设置密码，再解绑谷歌账号。", 409);
                await ExecuteAsync(connection, transaction,
                    "DELETE FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider;",
                    cancellationToken, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider));
                return user.Email;
            }, cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
        logger?.LogInformation(UnlinkedEvent, "ExternalIdentityUnlinked user={UserId}", userId.ToString("D"));
        await NotifyAsync(() => emailSender.SendGoogleUnlinkedAsync(email, timeProvider.GetUtcNow(), CancellationToken.None));
    }

    /// <inheritdoc />
    public async Task<GoogleLinkView> GetLinkAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadLinkAsync(connection, userId, cancellationToken);
    }

    /// <summary>在调用方已打开的连接上读取用户的谷歌绑定（邮箱脱敏）；085 未执行（1146）时为未绑定。</summary>
    internal static Task<GoogleLinkView> ReadLinkAsync(MySqlConnection connection, Guid userId, CancellationToken cancellationToken)
        => ReadLinkAsync(connection, userId, cancellationToken, throwOnMissing: false);

    private static async Task<GoogleLinkView> ReadLinkAsync(MySqlConnection connection, Guid userId, CancellationToken cancellationToken,
        bool throwOnMissing)
    {
        try
        {
            await using var command = Command(connection, null, """
                SELECT email FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider;
                """, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return GoogleLinkView.NotLinked;
            return new GoogleLinkView(true, ExternalLoginRules.MaskEmail(reader.IsDBNull(0) ? null : reader.GetString(0)));
        }
        catch (MySqlException exception) when (exception.Number == 1146 && !throwOnMissing)
        {
            return GoogleLinkView.NotLinked;
        }
    }

    // ---- intent = login ----

    private async Task<Outcome> LoginAsync(MySqlConnection connection, MySqlTransaction transaction, OAuthFlow flow, GoogleIdentityClaims claims,
        SessionMetadata metadata, CancellationToken cancellationToken)
    {
        var subject = claims.Subject;
        var email = TryNormalizeEmail(claims.Email);

        // 1. Who owns this Google account? A plain read first, so that the user row can be locked before the identity row.
        ExternalAccountState? linked = null;
        LockedAccount? account = null;
        if (await ReadOwnerAsync(connection, transaction, subject, forUpdate: false, cancellationToken) is { } owner)
        {
            account = await LockUserByIdAsync(connection, transaction, owner, cancellationToken);
            // Re-read under lock: an unlink / relink in between restarts the whole transaction.
            if (account is null || await ReadOwnerAsync(connection, transaction, subject, forUpdate: true, cancellationToken) != owner)
                throw new RestartException();
            linked = new ExternalAccountState(account.UserId, account.Status, account.IsSystemAdmin, subject);
        }

        // 2. Not linked: the verified email decides (locks the user row by its unique email, or the gap where it would be).
        ExternalAccountState? byEmail = null;
        if (linked is null && claims.EmailVerified && email is not null)
        {
            account = await LockUserByEmailAsync(connection, transaction, email, cancellationToken);
            if (account is not null)
                byEmail = new ExternalAccountState(account.UserId, account.Status, account.IsSystemAdmin,
                    await ReadLinkedSubjectAsync(connection, transaction, account.UserId, cancellationToken));
        }

        var decision = ExternalLoginRules.Decide(new ExternalLoginFacts(ExternalLoginIntent.Login, subject, claims.EmailVerified,
            email is not null, linked, byEmail));
        var now = Param(timeProvider.GetUtcNow());
        switch (decision.Action)
        {
            case ExternalLoginAction.SignIn:
            {
                var memberships = await IdentityStore.LoadMembershipsAsync(connection, transaction, account!.UserId, cancellationToken,
                    forShare: true);
                if (memberships.Count == 0) return await RejectAsync(transaction, ExternalLoginCodes.AccountUnavailable);
                await ExecuteAsync(connection, transaction, """
                    UPDATE auth_external_identities SET last_login_at = @now WHERE provider = @provider AND subject = @subject;
                    """, cancellationToken, ("@now", now), ("@provider", ExternalLoginRules.GoogleProvider), ("@subject", subject));
                var session = await IdentityStore.CreateSessionAsync(connection, transaction, account.UserId, metadata, cancellationToken);
                var google = await ReadLinkInTransactionAsync(connection, transaction, account.UserId, cancellationToken);
                return new Outcome(new ExternalLoginResult(ExternalLoginAction.SignIn, null,
                    Session(session, account, memberships, google), account.UserId), null);
            }
            case ExternalLoginAction.LinkAndSignIn:
            {
                var memberships = await IdentityStore.LoadMembershipsAsync(connection, transaction, account!.UserId, cancellationToken,
                    forShare: true);
                if (memberships.Count == 0) return await RejectAsync(transaction, ExternalLoginCodes.AccountUnavailable);
                await ExecuteAsync(connection, transaction, """
                    UPDATE auth_users SET email_verified_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@user) AND email_verified_at IS NULL;
                    """, cancellationToken, ("@user", account.UserId.ToString()));
                await InsertIdentityAsync(connection, transaction, account.UserId, subject, email, now, lastLoginAt: now, cancellationToken);
                var session = await IdentityStore.CreateSessionAsync(connection, transaction, account.UserId, metadata, cancellationToken);
                return new Outcome(new ExternalLoginResult(ExternalLoginAction.LinkAndSignIn, null,
                        Session(session, account, memberships, new GoogleLinkView(true, ExternalLoginRules.MaskEmail(email))), account.UserId),
                    new Notification(account.UserId, account.Email));
            }
            case ExternalLoginAction.CreateAndSignIn:
            {
                var displayName = ExternalLoginRules.DisplayName(claims.Name, email!);
                var (userId, tenantId) = await IdentityStore.CreateAccountAsync(connection, transaction, email!,
                    ExternalLoginRules.PlaceholderPasswordHash, displayName, flow.InviteCode, metadata.IpAddress, cancellationToken);
                await InsertIdentityAsync(connection, transaction, userId, subject, email, now, lastLoginAt: now, cancellationToken);
                var session = await IdentityStore.CreateSessionAsync(connection, transaction, userId, metadata, cancellationToken);
                var created = new LockedAccount(userId, email!, displayName, Active, false, ExternalLoginRules.PlaceholderPasswordHash);
                return new Outcome(new ExternalLoginResult(ExternalLoginAction.CreateAndSignIn, null,
                    Session(session, created, [new TenantMembershipView(tenantId, displayName, "owner", "active")],
                        new GoogleLinkView(true, ExternalLoginRules.MaskEmail(email))), userId), null);
            }
            default:
                return await RejectAsync(transaction, decision.ErrorCode!);
        }
    }

    // ---- intent = link ----

    private async Task<Outcome> LinkAsync(MySqlConnection connection, MySqlTransaction transaction, OAuthFlow flow, GoogleIdentityClaims claims,
        Guid? sessionUserId, CancellationToken cancellationToken)
    {
        var userId = flow.UserId!.Value;
        var account = await LockUserByIdAsync(connection, transaction, userId, cancellationToken);
        ExternalAccountState? current = account is null ? null
            : new ExternalAccountState(account.UserId, account.Status, account.IsSystemAdmin,
                await ReadLinkedSubjectAsync(connection, transaction, account.UserId, cancellationToken));
        ExternalAccountState? owner = await ReadOwnerAsync(connection, transaction, claims.Subject, forUpdate: true, cancellationToken) is { } ownerId
            ? new ExternalAccountState(ownerId, Active, false, claims.Subject)
            : null;
        var decision = ExternalLoginRules.Decide(new ExternalLoginFacts(ExternalLoginIntent.Link, claims.Subject, claims.EmailVerified,
            claims.Email is not null, owner, null, flow.UserId, sessionUserId, current));
        if (decision.Action != ExternalLoginAction.Link) return await RejectAsync(transaction, decision.ErrorCode!);

        // The Google email may differ from the login email and need not be verified (the signed-in user started the link).
        var googleEmail = TryNormalizeEmail(claims.Email) ?? Truncate(claims.Email?.Trim(), MaxEmailLength);
        await InsertIdentityAsync(connection, transaction, userId, claims.Subject, googleEmail, Param(timeProvider.GetUtcNow()), lastLoginAt: null,
            cancellationToken);
        return new Outcome(new ExternalLoginResult(ExternalLoginAction.Link, null, null, userId), new Notification(userId, account!.Email));
    }

    // ---- helpers ----

    /// <summary>
    /// 唯一键冲突（1062，例如同一谷歌账号的两次回调同时新建账号或绑定）或流程中途绑定关系变化时，整个事务已回滚，按第 1 步重来一次；
    /// 第二次仍冲突则拒绝为 GOOGLE_LOGIN_FAILED（没有任何改动提交）。死锁与锁等待超时由 <see cref="UserAccountSql.InTransactionAsync{T}"/> 自己重试。
    /// </summary>
    private static async Task<Outcome> WithOneRestartAsync(Func<Task<Outcome>> attempt, CancellationToken cancellationToken)
    {
        try
        {
            return await attempt();
        }
        catch (Exception exception) when (exception is RestartException || exception is MySqlException { Number: 1062 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await attempt();
            }
            catch (Exception second) when (second is RestartException || second is MySqlException { Number: 1062 })
            {
                // Still conflicting after one restart: nothing was committed; the caller lands on GOOGLE_LOGIN_FAILED.
                return new Outcome(Rejected(ExternalLoginCodes.Failed), null);
            }
        }
    }

    private static async Task<Outcome> RejectAsync(MySqlTransaction transaction, string code)
    {
        // Nothing was written; release the locks at once.
        await transaction.RollbackAsync(CancellationToken.None);
        return new Outcome(Rejected(code), null);
    }

    private static ExternalLoginResult Rejected(string code) => new(ExternalLoginAction.Reject, code, null, null);

    private static AuthSessionView Session((string Token, DateTimeOffset ExpiresAt) session, LockedAccount account,
        IReadOnlyList<TenantMembershipView> memberships, GoogleLinkView google)
        => new(session.Token, session.ExpiresAt, new AuthUserView(account.UserId, account.Email, account.DisplayName, account.Status, memberships,
            account.IsSystemAdmin, ExternalLoginRules.HasPassword(account.PasswordHash), google));

    private async Task NotifyAsync(Func<Task> send)
    {
        try
        {
            await send();
        }
        catch (Exception exception)
        {
            logger?.LogWarning(NotifyFailedEvent, "ExternalIdentityNotifyFailed error={ErrorType}", exception.GetType().Name);
        }
    }

    private static async Task<Guid?> ReadOwnerAsync(MySqlConnection connection, MySqlTransaction transaction, string subject, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT BIN_TO_UUID(user_id) FROM auth_external_identities WHERE provider = @provider AND subject = @subject{(forUpdate ? " FOR UPDATE" : "")};
            """, ("@provider", ExternalLoginRules.GoogleProvider), ("@subject", subject));
        return await command.ExecuteScalarAsync(cancellationToken) is string text ? Guid.Parse(text) : null;
    }

    private static async Task<string?> ReadLinkedSubjectAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT subject FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider FOR UPDATE;
            """, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider));
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<GoogleLinkView> ReadLinkInTransactionAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, """
            SELECT email FROM auth_external_identities WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider FOR SHARE;
            """, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null ? GoogleLinkView.NotLinked : new GoogleLinkView(true, ExternalLoginRules.MaskEmail(value as string));
    }

    private static Task InsertIdentityAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId, string subject, string? email,
        DateTime linkedAt, DateTime? lastLoginAt, CancellationToken cancellationToken)
        => ExecuteAsync(connection, transaction, """
            INSERT INTO auth_external_identities (id, user_id, provider, subject, email, linked_at, last_login_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @provider, @subject, @email, @linked_at, @last_login_at);
            """, cancellationToken, ("@id", Guid.NewGuid().ToString()), ("@user", userId.ToString()),
            ("@provider", ExternalLoginRules.GoogleProvider), ("@subject", subject), ("@email", Truncate(email, MaxEmailLength)),
            ("@linked_at", linkedAt), ("@last_login_at", lastLoginAt));

    private const string LockColumns = "BIN_TO_UUID(id), email, display_name, status, COALESCE(is_system_admin, FALSE), password_hash";

    private static async Task<LockedAccount?> LockUserByIdAsync(MySqlConnection connection, MySqlTransaction transaction, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            $"SELECT {LockColumns} FROM auth_users WHERE id = UUID_TO_BIN(@user) FOR UPDATE;", ("@user", userId.ToString()));
        return await ReadAccountAsync(command, cancellationToken);
    }

    private static async Task<LockedAccount?> LockUserByEmailAsync(MySqlConnection connection, MySqlTransaction transaction, string email,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"SELECT {LockColumns} FROM auth_users WHERE email = @email FOR UPDATE;",
            ("@email", email));
        return await ReadAccountAsync(command, cancellationToken);
    }

    private static async Task<LockedAccount?> ReadAccountAsync(MySqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new LockedAccount(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3), reader.GetBoolean(4), reader.GetString(5));
    }

    private static string? TryNormalizeEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        try { return IdentityStore.NormalizeEmail(email); }
        catch (CollectorStoreException) { return null; }
    }

    private static string IntentText(ExternalLoginIntent intent) => intent == ExternalLoginIntent.Link ? "link" : "login";

    private static string? Truncate(string? value, int length)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= length ? value.Trim() : value.Trim()[..length];

    private static CollectorStoreException SchemaNotMigrated()
        => new(ExternalLoginCodes.SchemaNotMigrated, "谷歌登录所需迁移 085 尚未部署。", 503);

    /// <summary>加锁读到的用户行；密码哈希只用于判断是否有密码，不得写日志。</summary>
    private sealed record LockedAccount(Guid UserId, string Email, string? DisplayName, string Status, bool IsSystemAdmin, string PasswordHash)
    {
        public override string ToString() => $"LockedAccount {{ UserId = {UserId}, Status = {Status} }}";
    }

    private sealed record Notification(Guid UserId, string Email);

    private sealed record Outcome(ExternalLoginResult Result, Notification? Notify);

    /// <summary>流程中途绑定关系发生变化：回滚并重来一次。</summary>
    private sealed class RestartException : Exception;
}
