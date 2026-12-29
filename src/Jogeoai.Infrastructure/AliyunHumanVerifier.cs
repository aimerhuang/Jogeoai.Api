using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 阿里云验证码 2.0 的服务端校验（VerifyIntelligentCaptcha，2023-03-05）。
/// <list type="bullet">
/// <item>验证参数原样转发，并带上服务端配置的场景 ID。每次调用最多等 3 秒；只有对方报内部错误（HTTP 5xx 或 InternalError）才重试一次，超时不重试。</item>
/// <item>对方判定不通过，或认为参数缺失、不合法，都是 Rejected：请求里只有验证参数来自访客，这类错误一旦放行，随便填一个参数就能绕过验证。</item>
/// <item>超时、网络错误、限流和对方故障是 Unavailable，日志 4402 记为警告；密钥、签名、权限或服务未开通等我方问题也是 Unavailable，
/// 但记为错误，因为修好之前表单没有验证保护。</item>
/// <item>日志只有 HTTP 状态、对方的 Code / VerifyCode 和异常类型，不含验证参数、密钥和对方返回的说明文字。</item>
/// </list>
/// </summary>
/// <param name="clients">HttpClient 工厂，使用命名客户端 <see cref="ClientName"/>；它不得跟随重定向，否则验证参数会被转发到别的主机。</param>
/// <param name="options">场景、身份标、区域与子账号密钥。</param>
/// <param name="time">签名时间与单次超时的时钟。</param>
/// <param name="logger">日志。</param>
public sealed class AliyunHumanVerifier(IHttpClientFactory clients, IOptions<FreeCheckCaptchaOptions> options, TimeProvider time,
    ILogger<AliyunHumanVerifier> logger) : IHumanVerifier
{
    /// <summary>命名 HttpClient。</summary>
    public const string ClientName = "aliyun-captcha";

    // A published genuine parameter has about 1,500 characters; the whole submission is limited to 16 KB.
    private const int MaxTokenLength = 12 * 1024;

    // Room for the longest parameter echoed three times in JSON escapes (six bytes a character), so that nobody can push a verdict beyond the
    // limit by sending a long one.
    private const int MaxResponseBytes = 256 * 1024;

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);
    private static readonly EventId UnavailableEvent = new(4402, "HumanVerificationUnavailable");

    // Beginnings of the codes about our key, signature, clock, permission or interface version. The gateway reports these with 400, 403 or
    // 404, and nothing a visitor sends can cause them.
    private static readonly string[] AccountCodes =
    [
        "InvalidAccessKey", "MissingAccessKey", "MissingHeader", "Signature", "IncompleteSignature", "InvalidSignature", "InvalidTimeStamp",
        "Forbidden", "NoPermission", "InvalidAction", "InvalidApi", "InvalidVersion",
    ];

    /// <inheritdoc />
    public FreeCheckCaptchaView? ClientParameters =>
        new(FreeCheckCaptchaOptions.Aliyun, options.Value.SceneId, options.Value.Prefix, options.Value.Region);

    /// <inheritdoc />
    public async Task<HumanVerificationOutcome> VerifyAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength) return HumanVerificationOutcome.Rejected;
        // Built outside the try block: only what happens on the way to the vendor may count as an outage.
        var body = Encoding.ASCII.GetBytes(AliyunRpcSigner.Encode([new("CaptchaVerifyParam", token), new("SceneId", options.Value.SceneId)]));
        try
        {
            var reply = await SendAsync(body, ct);
            if (reply.IsServerError) reply = await SendAsync(body, ct);
            var (outcome, level) = Judge(reply);
            logger.Log(level, outcome == HumanVerificationOutcome.Unavailable ? UnavailableEvent : default,
                "HumanVerification{Outcome} status={Status} code={Code} verifyCode={VerifyCode}",
                outcome, reply.Status, Loggable(reply.Code), Loggable(reply.VerifyCode));
            return outcome;
        }
        catch (Exception exception)
        {
            // The visitor left. That is neither an outage nor a verdict, whatever exception the aborted call ended with.
            ct.ThrowIfCancellationRequested();
            var outage = exception is HttpRequestException or IOException or OperationCanceledException;
            logger.Log(outage ? LogLevel.Warning : LogLevel.Error, UnavailableEvent, "HumanVerificationUnavailable error={ErrorType}", exception.GetType().Name);
            return HumanVerificationOutcome.Unavailable;
        }
    }

    private async Task<Reply> SendAsync(byte[] body, CancellationToken ct)
    {
        var settings = options.Value;
        using var request = AliyunRpcSigner.CreateRequest(HttpMethod.Post,
            settings.Region == "sgp" ? "captcha.ap-southeast-1.aliyuncs.com" : "captcha.cn-shanghai.aliyuncs.com", [],
            [
                new("content-type", "application/x-www-form-urlencoded"),
                new("x-acs-action", "VerifyIntelligentCaptcha"),
                new("x-acs-version", "2023-03-05"),
                new("x-acs-date", time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                new("x-acs-signature-nonce", RandomNumberGenerator.GetHexString(32, lowercase: true)),
            ], body, settings.AccessKeyId, settings.AccessKeySecret);
        request.Headers.Accept.Add(new("application/json"));
        using var timeout = new CancellationTokenSource(AttemptTimeout, time);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, attempt.Token);
        return Reply.Parse((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(attempt.Token));
    }

    // The code is judged before the HTTP status, which is ambiguous: the vendor answers an invalid parameter with 401, a wrong key with 404
    // and a wrong signature or clock with 400.
    private static (HumanVerificationOutcome Outcome, LogLevel Level) Judge(Reply reply)
    {
        if (reply.Reports("InternalError", "Throttling")) return (HumanVerificationOutcome.Unavailable, LogLevel.Warning);
        if (reply.Reports(AccountCodes)) return (HumanVerificationOutcome.Unavailable, LogLevel.Error);
        if (reply.Reports("Missing", "Invalid")) return (HumanVerificationOutcome.Rejected, LogLevel.Information);
        return reply.Status switch
        {
            401 or 403 => (HumanVerificationOutcome.Unavailable, LogLevel.Error),
            408 or 429 or >= 500 => (HumanVerificationOutcome.Unavailable, LogLevel.Warning),
            // Any other complaint about the request is about the parameter, the only part of it that varies.
            >= 400 => (HumanVerificationOutcome.Rejected, LogLevel.Information),
            >= 200 and < 300 when reply.VerifyResult == false => (HumanVerificationOutcome.Rejected, LogLevel.Information),
            // Other passes are worth a trace: T002 is the vendor letting everyone through under load, T005 a test mode left on in its console.
            >= 200 and < 300 when reply.VerifyResult == true => (HumanVerificationOutcome.Passed, reply.VerifyCode == "T001" ? LogLevel.Debug : LogLevel.Information),
            _ => (HumanVerificationOutcome.Unavailable, LogLevel.Warning),
        };
    }

    // The text comes from outside: only what looks like a code is logged, so an echoed parameter never is.
    private static string Loggable(string? code) =>
        code is { Length: > 0 and <= 64 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? code : "-";

    /// <summary>应答中用来下结论的部分；读不懂的应答只有 HTTP 状态。</summary>
    private sealed record Reply(int Status, string? Code = null, bool? VerifyResult = null, string? VerifyCode = null)
    {
        internal bool IsServerError => Status >= 500 || Reports("InternalError");

        internal bool Reports(params string[] codes) =>
            Code is { } reported && codes.Any(code => reported.StartsWith(code, StringComparison.OrdinalIgnoreCase));

        internal static Reply Parse(int status, byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var result = Property(document.RootElement, "Result");
                return new(status, Text(document.RootElement, "Code"), Property(result, "VerifyResult").ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                }, Text(result, "VerifyCode"));
            }
            // InvalidOperationException: a string that is not valid UTF-8.
            catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return new(status); }
        }

        private static JsonElement Property(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

        private static string? Text(JsonElement parent, string name) =>
            Property(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }
}
