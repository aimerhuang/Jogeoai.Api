namespace Jogeoai.Api.Controllers;

/// <summary>管理系统级品牌研究 Provider 配置。</summary>
[ApiController, Route("api/v1/research/providers")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class ResearchProvidersController(IResearchStore store) : ControllerBase
{
    /// <summary>列出已配置的 Provider 元数据，不返回密钥。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<IReadOnlyList<ResearchProviderSettingsView>>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<IReadOnlyList<ResearchProviderSettingsView>>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, store, cancellationToken) is { } failure) return failure;
        return Ok(await store.ListProviderSettingsAsync(cancellationToken));
    }

    /// <summary>保存一个系统级 Provider 配置。</summary>
    /// <param name="provider">Provider 标识，如 openai-compatible。</param>
    /// <param name="request">模型、地址、凭据和运行开关。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{provider}"), ProducesResponseType(204), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<IActionResult> Save(string provider, [FromBody] SaveResearchProviderSettingsRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, store, cancellationToken) is { } failure) return failure;
        try
        {
            await store.SaveProviderSettingsAsync(provider, request, cancellationToken);
            return NoContent();
        }
        catch (ArgumentException exception) { return BadRequest(new { error = new { code = "INVALID_PROVIDER_SETTINGS", message = exception.Message } }); }
    }
}
