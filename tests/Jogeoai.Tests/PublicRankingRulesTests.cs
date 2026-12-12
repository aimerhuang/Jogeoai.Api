using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>公开榜单的输入校验（别名冲突、排除词、问题与分类、地址段、统计周）与固定契约（榜单租户、平台地址段）。</summary>
public sealed class PublicRankingRulesTests
{
    private static readonly Guid BrandA = Guid.Parse("00000000-0000-4000-8000-00000000000a");
    private static readonly Guid BrandB = Guid.Parse("00000000-0000-4000-8000-00000000000b");

    private static PublicRankingBrandTerms Brand(Guid id, string name, params string[] aliases)
        => new(id, name, PublicRankingRules.BrandTerms(name, aliases));

    private static CollectorStoreException AssertError(string code, int status, Action action)
    {
        var error = Assert.Throws<CollectorStoreException>(action);
        Assert.Equal((code, status), (error.Code, error.StatusCode));
        return error;
    }

    [Fact]
    public void KeysAreNormalizedLikeCustomerSubjectTerms()
    {
        Assert.Equal("oppo find", PublicRankingRules.NormalizeKey("  ＯＰＰＯ \t Find "));
        Assert.Equal("荣耀", PublicRankingRules.NormalizeKey("荣耀"));

        // 第一项是显示名；与显示名相同或彼此重复的别名（规范化后）只保留第一次出现的，录入时的写法原样保留。
        var terms = PublicRankingRules.BrandTerms(" OPPO ", ["oppo", "欧珀", " 欧珀 ", "ＯＰＰＯ", "Oppo Find"]);
        Assert.Equal(new[] { new PublicRankingTermValue("OPPO", "oppo"), new("欧珀", "欧珀"), new("Oppo Find", "oppo find") }, terms);
        Assert.Equal(new[] { new PublicRankingTermValue("vivo", "vivo") }, PublicRankingRules.BrandTerms("vivo", null));

        Assert.Equal(new[] { new PublicRankingTermValue("王者荣耀", "王者荣耀"), new("小米粥", "小米粥") },
            PublicRankingRules.Exclusions([" 王者荣耀", "小米粥", "王者荣耀 "]));
        Assert.Empty(PublicRankingRules.Exclusions(null));
    }

    [Fact]
    public void ATermCanBelongToOnlyOneBrandInARanking()
    {
        var error = AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "小米", "红米"), Brand(BrandB, "Redmi", "红米")], []));
        Assert.Contains("红米", error.Message);
        Assert.Contains("小米", error.Message);
        Assert.Contains("Redmi", error.Message);

        // 大小写、全角半角不同的写法是同一个词。
        AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "小米", "REDMI"), Brand(BrandB, "红米", "ｒｅｄｍｉ")], []));
        // 一个品牌的别名与另一个品牌的显示名相同也算冲突。
        AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "小米", "红米"), Brand(BrandB, "红米")], []));

        // 词各不相同时通过；一个词包含另一个词不算冲突。
        PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "小米", "Xiaomi", "小米手机"), Brand(BrandB, "红米", "Redmi")], PublicRankingRules.Exclusions(["小米粥"]));
    }

    [Fact]
    public void ABrandTermCannotEqualAnExclusionTerm()
    {
        var exclusions = PublicRankingRules.Exclusions(["王者荣耀", "Apple Pie"]);

        var alias = AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "荣耀", "王者荣耀")], exclusions));
        Assert.Contains("排除词", alias.Message);
        Assert.Contains("王者荣耀", alias.Message);
        // 规范化后相同也算；显示名与排除词相同同样拒绝。
        AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "苹果", "APPLE  pie")], exclusions));
        AssertError(PublicRankingErrorCodes.TermConflict, 409, () => PublicRankingRules.EnsureNoTermConflicts(
            [Brand(BrandA, "王者荣耀")], exclusions));

        // 排除词包含品牌名是它的正常用法。
        PublicRankingRules.EnsureNoTermConflicts([Brand(BrandA, "荣耀", "HONOR"), Brand(BrandB, "苹果", "Apple")], exclusions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("小\n米")]
    [InlineData("小\u0007米")]
    public void BlankOrControlCharacterInputIsRejected(string? value)
    {
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.DisplayName(value));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.BrandTerms("小米", [value]));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.Exclusions([value]));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.Category(value));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.QuestionText(value));
    }

    [Fact]
    public void LengthLimitsApplyAfterTrimming()
    {
        Assert.Equal(new string('牌', 60), PublicRankingRules.DisplayName($" {new string('牌', 60)} "));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.DisplayName(new string('牌', 61)));
        Assert.Equal(2, PublicRankingRules.BrandTerms("小米", [new string('a', 100)]).Count);
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.BrandTerms("小米", [new string('a', 101)]));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.Exclusions([new string('a', 101)]));
        // NFKC 把「㍿」展开成 4 个字符：规范化后超长同样拒绝。
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.Exclusions([new string('㍿', 26)]));
        Assert.Equal("拍照", PublicRankingRules.Category(" 拍照 "));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.Category(new string('类', 33)));
        Assert.Equal("三千元左右的手机怎么选？", PublicRankingRules.QuestionText("三千元左右的手机怎么选？\n"));
        AssertError(PublicRankingErrorCodes.InvalidInput, 400, () => PublicRankingRules.QuestionText(new string('问', 501)));
    }

    [Fact]
    public void AtMostSixExampleQuestionsArePublic()
    {
        PublicRankingRules.EnsureExampleLimit(0);
        PublicRankingRules.EnsureExampleLimit(PublicRankingRules.MaxExamples);
        Assert.Equal(6, PublicRankingRules.MaxExamples);
        AssertError(PublicRankingErrorCodes.ExampleLimit, 400, () => PublicRankingRules.EnsureExampleLimit(7));
    }

    [Theory]
    [InlineData("2026-12-14", true)]   // 周一
    [InlineData("2026-12-07", true)]
    [InlineData("2026-12-15", false)]  // 周二
    [InlineData("2026-12-13", false)]  // 周日
    [InlineData("2026-12-7", false)]
    [InlineData("20261214", false)]
    [InlineData("2026/12/14", false)]
    [InlineData("2026-12-14 ", false)]
    [InlineData("2026-12-14T00:00", false)]
    [InlineData("２０２６-12-14", false)]
    [InlineData("2026-13-01", false)]
    [InlineData("latest", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void WeekSegmentsMustBeAMondayInIsoFormat(string? value, bool accepted)
    {
        Assert.Equal(accepted, PublicRankingRules.TryParseWeek(value, out var week));
        if (!accepted) return;
        Assert.Equal(DayOfWeek.Monday, week.DayOfWeek);
        Assert.Equal(value, PublicRankingRules.FormatWeek(week));
    }

    [Fact]
    public void WeekStartIsTheMondayOfTheLocalDate()
    {
        var monday = new DateOnly(2026, 12, 14);
        Assert.True(PublicRankingRules.IsWeekStart(monday));
        Assert.False(PublicRankingRules.IsWeekStart(monday.AddDays(1)));
        for (var offset = 0; offset < 7; offset++)
            Assert.Equal(monday, PublicRankingRules.WeekStartOf(monday.AddDays(offset)));
        // 周日属于上一周（周一到周日为一周）。
        Assert.Equal(new DateOnly(2026, 12, 7), PublicRankingRules.WeekStartOf(new DateOnly(2026, 12, 13)));
        Assert.Equal(new DateOnly(2026, 12, 28), PublicRankingRules.WeekStartOf(new DateOnly(2027, 1, 3)));
    }

    [Theory]
    [InlineData("doubao", "doubao_api", "doubao")]
    [InlineData("deepseek", "deepseek_api", "deepseek")]
    [InlineData("qwen", "packy_qwen", "qwen")]
    [InlineData("yuanbao", "packy_yuanbao", "tencent_yuanbao")]
    [InlineData("qingyan", "packy_glm", "zhipu_qingyan")]
    [InlineData("kimi", "packy_kimi", "kimi")]
    public void PlatformSegmentsMapToDomesticApiProviders(string slug, string provider, string engine)
    {
        var platform = PublicRankingDefinition.TryGetBySlug(slug);
        Assert.NotNull(platform);
        Assert.Equal((provider, engine), (platform.Provider, platform.Engine));
        Assert.Same(platform, PublicRankingDefinition.TryGetByProvider(provider));

        // 每个平台都是已注册的国内 API Provider（固定 CN / zh-CN、依赖 Provider 设置），显示名与模型目录一致。
        var definition = AnswerProviderDefinition.TryGet(provider);
        Assert.NotNull(definition);
        Assert.True(definition.PinnedSurface);
        Assert.NotNull(definition.NotConfiguredCode);
        Assert.Equal("api", definition.CaptureMode);
        Assert.True(definition.SupportsEngine(engine));
        Assert.Equal(ModelCatalog.TryGet(engine)?.DisplayName, platform.DisplayName);
        Assert.True(PublicRankingRules.IsSlug(slug));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("all")]
    [InlineData("Doubao")]
    [InlineData(" doubao")]
    [InlineData("doubao_api")]
    [InlineData("tencent_yuanbao")]
    [InlineData("chatgpt")]
    [InlineData("weeks")]
    public void OtherPlatformSegmentsAreNotAccepted(string? slug)
        => Assert.Null(PublicRankingDefinition.TryGetBySlug(slug));

    [Fact]
    public void DefinitionMatchesTheMigrationSeed()
    {
        Assert.Equal(Guid.Parse("e01a0760-0000-4000-8000-000000000076"), PublicRankingDefinition.TenantId);
        Assert.Equal("public-ranking-v1", PublicRankingDefinition.CalcVersion);
        Assert.Equal(new[] { "doubao", "deepseek", "qwen", "yuanbao", "qingyan", "kimi" },
            PublicRankingDefinition.Platforms.Select(platform => platform.Slug));
        // 与迁移 076 写入 public_rankings.platforms_json 的清单一致。
        Assert.Equal(new[] { "doubao_api", "deepseek_api", "packy_qwen", "packy_yuanbao", "packy_glm", "packy_kimi" },
            PublicRankingDefinition.Platforms.Select(platform => platform.Provider));
        Assert.Null(PublicRankingDefinition.TryGetByProvider("cloro"));
        Assert.Null(PublicRankingDefinition.TryGetByProvider(null));

        // 榜单租户是系统租户：后台不能冻结它，也不能对它做成员操作。
        Assert.True(SystemTenants.IsSystem(PublicRankingDefinition.TenantId));
        Assert.Contains(PublicRankingDefinition.TenantId, SystemTenants.All);
        Assert.Equal(SystemTenants.All.Count, SystemTenants.All.Distinct().Count());
        Assert.NotEqual(PublicRankingDefinition.TenantId, PublicRankingMentions.ExclusionSubjectId);
    }

    [Theory]
    [InlineData("smartphone", true)]
    [InlineData("home-appliance", true)]
    [InlineData("ev2026", true)]
    [InlineData("Smartphone", false)]
    [InlineData("smart phone", false)]
    [InlineData("smart--phone", false)]
    [InlineData("-smartphone", false)]
    [InlineData("smartphone-", false)]
    [InlineData("smart/phone", false)]
    [InlineData("手机", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RankingSlugsAreLowercaseAsciiSegments(string? value, bool accepted)
    {
        Assert.Equal(accepted, PublicRankingRules.IsSlug(value));
        Assert.False(PublicRankingRules.IsSlug(new string('a', PublicRankingRules.MaxSlugLength + 1)));
        Assert.True(PublicRankingRules.IsSlug(new string('a', PublicRankingRules.MaxSlugLength)));
    }
}
