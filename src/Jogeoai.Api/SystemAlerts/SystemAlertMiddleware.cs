using System.Text.Json;

namespace Jogeoai.Api;

/// <summary>
/// 在写出响应前记下错误体里的 <c>error.code</c> 与 <c>error.message</c>，供 <see cref="SystemAlertMiddleware"/> 使用。
/// 作为全局过滤器放在一处，用共享基类和自行拼错误体的 Controller 都能覆盖；不修改响应。
/// </summary>
public sealed class SystemAlertResultFilter : IAlwaysRunResultFilter
{
    /// <summary>HttpContext.Items 中保存错误码与说明的键。</summary>
    public const string ItemKey = "Jogeoai.SystemAlertError";

    /// <inheritdoc />
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { StatusCode: { } status, Value: { } value } || !SystemAlertRules.MayAlert(context.HttpContext, status))
            return;
        try
        {
            var body = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return;
            string? Text(string name) => error.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            context.HttpContext.Items[ItemKey] = new SystemAlertError(Text("code"), Text("message"));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Not serializable here: the alert falls back to the status code.
        }
    }

    /// <inheritdoc />
    public void OnResultExecuted(ResultExecutedContext context) { }
}

/// <summary>
/// 请求处理完后按 <see cref="SystemAlertRules"/> 记录系统告警；未捕获异常记录后原样抛出，响应不变。只写内存缓冲，不等数据库。
/// 放在会话中间件之外：会话校验自身出错也能记录，而返回途中已能读到它写入的身份。
/// </summary>
/// <param name="next">下一个中间件。</param>
/// <param name="recorder">告警记录。</param>
/// <param name="logger">日志。</param>
public sealed class SystemAlertMiddleware(RequestDelegate next, ISystemAlertRecorder recorder, ILogger<SystemAlertMiddleware> logger)
{
    /// <summary>处理请求。</summary>
    /// <param name="context">当前请求。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception exception)
        {
            Record(context, StatusCodes.Status500InternalServerError, exception);
            throw;
        }
        Record(context, context.Response.StatusCode, null);
    }

    private void Record(HttpContext context, int status, Exception? exception)
    {
        // 客户端已断开：取消引起的失败不是系统故障。
        if (status < 400 || context.RequestAborted.IsCancellationRequested) return;
        try
        {
            if (SystemAlertRules.Evaluate(context, status, context.Items[SystemAlertResultFilter.ItemKey] as SystemAlertError, exception) is { } signal)
                recorder.Record(signal);
        }
        catch (Exception failure)
        {
            // Recording must never change the response or hide the original exception.
            logger.LogWarning(new EventId(7304, "SystemAlertRecordFailed"), "Recording a system alert failed ({ErrorType}).", failure.GetType().Name);
        }
    }
}
