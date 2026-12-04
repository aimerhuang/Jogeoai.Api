using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jogeoai.Api.Blog;

/// <summary>将 multipart 绑定阶段的大小限制转换为文章上传的 413 错误。</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class BlogUploadLimitAttribute(bool video) : ActionFilterAttribute
{
    // MVC 的自动 400 在 -2000 执行。已成功绑定的文件继续由 Store 按文件头和实际长度校验。
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid) return;
        var httpLimit = (video ? BlogArticleRules.VideoMaxBytes : BlogArticleRules.GifMaxBytes) + 1024 * 1024;
        if (!(context.HttpContext.Request.ContentLength > httpLimit) &&
            !context.ModelState.Values.SelectMany(value => value.Errors).Any(error =>
                IsSizeError(error.Exception) || error.ErrorMessage.Contains("body too large", StringComparison.OrdinalIgnoreCase) ||
                error.ErrorMessage.Contains("body length limit", StringComparison.OrdinalIgnoreCase))) return;

        var code = video ? BlogArticleRules.VideoTooLargeCode : BlogArticleRules.ImageTooLargeCode;
        var message = video ? "视频不能超过 100 MB。" : "GIF 不能超过 10 MB，PNG、JPEG 和 WebP 不能超过 5 MB。";
        context.Result = new ObjectResult(new { error = new { code, message } }) { StatusCode = StatusCodes.Status413PayloadTooLarge };
    }

    private static bool IsSizeError(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }) return true;
        return false;
    }
}
