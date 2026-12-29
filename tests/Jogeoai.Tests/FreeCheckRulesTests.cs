using Jogeoai.Domain;

namespace Jogeoai.Tests;

public sealed class FreeCheckRulesTests
{
    [Fact]
    public void NormalizesCompatibilityCharactersAndSpacesBeforeCountingCodePoints()
    {
        var name = string.Concat(Enumerable.Repeat("𠀀", 30));
        var input = FreeCheckRules.Normalize($"　{name}  ", "Ａ＆Ｂ　　２", "犬·猫-O'Neil+C.1");
        Assert.Equal(new FreeCheckInput(name, "A&B 2", "犬·猫-O'Neil+C.1"), input);
        Assert.Equal("brandName", Assert.Throws<FreeCheckInputException>(() =>
            FreeCheckRules.Normalize(name + "甲", "家电", "乙")).Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("https://sample.org")]
    [InlineData("ＷＷＷ．例子")]
    [InlineData("品牌\n")]
    [InlineData("\t品牌")]
    [InlineData("a\u0085b")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData("a\u200bb")]
    [InlineData("苹果/梨")]
    [InlineData("猫🐈")]
    public void RejectsInvalidInputAndReportsTheInvalidField(string? value)
    {
        var error = Assert.Throws<FreeCheckInputException>(() => FreeCheckRules.Normalize("品牌", value, "竞品"));
        Assert.Equal("category", error.Field);
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("INVALID_FREE_CHECK_REQUEST", error.Code);
    }

    [Fact]
    public void InvalidSurrogatesAndNormalizedEquivalentBrandsAreFieldErrors()
    {
        Assert.Equal("brandName", Assert.Throws<FreeCheckInputException>(() =>
            FreeCheckRules.Normalize("坏\ud800", "咖啡", "乙")).Field);
        Assert.Equal("competitorName", Assert.Throws<FreeCheckInputException>(() =>
            FreeCheckRules.Normalize(" Ａcme", "咖啡", " ACME ")).Field);
    }

    [Fact]
    public void GeneratesTwoCategoryQuestionsAndOneComparisonAcceptedByTheAppChannel()
    {
        var prompts = FreeCheckRules.Prompts(FreeCheckRules.Normalize("品牌甲", "咖啡", "品牌乙"));
        Assert.Equal(new[] { "咖啡有哪些值得推荐的品牌？", "想买咖啡，哪个牌子口碑好、值得选？", "品牌甲和品牌乙相比怎么样，哪个更值得选？" }, prompts);
        Assert.Equal(FreeCheckDefinition.QuestionCount, prompts.Count);
        Assert.All(prompts, prompt => Assert.True(AppPromptRules.Evaluate(prompt).Accepted));
    }

    [Fact]
    public void TokensAreCanonicalRandom256BitValuesWithAnIndependentStableDigest()
    {
        var token = FreeCheckDefinition.NewToken();
        Assert.True(FreeCheckDefinition.IsToken(token));
        Assert.NotEqual(token, FreeCheckDefinition.NewToken());
        Assert.False(FreeCheckDefinition.IsToken(null));
        Assert.False(FreeCheckDefinition.IsToken(new string('A', 64)));
        Assert.False(FreeCheckDefinition.IsToken(new string('a', 63)));
        Assert.False(FreeCheckDefinition.IsToken(new string('g', 64)));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", FreeCheckDefinition.HashToken("abc"));
        Assert.NotEqual(token, FreeCheckDefinition.HashToken(token));
    }

    [Fact]
    public void AnOrderIsStalledOnlyWhenEveryOpenTaskWasTriedNothingIsInFlightAndItHasBeenIdle()
    {
        FreeCheckOpenTask failed = new(1, false), untried = new(0, false), leased = new(2, true);
        Assert.True(FreeCheckRules.Stalled([failed, failed], 600, 10));
        Assert.False(FreeCheckRules.Stalled([failed, failed], 599, 10));
        Assert.False(FreeCheckRules.Stalled([failed, untried], 3600, 10));
        Assert.False(FreeCheckRules.Stalled([failed, leased], 3600, 10));
        Assert.False(FreeCheckRules.Stalled([], 3600, 10));
        Assert.False(FreeCheckRules.Stalled([failed], 3600, 0));
    }

    [Fact]
    public void TheCheckAsksExactlyTheThreePlatformsTheUserChose() =>
        Assert.Equal(["deepseek", "doubao", "tencent_yuanbao"], FreeCheckDefinition.EligibleEngines.Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("buyer@example.test", "b***@example.test")]
    [InlineData("a@b.cn", "a***@b.cn")]
    [InlineData("@example.test", "***")]
    [InlineData("nothing", "***")]
    public void TheMaskedAddressShowsOnlyTheFirstCharacterAndTheDomain(string email, string masked) =>
        Assert.Equal(masked, FreeCheckEmailRules.Mask(email));

    [Fact]
    public void AFailedEmailIsTriedFourTimesInAll()
    {
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), null, null],
            Enumerable.Range(1, 5).Select(FreeCheckEmailRules.RetryDelay));
        Assert.Null(FreeCheckEmailRules.RetryDelay(0));
        // PRD R1.9 and the privacy statement name this number.
        Assert.Equal(180, FreeCheckEmailRules.ContactRetentionDays);
    }

    // PRD R1.2: one check a day per mailbox. A tag is only another spelling of the same one.
    [Theory]
    [InlineData("buyer@example.test", "buyer@example.test")]
    [InlineData("buyer+geo@example.test", "buyer@example.test")]
    [InlineData("buyer+a+b@example.test", "buyer@example.test")]
    [InlineData("b.uyer@example.test", "b.uyer@example.test")]
    [InlineData("+tag@example.test", "+tag@example.test")]
    public void SpellingsOfOneMailboxShareTheDailyLimit(string email, string counted) => Assert.Equal(counted, FreeCheckEmailRules.QuotaAddress(email));

    [Theory]
    [InlineData(0, true), InlineData(240, true), InlineData(-1, false), InlineData(241, false)]
    public void StallMinutesIsValidatedAtStartup(int minutes, bool valid) =>
        Assert.Equal(valid, new Jogeoai.Application.FreeCheckOptions { StallMinutes = minutes }.IsValid());

    // PRD R6.10. The mail waits for the interpretation, so its limit must not grow without bound.
    [Theory]
    [InlineData(10, true), InlineData(300, true), InlineData(9, false), InlineData(301, false)]
    public void TheTimeForAnInterpretationIsValidatedAtStartup(int seconds, bool valid)
    {
        Assert.Equal(valid, new Jogeoai.Application.FreeCheckOptions { InsightTimeoutSeconds = seconds }.IsValid());
        Assert.Equal((true, 90), (new Jogeoai.Application.FreeCheckOptions().InsightEnabled, new Jogeoai.Application.FreeCheckOptions().InsightTimeoutSeconds));
    }
}
