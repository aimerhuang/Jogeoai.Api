using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Jogeoai.Tests;

/// <summary>
/// 信源清单与信源导入接口：viewer 可读清单（canEdit=false）、导入四个接口 403 CONTENT_FORBIDDEN 且 Store 零调用；确认必须带 Idempotency-Key；
/// 写入者原样转发；模板与 Excel 解析在 Controller 内完成。直接构造 Controller，不连数据库。
/// </summary>
public sealed class SourceManagementApiTests
{
    private static readonly SourceListPage EmptyPage = new([], new(0, 0, 0), 0, 0, null);

    public static TheoryData<string> ImportActions => new() { "preview", "confirm", "template", "parse-excel" };

    [Theory]
    [InlineData("viewer", false)]
    [InlineData("member", true)]
    [InlineData("admin", true)]
    [InlineData("owner", true)]
    public async Task EveryMemberReadsTheListAndOnlyWritersCanEdit(string role, bool canEdit)
    {
        var fixture = new Fixture(role);
        fixture.Content.Handlers[nameof(IContentStore.ListSourcesAsync)] = _ => Task.FromResult(EmptyPage);
        var controller = fixture.Sources();
        var result = Assert.IsType<OkObjectResult>(await controller.List(fixture.Site, "知乎", true, "chatgpt", 30, "owned",
            "published_import", "citation_desc", "c1", 50, "all", CancellationToken.None));
        Assert.Same(EmptyPage, result.Value);
        Assert.Equal(new object?[]
        {
            fixture.Tenant, fixture.Site,
            new SourceListFilter("知乎", true, "chatgpt", 30, "owned", "published_import", "citation_desc", "c1", 50, "all"),
            canEdit, CancellationToken.None
        }, Assert.Single(fixture.Content.Calls).Args);
    }

    [Fact]
    public async Task ForeignTenantHeaderIsRejectedBeforeTheList()
    {
        var fixture = new Fixture("member");
        fixture.Context.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();
        AssertError(await fixture.Sources().List(fixture.Site), StatusCodes.Status403Forbidden, "TENANT_FORBIDDEN");
        Assert.Empty(fixture.Content.Calls);
    }

    [Theory]
    [MemberData(nameof(ImportActions))]
    public async Task ViewerCannotUseAnyImportEndpoint(string action)
    {
        var fixture = new Fixture("viewer");
        fixture.Context.Request.Headers["Idempotency-Key"] = "key-1";
        AssertError(await fixture.InvokeImportAsync(action), StatusCodes.Status403Forbidden, "CONTENT_FORBIDDEN");
        Assert.Empty(fixture.Content.Calls);
    }

    [Fact]
    public async Task ConfirmRequiresAnIdempotencyKeyBeforeTheStore()
    {
        var fixture = new Fixture("member");
        AssertError(await fixture.InvokeImportAsync("confirm"), StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED");
        fixture.Context.Request.Headers["Idempotency-Key"] = "   ";
        AssertError(await fixture.InvokeImportAsync("confirm"), StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED");
        Assert.Empty(fixture.Content.Calls);
    }

    [Fact]
    public async Task WritersAreForwardedAndStoreErrorsKeepTheirStatus()
    {
        var fixture = new Fixture("member");
        fixture.Context.Request.Headers["Idempotency-Key"] = "key-1";
        var preview = new SourceImportPreview([], new string('a', 64), 0, 0, 0, 0, 0, 0);
        var confirmed = new SourceImportConfirmResult(1, 0, 0, [], new string('a', 64));
        fixture.Content.Handlers[nameof(IContentStore.PreviewSourceImportAsync)] = _ => Task.FromResult(preview);
        fixture.Content.Handlers[nameof(IContentStore.ConfirmSourceImportAsync)] = _ => Task.FromResult(confirmed);
        Assert.Same(preview, Assert.IsType<OkObjectResult>(await fixture.InvokeImportAsync("preview")).Value);
        Assert.Same(confirmed, Assert.IsType<OkObjectResult>(await fixture.InvokeImportAsync("confirm")).Value);
        var calls = fixture.Content.Calls.ToArray();
        Assert.Equal(new object?[] { fixture.Tenant, fixture.Site, Fixture.Rows, CancellationToken.None }, calls[0].Args);
        Assert.Equal(new object?[]
        {
            fixture.Tenant, fixture.Site, fixture.User, new SourceImportConfirmRequest(Fixture.Rows, "hash"), "key-1", CancellationToken.None
        }, calls[1].Args);

        foreach (var (code, status) in new[] { ("IMPORT_PREVIEW_STALE", 409), ("IDEMPOTENCY_CONFLICT", 409), ("IMPORT_LIMIT", 400) })
        {
            fixture.Content.Handlers[nameof(IContentStore.ConfirmSourceImportAsync)] = _ =>
                Task.FromException<SourceImportConfirmResult>(new CollectorStoreException(code, "说明", status));
            AssertError(await fixture.InvokeImportAsync("confirm"), status, code);
        }
    }

    [Fact]
    public async Task TemplateIsAnXlsxDownloadAndParseExcelReadsItBack()
    {
        var fixture = new Fixture("admin");
        var file = Assert.IsType<FileContentResult>(await fixture.InvokeImportAsync("template"));
        Assert.Equal((SourceImportExcel.ContentType, "信源导入模板.xlsx"), (file.ContentType, file.FileDownloadName));
        var parsed = Assert.IsType<OkObjectResult>(await fixture.Imports().ParseExcel(fixture.Site,
            FormFile(file.FileContents), CancellationToken.None));
        Assert.Equal("https://www.example.com/news/1", Assert.Single(Assert.IsType<SourceExcelParseResult>(parsed.Value).Rows).Url);

        AssertError(await fixture.Imports().ParseExcel(fixture.Site, null, CancellationToken.None), 400, "INVALID_EXCEL");
        AssertError(await fixture.Imports().ParseExcel(fixture.Site, FormFile("hello"u8.ToArray()), CancellationToken.None), 400, "INVALID_EXCEL");
        AssertError(await fixture.Imports().ParseExcel(fixture.Site, FormFile(new byte[SourceImportExcel.MaxFileBytes + 1]),
            CancellationToken.None), 413, "IMPORT_FILE_TOO_LARGE");
        Assert.Empty(fixture.Content.Calls);
    }

    [Fact]
    public void ImportEnumsUseTheirJsonNames()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        var item = new SourceImportConfirmItem(0, "u", null, null, SourceImportRowStatus.DuplicateInBatch, SourceImportOutcome.Skipped, null, null);
        var json = JsonSerializer.SerializeToElement(item, options);
        Assert.Equal(("duplicate_in_batch", "skipped"), (json.GetProperty("status").GetString(), json.GetProperty("outcome").GetString()));
        Assert.Equal(["ok", "invalid_url", "invalid_date", "duplicate_in_batch", "already_tracked", "reactivate"],
            Enum.GetValues<SourceImportRowStatus>().Select(value => JsonSerializer.Serialize(value, options).Trim('"')));
        var view = JsonSerializer.SerializeToElement(new SourceView(Guid.Empty, Guid.Empty, "u", "h", "t", ArticleSourceKind.CitationDiscovered,
            true, "acme.test", null, 0, [], null, null, ArticleMonitorStatus.Active, false), options);
        Assert.Equal(["linkId", "articleId", "url", "urlHash", "title", "sourceKind", "ownershipMatch", "matchedDomain", "publishedAt",
            "citationCount", "engines", "firstCitedAt", "lastCitedAt", "monitorStatus", "canEdit"], view.EnumerateObject().Select(p => p.Name));
        Assert.Equal("citation_discovered", view.GetProperty("sourceKind").GetString());
    }

    private static IFormFile FormFile(byte[] content)
        => new FormFile(new MemoryStream(content), 0, content.Length, "file", "sources.xlsx");

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(objectResult.Value).GetProperty("error").GetProperty("code").GetString());
    }

    private sealed class Fixture
    {
        internal static readonly IReadOnlyList<SourceImportRow> Rows = [new SourceImportRow("https://a.test/1", "标题", "2026-12-01")];
        private readonly IContentStore content;

        internal Fixture(string role)
        {
            (content, Content) = McpStoreProxy.Create<IContentStore>();
            Context.Items[SessionAuthenticationMiddleware.ContextItemKey] = new AuthenticatedRequestContext(
                new(User, "sources@example.test", "Sources", "active", [new TenantMembershipView(Tenant, "Team", role, "active")]),
                Guid.NewGuid(), "sources-session");
        }

        internal McpStoreProxy Content { get; }
        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid Site { get; } = Guid.NewGuid();
        internal Guid User { get; } = Guid.NewGuid();
        internal DefaultHttpContext Context { get; } = new();

        internal SourcesController Sources() => new(content, new TenantContextResolver(new TestEnvironment()))
        { ControllerContext = new ControllerContext { HttpContext = Context } };

        internal SourceImportsController Imports() => new(content, new TenantContextResolver(new TestEnvironment()))
        { ControllerContext = new ControllerContext { HttpContext = Context } };

        internal Task<IActionResult> InvokeImportAsync(string action) => action switch
        {
            "preview" => Imports().Preview(Site, new SourceImportPreviewRequest(Rows), CancellationToken.None),
            "confirm" => Imports().Confirm(Site, new SourceImportConfirmRequest(Rows, "hash"), CancellationToken.None),
            "template" => Imports().Template(Site),
            "parse-excel" => Imports().ParseExcel(Site, FormFile(SourceImportExcel.CreateTemplate()), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
