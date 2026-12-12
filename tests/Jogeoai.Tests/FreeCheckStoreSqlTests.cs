using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

[CollectionDefinition("FreeCheck SQL", DisableParallelization = true)]
public sealed class FreeCheckSqlCollection;

public sealed class FreeCheckMySqlFactAttribute : FactAttribute
{
    public FreeCheckMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_FREE_CHECK_TEST_CONNECTION")))
            Skip = "需要已迁移至 059 的专用体检测试库 JOGEOAI_FREE_CHECK_TEST_CONNECTION。";
    }
}

[Collection("FreeCheck SQL")]
public sealed class FreeCheckStoreSqlTests
{
    private static readonly FreeCheckInput Input = new("青山牌", "羽绒服", "白鹭牌");
    internal static string ConnectionString()
    {
        var cs = Environment.GetEnvironmentVariable("JOGEOAI_FREE_CHECK_TEST_CONNECTION")!;
        var name = new MySqlConnectionStringBuilder(cs).Database;
        Assert.StartsWith("jogeoai_free_check_", name);
        Assert.Contains("_test", name);
        return cs;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(string Cs, Clock Clock, FreeCheckStore Store)> FixtureAsync(int dailyLimit = 20)
    {
        var cs = ConnectionString();
        // Reserve a future quota day for this fixture, also on repeated runs against the same dedicated test database.
        var day = (await RowsAsync(cs, """
            SELECT DATE_FORMAT(GREATEST(COALESCE(MAX(local_date), '2040-01-01'), '2040-01-01') + INTERVAL 1 DAY, '%Y-%m-%d')
            FROM free_checks;
            """))[0][0];
        var clock = new Clock(DateTimeOffset.ParseExact(day + "T15:59:58Z", "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal));
        var store = new FreeCheckStore(new MySqlDatabase(cs), Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = dailyLimit }), clock);
        return (cs, clock, store);
    }

    [FreeCheckMySqlFact]
    public async Task MissingSchemaDisablesTheFormAndRejectsCreationAndClaim()
    {
        // The metadata database on the test server is readable and has no application tables.
        var cs = new MySqlConnectionStringBuilder(ConnectionString()) { Database = "information_schema" }.ConnectionString;
        var store = new FreeCheckStore(new MySqlDatabase(cs), Options.Create(new FreeCheckOptions { Enabled = true }));
        var unavailable = await store.AvailabilityAsync(null, default);
        Assert.Equal((false, "FREE_CHECK_SCHEMA_NOT_MIGRATED"), (unavailable.Available, unavailable.ReasonCode));
        Assert.Empty(unavailable.Platforms);
        var create = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, null, default));
        var claim = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ClaimAsync(FreeCheckDefinition.NewToken(), Guid.NewGuid(), default));
        Assert.Equal(("FREE_CHECK_SCHEMA_NOT_MIGRATED", 503), (create.Code, create.StatusCode));
        Assert.Equal((create.Code, create.StatusCode), (claim.Code, claim.StatusCode));
    }

    [FreeCheckMySqlFact]
    public async Task OrderCreatesSnapshotAndExactlyOnePriorityTaskPerQuestionAndAvailablePlatform()
    {
        var (cs, clock, store) = await FixtureAsync();
        var available = await store.AvailabilityAsync(null, default);
        Assert.True(available.Available);
        Assert.Equal(3, available.QuestionCount);
        Assert.Equal(["doubao", "deepseek", "tencent_yuanbao", "qwen", "kimi", "zhipu_qingyan"],
            available.Platforms.Select(p => p.Engine));
        var order = await store.CreateAsync(Input, null, default);
        Assert.Equal(available.Platforms, order.Platforms);
        Assert.Equal(available.Platforms.Count * 3, order.TotalChecks);
        Assert.Equal(clock.Now.AddMinutes(90), order.CollectDeadlineAt);
        Assert.Equal(clock.Now.AddDays(30), order.ExpiresAt);
        var registration = Assert.Single(await RowsAsync(cs, """
            SELECT BIN_TO_UUID(f.site_id), BIN_TO_UUID(f.run_id), BIN_TO_UUID(r.tenant_id), r.requested_by,
                   r.idempotency_key = CONCAT('free-check:', LOWER(HEX(f.id))), r.total_checks, r.subject_config_version,
                   s.host, s.status, f.client_key, f.prompt_template_version
            FROM free_checks f JOIN visibility_runs r ON r.id = f.run_id JOIN sites s ON s.id = f.site_id
            WHERE f.token_hash = @hash;
            """, ("@hash", FreeCheckDefinition.HashToken(order.Token))));
        Assert.Equal<IEnumerable<string?>>([FreeCheckDefinition.TenantId.ToString(), "free-check", "1", order.TotalChecks.ToString(), "1", null,
            "active", null, FreeCheckDefinition.TemplateVersion], registration[2..]);
        var site = registration[0]!;
        var run = registration[1]!;
        var ordinaryTenant = await SeedTenantAsync(cs);
        var ordinarySite = await SeedBrandAsync(cs, ordinaryTenant, "文章监控品牌", null, "zh-CN", "2026-12-01");
        var monitoring = new ArticleLinkMonitoringStore(new MySqlDatabase(cs), StudioFakes.Unused<IManagementStore>(),
            StudioFakes.Unused<IArticleSourceReader>(), NullLogger<ArticleLinkMonitoringStore>.Instance);
        var discoverySites = await monitoring.ListSitesAsync();
        Assert.Contains((ordinaryTenant, ordinarySite), discoverySites);
        Assert.DoesNotContain(discoverySites, entry => entry.TenantId == FreeCheckDefinition.TenantId);
        var counts = Assert.Single(await RowsAsync(cs, """
            SELECT (SELECT COUNT(*) FROM prompts WHERE site_id=UUID_TO_BIN(@site)),
                   (SELECT COUNT(*) FROM prompt_versions WHERE site_id=UUID_TO_BIN(@site)),
                   (SELECT COUNT(*) FROM competitors WHERE site_id=UUID_TO_BIN(@site)),
                   (SELECT COUNT(*) FROM subject_terms WHERE site_id=UUID_TO_BIN(@site)),
                   (SELECT COUNT(*) FROM subject_config_revisions WHERE site_id=UUID_TO_BIN(@site) AND version=1),
                   (SELECT COUNT(*) FROM run_engines WHERE run_id=UUID_TO_BIN(@run)),
                   (SELECT COUNT(*) FROM visibility_checks WHERE run_id=UUID_TO_BIN(@run)),
                   (SELECT COUNT(*) FROM collector_tasks WHERE run_id=UUID_TO_BIN(@run)),
                   (SELECT COUNT(*) FROM provider_tasks WHERE run_id=UUID_TO_BIN(@run)),
                   (SELECT COUNT(*) FROM monitoring_credit_items i JOIN visibility_checks v ON v.id=i.check_id WHERE v.run_id=UUID_TO_BIN(@run));
            """, ("@site", site), ("@run", run)));
        Assert.Equal<IEnumerable<string?>>(["3", "3", "1", "2", "1", available.Platforms.Count.ToString(), order.TotalChecks.ToString(),
            order.TotalChecks.ToString(), "0", "0"], counts);
        var checks = await RowsAsync(cs, """
            SELECT v.prompt_snapshot, v.engine, t.question_snapshot, t.prompt_rule_version
            FROM visibility_checks v JOIN collector_tasks t ON t.check_id=v.id JOIN free_checks f ON f.run_id=t.run_id
            WHERE t.run_id=UUID_TO_BIN(@run) AND t.channel='consumer_app' AND t.fair_rank=0 AND t.status='pending'
              AND t.deadline_at=f.collect_deadline_at AND v.status='pending' AND v.capture_mode='app' AND v.answer_mode='fast'
              AND v.provider='app_collector' AND v.tenant_id=t.tenant_id AND v.prompt_version_id IS NOT NULL;
            """, ("@run", run));
        Assert.Equal(order.TotalChecks, checks.Count);
        foreach (var question in FreeCheckRules.Prompts(Input))
            Assert.Equal(order.Platforms.Select(p => p.Engine).Order(), checks.Where(r => r[0] == question && r[2] == question
                && r[3] == AppPromptRules.RuleVersion.ToString(CultureInfo.InvariantCulture)).Select(r => r[1]).Order());
    }

    // 12-12-app-answer-mode-deep: the free check never offers deep thinking. Its checks stay fast; a task carries the required
    // mode "fast" only on a platform whose answer-mode switch is on (migration 075), and none at all otherwise or before 075.
    [FreeCheckMySqlFact]
    public async Task TheFreeCheckStaysFastAndOnlyFollowsThePlatformSwitch()
    {
        var (cs, _, store) = await FixtureAsync();
        var migrated = (await AppAnswerModeMigrationTests.AddedColumnsAsync(cs)).Length == 3;
        async Task<string[]> ModesAsync(string token) => (await RowsAsync(cs, $"""
            SELECT DISTINCT CONCAT_WS('|', v.engine, v.answer_mode, {(migrated ? "COALESCE(t.required_answer_mode, '-')" : "'-'")})
            FROM free_checks f JOIN visibility_checks v ON v.run_id = f.run_id JOIN collector_tasks t ON t.check_id = v.id
            WHERE f.token_hash = @hash ORDER BY 1;
            """, ("@hash", FreeCheckDefinition.HashToken(token)))).Select(row => row[0]!).ToArray();
        var plain = await store.CreateAsync(Input, null, default);
        Assert.Contains(plain.Platforms, p => p.Engine == "doubao");
        Assert.Equal(plain.Platforms.Select(p => $"{p.Engine}|fast|-").Order(StringComparer.Ordinal), await ModesAsync(plain.Token));
        if (!migrated) return;
        try
        {
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "doubao");
            var controlled = await store.CreateAsync(Input, null, default);
            Assert.Equal(plain.Platforms, controlled.Platforms);
            Assert.Equal(controlled.Platforms.Select(p => $"{p.Engine}|fast|{(p.Engine == "doubao" ? "fast" : "-")}").Order(StringComparer.Ordinal),
                await ModesAsync(controlled.Token));
            // The order placed before the switch was turned on is not rewritten.
            Assert.Equal(plain.Platforms.Select(p => $"{p.Engine}|fast|-").Order(StringComparer.Ordinal), await ModesAsync(plain.Token));
        }
        finally { await AppSiteTargetsSqlTests.ResetAnswerModeControlAsync(cs); }
    }

    [FreeCheckMySqlFact]
    public async Task ConcurrentRequestsSerializeAtQuotaAndUnknownIpOnlyConsumesGlobalQuota()
    {
        var (cs, clock, store) = await FixtureAsync(dailyLimit: 3);
        const string ip = "203.0.113.14";
        async Task<string> SubmitAsync(string? client)
        {
            try { await store.CreateAsync(Input, client, default); return "created"; }
            catch (FreeCheckLimitException ex) { Assert.Equal(2, ex.RetryAfterSeconds); return ex.Code; }
        }
        var sameIp = await Task.WhenAll(SubmitAsync(ip), SubmitAsync(ip));
        Assert.Equal(["FREE_CHECK_IP_LIMIT", "created"], sameIp.Order(StringComparer.Ordinal));
        Assert.Equal("FREE_CHECK_IP_LIMIT", (await store.AvailabilityAsync(ip, default)).ReasonCode);
        var unknownIp = await Task.WhenAll(SubmitAsync(null), SubmitAsync(null), SubmitAsync(null));
        Assert.Equal(["FREE_CHECK_DAILY_LIMIT", "created", "created"], unknownIp.Order(StringComparer.Ordinal));
        var exhausted = await store.AvailabilityAsync(null, default);
        Assert.False(exhausted.Available);
        Assert.Equal(("FREE_CHECK_DAILY_LIMIT", 0), (exhausted.ReasonCode, exhausted.DailyRemaining));
        var day = clock.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var counts = Assert.Single(await RowsAsync(cs, """
            SELECT COUNT(*), COUNT(client_key), SUM(client_key = SHA2(CONCAT(@day, '|', @ip), 256)) FROM free_checks WHERE local_date=@day;
            """, ("@day", day), ("@ip", ip)));
        Assert.Equal<IEnumerable<string?>>(["3", "1", "1"], counts);
        clock.Now = clock.Now.AddSeconds(2);
        Assert.Equal(3, (await store.AvailabilityAsync(ip, default)).DailyRemaining);
        await store.CreateAsync(Input, ip, default);
        Assert.Equal("FREE_CHECK_IP_LIMIT", (await store.AvailabilityAsync(ip, default)).ReasonCode);
    }

    [FreeCheckMySqlFact]
    public async Task ClaimIsFirstWriterOnlyAndSubsequentCreationArchivesExpiredBrandWithoutRemovingHistory()
    {
        var (cs, clock, store) = await FixtureAsync();
        var order = await store.CreateAsync(Input, null, default);
        var user = Guid.NewGuid();
        await store.ClaimAsync(order.Token, user, default);
        await store.ClaimAsync(order.Token, Guid.NewGuid(), default);
        Assert.Equal(user.ToString(), (await RowsAsync(cs, "SELECT BIN_TO_UUID(claimed_user_id) FROM free_checks WHERE token_hash=@hash AND claimed_at IS NOT NULL;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))))[0][0]);
        clock.Now = order.ExpiresAt;
        var expired = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ClaimAsync(order.Token, user, default));
        Assert.Equal(("FREE_CHECK_EXPIRED", 410), (expired.Code, expired.StatusCode));
        await store.CreateAsync(Input, null, default);
        var archived = Assert.Single(await RowsAsync(cs, """
            SELECT s.status, COUNT(v.id) FROM free_checks f JOIN sites s ON s.id=f.site_id
            JOIN visibility_checks v ON v.run_id=f.run_id WHERE f.token_hash=@hash AND f.site_archived_at IS NOT NULL GROUP BY s.status;
            """, ("@hash", FreeCheckDefinition.HashToken(order.Token))));
        Assert.Equal<IEnumerable<string?>>(["archived", order.TotalChecks.ToString()], archived);
    }

    [FreeCheckMySqlFact]
    public async Task PausedOrHiddenPlatformsAreOmittedAndNoPlatformRollsBackWithoutUsingQuota()
    {
        var (cs, _, store) = await FixtureAsync();
        var original = await store.AvailabilityAsync(null, default);
        Assert.Contains(original.Platforms, p => p.Engine == "doubao");
        Assert.Contains(original.Platforms, p => p.Engine == "kimi");
        const string pauseReason = "free_check_test";
        try
        {
            await ExecAsync(cs, """
                UPDATE model_visibility SET enabled=FALSE WHERE engine='kimi';
                UPDATE collector_app_platform_states SET paused_at=UTC_TIMESTAMP(6), pause_reason=@reason WHERE platform_code='doubao' AND paused_at IS NULL;
                """, ("@reason", pauseReason));
            var subset = await store.CreateAsync(Input, null, default);
            Assert.Equal(original.Platforms.Where(p => p.Engine is not ("doubao" or "kimi")), subset.Platforms);
            await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at=UTC_TIMESTAMP(6), pause_reason=@reason WHERE paused_at IS NULL;",
                ("@reason", pauseReason));
            var availability = await store.AvailabilityAsync(null, default);
            Assert.Equal((false, "FREE_CHECK_UNAVAILABLE", original.DailyRemaining - 1),
                (availability.Available, availability.ReasonCode, availability.DailyRemaining));
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, null, default));
            Assert.Equal(("FREE_CHECK_UNAVAILABLE", 503), (error.Code, error.StatusCode));
            Assert.Equal(availability.DailyRemaining, (await store.AvailabilityAsync(null, default)).DailyRemaining);
        }
        finally
        {
            await ExecAsync(cs, """
                UPDATE collector_app_platform_states SET paused_at=NULL, pause_reason=NULL WHERE pause_reason=@reason;
                UPDATE model_visibility SET enabled=TRUE WHERE engine='kimi';
                """, ("@reason", pauseReason));
        }
    }
}
