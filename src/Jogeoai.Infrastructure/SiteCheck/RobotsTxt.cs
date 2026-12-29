using System.Globalization;
using System.Text;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>robots.txt 的解析与判断（RFC 9309）：同名组合并，没有对应组时用 <c>*</c> 组，最长匹配优先、等长时 Allow 优先。</summary>
internal sealed class RobotsTxt
{
    // The RFC asks for at least 500 KiB. A rule longer than a real path only costs time.
    internal const int MaxLength = 512 * 1024;
    private const int MaxRuleLength = 300;

    // Rules of any other crawler are dropped while reading: a file full of made-up names must not take up memory for each of them.
    private static readonly HashSet<string> Known = new(AiCrawlers.All.Select(crawler => crawler.Name).Append(SiteCheckFetcher.AgentToken).Append("*"), StringComparer.OrdinalIgnoreCase);

    private sealed record Rule(bool Allow, string Path);

    private readonly Dictionary<string, List<Rule>> groups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>文件里声明的网站地图，按出现次序。</summary>
    internal IReadOnlyList<string> Sitemaps { get; private init; } = [];

    /// <summary>没有任何规则：全部允许。</summary>
    internal static RobotsTxt Empty { get; } = new();

    internal static RobotsTxt Parse(string text)
    {
        var sitemaps = new List<string>();
        var result = new RobotsTxt { Sitemaps = sitemaps };
        var agents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rulesSeen = false;
        foreach (var raw in text.AsSpan(0, Math.Min(text.Length, MaxLength)).TrimStart('\uFEFF').EnumerateLines())
        {
            var line = raw;
            if (line.IndexOf('#') is >= 0 and var comment) line = line[..comment];
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
            {
                if (rulesSeen) agents.Clear();
                rulesSeen = false;
                if (Token(value) is not { Length: > 0 } agent || !Known.Contains(agent)) continue;
                agents.Add(agent);
                // A group without rules still counts: it allows everything and keeps the "*" group from applying.
                if (!result.groups.ContainsKey(agent)) result.groups[agent] = [];
            }
            else if (key.Equals("sitemap", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length is > 0 and <= 2_000 && sitemaps.Count < 20) sitemaps.Add(value.ToString());
            }
            else
            {
                var allow = key.Equals("allow", StringComparison.OrdinalIgnoreCase);
                if (!allow && !key.Equals("disallow", StringComparison.OrdinalIgnoreCase)) continue;
                rulesSeen = true;
                if (agents.Count == 0 || value.Length is 0 or > MaxRuleLength || value[0] is not ('/' or '*')) continue;
                var rule = new Rule(allow, NormalizePath(value.ToString()));
                foreach (var agent in agents) result.groups[agent].Add(rule);
            }
        }
        return result;
    }

    /// <summary>判断某个爬虫能否访问一个路径。</summary>
    /// <param name="agent">爬虫名称，不含版本号。</param>
    /// <param name="pathAndQuery">以 / 开头的路径，可带查询参数。</param>
    internal bool IsAllowed(string agent, string pathAndQuery)
    {
        if (!groups.TryGetValue(agent, out var rules) && !groups.TryGetValue("*", out rules)) return true;
        var path = NormalizePath(pathAndQuery);
        var (length, allowed) = (-1, true);
        foreach (var rule in rules)
        {
            if (rule.Path.Length < length || rule.Path.Length == length && (allowed || !rule.Allow)) continue;
            if (Matches(rule.Path, path)) (length, allowed) = (rule.Path.Length, rule.Allow);
        }
        return allowed;
    }

    // "Googlebot/2.1" names the same crawler as "Googlebot".
    private static string Token(ReadOnlySpan<char> value)
    {
        if (value.StartsWith("*")) return "*";
        var length = 0;
        while (length < value.Length && (char.IsAsciiLetterOrDigit(value[length]) || value[length] is '-' or '_')) length++;
        return length > 100 ? string.Empty : value[..length].ToString();
    }

    // The leftmost place for every part between two "*" is always the best one, so nothing has to be tried twice.
    private static bool Matches(string pattern, string path)
    {
        var anchored = pattern.EndsWith('$');
        var parts = (anchored ? pattern[..^1] : pattern).Split('*');
        if (!path.StartsWith(parts[0], StringComparison.Ordinal)) return false;
        var position = parts[0].Length;
        if (parts.Length == 1) return !anchored || position == path.Length;
        for (var index = 1; index < parts.Length - 1; index++)
        {
            if (parts[index].Length == 0) continue;
            var found = path.IndexOf(parts[index], position, StringComparison.Ordinal);
            if (found < 0) return false;
            position = found + parts[index].Length;
        }
        var last = parts[^1];
        if (anchored) return path.Length - position >= last.Length && path.EndsWith(last, StringComparison.Ordinal);
        return path.IndexOf(last, position, StringComparison.Ordinal) >= 0;
    }

    // Both sides in one spelling: encoded letters are decoded, everything outside ASCII is encoded.
    private static string NormalizePath(string value)
    {
        var result = new StringBuilder(value.Length);
        var bytes = Encoding.UTF8.GetBytes(value);
        for (var index = 0; index < bytes.Length; index++)
        {
            var current = bytes[index];
            if (current == '%' && index + 2 < bytes.Length && char.IsAsciiHexDigit((char)bytes[index + 1]) && char.IsAsciiHexDigit((char)bytes[index + 2]))
            {
                var decoded = (char)int.Parse([(char)bytes[index + 1], (char)bytes[index + 2]], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (char.IsAsciiLetterOrDigit(decoded) || decoded is '-' or '.' or '_' or '~') result.Append(decoded);
                else result.Append('%').Append(char.ToUpperInvariant((char)bytes[index + 1])).Append(char.ToUpperInvariant((char)bytes[index + 2]));
                index += 2;
            }
            else if (current < 0x80) result.Append((char)current);
            else result.Append('%').Append(current.ToString("X2", CultureInfo.InvariantCulture));
        }
        return result.ToString();
    }
}
