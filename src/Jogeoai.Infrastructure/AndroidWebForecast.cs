using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

internal sealed record AndroidWebRoutePlan(DateTime EstimatedStartUtc, DateTime EstimatedFinishUtc,
    DateTime QueueDeadlineUtc, string? CandidateDevicesJson);

internal sealed class AndroidWebQuota(int minimumInterval, int hourlyCap, int dailyCap, bool shanghaiDay)
{
    private readonly List<DateTime> starts = [];
    internal DateTime FreeAt { get; set; }
    internal void AddHistory(DateTime at) => starts.Add(at);

    internal DateTime Next(DateTime earliest)
    {
        var at = earliest > FreeAt ? earliest : FreeAt;
        while (true)
        {
            var next = at;
            var hour = starts.Where(s => s > at.AddHours(-1) && s <= at).Order().ToArray();
            if (hour.Length >= hourlyCap) next = hour[^hourlyCap].AddHours(1);
            var dayStart = shanghaiDay ? at.AddHours(8).Date.AddHours(-8) : at.AddDays(-1);
            var day = starts.Where(s => (shanghaiDay ? s >= dayStart : s > dayStart) && s <= at).Order().ToArray();
            if (day.Length >= dailyCap)
            {
                var until = shanghaiDay ? dayStart.AddDays(1) : day[^dailyCap].AddDays(1);
                if (until > next) next = until;
            }
            if (next == at) return at;
            at = next;
        }
    }

    internal void Reserve(DateTime start, DateTime available)
    {
        starts.Add(start);
        FreeAt = new[] { start.AddSeconds(minimumInterval), available, FreeAt }.Max();
    }
}

/// <summary>
/// 一条绑定的派单槽位。<paramref name="SiteId"/> 是绑定的原品牌，终端上报的共享绑定为空；
/// <paramref name="Shared"/> 为真时所有品牌可用（迁移 070），为假时只服务原品牌。
/// </summary>
internal sealed record AndroidWebSlot(Guid? SiteId, string Platform, string Node, string Device, Guid Account, bool Qualified,
    bool Healthy, string Reason, bool Shared = false);
internal sealed record AndroidWebPilot(string Mode, string? CandidatesJson, IReadOnlySet<string>? Candidates);
internal sealed record AndroidWebQueued(Guid Site, string Platform, IReadOnlySet<string>? Candidates, DateTime Deadline);
internal sealed class AndroidWebForecast(DateTime now, AndroidWebQueueOptions options)
{
    internal DateTime Now => now;
    internal Dictionary<(Guid, string), AndroidWebPilot> Routes { get; } = [];
    internal List<AndroidWebSlot> Slots { get; } = [];
    internal Dictionary<(string, string), DateTime> Devices { get; } = [];
    internal Dictionary<Guid, AndroidWebQuota> Accounts { get; } = [];
    internal Dictionary<string, AndroidWebQuota> Gates { get; } = [];
    internal Dictionary<string, double> DurationSeconds { get; } = [];
    internal List<AndroidWebQueued> Queue { get; } = [];
    internal HashSet<string> Paused { get; } = [];

    /// <summary>
    /// 没有路由行时使用的路由。共享口径（迁移 070）为开启，上线前的口径为关闭；内存中构造的快照默认关闭。
    /// </summary>
    internal AndroidWebPilot DefaultRoute { get; set; } = AndroidWebRouting.Off;

    /// <summary>品牌 × 平台的路由；没有路由行时取 <see cref="DefaultRoute"/>。</summary>
    internal AndroidWebPilot Route(Guid site, string code) => Routes.GetValueOrDefault((site, code), DefaultRoute);

    /// <summary>
    /// 可为该品牌派单的槽位。已验收的槽位都可用；存量（非共享）槽位在单机验收路由下未验收也可用，与上线前相同。
    /// 非共享槽位只服务原品牌，共享槽位服务所有品牌。
    /// </summary>
    internal IEnumerable<AndroidWebSlot> Eligible(Guid site, string code, AndroidWebPilot route, IReadOnlySet<string>? candidates)
        => Slots.Where(s => (s.Shared || s.SiteId == site) && s.Platform == code && s.Healthy && !Paused.Contains(code) &&
            (s.Qualified || !s.Shared && route.Mode == "qualification") && (route.Candidates?.Contains(s.Device) ?? true)
            && (candidates?.Contains(s.Device) ?? true));

    internal string WaitReason(Guid site, string code, IReadOnlySet<string>? candidates)
    {
        var route = Route(site, code);
        if (route.Mode == "off") return "route_off";
        if (Paused.Contains(code)) return "platform_paused";
        var slots = Eligible(site, code, route, candidates).ToArray();
        if (slots.Length == 0) return "binding_unavailable";
        if (slots.All(s => Devices[(s.Node, s.Device)] > now)) return "device_busy";
        if (slots.All(s => Accounts[s.Account].FreeAt > now)) return "account_cooldown";
        return slots.Any(s => NextStart(s) <= now) ? "queued" : "account_or_platform_quota";
    }

    internal AndroidWebRoutePlan Allocate(Guid site, string code, AndroidWebPilot route, IReadOnlySet<string>? candidates,
        DateTime? deadline = null)
    {
        var duration = DurationSeconds.GetValueOrDefault(code, 180);
        var slot = Eligible(site, code, route, candidates)
            .Select(s => (Slot: s, Start: NextStart(s)))
            .OrderBy(x => x.Start).ThenBy(x => Devices[(x.Slot.Node, x.Slot.Device)]).ThenBy(x => x.Slot.Device, StringComparer.Ordinal)
            .FirstOrDefault();
        // 没有健康绑定时，用本次观测作为排队基线。持续失联时不随轮询延长既有任务的截止。
        var start = slot.Slot is null ? now : slot.Start;
        var finish = start.AddSeconds(duration);
        if (slot.Slot is { } s && (deadline is null || start < deadline))
        {
            Devices[(s.Node, s.Device)] = finish.AddSeconds(AppPoolRules.DeviceCooldownSeconds);
            Accounts[s.Account].Reserve(start, finish);
            Gates[code].Reserve(start, start);
        }
        return new(start, finish, start.AddMinutes(options.QueueGraceMinutes), route.CandidatesJson);
    }

    internal DateTime NextStart(AndroidWebSlot s)
    {
        var at = new[] { now, Devices[(s.Node, s.Device)] }.Max();
        while (true)
        {
            var next = Gates[s.Platform].Next(Accounts[s.Account].Next(at));
            if (next == at) return next;
            at = next;
        }
    }
}
