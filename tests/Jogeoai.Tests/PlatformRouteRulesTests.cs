using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>国内平台主备渠道的纯函数规则：已启用的账号、设置版本、渠道可用性、主备解析与切换时刻。</summary>
public sealed class PlatformRouteRulesTests
{
    private static readonly PlatformChannelState Usable = new(true, true, false, 1);
    private static readonly DateTimeOffset Seeded = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Shanghai = CollectionScheduleCalendar.ParseTimeZone("Asia/Shanghai");
    private static readonly TimeOnly Round = new(12, 1);

    private static DateTimeOffset Utc(string value) => DateTimeOffset.Parse(value + "Z", System.Globalization.CultureInfo.InvariantCulture);

    private static PlatformRoute Route(CycleChannel primary, CycleChannel? backup, int version = 1, DateTimeOffset? changedAt = null)
        => new("doubao", version, primary, backup, false, changedAt ?? Seeded);

    [Theory]
    // Clears by itself on the next healthy report: the account still counts.
    [InlineData(null, true)]
    [InlineData(AppBindingStopReason.DeviceOffline, true)]
    [InlineData(AppBindingStopReason.VersionMismatch, true)]
    [InlineData(AppBindingStopReason.ContractUnverified, true)]
    [InlineData(AppBindingStopReason.ContractChanged, true)]
    // Needs an operator.
    [InlineData(AppBindingStopReason.DisabledByOperator, false)]
    [InlineData(AppBindingStopReason.LoginRequired, false)]
    [InlineData(AppBindingStopReason.ChallengeRequired, false)]
    [InlineData(AppBindingStopReason.EmulatorRejected, false)]
    public void AnApprovedAccountCountsUnlessItsStopNeedsAnOperator(AppBindingStopReason? reason, bool enabled)
    {
        Assert.Equal(enabled, PlatformRouteRules.IsEnabledAccount(true, true, reason));
        Assert.False(PlatformRouteRules.IsEnabledAccount(false, true, reason));
        Assert.False(PlatformRouteRules.IsEnabledAccount(true, false, reason));
    }

    [Fact]
    public void TheAccountRuleCoversEveryStopReason()
        => Assert.Equal(8, Enum.GetValues<AppBindingStopReason>().Length);

    [Fact]
    public void AChangeTakesEffectFromTheNextRound()
    {
        // Changed at 13:00 on 12-23 (Asia/Shanghai), after that day's round.
        var changed = Utc("2026-12-23T05:00:00");
        var versions = new[] { Route(CycleChannel.Web, CycleChannel.App, 2, changed), Route(CycleChannel.App, CycleChannel.Web) };
        int Version(DateTimeOffset asOf) => PlatformRouteRules.EffectiveRoute(versions, asOf)!.Version;

        // The day's slot, even when a worker handles it late, and an instant collection or backfill later that day.
        Assert.Equal(1, Version(Utc("2026-12-23T04:01:00")));
        Assert.Equal(1, Version(PlatformRouteRules.LatestRoundAt(Utc("2026-12-23T06:00:00"), Round, Shanghai)));
        Assert.Equal(1, Version(PlatformRouteRules.LatestRoundAt(Utc("2026-12-24T04:00:59"), Round, Shanghai)));
        Assert.Equal(2, Version(Utc("2026-12-24T04:01:00")));
        Assert.Equal(2, Version(PlatformRouteRules.LatestRoundAt(Utc("2026-12-24T04:01:00"), Round, Shanghai)));
        // Written exactly at the slot time: in effect for that slot. Nothing written yet: none.
        Assert.Equal(2, Version(changed));
        Assert.Null(PlatformRouteRules.EffectiveRoute(versions, Seeded.AddTicks(-1)));

        var settings = new[] { new PlatformRouteSettings(1, 6, Seeded), new PlatformRouteSettings(2, 3, changed) };
        Assert.Equal(6, PlatformRouteRules.EffectiveSettings(settings, changed.AddTicks(-1))!.SwitchAfterHours);
        Assert.Equal(3, PlatformRouteRules.EffectiveSettings(settings, changed)!.SwitchAfterHours);
    }

    [Fact]
    public void TheLatestRoundIsReadInTheTimeZoneOfThePlan()
    {
        Assert.Equal(Utc("2026-12-23T04:01:00"), PlatformRouteRules.LatestRoundAt(Utc("2026-12-23T04:01:00"), Round, Shanghai));
        Assert.Equal(Utc("2026-12-22T04:01:00"), PlatformRouteRules.LatestRoundAt(Utc("2026-12-23T04:00:59"), Round, Shanghai));
        // 16:30 UTC is already the next day in Shanghai.
        Assert.Equal(Utc("2026-12-23T04:01:00"), PlatformRouteRules.LatestRoundAt(Utc("2026-12-23T16:30:00"), Round, Shanghai));
        // New York changed from UTC-5 to UTC-4 on 2026-03-08; the round before noon of that day is still in winter time.
        var newYork = CollectionScheduleCalendar.ParseTimeZone("America/New_York");
        Assert.Equal(Utc("2026-03-07T17:01:00"), PlatformRouteRules.LatestRoundAt(Utc("2026-03-08T16:00:00"), Round, newYork));
        Assert.Equal(Utc("2026-03-08T16:01:00"), PlatformRouteRules.LatestRoundAt(Utc("2026-03-08T16:01:00"), Round, newYork));
    }

    [Fact]
    public void AChannelReportsTheFirstReasonItIsUnavailableFor()
    {
        Assert.True(Usable.Available);
        Assert.Null(Usable.UnavailableReason);
        Assert.Equal(PlatformChannelUnavailableReason.EntryDisabled, new PlatformChannelState(false, false, true, 0).UnavailableReason);
        Assert.Equal(PlatformChannelUnavailableReason.SwitchOff, new PlatformChannelState(true, false, true, 0).UnavailableReason);
        Assert.Equal(PlatformChannelUnavailableReason.Paused, new PlatformChannelState(true, true, true, 0).UnavailableReason);
        Assert.Equal(PlatformChannelUnavailableReason.NoAccount, new PlatformChannelState(true, true, false, 0).UnavailableReason);
        Assert.Equal(["entry_disabled", "switch_off", "paused", "no_account"], AppContractNames.All<PlatformChannelUnavailableReason>());
        Assert.Equal(["primary", "backup"], AppContractNames.All<PlatformRouteRole>());
    }

    [Theory]
    [InlineData(CycleChannel.App, CycleChannel.Web)]
    [InlineData(CycleChannel.Web, CycleChannel.App)]
    public void ThePrimaryIsUsedWhileItIsAvailableThenTheBackupThenNothing(CycleChannel primary, CycleChannel backup)
    {
        var route = Route(primary, backup);
        var down = Usable with { EnabledAccounts = 0 };
        Assert.Equal(new(route, primary, PlatformRouteRole.Primary, null), PlatformRouteRules.Resolve(route, _ => Usable, true));
        Assert.Equal(new(route, primary, PlatformRouteRole.Primary, null),
            PlatformRouteRules.Resolve(route, channel => channel == primary ? Usable : down, true));
        Assert.Equal(new(route, backup, PlatformRouteRole.Backup, "primary_unavailable"),
            PlatformRouteRules.Resolve(route, channel => channel == backup ? Usable : down, true));
        Assert.Equal(new(route, null, null, null), PlatformRouteRules.Resolve(route, _ => down, true));
    }

    [Fact]
    public void WithoutABackupOrAnOpenAppChannelTheOtherChannelIsNotInvented()
    {
        var ernie = Route(CycleChannel.Web, null);
        var webDown = new Func<CycleChannel, PlatformChannelState>(channel => channel == CycleChannel.App ? Usable : Usable with { Paused = true });
        Assert.Null(PlatformRouteRules.Resolve(ernie, webDown, true).Channel);
        // The App channel is not open for the tenant: App-first platforms go to the web, web-first platforms lose their backup.
        Assert.Equal((CycleChannel.Web, PlatformRouteRole.Backup),
            Pick(PlatformRouteRules.Resolve(Route(CycleChannel.App, CycleChannel.Web), _ => Usable, false)));
        Assert.Null(PlatformRouteRules.Resolve(Route(CycleChannel.Web, CycleChannel.App), webDown, false).Channel);

        static (CycleChannel, PlatformRouteRole) Pick(PlatformRouteDecision decision) => (decision.Channel!.Value, decision.Role!.Value);
    }

    [Fact]
    public void TheSwitchMomentIsLeftOutWithoutABackupOrWhenItIsNotBeforeTheDeadline()
    {
        var created = Utc("2026-12-23T04:01:30");
        Assert.Equal(created.AddHours(6), PlatformRouteRules.SwitchAt(created, 6, CycleChannel.Web, created.AddHours(23)));
        Assert.Equal(created.AddHours(6), PlatformRouteRules.SwitchAt(created, 6, CycleChannel.Web, created.AddHours(6).AddTicks(1)));
        Assert.Null(PlatformRouteRules.SwitchAt(created, 6, CycleChannel.Web, created.AddHours(6)));
        Assert.Null(PlatformRouteRules.SwitchAt(created, 6, null, created.AddHours(23)));
    }

    [Fact]
    public void ChannelCodesRoundTrip()
    {
        // CycleChannel.Platform is the plan of the domestic platforms, not a channel: it has no code and is never stored.
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformRouteRules.ChannelCode(CycleChannel.Platform));
        foreach (var channel in new[] { CycleChannel.App, CycleChannel.Web })
        {
            Assert.True(PlatformRouteRules.TryParseChannel(PlatformRouteRules.ChannelCode(channel), out var parsed));
            Assert.Equal(channel, parsed);
        }
        Assert.Equal(WebChannelDefinition.BindingChannel, PlatformRouteRules.ChannelCode(CycleChannel.Web));
        foreach (var unknown in new[] { null, "", "api", "consumer_web" }) Assert.False(PlatformRouteRules.TryParseChannel(unknown, out _));
    }
}
