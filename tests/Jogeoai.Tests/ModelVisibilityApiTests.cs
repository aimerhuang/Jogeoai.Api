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

/// <summary>模型可见性管理接口：系统管理员校验先于任何存储调用；未知模型 404；存储错误按稳定错误码返回。</summary>
public sealed class ModelVisibilityApiTests
{
    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryEndpointRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Update("ernie", new ModelVisibilityUpdateRequest(false), default)).Result!, status, code);
        AssertError((await f.Controller.Update("unknown", new ModelVisibilityUpdateRequest(false), default)).Result!, status, code);
        AssertError((await f.Controller.BackfillToday("ernie", null, null, default)).Result!, status, code);
        AssertError((await f.Controller.BackfillToday("unknown", "x", new ModelBackfillTodayRequest("原因"), default)).Result!, status, code);
        Assert.Empty(f.Store.Calls);
        Assert.Empty(f.Backfill.Calls);
    }

    [Fact]
    public async Task UnknownModelIsNotFoundWithoutAStoreCall()
    {
        var f = new Fixture();
        AssertError((await f.Controller.Update("wenxin", new ModelVisibilityUpdateRequest(false), default)).Result!, 404,
            ModelVisibilityRules.ModelNotFoundCode);
        AssertError((await f.Controller.BackfillToday("wenxin", "backfill-key-0001", null, default)).Result!, 404, ModelVisibilityRules.ModelNotFoundCode);
        Assert.Empty(f.Store.Calls);
        Assert.Empty(f.Backfill.Calls);
    }

    [Fact]
    public async Task BackfillTodayPassesTheActorAndReasonAndReturnsTheSummary()
    {
        var f = new Fixture();
        var ok = Assert.IsType<OkObjectResult>((await f.Controller.BackfillToday("Doubao", "backfill-key-0001", new ModelBackfillTodayRequest(" 重新开启 "),
            default)).Result);
        var view = Assert.IsType<ModelBackfillTodayView>(ok.Value);
        Assert.Equal(("Doubao", f.UserId, " 重新开启 ", "backfill-key-0001"), Assert.Single(f.Backfill.Calls));
        Assert.Equal("doubao", view.Engine);
        // No body and no key at all are accepted: no reason, the service makes a key for this call.
        Assert.IsType<OkObjectResult>((await f.Controller.BackfillToday("doubao", null, null, default)).Result);
        Assert.Equal(("doubao", f.UserId, (string?)null, (string?)null), f.Backfill.Calls[1]);
        // The JSON contract the admin page reads: camelCase members, channel statuses as their camelCase names.
        var json = JsonSerializer.Serialize(view, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        });
        foreach (var member in new[] { "\"brandCount\":1", "\"apiStarted\":1", "\"appQueued\":0", "\"creditInsufficient\":0", "\"skipped\":0",
                     "\"replayed\":0", "\"tenantName\":", "\"siteName\":", "\"status\":\"started\"",
                     "\"status\":\"queued\"", "\"pairCount\":2", "\"estimatedCredits\":20", "\"appRequeued\":3", "\"leased\":1",
                     "\"requeuedCount\":3", "\"leasedCount\":1", "\"pausedPlatforms\":[\"kimi\"]", "\"pausedPlatforms\":[]", "\"webQueued\":0",
                     "\"webRequeued\":0", "\"status\":\"notApplicable\"" })
            Assert.Contains(member, json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ModelVisibilityRules.DisabledCode, 400)]
    [InlineData("INVALID_REASON", 400)]
    [InlineData(ModelVisibilityRules.SchemaNotMigratedCode, 503)]
    public async Task BackfillTodayErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Backfill.Failure = new CollectorStoreException(code, "failure", status);
        AssertError((await f.Controller.BackfillToday("doubao", null, null, default)).Result!, status, code);
    }

    [Fact]
    public void BackfillTodayKeysArePerBrandModelAndCall()
    {
        var site = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var call = ModelBackfillTodayRules.CallDigest("backfill-key-0001");
        Assert.Matches("^[0-9a-f]{32}$", call);
        Assert.Equal(call, ModelBackfillTodayRules.CallDigest("backfill-key-0001"));
        Assert.NotEqual(call, ModelBackfillTodayRules.CallDigest("backfill-key-0002"));
        var key = ModelBackfillTodayRules.RunKey(site, "doubao", call);
        Assert.Equal($"admin-model-backfill:0f8fad5bd9cb469fa16570867728950e:doubao:{call}", key);
        Assert.DoesNotContain("backfill-key-0001", key, StringComparison.Ordinal);
        var digest = ModelBackfillTodayRules.KeyDigest(key);
        Assert.Matches("^[0-9a-f]{32}$", digest);
        Assert.Equal(digest, ModelBackfillTodayRules.KeyDigest(key));
        // Another call (another key), another model or the global backfill of the same call: another key.
        Assert.NotEqual(digest, ModelBackfillTodayRules.KeyDigest(ModelBackfillTodayRules.RunKey(site, "doubao", ModelBackfillTodayRules.CallDigest("backfill-key-0002"))));
        Assert.NotEqual(digest, ModelBackfillTodayRules.KeyDigest(ModelBackfillTodayRules.RunKey(site, "kimi", call)));
        var global = GlobalBackfillTodayRules.RunKey(site, call);
        Assert.Equal($"admin-global-backfill:0f8fad5bd9cb469fa16570867728950e:{call}", global);
        Assert.NotEqual(digest, ModelBackfillTodayRules.KeyDigest(global));
        // The longest engine code still fits the run idempotency key column.
        Assert.All(ModelCatalog.All, entry => Assert.True(ModelBackfillTodayRules.RunKey(site, entry.Engine, call).Length <= 191));
        Assert.True(global.Length <= 191);
    }

    [Fact]
    public async Task AdministratorListsAndSwitchesAModelAsThemselves()
    {
        var f = new Fixture();
        var list = Assert.IsType<OkObjectResult>((await f.Controller.List(default)).Result);
        Assert.Equal(13, Assert.IsType<ModelVisibilityListView>(list.Value).Items.Count);
        var expected = DateTimeOffset.Parse("2026-12-01T01:02:03.456789Z", System.Globalization.CultureInfo.InvariantCulture);
        var updated = Assert.IsType<OkObjectResult>((await f.Controller.Update("ERNIE", new ModelVisibilityUpdateRequest(false, expected), default)).Result);
        var view = Assert.IsType<ModelVisibilityView>(updated.Value);
        Assert.False(view.Enabled);
        Assert.Equal(("ERNIE", false, expected, f.UserId), f.Store.LastSet);
        Assert.Equal([nameof(IModelVisibilityStore.ListAsync), nameof(IModelVisibilityStore.SetAsync)], f.Store.Calls);
        // The JSON contract the admin page reads: group as a lower-case string.
        var json = JsonSerializer.Serialize(view, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        });
        Assert.Contains("\"group\":\"domestic\"", json);
    }

    [Theory]
    [InlineData(ModelVisibilityRules.SchemaNotMigratedCode, 503)]
    [InlineData(ModelVisibilityRules.VersionConflictCode, 409)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "failure", status);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Update("doubao", new ModelVisibilityUpdateRequest(true), default)).Result!, status, code);
    }

    [Fact]
    public async Task RoutesAndSchemasAreDocumentedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ModelVisibilityController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(ModelVisibilityController).Assembly)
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
            Assert.True(HasChinese(paths.GetProperty("/api/v1/admin/model-visibility").GetProperty("get").GetProperty("summary").GetString()));
            var put = paths.GetProperty("/api/v1/admin/model-visibility/{engine}").GetProperty("put");
            Assert.True(HasChinese(put.GetProperty("summary").GetString()));
            Assert.True(HasChinese(put.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "engine")
                .GetProperty("description").GetString()));
            var backfill = paths.GetProperty("/api/v1/admin/model-visibility/{engine}/backfill-today").GetProperty("post");
            Assert.True(HasChinese(backfill.GetProperty("summary").GetString()));
            Assert.True(HasChinese(backfill.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "engine")
                .GetProperty("description").GetString()));
            var header = backfill.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Idempotency-Key");
            Assert.Equal("header", header.GetProperty("in").GetString());
            Assert.True(HasChinese(header.GetProperty("description").GetString()));
            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var (schema, property) in new[]
            {
                ("ModelVisibilityListView", "items"), ("ModelVisibilityView", "engine"), ("ModelVisibilityView", "displayName"),
                ("ModelVisibilityView", "group"), ("ModelVisibilityView", "order"), ("ModelVisibilityView", "enabled"),
                ("ModelVisibilityView", "updatedAt"), ("ModelVisibilityView", "updatedBy"), ("ModelVisibilityView", "updatedByName"),
                ("ModelVisibilityView", "affectedBrands"), ("ModelVisibilityUpdateRequest", "enabled"),
                ("ModelVisibilityUpdateRequest", "expectedUpdatedAt"), ("AnalyticsFilter", "excludedEngines"),
                ("ModelBackfillTodayRequest", "reason"), ("ModelBackfillTodayView", "engine"), ("ModelBackfillTodayView", "brandCount"),
                ("ModelBackfillTodayView", "apiStarted"), ("ModelBackfillTodayView", "appQueued"), ("ModelBackfillTodayView", "creditInsufficient"),
                ("ModelBackfillTodayView", "skipped"), ("ModelBackfillTodayView", "replayed"), ("ModelBackfillTodayView", "items"),
                ("ModelBackfillTodayItem", "tenantId"), ("ModelBackfillTodayItem", "tenantName"), ("ModelBackfillTodayItem", "siteId"),
                ("ModelBackfillTodayItem", "siteName"), ("ModelBackfillTodayItem", "api"), ("ModelBackfillTodayItem", "app"),
                ("ModelBackfillChannelResult", "status"), ("ModelBackfillChannelResult", "reasonCode"), ("ModelBackfillChannelResult", "message"),
                ("ModelBackfillChannelResult", "pairCount"), ("ModelBackfillChannelResult", "estimatedCredits"), ("ModelBackfillChannelResult", "replayed"),
                ("ModelBackfillChannelResult", "requeuedCount"), ("ModelBackfillChannelResult", "leasedCount"),
                ("ModelBackfillChannelResult", "pausedPlatforms"), ("ModelBackfillTodayView", "appRequeued"), ("ModelBackfillTodayView", "leased"),
                ("ModelBackfillTodayItem", "web"), ("ModelBackfillTodayView", "webQueued"), ("ModelBackfillTodayView", "webRequeued"),
            })
            {
                var properties = schemas.GetProperty(schema).GetProperty("properties");
                Assert.True(properties.TryGetProperty(property, out var description), $"{schema}.{property} 缺失");
                Assert.True(HasChinese(FindDescription(description)), $"{schema}.{property} 缺少中文说明");
            }
            Assert.Equal(["domestic", "international"],
                schemas.GetProperty("ModelGroup").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
            Assert.True(HasChinese(schemas.GetProperty("ModelGroup").GetProperty("description").GetString()));
            Assert.Equal(["started", "queued", "nothingToBackfill", "skipped", "notApplicable"],
                schemas.GetProperty("ModelBackfillChannelStatus").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
            Assert.True(HasChinese(schemas.GetProperty("ModelBackfillChannelStatus").GetProperty("description").GetString()));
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
        internal FakeBackfill Backfill { get; } = new();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal ModelVisibilityController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var research = DispatchProxy.Create<IResearchStore, AdminProxy>();
            ((AdminProxy)(object)research).Admin = admin;
            Controller = new ModelVisibilityController(Store, research, Backfill) { ControllerContext = new() { HttpContext = context } };
        }
    }

    private sealed class FakeStore : IModelVisibilityStore
    {
        internal List<string> Calls { get; } = [];
        internal Exception? Failure { get; set; }
        internal (string Engine, bool Enabled, DateTimeOffset? Expected, Guid Actor)? LastSet { get; private set; }
        internal AdminActor? LastActor { get; private set; }
        internal string? LastReason { get; private set; }

        public Task<ModelVisibilityListView> ListAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(ListAsync));
            if (Failure is not null) throw Failure;
            return Task.FromResult(new ModelVisibilityListView(ModelCatalog.All.Select(m => View(m, true)).ToArray()));
        }

        public Task<ModelVisibilityView> SetAsync(string engine, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
            string? reason, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(SetAsync));
            if (Failure is not null) throw Failure;
            LastActor = actor;
            LastReason = reason;
            LastSet = (engine, enabled, expectedUpdatedAt, actor.UserId);
            return Task.FromResult(View(ModelCatalog.TryGet(engine)!, enabled));
        }

        public Task<IReadOnlySet<string>> GetDisabledEnginesAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(GetDisabledEnginesAsync));
            return Task.FromResult(ModelVisibilityRules.NoneDisabled);
        }

        private static ModelVisibilityView View(ModelCatalogEntry entry, bool enabled)
            => new(entry.Engine, entry.DisplayName, entry.Group, entry.Order, enabled, null, null, null, 0);
    }

    internal sealed class FakeBackfill : IModelBackfillTodayService
    {
        internal List<(string Engine, Guid Actor, string? Reason, string? Key)> Calls { get; } = [];
        internal Exception? Failure { get; set; }

        public Task<ModelBackfillTodayView> BackfillTodayAsync(string engine, AdminActor actor, string? reason, string? idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((engine, actor.UserId, reason, idempotencyKey));
            if (Failure is not null) throw Failure;
            var started = new ModelBackfillChannelResult(ModelBackfillChannelStatus.Started, null, "已提交补采", 2, 20m, false);
            var app = new ModelBackfillChannelResult(ModelBackfillChannelStatus.Queued, null, "已重新下发", 0, 0m, false)
            {
                RequeuedCount = 3, LeasedCount = 1, PausedPlatforms = ["kimi"],
            };
            var web = new ModelBackfillChannelResult(ModelBackfillChannelStatus.NotApplicable, null, "品牌没有该模型的网页端监控目标。", 0, 0m, false);
            return Task.FromResult(new ModelBackfillTodayView(ModelCatalog.TryGet(engine)!.Engine, 1, 1, 0, 0, 0, 0,
                [new ModelBackfillTodayItem(Guid.NewGuid(), "团队", Guid.NewGuid(), "品牌", started, app, web)]) { AppRequeued = 3, Leased = 1 });
        }
    }

    public class AdminProxy : DispatchProxy
    {
        public bool Admin { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IResearchStore.IsSystemAdministratorAsync) => Task.FromResult(Admin),
            _ => throw new InvalidOperationException($"Unexpected research store call: {targetMethod?.Name}"),
        };
    }
}
