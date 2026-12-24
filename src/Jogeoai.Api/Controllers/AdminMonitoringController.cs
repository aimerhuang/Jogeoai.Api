namespace Jogeoai.Api.Controllers;

/// <summary>
/// 后台全平台任务大盘与计划时隙监控：实时的排队、执行与分析数量，窗口内的成功率与失败原因，
/// 轮次列表，某一天的计划时隙与当天汇总，以及逾期未生成时隙的计划（以上四个查询只读，不写审计）；
/// 另有「全局补采」（POST backfill-today）对全部活动品牌补采当前周期还缺的组合，实际下发时写一条审计。
/// 仅系统管理员可用：未登录 401 AUTHENTICATION_REQUIRED、非系统管理员 403 ADMIN_REQUIRED，权限校验在任何数据读取之前完成。
/// 只统计未删除的租户；includeSystemTenants 默认为 false，此时排除全部系统租户（免费体检、网页采集验证题、公开榜单）。
/// 参数非法返回 400：limit 超出 1–100 为 INVALID_LIMIT，游标无法解析为 INVALID_CURSOR，其余取值错误为 INVALID_QUERY；
/// tenantId、siteId 不是合法 GUID，布尔值、整数、小数或时间无法解析时返回框架默认的 400。tenantId、siteId 查不到时返回空结果，不是 404。
/// 不依赖新表，没有 503；口碑表（迁移 038）未迁移时口碑判定的分析中数量为 0。
/// </summary>
/// <param name="store">任务监控存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
/// <param name="backfill">「全局补采」服务。</param>
[ApiController, Route("api/v1/admin/monitoring")]
public sealed class AdminMonitoringController(IAdminMonitoringStore store, IResearchStore adminStore, IGlobalBackfillTodayService backfill)
    : JogeoaiController
{
    /// <summary>
    /// 任务大盘概览：实时部分（排队中、执行中、规则解析与口碑判定的分析中、进行中的轮次与租户、最早排队时间）与窗口部分
    /// （已完成、失败、未采集、成功率、桌面网页采集器失败的任务数、备用补采的任务数、失败原因前 10），两部分都先按平台、再按渠道（api、app、web）分组。
    /// 排队中、执行中的判定与租户侧「任务透视」相同；不套用模型显示开关和渠道开关，Cloro 移动网页的检测并入同一平台的 api 渠道。
    /// 实时部分最多缓存 10 秒，窗口部分最多缓存 60 秒；part=live 时只返回实时部分（window 为空），供轮询使用。
    /// window 或 part 取值非法返回 400 INVALID_QUERY（part=live 时也校验 window）。
    /// </summary>
    /// <param name="window">统计窗口：today（北京时间当天 0 点到次日 0 点，默认）、24h（最近 24 小时）、7d（最近 7 天）。</param>
    /// <param name="includeSystemTenants">是否计入系统租户，默认 false。</param>
    /// <param name="part">返回范围：all（默认，实时与窗口都返回）或 live（只返回实时部分）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("overview"), ProducesResponseType<AdminMonitoringOverview>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403)]
    public async Task<ActionResult<AdminMonitoringOverview>> Overview([FromQuery] string? window,
        [FromQuery] bool includeSystemTenants = false, [FromQuery] string? part = null, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.GetOverviewAsync(new AdminMonitoringOverviewQuery(window, includeSystemTenants, part),
            cancellationToken));
    }

    /// <summary>
    /// 轮次列表：按创建时间倒序（同一时间按轮次标识倒序）游标分页。各筛选条件可单独或组合使用。
    /// 不传时间范围时，state=active 不限时间，其余默认最近 24 小时；只传一个时另一个按 24 小时补齐；跨度不超过 7 天。
    /// 检测数取轮次行上的汇总列：桌面网页轮次的失败按采集任务计、包含仍会重试的任务，所以进行中的桌面网页轮次失败偏大、未结束偏小。
    /// 平台、渠道、Provider 与备用补采同时筛选时，要求是同一平台的检测满足。
    /// 参数错误（state / status / provider / platform / channel 取值非法、minFailureRate 超出 0–1 或与 state=active 同传、stuckMinutes 超出 1–14400
    /// 或与 state=finished 同传、两者同传、from 不早于 to、跨度超过 7 天）返回 400 INVALID_QUERY；status 与 state 交集为空时返回空页。
    /// </summary>
    /// <param name="state">状态范围：active（默认，queued 与 running）、finished（succeeded、partial_failed、failed、cancelled）、all。</param>
    /// <param name="status">轮次状态，可重复传多个：queued、running、succeeded、partial_failed、failed、cancelled；与 state 取交集。</param>
    /// <param name="tenantId">租户精确匹配；传了系统租户时不受 includeSystemTenants 影响。</param>
    /// <param name="siteId">品牌精确匹配。</param>
    /// <param name="provider">Provider：7 个 API Provider、app_collector、web_collector（网页端采集）或 domestic_collector（桌面网页采集）之一；轮次里任意一条检测由它采集即命中。</param>
    /// <param name="minFailureRate">失败率下限（0–1，含边界），只看已结束且检测总数大于 0 的轮次；失败率 =（检测总数 − 成功）÷ 检测总数，未采集也算失败。</param>
    /// <param name="stuckMinutes">卡住超过 N 分钟（1–14400 的整数）：只看创建时间早于 N 分钟前的进行中轮次。</param>
    /// <param name="from">创建时间下限（含），ISO 8601。</param>
    /// <param name="to">创建时间上限（不含），ISO 8601。</param>
    /// <param name="includeSystemTenants">是否包含系统租户，默认 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="platform">平台代码（模型引擎代码），例如 doubao；轮次里有该平台的目标即命中。</param>
    /// <param name="channel">渠道：api（国外平台与官方接口）、app 或 web（网页端）；轮次里任意一条检测由它采集即命中，任务转备用后以最终渠道为准。</param>
    /// <param name="backupOnly">只看含备用补采任务的轮次，默认 false。</param>
    [HttpGet("runs"), ProducesResponseType<AdminMonitoringRunPage>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403)]
    public async Task<ActionResult<AdminMonitoringRunPage>> Runs([FromQuery] string? state, [FromQuery] string[]? status,
        [FromQuery] Guid? tenantId, [FromQuery] Guid? siteId, [FromQuery] string? provider, [FromQuery] decimal? minFailureRate,
        [FromQuery] int? stuckMinutes, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] bool includeSystemTenants = false, [FromQuery] string? cursor = null, [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default, [FromQuery] string? platform = null, [FromQuery] string? channel = null,
        [FromQuery] bool backupOnly = false)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListRunsAsync(new AdminMonitoringRunsQuery(state, status, tenantId, siteId, provider,
            minFailureRate, stuckMinutes, from, to, includeSystemTenants, cursor, limit, platform, channel, backupOnly), cancellationToken));
    }

    /// <summary>
    /// 某一天（北京时间，按时隙的物化时间归日）的计划时隙：当天汇总（计划类型 × 执行结果、跳过原因分布、异常租户前 50 与总数、
    /// 此刻逾期的计划数）加按物化时间倒序（同一时间按时隙标识倒序）的游标分页列表。汇总只受 date 和 includeSystemTenants 影响，
    /// 不受其余筛选项影响，最多缓存 30 秒；列表不缓存。执行结果共 9 种：pending、overdue（待处理已满 15 分钟）、skipped、running、
    /// succeeded、partial_failed、failed、not_collected、completed（已完成但没有关联轮次）。被跳过的时隙只有原因码在「正常跳过」名单
    /// （MONITORING_NOT_DUE、MONITORING_ALREADY_COLLECTED、INITIAL_RUN_ALREADY_EXECUTED、SCHEDULE_DISABLED、PLAN_RETIRED）内才不算异常。
    /// 参数错误（date 格式不对、早于 30 天前或晚于今天，kind / outcome 取值非法，skipCode 超过 64 个字符）返回 400 INVALID_QUERY。
    /// </summary>
    /// <param name="date">北京时间日期 yyyy-MM-dd，默认今天，最早 30 天前。</param>
    /// <param name="kind">计划类型：daily（每日监控主计划）、domestic（国内平台计划）、app 与 web（已退役，只出现在历史时隙）、custom（自定义计划）。</param>
    /// <param name="outcome">执行结果，可重复传多个：pending、overdue、skipped、running、succeeded、partial_failed、failed、not_collected、completed。</param>
    /// <param name="skipCode">跳过原因码（1–64 个字符，区分大小写），只匹配被跳过的时隙。</param>
    /// <param name="problemOnly">只看异常时隙，默认 false。</param>
    /// <param name="tenantId">租户精确匹配；传了系统租户时列表不受 includeSystemTenants 影响。</param>
    /// <param name="siteId">品牌精确匹配。</param>
    /// <param name="includeSystemTenants">是否包含系统租户，默认 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("schedule-slots"), ProducesResponseType<AdminMonitoringSlotPage>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403)]
    public async Task<ActionResult<AdminMonitoringSlotPage>> ScheduleSlots([FromQuery] string? date, [FromQuery] string? kind,
        [FromQuery] string[]? outcome, [FromQuery] string? skipCode, [FromQuery] bool problemOnly = false, [FromQuery] Guid? tenantId = null,
        [FromQuery] Guid? siteId = null, [FromQuery] bool includeSystemTenants = false, [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListScheduleSlotsAsync(new AdminMonitoringSlotsQuery(date, kind, outcome, skipCode, problemOnly,
            tenantId, siteId, includeSystemTenants, cursor, limit), cancellationToken));
    }

    /// <summary>
    /// 逾期未生成时隙的计划：已启用且下一个时隙时间早于当前时间 15 分钟以上，逾期最久的在前（同一时间按计划标识），游标分页。
    /// kind、tenantId、siteId 都不传时，总条数等于时隙汇总里的逾期计划数。kind 取值非法返回 400 INVALID_QUERY。
    /// </summary>
    /// <param name="kind">计划类型：daily（每日监控主计划）、domestic（国内平台计划）、app 与 web（已退役，只出现在历史时隙）、custom（自定义计划）。</param>
    /// <param name="tenantId">租户精确匹配；传了系统租户时不受 includeSystemTenants 影响。</param>
    /// <param name="siteId">品牌精确匹配。</param>
    /// <param name="includeSystemTenants">是否包含系统租户，默认 false。</param>
    /// <param name="cursor">上一页返回的游标。</param>
    /// <param name="limit">每页数量，1–100，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("overdue-schedules"), ProducesResponseType<AdminMonitoringOverduePage>(200), ProducesResponseType(400)]
    [ProducesResponseType(401), ProducesResponseType(403)]
    public async Task<ActionResult<AdminMonitoringOverduePage>> OverdueSchedules([FromQuery] string? kind, [FromQuery] Guid? tenantId,
        [FromQuery] Guid? siteId, [FromQuery] bool includeSystemTenants = false, [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null, CancellationToken cancellationToken = default)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListOverdueSchedulesAsync(new AdminMonitoringOverdueQuery(kind, tenantId, siteId,
            includeSystemTenants, cursor, limit), cancellationToken));
    }

    /// <summary>
    /// 全局补采：一次查遍全部活动品牌（活动或冻结团队下、有任一启用的监控平台，排除内部系统租户）的全部启用平台，补采当前周期还没有采到结果的
    /// 「提问 × 平台」组合，不受采集端状态影响。逐品牌顺序处理、同步返回，每个品牌一组结果：国内平台任一渠道采到就不补，本周期还没结束的任务
    /// 只重新下发（不新建，也不另扣积分），可能已发出但没有结果的转备用渠道或重新下发，都已结束且未采到或没有任务的组合新排队，主备渠道都不可用的平台
    /// 不新排队；国外平台补今天失败或未生成的组合。正在采集的跳过。国内按平台当前频率的周期判断（3天1次、1周1次的平台本周期已采到就不补，
    /// 本周期还没开始的不补）。国内与国外分开判断余额，须覆盖该部分的全部新组合，不足时该部分整体跳过（另一部分已提交时 status 为 partial）。
    /// 团队冻结、监控暂停或未开启、定时采集进行中等按原因码跳过，不影响其他品牌。不限次数：每次按当时状态重新检查；请求头 Idempotency-Key 必填，
    /// 超时后用同一个键重试不会重复下发。实际排队或重新下发了补采时写一条后台审计记录（collection.global_backfill_today，摘要只含计数）。
    /// 未登录 401、非系统管理员 403，权限校验先于其他校验；缺少幂等键 400 IDEMPOTENCY_KEY_REQUIRED，长度不符 400 INVALID_IDEMPOTENCY_KEY，
    /// 原因超过 500 字符 400 INVALID_REASON。
    /// </summary>
    /// <param name="idempotencyKey">幂等键（请求头 Idempotency-Key，8–191 个字符，每次点击生成一个）；服务端只保存它的摘要。</param>
    /// <param name="request">可选的操作原因；请求体可省略。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPost("backfill-today"), ProducesResponseType<GlobalBackfillTodayView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
    public async Task<ActionResult<GlobalBackfillTodayView>> BackfillToday([FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] GlobalBackfillTodayRequest? request, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() =>
        {
            CollectionCoverageRules.RequireIdempotencyKey(idempotencyKey);
            return backfill.BackfillTodayAsync(AdminActorFactory.From(HttpContext), idempotencyKey, request?.Reason, cancellationToken);
        });
    }
}
