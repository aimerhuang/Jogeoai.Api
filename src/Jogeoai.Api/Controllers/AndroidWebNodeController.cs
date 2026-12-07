using Jogeoai.Api.Security;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Jogeoai.Api.Controllers;

/// <summary>安卓网页宿主节点控制面。使用节点令牌验证身份，每次操作另核对网页绑定授权。</summary>
[ApiController, AllowAnonymous, AppNodeAuthenticationFilter, EnableRateLimiting(CollectorRateLimit.Policy)]
[Route("internal/collector/android-web")]
public sealed class AndroidWebNodeController(IAndroidWebNodeStore store) : ControllerBase
{
    private async Task<IActionResult> WithNode(Func<string, Task<object>> action)
    {
        try
        {
            var node = AppNodeAuthenticationFilter.GetNode(HttpContext);
            if (node is null) return Unauthorized();
            return Ok(await action(node.NodeId));
        }
        catch (CollectorStoreException ex) { return AppCollectorController.ErrorResult(ex); }
    }
    /// <summary>提交设备和已授权站点的会话探测。</summary>
    [HttpPost("probe"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebReceipt>(StatusCodes.Status200OK)]
    public Task<IActionResult> Probe(AndroidWebProbe request, CancellationToken ct)
        => WithNode(async node => new { disposition = await store.ProbeAsync(node, request, ct) });
    /// <summary>为此绑定领取一条网页任务。</summary>
    [HttpPost("leases"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebLeaseEnvelope>(StatusCodes.Status200OK)]
    public Task<IActionResult> Lease(AndroidWebLeaseRequest request, CancellationToken ct)
        => WithNode(async node => new AndroidWebLeaseEnvelope(await store.LeaseAsync(node, request, ct)));
    /// <summary>将已持租约延长到执行截止之前。</summary>
    [HttpPost("tasks/{taskId:guid}/heartbeat"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebReceipt>(StatusCodes.Status200OK)]
    public Task<IActionResult> Heartbeat(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "heartbeat", ct));
    /// <summary>在实际点击之前持久登记唯一发送意图。</summary>
    [HttpPost("tasks/{taskId:guid}/intent"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebReceipt>(StatusCodes.Status200OK)]
    public Task<IActionResult> Intent(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "intent", ct));
    /// <summary>确认已经送出题文。</summary>
    [HttpPost("tasks/{taskId:guid}/sent"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebReceipt>(StatusCodes.Status200OK)]
    public Task<IActionResult> Sent(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "sent", ct));
    /// <summary>记录失败阶段，未知发送只允许原会话核实。</summary>
    [HttpPost("tasks/{taskId:guid}/fail"), RequestSizeLimit(CollectorRequestLimits.SmallBody)]
    [ProducesResponseType<AndroidWebReceipt>(StatusCodes.Status200OK)]
    public Task<IActionResult> Failure(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "fail", ct));
    /// <summary>提交正文和来源并获得可核验的原始回执。</summary>
    [HttpPost("tasks/{taskId:guid}/results"), RequestSizeLimit(CollectorRequestLimits.WebResult)]
    [ProducesResponseType<CollectorResultResponse>(StatusCodes.Status200OK)]
    public Task<IActionResult> Results(Guid taskId, AndroidWebResult request, CancellationToken ct)
        => WithNode(async node => await store.ResultAsync(node, taskId, request, ct));
}

/// <summary>单设备领取结果。</summary>
/// <param name="Task">本次授予的任务，暂不可派或队列为空时为空值。</param>
public sealed record AndroidWebLeaseEnvelope(AndroidWebLease? Task);
