using System.Net;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Infrastructure.SiteCheck;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

/// <summary>整条检测链路：网站由替身响应，不访问外网。</summary>
public sealed class SiteCheckServiceTests
{
    private static readonly string Long = string.Concat(Enumerable.Repeat("小禾做实木书桌，", 40));

    private static readonly string GoodHome = $"""
        <html><head><title>小禾家具 - 实木书桌定制</title><meta name="description" content="小禾家具为家庭和工作室定制实木书桌，支持上门测量与安装。">
        <script type="application/ld+json">{"{"}"@type":"Organization"{"}"}</script></head><body><nav><a href="/about">关于我们</a><a href="/products/">产品中心</a>
        <a href="/faq">常见问题</a><a href="/contact">联系我们</a><a href="/privacy">隐私政策</a></nav>
        <h1>实木书桌定制</h1><p>{Long}</p><h2>为什么选小禾</h2><h2>客户案例</h2></body></html>
        """;

    private static Site Good() => new Site()
        .Page("https://www.xiaohe.test/", GoodHome).File("https://www.xiaohe.test/robots.txt", "User-agent: *\nDisallow: /admin\nSitemap: https://www.xiaohe.test/map.xml")
        .File("https://www.xiaohe.test/map.xml", "<?xml version=\"1.0\"?><urlset></urlset>", "application/xml").File("https://www.xiaohe.test/llms.txt", "# 小禾")
        .Page("https://www.xiaohe.test/about", $"<p>成立于 2010 年。{Long}公司</p>").Page("https://www.xiaohe.test/products/", $"<p>{Long}产品</p>")
        .Page("https://www.xiaohe.test/faq", $"<p>{Long}问答</p>").Page("https://www.xiaohe.test/contact", "<p>电话：400-820-8820</p>");

    [Fact]
    public async Task AGoodSitePassesEverything()
    {
        var site = Good();
        var result = await site.Service().CheckAsync("www.xiaohe.test", default);
        Assert.All(result.Items, item => Assert.True(item.Status == "pass" && item.Advice is null, $"{item.Key}: {item.Evidence}"));
        Assert.Equal((12, 0, 0, true, true), (result.Passed, result.Issues, result.Unread, result.Reachable, result.HasLlmsTxt));
        Assert.Equal(["home", "about", "faq", "contact", "product"], result.Pages.Select(page => page.Kind));
        Assert.Equal(12, result.Items.Select(item => item.Key).Distinct().Count());
        Assert.Equal(8, site.Requests.Count);
        Assert.DoesNotContain(site.Requests, url => url.Contains("privacy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEmptyShellFailsWithAdvice()
    {
        var result = await new Site().Page("https://a.test/", "<html><head><title>首页</title></head><body><div id=app></div><script src=x.js></script></body></html>")
            .Service().CheckAsync("a.test", default);
        // What the site lets in is fine; everything that needs content is not.
        Assert.Equal(["home_reachable", "crawler_rules", "indexable"], result.Items.Where(item => item.Status == "pass").Select(item => item.Key));
        Assert.All(result.Items.Where(item => item.Status == "issue"), item => Assert.False(string.IsNullOrWhiteSpace(item.Advice)));
        Assert.Equal((3, 9, 0), (result.Passed, result.Issues, result.Unread));
        Assert.Contains("可能由脚本生成", Item(result, "about").Evidence);
        Assert.Contains("「首页」", Item(result, "title_description").Evidence);
    }

    [Theory]
    [InlineData(403, "拒绝了访问（状态码 403）")]
    [InlineData(567, "返回了错误（状态码 567）")]
    [InlineData(404, "返回了错误（状态码 404）")]
    public async Task ARefusedHomepageLeavesTheRestUnread(int status, string reason)
    {
        var result = await Good().Status("https://www.xiaohe.test/", status).Service().CheckAsync("www.xiaohe.test", default);
        Assert.False(result.Reachable);
        Assert.Null(result.FinalUrl);
        var home = Item(result, "home_reachable");
        Assert.Equal("issue", home.Status);
        Assert.Contains("我们的检测程序", home.Evidence);
        Assert.Contains(reason, home.Evidence);
        // robots.txt and the sitemap were read all the same.
        Assert.Equal((2, 1, 9), (result.Passed, result.Issues, result.Unread));
        Assert.Equal("failed", Assert.Single(result.Pages).Status);
    }

    [Fact]
    public async Task NetworkFailuresAreExplained()
    {
        Assert.Contains("跳转次数过多", await Reason(new Site().Redirect("https://a.test/", "https://a.test/")));
        Assert.Contains("没有响应", await Reason(new Site().Hang("https://a.test/").Hang("http://a.test/")));
        Assert.Contains("连接失败", await Reason(new Site().Fail("https://a.test/").Fail("http://a.test/")));
        Assert.Contains("不是网页", await Reason(new Site().File("https://a.test/", "%PDF", "application/pdf")));
        Assert.Contains("是空的", await Reason(new Site().Page("https://a.test/", "  ")));

        static async Task<string> Reason(Site site)
        {
            var result = await site.Service().CheckAsync("a.test", default);
            Assert.False(result.Reachable);
            Assert.All(result.Items.Where(item => item.Group != "access"), item => Assert.Equal("unread", item.Status));
            return Item(result, "home_reachable").Evidence;
        }
    }

    [Theory]
    [InlineData("User-agent: GPTBot\nDisallow: /", "pass", "GPTBot 用于模型训练")]
    [InlineData("User-agent: OAI-SearchBot\nDisallow: /", "issue", "OAI-SearchBot")]
    [InlineData("User-agent: Baiduspider\nDisallow: /", "issue", "Baiduspider")]
    [InlineData("User-agent: DeepSeekBot\nDisallow: /", "pass", "允许搜索和问答类爬虫")]
    [InlineData("User-agent: *\nDisallow: /", "issue", "PerplexityBot")]
    public async Task OnlySearchCrawlersCount(string robots, string status, string evidence)
    {
        var result = await Good().File("https://www.xiaohe.test/robots.txt", robots).Service().CheckAsync("www.xiaohe.test", default);
        Assert.Equal(status, Item(result, "crawler_rules").Status);
        Assert.Contains(evidence, Item(result, "crawler_rules").Evidence);
        if (robots.Contains("DeepSeek", StringComparison.Ordinal)) Assert.False(result.Crawlers.Single(crawler => crawler.Name == "DeepSeekBot").Allowed);
    }

    [Fact]
    public async Task RobotsFailuresAreToldApart()
    {
        const string url = "https://www.xiaohe.test/robots.txt";
        Assert.Equal(("pass", true), await Rules(Good().Status(url, 404)));
        Assert.Equal(("pass", true), await Rules(Good().Page(url, "<!DOCTYPE html><html>User-agent: *\nDisallow: /</html>")));
        Assert.Equal(("issue", false), await Rules(Good().Status(url, 503)));
        Assert.Equal(("unread", null), await Rules(Good().Fail(url)));
        Assert.Equal(("unread", null), await Rules(Good().Status(url, 403)));

        static async Task<(string, bool?)> Rules(Site site)
        {
            var result = await site.Service().CheckAsync("www.xiaohe.test", default);
            return (Item(result, "crawler_rules").Status, result.Crawlers[0].Allowed);
        }
    }

    [Fact]
    public async Task InnerPagesRespectRobotsAndOtherHosts()
    {
        var site = Good().File("https://www.xiaohe.test/robots.txt", "User-agent: *\nDisallow: /about")
            .Page("https://www.xiaohe.test/", GoodHome.Replace("/products/", "https://shop.xiaohe.test/all", StringComparison.Ordinal)).Fail("https://www.xiaohe.test/faq");
        var result = await site.Service().CheckAsync("www.xiaohe.test", default);
        Assert.Equal(("unread", "unread", "unread"), (Item(result, "about").Status, Item(result, "product").Status, Item(result, "faq").Status));
        Assert.Equal(["skipped", "failed", "read", "skipped"], result.Pages.Skip(1).Select(page => page.Status));
        Assert.DoesNotContain(site.Requests, url => url.EndsWith("/about", StringComparison.Ordinal) || url.Contains("shop.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHomepageThatWasCutOffIsNotCalledIncomplete()
    {
        var result = await new Site().Page("https://a.test/", $"<p>{Long}</p><!--{new string('x', SiteCheckFetcher.MaxBytes)}--><a href=/about>关于我们</a>").Service().CheckAsync("a.test", default);
        Assert.Equal("pass", Item(result, "static_text").Status);
        Assert.All(result.Items.Where(item => item.Group == "content"), item => Assert.Equal("unread", item.Status));
    }

    [Theory]
    [InlineData("<a href=/us/account>My Products</a><a href=/us/ac>Air Conditioners Products</a>", "product", "/us/ac")]
    [InlineData("<a href=/xieyi>服务协议</a><a href=/fuwu>服务</a>", "product", "/fuwu")]
    [InlineData("<a href=/all>全部商品</a>", "product", "/all")]
    [InlineData("<a href=/x>Roundabout</a><a href=/y>About Haier</a>", "about", "/y")]
    [InlineData("<a href=/company/><img src=a.png></a>", "about", "/company/")]
    [InlineData("<a href=#about>关于我们</a><a href=/>关于我们</a><a href=/about.pdf>关于我们</a><a href='javascript:void(0)'>关于我们</a>", "about", null)]
    [InlineData("<a href=https://other.test/about>关于我们</a>", "about", null)]
    [InlineData("<a href=https://about.a.test/>关于我们</a><a href=https://a.test/jieshao>关于</a>", "about", "/jieshao")]
    public void PicksThePageAVisitorWouldOpen(string html, string kind, string? path)
        => Assert.Equal(path, SiteCheckLinks.Pick(SiteCheckPage.Read(html), new Uri("https://www.a.test/")).SingleOrDefault(target => target.Kind == kind)?.Url.AbsolutePath);

    [Fact]
    public async Task ASiteThatRefusesEverythingIsNotCalledIncomplete()
    {
        var site = new Site();
        foreach (var path in new[] { "", "robots.txt", "sitemap.xml", "llms.txt" }) site.Status("https://a.test/" + path, 403);
        var result = await site.Service().CheckAsync("a.test", default);
        Assert.Equal((0, 1, 11), (result.Passed, result.Issues, result.Unread));
        Assert.Null(result.HasLlmsTxt);
        Assert.All(result.Crawlers, crawler => Assert.Null(crawler.Allowed));
    }

    [Fact]
    public async Task UnknownRulesKeepUsOffTheInnerPages()
    {
        var site = Good().Hang("https://www.xiaohe.test/robots.txt");
        var result = await site.Service().CheckAsync("www.xiaohe.test", default);
        Assert.All(result.Pages.Skip(1), page => Assert.Equal("skipped", page.Status));
        Assert.DoesNotContain(site.Requests, url => url.EndsWith("/about", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnInnerPageThatLeavesTheSiteIsNotDownloaded()
    {
        var site = Good().Redirect("https://www.xiaohe.test/about", "https://elsewhere.test/big");
        var result = await site.Service().CheckAsync("www.xiaohe.test", default);
        Assert.Equal("failed", result.Pages.Single(page => page.Kind == "about").Status);
        Assert.DoesNotContain(site.Requests, url => url.Contains("elsewhere", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoIndexInTheHeaderOrTagIsAnIssue()
    {
        var header = await Good().Header("https://www.xiaohe.test/", "X-Robots-Tag", "googlebot: noindex").Service().CheckAsync("www.xiaohe.test", default);
        Assert.Equal("issue", Item(header, "indexable").Status);
        Assert.Contains("Googlebot", Item(header, "indexable").Evidence);
        var tag = await Good().Page("https://www.xiaohe.test/", GoodHome.Replace("<title>", "<meta name=robots content=noindex><title>", StringComparison.Ordinal)).Service().CheckAsync("www.xiaohe.test", default);
        Assert.Equal((11, 1, 0), (tag.Passed, tag.Issues, tag.Unread));
    }

    [Fact]
    public async Task OddCharsetsAndLinksAreNotErrors()
    {
        var home = GoodHome.Replace("<nav>", "<nav><a href='//\u200d'>关于我们</a><a href='//&#x200d;'>关于</a>", StringComparison.Ordinal);
        var site = Good().Page("https://www.xiaohe.test/", home).File("https://www.xiaohe.test/robots.txt", "<meta charset=utf-7>").Header("https://www.xiaohe.test/llms.txt", "charset", "utf-7");
        Assert.True((await site.Service().CheckAsync("www.xiaohe.test", default)).Reachable);
    }

    [Fact]
    public async Task CookiesHelpWithinOneFileAndGoNoFurther()
    {
        var site = Good().Redirect("https://a.test/", "https://a.test/").Header("https://a.test/", "Set-Cookie", "seen=1; Path=/");
        site.WithCookie("https://a.test/", GoodHome);
        var service = site.Service();
        Assert.True((await service.CheckAsync("a.test", default)).Reachable);
        await service.CheckAsync("www.xiaohe.test", default);
        Assert.Equal(["https://a.test/"], site.CookiesSentTo.Distinct());
    }

    [Fact]
    public async Task TheTotalLimitStillGivesWhatWasRead()
    {
        var site = Good().Hang("https://www.xiaohe.test/faq").Hang("https://www.xiaohe.test/map.xml");
        var result = await site.Service(options => options.TotalTimeoutSeconds = 1, fileSeconds: 30).CheckAsync("www.xiaohe.test", default);
        Assert.Equal(("unread", "unread", "pass"), (Item(result, "faq").Status, Item(result, "sitemap").Status, Item(result, "about").Status));
    }

    [Fact]
    public async Task ResultsExpireSoonerWhenTheSiteDidNotOpen()
    {
        var site = Good().Fail("https://down.test/").Fail("http://down.test/");
        var service = site.Service(cacheUnit: TimeSpan.FromMilliseconds(300));
        var (good, bad) = (await service.CheckAsync("www.xiaohe.test", default), await service.CheckAsync("down.test", default));
        await Task.Delay(600);
        Assert.Same(good, await service.CheckAsync("www.xiaohe.test", default));
        Assert.NotSame(bad, await service.CheckAsync("down.test", default));
    }

    [Theory]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("2002:7f00:1::")]
    [InlineData("2001:0:4136:e378::1")]
    [InlineData("::127.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("198.18.0.1")]
    public void AddressesThatMayLeadInsideAreRefused(string address) => Assert.False(SiteCheckService.IsAllowed(ArticleSourceAddressPolicy.PublicOnly, IPAddress.Parse(address)));

    [Fact]
    public async Task TheRealClientRefusesToConnectInsideAndKeepsNoCookies()
    {
        Assert.True(SiteCheckService.IsAllowed(ArticleSourceAddressPolicy.PublicOnly, IPAddress.Parse("2400:3200::1")));
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var handler = SiteCheckService.CreateHandler(ArticleSourceAddressPolicy.PublicOnly);
        Assert.False(handler.UseCookies || handler.UseProxy || handler.AllowAutoRedirect);
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task ReadsTheRulesOfTheAddressThatAnswers()
    {
        var site = Good().Redirect("https://xiaohe.test/", "https://www.xiaohe.test/").File("https://xiaohe.test/robots.txt", "User-agent: *\nDisallow: /");
        var result = await site.Service().CheckAsync("xiaohe.test", default);
        Assert.Equal("https://www.xiaohe.test/", result.FinalUrl);
        Assert.Equal(12, result.Passed);
    }

    [Fact]
    public async Task FallsBackToHttpOnlyWhenNoSchemeWasGiven()
    {
        var site = new Site().Fail("https://a.test/").Page("http://a.test/", GoodHome);
        var result = await site.Service().CheckAsync("a.test", default);
        Assert.True(result.Reachable);
        Assert.Contains("https 连不上", Item(result, "home_reachable").Evidence);
        Assert.False((await site.Service().CheckAsync("https://a.test", default)).Reachable);
        // Port 443 that never answers is the same case, and so is an address that names port 80.
        Assert.True((await new Site().Hang("https://a.test/").Page("http://a.test/", GoodHome).Service().CheckAsync("a.test", default)).Reachable);
        Assert.True((await new Site().Page("http://a.test/", GoodHome).Service().CheckAsync("a.test:80", default)).Reachable);
        Assert.True((await new Site().Page("https://a.test/?from=https://b.test", GoodHome).Service().CheckAsync("a.test/?from=https://b.test", default)).Reachable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("小禾家具")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("169.254.169.254/latest/meta-data")]
    [InlineData("metadata.google.internal")]
    [InlineData("https://a.test:8443/")]
    [InlineData("a.test:22")]
    [InlineData("ftp://a.test/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@a.test/")]
    [InlineData("\u200d")]
    [InlineData("\u200d.\u200d")]
    [InlineData("javascript:alert(1)")]
    public async Task RefusesAddressesThatAreNotPublicWebsites(string? url)
    {
        var site = new Site();
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => site.Service().CheckAsync(url, default));
        Assert.Equal(("INVALID_SITE_URL", 400), (error.Code, error.StatusCode));
        Assert.Empty(site.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("https://inside.test/")]
    [InlineData("https://b.test:8080/")]
    [InlineData("file:///etc/passwd")]
    public async Task NeverFollowsARedirectInside(string target)
    {
        var site = new Site().Redirect("https://a.test/", target).Private("inside.test");
        var result = await site.Service().CheckAsync("https://a.test", default);
        Assert.False(result.Reachable);
        Assert.All(site.Requests, url => Assert.StartsWith("https://a.test/", url));
    }

    [Fact]
    public async Task AnInternalNameLooksLikeAMissingOne()
    {
        var site = new Site().Private("inside.test").Missing("missing.test");
        var (inside, missing) = (await site.Service().CheckAsync("inside.test", default), await site.Service().CheckAsync("missing.test", default));
        Assert.Equal(inside.Items, missing.Items);
        Assert.Empty(site.Requests);
    }

    [Fact]
    public async Task ASitemapElsewhereIsCheckedToo()
    {
        var site = Good().Private("inside.test").File("https://www.xiaohe.test/robots.txt", "Sitemap: http://inside.test/map.xml");
        Assert.Equal("unread", Item(await site.Service().CheckAsync("www.xiaohe.test", default), "sitemap").Status);
        Assert.DoesNotContain(site.Requests, url => url.Contains("inside", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepeatedAndSimultaneousChecksAskTheSiteOnce()
    {
        var site = Good();
        var service = site.Service();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => service.CheckAsync("www.xiaohe.test", default)));
        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Same(results[0], await service.CheckAsync(" WWW.xiaohe.test/#top ", default));
        Assert.Equal(8, site.Requests.Count);
    }

    [Fact]
    public async Task TooManyAtOnceAreRefusedAndOneVisitorLeavingChangesNothing()
    {
        var site = Good().Gate("https://www.xiaohe.test/");
        var service = site.Service(options => options.MaxConcurrency = 1);
        using var leaving = new CancellationTokenSource();
        var first = service.CheckAsync("www.xiaohe.test", leaving.Token);
        var second = service.CheckAsync("www.xiaohe.test", default);
        await site.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => service.CheckAsync("other.test", default));
        Assert.Equal(("SITE_CHECK_BUSY", 429), (error.Code, error.StatusCode));
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        site.GateOpen.SetResult();
        Assert.Equal(12, (await second).Passed);
        // The place is free again.
        Assert.False((await service.CheckAsync("other.test", default)).Reachable);
    }

    [Fact]
    public async Task ClosedByDefaultAndLogsNoAddress()
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => Good().Service(options => options.Enabled = false).CheckAsync("www.xiaohe.test", default));
        Assert.Equal(("SITE_CHECK_DISABLED", 404), (error.Code, error.StatusCode));
        Assert.False(new SiteCheckOptions().Enabled);
        Assert.True(new SiteCheckOptions().IsValid());

        var site = Good();
        await site.Service().CheckAsync("www.xiaohe.test", default);
        Assert.Contains("passed=12", site.Log[0]);
        Assert.DoesNotContain(site.Log, line => line.Contains("xiaohe", StringComparison.Ordinal));
    }

    private static SiteCheckItem Item(SiteCheckResult result, string key) => result.Items.Single(item => item.Key == key);

    private sealed class Site : HttpMessageHandler, IHttpClientFactory, ILogger<SiteCheckService>
    {
        private readonly Dictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> answers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> withCookie = [];
        private readonly HashSet<string> privateHosts = [], missingHosts = [];
        internal List<string> Requests { get; } = [];
        internal List<string> Log { get; } = [];
        internal TaskCompletionSource GateReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource GateOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Site Page(string url, string html) => File(url, html, "text/html");
        internal Site File(string url, string text, string type = "text/plain") => Set(url, _ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) }));
        internal Site Status(string url, int status) => Set(url, _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        internal Site Redirect(string url, string target) => Set(url, _ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(target) } }));
        internal List<string> CookiesSentTo { get; } = [];
        internal Site WithCookie(string url, string html)
        {
            withCookie[url] = html;
            return this;
        }
        internal Site Header(string url, string name, string value)
        {
            var answer = answers.GetValueOrDefault(url) ?? (_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("x") }));
            return Set(url, async ct =>
            {
                var response = await answer(ct);
                if (name == "charset") response.Content.Headers.ContentType!.CharSet = value;
                else response.Headers.TryAddWithoutValidation(name, value);
                return response;
            });
        }
        internal Site Fail(string url) => Set(url, _ => throw new HttpRequestException("refused"));
        internal Site Hang(string url) => Set(url, async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; });
        internal Site Private(string host) { privateHosts.Add(host); return this; }
        internal Site Missing(string host) { missingHosts.Add(host); return this; }
        internal Site Gate(string url)
        {
            var answer = answers[url];
            return Set(url, async ct => { GateReached.TrySetResult(); await GateOpen.Task.WaitAsync(ct); return await answer(ct); });
        }

        private Site Set(string url, Func<CancellationToken, Task<HttpResponseMessage>> answer) { answers[url] = answer; return this; }

        internal SiteCheckService Service(Action<SiteCheckOptions>? configure = null, double fileSeconds = 1, TimeSpan? cacheUnit = null)
        {
            var options = new SiteCheckOptions { Enabled = true, AnalysisEnabled = false };
            configure?.Invoke(options);
            return new SiteCheckService(this, (url, _) => Task.FromResult(new Uri(url).Host is var host && privateHosts.Contains(host) ? "SOURCE_PRIVATE_HOST"
                : missingHosts.Contains(host) ? "SOURCE_DNS_FAILED" : null), options, this, fileTimeout: TimeSpan.FromSeconds(fileSeconds)) { SlotWait = TimeSpan.FromMilliseconds(100), CacheUnit = cacheUnit ?? TimeSpan.FromMinutes(1) };
        }

        public HttpClient CreateClient(string name) => name == SiteCheckService.ClientName ? new HttpClient(this, disposeHandler: false) : throw new InvalidOperationException(name);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requests) Requests.Add(url);
            if (request.Headers.Contains("Cookie"))
            {
                lock (Requests) CookiesSentTo.Add(url);
                if (withCookie.TryGetValue(url, out var html)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
            }
            return answers.TryGetValue(url, out var answer) ? answer(cancellationToken) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (Log) Log.Add(formatter(state, exception)); }
    }
}
