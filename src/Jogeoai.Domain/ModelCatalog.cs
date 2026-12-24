using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>采集模型的分组。</summary>
public enum ModelGroup
{
    /// <summary>国内模型。</summary>
    [JsonStringEnumMemberName("domestic")]
    Domestic,

    /// <summary>国际模型（经 Cloro 接入，共享接口地址与 key 池）。</summary>
    [JsonStringEnumMemberName("international")]
    International,
}

/// <summary>一个采集模型：引擎代码在 API、网页与 App 渠道中一致。</summary>
/// <param name="Engine">引擎代码（小写），与 site_targets.engine / visibility_checks.engine 相同。</param>
/// <param name="DisplayName">中文显示名称。</param>
/// <param name="Group">分组：国内或国际。</param>
/// <param name="Order">全局展示顺序（从 1 开始，国内在前）。</param>
public sealed record ModelCatalogEntry(string Engine, string DisplayName, ModelGroup Group, int Order);

/// <summary>
/// 全系统的采集模型目录：国内 7 个、国际 6 个，共 13 个模型。可见性开关（迁移 057 model_visibility）按这里的引擎代码逐个控制，
/// 一个开关同时作用于该模型的 API、网页与 App 全部渠道。研究模型（通用模型、文章模型）不在此列。
/// </summary>
public static class ModelCatalog
{
    /// <summary>全部模型，按 <see cref="ModelCatalogEntry.Order"/> 排列。</summary>
    public static IReadOnlyList<ModelCatalogEntry> All { get; } =
    [
        new("doubao", "豆包", ModelGroup.Domestic, 1),
        new("deepseek", "DeepSeek", ModelGroup.Domestic, 2),
        new("qwen", "千问", ModelGroup.Domestic, 3),
        new("zhipu_qingyan", "智谱清言", ModelGroup.Domestic, 4),
        new("kimi", "Kimi", ModelGroup.Domestic, 5),
        new("tencent_yuanbao", "腾讯元宝", ModelGroup.Domestic, 6),
        new("ernie", "文心一言", ModelGroup.Domestic, 7),
        new("chatgpt", "ChatGPT", ModelGroup.International, 8),
        new("perplexity", "Perplexity", ModelGroup.International, 9),
        new("copilot", "Copilot", ModelGroup.International, 10),
        new("gemini", "Gemini", ModelGroup.International, 11),
        new("google-ai-mode", "Google AI Mode", ModelGroup.International, 12),
        new("google-ai-overview", "Google AI Overview", ModelGroup.International, 13),
    ];

    /// <summary>规范化引擎代码：去首尾空白并转小写；空白返回空串。</summary>
    /// <param name="engine">引擎代码。</param>
    public static string Normalize(string? engine) => engine?.Trim().ToLowerInvariant() ?? "";

    /// <summary>按引擎代码查找模型（忽略首尾空白与大小写）；不是目录中的模型时返回空值。</summary>
    /// <param name="engine">引擎代码。</param>
    public static ModelCatalogEntry? TryGet(string? engine)
    {
        var normalized = Normalize(engine);
        if (normalized.Length == 0) return null;
        foreach (var entry in All)
            if (string.Equals(entry.Engine, normalized, StringComparison.Ordinal)) return entry;
        return null;
    }
}
