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
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// App 渠道（任务 11-16-app-channel-monitoring-api，implement 9.4）新增或改动的公开接口在 OpenAPI 里存在并带中文说明。
/// 只加载真实 Controller 与 DTO 的元数据，不启动 Program、不注册数据库、不执行业务入口。
/// 设置 JOGEOAI_APP_CHANNEL_OPENAPI_OUTPUT（文件路径）时，把完整的 /openapi/v1.json 写到该路径，
/// 同目录下另写一份 Swashbuckle 文档（文件名加 .swagger），供前端类型生成脚本合并字符串枚举与说明。
/// </summary>
public sealed class AppChannelApiDocumentationTests(ITestOutputHelper output)
{
    private const string CollectorPrefix = "/internal/collector/app/";
    private const string AdminPrefix = "/api/v1/admin/collector-app/";

    private static readonly (string Path, string Method)[] CollectorOperations =
    [
        (CollectorPrefix + "activate", "post"), (CollectorPrefix + "bindings/report", "post"), (CollectorPrefix + "leases", "post"), (CollectorPrefix + "heartbeats", "post"),
        (CollectorPrefix + "sent", "post"), (CollectorPrefix + "failures", "post"), (CollectorPrefix + "results", "post"),
        (CollectorPrefix + "terminal/heartbeat", "post"), (CollectorPrefix + "tasks/wait", "post"),
        // 长截图存证（迁移 086）：上传与租户侧读取。
        (CollectorPrefix + "results/{taskId}/screenshot", "put"), ("/api/v1/sites/{siteId}/monitoring/records/{checkId}/screenshot", "get")
    ];

    private static readonly (string Path, string Method)[] AdminOperations =
    [
        (AdminPrefix + "nodes", "get"), (AdminPrefix + "nodes", "post"), (AdminPrefix + "nodes/{nodeId}/token", "post"),
        (AdminPrefix + "nodes/{nodeId}/disable", "post"), (AdminPrefix + "nodes/{nodeId}/resume", "post"),
        (AdminPrefix + "nodes/{nodeId}/max-devices", "put"), (AdminPrefix + "nodes/{nodeId}/name", "put"),
        (AdminPrefix + "nodes/{nodeId}/revoke-credential", "post"), (AdminPrefix + "nodes/{nodeId}/enrollment-codes", "post"),
        (AdminPrefix + "devices", "get"), (AdminPrefix + "enrollment-codes", "get"), (AdminPrefix + "enrollment-codes", "post"),
        (AdminPrefix + "enrollment-codes/{id}/revoke", "post"),
        (AdminPrefix + "bindings", "get"), (AdminPrefix + "bindings/{bindingId}/disable", "post"),
        (AdminPrefix + "bindings/{bindingId}/resume", "post"), (AdminPrefix + "bindings/{bindingId}/limits", "put"),
        (AdminPrefix + "platforms", "get"), (AdminPrefix + "platforms/{platformCode}/pause", "post"),
        (AdminPrefix + "platforms/{platformCode}/resume", "post"), (AdminPrefix + "platforms/{platformCode}/limits", "put"),
        (AdminPrefix + "platforms/{platformCode}/entry/restore", "post"), (AdminPrefix + "capacity", "get"),
        (AdminPrefix + "tasks/{taskId}/attempts", "get"),
        (AdminPrefix + "prompt-exclusions", "post"), (AdminPrefix + "prompt-exclusions/revoke", "post"),
        (AdminPrefix + "events", "get"), (AdminPrefix + "alerts", "get"), (AdminPrefix + "daily-reports", "get"),
        (AdminPrefix + "daily-reports/{reportDate}", "get")
    ];

    [Fact]
    public async Task AppChannelRoutesAndFieldsAreDocumentedInChineseAndCanBeExportedWithoutDatabase()
    {
        var (openApiText, swaggerText) = await LoadDocumentsAsync();
        using var openApi = JsonDocument.Parse(openApiText);
        using var swagger = JsonDocument.Parse(swaggerText);
        var swaggerPaths = swagger.RootElement.GetProperty("paths");
        var openApiPaths = openApi.RootElement.GetProperty("paths");
        var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
        var nativeSchemas = openApi.RootElement.GetProperty("components").GetProperty("schemas");
        var nodeSchema = nativeSchemas.GetProperty("AppNodeView").GetProperty("properties");
        Assert.Equal("string", nodeSchema.GetProperty("createdAt").GetProperty("type").GetString());
        var nullableTime = nodeSchema.GetProperty("lastSeenAt").GetProperty("type").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("string", nullableTime);
        Assert.Contains("null", nullableTime);
        foreach (var documentSchemas in new[] { nativeSchemas, schemas })
        {
            Assert.Equal(["online", "offline", "unknown"], EnumValues(documentSchemas, "AppDeviceState"));
            Assert.Equal(["ready", "booting", "not_running", "ambiguous", "adb_unavailable"], EnumValues(documentSchemas, "AppDeviceDetailState"));
            Assert.Equal(["collecting", "idle"], EnumValues(documentSchemas, "AppDeviceActivity"));
            Assert.Equal(["pending_activation", "online", "offline", "disabled", "revoked"], EnumValues(documentSchemas, "AppTerminalState"));
        }
        foreach (var (type, field) in new[] { ("AppTerminalReport", "uptimeSeconds"), ("AppDeviceReport", "observedAgeSeconds") })
        {
            var duration = nativeSchemas.GetProperty(type).GetProperty("properties").GetProperty(field);
            Assert.Equal(["integer", "null"], duration.GetProperty("type").EnumerateArray().Select(item => item.GetString()).Order());
            Assert.Equal("int64", duration.GetProperty("format").GetString());
        }
        var missing = new List<string>();

        // 1. 新增路由：两份文档里都存在；Swashbuckle 文档里有中文摘要、中文参数说明、中文请求体与 200/201 响应的成员说明。
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, method) in CollectorOperations.Concat(AdminOperations))
        {
            Assert.True(openApiPaths.TryGetProperty(path, out var openApiPath) && openApiPath.TryGetProperty(method, out _),
                $"{method.ToUpperInvariant()} {path} missing from /openapi/v1.json");
            Assert.True(swaggerPaths.TryGetProperty(path, out var swaggerPath) && swaggerPath.TryGetProperty(method, out _),
                $"{method.ToUpperInvariant()} {path} missing from swagger.json");
            var operation = swaggerPath.GetProperty(method);
            var label = $"{method.ToUpperInvariant()} {path}";
            if (!IsChinese(operation.TryGetProperty("summary", out var summary) ? summary.GetString() : null)) missing.Add(label + " summary");
            if (operation.TryGetProperty("parameters", out var parameters))
                foreach (var parameter in parameters.EnumerateArray())
                    if (!IsChinese(parameter.TryGetProperty("description", out var description) ? description.GetString() : null))
                        missing.Add($"{label} parameter {parameter.GetProperty("name").GetString()}");
            if (operation.TryGetProperty("requestBody", out var body))
                foreach (var reference in References(body)) CheckSchema(schemas, reference, visited, missing);
            foreach (var status in new[] { "200", "201" })
                if (operation.GetProperty("responses").TryGetProperty(status, out var response))
                    foreach (var reference in References(response)) CheckSchema(schemas, reference, visited, missing);
        }

        // 2. 现有接口上新增的字段与参数。
        void Property(string schema, string property)
        {
            if (!schemas.TryGetProperty(schema, out var definition) || !definition.GetProperty("properties").TryGetProperty(property, out var value))
            {
                missing.Add($"{schema}.{property} (absent)");
                return;
            }
            if (!IsChinese(Description(value))) missing.Add($"{schema}.{property}");
            foreach (var reference in References(value)) CheckSchema(schemas, reference, visited, missing);
        }

        foreach (var property in new[] { "terminal", "devices" }) Property("AppBindingReportRequest", property);
        foreach (var property in new[] { "terminalAccepted", "ignoredDevices" }) Property("AppBindingReportResponse", property);
        foreach (var property in new[] { "processStartedAt", "secondsSinceLastActivity", "deviceDetailSupported" }) Property("AppNodeView", property);
        foreach (var property in new[] { "terminalState", "detailState", "detailChangedAt", "activity", "activityPlatformCode", "activitySince" })
            Property("AppDeviceView", property);
        // 平台级监控配置（12-23-domestic-channel-unify design §9.5）：目录、品牌配置、预估与团队配置，连同引用到的全部类型。
        Property("CollectionPlatformCatalogView", "platforms");
        foreach (var property in new[] { "configVersion", "followsTeamDefault", "platforms", "instantCollection" }) Property("SitePlatformsView", property);
        foreach (var property in new[] { "expectedVersion", "platforms" }) Property("SitePlatformsWrite", property);
        foreach (var property in new[] { "excludedPrompts", "scopeLimitedPrompts", "platforms" }) Property("PlatformsEstimateView", property);
        foreach (var property in new[] { "platforms", "brands" }) Property("TeamMonitoringConfigView", property);
        foreach (var property in new[] { "platformKeys", "domesticEligibility" }) Property("PromptView", property);
        // 回答记录只返回平台与引用概况，不含渠道与采集环境（12-23-domestic-channel-unify design 9.3、9.5）。
        foreach (var property in new[] { "platformKey", "displayName", "citationSummary", "errorCode" }) Property("MonitoringRecordView", property);
        foreach (var property in new[] { "platformKey", "displayName", "citationSummary", "sourcesWithoutUrl", "screenshot" }) Property("MonitoringAnswerDetailView", property);
        foreach (var property in new[] { "displayed", "usable", "status" }) Property("CitationSummaryView", property);
        Assert.Equal(["read", "absent", "unreadable", "unknown"], EnumValues(schemas, "CitationSummaryStatus"));
        foreach (var view in new[] { "MonitoringRecordView", "MonitoringAnswerDetailView", "MonitoringModelView", "PromptMatrixPlatform", "ReputationPlatformView",
                     "ReputationPlatformWithoutData", "TeamBrandTarget", "PublicAnalyticsFilter", "AnalyticsMeta", "PromptPerformanceView", "PromptDetailView",
                     "OverviewView", "VisibilityView", "ShareOfVoiceView", "AnalyticsEvidenceRow", "ArticleMonitoringEvidenceView", "ArticleDiscoverySummary",
                     "ArticleMonitoringSummaryView" })
            Assert.DoesNotContain(schemas.GetProperty(view).GetProperty("properties").EnumerateObject(), property => property.Name is "provider" or "captureMode"
                or "channel" or "device" or "app" or "webSourceStatus" or "requiredWebExecutor" or "webCitationsTotal" or "providers" or "captureModes" or "devices"
                or "excludedChannels" or "collectionScope" or "collectionScopeVersion" or "evidenceClasses" or "answerCountsByChannel" or "source"
                or "sourceGroups" or "sourceTrends" or "evidenceBySource" or "competitorGapsBySource");
        foreach (var view in new[] { "CreditUsageItem", "CreditUsageLatest" }) Property(view, "platformKey"); // GET /credits/usage

        // 两个预估接口都不再带渠道分项。
        Assert.EndsWith("/PlatformsEstimateView", ResponseRef(swaggerPaths, "/api/v1/sites/{siteId}/targets/estimate", "post"));
        Assert.False(schemas.GetProperty("TeamMonitoringBrandEstimate").GetProperty("properties").TryGetProperty("channels", out _));
        foreach (var retired in new[] { "SiteTargetsView", "SiteTargetsWrite", "TeamMonitoringCellView", "MonitoringTargetsEstimateView", "MonitoringEstimateChannels", "AppPromptEligibility" })
            Assert.False(schemas.TryGetProperty(retired, out _), retired);

        // 渠道枚举只在服务端使用；品牌的 App 采集状态接口已删除，由 collection-coverage 取代（12-23-domestic-channel-unify design 9.3）。
        Assert.False(schemas.TryGetProperty("CollectionChannel", out _));
        Assert.False(swaggerPaths.TryGetProperty("/api/v1/sites/{siteId}/app-collection/status", out _));
        // 长截图存证（迁移 086）的状态与上传结果。
        foreach (var documentSchemas in new[] { nativeSchemas, schemas })
        {
            Assert.Equal(["none", "pending", "stored"], EnumValues(documentSchemas, "AppScreenshotStatus"));
            Assert.Equal(["stored", "duplicate"], EnumValues(documentSchemas, "AppScreenshotUploadDisposition"));
        }

        foreach (var item in missing) output.WriteLine("Missing Chinese documentation: " + item);
        Assert.Empty(missing);

        var appPaths = openApiPaths.EnumerateObject().Count(path => path.Name.StartsWith(CollectorPrefix, StringComparison.Ordinal)
            || path.Name.StartsWith(AdminPrefix, StringComparison.Ordinal));
        output.WriteLine($"App channel paths in /openapi/v1.json: {appPaths}; schemas checked: {visited.Count}.");

        var destination = Environment.GetEnvironmentVariable("JOGEOAI_APP_CHANNEL_OPENAPI_OUTPUT");
        if (!string.IsNullOrWhiteSpace(destination))
        {
            var fullPath = Path.GetFullPath(destination);
            var directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(fullPath, openApiText);
            var swaggerPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(fullPath) + ".swagger.json");
            await File.WriteAllTextAsync(swaggerPath, swaggerText);
            output.WriteLine($"Exported {fullPath} and {swaggerPath}; no database was registered or accessed.");
        }
    }

    // Walks one schema and every schema it references. Each property of an object schema needs a Chinese description.
    private static void CheckSchema(JsonElement schemas, string name, HashSet<string> visited, List<string> missing)
    {
        if (!visited.Add(name) || !schemas.TryGetProperty(name, out var schema)) return;
        if (schema.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject())
            {
                if (!IsChinese(Description(property.Value))) missing.Add($"{name}.{property.Name}");
                foreach (var reference in References(property.Value)) CheckSchema(schemas, reference, visited, missing);
            }
        foreach (var keyword in new[] { "allOf", "oneOf", "anyOf" })
            if (schema.TryGetProperty(keyword, out var parts))
                foreach (var part in parts.EnumerateArray())
                    foreach (var reference in References(part)) CheckSchema(schemas, reference, visited, missing);
    }

    private static string? Description(JsonElement element)
    {
        if (element.TryGetProperty("description", out var description)) return description.GetString();
        // 引用类型的成员说明可能出现在 allOf 的包装里。
        if (element.TryGetProperty("allOf", out var parts))
            foreach (var part in parts.EnumerateArray())
                if (part.TryGetProperty("description", out var inner)) return inner.GetString();
        return null;
    }

    private static IEnumerable<string> References(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == "$ref" && property.Value.GetString() is { } reference)
                        yield return reference[(reference.LastIndexOf('/') + 1)..];
                    else
                        foreach (var nested in References(property.Value)) yield return nested;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    foreach (var nested in References(item)) yield return nested;
                break;
        }
    }

    private static string ResponseRef(JsonElement paths, string path, string method)
        => paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty("200").GetProperty("content")
            .EnumerateObject().First().Value.GetProperty("schema").GetProperty("$ref").GetString()!;

    private static string[] EnumValues(JsonElement schemas, string name)
        => schemas.GetProperty(name).GetProperty("enum").EnumerateArray()
            .Where(value => value.ValueKind != JsonValueKind.Null).Select(value => value.GetString()!).ToArray();

    private static bool IsChinese(string? text) => text is not null && text.Any(character => character is >= '一' and <= '鿿');

    private static async Task<(string OpenApi, string Swagger)> LoadDocumentsAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AppCollectorController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AppCollectorController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi(options => options.AddSchemaTransformer<AppUtcTimestampSchemaTransformer>());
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
            return (await client.GetStringAsync("/openapi/v1.json"), await client.GetStringAsync("/swagger/v1/swagger.json"));
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
