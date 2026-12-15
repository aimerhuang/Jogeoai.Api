using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jogeoai.Api;
using Jogeoai.Api.Authorization;
using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 后台「登录方式」接口（<see cref="AdminAuthProvidersController"/>，design §8.2）不连数据库的契约：未登录 401、非系统管理员 403 且都不调用 Store、
/// 系统管理员读写透传（操作人、请求体）、校验与迁移错误码原样返回、响应不含密钥、冻结豁免与只读视角不放行的标注。
/// 保存值与生效值的合成、清除与保留密钥、审计摘要见 <c>ExternalLoginSqlTests</c>；修改回调地址后新流程用新值、进行中的流程用发起时的值见
/// <see cref="ExternalAuthApiTests.AChangedRedirectUriAppliesToNewFlowsWhileAFlowInProgressKeepsItsOwn"/>。
/// </summary>
public sealed class AdminAuthProvidersApiTests
{
    private const string Path = "/api/v1/admin/auth-providers/google";

    [Fact]
    public void TheControllerIsAdministratorOnlyFreezeExemptAndNeverReadableInTheAdminView()
    {
        var type = typeof(AdminAuthProvidersController);
        Assert.Equal(TenantFreezeExemption.SystemAdministrator, type.GetCustomAttribute<TenantFreezeExemptAttribute>()!.Reason);
        Assert.Equal("api/v1/admin/auth-providers/google", type.GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>()!.Template);
        foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            Assert.Null(method.GetCustomAttribute<AdminViewReadableAttribute>());
            Assert.Null(method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>());
        }
    }

    [Fact]
    public async Task WithoutASessionOrAsANonAdministratorNothingIsReadOrWritten()
    {
        await using (var host = await ExternalAuthApiTests.Host.StartAsync())
        {
            using (var response = await host.SendAsync("GET", Path))
                await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
            using (var response = await host.SendAsync("PUT", Path, content: Json(new { enabled = true })))
                await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
            Assert.Empty(host.AdminSettings.Calls);
        }
        await using (var host = await ExternalAuthApiTests.Host.StartAsync(admin: false))
        {
            using (var response = await host.SendAsync("GET", Path, ExternalAuthApiTests.Host.SessionCookie))
                await AssertErrorAsync(response, HttpStatusCode.Forbidden, "ADMIN_REQUIRED");
            using (var response = await host.SendAsync("PUT", Path, ExternalAuthApiTests.Host.SessionCookie, Json(new { enabled = true })))
                await AssertErrorAsync(response, HttpStatusCode.Forbidden, "ADMIN_REQUIRED");
            Assert.Empty(host.AdminSettings.Calls);
        }
    }

    [Fact]
    public async Task AdministratorsReadAndSaveWithoutTheSecretComingBack()
    {
        await using var host = await ExternalAuthApiTests.Host.StartAsync();
        var view = View();
        host.AdminSettings.Handlers[nameof(IGoogleLoginSettingsStore.GetAdminAsync)] = _ => Task.FromResult(view);
        host.AdminSettings.Handlers[nameof(IGoogleLoginSettingsStore.SaveAsync)] = _ => Task.FromResult(view);

        using (var response = await host.SendAsync("GET", Path, ExternalAuthApiTests.Host.SessionCookie))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(["effective", "expectedCallbackPath", "saved"], body.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal("****abcd", body.RootElement.GetProperty("saved").GetProperty("credentialHint").GetString());
            Assert.Equal(ExternalLoginRules.CallbackPath, body.RootElement.GetProperty("expectedCallbackPath").GetString());
        }

        const string secret = "GOCSPX-posted-secret-abcd";
        using (var response = await host.SendAsync("PUT", Path, ExternalAuthApiTests.Host.SessionCookie,
                   Json(new { enabled = true, clientId = "id-1", redirectUri = ExternalAuthApiTests.RedirectA, clientSecret = secret, reason = "切换测试域名" })))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(secret, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, response.Headers.ToString(), StringComparison.Ordinal);
        }
        var call = host.AdminSettings.Calls.Last(item => item.Method == nameof(IGoogleLoginSettingsStore.SaveAsync));
        Assert.Equal(new GoogleLoginSettingsUpdateRequest(true, "id-1", ExternalAuthApiTests.RedirectA, secret, "切换测试域名"), call.Args[0]);
        Assert.Equal(ExternalAuthApiTests.Host.UserId, ((AdminActor)call.Args[1]!).UserId);
        foreach (var entry in host.Logs.Entries) AdminUsersSql.AssertNoSecret(entry.Message, [secret]);

        // Omitted fields stay null (= keep); an empty body object is a valid "change nothing".
        using (var response = await host.SendAsync("PUT", Path, ExternalAuthApiTests.Host.SessionCookie, Json(new { })))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new GoogleLoginSettingsUpdateRequest(),
            host.AdminSettings.Calls.Last(item => item.Method == nameof(IGoogleLoginSettingsStore.SaveAsync)).Args[0]);
    }

    [Theory]
    [InlineData(GoogleLoginRules.InvalidRedirectUriCode, 400)]
    [InlineData(GoogleLoginRules.InvalidClientCredentialCode, 400)]
    [InlineData("INVALID_REASON", 400)]
    [InlineData(ExternalLoginCodes.SchemaNotMigrated, 503)]
    public async Task StoreErrorsKeepTheirCodes(string code, int status)
    {
        await using var host = await ExternalAuthApiTests.Host.StartAsync();
        host.AdminSettings.Handlers[nameof(IGoogleLoginSettingsStore.SaveAsync)] = _ => throw new CollectorStoreException(code, "说明", status);
        host.AdminSettings.Handlers[nameof(IGoogleLoginSettingsStore.GetAdminAsync)] = _ => throw new CollectorStoreException(code, "说明", status);
        using (var response = await host.SendAsync("PUT", Path, ExternalAuthApiTests.Host.SessionCookie,
                   Json(new { redirectUri = "http://evil.example/api/v1/auth/google/callback" })))
            await AssertErrorAsync(response, (HttpStatusCode)status, code);
        if (status == 503)
            using (var response = await host.SendAsync("GET", Path, ExternalAuthApiTests.Host.SessionCookie))
                await AssertErrorAsync(response, HttpStatusCode.ServiceUnavailable, code);
    }

    [Fact]
    public async Task AMissingBodyIsRejectedBeforeTheStore()
    {
        await using var host = await ExternalAuthApiTests.Host.StartAsync();
        using (var response = await host.SendAsync("PUT", Path, ExternalAuthApiTests.Host.SessionCookie,
                   new StringContent("null", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(host.AdminSettings.Calls, item => item.Method == nameof(IGoogleLoginSettingsStore.SaveAsync));
    }

    private static GoogleLoginAdminView View() => new(
        new GoogleLoginSavedView(true, "id-1", "****abcd", ExternalAuthApiTests.RedirectA, DateTimeOffset.UtcNow),
        new GoogleLoginEffectiveView(true, "admin", true, "admin", true, "admin", ExternalAuthApiTests.RedirectA, "admin", true, []),
        ExternalLoginRules.CallbackPath);

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"期望 {(int)status}，实际 {(int)response.StatusCode}：{text}");
        using var body = JsonDocument.Parse(text);
        Assert.Equal(code, body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}
