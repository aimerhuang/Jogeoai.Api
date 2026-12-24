using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit.Abstractions;

namespace Jogeoai.Tests;

/// <summary>
/// 采集完成度复核与一键补采的接口（task 12-07-collection-completeness-coverage 步骤 6）：补采对查看者 403 CONTENT_FORBIDDEN 且服务零调用、
/// 同租户 member 成功并把 Idempotency-Key 原样交给服务、外租户 403 TENANT_FORBIDDEN 且零调用；复核对查看者可读但积分为空；
/// 两个接口、参数、DTO 成员与枚举在 Swagger 里有中文说明。直接构造 Controller，不连数据库。
/// </summary>
public sealed class CollectionCoverageApiTests(ITestOutputHelper output)
{
    private const string CoveragePath = "/api/v1/sites/{siteId}/collection-coverage";
    private const string RunsPath = "/api/v1/sites/{siteId}/collection-runs";

    [Theory]
    [InlineData("viewer")]
    public async Task ViewerCannotBackfillAndNothingIsCalled(string role)
    {
        var fixture = new Fixture([(role, null)]);
        var result = await fixture.BackfillAsync("backfill-key-0001");
        AssertError(result, StatusCodes.Status403Forbidden, "CONTENT_FORBIDDEN");
        Assert.Empty(fixture.Service.Calls);
    }

    [Fact]
    public async Task AViewerOfTheTargetTenantIsRefusedEvenWhenAWriterElsewhere()
    {
        var fixture = new Fixture([("viewer", null), ("member", Guid.NewGuid())]);
        fixture.Context.Request.Headers["X-Tenant-Id"] = fixture.Tenant.ToString();
        AssertError(await fixture.BackfillAsync("backfill-key-0001"), StatusCodes.Status403Forbidden, "CONTENT_FORBIDDEN");
        Assert.Empty(fixture.Service.Calls);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("admin")]
    [InlineData("owner")]
    public async Task WritersBackfillWithTheirKey(string role)
    {
        var fixture = new Fixture([(role, null)]);
        var result = await fixture.BackfillAsync("backfill-key-0001");
        Assert.Equal(StatusCodes.Status200OK, Status(result));
        var call = Assert.Single(fixture.Service.Calls);
        Assert.Equal(("Backfill", fixture.Tenant, fixture.Site, (string?)"backfill-key-0001"), call);
    }

    [Fact]
    public async Task AForeignTenantIsRejectedBeforeAnyCall()
    {
        var fixture = new Fixture([("member", null)]);
        fixture.Context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();
        AssertError(await fixture.BackfillAsync("backfill-key-0001"), StatusCodes.Status403Forbidden, "TENANT_FORBIDDEN");
        AssertError(await fixture.GetAsync(), StatusCodes.Status403Forbidden, "TENANT_FORBIDDEN");
        Assert.Empty(fixture.Service.Calls);
    }

    [Fact]
    public async Task StoreErrorsKeepTheirStatusAndCode()
    {
        var fixture = new Fixture([("member", null)]);
        fixture.Service.Failure = new CollectorStoreException("IDEMPOTENCY_KEY_REQUIRED", "补采请求必须带 Idempotency-Key。", 400);
        AssertError(await fixture.BackfillAsync(null), StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED");
        fixture.Service.Failure = new CollectorStoreException("RESOURCE_NOT_FOUND", "品牌不存在或已归档。", 404);
        AssertError(await fixture.GetAsync(), StatusCodes.Status404NotFound, "RESOURCE_NOT_FOUND");
    }

    [Fact]
    public async Task EveryRoleReadsTheCoverageButOnlyWritersSeeCredits()
    {
        foreach (var role in new[] { "viewer", "member", "admin", "owner" })
        {
            var fixture = new Fixture([(role, null)]);
            var result = await fixture.GetAsync();
            Assert.Equal(StatusCodes.Status200OK, Status(result));
            var view = Assert.IsType<CollectionCoverageView>(Assert.IsAssignableFrom<ObjectResult>(result).Value);
            Assert.Equal(role == "viewer" ? (decimal?)null : 20m, view.EstimatedBackfillCredits);
            // Everything else is unchanged for a viewer.
            var platform = Assert.Single(view.Platforms);
            Assert.Single(platform.Missing);
            Assert.Equal(new CollectionCoverageCounts(6, 4, 0, 1, 1, 0), platform.Counts);
            Assert.Single(fixture.Service.Calls);
        }
    }

    [Fact]
    public async Task BothRoutesTheirParametersAndEveryMemberAreDocumentedInChinese()
    {
        var (openApiText, swaggerText) = await LoadDocumentsAsync();
        using var openApi = JsonDocument.Parse(openApiText);
        using var swagger = JsonDocument.Parse(swaggerText);
        var swaggerPaths = swagger.RootElement.GetProperty("paths");
        var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
        var missing = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, method) in new[] { (CoveragePath, "get"), (RunsPath, "post") })
        {
            Assert.True(openApi.RootElement.GetProperty("paths").TryGetProperty(path, out var native) && native.TryGetProperty(method, out _),
                $"{method} {path} missing from /openapi/v1.json");
            var operation = swaggerPaths.GetProperty(path).GetProperty(method);
            var label = $"{method.ToUpperInvariant()} {path}";
            if (!IsChinese(operation.TryGetProperty("summary", out var summary) ? summary.GetString() : null)) missing.Add(label + " summary");
            foreach (var parameter in operation.GetProperty("parameters").EnumerateArray())
                if (!IsChinese(parameter.TryGetProperty("description", out var description) ? description.GetString() : null))
                    missing.Add($"{label} parameter {parameter.GetProperty("name").GetString()}");
            foreach (var status in new[] { "200", "400", "401", "403", "404" })
                if (operation.GetProperty("responses").TryGetProperty(status, out var response)
                    && !IsChinese(response.TryGetProperty("description", out var text) ? text.GetString() : null))
                    missing.Add($"{label} response {status}");
            foreach (var reference in References(operation.GetProperty("responses").GetProperty("200")))
                CheckSchema(schemas, reference, visited, missing);
        }
        // The POST takes the key from the header.
        Assert.Contains(swaggerPaths.GetProperty(RunsPath).GetProperty("post").GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "Idempotency-Key" && parameter.GetProperty("in").GetString() == "header");
        // Every DTO and enum of the contract was reached and each enum is described in Chinese with its wire values.
        foreach (var type in new[] { "CollectionCoverageView", "CollectionCoveragePlatformView", "CollectionCoverageCounts", "CollectionCoverageMissingPrompt", "ExcludedPromptReason",
            "CollectionBackfillView", "CollectionBackfillPlatformView" })
            Assert.Contains(type, visited);
        var enums = new Dictionary<string, string[]>
        {
            ["CollectionCoverageStatus"] = ["succeeded", "in_progress", "failed", "not_generated", "not_yet_scheduled"],
            ["CollectionCoverageState"] = ["active", "not_started", "paused"],
            ["PlatformGroup"] = ["domestic", "global"],
            ["CollectionBackfillStatus"] = ["queued", "partial", "nothing_to_backfill", "skipped", "not_applicable"],
        };
        foreach (var (name, values) in enums)
        {
            var schema = schemas.GetProperty(name);
            Assert.Equal(values, schema.GetProperty("enum").EnumerateArray().Where(v => v.ValueKind != JsonValueKind.Null).Select(v => v.GetString()));
            if (!IsChinese(Description(schema))) missing.Add($"{name} (enum)");
        }
        // The contract of both (12-23-domestic-channel-unify design §9.5): platforms only, nothing about the channel that collects.
        foreach (var (type, members) in new Dictionary<string, string[]>
        {
            ["CollectionCoverageView"] = ["estimatedBackfillCredits", "generatedAt", "localDate", "platforms", "state", "timeZone"],
            ["CollectionCoveragePlatformView"] = ["available", "counts", "cycleEndsAt", "cycleStartsAt", "excludedPrompts", "group", "missing", "platformKey"],
            ["CollectionCoverageCounts"] = ["expected", "failed", "inProgress", "notGenerated", "notYetScheduled", "succeeded"],
            ["ExcludedPromptReason"] = ["count", "reasonCode"],
            ["CollectionCoverageMissingPrompt"] = ["promptId", "reasonCode", "status"],
            ["CollectionBackfillView"] = ["deadlineAt", "estimatedCredits", "leasedCount", "message", "platforms", "queuedCount", "reasonCode", "replayed", "requeuedCount",
                "skippedForCredits", "status"],
            ["CollectionBackfillPlatformView"] = ["leasedCount", "platformKey", "queuedCount", "reasonCode", "requeuedCount", "skippedForCredits"],
        })
            Assert.Equal(members, schemas.GetProperty(type).GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        foreach (var item in missing) output.WriteLine("Missing Chinese documentation: " + item);
        Assert.Empty(missing);
    }

    // ---------------------------------------------------------------- controller fixture

    private static int Status(IActionResult result) => result switch
    {
        IStatusCodeActionResult { StatusCode: { } code } => code,
        _ => throw new InvalidOperationException($"无法读取状态码：{result.GetType().Name}"),
    };

    private static void AssertError(IActionResult result, int status, string code)
    {
        Assert.Equal(status, Status(result));
        var body = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value);
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class FakeCoverage : ICollectionCoverageService
    {
        public List<(string Method, Guid Tenant, Guid Site, string? Key)> Calls { get; } = [];
        public CollectorStoreException? Failure { get; set; }

        public Task<CollectionCoverageView> GetAsync(Guid tenantId, Guid siteId, CancellationToken cancellationToken = default)
        {
            Calls.Add(("Get", tenantId, siteId, null));
            if (Failure is not null) throw Failure;
            var counts = new CollectionCoverageCounts(6, 4, 0, 1, 1, 0);
            return Task.FromResult(new CollectionCoverageView(DateTimeOffset.UnixEpoch, CollectionCoverageState.Active, new DateOnly(2026, 12, 7),
                "Asia/Shanghai", 20m, [new("chatgpt", PlatformGroup.Global, true, null, null, counts, [],
                    [new(Guid.NewGuid(), CollectionCoverageStatus.Failed, PublicReasonCodes.Failed)])]));
        }

        public Task<CollectionBackfillView> BackfillAsync(Guid tenantId, Guid siteId, string? idempotencyKey, CancellationToken cancellationToken = default)
        {
            Calls.Add(("Backfill", tenantId, siteId, idempotencyKey));
            if (Failure is not null) throw Failure;
            return Task.FromResult(CollectionBackfillRules.Combine(null, null, admin: false));
        }
    }

    private sealed class Fixture
    {
        private readonly TenantContextResolver resolver = new(new TestEnvironment());

        internal Fixture(IReadOnlyList<(string Role, Guid? TenantId)> memberships)
            => Context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(Guid.NewGuid(), "coverage@example.test", "Coverage", "active",
                    memberships.Select(item => new TenantMembershipView(item.TenantId ?? Tenant, "Team", item.Role, "active")).ToArray()),
                Guid.NewGuid(), "coverage-session");

        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid Site { get; } = Guid.NewGuid();
        internal DefaultHttpContext Context { get; } = new();
        internal FakeCoverage Service { get; } = new();

        private CollectionCoverageController Controller() => new(Service, resolver) { ControllerContext = new() { HttpContext = Context } };

        internal async Task<IActionResult> GetAsync() => ((IConvertToActionResult)await Controller().Get(Site, CancellationToken.None)).Convert();

        internal async Task<IActionResult> BackfillAsync(string? key)
            => ((IConvertToActionResult)await Controller().Backfill(Site, key, CancellationToken.None)).Convert();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // ---------------------------------------------------------------- documents (same loader as AppChannelApiDocumentationTests)

    private static void CheckSchema(JsonElement schemas, string name, HashSet<string> visited, List<string> missing)
    {
        if (!visited.Add(name) || !schemas.TryGetProperty(name, out var schema)) return;
        if (schema.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject())
            {
                if (!IsChinese(Description(property.Value))) missing.Add($"{name}.{property.Name}");
                foreach (var reference in References(property.Value)) CheckSchema(schemas, reference, visited, missing);
            }
    }

    private static string? Description(JsonElement element)
    {
        if (element.TryGetProperty("description", out var description)) return description.GetString();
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

    private static bool IsChinese(string? text) => text is not null && text.Any(character => character is >= '一' and <= '鿿');

    private static async Task<(string OpenApi, string Swagger)> LoadDocumentsAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(CollectionCoverageController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(CollectionCoverageController).Assembly)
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
