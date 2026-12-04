using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>
/// 采集渠道全局开关（后台「模型配置」页顶部的「采集渠道」卡片）：「国内 API 提问」「App 采集」「Cloro 手机 App（安卓）」三个开关，作用于所有租户。
/// 「国内 API 提问」只覆盖豆包、DeepSeek、千问、智谱清言、Kimi、元宝的官方接口，经 Cloro 接入的 6 个国际模型不受影响；Cloro 安卓移动网页单独由 cloro_android 控制。
/// 关闭后该渠道对用户隐藏（目标目录、品牌监控配置、团队默认配置、提问平台范围、App 采集状态等），所有采集入口自动剔除
/// （不建任务、不扣费、不连带跳过其他渠道），各项指标不计；回答记录列表与详情仍保留其历史回答。品牌已勾选的配置不被改动，
/// 重新开启后于下一次计划时隙起自动恢复采集。与模型可见性开关叠加生效。仅系统管理员可用：未登录 401、非系统管理员 403；
/// 依赖迁移 060。Cloro 安卓开关依赖 062，迁移前列表只包含前两个开关，写入 cloro_android 返回 503 DEVICE_SCHEMA_NOT_MIGRATED。
/// </summary>
/// <param name="store">采集渠道开关存储。</param>
/// <param name="adminStore">系统管理员校验。</param>
[ApiController]
[Route("api/v1/admin/collection-channels")]
public sealed class CollectionChannelsController(ICollectionChannelStore store, IResearchStore adminStore) : ControllerBase
{
    /// <summary>列出已迁移的采集渠道开关：显示名、说明、是否开启、最后修改人与时间，以及已启用该渠道目标的活动品牌数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet]
    [ProducesResponseType(typeof(CollectionChannelListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CollectionChannelListView>> List(CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try { return Ok(await store.ListAsync(cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    /// <summary>
    /// 开启或关闭一个采集渠道并返回其新视图。未知渠道（包括 web）404 CHANNEL_NOT_FOUND；带 expectedUpdatedAt 且与当前最后修改时间不一致时
    /// 409 COLLECTION_CHANNEL_CONFLICT。关闭不取消已在途的采集任务，它们按现有流程结束、结果照常入库。
    /// </summary>
    /// <param name="channel">渠道代码：api（国内 API 提问）、app（App 采集）或 cloro_android（Cloro 安卓移动网页）。</param>
    /// <param name="request">是否开启，以及可选的预期最后修改时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("{channel}")]
    [ProducesResponseType(typeof(CollectionChannelView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CollectionChannelView>> Update(string channel, [FromBody] CollectionChannelUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        if (request is null)
            return BadRequest(new { error = new { code = "INVALID_REQUEST", message = "请求体不能为空。" } });
        if (!CollectionChannelRules.TryParseSwitchable(channel, out _))
            return NotFound(new { error = new { code = CollectionChannelRules.ChannelNotFoundCode, message = "采集渠道不存在。" } });
        try { return Ok(await store.SetAsync(channel, request.Enabled, request.ExpectedUpdatedAt, Actor(), cancellationToken)); }
        catch (CollectorStoreException exception) { return Error(exception); }
    }

    private Guid Actor() => SessionAuthenticationMiddleware.GetContext(HttpContext)!.User.UserId;
    private ObjectResult Error(CollectorStoreException exception) => StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception));
}
