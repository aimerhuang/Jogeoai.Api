using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>文章模型自动回退的编排规则：顺序、回退触发、任务性错误不回退、外层取消原样抛出、临时性判定与空列表（不发 HTTP）。</summary>
public sealed class ArticleModelFallbackTests
{
    private static readonly ArticleModelConfiguration First = Model("first", 300);
    private static readonly ArticleModelConfiguration Second = Model("second", 300);
    private static readonly ArticleModelConfiguration Third = Model("third", 300);

    private static ArticleModelConfiguration Model(string name, int timeoutSeconds)
        => new(Guid.NewGuid(), name, "https://llm.test/v1/chat/completions", name + "-model", "key-" + name, timeoutSeconds, false);

    [Fact]
    public async Task FirstSuccessfulModelWinsAndLaterModelsAreNeverCalled()
    {
        var calls = new List<string>();
        var result = await new ArticleModelFallback().RunAsync([First, Second], (model, _) =>
        {
            calls.Add(model.Name);
            return Task.FromResult(model.Model);
        }, null, ArticleModelFallback.GenerationOperation, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(["first"], calls);
        Assert.Equal(("first-model", First, 0), (result.Value, result.Model, result.FallbackCount));
    }

    [Theory]
    [InlineData("ARTICLE_PROVIDER_RETRYABLE", 503)]
    [InlineData("ARTICLE_PROVIDER_CONFIG_INVALID", 503)]
    [InlineData("ARTICLE_GENERATION_FAILED", 502)]
    [InlineData("ARTICLE_PROVIDER_RESPONSE_TOO_LARGE", 502)]
    [InlineData("ARTICLE_GENERATION_LENGTH_INVALID", 502)]
    [InlineData("ARTICLE_GENERATION_SCHEMA_INVALID", 502)]
    [InlineData("ARTICLE_GENERATION_EVIDENCE_INVALID", 502)]
    [InlineData("ARTICLE_GENERATION_PLACEHOLDER", 502)]
    [InlineData("ARTICLE_GENERATION_UNVERIFIED", 502)]
    [InlineData("REFINE_OUTPUT_INVALID", 502)]
    [InlineData("STRUCTURE_INVALID_RESPONSE", 502)]
    public async Task ProviderAndValidationFailuresFallBackInPriorityOrder(string code, int status)
    {
        var calls = new List<string>();
        var result = await new ArticleModelFallback().RunAsync([First, Second, Third], (model, _) =>
        {
            calls.Add(model.Name);
            return model == Third ? Task.FromResult("ok") : throw new CollectorStoreException(code, "失败", status);
        }, null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None);

        Assert.Equal(["first", "second", "third"], calls);
        Assert.Equal((Third, 2), (result.Model, result.FallbackCount));
    }

    [Fact]
    public async Task NetworkErrorsAndPerModelTimeoutFallBack()
    {
        var calls = new List<string>();
        var result = await new ArticleModelFallback().RunAsync([First, Second, Third], async (model, token) =>
        {
            calls.Add(model.Name);
            if (model == First) throw new HttpRequestException("reset");
            if (model == Second) await Task.Delay(Timeout.Infinite, token);
            return "ok";
        }, TimeSpan.FromMilliseconds(100), ArticleModelFallback.GenerationOperation, null, CancellationToken.None);

        Assert.Equal(["first", "second", "third"], calls);
        Assert.Equal(Third, result.Model);
    }

    [Theory]
    [InlineData("ARTICLE_GENERATION_INPUT_INVALID", 422)]
    [InlineData("ARTICLE_PROMPT_SNAPSHOT_INVALID", 409)]
    [InlineData("KNOWLEDGE_CONTEXT_EMPTY", 422)]
    [InlineData("KNOWLEDGE_CONTEXT_STALE", 409)]
    [InlineData("REFERENCE_NOT_READABLE", 422)]
    [InlineData(ArticleEditorErrorCodes.VersionConflict, 409)]
    [InlineData(ArticleEditorErrorCodes.SelectionNotFound, 422)]
    public async Task TaskScopedErrorsAreRethrownWithoutTryingTheNextModel(string code, int status)
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => new ArticleModelFallback().RunAsync<string>([First, Second], (_, _) =>
        {
            calls++;
            throw new CollectorStoreException(code, "任务性错误", status);
        }, null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None));

        Assert.IsNotType<ArticleModelsExhaustedException>(error);
        Assert.Equal((code, status, 1), (error.Code, error.StatusCode, calls));
    }

    [Fact]
    public async Task LostLeaseIsRethrownWithoutFallback()
    {
        var calls = 0;
        await Assert.ThrowsAsync<ArticleStudioLeaseLostException>(() => new ArticleModelFallback().RunAsync<string>([First, Second], (_, _) =>
        {
            calls++;
            throw new ArticleStudioLeaseLostException();
        }, null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OuterCancellationIsRethrownUnchangedAndStopsTheChain()
    {
        using var outer = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ArticleModelFallback().RunAsync([First, Second], async (_, token) =>
        {
            calls++;
            outer.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return "never";
        }, null, ArticleModelFallback.GenerationOperation, null, outer.Token));
        Assert.Equal(1, calls);

        // Even a model error raised while the outer token is cancelled is rethrown as is.
        using var cancelled = new CancellationTokenSource();
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => new ArticleModelFallback().RunAsync<string>([First, Second], (_, _) =>
        {
            cancelled.Cancel();
            throw new CollectorStoreException("ARTICLE_PROVIDER_RETRYABLE", "繁忙", 503);
        }, null, ArticleModelFallback.GenerationOperation, null, cancelled.Token));
        Assert.IsNotType<ArticleModelsExhaustedException>(error);
    }

    [Fact]
    public async Task UnknownExceptionsAreTreatedAsDefectsAndRethrown()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ArticleModelFallback().RunAsync<string>([First, Second], (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("bug");
        }, null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExhaustionCarriesTheLastErrorAndIsRetryableOnlyWhenAnyFailureWasTransient()
    {
        var mixed = await Exhaust(new CollectorStoreException("ARTICLE_PROVIDER_RETRYABLE", "暂时不可用", 503),
            new CollectorStoreException("ARTICLE_GENERATION_LENGTH_INVALID", "长度不符", 502));
        Assert.Equal(("ARTICLE_GENERATION_LENGTH_INVALID", 502, true, 2), (mixed.Code, mixed.StatusCode, mixed.Retryable, mixed.Attempts));
        Assert.Equal("所有文章模型均失败：长度不符", mixed.Message);

        var validation = await Exhaust(new CollectorStoreException("ARTICLE_GENERATION_SCHEMA_INVALID", "格式", 502),
            new CollectorStoreException("ARTICLE_GENERATION_LENGTH_INVALID", "长度不符", 502));
        Assert.False(validation.Retryable);

        var configuration = await Exhaust(new CollectorStoreException("ARTICLE_PROVIDER_CONFIG_INVALID", "无效", 503),
            new CollectorStoreException("ARTICLE_GENERATION_FAILED", "请求未通过", 502));
        Assert.False(configuration.Retryable);

        var network = await Exhaust(new HttpRequestException("reset"), new CollectorStoreException("ARTICLE_GENERATION_FAILED", "请求未通过", 502));
        Assert.True(network.Retryable);
        Assert.Equal("ARTICLE_GENERATION_FAILED", network.Code);

        var lastNetwork = await Exhaust(new CollectorStoreException("ARTICLE_GENERATION_FAILED", "请求未通过", 502), new IOException("reset"));
        Assert.Equal(("ARTICLE_PROVIDER_RETRYABLE", 503, true), (lastNetwork.Code, lastNetwork.StatusCode, lastNetwork.Retryable));
    }

    [Theory]
    [InlineData(ArticleModelFallback.GenerationOperation, "ARTICLE_GENERATION_TIMEOUT", 504)]
    [InlineData(ArticleModelFallback.StructureOperation, "STRUCTURE_TIMEOUT", 503)]
    [InlineData(ArticleModelFallback.RefineOperation, ArticleEditorErrorCodes.RefineTimeout, 504)]
    public async Task TimeoutOnEveryModelIsRetryableWithAnOperationSpecificCode(string operation, string code, int status)
    {
        var error = await Assert.ThrowsAsync<ArticleModelsExhaustedException>(() => new ArticleModelFallback().RunAsync([First, Second],
            async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return "never";
            }, TimeSpan.FromMilliseconds(50), operation, null, CancellationToken.None));
        Assert.Equal((code, status, true), (error.Code, error.StatusCode, error.Retryable));
    }

    [Fact]
    public async Task EmptyListIsProviderUnavailable()
    {
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => new ArticleModelFallback().RunAsync<string>([],
            (_, _) => throw new InvalidOperationException("no call"), null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None));
        Assert.Equal(("ARTICLE_PROVIDER_UNAVAILABLE", 503), (error.Code, error.StatusCode));
    }

    [Fact]
    public void PerModelTimeoutIsTheSmallerOfTheModelTimeoutAndTheCap()
    {
        Assert.Equal(TimeSpan.FromSeconds(300), ArticleModelFallback.PerModelTimeout(Model("a", 300), null));
        Assert.Equal(TimeSpan.FromSeconds(120), ArticleModelFallback.PerModelTimeout(Model("a", 300), TimeSpan.FromSeconds(120)));
        Assert.Equal(TimeSpan.FromSeconds(60), ArticleModelFallback.PerModelTimeout(Model("a", 60), TimeSpan.FromSeconds(120)));
        // Legacy rows without a positive timeout and values above the 900-second limit are clamped.
        Assert.Equal(TimeSpan.FromSeconds(900), ArticleModelFallback.PerModelTimeout(Model("a", 0), null));
        Assert.Equal(TimeSpan.FromSeconds(900), ArticleModelFallback.PerModelTimeout(Model("a", 5000), null));
    }

    [Fact]
    public void TransientClassificationExcludesConfigurationErrors()
    {
        Assert.True(ArticleModelFallback.IsTransient(new("ARTICLE_PROVIDER_RETRYABLE", "x", 503)));
        Assert.True(ArticleModelFallback.IsTransient(new("STRUCTURE_REQUEST_FAILED", "x", 503)));
        Assert.True(ArticleModelFallback.IsTransient(new(ArticleEditorErrorCodes.RefineTimeout, "x", 504)));
        Assert.False(ArticleModelFallback.IsTransient(new("ARTICLE_PROVIDER_CONFIG_INVALID", "x", 503)));
        Assert.False(ArticleModelFallback.IsTransient(new("ARTICLE_PROVIDER_UNAVAILABLE", "x", 503)));
        Assert.False(ArticleModelFallback.IsTransient(new("ARTICLE_GENERATION_LENGTH_INVALID", "x", 502)));
    }

    [Fact]
    public void ConfigurationNeverExposesTheCredentialInTextOrJson()
    {
        var model = new ArticleModelConfiguration(Guid.NewGuid(), "主模型", "https://llm.test/v1/chat/completions", "m", "sk-very-secret-value", 300, true);
        Assert.DoesNotContain("sk-very-secret-value", model.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sk-very-secret-value", System.Text.Json.JsonSerializer.Serialize(model), StringComparison.Ordinal);
        Assert.Contains("主模型", model.ToString(), StringComparison.Ordinal);
    }

    private static async Task<ArticleModelsExhaustedException> Exhaust(Exception first, Exception second)
        => await Assert.ThrowsAsync<ArticleModelsExhaustedException>(() => new ArticleModelFallback().RunAsync<string>([First, Second],
            (model, _) => throw (model == First ? first : second), null, ArticleModelFallback.GenerationOperation, null, CancellationToken.None));
}
