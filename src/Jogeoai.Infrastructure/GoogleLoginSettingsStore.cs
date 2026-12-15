using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.UserAccountSql;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 谷歌登录配置（迁移 085 auth_provider_settings 的 google 行，design §8）的读写，也是登录流程读取生效配置的唯一入口。
/// <list type="bullet">
/// <item><see cref="CurrentAsync"/>：后台行逐项覆盖配置文件 <c>Auth:Google:*</c>（开关取行，其余为空的项回落）；行读取结果在本实例内缓存 30 秒
/// （API 注册为单例，即进程内缓存），本实例保存后立即失效，跨实例最多 30 秒延迟。085 未执行（1146）或没有行时全部取配置文件。</item>
/// <item>后台读写：085 未执行时 503 <see cref="ExternalLoginCodes.SchemaNotMigrated"/>。保存在一个事务内：锁行 → 比较 → 写入 → 审计
/// （<see cref="AdminAuditActions.AuthProviderGoogleUpdate"/>，目标类型 feature_flag、目标 ID auth_provider.google，摘要只有开关、客户端 ID、
/// 回调地址与密钥提示）；没有变化时不写、不审计。</item>
/// <item>客户端密钥只在本类与 <see cref="GoogleLoginSettings"/> 之间流转，不进入任何响应、审计或日志。</item>
/// </list>
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="options">配置文件的回落值。</param>
/// <param name="audit">后台审计写入（迁移 072）。</param>
/// <param name="timeProvider">应用时钟（缓存时长）。</param>
public sealed class GoogleLoginSettingsStore(MySqlDatabase database, IOptions<GoogleLoginOptions> options, AdminAuditWriter audit,
    TimeProvider timeProvider) : IGoogleLoginSettingsStore
{
    /// <summary>后台行的缓存时长。</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>审计目标 ID（目标类型 feature_flag，072 起合法，不依赖审计白名单的后续扩展）。</summary>
    public const string AuditTargetId = "auth_provider.google";

    private readonly object gate = new();
    private (DateTimeOffset ExpiresAt, GoogleLoginSettingsRow? Row)? cache;
    private long generation;

    /// <inheritdoc />
    public async Task<GoogleLoginSettings> CurrentAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        long readGeneration;
        lock (gate)
        {
            if (cache is { } hit && hit.ExpiresAt > now) return GoogleLoginRules.Compose(options.Value, hit.Row);
            readGeneration = generation;
        }
        GoogleLoginSettingsRow? row;
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            row = await ReadRowAsync(connection, null, forUpdate: false, cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            row = null; // 085 not applied: the configuration file decides.
        }
        lock (gate)
        {
            // A save that invalidated the cache while this read was in flight wins: do not cache a row read before it.
            if (generation == readGeneration) cache = (now + CacheDuration, row);
        }
        return GoogleLoginRules.Compose(options.Value, row);
    }

    /// <summary>使本实例的缓存失效（保存后调用；测试也可以调用）。</summary>
    public void Invalidate()
    {
        lock (gate)
        {
            cache = null;
            generation++;
        }
    }

    /// <inheritdoc />
    public async Task<GoogleLoginAdminView> GetAdminAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            return ToView(await ReadRowAsync(connection, null, forUpdate: false, cancellationToken));
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
    }

    /// <inheritdoc />
    public async Task<GoogleLoginAdminView> SaveAsync(GoogleLoginSettingsUpdateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        // Every validation happens before the database is touched (no audit for a rejected request).
        var reason = AdminAuditReason.NormalizeOptional(request.Reason);
        var clientId = Field(request.ClientId, GoogleLoginRules.IsValidClientId, GoogleLoginRules.InvalidClientCredentialCode,
            $"客户端 ID 须为 1–{GoogleLoginRules.MaxClientIdLength} 个可见 ASCII 字符。");
        var secret = Field(request.ClientSecret, GoogleLoginRules.IsValidClientSecret, GoogleLoginRules.InvalidClientCredentialCode,
            $"客户端密钥须为 1–{GoogleLoginRules.MaxClientSecretLength} 个可见 ASCII 字符。");
        var redirect = Field(request.RedirectUri, value => GoogleLoginRules.TryValidateRedirectUri(value, out _),
            GoogleLoginRules.InvalidRedirectUriCode,
            $"回调地址必须是绝对地址、不带查询和片段、路径为 {ExternalLoginRules.CallbackPath}；除 localhost / 127.0.0.1 外必须是 https。");

        try
        {
            await InTransactionAsync(database, async (connection, transaction) =>
            {
                var current = await ReadRowAsync(connection, transaction, forUpdate: true, cancellationToken);
                var next = new Values(
                    request.Enabled ?? current?.Enabled ?? options.Value.Enabled,
                    clientId.Keep ? current?.ClientId : clientId.Value,
                    secret.Keep ? current?.Credential : secret.Value,
                    redirect.Keep ? current?.RedirectUri : redirect.Value);
                if (current is not null && next == new Values(current.Enabled, current.ClientId, current.Credential, current.RedirectUri))
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return false;
                }
                var hint = next.Credential is null ? null : GoogleLoginRules.CredentialHint(next.Credential);
                await ExecuteAsync(connection, transaction, """
                    INSERT INTO auth_provider_settings (provider, enabled, client_id, credential, credential_hint, redirect_uri, updated_at, updated_by_user_id)
                    VALUES (@provider, @enabled, @client_id, @credential, @hint, @redirect, UTC_TIMESTAMP(6), UUID_TO_BIN(@actor))
                    ON DUPLICATE KEY UPDATE enabled = VALUES(enabled), client_id = VALUES(client_id), credential = VALUES(credential),
                        credential_hint = VALUES(credential_hint), redirect_uri = VALUES(redirect_uri), updated_at = VALUES(updated_at),
                        updated_by_user_id = VALUES(updated_by_user_id);
                    """, cancellationToken, ("@provider", ExternalLoginRules.GoogleProvider), ("@enabled", next.Enabled),
                    ("@client_id", next.ClientId), ("@credential", next.Credential), ("@hint", hint), ("@redirect", next.RedirectUri),
                    ("@actor", actor.UserId.ToString()));
                await audit.AppendAsync(connection, transaction, new AdminAuditEntry(actor, AdminAuditActions.AuthProviderGoogleUpdate,
                    AdminAuditTargetTypes.FeatureFlag, AuditTargetId, null, reason,
                    current is null ? null : new AuthProviderAuditSummary(current.Enabled, current.ClientId, current.RedirectUri, current.CredentialHint),
                    new AuthProviderAuditSummary(next.Enabled, next.ClientId, next.RedirectUri, hint)), cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1146)
        {
            throw SchemaNotMigrated();
        }
        Invalidate();
        return await GetAdminAsync(cancellationToken);
    }

    private GoogleLoginAdminView ToView(GoogleLoginSettingsRow? row)
    {
        var effective = GoogleLoginRules.Compose(options.Value, row);
        var saved = row is null ? null : new GoogleLoginSavedView(row.Enabled, row.ClientId, row.CredentialHint, row.RedirectUri, row.UpdatedAt);
        return new GoogleLoginAdminView(saved, new GoogleLoginEffectiveView(effective.Enabled, effective.Sources.Enabled,
            effective.ClientId is not null, effective.Sources.ClientId, effective.ClientSecret is not null, effective.Sources.ClientSecret,
            effective.RedirectUri, effective.Sources.RedirectUri, effective.Usable, effective.Problems), ExternalLoginRules.CallbackPath);
    }

    private static async Task<GoogleLoginSettingsRow?> ReadRowAsync(MySqlConnection connection, MySqlTransaction? transaction, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT enabled, client_id, credential, credential_hint, redirect_uri, updated_at, BIN_TO_UUID(updated_by_user_id)
            FROM auth_provider_settings WHERE provider = @provider{(forUpdate ? " FOR UPDATE" : "")};
            """, ("@provider", ExternalLoginRules.GoogleProvider));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        return new GoogleLoginSettingsRow(reader.GetBoolean(0), Text(1), Text(2), Text(3), Text(4), Utc(reader.GetDateTime(5)),
            reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6)));
    }

    /// <summary>null = 保留原值；空白 = 清除；其余去首尾空白后必须通过 <paramref name="valid"/>，否则 400。</summary>
    private static (bool Keep, string? Value) Field(string? value, Func<string, bool> valid, string code, string message)
    {
        if (value is null) return (true, null);
        var text = value.Trim();
        if (text.Length == 0) return (false, null);
        return valid(text) ? (false, text) : throw new CollectorStoreException(code, message, 400);
    }

    private static CollectorStoreException SchemaNotMigrated()
        => new(ExternalLoginCodes.SchemaNotMigrated, "谷歌登录所需迁移 085 尚未部署。", 503);

    private sealed record Values(bool Enabled, string? ClientId, string? Credential, string? RedirectUri)
    {
        public override string ToString() => $"Values {{ Enabled = {Enabled} }}";
    }
}
