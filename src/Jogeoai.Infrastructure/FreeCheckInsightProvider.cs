using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 用已配置的模型网关起草体检解读。只发送品牌、品类、竞品、提问、平台名和整理过的回答，不含邮箱与令牌；它们都是数据，提示词要求忽略其中的指令。
/// 需求表写完后，请同一个模型只看每段原话和它的下文再核对一次。格式不对时在同一时限内修复一次。日志只有用量与耗时，不含提示词、回答或模型返回的内容。
/// </summary>
/// <param name="clients">HTTP 客户端工厂，使用 research 客户端（时限由调用方的取消令牌控制）。</param>
/// <param name="logger">日志。</param>
public sealed class FreeCheckInsightProvider(IHttpClientFactory clients, ILogger<FreeCheckInsightProvider>? logger = null) : IFreeCheckInsightProvider
{
    /// <summary>复用的网关配置标识。</summary>
    public const string ProviderName = "openai-compatible";

    private const string Model = "gpt-6-luna";
    // Far more than an answer to the prompts needs. What a model writes beyond it is not read, and a need row beyond it is not asked about again, so it is left out.
    private const int MaxItems = 100;
    private static readonly EventId CallEvent = new(4410, "FreeCheckInsightCall");
    // Chinese stays readable, so the text costs what it is long.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly LunaGatewayErrors Errors = new(
        exception => new FreeCheckInsightException("MODEL_UNAVAILABLE", exception),
        (status, _) => new FreeCheckInsightException(LunaGatewayClient.Classify(status) switch
        {
            LunaGatewayFailure.Unauthorized => "MODEL_CONFIG_INVALID",
            LunaGatewayFailure.Retryable => "MODEL_UNAVAILABLE",
            _ => "MODEL_REJECTED"
        }),
        () => new FreeCheckInsightException("MODEL_INVALID_OUTPUT"));
    private readonly LunaGatewayClient gateway = new(clients);

    /// <inheritdoc />
    public string ModelVersion => Model;

    /// <inheritdoc />
    public string PromptVersion => FreeCheckInsightPrompts.Version;

    /// <inheritdoc />
    public Task<FreeCheckPortraitDraft> PortrayAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
        => DraftAsync("portrait", FreeCheckInsightPrompts.Portrait, Content(record, record.Answers), configuration, Portrait, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FreeCheckNeedDraft>> ListNeedsAsync(FreeCheckInsightRecord record, ResearchProviderConfiguration configuration, CancellationToken ct)
    {
        var needs = await DraftAsync("needs", FreeCheckInsightPrompts.Needs, Content(record, record.OpenAnswers), configuration, root => Needs(root, record), ct);
        // With all the answers before it the model now and then takes a passage that says something else about the brand, or overlooks what comes right after it. Shown only these, it notices.
        var rows = needs.SelectMany(need => need.Picks, (need, pick) => (need.Need, Pick: pick)).Take(MaxItems).ToArray();
        if (rows.Length == 0) return needs;
        var following = FreeCheckInsightRules.Following(record, rows.Select(row => row.Pick));
        var content = JsonSerializer.Serialize(new { rows = rows.Select((row, index) => new { row = index + 1, need = row.Need, brand = row.Pick.Brand, text = row.Pick.Quote, after = following[index] }) }, Json);
        var fitting = await DraftAsync("confirm", FreeCheckInsightPrompts.Confirm, content, configuration, root => Fitting(root, rows.Length), ct);
        // Numbered in the same order; a row without an answer fits nobody.
        var number = 0;
        return [.. needs.Select(need => need with { Picks = [.. need.Picks.Select(pick => pick with { Fitting = fitting.GetValueOrDefault(++number, []) })] })];
    }

    private static string Content(FreeCheckInsightRecord record, IReadOnlyList<FreeCheckInsightAnswer> answers) => JsonSerializer.Serialize(new
    {
        brand = record.BrandName, category = record.Category, competitor = record.CompetitorName,
        answers = answers.Select(answer => new
        {
            sample = answer.Id, platform = answer.DisplayName, question = answer.Question, brandMentioned = answer.BrandMentioned,
            competitorMentioned = answer.CompetitorMentioned, sources = answer.CitationCount, text = answer.Text
        })
    }, Json);

    private async Task<T> DraftAsync<T>(string part, string prompt, string content, ResearchProviderConfiguration configuration, Func<JsonElement, T?> read, CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            var started = Stopwatch.StartNew();
            LunaGatewayResponse response;
            try { response = await gateway.SendAsync(configuration, Model, attempt == 0 ? prompt : prompt + FreeCheckInsightPrompts.Repair, content, Errors, ct); }
            // The connection broke while the answer was being read.
            catch (Exception exception) when (exception is IOException or HttpRequestException) { throw new FreeCheckInsightException("MODEL_UNAVAILABLE", exception); }
            var (input, output) = LunaReputationSentimentClassifier.ReadUsage(response.Body);
            var draft = Parse(response.Body, read);
            logger?.LogInformation(CallEvent, "FreeCheckInsightCall part={Part} model={Model} promptTokens={PromptTokens} completionTokens={CompletionTokens} elapsedMs={ElapsedMs} usable={Usable}",
                part, Model, input, output, started.ElapsedMilliseconds, draft is not null);
            if (draft is not null) return draft;
            if (attempt == 1) throw new FreeCheckInsightException("MODEL_INVALID_OUTPUT");
        }
    }

    private static T? Parse<T>(string body, Func<JsonElement, T?> read) where T : class
    {
        try
        {
            using var document = LunaGatewayClient.ParseContentObject(body);
            return read(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    // Single fields may be missing or of another type, the rules then drop that entry. An object without any of the expected lists is not an answer.
    private static FreeCheckPortraitDraft? Portrait(JsonElement root) => List(root, "praised") is null && List(root, "criticized") is null
        && List(root, "competitorStrengths") is null && List(root, "toVerify") is null && List(root, "actions") is null ? null
        : new(Points(root, "praised"), Points(root, "criticized"), Points(root, "competitorStrengths"), Points(root, "toVerify"),
            [.. (List(root, "actions") ?? []).Select(action => new FreeCheckActionDraft(Text(action, "issue"), Text(action, "title"), Text(action, "how"), Strings(action, "basis")))],
            Strings(root, "brandAliases"), Strings(root, "competitorAliases"), Strings(root, "otherBrands"));

    // The two brands of the check have a place of their own in every row: among the others the model often forgot them.
    private static IReadOnlyList<FreeCheckNeedDraft>? Needs(JsonElement root, FreeCheckInsightRecord record)
    {
        static FreeCheckPickDraft Pick(JsonElement pick, string? brand) => new(brand, Text(pick, "sample"), Text(pick, "quote"));
        static IEnumerable<FreeCheckPickDraft> Slot(JsonElement need, string name, string brand) => Value(need, name) is { ValueKind: JsonValueKind.Object } pick ? [Pick(pick, brand)] : [];
        return List(root, "needs") is not { } needs ? null : [.. needs.Select(need => new FreeCheckNeedDraft(Text(need, "need"),
            [.. Slot(need, "brandPick", record.BrandName), .. Slot(need, "competitorPick", record.CompetitorName), .. (List(need, "picks") ?? []).Select(pick => Pick(pick, Text(pick, "brand")))]))];
    }

    // Who fits in each row; "无" is nobody. A row answered twice is not clear, and without an answer to any row it is no answer at all.
    private static Dictionary<int, string[]>? Fitting(JsonElement root, int count)
    {
        var rows = (List(root, "rows") ?? []).Select(row => (Row: Value(row, "row") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var index) ? index : 0, Brands: Strings(row, "brands").Where(name => name.Trim() is not ("" or "无" or "没有" or "none" or "null")).ToArray()))
            .Where(row => row.Row >= 1 && row.Row <= count).GroupBy(row => row.Row).ToDictionary(group => group.Key, group => group.Count() == 1 ? group.First().Brands : []);
        return rows.Count == 0 ? null : rows;
    }

    private static FreeCheckPointDraft[] Points(JsonElement root, string name) => [.. (List(root, name) ?? []).Select(point => new FreeCheckPointDraft(Text(point, "point"),
        [.. (List(point, "quotes") ?? []).Select(quote => new FreeCheckQuoteDraft(Text(quote, "sample"), Text(quote, "quote")))]))];

    private static JsonElement? Value(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : null;

    private static JsonElement[]? List(JsonElement parent, string name) => Value(parent, name) is { ValueKind: JsonValueKind.Array } list ? [.. list.EnumerateArray().Take(MaxItems)] : null;

    private static string[] Strings(JsonElement parent, string name) =>
        [.. (List(parent, name) ?? []).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)];

    private static string? Text(JsonElement parent, string name) => Value(parent, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}
