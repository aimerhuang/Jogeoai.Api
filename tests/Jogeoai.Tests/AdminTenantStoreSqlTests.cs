using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 后台租户列表与详情（Trellis 12-11-admin-tenant-brand-directory，AC2–AC9）在隔离库上的行为：真实 Store + 真实 SQL。
/// 隔离库里有其他用例留下的租户，所以每个用例只看自己造的数据：租户名带本用例独有的片段并用 q 筛选，或直接按租户标识筛选；
/// 用例结束时删除自己造的租户与用户。
/// </summary>
[Collection(AdminTenantsSqlCollection.Name)]
public sealed class AdminTenantStoreSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // AC2、AC5：8 个参数单独与组合；到期筛选与每行的到期状态、生效套餐是同一条规则。
    [AdminTenantsDatabaseFact]
    public async Task EveryFilterWorksAloneAndCombinedAndExpiryFollowsTheEffectivePlan()
    {
        await using var s = new AdminTenantsScope();
        var paid = await s.PaidPlanAsync();
        var plain = await s.TenantAsync("Alpha 普通");
        var frozen = await s.TenantAsync("Beta 冻结", TenantStatuses.Frozen);
        var expiring = await s.TenantAsync("Gamma 即将到期");
        var lapsed = await s.TenantAsync("Delta 已到期未降级");
        var downgraded = await s.TenantAsync("Epsilon 已降级");
        var longPaid = await s.TenantAsync("Zeta 长期付费");
        var now = DateTime.UtcNow;
        await s.SetPlanAsync(expiring, paid, "redeem", now.AddDays(3));
        await s.SetPlanAsync(lapsed, paid, "admin", now.AddHours(-1));
        await s.SetPlanAsync(downgraded, "free_trial", "expiry", null);
        await s.SetPlanAsync(longPaid, paid, "admin", now.AddDays(60));
        var store = s.Tenants();

        async Task<Guid[]> IdsAsync(AdminTenantListQuery query)
            => (await store.ListAsync(query with { Q = query.Q ?? s.Token })).Items.Select(item => item.TenantId).ToArray();
        static void Same(IEnumerable<Guid> expected, IEnumerable<Guid> actual) => Assert.Equal(expected.Order(), actual.Order());

        // q：包含匹配、不区分大小写；通配符按字面匹配。
        var all = new[] { plain, frozen, expiring, lapsed, downgraded, longPaid };
        Same(all, await IdsAsync(new()));
        Same(all, await IdsAsync(new(Q: s.Token.ToUpperInvariant())));
        Same([plain], await IdsAsync(new(Q: $"{s.Token} alpha")));
        Assert.Empty(await IdsAsync(new(Q: $"{s.Token}%")));
        Assert.Empty(await IdsAsync(new(Q: $"{s.Token}_Alpha")));

        // tenantId。
        Same([frozen], (await store.ListAsync(new(TenantId: frozen))).Items.Select(item => item.TenantId));
        Assert.Empty((await store.ListAsync(new(TenantId: Guid.NewGuid()))).Items);

        // status。
        Same([frozen], await IdsAsync(new(Status: "frozen")));
        Same(all.Except([frozen]), await IdsAsync(new(Status: "active")));

        // planCode 按生效套餐匹配：已到期未降级的按 free_trial。
        Same([expiring, longPaid], await IdsAsync(new(PlanCode: paid)));
        Same([plain, frozen, lapsed, downgraded], await IdsAsync(new(PlanCode: "free_trial")));
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => store.ListAsync(new(PlanCode: "no_such_plan")));

        // expiry：expiring 只含未到期且在窗口内的付费租户；expired 含已降级与已到期未降级的；从未付费的两者都不出现。
        Same([expiring], await IdsAsync(new(Expiry: "expiring")));
        Assert.Empty(await IdsAsync(new(Expiry: "expiring", ExpiringWithinDays: 2)));
        Same([expiring, longPaid], await IdsAsync(new(Expiry: "expiring", ExpiringWithinDays: 90)));
        Same([lapsed, downgraded], await IdsAsync(new(Expiry: "expired")));

        var rows = (await store.ListAsync(new(Q: s.Token))).Items.ToDictionary(item => item.TenantId);
        Assert.Equal(("free_trial", "none"), (rows[plain].Plan!.Code, rows[plain].Plan!.ExpiryState));
        Assert.Equal((paid, "expiring"), (rows[expiring].Plan!.Code, rows[expiring].Plan!.ExpiryState));
        Assert.Equal((paid, "none"), (rows[longPaid].Plan!.Code, rows[longPaid].Plan!.ExpiryState));
        // 两种「已到期」的生效套餐都显示为免费体验版，到期时间为空。
        Assert.Equal(("free_trial", "expired", (DateTimeOffset?)null), (rows[lapsed].Plan!.Code, rows[lapsed].Plan!.ExpiryState, rows[lapsed].Plan!.ExpiresAt));
        Assert.Equal(("free_trial", "expired", (DateTimeOffset?)null),
            (rows[downgraded].Plan!.Code, rows[downgraded].Plan!.ExpiryState, rows[downgraded].Plan!.ExpiresAt));
        Assert.Equal(AdminTenantsScope.Micro(now.AddDays(3)), rows[expiring].Plan!.ExpiresAt!.Value.UtcDateTime);
        // 行里的到期状态在没有到期筛选时按默认 7 天窗口计算；带着窗口筛选时与筛选用同一个窗口。
        var wide = (await store.ListAsync(new(Q: s.Token, Expiry: "expiring", ExpiringWithinDays: 90))).Items.ToDictionary(item => item.TenantId);
        Assert.Equal("expiring", wide[longPaid].Plan!.ExpiryState);

        // 组合：状态 + 生效套餐 + 到期 + 名称。
        Same([lapsed, downgraded], await IdsAsync(new(Status: "active", PlanCode: "free_trial", Expiry: "expired")));
        Assert.Empty(await IdsAsync(new(Status: "frozen", Expiry: "expired")));
        Same([expiring], await IdsAsync(new(TenantId: expiring, Status: "active", PlanCode: paid, Expiry: "expiring", ExpiringWithinDays: 7)));
        Assert.Empty(await IdsAsync(new(TenantId: expiring, PlanCode: "free_trial")));
        Assert.All(rows.Values, row => Assert.False(row.IsSystem));
        Assert.Equal(TenantStatuses.Frozen, rows[frozen].Status);
    }

    // AC4：成员邮箱找出该用户所属的全部租户，含已停用的成员关系；大小写不敏感；不存在的邮箱是空列表。
    [AdminTenantsDatabaseFact]
    public async Task MemberEmailFindsEveryTenantOfTheUserWhateverTheMembershipStatus()
    {
        await using var s = new AdminTenantsScope();
        var active = await s.TenantAsync("成员-正常");
        var suspended = await s.TenantAsync("成员-已停用");
        var invited = await s.TenantAsync("成员-已邀请", TenantStatuses.Frozen);
        var unrelated = await s.TenantAsync("成员-无关");
        var user = await s.UserAsync();
        var other = await s.UserAsync();
        await s.Sql.AddMemberAsync(active, user.Id, "owner");
        await s.Sql.AddMemberAsync(suspended, user.Id, "member", "suspended");
        await s.Sql.AddMemberAsync(invited, user.Id, "viewer", "invited");
        await s.Sql.AddMemberAsync(unrelated, other.Id, "owner");
        var store = s.Tenants();

        var expected = new[] { active, suspended, invited }.Order().ToArray();
        Assert.Equal(expected, (await store.ListAsync(new(MemberEmail: user.Email))).Items.Select(item => item.TenantId).Order());
        Assert.Equal(expected, (await store.ListAsync(new(MemberEmail: $"  {user.Email.ToUpperInvariant()} "))).Items.Select(item => item.TenantId).Order());
        // 与其他条件组合。
        Assert.Equal([invited], (await store.ListAsync(new(MemberEmail: user.Email, Status: "frozen"))).Items.Select(item => item.TenantId));
        Assert.Equal([unrelated], (await store.ListAsync(new(MemberEmail: other.Email, Q: s.Token))).Items.Select(item => item.TenantId));

        var nobody = await store.ListAsync(new(MemberEmail: $"nobody-{Guid.NewGuid():N}@example.test"));
        Assert.Empty(nobody.Items);
        Assert.Null(nobody.NextCursor);

        // 所有者是最早加入的 active owner；没有 active owner 的租户为空。
        var rows = (await store.ListAsync(new(Q: s.Token))).Items.ToDictionary(item => item.TenantId);
        Assert.Equal(new AdminTenantOwnerView(user.Id, user.Email, null), rows[active].Owner);
        Assert.Null(rows[suspended].Owner);
        Assert.Null(rows[invited].Owner);
    }

    // AC3：翻页稳定；同一创建时间按标识倒序；翻页途中新注册的租户不进入后续页；已删除的租户不出现。
    [AdminTenantsDatabaseFact]
    public async Task PagingIsStableWhileTenantsAreCreatedAndDeletedTenantsNeverAppear()
    {
        await using var s = new AdminTenantsScope();
        var at = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        var tenants = new List<(Guid Id, DateTime CreatedAt)>();
        // 第 2、3 个租户的创建时间相同，顺序只能靠标识决定。
        foreach (var offset in new[] { 0, 1, 1, 2, 3 })
        {
            var createdAt = at.AddSeconds(offset).AddTicks(1_234_560);
            tenants.Add((await s.TenantAsync($"翻页 {tenants.Count}", createdAt: createdAt), createdAt));
        }
        var deleted = await s.TenantAsync("翻页 已删除", createdAt: at.AddSeconds(2).AddTicks(10));
        await s.Sql.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", deleted.ToString()));
        var store = s.Tenants();
        var expected = tenants.OrderByDescending(tenant => tenant.CreatedAt)
            .ThenByDescending(tenant => tenant.Id.ToString("N"), StringComparer.Ordinal).Select(tenant => tenant.Id).ToArray();

        var first = await store.ListAsync(new(Q: s.Token, Limit: 2));
        Assert.Equal(expected[..2], first.Items.Select(item => item.TenantId));
        Assert.NotNull(first.NextCursor);

        // 第一页之后注册的租户比游标新：不出现在后续页，也不会把已有的行挤出去。
        var late = await s.TenantAsync("翻页 新注册", createdAt: at.AddSeconds(10));
        var second = await store.ListAsync(new(Q: s.Token, Limit: 2, Cursor: first.NextCursor));
        Assert.Equal(expected[2..4], second.Items.Select(item => item.TenantId));
        Assert.NotNull(second.NextCursor);
        var third = await store.ListAsync(new(Q: s.Token, Limit: 2, Cursor: second.NextCursor));
        Assert.Equal(expected[4..], third.Items.Select(item => item.TenantId));
        Assert.Null(third.NextCursor);

        var paged = first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.TenantId).ToArray();
        Assert.Equal(expected, paged);
        Assert.DoesNotContain(late, paged);
        Assert.DoesNotContain(deleted, paged);
        // 从头再查：新租户在最前面，已删除的仍然不出现；恰好取完时没有下一页。
        var fresh = await store.ListAsync(new(Q: s.Token, Limit: 6));
        Assert.Equal(expected.Prepend(late), fresh.Items.Select(item => item.TenantId));
        Assert.Null(fresh.NextCursor);
        Assert.Empty((await store.ListAsync(new(TenantId: deleted))).Items);
        // 创建时间以库里的微秒精度原样返回。
        Assert.Equal(tenants[0].CreatedAt, fresh.Items.Single(item => item.TenantId == tenants[0].Id).CreatedAt.UtcDateTime);
    }

    // AC6：列表行的套餐、积分、三项用量与上限，和同一租户的后台订阅视图逐项相等。
    [AdminTenantsDatabaseFact]
    public async Task ListRowEqualsTheAdminSubscriptionViewItemByItem()
    {
        await using var s = new AdminTenantsScope();
        var paid = await s.PaidPlanAsync();
        var busy = await s.TenantAsync("用量-付费");
        var lapsed = await s.TenantAsync("用量-已到期");
        var trial = await s.TenantAsync("用量-免费");
        await s.SetPlanAsync(busy, paid, "admin", DateTime.UtcNow.AddDays(20));
        await s.SetPlanAsync(lapsed, paid, "redeem", DateTime.UtcNow.AddDays(-2));
        await s.Sql.ExecAsync("""
            UPDATE credit_accounts SET available_credits = 1234.500, reserved_credits = 65.250, lifetime_granted = 2000, lifetime_captured = 700.250
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", busy.ToString()));

        // 两个活跃品牌、一个归档品牌；活跃提问只数启用、未归档且品牌 active 的。
        var first = await s.BrandAsync(busy, "用量品牌一");
        var second = await s.BrandAsync(busy, "用量品牌二");
        var archived = await s.BrandAsync(busy, "用量品牌归档", status: "archived");
        await s.PromptAsync(first);
        await s.PromptAsync(first);
        await s.PromptAsync(second);
        await s.PromptAsync(first, enabled: false);
        await s.PromptAsync(second, archived: true);
        await s.PromptAsync(archived);
        // 成员：active 与 invited 占名额，suspended 不占。
        var owner = await s.UserAsync();
        foreach (var (role, status) in new[] { ("owner", "active"), ("member", "invited"), ("viewer", "suspended"), ("admin", "active") })
            await s.Sql.AddMemberAsync(busy, role == "owner" ? owner.Id : (await s.UserAsync()).Id, role, status);
        await s.Sql.AddMemberAsync(lapsed, owner.Id, "owner");
        await s.BrandAsync(lapsed, "到期品牌");

        var store = s.Tenants();
        var rows = (await store.ListAsync(new(Q: s.Token))).Items.ToDictionary(item => item.TenantId);
        foreach (var tenant in new[] { busy, lapsed, trial })
        {
            var view = (await s.Sql.Subscriptions.GetForAdminAsync(tenant)).Subscription;
            var row = rows[tenant];
            Assert.Equal((view.Plan.Code, view.Plan.Name, view.ExpiresAt), (row.Plan!.Code, row.Plan.Name, row.Plan.ExpiresAt));
            Assert.Equal((view.Usage.AvailableCredits, view.Usage.ReservedCredits), (row.AvailableCredits, row.ReservedCredits));
            Assert.Equal(view.Usage.Brands, row.Brands);
            Assert.Equal(view.Usage.Members, row.Members);
            Assert.Equal(view.Usage.Prompts, row.Prompts);
            Assert.Equal((view.Plan.Limits.MaxBrands, view.Plan.Limits.MaxMembers, view.Plan.Limits.MaxPrompts),
                (row.Brands.Limit, row.Members.Limit, row.Prompts.Limit));
        }
        // 断言不是在比较一堆零：具体数字按上面造的数据。
        Assert.Equal((2, 3, 3), (rows[busy].Brands.Current, rows[busy].Members.Current, rows[busy].Prompts.Current));
        Assert.Equal((1234.5m, 65.25m), (rows[busy].AvailableCredits, rows[busy].ReservedCredits));
        Assert.Equal((paid, "free_trial", "free_trial"), (rows[busy].Plan!.Code, rows[lapsed].Plan!.Code, rows[trial].Plan!.Code));
        Assert.Equal((1, 1, 0), (rows[lapsed].Brands.Current, rows[lapsed].Members.Current, rows[lapsed].Prompts.Current));
        Assert.Equal((0, 0, 0), (rows[trial].Brands.Current, rows[trial].Members.Current, rows[trial].Prompts.Current));
        // 读列表不会顺手补建积分账户（ICreditStore.GetAccountAsync 会 INSERT IGNORE，这里不用它）。
        var bare = await s.TenantAsync("用量-无账户");
        await s.Sql.ExecAsync("DELETE FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", bare.ToString()));
        var bareRow = Assert.Single((await store.ListAsync(new(TenantId: bare))).Items);
        Assert.Equal((0m, 0m), (bareRow.AvailableCredits, bareRow.ReservedCredits));
        await store.GetAsync(bare);
        Assert.Equal(0, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", bare.ToString())));
    }

    // AC7：最近 7×24 小时内创建的检测，不分状态和渠道；恰好 7 天前的那一条算，再早一微秒的不算。
    [AdminTenantsDatabaseFact]
    public async Task ChecksOfTheLastSevenDaysAreCountedByCreationTimeAcrossAllThreeChannels()
    {
        await using var s = new AdminTenantsScope();
        var now = new DateTimeOffset(2026, 9, 20, 3, 0, 0, TimeSpan.Zero);
        var tenant = await s.TenantAsync("检测数");
        var quiet = await s.TenantAsync("检测数-无检测");
        var site = await s.BrandAsync(tenant, "检测数品牌");
        var prompt = await s.PromptAsync(site);
        var (run, target) = await s.RunAsync(tenant, site, "partial_failed", now.AddDays(-8));
        var since = now.AddDays(-7);

        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Api, "succeeded", since.AddTicks(-10), since.AddTicks(-10));
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Api, "failed", since.AddDays(-1), null);
        Assert.Equal(0, (await RowAsync()).ChecksLast7Days);

        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Api, "succeeded", since, since);
        Assert.Equal(1, (await RowAsync()).ChecksLast7Days);

        // 三条采集路径、不同状态都计入。
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Api, "failed", now.AddDays(-3), null);
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.App, "cancelled", now.AddDays(-2), now.AddDays(-2));
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.Web, "pending", now.AddHours(-1), null);
        await s.CheckAsync(tenant, site, run, target, prompt, AdminTenantsScope.App, "running", now.AddMinutes(-5), null);
        Assert.Equal(5, (await RowAsync()).ChecksLast7Days);
        Assert.Equal(5, await s.Sql.ScalarAsync(
            "SELECT COUNT(*) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant) AND created_at >= @since;",
            ("@tenant", tenant.ToString()), ("@since", since.UtcDateTime)));
        Assert.Equal(7, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM visibility_checks WHERE tenant_id = UUID_TO_BIN(@tenant);",
            ("@tenant", tenant.ToString())));
        Assert.Equal(0, Assert.Single((await s.Tenants(Clock(now)).ListAsync(new(TenantId: quiet))).Items).ChecksLast7Days);

        async Task<AdminTenantListItem> RowAsync() => Assert.Single((await s.Tenants(Clock(now)).ListAsync(new(TenantId: tenant))).Items);
    }

    // AC8：App 渠道的筛选与每行标记跟随进程配置的开放名单；名单为空时所有租户都是「未开放」。
    [AdminTenantsDatabaseFact]
    public async Task AppChannelFlagAndFilterFollowTheConfiguredListAndAnEmptyListMeansNobodyIsOpen()
    {
        await using var s = new AdminTenantsScope();
        var open = await s.TenantAsync("App 已开放");
        var closed = await s.TenantAsync("App 未开放");
        var alsoClosed = await s.TenantAsync("App 未开放二", TenantStatuses.Frozen);

        var listed = s.Tenants(open: [open, Guid.NewGuid()]);
        Assert.Equal([open], (await listed.ListAsync(new(Q: s.Token, AppChannelOpen: true))).Items.Select(item => item.TenantId));
        Assert.Equal(new[] { closed, alsoClosed }.Order(),
            (await listed.ListAsync(new(Q: s.Token, AppChannelOpen: false))).Items.Select(item => item.TenantId).Order());
        var flags = (await listed.ListAsync(new(Q: s.Token))).Items.ToDictionary(item => item.TenantId, item => item.AppChannelOpen);
        Assert.Equal((true, false, false), (flags[open], flags[closed], flags[alsoClosed]));
        // 与其他条件组合。
        Assert.Equal([alsoClosed], (await listed.ListAsync(new(Q: s.Token, AppChannelOpen: false, Status: "frozen"))).Items.Select(item => item.TenantId));
        Assert.True((await listed.GetAsync(open)).Features.AppChannelOpen);
        Assert.False((await listed.GetAsync(closed)).Features.AppChannelOpen);

        // 名单为空：true 直接是空页（不带任何其他条件也一样），false 不过滤，每行都是未开放。
        var empty = s.Tenants();
        var none = await empty.ListAsync(new(AppChannelOpen: true));
        Assert.Empty(none.Items);
        Assert.Null(none.NextCursor);
        var everyone = (await empty.ListAsync(new(Q: s.Token, AppChannelOpen: false))).Items;
        Assert.Equal(new[] { open, closed, alsoClosed }.Order(), everyone.Select(item => item.TenantId).Order());
        Assert.All(everyone, item => Assert.False(item.AppChannelOpen));
        Assert.False((await empty.GetAsync(open)).Features.AppChannelOpen);
        // 空名单的 true 也先校验参数：不存在的套餐编码仍然是 400，而不是空页。
        await AdminUsersSql.AssertCodeAsync("INVALID_QUERY", 400, () => empty.ListAsync(new(AppChannelOpen: true, PlanCode: "no_such_plan")));
    }

    // AC9：详情的各个部分；订阅与配额和后台订阅接口逐项相等；冻结中的租户带冻结时间、原因和操作人。
    [AdminTenantsDatabaseFact]
    public async Task DetailReturnsEveryPartAndTheSubscriptionEqualsTheAdminSubscriptionView()
    {
        await using var s = new AdminTenantsScope();
        var paid = await s.PaidPlanAsync();
        var tenant = await s.TenantAsync("详情");
        await s.SetPlanAsync(tenant, paid, "admin", DateTime.UtcNow.AddDays(30));
        var admin = await s.UserAsync(displayName: "值班管理员");
        var owner = await s.UserAsync(displayName: "所有者");
        var disabled = await s.UserAsync(status: "disabled");
        var early = await s.UserAsync();
        // 成员：owner 在前，其余按加入时间；所有状态都列出。
        await s.MemberAsync(tenant, early.Id, "member", "active", "2026-01-01 00:00:00");
        await s.MemberAsync(tenant, disabled.Id, "viewer", "suspended", "2026-01-02 00:00:00");
        await s.MemberAsync(tenant, owner.Id, "owner", "active", "2026-01-03 00:00:00");

        // 积分：账户四列 + 12 条账本，只返回最近 10 条（时间倒序）。
        await s.Sql.ExecAsync("""
            UPDATE credit_accounts SET available_credits = 88.5, reserved_credits = 11.5, lifetime_granted = 300, lifetime_captured = 200
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@tenant", tenant.ToString()));
        var ledger = new List<Guid>();
        for (var index = 0; index < 12; index++)
        {
            var id = Guid.NewGuid();
            ledger.Add(id);
            await s.Sql.ExecAsync("""
                INSERT INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, external_reference, reason, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), @type, @amount, @balance, @reference, @reason, @at);
                """, ("@id", id.ToString()), ("@tenant", tenant.ToString()), ("@type", index % 2 == 0 ? "grant" : "capture"),
                ("@amount", 10m + index), ("@balance", 100m + index), ("@reference", $"m3-detail-{id:N}"),
                ("@reason", index == 11 ? null : $"第 {index} 条"), ("@at", new DateTime(2026, 5, 1, 0, 0, index, DateTimeKind.Utc)));
        }

        // 品牌：含归档，按创建时间升序；三种监控状态；活跃提问数与启用目标数。
        var enabledBrand = await s.BrandAsync(tenant, "详情-监控开启", created: "2026-02-01 00:00:00");
        var pausedBrand = await s.BrandAsync(tenant, "详情-监控暂停", host: null, created: "2026-02-02 00:00:00");
        var noneBrand = await s.BrandAsync(tenant, "详情-归档", status: "archived", created: "2026-02-03 00:00:00");
        await s.ScheduleAsync(tenant, enabledBrand, PromptMonitoringIdentity.ScheduleName, enabled: true);
        await s.ScheduleAsync(tenant, pausedBrand, PromptMonitoringIdentity.ScheduleName, enabled: false);
        await s.ScheduleAsync(tenant, noneBrand, PromptMonitoringIdentity.NightScheduleName, enabled: true);
        await s.PromptAsync(enabledBrand);
        await s.PromptAsync(enabledBrand);
        await s.PromptAsync(enabledBrand, enabled: false);
        await s.PromptAsync(noneBrand);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, enabledBrand, "cloro", "chatgpt", "US", "en-US", enabled: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, enabledBrand, "doubao_api", "doubao", "CN", "zh-CN", enabled: true);
        await TeamMonitoringConfigSqlTests.SeedTargetAsync(s.Cs, tenant, enabledBrand, "cloro", "perplexity", "US", "en-US", enabled: false);

        // MCP 令牌：两个有效、一个已吊销、一个已过期。
        await s.Sql.AddMcpTokenAsync(owner.Id, tenant);
        await s.Sql.AddMcpTokenAsync(early.Id, tenant);
        var revoked = await s.Sql.AddMcpTokenAsync(owner.Id, tenant);
        var expired = await s.Sql.AddMcpTokenAsync(owner.Id, tenant);
        await s.Sql.ExecAsync("UPDATE mcp_access_tokens SET revoked_at = UTC_TIMESTAMP(6) WHERE token_hash = @hash;", ("@hash", McpTokenCodec.Hash(revoked)));
        await s.Sql.ExecAsync("""
            UPDATE mcp_access_tokens SET created_at = UTC_TIMESTAMP(6) - INTERVAL 3 DAY, expires_at = UTC_TIMESTAMP(6) - INTERVAL 1 DAY
            WHERE token_hash = @hash;
            """, ("@hash", McpTokenCodec.Hash(expired)));

        var store = s.Tenants(open: [tenant]);
        var before = await store.GetAsync(tenant);
        Assert.Equal((tenant, $"{s.Token} 详情", TenantStatuses.Active, false), (before.Tenant.TenantId, before.Tenant.Name, before.Tenant.Status, before.Tenant.IsSystem));
        Assert.Null(before.Tenant.Freeze);

        // 冻结：详情带出本次冻结的时间、原因和操作人（取自同一事务写下的审计记录）。
        var frozenAt = DateTimeOffset.UtcNow;
        await store.SetStatusAsync(tenant, new("frozen", "  欠费超过 30 天  "), s.Actor(admin.Id));
        var detail = await store.GetAsync(tenant);
        Assert.Equal(TenantStatuses.Frozen, detail.Tenant.Status);
        var freeze = detail.Tenant.Freeze!;
        Assert.Equal(("欠费超过 30 天", admin.Id, admin.Email, "值班管理员"), (freeze.Reason, freeze.ActorUserId, freeze.ActorEmail, freeze.ActorDisplayName));
        Assert.InRange(freeze.FrozenAt, frozenAt.AddSeconds(-5), DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.True(detail.Tenant.UpdatedAt >= before.Tenant.UpdatedAt);
        Assert.Equal(before.Tenant.CreatedAt, detail.Tenant.CreatedAt);

        // 成员。
        Assert.Equal(3, detail.Members.Total);
        Assert.Equal(
            [
                new AdminTenantMemberView(owner.Id, owner.Email, "所有者", "active", "owner", "active", Utc("2026-01-03")),
                new AdminTenantMemberView(early.Id, early.Email, null, "active", "member", "active", Utc("2026-01-01")),
                new AdminTenantMemberView(disabled.Id, disabled.Email, null, "disabled", "viewer", "suspended", Utc("2026-01-02")),
            ], detail.Members.Items);

        // 订阅与配额：与后台订阅接口的返回逐项相等（序列化后逐字比较，含事件列表）。
        var subscription = await s.Sql.Subscriptions.GetForAdminAsync(tenant);
        Assert.Equal(JsonSerializer.Serialize(subscription, Web), JsonSerializer.Serialize(detail.Subscription, Web));
        Assert.Equal(paid, detail.Subscription!.Subscription.Plan.Code);
        Assert.Equal(subscription.Subscription.Plan.Features, detail.Features.PlanFeatures);

        // 积分。
        Assert.Equal((88.5m, 11.5m, 300m, 200m),
            (detail.Credits.Available, detail.Credits.Reserved, detail.Credits.LifetimeGranted, detail.Credits.LifetimeCaptured));
        Assert.Equal(ledger.AsEnumerable().Reverse().Take(10), detail.Credits.RecentEntries.Select(entry => entry.Id));
        var newest = detail.Credits.RecentEntries[0];
        Assert.Equal(("capture", 21m, 111m, (string?)null, new DateTimeOffset(2026, 5, 1, 0, 0, 11, TimeSpan.Zero)),
            (newest.EntryType, newest.Amount, newest.BalanceAfter, newest.Reason, newest.CreatedAt));
        Assert.Equal("第 10 条", detail.Credits.RecentEntries[1].Reason);

        // 品牌。
        Assert.Equal(3, detail.Brands.Total);
        Assert.Equal([enabledBrand, pausedBrand, noneBrand], detail.Brands.Items.Select(brand => brand.SiteId));
        var brands = detail.Brands.Items.ToDictionary(brand => brand.SiteId);
        Assert.Equal(("详情-监控开启", "active", 2, 2, "enabled", Utc("2026-02-01")),
            (brands[enabledBrand].Name, brands[enabledBrand].Status, brands[enabledBrand].ActivePrompts, brands[enabledBrand].EnabledTargets,
                brands[enabledBrand].MonitoringState, brands[enabledBrand].CreatedAt));
        Assert.NotNull(brands[enabledBrand].Host);
        Assert.Equal(((string?)null, "active", 0, 0, "paused"),
            (brands[pausedBrand].Host, brands[pausedBrand].Status, brands[pausedBrand].ActivePrompts, brands[pausedBrand].EnabledTargets,
                brands[pausedBrand].MonitoringState));
        // 只有凌晨计划的品牌不算开启；归档品牌照常列出。
        Assert.Equal(("archived", 1, 0, "none"),
            (brands[noneBrand].Status, brands[noneBrand].ActivePrompts, brands[noneBrand].EnabledTargets, brands[noneBrand].MonitoringState));

        // 特性。
        Assert.Equal((true, false, 2), (detail.Features.AppChannelOpen, detail.Features.IsFreeCheckTenant, detail.Features.ActiveMcpTokenCount));

        // 恢复后冻结信息不再返回（历史冻结记录仍在审计里）。
        await store.SetStatusAsync(tenant, new("active", "已补缴"), s.Actor(admin.Id));
        Assert.Null((await store.GetAsync(tenant)).Tenant.Freeze);

        static DateTimeOffset Utc(string day) => DateTimeOffset.Parse(day + "T00:00:00Z", CultureInfo.InvariantCulture);
    }

    // AC1、AC9：不存在或已删除的租户 404；系统租户带系统标记、订阅为空。
    [AdminTenantsDatabaseFact]
    public async Task MissingAndDeletedTenantsAreNotFoundAndSystemTenantsHaveNoSubscription()
    {
        await using var s = new AdminTenantsScope();
        var store = s.Tenants();
        await AdminUsersSql.AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.GetAsync(Guid.NewGuid()));
        var deleted = await s.TenantAsync("已删除");
        await s.Sql.ExecAsync("UPDATE tenants SET deleted_at = UTC_TIMESTAMP(6) WHERE id = UUID_TO_BIN(@tenant);", ("@tenant", deleted.ToString()));
        await AdminUsersSql.AssertCodeAsync("TENANT_NOT_FOUND", 404, () => store.GetAsync(deleted));

        foreach (var system in SystemTenants.All)
        {
            // 系统租户由迁移 059 / 071 / 076 建立（隔离库须执行到 076）；没有订阅行，也没有成员。
            Assert.Equal(1, await s.Sql.ScalarAsync("SELECT COUNT(*) FROM tenants WHERE id = UUID_TO_BIN(@tenant) AND deleted_at IS NULL;",
                ("@tenant", system.ToString())));
            var detail = await store.GetAsync(system);
            Assert.True(detail.Tenant.IsSystem);
            Assert.Null(detail.Subscription);
            Assert.Null(detail.Features.PlanFeatures);
            Assert.Equal(system == FreeCheckDefinition.TenantId, detail.Features.IsFreeCheckTenant);
            Assert.Null(detail.Tenant.Freeze);

            var row = Assert.Single((await store.ListAsync(new(TenantId: system))).Items);
            Assert.True(row.IsSystem);
            Assert.Null(row.Plan);
            Assert.Equal(((int?)null, (int?)null, (int?)null), (row.Brands.Limit, row.Members.Limit, row.Prompts.Limit));
            // 没有订阅行的租户不匹配任何套餐与到期筛选。
            Assert.Empty((await store.ListAsync(new(TenantId: system, PlanCode: "free_trial"))).Items);
            Assert.Empty((await store.ListAsync(new(TenantId: system, Expiry: "expired"))).Items);
            Assert.Empty((await store.ListAsync(new(TenantId: system, Expiry: "expiring"))).Items);
        }
    }

    // AC9：成员和品牌超过 200 条时截断并返回总数。
    [AdminTenantsDatabaseFact]
    public async Task DetailTruncatesMembersAndBrandsAtTwoHundredAndReportsTheTotals()
    {
        await using var s = new AdminTenantsScope();
        var tenant = await s.TenantAsync("截断");
        const int count = 203;
        await s.BulkMembersAsync(tenant, count);
        await s.BulkBrandsAsync(tenant, count);

        var detail = await s.Tenants().GetAsync(tenant);
        Assert.Equal((200, count), (detail.Members.Items.Count, detail.Members.Total));
        Assert.Equal((200, count), (detail.Brands.Items.Count, detail.Brands.Total));
        // 截断保留的是排在前面的：owner 在最前，品牌是最早创建的 200 个。
        Assert.Equal("owner", detail.Members.Items[0].Role);
        Assert.Equal(detail.Members.Items.Skip(1).OrderBy(member => member.JoinedAt).Select(member => member.UserId),
            detail.Members.Items.Skip(1).Select(member => member.UserId));
        Assert.Equal(Enumerable.Range(0, 200).Select(index => $"批量品牌 {index:D3}"), detail.Brands.Items.Select(brand => brand.Name));
        // 列表行里的数字不受 200 的截断影响。
        var row = Assert.Single((await s.Tenants().ListAsync(new(TenantId: tenant))).Items);
        Assert.Equal((count, count), (row.Brands.Current, row.Members.Current));
    }

    private static AuthLoginThrottleTests.ManualTimeProvider Clock(DateTimeOffset now) => new(now);
}

/// <summary>
/// 后台租户与品牌目录隔离库用例的作用域：记录本用例造的租户与用户，结束时全部删除（租户连同它名下所有表的行）。
/// 另带造数方法（套餐、品牌、提问、计划、Run、检测、采集任务），时间全部由调用方显式给出，不依赖库时钟。
/// </summary>
internal sealed class AdminTenantsScope : IAsyncDisposable
{
    internal const string ClientIp = "203.0.113.47";
    internal const string UserAgent = "AdminTenantsSqlTest/1.0";

    internal static readonly Source Api = new("doubao_api", "doubao", "api", "api_response");
    internal static readonly Source App = new(AppChannelDefinition.Provider, "qwen", AppChannelDefinition.CaptureMode, "observed_surface");
    internal static readonly Source Web = new("domestic_collector", "deepseek", "scraped", "observed_surface");

    private readonly List<Guid> tenants = [];
    private readonly List<Guid> users = [];
    private int sample;

    internal AdminTenantsScope() : this(null) { }

    /// <param name="sql">造数与核对用的夹具；默认连 jogeoai_admin_tenants_test（见 <see cref="AdminTenantsSql"/>），别的隔离库传入自己的夹具。</param>
    internal AdminTenantsScope(AdminTenantsSql? sql) => Sql = sql ?? new AdminTenantsSql();

    internal AdminTenantsSql Sql { get; }

    internal string Cs => Sql.Connection;

    /// <summary>本用例独有的名称片段：租户名都带它，用 q 筛选就只看到自己造的租户。</summary>
    internal string Token { get; } = "m3" + Guid.NewGuid().ToString("N")[..14];

    internal AdminUsersSql.CapturingLogger<AdminAuditWriter> AuditLog { get; } = new();

    internal AdminUsersSql.CapturingLogger<AdminTenantStore> StoreLog { get; } = new();

    internal sealed record Source(string Provider, string Engine, string CaptureMode, string EvidenceClass);

    internal sealed record AuditRow(string Action, Guid Actor, string TargetType, string TargetId, Guid? TenantId, string? Reason,
        string? ClientIp, string? UserAgent, JsonElement? Before, JsonElement? After, string Raw);

    /// <summary>DATETIME(6) 精度（截断到微秒）的 UTC 时间。</summary>
    internal static DateTime Micro(DateTime value) => new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    internal AdminTenantStore Tenants(TimeProvider? clock = null, Guid[]? open = null)
        => new(Sql.Database, new AdminAuditWriter(AuditLog), clock ?? TimeProvider.System, Sql.Subscriptions,
            AppSiteTargetsSqlTests.OpenFor(open ?? []), StoreLog);

    internal AdminSiteDirectoryStore Sites(TimeProvider clock, Guid[]? open = null)
        => new(Sql.Database, clock, AppSiteTargetsSqlTests.OpenFor(open ?? []));

    internal AdminActor Actor(Guid userId) => new(userId, ClientIp, UserAgent);

    internal async Task<Guid> TenantAsync(string label = "租户", string status = TenantStatuses.Active, DateTime? createdAt = null)
    {
        var tenant = await Sql.CreateTenantAsync($"{Token} {label}", status);
        tenants.Add(tenant);
        if (createdAt is { } at)
            await Sql.ExecAsync("UPDATE tenants SET created_at = @at WHERE id = UUID_TO_BIN(@tenant);", ("@at", at), ("@tenant", tenant.ToString()));
        return tenant;
    }

    internal async Task<AdminTenantsSql.TestUser> UserAsync(string? password = null, string status = "active", string? displayName = null)
    {
        var user = await Sql.CreateUserAsync(password);
        users.Add(user.Id);
        if (status != "active" || displayName is not null)
            await Sql.ExecAsync("UPDATE auth_users SET status = @status, display_name = @name WHERE id = UUID_TO_BIN(@user);",
                ("@status", status), ("@name", displayName), ("@user", user.Id.ToString()));
        return user;
    }

    /// <summary>加一条成员关系并指定加入时间。</summary>
    internal Task MemberAsync(Guid tenant, Guid user, string role, string status, string joinedAt)
        => Sql.ExecAsync("""
            INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@tenant), UUID_TO_BIN(@user), @role, @status, @at, @at);
            """, ("@tenant", tenant.ToString()), ("@user", user.ToString()), ("@role", role), ("@status", status), ("@at", joinedAt));

    /// <summary>一次写入 count 个用户并让他们成为租户成员：第一个是 owner，其余是 member，加入时间逐个递增。</summary>
    internal async Task BulkMembersAsync(Guid tenant, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        users.AddRange(ids);
        var userRows = string.Join(",", ids.Select(id =>
            $"(UUID_TO_BIN('{id}'), 'at-{id:N}@example.test', 'not-a-login', NULL, 'active', FALSE, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))"));
        var memberRows = string.Join(",", ids.Select((id, index) =>
            $"(UUID_TO_BIN(@tenant), UUID_TO_BIN('{id}'), '{(index == 0 ? "owner" : "member")}', 'active', '2026-01-01' + INTERVAL {index} SECOND, UTC_TIMESTAMP(6))"));
        await Sql.ExecAsync($"""
            INSERT INTO auth_users (id, email, password_hash, display_name, status, is_system_admin, email_verified_at, created_at, updated_at)
            VALUES {userRows};
            INSERT INTO tenant_members (tenant_id, user_id, role, status, created_at, updated_at) VALUES {memberRows};
            """, ("@tenant", tenant.ToString()));
    }

    /// <summary>一次写入 count 个活跃品牌（只有 sites 行），创建时间逐个递增，名称为「批量品牌 000」起。</summary>
    internal async Task BulkBrandsAsync(Guid tenant, int count)
    {
        var rows = string.Join(",", Enumerable.Range(0, count).Select(index =>
        {
            var site = Guid.NewGuid();
            return $"(UUID_TO_BIN('{site}'), UUID_TO_BIN(@tenant), 'bulk-{site:N}.test', '批量品牌 {index:D3}', 'active', "
                + $"'2026-01-01' + INTERVAL {index} SECOND, UTC_TIMESTAMP(6))";
        }));
        await Sql.ExecAsync($"INSERT INTO sites (id, tenant_id, host, display_name, status, created_at, updated_at) VALUES {rows};",
            ("@tenant", tenant.ToString()));
    }

    /// <summary>成员上限最小的付费套餐编码（迁移 024 的目录）；用它给租户指定一个非免费套餐。</summary>
    internal async Task<string> PaidPlanAsync()
        => (string)(await Sql.ValueAsync("SELECT code FROM subscription_plans WHERE code <> 'free_trial' ORDER BY sort_order, code LIMIT 1;"))!;

    /// <summary>把租户换到成员上限最大的套餐（不限优先），让与上限无关的成员用例不受免费体验版 1 人上限的影响。</summary>
    internal async Task RoomyAsync(Guid tenant)
    {
        var code = (string)(await Sql.ValueAsync(
            "SELECT code FROM subscription_plans ORDER BY max_members IS NULL DESC, max_members DESC, code LIMIT 1;"))!;
        await SetPlanAsync(tenant, code, "admin", null);
    }

    /// <summary>成员上限不小于 3 的付费套餐里上限最小的那个（编码, 上限）；上限按库里的当前值，不写死。</summary>
    internal async Task<(string Code, int Limit)> LimitedPlanAsync()
    {
        var rows = await TeamMonitoringConfigSqlTests.RowsAsync(Cs,
            "SELECT code, max_members FROM subscription_plans WHERE code <> 'free_trial' AND max_members >= 3 ORDER BY max_members, code LIMIT 1;");
        Assert.Single(rows);
        return (rows[0][0]!, int.Parse(rows[0][1]!, CultureInfo.InvariantCulture));
    }

    /// <summary>用会话令牌走一次真实的会话校验（等同于下一次请求）：返回会话标识与各团队的（角色, 租户状态）；会话无效时为空。</summary>
    internal async Task<(Guid SessionId, Dictionary<Guid, (string Role, string TenantStatus)> Teams)?> SessionAsync(string token)
    {
        var context = await Sql.Identity.ValidateSessionAsync(token);
        if (context is null) return null;
        return (context.SessionId, context.User.Memberships.ToDictionary(item => item.TenantId, item => (item.Role, item.TenantStatus)));
    }

    /// <summary>
    /// 先用另一个事务执行给定的加锁读（<c>SELECT … FOR UPDATE</c>）占住行锁，再启动全部操作；确认它们都在等待后放开，
    /// 使它们在同一把锁上真正竞争。返回各自的结果或异常（按传入顺序）。
    /// </summary>
    internal async Task<object?[]> RaceBehindAsync(string lockSql, (string Name, object? Value)[] args, params Func<Task<object>>[] operations)
    {
        await using var gate = await Sql.OpenAsync();
        await using var transaction = await gate.BeginTransactionAsync();
        await using (var command = new MySqlCommand(lockSql, gate, transaction))
        {
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "加锁读没有锁到任何行");
        }
        var racing = AdminUsersSql.RaceAsync(operations);
        await Task.Delay(150);
        Assert.False(racing.IsCompleted, "并发操作应当都在被锁住的行上等待");
        await transaction.RollbackAsync();
        return await racing;
    }

    internal Task SetPlanAsync(Guid tenant, string planCode, string source, DateTime? expiresAt)
        => Sql.ExecAsync("""
            UPDATE tenant_subscriptions SET plan_code = @plan, source = @source, expires_at = @expires, updated_at = UTC_TIMESTAMP(6)
            WHERE tenant_id = UUID_TO_BIN(@tenant);
            """, ("@plan", planCode), ("@source", source), ("@expires", expiresAt is { } at ? Micro(at) : null), ("@tenant", tenant.ToString()));

    /// <summary>新建品牌（sites、site_brand_settings、subject_terms）。host 传空串时用自动生成的域名，传 null 时没有主域名。</summary>
    internal async Task<Guid> BrandAsync(Guid tenant, string name, string? host = "", string status = "active",
        string created = "2026-06-01 00:00:00")
    {
        var site = await TeamMonitoringConfigSqlTests.SeedBrandAsync(Cs, tenant, name, null, "zh-CN", created, status);
        if (host != "")
            await Sql.ExecAsync("UPDATE sites SET host = @host WHERE id = UUID_TO_BIN(@site);", ("@host", host), ("@site", site.ToString()));
        return site;
    }

    internal async Task<Guid> PromptAsync(Guid site, bool enabled = true, bool archived = false)
    {
        var prompt = Guid.NewGuid();
        var version = Guid.NewGuid();
        await Sql.ExecAsync("""
            INSERT INTO prompts (id, site_id, content, locale, enabled, created_at, updated_at)
              VALUES (UUID_TO_BIN(@prompt), UUID_TO_BIN(@site), @content, 'zh-CN', @enabled, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO prompt_versions (id, site_id, prompt_id, version, content, locale, branded_status, branded_source, created_at)
              VALUES (UUID_TO_BIN(@version), UUID_TO_BIN(@site), UUID_TO_BIN(@prompt), 1, @content, 'zh-CN', 'unbranded', 'system', UTC_TIMESTAMP(6));
            UPDATE prompts SET current_version_id = UUID_TO_BIN(@version), archived_at = IF(@archived, UTC_TIMESTAMP(6), NULL)
              WHERE id = UUID_TO_BIN(@prompt);
            """, ("@prompt", prompt.ToString()), ("@site", site.ToString()), ("@version", version.ToString()),
            ("@content", $"哪个工具更好用？{prompt:N}"), ("@enabled", enabled), ("@archived", archived));
        return prompt;
    }

    internal Task ScheduleAsync(Guid tenant, Guid site, string name, bool enabled, string created = "2026-06-01 00:00:00")
        => Sql.ExecAsync("""
            INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, local_time, time_zone, selection_snapshot, enabled,
                created_at, updated_at)
            VALUES (UUID_TO_BIN(UUID()), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'daily', '09:11:00', 'Asia/Shanghai',
                JSON_OBJECT(), @enabled, @created, @created);
            """, ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@name", name), ("@enabled", enabled), ("@created", created));

    internal async Task<(Guid Run, Guid Target)> RunAsync(Guid tenant, Guid site, string status, DateTimeOffset createdAt)
    {
        var run = Guid.NewGuid();
        var target = Guid.NewGuid();
        await Sql.ExecAsync("""
            INSERT INTO visibility_runs (id, tenant_id, site_id, status, idempotency_key, requested_at, total_checks, succeeded_checks,
                created_at, updated_at)
            VALUES (UUID_TO_BIN(@run), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @status, @key, @created, 0, 0, @created, @created);
            INSERT INTO run_engines (id, run_id, engine, provider, target_key, capture_mode, country, locale, created_at)
            VALUES (UUID_TO_BIN(@target), UUID_TO_BIN(@run), 'doubao', 'doubao_api', @targetKey, 'api', 'CN', 'zh-CN', @created);
            """, ("@run", run.ToString()), ("@tenant", tenant.ToString()), ("@site", site.ToString()), ("@status", status),
            ("@key", Guid.NewGuid().ToString()), ("@created", createdAt.UtcDateTime), ("@target", target.ToString()),
            ("@targetKey", Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '0')));
        return (run, target);
    }

    /// <summary>
    /// 写入一条检测，创建时间与完成时间由调用方给出；终态检测照生产路径登记到达记录（<see cref="AnalysisEnqueue.QueueAsync"/>）。
    /// </summary>
    internal async Task<Guid> CheckAsync(Guid tenant, Guid site, Guid run, Guid target, Guid prompt, Source source, string status,
        DateTimeOffset createdAt, DateTimeOffset? capturedAt)
    {
        var check = Guid.NewGuid();
        await using var connection = await Sql.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var insert = new MySqlCommand("""
            INSERT INTO visibility_checks (id, tenant_id, site_id, run_id, prompt_id, engine, provider,
                status, prompt_snapshot, answer, answer_present, captured_at, capture_mode, evidence_class,
                country, locale, run_target_id, sample_index, prompt_version_id, prompt_tags_snapshot,
                branded_status_snapshot, subject_config_version, model_version, created_at, updated_at)
            SELECT UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@run), p.id,
                @engine, @provider, @status, p.content, @answer, @present, @captured,
                @mode, @evidence, 'CN', 'zh-CN', UUID_TO_BIN(@target), @sample,
                p.current_version_id, JSON_ARRAY(), 'unbranded', b.subject_config_version, NULL, @created, @created
            FROM prompts p JOIN site_brand_settings b ON b.site_id = p.site_id
            WHERE p.id = UUID_TO_BIN(@prompt);
            """, connection, transaction))
        {
            var succeeded = status == "succeeded";
            insert.Parameters.AddWithValue("@check", check.ToString());
            insert.Parameters.AddWithValue("@tenant", tenant.ToString());
            insert.Parameters.AddWithValue("@site", site.ToString());
            insert.Parameters.AddWithValue("@run", run.ToString());
            insert.Parameters.AddWithValue("@prompt", prompt.ToString());
            insert.Parameters.AddWithValue("@target", target.ToString());
            insert.Parameters.AddWithValue("@sample", Interlocked.Increment(ref sample));
            insert.Parameters.AddWithValue("@engine", source.Engine);
            insert.Parameters.AddWithValue("@provider", source.Provider);
            insert.Parameters.AddWithValue("@mode", source.CaptureMode);
            insert.Parameters.AddWithValue("@evidence", source.EvidenceClass);
            insert.Parameters.AddWithValue("@status", status);
            insert.Parameters.AddWithValue("@answer", succeeded ? "测试回答" : DBNull.Value);
            insert.Parameters.AddWithValue("@present", succeeded);
            insert.Parameters.AddWithValue("@captured", capturedAt?.UtcDateTime ?? (object)DBNull.Value);
            insert.Parameters.AddWithValue("@created", createdAt.UtcDateTime);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }
        if (status is "succeeded" or "failed" or "cancelled")
            await AnalysisEnqueue.QueueAsync(connection, transaction, check, CancellationToken.None);
        await transaction.CommitAsync();
        return check;
    }

    internal async Task CollectorTaskAsync(Guid tenant, Guid run, Guid check, string platform, string channel, string status)
    {
        var leased = status is "leased" or "collecting";
        await using var connection = await Sql.OpenAsync();
        await using var command = new MySqlCommand("""
            INSERT INTO collector_tasks (id, tenant_id, run_id, check_id, platform_entry_id, platform_code, region, language, channel,
                question_snapshot, status, lease_owner, lease_until, next_attempt_at, created_at, updated_at)
            SELECT UUID_TO_BIN(@task), UUID_TO_BIN(@tenant), UUID_TO_BIN(@run), UUID_TO_BIN(@check), e.id, @platform, 'cn', 'zh-CN',
                @channel, '测试提问', @status, @owner, @until, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM collector_platform_entries e
            WHERE e.platform_code = @platform AND e.channel = @channel
            ORDER BY e.version DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("@task", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("@tenant", tenant.ToString());
        command.Parameters.AddWithValue("@run", run.ToString());
        command.Parameters.AddWithValue("@check", check.ToString());
        command.Parameters.AddWithValue("@platform", platform);
        command.Parameters.AddWithValue("@channel", channel);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@owner", leased ? "admin-tenants-test" : DBNull.Value);
        command.Parameters.AddWithValue("@until", leased ? DateTime.UtcNow.AddHours(1) : DBNull.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>目标为该租户的全部审计记录，按写入顺序。</summary>
    internal async Task<List<AuditRow>> AuditsAsync(Guid tenant)
    {
        await using var connection = await Sql.OpenAsync();
        await using var command = new MySqlCommand("""
            SELECT action, BIN_TO_UUID(actor_user_id), target_type, target_id, BIN_TO_UUID(tenant_id), reason, client_ip, user_agent,
                CAST(before_json AS CHAR), CAST(after_json AS CHAR),
                CONCAT_WS('|', BIN_TO_UUID(id), created_at, BIN_TO_UUID(actor_user_id), action, target_type, target_id,
                    COALESCE(BIN_TO_UUID(tenant_id), ''), COALESCE(reason, ''), COALESCE(client_ip, ''), COALESCE(user_agent, ''),
                    COALESCE(CAST(before_json AS CHAR), ''), COALESCE(CAST(after_json AS CHAR), ''))
            FROM admin_audit_events WHERE target_type = 'tenant' AND target_id = @target ORDER BY seq;
            """, connection);
        command.Parameters.AddWithValue("@target", tenant.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<AuditRow>();
        while (await reader.ReadAsync())
            rows.Add(new AuditRow(reader.GetString(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                Json(reader, 8), Json(reader, 9), reader.GetString(10)));
        return rows;

        static JsonElement? Json(MySqlDataReader reader, int ordinal)
            => reader.IsDBNull(ordinal) ? null : JsonDocument.Parse(reader.GetString(ordinal)).RootElement.Clone();
    }

    /// <summary>成员关系的（角色, 状态）；不是成员时为空。</summary>
    internal async Task<(string Role, string Status)?> MemberOrNullAsync(Guid tenant, Guid user)
    {
        var rows = await TeamMonitoringConfigSqlTests.RowsAsync(Cs,
            "SELECT role, status FROM tenant_members WHERE tenant_id = UUID_TO_BIN(@tenant) AND user_id = UUID_TO_BIN(@user);",
            ("@tenant", tenant.ToString()), ("@user", user.ToString()));
        return rows.Count == 0 ? null : (rows[0][0]!, rows[0][1]!);
    }

    /// <summary>删除本用例造的全部数据：先删租户（连同名下所有表的行），再删用户和以他们为操作人的审计记录。</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var tenant in tenants)
        {
            await Sql.ExecAsync("DELETE FROM admin_audit_events WHERE target_type = 'tenant' AND target_id = @target;",
                ("@target", tenant.ToString("D")));
            await AppSiteTargetsSqlTests.DeleteTenantAsync(Cs, tenant);
        }
        foreach (var batch in users.Chunk(100))
        {
            var list = string.Join(",", batch.Select(user => $"UUID_TO_BIN('{user}')"));
            await Sql.ExecAsync($"""
                DELETE FROM admin_audit_events WHERE actor_user_id IN ({list});
                DELETE FROM auth_sessions WHERE user_id IN ({list});
                DELETE FROM mcp_access_tokens WHERE created_by_user_id IN ({list});
                DELETE FROM tenant_members WHERE user_id IN ({list});
                DELETE FROM auth_users WHERE id IN ({list});
                """);
        }
    }
}
