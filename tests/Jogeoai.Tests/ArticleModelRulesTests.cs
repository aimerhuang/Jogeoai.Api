using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>文章模型写入的字段校验与规范化边界（纯规则，不连接数据库）。</summary>
public sealed class ArticleModelRulesTests
{
    private static ArticleModelWrite Valid() => new("DeepSeek 备用", "https://api.deepseek.com/chat/completions", "deepseek-flash",
        "sk-abcdef123456", 10);

    [Fact]
    public void ValidWriteIsTrimmedAndGetsDefaults()
    {
        var normalized = ArticleModelRules.Normalize(Valid() with
        {
            Name = "  DeepSeek 备用 ", ApiUrl = " https://api.deepseek.com/chat/completions/ ", Model = " deepseek-flash ", Credential = " sk-abcdef123456 "
        }, creating: true);

        Assert.Equal("DeepSeek 备用", normalized.Name);
        Assert.Equal("https://api.deepseek.com/chat/completions", normalized.ApiUrl);
        Assert.Equal("deepseek-flash", normalized.Model);
        Assert.Equal("sk-abcdef123456", normalized.Credential);
        Assert.Equal("****3456", normalized.CredentialHint);
        Assert.Equal((10, true, false, ArticleModelRules.DefaultTimeoutSeconds),
            (normalized.Priority, normalized.Enabled, normalized.DisableThinking, normalized.TimeoutSeconds));
        Assert.DoesNotContain("sk-abcdef123456", normalized.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BoundariesAreAccepted()
    {
        var normalized = ArticleModelRules.Normalize(Valid() with
        {
            Name = new string('名', 64), Model = new string('m', 128), Credential = new string('k', 4096),
            Priority = 999, TimeoutSeconds = 900, Enabled = false, DisableThinking = true,
            ApiUrl = "http://10.0.0.8:8080/v1/chat/completions"
        }, creating: true);
        Assert.Equal((999, 900, false, true), (normalized.Priority, normalized.TimeoutSeconds, normalized.Enabled, normalized.DisableThinking));
        Assert.Equal(30, ArticleModelRules.Normalize(Valid() with { Priority = 1, TimeoutSeconds = 30 }, creating: true).TimeoutSeconds);
    }

    [Fact]
    public void UpdateWithoutCredentialKeepsTheStoredKey()
    {
        var normalized = ArticleModelRules.Normalize(Valid() with { Credential = "  " }, creating: false);
        Assert.Null(normalized.Credential);
        Assert.Null(normalized.CredentialHint);
        Assert.Null(ArticleModelRules.Normalize(Valid() with { Credential = null }, creating: false).Credential);
    }

    public static TheoryData<ArticleModelWrite?, bool> InvalidWrites() => new()
    {
        { null, true },
        { Valid() with { Name = "" }, true },
        { Valid() with { Name = "   " }, true },
        { Valid() with { Name = new string('名', 65) }, true },
        { Valid() with { Name = "名\u0001称" }, true },
        { Valid() with { ApiUrl = "" }, true },
        { Valid() with { ApiUrl = "api.deepseek.com/chat/completions" }, true },
        { Valid() with { ApiUrl = "ftp://api.deepseek.com/chat/completions" }, true },
        { Valid() with { ApiUrl = "https://user:pass@api.deepseek.com/chat/completions" }, true },
        { Valid() with { ApiUrl = "https://api.deepseek.com/chat/completions?key=1" }, true },
        { Valid() with { ApiUrl = "https://api.deepseek.com/chat/completions#frag" }, true },
        { Valid() with { ApiUrl = "https://api.deepseek.com/" + new string('a', 2048) }, true },
        { Valid() with { Model = "" }, true },
        { Valid() with { Model = new string('m', 129) }, true },
        { Valid() with { Model = "model\n" + "x" }, true },
        { Valid() with { Credential = null }, true },
        { Valid() with { Credential = "" }, true },
        { Valid() with { Credential = "sk abc" }, true },
        { Valid() with { Credential = "sk\tabc" }, true },
        { Valid() with { Credential = new string('k', 4097) }, true },
        { Valid() with { Credential = "sk abc" }, false },
        { Valid() with { Priority = 0 }, true },
        { Valid() with { Priority = 1000 }, false },
        { Valid() with { Priority = -1 }, true },
        { Valid() with { TimeoutSeconds = 29 }, true },
        { Valid() with { TimeoutSeconds = 901 }, false },
    };

    [Theory]
    [MemberData(nameof(InvalidWrites))]
    public void InvalidWritesAreRejectedWith400(ArticleModelWrite? write, bool creating)
    {
        var error = Assert.Throws<CollectorStoreException>(() => ArticleModelRules.Normalize(write, creating));
        Assert.Equal((ArticleModelRules.InvalidCode, 400), (error.Code, error.StatusCode));
    }

    [Theory]
    [InlineData("abcd", "****")]
    [InlineData("abcde", "****bcde")]
    [InlineData("sk-1234567890", "****7890")]
    public void CredentialHintShowsOnlyTheLastFourCharacters(string credential, string hint)
        => Assert.Equal(hint, ArticleModelRules.CredentialHint(credential));

    [Fact]
    public void ConstantsMatchTheContract()
    {
        Assert.Equal(10, ArticleModelRules.MaxModels);
        Assert.Equal("article-model", ArticleModelRules.LegacyProvider);
        Assert.Equal("deepseek-flash", ArticleModelRules.LegacyModel);
        Assert.Equal("deepseek-article", ArticleModelRules.LegacyResearchProvider);
        Assert.Equal(("ARTICLE_MODEL_NOT_FOUND", "ARTICLE_MODEL_NAME_EXISTS", "ARTICLE_MODEL_LIMIT_REACHED", "ARTICLE_MODEL_SCHEMA_NOT_MIGRATED"),
            (ArticleModelRules.NotFoundCode, ArticleModelRules.NameExistsCode, ArticleModelRules.LimitReachedCode, ArticleModelRules.SchemaNotMigratedCode));
    }
}
