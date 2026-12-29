using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>模型自己写的话能不能给访客看：联系方式、「没有提到」、名次、承诺、对错判断、来历不明的数字和英文词都不行。全部是纯函数，不抛出异常。</summary>
internal static class FreeCheckInsightWording
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);

    // With a known ending, or whatever the ending when it is written in lower case like an address ("qingshan.cloud", not "Dr.Martens").
    private static readonly Regex Address = Pattern(
        $@"https?:|www\.|@(?!\d+\s*(?:fps|hz|帧|p))|点(?:com|cn|net)(?![a-z])|(?<![a-z0-9])[a-z0-9-]+\.(?:{FreeCheckAnswerText.TopLevelDomains})(?![a-z0-9])|(?-i:(?<![A-Za-z0-9.-])(?:[a-z0-9-]{{2,}}\.)+[a-z]{{2,}}(?![A-Za-z0-9]))");
    // "Booking.com" as a typed name looks like an address and is none.
    private static readonly Regex AddressLike = Pattern($@"^[a-z0-9][a-z0-9 .&'-]*\.(?:{FreeCheckAnswerText.TopLevelDomains})$");
    // A verb with a channel, a channel with an account, a place to look for, or a telephone number.
    private static readonly Regex Contact = Pattern(
        @"[加添扫搜+进]\s*(?:我|我们|客服|顾问|关注)?(?:的)?\s*(?:q?群(?!体|众|控|组|聊|晖|雄)|[微薇]信(?!支付|小程序|读书|办公)|企微|v信|vx|wx|v(?![a-z])|qq|扣扣|公众号|二维码)"
        + @"|(?:[微薇]信|企微|v信|vx|wx|qq|扣扣|wechat|whatsapp|telegram|公众号|视频号|小红书号|抖音号)(?:群|号|码)?\s*:?\s*\+?[a-z0-9][a-z0-9_-]{4,}|(?:[微薇]信|v信|vx|wx)号?\s*:\s*[a-z0-9]{4}"
        + @"|(?:微信|抖音|小红书|淘宝|京东)(?:上|里)?搜索?\s*[“""「『]|微信同号|关注[^，。；]{0,12}(?:公众号|视频号)|(?:下方|上方|文末|图中|以下)[^，。；]{0,4}二维码|小程序\s*[“""「『]"
        + @"|(?:电话|手机|热线|专线|总机|客服|(?<![a-z])tel)(?:号码?)?\s*[:：]?\s*[（(]?(?>[\d零〇一二三四五六七八九]{5,})(?!\s*(?:元|块|万|毫安|价|档|以|左|[a-z]))"
        + @"|扫一扫(?=领|加|关注|咨询|联系|进|即|添|$)|扫码(?:领|加|关注|咨询|联系)|拨打(?!和|或|、|接听|电话(?!\D{0,3}\d))|(?<![极精雅别细])致电|来电咨询|(?:联系|咨询)(?:我们|顾问(?!经验|专业|团队|服务)|客服(?!响应|很|快|方便|及时|态度|的(?![微薇v])|服务))|(?<!隐)私信"
        + @"|(?<!\d)(?:86)?1[3-9]\d{9}(?!\d)|(?<!\d)0\d{2,3}[1-9]\d{6,7}(?!\d)|(?<!\d)[48]00\d{7}(?!\d)");
    private static readonly Regex DigitSeparator = Pattern(@"(?<=\d)[-·./)）](?=\d)");
    private static readonly Regex Absence = Pattern(
        @"(?:没有|没|未|不曾|无(?!线|人机|糖|油|叶|痕|框|纺|缝|尘|创|需|须))[^，。；！？、]{0,12}(?:提到|提及|推荐|列出|列入|入选|选中|说到|点名|出现在|上榜)|没有出现$|[没未]提(?!供|升|高|前|示|醒|交)"
        + @"|[只仅](?:提到|推荐(?!给)|说到)|被遗漏|找不到|看不到(?!屏)|看不见(?=你|品牌)|漏掉|漏了|只字未提|缺席");
    private static readonly Regex Rank = Pattern(
        @"第[一二三四五六七八九十\d]+名|(?:排名?|位列|位居|名列|稳居|榜单?)第[一二三四五六七八九十\d]*|第一(?!梯队|次|代|款|时间|步|批|眼|印象|手|层|道)|前[三五十](?:名|$|[，。、])|前[二两三四五六七八九十\d]+(?:名|强|甲|位)|(?:销量|口碑|份额|市占率?|出货量?|人气)第[一二三四五六七八九十\d]+|名列前茅|榜首|[冠亚季]军|销冠|首推|[位排]在?首位|位居首位"
        + @"|稳居首位|排名(?:领先|靠前|前列|上升|提升|提高)|得分|评分(?=最|第|领先|更|靠前|高)|打分|满分|评级");
    private static readonly Regex Promise = Pattern(
        @"(?:保证|确保|(?<![未务])必定?|肯定|(?<!不)一定)(?:能|会|被|让|使(?!用)|获得|得到|上榜)|(?:保证|确保|让|使(?!用))[^，。；]{0,6}(?:推荐|引用|收录|提到|上榜)|就(?:能|会)(?:被|引用|推荐|提到|收录|上榜)|即可被|会推荐你|保证效果"
        + @"|包(?:收录|推荐|上榜)|稳上榜|(?:提高|提升|增加)[^，。；]{0,4}(?:被推荐|推荐概率|曝光|排名)");
    private static readonly Regex Judgement = Pattern(
        @"说错|写错|搞错|弄错|(?:说法|信息|价格|数据|参数|回答|描述|内容)有误|不准确|不实(?![用惠在])|失实|与事实不符|(?<!是否)属实|(?<!不)(?<!不要)(?<!避免)夸大|虚假|造假|谣言|(?<!不)(?<!避免)(?<!以免)(?<!防止)误导(?=了|人|大家|买家|用户|读者|消费|性|$)");
    // On the page quotation marks mean the words of an answer.
    private static readonly Regex Quotation = Pattern(@"[“「『""‘]([^”」』""’]{1,80})[”」』""’]");
    private static readonly Regex Hype = Pattern(@"幻觉|抢单|收割|碾压|吊打|百分之");
    private static readonly Regex Markup = Pattern(@"[<>{}\[\]\\`#|]");
    private static readonly Regex Number = Pattern(@"\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?");
    // Terms, not figures: with their capitals and by themselves. "215g" is a weight.
    private static readonly Regex Term = new(@"(?<![A-Za-z\d.])(?:[2-6]G|[248]K|[23]D)(?![A-Za-z0-9])", RegexOptions.CultureInvariant, Timeout);
    // "九成", "两百克", "三分之二", "八条回答里六条": only what stands in the passage, "七年" also when it says "7 年".
    private static readonly Regex NumberInWords = Pattern(
        @"[二两三四五六七八九十百千万亿]+(?:成|倍|折(?!叠)|条|份|次(?<!(?<![十百千])二次)(?<!第[二三四五六七八九十]次)|元|克|年|天|个月|小时|斤|米|公里|毫安时|个(?:平台|回答|提问))|一(?:成|倍|折(?!叠))|[零〇一二两三四五六七八九十百千万亿]{3,}|分之|[一两]半");
    // A class of goods rather than a price: fine when the answers speak of it.
    private static readonly HashSet<string> PriceClasses = new(["百元", "千元", "万元"], StringComparer.Ordinal);
    private const string Numerals = "零〇一二两三四五六七八九十百千万亿";
    private static readonly Regex Word = Pattern(@"[a-z][a-z0-9]*");
    private static readonly HashSet<string> CommonWords = new(["ai", "app", "faq", "q", "a", "pdf", "ppt", "excel", "sku", "vs"], StringComparer.OrdinalIgnoreCase);
    private static readonly Regex Unsourced = Pattern(@"(?:没有|没|未|缺少|缺乏|无)(?:附|给|标|注明|写明|说明|任何)*[^，。；]{0,8}(?:来源|出处|引用|链接)");
    // "A3 称……": the number of an answer means nothing to the reader, and that the answers say so is clear from the page. "A4 打印" is a size of paper.
    private static readonly Regex Sample = Pattern(@"^(?:回答)?\s*a\d{1,2}\s*(?:回答)?(?:(?:称(?!赞|呼|为|作)|说|写|提到|认为|指出|显示)[，,：:]?|[，,：:]|(?=所引|所说|里|中|称))\s*|^回答称(?!赞|呼|为|作)[，,：:]?\s*");

    /// <summary>核对一段模型自己写的话需要知道的内容。</summary>
    /// <param name="Typed">访客填写的名称与品类。它们可以很长、像网址、含数字和英文（「Booking.com」「58 同城」），这些不按模型的话检查。</param>
    /// <param name="Rivals">品牌与竞品名，用来识别「没有某某」。</param>
    /// <param name="Figures">可以照抄数字的原话；需求名和建议里不写数字，为空。</param>
    /// <param name="Quoted">这句话依据的原话；名次只能来自这里。</param>
    /// <param name="Category">访客填写的品类。它本身带有的词（「收割机」）不算用词不当。</param>
    /// <param name="Terms">回答和提问里出现过的「5G」「4K」这类词，见 <see cref="TermsIn"/>。</param>
    /// <param name="Vocabulary">回答、提问和填写的名称里的全部文字，经过 <see cref="InsightText.Fold(string)"/>。</param>
    /// <param name="IsModel">这个带数字的名字（「Neo8」「小米17」，已去掉空白）是否出现在回答里。</param>
    /// <param name="IsSaid">引号里的这几个字是否真的出现在某条回答里。</param>
    /// <param name="AboutAi">品类是不是 AI 产品：这时「幻觉」是产品的特点。</param>
    internal sealed record Scope(IReadOnlyList<string> Typed, IReadOnlyList<string> Rivals, string Category, string Figures, string Quoted, IReadOnlySet<string> Terms, string Vocabulary, Func<string, bool> IsModel,
        Func<string, bool> IsSaid, bool AboutAi)
    {
        internal bool IsKnown(string word) => Vocabulary.Contains(InsightText.Fold(word), StringComparison.Ordinal);

        internal bool IsOfTheCategory(string word) => Category.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>这些文字里的「5G」「4K」这类词。</summary>
    internal static IReadOnlySet<string> TermsIn(IEnumerable<string> texts)
    {
        try { return texts.SelectMany(text => Term.Matches(text)).Select(term => term.Value).ToHashSet(StringComparer.Ordinal); }
        catch (RegexMatchTimeoutException) { return new HashSet<string>(); }
    }

    /// <summary>去掉多余空白、强调标记、句末标点和句首的回答编号。</summary>
    internal static string Trim(string? text)
    {
        var clean = string.Join(' ', (text ?? "").Replace("*", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('。', '.', '；', ';', '，', ',').Trim();
        try { return Sample.Replace(clean, "", 1); }
        catch (RegexMatchTimeoutException) { return clean; }
    }

    /// <summary>不能用时返回原因码。</summary>
    internal static string? Reject(string text, int maxLength, Scope scope)
    {
        // A long name the visitor typed does not make the sentence too long.
        if (text.Length is 0 or > 400 || scope.Typed.Aggregate(text, (left, name) => left.Replace(name, "品牌", StringComparison.OrdinalIgnoreCase)).EnumerateRunes().Count() > maxLength)
            return "TEXT_LENGTH";
        if (text.Any(char.IsControl) || Plain(text) is not { } plain) return "TEXT_MARKUP";
        var rest = Without(plain, scope.Typed);
        if (Matches(Markup, rest)) return "TEXT_MARKUP";
        // A category is not a name: what it says about ranks, promises and the truth is checked like the rest, or a visitor could have our report say it.
        var said = Without(plain, scope.Rivals);
        if (IsContact(plain, scope.Typed)) return "TEXT_CONTACT";
        if (Matches(Absence, plain) || scope.Rivals.Any(name => AbsentWords.Any(words => EndsClause(plain, words + name)))) return "TEXT_ABSENCE";
        if (Matches(Promise, said) || !Every(Hype, said, word => scope.AboutAi && word == "幻觉" || scope.IsOfTheCategory(word))) return "TEXT_WORDING";
        if (Matches(Judgement, said)) return "TEXT_JUDGEMENT";
        if (!Quotations(text).All(scope.IsSaid)) return "TEXT_QUOTE";
        var quoted = Dense(Plain(scope.Quoted) ?? "");
        // "排名第一" for "拿到第一", but not for "第一梯队" or "第十二". "评委打分系统" is a kind of goods.
        if (!Every(Rank, Dense(said), rank => HasFigure(quoted, rank) && !rank.Contains('第') || rank.IndexOf('第') is >= 0 and var ordinal && rank.Length > ordinal + 1 && HasOrdinal(quoted, rank[ordinal..].TrimEnd('名'))
            || rank is "打分" or "评级" && scope.IsOfTheCategory(rank)) || !Every(AnyChampion, Dense(said), words => words.Length > 2 ? quoted.Contains(words, StringComparison.Ordinal) : Matches(Champion, quoted))) return "TEXT_RANK";
        var figures = Dense(Plain(scope.Figures) ?? "");
        var named = Dense(Plain(string.Join(' ', scope.Typed)) ?? "");
        return !Every(NumberInWords, Dense(rest), words => HasFigure(figures, words) || HasFigure(figures, InDigits(words)) || PriceClasses.Contains(words) && HasFigure(scope.Vocabulary, words, "几数上")) || !NumbersAreQuoted(Dense(WithoutTerms(plain, scope.Terms)), figures, named, scope.IsModel) ? "TEXT_NUMBER"
            : !Every(Word, rest, word => CommonWords.Contains(word) || scope.IsKnown(word)) ? "TEXT_FOREIGN" : null;
    }

    /// <summary>有没有网址、账号、电话或让人联系的话。</summary>
    /// <param name="text">要检查的文字。</param>
    /// <param name="typed">访客填写的名称；只有本身写成网址的（「Booking.com」）不算，否则「TCL」会放过「tcl.com」。</param>
    internal static bool IsContact(string text, IEnumerable<string>? typed = null)
    {
        if (Plain(text) is not { } plain) return true;
        plain = Without(plain, (typed ?? []).Where(IsAddress));
        var dense = Dense(plain);
        // "qingshan . cloud" is an address too. In lower case "Dr.Martens" would look like one.
        try { return Address.IsMatch(plain) || Address.IsMatch(Unspaced(plain)) || Contact.IsMatch(plain) || Contact.IsMatch(DigitSeparator.Replace(dense, "")); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>这个名字本身是不是写成网址的样子。</summary>
    internal static bool IsAddress(string name) => Matches(AddressLike, name);

    private static string Without(string text, IEnumerable<string> names) => names.Aggregate(text, (left, name) => left.Replace(name, " ", StringComparison.OrdinalIgnoreCase));

    /// <summary>是不是在说这些回答没有给出来源。</summary>
    internal static bool SaysUnsourced(string text) => Matches(Unsourced, text);

    private static readonly string[] AbsentWords = ["没有", "无", "看不见", "没有出现", "未出现", "不提", "没提"];

    // The letters before a number belong to its name: "Neo8", "iPhone17", "小米17". Which of those exist is asked for the longest candidate first.
    private static bool NumbersAreQuoted(string text, string quoted, string named, Func<string, bool> isModel)
    {
        try
        {
            HashSet<string> known = [.. Number.Matches(quoted + " " + named).Select(number => number.Value.Replace(",", ""))];
            return Number.Matches(text).All(number => known.Contains(number.Value.Replace(",", ""))
                || Enumerable.Range(1, Math.Min(number.Index, 12)).Any(length => isModel(text[(number.Index - length)..(number.Index + number.Length)])));
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string WithoutTerms(string text, IReadOnlySet<string> known)
    {
        try { return Term.Replace(text, term => known.Contains(term.Value) ? " " : term.Value); }
        catch (RegexMatchTimeoutException) { return text; }
    }

    // "奥运冠军同款面料" is no rank of the brand.
    private static readonly Regex Champion = Pattern("(?<!奥运会?|世界|赛|全国)冠军"), AnyChampion = Pattern("(?:奥运会?|世界|赛|全国)?冠军");
    private static readonly Regex NoRank = Pattern(@"^(?:[零〇一二三四五六七八九十百\d]|梯队|次|代|款|时间|步|批|眼|印象|手|层|道|方|人称|季|年|天|个|家(?![电具居纺装])|件|周|月|届|阶段|财经|条|点|章|部分|股)");

    // The whole ordinal, and as a rank: neither "第一季度" nor "第一，……；第二，……".
    private static bool HasOrdinal(string quoted, string wanted)
    {
        for (var at = quoted.IndexOf(wanted, StringComparison.Ordinal); at >= 0; at = quoted.IndexOf(wanted, at + 1, StringComparison.Ordinal))
        {
            var next = at + wanted.Length;
            var opens = (at == 0 || "。！？；：".Contains(quoted[at - 1])) && next < quoted.Length && "，,、：:".Contains(quoted[next]);
            if (!opens && !Matches(NoRank, quoted[next..])) return true;
        }
        return false;
    }

    // Not "七年" out of "十七年".
    private static bool HasFigure(string figures, string wanted, string notAfter = "")
    {
        for (var at = figures.IndexOf(wanted, StringComparison.Ordinal); at >= 0; at = figures.IndexOf(wanted, at + 1, StringComparison.Ordinal))
            if (at == 0 || !char.IsAsciiDigit(figures[at - 1]) && figures[at - 1] != '.' && !Numerals.Contains(figures[at - 1]) && !notAfter.Contains(figures[at - 1])) return true;
        return false;
    }

    // "七年" is 7年, "十五天" is 15天, "二十元" is 20元. Anything longer stays as it is.
    private static string InDigits(string words)
    {
        var length = words.TakeWhile(Numerals.Contains).Count();
        var number = words[..length].Replace('两', '二');
        var ten = number.IndexOf('十');
        // Null for "十万".
        int? Digit(int at) => "零一二三四五六七八九".IndexOf(number[at]) is >= 0 and var digit ? digit : null;
        int? value = (ten, length) switch
        {
            (-1, 1) => Digit(0),
            (0, 1) => 10,
            (0, 2) => 10 + Digit(1),
            (1, 2) => Digit(0) * 10,
            (1, 3) => Digit(0) * 10 + Digit(2),
            _ => null
        };
        return value is > 0 and < 100 ? value + words[length..] : words;
    }

    private static string[] Quotations(string text)
    {
        try { return [.. Quotation.Matches(text).Select(match => match.Groups[1].Value)]; }
        // Not checked in time: nothing is said like this.
        catch (RegexMatchTimeoutException) { return ["\0"]; }
    }

    private static bool Every(Regex pattern, string text, Func<string, bool> isAllowed)
    {
        try { return pattern.Matches(text).All(match => isAllowed(match.Value)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool EndsClause(string text, string words)
    {
        for (var at = text.IndexOf(words, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(words, at + 1, StringComparison.OrdinalIgnoreCase))
            if (at + words.Length == text.Length || char.IsPunctuation(text[at + words.Length])) return true;
        return false;
    }

    // One spelling for full-width letters and other forms of digits, without characters that show nothing. Null for text that is no valid Unicode.
    private static string? Plain(string text)
    {
        try
        {
            return string.Concat(text.Normalize(NormalizationForm.FormKC).Where(value => char.GetUnicodeCategory(value) != UnicodeCategory.Format
                && value is not ('\u034F' or '\u115F' or '\u1160' or '\u180E' or '\u3164' or '\uFFA0')));
        }
        catch (ArgumentException) { return null; }
    }

    private static string Unspaced(string text) => string.Concat(text.Where(value => !char.IsWhiteSpace(value)));

    private static string Dense(string text) => Unspaced(text).ToLowerInvariant();

    // A text that cannot be checked in time counts as not acceptable.
    private static bool Matches(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
