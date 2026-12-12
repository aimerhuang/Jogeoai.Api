using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>
/// 公开榜单后台接口（Trellis 12-12-public-geo-brand-ranking 阶段 3）不连数据库的契约：15 个动作的 401 / 403 先于任何存储调用、
/// 缺少版本号在存储调用之前 400、存储错误码与状态码原样透传（含未迁移 503、版本冲突 409、各校验错误码）、操作人与请求体的传递、
/// 重新采集之后立即发起采集且发起失败不影响接口成功、冻结豁免、Swagger 中文说明与状态码。存储与采集都用替身。
/// </summary>
public sealed class AdminPublicRankingsApiTests
{
    private const string ClientIp = "198.51.100.9";
    private const string UserAgent = "AdminPublicRankingsTest/1.0";

    private static readonly Guid Ranking = Guid.NewGuid();
    private static readonly Guid Brand = Guid.NewGuid();
    private static readonly Guid Question = Guid.NewGuid();
    private static readonly Guid EditionId = Guid.NewGuid();

    /// <summary>每个动作一次调用（请求体都合法）；用于权限与错误码的逐个断言。</summary>
    private static IEnumerable<(string Name, Func<AdminPublicRankingsController, Task<IActionResult>> Call)> AllActions()
    {
        yield return ("List", async c => (await c.List(default)).Result!);
        yield return ("Get", c => c.Get(Ranking, default));
        yield return ("SetStatus", async c => (await c.SetStatus(Ranking, new("active", 3), default)).Result!);
        yield return ("CreateBrand", async c => (await c.CreateBrand(Ranking, new("小米", ["红米"], 3), default)).Result!);
        yield return ("UpdateBrand", async c => (await c.UpdateBrand(Ranking, Brand, new(null, ["Redmi"], null, 2), default)).Result!);
        yield return ("SetExclusions", async c => (await c.SetExclusions(Ranking, new(["王者荣耀"], 3), default)).Result!);
        yield return ("CreateQuestion", async c => (await c.CreateQuestion(Ranking, new("哪款手机拍照好", "拍照", true, 3), default)).Result!);
        yield return ("UpdateQuestion", async c => (await c.UpdateQuestion(Ranking, Question, new(null, "影像", null, null, 2), default)).Result!);
        yield return ("ListEditions", async c => (await c.ListEditions(Ranking, default)).Result!);
        yield return ("GetEdition", c => c.GetEdition(EditionId, default));
        yield return ("ListMentions", async c => (await c.ListMentions(EditionId, Brand, 0, 10, default)).Result!);
        yield return ("Recompute", async c => (await c.Recompute(EditionId, new(4), default)).Result!);
        yield return ("Publish", async c => (await c.Publish(EditionId, new(4), default)).Result!);
        yield return ("Withdraw", async c => (await c.Withdraw(EditionId, new(4, "数据有误"), default)).Result!);
        yield return ("Recollect", async c => (await c.Recollect(EditionId, new(4), default)).Result!);
        yield return ("Discard", async c => (await c.Discard(EditionId, new(4), default)).Result!);
    }

    private static readonly string[] StoreMethods =
    [
        nameof(IPublicRankingAdminStore.ListAsync), nameof(IPublicRankingAdminStore.GetAsync), nameof(IPublicRankingAdminStore.ListEditionsAsync),
        nameof(IPublicRankingAdminStore.GetEditionAsync), nameof(IPublicRankingAdminStore.SetStatusAsync),
        nameof(IPublicRankingAdminStore.CreateBrandAsync), nameof(IPublicRankingAdminStore.UpdateBrandAsync),
        nameof(IPublicRankingAdminStore.SetExclusionsAsync), nameof(IPublicRankingAdminStore.CreateQuestionAsync),
        nameof(IPublicRankingAdminStore.UpdateQuestionAsync), nameof(IPublicRankingAdminStore.RecomputeAsync),
        nameof(IPublicRankingAdminStore.PublishAsync), nameof(IPublicRankingAdminStore.WithdrawAsync),
        nameof(IPublicRankingAdminStore.RecollectAsync), nameof(IPublicRankingAdminStore.DiscardAsync),
    ];

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryActionRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        foreach (var (name, call) in AllActions())
            AssertError(await call(f.Controller), status, code, name);
        // 请求体缺失也一样先拒绝权限。
        AssertError((await f.Controller.SetStatus(Ranking, null!, default)).Result!, status, code, "SetStatus(null)");
        Assert.Empty(f.StoreCalls.Calls);
        Assert.Empty(f.CollectorCalls.Calls);
    }

    [Theory]
    [InlineData(PublicRankingErrorCodes.SchemaNotMigrated, 503)]
    [InlineData(PublicRankingErrorCodes.VersionConflict, 409)]
    [InlineData(PublicRankingErrorCodes.TermConflict, 409)]
    [InlineData(PublicRankingErrorCodes.QuestionDuplicate, 409)]
    [InlineData(PublicRankingErrorCodes.QuestionLimit, 409)]
    [InlineData(PublicRankingErrorCodes.NotReady, 409)]
    [InlineData(PublicRankingErrorCodes.SampleInsufficient, 409)]
    [InlineData(PublicRankingErrorCodes.ContactMissing, 409)]
    [InlineData(PublicRankingErrorCodes.InvalidState, 409)]
    [InlineData(PublicRankingErrorCodes.ExampleLimit, 400)]
    [InlineData(PublicRankingErrorCodes.InvalidInput, 400)]
    [InlineData("INVALID_REASON", 400)]
    [InlineData("RESOURCE_NOT_FOUND", 404)]
    public async Task StoreErrorsKeepTheirStableCodeAndStatus(string code, int status)
    {
        var f = new Fixture();
        object Fail(object?[] _) => throw new CollectorStoreException(code, "失败原因", status);
        foreach (var method in StoreMethods) f.StoreCalls.Handlers[method] = Fail;
        f.CollectorCalls.Handlers[nameof(IPublicRankingCollector.GetMentionsAsync)] = Fail;

        foreach (var (name, call) in AllActions())
        {
            var result = await call(f.Controller);
            AssertError(result, status, code, name);
            Assert.Equal("失败原因", ErrorBody(result).GetProperty("message").GetString());
        }
        // 重新采集被存储层拒绝时不发起采集。
        Assert.Equal(0, f.CollectorCalls.Count(nameof(IPublicRankingCollector.StartCollectionAsync)));
    }

    [Fact]
    public async Task WritesWithoutExpectedVersionAreRejectedBeforeAnyStoreCall()
    {
        var f = new Fixture();
        var calls = new (string Name, Func<Task<IActionResult>> Call)[]
        {
            ("SetStatus", async () => (await f.Controller.SetStatus(Ranking, new("active", null), default)).Result!),
            ("SetStatus(null)", async () => (await f.Controller.SetStatus(Ranking, null!, default)).Result!),
            ("CreateBrand", async () => (await f.Controller.CreateBrand(Ranking, new("小米", null, null), default)).Result!),
            ("UpdateBrand", async () => (await f.Controller.UpdateBrand(Ranking, Brand, null!, default)).Result!),
            ("SetExclusions", async () => (await f.Controller.SetExclusions(Ranking, new([], null), default)).Result!),
            ("CreateQuestion", async () => (await f.Controller.CreateQuestion(Ranking, new("问题", "分类", null, null), default)).Result!),
            ("UpdateQuestion", async () => (await f.Controller.UpdateQuestion(Ranking, Question, new(null, null, true, null, null), default)).Result!),
            ("Recompute", async () => (await f.Controller.Recompute(EditionId, new(null), default)).Result!),
            ("Publish", async () => (await f.Controller.Publish(EditionId, null!, default)).Result!),
            ("Withdraw", async () => (await f.Controller.Withdraw(EditionId, new(null, "原因"), default)).Result!),
            ("Recollect", async () => (await f.Controller.Recollect(EditionId, new(null), default)).Result!),
            ("Discard", async () => (await f.Controller.Discard(EditionId, new(null), default)).Result!),
        };
        foreach (var (name, call) in calls) AssertError(await call(), 400, PublicRankingErrorCodes.InvalidInput, name);
        Assert.Empty(f.StoreCalls.Calls);
        Assert.Empty(f.CollectorCalls.Calls);
    }

    [Fact]
    public async Task MissingRankingOrEditionAnswers404()
    {
        var f = new Fixture();
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.GetAsync)] = _ => Task.FromResult<PublicRankingConfiguration?>(null);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.GetEditionAsync)] = _ => Task.FromResult<PublicRankingEdition?>(null);
        AssertError(await f.Controller.Get(Ranking, default), 404, "RESOURCE_NOT_FOUND", "Get");
        AssertError(await f.Controller.GetEdition(EditionId, default), 404, "RESOURCE_NOT_FOUND", "GetEdition");
    }

    [Fact]
    public async Task AdministratorCallsPassTheActorAndTheRequestToTheStore()
    {
        var f = new Fixture();
        var config = Configuration();
        var edition = Edition(PublicRankingEditionStatuses.Ready, 5);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.ListAsync)] = _ => Task.FromResult<IReadOnlyList<PublicRankingListItem>>(
            [new(Ranking, "smartphone", "榜单", "智能手机", "draft", 3, 0, 0, null, null, null)]);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.GetAsync)] = _ => Task.FromResult<PublicRankingConfiguration?>(config);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.ListEditionsAsync)] =
            _ => Task.FromResult<IReadOnlyList<PublicRankingEditionListItem>>([]);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.GetEditionAsync)] = _ => Task.FromResult<PublicRankingEdition?>(edition);
        foreach (var method in new[]
                 {
                     nameof(IPublicRankingAdminStore.SetStatusAsync), nameof(IPublicRankingAdminStore.CreateBrandAsync),
                     nameof(IPublicRankingAdminStore.UpdateBrandAsync), nameof(IPublicRankingAdminStore.SetExclusionsAsync),
                     nameof(IPublicRankingAdminStore.CreateQuestionAsync), nameof(IPublicRankingAdminStore.UpdateQuestionAsync),
                 })
            f.StoreCalls.Handlers[method] = _ => Task.FromResult(config);
        foreach (var method in new[]
                 {
                     nameof(IPublicRankingAdminStore.RecomputeAsync), nameof(IPublicRankingAdminStore.PublishAsync),
                     nameof(IPublicRankingAdminStore.WithdrawAsync), nameof(IPublicRankingAdminStore.DiscardAsync),
                 })
            f.StoreCalls.Handlers[method] = _ => Task.FromResult(edition);
        f.CollectorCalls.Handlers[nameof(IPublicRankingCollector.GetMentionsAsync)] =
            args => Task.FromResult(new PublicRankingMentionPage([], 0, (int)args[2]!, (int)args[3]!));
        var actor = new AdminActor(f.AdminId, ClientIp, UserAgent);

        var list = Assert.IsType<OkObjectResult>((await f.Controller.List(default)).Result);
        Assert.Equal("smartphone", Assert.Single(Assert.IsType<PublicRankingListView>(list.Value).Items).Slug);
        Assert.Same(config, Assert.IsType<ObjectResult>(await f.Controller.Get(Ranking, default)).Value);
        Assert.Empty(Assert.IsType<PublicRankingEditionListView>(Assert.IsType<OkObjectResult>((await f.Controller.ListEditions(Ranking, default)).Result).Value).Items);
        Assert.Same(edition, Assert.IsType<ObjectResult>(await f.Controller.GetEdition(EditionId, default)).Value);

        Assert.IsType<OkObjectResult>((await f.Controller.SetStatus(Ranking, new("paused", 3), default)).Result);
        Assert.Equal((Ranking, "paused", 3, actor), Tuple4(f, nameof(IPublicRankingAdminStore.SetStatusAsync)));

        Assert.IsType<OkObjectResult>((await f.Controller.CreateBrand(Ranking, new(" 小米 ", ["红米", "Redmi"], 3), default)).Result);
        var create = Args(f.StoreCalls, nameof(IPublicRankingAdminStore.CreateBrandAsync));
        Assert.Equal((Ranking, " 小米 ", 3, actor), ((Guid)create[0]!, ((PublicRankingBrandCreate)create[1]!).DisplayName, (int)create[2]!, (AdminActor)create[3]!));
        Assert.Equal(["红米", "Redmi"], ((PublicRankingBrandCreate)create[1]!).Aliases!);

        Assert.IsType<OkObjectResult>((await f.Controller.UpdateBrand(Ranking, Brand, new(null, null, "removed", 2), default)).Result);
        var update = Args(f.StoreCalls, nameof(IPublicRankingAdminStore.UpdateBrandAsync));
        Assert.Equal((Ranking, Brand, new PublicRankingBrandUpdate(null, null, "removed"), 2, actor),
            ((Guid)update[0]!, (Guid)update[1]!, (PublicRankingBrandUpdate)update[2]!, (int)update[3]!, (AdminActor)update[4]!));

        // 排除词为空（null）时按清空处理。
        Assert.IsType<OkObjectResult>((await f.Controller.SetExclusions(Ranking, new(null, 3), default)).Result);
        Assert.Empty((IReadOnlyList<string>)Args(f.StoreCalls, nameof(IPublicRankingAdminStore.SetExclusionsAsync))[1]!);

        // 示例标记不传为否。
        Assert.IsType<OkObjectResult>((await f.Controller.CreateQuestion(Ranking, new("哪款手机续航好", "续航", null, 3), default)).Result);
        Assert.Equal(new PublicRankingQuestionCreate("哪款手机续航好", "续航", false),
            Args(f.StoreCalls, nameof(IPublicRankingAdminStore.CreateQuestionAsync))[1]);
        Assert.IsType<OkObjectResult>((await f.Controller.UpdateQuestion(Ranking, Question, new("新文本", null, true, "disabled", 2), default)).Result);
        var question = Args(f.StoreCalls, nameof(IPublicRankingAdminStore.UpdateQuestionAsync));
        Assert.Equal((Question, new PublicRankingQuestionUpdate("新文本", null, true, "disabled"), 2),
            ((Guid)question[1]!, (PublicRankingQuestionUpdate)question[2]!, (int)question[3]!));

        // 只有发布、下线会改变公开页面，清缓存；重新计算、放弃不清。
        Assert.IsType<OkObjectResult>((await f.Controller.Recompute(EditionId, new(5), default)).Result);
        Assert.Equal(0, f.Published.Invalidations);
        Assert.IsType<OkObjectResult>((await f.Controller.Publish(EditionId, new(5), default)).Result);
        Assert.Equal(1, f.Published.Invalidations);
        Assert.IsType<OkObjectResult>((await f.Controller.Discard(EditionId, new(5), default)).Result);
        Assert.Equal(1, f.Published.Invalidations);
        foreach (var method in new[]
                 {
                     nameof(IPublicRankingAdminStore.RecomputeAsync), nameof(IPublicRankingAdminStore.PublishAsync),
                     nameof(IPublicRankingAdminStore.DiscardAsync),
                 })
        {
            var args = Args(f.StoreCalls, method);
            Assert.Equal((EditionId, 5, actor), ((Guid)args[0]!, (int)args[1]!, (AdminActor)args[2]!));
        }
        Assert.IsType<OkObjectResult>((await f.Controller.Withdraw(EditionId, new(5, " 数据有误 "), default)).Result);
        Assert.Equal(2, f.Published.Invalidations);
        var withdraw = Args(f.StoreCalls, nameof(IPublicRankingAdminStore.WithdrawAsync));
        Assert.Equal((EditionId, 5, " 数据有误 ", actor), ((Guid)withdraw[0]!, (int)withdraw[1]!, (string?)withdraw[2], (AdminActor)withdraw[3]!));

        // 命中片段：默认第一页 20 条。
        Assert.IsType<OkObjectResult>((await f.Controller.ListMentions(EditionId, Brand, null, null, default)).Result);
        var mentions = Args(f.CollectorCalls, nameof(IPublicRankingCollector.GetMentionsAsync));
        Assert.Equal((EditionId, Brand, 0, 20), ((Guid)mentions[0]!, (Guid)mentions[1]!, (int)mentions[2]!, (int)mentions[3]!));
        Assert.Equal(0, f.CollectorCalls.Count(nameof(IPublicRankingCollector.StartCollectionAsync)));
    }

    [Fact]
    public async Task RecollectStartsTheNewRunRightAwayAndReturnsTheLatestState()
    {
        var f = new Fixture();
        var reset = Edition(PublicRankingEditionStatuses.Collecting, 6);
        var started = reset with { RunId = Guid.NewGuid(), PlannedChecks = 300, RowVersion = 7 };
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.RecollectAsync)] = _ => Task.FromResult(reset);
        f.CollectorCalls.Handlers[nameof(IPublicRankingCollector.StartCollectionAsync)] = _ => Task.FromResult<PublicRankingEdition?>(started);

        var ok = Assert.IsType<OkObjectResult>((await f.Controller.Recollect(EditionId, new(5), default)).Result);
        Assert.Same(started, ok.Value);
        var recollect = Args(f.StoreCalls, nameof(IPublicRankingAdminStore.RecollectAsync));
        Assert.Equal((EditionId, 5, new AdminActor(f.AdminId, ClientIp, UserAgent)),
            ((Guid)recollect[0]!, (int)recollect[1]!, (AdminActor)recollect[2]!));
        // 先改回采集中，再为同一期发起采集。
        Assert.Equal([nameof(IPublicRankingAdminStore.RecollectAsync)], f.StoreCalls.Calls.Select(c => c.Method));
        Assert.Equal(reset.Id, (Guid)Assert.Single(f.CollectorCalls.Calls).Args[0]!);

        // 建不了采集时采集器把这一期记为 failed 并返回它：接口照常 200，返回 failed。
        var failed = reset with { Status = PublicRankingEditionStatuses.Failed, FailureCode = "CREDIT_INSUFFICIENT", RowVersion = 7 };
        f.CollectorCalls.Handlers[nameof(IPublicRankingCollector.StartCollectionAsync)] = _ => Task.FromResult<PublicRankingEdition?>(failed);
        Assert.Same(failed, Assert.IsType<OkObjectResult>((await f.Controller.Recollect(EditionId, new(5), default)).Result).Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecollectSucceedsEvenWhenStartingTheRunThrows(bool businessError)
    {
        var f = new Fixture();
        var reset = Edition(PublicRankingEditionStatuses.Collecting, 6);
        f.StoreCalls.Handlers[nameof(IPublicRankingAdminStore.RecollectAsync)] = _ => Task.FromResult(reset);
        f.CollectorCalls.Handlers[nameof(IPublicRankingCollector.StartCollectionAsync)] = _ => businessError
            ? throw new CollectorStoreException(PublicRankingErrorCodes.SchemaNotMigrated, "未迁移", 503)
            : throw new InvalidOperationException("数据库连接中断");

        var ok = Assert.IsType<OkObjectResult>((await f.Controller.Recollect(EditionId, new(5), default)).Result);
        // 返回存储层改回采集中之后的这一期；Worker 下一轮补发。
        Assert.Same(reset, ok.Value);
        Assert.Equal(1, f.CollectorCalls.Count(nameof(IPublicRankingCollector.StartCollectionAsync)));
    }

    [Fact]
    public void WritesAreExemptFromTheFreezeGateAsSystemAdministratorActions()
    {
        Assert.Equal(TenantFreezeExemption.SystemAdministrator,
            typeof(AdminPublicRankingsController).GetCustomAttribute<TenantFreezeExemptAttribute>()?.Reason);
        var actions = typeof(AdminPublicRankingsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(16, actions.Length);
        Assert.Equal(5, actions.Count(action => action.GetCustomAttribute<HttpGetAttribute>() is not null));
    }

    [Fact]
    public async Task SwaggerDocumentsEveryRouteInChineseAndTheRealPipelineBindsBodiesAndRoutes()
    {
        var (store, storeCalls) = McpStoreProxy.Create<IPublicRankingAdminStore>();
        var (collector, collectorCalls) = McpStoreProxy.Create<IPublicRankingCollector>();
        var config = Configuration();
        storeCalls.Handlers[nameof(IPublicRankingAdminStore.SetStatusAsync)] = _ => Task.FromResult(config);
        storeCalls.Handlers[nameof(IPublicRankingAdminStore.UpdateQuestionAsync)] = _ => Task.FromResult(config);
        storeCalls.Handlers[nameof(IPublicRankingAdminStore.WithdrawAsync)] =
            _ => throw new CollectorStoreException(PublicRankingErrorCodes.VersionConflict, "这一期已被其他管理员修改，请刷新后重试。", 409);
        storeCalls.Handlers[nameof(IPublicRankingAdminStore.ListAsync)] =
            _ => throw new CollectorStoreException(PublicRankingErrorCodes.SchemaNotMigrated, "公开榜单的数据表尚未创建（迁移 076 未执行）。", 503);
        var admin = Guid.NewGuid();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AdminPublicRankingsController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminPublicRankingsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(collector);
        builder.Services.AddSingleton<IPublicRankingPublishedReader>(new FakePublishedReader());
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
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AdminPublicRankingsHost/1.0");
            var actor = new AdminActor(admin, "127.0.0.1", "AdminPublicRankingsHost/1.0");

            // 真实管线把 JSON 请求体绑定到请求并把操作人传给存储。
            using (var response = await client.PutAsync($"/api/v1/admin/public-rankings/{Ranking}/status", Json("{\"status\":\"active\",\"expectedVersion\":7}")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var status = storeCalls.Calls.Last(call => call.Method == nameof(IPublicRankingAdminStore.SetStatusAsync)).Args;
            Assert.Equal((Ranking, "active", 7, actor), ((Guid)status[0]!, (string)status[1]!, (int)status[2]!, (AdminActor)status[3]!));
            using (var response = await client.PatchAsync($"/api/v1/admin/public-rankings/{Ranking}/questions/{Question}",
                       Json("{\"isExample\":false,\"expectedVersion\":2}")))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new PublicRankingQuestionUpdate(null, null, false, null),
                storeCalls.Calls.Last(call => call.Method == nameof(IPublicRankingAdminStore.UpdateQuestionAsync)).Args[2]);

            // 版本冲突与未迁移按统一错误结构返回。
            using (var response = await client.PostAsync($"/api/v1/admin/public-rankings/editions/{EditionId}/withdraw",
                       Json("{\"expectedVersion\":1,\"reason\":\"数据有误\"}")))
                await AssertHttpErrorAsync(response, HttpStatusCode.Conflict, PublicRankingErrorCodes.VersionConflict);
            using (var response = await client.GetAsync("/api/v1/admin/public-rankings"))
                await AssertHttpErrorAsync(response, HttpStatusCode.ServiceUnavailable, PublicRankingErrorCodes.SchemaNotMigrated);
            // 缺少版本号：400，不调用存储。
            var before = storeCalls.Calls.Count;
            using (var response = await client.PostAsync($"/api/v1/admin/public-rankings/editions/{EditionId}/publish", Json("{}")))
                await AssertHttpErrorAsync(response, HttpStatusCode.BadRequest, PublicRankingErrorCodes.InvalidInput);
            // 非 GUID 的路由值被路由约束挡住，查询参数类型不对由绑定返回 400；都不调用存储。
            using (var response = await client.GetAsync("/api/v1/admin/public-rankings/not-a-guid"))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await client.GetAsync($"/api/v1/admin/public-rankings/editions/{EditionId}/brands/{Brand}/mentions?limit=ten"))
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(before, storeCalls.Calls.Count);
            Assert.Empty(collectorCalls.Calls);

            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            const string prefix = "/api/v1/admin/public-rankings";
            int[] read = [200, 401, 403, 404, 503];
            int[] write = [200, 400, 401, 403, 404, 409, 503];
            var operations = new (string Path, string Method, string[] Parameters, int[] Responses)[]
            {
                (prefix, "get", [], [200, 401, 403, 503]),
                (prefix + "/{rankingId}", "get", ["rankingId"], read),
                (prefix + "/{rankingId}/status", "put", ["rankingId"], write),
                (prefix + "/{rankingId}/brands", "post", ["rankingId"], write),
                (prefix + "/{rankingId}/brands/{brandId}", "patch", ["rankingId", "brandId"], write),
                (prefix + "/{rankingId}/exclusions", "put", ["rankingId"], write),
                (prefix + "/{rankingId}/questions", "post", ["rankingId"], write),
                (prefix + "/{rankingId}/questions/{questionId}", "patch", ["rankingId", "questionId"], write),
                (prefix + "/{rankingId}/editions", "get", ["rankingId"], read),
                (prefix + "/editions/{editionId}", "get", ["editionId"], read),
                (prefix + "/editions/{editionId}/brands/{brandId}/mentions", "get", ["editionId", "brandId", "offset", "limit"],
                    [200, 400, 401, 403, 404, 503]),
                (prefix + "/editions/{editionId}/recompute", "post", ["editionId"], write),
                (prefix + "/editions/{editionId}/publish", "post", ["editionId"], write),
                (prefix + "/editions/{editionId}/withdraw", "post", ["editionId"], write),
                (prefix + "/editions/{editionId}/recollect", "post", ["editionId"], write),
                (prefix + "/editions/{editionId}/discard", "post", ["editionId"], write),
            };
            Assert.Equal(operations.Length, paths.EnumerateObject().Where(p => p.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Sum(p => p.Value.EnumerateObject().Count()));
            foreach (var (path, method, parameters, responses) in operations)
            {
                Assert.True(paths.TryGetProperty(path, out var item), $"Swagger 缺少 {path}");
                Assert.True(item.TryGetProperty(method, out var operation), $"Swagger 缺少 {method} {path}");
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), $"{method} {path} 缺少中文摘要");
                var documentedParameters = operation.TryGetProperty("parameters", out var list) ? list.EnumerateArray().ToArray() : [];
                Assert.Equal(parameters.Order(), documentedParameters.Select(p => p.GetProperty("name").GetString()!).Order());
                foreach (var parameter in documentedParameters)
                    Assert.True(AdminUsersApiTests.HasChinese(parameter.GetProperty("description").GetString()),
                        $"{method} {path} 参数 {parameter.GetProperty("name").GetString()} 缺少中文说明");
                var documented = operation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).Order().ToArray();
                Assert.Equal(responses, documented);
                if (operation.TryGetProperty("requestBody", out var body))
                    Assert.True(AdminUsersApiTests.HasChinese(body.GetProperty("description").GetString()), $"{method} {path} 请求体缺少中文说明");
                else
                    Assert.Equal("get", method);
            }

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            var dtos = new[]
            {
                typeof(PublicRankingListView), typeof(PublicRankingListItem), typeof(PublicRankingConfiguration), typeof(PublicRanking),
                typeof(PublicRankingBrandView), typeof(PublicRankingQuestion), typeof(PublicRankingEditionListView),
                typeof(PublicRankingEditionListItem), typeof(PublicRankingEdition), typeof(PublicRankingResult), typeof(PublicRankingScope),
                typeof(PublicRankingRow), typeof(PublicRankingRatio), typeof(PublicRankingAverage), typeof(PublicRankingCategoryCount),
                typeof(PublicRankingResultBrand), typeof(PublicRankingQuality), typeof(PublicRankingErrorCount), typeof(PublicRankingRankShift),
                typeof(PublicRankingMentionPage), typeof(PublicRankingMentionSnippet), typeof(PublicRankingStatusRequest),
                typeof(PublicRankingBrandCreateRequest), typeof(PublicRankingBrandUpdateRequest), typeof(PublicRankingExclusionsRequest),
                typeof(PublicRankingQuestionCreateRequest), typeof(PublicRankingQuestionUpdateRequest), typeof(PublicRankingEditionActionRequest),
                typeof(PublicRankingWithdrawRequest),
            };
            foreach (var dto in dtos)
            {
                Assert.True(schemas.TryGetProperty(dto.Name, out var schema), $"Swagger 缺少 {dto.Name}");
                Assert.True(AdminUsersApiTests.HasChinese(schema.GetProperty("description").GetString()), $"{dto.Name} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                // 记录的每个位置参数都在 schema 里（JsonIgnore 的派生值除外），并且都有中文说明。
                var expected = dto.GetProperties().Where(p => p.Name != "EqualityContract" && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
                    .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
                Assert.Equal(expected, properties.Select(p => p.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(AdminUsersApiTests.HasChinese(AdminUsersApiTests.FindDescription(property.Value)), $"{dto.Name}.{property.Name} 缺少中文说明");
            }
        }
        finally { await app.StopAsync(); }
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task AssertHttpErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"期望 {(int)status}，实际 {(int)response.StatusCode}：{text}");
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private static PublicRankingConfiguration Configuration()
        => new(new PublicRanking(Ranking, "smartphone", "智能手机品牌 AI 提及榜", "智能手机", "", Guid.NewGuid(), ["doubao_api"], "draft", 3,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), [], [], [], null);

    private static PublicRankingEdition Edition(string status, int version)
        => new(EditionId, Ranking, new DateOnly(2027, 1, 4), status, 2, null, null, null, null, null, null, null, null, null, null, null, null,
            null, null, null, version, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static (Guid, string, int, AdminActor) Tuple4(Fixture f, string method)
    {
        var args = Args(f.StoreCalls, method);
        return ((Guid)args[0]!, (string)args[1]!, (int)args[2]!, (AdminActor)args[3]!);
    }

    private static object?[] Args(McpStoreProxy proxy, string method) => proxy.Calls.Last(call => call.Method == method).Args;

    private static IResearchStore AdminResearch(bool admin)
    {
        var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
        ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
        return research;
    }

    private static JsonElement ErrorBody(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value).GetProperty("error");

    private static void AssertError(IActionResult result, int status, string code, string action)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.True(objectResult.StatusCode == status, $"{action}：期望 {status}，实际 {objectResult.StatusCode}");
        Assert.Equal(code, ErrorBody(result).GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
            {
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(AdminId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
                context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:" + ClientIp);
                context.Request.Headers.UserAgent = UserAgent;
            }
            var (store, storeProxy) = McpStoreProxy.Create<IPublicRankingAdminStore>();
            var (collector, collectorProxy) = McpStoreProxy.Create<IPublicRankingCollector>();
            StoreCalls = storeProxy;
            CollectorCalls = collectorProxy;
            Controller = new AdminPublicRankingsController(store, collector, AdminResearch(admin), Published,
                NullLogger<AdminPublicRankingsController>.Instance) { ControllerContext = new() { HttpContext = context } };
        }

        internal Guid AdminId { get; } = Guid.NewGuid();
        internal FakePublishedReader Published { get; } = new();
        internal McpStoreProxy StoreCalls { get; }
        internal McpStoreProxy CollectorCalls { get; }
        internal AdminPublicRankingsController Controller { get; }
    }
}
