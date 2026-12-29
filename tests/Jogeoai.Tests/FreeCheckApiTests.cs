using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace Jogeoai.Tests;

public sealed class FreeCheckApiTests : IAsyncLifetime
{
    private const string Route = "/api/v1/public/visibility-checks";
    private readonly string token = FreeCheckDefinition.NewToken();
    private readonly Guid user = Guid.NewGuid();
    private WebApplication app = null!;
    private HttpClient client = null!;
    private McpStoreProxy store = null!, reports = null!;
    private readonly StubVerifier verifier = new();
    private static readonly FreeCheckRequest Input = new("小禾", "书桌", "松林", " Buyer@Example.Test ", null, "captcha-param");

    private sealed class StubVerifier : IHumanVerifier
    {
        internal HumanVerificationOutcome Outcome { get; set; } = HumanVerificationOutcome.Passed;
        internal List<string?> Tokens { get; } = [];
        public FreeCheckCaptchaView? ClientParameters { get; set; } = new("aliyun", "scene-1", "prefix-1", "cn");
        public Task<HumanVerificationOutcome> VerifyAsync(string? token, CancellationToken ct)
        {
            Tokens.Add(token);
            return Task.FromResult(Outcome);
        }
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var (orders, spy) = McpStoreProxy.Create<IFreeCheckStore>();
        var (service, reportSpy) = McpStoreProxy.Create<IFreeCheckReportService>();
        (store, reports) = (spy, reportSpy);
        store.Handlers[nameof(IFreeCheckStore.EnsureOpen)] = _ => null;
        store.Handlers[nameof(IFreeCheckStore.MarkViewedAsync)] = _ => Task.CompletedTask;
        var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
        identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult((string?)args[0] == "test-session"
            ? new AuthenticatedRequestContext(new(user, "a@example.test", null, "active", []), Guid.NewGuid(), "test-session") : null);
        builder.Services.AddSingleton(orders);
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<IHumanVerifier>(verifier);
        builder.Services.AddSingleton(identityStore);
        builder.Services.AddControllers().AddApplicationPart(typeof(FreeCheckController).Assembly);
        builder.Services.AddJogeoaiSessionAuthorization();
        builder.Services.AddJogeoaiForwardedHeaders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1" }).Build());
        builder.Services.AddRateLimiter(options => { options.OnRejected = RateLimitRejection.WriteAsync; options.AddFreeCheckPolicies(); });
        app = builder.Build();
        app.Use((ctx, next) =>
        {
            if (ctx.Request.Headers.ContainsKey("Test-Direct")) ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.100");
            return next(ctx);
        });
        app.UseJogeoaiForwardedHeaders();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers().RequireJogeoaiSession();
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }

    [Fact]
    public async Task AvailabilityAndInvalidInput()
    {
        store.Handlers[nameof(IFreeCheckStore.AvailabilityAsync)] = _ => Task.FromResult(new FreeCheckAvailability(false, "FREE_CHECK_DISABLED", [], 3, 0));
        var gate = await client.GetFromJsonAsync<FreeCheckAvailability>(Route + "/availability");
        Assert.False(gate!.Available);
        Assert.Equal("FREE_CHECK_DISABLED", gate.ReasonCode);
        // The public parameters of the verification widget travel with the availability; there is no secret in them.
        Assert.Equal(verifier.ClientParameters, gate.Captcha);
        using var response = await client.PostAsJsonAsync(Route, Input with { Category = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("INVALID_FREE_CHECK_REQUEST", error.GetProperty("code").GetString());
        Assert.Equal("category", error.GetProperty("details").GetProperty("field").GetString());
        Assert.Equal(0, store.Count(nameof(IFreeCheckStore.CreateAsync)));
    }

    // PRD R1.1: the address is required. A form mistake is reported before the one-time verification is spent.
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("not-an-address")]
    [InlineData("a@b")]
    [InlineData("two@at@example.test")]
    [InlineData("dot.@example.test")]
    [InlineData("\"buyer\"@example.test")]
    [InlineData("\"b\\uyer\"@example.test")]
    [InlineData("buyer@[127.0.0.1]")]
    [InlineData("line\nbreak@example.test")]
    [InlineData("名字@example.test")]
    [InlineData("坏\ud800@example.test")]
    public async Task AMissingOrUnusableEmailIsAFieldErrorAndCostsNoVerification(string? email)
    {
        using var response = await client.PostAsync(Route, new StringContent(
            JsonSerializer.Serialize(new { brandName = "小禾", category = "书桌", competitorName = "松林", email, captchaToken = "captcha-param" }),
            System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal(("INVALID_FREE_CHECK_REQUEST", "email"), (error.GetProperty("code").GetString(), error.GetProperty("details").GetProperty("field").GetString()));
        Assert.Empty(verifier.Tokens);
        Assert.Empty(store.Calls);
    }

    // PRD R0.2 / R0.3: a clear "no" creates nothing; an outage of the verification service lets the request through.
    [Fact]
    public async Task ARejectedVerificationCreatesNothingAndAnOutageLetsTheRequestThrough()
    {
        var contacts = new List<FreeCheckContact>();
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = args =>
        {
            contacts.Add((FreeCheckContact)args[1]!);
            return Task.FromResult(new FreeCheckCreated(token, 9, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)));
        };
        verifier.Outcome = HumanVerificationOutcome.Rejected;
        using var rejected = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("FREE_CHECK_CAPTCHA_FAILED", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, store.Count(nameof(IFreeCheckStore.CreateAsync)));

        verifier.Outcome = HumanVerificationOutcome.Unavailable;
        using var accepted = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        verifier.Outcome = HumanVerificationOutcome.Passed;
        using var consenting = await client.PostAsJsonAsync(Route, Input with { ContactConsent = true });
        Assert.Equal(HttpStatusCode.Created, consenting.StatusCode);
        // The token goes to the verifier as it came; the address is normalized; consent is off unless it was given.
        Assert.All(verifier.Tokens, value => Assert.Equal("captcha-param", value));
        Assert.Equal([new("buyer@example.test", false), new("buyer@example.test", true)], contacts);
    }

    [Fact]
    public async Task AClosedOrUnconfiguredFormIsRefusedBeforeTheVerificationIsSpent()
    {
        store.Handlers[nameof(IFreeCheckStore.EnsureOpen)] = _ => throw new CollectorStoreException("FREE_CHECK_EMAIL_NOT_CONFIGURED", "免费体检暂未开放。", 503);
        using var response = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("FREE_CHECK_EMAIL_NOT_CONFIGURED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(verifier.Tokens);
        Assert.Equal(0, store.Count(nameof(IFreeCheckStore.CreateAsync)));
    }

    // PRD R4.1: only opening a finished report counts, and a failure to record it never costs the reader the report.
    [Fact]
    public async Task OpeningTheFinishedReportIsRecordedAndNeverFailsTheRead()
    {
        var ready = false;
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = _ => Task.FromResult(new FreeCheckResult(ready ? "ready" : "generating",
            "小禾", "书桌", "松林", ["问题"], 0, 9, false, ready ? new FreeCheckReportView(new(null, null, 0), [], null, [], true, 0, 0) : null,
            [new("doubao", "豆包")], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), new("waiting", "b***@example.test")));
        var pending = await client.GetFromJsonAsync<JsonElement>(Route + "/" + token);
        // While it is generating the page can already name the platforms and where the report will go.
        Assert.Equal("豆包", pending.GetProperty("platforms")[0].GetProperty("displayName").GetString());
        Assert.Equal(("waiting", "b***@example.test"), (pending.GetProperty("emailDelivery").GetProperty("status").GetString(),
            pending.GetProperty("emailDelivery").GetProperty("maskedEmail").GetString()));
        Assert.Equal(0, store.Count(nameof(IFreeCheckStore.MarkViewedAsync)));
        ready = true;
        using var first = await client.GetAsync(Route + "/" + token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var viewed = Assert.Single(store.Calls, call => call.Method == nameof(IFreeCheckStore.MarkViewedAsync));
        // Recorded also for a reader who leaves at once.
        Assert.Equal((token, false), ((string)viewed.Args[0]!, ((CancellationToken)viewed.Args[1]!).CanBeCanceled));
        store.Handlers[nameof(IFreeCheckStore.MarkViewedAsync)] = _ => throw new InvalidOperationException("boom");
        using var second = await client.GetAsync(Route + "/" + token);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    // PRD R6.1 / AC12: the visitor sees all of the interpretation; the field names are what the page reads.
    [Fact]
    public async Task TheInterpretationIsPartOfTheVisitorsReport()
    {
        FreeCheckInsight? insight = null;
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = _ => Task.FromResult(new FreeCheckResult("ready", "小禾", "书桌", "松林", ["问题"], 9, 9, false,
            new(new(1, 1, 1), [], null, [], false, 0, 0), [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), null, insight, insight is null ? "pending" : "ready"));
        var waiting = await client.GetFromJsonAsync<JsonElement>(Route + "/" + token);
        Assert.Equal(("pending", JsonValueKind.Null), (waiting.GetProperty("insightStatus").GetString(), waiting.GetProperty("insight").ValueKind));
        insight = new("认可做工。", [new("做工扎实", [new("doubao", "豆包", 0, "榫卯结实")])], [], [], [], [new("环保", ["小禾"])], [new("南山", 2)], 6, [new("写说明", "写清适合谁。", ["豆包"])]);
        var ready = await client.GetFromJsonAsync<JsonElement>(Route + "/" + token);
        Assert.Equal("ready", ready.GetProperty("insightStatus").GetString());
        Assert.Equal("""
            {"headline":"认可做工。","praised":[{"point":"做工扎实","quotes":[{"engine":"doubao","displayName":"豆包","promptIndex":0,"text":"榫卯结实"}]}],"criticized":[],"competitorStrengths":[],"toVerify":[],"needs":[{"need":"环保","brands":["小禾"]}],"otherBrands":[{"name":"南山","answers":2}],"openAnswers":6,"actions":[{"title":"写说明","how":"写清适合谁。","platforms":["豆包"]}]}
            """, JsonSerializer.Serialize(ready.GetProperty("insight"), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task ClaimRequiresRealSessionEvenWithDevelopmentHeader()
    {
        var url = $"{Route}/{token}/claim";
        store.Handlers[nameof(IFreeCheckStore.ClaimAsync)] = _ => Task.CompletedTask;
        client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString());
        using var guest = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-session");
        using var member = await client.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.NoContent, member.StatusCode);
        Assert.Equal(user, Assert.Single(store.Calls).Args[1]);
    }

    [Theory]
    [InlineData("FREE_CHECK_DISABLED", 503)]
    [InlineData("FREE_CHECK_SCHEMA_NOT_MIGRATED", 503)]
    [InlineData("FREE_CHECK_UNAVAILABLE", 503)]
    [InlineData("FREE_CHECK_IP_LIMIT", 429)]
    [InlineData("FREE_CHECK_DAILY_LIMIT", 429)]
    [InlineData("FREE_CHECK_EMAIL_LIMIT", 429)]
    public async Task CreatePropagatesCodeAndRetryAfter(string code, int status)
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => throw (status == 429
            ? new FreeCheckLimitException(code, "名额已满", 123) : new CollectorStoreException(code, "暂不可用", status));
        using var response = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        if (status == 429) Assert.Equal(TimeSpan.FromSeconds(123), response.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task ReportUsesServerSideIdentityAndProtectsInvalidAndExpiredLinks()
    {
        var report = new FreeCheckReportView(new(0, 0, 1), [new(0, "kimi", "Kimi", "done", false, null, false, 1,
            "公开摘要", "锁定全文", [new("https://example.test/private", "example.test", null, 1)], [])], null, [], false, 0, 0);
        var ready = false;
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = args =>
        {
            var unlocked = (bool)args[1]!;
            return Task.FromResult(new FreeCheckResult(ready ? "ready" : "generating", "小禾", "书桌", "松林", ["问题"], 1, 3,
                unlocked, !ready ? null : unlocked ? report : report.ForGuest(), [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30)));
        };
        using var bad = await client.GetAsync(Route + "/bad");
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Empty(reports.Calls);
        var path = Route + "/" + token;
        var pending = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("report").ValueKind);
        ready = true;
        var guest = (await client.GetFromJsonAsync<FreeCheckResult>(path))!;
        Assert.False(guest.Unlocked);
        Assert.Null(guest.Report!.Matrix.Single().Citations);
        Assert.Null(guest.Report.Matrix.Single().Answer);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-session");
        var member = (await client.GetFromJsonAsync<FreeCheckResult>(path))!;
        Assert.True(member.Unlocked);
        // Counted for guests and for signed-in readers.
        Assert.Equal(2, store.Count(nameof(IFreeCheckStore.MarkViewedAsync)));
        Assert.Equal("锁定全文", member.Report!.Matrix.Single().Answer);
        Assert.Equal("https://example.test/private", member.Report.Matrix.Single().Citations!.Single().Url);
        reports.Handlers[nameof(IFreeCheckReportService.GetAsync)] = _ => throw new CollectorStoreException("FREE_CHECK_EXPIRED", "报告已过期", 410);
        using var expired = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
    }

    [Fact]
    public async Task OnlyForwardedClientsHaveMinuteQuotaAndNormalizedIp()
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => Task.FromResult(new FreeCheckCreated(token, 3, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)));
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "::ffff:192.0.2.9");
        for (var i = 0; i < 5; i++)
        {
            using var accepted = await client.PostAsJsonAsync(Route, Input);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
        Assert.All(store.Calls.Where(call => call.Method == nameof(IFreeCheckStore.CreateAsync)), call => Assert.Equal("192.0.2.9", call.Args[2]));
        using var limited = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        client.DefaultRequestHeaders.Add("Test-Direct", "1");
        using var direct = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.Created, direct.StatusCode);
        Assert.Null(store.Calls.Last().Args[2]);
    }

    [Fact]
    public async Task TheSwitchedOffVerificationLetsEverySubmissionThrough()
    {
        var off = new DisabledHumanVerifier();
        Assert.Null(off.ClientParameters);
        foreach (var parameter in new[] { null, "", "anything" }) Assert.Equal(HumanVerificationOutcome.Passed, await off.VerifyAsync(parameter, default));
    }

    // The parts below are built by hand in the other tests, so none of those would notice when the application stopped using them.
    [Fact]
    public void TheApplicationUsesTheVerificationTheMailJobTheInterpretationAndTheBodyLimit()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jogeoai.slnx"))) directory = directory.Parent;
        // Matched from the start of a line: a line that is only commented out does not count.
        string Program(string project) => File.ReadAllText(Path.Combine(directory!.FullName, "src", project, "Program.cs")).ReplaceLineEndings("\n");
        var program = Program("Jogeoai.Api");
        Assert.DoesNotContain("FreeCheckEmailService", Program("Jogeoai.Worker"));
        Assert.Contains("Value.Provider == FreeCheckCaptchaOptions.None)\n    app.Logger.LogWarning(", program);
        Assert.All(["AddHostedService<FreeCheckEmailService>", "AddSingleton<IFreeCheckInsightProvider, FreeCheckInsightProvider>", "AddSingleton<IFreeCheckInsightStore, FreeCheckInsightStore>",
            "AddSingleton<IFreeCheckInsightService, FreeCheckInsightService>"], registration => Assert.Contains($"\nbuilder.Services.{registration}();", program));
        Assert.Contains("\nbuilder.Services.AddSingleton<IHumanVerifier>(sp => sp.GetRequiredService<IOptions<FreeCheckCaptchaOptions>>().Value.Provider == FreeCheckCaptchaOptions.Aliyun\n"
            + "    ? sp.GetRequiredService<AliyunHumanVerifier>() : new DisabledHumanVerifier());", program);
        var captcha = program[program.IndexOf("AddOptions<FreeCheckCaptchaOptions>()", StringComparison.Ordinal)..program.IndexOf("AddSingleton<AliyunHumanVerifier>()", StringComparison.Ordinal)];
        Assert.All(["    .Validate(options => options.IsValid()", "    .ValidateOnStart();", "builder.Services.AddHttpClient(AliyunHumanVerifier.ClientName",
            "    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });"], text => Assert.Contains("\n" + text, captcha));
        // The limit has no public property.
        var limit = typeof(FreeCheckController).GetMethod(nameof(FreeCheckController.Create))!.CustomAttributes.Single(attribute => attribute.AttributeType == typeof(RequestSizeLimitAttribute));
        Assert.Equal(16384L, limit.ConstructorArguments.Single().Value);
    }

    // Swagger UI and the generated front-end types show these texts; a new field without one is easily overlooked.
    [Fact]
    public async Task EveryFieldOfTheReportIsDescribedInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(FreeCheckController).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddControllers().AddApplicationPart(typeof(FreeCheckController).Assembly);
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.UseAllOfToExtendReferenceSchemas();
            options.SwaggerDoc("v1", new() { Title = "Jogeoai API", Version = "v1" });
            foreach (var assembly in new[] { "Jogeoai.Api", "Jogeoai.Domain", "Jogeoai.Application" }) options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, assembly + ".xml"));
        });
        await using var documented = builder.Build();
        using var document = JsonDocument.Parse(await documented.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1").SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_0));
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        List<string> names = [nameof(FreeCheckResult), nameof(FreeCheckAvailability), nameof(FreeCheckCreated), nameof(FreeCheckRequest)];
        for (var index = 0; index < names.Count; index++)
        {
            var schema = schemas.GetProperty(names[index]);
            names.AddRange(Regex.Matches(schema.GetRawText(), "#/components/schemas/(\\w+)").Select(match => match.Groups[1].Value).Where(name => !names.Contains(name)).Distinct());
            if (!schema.TryGetProperty("properties", out var properties)) continue;
            Assert.All(properties.EnumerateObject(), property => Assert.True(property.Value.TryGetProperty("description", out var text) && text.GetString()!.Any(letter => letter is >= '一' and <= '鿿'),
                $"{names[index]}.{property.Name}"));
        }
        Assert.All([nameof(FreeCheckInsight), nameof(FreeCheckInsightPoint), nameof(FreeCheckInsightQuote), nameof(FreeCheckInsightNeed), nameof(FreeCheckInsightBrand), nameof(FreeCheckInsightAction)],
            name => Assert.Contains(name, names));
    }

    [Fact]
    public async Task SourcesWithoutATrustedAddressShareOneWiderMinuteQuota()
    {
        store.Handlers[nameof(IFreeCheckStore.CreateAsync)] = _ => Task.FromResult(new FreeCheckCreated(token, 3, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)));
        // Not sent by a trusted proxy: the address is unknown, so a spoofed header must not open a bucket of its own.
        client.DefaultRequestHeaders.Add("Test-Direct", "1");
        for (var i = 0; i < FreeCheckRateLimit.CreateShared; i++)
        {
            client.DefaultRequestHeaders.Remove("X-Forwarded-For");
            client.DefaultRequestHeaders.Add("X-Forwarded-For", $"198.51.100.{i + 1}");
            using var accepted = await client.PostAsJsonAsync(Route, Input);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
        Assert.All(store.Calls.Where(call => call.Method == nameof(IFreeCheckStore.CreateAsync)), call => Assert.Null(call.Args[2]));
        using var limited = await client.PostAsJsonAsync(Route, Input);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        // Reads are counted separately from creation.
        using var availability = await client.GetAsync($"{Route}/availability");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, availability.StatusCode);
    }
}
