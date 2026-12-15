using Jogeoai.Application;
using Microsoft.Extensions.Configuration;

namespace Jogeoai.Tests;

/// <summary>
/// Collector:AppTenantIds 的解析：数组各项、以及一项里用逗号 / 分号 / 空白分隔的多个 GUID（部署变量 COLLECTOR_APP_TENANT_IDS）。
/// 绑定方式与 API、Worker 的 Program.cs 相同。
/// </summary>
public sealed class AppChannelOptionsTests
{
    private static readonly Guid A = Guid.Parse("38685331-621e-4dc6-bcc3-d5e35703ef90");
    private static readonly Guid B = Guid.Parse("d74e0cf2-7095-41ac-978b-870bcb4b80a5");
    private static readonly Guid C = Guid.Parse("16a7e7fd-b225-457d-9632-46f072ac0532");

    [Fact]
    public void DeviceManagementDefaultsToQuotaApprovalAndThreeMinutes()
    {
        Assert.True(new AppChannelOptions().AutoApproveBindings);
        Assert.True(AppChannelOptions.ParseAutoApproveBindings(null));
        Assert.True(AppChannelOptions.ParseAutoApproveBindings("true"));
        Assert.False(AppChannelOptions.ParseAutoApproveBindings("False"));
        foreach (var bad in new[] { "", "1", "yes" })
            Assert.Contains(AppChannelOptions.AutoApproveBindingsKey, Assert.Throws<InvalidOperationException>(() => AppChannelOptions.ParseAutoApproveBindings(bad)).Message);
        Assert.Equal(180, AppChannelOptions.ParseTerminalStaleSeconds(null));
        Assert.Equal([60, 660, 3600], new[] { "60", "660", "3600" }.Select(AppChannelOptions.ParseTerminalStaleSeconds));
        foreach (var bad in new[] { "", "59", "3601", "180.5", "5m" })
            Assert.Contains(AppChannelOptions.TerminalStaleSecondsKey, Assert.Throws<InvalidOperationException>(() => AppChannelOptions.ParseTerminalStaleSeconds(bad)).Message);
    }

    // Same binding as src/Jogeoai.Api/Program.cs and src/Jogeoai.Worker/Program.cs.
    private static AppChannelOptions Bind(Dictionary<string, string?> values)
        => new() { AppTenantIds = new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(AppChannelOptions.TenantIdsKey).Get<string[]>() ?? [] };

    [Fact]
    public void TheComposeListVariableAddsCommaSeparatedTenantsToTheFirstOne()
    {
        // compose: Collector__AppTenantIds__0 = COLLECTOR_APP_TENANT_ID_0, Collector__AppTenantIds__1 = COLLECTOR_APP_TENANT_IDS.
        var options = Bind(new() { ["Collector:AppTenantIds:0"] = A.ToString(), ["Collector:AppTenantIds:1"] = $" {B}, {C};{A} " });
        Assert.Equal([A, B, C], options.OpenTenantIds());
        Assert.True(options.IsOpen(B) && options.IsOpen(C) && options.IsOpen(A));
        Assert.False(options.IsOpen(Guid.NewGuid()));
    }

    [Fact]
    public void EmptyVariablesAndJunkOpenNothing()
    {
        var empty = Bind(new() { ["Collector:AppTenantIds:0"] = "", ["Collector:AppTenantIds:1"] = "" });
        Assert.Empty(empty.OpenTenantIds());
        Assert.False(empty.IsOpen(A));
        var junk = Bind(new() { ["Collector:AppTenantIds:0"] = "not-a-guid", ["Collector:AppTenantIds:1"] = $",,{Guid.Empty} {B}\nnope" });
        Assert.Equal([B], junk.OpenTenantIds());
        Assert.False(junk.IsOpen(Guid.Empty));
        Assert.Empty(new AppChannelOptions { AppTenantIds = null! }.OpenTenantIds());
    }

    [Fact]
    public void OpenToAllTenantsDefaultsToOffAndRejectsNonBooleanValues()
    {
        Assert.False(new AppChannelOptions().OpenToAllTenants);
        Assert.Equal("AppChannel:OpenToAllTenants", AppChannelOptions.OpenToAllTenantsKey);
        Assert.False(AppChannelOptions.ParseOpenToAllTenants(null));
        Assert.False(AppChannelOptions.ParseOpenToAllTenants(""));
        Assert.False(AppChannelOptions.ParseOpenToAllTenants("  "));
        Assert.True(AppChannelOptions.ParseOpenToAllTenants("true"));
        Assert.True(AppChannelOptions.ParseOpenToAllTenants(" True "));
        Assert.False(AppChannelOptions.ParseOpenToAllTenants("false"));
        foreach (var bad in new[] { "1", "0", "yes", "on", "enabled" })
        {
            var message = Assert.Throws<InvalidOperationException>(() => AppChannelOptions.ParseOpenToAllTenants(bad)).Message;
            // AC-7: the message names the key and never echoes the configured value.
            Assert.Contains(AppChannelOptions.OpenToAllTenantsKey, message, StringComparison.Ordinal);
            Assert.DoesNotContain(bad, message.Replace(AppChannelOptions.OpenToAllTenantsKey, "", StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenToAllTenantsOpensEveryTenantAndTheScopeStopsFilteringByTenant()
    {
        var listed = Bind(new() { ["Collector:AppTenantIds:0"] = A.ToString() });
        Assert.True(listed.IsOpen(A));
        Assert.False(listed.IsOpen(B));
        var scope = listed.Scope();
        Assert.False(scope.All);
        Assert.False(scope.IsEmpty);
        Assert.Equal([A], scope.Tenants);
        // List mode keeps the text the queries always had.
        Assert.Equal("task.tenant_id IN (UUID_TO_BIN(@tenant0))", scope.Filter("task.tenant_id", "tenant"));
        Assert.Equal([("@tenant0", (object?)A.ToString())], scope.Parameters("tenant"));

        listed.OpenToAllTenants = true;
        Assert.True(listed.IsOpen(A) && listed.IsOpen(B) && listed.IsOpen(Guid.NewGuid()));
        Assert.False(listed.IsOpen(Guid.Empty));
        scope = listed.Scope();
        Assert.True(scope.All);
        Assert.False(scope.IsEmpty);
        Assert.True(scope.Contains(B));
        Assert.False(scope.Contains(Guid.Empty));
        Assert.Equal("TRUE", scope.Filter("task.tenant_id", "tenant"));
        Assert.Empty(scope.Parameters("tenant"));
        // The list stays as configured (it limits nothing while the switch is on; turning the switch off restores it).
        Assert.Equal([A], listed.OpenTenantIds());

        var closed = new AppChannelOptions().Scope();
        Assert.True(closed.IsEmpty);
        Assert.False(closed.Contains(A));
        Assert.True(new AppChannelOptions { OpenToAllTenants = true }.Scope().Contains(A));
        Assert.Equal("t IN (UUID_TO_BIN(@x0), UUID_TO_BIN(@x1))", new AppTenantScope(false, [A, B]).Filter("t", "x"));
    }
}
