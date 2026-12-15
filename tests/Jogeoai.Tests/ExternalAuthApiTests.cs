using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Tests.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using System.Text.Json.Serialization;

namespace Jogeoai.Tests;

/// <summary>
/// 谷歌登录接口（<see cref="ExternalAuthController"/>，design §5）不连数据库、不联网的契约：进程内宿主使用真实会话中间件与默认会话策略，
/// 配置、流程存储与 OIDC 客户端为内存替身（流程替身与真实 Store 一样：只能用一次、要求浏览器绑定值相符）。覆盖匿名与豁免标注、开关关闭时的 302、
/// 浏览器绑定 Cookie 的属性、外部 returnTo 被丢弃、state 或 Cookie 不符、重放、取消、各错误码的落点、成功落点与会话 Cookie、
/// 兑换令牌使用流程里记下的回调地址、绑定需要会话且会话用户一致、解绑透传错误码、/auth/me 的新字段、Swagger 中文说明，以及响应和日志里没有敏感值。
/// 只读视角拒绝两个写接口由 <c>AdminViewEndpointTests</c> 对全部写路由黑盒覆盖。
/// </summary>
public sealed class ExternalAuthApiTests
{
    internal const string RedirectA = "https://app.example.com/api/v1/auth/google/callback";
    internal const string RedirectB = "https://test.example.com/api/v1/auth/google/callback";
    internal const string ClientSecret = "GOCSPX-api-test-secret";
    private const string Code = "4/0auth-code-for-api-tests";

    [Fact]
    public void AnonymousAndExemptionAnnotationsMatchTheDesign()
    {
        foreach (var name in new[] { nameof(ExternalAuthController.Providers), nameof(ExternalAuthController.Start), nameof(ExternalAuthController.Callback) })
            Assert.NotNull(Method(name).GetCustomAttribute<AllowAnonymousAttribute>());
        foreach (var name in new[] { nameof(ExternalAuthController.Start), nameof(ExternalAuthController.Callback) })
            Assert.Equal(ExternalAuthController.RateLimitPolicy, Method(name).GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
        foreach (var name in new[] { nameof(ExternalAuthController.StartLink), nameof(ExternalAuthController.Unlink) })
        {
            var method = Method(name);
            Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Equal(TenantFreezeExemption.UserScoped, method.GetCustomAttribute<TenantFreezeExemptAttribute>()!.Reason);
            Assert.Null(method.GetCustomAttribute<AdminViewReadableAttribute>());
        }
        Assert.Equal("google/link", Method(nameof(ExternalAuthController.StartLink)).GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.Equal("google/link", Method(nameof(ExternalAuthController.Unlink)).GetCustomAttribute<HttpDeleteAttribute>()!.Template);
        Assert.True(typeof(ExternalAuthController).GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);

        static MethodInfo Method(string name) => typeof(ExternalAuthController).GetMethod(name)!;
    }

    [Fact]
    public async Task ProvidersReportsWhetherGoogleIsUsable()
    {
        await using var host = await Host.StartAsync();
        host.Settings.Current = Settings(enabled: false);
        using (var response = await host.SendAsync("GET", "/api/v1/auth/providers"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("""{"google":{"enabled":false}}""", await response.Content.ReadAsStringAsync());
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        }
        host.Settings.Current = Settings();
        using (var response = await host.SendAsync("GET", "/api/v1/auth/providers"))
            Assert.Equal("""{"google":{"enabled":true}}""", await response.Content.ReadAsStringAsync());
        host.Settings.Current = Settings(redirect: "http://evil.example/api/v1/auth/google/callback");
        using (var response = await host.SendAsync("GET", "/api/v1/auth/providers"))
            Assert.Equal("""{"google":{"enabled":false}}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StartWhileUnavailableRedirectsBackToTheLoginPageWithoutACookie()
    {
        await using var host = await Host.StartAsync();
        host.Settings.Current = Settings(enabled: false);
        using (var response = await host.SendAsync("GET", "/api/v1/auth/google/start"))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
        Assert.Empty(host.Store.Started);

        // 085 missing, or Google unreachable: the same landing.
        host.Settings.Current = Settings();
        host.Store.StartError = new CollectorStoreException(ExternalLoginCodes.SchemaNotMigrated, "x", 503);
        using (var response = await host.SendAsync("GET", "/api/v1/auth/google/start"))
        {
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
            Assert.Null(Cookie(response, ExternalLoginRules.FlowCookieName));
        }
        host.Store.StartError = null;
        host.Oidc.BuildError = new GoogleOidcException("discovery_failed", unavailable: true);
        using (var response = await host.SendAsync("GET", "/api/v1/auth/google/start"))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
        Assert.Contains(host.Logs.Entries, entry => entry.EventName == "GoogleLoginRejected" && entry.Message.Contains("schema_not_migrated"));
    }

    [Fact]
    public async Task StartSetsTheBrowserBindingCookieAndKeepsOnlyASafeReturnTo()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.SendAsync("GET",
                   "/api/v1/auth/google/start?returnTo=%2F%2Fevil.example%2Fx&inviteCode=" + new string('I', 80)))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", response.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            var cookie = Cookie(response, ExternalLoginRules.FlowCookieName)!;
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/api/v1/auth/google", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=600", cookie, StringComparison.OrdinalIgnoreCase);
        }
        var started = Assert.Single(host.Store.Started);
        Assert.Equal((ExternalLoginIntent.Login, (Guid?)null, RedirectA, (string?)null), (started.Intent, started.UserId, started.RedirectUri, started.ReturnTo));
        Assert.Equal(64, started.InviteCode!.Length);
        var built = Assert.Single(host.Oidc.Built);
        Assert.Equal(RedirectA, built.Redirect);

        using (await host.SendAsync("GET", "/api/v1/auth/google/start?returnTo=%2Fbrands%3Ftab%3D1")) { }
        Assert.Equal("/brands?tab=1", host.Store.Started[^1].ReturnTo);
        using (await host.SendAsync("GET", "/api/v1/auth/google/start?returnTo=https%3A%2F%2Fevil.example")) { }
        Assert.Null(host.Store.Started[^1].ReturnTo);
    }

    [Fact]
    public async Task CallbackRejectsAMissingOrForgedStateAWrongBrowserAndAReplay()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.SendAsync("GET", "/api/v1/auth/google/callback?code=x"))
        {
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_EXPIRED");
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            // The binding cookie is always deleted.
            Assert.Contains("expires=Thu, 01 Jan 1970", Cookie(response, ExternalLoginRules.FlowCookieName)!, StringComparison.OrdinalIgnoreCase);
        }

        var (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, "another-browser"))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_EXPIRED");
        using (var response = await host.CallbackAsync(state, null))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_EXPIRED");
        using (var response = await host.CallbackAsync("forged", browser))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_EXPIRED");
        Assert.Empty(host.Oidc.Redeemed);

        // A wrong browser does not consume the flow; the right one succeeds once, a replay fails.
        host.Store.Result = flow => new ExternalLoginResult(ExternalLoginAction.SignIn, null, Session(), Guid.NewGuid());
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/overview");
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_EXPIRED");
        Assert.Single(host.Oidc.Redeemed);
        Assert.Single(host.Store.Completed);
    }

    [Fact]
    public async Task CallbackMapsCancellationFailuresAndRejectionsToTheirLandings()
    {
        await using var host = await Host.StartAsync();

        var (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, browser, error: "access_denied"))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_CANCELLED");
        (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, browser, code: null))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_FAILED");

        host.Oidc.RedeemError = new GoogleOidcException("nonce_mismatch");
        (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_FAILED");
        host.Oidc.RedeemError = new GoogleOidcException("jwks_refresh_failed", unavailable: true);
        (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
        host.Oidc.RedeemError = null;

        // The switch was turned off while the user was at Google.
        (state, browser) = await host.StartAsync();
        host.Settings.Current = Settings(enabled: false);
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
        host.Settings.Current = Settings();

        foreach (var code in new[] { ExternalLoginCodes.EmailUnverified, ExternalLoginCodes.AdminLinkRequired, ExternalLoginCodes.AccountUnavailable,
                     ExternalLoginCodes.AlreadyLinked })
        {
            host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.Reject, code, null, null);
            (state, browser) = await host.StartAsync();
            using var response = await host.CallbackAsync(state, browser);
            AssertRedirect(response, $"/login?authError={code}");
            Assert.Null(Cookie(response, AuthController.CookieName));
        }
        Assert.All(host.Logs.Entries.Where(entry => entry.EventName == "GoogleLoginRejected"),
            entry => Assert.Contains("ip=", entry.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnexpectedFailuresStillEndInASameSiteRedirect()
    {
        await using var host = await Host.StartAsync();

        // Start: an unexpected store failure (database down) lands on the login page, not a 500 page.
        host.Store.StartError = new InvalidOperationException("db down");
        using (var response = await host.SendAsync("GET", "/api/v1/auth/google/start"))
        {
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_UNAVAILABLE");
            Assert.Null(Cookie(response, ExternalLoginRules.FlowCookieName));
        }
        host.Store.StartError = null;

        // Callback: the flow is consumed, then account matching throws; still a 302 with no-store and no-referrer and no session.
        var (state, browser) = await host.StartAsync();
        host.Store.Result = _ => throw new InvalidOperationException("db down");
        using (var response = await host.CallbackAsync(state, browser))
        {
            AssertRedirect(response, "/login?authError=GOOGLE_LOGIN_FAILED");
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.Null(Cookie(response, AuthController.CookieName));
        }
        Assert.Contains(host.Logs.Entries, entry => entry.EventName == "GoogleLoginRejected"
            && entry.Message.Contains("unexpected_InvalidOperationException", StringComparison.Ordinal));
        host.AssertNothingSecretLeaked();
    }

    [Fact]
    public async Task SuccessfulCallbacksWriteTheSessionCookieAndLandWhereTheDesignSays()
    {
        await using var host = await Host.StartAsync();
        var session = Session();

        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.CreateAndSignIn, null, session, session.User.UserId);
        var (state, browser) = await host.StartAsync(returnTo: "/brands");
        using (var response = await host.CallbackAsync(state, browser))
        {
            AssertRedirect(response, "/onboarding");
            var cookie = Cookie(response, AuthController.CookieName)!;
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }

        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.LinkAndSignIn, null, session, session.User.UserId);
        (state, browser) = await host.StartAsync(returnTo: "/brands/1?tab=x");
        using (var response = await host.CallbackAsync(state, browser))
        {
            AssertRedirect(response, "/brands/1?tab=x");
            Assert.NotNull(Cookie(response, AuthController.CookieName));
        }
        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.SignIn, null, session, session.User.UserId);
        (state, browser) = await host.StartAsync();
        using (var response = await host.CallbackAsync(state, browser))
            AssertRedirect(response, "/overview");

        // The store gets the claims, no session user, and the callback's client metadata.
        var completed = host.Store.Completed[^1];
        Assert.Equal(("sub-api", (Guid?)null), (completed.Claims.Subject, completed.SessionUser));
        Assert.Equal(Code, host.Oidc.Redeemed[^1].Code);
        host.AssertNothingSecretLeaked(session.SessionToken!);
    }

    [Fact]
    public async Task AChangedRedirectUriAppliesToNewFlowsWhileAFlowInProgressKeepsItsOwn()
    {
        await using var host = await Host.StartAsync();
        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.SignIn, null, Session(), Guid.NewGuid());
        var (oldState, oldBrowser) = await host.StartAsync();
        host.Settings.Current = Settings(redirect: RedirectB);
        var (newState, newBrowser) = await host.StartAsync();
        Assert.Equal([RedirectA, RedirectB], host.Oidc.Built.Select(item => item.Redirect));

        using (await host.CallbackAsync(oldState, oldBrowser)) { }
        using (await host.CallbackAsync(newState, newBrowser)) { }
        Assert.Equal([RedirectA, RedirectB], host.Oidc.Redeemed.Select(item => item.Redirect));
    }

    [Fact]
    public async Task LinkNeedsASessionAndTheCallbackPassesTheSessionUserThrough()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link"))
            await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        using (var response = await host.SendAsync("DELETE", "/api/v1/auth/google/link"))
            await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        Assert.Empty(host.Store.Started);

        string url, browser;
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            url = body.RootElement.GetProperty("authorizationUrl").GetString()!;
            Assert.Equal(["authorizationUrl"], body.RootElement.EnumerateObject().Select(p => p.Name));
            browser = CookieValue(response, ExternalLoginRules.FlowCookieName)!;
        }
        var started = host.Store.Started[^1];
        Assert.Equal((ExternalLoginIntent.Link, (Guid?)Host.UserId, (string?)null, (string?)null),
            (started.Intent, started.UserId, started.ReturnTo, started.InviteCode));
        var state = QueryHelpers.ParseQuery(new Uri(url).Query)["state"].ToString();

        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.Link, null, null, Host.UserId);
        using (var response = await host.CallbackAsync(state, browser, session: true))
        {
            AssertRedirect(response, "/account/security?google=linked");
            Assert.Null(Cookie(response, AuthController.CookieName));
        }
        Assert.Equal(Host.UserId, host.Store.Completed[^1].SessionUser);

        // Failures of a link flow land on the security page.
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
        {
            browser = CookieValue(response, ExternalLoginRules.FlowCookieName)!;
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            state = QueryHelpers.ParseQuery(new Uri(body.RootElement.GetProperty("authorizationUrl").GetString()!).Query)["state"].ToString();
        }
        host.Store.Result = _ => new ExternalLoginResult(ExternalLoginAction.Reject, ExternalLoginCodes.AlreadyLinkedOther, null, null);
        using (var response = await host.CallbackAsync(state, browser, session: true))
            AssertRedirect(response, "/account/security?google=GOOGLE_ALREADY_LINKED_OTHER");

        // Unavailable and already linked.
        host.Settings.Current = Settings(enabled: false);
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, ExternalLoginCodes.Unavailable);
        host.Settings.Current = Settings();
        host.Store.StartError = new CollectorStoreException(ExternalLoginCodes.AlreadyLinked, "已绑定", 409);
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.Conflict, ExternalLoginCodes.AlreadyLinked);
        host.Store.StartError = new CollectorStoreException(ExternalLoginCodes.SchemaNotMigrated, "085", 503);
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, ExternalLoginCodes.SchemaNotMigrated);
        host.Store.StartError = null;
        host.Oidc.BuildError = new GoogleOidcException("discovery_failed", unavailable: true);
        using (var response = await host.SendAsync("POST", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, ExternalLoginCodes.Unavailable);
    }

    [Fact]
    public async Task UnlinkAnswers204OrTheStoreErrorAndMeCarriesTheNewFields()
    {
        await using var host = await Host.StartAsync();
        using (var response = await host.SendAsync("DELETE", "/api/v1/auth/google/link", Host.SessionCookie))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal([Host.UserId], host.Store.Unlinked);
        host.Store.UnlinkError = new CollectorStoreException(ExternalLoginCodes.UnlinkRequiresPassword, "先设置密码", 409);
        using (var response = await host.SendAsync("DELETE", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.Conflict, ExternalLoginCodes.UnlinkRequiresPassword);
        host.Store.UnlinkError = new CollectorStoreException(ExternalLoginCodes.NotLinked, "没有绑定", 404);
        using (var response = await host.SendAsync("DELETE", "/api/v1/auth/google/link", Host.SessionCookie))
            await AssertErrorAsync(response, HttpStatusCode.NotFound, ExternalLoginCodes.NotLinked);

        host.Store.Link = new GoogleLinkView(true, "a***@gmail.com");
        using (var response = await host.SendAsync("GET", "/api/v1/auth/me", Host.SessionCookie))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(body.RootElement.GetProperty("hasPassword").GetBoolean());
            Assert.True(body.RootElement.GetProperty("google").GetProperty("linked").GetBoolean());
            Assert.Equal("a***@gmail.com", body.RootElement.GetProperty("google").GetProperty("email").GetString());
        }
    }

    [Fact]
    public async Task SwaggerDocumentsTheNewContractInChinese()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ExternalAuthController).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(ExternalAuthController).Assembly)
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
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var paths = swagger.RootElement.GetProperty("paths");
            var operations = new (string Path, string Method, string[] Parameters, int[] Responses)[]
            {
                ("/api/v1/auth/providers", "get", [], [200]),
                ("/api/v1/auth/google/start", "get", ["returnTo", "inviteCode"], [302, 429]),
                ("/api/v1/auth/google/callback", "get", ["code", "state", "error"], [302, 429]),
                ("/api/v1/auth/google/link", "post", [], [200, 401, 409, 503]),
                ("/api/v1/auth/google/link", "delete", [], [204, 401, 404, 409, 503]),
                ("/api/v1/admin/auth-providers/google", "get", [], [200, 401, 403, 503]),
                ("/api/v1/admin/auth-providers/google", "put", [], [200, 400, 401, 403, 503]),
            };
            foreach (var (path, method, parameters, responses) in operations)
            {
                var operation = paths.GetProperty(path).GetProperty(method);
                Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("summary").GetString()), $"{method} {path} 缺少中文摘要");
                foreach (var name in parameters)
                    Assert.True(AdminUsersApiTests.HasChinese(operation.GetProperty("parameters").EnumerateArray()
                        .Single(p => p.GetProperty("name").GetString() == name).GetProperty("description").GetString()),
                        $"{method} {path} 参数 {name} 缺少中文说明");
                var documented = operation.GetProperty("responses").EnumerateObject().Select(p => int.Parse(p.Name)).ToHashSet();
                foreach (var code in responses) Assert.True(documented.Contains(code), $"{method} {path} 未声明 {code}");
                if (operation.TryGetProperty("requestBody", out var body))
                    Assert.True(AdminUsersApiTests.HasChinese(body.GetProperty("description").GetString()), $"{method} {path} 请求体缺少中文说明");
            }

            var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var type in new[]
                     {
                         typeof(AuthProvidersView), typeof(AuthProviderStatusView), typeof(GoogleLinkStartView), typeof(GoogleLinkView),
                         typeof(AuthUserView), typeof(GoogleLoginAdminView), typeof(GoogleLoginSavedView), typeof(GoogleLoginEffectiveView),
                         typeof(GoogleLoginProblemView), typeof(GoogleLoginSettingsUpdateRequest), typeof(AdminUserGoogleLinkView),
                     })
            {
                Assert.True(schemas.TryGetProperty(type.Name, out var schema), $"Swagger 缺少 {type.Name}");
                Assert.True(AdminUsersApiTests.HasChinese(schema.GetProperty("description").GetString()), $"{type.Name} 缺少中文说明");
                var properties = schema.GetProperty("properties").EnumerateObject().ToArray();
                var expected = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .Where(p => p.Name != "EqualityContract").Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();
                Assert.Equal(expected, properties.Select(p => p.Name).Order().ToArray());
                foreach (var property in properties)
                    Assert.True(AdminUsersApiTests.HasChinese(AdminUsersApiTests.FindDescription(property.Value)), $"{type.Name}.{property.Name} 缺少中文说明");
                // No schema of this feature can carry the client secret back out.
                Assert.DoesNotContain(properties, p => p.Name is "clientSecret" or "credential" && type != typeof(GoogleLoginSettingsUpdateRequest));
            }
        }
        finally { await app.StopAsync(); }
    }

    internal static GoogleLoginSettings Settings(bool enabled = true, string redirect = RedirectA)
        => GoogleLoginRules.Compose(new GoogleLoginOptions
        {
            Enabled = enabled, ClientId = "client-api.apps.googleusercontent.com", ClientSecret = ClientSecret, RedirectUri = redirect,
        }, null);

    private static AuthSessionView Session() => new("session-token-from-google-login", DateTimeOffset.UtcNow.AddDays(30),
        new AuthUserView(Guid.NewGuid(), "g@example.test", "G", "active", [], HasPassword: false, Google: new GoogleLinkView(true, "g***@gmail.com")));

    private static void AssertRedirect(HttpResponseMessage response, string location)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(location, response.Headers.Location!.OriginalString);
    }

    internal static string? Cookie(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(value => value.StartsWith(name + "=", StringComparison.Ordinal))
            : null;

    private static string? CookieValue(HttpResponseMessage response, string name)
        => Cookie(response, name) is { } cookie ? cookie[(name.Length + 1)..cookie.IndexOf(';')] : null;

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"期望 {(int)status}，实际 {(int)response.StatusCode}：{text}");
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>进程内宿主：真实会话中间件 + 默认会话策略 + 全部 Controller；谷歌登录的三个依赖是内存替身。</summary>
    internal sealed class Host : IAsyncDisposable
    {
        internal const string SessionToken = "external-auth-session-token";
        internal static readonly Guid UserId = Guid.Parse("c0000000-0000-0000-0000-0000000000c1");
        internal static void SessionCookie(HttpRequestMessage request) => request.Headers.Add("Cookie", $"{AuthController.CookieName}={SessionToken}");

        private Host(WebApplication app, AuthLoginThrottleTests.CapturingLoggerProvider logs, FakeSettings settings, FakeStore store, FakeOidc oidc,
            McpStoreProxy admin)
        {
            App = app;
            Logs = logs;
            Settings = settings;
            Store = store;
            Oidc = oidc;
            AdminSettings = admin;
            Client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri(app.Urls.Single()) };
        }

        internal WebApplication App { get; }
        internal HttpClient Client { get; }
        internal AuthLoginThrottleTests.CapturingLoggerProvider Logs { get; }
        internal FakeSettings Settings { get; }
        internal FakeStore Store { get; }
        internal FakeOidc Oidc { get; }
        internal McpStoreProxy AdminSettings { get; }
        internal ConcurrentQueue<string> Transcript { get; } = new();

        /// <summary>启动宿主；<paramref name="admin"/> 决定会话用户是否为系统管理员（后台接口的 403）。</summary>
        internal static async Task<Host> StartAsync(bool admin = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(ExternalAuthController).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var logs = new AuthLoginThrottleTests.CapturingLoggerProvider();
            builder.Logging.AddProvider(logs);
            // Same level as src/Jogeoai.Api/appsettings.json: the hosting request log (which carries the query string) stays off.
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

            var (identityStore, identity) = McpStoreProxy.Create<IIdentityStore>();
            identity.Handlers[nameof(IIdentityStore.ValidateSessionAsync)] = args => Task.FromResult(
                (string)args[0]! == SessionToken
                    ? new AuthenticatedRequestContext(new AuthUserView(UserId, "owner@example.test", null, "active",
                        [new(Guid.NewGuid(), "Team", "owner", "active")], HasPassword: false), Guid.NewGuid(), SessionToken)
                    : null);
            var research = DispatchProxy.Create<IResearchStore, ModelVisibilityApiTests.AdminProxy>();
            ((ModelVisibilityApiTests.AdminProxy)(object)research).Admin = admin;
            var settings = new FakeSettings();
            var (adminSettings, adminProxy) = McpStoreProxy.Create<IGoogleLoginSettingsStore>();
            settings.Admin = adminSettings;
            var store = new FakeStore();
            var oidc = new FakeOidc();

            builder.Services.AddSingleton(identityStore);
            builder.Services.AddSingleton(research);
            builder.Services.AddSingleton<IGoogleLoginSettingsStore>(settings);
            builder.Services.AddSingleton<IExternalLoginStore>(store);
            builder.Services.AddSingleton<IGoogleOidcClient>(oidc);
            builder.Services.AddSingleton<ILoginThrottleStore>(new AuthLoginThrottleTests.InMemoryLoginThrottleStore(new LoginThrottleOptions()));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddJogeoaiSessionAuthorization();
            builder.Services.AddControllers().AddApplicationPart(typeof(ExternalAuthController).Assembly)
                .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

            var app = builder.Build();
            app.UseMiddleware<SessionAuthenticationMiddleware>();
            app.UseAuthorization();
            app.MapControllers().RequireJogeoaiSession();
            await app.StartAsync();
            return new Host(app, logs, settings, store, oidc, adminProxy);
        }

        internal async Task<HttpResponseMessage> SendAsync(string method, string path, Action<HttpRequestMessage>? configure = null,
            HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
            configure?.Invoke(request);
            var response = await Client.SendAsync(request);
            Transcript.Enqueue(response.Headers + "\n" + response.Content.Headers + "\n" + await response.Content.ReadAsStringAsync());
            return response;
        }

        /// <summary>发起一次登录流程，返回跳转地址里的 state 与 Cookie 里的浏览器绑定值。</summary>
        internal async Task<(string State, string Browser)> StartAsync(string? returnTo = null)
        {
            using var response = await SendAsync("GET", "/api/v1/auth/google/start" + (returnTo is null ? "" : $"?returnTo={Uri.EscapeDataString(returnTo)}"));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var state = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString();
            return (state, CookieValue(response, ExternalLoginRules.FlowCookieName)!);
        }

        internal Task<HttpResponseMessage> CallbackAsync(string state, string? browser, string? code = Code, string? error = null, bool session = false)
        {
            var query = new List<string> { $"state={Uri.EscapeDataString(state)}" };
            if (code is not null) query.Add($"code={Uri.EscapeDataString(code)}");
            if (error is not null) query.Add($"error={Uri.EscapeDataString(error)}");
            return SendAsync("GET", "/api/v1/auth/google/callback?" + string.Join('&', query), request =>
            {
                var cookies = new List<string>();
                if (browser is not null) cookies.Add($"{ExternalLoginRules.FlowCookieName}={browser}");
                if (session) cookies.Add($"{AuthController.CookieName}={SessionToken}");
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            });
        }

        /// <summary>日志里没有授权码、state、nonce、浏览器绑定值、code_verifier、客户端密钥、会话令牌或谷歌 sub；响应体里也没有授权码与密钥。</summary>
        internal void AssertNothingSecretLeaked(params string[] extra)
        {
            var secrets = Store.Secrets().Concat([Code, ClientSecret, "sub-api", "api@gmail.com"]).Concat(extra).ToArray();
            foreach (var entry in Logs.Entries) AdminUsersSql.AssertNoSecret(entry.Message, secrets);
            foreach (var text in Transcript) AdminUsersSql.AssertNoSecret(text, [Code, ClientSecret, "sub-api"]);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    internal sealed class FakeSettings : IGoogleLoginSettingsStore
    {
        internal GoogleLoginSettings Current { get; set; } = ExternalAuthApiTests.Settings();
        internal IGoogleLoginSettingsStore Admin { get; set; } = null!;

        public Task<GoogleLoginSettings> CurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<GoogleLoginAdminView> GetAdminAsync(CancellationToken cancellationToken = default) => Admin.GetAdminAsync(cancellationToken);

        public Task<GoogleLoginAdminView> SaveAsync(GoogleLoginSettingsUpdateRequest request, AdminActor actor, CancellationToken cancellationToken = default)
            => Admin.SaveAsync(request, actor, cancellationToken);
    }

    /// <summary>内存流程存储：与真实 Store 一样只能取出一次、要求浏览器绑定值相符；账号匹配的结果由测试给定。</summary>
    internal sealed class FakeStore : IExternalLoginStore
    {
        private readonly ConcurrentDictionary<string, (OAuthFlow Flow, string Browser, string Nonce)> flows = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> consumed = new(StringComparer.Ordinal);

        internal List<OAuthFlowRequest> Started { get; } = [];
        internal List<(OAuthFlow Flow, GoogleIdentityClaims Claims, Guid? SessionUser, SessionMetadata Metadata)> Completed { get; } = [];
        internal List<Guid> Unlinked { get; } = [];
        internal Exception? StartError { get; set; }
        internal Exception? UnlinkError { get; set; }
        internal Func<OAuthFlow, ExternalLoginResult> Result { get; set; } = _ => new ExternalLoginResult(ExternalLoginAction.Reject,
            ExternalLoginCodes.Failed, null, null);
        internal GoogleLinkView Link { get; set; } = GoogleLinkView.NotLinked;

        internal IEnumerable<string> Secrets() => flows.SelectMany(pair => new[] { pair.Key, pair.Value.Browser, pair.Value.Nonce, pair.Value.Flow.CodeVerifier });

        public Task<OAuthFlowStart> StartFlowAsync(OAuthFlowRequest request, CancellationToken cancellationToken = default)
        {
            if (StartError is not null) throw StartError;
            Started.Add(request);
            var (state, nonce, verifier, browser) = (ExternalLoginRules.RandomToken(), ExternalLoginRules.RandomToken(), ExternalLoginRules.RandomToken(),
                ExternalLoginRules.RandomToken());
            flows[state] = (new OAuthFlow(Guid.NewGuid(), request.Intent, request.UserId, ExternalLoginRules.Sha256Hex(nonce), verifier,
                request.RedirectUri, request.ReturnTo, request.InviteCode), browser, nonce);
            return Task.FromResult(new OAuthFlowStart(state, nonce, ExternalLoginRules.CodeChallenge(verifier), browser,
                DateTimeOffset.UtcNow + ExternalLoginRules.FlowLifetime));
        }

        public Task<OAuthFlow?> ConsumeFlowAsync(string state, string? browserBinding, CancellationToken cancellationToken = default)
        {
            if (!flows.TryGetValue(state, out var entry) || browserBinding != entry.Browser || !consumed.TryAdd(state, true))
                return Task.FromResult<OAuthFlow?>(null);
            return Task.FromResult<OAuthFlow?>(entry.Flow);
        }

        public Task<ExternalLoginResult> CompleteAsync(OAuthFlow flow, GoogleIdentityClaims claims, Guid? sessionUserId, SessionMetadata metadata,
            CancellationToken cancellationToken = default)
        {
            Completed.Add((flow, claims, sessionUserId, metadata));
            return Task.FromResult(Result(flow));
        }

        public Task UnlinkAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            if (UnlinkError is not null) throw UnlinkError;
            Unlinked.Add(userId);
            return Task.CompletedTask;
        }

        public Task<GoogleLinkView> GetLinkAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(Link);
    }

    internal sealed class FakeOidc : IGoogleOidcClient
    {
        internal List<(string Redirect, string State, string Nonce, string Challenge)> Built { get; } = [];
        internal List<(string Code, string Verifier, string Redirect, string NonceHash)> Redeemed { get; } = [];
        internal Exception? BuildError { get; set; }
        internal Exception? RedeemError { get; set; }

        public Task<string> BuildAuthorizationUrlAsync(GoogleLoginSettings settings, string redirectUri, string state, string nonce, string codeChallenge,
            CancellationToken cancellationToken = default)
        {
            if (BuildError is not null) throw BuildError;
            Built.Add((redirectUri, state, nonce, codeChallenge));
            return Task.FromResult($"https://accounts.google.com/o/oauth2/v2/auth?client_id={settings.ClientId}&redirect_uri={Uri.EscapeDataString(redirectUri)}"
                + $"&state={Uri.EscapeDataString(state)}&nonce={Uri.EscapeDataString(nonce)}&code_challenge={codeChallenge}&code_challenge_method=S256");
        }

        public Task<GoogleIdentityClaims> RedeemAsync(GoogleLoginSettings settings, string code, string codeVerifier, string redirectUri,
            string expectedNonceHash, CancellationToken cancellationToken = default)
        {
            Redeemed.Add((code, codeVerifier, redirectUri, expectedNonceHash));
            if (RedeemError is not null) throw RedeemError;
            return Task.FromResult(new GoogleIdentityClaims("sub-api", "api@gmail.com", true, "API"));
        }
    }
}
