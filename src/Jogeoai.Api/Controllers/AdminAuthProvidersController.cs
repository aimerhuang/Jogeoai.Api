namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台「登录方式」：谷歌登录的开关、客户端 ID、客户端密钥（只写不读）与回调地址（迁移 085，design §8）。保存后本实例立即生效，
/// 其他实例最多 30 秒；后台没有保存的项沿用配置文件 <c>Auth:Google:*</c>。回调地址要先在谷歌控制台登记，域名要与用户访问的站点一致。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何读写之前完成。
/// 迁移 085 未执行时两个接口返回 503 EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED。响应与审计都不含客户端密钥。
/// </summary>
/// <param name="settings">谷歌登录配置。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/auth-providers/google"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminAuthProvidersController(IGoogleLoginSettingsStore settings, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 读取谷歌登录配置：后台保存的值（客户端 ID、密钥提示、回调地址、开关、保存时间；从未保存时为空）与当前生效的值（每项注明来源、
    /// 是否可用以及不可用的原因），以及回调地址必须使用的路径。不返回客户端密钥。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">保存值与生效值。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">不是系统管理员（ADMIN_REQUIRED）。</response>
    /// <response code="503">迁移 085 尚未部署（EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED）。</response>
    [HttpGet, ProducesResponseType<GoogleLoginAdminView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<GoogleLoginAdminView>> Get(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => settings.GetAdminAsync(cancellationToken));
    }

    /// <summary>
    /// 保存谷歌登录配置并返回保存后的配置。各字段省略表示保留原值；客户端 ID、回调地址、客户端密钥传空字符串表示清除后台的值（回落到配置文件）。
    /// 打开开关但生效值仍不完整时照常保存，生效值的 problems 说明缺什么。每次实际变更写一条后台审计（auth_provider.google.update，
    /// 摘要只有开关、客户端 ID、回调地址与密钥提示）；没有变化时不写。
    /// 错误：400 INVALID_REDIRECT_URI（回调地址不是绝对地址、带查询或片段、路径不是 /api/v1/auth/google/callback，或非本机地址用了 http）、
    /// 400 INVALID_CLIENT_CREDENTIAL（客户端 ID 超过 255 或密钥超过 512 个字符，或含空白 / 非 ASCII 字符）、400 INVALID_REASON（原因超过 500 字符）。
    /// </summary>
    /// <param name="request">要保存的配置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">保存后的配置。</response>
    /// <response code="400">参数不合法。</response>
    /// <response code="401">未登录（AUTHENTICATION_REQUIRED）。</response>
    /// <response code="403">不是系统管理员（ADMIN_REQUIRED）。</response>
    /// <response code="503">迁移 085 尚未部署（EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED）。</response>
    [HttpPut, ProducesResponseType<GoogleLoginAdminView>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<GoogleLoginAdminView>> Update([FromBody] GoogleLoginSettingsUpdateRequest? request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null) return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        return await Query(() => settings.SaveAsync(request, AdminActorFactory.From(HttpContext), cancellationToken));
    }
}
