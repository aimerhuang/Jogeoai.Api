using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// 后台审计日志（072）不连数据库的契约：查询接口的 401 / 403 先于任何存储调用、参数校验与稳定错误码、操作人上下文（IP / UA）的规范化、
/// 作废卡密接口不带请求体仍可调用、Swagger 中文说明。
/// </summary>
public sealed class AdminAuditApiTests
{
    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task QueryRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.List(null, null, null, null, null, null, null, null)).Result!, status, code);
        AssertError((await f.Controller.List(null, null, null, "bogus", null, "not-a-time", null, "???", 0)).Result!, status, code);
        Assert.Empty(f.Store.Queries);
    }

    [Theory]
    [InlineData(AdminAuditStore.SchemaNotMigratedCode, 503)]
    [InlineData("INVALID_CURSOR", 400)]
    [InlineData("INVALID_LIMIT", 400)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "failure", status);
        AssertError((await f.Controller.List(null, null, null, null, null, null, null, null)).Result!, status, code);
    }

    [Theory]
    [InlineData("2026-12-01T00:00:00")]
    [InlineData("2026-12-01")]
    [InlineData("yesterday")]
    public async Task TimesWithoutAnExplicitZoneAreRejectedBeforeTheStore(string value)
    {
        var f = new Fixture();
        AssertError((await f.Controller.List(null, null, null, null, null, value, null, null)).Result!, 400, "INVALID_TIME_RANGE");
        AssertError((await f.Controller.List(null, null, null, null, null, null, value, null)).Result!, 400, "INVALID_TIME_RANGE");
        Assert.Empty(f.Store.Queries);
    }

    [Fact]
    public async Task AdministratorQueryIsPassedThroughWithParsedTimes()
    {
        var f = new Fixture();
        var actor = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var ok = Assert.IsType<OkObjectResult>((await f.Controller.List(actor, "credit.grant", tenant, "credit", "abc",
            "2026-12-01T00:00:00+08:00", "2026-12-02T00:00:00Z", "cursor", 20)).Result);
        Assert.IsType<AdminAuditLogPage>(ok.Value);
        var query = Assert.Single(f.Store.Queries);
        Assert.Equal(new AdminAuditLogQuery(actor, "credit.grant", tenant, "credit", "abc",
            new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), "cursor", 20),
            query with { From = query.From!.Value.ToUniversalTime(), To = query.To!.Value.ToUniversalTime() });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task StoreRejectsLimitOutsideOneToHundredWithoutConnecting(int limit)
    {
        var store = new AdminAuditStore(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody"));
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ListAsync(new AdminAuditLogQuery(Limit: limit)));
        Assert.Equal(("INVALID_LIMIT", 400), (error.Code, error.StatusCode));
    }

    [Theory]
    [InlineData("bogus", null, null, null, "INVALID_TARGET_TYPE")]
    [InlineData(null, "abc", null, null, "INVALID_TARGET_TYPE")]
    [InlineData(null, null, "2026-12-02T00:00:00Z", "2026-12-01T00:00:00Z", "INVALID_TIME_RANGE")]
    [InlineData(null, null, "2026-12-01T00:00:00Z", "2026-12-01T00:00:00Z", "INVALID_TIME_RANGE")]
    public async Task StoreRejectsInvalidFiltersWithoutConnecting(string? targetType, string? targetId, string? from, string? to, string code)
    {
        var store = new AdminAuditStore(new MySqlDatabase("Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody"));
        var query = new AdminAuditLogQuery(TargetType: targetType, TargetId: targetId,
            From: from is null ? null : DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
            To: to is null ? null : DateTimeOffset.Parse(to, System.Globalization.CultureInfo.InvariantCulture));
        var error = await Assert.ThrowsAsync<CollectorStoreException>(() => store.ListAsync(query));
        Assert.Equal((code, 400), (error.Code, error.StatusCode));
    }

    [Theory]
    [InlineData("not base64 !")]
    [InlineData("djE6MA")] // v1:0
    [InlineData("djI6MTI")] // v2:12
    [InlineData("eyJzZXEiOjF9")] // {"seq":1}
    public void UnparsableCursorIsInvalidCursor(string cursor)
    {
        var error = Assert.Throws<CollectorStoreException>(() => AdminAuditStore.DecodeCursor(cursor));
        Assert.Equal(("INVALID_CURSOR", 400), (error.Code, error.StatusCode));
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(1234567890123UL)]
    [InlineData(ulong.MaxValue)]
    public void CursorRoundTripsAsBase64Url(ulong seq)
    {
        var cursor = AdminAuditStore.EncodeCursor(seq);
        Assert.DoesNotContain('=', cursor);
        Assert.DoesNotContain('+', cursor);
        Assert.DoesNotContain('/', cursor);
        Assert.Equal(seq, AdminAuditStore.DecodeCursor(cursor));
        Assert.Null(AdminAuditStore.DecodeCursor(null));
        Assert.Null(AdminAuditStore.DecodeCursor("  "));
    }

    [Fact]
    public void ActorContextMapsIpv4MappedAddressesAndSanitizesTheUserAgent()
    {
        Assert.Equal("203.0.113.7", AdminActorFactory.ClientIp(IPAddress.Parse("::ffff:203.0.113.7")));
        Assert.Equal("2001:db8::1", AdminActorFactory.ClientIp(IPAddress.Parse("2001:db8::1")));
        Assert.Null(AdminActorFactory.ClientIp(null));
        Assert.Equal("Mozilla/5.0 evil", AdminAuditWriter.SanitizeUserAgent("Mozilla/5.0\r\n evil\u0000\u007f"));
        Assert.Null(AdminAuditWriter.SanitizeUserAgent("\r\n\t"));
        var longAgent = AdminAuditWriter.SanitizeUserAgent(new string('a', 511) + "😀" + new string('b', 100))!;
        Assert.Equal(511, longAgent.Length); // never splits a surrogate pair
        Assert.Equal(512, AdminAuditWriter.SanitizeUserAgent(new string('x', 2000))!.Length);

        var context = new DefaultHttpContext();
        var user = Guid.NewGuid();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new(user, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.0.0.5");
        context.Request.Headers.UserAgent = "Agent/1.0\u0007";
        Assert.Equal(new AdminActor(user, "10.0.0.5", "Agent/1.0"), AdminActorFactory.From(context));
    }

    [Fact]
    public void OptionalReasonIsTrimmedAndLimitedToFiveHundredCharacters()
    {
        Assert.Null(AdminAuditReason.NormalizeOptional(null));
        Assert.Null(AdminAuditReason.NormalizeOptional("   "));
        Assert.Equal("原因", AdminAuditReason.NormalizeOptional("  原因 "));
        Assert.Equal(500, AdminAuditReason.NormalizeOptional(new string('理', 500))!.Length);
        var error = Assert.Throws<CollectorStoreException>(() => AdminAuditReason.NormalizeOptional(new string('理', 501)));
        Assert.Equal(("INVALID_REASON", 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public async Task OversizedSummaryIsRejectedBeforeAnyStatement()
    {
        var writer = new AdminAuditWriter(NullLogger<AdminAuditWriter>.Instance);
        var entry = new AdminAuditEntry(new AdminActor(Guid.NewGuid(), null, null), AdminAuditActions.PlanUpdate, AdminAuditTargetTypes.Plan,
            "basic", null, null, null, new Dictionary<string, string> { ["tagline"] = new string('x', AdminAuditWriter.MaxSummaryBytes) });
        await using var connection = new MySqlConnection("Server=127.0.0.1;Port=1;Database=never_connected;User ID=nobody");
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.AppendAsync(connection, null!, entry, default));
        var unknownType = entry with { TargetType = "secret", After = null };
        await Assert.ThrowsAsync<ArgumentException>(() => writer.AppendAsync(connection, null!, unknownType, default));
    }

    [Fact]
    public async Task ControllersPassTheRequestActorAndOptionalReasonToTheStores()
    {
        var user = Guid.NewGuid();
        var context = AdminContext(user);
        var models = new RecordingModels();
        var research = AdminResearch(admin: true);
        var modelController = new ModelVisibilityController(models, research, new ModelVisibilityApiTests.FakeBackfill()) { ControllerContext = new() { HttpContext = context } };
        Assert.IsType<OkObjectResult>((await modelController.Update("doubao", new ModelVisibilityUpdateRequest(false, null, "  停用原因 "), default)).Result);
        Assert.Equal((new AdminActor(user, "198.51.100.4", "AuditTest/1.0"), "  停用原因 "), (models.Actor, models.Reason));

        var channels = new RecordingChannels();
        var channelController = new CollectionChannelsController(channels, research) { ControllerContext = new() { HttpContext = context } };
        Assert.IsType<OkObjectResult>((await channelController.Update("app", new CollectionChannelUpdateRequest(false, null, "关闭原因"), default)).Result);
        Assert.Equal((new AdminActor(user, "198.51.100.4", "AuditTest/1.0"), "关闭原因"), (channels.Actor, channels.Reason));
    }

    [Fact]
    public async Task RevokeWorksWithoutABodyAndSwaggerDocumentsTheAuditContractInChinese()
    {
        var subscriptions = DispatchProxy.Create<ISubscriptionStore, RecordingSubscriptions>();
        var recorder = (RecordingSubscriptions)(object)subscriptions;
        var admin = Guid.NewGuid();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminAuditLogsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminAuditLogsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(subscriptions);
        builder.Services.AddSingleton(AdminResearch(admin: true));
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
        app.Use(async (context, next) =>
        {
            context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(admin, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            await next();
        });
        app.UseSwagger();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AuditHost/2.0");
            var codeId = Guid.NewGuid();

            // No body at all (the pre-072 frontend call) still succeeds.
            using (var response = await client.PostAsync($"/api/v1/admin/plan-codes/{codeId}/revoke", null))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal((codeId, admin, "127.0.0.1", "AuditHost/2.0", (string?)null),
                (recorder.CodeId, recorder.Actor!.UserId, recorder.Actor.ClientIp, recorder.Actor.UserAgent, recorder.Reason));

            using (var response = await client.PostAsync($"/api/v1/admin/plan-codes/{codeId}/revoke",
                       new StringContent("{\"reason\":\"误发\"}", Encoding.UTF8, "application/json")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("误发", recorder.Reason);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var list = paths.GetProperty("/api/v1/admin/audit-logs").GetProperty("get");
            Assert.True(HasChinese(list.GetProperty("summary").GetString()));
            foreach (var name in new[] { "actorUserId", "action", "tenantId", "targetType", "targetId", "from", "to", "cursor", "limit" })
                Assert.True(HasChinese(list.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name)
                    .GetProperty("description").GetString()), $"参数 {name} 缺少中文说明");
            var revoke = paths.GetProperty("/api/v1/admin/plan-codes/{codeId}/revoke").GetProperty("post");
            Assert.True(HasChinese(revoke.GetProperty("summary").GetString()));
            Assert.False(revoke.GetProperty("requestBody").TryGetProperty("required", out var required) && required.GetBoolean());

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var (schema, property) in new[]
            {
                ("AdminAuditLogPage", "items"), ("AdminAuditLogPage", "nextCursor"),
                ("AdminAuditLogView", "id"), ("AdminAuditLogView", "occurredAt"), ("AdminAuditLogView", "actor"),
                ("AdminAuditLogView", "action"), ("AdminAuditLogView", "targetType"), ("AdminAuditLogView", "targetId"),
                ("AdminAuditLogView", "tenantId"), ("AdminAuditLogView", "tenantName"), ("AdminAuditLogView", "reason"),
                ("AdminAuditLogView", "clientIp"), ("AdminAuditLogView", "userAgent"), ("AdminAuditLogView", "before"),
                ("AdminAuditLogView", "after"), ("AdminAuditActorView", "userId"), ("AdminAuditActorView", "displayName"),
                ("AdminAuditActorView", "email"), ("PlanCodeRevokeRequest", "reason"), ("PlanCodeBatchRequest", "reason"),
                ("SubscriptionPlanUpdate", "reason"), ("ModelVisibilityUpdateRequest", "reason"), ("CollectionChannelUpdateRequest", "reason"),
            })
            {
                var properties = schemas.GetProperty(schema).GetProperty("properties");
                Assert.True(properties.TryGetProperty(property, out var description), $"{schema}.{property} 缺失");
                Assert.True(HasChinese(FindDescription(description)), $"{schema}.{property} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    private static DefaultHttpContext AdminContext(Guid user)
    {
        var context = new DefaultHttpContext();
        context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
            new(user, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:198.51.100.4");
        context.Request.Headers.UserAgent = "AuditTest/1.0";
        return context;
    }

    private static IResearchStore AdminResearch(bool admin)
    {
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return research;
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
        internal FakeAuditStore Store { get; } = new();
        internal AdminAuditLogsController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = authenticated ? AdminContext(Guid.NewGuid()) : new DefaultHttpContext();
            Controller = new AdminAuditLogsController(Store, AdminResearch(admin)) { ControllerContext = new() { HttpContext = context } };
        }
    }

    private sealed class FakeAuditStore : IAdminAuditStore
    {
        internal List<AdminAuditLogQuery> Queries { get; } = [];
        internal Exception? Failure { get; set; }

        public Task<AdminAuditLogPage> ListAsync(AdminAuditLogQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            if (Failure is not null) throw Failure;
            return Task.FromResult(new AdminAuditLogPage([], null));
        }
    }

    private sealed class RecordingModels : IModelVisibilityStore
    {
        internal AdminActor? Actor { get; private set; }
        internal string? Reason { get; private set; }
        public Task<ModelVisibilityListView> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModelVisibilityView> SetAsync(string engine, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
            string? reason, CancellationToken cancellationToken = default)
        {
            (Actor, Reason) = (actor, reason);
            var entry = ModelCatalog.TryGet(engine)!;
            return Task.FromResult(new ModelVisibilityView(entry.Engine, entry.DisplayName, entry.Group, entry.Order, enabled, null, null, null, 0));
        }
        public Task<IReadOnlySet<string>> GetDisabledEnginesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingChannels : ICollectionChannelStore
    {
        internal AdminActor? Actor { get; private set; }
        internal string? Reason { get; private set; }
        public Task<CollectionChannelListView> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CollectionChannelView> SetAsync(string channel, bool enabled, DateTimeOffset? expectedUpdatedAt, AdminActor actor,
            string? reason, CancellationToken cancellationToken = default)
        {
            (Actor, Reason) = (actor, reason);
            CollectionChannelRules.TryParseSwitchable(channel, out var parsed);
            return Task.FromResult(new CollectionChannelView(parsed, CollectionChannelRules.DisplayName(parsed),
                CollectionChannelRules.Description(parsed), enabled, null, null, null, 0));
        }
    }

    public class RecordingSubscriptions : DispatchProxy
    {
        internal Guid CodeId { get; private set; }
        internal AdminActor? Actor { get; private set; }
        internal string? Reason { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ISubscriptionStore.RevokeCodeAsync))
                throw new InvalidOperationException($"Unexpected subscription store call: {targetMethod?.Name}");
            (CodeId, Actor, Reason) = ((Guid)args![0]!, (AdminActor)args[1]!, (string?)args[2]);
            return Task.FromResult(new PlanCodeView(CodeId, Guid.NewGuid(), "basic", 3, "NPQR", PlanCodeStatus.Revoked, null, null, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        }
    }
}
