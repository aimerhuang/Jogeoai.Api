using System.Reflection;
using System.Text;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 三种文章类型使用的 skill 原文（<c>ArticleSkills/</c> 下按策略键存放，随程序集嵌入，逐字不改）。
/// 来自 yao-geo-skills（MIT，见同目录 LICENSE.txt）；升级 skill 时整份替换文件。
/// </summary>
internal static class ArticleSkills
{
    private static readonly Dictionary<string, string> Texts = ArticleWritingRules.StudioStrategies.ToDictionary(strategy => strategy, Load, StringComparer.Ordinal);

    /// <summary>skill 全文：SKILL.md 在前，后面是它要求必读的参考文件，每份前面标出文件名。</summary>
    /// <param name="strategy">文章类型的策略键。</param>
    internal static string For(string strategy) => Texts[strategy];

    private static string Load(string strategy)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var prefix = $"ArticleSkills/{strategy}/";
        var names = assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(name => name.EndsWith("/SKILL.md", StringComparison.Ordinal) ? 0 : 1).ThenBy(name => name, StringComparer.Ordinal).ToArray();
        if (names.Length == 0) throw new InvalidOperationException($"No skill text is embedded for {strategy}.");
        var builder = new StringBuilder();
        foreach (var name in names)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!, Encoding.UTF8);
            builder.Append("===== ").Append(name[prefix.Length..]).Append(" =====\n").Append(reader.ReadToEnd().Trim()).Append("\n\n");
        }
        return builder.ToString();
    }
}
