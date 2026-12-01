using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Jogeoai.Api.Controllers;

/// <summary>系统管理员查询采集终端下各模拟器的状态和绑定概况。</summary>
[ApiController]
[Route("api/v1/admin/collector-app")]
public sealed class AppCollectorDeviceAdminController(IAppCollectorAdminStore admin, IResearchStore adminStore) : ControllerBase
{
    /// <summary>列出模拟器，按终端名称和模拟器标识排序。</summary>
    /// <param name="nodeId">可选的终端标识。</param>
    /// <param name="state">可选的模拟器状态：online、offline 或 unknown。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpGet("devices")]
    [ProducesResponseType(typeof(IReadOnlyList<AppDeviceView>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(MonitoringAnswerErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<AppDeviceView>>> ListDevices([FromQuery] string? nodeId,
        [FromQuery] string? state, CancellationToken cancellationToken)
    {
        if (await SystemAdministratorAccess.RequireAsync(this, adminStore, cancellationToken) is { } failure) return failure;
        try
        {
            AppDeviceState? filter = null;
            if (state is not null)
            {
                if (!AppContractNames.TryParse<AppDeviceState>(state, out var parsed))
                    throw new CollectorStoreException("INVALID_FILTER", "模拟器状态必须是 online、offline 或 unknown。", 400);
                filter = parsed;
            }
            return Ok(await admin.ListDevicesAsync(nodeId, filter, cancellationToken));
        }
        catch (CollectorStoreException exception) { return StatusCode(exception.StatusCode, StoreErrorResponse.Body(exception)); }
    }
}
