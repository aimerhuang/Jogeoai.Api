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

    [Theory]
    [InlineData(0, true), InlineData(240, true), InlineData(-1, false), InlineData(241, false)]
    public void StallMinutesIsValidatedAtStartup(int minutes, bool valid) =>
        Assert.Equal(valid, new Jogeoai.Application.FreeCheckOptions { StallMinutes = minutes }.IsValid());
}
