using System.Text.Json.Serialization;

namespace Jogeoai.Infrastructure;

// Per-action whitelisted before/after summaries (design §3.3). Every audited field is listed here explicitly; never pass a request
// object, a view that carries secrets, or anything holding plan-code plaintext, hashes or last-4 hints to AdminAuditWriter.

/// <summary>plan_code.batch_create 的 after：批次元数据，不含任何卡密。</summary>
internal sealed record PlanCodeBatchAuditSummary(Guid BatchId, string PlanCode, int Months, int Quantity, DateTimeOffset? ExpiresAt,
    string? Note);

/// <summary>plan_code.revoke 的 before。</summary>
internal sealed record PlanCodeRevokeBeforeAuditSummary(string Status, string PlanCode, Guid BatchId);

/// <summary>plan_code.revoke 的 after。</summary>
internal sealed record PlanCodeRevokeAfterAuditSummary(string Status);

/// <summary>subscription.assign 的 before / after：只含套餐、来源与时间类字段。</summary>
internal sealed record SubscriptionAuditSummary(string PlanCode, string EffectivePlanCode, string Source, DateTimeOffset StartedAt,
    DateTimeOffset? ExpiresAt, int PeriodIndex, DateTimeOffset? PeriodStartedAt, DateTimeOffset? PeriodEndsAt);

/// <summary>credit.grant 的 before。</summary>
internal sealed record CreditGrantBeforeAuditSummary(decimal AvailableCredits);

/// <summary>credit.grant 的 after。</summary>
internal sealed record CreditGrantAfterAuditSummary(Guid LedgerEntryId, decimal Amount, decimal BalanceAfter, string ExternalReference);

/// <summary>两个功能开关（模型显示、采集渠道）的 before / after。</summary>
internal sealed record FeatureFlagAuditSummary(bool Enabled);

/// <summary>collection.model_backfill_today 与 collection.global_backfill_today 的 after：只含计数，不含品牌、团队名单或提问正文。
/// 除 BrandCount 与 ReplayedCount 外都不含同一幂等键重试返回的部分；SkippedCount 为未补采或没有可补组合的品牌数，ReplayedCount 为重试返回的品牌数。</summary>
internal sealed record BackfillTodayAuditSummary(int BrandCount, int QueuedCount, int RequeuedCount, int LeasedCount, int SkippedForCredits,
    int SkippedCount, int ReplayedCount);

// User management (Trellis 12-10-admin-user-management, design §8). Never put an email, email hash, password (hash), any token or
// token hash, a reset link or a password-reset row id in these summaries. A session id is not a credential and may be recorded.

/// <summary>user.disable / user.enable 的 before，以及 user.enable 的 after：账号状态。</summary>
internal sealed record UserStatusAuditSummary(string Status);

/// <summary>user.disable 的 after：账号状态与本次吊销的会话数、MCP 令牌数。</summary>
internal sealed record UserDisableAfterAuditSummary(string Status, int RevokedSessionCount, int RevokedMcpTokenCount);

/// <summary>user.sessions.revoke 的 after：范围（all / session）、指定的会话（范围为 all 时省略）与实际吊销数。</summary>
internal sealed record UserSessionsRevokeAuditSummary(string Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SessionId, int RevokedSessionCount);

/// <summary>user.login.unlock 的 before / after：连续失败次数与锁定截止时间。</summary>
internal sealed record UserLoginThrottleAuditSummary(int ConsecutiveFailures, DateTimeOffset? LockedUntil);

/// <summary>user.password_reset.send 的 after：链接过期时间（不含链接、令牌或其哈希）。</summary>
internal sealed record UserPasswordResetSendAuditSummary(DateTimeOffset ExpiresAt);

/// <summary>user.system_admin.grant / user.system_admin.revoke 的 before / after。</summary>
internal sealed record UserSystemAdminAuditSummary(bool IsSystemAdmin);

internal static class AdminAuditValues
{
    /// <summary>去掉 decimal 的无意义尾零（DECIMAL(18,6) 读出 42000.000000 → 42000），摘要更易读。</summary>
    internal static decimal Trim(decimal value) => value / 1.0000000000000000000000000000m;
}

// Tenant management (Trellis 12-11-admin-tenant-brand-directory, design §8). The target is the tenant; members are identified by
// user id only. Never put an email, a token or its hash in these summaries. The operator's reason lives in the audit row's own
// reason column, not in the summaries.

/// <summary>tenant.freeze / tenant.unfreeze 的 before / after：租户状态。</summary>
internal sealed record TenantStatusAuditSummary(string Status);

/// <summary>tenant.member.add 的 after：成员、角色、状态，以及操作后的人数与生效套餐的成员上限（上限为空表示不限）。</summary>
internal sealed record TenantMemberAddAuditSummary(Guid UserId, string Role, string Status, bool LimitExceeded, int? MemberLimit,
    int MemberCountAfter);

/// <summary>tenant.member.role_change 的 before / after：成员与角色。</summary>
internal sealed record TenantMemberRoleAuditSummary(Guid UserId, string Role);

/// <summary>tenant.member.suspend / tenant.member.restore 的 before：成员与状态。</summary>
internal sealed record TenantMemberStatusAuditSummary(Guid UserId, string Status);

/// <summary>tenant.member.suspend 的 after：成员、状态与本次吊销的该成员在这个租户创建的 MCP 令牌数。</summary>
internal sealed record TenantMemberSuspendAuditSummary(Guid UserId, string Status, int RevokedMcpTokenCount);

/// <summary>tenant.member.restore 的 after：成员、状态，以及操作后的人数与生效套餐的成员上限（上限为空表示不限）。</summary>
internal sealed record TenantMemberRestoreAuditSummary(Guid UserId, string Status, bool LimitExceeded, int? MemberLimit,
    int MemberCountAfter);

// Admin read-only view (Trellis 12-12-admin-view-backend, design §9.3). The target is the view session; the operator's reason lives in
// the audit row's own reason column, not in the summaries.

/// <summary>
/// impersonation.view_start 的 after：目标租户、进入时的品牌（可空）、到期时间；续期时多一个 renewedFrom（被取代、尚未过期的视图会话），
/// 首次进入和过期后重新进入不输出这个字段。
/// </summary>
internal sealed record ImpersonationViewStartAuditSummary(Guid TenantId, Guid? SiteId, DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RenewedFrom);

/// <summary>impersonation.view_end 的 after：结束时间。</summary>
internal sealed record ImpersonationViewEndAuditSummary(DateTimeOffset EndedAt);

// Login providers (Trellis 12-15-google-login, design §8.2). Never put the client secret here; the hint is the same '****' + last 4
// characters that the admin page already shows.

/// <summary>auth_provider.google.update（目标类型 feature_flag、目标 ID auth_provider.google）的 before / after：开关、客户端 ID、回调地址与密钥提示，不含密钥。</summary>
internal sealed record AuthProviderAuditSummary(bool Enabled, string? ClientId, string? RedirectUri, string? CredentialHint);

// Monitoring round times (Trellis 12-16-monitoring-round-time-api, design §4.6).

/// <summary>monitoring_round_times.update 的 before：每日监控时刻（HH:mm）。</summary>
internal sealed record MonitoringRoundTimesAuditSummary(string MainLocalTime);

/// <summary>monitoring_round_times.update 的 after：新的每日监控时刻（HH:mm）、本次对齐的系统计划数与截止移到新时刻的 App 任务数。</summary>
internal sealed record MonitoringRoundTimesAfterAuditSummary(string MainLocalTime, int AlignedPlanCount, int AdjustedTaskCount);

// Domestic platform routes (Trellis 12-23-domestic-channel-unify-api, design §10). Target type feature_flag; the target id is the platform code or
// collection_route_settings.

/// <summary>collection_route.set 的 before / after：一版主备设置。</summary>
internal sealed record PlatformRouteAuditSummary(int Version, string PrimaryChannel, string? BackupChannel, bool Trial);

/// <summary>collection_route_settings.set 的 before / after：一版切换时刻。</summary>
internal sealed record PlatformRouteSettingsAuditSummary(int Version, int SwitchAfterHours);

// System alerts (Trellis 12-24-admin-system-alerts). Target type system_alert; the target id is the alert id.

/// <summary>system_alert.resolve / system_alert.reopen 的 before / after：状态、错误码与当时的累计次数。</summary>
internal sealed record SystemAlertAuditSummary(string Status, string Code, long Occurrences);
