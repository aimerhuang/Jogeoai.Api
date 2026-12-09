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
    /// <summary>
    /// 列出管理员为当前节点登记的全部网页绑定，含已暂停的绑定。节点按设备标识同步，无需在宿主机手工抄录绑定、租户和品牌标识。
    /// 响应里的 runtime 是当前的心跳间隔与网页探测间隔，节点下一个周期起按它读取绑定和探测。
    /// </summary>
    [HttpGet("bindings"), ProducesResponseType<AndroidWebNodeBindingList>(200)]
    public Task<IActionResult> Bindings(CancellationToken ct)
        => WithNode(async node => new AndroidWebNodeBindingList(await store.BindingsAsync(node, ct)) { Runtime = await store.RuntimeAsync(ct) });
    /// <summary>
    /// 网页终端的在线心跳，不依赖任何绑定，没有绑定的终端也要按心跳间隔发送。刷新终端的最近出现时间，记录它正在使用的心跳间隔与网页探测间隔，
    /// 并在终端设备配额内登记或更新它声明的模拟器（配额与 App 绑定上报共用，同一设备只算一台）；超出配额的新模拟器不登记，
    /// 出现在 ignoredDevices 里，code 为 device_limit_exceeded。模拟器的在线状态只接受不早于已记录时间的观察；
    /// 心跳不改任何绑定，绑定能否派单仍由探测决定。响应带服务器时间和当前的两个间隔。
    /// collectorBuildRevision 缺失或超过 128 个字符、devices 超过 64 条时 400 INVALID_ANDROID_WEB_REQUEST；
    /// 缺终端或设备相关迁移时 503 APP_CHANNEL_SCHEMA_NOT_MIGRATED；未执行迁移 068 时照常工作并返回默认间隔 60 / 120。
    /// </summary>
    [HttpPost("heartbeat"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AndroidWebHeartbeatResult>(200)]
    public Task<IActionResult> NodeHeartbeat(AndroidWebHeartbeat request, CancellationToken ct)
        => WithNode(async node => await store.HeartbeatAsync(node, request, HttpContext.Connection.RemoteIpAddress?.ToString(), ct));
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
public sealed record AndroidWebNodeBindingList(IReadOnlyList<AndroidWebNodeBinding> Bindings)
{
    /// <summary>当前的心跳间隔与网页探测间隔；未执行迁移 068 时为默认值 60 / 120。</summary>
    public CollectorRuntimeIntervals Runtime { get; init; } = CollectorRuntimeIntervals.Default;
}

/// <summary>单设备领取结果。</summary>
/// <param name="Task">本次授予的任务，暂不可派或队列为空时为空值。</param>
public sealed record AndroidWebLeaseEnvelope(AndroidWebLease? Task);
