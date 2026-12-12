namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台租户管理：查询租户、查看详情、冻结 / 恢复租户、调整成员角色或状态、把已有注册用户加入租户。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读写之前完成；
/// 租户不存在或已删除返回 404 TENANT_NOT_FOUND。三个写操作的原因必填，对内部流程使用的系统租户一律返回 409 TENANT_PROTECTED；
/// 每个真正产生变更的写操作写一条后台审计记录（目标类型 tenant，迁移 072；未迁移时照常执行、不写审计），无变化与校验失败不写。
/// 管理员自己的租户被冻结时本控制器的写接口仍然可用。
/// </summary>
/// <param name="store">租户管理存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/tenants")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class AdminTenantsController(IAdminTenantStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>
    /// 按创建时间倒序（同一时间按租户标识倒序）分页查询租户，不含已删除的租户；各筛选条件可单独或组合使用。
    /// 每行带所有者、生效套餐与到期状态、积分、品牌 / 提问 / 成员的用量与上限、最近 7 天的检测数和 App 渠道是否开放。
    /// 翻页使用上一页返回的 nextCursor。参数非法返回 400：limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR，
    /// 其余（q 超过 200 字符、status / expiry 取值非法、expiringWithinDays 超出 1–90、memberEmail 格式无效、planCode 不存在）为 INVALID_QUERY；
    /// tenantId 不是合法 GUID、appChannelOpen 不是布尔值、limit 不是整数时返回框架默认的 400。
    /// </summary>
    /// <param name="q">搜索词：对租户名做不区分大小写的包含匹配，最多 200 字符。</param>
    /// <param name="tenantId">租户标识精确匹配。</param>
    /// <param name="memberEmail">成员邮箱精确匹配（不区分大小写）：返回该用户所属的全部租户，包括成员关系已停用的。</param>
    /// <param name="status">租户状态：active（正常）或 frozen（已冻结）。</param>
    /// <param name="planCode">生效套餐编码；付费套餐已到期但尚未被降级的按 free_trial 匹配。</param>
    /// <param name="expiry">到期筛选：expired（付费套餐到期后尚未续费）或 expiring（付费套餐将在 expiringWithinDays 天内到期）。</param>
    /// <param name="expiringWithinDays">即将到期的天数窗口，1–90，默认 7；只在 expiry 为 expiring 时生效。</param>
    /// <param name="appChannelOpen">是否开放 App 渠道：true 或 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<AdminTenantPage>(200), ProducesResponseType(400), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<AdminTenantPage>> List([FromQuery] string? q, [FromQuery] Guid? tenantId, [FromQuery] string? memberEmail,
        [FromQuery] string? status, [FromQuery] string? planCode, [FromQuery] string? expiry, [FromQuery] int? expiringWithinDays,
        [FromQuery] bool? appChannelOpen, [FromQuery] string? cursor, [FromQuery] int? limit,
        CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(new AdminTenantListQuery(q, tenantId, memberEmail, status, planCode, expiry,
            expiringWithinDays, appChannelOpen, cursor, limit), cancellationToken));
    }

    /// <summary>
    /// 读取租户详情：基础信息（冻结中的租户带本次冻结的时间、原因和操作人）、成员（最多 200 条，另返回总数）、订阅与配额
    /// （与后台订阅接口相同；没有订阅记录的租户为空）、积分账户与最近 10 条账本记录、旗下品牌（最多 200 条，另返回总数）和已开启的特性。
    /// 各部分分别读取，不要求来自同一个快照。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("{tenantId:guid}"), ProducesResponseType<AdminTenantDetailView>(200), ProducesResponseType(401), ProducesResponseType(403)]
    [ProducesResponseType(404), ProducesResponseType(503)]
    public async Task<ActionResult<AdminTenantDetailView>> Get(Guid tenantId, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.GetAsync(tenantId, cancellationToken));
    }

    /// <summary>
    /// 冻结或恢复租户，在该租户成员的下一次请求生效。冻结后成员照常登录和查看，租户侧的写操作返回 403 TENANT_FROZEN，
    /// 自动监控时隙被跳过且不预留积分，已经在途的任务照常跑完并结算；恢复后不补采冻结期间的时隙。只改租户状态，
    /// 不动计划、令牌、会话和订阅。提交与当前相同的状态返回成功、不做改动、不写审计。
    /// 错误：400 INVALID_STATUS / INVALID_REASON；404 TENANT_NOT_FOUND；409 TENANT_PROTECTED（系统租户）、
    /// TENANT_STATUS_NOT_SWITCHABLE（当前状态既不是 active 也不是 frozen）。审计动作码 tenant.freeze / tenant.unfreeze。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="request">目标状态（active 或 frozen）与必填原因（1–500 字符）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{tenantId:guid}/status"), ProducesResponseType<AdminTenantStatusResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<AdminTenantStatusResult>> SetStatus(Guid tenantId, [FromBody] AdminTenantStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.SetStatusAsync(tenantId, request ?? new AdminTenantStatusRequest(null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 调整成员的角色或状态，一次只改一项（role 与 status 恰好给一个）。停用成员时在同一事务内吊销该用户在这个租户创建的全部有效
    /// MCP 令牌，恢复后不还原；恢复成员重新占用名额，超出生效套餐的成员上限时需要声明 allowExceedMemberLimit。
    /// 提交与当前相同的值返回成功、不做改动、不写审计。
    /// 错误：400 INVALID_MEMBER_UPDATE / INVALID_ROLE / INVALID_STATUS / INVALID_REASON；404 TENANT_NOT_FOUND、
    /// MEMBER_NOT_FOUND（用户不存在或不是该租户的成员）；409 TENANT_PROTECTED（系统租户）、LAST_TENANT_OWNER（降级或停用最后一个
    /// active owner）、LAST_ACTIVE_MEMBERSHIP（停用用户唯一可用的成员关系，停用后将无法登录）、PLAN_LIMIT_EXCEEDED（恢复时超出成员上限
    /// 且未声明允许超限）；503 SUBSCRIPTION_SCHEMA_NOT_MIGRATED（迁移 024 未执行）。
    /// 审计动作码 tenant.member.role_change / tenant.member.suspend / tenant.member.restore。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="userId">成员的用户标识。</param>
    /// <param name="request">新角色或新状态、必填原因（1–500 字符）与可选的超限声明。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPatch("{tenantId:guid}/members/{userId:guid}"), ProducesResponseType<AdminTenantMemberResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<AdminTenantMemberResult>> UpdateMember(Guid tenantId, Guid userId,
        [FromBody] AdminTenantMemberUpdateRequest request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.UpdateMemberAsync(tenantId, userId, request ?? new AdminTenantMemberUpdateRequest(null, null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }

    /// <summary>
    /// 把已有注册用户加入租户（userId 与 email 恰好给一个），直接成为 active 成员，不发邮件；冻结中的租户也可以加成员。
    /// 超出生效套餐的成员上限时需要声明 allowExceedMemberLimit。加入后该用户属于多个团队时，直接调用接口需要带 X-Tenant-Id 请求头。
    /// 错误：400 INVALID_MEMBER_TARGET（userId 与 email 都给或都没给，或邮箱格式无效）/ INVALID_ROLE / INVALID_REASON；
    /// 404 TENANT_NOT_FOUND / USER_NOT_FOUND；409 TENANT_PROTECTED（系统租户）、USER_NOT_ACTIVE（账号不是 active）、
    /// MEMBER_ALREADY_EXISTS（已是成员，任何状态）、PLAN_LIMIT_EXCEEDED（超出成员上限且未声明允许超限）；
    /// 503 SUBSCRIPTION_SCHEMA_NOT_MIGRATED（迁移 024 未执行）。审计动作码 tenant.member.add。
    /// </summary>
    /// <param name="tenantId">租户标识。</param>
    /// <param name="request">目标用户（标识或邮箱二选一）、角色、必填原因（1–500 字符）与可选的超限声明。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("{tenantId:guid}/members"), ProducesResponseType<AdminTenantMemberResult>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<AdminTenantMemberResult>> AddMember(Guid tenantId, [FromBody] AdminTenantMemberAddRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.AddMemberAsync(tenantId, request ?? new AdminTenantMemberAddRequest(null, null, null, null),
            AdminActorFactory.From(HttpContext), cancellationToken));
    }
}
