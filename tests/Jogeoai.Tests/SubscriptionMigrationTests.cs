using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>024 套餐结构与种子、031 专业版权益升级、081 三档目录与价格的精确迁移合同。</summary>
public sealed class SubscriptionMigrationTests
{
    private static string Load()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../db/migrations/024_subscription_plans.sql"));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Migration031OnlyAssignsProBrandAndMemberLimitsWithoutChangingOtherState()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../db/migrations/031_pro_plan_brand_member_limits.sql"));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        var sql = File.ReadAllText(path);
        var statements = System.Text.RegularExpressions.Regex.Replace(sql, @"--[^\r\n]*", "");
        statements = System.Text.RegularExpressions.Regex.Replace(statements, @"\s+", " ").Trim();

        // 精确单条赋值保证重复执行不累加权益，也不会触及周期、积分、其他套餐或其他列。
        Assert.Equal("UPDATE subscription_plans SET max_brands = 20, max_members = 20 WHERE code = 'pro';", statements);
    }

    [Fact]
    public void Migration024CreatesCatalogSubscriptionEventAndCodeTables()
    {
        var sql = Load();

        foreach (var table in new[] { "subscription_plans", "tenant_subscriptions", "subscription_events", "plan_code_batches", "plan_codes" })
            Assert.Contains($"CREATE TABLE IF NOT EXISTS {table}", sql, StringComparison.Ordinal);

        // 套餐编码固定、二进制排序；一租户一行订阅。
        Assert.Contains("code VARCHAR(32) COLLATE utf8mb4_0900_bin NOT NULL PRIMARY KEY", sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE KEY uq_tenant_subscriptions_tenant (tenant_id)", sql, StringComparison.Ordinal);
        Assert.Contains("KEY ix_tenant_subscriptions_due (period_ends_at, expires_at)", sql, StringComparison.Ordinal);
        Assert.Contains("FOREIGN KEY (plan_code) REFERENCES subscription_plans (code)", sql, StringComparison.Ordinal);
        Assert.Contains("source IN ('registration','migration','redeem','admin','expiry')", sql, StringComparison.Ordinal);
        Assert.Contains("period_captured_baseline DECIMAL(18,3)", sql, StringComparison.Ordinal);

        // 卡密只存哈希与末 4 位，状态为 CHECK 约束的 VARCHAR。
        Assert.Contains("code_sha256 CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE KEY uq_plan_codes_sha (code_sha256)", sql, StringComparison.Ordinal);
        Assert.Contains("code_hint VARCHAR(8) NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("status IN ('unused','redeemed','revoked')", sql, StringComparison.Ordinal);
        Assert.Contains("months BETWEEN 1 AND 36", sql, StringComparison.Ordinal);
        Assert.Contains("quantity BETWEEN 1 AND 500", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("code_plaintext", sql, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("('registration','migration','redeem','admin_assign','expire_downgrade','period_rollover','plan_updated')", sql, StringComparison.Ordinal);
        Assert.Contains("KEY ix_subscription_events_tenant_created (tenant_id, created_at, id)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration024SeedsFivePlansMatchingTheCatalog()
    {
        var sql = Load();

        Assert.Contains("INSERT IGNORE INTO subscription_plans", sql, StringComparison.Ordinal);
        Assert.Contains("('free_trial', '免费体验版', '新注册默认，体验 GEO 核心能力', 0, FALSE, 1, 1, 20, 2,", sql, StringComparison.Ordinal);
        Assert.Contains("500, 0, 1, 3, TRUE, TRUE, TRUE, FALSE, TRUE", sql, StringComparison.Ordinal);
        Assert.Contains("('starter', '入门版', '中小企业 / 个人品牌首次体验 GEO', 10, FALSE, 1, 3, 100, 2,", sql, StringComparison.Ordinal);
        Assert.Contains("0, 6400, 1, 3, TRUE, TRUE, TRUE, FALSE, TRUE", sql, StringComparison.Ordinal);
        Assert.Contains("('basic', '基础版', '渠道伙伴、代运营机构和多品牌团队', 20, TRUE, 3, 10, NULL, 3,", sql, StringComparison.Ordinal);
        Assert.Contains("0, 42000, 3, 6, TRUE, TRUE, TRUE, FALSE, TRUE", sql, StringComparison.Ordinal);
        Assert.Contains("('standard', '标准版', '成长型企业建设品牌 AEO 全链路', 30, FALSE, 3, 10, NULL, 5,", sql, StringComparison.Ordinal);
        Assert.Contains("0, 350000, 3, 6, TRUE, TRUE, TRUE, TRUE, TRUE", sql, StringComparison.Ordinal);
        Assert.Contains("('pro', '专业版', '大型企业和集团客户全维度 AI 营销', 40, FALSE, 5, 20, NULL, 10,", sql, StringComparison.Ordinal);
        Assert.Contains("0, 1250000, 3, 6, TRUE, TRUE, TRUE, TRUE, TRUE", sql, StringComparison.Ordinal);
        Assert.Equal(5, sql.Split("TRUE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))").Length - 1);
    }

    [Fact]
    public void Migration024GuardsLedgerExpireTypeAndBackfillsTenantsWithoutLedgerWrites()
    {
        var sql = Load();

        Assert.Contains("DROP PROCEDURE IF EXISTS jogeoai_024_subscription_plans", sql, StringComparison.Ordinal);
        Assert.Contains("CALL jogeoai_024_subscription_plans();", sql, StringComparison.Ordinal);
        Assert.Contains("information_schema.check_constraints", sql, StringComparison.Ordinal);
        Assert.Contains("constraint_name = 'ck_credit_ledger_type' AND check_clause NOT LIKE '%expire%'", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE credit_ledger DROP CHECK ck_credit_ledger_type", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (entry_type IN ('grant','reserve','capture','release','reversal','expire'))", sql, StringComparison.Ordinal);

        // 回填：每个没有订阅的租户补一行免费体验版，来源 migration；不碰账本与余额。
        var backfill = sql[sql.IndexOf("INSERT INTO tenant_subscriptions", StringComparison.Ordinal)..];
        Assert.Contains("'free_trial', 'migration', t.created_at, NULL, 0, NULL, NULL,", backfill, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN tenant_subscriptions s ON s.tenant_id = t.id", backfill, StringComparison.Ordinal);
        Assert.Contains("WHERE s.id IS NULL", backfill, StringComparison.Ordinal);
        Assert.DoesNotContain("credit_ledger", backfill, StringComparison.Ordinal);
        // 只读 credit_accounts 取消耗基线，不改余额；早期按 0 回填的行由幂等 UPDATE 修复。
        Assert.Contains("LEFT JOIN credit_accounts ca ON ca.tenant_id = t.id", backfill, StringComparison.Ordinal);
        Assert.Contains("COALESCE(ca.lifetime_captured, 0)", backfill, StringComparison.Ordinal);
        Assert.Contains("SET s.period_captured_baseline = ca.lifetime_captured", backfill, StringComparison.Ordinal);
        Assert.Contains("WHERE s.source = 'migration' AND s.period_index = 0 AND s.period_captured_baseline = 0 AND ca.lifetime_captured > 0", backfill, StringComparison.Ordinal);
        Assert.DoesNotContain("INSERT INTO credit_accounts", sql, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ENUM(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE credit_accounts", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static string LoadStatements(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations/" + relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        var sql = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"--[^\r\n]*", "");
        return System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ").Trim();
    }

    [Fact]
    public void Migration081AddsNullablePricingColumnsAndAssignsTheThreeTierCatalog()
    {
        var sql = LoadStatements("081_plan_catalog_pricing.sql");

        // 价格列只做加法、可空（NULL = 未定价 / 不提供该周期），重放时跳过已存在的列与约束。
        Assert.Contains("ADD COLUMN monthly_price DECIMAL(12,2) NULL", sql, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN quarterly_discount DECIMAL(4,3) NULL", sql, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN yearly_discount DECIMAL(4,3) NULL", sql, StringComparison.Ordinal);
        Assert.Equal(3, sql.Split("IF NOT EXISTS (SELECT 1 FROM information_schema.columns").Length - 1);
        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints", sql, StringComparison.Ordinal);

        // 体验版 1 / 10、基础版 1 / 20（¥189，季付 8.8 折、年付 7.8 折）、专业版 3 / 60（价格未定），入门版与标准版停用。
        Assert.Contains("SET name = '体验版', max_brands = 1, max_prompts = 10, monthly_price = 0, quarterly_discount = NULL, yearly_discount = NULL, updated_at = UTC_TIMESTAMP(6) WHERE code = 'free_trial';", sql, StringComparison.Ordinal);
        Assert.Contains("enabled = TRUE, max_brands = 1, max_prompts = 20, monthly_price = 189, quarterly_discount = 0.880, yearly_discount = 0.780, updated_at = UTC_TIMESTAMP(6) WHERE code = 'basic';", sql, StringComparison.Ordinal);
        Assert.Contains("enabled = TRUE, max_brands = 3, max_prompts = 60, monthly_price = NULL, quarterly_discount = 0.880, yearly_discount = 0.780, updated_at = UTC_TIMESTAMP(6) WHERE code = 'pro';", sql, StringComparison.Ordinal);
        Assert.Contains("SET enabled = FALSE, updated_at = UTC_TIMESTAMP(6) WHERE code IN ('starter', 'standard');", sql, StringComparison.Ordinal);

        // 不改积分、成员、竞品，不触及订阅、账本或卡密。
        foreach (var forbidden in new[] { "signup_credits", "monthly_credits =", "max_members", "max_competitors_per_brand",
                     "tenant_subscriptions SET", "credit_", "plan_codes", "DELETE FROM", "DROP TABLE", "DROP COLUMN" })
            Assert.DoesNotContain(forbidden, sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rollback081DropsPricingAndRestoresTheSeedCatalog()
    {
        var sql = LoadStatements("rollback/081_plan_catalog_pricing_rollback.sql");

        foreach (var column in new[] { "monthly_price", "quarterly_discount", "yearly_discount" })
            Assert.Contains($"ALTER TABLE subscription_plans DROP COLUMN {column};", sql, StringComparison.Ordinal);
        Assert.Contains("DROP CHECK ck_subscription_plans_pricing", sql, StringComparison.Ordinal);
        Assert.Contains("SET name = '免费体验版', max_brands = 1, max_prompts = 20", sql, StringComparison.Ordinal);
        Assert.Contains("max_brands = 3, max_prompts = NULL", sql, StringComparison.Ordinal);
        Assert.Contains("max_brands = 20, max_prompts = NULL", sql, StringComparison.Ordinal);
        Assert.Contains("SET enabled = TRUE, updated_at = UTC_TIMESTAMP(6) WHERE code IN ('starter', 'standard');", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration083OnlyAssignsBasicAndProPriceAndMonthlyCredits()
    {
        var sql = LoadStatements("083_plan_price_credits.sql");
        Assert.Equal(
            "UPDATE subscription_plans SET monthly_price = 88, monthly_credits = 6400, updated_at = UTC_TIMESTAMP(6) WHERE code = 'basic'; " +
            "UPDATE subscription_plans SET monthly_price = 189, monthly_credits = 16800, updated_at = UTC_TIMESTAMP(6) WHERE code = 'pro';", sql);

        var rollback = LoadStatements("rollback/083_plan_price_credits_rollback.sql");
        Assert.Equal(
            "UPDATE subscription_plans SET monthly_price = 189, monthly_credits = 42000, updated_at = UTC_TIMESTAMP(6) WHERE code = 'basic'; " +
            "UPDATE subscription_plans SET monthly_price = NULL, monthly_credits = 1250000, updated_at = UTC_TIMESTAMP(6) WHERE code = 'pro';", rollback);
    }

    private static PlanPricingView Pricing(string? price, string? quarterly, string? yearly)
    {
        static decimal? Parse(string? value) => value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        return new PlanPricingView(Parse(price), Parse(quarterly), Parse(yearly));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("0", null, null)]
    [InlineData("189", "0.88", "0.78")]
    [InlineData("189.00", "0.880", "0.780")]
    [InlineData("1000000", "1", "0.001")]
    public void PricingValidationAcceptsNullFreeAndDiscountedPrices(string? price, string? quarterly, string? yearly)
        => SubscriptionStore.ValidatePricing(Pricing(price, quarterly, yearly));

    [Theory]
    [InlineData("-1", null, null)]
    [InlineData("1000001", null, null)]
    [InlineData("189.001", null, null)]
    [InlineData("189", "0", null)]
    [InlineData("189", null, "1.01")]
    [InlineData("189", "0.8805", null)]
    public void PricingValidationRejectsOutOfRangeValues(string? price, string? quarterly, string? yearly)
    {
        var error = Assert.Throws<CollectorStoreException>(() => SubscriptionStore.ValidatePricing(Pricing(price, quarterly, yearly)));
        Assert.Equal((400, "INVALID_PLAN"), (error.StatusCode, error.Code));
    }
}
