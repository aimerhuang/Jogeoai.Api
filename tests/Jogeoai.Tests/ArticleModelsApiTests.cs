using System.Reflection;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Tests;

/// <summary>文章写作模型管理接口：系统管理员校验先于任何存储调用；状态码与稳定错误码；操作人取自会话（替身存储，不连数据库）。</summary>
public sealed class ArticleModelsApiTests
{
    private static ArticleModelWrite Write() => new("备用模型", "https://llm.test/v1/chat/completions", "backup-model", "sk-backup-123456", 20);

    [Theory]
    [InlineData(false, 401, "AUTHENTICATION_REQUIRED")]
    [InlineData(true, 403, "ADMIN_REQUIRED")]
    public async Task EveryEndpointRequiresASystemAdministratorBeforeAnyStoreCall(bool authenticated, int status, string code)
    {
        var f = new Fixture(authenticated, admin: false);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Create(Write(), default)).Result!, status, code);
        AssertError((await f.Controller.Create(null, default)).Result!, status, code);
        AssertError((await f.Controller.Update(Guid.NewGuid(), Write(), default)).Result!, status, code);
        AssertError(await f.Controller.Delete(Guid.NewGuid(), default), status, code);
        Assert.Empty(f.Store.Calls);
    }

    [Fact]
    public async Task AdministratorCrudUsesTheExpectedStatusCodesAndSessionActor()
    {
        var f = new Fixture();
        Assert.IsType<OkObjectResult>((await f.Controller.List(default)).Result);
        var created = Assert.IsType<ObjectResult>((await f.Controller.Create(Write(), default)).Result);
        Assert.Equal(201, created.StatusCode);
        Assert.IsType<ArticleModelView>(created.Value);
        var id = Guid.NewGuid();
        Assert.IsType<OkObjectResult>((await f.Controller.Update(id, Write() with { Credential = null }, default)).Result);
        Assert.IsType<NoContentResult>(await f.Controller.Delete(id, default));
        Assert.Equal(["ListAsync", "CreateAsync", "UpdateAsync", "DeleteAsync"], f.Store.Calls);
        Assert.Equal([f.UserId, f.UserId], f.Store.Actors);

        AssertError((await f.Controller.Create(null, default)).Result!, 400, ArticleModelRules.InvalidCode);
        AssertError((await f.Controller.Update(id, null, default)).Result!, 400, ArticleModelRules.InvalidCode);
        Assert.Equal(4, f.Store.Calls.Count);
    }

    [Theory]
    [InlineData(ArticleModelRules.InvalidCode, 400)]
    [InlineData(ArticleModelRules.NotFoundCode, 404)]
    [InlineData(ArticleModelRules.NameExistsCode, 409)]
    [InlineData(ArticleModelRules.LimitReachedCode, 409)]
    [InlineData(ArticleModelRules.SchemaNotMigratedCode, 503)]
    public async Task StoreErrorsKeepTheirStableCode(string code, int status)
    {
        var f = new Fixture();
        f.Store.Failure = new CollectorStoreException(code, "失败", status);
        AssertError((await f.Controller.List(default)).Result!, status, code);
        AssertError((await f.Controller.Create(Write(), default)).Result!, status, code);
        AssertError((await f.Controller.Update(Guid.NewGuid(), Write(), default)).Result!, status, code);
        AssertError(await f.Controller.Delete(Guid.NewGuid(), default), status, code);
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private static void AssertError(ActionResult result, int status, string code) => AssertError((IActionResult)result, status, code);

    private sealed class Fixture
    {
        internal FakeStore Store { get; } = new();
        internal Guid UserId { get; } = Guid.NewGuid();
        internal ArticleModelsController Controller { get; }

        internal Fixture(bool authenticated = true, bool admin = true)
        {
            var context = new DefaultHttpContext();
            if (authenticated)
                context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                    new(UserId, "admin@example.test", "Admin", "active", []), Guid.NewGuid(), "session");
            var research = DispatchProxy.Create<IResearchStore, AdminProxy>();
            ((AdminProxy)(object)research).Admin = admin;
            Controller = new ArticleModelsController(Store, research) { ControllerContext = new() { HttpContext = context } };
        }
    }

    private sealed class FakeStore : IArticleModelStore
    {
        internal List<string> Calls { get; } = [];
        internal List<Guid> Actors { get; } = [];
        internal Exception? Failure { get; set; }

        public Task<IReadOnlyList<ArticleModelView>> ListAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(ListAsync));
            if (Failure is not null) throw Failure;
            return Task.FromResult<IReadOnlyList<ArticleModelView>>([View(Guid.NewGuid())]);
        }

        public Task<ArticleModelView> CreateAsync(ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(CreateAsync));
            if (Failure is not null) throw Failure;
            Actors.Add(actor);
            return Task.FromResult(View(Guid.NewGuid()));
        }

        public Task<ArticleModelView> UpdateAsync(Guid id, ArticleModelWrite write, Guid actor, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(UpdateAsync));
            if (Failure is not null) throw Failure;
            Actors.Add(actor);
            return Task.FromResult(View(id));
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Calls.Add(nameof(DeleteAsync));
            if (Failure is not null) throw Failure;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ArticleModelConfiguration>> ListUsableAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The admin API never reads credentials.");

        private static ArticleModelView View(Guid id)
            => new(id, "备用模型", "https://llm.test/v1/chat/completions", "backup-model", "****3456", true, 20, true, false, 300, DateTimeOffset.UtcNow);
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
