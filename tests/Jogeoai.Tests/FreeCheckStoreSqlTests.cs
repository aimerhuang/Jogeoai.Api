using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Tests.FreeCheckFakes;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

[CollectionDefinition("FreeCheck SQL", DisableParallelization = true)]
public sealed class FreeCheckSqlCollection;

public sealed class FreeCheckMySqlFactAttribute : FactAttribute
{
    public FreeCheckMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_FREE_CHECK_TEST_CONNECTION")))
            Skip = "需要已迁移至 096 的专用体检测试库 JOGEOAI_FREE_CHECK_TEST_CONNECTION。";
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
        var store = new FreeCheckStore(new MySqlDatabase(cs), Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = dailyLimit }), new Mail(), clock);
        return (cs, clock, store);
    }

    [FreeCheckMySqlFact]
    public async Task MissingSchemaDisablesTheFormAndRejectsCreationAndClaim()
    {
        // The metadata database on the test server is readable and has no application tables.
        var cs = new MySqlConnectionStringBuilder(ConnectionString()) { Database = "information_schema" }.ConnectionString;
        var store = new FreeCheckStore(new MySqlDatabase(cs), Options.Create(new FreeCheckOptions { Enabled = true }), new Mail());
        var unavailable = await store.AvailabilityAsync(null, default);
        Assert.Equal((false, "FREE_CHECK_SCHEMA_NOT_MIGRATED"), (unavailable.Available, unavailable.ReasonCode));
        Assert.Empty(unavailable.Platforms);
        var create = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, Contact(), null, default));
        var claim = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ClaimAsync(FreeCheckDefinition.NewToken(), Guid.NewGuid(), default));
        Assert.Equal(("FREE_CHECK_SCHEMA_NOT_MIGRATED", 503), (create.Code, create.StatusCode));
        Assert.Equal((create.Code, create.StatusCode), (claim.Code, claim.StatusCode));
    }

    [FreeCheckMySqlFact]
    public async Task OrderCreatesSnapshotAndExactlyOneTaskPerQuestionAndAvailablePlatform()
    {
        var (cs, clock, store) = await FixtureAsync();
        var available = await store.AvailabilityAsync(null, default);
        Assert.True(available.Available);
        Assert.Equal(3, available.QuestionCount);
        // User decision 2026-12-25: three platforms, three questions, nine answers.
        Assert.Equal(["doubao", "deepseek", "tencent_yuanbao"], available.Platforms.Select(p => p.Engine));
        var order = await store.CreateAsync(Input, Contact(), null, default);
        Assert.Equal(available.Platforms, order.Platforms);
        Assert.Equal(9, order.TotalChecks);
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
            SELECT v.prompt_snapshot, v.engine, t.question_snapshot, t.prompt_rule_version, t.fair_rank
            FROM visibility_checks v JOIN collector_tasks t ON t.check_id=v.id JOIN free_checks f ON f.run_id=t.run_id
            WHERE t.run_id=UUID_TO_BIN(@run) AND t.channel='consumer_app' AND t.status='pending'
              AND t.deadline_at=f.collect_deadline_at AND v.status='pending' AND v.capture_mode='app' AND v.answer_mode='fast'
              AND v.provider='app_collector' AND v.tenant_id=t.tenant_id AND v.prompt_version_id IS NOT NULL;
            """, ("@run", run));
        Assert.Equal(order.TotalChecks, checks.Count);
        // The queue rank is the question's place in the check, as for any brand: 1, 2, 3 on every platform.
        foreach (var (question, index) in FreeCheckRules.Prompts(Input).Select((question, index) => (question, index)))
            Assert.Equal(order.Platforms.Select(p => p.Engine).Order(), checks.Where(r => r[0] == question && r[2] == question
                && r[3] == AppPromptRules.RuleVersion.ToString(CultureInfo.InvariantCulture)
                && r[4] == (index + 1).ToString(CultureInfo.InvariantCulture)).Select(r => r[1]).Order());
    }

    // PRD R1: the email row is written with the check, waits for the report and holds the only plain copy of the token.
    [FreeCheckMySqlFact]
    public async Task OrderRegistersOneReportEmailWithTheTokenAndADayBoundKey()
    {
        var (cs, clock, store) = await FixtureAsync();
        var contact = new FreeCheckContact($" Buyer-{Guid.NewGuid():N}@Example.Test ", true);
        var email = contact.Email.Trim().ToLowerInvariant();
        var order = await store.CreateAsync(Input, contact, null, default);
        var day = clock.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var row = Assert.Single(await RowsAsync(cs, """
            SELECT e.email, e.email_masked, e.email_key = SHA2(CONCAT(@day, '|', @email), 256), DATE_FORMAT(e.local_date, '%Y-%m-%d'), e.report_token,
                   e.contact_consent, e.status, e.attempt_count, e.next_attempt_at = f.created_at, e.lease_until, e.sent_at, f.first_viewed_at
            FROM free_check_emails e JOIN free_checks f ON f.id = e.check_id WHERE f.token_hash = @hash;
            """, ("@hash", FreeCheckDefinition.HashToken(order.Token)), ("@day", day), ("@email", email)));
        Assert.Equal<IEnumerable<string?>>([email, "b***@example.test", "1", day, order.Token, "True", "waiting", "0", "1", null, null, null], row);
        Assert.False((await store.AvailabilityAsync(null, default)).Captcha is not null);
    }

    // PRD R1.2: one check a day per address, whatever its spelling or source; the refusal uses no quota, and the next day is open again.
    [FreeCheckMySqlFact]
    public async Task TheSameAddressIsServedOncePerDayAndConcurrentRequestsCannotBothPass()
    {
        var (_, clock, store) = await FixtureAsync();
        var contact = Contact();
        async Task<string> SubmitAsync(FreeCheckContact value, string? ip)
        {
            try { await store.CreateAsync(Input, value, ip, default); return "created"; }
            catch (FreeCheckLimitException ex) { Assert.Equal(2, ex.RetryAfterSeconds); return ex.Code; }
        }
        var before = (await store.AvailabilityAsync(null, default)).DailyRemaining;
        var both = await Task.WhenAll(SubmitAsync(contact, "203.0.113.20"), SubmitAsync(contact with { Email = contact.Email.ToUpperInvariant() }, "203.0.113.21"));
        Assert.Equal(["FREE_CHECK_EMAIL_LIMIT", "created"], both.Order(StringComparer.Ordinal));
        Assert.Equal(before - 1, (await store.AvailabilityAsync(null, default)).DailyRemaining);
        Assert.Equal("FREE_CHECK_EMAIL_LIMIT", await SubmitAsync(contact with { Email = contact.Email.Replace("@", "+geo@") }, "203.0.113.22"));
        Assert.Equal("created", await SubmitAsync(Contact(), null));
        clock.Now = clock.Now.AddSeconds(2);
        await store.CreateAsync(Input, contact, null, default);
    }

    // PRD R1.2 holds until local midnight, whatever has happened to the first mail and wherever the request comes from. 17:00Z is 01:00 of the next day in Beijing.
    [FreeCheckMySqlFact]
    public async Task TheAddressStaysUsedForTheLocalDayAlsoAfterItsMailIsClosed()
    {
        var (cs, clock, store) = await FixtureAsync();
        clock.Now = clock.Now.AddHours(1);
        var contact = Contact();
        var order = await store.CreateAsync(Input, contact, null, default);
        var id = Guid.Parse((await RowsAsync(cs, "SELECT BIN_TO_UUID(id) FROM free_checks WHERE token_hash=@hash;", ("@hash", FreeCheckDefinition.HashToken(order.Token))))[0][0]!);
        await new FreeCheckEmailStore(new MySqlDatabase(cs)).FailAsync(id, "TEST", default);
        async Task RefusedAsync()
        {
            var refused = await Assert.ThrowsAsync<FreeCheckLimitException>(() => store.CreateAsync(Input, contact, null, default));
            Assert.Equal(("FREE_CHECK_EMAIL_LIMIT", "这个邮箱今天已经提交过一次免费体检，请明天再试。"), (refused.Code, refused.Message));
        }
        await RefusedAsync();
        clock.Now = clock.Now.AddHours(23); // 23:59:58 of the same day in Beijing
        await RefusedAsync();
        clock.Now = clock.Now.AddSeconds(2);
        await store.CreateAsync(Input, contact, null, default);
    }

    // PRD R1.1: no address is taken when no report could be sent, and nothing reaches the database.
    [FreeCheckMySqlFact]
    public async Task AnUnconfiguredMailClosesTheFormWithItsOwnReason()
    {
        var mail = new Mail { IsConfigured = false };
        var store = new FreeCheckStore(new MySqlDatabase(ConnectionString()), Options.Create(new FreeCheckOptions { Enabled = true }), mail);
        var closed = await store.AvailabilityAsync(null, default);
        Assert.Equal((false, "FREE_CHECK_EMAIL_NOT_CONFIGURED"), (closed.Available, closed.ReasonCode));
        Assert.Equal("FREE_CHECK_EMAIL_NOT_CONFIGURED", Assert.Throws<CollectorStoreException>(store.EnsureOpen).Code);
        var refused = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, Contact(), null, default));
        Assert.Equal(("FREE_CHECK_EMAIL_NOT_CONFIGURED", 503), (refused.Code, refused.StatusCode));
        mail.IsConfigured = true;
        store.EnsureOpen();
        var disabled = new FreeCheckStore(new MySqlDatabase("Server=unused"), Options.Create(new FreeCheckOptions()), mail);
        Assert.Equal("FREE_CHECK_DISABLED", Assert.Throws<CollectorStoreException>(disabled.EnsureOpen).Code);
        Assert.Equal("FREE_CHECK_DISABLED", (await disabled.AvailabilityAsync(null, default)).ReasonCode);
        Assert.Equal("email", (await Assert.ThrowsAsync<FreeCheckInputException>(() => store.CreateAsync(Input, new("bad", false), null, default))).Field);
    }

    // PRD R4.1: written once, only after the report is ready.
    [FreeCheckMySqlFact]
    public async Task TheFirstViewIsRecordedOnceAndOnlyForAFinishedReport()
    {
        var (cs, _, store) = await FixtureAsync();
        var order = await store.CreateAsync(Input, Contact(), null, default);
        var hash = ("@hash", (object?)FreeCheckDefinition.HashToken(order.Token));
        async Task<string?> ViewedAsync() => (await RowsAsync(cs, "SELECT DATE_FORMAT(first_viewed_at, '%Y-%m-%d %H:%i:%s.%f') FROM free_checks WHERE token_hash=@hash;", hash))[0][0];
        await store.MarkViewedAsync(order.Token, default);
        Assert.Null(await ViewedAsync());
        await ExecAsync(cs, "UPDATE free_checks SET ready_at=UTC_TIMESTAMP(6) WHERE token_hash=@hash;", hash);
        await store.MarkViewedAsync(order.Token, default);
        var first = await ViewedAsync();
        // The time of reading, not one of the check's own times (this fixture lives in the future).
        Assert.InRange(DateTime.ParseExact(first!, "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        await Task.Delay(5);
        await store.MarkViewedAsync(order.Token, default);
        Assert.Equal(first, await ViewedAsync());
        // Unknown or malformed links change nothing and do not throw.
        await store.MarkViewedAsync(FreeCheckDefinition.NewToken(), default);
        await store.MarkViewedAsync("bad", default);
    }

    // PRD R2 / AC6: a check takes its turn like a brand. Its first question waits for the first prompt of a brand that asked earlier and goes
    // before that brand's second one; it neither jumps the whole queue nor waits for the brand to finish.
    [FreeCheckMySqlFact]
    public async Task TheCheckSharesTheQueueWithCustomerBrandsQuestionByQuestion()
    {
        var pool = new AppLeaseSqlTests.Pool(ConnectionString());
        // Tasks other cases left waiting are not part of this queue.
        await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE platform_code = 'doubao' AND deadline_at > UTC_TIMESTAMP(6);");
        var rig = AppCycleRunSqlTests.Build(pool.Cs, await SeedTenantAsync(pool.Cs));
        var brand = await AppLeaseSqlTests.CycleAsync(rig, "付费品牌", 3, "doubao");
        var order = await new FreeCheckStore(pool.Database, Options.Create(new FreeCheckOptions { Enabled = true, DailyLimit = 10000 }), new Mail())
            .CreateAsync(Input, Contact(), null, default);
        await pool.ExecAsync("""
            UPDATE collector_tasks SET created_at = IF(run_id = UUID_TO_BIN(@brand), '2026-01-01 00:00:00', '2026-01-01 00:00:01')
            WHERE run_id = UUID_TO_BIN(@brand) OR run_id = (SELECT run_id FROM free_checks WHERE token_hash = @hash);
            """, ("@brand", brand.Run.ToString()), ("@hash", FreeCheckDefinition.HashToken(order.Token)));
        var store = pool.Store(rig.Tenant, FreeCheckDefinition.TenantId);
        var (node, _) = await pool.NodeAsync("free-check-queue");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        await pool.AgePlatformAsync("doubao", 600);
        var labels = new List<string>();
        while ((await store.LeaseAsync(new AppLeaseCommand(node, binding, 60))).Task is { } task)
        {
            labels.Add(await pool.RowAsync("SELECT IF(tenant_id = UUID_TO_BIN(@check), 'check', 'brand'), fair_rank FROM collector_tasks WHERE id = UUID_TO_BIN(@id);",
                ("@check", FreeCheckDefinition.TenantId.ToString()), ("@id", task.Id.ToString())));
            await pool.FinishAsync(task.Id);
        }
        Assert.Equal(["brand|1", "check|1", "brand|2", "check|2", "brand|3", "check|3"], labels);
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
        var plain = await store.CreateAsync(Input, Contact(), null, default);
        Assert.Contains(plain.Platforms, p => p.Engine == "doubao");
        Assert.Equal(plain.Platforms.Select(p => $"{p.Engine}|fast|-").Order(StringComparer.Ordinal), await ModesAsync(plain.Token));
        if (!migrated) return;
        try
        {
            await AppSiteTargetsSqlTests.SwitchAnswerModeControlAsync(cs, true, "doubao");
            var controlled = await store.CreateAsync(Input, Contact(), null, default);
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
            try { await store.CreateAsync(Input, Contact(), client, default); return "created"; }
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
        await store.CreateAsync(Input, Contact(), ip, default);
        Assert.Equal("FREE_CHECK_IP_LIMIT", (await store.AvailabilityAsync(ip, default)).ReasonCode);
    }

    [FreeCheckMySqlFact]
    public async Task ClaimIsFirstWriterOnlyAndSubsequentCreationArchivesExpiredBrandWithoutRemovingHistory()
    {
        var (cs, clock, store) = await FixtureAsync();
        var order = await store.CreateAsync(Input, Contact(), null, default);
        var user = Guid.NewGuid();
        await store.ClaimAsync(order.Token, user, default);
        await store.ClaimAsync(order.Token, Guid.NewGuid(), default);
        Assert.Equal(user.ToString(), (await RowsAsync(cs, "SELECT BIN_TO_UUID(claimed_user_id) FROM free_checks WHERE token_hash=@hash AND claimed_at IS NOT NULL;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token))))[0][0]);
        clock.Now = order.ExpiresAt;
        // One creation archives at most 20 checks, oldest first. Checks other cases left behind must not take these places.
        await ExecAsync(cs, "UPDATE free_checks SET site_archived_at=UTC_TIMESTAMP(6) WHERE site_archived_at IS NULL AND token_hash<>@hash;",
            ("@hash", FreeCheckDefinition.HashToken(order.Token)));
        var expired = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ClaimAsync(order.Token, user, default));
        Assert.Equal(("FREE_CHECK_EXPIRED", 410), (expired.Code, expired.StatusCode));
        await store.CreateAsync(Input, Contact(), null, default);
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
        Assert.Contains(original.Platforms, p => p.Engine == "deepseek");
        const string pauseReason = "free_check_test";
        try
        {
            await ExecAsync(cs, """
                UPDATE model_visibility SET enabled=FALSE WHERE engine='deepseek';
                UPDATE collector_app_platform_states SET paused_at=UTC_TIMESTAMP(6), pause_reason=@reason WHERE platform_code='doubao' AND paused_at IS NULL;
                """, ("@reason", pauseReason));
            var subset = await store.CreateAsync(Input, Contact(), null, default);
            // The remaining platform is asked alone: no other platform stands in for the missing ones.
            Assert.Equal(["tencent_yuanbao"], subset.Platforms.Select(p => p.Engine));
            Assert.Equal(3, subset.TotalChecks);
            await ExecAsync(cs, "UPDATE collector_app_platform_states SET paused_at=UTC_TIMESTAMP(6), pause_reason=@reason WHERE paused_at IS NULL;",
                ("@reason", pauseReason));
            var availability = await store.AvailabilityAsync(null, default);
            Assert.Equal((false, "FREE_CHECK_UNAVAILABLE", original.DailyRemaining - 1),
                (availability.Available, availability.ReasonCode, availability.DailyRemaining));
            var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.CreateAsync(Input, Contact(), null, default));
            Assert.Equal(("FREE_CHECK_UNAVAILABLE", 503), (error.Code, error.StatusCode));
            Assert.Equal(availability.DailyRemaining, (await store.AvailabilityAsync(null, default)).DailyRemaining);
        }
        finally
        {
            await ExecAsync(cs, """
                UPDATE collector_app_platform_states SET paused_at=NULL, pause_reason=NULL WHERE pause_reason=@reason;
                UPDATE model_visibility SET enabled=TRUE WHERE engine='deepseek';
                """, ("@reason", pauseReason));
        }
    }
}
