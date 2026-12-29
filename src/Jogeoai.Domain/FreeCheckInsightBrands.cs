using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>一个品牌和它的几种叫法；第一种用来显示。</summary>
internal sealed class InsightBrand
{
    // What follows a name without making it another one ("联邦家私"), and the places companies put before theirs ("上海凯泉").
    private static readonly HashSet<string> Endings = new(["牌", "家居", "家私", "家具", "集团", "电器", "家电", "电子", "科技", "股份", "公司", "手机", "电脑", "汽车", "官方", "旗舰店", "食品", "泵业",
        "机电", "数码", "软件", "照明", "卫浴", "服饰", "珠宝", "酒店", "医疗", "药业", "系", "系列"], StringComparer.Ordinal);
    private static readonly HashSet<string> Places = new(["中国", "北京", "上海", "天津", "重庆", "广东", "广州", "深圳", "东莞", "佛山", "浙江", "杭州", "宁波", "温州", "江苏", "南京", "苏州", "无锡", "常州",
        "山东", "青岛", "济南", "福建", "厦门", "泉州", "四川", "成都", "湖北", "武汉", "湖南", "长沙", "河南", "郑州", "河北", "安徽", "合肥", "江西", "南昌", "辽宁", "大连", "沈阳", "陕西", "西安", "香港", "台湾"],
        StringComparer.Ordinal);

    internal InsightBrand(IReadOnlyList<string> names)
    {
        Name = names[0];
        Add(names);
    }

    internal string Name { get; }

    internal List<string> Names { get; } = [];

    /// <summary>经过 <see cref="InsightText.Fold(string)"/> 的叫法，用来在回答里查找。</summary>
    internal List<string> Spellings { get; } = [];

    /// <summary>去掉「家居」「集团」「上海」这类字后的简称（「华日家居」的「华日」、「上海连成」的「连成」）。</summary>
    internal IEnumerable<string> ShortNames => Spellings.SelectMany(spelling =>
        Endings.Where(ending => spelling.Length > ending.Length + 1 && spelling.EndsWith(ending, StringComparison.Ordinal)).Select(ending => spelling[..^ending.Length])
            .Concat(Places.Where(place => spelling.Length > place.Length + 1 && spelling.StartsWith(place, StringComparison.Ordinal)).Select(place => spelling[place.Length..])));

    /// <summary>从回答里认出的简称；它们可能也是普通词语（「大众」「移动」），只在一个词的开头才算。</summary>
    internal HashSet<string> LearnedNames { get; } = new(StringComparer.Ordinal);

    internal void Learn(string shortName)
    {
        LearnedNames.Add(shortName);
        Add([shortName]);
    }

    /// <summary>「X 系列」「手机」「vivo 子品牌」这类说明不是名字；当成名字会把不相干的品牌合在一起。</summary>
    internal static bool IsGeneral(string name) => Endings.Contains(name) || Places.Contains(name) || name.Equals("OS", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("系列", StringComparison.Ordinal) || name.EndsWith("品牌", StringComparison.Ordinal) || name.EndsWith("旗下", StringComparison.Ordinal);

    internal void Add(IEnumerable<string> names)
    {
        foreach (var name in names.ToArray())
        {
            if (InsightText.Fold(name) is not { Length: > 0 } spelling || Spellings.Contains(spelling)) continue;
            Names.Add(name);
            Spellings.Add(spelling);
        }
    }

    /// <summary>不再把这个叫法算作它的；它自己的名字不能去掉。</summary>
    internal void Forget(string name)
    {
        if (Spellings.IndexOf(InsightText.Fold(name)) is not (> 0 and var at)) return;
        Names.RemoveAt(at);
        Spellings.RemoveAt(at);
    }

    /// <summary>这个名字指的是不是它：写法相同，或者只多了「家居」「上海」这类字，或者隔着空格多了系列名（「Google Pixel」）。</summary>
    internal bool GoesBy(string name) => Names.Any(other => InsightText.IsSame(name, other) || IsPart(name, other) || IsPart(other, name));

    /// <summary>「Google」是「Google Pixel」的一部分，「华日」是「华日家居」的一部分。</summary>
    internal static bool IsPart(string part, string whole)
    {
        static string Spaced(string name) => string.Concat(name.Trim().Select(value => char.IsWhiteSpace(value) ? ' ' : InsightText.Fold(value)));
        var (shorter, longer) = (Spaced(part), Spaced(whole));
        if (shorter.Length < 2 || longer.Length <= shorter.Length) return false;
        return longer.StartsWith(shorter, StringComparison.Ordinal) && (longer[shorter.Length] == ' ' || Endings.Contains(longer[shorter.Length..]))
            || longer.EndsWith(shorter, StringComparison.Ordinal) && (longer[^(shorter.Length + 1)] == ' ' || Places.Contains(longer[..^shorter.Length]));
    }
}

/// <summary>品牌名在回答里出现的一处，以及它是这句话说的对象还是拿来比较的。</summary>
internal sealed record InsightMention(InsightBrand Brand, int Start, int End, InsightRole Role)
{
    internal bool IsSubject => Role is InsightRole.Subject or InsightRole.Preferred;
}

/// <summary>一处品牌名在句子里的作用。</summary>
internal enum InsightRole
{
    /// <summary>说的就是它。</summary>
    Subject,

    /// <summary>说的是它，而且拿它代替别的品牌（「不如买某某」）。</summary>
    Preferred,

    /// <summary>只是拿来比较，看不出谁好（「比某某更轻」）。</summary>
    Compared,

    /// <summary>比较中更好的一方（「不如某某」）。</summary>
    Better,

    /// <summary>比较中更差的一方（「好于某某」）。</summary>
    Worse,

    /// <summary>看不出说的是它，还是用到它的那个品牌（「采用某某」「来自某某」）。</summary>
    Unclear
}

/// <summary>回答里的一段。</summary>
internal sealed record InsightPassage(InsightText Source, int Start, int End, string Text)
{
    internal FreeCheckInsightAnswer Answer => Source.Answer;

    /// <summary>用来核对模型写的话：每一行是单独的一句，「网点多⏎第一，保暖」说的不是「网点多第一」。</summary>
    internal string Sentences => Answer.Text[Start..End].Replace('\n', '。');

    /// <summary>回答里紧接着的话。</summary>
    internal string After(int length)
    {
        var end = Math.Min(Answer.Text.Length, End + length);
        return Answer.Text[End..(end > End && char.IsHighSurrogate(Answer.Text[end - 1]) ? end - 1 : end)].Trim();
    }
}

/// <summary>一条回答，以及已知的品牌名在其中出现的位置：判断一段话是不是原话、说的是哪个品牌。</summary>
internal sealed class InsightText
{
    // How far below its name a passage can still be about a brand.
    private const int NameReach = 300;
    private const int MaxJointLength = 24, MaxPlaces = 10, MaxSentence = 200;
    // With what follows in brackets a passage is not longer than one that may be shown.
    private const int MaxNoted = 90;
    private const int MaxHeading = 21, MaxAfter = 60;
    // A line with more bars is no table anybody made.
    private const int MaxColumns = 40;
    // Between names written next to each other: "vivo / OPPO", "小米（含 Redmi）", "Redmi Turbo 3 / iQOO Z9".
    private static readonly SearchValues<char> Joints = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 /、&+·.-（）()和与及或含");
    private static readonly (char Open, char Close)[] Brackets = [('（', '）'), ('(', ')'), ('“', '”'), ('「', '」'), ('《', '》'), ('【', '】')];
    // What stands around a name on its own line, with § for the name. Looked for in this order: "不逊于" says the opposite of "逊于". Whether lower or higher is better depends on what is measured.
    private static readonly Regex Equal = Role(@"(?:不逊色?于|不弱于|不输给?|不亚于|媲美|堪比|比肩|接近|低于|高于|超过)§");
    private static readonly Regex Preferred = Role("不如[买选看]§");
    private static readonly Regex Better = Role("(?:不如|不及|比不上|[略稍]逊于?|逊色?于|弱于|劣于|输给|落后于?|仅次于)§");
    private static readonly Regex Worse = Role("(?:好于|优于|强于|胜过|领先于?|而不是|而非|与其[买选]?)§");
    // "旗下有全季等品牌" and "旗下众多品牌" speak of the company, "旗下有机奶品牌" and "旗下有实力的电竞品牌" of the brand.
    private const string Several = "拥有|有(?:多|很多|不少|许多|众多|[^，。；]{1,6}等)|多(?:个|款|家|种|品牌)|众多|所有";
    private static readonly Regex Compared = Role(
        // "优先对比石头、追觅" is advice to look at them. 性价比, 占比, 同比 and the like end in the same character.
        "(?:对比§(?![、和与及的])|(?<![价占同环配对])比§|(?:相比于?|相较于?|比起|较之|对标|没有|继承了?|延续了?|源自于?|脱胎于|背靠|搭载了?|支持|缺少|兼容|接入|适配|连接)§"
        // "和小米相比", "与华为一样", "和钉钉、企业微信打通": behind 和, 与, 跟, 同 only. "青山牌相比白鹭牌更厚" is about 青山牌, and "和美的同样重视售后" about both.
        + "|[和与跟同]§(?:、[^，。；、]{1,8})?(?:相比|对比|比(?!较(?![，,。：:]|起来|下来|的话|之下|之后|后|一下|而言|$))|相较|一样|类似|相当(?![\u4E00-\u9FFF])|相近|相同|差不多|齐名|对标|竞争|同(?:为|属|是|价位|级)|联合|合作|共同|共享|互传|互联|互通|打通)"
        // "iQOO：vivo 旗下，散热好" is about iQOO, "青山牌旗下系列多" about 青山牌. "荣耀从华为独立后" is about 荣耀.
        + "|§(?:(?:集团)?旗下|系子品牌|的?子品牌)(?:$|[^\\p{L}\\p{N}]|(?!" + Several + ")[^，。；]{0,6}品牌(?:$|[^\\p{L}\\p{N}]))|从§(?:独立|分出|分拆|拆分|剥离)|§的?平替|(?:喜欢|想要|已有|习惯)[^，。；]{0,8}§(?:生态|粉丝|体验)|比同(?:价位|级别|级|配置|档)的?§)");
    // "大型集团都采用用友" recommends it, "高端型号多采用三星屏幕" does not; "这款来自苏泊尔" is made by it, "屏幕来自三星" is not. Nobody gets what stands there.
    // Nor what comes behind "华住旗下品牌全季": that is about 全季. "旗下品牌多" and "旗下有全季等品牌" are about 华住.
    private static readonly Regex Unclear = Role("(?:采用了?|来自于?|出自于?)§|§(?:集团)?旗下的?(?!" + Several + ")[^，。；]{0,6}品牌(?!多|很多|较多|众多|丰富|矩阵|包括|有|覆盖|线|超|数量|如|从|遍布|分布|齐全|都)");
    private static readonly Regex GoogleServices = Role("^(?:服务|框架|全家桶|play)");
    private static Regex Role(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
    // Heads of columns and labels: plain alternatives take one step for each character, so they need no limit and never throw.
    private static Regex Words(string pattern) => new(pattern, RegexOptions.CultureInvariant);
    private static readonly Regex RowNames = Words("品牌|型号|机型|车型|产品(?!类型|类别|线|定位|特点)|名称|首选|推荐(?!理由|指数|场景|预算|人群|度|等级|原因|搭配)"),
        RivalNames = Words("对标|竞品|备选|次选"), Substitutes = Words("替代|平替"), Unchosen = Words("其他|其它|不推荐|不建议"), Choices = Words("首选|推荐(?!理由|指数|场景|预算|人群|度|等级|原因|搭配)");
    private const string Strengths = "优点|优势|亮点|长处|强项|长板", Weaknesses = "缺点|不足|短板|劣势|劝退|注意|留意|槽点|弱点";
    private static readonly Regex Strength = Words(Strengths), Weakness = Words(Weaknesses),
        // A label of its own: neither "没有明显短板：" nor "预算不足的话：", and "优缺点：" says both.
        Side = Words($"(?<![\\p{{L}}\\p{{N}}])(?:核心|主要|明显|相对|最大的?|突出的?|它的)?(?:{Strengths}|{Weaknesses})(?:点|事项|在于|是)?[：:]"),
        Turn = Words("(?<!不)但|不过|(?<!不)只是|可惜|然而"), Apart = Words("前者|后者|分别|各自");
    // What a maker buys from another one. Neither goods of their own (涂料) nor words for software (系统, 平台), which are recommended with 采用 as well.
    private static readonly Regex Parts = Words("面板|屏|芯片|处理器|传感器|主摄|长焦|镜头|电池|电芯|内存|闪存|材料|智驾|智能驾驶|座舱|压缩机|电机|马达|轴承|机芯|发动机|变速箱|轮胎|音响|扬声器|面料|羽绒|拉链|鞋底|中底|铰链|代工"), Advice = Words("建议|推荐|优先|首选|可以");
    // Words whose last character is the first of a brand's name: "完美的" does not name 美的, "价格力度" not 格力, "使用友好" not 用友, 《王者荣耀》 is a game. Where the brand is meant, the character stands twice.
    private static readonly HashSet<string> Swallowing = new(["完美", "精美", "优美", "唯美", "甜美", "更美", "最美", "很美", "绝美", "审美", "鲜美", "媲美", "柔美", "适宜", "便宜", "安全", "兼顾", "照顾", "地方", "官方", "对方", "双方", "一方",
        "值得", "觉得", "获得", "取得", "清洁", "整洁", "例如", "比如", "假如", "诸如", "不如", "轻松", "放松", "宽松", "蓬松", "价格", "规格", "合格", "风格", "严格", "使用", "易用", "好用", "耐用", "家用", "商用", "通用", "实用", "适用", "应用", "利用", "采用", "费用",
        "访问", "提问", "不同", "相同", "共同", "如同", "内容", "包容", "思维", "多维", "纤维", "运维", "中国", "全国", "各国", "美国", "韩国", "德国", "法国", "北京", "没有", "只有", "具有", "拥有", "个人", "本人",
        "不太", "千万", "百万", "一百", "广大", "强大", "唯一", "统一", "甚至", "林匹", "者荣", "小石", "碎石", "大石"], StringComparer.Ordinal);
    // Where another word ends right before the name after all: "其中|国窖", "例如|同仁堂", "或者|荣耀".
    private static readonly HashSet<string> WordEnds = new(["其中", "国内", "特价", "或者", "例如", "比如", "诸如", "号如", "牌如", "业如", "（如", "(如"], StringComparer.Ordinal);
    // A name does not run across these, also not over the end of a line.
    private static readonly SearchValues<char> Breaks = SearchValues.Create("\n，。、；：！？,;:!?()（）“”\"|/"), ClauseEnds = SearchValues.Create("\n，。；：！？,;:!?|");

    private readonly string folded;
    // Index in the text for every character of the folded form, which has no white space.
    private readonly int[] positions;
    private readonly InsightMention[] mentions;

    internal FreeCheckInsightAnswer Answer { get; }

    internal InsightText(FreeCheckInsightAnswer answer, IReadOnlyList<InsightBrand> brands)
    {
        Answer = answer;
        var text = new StringBuilder(answer.Text.Length);
        var map = new List<int>(answer.Text.Length);
        for (var index = 0; index < answer.Text.Length; index++)
        {
            if (IsIgnored(answer.Text[index])) continue;
            text.Append(Fold(answer.Text[index]));
            map.Add(index);
        }
        (folded, positions) = (text.ToString(), [.. map]);
        // The longest name at a place wins: "欧派克" does not name 欧派.
        var end = -1;
        mentions = [.. brands.SelectMany(Mentions).OrderBy(mention => mention.Start).ThenByDescending(mention => mention.End).Where(mention =>
        {
            if (mention.End <= end) return false;
            end = mention.End;
            return true;
        })];
        // "不如苹果、小米顺滑" compares with both.
        for (var index = 1; index < mentions.Length; index++)
            if (mentions[index].Role == InsightRole.Subject && !mentions[index - 1].IsSubject
                && Gap(mentions[index - 1].End, mentions[index].Start) is "/" or "、" or "和" or "与" or "及" or "或")
                mentions[index] = mentions[index] with { Role = mentions[index - 1].Role };
    }

    /// <summary>显示用的那个名字在这条回答里的写法（「VIVO」写成「vivo」）；没有时为空。</summary>
    internal string? NameOf(InsightBrand brand) => mentions.Where(mention => mention.Brand == brand).Select(mention => Answer.Text[mention.Start..mention.End])
        .FirstOrDefault(name => IsSame(name, brand.Name));

    internal bool Names(InsightBrand brand) => mentions.Any(mention => mention.Brand == brand);

    /// <summary>有没有这几个字；忽略空白与标点样式。</summary>
    internal bool Says(string words) => Fold(words) is { Length: > 0 } wanted && folded.Contains(wanted, StringComparison.Ordinal);

    /// <summary>两个品牌有没有并列写着（「小米、Redmi」）：并列的是两个品牌，不是一个品牌的两种叫法。</summary>
    internal bool Lists(InsightBrand one, InsightBrand other) => Enumerable.Range(1, Math.Max(0, mentions.Length - 1)).Any(index =>
        (mentions[index - 1].Brand == one && mentions[index].Brand == other || mentions[index - 1].Brand == other && mentions[index].Brand == one)
        && Gap(mentions[index - 1].End, mentions[index].Start) is "、" or "和" or "与" or "及");

    private string Gap(int from, int to) => from < to && to - from <= MaxJointLength ? Answer.Text[from..to].Trim() : "";

    /// <summary>写成“realme（真我）”“小米（米家）”的两个名字，以及它们是不是一个用拉丁字母、另一个不用。</summary>
    internal IEnumerable<(InsightBrand First, InsightBrand Second, bool IsInTwoScripts)> Aliases()
    {
        for (var index = 1; index < mentions.Length; index++)
        {
            var (one, other) = (mentions[index - 1], mentions[index]);
            if (one.Brand == other.Brand || one.End > other.Start) continue;
            // Only brackets say so: side by side stand a company and its second brand as well ("美的 COLMO").
            if (Answer.Text[one.End..other.Start].Trim() is "（" or "("
                && other.End < Answer.Text.Length && Answer.Text[other.End] is '）' or ')')
                yield return (one.Brand, other.Brand, IsLatin(Answer.Text[one.Start..one.End]) != IsLatin(Answer.Text[other.Start..other.End]));
        }
    }

    /// <summary>这个名字是不是和已知的品牌并列写着（「源氏木语、联邦」里的「联邦」）。</summary>
    /// <param name="name">经过 <see cref="Fold(string)"/> 的名字。</param>
    internal bool IsListed(string name)
    {
        bool IsNext(int from, int to) => from < to && Answer.Text[from..to].Trim() is "、" or "/" or "和" or "与" or "及" or "或";
        for (var at = folded.IndexOf(name, StringComparison.Ordinal); at >= 0; at = folded.IndexOf(name, at + name.Length, StringComparison.Ordinal))
        {
            var (start, end) = (positions[at], positions[at + name.Length - 1] + 1);
            // "银行" does not stand alone in "工商银行、北京银行", nor "大众" in "联邦、大众款".
            if (IsEdge(start - 1) && IsEdge(end) && mentions.Any(mention => IsNext(mention.End, start) || IsNext(end, mention.Start))) return true;
        }
        return false;
    }

    // Where a word begins or ends, as far as one character tells.
    private bool IsEdge(int at) => at < 0 || at >= Answer.Text.Length || !char.IsLetterOrDigit(Answer.Text[at]) || Answer.Text[at] is '和' or '与' or '及' or '或' or '等' or '的';

    /// <summary>有没有这个型号；“Neo8”不算“Neo88”，也不算“XNeo8”。</summary>
    /// <param name="name">不含空白的小写形式。</param>
    internal bool HasModel(string name)
    {
        // At least one letter or character before the number, and it starts where a word starts.
        if (name.Length == 0 || char.IsAsciiDigit(name[0]) || char.IsPunctuation(name[0])) return false;
        for (var at = folded.IndexOf(name, StringComparison.Ordinal); at >= 0; at = folded.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var (start, end) = (positions[at], positions[at + name.Length - 1] + 1);
            var isWhole = char.IsAsciiLetter(name[0]) ? start == 0 || !IsWord(Answer.Text[start - 1]) : mentions.Any(mention => mention.Start == start);
            if (isWhole && !(end < Answer.Text.Length && char.IsAsciiDigit(Answer.Text[end]))) return true;
        }
        return false;
    }

    /// <summary>找到模型声称的原话，返回它在回答里的每一处原文；没有时为空数组。</summary>
    internal IReadOnlyList<InsightPassage> Find(string? quote)
    {
        if (Places(Fold(quote ?? "")) is { Count: > 0 } places) return places;
        // Models put the heading in front of a sentence below it ("荣耀：系统稳定……").
        var colon = (quote ?? "").AsSpan().IndexOfAny('：', ':');
        return colon < 0 ? [] : Places(Fold(quote![(colon + 1)..]));
    }

    private List<InsightPassage> Places(string wanted)
    {
        var places = new List<InsightPassage>();
        if (wanted.Length == 0) return places;
        for (var at = folded.IndexOf(wanted, StringComparison.Ordinal); at >= 0 && places.Count < MaxPlaces; at = folded.IndexOf(wanted, at + 1, StringComparison.Ordinal))
        {
            var (start, end) = (positions[at], positions[at + wanted.Length - 1] + 1);
            // A pair of surrogates folds to itself, so both halves are in or out together unless the model cut one. Nor may it begin or end inside a number.
            if (char.IsLowSurrogate(Answer.Text[start]) || char.IsHighSurrogate(Answer.Text[end - 1]) || SplitsNumber(start) || SplitsNumber(end)) continue;
            // Punctuation is not compared, so a bracket at either end has to be brought back: "最轻（215g）", and then the one around it: "（「电竞级触控」）".
            foreach (var (open, close) in Brackets.Concat(Brackets))
            {
                var inside = Answer.Text.AsSpan(start..end);
                if (inside.Count(open) > inside.Count(close) && end < Answer.Text.Length && Answer.Text[end] == close) end++;
                else if (inside.Count(close) > inside.Count(open) && start > 0 && Answer.Text[start - 1] == open) start--;
            }
            if (Answer.Text.AsSpan(start..end).Count('"') % 2 == 1)
            {
                if (end < Answer.Text.Length && Answer.Text[end] == '"') end++;
                else if (start > 0 && Answer.Text[start - 1] == '"') start--;
            }
            end = WithoutHeading(start, end);
            // "-30 度"
            if (start > 0 && char.IsAsciiDigit(Answer.Text[start]) && Answer.Text[start - 1] is '-' or '−' && (start == 1 || !char.IsLetterOrDigit(Answer.Text[start - 2]))) start--;
            end = WithNote(start, end);
            places.Add(new(this, start, end, Answer.Text[start..end].Replace('\n', ' ').Trim()));
        }
        return places;
    }

    // "售后网点多。\n2. 美的": the last line has only a name and belongs to what comes next. Behind a colon it is the answer to the line above ("国内商务首选：\n华为 Mate 90").
    private int WithoutHeading(int start, int end)
    {
        var last = Answer.Text.LastIndexOf('\n', end - 1, end - start);
        return last > start && end - last <= MaxHeading && (end == Answer.Text.Length || Answer.Text[end] == '\n') && !Answer.Text.AsSpan((last + 1)..end).ContainsAny(Breaks)
            && Answer.Text[last - 1] is not ('：' or ':') && IsAboutAnother() ? last : end;

        // Not one more line about the same brand.
        bool IsAboutAnother() => In((last + 1, end)).Select(mention => mention.Brand).ToArray() is { Length: > 0 } named
            && !(Subjects((start, last)) is { Length: > 0 } above ? above : Around(start)).Any(mention => named.Contains(mention.Brand));
    }

    // "不支持 5G（新机型已逐步恢复）": what follows in brackets belongs to what is said, and leaving it out can be unfair. Only when it does no harm to the passage itself.
    private int WithNote(int start, int end)
    {
        if (end >= Answer.Text.Length || Answer.Text[end] is not ('（' or '(')) return end;
        var close = Answer.Text.AsSpan(end + 1).IndexOfAny("（(）)\n") is >= 0 and var at ? end + 1 + at : -1;
        if (close < 0 || Answer.Text[close] is not ('）' or ')') || close >= start + MaxNoted || FreeCheckInsightWording.IsContact(Answer.Text[end..close])) return end;
        var named = In((end, close)).Select(mention => mention.Brand).ToArray();
        // Another brand in the note would change whom the passage is about, except as an example of what is said ("起售价更低（如荣耀 Magic8）").
        return named.Length == 0 || Answer.Text.AsSpan(end + 1, close - end - 1).TrimStart() is var note && (note.StartsWith("如") && !note.StartsWith("如果") && !note.StartsWith("如需") || note.StartsWith("例如") || note.StartsWith("比如")) || (Subjects((start, end)) is { Length: > 0 } subjects ? subjects : Around(start)).Select(mention => mention.Brand).ToHashSet().IsSupersetOf(named) ? close + 1 : end;
    }

    private bool SplitsNumber(int at)
    {
        bool IsDigit(int index) => index >= 0 && index < Answer.Text.Length && char.IsAsciiDigit(Answer.Text[index]);
        bool IsPoint(int index) => index > 0 && index < Answer.Text.Length && Answer.Text[index] is ',' or '.';
        return IsDigit(at - 1) && IsDigit(at) || IsPoint(at - 1) && IsDigit(at - 2) && IsDigit(at) || IsPoint(at) && IsDigit(at - 1) && IsDigit(at + 1);
    }

    /// <summary>这一段说的是不是这个品牌。</summary>
    /// <remarks>
    /// 里面有品牌名时看有没有它；没有时看前面最后提到的是不是它（连着写在一起的几个都算），而且离得不远；表格里先看这一列的表头，再看这一行左边最近的品牌。
    /// 只拿来比较的品牌不算说的对象，除非 <paramref name="also"/> 说明那种比较也算（「不如某某」是在夸某某）。
    /// </remarks>
    /// <param name="brand">品牌。</param>
    /// <param name="rival">和它对比的品牌：两个连着写在一起时分不清说的是谁，不算。</param>
    /// <param name="passage">回答里的一段。</param>
    /// <param name="also">也算数的比较。</param>
    internal bool IsAbout(InsightBrand brand, InsightBrand? rival, InsightPassage passage, InsightRole also = InsightRole.Subject)
    {
        static bool Has(IEnumerable<InsightMention> among, InsightBrand? wanted) => among.Any(mention => mention.Brand == wanted);
        var inside = In((passage.Start, passage.End)).ToArray();
        if (inside.Any(mention => mention.Brand == brand && (mention.IsSubject || mention.Role == also))) return true;
        if (inside.Any(mention => mention.IsSubject || mention.Role == InsightRole.Unclear)) return false;
        var above = Around(passage.Start);
        return Has(above, brand) && !Has(above, rival);
    }

    /// <summary>这一段是不是在说别的品牌更好（「不如某某」「不如买某某」）。</summary>
    internal bool PrefersOther(InsightBrand brand, InsightPassage passage)
    {
        var preferred = In((passage.Start, passage.End)).Where(mention => mention.Role is InsightRole.Better or InsightRole.Preferred).Select(mention => mention.Brand).ToArray();
        return preferred.Length > 0 && !preferred.Contains(brand);
    }

    /// <summary>这一段里和它并列写着的其他品牌（「用友、金蝶的云产品」）。又单独说到其中一个的（「甲和乙里，甲更好」「甲和乙都行，乙贵一些」）不算。</summary>
    internal IEnumerable<InsightBrand> Beside(InsightBrand brand, InsightPassage passage)
    {
        var subjects = Subjects((passage.Start, passage.End));
        if (subjects.Count(mention => mention.Brand == brand) != 1) return [];
        var first = Array.FindIndex(subjects, mention => mention.Brand == brand);
        var last = first;
        bool IsBeside(int left) => Gap(subjects[left].End, subjects[left + 1].Start) is "、" or "/" or "和" or "与" or "及";
        while (first > 0 && IsBeside(first - 1)) first--;
        while (last < subjects.Length - 1 && IsBeside(last)) last++;
        if (Apart.IsMatch(passage.Text)) return [];
        // "石头和追觅清洁力都强，追觅噪音大一些", or right after the passage "不过追觅噪音大": the second look left it out for that.
        bool IsTakenBack(InsightBrand other) => In((passage.Start, passage.End)).Count(mention => mention.Brand == other) > 1
            || In((passage.End, Math.Min(Answer.Text.Length, passage.End + MaxAfter))).Any(mention => mention.Brand == other && Turn.IsMatch(Answer.Text[passage.End..mention.Start]));
        return subjects[first..(last + 1)].Select(mention => mention.Brand).Where(other => other != brand && !IsTakenBack(other)).Distinct();
    }

    /// <summary>回答把这一段写在「优点」（true）还是「缺点」「注意」（false）下面：看表头，或者同一句话前面的标签。没有标明，或者两边都有时为空。</summary>
    internal bool? IsStrength(InsightPassage passage)
    {
        static bool? SideOf(string label) => label.Contains("优缺", StringComparison.Ordinal) ? null : (Strength.IsMatch(label), Weakness.IsMatch(label)) switch { (true, false) => true, (false, true) => false, _ => null };
        var line = LineAt(passage.Start);
        if (Table(passage.Start) is { } table) return SideOf(TextOf(Cell(LineAt(table.Start), Answer.Text.AsSpan(line.Start, passage.Start - line.Start).Count('|'))));
        // The label may be part of the passage. It holds for its own sentence, and up to a "但": "优点：性能强，但广告多".
        if (Side.Matches(Answer.Text[line.Start..passage.End]).LastOrDefault(label => line.Start + label.Index <= passage.Start) is not { } before) return null;
        var from = line.Start + before.Index + before.Length;
        return Side.IsMatch(Answer.Text[from..passage.End]) || from < passage.Start && Answer.Text[from..passage.Start].Contains('。') || Turn.IsMatch(Answer.Text[from..passage.End]) ? null : SideOf(before.Value);
    }

    /// <summary>这一段和它前面属于同一句话的部分。</summary>
    internal string SentenceTo(InsightPassage passage)
    {
        var from = passage.Start == 0 ? 0 : Answer.Text.LastIndexOfAny(['。', '！', '？', '!', '?', '；', ';', '\n'], passage.Start - 1) + 1;
        return Answer.Text[Math.Max(from, passage.Start - MaxSentence)..passage.End].Replace('\n', ' ');
    }

    private InsightMention[] Above(int start)
    {
        var subjects = mentions.Where(mention => mention.Start < start && (mention.IsSubject || mention.Role == InsightRole.Unclear)).ToArray();
        // "门店多（白鹭牌更多），换货方便": what is said in passing does not change whom the text is about.
        while (subjects.Length > 1 && IsAside(subjects[^2], subjects[^1]) && Answer.Text.AsSpan(Math.Min(subjects[^1].End, start)..start).ContainsAny('）', ')')) subjects = subjects[..^1];
        // Then come those that only deliver a part, and "车企都采用宁德时代" in the section of 宁德时代 itself.
        while (subjects.Length > 0 && subjects[^1].Role == InsightRole.Unclear && start - subjects[^1].End <= NameReach
            && (subjects.Length > 1 && subjects[^2].Brand == subjects[^1].Brand || !Reaches(subjects[^1]))) subjects = subjects[..^1];
        if (subjects.Length == 0 || subjects[^1].Role == InsightRole.Unclear || start - subjects[^1].End > NameReach) return [];
        // The last row of a table is not about what is written below the table, unless the table is one brand's own ("小米", then its models, then what they have in common).
        if (Table(subjects[^1].Start) is { } table) return Above(table.Start) is { Length: > 0 } heading && heading.Concat(Subjects(table)).All(mention => mention.Brand == heading[0].Brand) ? heading : [];
        var first = subjects.Length - 1;
        while (first > 0 && IsJoined(subjects[first - 1].End, subjects[first].Start)) first--;
        return subjects[first..];

        // Behind the sentence with "采用三星面板" or "电池来自比亚迪" the text goes on about the brand of the section, and so it does behind "海尔旗下的高端品牌之一".
        // Behind "第二款来自苏泊尔", "建议采用用友" or "华住旗下品牌全季" it does not, or need not.
        bool Reaches(InsightMention mention)
        {
            if (!Answer.Text.AsSpan(Math.Min(mention.End, start)..start).ContainsAny('。', '；', '\n')) return true;
            var from = Answer.Text.AsSpan(0, mention.Start).LastIndexOfAny(ClauseEnds) + 1;
            var to = Answer.Text.AsSpan(mention.End).IndexOfAny(ClauseEnds) is >= 0 and var next ? mention.End + next : Answer.Text.Length;
            var clause = Answer.Text[from..to];
            return !(Parts.IsMatch(clause) && !Advice.IsMatch(clause) || clause.EndsWith("品牌之一", StringComparison.Ordinal));
        }
    }

    // In brackets that opened after another brand on the same line, and not as part of its name ("小米（含 Redmi）").
    private bool IsAside(InsightMention before, InsightMention mention)
    {
        if (mention.Start <= before.End || IsJoined(before.End, mention.Start)) return false;
        var between = Answer.Text.AsSpan(before.End..mention.Start);
        return !between.Contains('\n') && between.LastIndexOfAny('（', '(') > between.LastIndexOfAny('）', ')');
    }

    private bool IsJoined(int from, int to)
    {
        if (to <= from) return true;
        if (to - from > MaxJointLength) return false;
        var gap = Answer.Text[from..to];
        // "vivo（蔡司）和 OPPO（哈苏）": what stands in brackets says something about the first name only.
        if (gap.StartsWith('（') && gap.IndexOf('）') is > 0 and var close) gap = gap[(close + 1)..];
        return !gap.AsSpan().ContainsAnyExcept(Joints);
    }

    // Whom the text at this place is about, going by what stands around it.
    private InsightMention[] Around(int at)
    {
        if (Table(at) is not { } table) return Above(at);
        var row = LineAt(at);
        var column = Answer.Text.AsSpan(row.Start, at - row.Start).Count('|');
        if (Answer.Text.AsSpan(row.Start, row.End - row.Start).Count('|') is var last && last > MaxColumns) return [];
        string Head(int index) => TextOf(Cell(LineAt(table.Start), index));
        if (column > 0 && Subjects(Cell(LineAt(table.Start), column)) is { Length: > 0 } head) return head;
        var hasName = false;
        for (var left = column - 1; left >= 0; left--)
        {
            // "车型 | 对标车型 | 亮点", "需求 | 首选 | 平价替代 | 理由": the row is about the first of the two. In "品牌 | 平价替代 | 理由" it can be either, so it is about nobody.
            var isSubstitute = left > 0 && IsOther(Substitutes, left);
            if (left > 0 && IsOther(RivalNames, left) || isSubstitute && Enumerable.Range(0, left).Any(before => Choices.IsMatch(Head(before)))) continue;
            if (Subjects(Cell(row, left)) is { Length: > 0 } named) return isSubstitute && Subjects(row).Any(other => named.All(mention => mention.Brand != other.Brand)) ? [] : named;
            hasName |= RowNames.IsMatch(Head(left));
        }
        // "过冬 | 保暖 | 青山牌": what is asked for first. Where the row begins with a name that is not known, a brand further right is another one.
        for (var right = column + 1; right <= last && !hasName; right++)
            if (!Unchosen.IsMatch(Head(right)) && !IsOther(RivalNames, right) && !IsOther(Substitutes, right) && Subjects(Cell(row, right)) is { Length: > 0 } named) return named;
        // A table that names no brand goes on with the line above it: "青山牌", then its specifications. Below any other title it is about all of them.
        return In(table).Any() || table.Start == 0 ? [] : Above(table.Start) is { Length: > 0 } above && above[^1].End >= LineAt(table.Start - 1).Start ? above : [];

        // Whether that column names another brand than the one the row is about, and this column does not speak of it ("备选理由", "替代优势").
        bool IsOther(Regex kind, int index) => kind.IsMatch(Head(index)) && !kind.IsMatch(Head(column));
    }

    // From the head to the last row; null outside a table. The line below the head tells a table from a line that merely has bars in it.
    private (int Start, int End)? Table(int at)
    {
        bool IsRule((int Start, int End) line) => TextOf(line) == FreeCheckAnswerText.TableRuleLine;
        var end = LineAt(at);
        // From the head it is the next line, from everywhere else one above.
        var rule = IsRow(end) && end.End < Answer.Text.Length && LineAt(end.End + 1) is var below && IsRule(below) ? below : end;
        while (IsRow(rule) && !IsRule(rule) && rule.Start > 0) rule = LineAt(rule.Start - 1);
        if (!IsRule(rule) || rule.Start == 0) return null;
        while (end.End < Answer.Text.Length && LineAt(end.End + 1) is var next && IsRow(next)) end = next;
        return (LineAt(rule.Start - 1).Start, end.End);
    }

    private IEnumerable<InsightMention> In((int Start, int End) range) => mentions.Where(mention => mention.Start >= range.Start && mention.End <= range.End);

    private InsightMention[] Subjects((int Start, int End) range) => [.. In(range).Where(mention => mention.IsSubject)];

    private string TextOf((int Start, int End) range) => Answer.Text[range.Start..range.End];

    private bool IsRow((int Start, int End) line) => Answer.Text.AsSpan(line.Start, line.End - line.Start).Contains('|');

    private (int Start, int End) LineAt(int at)
    {
        var from = at == 0 ? 0 : Answer.Text.LastIndexOf('\n', at - 1) + 1;
        var to = Answer.Text.IndexOf('\n', at);
        return (from, to < 0 ? Answer.Text.Length : to);
    }

    private (int Start, int End) Cell((int Start, int End) line, int column)
    {
        var from = line.Start;
        for (; column > 0; column--)
        {
            var bar = Answer.Text.IndexOf('|', from, line.End - from);
            if (bar < 0) return (line.End, line.End);
            from = bar + 1;
        }
        var end = Answer.Text.IndexOf('|', from, line.End - from);
        return (from, end < 0 ? line.End : end);
    }

    private IEnumerable<InsightMention> Mentions(InsightBrand brand)
    {
        foreach (var name in brand.Spellings)
            for (var at = folded.IndexOf(name, StringComparison.Ordinal); at >= 0; at = folded.IndexOf(name, at + name.Length, StringComparison.Ordinal))
            {
                var (start, end) = (positions[at], positions[at + name.Length - 1] + 1);
                if (Answer.Text.AsSpan(start, end - start).ContainsAny(Breaks)) continue;
                // "AI" is not named by "OpenAI", but TCL is by "TCL98Q10" and vivo by "vivoX300"; 360 is not named by "3600".
                if (IsWord(name[0]) && start > 0 && IsWord(Answer.Text[start - 1]) || IsWord(name[^1]) && !EndsAt(end)) continue;
                if (start > 0 && Swallowing.Contains(Answer.Text[(start - 1)..(start + 1)]) && !(start > 1 && WordEnds.Contains(Answer.Text[(start - 2)..start]))) continue;
                if (brand.LearnedNames.Contains(name) && !IsEdge(start - 1)) continue;
                yield return new(brand, start, end, RoleOf(start, end));
            }
    }

    // Whether a Latin word or a number ends here.
    private bool EndsAt(int at)
    {
        var text = Answer.Text;
        if (at >= text.Length || !IsWord(text[at])) return true;
        return char.IsAsciiDigit(text[at]) ? !char.IsAsciiDigit(text[at - 1]) : char.IsAsciiLetterUpper(text[at]) && char.IsAsciiLetterLower(text[at - 1]);
    }

    private InsightRole RoleOf(int start, int end)
    {
        // Not over the end of a line: "主流品牌对比" is the heading above the first brand.
        var before = Answer.Text.AsSpan(Math.Max(0, start - 10)..start);
        before = before[(before.LastIndexOf('\n') + 1)..].TrimEnd();
        var after = Answer.Text.AsSpan(end..Math.Min(Answer.Text.Length, end + 14));
        if (after.IndexOf('\n') is >= 0 and var line) after = after[..line];
        var around = $"{before}§{after.TrimStart()}";
        try
        {
            // What a phone from China lacks ("谷歌服务缺失"), not what Google is like.
            if (Fold(Answer.Text[start..end]) is "谷歌" or "google" && GoogleServices.IsMatch(after.TrimStart())) return InsightRole.Compared;
            return Equal.IsMatch(around) ? InsightRole.Compared : Preferred.IsMatch(around) ? InsightRole.Preferred : Better.IsMatch(around) ? InsightRole.Better
                : Worse.IsMatch(around) ? InsightRole.Worse : Compared.IsMatch(around) ? InsightRole.Compared : Unclear.IsMatch(around) ? InsightRole.Unclear : InsightRole.Subject;
        }
        catch (RegexMatchTimeoutException) { return InsightRole.Compared; }
    }

    private static bool IsWord(char value) => char.IsAsciiLetterOrDigit(value);

    internal static bool IsLatin(string name) => !name.AsSpan().ContainsAnyExceptInRange('\0', '\u007F');

    internal static bool IsSame(string left, string right) => string.Equals(Fold(left), Fold(right), StringComparison.Ordinal);

    /// <summary>只留下文字、数字和有意义的符号，并统一大小写与全角半角，用来比较：模型常改动标点和空白，显示给访客的始终是回答里的原文。</summary>
    internal static string Fold(string text) => string.Concat(text.Where(value => !IsIgnored(value)).Select(Fold));

    // Emoji and other symbols count; "%" and "&" change what is said.
    private static bool IsIgnored(char value) => char.IsWhiteSpace(value) || char.IsControl(value) || char.IsPunctuation(value) && value is not ('%' or '％' or '&' or '＆')
        || value is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' or '\uFE0F' or '|' or '｜' or '~' or '～' or '`' or '^' or '−';

    // One character stays one character, so positions still match.
    internal static char Fold(char value) => char.ToLowerInvariant(value is >= '！' and <= '～' ? (char)(value - 0xFEE0) : value);
}
