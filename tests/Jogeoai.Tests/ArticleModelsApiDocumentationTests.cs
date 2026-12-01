using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>文章写作模型管理接口契约：只加载真实 Controller/DTO 元数据，不注册数据库、不执行业务入口；Swagger 说明为中文。</summary>
public sealed class ArticleModelsApiDocumentationTests
{
    private const string ListPath = "/api/v1/admin/article-models";
    private const string ItemPath = "/api/v1/admin/article-models/{id}";

    [Fact]
    public async Task ArticleModelEndpointsAndSchemasAreDocumentedInChinese()
    {
        var (openApi, swagger) = await LoadDocumentsAsync();
        using (openApi)
        using (swagger)
        {
            var swaggerPaths = swagger.RootElement.GetProperty("paths");
            var openPaths = openApi.RootElement.GetProperty("paths");
            foreach (var paths in new[] { swaggerPaths, openPaths })
            {
                Assert.EndsWith("/ArticleModelView", ArrayItemRef(paths.GetProperty(ListPath).GetProperty("get"), "200"));
                Assert.EndsWith("/ArticleModelView", ResponseRef(paths.GetProperty(ListPath).GetProperty("post"), "201"));
                Assert.EndsWith("/ArticleModelView", ResponseRef(paths.GetProperty(ItemPath).GetProperty("put"), "200"));
                Assert.True(paths.GetProperty(ItemPath).GetProperty("delete").GetProperty("responses").TryGetProperty("204", out _));
            }

            foreach (var (path, verb) in new[] { (ListPath, "get"), (ListPath, "post"), (ItemPath, "put"), (ItemPath, "delete") })
            {
                var operation = swaggerPaths.GetProperty(path).GetProperty(verb);
                AssertChinese(operation.GetProperty("summary").GetString(), $"{verb} {path}");
                if (operation.TryGetProperty("parameters", out var parameters))
                    foreach (var parameter in parameters.EnumerateArray())
                        AssertChinese(parameter.GetProperty("description").GetString(), parameter.GetProperty("name").GetString());
                foreach (var status in new[] { "401", "403", "503" })
                    Assert.True(operation.GetProperty("responses").TryGetProperty(status, out _), $"{verb} {path} {status}");
                if (verb == "post")
                    AssertChinese(operation.GetProperty("requestBody").GetProperty("description").GetString(), "post body");
            }
            foreach (var status in new[] { "400", "409" })
                Assert.True(swaggerPaths.GetProperty(ListPath).GetProperty("post").GetProperty("responses").TryGetProperty(status, out _), status);
            foreach (var status in new[] { "400", "404", "409" })
                Assert.True(swaggerPaths.GetProperty(ItemPath).GetProperty("put").GetProperty("responses").TryGetProperty(status, out _), status);

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var schema in new[] { "ArticleModelView", "ArticleModelWrite" })
                foreach (var property in schemas.GetProperty(schema).GetProperty("properties").EnumerateObject())
                    AssertChinese(property.Value.TryGetProperty("description", out var description) ? description.GetString() : null,
                        $"{schema}.{property.Name}");
            var view = schemas.GetProperty("ArticleModelView").GetProperty("properties");
            foreach (var name in new[] { "id", "name", "apiUrl", "model", "credentialHint", "credentialConfigured", "priority", "enabled",
                         "disableThinking", "timeoutSeconds", "updatedAt" })
                Assert.True(view.TryGetProperty(name, out _), name);
            // The view never carries the key itself.
            Assert.False(view.TryGetProperty("credential", out _));
            var write = schemas.GetProperty("ArticleModelWrite").GetProperty("properties");
            foreach (var name in new[] { "name", "apiUrl", "model", "credential", "priority", "enabled", "disableThinking", "timeoutSeconds" })
                Assert.True(write.TryGetProperty(name, out _), name);
            Assert.False(schemas.TryGetProperty("ArticleModelConfiguration", out _));
        }
    }

    private static string ResponseRef(JsonElement operation, string status)
        => JsonSchema(operation, status).GetProperty("$ref").GetString()!;

    private static string ArrayItemRef(JsonElement operation, string status)
        => JsonSchema(operation, status).GetProperty("items").GetProperty("$ref").GetString()!;

    private static JsonElement JsonSchema(JsonElement operation, string status)
        => operation.GetProperty("responses").GetProperty(status).GetProperty("content")
            .EnumerateObject().First(content => content.Name.Contains("json", StringComparison.Ordinal))
            .Value.GetProperty("schema");

    private static void AssertChinese(string? text, string? subject = null)
        => Assert.True(text is not null && text.Any(character => character is >= '一' and <= '鿿'),
            $"{subject ?? "summary"} 缺少中文说明：{text ?? "<null>"}");

    private static async Task<(JsonDocument OpenApi, JsonDocument Swagger)> LoadDocumentsAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ArticleModelsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(ArticleModelsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi();
        builder.Services.AddSwaggerGen(options =>
        {
            options.OperationFilter<AnalyticsOpenApiOperationFilter>();
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application", "Jogeoai.Providers.Abstractions" })
                options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"),
                    includeControllerXmlComments: assembly == "Jogeoai.Api");
        });
        await using var app = builder.Build();
        app.MapOpenApi();
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var openApiText = await client.GetStringAsync("/openapi/v1.json");
            var swaggerText = await client.GetStringAsync("/swagger/v1/swagger.json");
            return (JsonDocument.Parse(openApiText), JsonDocument.Parse(swaggerText));
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
