using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>旧向导只接受原有四种策略：文章创作的三种新策略在访问数据库之前就被拒绝。</summary>
public sealed class ArticleLegacyWizardStrategyTests
{
    [Theory]
    [InlineData("ranking_review")]
    [InlineData("brand_comparison")]
    [InlineData("explainer_guide")]
    public async Task LegacyWizardRejectsStudioOnlyStrategiesBeforeTouchingTheDatabase(string strategy)
    {
        // Every dependency is absent on purpose: reaching any of them would throw something else.
        var store = new ContentStore(null!, null!, null!, null!, null!, null!, null!);
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.SaveGenerationPreviewAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new ArticleGenerationPreviewRequest([Guid.NewGuid()], [], Strategy: strategy), null!));
        Assert.Equal(("INVALID_STRATEGY", 400), (error.Code, error.StatusCode));
        Assert.False(ArticleWritingRules.IsSupportedStrategy(strategy));
        Assert.True(ArticleWritingRules.IsStudioStrategy(strategy));
    }
}
