namespace Jogeoai.Application;

/// <summary>密码重置链接的纯规则（无 IO）：有效期、触发间隔、自助申请的每日上限、令牌长度上限、来源、状态判断与错误码。</summary>
public static class PasswordResetRules
{
    /// <summary>重置记录来源：管理员在后台发起（迁移 084 <c>auth_password_resets.origin</c> 的默认值）。</summary>
    public const string OriginAdmin = "admin";

    /// <summary>重置记录来源：用户在登录页自助申请。</summary>
    public const string OriginSelf = "self";

    /// <summary>同一账号在 <see cref="SelfDailyWindow"/> 内最多送达的自助重置邮件数：5 封（发送失败的不计入）。</summary>
    public const int SelfDailyCap = 5;

    /// <summary>自助重置邮件每日上限的统计窗口：滚动 24 小时（不按自然日，不受时区影响）。</summary>
    public static readonly TimeSpan SelfDailyWindow = TimeSpan.FromHours(24);

    /// <summary>自助申请接口告诉前端的再次发送等待秒数（与 <see cref="MinInterval"/> 相同）：60。</summary>
    public const int ResendAfterSeconds = 60;

    /// <summary>链接有效期：30 分钟。</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(30);

    /// <summary>同一用户两次触发的最小间隔：60 秒（发送失败而作废的那次不计入）。</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    /// <summary>确认接口接受的令牌最大长度（字符）。</summary>
    public const int MaxTokenLength = 128;

    /// <summary>状态：待使用。</summary>
    public const string Pending = "pending";

    /// <summary>状态：已使用。</summary>
    public const string Used = "used";

    /// <summary>状态：已过期。</summary>
    public const string Expired = "expired";

    /// <summary>状态：已作废（被新链接取代、发送失败或账号被禁用）。</summary>
    public const string Voided = "voided";

    /// <summary>迁移 073 未执行时两个重置接口返回的错误码（503）。</summary>
    public const string SchemaNotMigratedCode = "PASSWORD_RESET_SCHEMA_NOT_MIGRATED";

    /// <summary>迁移 084 未执行时自助申请重置邮件与修改密码两个接口返回的错误码（503）。</summary>
    public const string SelfServiceSchemaNotMigratedCode = "PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED";

    /// <summary>令牌无效时确认接口统一返回的提示：不区分原因，引导用户重新申请。</summary>
    public const string TokenInvalidMessage = "重置链接无效或已过期，请重新申请重置密码。";

    /// <summary>令牌无效（不存在、已过期、已使用、已作废或账号不是 active）时确认接口统一返回的错误码（400）。</summary>
    public const string TokenInvalidCode = "PASSWORD_RESET_TOKEN_INVALID";

    /// <summary>链接站点地址 <c>Auth:PasswordReset:SiteUrl</c> 缺失或无效时的错误码（503）。</summary>
    public const string NotConfiguredCode = "PASSWORD_RESET_NOT_CONFIGURED";

    /// <summary>同一用户 60 秒内重复触发时的错误码（429）。</summary>
    public const string RateLimitedCode = "PASSWORD_RESET_RATE_LIMITED";

    /// <summary>
    /// 邮件发出期间新链接已被作废、账号仍是 active 时的错误码（409）：用户在此期间用旧链接设置了新密码，或账号被禁用后又被启用。
    /// 新链接不可用，不写审计；作废的行不计入 60 秒间隔，可以立即重新发送。
    /// </summary>
    public const string SupersededCode = "PASSWORD_RESET_SUPERSEDED";

    /// <summary>已经送达的自助重置邮件数是否已达每日上限（达到 <see cref="SelfDailyCap"/> 即不再发送）。</summary>
    /// <param name="deliveredInWindow">滚动 24 小时内已送达的自助重置邮件数。</param>
    public static bool SelfDailyCapReached(long deliveredInWindow) => deliveredInWindow >= SelfDailyCap;

    /// <summary>每日上限统计窗口的起点：只统计创建时间晚于该时刻（不含）的记录。</summary>
    /// <param name="now">当前时间。</param>
    public static DateTimeOffset SelfDailyWindowStart(DateTimeOffset now) => now - SelfDailyWindow;

    /// <summary>按「已使用 → 已作废 → 已过期 → 待使用」的顺序判断一条已发出链接的状态。</summary>
    /// <param name="consumedAt">使用时间。</param>
    /// <param name="voidedAt">作废时间。</param>
    /// <param name="expiresAt">过期时间。</param>
    /// <param name="now">当前时间。</param>
    public static string Status(DateTimeOffset? consumedAt, DateTimeOffset? voidedAt, DateTimeOffset expiresAt, DateTimeOffset now)
        => consumedAt is not null ? Used
            : voidedAt is not null ? Voided
            : expiresAt <= now ? Expired
            : Pending;

    /// <summary>一条链接当前是否可用：已送达、未使用、未作废且未过期。</summary>
    /// <param name="deliveredAt">邮件送达时间。</param>
    /// <param name="consumedAt">使用时间。</param>
    /// <param name="voidedAt">作废时间。</param>
    /// <param name="expiresAt">过期时间。</param>
    /// <param name="now">当前时间。</param>
    public static bool IsUsable(DateTimeOffset? deliveredAt, DateTimeOffset? consumedAt, DateTimeOffset? voidedAt,
        DateTimeOffset expiresAt, DateTimeOffset now)
        => deliveredAt is not null && Status(consumedAt, voidedAt, expiresAt, now) == Pending;
}
