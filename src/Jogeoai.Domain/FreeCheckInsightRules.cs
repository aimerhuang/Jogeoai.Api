using System.Text;
using System.Text.RegularExpressions;

namespace Jogeoai.Domain;

/// <summary>
/// 体检解读的核对规则，全部是纯函数。模型只负责概括和挑选；原话是否真的在回答里、说的是不是这个品牌、数字从哪里来、建议有没有依据，都在这里判断。
/// 不合格的条目去掉，不改写（只去掉句首的回答编号）。回答与访客填写的名称都是不可信文字，任何内容都不能让这里抛出异常。
/// 说的是谁见 <see cref="InsightText"/>，模型自己写的话见 <see cref="FreeCheckInsightWording"/>。
/// </summary>
public static class FreeCheckInsightRules
{
    /// <summary>少于这么多条回答时不生成解读。</summary>
    public const int MinAnswers = 2;

    /// <summary>每份体检最多尝试生成的次数；一次尝试包含几次模型调用。</summary>
    public const int MaxAttempts = 2;

    /// <summary>单条回答最多使用的长度（UTF-16）。</summary>
    public const int MaxAnswerLength = 6000;

    private const int MaxPoints = 3, MaxQuotes = 2, MaxNeeds = 6, MaxBrands = 6, MaxOthers = 8, MaxNames = 100;
    // The prompt asks for less; these are the limits the page and the PDF are laid out for.
    private const int PointLength = 40, FactLength = 60, NeedLength = 14, TitleLength = 26, HowLength = 110, BrandLength = 20;
    // The longest passage: more of an answer is only shown after registration.
    private const int MinQuoteLength = 6, MaxQuoteLength = 90;
    // Passages behind a need are not shown.
    private const int MaxEvidenceLength = 240;
    // Enough for the "缺点" that follows an "优点".
    private const int FollowingLength = 140;

    /// <summary>建议针对的情况。每一种都有系统自己能确认的条件，不满足的建议不采用。</summary>
    public static class Issues
    {
        /// <summary>依据的回答都没有提到本品牌。</summary>
        public const string Absent = "没提到你";
        /// <summary>依据的回答里有提到竞品的。</summary>
        public const string Competitor = "竞品被提到";
        /// <summary>依据的回答里有被引用来说明不足的。</summary>
        public const string Criticized = "说你不足";
        /// <summary>依据的回答里有被引用来说明具体事实的。</summary>
        public const string Unverified = "事实待核对";
        /// <summary>依据的回答都没有来源。</summary>
        public const string NoSource = "没有来源";
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);
    private static readonly Regex Markup = Pattern(@"[<>{}\[\]\\`#|]");
    private static readonly Regex Guess = Pattern(@"(?:如果|若|假如|要是).*(?:可能|也许|或许)");
    // True of every brand: "不同型号可能不同", "以合同为准".
    private static readonly Regex Generic = Pattern(@"不同(?:的)?[^，。；]{0,24}(?:可能|差异|差别|不同|不一|不完全一致|核实|核对|确认)|以[^，。；]{1,20}为准|因[^，。；]{1,8}而异");
    // An account rather than a brand: "jogeo888". "51Talk", "361度" and "999" are brands.
    private static readonly Regex Account = Pattern(@"^[a-z_-]{3,}\d{3,}$|^\d{5,}$");
    private static readonly Regex AiProducts = Pattern(@"AI|人工智能|大模型|智能助手|聊天机器人");
    private static readonly Regex ScriptChange = Pattern(@"(?<=[\u4E00-\u9FFF])\s+(?=[a-z])|(?<=[a-z])\s+(?=[\u4E00-\u9FFF])");
    private static readonly string[] PlatformNames =
        [.. AppChannelDefinition.Platforms.Select(platform => platform.DisplayName), .. ModelCatalog.All.Select(model => model.DisplayName), "元宝", "千问", "文心", "智谱", "清言"];

    /// <summary>整理一份已就绪的完整结果：每条有回答的检测对应一条，编号按提问与平台目录顺序排列。</summary>
    /// <param name="result">含回答全文的结果（unlocked）。</param>
    public static FreeCheckInsightRecord Record(FreeCheckResult result)
    {
        var answers = new List<FreeCheckInsightAnswer>();
        var unread = false;
        foreach (var cell in result.Report?.Matrix ?? [])
        {
            if (cell.Status != "done" || cell.Answer is not { } answer || cell.PromptIndex < 0 || cell.PromptIndex >= result.Prompts.Count) continue;
            string text;
            // An answer that cannot be cleaned in time is left out; the others are still worth reading.
            try { text = FreeCheckAnswerText.Lines(answer, MaxAnswerLength, result.BrandName, result.CompetitorName); }
            catch (RegexMatchTimeoutException) { text = ""; }
            if (text.Length > 0)
                answers.Add(new($"A{answers.Count + 1}", cell.PromptIndex, cell.Engine, cell.DisplayName, result.Prompts[cell.PromptIndex], text, cell.CitationCount,
                    cell.BrandMentioned, cell.CompetitorMentioned));
            else unread |= cell.BrandMentioned != false;
        }
        return new(result.BrandName, result.Category, result.CompetitorName, answers, unread);
    }

    /// <summary>每段原话在回答里的下文；找不到这段原话时为空。只给模型核对用，不显示。</summary>
    /// <param name="record">交给模型的内容。</param>
    /// <param name="picks">模型挑出的原话。</param>
    public static IReadOnlyList<string> Following(FreeCheckInsightRecord record, IEnumerable<FreeCheckPickDraft> picks)
    {
        var sources = record.Answers.ToDictionary(answer => answer.Id, answer => new InsightText(answer, []), StringComparer.OrdinalIgnoreCase);
        return [.. picks.Select(pick => Places(sources, pick.Sample, pick.Quote) is { Count: > 0 } places ? places[0].After(FollowingLength) : "")];
    }

    /// <summary>核对模型返回的内容并组成解读。</summary>
    /// <param name="record">交给模型的内容。</param>
    /// <param name="portrait">「怎么说这个品牌」与建议；这次调用失败时为空。</param>
    /// <param name="needs">买家需求；这次调用失败时为空。</param>
    public static FreeCheckInsightVerdict Check(FreeCheckInsightRecord record, FreeCheckPortraitDraft? portrait, IReadOnlyList<FreeCheckNeedDraft>? needs)
        => new Checker(record, portrait, needs ?? []).Check();

    private sealed record Point(string Text, List<InsightPassage> Passages);

    private sealed class Checker
    {
        private readonly FreeCheckInsightRecord record;
        private readonly FreeCheckPortraitDraft? portrait;
        private readonly IReadOnlyList<FreeCheckNeedDraft> needs;
        // The two of the check, then the others in the order the model named them. Only the model can tell which words are brands; whether and where they
        // stand in the answers is looked up here.
        private readonly InsightBrand own, competitor;
        private readonly List<InsightBrand> others = [];
        private readonly List<(InsightBrand One, InsightBrand Other)> claimed = [];
        // Those that may be shown as other brands of the market. The rest only marks where the part about one brand ends.
        private readonly HashSet<InsightBrand> listed = [], shown = [];
        private readonly Dictionary<string, InsightText> sources;
        // A name that asks to be contacted is checked like the model's own words.
        private readonly string[] typed;
        private readonly bool aboutAi;
        private readonly string vocabulary;
        private readonly IReadOnlySet<string> terms;
        private readonly Dictionary<string, int> dropped = new(StringComparer.Ordinal);
        private int kept;

        internal Checker(FreeCheckInsightRecord record, FreeCheckPortraitDraft? portrait, IReadOnlyList<FreeCheckNeedDraft> needs)
        {
            (this.record, this.portrait, this.needs) = (record, portrait, needs);
            typed = [.. new[] { record.BrandName, record.CompetitorName, record.Category }
                .Where(name => name.Length > 0 && !FreeCheckInsightWording.IsContact(name, [name])).OrderByDescending(name => name.Length)];
            aboutAi = Matches(AiProducts, record.Category) || PlatformNames.Any(platform => InsightText.IsSame(platform, record.BrandName) || InsightText.IsSame(platform, record.CompetitorName));
            vocabulary = InsightText.Fold(string.Join(' ', record.Answers.SelectMany(answer => new[] { answer.Text, answer.Question }).Concat(typed)));
            terms = FreeCheckInsightWording.TermsIn(record.Answers.SelectMany(answer => new[] { answer.Text, answer.Question }));
            (own, competitor) = (new([record.BrandName]), new([record.CompetitorName]));
            var (mine, theirs) = (Aliases(portrait?.BrandAliases, competitor), Aliases(portrait?.CompetitorAliases, own));
            own.Add(mine.ExceptBy(theirs.Select(InsightText.Fold), InsightText.Fold));
            competitor.Add(theirs.ExceptBy(mine.Select(InsightText.Fold), InsightText.Fold));
            Learn(portrait?.OtherBrands ?? [], listed);
            // The names of the two stand there as the visitor typed them: "TCL 电视" is no list of names.
            Learn(needs.SelectMany(need => need.Picks).Select(pick => pick.Brand).Where(name => Typed(name) is null), null);
            Complete();
            sources = Read();
            if (Unite()) sources = Read();
            while (Shorten()) sources = Read();
        }

        private Dictionary<string, InsightText> Read()
        {
            InsightBrand[] brands = [own, competitor, .. others];
            return record.Answers.ToDictionary(answer => answer.Id, answer => new InsightText(answer, brands), StringComparer.OrdinalIgnoreCase);
        }

        internal FreeCheckInsightVerdict Check()
        {
            // What no answer mentions cannot have been praised, whatever the model returns. "BOSS 直聘" is a mention of "BOSS直聘", also where the analysis is stricter.
            var known = record.BrandMentioned || sources.Values.Any(source => source.Names(own));
            var praised = Points(known ? portrait?.Praised : [], own, competitor, InsightRole.Better);
            var criticized = Points(known ? portrait?.Criticized : [], own, competitor, InsightRole.Worse);
            var strengths = Points(portrait?.CompetitorStrengths, competitor, own, InsightRole.Better);
            var facts = Points(known ? portrait?.ToVerify : [], own, competitor, InsightRole.Subject, [.. praised, .. criticized]);
            var open = record.OpenAnswers;
            var table = Needs(open);
            var mentioned = Mentioned(open);
            Point[] said = [.. praised, .. criticized, .. facts];
            var actions = Actions(portrait?.Actions, criticized, facts, Quotes(said));
            var insight = new FreeCheckInsight(Headline(known, praised, criticized), View(praised), View(criticized), View(strengths), View(facts), table, mentioned, open.Count, actions);
            var empty = said.Length + strengths.Count + table.Count + mentioned.Length + actions.Count == 0;
            return new(empty ? null : insight, empty ? 0 : kept, dropped);
        }

        // Put together from what stands below it, so it cannot say more than that. No quotation marks: on the page those mean the words of an answer.
        private string? Headline(bool known, List<Point> praised, List<Point> criticized)
        {
            if (!known) return $"这次采到的 {record.Answers.Count} 条回答里都没有出现 {record.BrandName} 这个名称。";
            string[] parts = [.. praised.Take(1).Select(point => "说你好的：" + point.Text), .. criticized.Take(1).Select(point => "说你不足的：" + point.Text)];
            return parts.Length == 0 ? null : string.Join('；', parts) + "。";
        }

        // said: what already stands on the page. A passage that is shown there is no news for the reader.
        private List<Point> Points(IReadOnlyList<FreeCheckPointDraft>? drafts, InsightBrand subject, InsightBrand rival, InsightRole also, IReadOnlyList<Point>? said = null)
        {
            var isPraise = also == InsightRole.Better;
            var points = new List<Point>();
            foreach (var draft in drafts ?? [])
            {
                if (points.Count == MaxPoints) { Drop("LIMIT"); continue; }
                var passages = new List<InsightPassage>();
                foreach (var quote in draft.Quotes)
                {
                    if (passages.Count == MaxQuotes) break;
                    var found = Find(quote.Sample, quote.Quote, MaxQuoteLength);
                    if (found.Count == 0) continue;
                    // A row of a table means nothing without its head.
                    if (found[0].Text.Contains('|')) { Drop("QUOTE_TABLE"); continue; }
                    if (FreeCheckInsightWording.IsContact(found[0].Text, typed)) { Drop("QUOTE_CONTACT"); continue; }
                    if (found[0].Text.Split(['。', '；', ';', '！', '？'], StringSplitOptions.RemoveEmptyEntries).All(clause => Matches(Generic, clause))) { Drop("QUOTE_GENERIC"); continue; }
                    if (found.FirstOrDefault(place => place.Source.IsAbout(subject, rival, place, also) && !(isPraise && place.Source.PrefersOther(subject, place))) is not { } passage)
                    {
                        Drop("QUOTE_OTHER_BRAND");
                        continue;
                    }
                    // "If a dealer near you recommends it, service may be easier" is said of a brand the answer does not know.
                    if (isPraise && Matches(Guess, passage.Source.SentenceTo(passage))) { Drop("QUOTE_GUESS"); continue; }
                    // "可按不同房型比较" from the column "选择时留意" is no praise.
                    if (also != InsightRole.Subject && passage.Source.IsStrength(passage) == !isPraise) { Drop("QUOTE_OTHER_SIDE"); continue; }
                    if (!passages.Any(other => other.Source == passage.Source && other.Start < passage.End && passage.Start < other.End)) passages.Add(passage);
                }
                if (passages.Count == 0) { Drop("NO_QUOTE"); continue; }
                if (said is not null && passages.All(passage => said.SelectMany(point => point.Passages).Any(other =>
                    other.Source == passage.Source && other.Start < passage.End && passage.Start < other.End))) { Drop("DUPLICATE"); continue; }
                var words = Quotes(passages);
                // A claim to check has to say which model, whose ranking and what figure.
                if (Accept(draft.Point, also == InsightRole.Subject ? FactLength : PointLength, words, words) is not { } text) continue;
                if (points.Any(other => other.Text == text)) { Drop("DUPLICATE"); continue; }
                points.Add(new(text, passages));
                kept++;
            }
            return points;
        }

        private List<FreeCheckInsightAction> Actions(IReadOnlyList<FreeCheckActionDraft>? drafts, List<Point> criticized, List<Point> facts, string quoted)
        {
            var actions = new List<FreeCheckInsightAction>();
            foreach (var draft in drafts ?? [])
            {
                if (actions.Count == MaxPoints) { Drop("LIMIT"); continue; }
                var basis = draft.Basis.Select(id => sources.GetValueOrDefault((id ?? "").Trim())).OfType<InsightText>().Distinct().ToArray();
                bool IsQuoted(List<Point> points) => points.SelectMany(point => point.Passages).Any(passage => basis.Contains(passage.Source));
                var grounded = basis.Length > 0 && draft.Issue?.Trim() switch
                {
                    Issues.Absent => basis.All(source => source.Answer.BrandMentioned == false && !source.Names(own)),
                    Issues.Competitor => basis.Any(source => source.Answer.CompetitorMentioned == true || source.Names(competitor)),
                    Issues.Criticized => IsQuoted(criticized),
                    Issues.Unverified => IsQuoted(facts),
                    Issues.NoSource => basis.All(source => source.Answer.CitationCount == 0),
                    _ => false
                };
                if (!grounded) { Drop("ACTION_NO_BASIS"); continue; }
                // A model named in the advice stands in one of the answers it is said to rest on.
                if (Accept(draft.Title, TitleLength, "", quoted, basis) is not { } title || Accept(draft.How, HowLength, "", quoted, basis) is not { } how) continue;
                // "These answers name no source" is only written when that is so.
                if (FreeCheckInsightWording.SaysUnsourced(title + how) && basis.Any(source => source.Answer.CitationCount != 0)) { Drop("TEXT_SOURCES"); continue; }
                if (actions.Any(other => other.Title == title)) { Drop("DUPLICATE"); continue; }
                var engines = basis.Select(source => source.Answer.Engine).ToHashSet(StringComparer.Ordinal);
                actions.Add(new(title, Sentence(how), [.. AppChannelDefinition.Platforms.Where(platform => engines.Contains(platform.Code)).Select(platform => platform.DisplayName)]));
                kept++;
            }
            return actions;
        }

        // Which brands stand together with a need. The model gives examples, so there is no number: a count of examples would look like a comparison.
        private List<FreeCheckInsightNeed> Needs(IReadOnlyList<FreeCheckInsightAnswer> open)
        {
            if (open.Count < MinAnswers) return [];
            var rows = new List<(string Need, HashSet<InsightBrand> Brands)>();
            foreach (var draft in needs)
            {
                var brands = new HashSet<InsightBrand>();
                var quoted = new StringBuilder();
                foreach (var pick in draft.Picks)
                {
                    if (pick.Fitting is { Count: 0 }) { Drop("NEED_NOT_SAID"); continue; }
                    var fitting = Fitting(pick);
                    if (fitting.Length == 0) { Drop("NOT_A_BRAND"); continue; }
                    var found = Find(pick.Sample, pick.Quote, MaxEvidenceLength);
                    if (found.Count == 0) continue;
                    if (!open.Contains(found[0].Answer)) { Drop("NAMED_QUESTION"); continue; }
                    var said = new HashSet<InsightBrand>();
                    foreach (var brand in fitting)
                        // "先比较用友、金蝶的云产品" says it of both, also when the second look names one of them only.
                        if (found.FirstOrDefault(place => place.Source.IsAbout(brand, null, place, InsightRole.Better) && !place.Source.PrefersOther(brand, place)) is { } passage)
                            said.UnionWith(passage.Source.Beside(brand, passage).Where(beside => beside == own || beside == competitor || shown.Contains(beside)).Append(brand));
                    if (said.Count == 0) { Drop("NEED_OTHER_BRAND"); continue; }
                    brands.UnionWith(said);
                    quoted.Append(found[0].Sentences).Append('。');
                }
                if (brands.Count == 0) { Drop("NO_QUOTE"); continue; }
                if (Accept(draft.Need, NeedLength, "", quoted.ToString()) is not { } need) continue;
                if (rows.FirstOrDefault(row => row.Need == need).Brands is { } same) same.UnionWith(brands);
                else if (rows.Count == MaxNeeds) Drop("LIMIT");
                else rows.Add((need, brands));
            }
            InsightBrand[] order = [own, competitor, .. others];
            FreeCheckInsightNeed[] table = [.. rows.Select(row => new FreeCheckInsightNeed(row.Need, [.. order.Where(row.Brands.Contains).Take(MaxBrands).Select(brand => Display(brand, open))]))];
            kept += table.Sum(row => row.Brands.Count);
            return [.. table];
        }

        // Counted in the answers themselves.
        private FreeCheckInsightBrand[] Mentioned(IReadOnlyList<FreeCheckInsightAnswer> open)
        {
            if (open.Count < MinAnswers) return [];
            // Names from the table of needs may be product lines ("iPhone") or belong to the visitor's own brand ("Redmi" for 小米); they count only when the model gave no list.
            var candidates = others.Where(brand => shown.Contains(brand) && (listed.Count == 0 || listed.Contains(brand)));
            FreeCheckInsightBrand[] brands = [.. candidates.Select(brand => (Brand: brand, Answers: open.Count(answer => sources[answer.Id].Names(brand)))).Where(brand => brand.Answers > 0)
                .OrderByDescending(brand => brand.Answers).Take(MaxOthers).Select(brand => new FreeCheckInsightBrand(Display(brand.Brand, open), brand.Answers))];
            kept += brands.Length;
            return brands;
        }

        // The two brands of the check as the visitor spelled them, the others as an answer does. Where the answers only use another name ("iPhone"), the brand's own stays.
        private string Display(InsightBrand brand, IReadOnlyList<FreeCheckInsightAnswer> open) => brand == own || brand == competitor ? brand.Name
            : open.Select(answer => sources[answer.Id].NameOf(brand)).FirstOrDefault(name => name is not null) ?? brand.Name;

        private string[] Aliases(IReadOnlyList<string>? names, InsightBrand rival) =>
            [.. (names ?? []).SelectMany(Entries).SelectMany(entry => entry.Others.Prepend(entry.Name)).Where(name => IsBrand(name) && !rival.GoesBy(name)).Take(MaxOthers)];

        // The model now and then forgets one of the usual names of a brand ("OnePlus" for 一加, "iPhone" for 苹果), or lists two of them as two brands.
        private void Complete()
        {
            foreach (var (names, spellings) in InsightAliases.For(record.Category))
            {
                // The name a brand goes by, also "Apple iPhone", but not one in its brackets: "小米（Redmi）" is not 红米.
                bool IsNamed(InsightBrand brand) => spellings.Contains(InsightText.Fold(brand.Name)) || brand.Name.Split(' ').All(word => spellings.Contains(InsightText.Fold(word)));
                InsightBrand[] same = [.. new[] { own, competitor }.Concat(others).Where(IsNamed)];
                // Nobody is called so. "小米手机" goes by one of the names, or the model says that a brand of the check does.
                if (same.Length == 0) same = [.. new[] { own, competitor }.Where(brand => names.Any(brand.GoesBy)).Take(1)];
                // And "小米（Redmi）" is 红米 as well, or what stands under 红米 would be said of the brand above. In "三菱电机（Mitsubishi）" the brackets hold a name that others share.
                if (same.Length == 0) same = [.. others.Where(brand => InsightAliases.Knows(brand.Name) && brand.Spellings.Any(spellings.Contains)).Take(1)];
                if (same.Length == 0) continue;
                foreach (var twice in same[1..]) Join(same[0], twice);
                InsightBrand[] rest = [.. new[] { own, competitor }.Concat(others).Where(brand => brand != same[0])];
                foreach (var name in names.Where(name => !rest.Any(brand => InsightText.IsSame(brand.Name, name))))
                {
                    foreach (var brand in rest) brand.Forget(name);
                    same[0].Add([name]);
                }
            }
        }

        // Two names the model listed apart are one brand when an answer writes "realme（真我）" or the list itself does ("巴塔哥尼亚（Patagonia）" beside "Patagonia"), unless they stand side by side
        // somewhere, as "小米、Redmi" do. In one script the brackets often hold a parent ("容声（海信）"), so both have to say it ("小米（米家）").
        private bool Unite()
        {
            var count = others.Count;
            var both = sources.Values.SelectMany(source => source.Aliases()).Where(pair => pair.IsInTwoScripts || claimed.Contains((pair.First, pair.Second)) || claimed.Contains((pair.Second, pair.First)))
                .Select(pair => (pair.First, pair.Second)).ToHashSet();
            foreach (var (first, second) in both.Concat(claimed.Where(pair => InsightText.IsLatin(pair.One.Name) != InsightText.IsLatin(pair.Other.Name))).Distinct().ToArray())
            {
                bool IsTyped(InsightBrand brand) => brand == own || brand == competitor;
                bool IsKnown(InsightBrand brand) => IsTyped(brand) || others.Contains(brand);
                if (first == second || !IsKnown(first) || !IsKnown(second) || sources.Values.Any(source => source.Lists(first, second))) continue;
                // Known from the list alone, a pair such as "COLMO（美的）" is two as soon as one answer speaks of both.
                if (!both.Contains((first, second)) && sources.Values.Any(source => source.Names(first) && source.Names(second))) continue;
                // For the two of the check the model was asked for other names. What it lists as another brand instead is one: "一加（OPPO）" names a parent.
                if (IsTyped(first) && listed.Contains(second) || IsTyped(second) && listed.Contains(first)) continue;
                // The two of the check stay (they are in no list), otherwise the one the model named first.
                var (stays, goes) = others.IndexOf(first) < others.IndexOf(second) ? (first, second) : (second, first);
                Join(stays, goes);
            }
            return others.Count < count;
        }

        // "源氏木语、联邦、曲美": beside another brand the short name of one the model wrote in full ("联邦家私") means that brand, and from then on it does in every answer.
        // One name can be the proof for the next, so this is repeated until nothing is added.
        private bool Shorten()
        {
            InsightBrand[] brands = [own, competitor, .. others];
            var found = brands.SelectMany(brand => brand.ShortNames.Select(name => (Brand: brand, Name: name)))
                .FirstOrDefault(entry => !brands.Any(brand => brand.Spellings.Contains(entry.Name)) && sources.Values.Any(source => source.IsListed(entry.Name)));
            found.Brand?.Learn(found.Name);
            return found.Brand is not null;
        }

        // What stands before the brackets says which brand an entry is about; what stands in them only adds ways to write it, unless it belongs to another brand or,
        // as in "海尔（冰箱）、美的（冰箱）", to several.
        private void Learn(IEnumerable<string?> names, HashSet<InsightBrand>? list)
        {
            var learned = new List<(InsightBrand Brand, string[] Others)>();
            foreach (var (name, more) in names.SelectMany(Entries).DistinctBy(entry => entry.Name + '\n' + string.Join('\n', entry.Others)).Take(MaxNames))
            {
                InsightBrand[] same = [.. new[] { own, competitor }.Concat(others).Where(brand => brand.GoesBy(name))];
                // Two brands in one name say nothing about either.
                if (same.Length > 1) continue;
                var brand = same.Length == 1 ? same[0] : new InsightBrand([name]);
                if (same.Length == 0) others.Add(brand);
                // "Google" for "Google Pixel"
                else brand.Add([name]);
                learned.Add((brand, [.. more.Where(other => !InsightText.IsSame(other, name))]));
                if (brand == own || brand == competitor) continue;
                if (IsBrand(name)) shown.Add(brand);
                list?.Add(brand);
            }
            var shared = learned.SelectMany(entry => entry.Others, (entry, name) => (Name: InsightText.Fold(name), entry.Brand)).Distinct().GroupBy(entry => entry.Name)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var (brand, more) in learned)
            {
                // "容声（冰箱）": a word of the category is no name either.
                string[] added = [.. more.Where(name => IsBrand(name) && !shared.Contains(InsightText.Fold(name)))];
                InsightBrand? Other(string name) => new[] { own, competitor }.Concat(others).FirstOrDefault(known => known != brand && known.GoesBy(name));
                InsightBrand[] known = [.. added.Select(Other).OfType<InsightBrand>().Distinct()];
                brand.Add(added.Where(name => Other(name) is null));
                // Whether they are one is decided below. "BBA（宝马、奥迪）" is a group.
                if (known.Length == 1) claimed.Add((brand, known[0]));
            }
        }

        private void Join(InsightBrand stays, InsightBrand goes)
        {
            if (!others.Remove(goes)) return;
            stays.Add(goes.Names);
            if (listed.Remove(goes) && others.Contains(stays)) listed.Add(stays);
            if (shown.Remove(goes) && others.Contains(stays)) shown.Add(stays);
        }

        // "vivo / OPPO" are two entries, "苹果（Apple、iPhone）" is one with two more names, and so is "苹果 Apple".
        private IEnumerable<(string Name, string[] Others)> Entries(string? text)
        {
            foreach (var entry in Split(text ?? ""))
            {
                var open = entry.IndexOfAny(['（', '(']);
                string[] inside = open < 0 ? [] : [.. Split(entry[(open + 1)..].TrimEnd('）', ')')).Select(Bare)];
                var name = Bare(open < 0 ? entry : entry[..open]);
                // "国产品牌（小米、华为）" is a group.
                if (name.EndsWith("品牌", StringComparison.Ordinal)) { foreach (var member in inside.Where(IsName)) yield return (member, []); continue; }
                // "荣耀 手机"
                while (name.LastIndexOf(' ') is > 0 and var space && InsightBrand.IsGeneral(name[(space + 1)..])) name = Bare(name[..space]);
                var parts = ScriptChanges(name);
                // "BOSS 直聘" is one name as long as no answer speaks of BOSS alone.
                if (parts.Length > 1 && !parts.Any(InsightBrand.IsGeneral) && Count(name) is > 0 and var whole && whole == Count(parts[0])) parts = [name, .. parts];
                string[] names = [.. parts.Concat(inside).Where(IsName)];
                if (names.Length > 0) yield return (names[0], [.. names[1..].Take(MaxOthers)]);
            }
        }

        private int Count(string name) => InsightText.Fold(name) is { Length: > 0 } wanted ? vocabulary.AsSpan().Count(wanted) : 0;

        // "13" is a model, "361" and "999" are brands.
        private static bool IsName(string text) => text.Length <= BrandLength * 2 && InsightText.Fold(text) is { Length: > 1 } name && (name.Length > 2 || !name.All(char.IsAsciiDigit)) && !Matches(Markup, text) && !InsightBrand.IsGeneral(text);

        // Without the signs around it: "★小米★", "“小米”".
        private static string Bare(string text)
        {
            var (from, to) = (0, text.Length);
            while (from < to && !char.IsLetterOrDigit(text[from])) from++;
            while (to > from && !char.IsLetterOrDigit(text[to - 1]) && text[to - 1] != '+') to--;
            return text[from..to];
        }

        // At the separators outside brackets.
        private static IEnumerable<string> Split(string text)
        {
            var (start, depth) = (0, 0);
            for (var index = 0; index <= text.Length; index++)
            {
                if (index < text.Length && text[index] is '（' or '(') depth++;
                else if (index < text.Length && text[index] is '）' or ')') depth = Math.Max(0, depth - 1);
                else if (index == text.Length || depth == 0 && text[index] is '/' or '、' or '，' or ',' or '；' or ';' or '|' or '\n')
                {
                    if (text[start..index].Trim() is { Length: > 0 } entry) yield return entry;
                    start = index + 1;
                }
            }
        }

        private InsightBrand? Typed(string? name) => name == record.BrandName ? own : name == record.CompetitorName ? competitor : null;

        private InsightBrand? Known(string? name)
        {
            if (Typed(name) is { } typed) return typed;
            var names = Entries(name).SelectMany(entry => entry.Others.Prepend(entry.Name)).Select(InsightText.Fold).ToArray();
            return new[] { own, competitor }.Concat(others.Where(shown.Contains)).FirstOrDefault(brand => names.Any(brand.Spellings.Contains));
        }

        // "OPPO、vivo、华为的门店最多" says it of all three, and a passage may be about another brand than the table had in mind: the second look names them as they stand in the passage.
        // Where it names none that is known ("Find X8"), the one of the table is meant.
        private InsightBrand[] Fitting(FreeCheckPickDraft pick)
        {
            InsightBrand[] brands = [own, competitor, .. others.Where(shown.Contains)];
            var names = new InsightText(new("", 0, "", "", "", string.Join('、', pick.Fitting ?? []), 0, null, null), brands);
            InsightBrand[] named = [.. brands.Where(names.Names)];
            return named.Length > 0 ? named : Known(pick.Brand) is { } brand ? [brand] : [];
        }

        private static string[] ScriptChanges(string name)
        {
            try { return [.. ScriptChange.Split(name).Select(Bare)]; }
            catch (RegexMatchTimeoutException) { return []; }
        }

        // Names of AI platforms, words of the category and groups are no brands of the market, unless the check is about them.
        private bool IsBrand(string name)
        {
            if (InsightText.IsSame(name, record.BrandName) || InsightText.IsSame(name, record.CompetitorName)) return true;
            if (name.Length is 0 or > BrandLength || Matches(Markup, name) || Matches(Account, name)) return false;
            // "其他国产品牌" is a group. What asks for contact is no name, although an answer may repeat it from the question.
            if (name.Contains("品牌", StringComparison.Ordinal) || FreeCheckInsightWording.IsContact(name)) return false;
            return InsightText.Fold(name) is { Length: > 0 } folded && (aboutAi || !PlatformNames.Any(platform => InsightText.IsSame(name, platform)))
                && !InsightText.Fold(record.Category).Contains(folded, StringComparison.Ordinal);
        }

        // Every place where the passage stands: the same words may be said about two brands.
        private IReadOnlyList<InsightPassage> Find(string? sample, string? quote, int maxLength)
        {
            var found = Places(sources, sample, quote);
            if (found.Count == 0) { Drop(sources.ContainsKey((sample ?? "").Trim()) ? "QUOTE_NOT_FOUND" : "SAMPLE_UNKNOWN"); return []; }
            if (found[0].Text.EnumerateRunes().Count() is var length && (length < MinQuoteLength || length > maxLength)) { Drop("QUOTE_LENGTH"); return []; }
            return found;
        }

        // What the model wrote itself: numbers only from the figures given, ranks only from the words quoted.
        private string? Accept(string? text, int maxLength, string figures, string quoted, IReadOnlyCollection<InsightText>? among = null)
        {
            var clean = FreeCheckInsightWording.Trim(text);
            var scope = new FreeCheckInsightWording.Scope(typed, [.. new[] { record.BrandName, record.CompetitorName }.Where(name => name.Length > 0)], record.Category, figures, quoted, terms, vocabulary,
                name => (among ?? sources.Values).Any(source => source.HasModel(name)),
                words => sources.Values.Any(source => source.Says(words)) || typed.Any(name => InsightText.IsSame(name, words)), aboutAi);
            if (FreeCheckInsightWording.Reject(clean, maxLength, scope) is not { } reason) return clean;
            Drop(reason);
            return null;
        }

        private static string Quotes(IEnumerable<Point> points) => Quotes(points.SelectMany(point => point.Passages));

        private static string Quotes(IEnumerable<InsightPassage> passages) => string.Join('。', passages.Select(passage => passage.Sentences));

        private static string Sentence(string text) => text[^1] is '！' or '？' or '!' or '?' or '…' ? text : text + "。";

        private void Drop(string reason) => dropped[reason] = dropped.GetValueOrDefault(reason) + 1;

        private static FreeCheckInsightPoint[] View(List<Point> points) => [.. points.Select(point => new FreeCheckInsightPoint(point.Text,
            [.. point.Passages.Select(passage => new FreeCheckInsightQuote(passage.Answer.Engine, passage.Answer.DisplayName, passage.Answer.PromptIndex, passage.Text))]))];
    }

    // The words may be real and only the number of the answer wrong: the platform shown beside them is the one they were found at.
    private static IReadOnlyList<InsightPassage> Places(Dictionary<string, InsightText> sources, string? sample, string? quote) =>
        sources.GetValueOrDefault((sample ?? "").Trim())?.Find(quote) is { Count: > 0 } places ? places : sources.Values.Select(source => source.Find(quote)).FirstOrDefault(found => found.Count > 0) ?? [];

    // A text that cannot be checked in time counts as not acceptable.
    private static bool Matches(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
