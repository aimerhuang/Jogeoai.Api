using System.Diagnostics;
using Jogeoai.Infrastructure.SiteCheck;

namespace Jogeoai.Tests;

public sealed class SiteCheckRobotsTests
{
    [Theory]
    // No rule at all, an empty group, and the fallback to "*".
    [InlineData("", "GPTBot", "/", true)]
    [InlineData("User-agent: *\nDisallow: /", "GPTBot", "/", false)]
    [InlineData("User-agent: *\nDisallow: /\n\nUser-agent: gptbot\nDisallow:", "GPTBot", "/", true)]
    [InlineData("User-agent: Other\nDisallow: /", "GPTBot", "/", true)]
    // Names: any case, a version number, several names for one group, and a longer name is another crawler.
    [InlineData("user-AGENT: GPTBOT/1.1\ndisallow: /", "GPTBot", "/", false)]
    [InlineData("User-agent: ClaudeBot\nUser-agent: GPTBot\nDisallow: /", "GPTBot", "/", false)]
    [InlineData("User-agent: Googlebot-News\nDisallow: /", "Googlebot", "/", true)]
    // Two groups with the same name are one.
    [InlineData("User-agent: GPTBot\nDisallow: /a\n\nUser-agent: GPTBot\nDisallow: /b", "GPTBot", "/a", false)]
    // A sitemap or an unknown line does not end the list of names.
    [InlineData("User-agent: GPTBot\nSitemap: https://a.test/s.xml\nCrawl-delay: 3\nUser-agent: ClaudeBot\nDisallow: /", "GPTBot", "/", false)]
    // The longest match wins, and "allow" wins a tie.
    [InlineData("User-agent: *\nDisallow: /\nAllow: /zh/", "GPTBot", "/zh/index.html", true)]
    [InlineData("User-agent: *\nAllow: /\nDisallow: /", "GPTBot", "/", true)]
    [InlineData("User-agent: *\nDisallow: /\nAllow: /", "GPTBot", "/", true)]
    // Wildcards and the end anchor.
    [InlineData("User-agent: *\nDisallow: /*.php$", "GPTBot", "/a/b.php", false)]
    [InlineData("User-agent: *\nDisallow: /*.php$", "GPTBot", "/a/b.php?x=1", true)]
    [InlineData("User-agent: *\nDisallow: *", "GPTBot", "/", false)]
    [InlineData("User-agent: *\nDisallow: /$", "GPTBot", "/", false)]
    [InlineData("User-agent: *\nDisallow: /$", "GPTBot", "/about", true)]
    [InlineData("User-agent: *\nDisallow: /a*b*a$", "GPTBot", "/aba", false)]
    [InlineData("User-agent: *\nDisallow: /ab*ba$", "GPTBot", "/aba", true)]
    // Comments, BOM, Windows line ends, rules before any name, and both spellings of a path.
    [InlineData("\uFEFFUser-agent: * # all\r\nDisallow: / # nothing\r\n", "GPTBot", "/", false)]
    [InlineData("Disallow: /\nUser-agent: *\nDisallow: /x", "GPTBot", "/", true)]
    [InlineData("User-agent: *\nDisallow: /关于", "GPTBot", "/%e5%85%b3%E4%BA%8E", false)]
    [InlineData("User-agent: *\nDisallow: /%61bc", "GPTBot", "/abc", false)]
    public void Decides(string text, string agent, string path, bool allowed) => Assert.Equal(allowed, RobotsTxt.Parse(text).IsAllowed(agent, path));

    [Fact]
    public void KeepsSitemapsWithoutBreakingTheAddress()
        => Assert.Equal(["https://a.test/s.xml", "/b.xml"], RobotsTxt.Parse("Sitemap: https://a.test/s.xml\nsitemap:/b.xml").Sitemaps);

    [Fact]
    public void ManyMadeUpNamesTakeNoMemory()
    {
        var names = string.Join('\n', Enumerable.Range(0, 12_000).Select(index => $"user-agent:a{index}"));
        var text = names + "\nuser-agent:GPTBot\n" + string.Join('\n', Enumerable.Repeat("disallow:/x", 25_000));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(RobotsTxt.Parse(text).IsAllowed("GPTBot", "/x"));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 40_000_000);
    }

    [Fact]
    public void AHostileFileStaysFast()
    {
        var rule = "Disallow: /" + string.Concat(Enumerable.Repeat("*aaaaaaab", 30));
        var text = "User-agent: *\n" + string.Join('\n', Enumerable.Repeat(rule, 3_000));
        var watch = Stopwatch.StartNew();
        var robots = RobotsTxt.Parse(text);
        foreach (var crawler in AiCrawlers.All) robots.IsAllowed(crawler.Name, "/" + new string('a', 900));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }
}
