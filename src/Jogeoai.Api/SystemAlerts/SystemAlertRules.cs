using System.Globalization;

namespace Jogeoai.Api;

/// <summary>接口响应里的错误码与固定文案（由 <see cref="SystemAlertResultFilter"/> 读出）。</summary>
/// <param name="Code">错误码。</param>
/// <param name="Message">错误说明。</param>
public sealed record SystemAlertError(string? Code, string? Message);

/// <summary>
/// 哪些接口失败算系统告警（唯一判定出处）。只看 <c>/api/v1</c>：
/// 状态码 5xx 或未捕获异常为错误；报表只读接口（<see cref="AnalyticsController"/> 的 GET）返回 400 为警告，因为这些参数由前端生成，
/// 被拒绝说明前后端不匹配。登录、权限、不存在、冲突、限流与普通表单校验都不算。告警管理接口自身不算，避免循环。
/// </summary>
public static class SystemAlertRules
{
    /// <summary>未捕获异常的错误码。</summary>
    public const string UnhandledCode = "UNHANDLED_EXCEPTION";

    // 报表接口上属于正常使用的 400：游标过期（页面会从头加载）、没有选团队。
    private static readonly string[] IgnoredReportCodes = ["INVALID_CURSOR", "TENANT_REQUIRED"];

    /// <summary>这个请求返回该状态码时是否可能是告警（不看错误码）。</summary>
    /// <param name="context">当前请求。</param>
    /// <param name="status">响应状态码。</param>
    public static bool MayAlert(HttpContext context, int status)
    {
        if (!context.Request.Path.StartsWithSegments("/api/v1") || context.GetEndpoint() is not { } endpoint) return false;
        var controller = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType();
        if (controller == typeof(AdminSystemAlertsController)) return false;
        return status >= 500 || (status == 400 && HttpMethods.IsGet(context.Request.Method) && controller == typeof(AnalyticsController));
    }

    /// <summary>生成告警；不算告警时返回空。</summary>
    /// <param name="context">已处理完的请求。</param>
    /// <param name="status">响应状态码；未捕获异常传 500。</param>
    /// <param name="error">响应里的错误码与说明。</param>
    /// <param name="exception">未捕获的异常；只使用类型名（业务异常另取错误码与文案）。</param>
    public static SystemAlertSignal? Evaluate(HttpContext context, int status, SystemAlertError? error, Exception? exception = null)
    {
        if (!MayAlert(context, status)) return null;
        if (exception is CollectorStoreException store) error = new SystemAlertError(store.Code, store.Message);
        var code = !string.IsNullOrWhiteSpace(error?.Code) ? error.Code
            : exception is not null ? UnhandledCode : string.Create(CultureInfo.InvariantCulture, $"HTTP_{status}");
        if (status < 500 && IgnoredReportCodes.Contains(code, StringComparer.Ordinal)) return null;
        return new SystemAlertSignal(SystemAlertValues.SourceApi, status >= 500 ? SystemAlertValues.SeverityError : SystemAlertValues.SeverityWarning,
            code, HideEmails(error?.Message), context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText, status,
            exception?.GetType().Name, TenantContextResolver.TryResolveAccess(context)?.TenantId,
            Guid.TryParse(context.Request.RouteValues.GetValueOrDefault("siteId")?.ToString(), out var site) ? site : null);
    }

    /// <summary>把含 @ 的片段整体隐藏：错误文案理应是固定文字，这里防止带出邮箱。</summary>
    /// <param name="message">错误说明。</param>
    public static string? HideEmails(string? message) => message is null || !message.Contains('@') ? message
        : string.Join(' ', message.Split(' ').Select(part => part.Contains('@') ? "[已隐藏]" : part));
}
