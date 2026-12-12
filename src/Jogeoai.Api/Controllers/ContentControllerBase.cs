namespace Jogeoai.Api.Controllers;

/// <summary>内容管理控制器共享的会话和错误处理。</summary>
public abstract class ContentControllerBase(TenantContextResolver tenantContext) : JogeoaiController
{
    /// <summary>获取已登录用户及其租户角色；系统管理员的只读视角返回目标租户、管理员自己的用户 ID 与角色 viewer。</summary>
    protected (Guid TenantId, Guid UserId, string Role) RequireUser()
    {
        // requireSession: no session is 401 before any tenant-header check, Development bridge included.
        var access = tenantContext.RequireAccess(HttpContext, requireSession: true);
        if (access is { IsAdminView: true, UserId: { } adminUserId }) return (access.TenantId, adminUserId, "viewer");
        if (access.Kind != TenantAccessKind.Member || access.MemberStatus != "active" || access.UserId is not { } userId || access.Role is null)
            throw new CollectorStoreException("TENANT_FORBIDDEN", "当前用户不是该租户成员。", 403);
        return (access.TenantId, userId, access.Role);
    }

    /// <summary>校验内容写权限。</summary>
    protected (Guid TenantId, Guid UserId, string Role) RequireWriter()
    {
        var current = RequireUser();
        ThrowIf(current.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase), "CONTENT_FORBIDDEN", "当前角色无权修改文章内容。", 403);
        return current;
    }

    /// <summary>执行内容请求并映射稳定业务错误；PLAN_LIMIT_EXCEEDED 附带 details。</summary>
    protected override async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await base.Execute(action); }
        catch (ArgumentException exception)
        { return BadRequest(new { error = new { code = "INVALID_REQUEST", message = exception.Message } }); }
    }

    /// <summary>以已登录成员身份执行内容请求。</summary>
    /// <param name="action">接收成员身份的动作主体。</param>
    protected Task<IActionResult> AsUser(Func<(Guid TenantId, Guid UserId, string Role), Task<IActionResult>> action)
        => Execute(() => action(RequireUser()));

    /// <summary>以具备内容写权限的成员身份执行内容请求。</summary>
    /// <param name="action">接收成员身份的动作主体。</param>
    protected Task<IActionResult> AsWriter(Func<(Guid TenantId, Guid UserId, string Role), Task<IActionResult>> action)
        => Execute(() => action(RequireWriter()));

    /// <summary>结果为 null 时返回无响应体的 404，否则 200。</summary>
    /// <param name="value">响应体。</param>
    protected IActionResult OkOrNotFound(object? value) => value is null ? NotFound() : Ok(value);

    /// <summary>读取 Idempotency-Key 请求头；缺失时为空字符串。</summary>
    protected string IdempotencyKey() => Request.Headers["Idempotency-Key"].FirstOrDefault() ?? string.Empty;

    /// <summary>条件成立时抛出业务异常。</summary>
    /// <param name="condition">是否拒绝。</param>
    /// <param name="code">稳定错误码。</param>
    /// <param name="message">中文错误说明。</param>
    /// <param name="status">HTTP 状态码。</param>
    protected static void ThrowIf([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(true)] bool condition, string code, string message, int status = 400)
    {
        if (condition) throw new CollectorStoreException(code, message, status);
    }
}
