using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jogeoai.Tests;

/// <summary>
/// 前端由 /openapi/v1.json 生成类型：契约（12-23-domestic-channel-unify design §9.5）中必有的字段须在 required 里，不为空的字段不能标为可空，
/// 固定取值须是枚举。
/// </summary>
public sealed class PlatformOpenApiShapeTests
{
    private static async Task<JsonElement> SchemasAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(VisibilityRunsController).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(VisibilityRunsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddOpenApi();
        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
            return document.RootElement.GetProperty("components").GetProperty("schemas").Clone();
        }
        finally { await app.StopAsync(); }
    }

    // Schema, its members that are always there and never null, and those that are always there but may be null.
    private static readonly (string Schema, string Always, string Nullable)[] Contract =
    [
        ("MonitoringRecordView", "platformKey displayName", ""),
        ("MonitoringAnswerDetailView", "platformKey displayName", ""),
        ("VisibilityCheckView", "platformKey", ""),
        ("ArticleDiscoverySummary", "platformKey", ""),
        ("ArticleMonitoringEvidenceView", "platformKey", ""),
        ("PromptPerformanceView", "platformKey", ""),
        ("AnalyticsMeta", "filters", ""),
        ("CitationDomainMeta", "filters", ""),
        ("ReputationMeta", "filters", ""),
        ("TeamMonitoringConfigView", "platforms", ""),
        ("TeamMonitoringBrandView", "platforms", ""),
        ("VisibilityRunSummary", "platformKeys", ""),
        ("SitePlatformWrite", "platformKey enabled frequency", ""),
        ("InstantCollectionView", "status checkCount estimatedCredits skippedForCredits", "shortfall reasonCode message"),
        ("DomesticPromptEligibility", "eligible", "reasonCode"),
        ("PromptMonitoringEstimateView", "domesticIneligibleCount", ""),
        ("CreditUsageItem", "type credits count", "platformKey"),
        ("CreditUsageLatest", "type credits occurredAt", "platformKey"),
        ("AdminMonitoringLiveChannel", "channel", ""),
        ("AdminMonitoringWindowChannel", "channel", ""),
        ("AppPlatformCapacityQueueView", "platformKey channel", ""),
        ("AppPlatformAlert", "channel", ""),
        ("AppPlatformStateView", "channel", ""),
        ("PlatformRouteUpdateRequest", "expectedVersion primaryChannel trial", "backupChannel"),
        ("PlatformRouteSettingsUpdateRequest", "expectedVersion switchAfterHours", ""),
    ];

    [Fact]
    public async Task TheContractsFieldsAreRequiredAndNullableAsAgreed()
    {
        var schemas = await SchemasAsync();
        var problems = new List<string>();
        foreach (var (name, always, nullable) in Contract)
        {
            var schema = schemas.GetProperty(name);
            var required = schema.TryGetProperty("required", out var list) ? list.EnumerateArray().Select(item => item.GetString()!).ToHashSet() : [];
            foreach (var member in $"{always} {nullable}".Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!schema.GetProperty("properties").TryGetProperty(member, out var property)) { problems.Add($"{name}.{member} 不存在"); continue; }
                if (!required.Contains(member)) problems.Add($"{name}.{member} 是可选的");
                if (Nullable(property) != nullable.Split(' ').Contains(member)) problems.Add($"{name}.{member} 的可空性不符");
            }
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        // Not part of the contract, and named by nobody.
        Assert.False(schemas.GetProperty("InstantCollectionView").GetProperty("properties").TryGetProperty("runId", out _));

        static bool Nullable(JsonElement property)
            => property.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(item => item.GetString() == "null")
                || property.TryGetProperty("oneOf", out var any) && any.EnumerateArray().Any(Nullable)
                || type.ValueKind == JsonValueKind.String && type.GetString() == "null";
    }

    [Theory]
    [InlineData("PlatformRouteChannel", "app,web")]
    [InlineData("AdminMonitoringChannel", "api,app,web")]
    [InlineData("DomesticIneligibleReason", "EMPTY,TOO_LONG,MULTILINE,CONTROL_CHARACTER,CONTAINS_URL,EXCLUDED_BY_OPERATOR")]
    public async Task FixedValuesAreEnums(string name, string values)
        => Assert.Equal(values, string.Join(',', (await SchemasAsync()).GetProperty(name).GetProperty("enum").EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())));
}
