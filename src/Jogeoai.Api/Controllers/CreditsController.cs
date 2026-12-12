namespace Jogeoai.Api.Controllers;

/// <summary>租户共享积分余额与账本查询。</summary>
[ApiController, Route("api/v1/credits")]
public sealed class CreditsController(ICreditStore credits, IResearchStore research, TenantContextResolver tenantContext)
    : ContentControllerBase(tenantContext)
{
    /// <summary>读取当前租户积分余额。</summary>
    [HttpGet, ProducesResponseType<CreditAccountView>(200)]
    public Task<IActionResult> Account(CancellationToken cancellationToken)
        => Execute(async () => Ok(await credits.GetAccountAsync(NonViewer("当前角色无权查看积分余额。").TenantId, cancellationToken)));

    /// <summary>读取积分账本；成员只能查看自己发起的消费。</summary>
    [HttpGet("ledger"), ProducesResponseType<CreditLedgerPage>(200)]
    public Task<IActionResult> Ledger([FromQuery] string? cursor, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
        => Execute(async () =>
        {
            var user = NonViewer("当前角色无权查看积分账本。");
            return Ok(await credits.ListLedgerAsync(user.TenantId, Initiator(user), cursor, limit, cancellationToken));
        });

    /// <summary>按团队时区自然日与操作类型汇总积分消耗（仅 capture）；viewer 无权查看，成员只统计自己发起的消费。</summary>
    /// <param name="from">起始自然日（yyyy-MM-dd，含）；默认结束日前 29 天。</param>
    /// <param name="to">结束自然日（yyyy-MM-dd，含）；默认团队时区的今天，跨度最长 366 天。</param>
    /// <param name="timeZone">IANA 时区；默认最早创建的启用品牌时区，没有品牌时为 Asia/Shanghai。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("usage"), ProducesResponseType<CreditUsageView>(200)]
    public Task<IActionResult> Usage([FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? timeZone,
        CancellationToken cancellationToken = default)
        => Execute(async () =>
        {
            var user = NonViewer("当前角色无权查看积分用量。");
            var request = new CreditUsageRequest(ParseDay(from, "from"), ParseDay(to, "to"),
                string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim());
            return Ok(await credits.UsageAsync(user.TenantId, Initiator(user), request, cancellationToken));
        });

    private (Guid TenantId, Guid UserId, string Role) NonViewer(string message)
    {
        var user = RequireUser();
        return user.Role.Equals("viewer", StringComparison.OrdinalIgnoreCase) ? throw new CollectorStoreException("CONTENT_FORBIDDEN", message, 403) : user;
    }

    // owner / admin 查看全团队；成员只看自己发起的消费。
    private static Guid? Initiator((Guid TenantId, Guid UserId, string Role) user) => user.Role.Equals("owner", StringComparison.OrdinalIgnoreCase)
        || user.Role.Equals("admin", StringComparison.OrdinalIgnoreCase) ? null : user.UserId;

    private static DateOnly? ParseDay(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new CollectorStoreException("INVALID_TIME_RANGE", $"{key} 必须是 yyyy-MM-dd 格式的日期。", 400);
        return day;
    }

    /// <summary>
    /// 系统管理员为租户幂等入账；普通租户成员不可调用。新入账时写一条后台审计记录（credit.grant，原因沿用请求中的 reason）；
    /// 相同外部流水号的重放直接返回原记录，不再写审计。
    /// </summary>
    [HttpPost("/api/v1/admin/tenants/{tenantId:guid}/credits/grants"), ProducesResponseType<CreditLedgerEntryView>(201)]
    [TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
    public Task<IActionResult> Grant(Guid tenantId, [FromBody] CreditGrantRequest request, CancellationToken cancellationToken)
        => Execute(async () =>
        {
            var user = RequireUser();
            if (!await research.IsSystemAdministratorAsync(user.UserId, cancellationToken))
                throw new CollectorStoreException("ADMIN_REQUIRED", "需要系统管理员权限。", 403);
            return StatusCode(201, await credits.GrantAsync(tenantId, request.Amount, request.ExternalReference, AdminActorFactory.From(HttpContext), request.Reason,
                cancellationToken));
        });
}

/// <summary>系统管理员积分入账请求。</summary>
/// <param name="Amount">入账积分数。</param>
/// <param name="ExternalReference">外部幂等流水号。</param>
/// <param name="Reason">入账原因。</param>
public sealed record CreditGrantRequest(decimal Amount, string ExternalReference, string Reason);
