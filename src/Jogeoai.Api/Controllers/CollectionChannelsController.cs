namespace Jogeoai.Api.Controllers;

/// <summary>
/// 采集方式的紧急开关（后台「模型配置 › 总控」）：「国内 API 提问」「App 采集」「Cloro 手机 App（安卓）」「网页采集」四个开关，作用于所有租户。
/// 「App 采集」与「网页采集」是国内平台的两个采集渠道：关闭后，以它为主渠道的平台在新任务上改用备用渠道，没有备用的平台停采；已排队的任务照常结束，
/// 历史回答不受影响。关闭 App 同时暂停首页免费体检。「国内 API 提问」只覆盖国内平台的官方接口，现在只用于公开行业榜单，经 Cloro 接入的国际模型不受影响；
/// Cloro 安卓移动网页单独由 cloro_android 控制。与模型可见性开关叠加生效。仅系统管理员可用：未登录 401、非系统管理员 403；
/// 依赖迁移 060。Cloro 安卓开关依赖 062，迁移前列表不包含它，写入 cloro_android 返回 503 DEVICE_SCHEMA_NOT_MIGRATED。
/// 「网页采集」依赖 091，迁移写入关闭；迁移前列表不包含它、网页端视同关闭，写入 web 返回 503 WEB_CHANNEL_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">采集渠道开关存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController, Route("api/v1/admin/collection-channels")]
[TenantFreezeExempt(TenantFreezeExemption.SystemAdministrator)]
public sealed class CollectionChannelsController(ICollectionChannelStore store, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>列出已迁移的采集渠道开关：显示名、说明、是否开启、最后修改人与时间，以及受该开关影响的活动品牌数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet, ProducesResponseType<CollectionChannelListView>(200), ProducesResponseType(401), ProducesResponseType(403), ProducesResponseType(503)]
    public async Task<ActionResult<CollectionChannelListView>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        return await Query(() => store.ListAsync(cancellationToken));
    }

    /// <summary>
    /// 开启或关闭一个采集渠道并返回其新视图。未知渠道 404 CHANNEL_NOT_FOUND；带 expectedUpdatedAt 且与当前最后修改时间不一致时
    /// 409 COLLECTION_CHANNEL_CONFLICT。关闭不取消已在途的采集任务，它们按现有流程结束、结果照常入库。
    /// 开关实际变化时写一条后台审计记录（feature_flag.collection_channel.set），提交与当前值相同不写；可选原因超过 500 字符返回 400 INVALID_REASON。
    /// </summary>
    /// <param name="channel">渠道代码：api（国内 API 提问）、app（App 采集）、cloro_android（Cloro 安卓移动网页）或 web（网页采集，依赖 091）。</param>
    /// <param name="request">是否开启、可选的预期最后修改时间与可选的修改原因。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{channel}"), ProducesResponseType<CollectionChannelView>(200), ProducesResponseType(400), ProducesResponseType(401)]
    [ProducesResponseType(403), ProducesResponseType(404), ProducesResponseType(409), ProducesResponseType(503)]
    public async Task<ActionResult<CollectionChannelView>> Update(string channel, [FromBody] CollectionChannelUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null)
            return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        if (!CollectionChannelRules.TryParseSwitchable(channel, out _))
            return NotFound(new { error = new { code = CollectionChannelRules.ChannelNotFoundCode, message = "采集渠道不存在。" } });
        return await Query(() => store.SetAsync(channel, request.Enabled, request.ExpectedUpdatedAt, AdminActorFactory.From(HttpContext), request.Reason,
            cancellationToken));
    }
}
