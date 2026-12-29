using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Infrastructure.SiteReports;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using static Jogeoai.Tests.SiteReportFakes;

namespace Jogeoai.Tests;

/// <summary>需要已迁移至 097 的专用库 jogeoai_site_report_test*（JOGEOAI_SITE_REPORT_TEST_CONNECTION）；未配置时跳过，绝不连接业务库。</summary>
public sealed class SiteReportMySqlFactAttribute : FactAttribute
{
    public SiteReportMySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOGEOAI_SITE_REPORT_TEST_CONNECTION")))
            Skip = "需要已迁移至 097 的专用测试库 JOGEOAI_SITE_REPORT_TEST_CONNECTION。";
    }
}

/// <summary>
/// 官网诊断报告的 SQL 回归：领取、归到品牌、生成、付费、退回、清理与计量，含真实并发。诊断与 PDF 用替身，不访问网站，不调用模型。
/// 每个用例用自己的团队；没有执行 097 的情形靠临时改列名模拟，所以这些用例在同一个类里依次执行。
/// </summary>
public sealed class SiteReportSqlTests
{
    // Fixtures

    private sealed class Team
    {
        internal required string Cs { get; init; }
        internal required MySqlDatabase Database { get; init; }
        internal Guid Id { get; } = Guid.NewGuid();
        internal Guid User { get; } = Guid.NewGuid();
        internal Guid Site { get; set; }
        internal string Domain => $"{Id:N}.example.test";
        internal SiteReportStore Store => new(Database);
        internal SiteCheckSnapshotStore Snapshots => new(Database);
        internal ManagementStore Management => new(Database);

        internal SiteReportService Service(ISiteDiagnosisRunner? runner = null, ISiteReportPdfRenderer? pdf = null) =>
            new(Store, runner ?? Runner.Complete(), NullLogger<SiteReportService>.Instance, pdf ?? new Pdf());

        internal async Task<Guid> SnapshotAsync(string? url = null)
        {
            var id = Guid.NewGuid();
            Assert.True(await Snapshots.SaveAsync(new(id, Result(url ?? "https://somewhere.example.test/"), Diagnosis())));
            return id;
        }

        internal SiteReportOrder Order(string key, string? host = null) => new(Id, Site, User, host, key);
        internal Task<string> OneAsync(string sql, params (string, object?)[] parameters) => SiteReportSqlTests.OneAsync(Cs, sql, [.. parameters, ("@tenant", Id)]);
        internal Task ExecAsync(string sql, params (string, object?)[] parameters) => SiteReportSqlTests.ExecAsync(Cs, sql, [.. parameters, ("@tenant", Id)]);

        // available|reserved|captured in total
        internal Task<string> AccountAsync() => OneAsync("SELECT CONCAT_WS('|', available_credits + 0, reserved_credits + 0, lifetime_captured + 0) FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);");
        internal Task<string> LedgerAsync() => OneAsync("SELECT COALESCE(GROUP_CONCAT(entry_type, ':', amount + 0 ORDER BY created_at, entry_type DESC), '') FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_report_id IS NOT NULL;");

        internal async Task<SiteReportRecord> SettledAsync(Guid report)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (await Store.FindAsync(Id, Site, report) is { Status: not SiteReportStatus.Generating } done) return done;
                await Task.Delay(25);
            }
            throw new TimeoutException();
        }

        internal async Task<Guid> BrandAsync(string name, string? host, string created, params string[] additional)
        {
            var site = Guid.NewGuid();
            await ExecAsync("""
                INSERT INTO sites (id, tenant_id, host, display_name, report_title, status, created_at, updated_at) VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), @host, @name, @name, 'active', @created, @created);
                INSERT INTO site_brand_settings (site_id, tenant_id, default_country, default_locale, time_zone, subject_config_version, created_at, updated_at)
                VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), 'CN', 'zh-CN', 'Asia/Shanghai', 0, @created, @created);
                """, ("@site", site), ("@host", host), ("@name", name), ("@created", created));
            foreach (var domain in additional)
                await ExecAsync("""
                    INSERT INTO subject_terms (id, tenant_id, site_id, subject_type, subject_id, term_type, namespace_key, normalized_key, display_value, created_at)
                    VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), 'brand', UUID_TO_BIN(@site), 'additional_domain', 'domain', @domain, @domain, UTC_TIMESTAMP(6));
                    """, ("@site", site), ("@domain", domain));
            return site;
        }
    }

    private static async Task<Team> TeamAsync(decimal credits = 1000, bool brand = true)
    {
        var builder = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("JOGEOAI_SITE_REPORT_TEST_CONNECTION")!) { MaximumPoolSize = 60 };
        Assert.StartsWith("jogeoai_site_report_test", builder.Database, StringComparison.Ordinal);
        var team = new Team { Cs = builder.ConnectionString, Database = new MySqlDatabase(builder.ConnectionString) };
        await team.ExecAsync("""
            INSERT INTO tenants (id, name, status, created_at, updated_at) VALUES (UUID_TO_BIN(@tenant), 'site report fixture', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO auth_users (id, email, password_hash, status, created_at, updated_at) VALUES (UUID_TO_BIN(@user), @email, 'not-a-login', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO credit_accounts (tenant_id, available_credits, updated_at) VALUES (UUID_TO_BIN(@tenant), @credits, UTC_TIMESTAMP(6));
            """, ("@user", team.User), ("@email", $"report-{team.User:N}@example.test"), ("@credits", credits));
        if (brand) team.Site = await team.BrandAsync("优联", team.Domain, "2026-01-02");
        return team;
    }

    // Claiming (R4, R5)

    [SiteReportMySqlFact]
    public async Task OneFreeReportPerTeamAndTheSameOneAgain()
    {
        var team = await TeamAsync();
        var (check, second) = (await team.SnapshotAsync(), await team.SnapshotAsync());
        var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => team.Store.ClaimAsync(team.Id, team.User, check, null)));
        var report = claims[0];
        Assert.All(claims, claim => Assert.Equal(report.ReportId, claim.ReportId));
        Assert.Equal((SiteReportSource.Homepage, SiteReportStatus.Ready, SiteReportChargeStatus.None, (Guid?)team.Site, "优联"), (report.Source, report.Status, report.ChargeStatus, report.SiteId, report.BrandName));
        // The content is the one that was saved.
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(Diagnosis()), System.Text.Json.JsonSerializer.Serialize(report.Diagnosis));
        Assert.Equal(Result("https://somewhere.example.test/").CheckedAt, report.Result!.CheckedAt);
        await ErrorAsync("SITE_REPORT_FREE_USED", 409, () => team.Store.ClaimAsync(team.Id, team.User, second, null));
        Assert.Equal(["1000.000|0.000|0.000", ""], [await team.AccountAsync(), await team.LedgerAsync()]);

        // The snapshot expires; the claimed report stays, another team comes too late.
        await team.ExecAsync("UPDATE site_check_snapshots SET expires_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", check));
        var other = await TeamAsync();
        Assert.Null(await team.Snapshots.FindAsync(check));
        await ErrorAsync("SITE_CHECK_NOT_FOUND", 404, () => other.Store.ClaimAsync(other.Id, other.User, check, null));
        await ErrorAsync("SITE_CHECK_NOT_FOUND", 404, () => other.Store.ClaimAsync(other.Id, other.User, Guid.NewGuid(), null));
        Assert.True(await team.Snapshots.DeleteExpiredAsync() >= 1);
        Assert.Equal("0", await team.OneAsync("SELECT COUNT(*) FROM site_check_snapshots WHERE id = UUID_TO_BIN(@id);", ("@id", check)));
        Assert.NotNull(await team.Snapshots.FindAsync(second));
        Assert.Equal(report.ReportId, (await team.Store.ClaimAsync(team.Id, team.User, check, null)).ReportId);
        // The same snapshot can be claimed by several teams.
        Assert.NotEqual((await other.Store.ClaimAsync(other.Id, other.User, second, null)).ReportId, report.ReportId);
    }

    [SiteReportMySqlFact]
    public async Task DifferentReportsClaimedAtOnceStillGiveOne()
    {
        var team = await TeamAsync();
        var checks = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => team.SnapshotAsync()));
        var results = await Task.WhenAll(checks.Select(check => CodeAsync(() => team.Store.ClaimAsync(team.Id, team.User, check, null))));
        Assert.Single(results, code => code == "OK");
        Assert.Equal(7, results.Count(code => code == "SITE_REPORT_FREE_USED"));
    }

    [SiteReportMySqlFact]
    public async Task AReportGoesToTheBrandThatOwnsTheWebsite()
    {
        async Task<(Guid? Site, Guid[] Brands)> ClaimAsync(Func<Team, string> url, int? current = null, string? finalUrl = null)
        {
            var team = await TeamAsync(brand: false);
            Guid[] brands = [await team.BrandAsync("甲", $"a.{team.Domain}", "2026-01-01"), await team.BrandAsync("乙", $"b.{team.Domain}", "2026-01-02", $"shop.{team.Domain}"), await team.BrandAsync("丙", null, "2026-01-03")];
            var check = Guid.NewGuid();
            await team.Snapshots.SaveAsync(new(check, Result(url(team), finalUrl), Diagnosis()));
            return ((await team.Store.ClaimAsync(team.Id, team.User, check, current is { } index ? brands[index] : null)).SiteId, brands);
        }
        var claimed = await ClaimAsync(team => $"https://www.b.{team.Domain}/", 2);
        Assert.Equal(claimed.Brands[1], claimed.Site);
        claimed = await ClaimAsync(team => $"https://shop.{team.Domain}/", 0);
        Assert.Equal(claimed.Brands[1], claimed.Site);
        // Redirected to a domain nobody has entered: the address that was typed counts.
        claimed = await ClaimAsync(team => $"https://b.{team.Domain}/", 0, "https://elsewhere.example.test/");
        Assert.Equal(claimed.Brands[1], claimed.Site);
        claimed = await ClaimAsync(_ => "https://elsewhere.example.test/", 2);
        Assert.Equal(claimed.Brands[2], claimed.Site);
        claimed = await ClaimAsync(_ => "https://elsewhere.example.test/");
        Assert.Equal(claimed.Brands[0], claimed.Site);

        var (mine, foreign) = (await TeamAsync(), await TeamAsync());
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, async () => await mine.Store.ClaimAsync(mine.Id, mine.User, await mine.SnapshotAsync(), foreign.Site));
    }

    [SiteReportMySqlFact]
    public async Task FinishingTheOnboardingGivesTheReportToTheNewBrand()
    {
        var team = await TeamAsync(brand: false);
        var check = await team.SnapshotAsync();
        var claimed = await team.Store.ClaimAsync(team.Id, team.User, check, null);
        Assert.Equal((null, null), (claimed.SiteId, claimed.BrandName));
        team.Site = await OnboardAsync(team);
        var report = (await team.Store.FindAsync(team.Id, team.Site, claimed.ReportId))!;
        Assert.Equal(("新品牌", SiteReportStatus.Ready), (report.BrandName, report.Status));
        Assert.Equal(claimed.ReportId, Assert.Single((await team.Store.ListAsync(team.Id, team.Site)).Items).ReportId);

        // A report claimed in another tab while the onboarding is being finished is never left without a brand.
        for (var round = 0; round < 5; round++)
        {
            var racing = await TeamAsync(brand: false);
            var snapshot = await racing.SnapshotAsync();
            await Task.WhenAll(OnboardAsync(racing), racing.Store.ClaimAsync(racing.Id, racing.User, snapshot, null));
            Assert.Equal("0", await racing.OneAsync("SELECT COUNT(*) FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id IS NULL;"));
        }
    }

    [SiteReportMySqlFact]
    public async Task AReportClaimedWithoutABrandGoesToTheOneCreatedLaterAndFollowsItsName()
    {
        var team = await TeamAsync(brand: false);
        team.Site = await OnboardAsync(team);
        await team.ExecAsync("UPDATE sites SET status = 'archived', host = NULL WHERE tenant_id = UUID_TO_BIN(@tenant);");
        var claimed = await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null);
        Assert.Null(claimed.SiteId);
        var later = await team.Management.CreateBrandAsync(team.Id, new BrandWrite("后来的品牌", null, Description: "合成品牌介绍"));
        Assert.Equal("后来的品牌", (await team.Store.FindAsync(team.Id, later.SiteId, claimed.ReportId))!.BrandName);

        // Claimed while the onboarding brand already exists; the brand is renamed before the onboarding ends.
        var renamed = await TeamAsync(brand: false);
        var brand = await renamed.Management.CreateBrandAsync(renamed.Id, new BrandWrite("旧名称", renamed.Domain, Description: "合成品牌介绍"));
        var early = await renamed.Store.ClaimAsync(renamed.Id, renamed.User, await renamed.SnapshotAsync(), null);
        Assert.Equal((brand.SiteId, "旧名称"), (early.SiteId!.Value, early.BrandName));
        await renamed.ExecAsync("UPDATE sites SET display_name = '新名称' WHERE tenant_id = UUID_TO_BIN(@tenant);");
        await new OnboardingProgressStore(renamed.Database).EnsureAsync(renamed.Id, brand.SiteId);
        await renamed.Management.CompleteOnboardingAsync(renamed.Id, brand.SiteId, new OnboardingCompletionRequest([], [new PromptWrite("哪家智能制造方案好？", "zh-CN")]));
        Assert.Equal("新名称", (await renamed.Store.FindAsync(renamed.Id, brand.SiteId, early.ReportId))!.BrandName);
    }

    [SiteReportMySqlFact]
    public async Task ATeamThatKeepsFailingHasToWaitAndHasLostNothing()
    {
        var team = await TeamAsync();
        async Task FailAsync(string code, int times)
        {
            for (var index = 0; index < times; index++)
                await team.SettledAsync((await team.Service(Runner.Fails(code)).StartAsync(team.Order($"{code}-{index}"))).ReportId);
        }
        // These have not reached the model.
        await FailAsync("SITE_UNREACHABLE", 6);
        await FailAsync("PARTIAL", SiteReportRules.MaxDailyFailures);
        await ErrorAsync("SITE_REPORT_TOO_MANY_FAILURES", 429, () => team.Service().StartAsync(team.Order("next")));
        Assert.Equal("1000.000|0.000|0.000", await team.AccountAsync());
        await team.ExecAsync("UPDATE site_reports SET created_at = created_at - INTERVAL 25 HOUR WHERE tenant_id = UUID_TO_BIN(@tenant);");
        await team.SettledAsync((await team.Service().StartAsync(team.Order("next"))).ReportId);
        Assert.Equal("950.000|0.000|50.000", await team.AccountAsync());
    }

    private static async Task<Guid> OnboardAsync(Team team)
    {
        var brand = await team.Management.CreateBrandAsync(team.Id, new BrandWrite("新品牌", team.Domain, Description: "合成品牌介绍"));
        await new OnboardingProgressStore(team.Database).EnsureAsync(team.Id, brand.SiteId);
        await team.Management.CompleteOnboardingAsync(team.Id, brand.SiteId, new OnboardingCompletionRequest([], [new PromptWrite("哪家智能制造方案好？", "zh-CN")]));
        return brand.SiteId;
    }

    // Generating (R7, AC5–AC7)

    [SiteReportMySqlFact]
    public async Task AFinishedReportCostsFiftyOnceAndTheListShowsIt()
    {
        var team = await TeamAsync();
        var runner = new Runner(async (_, _) =>
        {
            Assert.Equal("950.000|50.000|0.000", await team.AccountAsync());
            return new SiteDiagnosisOutcome(Result(), Diagnosis("！"), null);
        });
        var service = team.Service(runner);
        var started = await service.StartAsync(team.Order("k1"));
        Assert.Equal((SiteReportSource.Console, SiteReportStatus.Generating, team.Domain, false), (started.Source, started.Status, started.Host, started.Paid));
        var report = await team.SettledAsync(started.ReportId);
        Assert.Equal((SiteReportStatus.Ready, SiteReportChargeStatus.Captured, "总体结论！", "https://www.example.test/"), (report.Status, report.ChargeStatus, report.Diagnosis!.Conclusion, report.Url));
        Assert.Equal(["950.000|0.000|50.000", "reserve:-50.000,capture:0.000"], [await team.AccountAsync(), await team.LedgerAsync()]);
        Assert.Equal([team.Domain], runner.Hosts);
        // The same key again: the same report, no second run. Downloading never charges.
        Assert.Equal(started.ReportId, (await service.StartAsync(team.Order("k1"))).ReportId);
        for (var index = 0; index < 10; index++) Assert.NotEmpty((await service.PdfAsync(team.Id, team.Site, started.ReportId)).Content);
        Assert.True((await service.PurchaseAsync(team.Id, team.Site, started.ReportId, team.User)).Paid);
        Assert.Equal((1, "950.000|0.000|50.000"), (runner.Runs, await team.AccountAsync()));

        var homepage = await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null);
        var list = await service.ListAsync(team.Id, team.Site);
        Assert.Equal((50m, 950m, 2), (list.UnitPrice, list.AvailableCredits, list.Items.Count));
        Assert.Equal([team.Domain], list.Hosts);
        var row = list.Items[1];
        Assert.Equal((started.ReportId, SiteReportSource.Console, true, 5, (DateTimeOffset?)Result().CheckedAt), (row.ReportId, row.Source, row.Paid, row.PriorityCount, row.CheckedAt));
        Assert.Equal(Diagnosis().Dimensions.Select(dimension => $"{dimension.Key}/{dimension.Title}/{dimension.Level}/strong,weak"), row.Levels.Select(level => $"{level.Key}/{level.Title}/{level.Level}/{string.Join(',', level.FactorLevels)}"));
        Assert.Equal((homepage.ReportId, false), (list.Items[0].ReportId, list.Items[0].Paid));
    }

    [SiteReportMySqlFact]
    public async Task AFailedReportGivesEverythingBack()
    {
        var team = await TeamAsync();
        foreach (var (code, reason) in new[] { ("SITE_UNREACHABLE", "没有打开"), ("PARTIAL", "没有完成") })
        {
            var started = await team.Service(Runner.Fails(code)).StartAsync(team.Order(code));
            var report = await team.SettledAsync(started.ReportId);
            Assert.Equal((SiteReportStatus.Failed, SiteReportChargeStatus.Released, code), (report.Status, report.ChargeStatus, report.ErrorCode));
            Assert.Null(report.Diagnosis);
            var view = await team.Service().GetAsync(team.Id, team.Site, started.ReportId);
            Assert.Contains(reason, view.FailureReason);
            Assert.False(view.Paid);
        }
        Assert.Equal(["1000.000|0.000|0.000", "reserve:-50.000,release:50.000,reserve:-50.000,release:50.000"], [await team.AccountAsync(), await team.LedgerAsync()]);
        var rows = (await team.Store.ListAsync(team.Id, team.Site)).Items;
        Assert.All(rows, row => Assert.Equal((0, 0, null, false), (row.Levels.Count, row.PriorityCount, row.CheckedAt, row.Paid)));
        Assert.All(rows, row => Assert.Contains("积分已退回", row.FailureReason));
        // Stopping the process in the middle.
        var service = team.Service(new Runner(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }));
        var stopped = await service.StartAsync(team.Order("stopped"));
        Assert.Equal("950.000|50.000|0.000", await team.AccountAsync());
        await service.StopAsync();
        Assert.Equal(("SITE_REPORT_INTERRUPTED", "1000.000|0.000|0.000"), ((await team.Store.FindAsync(team.Id, team.Site, stopped.ReportId))!.ErrorCode, await team.AccountAsync()));
    }

    [SiteReportMySqlFact]
    public async Task ManyClicksStartOneReport()
    {
        var team = await TeamAsync();
        var gate = new TaskCompletionSource();
        var runner = new Runner(async (_, _) => { await gate.Task; return new SiteDiagnosisOutcome(Result(), Diagnosis(), null); });
        var service = team.Service(runner);
        var same = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.StartAsync(team.Order("same"))));
        Assert.Single(same.Select(view => view.ReportId).Distinct());
        var different = await Task.WhenAll(Enumerable.Range(0, 20).Select(index => CodeAsync(() => service.StartAsync(team.Order($"other-{index}")))));
        Assert.All(different, code => Assert.Equal("SITE_REPORT_GENERATING", code));
        Assert.Equal("950.000|50.000|0.000", await team.AccountAsync());
        gate.SetResult();
        await team.SettledAsync(same[0].ReportId);
        Assert.Equal((1, "950.000|0.000|50.000"), (runner.Runs, await team.AccountAsync()));

        // Different keys at the same moment, with nothing running yet.
        var fresh = await TeamAsync();
        var hold = new TaskCompletionSource();
        var racing = fresh.Service(new Runner(async (_, _) => { await hold.Task; return new SiteDiagnosisOutcome(null, null, "PARTIAL"); }));
        var codes = await Task.WhenAll(Enumerable.Range(0, 20).Select(index => CodeAsync(() => racing.StartAsync(fresh.Order($"race-{index}")))));
        Assert.Single(codes, code => code == "OK");
        Assert.Equal("950.000|50.000|0.000", await fresh.AccountAsync());
        hold.SetResult();
    }

    [SiteReportMySqlFact]
    public async Task WhatCannotBeStartedLeavesNoTrace()
    {
        var team = await TeamAsync(credits: 49.999m);
        var service = team.Service();
        await ErrorAsync("CREDIT_INSUFFICIENT", 402, () => service.StartAsync(team.Order("poor")));
        await ErrorAsync("SITE_REPORT_HOST_NOT_ALLOWED", 400, () => service.StartAsync(team.Order("host", "other.example.test")));
        await ErrorAsync("SITE_REPORT_HOST_NOT_ALLOWED", 400, () => service.StartAsync(team.Order("sub", $"sub.{team.Domain}")));
        await ErrorAsync("SITE_REPORT_HOST_NOT_ALLOWED", 400, () => service.StartAsync(team.Order("url", $"https://{team.Domain}/")));
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, async () => await service.StartAsync(team.Order("foreign") with { SiteId = (await TeamAsync()).Site }));
        var bare = await team.BrandAsync("无官网", null, "2026-02-01");
        await ErrorAsync("SITE_REPORT_WEBSITE_REQUIRED", 400, () => service.StartAsync(team.Order("bare") with { SiteId = bare }));
        Assert.Empty((await service.ListAsync(team.Id, bare)).Hosts);
        await team.ExecAsync("UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant);");
        await ErrorAsync("TENANT_FROZEN", 403, () => service.StartAsync(team.Order("frozen")));
        await ErrorAsync("TENANT_FROZEN", 403, async () => await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null));
        Assert.Equal(["0", "49.999|0.000|0.000", ""], [await team.OneAsync("SELECT COUNT(*) FROM site_reports WHERE tenant_id = UUID_TO_BIN(@tenant);"), await team.AccountAsync(), await team.LedgerAsync()]);

        // Exactly enough is enough, for the additional domain and with "www." in front.
        var exact = await TeamAsync(credits: 50, brand: false);
        exact.Site = await exact.BrandAsync("乙", exact.Domain, "2026-01-01", $"shop.{exact.Domain}");
        var runner = Runner.Complete();
        var started = await exact.Service(runner).StartAsync(exact.Order("k", $" WWW.shop.{exact.Domain} "));
        await exact.SettledAsync(started.ReportId);
        Assert.Equal(($"www.shop.{exact.Domain}", "0.000|0.000|50.000"), (Assert.Single(runner.Hosts), await exact.AccountAsync()));
        Assert.Equal([exact.Domain, $"shop.{exact.Domain}"], (await exact.Store.ListAsync(exact.Id, exact.Site)).Hosts);
        await ErrorAsync("IDEMPOTENCY_CONFLICT", 409, () => exact.Service().StartAsync(exact.Order("k", exact.Domain)));
    }

    // Paying for the report of the homepage (AC6)

    [SiteReportMySqlFact]
    public async Task TwentyPurchasesAtOnceAreOneCharge()
    {
        var team = await TeamAsync();
        var report = await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null);
        var service = team.Service();
        await ErrorAsync("SITE_REPORT_NOT_PAID", 402, () => service.PdfAsync(team.Id, team.Site, report.ReportId));
        var paid = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.PurchaseAsync(team.Id, team.Site, report.ReportId, team.User)));
        Assert.All(paid, view => Assert.True(view.Paid));
        // Straight at the store too, where nothing has looked at the report before.
        var fresh = await TeamAsync();
        var second = await fresh.Store.ClaimAsync(fresh.Id, fresh.User, await fresh.SnapshotAsync(), null);
        var charged = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => fresh.Store.PurchaseAsync(fresh.Id, fresh.Site, second.ReportId, fresh.User)));
        Assert.Single(charged, value => value);
        foreach (var each in new[] { team, fresh })
        {
            Assert.Equal("950.000|0.000|50.000", await each.AccountAsync());
            Assert.Equal("1/1", await each.OneAsync("SELECT CONCAT(SUM(entry_type = 'reserve' AND amount = -50), '/', SUM(entry_type = 'capture')) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);"));
        }
        for (var index = 0; index < 10; index++) await service.PdfAsync(team.Id, team.Site, report.ReportId);
        Assert.Equal("950.000|0.000|50.000", await team.AccountAsync());
    }

    [SiteReportMySqlFact]
    public async Task APurchaseThatCannotBeMadeChargesNothing()
    {
        var team = await TeamAsync(credits: 49.999m);
        var report = await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null);
        await ErrorAsync("CREDIT_INSUFFICIENT", 402, () => team.Service().PurchaseAsync(team.Id, team.Site, report.ReportId, team.User));
        // The balance is looked at first, so no file is made for nothing.
        var pdf = new Pdf();
        await ErrorAsync("CREDIT_INSUFFICIENT", 402, () => team.Service(pdf: pdf).PurchaseAsync(team.Id, team.Site, report.ReportId, team.User));
        Assert.Equal(0, pdf.Renders);
        var able = await TeamAsync();
        var broken = await able.Store.ClaimAsync(able.Id, able.User, await able.SnapshotAsync(), null);
        await ErrorAsync("SITE_REPORT_PDF_UNAVAILABLE", 503, () => able.Service(pdf: new Pdf(_ => throw new InvalidOperationException())).PurchaseAsync(able.Id, able.Site, broken.ReportId, able.User));
        Assert.Equal("1000.000|0.000|0.000", await able.AccountAsync());
        // Another team, another brand of the same team.
        var other = await TeamAsync();
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => other.Store.PurchaseAsync(other.Id, other.Site, report.ReportId, other.User));
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => other.Store.PurchaseAsync(other.Id, team.Site, report.ReportId, other.User));
        foreach (var (tenant, site) in new[] { (other.Id, other.Site), (other.Id, team.Site), (team.Id, await team.BrandAsync("乙", null, "2026-03-01")) })
            Assert.Null(await team.Store.FindAsync(tenant, site, report.ReportId));
        await ErrorAsync("RESOURCE_NOT_FOUND", 404, () => other.Store.ListAsync(other.Id, team.Site));
        await team.ExecAsync("UPDATE tenants SET status = 'frozen' WHERE id = UUID_TO_BIN(@tenant); UPDATE credit_accounts SET available_credits = 100 WHERE tenant_id = UUID_TO_BIN(@tenant);");
        await ErrorAsync("TENANT_FROZEN", 403, () => team.Store.PurchaseAsync(team.Id, team.Site, report.ReportId, team.User));
        Assert.Equal(["100.000|0.000|0.000", "", "1000.000|0.000|0.000"], [await team.AccountAsync(), await team.LedgerAsync(), await other.AccountAsync()]);
    }

    // Cleanup (AC5)

    [SiteReportMySqlFact]
    public async Task TheCleanupAndTheSettlementNeverBothCount()
    {
        var team = await TeamAsync(credits: 10_000);
        var (captured, released) = (0, 0);
        for (var round = 0; round < 20; round++)
        {
            var hold = await team.Store.ReserveAsync(team.Order($"round-{round}"));
            Assert.True(hold.Created);
            var id = hold.Report.ReportId;
            await team.ExecAsync("UPDATE site_reports SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", id));
            var settle = Task.Run(() => team.Store.CompleteAsync(team.Id, id, Result(), Diagnosis()));
            var sweeps = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
            {
                Assert.Contains((team.Id, id), (await team.Store.ListInterruptedAsync(1000)).Append((team.Id, id)));
                return await team.Store.ReleaseAsync(team.Id, id, "SITE_REPORT_INTERRUPTED");
            })).ToArray();
            await Task.WhenAll([settle, .. sweeps]);
            Assert.Equal(1, (settle.Result ? 1 : 0) + sweeps.Count(sweep => sweep.Result));
            if (settle.Result) captured++; else released++;
            Assert.Equal(settle.Result ? SiteReportStatus.Ready : SiteReportStatus.Failed, (await team.Store.FindAsync(team.Id, team.Site, id))!.Status);
        }
        Assert.Equal($"{10_000 - 50 * captured}.000|0.000|{50 * captured}.000", await team.AccountAsync());
        Assert.Equal($"20/{captured}/{released}", await team.OneAsync("SELECT CONCAT_WS('/', SUM(entry_type = 'reserve'), SUM(entry_type = 'capture'), SUM(entry_type = 'release')) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);"));
    }

    [SiteReportMySqlFact]
    public async Task AReportOfAProcessThatDiedIsReleased()
    {
        var team = await TeamAsync();
        var service = team.Service();
        var died = (await team.Store.ReserveAsync(team.Order("died"))).Report.ReportId;
        // Still within its time: left alone.
        await service.SweepAsync();
        Assert.Equal(SiteReportStatus.Generating, (await team.Store.FindAsync(team.Id, team.Site, died))!.Status);
        await team.ExecAsync("UPDATE site_reports SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", died));
        Assert.True(await service.SweepAsync() >= 1);
        Assert.Equal(("SITE_REPORT_INTERRUPTED", "1000.000|0.000|0.000"), ((await team.Store.FindAsync(team.Id, team.Site, died))!.ErrorCode, await team.AccountAsync()));

        // A new request does not have to wait for the cleanup.
        var stuck = (await team.Store.ReserveAsync(team.Order("stuck"))).Report.ReportId;
        await team.ExecAsync("UPDATE site_reports SET lease_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = UUID_TO_BIN(@id);", ("@id", stuck));
        var next = await service.StartAsync(team.Order("next"));
        await team.SettledAsync(next.ReportId);
        Assert.Equal((SiteReportStatus.Failed, "950.000|0.000|50.000"), ((await team.Store.FindAsync(team.Id, team.Site, stuck))!.Status, await team.AccountAsync()));
    }

    // Usage (AC11)

    [SiteReportMySqlFact]
    public async Task UsageNamesTheReportsAndAddsUpToTheLedger()
    {
        var team = await TeamAsync();
        var report = await team.Store.ClaimAsync(team.Id, team.User, await team.SnapshotAsync(), null);
        var service = team.Service();
        await service.PurchaseAsync(team.Id, team.Site, report.ReportId, team.User);
        await team.SettledAsync((await service.StartAsync(team.Order("k"))).ReportId);
        await team.SettledAsync((await team.Service(Runner.Fails("PARTIAL")).StartAsync(team.Order("failed"))).ReportId);
        var credits = new CreditStore(team.Database, TestAudit.Writer);
        foreach (var actor in new Guid?[] { null, team.User })
        {
            var usage = await credits.UsageAsync(team.Id, actor, new CreditUsageRequest(TimeZone: "UTC"));
            Assert.Equal([new CreditUsageItem(CreditUsageType.SiteReport, 100, 2)], usage.Totals);
            Assert.Equal((100m, CreditUsageType.SiteReport, 50m), (usage.TotalCredits, usage.Latest!.Type, usage.Latest.Credits));
        }
        Assert.Equal(0, (await credits.UsageAsync(team.Id, Guid.NewGuid(), new CreditUsageRequest(TimeZone: "UTC"))).TotalCredits);
        // What went out and did not come back is what was used.
        Assert.Equal("-100.000", await team.OneAsync("SELECT SUM(amount) + 0 FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant);"));
        Assert.Equal("900.000|0.000|100.000", await team.AccountAsync());
    }

    // Without 097 (AC3b)

    [SiteReportMySqlFact]
    public async Task WithoutTheMigrationEverythingElseGoesOn()
    {
        var team = await TeamAsync(brand: false);
        await team.ExecAsync("""
            ALTER TABLE credit_ledger RENAME COLUMN site_report_id TO site_report_id_hidden;
            RENAME TABLE site_reports TO site_reports_hidden, site_check_snapshots TO site_check_snapshots_hidden;
            """);
        SiteReportSchema.Reset();
        try
        {
            Assert.False(await team.Snapshots.SaveAsync(new(Guid.NewGuid(), Result(), Diagnosis())));
            Assert.Null(await team.Snapshots.FindAsync(Guid.NewGuid()));
            Assert.Equal(0, await team.Snapshots.DeleteExpiredAsync());
            Assert.Equal(0, await team.Service().SweepAsync());
            team.Site = await OnboardAsync(team);
            Assert.Equal(0, (await new CreditStore(team.Database, TestAudit.Writer).UsageAsync(team.Id, null, new CreditUsageRequest(TimeZone: "UTC"))).TotalCredits);
            foreach (var call in new Func<Task>[]
            {
                () => team.Store.ClaimAsync(team.Id, team.User, Guid.NewGuid(), null), () => team.Service().StartAsync(team.Order("k")), () => team.Store.ListAsync(team.Id, team.Site),
                () => team.Service().GetAsync(team.Id, team.Site, Guid.NewGuid()), () => team.Service().PurchaseAsync(team.Id, team.Site, Guid.NewGuid(), team.User),
            }) await ErrorAsync("SITE_REPORT_SCHEMA_NOT_MIGRATED", 503, call);
        }
        finally
        {
            await team.ExecAsync("""
                RENAME TABLE site_reports_hidden TO site_reports, site_check_snapshots_hidden TO site_check_snapshots;
                ALTER TABLE credit_ledger RENAME COLUMN site_report_id_hidden TO site_report_id;
                """);
            SiteReportSchema.Reset();
        }
        // Applied while the process runs: noticed without a restart.
        Assert.NotEqual(Guid.Empty, await team.SnapshotAsync());
    }

    private static async Task ErrorAsync(string code, int status, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
    }

    private static async Task<string> CodeAsync(Func<Task> action)
    {
        try { await action(); return "OK"; }
        catch (CollectorStoreException exception) { return exception.Code; }
    }

    private static async Task<string> OneAsync(string cs, string sql, (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value is Guid id ? id.ToString() : value ?? DBNull.Value);
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task ExecAsync(string cs, string sql, (string Name, object? Value)[] parameters)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value is Guid id ? id.ToString() : value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
}
