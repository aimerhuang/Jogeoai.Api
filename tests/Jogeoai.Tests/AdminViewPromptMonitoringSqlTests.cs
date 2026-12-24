using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using Xunit.Abstractions;
using static Jogeoai.Tests.TeamMonitoringConfigSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// F4.1 读取层：系统管理员只读视角下 <c>GET sites/{siteId}/prompt-monitoring</c> 走 <see cref="Jogeoai.Application.IPromptMonitoringService.ReadAsync"/>，
/// 不对账、不建计划、不插入时隙。隔离库 jogeoai_admin_view_test：造一个「读取就会对账」的品牌——有主计划，建计划之后又启用了一个监控目标、
/// 新增了一个提问（主计划的选择已过时），品牌有国内平台目标但没有国内平台计划（用例期间把库置为已转换，结束时还原）。先 ReadAsync，前后 site_targets、
/// collection_schedules、schedule_slots 里该品牌的行逐列相同；再 GetAsync 作对照组，collection_schedules 必须发生变化（否则造数无效）。
/// 冻结的租户 ReadAsync 同样没有变化。每个用例只用自己新建的租户，结束时删除它的全部行。未设置 JOGEOAI_ADMIN_VIEW_TEST_CONNECTION 时跳过。
/// </summary>
[Collection(AdminViewSqlCollection.Name)]
public sealed class AdminViewPromptMonitoringSqlTests(ITestOutputHelper output)
{
    private static readonly SiteTargetWrite ChatGpt = new("cloro", "chatgpt", "scraped", "US", "en-US");

    [AdminViewDatabaseFact]
    public Task ReadDoesNotReconcileWhileTheMemberReadDoes() => IsolatedAsync(async (sql, tenant) =>
    {
        var cs = sql.Connection;
        var (rig, site) = await SeedStaleBrandAsync(cs, tenant);

        var before = await SnapshotAsync(cs, site);
        var read = await rig.Service.ReadAsync(tenant, site);
        Assert.Equal(before, await SnapshotAsync(cs, site));
        // 再读一次也一样：纯读没有任何「下一次才生效」的副作用。
        await rig.Service.ReadAsync(tenant, site);
        Assert.Equal(before, await SnapshotAsync(cs, site));

        // 对照组：成员读取会对账。主计划的选择被更新、国内平台计划被建立，collection_schedules 必须变化。
        var get = await rig.Service.GetAsync(tenant, site);
        var after = await SnapshotAsync(cs, site);
        Assert.NotEqual(before.Plans, after.Plans);
        Assert.True(after.Plans.Length > before.Plans.Length, "对照组没有建立国内平台计划，造数无效。");
        output.WriteLine($"对照组：计划 {before.Plans.Length} → {after.Plans.Length} 行，时隙 {before.Slots.Length} → {after.Slots.Length} 行，"
            + $"目标行{(before.Targets.SequenceEqual(after.Targets) ? "未变" : "有变化")}。");

        // 对账不改变的部分两次读取相同：主计划、最近一轮与可用积分。
        Assert.NotNull(read.Schedule);
        Assert.Equal(read.Schedule.Id, get.Schedule?.Id);
        Assert.Equal(read.Run?.RunId, get.Run?.RunId);
        Assert.Equal(read.Run?.Status, get.Run?.Status);
        Assert.Equal(read.Billing?.AvailableCredits, get.Billing?.AvailableCredits);
        // 纯读看到的是对账之前已保存的状态：没有国内平台计划，主计划的选择不含后来新增的提问。两条计划对外合成一条。
        Assert.Equal(["chatgpt"], read.Schedule.Selection.PlatformKeys);
        Assert.Equal(["doubao", "chatgpt"], get.Schedule!.Selection.PlatformKeys.Where(key => key != "gemini"));
        Assert.Equal(1, read.PromptIds.Count);
        Assert.Equal(2, get.PromptIds.Count);
    });

    [AdminViewDatabaseFact]
    public Task ReadOfAFrozenTenantChangesNothing() => IsolatedAsync(async (sql, tenant) =>
    {
        var cs = sql.Connection;
        var (rig, site) = await SeedStaleBrandAsync(cs, tenant);
        await sql.SetTenantStatusAsync(tenant, TenantStatuses.Frozen);

        var before = await SnapshotAsync(cs, site);
        var read = await rig.Service.ReadAsync(tenant, site);

        Assert.Equal(before, await SnapshotAsync(cs, site));
        Assert.Equal(["chatgpt"], read.Schedule!.Selection.PlatformKeys);
    });

    [AdminViewDatabaseFact]
    public Task ReadOfAnArchivedBrandIs404() => IsolatedAsync(async (sql, tenant) =>
    {
        var cs = sql.Connection;
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await SeedBrandAsync(cs, tenant, "只读视角归档品牌", follows: false, locale: "zh-CN", created: "2026-06-10", status: "archived");

        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => rig.Service.ReadAsync(tenant, site));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), (error.Code, error.StatusCode));
    });

    // 一个读取就会对账的品牌：主计划已建立（含首轮），之后又启用了一个监控目标、新增了一个提问；国内平台目标在，国内平台计划被删掉
    // （模拟「旧配置转换之后还没被懒对账建立计划」的状态）。
    private static async Task<(AppCycleRunSqlTests.Rig Rig, Guid Site)> SeedStaleBrandAsync(string cs, Guid tenant)
    {
        var rig = AppCycleRunSqlTests.Build(cs, tenant);
        var site = await SeedBrandAsync(cs, tenant, "只读视角纯读", follows: false, locale: "zh-CN", created: "2026-06-10");
        await rig.PutAsync(site, ChatGpt);
        await PlatformCycleSqlTests.SeedTargetsAsync(rig, site, MonitoringFrequency.Daily, "2000-01-03", "doubao");
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "哪个记账工具好用？", 1);
        var started = await rig.Service.EnsureAsync(tenant, site);
        Assert.Equal(["doubao", "chatgpt"], started.Schedule!.Selection.PlatformKeys);

        // Nothing must become due while the case runs, and the first round must not be picked up.
        await ExecAsync(cs, "UPDATE collection_schedules SET next_slot_at = next_slot_at + INTERVAL 1 DAY WHERE site_id = UUID_TO_BIN(@site) AND next_slot_at IS NOT NULL;",
            ("@site", site.ToString()));
        await ExecAsync(cs, """
            DELETE s FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
            WHERE p.site_id = UUID_TO_BIN(@site) AND p.name = @domestic;
            DELETE FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) AND name = @domestic;
            """, ("@site", site.ToString()), ("@domestic", PromptMonitoringIdentity.DomesticScheduleName));
        await SeedTargetAsync(cs, tenant, site, "cloro", "gemini", "US", "en-US", enabled: true);
        await AppCycleRunSqlTests.SeedPromptAsync(cs, site, "预算管理应用怎么选？", 2);
        return (rig, site);
    }

    private sealed record Snapshot(string[] Targets, string[] Plans, string[] Slots)
    {
        public bool Equals(Snapshot? other)
            => other is not null && Targets.SequenceEqual(other.Targets) && Plans.SequenceEqual(other.Plans) && Slots.SequenceEqual(other.Slots);

        public override int GetHashCode() => HashCode.Combine(Targets.Length, Plans.Length, Slots.Length);

        public override string ToString()
            => string.Join(Environment.NewLine, ["[targets]", .. Targets, "[plans]", .. Plans, "[slots]", .. Slots]);
    }

    // 该品牌在三张表里的全部行、全部列（二进制列按十六进制），按主键排序。
    private static async Task<Snapshot> SnapshotAsync(string cs, Guid site) => new(
        await AllColumnsAsync(cs, "SELECT * FROM site_targets WHERE site_id = UUID_TO_BIN(@site) ORDER BY id;", site),
        await AllColumnsAsync(cs, "SELECT * FROM collection_schedules WHERE site_id = UUID_TO_BIN(@site) ORDER BY id;", site),
        await AllColumnsAsync(cs, """
            SELECT s.* FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
            WHERE p.site_id = UUID_TO_BIN(@site) ORDER BY s.id;
            """, site));

    private static async Task<string[]> AllColumnsAsync(string cs, string sql, Guid site)
    {
        await using var connection = new MySqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@site", site.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var values = new string[reader.FieldCount];
            for (var i = 0; i < values.Length; i++)
                values[i] = reader.GetName(i) + "=" + (reader.IsDBNull(i) ? "∅" : reader.GetValue(i) switch
                {
                    byte[] bytes => Convert.ToHexString(bytes),
                    DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                });
            rows.Add(string.Join("|", values));
        }
        return rows.ToArray();
    }

    private static async Task IsolatedAsync(Func<AdminTenantsSql, Guid, Task> body)
    {
        var sql = new AdminTenantsSql(AdminViewDatabaseFactAttribute.Variable, AdminViewDatabaseFactAttribute.TestDatabase);
        var tenant = await sql.CreateTenantAsync("只读视角纯读测试");
        var restore = await PlatformCycleSqlTests.ConvertAsync(sql.Connection);
        try
        {
            // The trial plan has no foreign models (PlanModelRules, 2026-12-14); the brand monitors ChatGPT.
            await sql.ExecAsync("UPDATE tenant_subscriptions SET plan_code = 'pro' WHERE tenant_id = UUID_TO_BIN(@tenant);", ("@tenant", tenant.ToString()));
            await sql.ExecAsync("UPDATE credit_accounts SET available_credits = 1000, lifetime_granted = 1000 WHERE tenant_id = UUID_TO_BIN(@tenant);",
                ("@tenant", tenant.ToString()));
            await body(sql, tenant);
        }
        finally
        {
            await restore();
            await AppSiteTargetsSqlTests.DeleteTenantAsync(sql.Connection, tenant);
        }
    }
}
