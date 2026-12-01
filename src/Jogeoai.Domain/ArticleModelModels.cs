using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>
/// 文章模型的运行配置（迁移 058 article_model_settings 的一行，或未迁移时由 deepseek-article 研究配置映射而来）。
/// 只在服务端内部流转：凭据不出现在 <see cref="ToString"/> 与 JSON 序列化结果中。
/// </summary>
/// <param name="Id">模型行标识；未迁移时的退回配置为空 GUID。</param>
/// <param name="Name">显示名称。</param>
/// <param name="ApiUrl">OpenAI 兼容 Chat Completions 地址。</param>
/// <param name="Model">请求体中的模型名。</param>
/// <param name="Credential">API Key（只在服务端使用）。</param>
/// <param name="TimeoutSeconds">单个模型的调用超时秒数。</param>
/// <param name="DisableThinking">是否在请求体中发送 thinking: {type: disabled}。</param>
public sealed record ArticleModelConfiguration(Guid Id, string Name, string ApiUrl, string Model,
    [property: JsonIgnore] string Credential, int TimeoutSeconds, bool DisableThinking)
{
    /// <summary>不含凭据的描述文本。</summary>
    public override string ToString()
        => $"ArticleModelConfiguration {{ Id = {Id}, Name = {Name}, ApiUrl = {ApiUrl}, Model = {Model}, TimeoutSeconds = {TimeoutSeconds}, DisableThinking = {DisableThinking} }}";
}

/// <summary>后台「文章写作模型」列表中的一个模型（不含 API Key，只显示末 4 位提示）。</summary>
/// <param name="Id">模型标识。</param>
/// <param name="Name">显示名称，全局唯一。</param>
/// <param name="ApiUrl">OpenAI 兼容 Chat Completions 接口地址（完整的 /chat/completions 地址）。</param>
/// <param name="Model">调用时请求体中的模型名。</param>
/// <param name="CredentialHint">API Key 末 4 位提示，如 ****abcd；未配置时为空。</param>
/// <param name="CredentialConfigured">是否已配置 API Key。</param>
/// <param name="Priority">优先级 1–999，数字越小越先调用；同值按创建时间先后。</param>
/// <param name="Enabled">是否启用；停用的模型不参与调用。</param>
/// <param name="DisableThinking">是否关闭思考：开启时请求体发送 thinking: {type: disabled}，否则不发送该字段。</param>
/// <param name="TimeoutSeconds">单个模型的调用超时秒数（30–900）。</param>
/// <param name="UpdatedAt">最后修改时间（UTC）。</param>
public sealed record ArticleModelView(Guid Id, string Name, string ApiUrl, string Model, string? CredentialHint,
    bool CredentialConfigured, int Priority, bool Enabled, bool DisableThinking, int TimeoutSeconds, DateTimeOffset UpdatedAt);

/// <summary>新增或修改文章写作模型的请求。</summary>
/// <param name="Name">显示名称，1–64 字符，不可与其他模型重名。</param>
/// <param name="ApiUrl">OpenAI 兼容 Chat Completions 接口地址：绝对 http/https 地址，不含账号信息、查询串与片段，最长 2048 字符。</param>
/// <param name="Model">调用时请求体中的模型名，1–128 字符。</param>
/// <param name="Credential">API Key：新增时必填；修改时留空表示保留原 Key。最长 4096 字符，不能含空白字符。</param>
/// <param name="Priority">优先级 1–999，数字越小越先调用。</param>
/// <param name="Enabled">是否启用，缺省为启用。</param>
/// <param name="DisableThinking">是否关闭思考，缺省为不关闭（请求体不发送 thinking 字段）。</param>
/// <param name="TimeoutSeconds">单个模型的调用超时秒数 30–900，缺省 300。</param>
public sealed record ArticleModelWrite(string Name, string ApiUrl, string Model, string? Credential, int Priority,
    bool Enabled = true, bool DisableThinking = false, int? TimeoutSeconds = null)
{
    /// <summary>不含 API Key 的描述文本。</summary>
    public override string ToString()
        => $"ArticleModelWrite {{ Name = {Name}, ApiUrl = {ApiUrl}, Model = {Model}, CredentialProvided = {!string.IsNullOrWhiteSpace(Credential)}, Priority = {Priority}, Enabled = {Enabled}, DisableThinking = {DisableThinking}, TimeoutSeconds = {TimeoutSeconds} }}";
}

/// <summary>校验与规范化后的文章模型写入值。</summary>
/// <param name="Name">显示名称。</param>
/// <param name="ApiUrl">规范化后的接口地址。</param>
/// <param name="Model">模型名。</param>
/// <param name="Credential">新 API Key；为空表示保留原值。</param>
/// <param name="CredentialHint">新 API Key 的末 4 位提示；为空表示保留原值。</param>
/// <param name="Priority">优先级。</param>
/// <param name="Enabled">是否启用。</param>
/// <param name="DisableThinking">是否关闭思考。</param>
/// <param name="TimeoutSeconds">超时秒数。</param>
public sealed record ArticleModelNormalizedWrite(string Name, string ApiUrl, string Model, string? Credential, string? CredentialHint,
    int Priority, bool Enabled, bool DisableThinking, int TimeoutSeconds)
{
    /// <summary>不含凭据的描述文本。</summary>
    public override string ToString()
        => $"ArticleModelNormalizedWrite {{ Name = {Name}, ApiUrl = {ApiUrl}, Model = {Model}, Priority = {Priority}, Enabled = {Enabled}, DisableThinking = {DisableThinking}, TimeoutSeconds = {TimeoutSeconds} }}";
}

/// <summary>文章模型列表（迁移 058）的规则、上限与错误码。</summary>
public static class ArticleModelRules
{
    /// <summary>最多可配置的文章模型数。</summary>
    public const int MaxModels = 10;
    /// <summary>生成版本与微调记录中写入的 provider 值。</summary>
    public const string LegacyProvider = "article-model";
    /// <summary>迁移 058 种子与未迁移时退回配置使用的模型名（升级前代码固定的 DeepSeek-V4.1-Flash）。</summary>
    public const string LegacyModel = "deepseek-flash";
    /// <summary>未迁移时退回读取、以及阶段 4 联网搜索继续使用的研究配置行（迁移 033）。</summary>
    public const string LegacyResearchProvider = "deepseek-article";
    /// <summary>新建模型的缺省超时秒数。</summary>
    public const int DefaultTimeoutSeconds = 300;
    /// <summary>超时下限（秒）。</summary>
    public const int MinTimeoutSeconds = 30;
    /// <summary>超时上限（秒）。</summary>
    public const int MaxTimeoutSeconds = 900;
    /// <summary>优先级下限。</summary>
    public const int MinPriority = 1;
    /// <summary>优先级上限。</summary>
    public const int MaxPriority = 999;
    /// <summary>名称最大长度。</summary>
    public const int NameMaxLength = 64;
    /// <summary>模型名最大长度。</summary>
    public const int ModelMaxLength = 128;
    /// <summary>接口地址最大长度。</summary>
    public const int ApiUrlMaxLength = 2048;
    /// <summary>API Key 最大长度。</summary>
    public const int CredentialMaxLength = 4096;

    /// <summary>字段校验失败（400）。</summary>
    public const string InvalidCode = "INVALID_ARTICLE_MODEL";
    /// <summary>模型不存在（404）。</summary>
    public const string NotFoundCode = "ARTICLE_MODEL_NOT_FOUND";
    /// <summary>名称与已有模型重复（409）。</summary>
    public const string NameExistsCode = "ARTICLE_MODEL_NAME_EXISTS";
    /// <summary>已达到 10 个模型上限（409）。</summary>
    public const string LimitReachedCode = "ARTICLE_MODEL_LIMIT_REACHED";
    /// <summary>迁移 058 尚未执行（503）。</summary>
    public const string SchemaNotMigratedCode = "ARTICLE_MODEL_SCHEMA_NOT_MIGRATED";

    /// <summary>校验并规范化写入请求；不通过时抛出 400 <see cref="InvalidCode"/>。</summary>
    /// <param name="write">写入请求。</param>
    /// <param name="creating">是否为新增（新增时 API Key 必填）。</param>
    public static ArticleModelNormalizedWrite Normalize(ArticleModelWrite? write, bool creating)
    {
        if (write is null) throw Invalid("请求体不能为空。");
        var name = write.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > NameMaxLength || name.Any(char.IsControl))
            throw Invalid("名称需为 1–64 个字符，且不能包含控制字符。");
        var apiUrl = NormalizeApiUrl(write.ApiUrl) ?? throw Invalid("接口地址需为绝对 http/https 地址，不含账号信息、查询串与片段，且不超过 2048 个字符。");
        var model = write.Model?.Trim() ?? string.Empty;
        if (model.Length is < 1 or > ModelMaxLength || model.Any(char.IsControl))
            throw Invalid("模型名需为 1–128 个字符，且不能包含控制字符。");
        string? credential = null;
        if (!string.IsNullOrWhiteSpace(write.Credential))
        {
            credential = write.Credential.Trim();
            if (credential.Length > CredentialMaxLength || credential.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
                throw Invalid("API Key 不能超过 4096 个字符，且不能包含空白或控制字符。");
        }
        else if (creating) throw Invalid("新增模型需要填写 API Key。");
        if (write.Priority is < MinPriority or > MaxPriority) throw Invalid("优先级需为 1–999 的整数。");
        var timeout = write.TimeoutSeconds ?? DefaultTimeoutSeconds;
        if (timeout is < MinTimeoutSeconds or > MaxTimeoutSeconds) throw Invalid("超时需为 30–900 秒。");
        return new ArticleModelNormalizedWrite(name, apiUrl, model, credential, credential is null ? null : CredentialHint(credential),
            write.Priority, write.Enabled, write.DisableThinking, timeout);
    }

    /// <summary>规范化接口地址（规则同研究 Provider 设置）；无效时返回空。</summary>
    /// <param name="value">原始地址。</param>
    public static string? NormalizeApiUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;
        var normalized = uri.ToString().TrimEnd('/');
        return normalized.Length is < 1 or > ApiUrlMaxLength ? null : normalized;
    }

    /// <summary>API Key 末 4 位提示：长度不超过 4 时只显示 ****。</summary>
    /// <param name="credential">API Key。</param>
    public static string CredentialHint(string credential)
        => credential.Length <= 4 ? "****" : $"****{credential[^4..]}";

    private static CollectorStoreException Invalid(string message) => new(InvalidCode, message, 400);
}
