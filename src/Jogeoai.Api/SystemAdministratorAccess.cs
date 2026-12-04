using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jogeoai.Api;

/// <summary>Cloro 全局配置接口共用的系统管理员校验：未登录 401、非系统管理员 403、迁移缺失 503。</summary>
internal static class SystemAdministratorAccess
{
    /// <summary>通过时返回空值，否则返回应直接响应的错误结果。</summary>
    internal static async Task<ActionResult?> RequireAsync(ControllerBase controller, IResearchStore store,
        CancellationToken cancellationToken)
        => await CheckAsync(controller.HttpContext, store, cancellationToken);

    /// <summary>按请求上下文校验；通过时返回空值，否则返回应直接响应的错误结果。</summary>
    internal static async Task<ObjectResult?> CheckAsync(HttpContext httpContext, IResearchStore store,
        CancellationToken cancellationToken)
    {
        var context = SessionAuthenticationMiddleware.GetContext(httpContext);
        if (context is null)
            return new UnauthorizedObjectResult(new { error = new { code = "AUTHENTICATION_REQUIRED", message = "请先登录。" } });
        try
        {
            if (!await store.IsSystemAdministratorAsync(context.User.UserId, cancellationToken))
                return new ObjectResult(new { error = new { code = "ADMIN_REQUIRED", message = "需要系统管理员权限。" } })
                    { StatusCode = StatusCodes.Status403Forbidden };
        }
        catch (CollectorStoreException exception) when (exception.StatusCode == 503)
        {
            return new ObjectResult(new { error = new { code = exception.Code, message = exception.Message } })
                { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }
        return null;
    }
}

/// <summary>
/// 在模型绑定之前完成系统管理员校验。用于带文件的上传接口：MVC 会在执行 action 前把整个 multipart 请求体读入缓冲，
/// 只在 action 内校验时，已登录的非管理员也能让服务器先接收完整文件才得到 403。授权过滤器先于绑定、请求大小检查与自动 400 执行。
/// action 内的 <see cref="SystemAdministratorAccess.RequireAsync"/> 保留作为第二道检查。
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SystemAdministratorBeforeBindingAttribute : Attribute, IAsyncAuthorizationFilter
{
    /// <inheritdoc />
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var store = context.HttpContext.RequestServices.GetRequiredService<IResearchStore>();
        if (await SystemAdministratorAccess.CheckAsync(context.HttpContext, store, context.HttpContext.RequestAborted) is { } failure)
            context.Result = failure;
    }
}
