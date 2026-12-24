using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jogeoai.Api;

/// <summary>
/// 监控配置已改为按平台提交（Trellis 12-23-domestic-channel-unify）：请求体出现旧格式的字段时返回 409 CONFIG_FORMAT_CHANGED，提示刷新页面。
/// 在模型绑定与动作之前判断，不做任何写入，也不猜测如何合并。
/// </summary>
/// <param name="fields">旧格式的字段名（忽略大小写，与请求体的绑定规则一致）；嵌套一层的写成 <c>selection.targets</c>。</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RejectLegacyConfigAttribute(params string[] fields) : Attribute, IAsyncResourceFilter
{
    /// <summary>旧格式的字段名。</summary>
    public IReadOnlyList<string> Fields { get; } = fields;

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        // Every media type the JSON binding accepts: text/json is not one of HasJsonContentType.
        if (request.HasJsonContentType() || request.ContentType?.TrimStart().StartsWith("text/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.EnableBuffering();
            var legacy = await HasLegacyFieldAsync(request.Body, context.HttpContext.RequestAborted);
            request.Body.Position = 0;
            if (legacy)
            {
                var error = PlatformConfigRules.FormatChanged();
                context.Result = new ObjectResult(StoreErrorResponse.Body(error)) { StatusCode = error.StatusCode };
                return;
            }
        }
        await next();
    }

    private async Task<bool> HasLegacyFieldAsync(Stream body, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(body, default, cancellationToken);
            return Fields.Any(field => Contains(document.RootElement, field.Split('.')));
        }
        // Malformed JSON is answered by the model binding, as on every other endpoint.
        catch (JsonException) { return false; }
    }

    private static bool Contains(JsonElement element, ReadOnlySpan<string> path)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(path[0], StringComparison.OrdinalIgnoreCase) && (path.Length == 1 || Contains(property.Value, path[1..]))) return true;
        return false;
    }
}
