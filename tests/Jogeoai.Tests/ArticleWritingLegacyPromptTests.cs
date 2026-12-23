using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 旧四种策略（旧向导与提交时已冻结旧策略的在途文章创作任务）的提示词逐字节不变：
/// 期望值取自新增三种文章类型之前的代码。确需修改旧提示词时，先确认在途任务与旧向导的影响再更新。
/// </summary>
public sealed class ArticleWritingLegacyPromptTests
{
    [Theory]
    [InlineData("answer_guide", "zh-CN", "17df7ba17a17658f802ab2025d762bd1")]
    [InlineData("answer_guide", "en-US", "e6d6490c00752fb834739d2018720e01")]
    [InlineData("product_selection", "zh-CN", "8f60c21c501c1aaa334e818b49312804")]
    [InlineData("product_selection", "en-US", "799f0ce5f363febac84e879e0eb33c54")]
    [InlineData("pain_comparison", "zh-CN", "f4d52e2c0abd41fb861c648c6ae07609")]
    [InlineData("pain_comparison", "en-US", "9736a9c59b0923373c9f7bebf282de60")]
    [InlineData("reference_structure", "zh-CN", "48bd9ac9bfed326314cf4e9851b90865")]
    [InlineData("reference_structure", "en-US", "9792c0ef7c2cac7ef7b53b1306cd1fe2")]
    public async Task LegacyStrategiesKeepByteIdenticalPrompts(string strategy, string language, string expected)
    {
        var work = Work(strategy, language);
        var legacy = ArticleGenerationProvider.BuildPrompt(work, [Evidence], []);
        var studio = ArticleGenerationProvider.BuildStudioPrompt(work, [Evidence], Studio);
        // The first answer is too short, so the second request is the repair prompt.
        var factory = new RecordingFactory(Response(10), Response(3000));
        await new ArticleGenerationProvider(factory).GenerateStudioAsync(work, Model, [Evidence], Studio);
        Assert.Equal(2, factory.Requests.Count);

        var text = string.Join("\n----\n", new[] { legacy.System, legacy.User, studio.System, studio.User }.Concat(factory.Requests))
            .ReplaceLineEndings("\n");
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..32]);
    }

    private static readonly KnowledgeEvidenceView Evidence = new("evidence-1", Guid.Empty, Guid.Empty, Guid.Empty,
        "产品资料", "已核验续航4小时", "site", "product.md", "line:1", 1, null, null);

    private static readonly ArticleStudioComposeInput Studio = new(ArticleOptimizationGoal.Ranking, "SECTIONS: 痛点 | 选型标准",
        [new ArticleStudioCompetitorInput("竞品甲", ["https://rival.example/spec"])],
        [
            new ArticleStudioUntrustedSource(ArticleStudioSourceKind.Citation, "https://media.example/a", "引用页", "引用页正文"),
            new ArticleStudioUntrustedSource(ArticleStudioSourceKind.WebSearch, "https://search.example/b", "搜索结果", null)
        ], "联网摘要");

    private static readonly ArticleModelConfiguration Model = new(Guid.Empty, "合成模型", "https://llm.test/v1/chat/completions",
        "synthetic-model", "synthetic-credential", 30, true);

    private static ArticleGenerationWorkItem Work(string strategy, string language) => new(Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty,
        Guid.Empty, Guid.Empty, "预算8000元户外巡检如何选型？", "[]", null, null,
        JsonSerializer.Serialize(new[] { new { urlNormalized = "https://reference.test/guide", readStatus = "ready", title = "范文", body = "参考篇章" } }),
        "选型重点", language, strategy, "medium", "professional", "采购负责人", ["户外巡检"], "突出续航", null, null, false, 1, "test", 100);

    private static string Response(int count) => JsonSerializer.Serialize(new
    {
        title = "标题", summary = "摘要", bodyMarkdown = string.Join(' ', Enumerable.Repeat("字", count)), seoTitle = (string?)null,
        seoDescription = (string?)null, keywords = Array.Empty<string>(), answeredQuestion = true, evidenceIds = Array.Empty<string>(),
        uncertainties = Array.Empty<string>(), disclosure = "披露"
    });

    private sealed class RecordingFactory(params string[] responses) : IHttpClientFactory
    {
        private readonly string[] bodies = responses;
        internal List<string> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(RecordingFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(owner.bodies[owner.Requests.Count - 1]) };
            }
        }
    }
}
