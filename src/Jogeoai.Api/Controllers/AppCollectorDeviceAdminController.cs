namespace Jogeoai.Api.Controllers;

/// <summary>系统管理员查询采集终端下各模拟器的状态和绑定概况。</summary>
[ApiController, Route("api/v1/admin/collector-app")]
public sealed class AppCollectorDeviceAdminController(IAppCollectorAdminStore admin, IResearchStore adminStore) : JogeoaiController
{
    /// <summary>列出模拟器，按终端名称和模拟器标识排序。</summary>
    /// <param name="nodeId">可选的终端标识。</param>
    /// <param name="state">可选的模拟器状态：online、offline 或 unknown。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("devices"), ProducesResponseType<IReadOnlyList<AppDeviceView>>(200), ProducesResponseType<MonitoringAnswerErrorResponse>(400)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(401), ProducesResponseType<MonitoringAnswerErrorResponse>(403)]
    [ProducesResponseType<MonitoringAnswerErrorResponse>(503)]
    public async Task<ActionResult<IReadOnlyList<AppDeviceView>>> ListDevices([FromQuery] string? nodeId,
        [FromQuery] string? state, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            AppDeviceState? filter = state is null ? null
                : AppContractNames.TryParse<AppDeviceState>(state, out var parsed) ? parsed
                : throw new CollectorStoreException("INVALID_FILTER", "模拟器状态必须是 online、offline 或 unknown。", 400);
            return Ok(await admin.ListDevicesAsync(nodeId, filter, cancellationToken));
        }
        catch (CollectorStoreException exception) { return Error(exception); }
    }
}
