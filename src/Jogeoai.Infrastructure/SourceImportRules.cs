using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>经过规范化与本批校验的一行导入（尚未对照数据库）。</summary>
/// <param name="Index">请求中的序号（从 0 开始）。</param>
/// <param name="UrlOriginal">原始链接（去首尾空白）。</param>
/// <param name="UrlNormalized">规范化链接；无效时为 null。</param>
/// <param name="UrlHash">规范化链接摘要；无效时为 null。</param>
/// <param name="Title">标题（去首尾空白、最多 200 字）；未填写时为 null。</param>
/// <param name="PublishedDate">有效的发布日期。</param>
/// <param name="PublishedDateText">规范化后的日期文本；无效时为原始文本。</param>
/// <param name="Status">本批校验结果：ok、invalid_url、invalid_date 或 duplicate_in_batch。</param>
/// <param name="Message">中文说明。</param>
public sealed record SourceImportCandidate(int Index, string UrlOriginal, string? UrlNormalized, string? UrlHash, string? Title,
    DateOnly? PublishedDate, string? PublishedDateText, SourceImportRowStatus Status, string? Message);

/// <summary>信源导入的纯规则：行数上限、链接规范化（与发布链接 / 自有标记相同）、标题与日期校验、本批去重和请求摘要。</summary>
public static class SourceImportRules
{
    /// <summary>单次导入的最大行数（文本与 Excel 相同）。</summary>
    public const int MaxRows = 200;

    /// <summary>导入标题的最大长度，超过时截断。</summary>
    public const int TitleMaxLength = 200;

    /// <summary>导入了发布日期时，追踪窗口最多回溯的天数。</summary>
    public const int BackfillDays = 30;

    private static readonly DateOnly EarliestDate = new(1990, 1, 1);
    private static readonly string[] DateFormats = ["yyyy-M-d", "yyyy/M/d", "yyyy.M.d"];

    /// <summary>行数必须在 1–<see cref="MaxRows"/> 之间，否则 400 IMPORT_LIMIT。</summary>
    /// <param name="count">行数；null 视为 0。</param>
    public static void EnsureRowCount(int? count)
    {
        if (count is null or < 1 or > MaxRows)
            throw new CollectorStoreException("IMPORT_LIMIT", $"每次导入 1–{MaxRows} 行。", 400);
    }

    /// <summary>逐行规范化与校验；链接无效优先于日期无效；只在通过校验的行之间去重，先出现的行保留。</summary>
    /// <param name="rows">请求行。</param>
    /// <param name="localToday">站点时区的今天（发布日期不能晚于这一天）。</param>
    public static IReadOnlyList<SourceImportCandidate> Validate(IReadOnlyList<SourceImportRow>? rows, DateOnly localToday)
    {
        EnsureRowCount(rows?.Count);
        var firstIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<SourceImportCandidate>(rows!.Count);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index] ?? new SourceImportRow(null);
            var original = row.Url?.Trim() ?? string.Empty;
            var (title, titleMessage) = NormalizeTitle(row.Title);
            var (date, dateText, dateMessage) = NormalizeDate(row.PublishedDate, localToday);
            string? normalized = null, hash = null;
            try { (normalized, hash) = ContentStore.OwnedUrlKey(original); }
            catch (CollectorStoreException)
            {
                result.Add(new(index, original, null, null, title, date, dateText, SourceImportRowStatus.InvalidUrl,
                    "链接必须是公开的 http(s) 地址。"));
                continue;
            }
            if (dateMessage is not null)
            {
                result.Add(new(index, original, normalized, hash, title, null, dateText, SourceImportRowStatus.InvalidDate, dateMessage));
                continue;
            }
            if (firstIndex.TryGetValue(hash, out var first))
            {
                result.Add(new(index, original, normalized, hash, title, date, dateText, SourceImportRowStatus.DuplicateInBatch,
                    $"与第 {first + 1} 行链接重复。"));
                continue;
            }
            firstIndex[hash] = index;
            result.Add(new(index, original, normalized, hash, title, date, dateText, SourceImportRowStatus.Ok, titleMessage));
        }
        return result;
    }

    /// <summary>请求摘要：品牌与逐行规范化输入（链接原文、标题、日期文本），与数据库状态和日期无关；预览与确认相同即视为同一批。</summary>
    /// <param name="siteId">品牌。</param>
    /// <param name="candidates">已校验的行。</param>
    public static string RequestHash(Guid siteId, IReadOnlyList<SourceImportCandidate> candidates)
    {
        var json = JsonSerializer.Serialize(new
        {
            SiteId = siteId,
            Rows = candidates.Select(item => new[] { item.UrlOriginal, item.Title, item.PublishedDateText })
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }

    /// <summary>发布日期在站点时区当天 00:00（夏令时从零点跳过时取当天第一个有效时刻）对应的 UTC 时间。</summary>
    /// <param name="date">发布日期。</param>
    /// <param name="zone">站点时区。</param>
    public static DateTimeOffset PublishedAtUtc(DateOnly date, TimeZoneInfo zone)
        => new(TimeZoneInfo.ConvertTimeToUtc(SourceListRules.FirstValidLocalTime(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone),
            zone), TimeSpan.Zero);

    /// <summary>追踪窗口起点：填写了发布日期时取 max(发布时间, 现在 − 30 天)，否则为现在。</summary>
    /// <param name="publishedAt">发布时间（UTC）。</param>
    /// <param name="utcNow">导入时刻。</param>
    public static DateTimeOffset MonitorFrom(DateTimeOffset? publishedAt, DateTimeOffset utcNow)
    {
        if (publishedAt is not { } published) return utcNow;
        var earliest = utcNow.AddDays(-BackfillDays);
        var from = published > earliest ? published : earliest;
        return from > utcNow ? utcNow : from;
    }

    /// <summary>规范化日期文本：接受 YYYY-M-D、YYYY/M/D、YYYY.M.D，输出 YYYY-MM-DD；空白返回 null。</summary>
    /// <param name="text">原始文本。</param>
    public static DateOnly? ParseDate(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        return DateOnly.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    private static (string? Title, string? Message) NormalizeTitle(string? title)
    {
        var value = title?.Trim();
        if (string.IsNullOrEmpty(value)) return (null, null);
        return value.Length > TitleMaxLength ? (value[..TitleMaxLength], $"标题超过 {TitleMaxLength} 字，已截断。") : (value, null);
    }

    private static (DateOnly? Date, string? Text, string? Message) NormalizeDate(string? text, DateOnly localToday)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value)) return (null, null, null);
        if (ParseDate(value) is not { } date) return (null, value, "发布日期必须是 YYYY-MM-DD 格式的有效日期。");
        var normalized = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (date > localToday) return (null, normalized, "发布日期不能晚于今天。");
        if (date < EarliestDate) return (null, normalized, "发布日期不能早于 1990-01-01。");
        return (date, normalized, null);
    }
}
