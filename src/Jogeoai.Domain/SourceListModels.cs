using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>信源清单的筛选、排序与分页条件；取值说明见 GET /sites/{siteId}/sources。</summary>
/// <param name="Query">搜索词（1–200 字）：匹配标题、链接，或 YYYY-MM-DD 日期（站点时区下的发布日期 / 最早被引 / 最近被引日期）。</param>
/// <param name="Cited">true 只看被引用过的信源，false 只看未被引用的信源，null 为全部。</param>
/// <param name="Engine">引用平台代码；设置后只保留被该平台引用过的信源，且行内统计只计该平台。</param>
/// <param name="LastCitedDays">最近被引落在站点时区近 7 / 30 / 90 个自然日（含今天）；null 不限。</param>
/// <param name="Ownership">owned（命中自有域名）或 external（未命中）；null 不限。</param>
/// <param name="SourceKind">来源类型：ai_generated、published_import 或 citation_discovered；null 不限。</param>
/// <param name="Sort">排序方式，默认 last_cited_desc。</param>
/// <param name="Cursor">上一页返回的 nextCursor。</param>
/// <param name="Limit">每页条数 1–100，默认 20。</param>
/// <param name="CollectionScope">引用统计的采集渠道：all、app、api 或 web；null 沿用文章列表的默认口径。</param>
public sealed record SourceListFilter(string? Query = null, bool? Cited = null, string? Engine = null, int? LastCitedDays = null,
    string? Ownership = null, string? SourceKind = null, string? Sort = null, string? Cursor = null, int Limit = 20,
    string? CollectionScope = null);

/// <summary>信源清单的一行：一条有效发布链接（未停用、所属文章未归档）。</summary>
/// <param name="LinkId">发布链接标识。</param>
/// <param name="ArticleId">所属文章标识；平台生成的文章可据此进入内容详情。</param>
/// <param name="Url">登记时的原始链接。</param>
/// <param name="UrlHash">规范化链接的 SHA-256 摘要（六十四位小写十六进制），可直接用于 DELETE content/owned-urls/{urlHash} 移除信源。</param>
/// <param name="Title">所属文章标题；导入时未填写标题的信源在读取到网页标题之前显示规范化链接。</param>
/// <param name="SourceKind">来源类型：ai_generated（平台生成）、published_import（手动导入或标记）、citation_discovered（自动发现）。</param>
/// <param name="OwnershipMatch">链接是否命中品牌自有域名（主域名或附加域名）。</param>
/// <param name="MatchedDomain">命中的自有域名（最长匹配）；未命中时为 null。</param>
/// <param name="PublishedAt">发布时间（UTC）；未填写时为 null。</param>
/// <param name="CitationCount">被 AI 引用的次数（按回答去重，不限统计区间）；按平台筛选时只计该平台。</param>
/// <param name="Engines">各平台引用次数：次数降序，再按平台代码排序；按平台筛选时只含该平台。</param>
/// <param name="FirstCitedAt">最早被引用的 UTC 时间；从未被引用时为 null。</param>
/// <param name="LastCitedAt">最近被引用的 UTC 时间；从未被引用时为 null。</param>
/// <param name="MonitorStatus">所属文章的追踪状态：active、paused 或 inactive。</param>
/// <param name="CanEdit">当前用户能否移除该信源（所有者、管理员、成员为 true，只读成员为 false）。</param>
public sealed record SourceView(Guid LinkId, Guid ArticleId, string Url, string UrlHash, string Title, ArticleSourceKind SourceKind,
    bool OwnershipMatch, string? MatchedDomain, DateTimeOffset? PublishedAt, long CitationCount, IReadOnlyList<SourceEngineCount> Engines,
    DateTimeOffset? FirstCitedAt, DateTimeOffset? LastCitedAt, ArticleMonitorStatus MonitorStatus, bool CanEdit);

/// <summary>信源清单的分段计数：除 cited 与游标外的全部筛选都生效。</summary>
/// <param name="All">符合筛选的信源条数。</param>
/// <param name="Cited">其中被引用过的条数。</param>
/// <param name="Uncited">其中未被引用的条数。</param>
public sealed record SourceListCounts(long All, long Cited, long Uncited);

/// <summary>信源清单的一页。</summary>
/// <param name="Items">本页信源。</param>
/// <param name="Counts">分段计数（不受 cited 与游标影响）。</param>
/// <param name="TotalLinks">不带任何筛选的有效信源总数。</param>
/// <param name="CitedLinks">不带任何筛选、被引用过的有效信源条数（引用口径随 collectionScope）。</param>
/// <param name="NextCursor">下一页游标；没有更多时为 null。</param>
public sealed record SourceListPage(IReadOnlyList<SourceView> Items, SourceListCounts Counts, long TotalLinks, long CitedLinks,
    string? NextCursor);

/// <summary>一条信源在某个平台上的引用聚合（内部使用，不出现在接口中）。</summary>
/// <param name="Engine">平台代码。</param>
/// <param name="Count">引用次数（按回答去重）。</param>
/// <param name="FirstCitedAt">该平台最早引用时间。</param>
/// <param name="LastCitedAt">该平台最近引用时间。</param>
public sealed record SourceEngineStats(string Engine, long Count, DateTimeOffset FirstCitedAt, DateTimeOffset LastCitedAt);

/// <summary>组装信源清单所需的一条有效链接及其引用聚合（内部使用，不出现在接口中）。</summary>
/// <param name="LinkId">发布链接标识。</param>
/// <param name="ArticleId">文章标识。</param>
/// <param name="Url">原始链接。</param>
/// <param name="UrlNormalized">规范化链接。</param>
/// <param name="UrlHash">规范化链接摘要。</param>
/// <param name="Title">文章标题。</param>
/// <param name="SourceKind">来源类型。</param>
/// <param name="OwnershipMatch">是否命中自有域名。</param>
/// <param name="MatchedDomain">命中的自有域名。</param>
/// <param name="PublishedAt">发布时间。</param>
/// <param name="MonitorStatus">追踪状态。</param>
/// <param name="CreatedAt">链接登记时间（排序并列时新登记的在前）。</param>
/// <param name="Engines">各平台引用聚合；未被引用时为空。</param>
public sealed record SourceListRow(Guid LinkId, Guid ArticleId, string Url, string UrlNormalized, string UrlHash, string Title,
    ArticleSourceKind SourceKind, bool OwnershipMatch, string? MatchedDomain, DateTimeOffset? PublishedAt, ArticleMonitorStatus MonitorStatus,
    DateTimeOffset CreatedAt, IReadOnlyList<SourceEngineStats> Engines);

/// <summary>信源清单的纯规则：筛选校验、行内统计、分段计数、排序（空值在后）与游标。</summary>
public static class SourceListRules
{
    /// <summary>默认排序。</summary>
    public const string DefaultSort = "last_cited_desc";

    /// <summary>支持的排序方式。</summary>
    public static readonly IReadOnlyList<string> Sorts =
    [
        "last_cited_desc", "last_cited_asc", "first_cited_desc", "first_cited_asc",
        "citation_desc", "citation_asc", "published_desc", "published_asc"
    ];

    /// <summary>规范化并校验筛选；非法取值抛出 400 INVALID_FILTER。</summary>
    /// <param name="filter">原始筛选。</param>
    public static SourceListFilter Normalize(SourceListFilter filter)
    {
        var query = string.IsNullOrWhiteSpace(filter.Query) ? null : filter.Query.Trim();
        if (query?.Length > 200) throw Invalid("搜索词不能超过 200 字。");
        var engine = string.IsNullOrWhiteSpace(filter.Engine) ? null : filter.Engine.Trim().ToLowerInvariant();
        if (engine is not null && (engine.Length > 64 || !engine.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.')))
            throw Invalid("引用平台代码无效。");
        if (filter.LastCitedDays is not (null or 7 or 30 or 90)) throw Invalid("最近被引区间仅支持 7、30 或 90 天。");
        var ownership = string.IsNullOrWhiteSpace(filter.Ownership) ? null : filter.Ownership.Trim().ToLowerInvariant();
        if (ownership is not (null or "owned" or "external")) throw Invalid("域名归属筛选仅支持 owned 或 external。");
        var sourceKind = string.IsNullOrWhiteSpace(filter.SourceKind) ? null : filter.SourceKind.Trim().ToLowerInvariant();
        if (sourceKind is not (null or "ai_generated" or "published_import" or "citation_discovered"))
            throw Invalid("来源类型仅支持 ai_generated、published_import 或 citation_discovered。");
        var sort = string.IsNullOrWhiteSpace(filter.Sort) ? DefaultSort : filter.Sort.Trim().ToLowerInvariant();
        if (!Sorts.Contains(sort)) throw Invalid("信源排序方式无效。");
        if (filter.Limit is < 1 or > 100) throw Invalid("每页条数必须在 1–100 之间。");
        return filter with
        {
            Query = query, Engine = engine, Ownership = ownership, SourceKind = sourceKind, Sort = sort,
            Cursor = string.IsNullOrWhiteSpace(filter.Cursor) ? null : filter.Cursor.Trim(),
            CollectionScope = AnalyticsCollectionScope.Normalize(filter.CollectionScope)
        };
    }

    /// <summary>
    /// 组装一页信源：先按平台收窄行内统计，再按搜索词、最近被引、归属、来源类型筛选（得到分段计数），再按 cited 筛选、排序并分页。
    /// </summary>
    /// <param name="rows">本品牌全部有效信源。</param>
    /// <param name="filter">已经过 <see cref="Normalize"/> 的筛选。</param>
    /// <param name="zone">站点时区（自然日与日期搜索）。</param>
    /// <param name="utcNow">当前 UTC 时间。</param>
    /// <param name="canEdit">当前用户能否移除信源。</param>
    public static SourceListPage BuildPage(IReadOnlyList<SourceListRow> rows, SourceListFilter filter, TimeZoneInfo zone,
        DateTimeOffset utcNow, bool canEdit)
    {
        var sort = filter.Sort ?? DefaultSort;
        DateTimeOffset? lastCitedFrom = filter.LastCitedDays is { } days ? LocalDayStartUtc(zone, utcNow, days) : null;
        var scope = CursorScope(filter, lastCitedFrom);
        DateOnly? queryDate = filter.Query is { Length: 10 } q
            && DateOnly.TryParseExact(q, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

        var entries = rows.Select(row => (Row: row, View: ToView(row, filter.Engine, canEdit))).ToArray();
        var filtered = entries.Where(entry =>
        {
            var (row, view) = entry;
            if (filter.Engine is not null && view.CitationCount == 0) return false;
            if (filter.Query is { } text && !MatchesQuery(row, view, text, queryDate, zone)) return false;
            if (lastCitedFrom is { } from && (view.LastCitedAt is not { } last || last < from)) return false;
            if (filter.Ownership == "owned" && !row.OwnershipMatch) return false;
            if (filter.Ownership == "external" && row.OwnershipMatch) return false;
            if (filter.SourceKind is { } kind && SourceKindValue(row.SourceKind) != kind) return false;
            return true;
        }).ToArray();
        var cited = filtered.LongCount(entry => entry.View.CitationCount > 0);
        var counts = new SourceListCounts(filtered.LongLength, cited, filtered.LongLength - cited);

        var listed = filtered.Where(entry => filter.Cited is not { } wanted || entry.View.CitationCount > 0 == wanted)
            .Select(entry => (entry.View, Key: KeyOf(entry.View, entry.Row.CreatedAt, sort)))
            .ToList();
        var descending = sort.EndsWith("_desc", StringComparison.Ordinal);
        listed.Sort((a, b) => Compare(a.Key, b.Key, descending));
        if (filter.Cursor is { } cursor)
        {
            var after = DecodeCursor(cursor, scope);
            listed = listed.Where(item => Compare(item.Key, after, descending) > 0).ToList();
        }
        var page = listed.Take(filter.Limit).ToArray();
        var next = listed.Count > filter.Limit ? EncodeCursor(scope, page[^1].Key) : null;
        return new SourceListPage(page.Select(item => item.View).ToArray(), counts, rows.Count,
            rows.LongCount(row => row.Engines.Count > 0), next);
    }

    /// <summary>站点时区近 <paramref name="days"/> 个自然日（含今天）的起点（UTC）。</summary>
    /// <param name="zone">站点时区。</param>
    /// <param name="utcNow">当前 UTC 时间。</param>
    /// <param name="days">自然日数。</param>
    public static DateTimeOffset LocalDayStartUtc(TimeZoneInfo zone, DateTimeOffset utcNow, int days)
    {
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, zone).DateTime);
        var fromLocal = localToday.AddDays(-(days - 1)).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(FirstValidLocalTime(fromLocal, zone), zone), TimeSpan.Zero);
    }

    /// <summary>
    /// 本地时刻落在夏令时跳过的区间（例如零点开始夏令时的时区）时，顺延到第一个有效时刻；否则原样返回。
    /// 避免 <see cref="TimeZoneInfo.ConvertTimeToUtc(DateTime, TimeZoneInfo)"/> 对无效时刻抛出异常。
    /// </summary>
    /// <param name="local">不带时区的本地时刻。</param>
    /// <param name="zone">时区。</param>
    public static DateTime FirstValidLocalTime(DateTime local, TimeZoneInfo zone)
    {
        for (var step = 0; step < 4 * 24 && zone.IsInvalidTime(local); step++) local = local.AddMinutes(15);
        return local;
    }

    private static SourceView ToView(SourceListRow row, string? engine, bool canEdit)
    {
        var stats = engine is null ? row.Engines : row.Engines.Where(item => item.Engine == engine).ToArray();
        var engines = stats.Select(item => new SourceEngineCount(item.Engine, item.Count))
            .OrderByDescending(item => item.Count).ThenBy(item => item.Engine, StringComparer.Ordinal).ToArray();
        return new SourceView(row.LinkId, row.ArticleId, row.Url, row.UrlHash, row.Title, row.SourceKind, row.OwnershipMatch,
            row.OwnershipMatch ? row.MatchedDomain : null, row.PublishedAt, stats.Sum(item => item.Count), engines,
            stats.Count == 0 ? null : stats.Min(item => item.FirstCitedAt), stats.Count == 0 ? null : stats.Max(item => item.LastCitedAt),
            row.MonitorStatus, canEdit);
    }

    private static bool MatchesQuery(SourceListRow row, SourceView view, string text, DateOnly? date, TimeZoneInfo zone)
    {
        if (row.Title.Contains(text, StringComparison.OrdinalIgnoreCase) || row.Url.Contains(text, StringComparison.OrdinalIgnoreCase)
            || row.UrlNormalized.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (date is not { } day) return false;
        return new[] { view.PublishedAt, view.FirstCitedAt, view.LastCitedAt }
            .Any(value => value is { } instant && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime) == day);
    }

    private static string SourceKindValue(ArticleSourceKind kind) => kind switch
    {
        ArticleSourceKind.PublishedImport => "published_import",
        ArticleSourceKind.CitationDiscovered => "citation_discovered",
        _ => "ai_generated"
    };

    /// <summary>排序键：主键（可空，空值永远在后）、链接登记时间（新在前）、链接标识。</summary>
    private readonly record struct SortKey(long? Primary, long Created, Guid Id);

    private static SortKey KeyOf(SourceView view, DateTimeOffset createdAt, string sort)
    {
        long? primary = sort[..sort.LastIndexOf('_')] switch
        {
            "last_cited" => view.LastCitedAt?.UtcTicks,
            "first_cited" => view.FirstCitedAt?.UtcTicks,
            "citation" => view.CitationCount,
            _ => view.PublishedAt?.UtcTicks
        };
        return new SortKey(primary, createdAt.UtcTicks, view.LinkId);
    }

    private static int Compare(SortKey a, SortKey b, bool descending)
    {
        if (a.Primary is null != b.Primary is null) return a.Primary is null ? 1 : -1;
        if (a.Primary is { } x && b.Primary is { } y && x != y) return descending ? y.CompareTo(x) : x.CompareTo(y);
        if (a.Created != b.Created) return b.Created.CompareTo(a.Created);
        return string.CompareOrdinal(a.Id.ToString("N"), b.Id.ToString("N"));
    }

    private static string CursorScope(SourceListFilter filter, DateTimeOffset? lastCitedFrom)
    {
        var json = JsonSerializer.Serialize(new
        {
            filter.Query, filter.Cited, filter.Engine, filter.LastCitedDays, filter.Ownership, filter.SourceKind, filter.Sort,
            filter.CollectionScope, LastCitedFrom = lastCitedFrom?.UtcTicks
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..32].ToLowerInvariant();
    }

    private static string EncodeCursor(string scope, SortKey key)
    {
        var text = string.Join(':', "s1", scope, key.Primary?.ToString(CultureInfo.InvariantCulture) ?? "n",
            key.Created.ToString(CultureInfo.InvariantCulture), key.Id.ToString("N"));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static SortKey DecodeCursor(string cursor, string scope)
    {
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(base64)).Split(':');
            if (parts.Length != 5 || parts[0] != "s1" || parts[1] != scope) throw new FormatException();
            long? primary = parts[2] == "n" ? null : long.Parse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture);
            return new SortKey(primary, long.Parse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture), Guid.ParseExact(parts[4], "N"));
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        {
            throw new CollectorStoreException("INVALID_CURSOR", "信源列表游标无效或与当前筛选不一致。", 400);
        }
    }

    private static CollectorStoreException Invalid(string message) => new("INVALID_FILTER", message, 400);
}

/// <summary>导入行的校验结果。</summary>
public enum SourceImportRowStatus
{
    /// <summary>可以导入：确认后新建一条信源（手动导入文章与有效发布链接）。</summary>
    [JsonStringEnumMemberName("ok")] Ok,
    /// <summary>链接不是公开的 http(s) 地址或格式无效，不会导入。</summary>
    [JsonStringEnumMemberName("invalid_url")] InvalidUrl,
    /// <summary>发布日期不是 YYYY-MM-DD 格式的有效日期，或晚于站点时区的今天，不会导入。</summary>
    [JsonStringEnumMemberName("invalid_date")] InvalidDate,
    /// <summary>与本批前面某一行的链接（规范化后）相同，不会重复导入。</summary>
    [JsonStringEnumMemberName("duplicate_in_batch")] DuplicateInBatch,
    /// <summary>该链接已是本品牌的有效信源，不会重复导入。</summary>
    [JsonStringEnumMemberName("already_tracked")] AlreadyTracked,
    /// <summary>该链接之前被移除（发布链接已停用），确认后恢复为有效信源。</summary>
    [JsonStringEnumMemberName("reactivate")] Reactivate
}

/// <summary>确认导入后每一行的处理结果。</summary>
public enum SourceImportOutcome
{
    /// <summary>新建了信源。</summary>
    [JsonStringEnumMemberName("created")] Created,
    /// <summary>恢复了之前移除的信源。</summary>
    [JsonStringEnumMemberName("reactivated")] Reactivated,
    /// <summary>未写入（无效、重复或已是信源）。</summary>
    [JsonStringEnumMemberName("skipped")] Skipped
}

/// <summary>待导入的一行信源。</summary>
/// <param name="Url">链接（必填），公开的 http(s) 地址。</param>
/// <param name="Title">可选标题，去首尾空白后超过 200 字会截断；不填时先用规范化链接占位，后台稍后读取网页标题。</param>
/// <param name="PublishedDate">可选发布日期，格式 YYYY-MM-DD（也接受 YYYY/M/D、YYYY.M.D），按站点时区当天 00:00 记录；不能晚于今天。</param>
public sealed record SourceImportRow(string? Url, string? Title = null, string? PublishedDate = null);

/// <summary>信源导入预览请求。</summary>
/// <param name="Rows">待导入的行，1–200 行。</param>
public sealed record SourceImportPreviewRequest(IReadOnlyList<SourceImportRow>? Rows);

/// <summary>信源导入确认请求。</summary>
/// <param name="Rows">与预览时完全相同的行。</param>
/// <param name="RequestHash">预览返回的 requestHash；行内容与预览不一致时返回 409 IMPORT_PREVIEW_STALE。</param>
public sealed record SourceImportConfirmRequest(IReadOnlyList<SourceImportRow>? Rows, string? RequestHash);

/// <summary>导入预览中的一行。</summary>
/// <param name="Index">该行在请求 rows 中的序号（从 0 开始）。</param>
/// <param name="UrlOriginal">提交的原始链接（去首尾空白）。</param>
/// <param name="UrlNormalized">规范化链接（去片段、跟踪参数与一个前导 www.）；链接无效时为 null。</param>
/// <param name="UrlHash">规范化链接的 SHA-256 摘要；链接无效时为 null。</param>
/// <param name="Title">规范化后的标题；未填写时为 null。</param>
/// <param name="PublishedDate">规范化后的发布日期（YYYY-MM-DD）；未填写为 null，格式无效时为原始文本。</param>
/// <param name="Status">校验结果：ok、invalid_url、invalid_date、duplicate_in_batch、already_tracked 或 reactivate。</param>
/// <param name="ArticleId">already_tracked / reactivate 时为该链接所属文章标识，其他情况为 null。</param>
/// <param name="Message">中文说明；ok 行通常为 null（标题被截断时提示）。</param>
public sealed record SourceImportPreviewItem(int Index, string UrlOriginal, string? UrlNormalized, string? UrlHash, string? Title,
    string? PublishedDate, SourceImportRowStatus Status, Guid? ArticleId, string? Message);

/// <summary>信源导入预览：只校验与去重，不抓取网页、不写库。</summary>
/// <param name="Items">逐行结果，顺序与请求一致。</param>
/// <param name="RequestHash">本次行内容的摘要；确认时原样传回。</param>
/// <param name="TotalCount">总行数。</param>
/// <param name="OkCount">可新建的行数（ok）。</param>
/// <param name="ReactivateCount">可恢复的行数（reactivate）。</param>
/// <param name="AlreadyTrackedCount">已是信源的行数。</param>
/// <param name="DuplicateCount">本批重复的行数。</param>
/// <param name="InvalidCount">链接或日期无效的行数。</param>
public sealed record SourceImportPreview(IReadOnlyList<SourceImportPreviewItem> Items, string RequestHash, int TotalCount, int OkCount,
    int ReactivateCount, int AlreadyTrackedCount, int DuplicateCount, int InvalidCount);

/// <summary>确认导入后的一行。</summary>
/// <param name="Index">该行在请求 rows 中的序号（从 0 开始）。</param>
/// <param name="UrlOriginal">提交的原始链接（去首尾空白）。</param>
/// <param name="UrlNormalized">规范化链接；链接无效时为 null。</param>
/// <param name="UrlHash">规范化链接摘要；链接无效时为 null。</param>
/// <param name="Status">确认时重新校验的结果（取值同预览）。</param>
/// <param name="Outcome">处理结果：created、reactivated 或 skipped。</param>
/// <param name="ArticleId">新建、恢复或已存在信源所属的文章标识；无效行为 null。</param>
/// <param name="Message">中文说明。</param>
public sealed record SourceImportConfirmItem(int Index, string UrlOriginal, string? UrlNormalized, string? UrlHash,
    SourceImportRowStatus Status, SourceImportOutcome Outcome, Guid? ArticleId, string? Message);

/// <summary>信源导入确认结果；同一 Idempotency-Key 重放返回同一结果。</summary>
/// <param name="CreatedCount">新建的信源条数。</param>
/// <param name="ReactivatedCount">恢复的信源条数。</param>
/// <param name="SkippedCount">未写入的行数。</param>
/// <param name="Items">逐行结果，顺序与请求一致。</param>
/// <param name="RequestHash">本次行内容的摘要。</param>
public sealed record SourceImportConfirmResult(int CreatedCount, int ReactivatedCount, int SkippedCount,
    IReadOnlyList<SourceImportConfirmItem> Items, string RequestHash);

/// <summary>Excel 解析结果：交给预览接口继续校验。</summary>
/// <param name="Rows">数据行（最多 200 行），链接、标题、发布日期均为文本；日期单元格已转成 YYYY-MM-DD。</param>
/// <param name="SkippedEmptyRows">跳过的空行数（三列都为空）。</param>
public sealed record SourceExcelParseResult(IReadOnlyList<SourceImportRow> Rows, int SkippedEmptyRows);
