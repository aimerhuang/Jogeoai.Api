using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Mcp;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 客户接口、错误文案与 MCP 不出现采集渠道（12-23-domestic-channel-unify AC1，design §14）。遍历 OpenAPI 中客户能调用的全部接口：
/// 查询参数、响应字段与说明文字；再逐个检查不经 OpenAPI 的部分（MCP 工具、单条检测的第二种形状、原因码与错误文案、历史积分流水）。
/// 发布渠道、写作与研究服务的 provider 与采集无关，按 schema 列入白名单。
/// </summary>
public sealed partial class CustomerContractNoChannelTests
{
    // System administrators, collectors, health probes, and the hidden server-rendered pages.
    private static readonly string[] NotCustomer = ["/api/v1/admin/", "/api/v1/providers/", "/api/v1/research/providers", "/internal/", "/health"];

    private static readonly HashSet<string> Channel = new(StringComparer.Ordinal)
    {
        "provider", "providers", "captureMode", "captureModes", "channel", "channels", "excludedChannels", "answerCountsByChannel", "collectionScope", "collectionScopeVersion",
        "evidenceClass", "evidenceClasses", "device", "devices", "deviceId", "app", "api", "web", "appPackage", "appSchedule", "webSchedule", "appEligibility", "targetKey", "targetKeys",
        "sourceGroups", "sourceTrends", "evidenceBySource", "competitorGapsBySource", "webSourceStatus", "webCitationsTotal", "webProgress", "requiredWebExecutor",
        "collectorNodeId", "collectorRegion", "egressCountry", "collectorBuildRevision", "rawResponseRef", "rawResponseSha256", "parserVersion", "externalTaskId", "providerTaskState",
    };

    // schema.property → why it is not a collection channel.
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["ArticlePublicationLinkView.channel"] = "发布渠道", ["ArticlePublicationLinkWrite.channel"] = "发布渠道", ["ArticleImportConfirmRequest.channels"] = "发布渠道",
        ["ArticleVersionView.provider"] = "写作模型服务", ["BrandRecognitionView.provider"] = "品牌识别服务",
        ["BrandResearchJobView.provider"] = "品牌研究服务", ["BrandResearchSuggestion.provider"] = "品牌研究服务",
        // The request of a manual run: its foreign targets are named by service and device, and its platforms shape is the administrators' test entry.
        ["CloroTargetRequest.provider"] = "手动采集请求", ["CloroTargetRequest.device"] = "手动采集请求",
        ["CreateVisibilityRunRequest.requiredWebExecutor"] = "管理员测试入口", ["PlatformSelectionRequest.channel"] = "管理员测试入口",
    };

    // “渠道” alone is also the word for where an article is published (PRD 3.4), so only the collection wording is refused.
    [GeneratedRegex("(?<![A-Za-z.])App(?![A-Za-z])|网页端|官方接口|采集渠道|采集端|安卓|手机|网页节点|国内 API|APP_|CLORO_|CHANNEL_DISABLED|app_collector|web_collector|domestic_collector|domestic_platform|(?<![A-Za-z.])Cloro(?![A-Za-z])")]
    private static partial Regex Words();

    private static void NoChannel(string? text) => Assert.DoesNotMatch(Words(), text ?? "");

    [Fact]
    public async Task NoCustomerEndpointNamesACollectionChannel()
    {
        using var document = JsonDocument.Parse(await SwaggerAsync());
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var (problems, visited, operations) = (new List<string>(), new HashSet<string>(StringComparer.Ordinal), 0);
        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject().Where(path => !NotCustomer.Any(prefix => path.Name.StartsWith(prefix, StringComparison.Ordinal))))
            foreach (var operation in path.Value.EnumerateObject())
            {
                operations++;
                var label = $"{operation.Name.ToUpperInvariant()} {path.Name}";
                foreach (var text in new[] { "summary", "description" }) Text(operation.Value, text, label);
                if (operation.Value.TryGetProperty("parameters", out var parameters))
                    foreach (var parameter in parameters.EnumerateArray())
                    {
                        var name = parameter.GetProperty("name").GetString()!;
                        if (Channel.Contains(name)) problems.Add($"{label} 参数 {name}");
                        Text(parameter, "description", $"{label} 参数 {name}");
                    }
                if (operation.Value.TryGetProperty("responses", out var responses))
                    foreach (var response in responses.EnumerateObject()) Text(response.Value, "description", $"{label} {response.Name}");
                Walk(operation.Value);
            }
        // The walk really covered the customer surface.
        Assert.True(operations > 150, $"只遍历了 {operations} 个接口");
        foreach (var schema in new[] { "CollectionCoverageView", "MonitoringRecordView", "VisibilityRunSummary", "VisibilityCheckView", "CloroVisibilityCheckView", "PlatformScheduleView",
                     "PromptMonitoringView", "CreditUsageView", "ArticleMonitoringEvidenceView", "ArticleGenerationOptionsView", "CollectionPreviewView" })
            Assert.Contains(schema, visited);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));

        void Text(JsonElement element, string member, string label)
        {
            if (element.TryGetProperty(member, out var text) && text.ValueKind == JsonValueKind.String && Words().Match(text.GetString()!) is { Success: true } match)
                problems.Add($"{label} {member} 含「{match.Value}」");
        }

        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Walk(item);
            if (element.ValueKind != JsonValueKind.Object) return;
            foreach (var property in element.EnumerateObject())
                if (property.Name != "$ref") Walk(property.Value);
                else if (property.Value.GetString()!.Split('/')[^1] is var name && visited.Add(name))
                {
                    var schema = schemas.GetProperty(name);
                    Text(schema, "description", name);
                    if (schema.TryGetProperty("properties", out var members))
                        foreach (var member in members.EnumerateObject())
                        {
                            if (Channel.Contains(member.Name) && !Allowed.ContainsKey($"{name}.{member.Name}")) problems.Add($"{name}.{member.Name}");
                            Text(member.Value, "description", $"{name}.{member.Name}");
                        }
                    Walk(schema);
                }
        }
    }

    // What the document cannot show: the second shape of GET /visibility-checks/{id}, and the MCP tools with their descriptions.
    [Fact]
    public void TheMcpToolsAndTheUndocumentedCheckShapeNameNoChannel()
    {
        var outputs = typeof(McpReadTools).Assembly.GetTypes().Where(type => type.Namespace == typeof(McpReadTools).Namespace && type.IsPublic && type.Name.StartsWith("Mcp", StringComparison.Ordinal))
            .Append(typeof(AnalyticsCheckDetail)).ToArray();
        Assert.True(outputs.Length > 10);
        Assert.Empty(outputs.SelectMany(type => type.GetProperties().Where(property => property.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(property => (type.Name, Property: JsonNamingPolicy.CamelCase.ConvertName(property.Name)))).Where(item => Channel.Contains(item.Property)));
        foreach (var method in typeof(McpReadTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            NoChannel(method.GetCustomAttribute<DescriptionAttribute>()?.Description);
            foreach (var parameter in method.GetParameters())
            {
                Assert.DoesNotContain(parameter.Name!, Channel);
                NoChannel(parameter.GetCustomAttribute<DescriptionAttribute>()?.Description);
            }
        }
    }

    [Fact]
    public void ReasonsAndErrorsShownToCustomersNameNoChannel()
    {
        foreach (var code in PublicReasonCodes.All)
        {
            NoChannel(code);
            NoChannel(PublicReasonCodes.Message(code));
        }
        foreach (var code in AppNotCollectedCodes.All) NoChannel(AppNotCollectedRules.Message(code));
        foreach (var code in new[] { "APP_CHANNEL_NOT_OPEN", "APP_PLATFORM_UNAVAILABLE", "SCHEDULE_DISABLED", "MONITORING_NOT_DUE", "MONITORING_TOO_LARGE", "MONITORING_SELECTION_EMPTY",
                     "MONITORING_ALREADY_COLLECTED" })
            NoChannel(AppMonitoringPlan.SkipMessage(code, CycleChannel.Platform));
        NoChannel(AppCollectionStore.PlatformCreditInsufficientMessage(20m, 20m, 10m));
        NoChannel(AppCollectionStore.PlatformCreditInsufficientMessage(20m, 0m, 10m));
        var closed = CollectionExclusion.Create(null, Enum.GetValues<CollectionChannelSwitch>());
        CollectorStoreException[] errors =
        [
            PlatformConfigRules.FormatChanged(), PlatformConfigRules.ManualRunUnsupported(), AppScreenshotRules.NotMigrated(), CloroDeviceRules.Unsupported(), DeviceSchema.Missing(),
            CollectionChannelRules.NewlyEnabledError([("google-ai-mode", "cloro", "android"), ("doubao", "app_collector", null)], closed)!,
            ManagementStore.PreviewExcludedError([new SiteTargetWrite("doubao_api", "doubao", "api", "CN", "zh-CN")], closed)!,
            ManagementStore.BrandHiddenLimitError(20, 1)!,
        ];
        Assert.All(errors, error =>
        {
            NoChannel(error.Message);
            Assert.NotEqual("CHANNEL_DISABLED", error.Code);
        });
    }

    // design §14.3: a domestic platform target must never be taken for an official-interface one, or closing 「国内 API」 would stop them all.
    [Fact]
    public void ADomesticPlatformNeverFallsIntoTheApiDefault()
    {
        const string provider = DomesticPlatformDefinition.Provider;
        Assert.Equal(CollectionChannel.Platform, MonitoringProviders.Channel(provider));
        Assert.True(MonitoringProviders.IsEligible(provider) && MonitoringProviders.IsPlatformChannel(provider));
        Assert.False(MonitoringProviders.IsMainPlan(provider) || MonitoringProviders.IsLegacyDomestic(provider));
        Assert.NotEqual("api", AnalyticsCollectionScope.Classify(provider, DomesticPlatformDefinition.CaptureMode));
        foreach (var channel in Enum.GetValues<CollectionChannelSwitch>())
        {
            Assert.DoesNotContain(provider, CollectionChannelRules.ProvidersOf(channel));
            var exclusion = CollectionExclusion.Create(null, [channel]);
            Assert.All(DomesticPlatformDefinition.Engines, engine => Assert.False(exclusion.IsExcluded(engine, provider)));
        }
    }

    private static async Task<string> SwaggerAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(VisibilityRunsController).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(VisibilityRunsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddEndpointsApiExplorer();
        // The same filters as the API's own document (Program.cs): they add shapes and rewrite query parameters.
        builder.Services.AddSwaggerGen(options =>
        {
            options.OperationFilter<AnalyticsOpenApiOperationFilter>();
            options.OperationFilter<VisibilityChecksOpenApi>();
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application", "Jogeoai.Providers.Abstractions" })
                options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"), includeControllerXmlComments: assembly == "Jogeoai.Api");
        });
        await using var app = builder.Build();
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            return await client.GetStringAsync("/swagger/v1/swagger.json");
        }
        finally { await app.StopAsync(); }
    }
}
