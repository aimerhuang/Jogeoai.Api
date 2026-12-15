using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

public sealed partial class AdminUserStore
{
    private const string CursorVersion = "v1";
    private const int MaxCursorLength = 128;
    private const int MaxQueryLength = 200;
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;
    private const int MaxDetailSessions = 100;

    /// <inheritdoc />
    public async Task<AdminUserPage> ListAsync(AdminUserListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = query.Limit ?? DefaultLimit;
        if (limit is < 1 or > MaxLimit) throw new CollectorStoreException("INVALID_LIMIT", $"limit 必须在 1–{MaxLimit}。", 400);
        var status = NormalizeStatusFilter(query.Status);
        var search = NormalizeSearch(query.Q);
        var after = DecodeCursor(query.Cursor);

        // Dynamic WHERE (like AdminAuditStore) so that a status filter can use ix_auth_users_status_created.
        // The two sub-queries use ix_tenant_members_user_status and ix_auth_sessions_user_expiry.
        var sql = new StringBuilder("""
            SELECT BIN_TO_UUID(u.id), u.email, u.display_name, u.status, COALESCE(u.is_system_admin, FALSE), u.created_at,
                   (SELECT COUNT(*) FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
                     WHERE m.user_id = u.id AND t.deleted_at IS NULL),
                   (SELECT MAX(s.last_seen_at) FROM auth_sessions s WHERE s.user_id = u.id),
                   u.password_hash LIKE 'pbkdf2-sha256$%'
            FROM auth_users u
            WHERE 1 = 1
            """);
        var parameters = new List<(string Name, object? Value)> { ("@limit", limit + 1) };
        if (status is not null) { sql.Append(" AND u.status = @status"); parameters.Add(("@status", status)); }
        if (query.IsSystemAdmin is { } admin) { sql.Append(" AND u.is_system_admin = @admin"); parameters.Add(("@admin", admin)); }
        if (search is { } q)
        {
            // email is utf8mb4_0900_bin (stored lowercase), so the term is lowercased for it; display_name is case-insensitive.
            sql.Append(" AND (u.email LIKE @q_email ESCAPE '!' OR u.display_name LIKE @q_name ESCAPE '!')");
            parameters.Add(("@q_email", q.EmailPattern));
            parameters.Add(("@q_name", q.NamePattern));
        }
        if (after is { } cursor)
        {
            sql.Append(" AND (u.created_at < @c_at OR (u.created_at = @c_at AND u.id < UUID_TO_BIN(@c_id)))");
            parameters.Add(("@c_at", cursor.CreatedAt));
            parameters.Add(("@c_id", cursor.UserId.ToString()));
        }
        sql.Append(" ORDER BY u.created_at DESC, u.id DESC LIMIT @limit;");

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var rows = new List<ListRow>();
        await using (var command = Command(connection, null, sql.ToString(), parameters.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new ListRow(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3), reader.GetBoolean(4), reader.GetDateTime(5),
                    Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture), Utc(reader, 7), reader.GetBoolean(8)));

        var page = rows.Take(limit).ToArray();
        var hashes = page.ToDictionary(row => row.UserId, row => LoginThrottleRules.AccountSubjectHash(row.Email));
        var throttle = await ReadThrottleStatesAsync(connection, null, hashes.Values.Distinct(StringComparer.Ordinal).ToArray(),
            cancellationToken);
        var googleLinked = await ReadGoogleLinkedAsync(connection, page.Select(row => row.UserId).ToArray(), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var items = page.Select(row => new AdminUserListItem(row.UserId, row.Email, row.DisplayName, row.Status, row.IsSystemAdmin,
            row.TenantCount, Utc(row.CreatedAt), row.LastActiveAt,
            !LoginThrottleRules.Evaluate(throttle.GetValueOrDefault(hashes[row.UserId]), now).IsAllowed,
            LoginMethodList(row.HasPassword, googleLinked.Contains(row.UserId)))).ToArray();
        var next = rows.Count > limit && page.Length > 0 ? EncodeCursor(page[^1].CreatedAt, page[^1].UserId) : null;
        return new AdminUserPage(items, next);
    }

    /// <inheritdoc />
    public async Task<AdminUserDetailView> GetAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var user = userId.ToString();

        // 1. Account row. Never select password_hash itself: only whether it is a usable PBKDF2 hash.
        string email, status;
        string? displayName;
        bool isSystemAdmin, hasPassword;
        DateTimeOffset? emailVerifiedAt;
        DateTimeOffset createdAt, updatedAt;
        await using (var command = Command(connection, null, """
            SELECT email, display_name, status, COALESCE(is_system_admin, FALSE), email_verified_at, created_at, updated_at,
                   password_hash LIKE 'pbkdf2-sha256$%'
            FROM auth_users WHERE id = UUID_TO_BIN(@user);
            """, ("@user", user)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw UserNotFound();
            email = reader.GetString(0);
            displayName = reader.IsDBNull(1) ? null : reader.GetString(1);
            status = reader.GetString(2);
            isSystemAdmin = reader.GetBoolean(3);
            emailVerifiedAt = Utc(reader, 4);
            createdAt = Utc(reader.GetDateTime(5));
            updatedAt = Utc(reader.GetDateTime(6));
            hasPassword = reader.GetBoolean(7);
        }

        // 2. Every membership, whatever its status or the tenant's status.
        var memberships = new List<AdminUserMembershipView>();
        await using (var command = Command(connection, null, """
            SELECT BIN_TO_UUID(m.tenant_id), t.name, t.status, t.deleted_at IS NOT NULL, m.role, m.status, m.created_at
            FROM tenant_members m JOIN tenants t ON t.id = m.tenant_id
            WHERE m.user_id = UUID_TO_BIN(@user)
            ORDER BY m.created_at, m.tenant_id;
            """, ("@user", user)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                memberships.Add(new AdminUserMembershipView(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader.GetBoolean(3), reader.GetString(4), reader.GetString(5), Utc(reader.GetDateTime(6))));

        // 3. Active sessions (first 100) and their total. Never select token_hash.
        var sessions = new List<AdminUserSessionView>();
        var activeSessionCount = 0;
        await using (var command = Command(connection, null, """
            SELECT BIN_TO_UUID(id), created_at, last_seen_at, expires_at, created_ip, user_agent
            FROM auth_sessions
            WHERE user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6)
            ORDER BY last_seen_at DESC, id
            LIMIT @limit;
            SELECT COUNT(*) FROM auth_sessions
            WHERE user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
            """, ("@user", user), ("@limit", MaxDetailSessions)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var sessionId = Guid.Parse(reader.GetString(0));
                sessions.Add(new AdminUserSessionView(sessionId, Utc(reader.GetDateTime(1)), Utc(reader, 2), Utc(reader.GetDateTime(3)),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    currentSessionId == sessionId));
            }
            if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
                activeSessionCount = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        }

        // 4. Login throttle row, hashed in C# exactly as the login path does.
        var now = timeProvider.GetUtcNow();
        var hash = LoginThrottleRules.AccountSubjectHash(email);
        var throttle = (await ReadThrottleStatesAsync(connection, null, [hash], cancellationToken)).GetValueOrDefault(hash);
        var throttleView = new AdminUserLoginThrottleView(throttle?.ConsecutiveFailures ?? 0, throttle?.LockedUntil,
            !LoginThrottleRules.Evaluate(throttle, now).IsAllowed);

        // 5. Active MCP tokens created by this user (044 is a prerequisite of the current API).
        int activeMcpTokenCount;
        await using (var command = Command(connection, null, """
            SELECT COUNT(*) FROM mcp_access_tokens
            WHERE created_by_user_id = UUID_TO_BIN(@user) AND revoked_at IS NULL AND expires_at > UTC_TIMESTAMP(6);
            """, ("@user", user)))
            activeMcpTokenCount = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        // 6. Latest delivered reset request; null when 073 is not migrated, origin null when 084 is not migrated.
        var passwordReset = await ReadLatestResetAsync(connection, userId, now, cancellationToken);

        // 7. Google link (085); null when not linked or 085 is not migrated.
        var google = await ReadGoogleLinkAsync(connection, userId, cancellationToken);

        return new AdminUserDetailView(userId, email, displayName, status, isSystemAdmin, emailVerifiedAt, createdAt, updatedAt,
            memberships, sessions, activeSessionCount, throttleView, activeMcpTokenCount, passwordReset,
            LoginMethodList(hasPassword, google is not null), google);
    }

    /// <summary>登录方式：有 PBKDF2 密码为 password，已绑定谷歌为 google（顺序固定）。</summary>
    internal static IReadOnlyList<string> LoginMethodList(bool hasPassword, bool googleLinked)
    {
        var methods = new List<string>(2);
        if (hasPassword) methods.Add(LoginMethods.Password);
        if (googleLinked) methods.Add(LoginMethods.Google);
        return methods;
    }

    /// <summary>一页用户中已绑定谷歌的用户；085 未执行（1146）时为空集合。</summary>
    private static async Task<HashSet<Guid>> ReadGoogleLinkedAsync(MySqlConnection connection, IReadOnlyList<Guid> userIds,
        CancellationToken cancellationToken)
    {
        var linked = new HashSet<Guid>();
        if (userIds.Count == 0) return linked;
        var names = userIds.Select((_, index) => $"@u{index}").ToArray();
        var parameters = new List<(string Name, object? Value)> { ("@provider", ExternalLoginRules.GoogleProvider) };
        parameters.AddRange(userIds.Select((id, index) => (names[index], (object?)id.ToString())));
        try
        {
            await using var command = Command(connection, null, $"""
                SELECT BIN_TO_UUID(user_id) FROM auth_external_identities
                WHERE provider = @provider AND user_id IN ({string.Join(", ", names.Select(name => $"UUID_TO_BIN({name})"))});
                """, parameters.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) linked.Add(Guid.Parse(reader.GetString(0)));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            // 085 not applied: nobody is linked.
        }
        return linked;
    }

    /// <summary>用户的谷歌绑定详情（邮箱脱敏）；未绑定或 085 未执行时为空。</summary>
    private static async Task<AdminUserGoogleLinkView?> ReadGoogleLinkAsync(MySqlConnection connection, Guid userId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = Command(connection, null, """
                SELECT email, linked_at, last_login_at FROM auth_external_identities
                WHERE user_id = UUID_TO_BIN(@user) AND provider = @provider;
                """, ("@user", userId.ToString()), ("@provider", ExternalLoginRules.GoogleProvider));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            return new AdminUserGoogleLinkView(ExternalLoginRules.MaskEmail(reader.IsDBNull(0) ? null : reader.GetString(0)),
                Utc(reader.GetDateTime(1)), Utc(reader, 2));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            return null;
        }
    }

    private static async Task<AdminUserPasswordResetView?> ReadLatestResetAsync(MySqlConnection connection, Guid userId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                return await ReadLatestResetAsync(connection, userId, now, withOrigin: true, cancellationToken);
            }
            catch (MySqlException exception) when (exception.Number == 1054)
            {
                // 084 not applied: the origin column does not exist yet; read without it (origin null).
                return await ReadLatestResetAsync(connection, userId, now, withOrigin: false, cancellationToken);
            }
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            return null;
        }
    }

    private static async Task<AdminUserPasswordResetView?> ReadLatestResetAsync(MySqlConnection connection, Guid userId,
        DateTimeOffset now, bool withOrigin, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, $"""
            SELECT created_at, expires_at, consumed_at, voided_at, {(withOrigin ? "origin" : "NULL")} FROM auth_password_resets
            WHERE user_id = UUID_TO_BIN(@user) AND delivered_at IS NOT NULL
            ORDER BY created_at DESC, id DESC
            LIMIT 1;
            """, ("@user", userId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var expiresAt = Utc(reader.GetDateTime(1));
        return new AdminUserPasswordResetView(Utc(reader.GetDateTime(0)), expiresAt,
            PasswordResetRules.Status(Utc(reader, 2), Utc(reader, 3), expiresAt, now), reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    /// <summary>按账号哈希批量读取登录频控行；045 未迁移时抛出 503 AUTH_THROTTLE_SCHEMA_NOT_MIGRATED。</summary>
    private static async Task<Dictionary<string, LoginThrottleState>> ReadThrottleStatesAsync(MySqlConnection connection,
        MySqlTransaction? transaction, IReadOnlyList<string> hashes, CancellationToken cancellationToken)
    {
        var states = new Dictionary<string, LoginThrottleState>(StringComparer.Ordinal);
        var names = hashes.Select((_, index) => $"@h{index}").ToArray();
        var parameters = new List<(string Name, object? Value)> { ("@scope", LoginThrottleRules.AccountScope) };
        parameters.AddRange(hashes.Select((hash, index) => (names[index], (object?)hash)));
        // An empty page still touches the table, so a missing 045 answers 503 whatever the page holds.
        var filter = names.Length == 0 ? "FALSE" : $"subject_hash IN ({string.Join(", ", names)})";
        try
        {
            await using var command = Command(connection, transaction, $"""
                SELECT subject_hash, consecutive_failures, locked_until FROM auth_login_throttle
                WHERE scope = @scope AND {filter};
                """, parameters.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                states[reader.GetString(0)] = new LoginThrottleState(reader.GetInt32(1), Utc(reader, 2));
            return states;
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw ThrottleNotMigrated();
        }
    }

    private static string? NormalizeStatusFilter(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        var value = status.Trim();
        return value is Active or Disabled or Pending
            ? value
            : throw new CollectorStoreException("INVALID_STATUS", "status 只能是 active、disabled 或 pending。", 400);
    }

    /// <summary>
    /// 搜索词：去首尾空白并做 NFKC，空串等同于不筛选，超过 200 字符返回 400 INVALID_QUERY；
    /// 用 <c>!</c> 作为 LIKE 转义符转义 <c>!</c>、<c>%</c>、<c>_</c> 后两端加 <c>%</c>。邮箱列区分大小写，因此邮箱的匹配串转为小写。
    /// </summary>
    internal static (string EmailPattern, string NamePattern)? NormalizeSearch(string? q)
    {
        if (q is null) return null;
        string text;
        try { text = q.Trim().Normalize(NormalizationForm.FormKC).Trim(); }
        catch (ArgumentException) { throw InvalidQuery(); }
        if (text.Length == 0) return null;
        if (text.Length > MaxQueryLength) throw InvalidQuery();
        return ($"%{EscapeLike(text.ToLowerInvariant())}%", $"%{EscapeLike(text)}%");

        static CollectorStoreException InvalidQuery()
            => new("INVALID_QUERY", $"搜索词无效或超过 {MaxQueryLength} 字符。", 400);
    }

    internal static string EscapeLike(string value)
        => value.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal)
            .Replace("_", "!_", StringComparison.Ordinal);

    /// <summary>游标：<c>v1:{created_at 的 ticks}:{用户标识的 N 格式}</c> 的 base64url（无填充）。不签名：改写只会定位到另一个位置。</summary>
    internal static string EncodeCursor(DateTime createdAt, Guid userId)
        => Convert.ToBase64String(Encoding.ASCII.GetBytes(
                $"{CursorVersion}:{createdAt.Ticks.ToString(CultureInfo.InvariantCulture)}:{userId:N}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>解析游标；为空时返回空，超过 128 字符或无法解析时抛出 400 INVALID_CURSOR。</summary>
    internal static (DateTime CreatedAt, Guid UserId)? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var value = cursor.Trim();
            if (value.Length > MaxCursorLength) throw new FormatException();
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var parts = Encoding.ASCII.GetString(Convert.FromBase64String(base64)).Split(':');
            if (parts.Length != 3 || parts[0] != CursorVersion
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks <= 0 || ticks > DateTime.MaxValue.Ticks
                || parts[2].Length != 32 || !Guid.TryParseExact(parts[2], "N", out var userId))
                throw new FormatException();
            return (new DateTime(ticks, DateTimeKind.Utc), userId);
        }
        catch (FormatException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "用户列表游标无效。", 400);
        }
    }

    private sealed record ListRow(Guid UserId, string Email, string? DisplayName, string Status, bool IsSystemAdmin,
        DateTime CreatedAt, int TenantCount, DateTimeOffset? LastActiveAt, bool HasPassword);
}
