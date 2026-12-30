using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>网页号池规则的纯函数部分（Trellis 12-29-web-account-pool-rotation）：换号与结束的判断、告警文字，以及与「已启用账号」同一口径。</summary>
public sealed class WebAccountRotationRulesTests
{
    [Theory]
    [InlineData(0, true, true)]
    [InlineData(2, true, true)]
    [InlineData(3, true, false)]
    [InlineData(1, false, false)]
    public void ATaskRotatesWhileAnotherAccountMayAskIt(int asked, bool available, bool rotates)
        => Assert.Equal(rotates, WebAccountRotationRules.CanRotate(asked, available));

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void ThreeAsksUseTheWebUp(int asked, bool exhausted) => Assert.Equal(exhausted, WebAccountRotationRules.Exhausted(asked));

    [Fact]
    public void TheUsableAccountSqlNamesExactlyTheReasonsThatRecoverByThemselves()
    {
        var sql = WebAccountRotationSql.Usable("b", "n");
        foreach (var reason in Enum.GetValues<AppBindingStopReason>())
            Assert.Equal(PlatformRouteRules.IsEnabledAccount(true, true, reason), sql.Contains($"'{AppContractNames.ToStorage(reason)}'", StringComparison.Ordinal));
    }

    [Fact]
    public void AShortageOfWebAccountsIsAnAlertAndIsWrittenInTheReport()
    {
        var alert = new AppWebAccountShortageAlert("qwen", 1, WebAccountRotationRules.MinimumAccounts);
        Assert.True(AppDailyReportRules.HasAlerts([], [], [], [], [], [], webAccountShortages: [alert]));
        var view = new AppAlertsView(DateTimeOffset.UnixEpoch, true, [], [], [], [], [], []) { WebAccountShortages = [alert] };
        var body = AppDailyReportRules.Render(new DateOnly(2026, 12, 29), view);
        Assert.Contains("网页账号不足的平台 1 个", body, StringComparison.Ordinal);
        Assert.Contains("千问（qwen） 网页端：可用 1 个，建议至少 3 个", body, StringComparison.Ordinal);
        Assert.Contains("只提示，不影响采集", body, StringComparison.Ordinal);
    }
}
