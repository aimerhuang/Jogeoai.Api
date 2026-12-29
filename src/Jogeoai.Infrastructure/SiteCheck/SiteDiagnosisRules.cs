using System.Text;
using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure.SiteCheck;

/// <summary>核对模型起草的诊断并组装结果（纯函数）：不合格的条目去掉，不改写。</summary>
internal static partial class SiteDiagnosisRules
{
    internal const string Strong = "strong", Improve = "improve", Weak = "weak";
    internal const int MaxPriorities = 5;
    private const int MaxQuote = 120;
    internal const string NoText = "（这个页面不运行脚本时读不到文字，里面写了什么不知道）";
    private const int MaxHomeText = 5_000;
    private const int MaxPageText = 2_800;
    private const int MaxDetailText = 4_500;

    /// <summary>内容维度与它们的细分项；名称也写在提示词里。</summary>
    internal static readonly (string Key, string Title, string[] Factors)[] Dimensions =
    [
        ("identity", "品牌识别", ["定位是否明确", "名称是否一致", "业务与产品关系"]),
        ("quotable", "内容可引用性", ["结论先行", "具体事实密度", "结构化表达"]),
        ("authority", "权威与证据", ["资质与认证", "案例与客户", "数据与出处", "作者与责任"]),
        ("coverage", "客户问题覆盖", ["选型问题", "价格与采购", "对比问题", "使用与售后"]),
        ("distinct", "差异与时效", ["独有信息", "差异主张", "更新时间"]),
    ];

    /// <summary>交给模型的页面文字；内页去掉与首页重复的部分。</summary>
    internal static IReadOnlyList<SiteDigestPage> Digest(SiteCheckFacts facts)
    {
        if (facts.Home is not { } home) return [];
        var pages = new List<SiteDigestPage> { new("首页", "home", facts.FinalUrl!.AbsoluteUri, home.Title, home.Description, home.Digest(null, MaxHomeText)) };
        foreach (var page in facts.Pages.Where(page => page.Page is not null))
            pages.Add(new(NameOf(page, pages.Select(known => known.Page)), page.Kind, page.Url, page.Page!.Title, page.Page.Description, SiteTechnicalRules.IsEmpty(page.Page, home) ? NoText : page.Page.Digest(home, page.Kind is SiteCheckLinks.Detail or SiteCheckLinks.Post ? MaxDetailText : MaxPageText)));
        return pages;
    }

    // The model calls the pages by these names, and the visitor reads them. The link that led to a page says little about what is on it, its title does.
    private static string NameOf(SiteCheckInnerPage page, IEnumerable<string> taken)
    {
        var title = page.Page!.Title is { Length: > 0 } text ? TitleSeparator().Split(text)[0].Trim() : string.Empty;
        if (title.Length < 2) title = page.Page.Headings.FirstOrDefault()?.Text ?? new Uri(page.Url).AbsolutePath;
        var name = $"《{(title.Length > 30 ? title[..30] + "…" : title)}》";
        // "Luckin Coffee" may be the title of every page.
        var kind = page.Kind switch { SiteCheckLinks.About => "公司介绍", SiteCheckLinks.Faq => "常见问题", SiteCheckLinks.Contact => "联系方式", SiteCheckLinks.Proof => "资质案例", _ => null };
        if (kind is not null && !SiteCheckLinks.Names(page.Kind, title)) name += $"（{kind}）";
        var number = 2;
        for (var plain = name; taken.Contains(name); number++) name = $"{plain}（{number}）";
        return name;
    }

    /// <summary>核对过、还没有找反证的维度。</summary>
    internal static List<SiteDimension> Check(IReadOnlyList<SiteDigestPage> pages, IEnumerable<DimensionDraft> drafts)
    {
        var source = new Source(pages);
        var result = new List<SiteDimension>();
        var given = drafts.GroupBy(draft => draft.Key).ToDictionary(group => group.Key, group => group.First());
        foreach (var (key, title, names) in Dimensions)
        {
            if (!given.TryGetValue(key, out var draft)) continue;
            var factors = new List<SiteFactor>();
            foreach (var name in names)
            {
                var item = draft.Factors.FirstOrDefault(factor => factor.Name?.Trim() == name);
                if (item?.Level is not (Strong or Improve or Weak) || Accept(item.Finding, 160, source, digits: 2) is not { } finding) continue;
                var quote = Clean(item.Quote, 400) is { } words && !Contact().IsMatch(words) ? words : null;
                var page = quote is null ? null : source.Find(quote);
                if (quote is { Length: > MaxQuote }) quote = quote[..(char.IsHighSurrogate(quote[MaxQuote - 1]) ? MaxQuote - 1 : MaxQuote)] + "…";
                // Praise needs the words it is based on.
                if (item.Level == Strong && page is null) continue;
                factors.Add(new SiteFactor(name, item.Level, finding, page is null ? null : quote, page));
            }
            if (factors.Count == 0) continue;
            var improvements = new List<SiteImprovement>();
            foreach (var item in draft.Improvements)
            {
                if (Accept(item.Title, 40, source, digits: 3) is not { } what || Accept(item.How, 220, source, digits: 3) is not { } how || Accept(item.Why, 140, source, digits: 3) is not { } why) continue;
                // An idea for something that was taken out above has lost its reason.
                if (item.Factor?.Trim() is not { } factor || factors.All(known => known.Name != factor) || improvements.Any(known => known.Title == what)) continue;
                improvements.Add(new SiteImprovement(key, factor, what, why, how, Example(item.Example, source), item.Impact == "high" ? "high" : "medium"));
                if (improvements.Count == 3) break;
            }
            result.Add(new SiteDimension(key, title, LevelOf(factors), Accept(draft.Conclusion, 260, source, digits: 2) ?? string.Empty, factors, improvements));
        }
        return result;
    }

    /// <summary>一句会展示给访客的话；<see cref="Tag"/> 指出它在诊断里的位置。</summary>
    internal sealed record Statement(string Tag, string Text)
    {
        // What the site leaves open is asked about together with who it is.
        internal string Dimension => Tag.StartsWith('u') ? "0" : Tag.Split('.')[0];
    }

    /// <summary>诊断说缺少的东西：各项不足和读不出来的信息，用来找反证。</summary>
    internal static IReadOnlyList<Statement> Claims(IReadOnlyList<SiteDimension> dimensions, IReadOnlyList<string> unclear) =>
    [
        .. dimensions.SelectMany((dimension, d) => dimension.Factors.Select((factor, f) => (factor, Tag: $"{d}.f{f}")).Where(entry => entry.factor.Level != Strong)
            .Select(entry => new Statement(entry.Tag, $"{entry.factor.Name}：{entry.factor.Finding}"))),
        // An idea asks for something, so it claims that this is not there yet.
        .. dimensions.SelectMany((dimension, d) => dimension.Improvements.Select((item, n) => new Statement($"{d}.i{n}", $"建议补充：{item.Title}。为什么：{item.Why}怎么做：{item.How}"))),
        .. unclear.Select((text, index) => new Statement($"u{index}", $"官网里读不出来：{text}")),
    ];

    /// <summary>诊断里全部会展示的话，用来审稿。</summary>
    internal static IReadOnlyList<Statement> Statements(IReadOnlyList<SiteDimension> dimensions, string? introduction)
    {
        var result = new List<Statement>();
        if (introduction is not null) result.Add(new Statement("introduction", introduction));
        foreach (var (dimension, d) in dimensions.Select((dimension, index) => (dimension, index)))
        {
            result.Add(new Statement($"{d}.conclusion", dimension.Conclusion));
            result.AddRange(dimension.Factors.Select((factor, f) => new Statement($"{d}.f{f}", $"{factor.Name}：{factor.Finding}")));
            foreach (var (item, n) in dimension.Improvements.Select((item, index) => (item, index)))
            {
                result.Add(new Statement($"{d}.i{n}", $"{item.Title}。{item.Why}{item.How}"));
                if (item.Example is not null) result.Add(new Statement($"{d}.e{n}", $"参考写法：{item.Example}"));
            }
        }
        return result;
    }

    /// <summary>被页面原话推翻的说法：原话必须真的在页面里，而且不是诊断自己已经引用过的。</summary>
    internal static IEnumerable<string> Refuted(IReadOnlyList<Statement> claims, IReadOnlyList<SiteDimension> dimensions, IReadOnlyList<RefuteRow> rows, IReadOnlyList<SiteDigestPage> pages)
    {
        var source = new Source(pages);
        var quotes = dimensions.SelectMany((dimension, d) => dimension.Factors.Select((factor, f) => (Tag: $"{d}.f{f}", factor.Quote))).ToDictionary(entry => entry.Tag, entry => entry.Quote);
        // An idea and the finding behind it name the same gap: what fills it speaks against both.
        IEnumerable<string> Same(string tag)
        {
            yield return tag;
            if (tag.Split('.') is not [var d, ['i', .. var n]]) yield break;
            var dimension = dimensions[int.Parse(d, System.Globalization.CultureInfo.InvariantCulture)];
            var factor = dimension.Improvements[int.Parse(n, System.Globalization.CultureInfo.InvariantCulture)].Factor;
            for (var f = 0; f < dimension.Factors.Count; f++) if (dimension.Factors[f].Name == factor && dimension.Factors[f].Level != Strong) yield return $"{d}.f{f}";
        }
        return rows.Where(row => row.Covers == "all" && row.Number >= 1 && row.Number <= claims.Count && source.Find(row.Quote ?? string.Empty) is not null).Select(row => (Claim: claims[row.Number - 1], Quote: row.Quote!))
            .Where(row => !Source.Overlap(row.Quote, quotes.GetValueOrDefault(row.Claim.Tag)) && !Source.Overlap(row.Quote, row.Claim.Text)).SelectMany(row => Same(row.Claim.Tag)).Distinct();
    }

    /// <summary>建议里有几项页面已经写了：换成去掉它们之后的说法。改写的话同样要通过检查，通不过就去掉整条。</summary>
    internal static (List<SiteDimension> Dimensions, IReadOnlyList<string> Removed) Trim(IReadOnlyList<SiteDimension> dimensions, IReadOnlyList<Statement> claims, IReadOnlyList<RefuteRow> rows, IReadOnlyList<SiteDigestPage> pages)
    {
        var source = new Source(pages);
        var removed = new List<string>();
        var changed = new Dictionary<string, (string Why, string How)>(StringComparer.Ordinal);
        foreach (var row in rows.Where(row => row.Covers == "some" && row.Number >= 1 && row.Number <= claims.Count && source.Find(row.Quote ?? string.Empty) is not null))
        {
            var tag = claims[row.Number - 1].Tag;
            if (!tag.Contains(".i", StringComparison.Ordinal)) continue;
            if (Accept(row.How, 260, source, digits: 3) is { } how && Accept(row.Why, 180, source, digits: 3) is { } why) changed[tag] = (why, how);
            else removed.Add(tag);
        }
        return ([.. dimensions.Select((dimension, d) => dimension with
        {
            Improvements = [.. dimension.Improvements.Select((item, n) => changed.TryGetValue($"{d}.i{n}", out var text) ? item with { Why = text.Why, How = text.How } : item)],
        })], removed);
    }

    /// <summary>审稿指出的错：出错的字必须真的在那句话里；说相反的，原话要在页面里；说没有依据的，页面里要确实找不到。</summary>
    internal static IEnumerable<string> Wrong(IReadOnlyList<Statement> statements, IReadOnlyList<ReviewRow> rows, IReadOnlyList<SiteDigestPage> pages)
    {
        var source = new Source(pages);
        foreach (var row in rows)
        {
            if (row.Number < 1 || row.Number > statements.Count || string.IsNullOrWhiteSpace(row.Words)) continue;
            var statement = statements[row.Number - 1];
            // Asked to fill in what the page already says.
            if (row.Type == "known")
            {
                if (statement.Tag.Contains(".e", StringComparison.Ordinal) && source.Find(row.Evidence ?? string.Empty) is not null && Placeholder().Matches(statement.Text).Any(match => Source.Within(row.Words, match.Value))) yield return statement.Tag;
                continue;
            }
            // What stands in 【】 is for the site to fill in.
            if (!Source.Within(row.Words, Placeholder().Replace(statement.Text, " "))) continue;
            if (row.Type == "contradicted" ? source.Find(row.Evidence ?? string.Empty) is not null && !Source.Overlap(row.Evidence!, statement.Text) && Source.Related(row.Words, row.Evidence!)
                : row.Type == "unsupported" && source.Speaks(row.Words) && !source.Contains(row.Words)) yield return statement.Tag;
        }
    }

    /// <summary>去掉没有通过核对的话；依附某条不足的建议一起去掉，结论改由系统写。</summary>
    internal static List<SiteDimension> Without(IReadOnlyList<SiteDimension> dimensions, IReadOnlySet<string> removed)
    {
        var result = new List<SiteDimension>();
        foreach (var (dimension, d) in dimensions.Select((dimension, index) => (dimension, index)))
        {
            var factors = dimension.Factors.Where((_, f) => !removed.Contains($"{d}.f{f}")).ToArray();
            if (factors.Length == 0) continue;
            // The conclusion may rest on what was wrong.
            var sound = factors.Length == dimension.Factors.Count && !removed.Contains($"{d}.conclusion");
            result.Add(dimension with
            {
                Factors = factors, Level = LevelOf(factors), Conclusion = sound ? dimension.Conclusion : string.Empty,
                Improvements = [.. dimension.Improvements.Select((item, n) => (item, n)).Where(entry => !removed.Contains($"{d}.i{entry.n}") && factors.Any(factor => factor.Name == entry.item.Factor))
                    .Select(entry => removed.Contains($"{d}.e{entry.n}") ? entry.item with { Example = null } : entry.item)],
            });
        }
        return result;
    }

    /// <summary>模型写的总体结论和介绍是否能用；不能用时为空。</summary>
    internal static string? Accepted(string? text, IReadOnlyList<SiteDigestPage> pages, int maximum, bool figures = true) => Accept(text, maximum, new Source(pages), figures ? 2 : null);

    /// <summary>没有模型结论时，按各维度的水平拼一句。</summary>
    internal static string Fallback(IReadOnlyList<SiteDimension> dimensions)
    {
        var good = dimensions.Where(dimension => dimension.Level == Strong).Select(dimension => dimension.Title).ToArray();
        var rest = dimensions.Where(dimension => dimension.Level != Strong).OrderBy(dimension => dimension.Level == Weak ? 0 : 1).Select(dimension => dimension.Title).ToArray();
        var first = good.Length > 0 ? $"{string.Join("、", good)}表现良好。" : string.Empty;
        return rest.Length > 0 ? $"{first}建议先提升{string.Join("、", rest.Take(3))}。" : $"{first}可以从下面的建议里继续完善。";
    }

    /// <summary>没有可用的模型结论时，由系统按细分项的水平写一句。</summary>
    internal static string Compose(IReadOnlyList<SiteFactor> factors)
    {
        string Names(string level) => string.Join("、", factors.Where(factor => factor.Level == level).Select(factor => $"「{factor.Name}」"));
        var parts = new[] { (Names(Strong), "有具体内容支撑"), (Names(Improve), "有基础但还不够具体"), (Names(Weak), "是最需要补的地方") }.Where(part => part.Item1.Length > 0).Select(part => part.Item1 + part.Item2);
        return $"{string.Join("；", parts)}。";
    }

    internal static string LevelOf(IReadOnlyList<SiteFactor> factors)
    {
        if (factors.All(factor => factor.Level == Strong)) return Strong;
        return factors.Count(factor => factor.Level == Weak) * 2 >= factors.Count ? Weak : Improve;
    }

    /// <summary>
    /// 一条建议的严重程度：0 严重（影响大，并且正文读不到或所在维度是明显短板）、1 重要（其余影响大的）、2 一般。
    /// 前端按同一规则显示（reportText.ts 的 severityOf），两边一起改。
    /// </summary>
    internal static int SeverityOf(SiteImprovement item, IReadOnlyList<SiteDimension> dimensions) =>
        item.Impact != "high" ? 2 : item.Factor == SiteTechnicalRules.Readable || dimensions.Any(dimension => dimension.Key == item.Dimension && dimension.Level == Weak) ? 0 : 1;

    /// <summary>优先事项的次序：最严重的在前；第二条换成其他维度里最靠前的一条，访客只看得到前两条，不要都在说同一件事。同样严重的保持原来的先后，只有一个维度时不变。</summary>
    internal static SiteImprovement[] Arrange(IEnumerable<SiteImprovement> items, IReadOnlyList<SiteDimension> dimensions)
    {
        var sorted = items.OrderBy(item => SeverityOf(item, dimensions)).ToList();
        var other = sorted.FindIndex(item => item.Dimension != sorted[0].Dimension);
        if (other > 1)
        {
            var second = sorted[other];
            sorted.RemoveAt(other);
            sorted.Insert(1, second);
        }
        return [.. sorted];
    }

    private static string? Example(string? text, Source source)
    {
        if (Accept(text, 320, source, digits: null) is not { } example) return null;
        // Every figure outside 【】 has to come from the site itself.
        return Digits().Matches(Placeholder().Replace(example, " ")).All(match => source.Has(match.Value)) ? example : null;
    }

    private static string? Accept(string? text, int maximum, Source source, int? digits)
    {
        if (Clean(text, maximum) is not { } clean || clean.Length < 4 || Promise().IsMatch(clean) || Contact().IsMatch(clean) || Address().Matches(clean).Any(match => !source.IsOwn(match.Value))) return null;
        return digits is not { } length || Digits().Matches(clean).All(match => match.Value.Count(char.IsAsciiDigit) < length || source.Has(match.Value)) ? clean : null;
    }

    private static string? Clean(string? text, int maximum) => text is null || SiteCheckPage.Clean(text, maximum + 1) is not { Length: > 0 } clean || clean.Length > maximum ? null : clean;

    /// <summary>页面文字，只比较文字和数字，不计标点、空白和大小写。</summary>
    private sealed class Source(IReadOnlyList<SiteDigestPage> pages)
    {
        private readonly (string Url, string Text)[] texts = [.. pages.Select(page => (page.Url, Plain($"{page.Title} {page.Description} {page.Text}")))];
        // Whole figures: the 3 of "3,800" is not a 3.
        private readonly HashSet<string> figures = [.. pages.SelectMany(page => Digits().Matches($"{page.Title} {page.Description} {page.Text}")).SelectMany(match => Parts(match.Value).Append(Figure(match.Value)))];
        // A page may write any address; only the site's own name is safe to repeat.
        internal bool IsOwn(string address) => pages.Count > 0 && SiteCheckLinks.Host(new Uri(pages[0].Url)) is var own && address.StartsWith("www.", StringComparison.OrdinalIgnoreCase) is var www
            && (www ? address[4..] : address).Equals(own, StringComparison.OrdinalIgnoreCase);

        internal string? Find(string quote)
        {
            var plain = Plain(quote);
            // The homepage often repeats a sentence of an inner page; the finding speaks of the inner one.
            return plain.Length < 4 ? null : texts.Skip(1).Concat(texts.Take(1)).FirstOrDefault(page => page.Text.Contains(plain, StringComparison.Ordinal)).Url;
        }

        internal static bool Within(string words, string text) => Plain(words) is { Length: >= 2 } plain && Plain(text).Contains(plain, StringComparison.Ordinal);

        internal bool Contains(string words) => Plain(words) is var plain && texts.Any(page => page.Text.Contains(plain, StringComparison.Ordinal));

        // Two sentences about different things do not contradict each other: they share at least two characters in a row.
        internal static bool Related(string words, string evidence)
        {
            var (first, second) = (Plain(words), Plain(evidence));
            return Enumerable.Range(0, Math.Max(0, first.Length - 1)).Any(index => second.Contains(first.AsSpan(index, 2), StringComparison.Ordinal));
        }

        // Chinese words are never found on an English page, whatever they say.
        internal bool Speaks(string words) => !words.Any(IsHan) || texts.Sum(page => page.Text.Count(IsHan)) * 5 >= texts.Sum(page => page.Text.Length);

        private static bool IsHan(char character) => character is >= '\u4E00' and <= '\u9FFF';

        internal static bool Overlap(string quote, string? known)
        {
            var (first, second) = (Plain(quote), Plain(known ?? string.Empty));
            return first.Length > 0 && second.Length >= 4 && (first.Contains(second, StringComparison.Ordinal) || second.Contains(first, StringComparison.Ordinal));
        }

        internal bool Has(string figure) => figures.Contains(Figure(figure));

        // "3188,4188" are two figures and "2026.12.09" is a date; "3,800" and "13.5" are one.
        private static string[] Parts(string text) => Month().IsMatch(text) ? text.Split('.') : Thousands().IsMatch(text) || text.Count(character => character == '.') == 1 && !text.Contains(',', StringComparison.Ordinal) ? [] : text.Split(',', '.');

        private static string Figure(string text) => text.Replace(",", string.Empty, StringComparison.Ordinal);

        private static string Plain(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (var character in text.Normalize(NormalizationForm.FormKC)) if (char.IsLetterOrDigit(character)) result.Append(char.ToLowerInvariant(character));
            return result.ToString();
        }
    }

    [GeneratedRegex(@"\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Digits();

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+(?:\.\d+)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Thousands();

    [GeneratedRegex(@"^20[0-4]\d\.(?:0?[1-9]|1[0-2])$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Month();

    [GeneratedRegex(@"【[^】]*】", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Placeholder();

    // Promises and marks are not ours to give.
    [GeneratedRegex(@"保证(?:被|能|会|可以|收录|引用|推荐|排名|效果)|(?:必然|一定|必定|肯定)(?:会|能|可以|被).{0,8}(?:引用|推荐|收录|提到)|确保(?:会|能)?(?:被|AI|各家).{0,6}(?:引用|推荐|收录)|排名第一|满分|(?:得|打|评|给|扣|加|评分|分数)[^，。；]{0,4}\d+\s*分(?![钟贝店辨类级支米期段区之])|\d\s*/\s*100", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Promise();

    // Contact details written on a page could lead a reader of our report elsewhere.
    [GeneratedRegex(@"\S@\S|(?<![A-Za-z\d])(?:1[3-9]\d[- ]?\d{4}[- ]?\d{4}|[48]00[- ]?\d{3,4}[- ]?\d{3,4}|[(（]?0\d{2,3}[)）]?[- ]?\d{7,8})(?!\d)|(?:微信号?|vx|wechat|qq)\s*[:：]\s*[A-Za-z0-9_-]{5,}|加微信?\s*[A-Za-z0-9_-]{5,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Contact();

    // An address is fine only as a name the site uses itself.
    [GeneratedRegex(@"https?:\S*|www\.\S*|(?<![A-Za-z0-9.-])[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.(?:com|cn|net|org|io|ai|co|top|xyz|shop|vip|info|cc|me|site|online)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Address();

    [GeneratedRegex(@"\s*[|｜_]\s*|\s+[-–—]\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TitleSeparator();
}
