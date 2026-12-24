using Jogeoai.Application;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 后台品牌目录的纯规则（Trellis 12-11-admin-tenant-brand-directory，不连数据库）：「今日」是北京时间自然日，0 点前后各一秒分属两天；
/// 每日监控状态只有三个取值，目录与租户详情共用的状态表达式只产出这三个值，App 开放名单为空时不生成空的 IN ()。
/// </summary>
public sealed class AdminSiteRulesTests
{
    [Fact]
    public void TheSecondBeforeBeijingMidnightBelongsToTheDayBeforeAndTheSecondAfterToTheNextDay()
    {
        // 北京时间 2026-12-12 00:00:00 = UTC 2026-12-11 16:00:00。
        var midnight = new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);
        var eleventh = (From: new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero), To: midnight);
        var twelfth = (From: midnight, To: new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero));

        Assert.Equal(eleventh, AdminSiteRules.BeijingDay(midnight.AddSeconds(-1)));
        Assert.Equal(twelfth, AdminSiteRules.BeijingDay(midnight.AddSeconds(1)));
        // 区间左闭右开：0 点整属于新的一天，前一天的最后一个微秒仍属于前一天。
        Assert.Equal(twelfth, AdminSiteRules.BeijingDay(midnight));
        Assert.Equal(eleventh, AdminSiteRules.BeijingDay(midnight.AddTicks(-10)));
        Assert.Equal(twelfth, AdminSiteRules.BeijingDay(twelfth.To.AddTicks(-10)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(-5)]
    [InlineData(14)]
    public void TheDayDoesNotDependOnTheOffsetTheInstantIsExpressedIn(int offsetHours)
    {
        // 同一个瞬间（北京时间 2026-12-12 07:30）不论用哪个偏移表示，都落在北京时间 12 日。
        var instant = new DateTimeOffset(2026, 12, 11, 23, 30, 0, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(offsetHours));
        var (from, to) = AdminSiteRules.BeijingDay(instant);

        Assert.Equal(new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero), from);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero), to);
        // 结果以 UTC 表示，长度恒为 24 小时（北京时间没有夏令时）。
        Assert.Equal(TimeSpan.Zero, from.Offset);
        Assert.Equal(TimeSpan.Zero, to.Offset);
        Assert.Equal(TimeSpan.FromHours(24), to - from);
        Assert.True(from <= instant && instant < to);
    }

    [Fact]
    public void TheDayRollsOverMonthAndYearBoundariesInBeijingTime()
    {
        // UTC 2026-12-31 16:00 已经是北京时间 2027-01-01 00:00。
        var (from, to) = AdminSiteRules.BeijingDay(new DateTimeOffset(2026, 12, 31, 16, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)), from);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.FromHours(8)), to);
    }

    [Fact]
    public void MonitoringStateHasExactlyThreeValues()
    {
        Assert.Equal("enabled", AdminSiteRules.MonitoringEnabled);
        Assert.Equal("paused", AdminSiteRules.MonitoringPaused);
        Assert.Equal("none", AdminSiteRules.MonitoringNone);
        Assert.Equal(["enabled", "paused", "none"], AdminSiteRules.MonitoringStates);
    }

    [Fact]
    public void TheStateExpressionYieldsOnlyTheThreeValuesAndNeverAnEmptyInList()
    {
        var closed = AdminSiteDirectoryStore.MonitoringStateSql(AppTenantScope.Closed);
        var open = AdminSiteDirectoryStore.MonitoringStateSql(new AppTenantScope(false, [Guid.NewGuid(), Guid.NewGuid()]));
        var all = AdminSiteDirectoryStore.MonitoringStateSql(AppTenantScope.AllTenants);

        foreach (var sql in new[] { closed, open, all })
        {
            // The only string literals the expression can produce are the three states.
            var literals = System.Text.RegularExpressions.Regex.Matches(sql, "'([^']*)'").Select(match => match.Groups[1].Value).ToArray();
            Assert.Equal(AdminSiteRules.MonitoringStates.Order(), literals.Order());
            Assert.DoesNotContain("IN ()", sql, StringComparison.Ordinal);
            // The four plan names (the domestic platform plan since 12-23-domestic-channel-unify) are bound as parameters, never concatenated.
            Assert.Contains("@mon_main", sql, StringComparison.Ordinal);
            Assert.Contains("@mon_domestic", sql, StringComparison.Ordinal);
            Assert.Contains("@mon_app", sql, StringComparison.Ordinal);
            Assert.Contains("@mon_web", sql, StringComparison.Ordinal);
        }
        // Nobody is open: the App branch is the constant FALSE and no tenant parameter is referenced.
        Assert.Contains("IF(FALSE,", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("@mon_open", closed, StringComparison.Ordinal);
        Assert.Contains("s.tenant_id IN (UUID_TO_BIN(@mon_open0), UUID_TO_BIN(@mon_open1))", open, StringComparison.Ordinal);
        // Open to every tenant (AppChannel:OpenToAllTenants): the App branch is the constant TRUE.
        Assert.Contains("IF(TRUE,", all, StringComparison.Ordinal);
        Assert.DoesNotContain("@mon_open", all, StringComparison.Ordinal);

        var parameters = new List<(string Name, object? Value)>();
        var tenant = Guid.NewGuid();
        AdminSiteDirectoryStore.AddMonitoringStateParameters(parameters, new AppTenantScope(false, [tenant]));
        Assert.Equal(
            [("@mon_main", "jogeoai:auto-prompt-monitoring:v1"), ("@mon_domestic", "jogeoai:auto-prompt-monitoring:domestic:v1"), ("@mon_app", "jogeoai:auto-prompt-monitoring:app:v1"),
                ("@mon_web", "jogeoai:auto-prompt-monitoring:web:v1"), ("@mon_open0", tenant.ToString())],
            parameters.Select(parameter => (parameter.Name, (string)parameter.Value!)));
        var allParameters = new List<(string Name, object? Value)>();
        AdminSiteDirectoryStore.AddMonitoringStateParameters(allParameters, AppTenantScope.AllTenants);
        Assert.Equal(["@mon_main", "@mon_domestic", "@mon_app", "@mon_web"], allParameters.Select(parameter => parameter.Name));
    }

    [Fact]
    public void TheFailureFlagAndTheTodayFailureCountForceTheRunStatusIndexOnChecks()
    {
        // design §4.4: without the hint the optimizer reads every check of each run before filtering by status.
        Assert.Contains("JOIN visibility_checks c FORCE INDEX (ix_visibility_checks_run_status) ON c.run_id = r.id",
            AdminSiteDirectoryStore.HasFailureSql, StringComparison.Ordinal);
        Assert.Contains("c.status IN ('failed','cancelled')", AdminSiteDirectoryStore.HasFailureSql, StringComparison.Ordinal);
        // The last collection time only looks at succeeded checks that have a completion time.
        Assert.Contains("c.status = 'succeeded'", AdminSiteDirectoryStore.LastCollectedSql, StringComparison.Ordinal);
        Assert.Contains("ar.captured_at IS NOT NULL", AdminSiteDirectoryStore.LastCollectedSql, StringComparison.Ordinal);
        // Both parts are needed for the backward index read that stops at the first succeeded check; without either one
        // the subquery reads and sorts every arrival of the brand (measured with EXPLAIN ANALYZE in the isolated database).
        Assert.Contains("SELECT STRAIGHT_JOIN ar.captured_at", AdminSiteDirectoryStore.LastCollectedSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY ar.site_id DESC, ar.captured_at DESC, ar.id DESC LIMIT 1", AdminSiteDirectoryStore.LastCollectedSql,
            StringComparison.Ordinal);
    }
}
