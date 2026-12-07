using Jogeoai.Api.Controllers;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Jogeoai.Api;

/// <summary>运行的渠道决定检查列表的返回类型，两个 OpenAPI 入口均公布国内网页与其他渠道的分页契约。</summary>
public sealed class VisibilityChecksOpenApi : IOpenApiOperationTransformer, IOperationFilter
{
    /// <inheritdoc/>
    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Description.ActionDescriptor is ControllerActionDescriptor action && IsChecks(action.MethodInfo))
            AddOtherChannels(operation, await context.GetOrCreateSchemaAsync(typeof(CursorPage<CloroVisibilityCheckView>), cancellationToken: cancellationToken));
    }

    /// <inheritdoc/>
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (IsChecks(context.MethodInfo))
            AddOtherChannels(operation, context.SchemaGenerator.GenerateSchema(typeof(CursorPage<CloroVisibilityCheckView>), context.SchemaRepository));
    }

    private static bool IsChecks(System.Reflection.MethodInfo action) =>
        action.DeclaringType == typeof(VisibilityRunsController) && action.Name == nameof(VisibilityRunsController.Checks);

    private static void AddOtherChannels(OpenApiOperation operation, IOpenApiSchema other)
    {
        if (operation.Responses is null || !operation.Responses.TryGetValue("200", out var response) || response.Content is null) return;
        foreach (var media in response.Content.Values.OfType<OpenApiMediaType>())
            if (media.Schema is { } web)
                media.Schema = new OpenApiSchema { AnyOf = [web, other] };
    }
}
