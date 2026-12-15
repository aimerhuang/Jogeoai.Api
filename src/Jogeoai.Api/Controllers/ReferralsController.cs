namespace Jogeoai.Api.Controllers;

/// <summary>
/// 当前团队的邀请链接与邀请奖励记录（迁移 082）。仅团队所有者（owner）或管理员（admin）可读，其他角色返回 403 CONTENT_FORBIDDEN；
/// 迁移未执行时返回 503 REFERRAL_SCHEMA_NOT_MIGRATED。奖励规则（2026-12-14 修订）：被邀请人注册成功时判定；每个新用户都给邀请方团队发放，
/// 不限次数、不限邀请方套餐；只发给新 IP（注册 IP 从未出现在本平台任何会话中）；积分进入邀请方团队余额。只读视角（077）不放行。
/// </summary>
[ApiController, Route("api/v1/referrals")]
public sealed class ReferralsController(IReferralStore store, TenantContextResolver tenantContext) : ContentControllerBase(tenantContext)
{
    /// <summary>
    /// 读取团队邀请概况：邀请码（前端据此拼注册链接）、奖励是否开启、每次奖励积分、已获次数与累计积分、已邀请人数。
    /// 团队还没有邀请码时本次读取会生成一个，之后不变。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">邀请概况。</response>
    /// <response code="403">当前角色不是 owner / admin（CONTENT_FORBIDDEN）。</response>
    /// <response code="503">迁移 082 未执行（REFERRAL_SCHEMA_NOT_MIGRATED）。</response>
    [HttpGet("me"), ProducesResponseType<ReferralSummaryView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public Task<IActionResult> Summary(CancellationToken cancellationToken)
        => Execute(async () =>
        {
            var user = OwnerOrAdmin();
            return Ok(await store.GetSummaryAsync(user.TenantId, user.UserId, cancellationToken));
        });

    /// <summary>分页读取通过本团队邀请码注册的记录（被邀请人邮箱脱敏），按注册时间倒序。</summary>
    /// <param name="cursor">上一页返回的 nextCursor；首页省略。</param>
    /// <param name="limit">每页条数，1–100，默认 20。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <response code="200">邀请记录分页。</response>
    /// <response code="400">游标无效（INVALID_CURSOR）。</response>
    /// <response code="403">当前角色不是 owner / admin（CONTENT_FORBIDDEN）。</response>
    /// <response code="503">迁移 082 未执行（REFERRAL_SCHEMA_NOT_MIGRATED）。</response>
    [HttpGet("invitations"), ProducesResponseType<ReferralInvitationPage>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(503)]
    public Task<IActionResult> Invitations([FromQuery] string? cursor, [FromQuery] int limit = 20, CancellationToken cancellationToken = default)
        => Execute(async () => Ok(await store.ListInvitationsAsync(OwnerOrAdmin().TenantId, cursor, limit, cancellationToken)));

    private (Guid TenantId, Guid UserId, string Role) OwnerOrAdmin()
    {
        var user = RequireUser();
        if (!user.Role.Equals("owner", StringComparison.OrdinalIgnoreCase) && !user.Role.Equals("admin", StringComparison.OrdinalIgnoreCase))
            throw new CollectorStoreException("CONTENT_FORBIDDEN", "只有团队所有者或管理员可以查看邀请链接。", 403);
        return user;
    }
}
