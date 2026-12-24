using System.Text.Json;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 读取回答元数据（visibility_checks.result_metadata）里的 app 块（results.md 8.1、8.3）。写入在
/// <see cref="AppCollectorPoolStore.AppMetadata(AppResultCommand, string, string, int, int, CitationQuality?)"/>；这里不返回账号代号。
/// </summary>
internal static class AppAnswerMetadataCodec
{
    // Before nodes reported an explicit search status, a missing UI selector produced [] and was stored as empty.
    // Only the versioned observation scope interprets this as unknown; old frozen snapshots retain their published counts.
    internal static string QueryAvailabilitySql(string? collectionScope) => collectionScope is null ? "c.query_availability" : """
        CASE WHEN c.provider IN ('app_collector', 'web_collector') AND JSON_UNQUOTE(JSON_EXTRACT(c.result_metadata, '$.app.queryAvailability')) = 'unreadable'
             THEN 'unreadable' WHEN c.provider = 'domestic_collector' AND JSON_VALUE(c.result_metadata, '$.webEvidence.queryAvailability') = 'unreadable'
             THEN 'unreadable' WHEN c.provider IN ('app_collector', 'web_collector') AND c.query_availability = 'empty'
                  AND NOT (JSON_UNQUOTE(JSON_EXTRACT(c.result_metadata, '$.app.queryAvailability')) <=> 'empty')
             THEN 'unknown' ELSE c.query_availability END
        """;

    /// <summary>
    /// 引用来源概况（design 9.5 citationSummary）。有 app 块的回答取其中的读取状态与条数：展示总数优先用采集端上报并参与判定的值，
    /// 没有上报时以提交的来源条数为总数，只提交了一部分且没有总数时为空；旧桌面网页取页面公布的总数；其余没有读取记录的回答为 unknown。
    /// </summary>
    /// <param name="provider">回答的采集 Provider。</param>
    /// <param name="resultMetadata">回答元数据。</param>
    /// <param name="stored">已入库的引用条数。</param>
    /// <param name="decoded">已解析的 app 块；省略时从元数据解析。</param>
    internal static CitationSummaryView CitationSummary(string provider, string? resultMetadata, long stored, AppAnswerView? decoded = null)
    {
        if ((decoded ?? Decode(resultMetadata).App) is { } app)
        {
            var (reported, counted) = JudgedCitations(resultMetadata);
            var usable = counted ?? app.CitationsWithUrl;
            return app.CitationsStatus switch
            {
                AppCitationsStatus.Read => new(reported ?? (app.CitationsPartial && app.CitationsTotal <= usable ? null : app.CitationsTotal),
                    usable, CitationSummaryStatus.Read),
                AppCitationsStatus.Absent => new(reported ?? 0, usable, CitationSummaryStatus.Absent),
                AppCitationsStatus.Unreadable => new(reported, usable, CitationSummaryStatus.Unreadable),
                _ => new(null, usable, CitationSummaryStatus.Unknown),
            };
        }
        if (provider != MonitoringProviders.DomesticWebProvider) return new(null, stored, CitationSummaryStatus.Unknown);
        var (total, source) = ReadWebEvidence(resultMetadata);
        return new(total, stored, stored > 0 ? CitationSummaryStatus.Read : total switch
        {
            null => source == "empty" ? CitationSummaryStatus.Absent : CitationSummaryStatus.Unknown,
            0 => CitationSummaryStatus.Absent,
            _ => CitationSummaryStatus.Unreadable,
        });
    }

    // The counts the intake judged the answer by (PRD 4.4); answers before that rule have none.
    private static (int? Displayed, int? Usable) JudgedCitations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            using var data = JsonDocument.Parse(json);
            if (data.RootElement.ValueKind != JsonValueKind.Object || !data.RootElement.TryGetProperty("app", out var app)
                || app.ValueKind != JsonValueKind.Object) return default;
            int? Count(string name) => app.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var number) ? number : null;
            return (Count("citationsDisplayed"), Count("citationsUsable"));
        }
        catch (JsonException) { return default; }
    }

    internal static (int? Total, string? SourceStatus) ReadWebEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            using var data = JsonDocument.Parse(json);
            if (data.RootElement.ValueKind != JsonValueKind.Object || !data.RootElement.TryGetProperty("webEvidence", out var web)
                || web.ValueKind != JsonValueKind.Object) return default;
            int? total = web.TryGetProperty("reportedCitationCount", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var value) && value >= 0 ? value : null;
            return (total, Text(web, "requiredWebExecutor") == "android_browser" ? Text(web, "sourceStatus") : null);
        }
        catch (JsonException) { return default; }
    }

    /// <summary>app 块里表示“没有 URL 的引用来源被截断”的成员名。</summary>
    internal const string TruncatedMember = "sourcesWithoutUrlTruncated";

    /// <summary>
    /// 解析 app 块；不是 App 回答、没有该块或内容无法解析时两项都为空。
    /// 早于截断标记写入的回答没有 <see cref="TruncatedMember"/>，此时按条数差判断。
    /// </summary>
    internal static (AppAnswerView? App, IReadOnlyList<AppSourceWithoutUrlView>? SourcesWithoutUrl) Decode(string? resultMetadata)
    {
        if (string.IsNullOrWhiteSpace(resultMetadata)) return (null, null);
        try
        {
            using var document = JsonDocument.Parse(resultMetadata);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("app", out var app) || app.ValueKind != JsonValueKind.Object)
                return (null, null);
            var sources = new List<AppSourceWithoutUrlView>();
            if (app.TryGetProperty("sourcesWithoutUrl", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object)
                        sources.Add(new AppSourceWithoutUrlView(Text(item, "title"), Text(item, "site"), Text(item, "list")));
            var total = Number(app, "citationsTotal");
            var withUrl = Number(app, "citationsWithUrl");
            var truncated = app.TryGetProperty(TruncatedMember, out var marker) && marker.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? marker.GetBoolean()
                : total - withUrl > sources.Count;
            return (new AppAnswerView(Text(app, "deviceId"), Text(app, "androidVersion"), Text(app, "appPackage"), Text(app, "appVersion"),
                State(app, "webSearch"), State(app, "deepThinking"),
                AppContractNames.TryParse<AppCitationsStatus>(Text(app, "citationsStatus"), out var status) ? status : AppCitationsStatus.NotDeclared,
                Text(app, "citationsIssue"), total, withUrl, truncated, Text(app, "screenshotSha256"), Number(app, "promptRuleVersion"),
                app.TryGetProperty("citationsPartial", out var partial) && partial.ValueKind == JsonValueKind.True), sources);
        }
        catch (JsonException) { return (null, null); }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;

    private static AppVisibleState State(JsonElement element, string name)
        => AppContractNames.TryParse<AppVisibleState>(Text(element, name), out var state) ? state : AppVisibleState.Unknown;
}
