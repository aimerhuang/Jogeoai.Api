using System.Globalization;

namespace Jogeoai.Application;

/// <summary>公开榜单的运行参数（配置节 <c>PublicRanking</c>，API 与 Worker 共用）。</summary>
public sealed class PublicRankingOptions
{
    /// <summary>配置节名称。</summary>
    public const string SectionName = "PublicRanking";

    /// <summary>Worker 的每周任务。</summary>
    public PublicRankingWorkerOptions Worker { get; set; } = new();

    /// <summary>统计周与采集时刻所用的 IANA 时区，默认 Asia/Shanghai。</summary>
    public string TimeZone { get; set; } = "Asia/Shanghai";

    /// <summary>每周在星期几采集，默认 Monday。</summary>
    public DayOfWeek CollectDayOfWeek { get; set; } = DayOfWeek.Monday;

    /// <summary>采集时刻（当地时间 <c>HH:mm</c>），默认 02:00，避开客户采集的每日监控时刻（默认 12:01，可在后台系统设置修改，修改后注意不要与本时刻相撞）。</summary>
    public string CollectTime { get; set; } = "02:00";

    /// <summary>采集开始后最多等待多少小时；超过后用已有的回答计算。1–168，默认 24。</summary>
    public int MaxCollectHours { get; set; } = 24;

    /// <summary>单个平台范围的样本量门槛（合格回答数）。1–100000，默认 30。</summary>
    public int MinEligiblePerPlatform { get; set; } = 30;

    /// <summary>「全部」范围的样本量门槛（合格回答数）。1–1000000，默认 150。</summary>
    public int MinEligibleTotal { get; set; } = 150;

    /// <summary>公开页面上的申诉邮箱；为空时任何一期都不能发布。</summary>
    public string? ContactEmail { get; set; }

    /// <summary>公开页面的样式表地址，默认 <c>/rankings.css</c>。</summary>
    public string StylesheetUrl { get; set; } = "/rankings.css";

    /// <summary>公开页面的限流。</summary>
    public PublicRankingRateLimitOptions RateLimit { get; set; } = new();

    /// <summary>解析采集时刻；格式不对时返回空值。</summary>
    public TimeOnly? ParseCollectTime()
        => TimeOnly.TryParseExact(CollectTime?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : null;

    /// <summary>取时区；无效时抛出 <see cref="InvalidOperationException"/>（<see cref="IsValid"/> 已在启动时校验）。</summary>
    public TimeZoneInfo ResolveTimeZone()
        => TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone ?? "", out var zone)
            ? zone : throw new InvalidOperationException("PublicRanking:TimeZone 无效。");

    /// <summary>申诉邮箱是否已配置（非空白）。</summary>
    public bool HasContactEmail => !string.IsNullOrWhiteSpace(ContactEmail);

    /// <summary>校验各项取值范围。</summary>
    public bool IsValid()
    {
        if (string.IsNullOrWhiteSpace(TimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone) || !zone.HasIanaId)
            return false;
        if (!Enum.IsDefined(CollectDayOfWeek) || ParseCollectTime() is null) return false;
        if (MaxCollectHours is < 1 or > 168 || MinEligiblePerPlatform is < 1 or > 100_000 || MinEligibleTotal is < 1 or > 1_000_000)
            return false;
        if (HasContactEmail)
        {
            var email = ContactEmail!.Trim();
            var at = email.IndexOf('@');
            if (email.Length > 254 || at < 1 || at != email.LastIndexOf('@') || at == email.Length - 1
                || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or '\''))
                return false;
        }
        if (string.IsNullOrWhiteSpace(StylesheetUrl) || StylesheetUrl.Any(char.IsControl)
            || !(StylesheetUrl.StartsWith('/') && !StylesheetUrl.StartsWith("//", StringComparison.Ordinal)
                || Uri.TryCreate(StylesheetUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            return false;
        return RateLimit is { PerIpPerMinute: >= 1 and <= 100_000, SharedPerMinute: >= 1 and <= 1_000_000 };
    }
}

/// <summary>公开榜单 Worker 任务的开关（配置节 <c>PublicRanking:Worker</c>）。</summary>
public sealed class PublicRankingWorkerOptions
{
    /// <summary>是否注册每周建期、采集与计算的后台任务；默认 false。</summary>
    public bool Enabled { get; set; }
}

/// <summary>公开榜单页面的限流（配置节 <c>PublicRanking:RateLimit</c>，1 分钟固定窗口）。</summary>
public sealed class PublicRankingRateLimitOptions
{
    /// <summary>能确定客户端 IP 时每个 IP 每分钟的请求数，默认 120。</summary>
    public int PerIpPerMinute { get; set; } = 120;

    /// <summary>不能确定客户端 IP 时共用分区每分钟的请求数，默认 1200。</summary>
    public int SharedPerMinute { get; set; } = 1200;
}
