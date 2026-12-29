using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>读取一个文件的结论。</summary>
internal enum SiteFetchOutcome
{
    /// <summary>得到了最终响应，状态码可能是错误。</summary>
    Response,
    /// <summary>域名没有解析到公网地址。</summary>
    NotPublic,
    /// <summary>跳转去了不允许访问的地址：IP、内网名称、非默认端口、过长，或已离开所要求的网站。</summary>
    BadRedirect,
    /// <summary>连接或传输失败。</summary>
    Failed,
    /// <summary>超时。</summary>
    TimedOut,
    /// <summary>跳转次数过多。</summary>
    TooManyRedirects,
}

/// <summary>读取结果；只有 <see cref="SiteFetchOutcome.Response"/> 带状态码与内容。</summary>
internal sealed record SiteFetchResult(SiteFetchOutcome Outcome, Uri Url, int Status = 0, string? ContentType = null, string Text = "", bool GZip = false, IReadOnlyCollection<string>? NoIndex = null, bool Truncated = false)
{
    internal bool Ok => Outcome == SiteFetchOutcome.Response && Status is >= 200 and < 300;

    /// <summary>内容是网页。有的网站对不存在的 robots.txt 也返回 200 和一个网页。</summary>
    internal bool IsHtml => ContentType is "text/html" or "application/xhtml+xml" && !LooksPlain || StartsWithMarkup;

    private bool LooksPlain => !Text.AsSpan().TrimStart(" \t\r\n\uFEFF").StartsWith("<");
    private bool StartsWithMarkup => Text.AsSpan().TrimStart(" \t\r\n\uFEFF") is var start
        && (start.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) || start.StartsWith("<html", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 读取公开网页：地址每一跳都重新校验，连接时由命名客户端 <see cref="SiteCheckService.ClientName"/> 再校验一次；限制时长、大小和跳转次数。
/// </summary>
internal sealed class SiteCheckFetcher(IHttpClientFactory clients, Func<string, CancellationToken, Task<string?>> validateHost, TimeSpan timeout)
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int MaxPrefix = 64 * 1024;
    private const int MaxRedirects = 5;
    private const string UserAgent = "Mozilla/5.0 (compatible; JogeoaiSiteCheck/1.0)";
    /// <summary>对方 robots.txt 里用来识别本程序的名称。</summary>
    internal const string AgentToken = "JogeoaiSiteCheck";

    /// <summary>规范化访客填写的地址；无效时为空。没有写协议时按 https，另由调用方决定是否再试 http。</summary>
    internal static Uri? Normalize(string? input, out bool assumedHttps)
    {
        var text = input?.Trim() ?? string.Empty;
        // "://" may also be part of a query string.
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        assumedHttps = scheme < 0 || text.AsSpan(0, scheme).IndexOfAny('/', '?', '#') >= 0;
        if (text.Length is 0 or > 500) return null;
        try
        {
            if (!Uri.TryCreate(assumedHttps ? "https://" + text : text, UriKind.Absolute, out var url)) return null;
            if (assumedHttps && url.Port == 80) (url, assumedHttps) = (new UriBuilder(url) { Scheme = "http", Port = 80 }.Uri, false);
            return IsAllowed(url) ? Clean(url) : null;
        }
        // A host made of invisible characters passes TryCreate and throws only when its name is read.
        catch (UriFormatException) { return null; }
    }

    private static Uri Clean(Uri url) => new UriBuilder(url) { Host = url.IdnHost.TrimEnd('.').ToLowerInvariant(), Fragment = string.Empty }.Uri;

    // Public DNS names on the default ports only; an address written as numbers is never a brand's website.
    private static bool IsAllowed(Uri url) => url.Scheme is "http" or "https" && url.IsDefaultPort && url.UserInfo.Length == 0
        && url.AbsoluteUri.Length <= 1_000 && ArticleSourceReader.IsPublicDnsHostName(url.AbsoluteUri);

    /// <summary>读取一个文件，不抛出网络错误；只有 <paramref name="cancellationToken"/> 取消且属于调用方放弃时才抛出。</summary>
    /// <param name="url">已规范化的地址。</param>
    /// <param name="maximum">最多保留的字节数，超出部分截断。</param>
    /// <param name="cancellationToken">整次检测的时限。</param>
    /// <param name="stayOn">只接受这个网站上的地址（不计 www.）；为空时可以跳到任何公开网站。</param>
    internal async Task<SiteFetchResult> GetAsync(Uri url, int maximum, CancellationToken cancellationToken, Uri? stayOn = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var current = url;
        // Some sites only stop redirecting once their cookie comes back. Kept for this one file, never shared between checks.
        var cookies = new CookieContainer();
        try
        {
            using var client = clients.CreateClient(SiteCheckService.ClientName);
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsAllowed(current) || stayOn is not null && SiteCheckLinks.Host(current) != SiteCheckLinks.Host(stayOn)) return new(SiteFetchOutcome.BadRedirect, current);
                if (await validateHost(current.AbsoluteUri, limit.Token).WaitAsync(limit.Token) is not null) return new(SiteFetchOutcome.NotPublic, current);
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.UserAgent.ParseAdd(UserAgent);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
                request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.6");
                if (cookies.GetCookieHeader(current) is { Length: > 0 and <= 8_192 } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    if (!Uri.TryCreate(current, location, out var next)) return new(SiteFetchOutcome.Response, current, status);
                    if (response.Headers.TryGetValues("Set-Cookie", out var received)) foreach (var value in received.Take(20)) Keep(cookies, current, value);
                    current = IsAllowed(next) ? Clean(next) : next;
                    continue;
                }
                var type = response.Content.Headers.ContentType;
                var bytes = status is >= 200 and < 300 ? await ReadAsync(response.Content, maximum, limit.Token) : [];
                return new(SiteFetchOutcome.Response, current, status, type?.MediaType?.ToLowerInvariant(), Decode(bytes, type?.CharSet),
                    bytes is [0x1F, 0x8B, ..], response.Headers.TryGetValues("X-Robots-Tag", out var tags) ? tags.SelectMany(SiteCheckPage.NoIndexFor).ToArray() : null, bytes.Length >= maximum);
            }
            return new(SiteFetchOutcome.TooManyRedirects, current);
        }
        catch (OperationCanceledException) { return new(SiteFetchOutcome.TimedOut, current); }
        // InvalidOperationException / UriFormatException: an address the client itself refuses to send.
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or UriFormatException or InvalidDataException)
        { return new(SiteFetchOutcome.Failed, current); }
    }

    private static void Keep(CookieContainer cookies, Uri url, string value)
    {
        try { cookies.SetCookies(url, value); }
        catch (CookieException) { }
    }

    // UTF-7 is refused by .NET with an exception of its own.
    private static string Decode(byte[] bytes, string? charset)
    {
        try { return ArticleSourceReader.DecodeBody(bytes, charset); }
        catch (NotSupportedException) { return Encoding.UTF8.GetString(bytes); }
    }

    private static async Task<byte[]> ReadAsync(HttpContent content, int maximum, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var result = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (result.Length < maximum)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maximum - result.Length)), cancellationToken);
                if (read == 0) break;
                result.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return result.ToArray();
    }
}
