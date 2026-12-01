using System.Net;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 文章模型请求体：写作、结构提取与智能微调的 model 取配置的模型名、请求发往配置的地址与 Key；只有开启「关闭思考」时才发送 thinking；
/// 生成结果记录 provider = article-model 与实际模型名（替身 HTTP，不调用真实模型）。
/// </summary>
public sealed class ArticleModelRequestTests
{
    private static ArticleModelConfiguration Model(bool disableThinking) => new(Guid.NewGuid(), "自建模型",
        "https://gateway.example/v1/chat/completions", "custom-writer-1", "sk-custom-key-123", 300, disableThinking);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerationSendsTheConfiguredModelAndThinkingOnlyWhenDisabled(bool disableThinking)
    {
        var factory = new Recording(Envelope(JsonSerializer.Serialize(new
        {
            title = "文章标题", summary = "摘要", bodyMarkdown = new string('答', 1600), seoTitle = "文章标题", seoDescription = "说明",
            keywords = new[] { "问题" }, answeredQuestion = true, evidenceIds = new[] { "known" }, uncertainties = Array.Empty<string>(),
            disclosure = "AI 辅助生成"
        })));
        var task = new ArticleGenerationWorkItem(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "主问题", "target", null, null, null, null, "zh-CN", "answer_guide", "medium", "professional", null, [], null, null, null, false, 1, "test", 100);
        var evidence = new KnowledgeEvidenceView("known", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "资料", "事实", "site", "a.md", "line:1", 0.9, null, null);

        var result = await new ArticleGenerationProvider(factory).GenerateAsync(task, Model(disableThinking), [evidence], []);

        Assert.Equal((ArticleModelRules.LegacyProvider, "custom-writer-1"), (result.Provider, result.Model));
        AssertRequest(factory, disableThinking, 16_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StructureExtractionSendsTheConfiguredModelAndThinkingOnlyWhenDisabled(bool disableThinking)
    {
        var factory = new Recording(Envelope("{\"sections\":[\"痛点\",\"选型标准\"]}"));
        var insights = await new ArticleStructureExtractor(factory).ExtractAsync(Model(disableThinking),
            new ArticleStructureRequest("问题", "zh-CN", [new ArticleStudioUntrustedSource(ArticleStudioSourceKind.Citation, "https://a.example", "标题", "正文")], []));

        Assert.Contains("SECTIONS: 痛点 | 选型标准", insights, StringComparison.Ordinal);
        AssertRequest(factory, disableThinking, 4_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefineSendsTheConfiguredModelAndThinkingOnlyWhenDisabled(bool disableThinking)
    {
        var factory = new Recording(Envelope("{\"title\":null,\"bodyMarkdown\":\"改写后的正文\"}"));
        var output = await new ArticleRefineProvider(factory).RefineAsync(Model(disableThinking),
            new ArticleRefineModelRequest(ArticleRefineScope.Whole, "更口语化", "标题", "原正文", null, "zh-CN"));

        Assert.Equal("改写后的正文", output.BodyMarkdown);
        AssertRequest(factory, disableThinking, 16_000);
    }

    [Fact]
    public void LegacyFallbackMapsDeepSeekArticleToTheUnchangedPreUpgradeRequest()
    {
        var legacy = new ResearchProviderConfiguration(ArticleModelRules.LegacyResearchProvider, "ignored-column", "https://api.deepseek.com/chat/completions",
            "sk-legacy", true, 600, 100);
        var model = Assert.Single(ArticleModelStore.FromLegacy(legacy));
        Assert.Equal((ArticleModelRules.LegacyModel, true, 600, "https://api.deepseek.com/chat/completions", "sk-legacy"),
            (model.Model, model.DisableThinking, model.TimeoutSeconds, model.ApiUrl, model.Credential));
        Assert.Empty(ArticleModelStore.FromLegacy(null));
        Assert.Empty(ArticleModelStore.FromLegacy(legacy with { Credential = " " }));

        var body = JsonSerializer.SerializeToElement(ArticleGenerationProvider.BuildRequestBody(model, "s", "u", 16_000));
        Assert.Equal("deepseek-flash", body.GetProperty("model").GetString());
        Assert.Equal("disabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
    }

    [Fact]
    public void WebResearchKeepsItsOwnFixedDeepSeekModel()
        => Assert.Equal("deepseek-flash", ArticleWebResearchService.ModelName);

    private static void AssertRequest(Recording factory, bool disableThinking, int maxTokens)
    {
        var sent = Assert.Single(factory.Requests);
        Assert.Equal("https://gateway.example/v1/chat/completions", sent.Uri);
        Assert.Equal("Bearer sk-custom-key-123", sent.Authorization);
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Equal("custom-writer-1", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(maxTokens, body.RootElement.GetProperty("max_tokens").GetInt32());
        if (disableThinking)
            Assert.Equal("disabled", body.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        else
            Assert.False(body.RootElement.TryGetProperty("thinking", out _));
        Assert.DoesNotContain("sk-custom-key-123", sent.Body, StringComparison.Ordinal);
    }

    private static string Envelope(string content) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { content }, finish_reason = "stop" } }
    });

    private sealed class Recording(string response) : IHttpClientFactory
    {
        internal List<(string Uri, string? Authorization, string Body)> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this, response));

        private sealed class Handler(Recording owner, string response) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                    await request.Content!.ReadAsStringAsync(cancellationToken)));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(response, Encoding.UTF8, "application/json"), RequestMessage = request,
                };
            }
        }
    }
}
