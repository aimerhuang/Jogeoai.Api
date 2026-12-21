using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// The per-channel constants of the platform-cycle code (Trellis 12-21-web-channel-monitoring, design §4): the App channel
/// (app_collector / consumer_app) and the web channel (web_collector / consumer_web + web_node) share one implementation in
/// <see cref="AppMonitoringPlan"/> and <see cref="AppCollectionStore"/>, parameterized by <see cref="CycleChannel"/>. Every member for
/// <see cref="CycleChannel.App"/> returns exactly the value the App code wrote before the parameterization.
/// </summary>
internal static class CycleChannelProfile
{
    /// <summary>The web deadline lead (design §4, review #4a): a web task ends 30 minutes before the next round, so that the
    /// credits of a pair not collected are released before the next round judges the balance.</summary>
    internal static readonly TimeSpan WebDeadlineLead = TimeSpan.FromMinutes(30);

    /// <summary>The target / check provider of the channel.</summary>
    internal static string Provider(this CycleChannel channel)
        => channel == CycleChannel.Web ? WebChannelDefinition.Provider : AppChannelDefinition.Provider;

    /// <summary>collector_tasks.channel and collector_platform_entries.channel of the channel.</summary>
    internal static string TaskChannel(this CycleChannel channel)
        => channel == CycleChannel.Web ? WebChannelDefinition.CollectorChannel : AppChannelDefinition.CollectorChannel;

    /// <summary>collector_tasks.required_web_executor of the channel's tasks (web: web_node; App: none).</summary>
    internal static string? Executor(this CycleChannel channel) => channel == CycleChannel.Web ? WebChannelDefinition.Executor : null;

    /// <summary>The system plan of the channel.</summary>
    internal static string ScheduleName(this CycleChannel channel)
        => channel == CycleChannel.Web ? PromptMonitoringIdentity.WebScheduleName : PromptMonitoringIdentity.AppScheduleName;

    /// <summary>The fixed target key of one platform of the channel.</summary>
    internal static string TargetKey(this CycleChannel channel, string engine)
        => channel == CycleChannel.Web ? CollectionIdentity.WebTargetKey(engine) : CollectionIdentity.AppTargetKey(engine);

    /// <summary>run_engines.capture_mode (the capture segment of the target key).</summary>
    internal static string RunCaptureMode(this CycleChannel channel)
        => channel == CycleChannel.Web ? WebChannelDefinition.CaptureMode : AppChannelDefinition.CaptureMode;

    /// <summary>visibility_checks.capture_mode written with a pending check (web: scraped, as the result intake stores it).</summary>
    internal static string CheckCaptureMode(this CycleChannel channel)
        => channel == CycleChannel.Web ? WebChannelDefinition.ResultCaptureMode : AppChannelDefinition.CaptureMode;

    /// <summary>visibility_checks.evidence_class.</summary>
    internal static string EvidenceClass(this CycleChannel channel)
        => channel == CycleChannel.Web ? WebChannelDefinition.EvidenceClass : AppChannelDefinition.EvidenceClass;

    /// <summary>Whether <paramref name="provider"/> is the channel's provider.</summary>
    internal static bool IsProvider(this CycleChannel channel, string? provider)
        => channel == CycleChannel.Web ? MonitoringProviders.IsWeb(provider) : MonitoringProviders.IsApp(provider);

    /// <summary>Whether the platform code is known to the channel (both channels use the seven domestic platform codes).</summary>
    internal static bool SupportsEngine(this CycleChannel channel, string? engine)
        => channel == CycleChannel.Web ? WebChannelDefinition.IsPlatform(engine) : AppChannelDefinition.SupportsEngine(engine);

    /// <summary>The brand-level named lock that serializes the expansion of the channel's slots (App <c>app-cycle:{site}</c>, web <c>web-cycle:{site}</c>).</summary>
    internal static string CycleLockName(this CycleChannel channel, Guid siteId)
        => channel == CycleChannel.Web ? $"web-cycle:{siteId:N}" : $"app-cycle:{siteId:N}";

    /// <summary>How much earlier than the next due round the channel's tasks end (web 30 minutes, App none).</summary>
    internal static TimeSpan DeadlineLead(this CycleChannel channel) => channel == CycleChannel.Web ? WebDeadlineLead : TimeSpan.Zero;

    /// <summary>The ledger reason of a reservation.</summary>
    internal static string ReserveReason(this CycleChannel channel)
        => channel == CycleChannel.Web ? AppCreditReservations.WebReserveReason : AppCreditReservations.ReserveReason;

    /// <summary>The ledger reason of a capture.</summary>
    internal static string CaptureReason(this CycleChannel channel)
        => channel == CycleChannel.Web ? AppCreditReservations.WebCaptureReason : AppCreditReservations.CaptureReason;

    /// <summary>The channel's name in user-facing messages.</summary>
    internal static string Label(this CycleChannel channel) => channel == CycleChannel.Web ? "网页端" : "App";

    /// <summary>The channel of a provider (web_collector → web, anything else → App).</summary>
    internal static CycleChannel OfProvider(string? provider) => MonitoringProviders.IsWeb(provider) ? CycleChannel.Web : CycleChannel.App;
}
