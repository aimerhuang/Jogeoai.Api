namespace Jogeoai.Api.Controllers;

/// <summary>
/// 系统管理员管理 DeepSeek（官方 Anthropic 兼容 Messages API + 服务端 web_search）连接设置并执行诊断请求；响应从不包含凭据。
/// 依赖迁移 025（表）与 030（默认行）。引用记录的是检索来源（每次搜索返回的结果），接口不提供行内引用。
/// </summary>
[ApiController, Route("api/v1/providers/deepseek")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class DeepSeekProviderController(
    IAnswerProviderSettingsStore settingsStore,
    IDeepSeekAnswerClient client,
    IResearchStore adminStore) : ControllerBase
{
    private static readonly string Provider = AnswerProviderDefinition.DeepSeekApi.Provider;

    private AnswerProviderEndpoints Endpoints => new(this, adminStore, settingsStore);

    /// <summary>返回 DeepSeek 设置（地址、模型、启用状态、超时、选项与凭据提示），不包含凭据；没有设置行时返回默认值（deepseek-flash、关闭思考、最多 5 次搜索、未启用）。仅限系统管理员。</summary>
    /// <param name="cancellationToken">取消数据库读取的令牌。</param>
    [HttpGet("settings"), ProducesResponseType<AnswerProviderSettingsView>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<AnswerProviderSettingsView>> GetSettings(CancellationToken cancellationToken)
        => await Endpoints.GetSettings(Provider, DefaultView, cancellationToken);

    /// <summary>
    /// 保存 DeepSeek 设置；凭据为空时保留已保存的凭据。选项只接受 requestMode=web_search、空 sources、maxToolCalls 1–10、
    /// 空 reasoningEffort 与 thinking=disabled/enabled（省略时为 disabled）。timeoutSeconds 不应超过 Worker 租约
    /// DeepSeek:Worker:LeaseSeconds（默认 300 秒）。仅限系统管理员。
    /// </summary>
    /// <param name="request">地址、模型、可选凭据、启用开关、超时与选项。</param>
    /// <param name="cancellationToken">取消数据库写入的令牌。</param>
    [HttpPut("settings"), ProducesResponseType<AnswerProviderSettingsView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<AnswerProviderSettingsView>> SaveSettings([FromBody] SaveAnswerProviderSettingsRequest request,
        CancellationToken cancellationToken)
        => await Endpoints.SaveSettings(Provider, request, cancellationToken);

    /// <summary>用已保存的设置向 DeepSeek 提交一个问题（开启联网搜索），返回规范化 Markdown 回答、搜索词、检索来源、模型版本与用量摘要；仅限系统管理员。</summary>
    /// <param name="request">问题与可选区域语言。</param>
    /// <param name="cancellationToken">取消外部请求的令牌。</param>
    [HttpPost("test"), ProducesResponseType<DeepSeekTestResult>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(502), ProducesResponseType(503), ProducesResponseType(504)]
    public async Task<ActionResult<DeepSeekTestResult>> Test([FromBody] DeepSeekTestRequest request, CancellationToken cancellationToken)
        => await Endpoints.Test<DeepSeekProviderException>(Provider, request?.Prompt, request?.Locale,
            (prompt, locale, country) => client.AskAsync(new DeepSeekAnswerRequest(prompt, locale, country), cancellationToken),
            answer => new DeepSeekTestResult(answer.Provider, answer.Engine, answer.ModelVersion,
                answer.ResultQuality?.ModelVersionProvided ?? false, answer.AnswerText, answer.AnswerPresent, answer.Citations,
                answer.WebQueries, answer.QueryAvailability, answer.ResultQuality, DeepSeekUsageSummary.FromRawOutput(answer.RawOutput),
                answer.CapturedAt),
            code => code switch
            {
                DeepSeekErrorCodes.NotConfigured or DeepSeekErrorCodes.InsufficientBalance or DeepSeekErrorCodes.RateLimited
                    => StatusCodes.Status503ServiceUnavailable,
                DeepSeekErrorCodes.Timeout => StatusCodes.Status504GatewayTimeout,
                DeepSeekErrorCodes.InvalidRequest => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status502BadGateway,
            }, cancellationToken);

    // Shown when migration 025 is deployed but the 030 seed row is missing; nothing is written.
    private static AnswerProviderSettingsView DefaultView(string provider) => new(provider, DeepSeekDefaults.ApiUrl, DeepSeekDefaults.Model, false,
        DeepSeekDefaults.TimeoutSeconds, DeepSeekDefaults.Options(), null, false, null);
}

// DeepSeek / 豆包 / PackyAPI 设置控制器共享的动作主体：先校验系统管理员，再执行动作；业务异常按 StoreErrorResponse 返回。
internal sealed class AnswerProviderEndpoints(ControllerBase controller, IResearchStore adminStore, IAnswerProviderSettingsStore settingsStore)
{
    private const int MaximumPromptLength = 10_000;

    internal Task<ActionResult> GetSettings(string? provider, Func<string, AnswerProviderSettingsView> defaults,
        CancellationToken cancellationToken)
        => Run(provider, async p => new OkObjectResult(await settingsStore.GetAsync(p, cancellationToken) ?? defaults(p)), cancellationToken);

    internal Task<ActionResult> SaveSettings(string? provider, SaveAnswerProviderSettingsRequest? request, CancellationToken cancellationToken)
        => Run(provider, async p => request is null
            ? Error(StatusCodes.Status400BadRequest, AnswerProviderSettingsRules.InvalidSettings, "请求体不能为空。")
            : new OkObjectResult(await settingsStore.SaveAsync(p, request, cancellationToken)), cancellationToken);

    internal Task<ActionResult> Test<TException>(string? provider, string? requestPrompt, string? requestLocale,
        Func<string, string, string, Task<CloroAnswerSnapshot>> ask, Func<CloroAnswerSnapshot, object> result,
        Func<string, int> status, CancellationToken cancellationToken) where TException : AnswerProviderException
        => Run(provider, async p =>
        {
            var prompt = requestPrompt?.Trim();
            if (string.IsNullOrEmpty(prompt) || prompt.Length > MaximumPromptLength)
                return Error(StatusCodes.Status400BadRequest, "INVALID_TEST_REQUEST", $"prompt 必须为 1–{MaximumPromptLength} 个字符。");
            var definition = AnswerProviderDefinition.TryGet(p)!;
            var locale = string.IsNullOrWhiteSpace(requestLocale) ? definition.DefaultLocale : requestLocale.Trim();
            if (locale.Length > 35 || locale.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                return Error(StatusCodes.Status400BadRequest, "INVALID_TEST_REQUEST", "locale 必须为 BCP-47 区域语言标识。");
            try { return new OkObjectResult(result(await ask(prompt, locale, definition.DefaultCountry))); }
            catch (TException exception)
            {
                return new ObjectResult(new
                {
                    error = new { code = exception.Code, message = exception.Message, retryable = exception.Retryable, deferMinutes = exception.DeferMinutes },
                }) { StatusCode = status(exception.Code) };
            }
        }, cancellationToken);

    // A null provider only comes from an unknown PackyAPI channel in the route.
    private async Task<ActionResult> Run(string? provider, Func<string, Task<ActionResult>> action, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(controller, adminStore, cancellationToken) is { } failure) return failure;
        if (provider is null)
            return Error(StatusCodes.Status404NotFound, AnswerProviderSettingsRules.ProviderNotSupported, "PackyAPI 渠道只支持 qwen、glm、kimi、yuanbao。");
        try { return await action(provider); }
        catch (CollectorStoreException exception) { return new ObjectResult(StoreErrorResponse.Body(exception)) { StatusCode = exception.StatusCode }; }
    }

    private static ObjectResult Error(int status, string code, string message) => new(new { error = new { code, message } }) { StatusCode = status };
}

/// <summary>DeepSeek 诊断请求。</summary>
/// <param name="Prompt">提交给 DeepSeek 的问题，1–10000 个字符。</param>
/// <param name="Locale">BCP-47 区域语言；省略时为 zh-CN。</param>
public sealed record DeepSeekTestRequest(string Prompt, string? Locale = null);

/// <summary>DeepSeek 诊断结果：与采集入库同源的规范化回答，不包含凭据与原始响应。</summary>
/// <param name="Provider">固定为 deepseek_api。</param>
/// <param name="Engine">固定为 deepseek。</param>
/// <param name="ModelVersion">DeepSeek 返回的模型；缺失时为配置的模型。</param>
/// <param name="ModelVersionProvided">模型版本是否由 DeepSeek 响应提供。</param>
/// <param name="TextContent">规范化后的 Markdown 回答正文（不含搜索前的引导语）；空正文表示未生成回答。</param>
/// <param name="AnswerPresent">回答是否非空。</param>
/// <param name="Citations">检索来源（每次搜索返回的结果）按出现顺序去重后的公开链接（地址、域名、标题、位置），最多 100 条；不是回答中的行内引用。</param>
/// <param name="WebQueries">web_search 使用的搜索词，忽略空串，去重保序。</param>
/// <param name="QueryAvailability">搜索词可用状态：available 有搜索词、empty 模型未触发搜索、unknown 触发了搜索但没有非空搜索词。</param>
/// <param name="ResultQuality">规范化质量（来源保留情况、模型版本、无回答原因）。</param>
/// <param name="Usage">DeepSeek usage 摘要（token 与搜索次数）；响应未提供时为空。</param>
/// <param name="CapturedAt">回答捕获的 UTC 时间。</param>
public sealed record DeepSeekTestResult(string Provider, string Engine, string ModelVersion, bool ModelVersionProvided, string TextContent,
    bool AnswerPresent, IReadOnlyList<CloroCitation> Citations, IReadOnlyList<string> WebQueries, string QueryAvailability,
    CloroResultQuality? ResultQuality, DeepSeekUsageSummary? Usage, DateTimeOffset CapturedAt);
