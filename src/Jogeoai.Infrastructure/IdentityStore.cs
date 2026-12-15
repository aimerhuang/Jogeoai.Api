using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>使用 MySQL 持久化用户、成员关系和服务端会话。</summary>
public sealed partial class IdentityStore(MySqlDatabase database, IRegistrationEmailSender emailSender) : IIdentityStore
{
    /// <summary>浏览器会话有效期：自最近一次续期起算，持续使用的会话会滑动顺延（见 <see cref="SessionRenewalInterval"/>）。</summary>
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromDays(30);

    /// <summary>滑动续期的最小间隔：距上次续期满一天才再次顺延，避免每个请求都改写过期时间和 Cookie。</summary>
    public static readonly TimeSpan SessionRenewalInterval = TimeSpan.FromDays(1);

    /// <summary>
    /// 计算本次验证应顺延到的过期时间：剩余有效期已少于 <see cref="DefaultSessionLifetime"/> 减
    /// <see cref="SessionRenewalInterval"/> 时返回 <paramref name="now"/> 加完整有效期，否则返回空（不续期）。
    /// </summary>
    /// <param name="expiresAt">会话当前过期时间。</param>
    /// <param name="now">当前时间。</param>
    internal static DateTimeOffset? RenewedExpiry(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var renewed = now.Add(DefaultSessionLifetime);
        return renewed - expiresAt >= SessionRenewalInterval ? renewed : null;
    }

    /// <summary>
    /// last_seen_at 的最小写入间隔：会话验证不续期且距上次写入不足该间隔时不写库，避免每个已登录请求都产生一次 UPDATE。
    /// last_seen_at 只作展示与审计，精度为该间隔。
    /// </summary>
    public static readonly TimeSpan SessionTouchInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 本次验证是否需要写 auth_sessions：需要续期，或 last_seen_at 为空或已早于 <see cref="SessionTouchInterval"/>。
    /// last_seen_at 由数据库时钟写入，所以“是否已满间隔”由读取会话的同一条 SQL 用数据库时钟判断后传入，不受 API 主机时钟偏差影响。
    /// </summary>
    /// <param name="touchDue">数据库判定 last_seen_at 为空或已满一个间隔。</param>
    /// <param name="renewing">本次是否顺延过期时间。</param>
    internal static bool ShouldTouch(bool touchDue, bool renewing) => renewing || touchDue;

    private const int PasswordIterations = 210_000;
    private const int PasswordSaltBytes = 16;
    private const int PasswordHashBytes = 32;

    /// <inheritdoc />
    public async Task<AuthSessionView> RegisterAsync(RegisterRequest request, SessionMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(request.Email);
        var password = ValidatePassword(request.Password);
        var displayName = NormalizeDisplayName(request.DisplayName, email);
        ValidateCodeFormat(request.EmailCode);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ConsumeRegistrationCodeAsync(connection, transaction, email, request.EmailCode, cancellationToken);
            var (userId, tenantId) = await CreateAccountAsync(connection, transaction, email, HashPassword(password), displayName,
                request.InviteCode, metadata.IpAddress, cancellationToken);
            var session = await CreateSessionAsync(connection, transaction, userId, metadata, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var user = new AuthUserView(userId, email, displayName, "active",
                [new TenantMembershipView(tenantId, displayName, "owner", "active")], HasPassword: true, Google: GoogleLinkView.NotLinked);
            return new AuthSessionView(session.Token, session.ExpiresAt, user);
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new CollectorStoreException("EMAIL_ALREADY_REGISTERED", "邮箱已注册。", 409);
        }
        catch (MySqlException exception) when (IsMissingAuthSchema(exception))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw MissingAuthSchema();
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// 邮箱注册与谷歌注册共用的建账号核心（在调用方事务内）：用户（active、email_verified_at = 当前时间）、初始团队、引导记录、owner 成员关系、
    /// 免费体验版注册积分与账本、体验版订阅与事件，最后按 082 规则处理邀请码（保存点内，082 缺失只撤这一步）。不建会话。
    /// 邮箱已存在时由唯一键抛出 MySQL 1062，由调用方映射。
    /// </summary>
    /// <param name="connection">调用方的连接。</param>
    /// <param name="transaction">调用方的事务。</param>
    /// <param name="email">规范化邮箱。</param>
    /// <param name="passwordHash">密码哈希；没有密码的账号为 <see cref="ExternalLoginRules.PlaceholderPasswordHash"/>。</param>
    /// <param name="displayName">显示名称（同时作为团队名称）。</param>
    /// <param name="inviteCode">邀请码（可空）。</param>
    /// <param name="clientIp">注册请求的客户端 IP（邀请奖励的「新 IP」判断）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    internal static async Task<(Guid UserId, Guid TenantId)> CreateAccountAsync(MySqlConnection connection, MySqlTransaction transaction,
        string email, string passwordHash, string displayName, string? inviteCode, string? clientIp, CancellationToken cancellationToken)
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await ExecuteAsync(connection, transaction, """
            INSERT INTO auth_users (id, email, password_hash, display_name, status, email_verified_at, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @email, @password_hash, @display_name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, cancellationToken,
            ("@id", userId.ToString()), ("@email", email), ("@password_hash", passwordHash),
            ("@display_name", displayName));
        await ExecuteAsync(connection, transaction, """
            INSERT INTO tenants (id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), @name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, cancellationToken, ("@id", tenantId.ToString()), ("@name", displayName));
        await ExecuteAsync(connection, transaction,
            "INSERT INTO tenant_onboarding (tenant_id) VALUES (UUID_TO_BIN(@tenant));",
            cancellationToken, ("@tenant", tenantId.ToString()));
        await ExecuteAsync(connection, transaction, """
            INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@user), 'owner', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@user", userId.ToString()));

        // 按免费体验版套餐（024 目录 free_trial.signup_credits）赠送一次性积分，并在同一事务写入订阅记录与事件。
        var signupCredits = await ReadSignupCreditsAsync(connection, transaction, cancellationToken);
        await ExecuteAsync(connection, transaction, """
            INSERT INTO credit_accounts (tenant_id, available_credits, reserved_credits, lifetime_granted, lifetime_captured, version, updated_at)
            VALUES (UUID_TO_BIN(@tenant), @credits, 0, @credits, 0, 1, UTC_TIMESTAMP(6));
            """, cancellationToken, ("@tenant", tenantId.ToString()), ("@credits", signupCredits));

        if (signupCredits > 0)
        {
            var ledgerId = Guid.NewGuid();
            await ExecuteAsync(connection, transaction, """
                INSERT INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, reservation_id, article_version_id, actor_user_id, external_reference, reason, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), 'grant', @credits, @credits, NULL, NULL, UUID_TO_BIN(@user), @ref, '新用户注册赠送', UTC_TIMESTAMP(6));
                """, cancellationToken,
                ("@id", ledgerId.ToString()),
                ("@tenant", tenantId.ToString()),
                ("@credits", signupCredits),
                ("@user", userId.ToString()),
                ("@ref", $"registration-{userId:N}"));
        }

        var subscriptionId = Guid.NewGuid();
        await ExecuteAsync(connection, transaction, """
            INSERT INTO tenant_subscriptions (id, tenant_id, plan_code, source, started_at, expires_at, period_index, period_started_at,
                period_ends_at, period_quota, period_captured_baseline, version, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), 'free_trial', 'registration', UTC_TIMESTAMP(6), NULL, 0, NULL, NULL, 0, 0, 0,
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, cancellationToken, ("@id", subscriptionId.ToString()), ("@tenant", tenantId.ToString()));
        await ExecuteAsync(connection, transaction, """
            INSERT INTO subscription_events (id, tenant_id, subscription_id, event_type, from_plan_code, to_plan_code, actor_user_id,
                plan_code_id, period_index, credits_expired, credits_granted, reason, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@subscription), 'registration', NULL, 'free_trial', UUID_TO_BIN(@user),
                NULL, NULL, NULL, @credits, '新用户注册，默认免费体验版', UTC_TIMESTAMP(6));
            """, cancellationToken, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenantId.ToString()),
            ("@subscription", subscriptionId.ToString()), ("@user", userId.ToString()), ("@credits", signupCredits));

        // 邀请码（082）：同一事务内记录邀请关系并按规则给邀请方团队发奖；无效码或未迁移时忽略。
        await ApplyReferralAsync(connection, transaction, inviteCode, userId, tenantId, clientIp, cancellationToken);
        return (userId, tenantId);
    }

    /// <inheritdoc />
    public async Task<AuthSessionView?> LoginAsync(LoginRequest request, SessionMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(request.Email);
        var password = request.Password ?? string.Empty;
        if (password.Length > 256) return null;

        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var row = await ReadUserAsync(connection, null, email, cancellationToken);
            if (!CheckCredentials(row, password, VerifyPassword)) return null;
            var memberships = await LoadMembershipsAsync(connection, null, row.UserId, cancellationToken);
            if (memberships.Count == 0) return null;
            var session = await CreateSessionAsync(connection, null, row.UserId, metadata, cancellationToken);
            var google = await ExternalLoginStore.ReadLinkAsync(connection, row.UserId, cancellationToken);
            var user = new AuthUserView(row.UserId, row.Email, row.DisplayName, row.Status, memberships, row.IsSystemAdmin,
                HasPassword: true, Google: google);
            return new AuthSessionView(session.Token, session.ExpiresAt, user);
        }
        catch (MySqlException exception) when (IsMissingAuthSchema(exception))
        {
            throw MissingAuthSchema();
        }
    }

    /// <inheritdoc />
    public async Task RevokeSessionAsync(string sessionToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand("""
                UPDATE auth_sessions
                SET revoked_at = COALESCE(revoked_at, UTC_TIMESTAMP(6))
                WHERE token_hash = @token_hash;
                """, connection);
            command.Parameters.AddWithValue("@token_hash", TokenHash(sessionToken));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException exception) when (IsMissingAuthSchema(exception))
        {
            throw MissingAuthSchema();
        }
    }

    /// <inheritdoc />
    public async Task<AuthenticatedRequestContext?> ValidateSessionAsync(string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return null;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            // 会话行与成员关系在一次往返中读取；判定顺序不变：会话无效时不看成员关系，成员关系为空时同样无效。
            var (row, memberships) = await ReadSessionAsync(connection, sessionToken, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (row is null || row.ExpiresAt <= now || row.RevokedAt is not null
                || row.UserStatus != "active" || memberships.Count == 0) return null;

            // 滑动续期与 last_seen_at 在同一条语句中更新；GREATEST 保证并发请求不会把过期时间改短。
            // 不续期且 last_seen_at 仍在 SessionTouchInterval 内时不写库。
            var renewedExpiresAt = RenewedExpiry(row.ExpiresAt, now);
            if (ShouldTouch(row.TouchDue, renewedExpiresAt is not null))
            {
                await using var update = new MySqlCommand(renewedExpiresAt is null
                    ? """
                      UPDATE auth_sessions
                      SET last_seen_at = UTC_TIMESTAMP(6)
                      WHERE id = UUID_TO_BIN(@id) AND revoked_at IS NULL;
                      """
                    : """
                      UPDATE auth_sessions
                      SET last_seen_at = UTC_TIMESTAMP(6), expires_at = GREATEST(expires_at, @expires_at)
                      WHERE id = UUID_TO_BIN(@id) AND revoked_at IS NULL;
                      """, connection);
                update.Parameters.AddWithValue("@id", row.SessionId.ToString());
                if (renewedExpiresAt is { } renewed) update.Parameters.AddWithValue("@expires_at", renewed.UtcDateTime);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            // Google 绑定状态不在这里读（保持一次往返）；GET /auth/me 另行补上。
            var user = new AuthUserView(row.UserId, row.Email, row.DisplayName, row.UserStatus, memberships, row.IsSystemAdmin,
                row.HasPassword);
            return new AuthenticatedRequestContext(user, row.SessionId, sessionToken, renewedExpiresAt);
        }
        catch (MySqlException exception) when (IsMissingAuthSchema(exception))
        {
            throw MissingAuthSchema();
        }
    }

    /// <summary>
    /// 校验凭据并消除账号是否存在、是否有密码的计时差：用户不存在、状态非 active，或密码哈希不是 PBKDF2 格式（只用谷歌注册、没有密码的账号）时，
    /// 仍对静态假散列 <see cref="DummyPasswordHash"/> 以相同迭代次数调用一次 <paramref name="verify"/>，然后返回 false；其余情况与原逻辑一致。
    /// </summary>
    /// <param name="row">按规范化邮箱读到的用户行，可为空。</param>
    /// <param name="password">提交的密码。</param>
    /// <param name="verify">密码校验函数（密码, 编码后的散列）。</param>
    internal static bool CheckCredentials([NotNullWhen(true)] UserRow? row, string password, Func<string, string, bool> verify)
    {
        if (row is null || row.Status != "active")
        {
            _ = verify(password, DummyPasswordHash);
            return false;
        }
        return VerifyStoredPassword(password, row.PasswordHash, verify);
    }

    /// <summary>
    /// 对库内保存的密码哈希校验一次密码：哈希不是 PBKDF2 格式（没有密码的占位值）时改为对 <see cref="DummyPasswordHash"/> 跑一次同样成本的 PBKDF2
    /// 并返回 false，使「没有密码」与「密码错误」的耗时没有可分辨的差别。登录与修改密码共用。
    /// </summary>
    /// <param name="password">提交的密码。</param>
    /// <param name="storedHash">auth_users.password_hash。</param>
    /// <param name="verify">密码校验函数（密码, 编码后的散列）。</param>
    internal static bool VerifyStoredPassword(string password, string storedHash, Func<string, string, bool> verify)
    {
        if (ExternalLoginRules.HasPassword(storedHash)) return verify(password, storedHash);
        _ = verify(password, DummyPasswordHash);
        return false;
    }

    /// <summary>
    /// 不对应任何账号的静态假散列，格式与迭代次数（210000）和真实散列一致，供未知或停用账号执行等价成本的 PBKDF2。
    /// 盐与散列值是固定的随机字节，任何密码都不会与之匹配。
    /// </summary>
    internal static readonly string DummyPasswordHash = string.Join('$', "pbkdf2-sha256", PasswordIterations,
        "q3sB0k2fVYx1Zq3cS7c3xA==", "J1h7mZ0bS0n2y0F6S3m3Qy9mW8b3N2h4dDVxR2c1V0k=");

    /// <summary>
    /// 规范化登录邮箱（去首尾空白、NFKC、转小写并校验格式）；格式无效时抛出 400 <c>INVALID_EMAIL</c>。
    /// 注册、登录与登录频控的账号计数主体共用此规则。
    /// </summary>
    /// <param name="value">原始邮箱。</param>
    public static string NormalizeEmail(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new CollectorStoreException("INVALID_EMAIL", "邮箱不能为空。", 400);
        var email = value.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var at = email.IndexOf('@');
        if (email.Length is < 3 or > 320 || email.Count(c => c == '@') != 1 || at <= 0 || at == email.Length - 1
            || email.Any(char.IsWhiteSpace) || email.Any(char.IsControl) || email.EndsWith('.')
            || !email[(at + 1)..].Contains('.') || !System.Net.Mail.MailAddress.TryCreate(email, out var address)
            || address.Address != email)
            throw new CollectorStoreException("INVALID_EMAIL", "请输入有效的邮箱。", 400);
        return email;
    }

    internal static string ValidatePassword(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 8 or > 128)
            throw new CollectorStoreException("INVALID_PASSWORD", "密码长度必须为 8–128 个字符。", 400);
        return value;
    }

    private static string NormalizeDisplayName(string? value, string email)
    {
        var displayName = string.IsNullOrWhiteSpace(value) ? email[..email.IndexOf('@')] : value.Trim();
        displayName = displayName.Normalize(NormalizationForm.FormKC);
        if (displayName.Length is < 1 or > 200)
            throw new CollectorStoreException("INVALID_DISPLAY_NAME", "显示名称长度必须为 1–200 个字符。", 400);
        return displayName;
    }

    internal static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(PasswordSaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations,
            HashAlgorithmName.SHA256, PasswordHashBytes);
        return string.Join('$', "pbkdf2-sha256", PasswordIterations,
            Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    /// <summary>按编码中的迭代次数校验密码（常量时间比较）；编码格式无效（如没有可用密码的占位值）时返回 false。</summary>
    internal static bool VerifyPassword(string password, string encoded)
    {
        try
        {
            var parts = encoded.Split('$', StringSplitOptions.None);
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha256"
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)
                || iterations < 100_000 || iterations > 2_000_000)
                return false;
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }

    internal static string CreateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    internal static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>在调用方连接（及事务）内插入一条服务端会话，返回令牌明文与过期时间；库内只存令牌哈希。</summary>
    internal static async Task<(string Token, DateTimeOffset ExpiresAt)> CreateSessionAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid userId, SessionMetadata metadata, CancellationToken cancellationToken)
    {
        var token = CreateToken();
        var expiresAt = DateTimeOffset.UtcNow.Add(DefaultSessionLifetime);
        await ExecuteAsync(connection, transaction, """
            INSERT INTO auth_sessions (id, user_id, token_hash, expires_at, last_seen_at, created_at, created_ip, user_agent)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@user), @token_hash, @expires_at, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), @ip, @agent);
            """, cancellationToken,
            ("@id", Guid.NewGuid().ToString()), ("@user", userId.ToString()), ("@token_hash", TokenHash(token)),
            ("@expires_at", expiresAt.UtcDateTime), ("@ip", Limit(metadata.IpAddress, 64)), ("@agent", Limit(metadata.UserAgent, 512)));
        return (token, expiresAt);
    }

    /// <summary>读取免费体验版的一次性赠送积分；目录缺少 free_trial 时与迁移缺失同样返回 503。</summary>
    private static async Task<decimal> ReadSignupCreditsAsync(MySqlConnection connection, MySqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("SELECT signup_credits FROM subscription_plans WHERE code = 'free_trial';", connection, transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null or DBNull)
            throw new CollectorStoreException("AUTH_SCHEMA_NOT_MIGRATED", "套餐目录缺少 free_trial，请先执行迁移 024。", 503);
        return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<UserRow?> ReadUserAsync(MySqlConnection connection, MySqlTransaction? transaction,
        string email, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), email, password_hash, display_name, status, COALESCE(is_system_admin, FALSE)
            FROM auth_users WHERE email = @email LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("@email", email);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new UserRow(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetBoolean(5));
    }

    /// <summary>
    /// 读取用户的有效成员关系。<paramref name="forShare"/> 为真时加共享锁读取最新已提交的数据（谷歌登录在 REPEATABLE READ 事务里，
    /// 普通读看到的是事务第一次读取时的快照，会漏掉并发回调刚提交的新账号）；密码登录不加锁。
    /// </summary>
    internal static async Task<IReadOnlyList<TenantMembershipView>> LoadMembershipsAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid userId, CancellationToken cancellationToken, bool forShare = false)
    {
        await using var command = new MySqlCommand($"""
            SELECT BIN_TO_UUID(m.tenant_id), t.name, m.role, m.status, t.status
            FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.user_id = UUID_TO_BIN(@user) AND m.status = 'active'
              AND t.status IN ('active','frozen') AND t.deleted_at IS NULL
            ORDER BY m.created_at, m.tenant_id{(forShare ? " FOR SHARE" : "")};
            """, connection, transaction);
        command.Parameters.AddWithValue("@user", userId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var memberships = new List<TenantMembershipView>();
        while (await reader.ReadAsync(cancellationToken))
            memberships.Add(new TenantMembershipView(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return memberships;
    }

    /// <summary>
    /// 一次往返读取会话行与该会话用户的有效成员关系（两个结果集，成员关系的筛选与 <see cref="LoadMembershipsAsync"/> 相同）。
    /// 会话不存在时成员关系为空。
    /// </summary>
    private static async Task<(SessionRow? Row, IReadOnlyList<TenantMembershipView> Memberships)> ReadSessionAsync(
        MySqlConnection connection, string token, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(s.id), BIN_TO_UUID(s.user_id), s.expires_at, s.revoked_at,
                   s.last_seen_at IS NULL OR s.last_seen_at <= UTC_TIMESTAMP(6) - INTERVAL @touch_seconds SECOND,
                   u.email, u.display_name, u.status, COALESCE(u.is_system_admin, FALSE), u.password_hash LIKE 'pbkdf2-sha256$%'
            FROM auth_sessions s JOIN auth_users u ON u.id = s.user_id
            WHERE s.token_hash = @token_hash LIMIT 1;
            SELECT BIN_TO_UUID(m.tenant_id), t.name, m.role, m.status, t.status
            FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.user_id = (SELECT user_id FROM auth_sessions WHERE token_hash = @token_hash)
              AND m.status = 'active' AND t.status IN ('active','frozen') AND t.deleted_at IS NULL
            ORDER BY m.created_at, m.tenant_id;
            """, connection);
        command.Parameters.AddWithValue("@token_hash", TokenHash(token));
        command.Parameters.AddWithValue("@touch_seconds", (int)SessionTouchInterval.TotalSeconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (null, []);
        var row = new SessionRow(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Utc(reader, 2)!.Value,
            Utc(reader, 3), reader.GetBoolean(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7), reader.GetBoolean(8), reader.GetBoolean(9));
        var memberships = new List<TenantMembershipView>();
        if (await reader.NextResultAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                memberships.Add(new TenantMembershipView(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return (row, memberships);

        static DateTimeOffset? Utc(MySqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal)
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
    }

    /// <summary>登录校验读取的用户行。</summary>
    internal sealed record UserRow(Guid UserId, string Email, string PasswordHash, string? DisplayName, string Status, bool IsSystemAdmin);

    private sealed record SessionRow(Guid SessionId, Guid UserId, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt,
        bool TouchDue, string Email, string? DisplayName, string UserStatus, bool IsSystemAdmin, bool HasPassword);

    private static string? Limit(string? value, int length) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, length)];

    private static bool IsMissingAuthSchema(MySqlException exception) => exception.Number is 1054 or 1146;

    private static CollectorStoreException MissingAuthSchema() =>
        new("AUTH_SCHEMA_NOT_MIGRATED", "鉴权数据库迁移尚未执行，请先部署迁移 008–015 与 024。", 503);
}
