using System.Text.Json;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 公开榜单的指标口径（PRD 第 14 节「指标」）：提及次数、提及率、平均提及排名、排名与并列、排除词、别名、
/// 「全部」范围的合并计算、样本不足标记，以及结果快照的 JSON 形状。全部是纯函数，不连数据库。
/// </summary>
public sealed class PublicRankingProjectorTests
{
    private const string Doubao = "doubao";
    private const string Kimi = "kimi";
    private static readonly Guid Prompt = Guid.Parse("00000000-0000-4000-8000-0000000000a1");

    private static readonly PublicRankingResultBrand Alpha = Brand(1, "Alpha");
    private static readonly PublicRankingResultBrand Beta = Brand(2, "Beta");
    private static readonly PublicRankingResultBrand Gamma = Brand(3, "Gamma");
    private static readonly PublicRankingResultBrand Delta = Brand(4, "Delta");
    private static readonly PublicRankingResultBrand Epsilon = Brand(5, "Epsilon");
    private static readonly PublicRankingResultBrand Zeta = Brand(6, "Zeta");

    private static readonly PublicRankingResultBrand Honor = Brand(11, "荣耀", "honor");
    private static readonly PublicRankingResultBrand Xiaomi = Brand(12, "小米", "Xiaomi");
    private static readonly PublicRankingResultBrand Apple = Brand(13, "苹果", "Apple", "iPhone");
    private static readonly string[] Exclusions = ["王者荣耀", "小米粥", "苹果醋"];

    private static PublicRankingResultBrand Brand(int number, string name, params string[] aliases)
        => new(Guid.Parse($"00000000-0000-4000-8000-{number:x12}"), name,
            PublicRankingRules.BrandTerms(name, aliases).Select(term => term.Key).ToArray());

    private static PublicRankingAnswer Answer(string platform, params (PublicRankingResultBrand Brand, int Offset)[] mentions)
        => new(platform, Prompt, mentions.ToDictionary(mention => mention.Brand.Id, mention => mention.Offset));

    private static PublicRankingAnswer FromText(string platform, string text, params PublicRankingResultBrand[] brands)
        => new(platform, Prompt, PublicRankingMentions.FirstOffsets(text, PublicRankingMentions.Configuration(brands, Exclusions)));

    private static PublicRankingRow Row(PublicRankingScope scope, PublicRankingResultBrand brand)
        => Assert.Single(scope.Rows, row => row.BrandId == brand.Id);

    [Fact]
    public void RepeatedMentionsOfOneBrandInAnAnswerCountOnce()
    {
        const string text = "小米 15 的影像不错，小米 14 也还能打，Xiaomi 的系统更新也勤。";
        var configuration = PublicRankingMentions.Configuration([Xiaomi, Honor], Exclusions);

        // 同一品牌三处命中（两次显示名、一次别名），首次偏移只记第一处。
        Assert.Equal(3, PublicRankingMentions.BrandMatches(text, configuration).Count(match => match.SubjectId == Xiaomi.Id));
        var offsets = PublicRankingMentions.FirstOffsets(text, configuration);
        Assert.Equal(0, Assert.Single(offsets).Value);

        var scope = PublicRankingProjector.ComputeScope([FromText(Doubao, text, Xiaomi, Honor)], [Xiaomi, Honor], Doubao, 1);
        var row = Row(scope, Xiaomi);
        Assert.Equal(1, row.Mentions);
        Assert.Equal(new PublicRankingRatio(1, 1), row.MentionRate);
        Assert.Equal(1.0, row.MentionRate.Value);
    }

    [Fact]
    public void AnAnswerMentioningOnlyOneListedBrandGivesItFirstPlace()
    {
        // 回答里还提到了不在名单上的品牌，而且出现得更早：不影响上榜品牌的名次。
        var unlisted = Brand(99, "名单外品牌");
        var answer = new PublicRankingAnswer(Doubao, Prompt, new Dictionary<Guid, int> { [unlisted.Id] = 0, [Alpha.Id] = 30 });

        var scope = PublicRankingProjector.ComputeScope([answer], [Alpha, Beta], Doubao, 1);

        var alpha = Row(scope, Alpha);
        Assert.Equal(1, alpha.Rank);
        Assert.Equal(1, alpha.Mentions);
        Assert.Equal(new PublicRankingAverage(1, 1), alpha.AverageRank);
        Assert.Equal(1.0, alpha.AverageRank.Value);
        Assert.DoesNotContain(scope.Rows, row => row.BrandId == unlisted.Id);
    }

    [Fact]
    public void RankWithinAnAnswerCountsListedBrandsThatAppearEarlier()
    {
        var scope = PublicRankingProjector.ComputeScope(
            [Answer(Doubao, (Gamma, 40), (Alpha, 0), (Beta, 12))], [Alpha, Beta, Gamma], Doubao, 1);

        Assert.Equal(new PublicRankingAverage(1, 1), Row(scope, Alpha).AverageRank);
        Assert.Equal(new PublicRankingAverage(2, 1), Row(scope, Beta).AverageRank);
        Assert.Equal(new PublicRankingAverage(3, 1), Row(scope, Gamma).AverageRank);
    }

    [Fact]
    public void BrandsWithoutMentionsRankLastWithNoAverageRank()
    {
        var scope = PublicRankingProjector.ComputeScope(
            [Answer(Doubao, (Alpha, 0)), Answer(Doubao, (Alpha, 5), (Beta, 0)), Answer(Doubao)], [Epsilon, Alpha, Zeta, Beta], Doubao, 1);

        Assert.Equal(3, scope.EligibleAnswers);
        Assert.Equal(new[] { Alpha.Id, Beta.Id, Epsilon.Id, Zeta.Id }, scope.Rows.Select(row => row.BrandId));
        // 零提及的品牌照常上榜，彼此并列在最后，平均提及排名没有值。
        foreach (var brand in new[] { Epsilon, Zeta })
        {
            var row = Row(scope, brand);
            Assert.Equal(3, row.Rank);
            Assert.Equal(0, row.Mentions);
            Assert.Equal(new PublicRankingRatio(0, 3), row.MentionRate);
            Assert.Equal(0.0, row.MentionRate.Value);
            Assert.Equal(new PublicRankingAverage(0, 0), row.AverageRank);
            Assert.Null(row.AverageRank.Value);
        }
    }

    [Fact]
    public void EqualMentionRateFallsBackToAverageRankThenTiesAndTheNextRankSkips()
    {
        PublicRankingAnswer[] answers =
        [
            Answer(Doubao, (Alpha, 0), (Beta, 5)),   // Alpha 第 1，Beta 第 2
            Answer(Doubao, (Beta, 0), (Alpha, 5)),   // Beta 第 1，Alpha 第 2
            Answer(Doubao, (Gamma, 0)),              // Gamma 第 1
            Answer(Doubao, (Gamma, 0), (Delta, 3)),  // Gamma 第 1，Delta 第 2
        ];

        // 传入顺序故意打乱：结果不依赖名单顺序。
        var scope = PublicRankingProjector.ComputeScope(answers, [Epsilon, Delta, Beta, Alpha, Gamma], Doubao, 1);

        Assert.Equal(new[] { Gamma.Id, Alpha.Id, Beta.Id, Delta.Id, Epsilon.Id }, scope.Rows.Select(row => row.BrandId));
        // Gamma、Alpha、Beta 的提及率都是 2/4；Gamma 的平均排名 1.0 更靠前。
        Assert.Equal((1, 2L, (double?)1.0), (Row(scope, Gamma).Rank, Row(scope, Gamma).Mentions, Row(scope, Gamma).AverageRank.Value));
        // Alpha 与 Beta 的提及率和平均排名（1.5）都相同：并列第 2，按显示名排列。
        Assert.Equal((2, 2L, (double?)1.5), (Row(scope, Alpha).Rank, Row(scope, Alpha).Mentions, Row(scope, Alpha).AverageRank.Value));
        Assert.Equal((2, 2L, (double?)1.5), (Row(scope, Beta).Rank, Row(scope, Beta).Mentions, Row(scope, Beta).AverageRank.Value));
        // 下一名顺延为第 4，不是第 3。
        Assert.Equal((4, 1L, (double?)2.0), (Row(scope, Delta).Rank, Row(scope, Delta).Mentions, Row(scope, Delta).AverageRank.Value));
        Assert.Equal(5, Row(scope, Epsilon).Rank);
    }

    [Fact]
    public void HigherMentionRateWinsOverBetterAverageRank()
    {
        // Alpha 提及 2 次但总是排在后面；Beta 只提及 1 次且排第 1：先比提及率。
        var scope = PublicRankingProjector.ComputeScope(
            [Answer(Doubao, (Beta, 0), (Alpha, 9)), Answer(Doubao, (Gamma, 0), (Alpha, 9))], [Alpha, Beta, Gamma], Doubao, 1);

        Assert.Equal(1, Row(scope, Alpha).Rank);
        Assert.Equal(2.0, Row(scope, Alpha).AverageRank.Value);
        Assert.Equal(2, Row(scope, Beta).Rank);
        Assert.Equal(2, Row(scope, Gamma).Rank);
    }

    [Fact]
    public void ExclusionTermsAreNotMentionsButAStandaloneNameInTheSameAnswerStillCounts()
    {
        var configuration = PublicRankingMentions.Configuration([Honor, Xiaomi, Apple], Exclusions);

        // 只出现排除词：没有任何品牌被提及。
        Assert.Empty(PublicRankingMentions.FirstOffsets("玩王者荣耀用什么手机好？早餐喝小米粥，再来一杯苹果醋。", configuration));

        // 同一回答里另有独立的「荣耀」：算一次提及，首次偏移是独立出现的那一处，不是「王者荣耀」里的那一处。
        const string text = "玩王者荣耀很流畅的机型不少，其中荣耀 Magic 的散热口碑不错。";
        var offsets = PublicRankingMentions.FirstOffsets(text, configuration);
        Assert.Equal(text.IndexOf("荣耀 Magic", StringComparison.Ordinal), Assert.Single(offsets).Value);
        Assert.Equal(Honor.Id, offsets.Keys.Single());
        var match = Assert.Single(PublicRankingMentions.BrandMatches(text, configuration));
        Assert.Equal("荣耀", match.MatchedText);
        Assert.Equal(text.IndexOf("荣耀 Magic", StringComparison.Ordinal), match.OffsetStart);

        var scope = PublicRankingProjector.ComputeScope(
        [
            FromText(Doubao, "玩王者荣耀用什么手机好？", Honor, Xiaomi, Apple),
            FromText(Doubao, text, Honor, Xiaomi, Apple),
        ], [Honor, Xiaomi, Apple], Doubao, 1);
        Assert.Equal(2, scope.EligibleAnswers);
        Assert.Equal(new PublicRankingRatio(1, 2), Row(scope, Honor).MentionRate);
        Assert.Equal(0, Row(scope, Xiaomi).Mentions);
        Assert.Equal(0, Row(scope, Apple).Mentions);
    }

    [Fact]
    public void AnExclusionTermDoesNotHideAnotherBrandNextToIt()
    {
        var configuration = PublicRankingMentions.Configuration([Honor, Xiaomi], Exclusions);
        const string text = "王者荣耀玩家常选小米。";

        var offsets = PublicRankingMentions.FirstOffsets(text, configuration);

        Assert.Equal(text.IndexOf("小米", StringComparison.Ordinal), offsets[Xiaomi.Id]);
        Assert.False(offsets.ContainsKey(Honor.Id));
        Assert.False(offsets.ContainsKey(PublicRankingMentions.ExclusionSubjectId));
    }

    [Fact]
    public void AliasesMatchIgnoringCaseAndKeepLatinWordBoundaries()
    {
        var configuration = PublicRankingMentions.Configuration([Honor, Xiaomi, Apple], Exclusions);
        const string text = "HONOR Magic7、xiaomi 15 和 iPhone 16 都值得看。";

        var offsets = PublicRankingMentions.FirstOffsets(text, configuration);

        Assert.Equal(0, offsets[Honor.Id]);
        Assert.Equal(text.IndexOf("xiaomi", StringComparison.Ordinal), offsets[Xiaomi.Id]);
        Assert.Equal(text.IndexOf("iPhone", StringComparison.Ordinal), offsets[Apple.Id]);

        // 别名嵌在更长的拉丁单词里不算命中。
        Assert.Empty(PublicRankingMentions.FirstOffsets("an honorable mention for pineapples", configuration));

        var scope = PublicRankingProjector.ComputeScope([FromText(Kimi, text, Honor, Xiaomi, Apple)], [Honor, Xiaomi, Apple], Kimi, 1);
        Assert.Equal(new[] { Honor.Id, Xiaomi.Id, Apple.Id }, scope.Rows.Select(row => row.BrandId));
        Assert.Equal(new[] { 1, 2, 3 }, scope.Rows.Select(row => row.Rank));
    }

    [Fact]
    public void AllScopeIsComputedFromTheMergedAnswersOfEveryPlatform()
    {
        PublicRankingAnswer[] doubao =
        [
            Answer(Doubao, (Alpha, 0), (Beta, 8)),
            Answer(Doubao, (Alpha, 0)),
            Answer(Doubao, (Alpha, 4), (Beta, 0)),
        ];
        PublicRankingAnswer[] kimi = [Answer(Kimi, (Beta, 0))];
        // 平台不在清单里的回答不参与任何范围。
        PublicRankingAnswer[] other = [Answer("other", (Alpha, 0))];
        PublicRankingAnswer[] answers = [.. doubao, .. kimi, .. other];
        PublicRankingResultBrand[] brands = [Alpha, Beta, Gamma];

        var scopes = PublicRankingProjector.Compute(answers, brands, [Doubao, Kimi], 1, 1);

        Assert.Equal(new string?[] { null, Doubao, Kimi }, scopes.Select(scope => scope.Platform));
        var all = scopes[0];
        var merged = PublicRankingProjector.ComputeScope([.. doubao, .. kimi], brands, null, 1);
        Assert.Equal(merged.EligibleAnswers, all.EligibleAnswers);
        Assert.Equal(merged.Rows, all.Rows);
        Assert.Equal(4, all.EligibleAnswers);
        Assert.Equal(all.EligibleAnswers, scopes.Skip(1).Sum(scope => scope.EligibleAnswers));
        foreach (var brand in brands)
        {
            Assert.Equal(Row(all, brand).Mentions, scopes.Skip(1).Sum(scope => Row(scope, brand).Mentions));
            Assert.Equal(Row(all, brand).AverageRank.Sum, scopes.Skip(1).Sum(scope => Row(scope, brand).AverageRank.Sum));
        }
        // 合并计算，不是各平台提及率的平均：Alpha 在豆包 3/3、在 Kimi 0/1，「全部」是 3/4，不是 50%。
        Assert.Equal(new PublicRankingRatio(3, 4), Row(all, Alpha).MentionRate);
        Assert.Equal(new PublicRankingRatio(3, 3), Row(scopes[1], Alpha).MentionRate);
        Assert.Equal(new PublicRankingRatio(0, 1), Row(scopes[2], Alpha).MentionRate);
        Assert.Equal(new PublicRankingRatio(3, 4), Row(all, Beta).MentionRate);
    }

    [Fact]
    public void ScopesBelowTheirThresholdAreMarkedInsufficient()
    {
        PublicRankingAnswer[] answers = [Answer(Doubao, (Alpha, 0)), Answer(Doubao), Answer(Kimi, (Alpha, 0))];

        var scopes = PublicRankingProjector.Compute(answers, [Alpha, Beta], [Doubao, Kimi, "qwen"], minEligiblePerPlatform: 2, minEligibleTotal: 4);

        // 「全部」3 条低于门槛 4；豆包 2 条刚好达到门槛 2；Kimi 1 条不足；千问没有回答。
        Assert.Equal(new (string?, long, bool)[] { (null, 3L, true), (Doubao, 2L, false), (Kimi, 1L, true), ("qwen", 0L, true) },
            scopes.Select(scope => (scope.Platform, scope.EligibleAnswers, scope.Insufficient)));
        // 样本不足的平台的合格回答仍然计入「全部」。
        Assert.Equal(new PublicRankingRatio(2, 3), Row(scopes[0], Alpha).MentionRate);
        // 没有回答的平台仍然给出完整的品牌行，分母为 0 时提及率没有值。
        Assert.Equal(2, scopes[3].Rows.Count);
        Assert.All(scopes[3].Rows, row => Assert.Null(row.MentionRate.Value));

        Assert.False(PublicRankingProjector.Compute(answers, [Alpha], [Doubao, Kimi], 1, 3)[0].Insufficient);
    }

    [Fact]
    public void ResultSnapshotJsonKeepsNumeratorsAndDenominators()
    {
        var scopes = PublicRankingProjector.Compute([Answer(Doubao, (Alpha, 0), (Beta, 6)), Answer(Doubao, (Alpha, 0))],
            [Alpha, Beta], [Doubao], 1, 1);
        var result = new PublicRankingResult(PublicRankingDefinition.CalcVersion, MentionMatcher.Version, new DateOnly(2026, 12, 14),
            new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 13, 19, 30, 0, TimeSpan.Zero), 50,
            [new("拍照", 8)], ["三千元左右的手机怎么选？"], [Alpha, Beta], ["王者荣耀"], scopes);

        var json = PublicRankingJson.Serialize(result);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("public-ranking-v1", root.GetProperty("calcVersion").GetString());
        Assert.Equal("mention-v2", root.GetProperty("mentionVersion").GetString());
        Assert.Equal("2026-12-14", root.GetProperty("weekStart").GetString());
        Assert.Equal(50, root.GetProperty("questionCount").GetInt32());
        Assert.Equal("拍照", root.GetProperty("categories")[0].GetProperty("name").GetString());
        Assert.Equal(8, root.GetProperty("categories")[0].GetProperty("questionCount").GetInt32());
        Assert.Equal("alpha", root.GetProperty("brands")[0].GetProperty("terms")[0].GetString());
        Assert.Equal("王者荣耀", root.GetProperty("exclusions")[0].GetString());
        var all = root.GetProperty("scopes")[0];
        Assert.Equal(JsonValueKind.Null, all.GetProperty("platform").ValueKind);
        Assert.Equal(2, all.GetProperty("eligibleAnswers").GetInt64());
        Assert.False(all.GetProperty("insufficient").GetBoolean());
        var beta = all.GetProperty("rows")[1];
        Assert.Equal(Beta.Id, beta.GetProperty("brandId").GetGuid());
        Assert.Equal(2, beta.GetProperty("rank").GetInt32());
        Assert.Equal(1, beta.GetProperty("mentions").GetInt64());
        Assert.Equal((1L, 2L), (beta.GetProperty("mentionRate").GetProperty("numerator").GetInt64(), beta.GetProperty("mentionRate").GetProperty("denominator").GetInt64()));
        Assert.Equal((2L, 1L), (beta.GetProperty("averageRank").GetProperty("sum").GetInt64(), beta.GetProperty("averageRank").GetProperty("count").GetInt64()));
        // 只存分子分母，不存算好的值。
        Assert.False(beta.GetProperty("mentionRate").TryGetProperty("value", out _));
        Assert.False(beta.GetProperty("averageRank").TryGetProperty("value", out _));
        Assert.Equal(Doubao, root.GetProperty("scopes")[1].GetProperty("platform").GetString());

        var read = PublicRankingJson.ReadResult(json);
        Assert.Equal(result.WeekStart, read.WeekStart);
        Assert.Equal(result.CollectedFrom, read.CollectedFrom);
        Assert.Equal(scopes[0].Rows, read.Scopes[0].Rows);
        Assert.Equal(Alpha.Terms, read.Brands[0].Terms);

        var quality = new PublicRankingQuality(["kimi"], false, ["kimi", "qwen"], 300, 13, [new("PROVIDER_TIMEOUT", 9), new(null, 4)],
            [new(Beta.Id, 2, 6)]);
        var readQuality = PublicRankingJson.ReadQuality(PublicRankingJson.Serialize(quality));
        Assert.Equal(quality.MissingPlatforms, readQuality.MissingPlatforms);
        Assert.Equal(quality.Errors, readQuality.Errors);
        Assert.Equal(quality.RankShifts, readQuality.RankShifts);
        Assert.Equal((quality.AllInsufficient, quality.PlannedChecks, quality.FailedChecks),
            (readQuality.AllInsufficient, readQuality.PlannedChecks, readQuality.FailedChecks));
    }
}
