using System.Reflection;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>采集渠道开关管理接口（060 / 062 / 091）：系统管理员校验先于任何存储调用；未知渠道 404，web 交给存储；存储错误按稳定错误码返回；Swagger 中文说明。</summary>
public sealed class CollectionChannelApiTests
{
    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryEndpointRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Update("api", new CollectionChannelUpdateRequest(false), default)).Result!, status, code);
        AssertError((await f.Controller.Update("web", new CollectionChannelUpdateRequest(false), default)).Result!, status, code);
        AssertError((await f.Controller.Update("cloro_android", new CollectionChannelUpdateRequest(false), default)).Result!, status, code);
        Assert.Empty(f.Store.Calls);
    }

    [Theory]
    [InlineData("domestic_collector")]
    [InlineData("cloro")]
    [InlineData("unknown")]
    public async Task UnknownChannelIsNotFoundWithoutAStoreCall(string channel)
    {
        var f = new Fixture();
        AssertError((await f.Controller.Update(channel, new CollectionChannelUpdateRequest(false), default)).Result!, 404,
            CollectionChannelRules.ChannelNotFoundCode);
        Assert.Empty(f.Store.Calls);
    }

    [Fact]
    public async Task AdministratorListsAndSwitchesAChannelAsThemselves()
    {
        var f = new Fixture();
        var list = Assert.IsType<OkObjectResult>((await f.Controller.List(default)).Result);
        Assert.Equal([CollectionChannelSwitch.Api, CollectionChannelSwitch.App, CollectionChannelSwitch.CloroAndroid, CollectionChannelSwitch.Web],
            Assert.IsType<CollectionChannelListView>(list.Value).Items.Select(i => i.Channel));
        var expected = DateTimeOffset.Parse("2026-12-02T01:02:03.456789Z", System.Globalization.CultureInfo.InvariantCulture);
        var updated = Assert.IsType<OkObjectResult>((await f.Controller.Update("API", new CollectionChannelUpdateRequest(false, expected), default)).Result);
        var view = Assert.IsType<CollectionChannelView>(updated.Value);
        Assert.False(view.Enabled);
        Assert.Equal(("API", false, expected, f.UserId), f.Store.LastSet);
        Assert.Equal([nameof(ICollectionChannelStore.ListAsync), nameof(ICollectionChannelStore.SetAsync)], f.Store.Calls);
        // The JSON contract the admin page reads: channel as a lower-case string.
        var json = JsonSerializer.Serialize(view, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        });
        Assert.Contains("\"channel\":\"api\"", json);
        Assert.Equal("国内 API 提问", JsonDocument.Parse(json).RootElement.GetProperty("displayName").GetString());
        var mobile = Assert.IsType<OkObjectResult>((await f.Controller.Update("cloro_android", new(false), default)).Result);
        var mobileView = Assert.IsType<CollectionChannelView>(mobile.Value);
        Assert.Equal((CollectionChannelSwitch.CloroAndroid, false, "Cloro 手机 App（安卓）"),
            (mobileView.Channel, mobileView.Enabled, mobileView.DisplayName));
        // The web channel (091) is switchable like the others; its JSON code is "web".
        var web = Assert.IsType<OkObjectResult>((await f.Controller.Update(" Web ", new(true), default)).Result);
        var webView = Assert.IsType<CollectionChannelView>(web.Value);
        Assert.Equal((CollectionChannelSwitch.Web, true, "网页采集"), (webView.Channel, webView.Enabled, webView.DisplayName));
        Assert.Contains("\"channel\":\"web\"", JsonSerializer.Serialize(webView, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        }));
    }

    [Theory]
    [InlineData(CollectionChannelRules.SchemaNotMigratedCode, 503)]
    [InlineData(CollectionChannelRules.VersionConflictCode, 409)]
    [InlineData(CollectionChannelRules.WebSchemaNotMigratedCode, 503)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "failure", status);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Update("app", new CollectionChannelUpdateRequest(true), default)).Result!, status, code);
    }

    [Fact]
    public async Task RoutesAndSchemasAreDocumentedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(CollectionChannelsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(CollectionChannelsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddEndpointsApiExplorer();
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
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            Assert.True(HasChinese(paths.GetProperty("/api/v1/admin/collection-channels").GetProperty("get").GetProperty("summary").GetString()));
            var put = paths.GetProperty("/api/v1/admin/collection-channels/{channel}").GetProperty("put");
            Assert.True(HasChinese(put.GetProperty("summary").GetString()));
            Assert.True(HasChinese(put.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "channel")
                .GetProperty("description").GetString()));
            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var (schema, property) in new[]
            {
                ("CollectionChannelListView", "items"), ("CollectionChannelView", "channel"), ("CollectionChannelView", "displayName"),
                ("CollectionChannelView", "description"), ("CollectionChannelView", "enabled"), ("CollectionChannelView", "updatedAt"),
                ("CollectionChannelView", "updatedBy"), ("CollectionChannelView", "updatedByName"), ("CollectionChannelView", "affectedBrands"),
                ("CollectionChannelUpdateRequest", "enabled"), ("CollectionChannelUpdateRequest", "expectedUpdatedAt"),
            })
            {
                var properties = schemas.GetProperty(schema).GetProperty("properties");
                Assert.True(properties.TryGetProperty(property, out var description), $"{schema}.{property} 缺失");
                Assert.True(HasChinese(FindDescription(description)), $"{schema}.{property} 缺少中文说明");
            }
            // The frozen filter and the channel of an answer are server-side only (12-23-domestic-channel-unify design 9.3).
            foreach (var hidden in new[] { "AnalyticsFilter", "CollectionChannel" }) Assert.False(schemas.TryGetProperty(hidden, out _), hidden);
            Assert.Equal(["api", "app", "cloro_android", "web"],
                schemas.GetProperty("CollectionChannelSwitch").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
            Assert.True(HasChinese(schemas.GetProperty("CollectionChannelSwitch").GetProperty("description").GetString()));
        }
        finally { await app.StopAsync(); }
    }

    private static string? FindDescription(JsonElement property)
    {
        if (property.TryGetProperty("description", out var description)) return description.GetString();
        if (property.TryGetProperty("allOf", out var allOf))
            foreach (var item in allOf.EnumerateArray())
                if (item.TryGetProperty("description", out var nested)) return nested.GetString();
        return null;
    }

    private static bool HasChinese(string? value) => value?.Any(character => character is >= '一' and <= '鿿') == true;

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal FakeStore Store { get; } = new();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal CollectionChannelsController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
            ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
            Controller = new CollectionChannelsController(Store, research) { ControllerContext = new() { HttpContext = context } };
        }
    }

    private sealed class FakeStore : ICollectionChannelStore
    {
        internal List<string> Calls { get; } = [];
        internal Exception? Failure { get; set; }
        internal (string Channel, bool Enabled, DateTimeOffset? Expected, Guid Actor)? LastSet { get; private set; }
        internal AdminActor? LastActor { get; private set; }
        internal string? LastReason { get; private set; }

        public Task<CollectionChannelListView> ListAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(ListAsync));
            if (Failure is not null) throw Failure;
            return Task.FromResult(new CollectionChannelListView(CollectionChannelRules.Switchable.Select(c => View(c, true)).ToArray()));
        }

        public Task<CollectionChannelView> SetAsync(string channel, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
            string? reason, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(SetAsync));
            if (Failure is not null) throw Failure;
            LastActor = actor;
            LastReason = reason;
            LastSet = (channel, enabled, expectedUpdatedAt, actor.UserId);
            CollectionChannelRules.TryParseSwitchable(channel, out var parsed);
            return Task.FromResult(View(parsed, enabled));
        }

        private static CollectionChannelView View(CollectionChannelSwitch channel, bool enabled)
            => new(channel, CollectionChannelRules.DisplayName(channel), CollectionChannelRules.Description(channel), enabled, null, null, null, 0);
    }
}
