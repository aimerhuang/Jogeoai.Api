namespace Jogeoai.Api.Controllers;

/// <summary>
/// Controller 共享的业务错误响应与执行包装：<see cref="CollectorStoreException"/> 统一映射为
/// <c>{ error: { code, message[, details] } }</c>（见 <see cref="StoreErrorResponse"/>），状态码取异常的 StatusCode。
/// </summary>
public abstract class JogeoaiController : ControllerBase
{
    /// <summary>把业务异常转换为错误响应。</summary>
    /// <param name="exception">业务异常。</param>
    protected ObjectResult Error(CollectorStoreException exception) => StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception));

    /// <summary>构造 <c>{ error: { code, message } }</c> 错误响应。</summary>
    /// <param name="status">HTTP 状态码。</param>
    /// <param name="code">稳定错误码。</param>
    /// <param name="message">中文错误说明。</param>
    protected ObjectResult Error(int status, string code, string message) => StatusCode(status, new { error = new { code, message } });

    /// <summary>执行动作；业务异常转换为错误响应。</summary>
    /// <param name="action">动作主体。</param>
    protected virtual async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>执行查询并以 200 返回结果；业务异常转换为错误响应。</summary>
    /// <param name="action">返回响应体的查询。</param>
    protected async Task<ActionResult<T>> Query<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>执行查询：结果为 null 时 404 RESOURCE_NOT_FOUND，否则以 <paramref name="success"/> 返回；业务异常转换为错误响应。</summary>
    /// <param name="action">返回响应体的查询。</param>
    /// <param name="success">成功状态码。</param>
    /// <param name="notFound">404 时的中文说明。</param>
    protected async Task<IActionResult> Found(Func<Task<object?>> action, int success = 200, string notFound = "资源不存在。")
    {
        try
        {
            return await action() is { } value ? StatusCode(success, value)
                : NotFound(new { error = new { code = "RESOURCE_NOT_FOUND", message = notFound } });
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }
}
