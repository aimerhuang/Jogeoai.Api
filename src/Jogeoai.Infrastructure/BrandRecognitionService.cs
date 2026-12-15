using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>联网搜索并读取品牌资料后执行一次有界识别；没有任何品牌、任务或积分写入。</summary>
public sealed class BrandRecognitionService(IResearchStore settings, IArticleSourceReader reader,
    IBrandSearchProvider search, IBrandRecognitionProvider provider) : IBrandRecognitionService
{
    internal const int MaxSourceCharacters = 60_000;

    /// <inheritdoc />
    public async Task<BrandRecognitionView> RecognizeAsync(BrandRecognitionRequest request,
        CancellationToken cancellationToken = default)
    {
        var description = request.Description?.Trim();
        var url = request.Url?.Trim();
        var name = request.Name?.Trim();
        var aliases = (request.Aliases ?? []).Select(alias => alias?.Trim()).OfType<string>()
            .Where(alias => alias.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (description?.Length > 4000 || url?.Length > 2000 || name?.Length > 200
            || request.Aliases?.Count > 20 || aliases.Any(alias => alias.Length > 200)
            || string.IsNullOrEmpty(description) && string.IsNullOrEmpty(url) && string.IsNullOrEmpty(name))
            throw new CollectorStoreException("INVALID_BRAND_RECOGNITION_REQUEST", "请填写品牌名称（最多 200 字）、品牌介绍（最多 4000 字）或公开网页网址（最多 2000 字）。", 400);
        if (!string.IsNullOrEmpty(url))
        {
            try { url = ArticleSourceReader.NormalizeFetchUrl(url); }
            catch (CollectorStoreException)
            { throw new CollectorStoreException("INVALID_BRAND_RECOGNITION_REQUEST", "资料网址必须是有效的公开 HTTP(S) 地址。", 400); }
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            var configuration = await settings.GetProviderConfigurationAsync(LunaBrandRecognitionProvider.ProviderName, budget.Token);
            if (configuration is null)
                throw new CollectorStoreException("BRAND_RECOGNITION_NOT_CONFIGURED", "Luna 品牌识别尚未配置，可手动填写品牌资料。", 503);
            var searching = string.IsNullOrEmpty(name) && string.IsNullOrEmpty(url)
                ? Task.FromResult<BrandSearchResult?>(null)
                : SearchAsync(new(NullIfEmpty(name), aliases, NullIfEmpty(url)), configuration, budget.Token);
            var reading = string.IsNullOrEmpty(url) ? Task.FromResult(new PageRead(null, null)) : ReadWithAlternateHostAsync(url, budget.Token);
            await Task.WhenAll(searching, reading);
            var found = await searching;
            var (page, readFailure) = await reading;
            var warnings = new List<string>();
            if (found?.Warning is { } searchWarning) warnings.Add(searchWarning);
            // URL 本身只是抓取位置，不加入可作为官网依据的资料正文。
            if (!string.IsNullOrEmpty(url) && page is null)
                warnings.Add(readFailure is null ? "资料网页未能读取，已使用其他资料识别。" : $"资料网页未能读取（{readFailure}），已使用其他资料识别。");
            if (string.IsNullOrEmpty(description) && found?.Summary is null && page is null)
                throw new CollectorStoreException("BRAND_SOURCE_UNAVAILABLE", "未能搜索或读取到品牌资料，请粘贴介绍文字或手动填写。", 422);
            var source = Assemble(name, aliases, description, found?.Summary, page);
            var truncated = source.Length > MaxSourceCharacters;
            var view = await provider.RecognizeAsync(truncated ? source[..MaxSourceCharacters] : source,
                truncated, configuration, budget.Token);
            var viewWarnings = view.Warnings.AsEnumerable();
            // 提取调用没能给出有依据的介绍时，联网搜索摘要本身就是按「品牌介绍」要求写的一段搜索结果，可作为待核对的建议。
            if (view.Description is null && SummaryAsDescription(found?.Summary) is { } fallback)
            {
                view = view with { Description = fallback };
                viewWarnings = viewWarnings.Where(warning => warning != NoDescriptionWarning).Append(SummaryDescriptionWarning);
            }
            return view with
            {
                Warnings = warnings.Concat(viewWarnings).Distinct(StringComparer.Ordinal).ToArray(),
                Sources = found?.Sources ?? [],
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new CollectorStoreException("BRAND_RECOGNITION_TIMEOUT", "品牌识别超时，请重试或手动填写。", 504); }
    }

    private async Task<BrandSearchResult?> SearchAsync(BrandSearchQuery query, ResearchProviderConfiguration configuration,
        CancellationToken cancellationToken) => await search.SearchAsync(query, configuration, cancellationToken);

    internal const string NoDescriptionWarning = "资料不足以形成品牌介绍，请补充业务信息。";
    internal const string SummaryDescriptionWarning = "品牌介绍取自联网搜索摘要，请核对后再创建。";
    private static readonly string[] NotFoundMarkers = ["未找到", "没有找到", "未能找到", "无法找到", "无法确认", "没有可靠", "未检索到"];
    private static readonly System.Text.RegularExpressions.Regex OfficialSiteClause = new(
        @"[，,；;。]?\s*官网[:：]\s*[^\s，,；;。]+[。]?\s*$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, RegexTimeouts.MatchTimeout);

    /// <summary>
    /// 把搜索摘要整理成介绍建议：去掉末尾「官网：域名」，表示没找到可靠资料的摘要不用；
    /// 至少 60 字，超过 2000 字时在最后一个句号处截断。不满足时返回 null。
    /// </summary>
    internal static string? SummaryAsDescription(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || NotFoundMarkers.Any(marker => summary.Contains(marker, StringComparison.Ordinal)))
            return null;
        string text;
        try { text = OfficialSiteClause.Replace(summary.Trim(), "").Trim(); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return null; }
        if (text.Length > 0 && !text.EndsWith('。')) text += "。";
        if (text.Length > 2000)
        {
            var cut = text.LastIndexOf('。', 1999);
            text = cut >= 59 ? text[..(cut + 1)] : text[..2000];
        }
        return text.Length >= 60 ? text : null;
    }

    /// <summary>网页正文，或读取失败时可展示给用户的原因（来自读取器的中文提示，不含原始响应）。</summary>
    private sealed record PageRead(string? Body, string? Failure);

    /// <summary>
    /// 先读用户填写的主机；只有连接类失败（无法连接、TLS、DNS、超时、非成功状态）才再试另一种 www 形式。
    /// 两次都经同一读取器与地址策略；站点拒绝、内网地址或地址不合法时不换主机，也不伪装浏览器请求头。
    /// </summary>
    private async Task<PageRead> ReadWithAlternateHostAsync(string url, CancellationToken cancellationToken)
    {
        var (first, code) = await ReadAsync(url, cancellationToken);
        if (first.Body is not null || code is not ("SOURCE_UNREADABLE" or "SOURCE_TIMEOUT" or "SOURCE_DNS_FAILED")
            || AlternateHostUrl(url) is not { } alternate) return first;
        var (second, _) = await ReadAsync(alternate, cancellationToken);
        return second.Body is not null ? second : second with { Failure = second.Failure ?? first.Failure };
    }

    private async Task<(PageRead Page, string? Code)> ReadAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var page = await reader.ReadAsync(url, cancellationToken);
            if (page.ReadStatus == "ready" && !string.IsNullOrWhiteSpace(page.BodyMarkdown)) return (new(page.BodyMarkdown, null), null);
            var reason = page.ErrorMessage?.Trim().TrimEnd('。');
            return (new(null, string.IsNullOrEmpty(reason) ? null : reason), page.ErrorCode ?? "SOURCE_EMPTY");
        }
        catch (Exception error) when (error is CollectorStoreException or HttpRequestException or IOException)
        { return (new(null, null), null); }
    }

    /// <summary>有 <c>www.</c> 时去掉、没有时加上；IP、单段主机或去掉后只剩一段的主机没有另一种形式。</summary>
    internal static string? AlternateHostUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns) return null;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var hasWww = host.StartsWith("www.", StringComparison.Ordinal);
        var bare = hasWww ? host[4..] : host;
        if (!bare.Contains('.', StringComparison.Ordinal)) return null;
        return new UriBuilder(uri) { Host = hasWww ? bare : "www." + bare }.Uri.AbsoluteUri;
    }

    /// <summary>只有用户介绍时原样识别；有搜索或网页资料时按来源分段，段标题不含「官网」，避免成为官网摘录。</summary>
    private static string Assemble(string? name, IReadOnlyList<string> aliases, string? description, string? summary, string? page)
    {
        var user = string.Join('\n', new[]
        {
            string.IsNullOrEmpty(name) ? null : $"品牌名称：{name}",
            aliases.Count == 0 ? null : $"品牌别名：{string.Join('、', aliases)}",
            NullIfEmpty(description),
        }.OfType<string>());
        if (summary is null && page is null) return user;
        return string.Join("\n\n", new[]
        {
            user.Length == 0 ? null : "【用户填写】\n" + user,
            summary is null ? null : "【联网搜索摘要】\n" + summary,
            page is null ? null : "【网页正文】\n" + page,
        }.OfType<string>());
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
