namespace Jogeoai.Api.Controllers;

/// <summary>查询单次检测。</summary>
[ApiController, Route("api/v1/visibility-checks")]
public sealed class VisibilityChecksController(ICloroVisibilityStore store, IAnalyticsQueryStore analytics,
    TenantContextResolver tenantContext) : JogeoaiController
{
    /// <summary>返回当前租户的一条检测及其引用；系统管理员的测试回答返回 404。</summary>
    /// <param name="checkId">检查标识。</param>
    /// <param name="snapshotToken">可选的分析快照令牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{checkId:guid}"), ProducesResponseType<CloroVisibilityCheckView>(200), ProducesResponseType(400), ProducesResponseType(404)]
    [AdminViewReadable(AdminViewArea.Monitoring)]
    public Task<IActionResult> Get(Guid checkId, [FromQuery] string? snapshotToken, CancellationToken cancellationToken) => Found(async () =>
    {
        var tenantId = tenantContext.Resolve(HttpContext);
        if (await analytics.CheckDetailAsync(tenantId, checkId, AnalyticsCollectionScope.RequirePublicSnapshot(snapshotToken), cancellationToken) is not { } detail) return null;
        var legacy = await store.GetCheckAsync(tenantId, checkId, cancellationToken);
        return legacy is null ? detail : legacy with { Analysis = detail.Analysis };
    }, notFound: "Check 不存在。");
}
