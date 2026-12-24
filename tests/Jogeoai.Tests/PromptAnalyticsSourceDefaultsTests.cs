using System.Reflection;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Jogeoai.Tests;

/// <summary>客户分析接口固定合并全部平台的回答，旧链接里的渠道参数忽略（12-23-domestic-channel-unify design 9.1、PRD 第 8 节）。</summary>
public sealed class PromptAnalyticsSourceDefaultsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Site = Guid.NewGuid();

    private static void AssertMerged(AnalyticsFilterRequest filter)
    {
        Assert.Equal("all", filter.CollectionScope);
        Assert.Null(filter.Providers);
        Assert.Null(filter.CaptureModes);
        Assert.Null(filter.EvidenceClasses);
        Assert.Null(filter.Devices);
    }

    [Fact]
    public async Task PromptsMergeEveryAnswerAndKeepTheOtherFilters()
    {
        var page = new AnalyticsPage<PromptPerformanceView>(null!, [], null);
        var controller = Controller("?snapshotToken=v3.prompt-snapshot&cursor=next&limit=100&sort=visibility&engine=doubao",
            (method, args) =>
            {
                Assert.Equal(nameof(IAnalyticsQueryStore.PromptsAsync), method.Name);
                Assert.Equal(Tenant, args[0]);
                Assert.Equal(Site, args[1]);
                var filter = Assert.IsType<AnalyticsFilterRequest>(args[2]);
                AssertMerged(filter);
                Assert.Equal(new[] { "doubao" }, filter.Engines);
                Assert.Equal(new object?[] { "v3.prompt-snapshot", "next", 100, "visibility" }, args[3..7]);
                return Task.FromResult(page);
            });

        var result = Assert.IsType<ObjectResult>(await controller.Prompts(Site, CancellationToken.None));

        Assert.Equal(200, result.StatusCode);
        Assert.Same(page, result.Value);
    }

    // Tokens issued before the platform merge (no prefix, or v2.) are expired, never read with another meaning.
    [Theory]
    [InlineData("?snapshotToken=v2.frozen&cursor=next")]
    [InlineData("?snapshotToken=0123456789abcdef0123456789abcdef")]
    [InlineData("?parentSnapshotToken=v2.frozen")]
    public async Task ASnapshotIssuedBeforeTheMergeIsExpired(string query)
    {
        var controller = Controller(query, (method, _) => throw new InvalidOperationException(method.Name));
        var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Prompts(Site, default));
        Assert.Equal(409, result.StatusCode);
        Assert.Contains("SNAPSHOT_EXPIRED", System.Text.Json.JsonSerializer.Serialize(result.Value));
    }

    [Theory]
    [InlineData("?provider=doubao_api")]
    [InlineData("?provider=app_collector&captureMode=app")]
    [InlineData("?captureMode=&provider=")]
    [InlineData("?captureMode=nonsense&evidenceClass=nonsense&device=nonsense&channel=nonsense")]
    [InlineData("?collectionScope=app&device=android")]
    [InlineData("?collectionScope=desktop")]
    [InlineData("")]
    public async Task ChannelParametersOfOldLinksAreIgnoredWithoutAnError(string query)
    {
        var filters = new List<AnalyticsFilterRequest>();
        var controller = Controller(query, (method, args) =>
        {
            filters.Add(Assert.IsType<AnalyticsFilterRequest>(args[2]));
            return method.Name switch
            {
                nameof(IAnalyticsQueryStore.PromptsAsync) => Task.FromResult(new AnalyticsPage<PromptPerformanceView>(null!, [], null)),
                nameof(IAnalyticsQueryStore.OverviewAsync) => Task.FromResult<OverviewView>(null!),
                nameof(IAnalyticsQueryStore.CitationDomainSummaryAsync) => Task.FromResult<CitationDomainSummaryView>(null!),
                _ => throw new InvalidOperationException(method.Name),
            };
        });
        Assert.Equal(200, Assert.IsType<ObjectResult>(await controller.Prompts(Site, default)).StatusCode);
        await controller.Overview(Site, default);
        await controller.CitationDomainSummary(Site, default);
        Assert.Equal(3, filters.Count);
        Assert.All(filters, AssertMerged);
    }

    [Fact]
    public void SwaggerDeclaresNoChannelParameterOnAnyAnalyticsAction()
    {
        var actions = typeof(AnalyticsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotEmpty(actions);
        foreach (var action in actions)
        {
            var operation = new OpenApiOperation { Parameters = [new OpenApiParameter { Name = "siteId", In = ParameterLocation.Path, Required = true }] };
            new AnalyticsOpenApiOperationFilter().Apply(operation, new OperationFilterContext(new ApiDescription(), null!,
                new SchemaRepository(), new OpenApiDocument(), action));
            Assert.DoesNotContain(operation.Parameters!, p => p.Name is "provider" or "captureMode" or "device" or "channel" or "collectionScope" or "evidenceClass");
            Assert.All(operation.Parameters!, p => Assert.DoesNotMatch("App|Cloro|渠道|网页端|官方接口|Provider", p.Description ?? ""));
        }
    }

    private static AnalyticsController Controller(string query, Func<MethodInfo, object?[], object?> handler)
    {
        var queries = DispatchProxy.Create<IAnalyticsQueryStore, MonitoringAnswerApiTests.QueryProxy>();
        ((MonitoringAnswerApiTests.QueryProxy)queries).Handler = handler;
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new AuthUserView(Guid.NewGuid(), "member@fixture.test", "Member", "active",
                [new TenantMembershipView(Tenant, "Team", "owner", "active")]), Guid.NewGuid(), "fixture-token");
        return new(queries, null!, new TenantContextResolver(new TestEnvironment()))
        { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
