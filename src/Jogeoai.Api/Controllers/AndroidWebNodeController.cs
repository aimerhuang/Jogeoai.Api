namespace Jogeoai.Api.Controllers;

/// <summary>安卓网页宿主节点控制面。使用节点令牌验证身份，每次操作另核对网页绑定授权。</summary>
[ApiController, AllowAnonymous, AppNodeAuthenticationFilter, EnableRateLimiting(CollectorRateLimit.Policy), Route("internal/collector/android-web")]
public sealed class AndroidWebNodeController(IAndroidWebNodeStore store) : ControllerBase
{
    private async Task<IActionResult> WithNode(Func<string, Task<object>> action)
    {
        try { return AppNodeAuthenticationFilter.GetNode(HttpContext) is { } node ? Ok(await action(node.NodeId)) : Unauthorized(); }
        catch (CollectorStoreException ex) { return AppCollectorController.ErrorResult(ex); }
    }
    /// <summary>列出管理员为当前节点登记的全部网页绑定，含已暂停的绑定。节点按设备标识同步，无需在宿主机手工抄录绑定、租户和品牌标识。</summary>
    [HttpGet("bindings"), ProducesResponseType<AndroidWebNodeBindingList>(200)]
    public Task<IActionResult> Bindings(CancellationToken ct)
        => WithNode(async node => new AndroidWebNodeBindingList(await store.BindingsAsync(node, ct)));
    /// <summary>提交设备和已授权站点的会话探测。</summary>
    [HttpPost("probe"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebReceipt>(200)]
    public Task<IActionResult> Probe(AndroidWebProbe request, CancellationToken ct)
        => WithNode(async node => new { disposition = await store.ProbeAsync(node, request, ct) });
    /// <summary>为此绑定领取一条网页任务。</summary>
    [HttpPost("leases"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebLeaseEnvelope>(200)]
    public Task<IActionResult> Lease(AndroidWebLeaseRequest request, CancellationToken ct)
        => WithNode(async node => new AndroidWebLeaseEnvelope(await store.LeaseAsync(node, request, ct)));
    /// <summary>将已持租约延长到执行截止之前。</summary>
    [HttpPost("tasks/{taskId:guid}/heartbeat"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebReceipt>(200)]
    public Task<IActionResult> Heartbeat(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "heartbeat", ct));
    /// <summary>在实际点击之前持久登记唯一发送意图。</summary>
    [HttpPost("tasks/{taskId:guid}/intent"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebReceipt>(200)]
    public Task<IActionResult> Intent(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "intent", ct));
    /// <summary>确认已经送出题文。</summary>
    [HttpPost("tasks/{taskId:guid}/sent"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebReceipt>(200)]
    public Task<IActionResult> Sent(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "sent", ct));
    /// <summary>记录失败阶段，未知发送只允许原会话核实。</summary>
    [HttpPost("tasks/{taskId:guid}/fail"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebReceipt>(200)]
    public Task<IActionResult> Failure(Guid taskId, AndroidWebAction request, CancellationToken ct)
        => WithNode(async node => await store.AdvanceAsync(node, taskId, request, "fail", ct));
    /// <summary>提交正文和来源并获得可核验的原始回执。</summary>
    [HttpPost("tasks/{taskId:guid}/results"), RequestSizeLimit(CollectorRequestLimits.WebResult), ProducesResponseType<CollectorResultResponse>(200)]
    public Task<IActionResult> Results(Guid taskId, AndroidWebResult request, CancellationToken ct)
        => WithNode(async node => await store.ResultAsync(node, taskId, request, ct));
}

/// <summary>当前节点名下的网页绑定。</summary>
/// <param name="Bindings">按设备和平台排序的绑定。</param>
public sealed record AndroidWebNodeBindingList(IReadOnlyList<AndroidWebNodeBinding> Bindings);

/// <summary>单设备领取结果。</summary>
/// <param name="Task">本次授予的任务，暂不可派或队列为空时为空值。</param>
public sealed record AndroidWebLeaseEnvelope(AndroidWebLease? Task);
