using Jogeoai.Api.Controllers;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Jogeoai.Api.Blog;

/// <summary>为 Microsoft OpenAPI 补齐视频 multipart 表单必填文件与请求体说明。</summary>
public sealed class BlogVideoUploadOperationTransformer : IOpenApiOperationTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (context.Description.ActionDescriptor is ControllerActionDescriptor action &&
            action.ControllerTypeInfo.AsType() == typeof(BlogArticlesAdminController) &&
            action.MethodInfo.Name == nameof(BlogArticlesAdminController.UploadVideo) &&
            operation.RequestBody is OpenApiRequestBody body &&
            body.Content?.TryGetValue("multipart/form-data", out var media) == true && media.Schema is OpenApiSchema form)
        {
            // MVC 将表单 DTO 拆成单个字段；生成器只标记请求体必填，并把最后一个字段的注释当成表单说明。
            body.Description = "视频文件（必填）与可选的宽、高、时长。";
            (form.Required ??= new HashSet<string>()).Add("file");
        }
        return Task.CompletedTask;
    }
}
