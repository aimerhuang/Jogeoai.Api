using System.Globalization;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>一个匹配词的两种写法。</summary>
/// <param name="Display">录入时的写法（去首尾空白）。</param>
/// <param name="Key">规范化后的匹配词；同一张榜单内唯一，也是参与提及识别的值。</param>
public sealed record PublicRankingTermValue(string Display, string Key);

/// <summary>一个品牌及其全部匹配词（显示名在前，别名在后），用于整张榜单的词冲突校验。</summary>
/// <param name="BrandId">品牌标识。</param>
/// <param name="DisplayName">品牌显示名，用于冲突提示。</param>
/// <param name="Terms">该品牌的匹配词。</param>
public sealed record PublicRankingBrandTerms(Guid BrandId, string DisplayName, IReadOnlyList<PublicRankingTermValue> Terms);

/// <summary>榜单配置的输入校验与规范化：品牌名、别名、排除词、问题、分类、地址段、统计周。全部是纯函数。</summary>
public static class PublicRankingRules
{
    /// <summary>每张榜单最多公开的示例问题数。</summary>
    public const int MaxExamples = 6;

    /// <summary>品牌显示名的最大长度。</summary>
    public const int MaxDisplayNameLength = 60;

    /// <summary>别名与排除词的最大长度。</summary>
    public const int MaxTermLength = 100;

    /// <summary>问题分类名的最大长度。</summary>
    public const int MaxCategoryLength = 32;

    /// <summary>问题文本的最大长度。</summary>
    public const int MaxQuestionLength = 500;

    /// <summary>榜单地址段的最大长度。</summary>
    public const int MaxSlugLength = 64;

    /// <summary>
    /// 规范化匹配词：Unicode NFKC、去首尾空白、连续空白合并为一个空格、转小写。与客户侧主体词的规范化
    /// （<c>subject_terms.normalized_key</c>）相同，因此「OPPO」「oppo」「ＯＰＰＯ」是同一个词。
    /// </summary>
    /// <param name="value">原始写法。</param>
    public static string NormalizeKey(string value)
    {
        string normalized;
        try { normalized = value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { throw Invalid("输入含有无法识别的字符。"); }
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    /// <summary>校验品牌显示名并去首尾空白：1–<see cref="MaxDisplayNameLength"/> 个字符，不含控制字符。</summary>
    /// <param name="value">显示名。</param>
    public static string DisplayName(string? value) => Text(value, MaxDisplayNameLength, "品牌显示名");

    /// <summary>校验问题分类名并去首尾空白：1–<see cref="MaxCategoryLength"/> 个字符，不含控制字符。</summary>
    /// <param name="value">分类名。</param>
    public static string Category(string? value) => Text(value, MaxCategoryLength, "问题分类");

    /// <summary>校验问题文本并去首尾空白：1–<see cref="MaxQuestionLength"/> 个字符，不含控制字符（单行）。</summary>
    /// <param name="value">问题文本。</param>
    public static string QuestionText(string? value) => Text(value, MaxQuestionLength, "问题");

    /// <summary>
    /// 一个品牌的全部匹配词：第一项是显示名，其后是别名。规范化后与显示名相同或彼此重复的别名只保留第一次出现的。
    /// </summary>
    /// <param name="displayName">品牌显示名。</param>
    /// <param name="aliases">别名；为空表示没有别名。</param>
    public static IReadOnlyList<PublicRankingTermValue> BrandTerms(string? displayName, IEnumerable<string?>? aliases)
    {
        var name = DisplayName(displayName);
        var terms = new List<PublicRankingTermValue> { Term(name, "品牌显示名") };
        foreach (var alias in aliases ?? [])
            terms.Add(Term(alias, "别名"));
        return terms.DistinctBy(term => term.Key).ToArray();
    }

    /// <summary>规范化一份排除词：逐个校验，规范化后重复的只保留第一次出现的。</summary>
    /// <param name="values">排除词；为空表示没有排除词。</param>
    public static IReadOnlyList<PublicRankingTermValue> Exclusions(IEnumerable<string?>? values)
        => (values ?? []).Select(value => Term(value, "排除词")).DistinctBy(term => term.Key).ToArray();

    /// <summary>
    /// 校验整张榜单的词表：一个词（规范化后）只能属于一个品牌，并且不能与排除词相同。
    /// 冲突时抛出 409 <see cref="PublicRankingErrorCodes.TermConflict"/>，文案说明是哪个词、与谁冲突。
    /// </summary>
    /// <param name="brands">榜单上的全部品牌及其词。已移出的品牌也要传入：它们的词仍占用唯一键，恢复时原样生效。</param>
    /// <param name="exclusions">榜单的排除词。</param>
    public static void EnsureNoTermConflicts(IReadOnlyList<PublicRankingBrandTerms> brands, IReadOnlyList<PublicRankingTermValue> exclusions)
    {
        var excluded = exclusions.Select(term => term.Key).ToHashSet(StringComparer.Ordinal);
        var owners = new Dictionary<string, PublicRankingBrandTerms>(StringComparer.Ordinal);
        foreach (var brand in brands)
        foreach (var term in brand.Terms)
        {
            if (excluded.Contains(term.Key))
                throw Conflict($"品牌「{brand.DisplayName}」的词「{term.Display}」与排除词相同。");
            if (owners.TryGetValue(term.Key, out var owner) && owner.BrandId != brand.BrandId)
                throw Conflict($"词「{term.Display}」已属于品牌「{owner.DisplayName}」，不能再用于品牌「{brand.DisplayName}」。");
            owners[term.Key] = brand;
        }
    }

    /// <summary>公开示例问题不能超过 <see cref="MaxExamples"/> 个，超过时抛出 400 <see cref="PublicRankingErrorCodes.ExampleLimit"/>。</summary>
    /// <param name="exampleCount">改动后标记为示例的启用问题数。</param>
    public static void EnsureExampleLimit(int exampleCount)
    {
        if (exampleCount > MaxExamples)
            throw new CollectorStoreException(PublicRankingErrorCodes.ExampleLimit, $"公开的示例问题最多 {MaxExamples} 个。", 400);
    }

    /// <summary>
    /// 是否为合法的榜单地址段：1–<see cref="MaxSlugLength"/> 个字符，只含小写字母、数字和单个连字符分隔（如 smartphone、home-appliance）。
    /// </summary>
    /// <param name="value">地址段。</param>
    public static bool IsSlug(string? value)
    {
        if (value is not { Length: >= 1 and <= MaxSlugLength } || value[0] == '-' || value[^1] == '-') return false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '-' ? value[i - 1] == '-' : !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))) return false;
        }
        return true;
    }

    /// <summary>是否为统计周的标识日期（周一）。</summary>
    /// <param name="date">日期。</param>
    public static bool IsWeekStart(DateOnly date) => date.DayOfWeek == DayOfWeek.Monday;

    /// <summary>某一天所在统计周的周一（周一到周日为一周）。</summary>
    /// <param name="date">配置时区下的当地日期。</param>
    public static DateOnly WeekStartOf(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    /// <summary>统计周在公开地址里的写法：<c>yyyy-MM-dd</c>。</summary>
    /// <param name="weekStart">统计周的周一。</param>
    public static string FormatWeek(DateOnly weekStart) => weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// 解析公开地址里的统计周：只接受 <c>yyyy-MM-dd</c>（10 个 ASCII 字符）并且必须是周一；其他写法一律不接受。
    /// </summary>
    /// <param name="value">地址段。</param>
    /// <param name="weekStart">解析出的周一。</param>
    public static bool TryParseWeek(string? value, out DateOnly weekStart)
    {
        weekStart = default;
        return value is { Length: 10 } && value.All(c => char.IsAsciiDigit(c) || c == '-')
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out weekStart)
            && IsWeekStart(weekStart);
    }

    private static PublicRankingTermValue Term(string? value, string label)
    {
        var display = Text(value, MaxTermLength, label);
        var key = NormalizeKey(display);
        // NFKC 可能把一个兼容字符展开成多个字符，规范化后的长度要再检查一次。
        if (key.Length is < 1 or > MaxTermLength) throw Invalid($"{label}长度必须为 1–{MaxTermLength} 个字符。");
        return new PublicRankingTermValue(display, key);
    }

    private static string Text(string? value, int maxLength, string label)
    {
        var text = value?.Trim() ?? "";
        if (text.Length < 1 || text.Length > maxLength) throw Invalid($"{label}长度必须为 1–{maxLength} 个字符。");
        if (text.Any(char.IsControl)) throw Invalid($"{label}不能包含换行或其他控制字符。");
        return text;
    }

    private static CollectorStoreException Invalid(string message) => new(PublicRankingErrorCodes.InvalidInput, message, 400);

    private static CollectorStoreException Conflict(string message) => new(PublicRankingErrorCodes.TermConflict, message, 409);
}
