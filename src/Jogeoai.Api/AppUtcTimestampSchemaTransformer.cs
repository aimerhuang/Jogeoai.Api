using Jogeoai.Domain;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Jogeoai.Api;

/// <summary>为终端时间和上报时长的自定义转换器声明 OpenAPI 类型和可空性。</summary>
public sealed class AppUtcTimestampSchemaTransformer : IOpenApiSchemaTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        var property = context.JsonPropertyInfo;
        if (property?.AttributeProvider?.IsDefined(typeof(AppUtcTimestampAttribute), false) == true)
        {
            schema.Type = Nullable.GetUnderlyingType(property.PropertyType) is null
                ? JsonSchemaType.String
                : JsonSchemaType.String | JsonSchemaType.Null;
            schema.Format = "date-time";
        }
        if (property?.AttributeProvider?.IsDefined(typeof(AppReportSecondsAttribute), false) == true)
        {
            schema.Type = JsonSchemaType.Integer | JsonSchemaType.Null;
            schema.Format = "int64";
        }
        return Task.CompletedTask;
    }
}
