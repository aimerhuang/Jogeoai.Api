namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>检测用的爬虫名单。依据与核对日期见 Trellis 12-28-homepage-site-readability-check 的 research/ai-crawlers.md。</summary>
internal static class AiCrawlers
{
    /// <summary>搜索和问答：被拦会影响内容出现在回答里，计入结果。</summary>
    internal const string Search = "search";
    /// <summary>模型训练：拦截是网站自己的选择，只说明。</summary>
    internal const string Training = "training";
    /// <summary>名称没有官方说明，仅供参考。</summary>
    internal const string Reference = "reference";

    internal static IReadOnlyList<(string Name, string Vendor, string Purpose)> All { get; } =
    [
        ("Baiduspider", "百度", Search),
        // No page of ByteDance documents it; third-party lists agree on the name.
        ("Bytespider", "字节跳动", Search),
        ("Googlebot", "Google", Search),
        ("OAI-SearchBot", "ChatGPT", Search),
        ("Claude-SearchBot", "Claude", Search),
        ("PerplexityBot", "Perplexity", Search),
        ("GPTBot", "OpenAI", Training),
        ("ClaudeBot", "Anthropic", Training),
        ("Google-Extended", "Google", Training),
        ("DeepSeekBot", "DeepSeek", Reference),
        ("Kimibot", "Kimi", Reference),
        ("ChatGLM-Spider", "智谱", Reference),
    ];
}
