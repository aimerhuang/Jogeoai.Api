using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Jogeoai.Tests;

/// <summary>报告接口：登录、只读成员、别的团队、响应形状与中文说明。进程内宿主，报告服务用替身。</summary>
public sealed class SiteReportApiTests : IAsyncLifetime
{
    private static readonly Guid Tenant = Guid.NewGuid(), Site = Guid.NewGuid(), Report = Guid.NewGuid(), User = Guid.NewGuid();
    private static readonly string Reports = $"/api/v1/sites/{Site}/site-reports";
    private readonly McpStoreProxy calls;
    private readonly ISiteReportService service;
    private WebApplication app = null!;
    private HttpClient client = null!;

    public SiteReportApiTests()
    {
        (service, calls) = McpStoreProxy.Create<ISiteReportService>();
        var view = new SiteReportView(Report, Site, SiteReportSource.Homepage, SiteReportStatus.Ready, "品牌", "a.test", "https://a.test/", false, 50, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, SiteReportFakes.Result(), SiteReportFakes.Diagnosis());
        foreach (var method in new[] { nameof(ISiteReportService.ClaimAsync), nameof(ISiteReportService.GetAsync), nameof(ISiteReportService.StartAsync), nameof(ISiteReportService.PurchaseAsync) })
            calls.Handlers[method] = _ => Task.FromResult(view);
        calls.Handlers[nameof(ISiteReportService.ListAsync)] = _ => Task.FromResult(new SiteReportListView(
            [new(Report, SiteReportSource.Console, SiteReportStatus.Ready, "a.test", "https://a.test/", DateTimeOffset.UtcNow, [new("identity", "品牌识别", "weak", ["weak", "strong"])], 5, true, null, DateTimeOffset.UtcNow)],
            50, 123.5m, ["a.test"]));
        calls.Handlers[nameof(ISiteReportService.PdfAsync)] = _ => Task.FromResult(new SiteReportPdf([37, 80, 68, 70], "官网诊断报告-品牌-20261228.pdf"));
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, ApplicationName = typeof(SiteReportController).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var (identity, sessions) = McpStoreProxy.Create<IIdentityStore>();
        sessions.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult(args[0] is string role && role is "member" or "viewer"
            ? new AuthenticatedRequestContext(new(User, "m@example.test", null, "active", [new(Tenant, "团队", (string)args[0]!, "active", TenantStatuses.Active)]), Guid.NewGuid(), (string)args[0]!) : null);
        builder.Services.AddSingleton(identity);
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<TenantContextResolver>();
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(SiteReportController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddOpenApi();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "t", Version = "v1" });
            foreach (var name in new[] { "Api", "Domain", "Application" }) options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, $"Jogeoai.{name}.xml"));
        });
        app = builder.Build();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseMiddleware<AdminViewContextMiddleware>();
        app.UseAuthorization();
        app.MapOpenApi();
        app.UseSwagger();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }

    private static readonly (HttpMethod Method, string Path, object Body)[] Writes =
    [
        (HttpMethod.Post, "/api/v1/site-reports/claims", new { checkId = Guid.NewGuid() }), (HttpMethod.Post, Reports, new { }), (HttpMethod.Post, $"{Reports}/{Report}/purchase", new { }),
    ];

    private static readonly string[] Reads = [Reports, $"{Reports}/{Report}", $"{Reports}/{Report}/pdf"];

    [Fact]
    public async Task EveryoneNeedsASessionOfTheTeam()
    {
        foreach (var (method, path, body) in Writes.Concat(Reads.Select(path => (HttpMethod.Get, path, (object)new { }))))
        {
            Assert.Equal((HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED"), await SendAsync(method, path, null, body));
            Assert.Equal((HttpStatusCode.Forbidden, "TENANT_FORBIDDEN"), await SendAsync(method, path, "member", body, Guid.NewGuid()));
        }
        Assert.Empty(calls.Calls);
    }

    [Fact]
    public async Task AViewerReadsAndNeverCharges()
    {
        foreach (var (method, path, body) in Writes) Assert.Equal((HttpStatusCode.Forbidden, "CONTENT_FORBIDDEN"), await SendAsync(method, path, "viewer", body));
        Assert.Empty(calls.Calls);
        foreach (var path in Reads) Assert.Equal((HttpStatusCode.OK, null), await SendAsync(HttpMethod.Get, path, "viewer"));
        // The balance is not for viewers.
        Assert.Equal(JsonValueKind.Null, (await JsonAsync(Reports, "viewer")).GetProperty("availableCredits").ValueKind);
        Assert.Equal(123.5m, (await JsonAsync(Reports, "member")).GetProperty("availableCredits").GetDecimal());
    }

    [Fact]
    public async Task AMemberActsForTheTeam()
    {
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.OK], await Task.WhenAll(Writes.Select(async write => (await SendAsync(write.Method, write.Path, "member", write.Body)).Status)));
        Assert.All(calls.Calls.Where(call => call.Method != nameof(ISiteReportService.StartAsync)), call => Assert.Equal(Tenant, call.Args[0]));
        Assert.Equal(new SiteReportOrder(Tenant, Site, User, null, "key-1"), calls.Calls.Single(call => call.Method == nameof(ISiteReportService.StartAsync)).Args[0]);
    }

    [Fact]
    public async Task TheAnswersHaveTheShapeThePagesUse()
    {
        var row = (await JsonAsync(Reports, "member")).GetProperty("items")[0];
        Assert.Equal(("console", "ready", 5, true), (row.GetProperty("source").GetString(), row.GetProperty("status").GetString(), row.GetProperty("priorityCount").GetInt32(), row.GetProperty("paid").GetBoolean()));
        Assert.Equal("""{"key":"identity","title":"品牌识别","level":"weak","factorLevels":["weak","strong"]}""", JsonSerializer.Serialize(row.GetProperty("levels")[0], new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var detail = await JsonAsync($"{Reports}/{Report}", "member");
        Assert.Equal(5, detail.GetProperty("diagnosis").GetProperty("priorityCount").GetInt32());
        Assert.Equal(["strong", "weak"], detail.GetProperty("diagnosis").GetProperty("dimensions")[0].GetProperty("factorLevels").EnumerateArray().Select(level => level.GetString()));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Reports}/{Report}/pdf");
        request.Headers.Authorization = new("Bearer", "viewer");
        using var file = await client.SendAsync(request);
        Assert.Equal(("application/pdf", "官网诊断报告-品牌-20261228.pdf", true), (file.Content.Headers.ContentType!.MediaType, file.Content.Headers.ContentDisposition!.FileNameStar, file.Headers.CacheControl!.NoStore));
    }

    [Fact]
    public async Task TheDocumentIsInChinese()
    {
        var swagger = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var openApi = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var paths = new[] { "/api/v1/site-reports/claims", "/api/v1/sites/{siteId}/site-reports", "/api/v1/sites/{siteId}/site-reports/{reportId}", "/api/v1/sites/{siteId}/site-reports/{reportId}/purchase", "/api/v1/sites/{siteId}/site-reports/{reportId}/pdf" };
        foreach (var path in paths)
        {
            Assert.True(openApi.GetProperty("paths").TryGetProperty(path, out _));
            foreach (var operation in swagger.GetProperty("paths").GetProperty(path).EnumerateObject())
            {
                Chinese(operation.Value.GetProperty("summary"), $"{operation.Name} {path}");
                if (operation.Value.TryGetProperty("parameters", out var parameters)) foreach (var parameter in parameters.EnumerateArray()) Chinese(parameter.GetProperty("description"), path);
            }
        }
        foreach (var name in new[] { "SiteReportView", "SiteReportListView", "SiteReportListItem", "SiteReportLevel", "SiteReportProgress", "SiteReportClaimRequest", "SiteReportCreateRequest", "SiteCheckView", "SiteDiagnosis", "SiteDimension" })
        {
            Assert.True(openApi.GetProperty("components").GetProperty("schemas").TryGetProperty(name, out _), name);
            foreach (var property in swagger.GetProperty("components").GetProperty("schemas").GetProperty(name).GetProperty("properties").EnumerateObject())
                if (!property.Value.TryGetProperty("$ref", out _)) Chinese(property.Value.GetProperty("description"), $"{name}.{property.Name}");
        }
        foreach (var (name, property) in new[] { ("SiteDimension", "factorLevels"), ("SiteDiagnosis", "priorityCount") })
            Assert.Contains(openApi.GetProperty("components").GetProperty("schemas").GetProperty(name).GetProperty("required").EnumerateArray(), item => item.GetString() == property);

        static void Chinese(JsonElement text, string where) => Assert.True(text.GetString()!.Any(letter => letter is >= '一' and <= '龥'), where);
    }

    private async Task<JsonElement> JsonAsync(string path, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", role);
        using var response = await client.SendAsync(request);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpMethod method, string path, string? role, object? body = null, Guid? tenant = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post) request.Content = JsonContent.Create(body);
        if (role is not null) request.Headers.Authorization = new("Bearer", role);
        if (tenant is { } id) request.Headers.Add("X-Tenant-Id", id.ToString());
        request.Headers.Add("Idempotency-Key", "key-1");
        using var response = await client.SendAsync(request);
        var code = response.Content.Headers.ContentType?.MediaType == "application/json"
            && (await response.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;
        return (response.StatusCode, code);
    }
}
