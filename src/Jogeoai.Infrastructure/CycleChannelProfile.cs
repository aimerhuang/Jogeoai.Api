using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The per-scope constants of the platform-cycle code (Trellis 12-21-web-channel-monitoring, design §4): the App channel
/// (app_collector / consumer_app), the web channel (web_collector / consumer_web + web_node) and the domestic platform plan
/// (domestic_platform, 12-23-domestic-channel-unify) share one implementation in <see cref="AppMonitoringPlan"/> and
/// <see cref="AppCollectionStore"/>, parameterized by <see cref="CycleChannel"/>. The platform plan is not a channel: the members that
/// describe a task or a check (<see cref="TaskChannel"/>, <see cref="CheckCaptureMode"/>, <see cref="EvidenceClass"/>) throw for it, its
/// tasks take the values of the channel their platform was routed to.
/// </summary>
internal static class CycleChannelProfile
{
    /// <summary>The web deadline lead (design §4, review #4a): a web task ends 30 minutes before the next round, so that the
    /// credits of a pair not collected are released before the next round judges the balance. Every task of the platform plan ends
    /// that early too, whichever channel collects it (12-23-domestic-channel-unify, PRD 4.2).</summary>
    internal static readonly TimeSpan WebDeadlineLead = TimeSpan.FromMinutes(30);

    /// <summary>The target provider of the scope (App / web: also the provider of its checks).</summary>
    internal static string Provider(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => AppChannelDefinition.Provider,
        CycleChannel.Web => WebChannelDefinition.Provider,
        CycleChannel.Platform => DomesticPlatformDefinition.Provider,
        _ => throw Unknown(channel),
    };

    /// <summary>collector_tasks.channel and collector_platform_entries.channel of the channel.</summary>
    internal static string TaskChannel(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => AppChannelDefinition.CollectorChannel,
        CycleChannel.Web => WebChannelDefinition.CollectorChannel,
        _ => throw Unknown(channel),
    };

    /// <summary>The system plan of the scope.</summary>
    internal static string ScheduleName(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => PromptMonitoringIdentity.AppScheduleName,
        CycleChannel.Web => PromptMonitoringIdentity.WebScheduleName,
        CycleChannel.Platform => PromptMonitoringIdentity.DomesticScheduleName,
        _ => throw Unknown(channel),
    };

    /// <summary>The fixed target key of one platform of the scope.</summary>
    internal static string TargetKey(this CycleChannel channel, string engine) => channel switch
    {
        CycleChannel.App => CollectionIdentity.AppTargetKey(engine),
        CycleChannel.Web => CollectionIdentity.WebTargetKey(engine),
        CycleChannel.Platform => CollectionIdentity.PlatformTargetKey(engine),
        _ => throw Unknown(channel),
    };

    /// <summary>run_engines.capture_mode (the capture segment of the target key).</summary>
    internal static string RunCaptureMode(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => AppChannelDefinition.CaptureMode,
        CycleChannel.Web => WebChannelDefinition.CaptureMode,
        CycleChannel.Platform => DomesticPlatformDefinition.CaptureMode,
        _ => throw Unknown(channel),
    };

    /// <summary>visibility_checks.capture_mode written with a pending check (web: scraped, as the result intake stores it).</summary>
    internal static string CheckCaptureMode(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => AppChannelDefinition.CaptureMode,
        CycleChannel.Web => WebChannelDefinition.ResultCaptureMode,
        _ => throw Unknown(channel),
    };

    /// <summary>visibility_checks.evidence_class.</summary>
    internal static string EvidenceClass(this CycleChannel channel) => channel switch
    {
        CycleChannel.App => AppChannelDefinition.EvidenceClass,
        CycleChannel.Web => WebChannelDefinition.EvidenceClass,
        _ => throw Unknown(channel),
    };

    /// <summary>Whether <paramref name="provider"/> is the scope's target provider.</summary>
    internal static bool IsProvider(this CycleChannel channel, string? provider) => channel switch
    {
        CycleChannel.App => MonitoringProviders.IsApp(provider),
        CycleChannel.Web => MonitoringProviders.IsWeb(provider),
        CycleChannel.Platform => MonitoringProviders.IsDomesticPlatform(provider),
        _ => throw Unknown(channel),
    };

    /// <summary>Whether the platform code is known to the scope (all use the seven domestic platform codes).</summary>
    internal static bool SupportsEngine(this CycleChannel channel, string? engine)
        => channel == CycleChannel.Web ? WebChannelDefinition.IsPlatform(engine) : AppChannelDefinition.SupportsEngine(engine);

    /// <summary>The brand-level named lock that serializes the expansion of the scope's slots (<c>app-cycle:{site}</c>,
    /// <c>web-cycle:{site}</c>, <c>platform-cycle:{site}</c>).</summary>
    internal static string CycleLockName(this CycleChannel channel, Guid siteId) => channel switch
    {
        CycleChannel.App => $"app-cycle:{siteId:N}",
        CycleChannel.Web => $"web-cycle:{siteId:N}",
        CycleChannel.Platform => $"platform-cycle:{siteId:N}",
        _ => throw Unknown(channel),
    };

    /// <summary>How much earlier than the next due round the scope's tasks end (web and platform plan 30 minutes, App plan none).</summary>
    internal static TimeSpan DeadlineLead(this CycleChannel channel) => channel == CycleChannel.App ? TimeSpan.Zero : WebDeadlineLead;

    private static ArgumentOutOfRangeException Unknown(CycleChannel channel) => new(nameof(channel), channel, null);
}
