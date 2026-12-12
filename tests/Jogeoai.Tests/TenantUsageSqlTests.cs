using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// <see cref="TenantUsageSql"/> 是租户用量计数条件与生效套餐表达式的唯一出处（Trellis 12-11-admin-tenant-brand-directory，design §4.2）。
/// 套餐上限守卫与订阅视图改为引用它之后，发往数据库的 SQL 文本必须与改之前逐字相同：下面的期望值是改动前源码里的原文。
/// </summary>
public sealed class TenantUsageSqlTests
{
    [Fact]
    public void TheLimitGuardEmitsExactlyTheSqlItDidBeforeReferencingTheSharedFragments()
    {
        Assert.Equal("SELECT COUNT(*) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND status = 'active';",
            SubscriptionLimitGuard.BrandCountSql);
        Assert.Equal("SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('active','invited');",
            SubscriptionLimitGuard.MemberCountSql);
        Assert.Equal(
            "SELECT COUNT(*) FROM prompts p JOIN sites s ON s.id = p.site_id\n"
            + "WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active' AND p.enabled = TRUE AND p.archived_at IS NULL;",
            Lf(SubscriptionLimitGuard.PromptCountSql));
        foreach (var column in new[] { "max_brands", "max_members", "max_prompts", "max_competitors_per_brand" })
            Assert.Equal(
                $"SELECT p.code, p.name, p.{column}\n"
                + "FROM tenant_subscriptions s\n"
                + "JOIN subscription_plans p ON p.code = IF(s.expires_at IS NOT NULL AND s.expires_at <= UTC_TIMESTAMP(6), 'free_trial', s.plan_code)\n"
                + "WHERE s.tenant_id = UUID_TO_BIN(@tenant);",
                Lf(SubscriptionLimitGuard.LimitSql(column)));
    }

    [Fact]
    public void TheSubscriptionViewEmitsExactlyTheUsageSqlItDidBeforeReferencingTheSharedFragments()
    {
        Assert.Equal(
            "SELECT (SELECT COUNT(*) FROM sites WHERE tenant_id = UUID_TO_BIN(@tenant) AND status = 'active'),\n"
            + "       (SELECT COUNT(*) FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND status IN ('active','invited')),\n"
            + "       (SELECT COUNT(*) FROM prompts p JOIN sites s ON s.id = p.site_id\n"
            + "        WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.status = 'active' AND p.enabled = TRUE AND p.archived_at IS NULL);",
            Lf(SubscriptionStore.UsageCountsSql));
    }

    [Fact]
    public void TheEffectivePlanExpressionOnlyDiffersInTheClock()
    {
        Assert.Equal("UTC_TIMESTAMP(6)", TenantUsageSql.DatabaseClock);
        Assert.Equal("IF(s.expires_at IS NOT NULL AND s.expires_at <= UTC_TIMESTAMP(6), 'free_trial', s.plan_code)",
            TenantUsageSql.EffectivePlan(TenantUsageSql.DatabaseClock));
        // The admin tenant list binds the application clock instead of the database clock.
        Assert.Equal("IF(s.expires_at IS NOT NULL AND s.expires_at <= @now, 'free_trial', s.plan_code)", TenantUsageSql.EffectivePlan("@now"));
    }

    // Raw string literals take their line breaks from the source file; compare on LF whatever the checkout uses.
    private static string Lf(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal);
}
