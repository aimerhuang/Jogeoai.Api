using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 租户冻结对文章链接监控的影响（M3 第 2 段，design §6.5，PRD D9），隔离库 jogeoai_admin_tenants_test：
/// 冻结的租户不在引用发现的候选里，也不开新的每日轮次（不预留积分、不写跳过轮次）；冻结前已开的轮次照常结算；恢复后继续开轮。
/// 同一遍里其他租户不受影响。每个用例只用自己新建的租户与用户，结束时删除。未设置 JOGEOAI_ADMIN_TENANTS_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class TenantFreezeArticleMonitoringSqlTests
{
    private static readonly DateTimeOffset FirstDay = DateTimeOffset.Parse("2026-10-20T03:00:00Z");
    private static readonly DateTimeOffset SecondDay = DateTimeOffset.Parse("2026-10-21T03:00:00Z");

    private sealed class UnusedReader : IArticleSourceReader
    {
        public Task<ArticleSourceReadResult> ReadAsync(string url, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed record Brand(Guid Tenant, Guid Site);

    private sealed class Rig
    {
        private readonly List<Guid> tenants = [];
        private readonly List<Guid> users = [];

        public Rig()
        {
            Management = new ManagementStore(F.Database);
            Content = new ContentStore(F.Database, Management, null!, null!, null!, null!, null!);
            Monitoring = new ArticleLinkMonitoringStore(F.Database, Management, new UnusedReader(), NullLogger<ArticleLinkMonitoringStore>.Instance);
        }

        public AdminTenantsSql F { get; } = new();
        public ManagementStore Management { get; }
        public ContentStore Content { get; }
        public ArticleLinkMonitoringStore Monitoring { get; }

        /// <summary>一个租户、一个品牌、一篇追踪中的文章和两条发布链接（每轮 20 积分），账户余额 100。</summary>
        public async Task<Brand> SeedBrandAsync(string name)
        {
            var tenant = await F.CreateTenantAsync(name);
            tenants.Add(tenant);
            var owner = await F.CreateUserAsync();
            users.Add(owner.Id);
            await F.AddMemberAsync(tenant, owner.Id, "owner");
            await F.ExecAsync("UPDATE credit_accounts SET available_credits = 100, lifetime_granted = 100 WHERE tenant_id = UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString()));
            var host = $"{Guid.NewGuid():N}.freeze.test";
            var site = (await Management.CreateBrandAsync(tenant, new BrandWrite(name, host, TimeZone: "UTC", Description: "租户冻结测试用的品牌介绍。"))).SiteId;
            var article = Guid.NewGuid();
            await F.ExecAsync("""
                INSERT INTO content_articles (id,tenant_id,site_id,created_by,source_kind,status,title,language,monitor_status,created_at,updated_at)
                VALUES (UUID_TO_BIN(@article),UUID_TO_BIN(@tenant),UUID_TO_BIN(@site),UUID_TO_BIN(@user),'ai_generated','active','已追踪两链接','zh-CN','active',
                        UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                """, ("@article", article.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@user", owner.Id.ToString()));
            await Content.AddPublicationLinkAsync(tenant, site, article, owner.Id, new ArticlePublicationLinkWrite($"https://{host}/a"));
            await Content.AddPublicationLinkAsync(tenant, site, article, owner.Id, new ArticlePublicationLinkWrite($"https://{host}/b"));
            return new(tenant, site);
        }

        public Task<long> CountAsync(string sql, Brand brand)
            => F.ScalarAsync(sql, ("@tenant", brand.Tenant.ToString()), ("@site", brand.Site.ToString()));

        /// <summary>轮次数 | 预留流水数 | 可用积分 | 预留中积分 | 累计扣减。</summary>
        public async Task<string> AccountAsync(Brand brand)
        {
            var rounds = await CountAsync("SELECT COUNT(*) FROM article_monitoring_rounds WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);", brand);
            var reserves = await CountAsync("SELECT COUNT(*) FROM credit_ledger WHERE tenant_id = UUID_TO_BIN(@tenant) AND entry_type = 'reserve';", brand);
            var account = await F.ValueAsync("""
                SELECT CONCAT_WS('|', available_credits, reserved_credits, lifetime_captured) FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);
                """, ("@tenant", brand.Tenant.ToString()));
            return $"rounds={rounds}|reserves={reserves}|{account}";
        }

        public async Task<string[]> RoundStatusesAsync(Brand brand)
        {
            var statuses = (string?)await F.ValueAsync("""
                SELECT GROUP_CONCAT(CONCAT(DATE_FORMAT(local_date, '%Y-%m-%d'), ':', status) ORDER BY local_date SEPARATOR ',')
                FROM article_monitoring_rounds WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site);
                """, ("@tenant", brand.Tenant.ToString()), ("@site", brand.Site.ToString()));
            return string.IsNullOrEmpty(statuses) ? [] : statuses.Split(',');
        }

        public async Task CleanupAsync()
        {
            foreach (var tenant in tenants) await AppSiteTargetsSqlTests.DeleteTenantAsync(F.Connection, tenant);
            foreach (var user in users)
                await F.ExecAsync("DELETE FROM auth_users WHERE id = UUID_TO_BIN(@user);", ("@user", user.ToString()));
        }
    }

    [AdminTenantsDatabaseFact]
    public async Task AFrozenTenantLeavesTheCandidatesAndOpensNoRoundWhileItsOpenRoundStillSettles()
    {
        var rig = new Rig();
        try
        {
            var brand = await rig.SeedBrandAsync("冻结文章监控");
            var neighbour = await rig.SeedBrandAsync("未冻结的邻居");
            var monitoring = rig.Monitoring;

            // Active: the brand is a discovery candidate and its first daily round reserves 2 links × 10 credits.
            Assert.Contains((brand.Tenant, brand.Site), await monitoring.ListSitesAsync());
            Assert.Equal(1, await monitoring.OpenRoundsAsync(FirstDay, brand.Site));
            Assert.Equal("rounds=1|reserves=1|80.000|20.000|0.000", await rig.AccountAsync(brand));
            Assert.Equal(new[] { "2026-10-20:held" }, await rig.RoundStatusesAsync(brand));

            // Frozen: no discovery candidate and no round for the next day — nothing reserved, no skipped round either.
            await rig.F.SetTenantStatusAsync(brand.Tenant, TenantStatuses.Frozen);
            var candidates = await monitoring.ListSitesAsync();
            Assert.DoesNotContain((brand.Tenant, brand.Site), candidates);
            Assert.Contains((neighbour.Tenant, neighbour.Site), candidates);
            Assert.Equal(0, await monitoring.OpenRoundsAsync(SecondDay, brand.Site));
            Assert.Equal("rounds=1|reserves=1|80.000|20.000|0.000", await rig.AccountAsync(brand));
            // The other tenant's round opens in the same state of the database.
            Assert.Equal(1, await monitoring.OpenRoundsAsync(SecondDay, neighbour.Site));
            Assert.Equal("rounds=1|reserves=1|80.000|20.000|0.000", await rig.AccountAsync(neighbour));

            // Frozen: the round opened before the freeze is settled after its local day ends, as usual.
            Assert.Equal(1, await monitoring.SettleRoundsAsync(DateTimeOffset.Parse("2026-10-21T00:01:00Z"), brand.Site));
            Assert.Equal(new[] { "2026-10-20:captured" }, await rig.RoundStatusesAsync(brand));
            Assert.Equal("rounds=1|reserves=1|80.000|0.000|20.000", await rig.AccountAsync(brand));
            Assert.Equal(0, await monitoring.OpenRoundsAsync(SecondDay.AddHours(1), brand.Site));
            Assert.Equal(new[] { "2026-10-20:captured" }, await rig.RoundStatusesAsync(brand));

            // Any other non-active status is no candidate either (the condition is "active and not deleted").
            await rig.F.SetTenantStatusAsync(brand.Tenant, "disabled");
            Assert.DoesNotContain((brand.Tenant, brand.Site), await monitoring.ListSitesAsync());
            Assert.Equal(0, await monitoring.OpenRoundsAsync(SecondDay.AddHours(2), brand.Site));

            // Restored: the brand is a candidate again and the round of the current day opens.
            await rig.F.SetTenantStatusAsync(brand.Tenant, TenantStatuses.Active);
            Assert.Contains((brand.Tenant, brand.Site), await monitoring.ListSitesAsync());
            Assert.Equal(1, await monitoring.OpenRoundsAsync(SecondDay.AddHours(3), brand.Site));
            Assert.Equal(new[] { "2026-10-20:captured", "2026-10-21:held" }, await rig.RoundStatusesAsync(brand));
            Assert.Equal("rounds=2|reserves=2|60.000|20.000|20.000", await rig.AccountAsync(brand));
        }
        finally { await rig.CleanupAsync(); }
    }
}
