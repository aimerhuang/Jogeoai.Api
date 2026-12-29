namespace Jogeoai.Api.Controllers;

/// <summary>
/// 供 App 采集节点（安卓模拟器采集器）使用的内部控制面接口。不走用户会话（匿名白名单），每个动作由节点自己的令牌
/// （Authorization: Bearer）认证：节点身份由令牌确定，省略 nodeId 时使用令牌对应的节点，显式传入时必须一致。网页采集器的共享令牌在这里无效。
/// 新增 action 必须同步白名单测试。
/// </summary>
/// <remarks>
/// 节点令牌由 <see cref="AppNodeAuthenticationFilter"/> 在模型绑定之前校验：令牌无效或节点被停用时不读取请求体。
/// 每个动作都有请求体大小上限（<see cref="CollectorRequestLimits"/>，超限返回 413），整个控制器按客户端 IP 限流
/// （<see cref="CollectorRateLimit"/>，超限返回 429 并带 Retry-After）。新增 action 必须标注 <c>[RequestSizeLimit]</c>。
/// </remarks>
[ApiController, AllowAnonymous, AppNodeAuthenticationFilter, EnableRateLimiting(CollectorRateLimit.Policy), Route("internal/collector/app")]
public sealed class AppCollectorController(IAppCollectorPoolStore store) : ControllerBase
{
    /// <summary>
    /// 上报本节点的绑定（设备 × App × 账号）及其健康状态。返回每条被接受的绑定在控制面里的状态（限速值以控制面为准），
    /// 以及被拒绝的绑定和原因；一条被拒绝不影响其余各条。
    /// 新登记的绑定默认在配额内自动批准。关闭自动批准时和已有的待批准绑定一样，需要运营恢复。
    /// 节点已登记的不同模拟器数达到上限（默认 4 台）时，新模拟器的绑定出现在 rejected 里，code 为 device_limit_exceeded，不会被登记。网页账号（channel = web）不占这个上限，每个终端最多登记 1000 个，超出时 code 为 web_account_limit_exceeded。
    /// 每条绑定可带 answerModeControl（合约声明了回答模式切换时为 true），每次上报覆盖上一次的取值，省略即为 false。
    /// </summary>
    [HttpPost("bindings/report"), RequestSizeLimit(CollectorRequestLimits.AppBindingReport), ProducesResponseType<AppBindingReportResponse>(200)]
    public Task<ActionResult<AppBindingReportResponse>> ReportBindings([FromBody] AppBindingReportRequest request,
        CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            var result = await store.ReportBindingsAsync(new AppBindingReportCommand(nodeId, request.CollectorBuildRevision ?? "", request.Bindings ?? [],
                HttpContext.Connection.RemoteIpAddress?.ToString(), request.Terminal, request.Devices), cancellationToken);
            return new AppBindingReportResponse(result.Bindings.Select(binding => new AppBindingResponse(binding.DeviceId, binding.PlatformCode,
                binding.BindingId, binding.Status, binding.StopReason, IsoUtc(binding.CooldownUntil),
                binding.MinIntervalSeconds, binding.DailyQuota)).ToArray(), result.Rejected)
            {
                TerminalAccepted = result.TerminalAccepted, IgnoredDevices = result.IgnoredDevices, Runtime = result.Runtime,
                Capabilities = result.Capabilities,
            };
        }, cancellationToken);

    /// <summary>
    /// 为一个绑定领取至多一条 App 任务；没有领到时 task 为 null，并给出原因和建议的重试间隔。任务的 answerMode 不为 null 时，
    /// 采集端必须先切到并确认该回答模式；只有声明了 answerModeControl 的绑定、且平台的深度思考开关已打开时才会领到这样的任务。
    /// </summary>
    [HttpPost("leases"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AppLeaseResponse>(200)]
    public Task<ActionResult<AppLeaseResponse>> Lease([FromBody] AppLeaseRequest request, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            var binding = ParseBinding(request.BindingId);
            if (request.DispatchProtocol is not null && request.DispatchProtocol != AppPoolRules.DispatchProtocol)
                throw new CollectorStoreException("DISPATCH_PROTOCOL_REQUIRED", "请使用支持设备级派单的采集端。", 409);
            if (request.DeviceOnline == false)
                return new AppLeaseResponse(null, AppLeaseEmptyReason.DeviceOffline, AppPoolRules.NoTaskRetrySeconds);
            var result = await store.LeaseAsync(new AppLeaseCommand(nodeId, binding, request.LeaseSeconds), cancellationToken);
            return new AppLeaseResponse(result.Task is { } task ? ToResponse(task) : null, result.Reason, result.RetryAfterSeconds);
        }, cancellationToken);

    /// <summary>确认当前设备实际发题的时刻；重放不会延长设备冷却。</summary>
    [HttpPost("sent"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AppSentResponse>(200)]
    public Task<ActionResult<AppSentResponse>> Sent([FromBody] AppSentRequest request, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            if (!Guid.TryParse(request.TaskId, out var taskId) || request.LeaseVersion < 1 || request.SentAt is not { } at)
                throw new CollectorStoreException("INVALID_SENT", "需要有效任务、租约版本和发送时间。", 400);
            return new AppSentResponse(await store.ReportSentAsync(
                new AppSentCommand(nodeId, ParseBinding(request.BindingId), taskId, request.LeaseVersion, at), cancellationToken));
        }, cancellationToken);

    /// <summary>
    /// 续租当前任务；租约已不是当前租约或已过期时返回 409 STALE_LEASE。
    /// 一次租约从领取起最多续到总时长上限（默认 1800 秒），也不超过任务的截止时点：返回的截止时间可能早于“现在 + extendSeconds”；
    /// 已超过上限或截止时点时同样返回 409 STALE_LEASE。
    /// </summary>
    [HttpPost("heartbeats"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<CollectorHeartbeatResponse>(200)]
    public Task<ActionResult<CollectorHeartbeatResponse>> Heartbeat([FromBody] AppHeartbeatRequest request, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            if (!Guid.TryParse(request.TaskId, out var taskId) || request.LeaseVersion < 1)
                throw new CollectorStoreException("INVALID_LEASE", "taskId 必须是 UUID，leaseVersion 必须是正整数。", 400);
            var expiry = await store.HeartbeatAsync(new AppHeartbeatCommand(nodeId, taskId, request.LeaseVersion, request.ExtendSeconds), cancellationToken);
            return new CollectorHeartbeatResponse(IsoUtc(expiry));
        }, cancellationToken);

    /// <summary>
    /// 上报分类失败：立即释放租约，按失败码处理绑定（停止或冷却）、任务（重新排队或终态）和平台（暂停或入口不可用）。
    /// 响应里的 cooldownUntil 是处理后绑定仍在生效的冷却截止时间；任务终态时它预留的积分随即释放。
    /// 还没有被运营批准的绑定的上报不生效：响应是绑定的当前状态，带任务时 taskDisposition 为 stale。
    /// answer_mode_unconfirmed 只能在 pre_send 上报（其他阶段 400 INVALID_FAILURE）：绑定状态不变，任务重新排队，记为这台设备的一次未发题尝试，不扣积分。
    /// 领取响应带 citationRule 的任务，citation_incomplete 是明确失败：不再在本渠道重新提问，任务终态（taskDisposition 为 failed）；其余任务照常重新排队。
    /// 任务有可用的备用渠道时，明确失败、重试预算用尽或已过切换时刻的失败会把任务转到备用渠道，taskDisposition 为 requeued，本节点不会再领到它。
    /// 任务转走之后才到的上报（本绑定持有过该 leaseVersion），以及任务已被删除（访客要求删除体检）的上报，返回 200，taskDisposition 为 stale。
    /// </summary>
    [HttpPost("failures"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AppFailureResponse>(200)]
    public Task<ActionResult<AppFailureResponse>> Failure([FromBody] AppFailureRequest request, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            var bindingId = ParseBinding(request.BindingId);
            if (!Exact<AppFailureCode>(request.FailureCode, out var failureCode))
                throw new CollectorStoreException("INVALID_FAILURE", "failureCode 不是 App 采集器可上报的失败码。", 400);
            if (!Exact<CollectorPhase>(request.Phase, out var phase))
                throw new CollectorStoreException("INVALID_FAILURE", "phase 必须是 probe、pre_send 或 post_send。", 400);
            CollectorReportedTask? task = null;
            if (request.Task is { } reported)
            {
                if (!Guid.TryParse(reported.TaskId, out var taskId) || reported.LeaseVersion < 1)
                    throw new CollectorStoreException("INVALID_FAILURE", "task 需要 UUID 形式的 taskId 和正整数 leaseVersion。", 400);
                task = new CollectorReportedTask(taskId, reported.LeaseVersion);
            }
            if ((phase == CollectorPhase.Probe) != (task is null))
                throw new CollectorStoreException("INVALID_FAILURE", "probe 阶段的失败不带 task；pre_send 与 post_send 必须带 task。", 400);
            AppFailureDetail? detail = null;
            if (request.FailureDetail is not null)
            {
                if (!Exact<AppFailureDetail>(request.FailureDetail, out var parsed))
                    throw new CollectorStoreException("INVALID_FAILURE", "failureDetail 不是可上报的失败细因。", 400);
                detail = parsed;
            }
            if (AppFailureRules.PreSendOnly(failureCode) && phase != CollectorPhase.PreSend)
                throw new CollectorStoreException("INVALID_FAILURE", $"{request.FailureCode} 只能在发题前（pre_send）上报。", 400);
            if (task is null && (request.SendState is not null || request.SentAt.HasValue)
                || request.SendState is not (null or "sent" or "not_sent" or "unknown")
                || request.SendState == "not_sent" && phase != CollectorPhase.PreSend
                || request.SendState is "sent" or "unknown" && phase != CollectorPhase.PostSend
                || (request.SendState == "sent") != request.SentAt.HasValue)
                throw new CollectorStoreException("INVALID_FAILURE", "发送状态、阶段和发送时间不一致。", 400);
            if (!CitationQualityRules.IsValidCount(request.CitationsDisplayed) || !CitationQualityRules.IsValidCount(request.CitationsUsable))
                throw new CollectorStoreException("INVALID_FAILURE",
                    $"citationsDisplayed 与 citationsUsable 必须在 0–{CitationQualityRules.MaxReportedCount} 之间。", 400);
            var result = await store.ReportFailureAsync(new AppFailureCommand(nodeId, bindingId, failureCode, phase, task,
                request.SendState, request.SentAt, detail, request.CitationsDisplayed, request.CitationsUsable), cancellationToken);
            return new AppFailureResponse(result.BindingStatus, result.StopReason, IsoUtc(result.CooldownUntil),
                result.TaskDisposition, result.PlatformPaused, result.PlatformUnavailable);
        }, cancellationToken);

    /// <summary>
    /// 提交一条采集结果。节点必须持有任务的当前租约，否则返回 stale（只保留审计记录，sampleId 为 null）。
    /// 同一任务同一 idempotencyKey：内容相同返回 duplicate，不同返回 409 RESULT_IDEMPOTENCY_CONFLICT。
    /// 回答与提问原文相同（忽略空白）返回 400 ECHO_ANSWER；任务带要求的回答模式而 confirmedAnswerMode 缺失或不同返回 400 ANSWER_MODE_MISMATCH
    /// （两者都不入库、不扣积分）；校验或上限不满足返回 400 INVALID_RESULT；任务不存在返回 404 TASK_NOT_FOUND。
    /// 领取响应带 citationRule 的任务，没有引用来源或可用来源不足 80% 时返回 200 stale，并带 reason（citation_unqualified）与 citations 计数：
    /// 回答不入库、不扣积分，任务结束或转到备用渠道，采集端不要重交，也不要重新提问；重放同一结果返回 duplicate 和同一个 reason。
    /// 接受后该检测结算领取时预留的积分（快速 10、深度思考 15）；没有 URL 的引用不进入引用表，只随回答保存。绑定和账号代号由控制面从租约取，不在请求里。
    /// </summary>
    [HttpPost("results"), RequestSizeLimit(CollectorRequestLimits.AppResult), ProducesResponseType<AppResultResponse>(200)]
    public Task<ActionResult<AppResultResponse>> Result([FromBody] AppResultRequest request, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            var result = await store.SubmitResultAsync(ToCommand(nodeId, request), cancellationToken);
            return new AppResultResponse(result.Disposition, result.CheckId, result.Reason, result.Citations);
        }, cancellationToken);

    /// <summary>
    /// 上传一条已被接受结果的长截图存证（迁移 086）。请求体是图片原始字节（PNG、JPEG 或 WebP，以文件头为准，Content-Type 不作判断），
    /// 请求头 X-Content-Sha256 是文件的 SHA-256。先提交 results 并被接受，再上传；上传失败或不上传都不影响结果入库、积分与统计。
    /// 同一文件重复上传返回 duplicate；已保存后上传不同文件返回 409 APP_SCREENSHOT_HASH_MISMATCH，原文件不变。
    /// 错误码：参数不合法 400 APP_SCREENSHOT_INVALID；请求体哈希与 X-Content-Sha256 不一致 400 APP_SCREENSHOT_CORRUPTED（传输损坏，可重传）；
    /// 超过 20 MiB 413 APP_SCREENSHOT_TOO_LARGE；不是 PNG / JPEG / WebP 415 APP_SCREENSHOT_UNSUPPORTED_TYPE；
    /// 读不到尺寸或宽 &gt; 4096、高 &gt; 30000 400 APP_SCREENSHOT_DIMENSIONS_EXCEEDED（WebP 单边最多 16383 px，更高的长图用 JPEG 或 PNG）；
    /// 迁移 086 未执行 503 APP_SCREENSHOT_SCHEMA_NOT_MIGRATED；任务不存在 404 TASK_NOT_FOUND；
    /// 没有本节点在该租约版本上被接受的结果（含 stale、未提交、别的节点的结果）404 APP_SCREENSHOT_RESULT_NOT_FOUND；
    /// 结果被接受超过上传窗口（默认 168 小时）410 APP_SCREENSHOT_UPLOAD_WINDOW_CLOSED；结果没有声明 screenshotSha256 409 APP_SCREENSHOT_NOT_DECLARED；
    /// 文件哈希与声明值不同 409 APP_SCREENSHOT_HASH_MISMATCH；对象存储写入失败或同一结果的另一次上传正在写入 503 APP_SCREENSHOT_STORAGE_UNAVAILABLE（可重试）。
    /// </summary>
    /// <param name="taskId">采集任务标识（UUID）。</param>
    /// <param name="leaseVersion">被接受的那次结果提交所持有的租约版本（正整数）。</param>
    /// <param name="contentSha256">请求头 X-Content-Sha256：文件的 SHA-256，64 位十六进制，必须与结果声明的 screenshotSha256 相同。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    [HttpPut("results/{taskId}/screenshot"), RequestSizeLimit(CollectorRequestLimits.AppScreenshot), ProducesResponseType<AppScreenshotUploadResult>(200)]
    public Task<ActionResult<AppScreenshotUploadResult>> UploadScreenshot(string? taskId, [FromQuery] string? leaseVersion,
        [FromHeader(Name = ScreenshotHashHeader)] string? contentSha256, CancellationToken cancellationToken)
        => Run(null, async nodeId =>
        {
            static CollectorStoreException Invalid(string message) => new(AppScreenshotRules.InvalidCode, message, 400);
            if (!Guid.TryParse(taskId, out var task) || task == Guid.Empty) throw Invalid("taskId 必须是 UUID。");
            if (!int.TryParse(leaseVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version < 1)
                throw Invalid("leaseVersion 必须是正整数。");
            var declared = AppScreenshotRules.NormalizeSha256(contentSha256?.Trim())
                ?? throw Invalid($"请求头 {ScreenshotHashHeader} 必须是 64 位十六进制的 SHA-256。");
            var content = await ReadScreenshotAsync(cancellationToken);
            var actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            if (!string.Equals(actual, declared, StringComparison.Ordinal))
                throw new CollectorStoreException(AppScreenshotRules.CorruptedCode, $"请求体的 SHA-256 与 {ScreenshotHashHeader} 不一致，请重新上传。", 400);
            var (contentType, width, height) = AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(content));
            // Resolved here, after authentication and every check on the request: nothing before needs the object store.
            var storage = HttpContext.RequestServices.GetRequiredService<IObjectStorage>();
            return await store.StoreScreenshotAsync(new AppScreenshotUploadCommand(nodeId, task, version, actual, contentType, width, height, content),
                storage, cancellationToken);
        }, cancellationToken);

    /// <summary>长截图上传携带文件 SHA-256 的请求头。</summary>
    public const string ScreenshotHashHeader = "X-Content-Sha256";

    // Reads at most AppScreenshotRules.MaxBytes; the server's own limit (CollectorRequestLimits.AppScreenshot) is a little higher.
    private async Task<byte[]> ReadScreenshotAsync(CancellationToken cancellationToken)
    {
        static CollectorStoreException TooLarge() => new(AppScreenshotRules.TooLargeCode, "长截图不能超过 20 MiB。", 413);
        if (Request.ContentLength > AppScreenshotRules.MaxBytes) throw TooLarge();
        var initial = (int)Math.Min(Request.ContentLength ?? 1024 * 1024, AppScreenshotRules.MaxBytes);
        using var buffer = new MemoryStream(Math.Max(initial, 0));
        var chunk = new byte[81920];
        try
        {
            int read;
            while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > AppScreenshotRules.MaxBytes) throw TooLarge();
                buffer.Write(chunk, 0, read);
            }
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw TooLarge();
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// 终端轻心跳（候选等待模式，能力 terminal-heartbeat-v1）：刷新终端与其已批准绑定的最近出现时间（不改健康状态与停止原因），
    /// 返回当前运行参数；resync 为 true 时终端须立即重新做一次绑定上报（从未上报、运行标识不同或清单摘要不同）。
    /// AppChannel:CandidateWait:Enabled 为 false 时返回 404 APP_CANDIDATE_WAIT_DISABLED。
    /// </summary>
    [HttpPost("terminal/heartbeat"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AppTerminalHeartbeatResponse>(200)]
    public Task<ActionResult<AppTerminalHeartbeatResponse>> TerminalHeartbeat([FromBody] AppTerminalHeartbeatRequest request,
        [FromServices] IOptions<AppChannelOptions> options, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            RequireCandidateWait(options);
            var result = await store.TerminalHeartbeatAsync(new AppTerminalHeartbeatCommand(nodeId, request.RunId, request.CollectorBuildRevision,
                request.UptimeSeconds, request.HeartbeatIntervalSeconds, request.InventoryRevision,
                HttpContext.Connection.RemoteIpAddress?.ToString()), cancellationToken);
            return new AppTerminalHeartbeatResponse(result.Runtime, result.Resync);
        }, cancellationToken);

    /// <summary>
    /// 候选等待（能力 candidate-wait-v1）：长轮询至多 waitSeconds（1–25，缺省或超出按 25）秒，返回本节点此刻可能领到任务的绑定提示。
    /// 提示不是租约：kind 为 lease 时采集端检查目标设备后调用 /leases；为 recheck 时只检查设备是否在线并重新上报。
    /// 每台设备最多一条、总条数不超过 capacity、同一平台的条数不超过该平台可领的任务数；不含题文、账号、品牌、租户或其他节点的信息。
    /// 没有候选时等满后返回空集合；同一节点新的等待到达时旧的等待立即以空集合结束；等待期间不占用数据库连接，也不写入任何内容。
    /// API 进程正在停止时返回空集合并带 retryAfterSeconds。AppChannel:CandidateWait:Enabled 为 false 时返回 404 APP_CANDIDATE_WAIT_DISABLED。
    /// </summary>
    [HttpPost("tasks/wait"), RequestSizeLimit(CollectorRequestLimits.SmallBody), ProducesResponseType<AppCandidateWaitResponse>(200)]
    public Task<ActionResult<AppCandidateWaitResponse>> Wait([FromBody] AppCandidateWaitRequest request,
        [FromServices] IOptions<AppChannelOptions> options, [FromServices] AppCandidateWaitRegistry registry, CancellationToken cancellationToken)
        => Run(request.NodeId, async nodeId =>
        {
            RequireCandidateWait(options);
            var (seconds, capacity, unavailable) = ValidateWait(request);
            if (capacity == 0) return new AppCandidateWaitResponse([], null);
            var waiter = registry.Register(nodeId, capacity, unavailable);
            IReadOnlyList<AppCandidate> hints = [];
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                hints = await waiter.Completion.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) { }
            finally { registry.Unregister(waiter); }
            var ttl = options.Value.CandidateWait.HintTtlSeconds;
            return new AppCandidateWaitResponse(
                hints.Select(hint => new AppCandidateHintResponse(hint.BindingId, hint.DeviceId, hint.PlatformCode, hint.Kind, ttl)).ToArray(),
                registry.Stopping ? AppCandidateWaitResponse.StoppingRetryAfterSeconds : null);
        }, cancellationToken);

    private static void RequireCandidateWait(IOptions<AppChannelOptions> options)
    {
        if (!options.Value.CandidateWait.Enabled)
            throw new CollectorStoreException("APP_CANDIDATE_WAIT_DISABLED", "候选等待模式未开启。", 404);
    }

    // Shape only; the server decides from the registered bindings what the node may be told.
    private static (int Seconds, int Capacity, IReadOnlyCollection<AppCandidateUnavailable> Unavailable) ValidateWait(AppCandidateWaitRequest request)
    {
        static CollectorStoreException Invalid(string message) => new("INVALID_WAIT", message, 400);
        if (request.CapabilityVersion is not null && request.CapabilityVersion != AppCollectorCapabilities.CandidateWait)
            throw Invalid("capabilityVersion 必须是 candidate-wait-v1。");
        if (request.RunId is not null && (request.RunId is not { Length: >= 16 and <= 64 } run
                || !run.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            throw Invalid("runId 必须为 16–64 个字母、数字、- 或 _。");
        var seconds = AppCandidateWaitRules.EffectiveWaitSeconds(request.WaitSeconds) ?? throw Invalid("waitSeconds 必须是 1–25 的整数。");
        var capacity = request.Capacity ?? 1;
        if (capacity is < 0 or > AppCandidateWaitRules.MaxCapacity) throw Invalid("capacity 必须是 0–64 的整数。");
        var items = request.Unavailable ?? [];
        if (items.Count > AppCandidateWaitRules.MaxUnavailable) throw Invalid("unavailable 最多 256 项。");
        var unavailable = new List<AppCandidateUnavailable>(items.Count);
        foreach (var item in items)
        {
            if (item?.DeviceId?.Trim() is not { Length: >= 1 and <= 128 } device) throw Invalid("unavailable 的 deviceId 必须为 1–128 个字符。");
            string? platform = null;
            if (item.PlatformCode is not null)
                platform = AppChannelDefinition.TryGetPlatform(item.PlatformCode.Trim())?.Code ?? throw Invalid("unavailable 的 platformCode 不是 App 渠道的平台。");
            unavailable.Add(new AppCandidateUnavailable(device, platform));
        }
        return (seconds, capacity, unavailable);
    }

    private async Task<ActionResult<T>> Run<T>(string? claimedNodeId, Func<string, Task<T>> action, CancellationToken cancellationToken)
    {
        try { return Ok(await action(await AuthenticateAsync(claimedNodeId, cancellationToken))); }
        catch (CollectorStoreException exception) { return ErrorResult(exception); }
    }

    // Shape only: required members, UUID, exact wire names of the enums. Lengths and consistency are checked by AppResultRules.
    private static AppResultCommand ToCommand(string nodeId, AppResultRequest request)
    {
        static CollectorStoreException Invalid(string message) => new(AppResultRules.InvalidCode, message, 400);
        if (!Guid.TryParse(request.TaskId, out var taskId) || request.LeaseVersion < 1)
            throw Invalid("taskId 必须是 UUID，leaseVersion 必须是正整数。");
        if (request.SentAt is not { } sentAt || request.CompletedAt is not { } completedAt) throw Invalid("sentAt 与 completedAt 必须提供。");
        if (!Exact<AppCitationsStatus>(request.CitationsStatus, out var citationsStatus))
            throw Invalid("citationsStatus 必须是 read、absent、unreadable 或 not_declared。");
        var (webSearch, deepThinking) = (AppVisibleState.Unknown, AppVisibleState.Unknown);
        if (request.SearchState is { } state && (!Exact(state.WebSearch, out webSearch) || !Exact(state.DeepThinking, out deepThinking)))
            throw Invalid("searchState 的 webSearch 与 deepThinking 必须是 on、off 或 unknown。");
        if (request.Device is not { } device || request.App is not { } app) throw Invalid("device 与 app 必须提供。");
        if (request.Citations is { } submitted && submitted.Any(citation => citation is null)) throw Invalid("citations 不能包含空项。");
        AnswerMode? confirmed = request.ConfirmedAnswerMode switch
        {
            null => null,
            AnswerModeRules.Fast => AnswerMode.Fast,
            AnswerModeRules.Deep => AnswerMode.Deep,
            _ => throw Invalid("confirmedAnswerMode 必须是 fast 或 deep。"),
        };
        return new AppResultCommand(nodeId, taskId, request.LeaseVersion, request.IdempotencyKey ?? "", request.CollectorBuildRevision ?? "",
            sentAt, completedAt, request.AnswerText ?? "",
            (request.Citations ?? []).Select(citation => new AppResultCitation(citation.Title, citation.Site, citation.Url, citation.List)).ToArray(),
            citationsStatus, request.CitationsIssue, webSearch, deepThinking, request.SearchState?.SearchQueries,
            device.DeviceId ?? "", device.AndroidVersion ?? "", device.Abi, app.Package ?? "", app.Version ?? "", request.ScreenshotSha256,
            request.SearchState?.QueryAvailability, request.CitationsPartial, confirmed, request.CitationsDisplayed, request.CitationsOmitted);
    }

    /// <summary>
    /// 节点鉴权：令牌未知 401；节点被停用 403 APP_NODE_DISABLED；请求里的 nodeId 与令牌对应的节点不一致 403 APP_NODE_MISMATCH。
    /// 返回值是令牌对应的节点标识，后续处理只使用它。
    /// 令牌与停用状态已由 <see cref="AppNodeAuthenticationFilter"/> 在模型绑定之前检查，这里从 HttpContext.Items 读取结果，不再查库；
    /// 动作没有经过 MVC 过滤器管道（例如被直接调用）时 Items 里没有节点，就在这里按同一规则鉴权，不存在未鉴权的执行路径。
    /// </summary>
    private async Task<string> AuthenticateAsync(string? claimedNodeId, CancellationToken cancellationToken)
    {
        var node = AppNodeAuthenticationFilter.GetNode(HttpContext) ?? await AuthenticateNodeAsync(Request, store, cancellationToken);
        if (claimedNodeId is null) return node.NodeId;
        if (claimedNodeId is not { Length: >= 1 and <= 128 })
            throw new CollectorStoreException("INVALID_REQUEST", "nodeId 必须为 1–128 个字符。", 400);
        if (!string.Equals(claimedNodeId, node.NodeId, StringComparison.Ordinal))
            throw new CollectorStoreException("APP_NODE_MISMATCH", "请求里的 nodeId 与令牌对应的节点不一致。", 403);
        return node.NodeId;
    }

    /// <summary>
    /// 只依赖请求头的节点鉴权，过滤器与动作共用：没有 Bearer 令牌时不查库；令牌未知 401 UNAUTHORIZED；
    /// 节点被停用 403 APP_NODE_DISABLED。Store 抛出的错误（例如未执行迁移 049 的 503）原样向上传递。
    /// </summary>
    internal static async Task<AppNodeIdentity> AuthenticateNodeAsync(HttpRequest request, IAppCollectorPoolStore store,
        CancellationToken cancellationToken)
    {
        var provided = request.Headers.Authorization.ToString();
        var token = provided.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? provided[7..].Trim() : string.Empty;
        var node = token.Length == 0 ? null : await store.AuthenticateNodeAsync(token, cancellationToken);
        if (node is null) throw new CollectorStoreException("UNAUTHORIZED", "App collector node authentication failed.", 401);
        if (node.Status != AppNodeStatus.Active) throw new CollectorStoreException("APP_NODE_DISABLED", "该采集节点已被停用。", 403);
        return node;
    }

    private static Guid ParseBinding(string? value)
        => Guid.TryParse(value, out var id) && id != Guid.Empty
            ? id
            : throw new CollectorStoreException("INVALID_BINDING", "bindingId 必须是 UUID。", 400);

    // Exact wire names only: no trimming and no case folding.
    private static bool Exact<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        result = default;
        return value is not null && AppContractNames.All<TEnum>().Contains(value, StringComparer.Ordinal)
            && AppContractNames.TryParse(value, out result);
    }

    private static object Error(CollectorStoreException exception) => new { error = new { code = exception.Code, message = exception.Message } };

    /// <summary>过滤器短路时使用的错误响应：与动作内 <c>StatusCode(exception.StatusCode, Error(exception))</c> 的状态码和响应体相同。</summary>
    internal static ObjectResult ErrorResult(CollectorStoreException exception) => new(Error(exception)) { StatusCode = exception.StatusCode };

    private static AppTaskResponse ToResponse(AppLeasedTask task) => new(task.Id, task.TenantId, task.RunId, task.CheckId, task.SiteId,
        task.PlatformCode, task.PlatformEntryCode, task.PromptId, task.QuestionText, task.Region, task.Language, task.Channel,
        task.PromptRuleVersion, IsoUtc(task.DeadlineAt), task.LeaseVersion, IsoUtc(task.LeaseExpiresAt), task.BindingId, task.AnswerMode, task.Backfill,
        task.CitationRule);

    /// <summary>ISO 8601 UTC，毫秒精度并以 Z 结尾。</summary>
    private static string IsoUtc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string? IsoUtc(DateTimeOffset? value) => value is { } at ? IsoUtc(at) : null;
}

/// <summary>终端轻心跳（能力 terminal-heartbeat-v1）。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="RunId">采集程序本次运行标识，16–64 个字母、数字、- 或 _。</param>
/// <param name="CollectorBuildRevision">采集器构建版本，1–128 个字符，可省略。</param>
/// <param name="UptimeSeconds">本次运行已运行的秒数（0–31536000），可省略。</param>
/// <param name="HeartbeatIntervalSeconds">终端正在使用的心跳间隔（秒），只用于展示，可省略。</param>
/// <param name="InventoryRevision">终端当前绑定清单的摘要：16 个小写十六进制字符，算法见 App 渠道说明；可省略。</param>
public sealed record AppTerminalHeartbeatRequest(string? NodeId, string? RunId, string? CollectorBuildRevision = null, long? UptimeSeconds = null,
    long? HeartbeatIntervalSeconds = null, string? InventoryRevision = null);

/// <summary>终端轻心跳的响应。</summary>
/// <param name="Runtime">当前的心跳间隔与网页探测间隔；采集端下一个周期起按心跳间隔运行。</param>
/// <param name="Resync">为 true 时终端须立即重新做一次绑定上报（使用已有设备样本，不额外扫描）。</param>
public sealed record AppTerminalHeartbeatResponse(CollectorRuntimeIntervals Runtime, bool Resync);

/// <summary>候选等待请求（能力 candidate-wait-v1）。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="RunId">采集程序本次运行标识（16–64 个字符），可省略。</param>
/// <param name="CapabilityVersion">能力版本，省略或为 candidate-wait-v1；其他值返回 400。</param>
/// <param name="WaitSeconds">最长等待秒数，1–25，缺省或超出按 25。</param>
/// <param name="Capacity">可接单容量，0–64，缺省为 1；为 0 时立即返回空集合。</param>
/// <param name="Unavailable">暂不可用的范围，最多 256 项；platformCode 为 null 表示整台设备。</param>
public sealed record AppCandidateWaitRequest(string? NodeId, string? RunId = null, string? CapabilityVersion = null, int? WaitSeconds = null,
    int? Capacity = null, IReadOnlyList<AppCandidateUnavailableRequest?>? Unavailable = null);

/// <summary>终端声明暂不可用的一项。</summary>
/// <param name="DeviceId">设备标识，1–128 个字符。</param>
/// <param name="PlatformCode">平台代码；为 null 表示整台设备。</param>
public sealed record AppCandidateUnavailableRequest(string? DeviceId, string? PlatformCode = null);

/// <summary>候选等待的响应。两个字段总是出现。</summary>
/// <param name="Candidates">候选提示；没有时为空数组。</param>
/// <param name="RetryAfterSeconds">API 进程正在停止时建议多少秒后再等待；其余为 null。</param>
public sealed record AppCandidateWaitResponse(IReadOnlyList<AppCandidateHintResponse> Candidates, int? RetryAfterSeconds)
{
    /// <summary>进程停止时返回的 retryAfterSeconds。</summary>
    public const int StoppingRetryAfterSeconds = 5;
}

/// <summary>一条候选提示。提示不是租约，不保证领到。</summary>
/// <param name="BindingId">绑定标识。</param>
/// <param name="DeviceId">设备标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="Kind">lease：检查设备后调用 /leases；recheck：只检查设备是否在线并重新上报，不调用 /leases。</param>
/// <param name="ExpiresInSeconds">提示的有效秒数。</param>
public sealed record AppCandidateHintResponse(Guid BindingId, string DeviceId, string PlatformCode, AppCandidateKind Kind, int ExpiresInSeconds);

/// <summary>App 采集节点的绑定上报。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="CollectorBuildRevision">采集器构建版本，1–128 个字符。</param>
/// <param name="Bindings">本节点的绑定，最多 200 条；没有出现在这里的已登记绑定保持不变。</param>
/// <param name="Terminal">采集程序本次运行标识、已运行的秒数和正在使用的心跳间隔，可省略。</param>
/// <param name="Devices">最多 64 条模拟器观察，可省略。</param>
public sealed record AppBindingReportRequest(string? NodeId, string? CollectorBuildRevision, IReadOnlyList<AppBindingReport>? Bindings,
    AppTerminalReport? Terminal = null, IReadOnlyList<AppDeviceReport?>? Devices = null);

/// <summary>绑定上报的响应。bindings 与 rejected 合起来与请求里的绑定一一对应，用 deviceId 和 platformCode 对应。</summary>
/// <param name="Bindings">被接受的绑定在控制面里的状态。</param>
/// <param name="Rejected">被拒绝的绑定及原因；没有时为空数组。超出节点模拟器上限的绑定的 code 为 device_limit_exceeded，超出每个终端网页账号数上限的为 web_account_limit_exceeded。</param>
/// <param name="DispatchProtocol">设备级派单协议；采集器须核对此值后才领取。</param>
public sealed record AppBindingReportResponse(IReadOnlyList<AppBindingResponse> Bindings, IReadOnlyList<AppBindingRejection> Rejected,
    string DispatchProtocol = AppPoolRules.DispatchProtocol)
{
    /// <summary>本次上报的进程信息通过校验。</summary>
    public bool TerminalAccepted { get; init; }
    /// <summary>被忽略的模拟器观察和原因，未忽略时为空数组。</summary>
    public IReadOnlyList<AppIgnoredDevice> IgnoredDevices { get; init; } = [];
    /// <summary>当前的心跳间隔与网页探测间隔，采集器下一个上报周期起按心跳间隔上报；未执行迁移 068 时为默认值 60 / 120。</summary>
    public CollectorRuntimeIntervals Runtime { get; init; } = CollectorRuntimeIntervals.Default;
    /// <summary>
    /// 控制面支持的能力：candidate-wait-v1 与 terminal-heartbeat-v1（AppChannel:CandidateWait:Enabled 为 true 时）、failure-detail-v1（已执行迁移 079 时）。
    /// 没有任何能力时省略该字段（与旧版响应逐字节一致），缺失等同于空集合。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; init; }
}

/// <summary>一条绑定在控制面里的状态。限速值和停用以控制面为准，采集器不能放宽。</summary>
/// <param name="DeviceId">设备标识（请求值去掉首尾空白后的值）。</param>
/// <param name="PlatformCode">平台代码（规范的小写代码）。</param>
/// <param name="BindingId">控制面生成的绑定标识，领取和失败上报时使用。</param>
/// <param name="Status">绑定状态为 active 或 stopped。配额内的新绑定默认自动批准，待运营批准的绑定为 stopped。</param>
/// <param name="StopReason">停止原因；未停止时为 null。等待运营批准的绑定是 disabled_by_operator。</param>
/// <param name="CooldownUntil">仍在生效的冷却截止时间（ISO 8601 UTC，以 Z 结尾）；不在冷却中时为 null。</param>
/// <param name="MinIntervalSeconds">兼容字段：返回设备级两次发送的最小间隔，不作为绑定闸门。</param>
/// <param name="DailyQuota">兼容字段：设备级派单不设配额，返回 null。</param>
public sealed record AppBindingResponse(string DeviceId, string PlatformCode, Guid BindingId, AppBindingStatus Status,
    AppBindingStopReason? StopReason, string? CooldownUntil, int MinIntervalSeconds, int? DailyQuota);

/// <summary>App 任务的领取请求。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="BindingId">领取任务的绑定（绑定上报返回的 bindingId），必须属于该节点。</param>
/// <param name="LeaseSeconds">租约秒数（5–900）。</param>
/// <param name="DispatchProtocol">设备派单协议，缺省 device-v1；其他值返回 409。</param>
/// <param name="DeviceOnline">设备在线状态，缺省为 true；false 时返回 device_offline。</param>
public sealed record AppLeaseRequest(string? NodeId, string? BindingId, int LeaseSeconds = 60, string? DispatchProtocol = null, bool? DeviceOnline = null);

/// <summary>发题事实：绑定、任务版本和 UTC 发送时间。</summary>
/// <param name="NodeId">采集节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="BindingId">持有租约的设备绑定标识。</param>
/// <param name="TaskId">采集任务标识。</param>
/// <param name="LeaseVersion">所持租约版本。</param>
/// <param name="SentAt">设备实际发送提问的 UTC 时刻。</param>
public sealed record AppSentRequest(string? NodeId, string? BindingId, string? TaskId, int LeaseVersion, DateTimeOffset? SentAt);
/// <summary>发送事实回执：accepted、duplicate 或 stale。</summary>
/// <param name="Disposition">处理结果：已登记、重复或过期。</param>
public sealed record AppSentResponse(string Disposition);

/// <summary>App 任务的领取响应。三个字段总是出现：领到任务时 reason 与 retryAfterSeconds 为 null；没有领到时 task 为 null。</summary>
/// <param name="Task">领到的任务。</param>
/// <param name="Reason">没有领到任务的原因。</param>
/// <param name="RetryAfterSeconds">建议多少秒后再试（30–600）。</param>
public sealed record AppLeaseResponse(AppTaskResponse? Task, AppLeaseEmptyReason? Reason, int? RetryAfterSeconds);

/// <summary>领到的 App 采集任务。</summary>
/// <param name="Id">采集任务标识。</param>
/// <param name="TenantId">租户标识。</param>
/// <param name="RunId">周期 Run 标识。</param>
/// <param name="CheckId">检测标识。</param>
/// <param name="BrandProjectId">品牌工作区标识。</param>
/// <param name="PlatformCode">平台代码。</param>
/// <param name="PlatformEntryCode">平台入口代码，例如 doubao.consumer_app。</param>
/// <param name="QuestionVersionId">提问标识（与网页采集任务的同名字段含义相同）。</param>
/// <param name="QuestionText">提问原文；按原样发送，不加前缀、不改写。</param>
/// <param name="Region">采集区域，固定 cn。</param>
/// <param name="Language">回答语言，固定 zh-CN。</param>
/// <param name="Channel">采集渠道，固定 consumer_app。</param>
/// <param name="PromptRuleVersion">该提问通过的提问检查规则版本。</param>
/// <param name="DeadlineAt">所属周期的截止时点（ISO 8601 UTC，以 Z 结尾）。</param>
/// <param name="LeaseVersion">租约版本。</param>
/// <param name="LeaseExpiresAt">租约截止时间（ISO 8601 UTC，以 Z 结尾）。</param>
/// <param name="BindingId">持有租约的绑定。</param>
/// <param name="AnswerMode">
/// 要求的回答模式：fast 或 deep 时必须在发题前把 App 切到该模式并在界面上确认，确认不了就不发题，上报 answer_mode_unconfirmed（pre_send）；
/// 结果提交时带上 confirmedAnswerMode。为 null 时不控制模式，按原来的流程提问。只有最近一次绑定上报声明了 answerModeControl 的绑定才会领到非 null 的任务。
/// </param>
/// <param name="Backfill">是否来自补采运行。补采首领（leaseVersion 为 1）计为新任务，后续重领仍属于同一任务。</param>
/// <param name="CitationRule">
/// 引用要求：不为 null 时，没有引用来源或可用来源不足 minUsablePercent 的回答算失败，由服务端最终判定；采集端据此上报 citationsDisplayed 等计数。
/// 为 null 时按旧规则处理（要求上线前生成的任务）。
/// </param>
public sealed record AppTaskResponse(Guid Id, Guid TenantId, Guid RunId, Guid CheckId, Guid BrandProjectId, string PlatformCode,
    string PlatformEntryCode, Guid QuestionVersionId, string QuestionText, string Region, string Language, string Channel,
    int PromptRuleVersion, string DeadlineAt, int LeaseVersion, string LeaseExpiresAt, Guid BindingId, AnswerMode? AnswerMode = null,
    bool Backfill = false, AppCitationRule? CitationRule = null);

/// <summary>App 任务的续租请求。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="TaskId">采集任务标识。</param>
/// <param name="LeaseVersion">持有的租约版本（正整数）。</param>
/// <param name="ExtendSeconds">从现在起延长的秒数（5–900）；实际截止时间不超过租约的总时长上限和任务的截止时点。</param>
public sealed record AppHeartbeatRequest(string? NodeId, string? TaskId, int LeaseVersion, int ExtendSeconds = 60);

/// <summary>App 采集器的分类失败上报。probe 阶段不带 task；pre_send / post_send 必须带 task。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="BindingId">发生失败的绑定，必须属于该节点。</param>
/// <param name="FailureCode">失败码：login_required、challenge_required、rate_limited、emulator_rejected、contract_changed、contract_unverified、version_mismatch、device_offline、app_crashed、collection_timeout、answer_mode_unconfirmed（没能切到或确认任务要求的回答模式，只能与 pre_send 同时出现）、citation_incomplete 与 recording_failed（能力 failure-detail-v1，处置同 collection_timeout；带 citationRule 的任务上报 citation_incomplete 时任务直接终态）。</param>
/// <param name="Phase">阶段：probe、pre_send、post_send。</param>
/// <param name="Task">失败时持有的租约任务。</param>
/// <param name="SendState">任务失败的发送状态；not_sent 仅发送前，sent 或 unknown 仅发送后。</param>
/// <param name="SentAt">sent 时必须提供实际发送时间，其他状态不能填写。</param>
/// <param name="FailureDetail">
/// 可选的失败细因（能力 failure-detail-v1）：required_view_missing、selector_ambiguous、answer_container_missing、conversation_not_empty、
/// composer_readback_differs、clipboard_unchanged、citation_list_unreadable、citation_list_partial、citation_limit、citation_url_unusable、
/// citation_url_missing、no_citations、completion_deadline、platform_declined、other；未知值返回 400 INVALID_FAILURE；未执行迁移 079 时忽略。
/// </param>
/// <param name="CitationsDisplayed">可选，0–10000：引用不合格时平台展示的来源总数（去重后）；只对带 citationRule 的任务的 citation_incomplete 记录。</param>
/// <param name="CitationsUsable">可选，0–10000：引用不合格时能拿到可用网址的来源数（去重后）；同上。</param>
public sealed record AppFailureRequest(string? NodeId, string? BindingId, string? FailureCode, string? Phase,
    CollectorReportedTaskRequest? Task = null, string? SendState = null, DateTimeOffset? SentAt = null, string? FailureDetail = null,
    int? CitationsDisplayed = null, int? CitationsUsable = null);

/// <summary>失败上报的处理结果。可空字段总是出现，没有值时为 null。</summary>
/// <param name="BindingStatus">处理后的绑定状态：active 或 stopped。</param>
/// <param name="StopReason">绑定的停止原因；未停止时为 null。</param>
/// <param name="CooldownUntil">处理后绑定仍在生效的冷却截止时间（ISO 8601 UTC，以 Z 结尾）；不在冷却中时为 null。</param>
/// <param name="TaskDisposition">对上报任务的处理：requeued、failed 或 stale；没有带任务时为 null。</param>
/// <param name="PlatformPaused">处理后平台是否处于暂停。</param>
/// <param name="PlatformUnavailable">处理后平台的 App 入口是否不可用。</param>
public sealed record AppFailureResponse(AppBindingStatus BindingStatus, AppBindingStopReason? StopReason, string? CooldownUntil,
    CollectorTaskDisposition? TaskDisposition, bool PlatformPaused, bool PlatformUnavailable);

/// <summary>App 采集结果的提交。绑定和账号代号不在请求里：控制面从任务的租约取。</summary>
/// <param name="NodeId">节点标识；省略或为 null 时取自令牌，填写时必须与令牌一致。</param>
/// <param name="TaskId">采集任务标识。</param>
/// <param name="LeaseVersion">提交时持有的租约版本（正整数）。</param>
/// <param name="IdempotencyKey">幂等键，8–191 个字符。</param>
/// <param name="CollectorBuildRevision">采集器构建版本，1–128 个字符。</param>
/// <param name="SentAt">提问发出的时刻（ISO 8601 UTC，以 Z 结尾）。</param>
/// <param name="CompletedAt">回答采集完成的时刻（ISO 8601 UTC，以 Z 结尾）。</param>
/// <param name="AnswerText">完整的回答正文，UTF-8 不超过 1 MiB；不能与提问原文相同。</param>
/// <param name="Citations">引用来源，最多 100 条；citationsStatus 为 read 时非空，否则为空数组。没有 URL 的来源照常提交。</param>
/// <param name="CitationsStatus">引用来源的读取状态：read、absent、unreadable、not_declared。</param>
/// <param name="CitationsIssue">读取失败的原因词；只在 citationsStatus 为 unreadable 时出现，其余为 null。</param>
/// <param name="SearchState">界面上可见的搜索状态；为 null 时两个开关记为 unknown，搜索词记为未提交。</param>
/// <param name="Device">采集时的设备信息。</param>
/// <param name="App">采集时的 App 信息。</param>
/// <param name="ScreenshotSha256">完成截图文件的 SHA-256（64 位十六进制）；截图本身不上传。没有截图时为 null。</param>
/// <param name="CitationsPartial">采集端已知仅上报部分来源时为 true；旧端默认 false。</param>
/// <param name="ConfirmedAnswerMode">
/// 发题前在界面上确认过的回答模式：fast 或 deep，可省略。任务带 answerMode 时必须提供且与之相同，否则返回 400 ANSWER_MODE_MISMATCH，
/// 结果不入库、不扣积分（这次租约到期后按一次失败的尝试处理）；任务的 answerMode 为 null 时忽略。其他取值返回 400 INVALID_RESULT。
/// </param>
/// <param name="CitationsDisplayed">可选，0–10000：平台展示的来源总数（去重后，不含搜索结果）。省略时以提交的来源条数为总数。</param>
/// <param name="CitationsOmitted">可选，0–10000：因 citations 的条数或大小上限没有提交的可用来源数；没有达到上限时不采信。</param>
public sealed record AppResultRequest(string? NodeId, string? TaskId, int LeaseVersion, string? IdempotencyKey, string? CollectorBuildRevision,
    DateTimeOffset? SentAt, DateTimeOffset? CompletedAt, string? AnswerText, IReadOnlyList<AppResultCitationRequest>? Citations,
    string? CitationsStatus, string? CitationsIssue = null, AppResultSearchStateRequest? SearchState = null, AppResultDeviceRequest? Device = null,
    AppResultAppRequest? App = null, string? ScreenshotSha256 = null, bool CitationsPartial = false, string? ConfirmedAnswerMode = null,
    int? CitationsDisplayed = null, int? CitationsOmitted = null);

/// <summary>App 回答里的一条引用来源，只含界面上展示的内容。</summary>
/// <param name="Title">可选来源标题，最多 512 个字符。只显示站点名或可用链接时可留空。</param>
/// <param name="Site">站点名，最多 255 个字符；界面没有展示时为 null。</param>
/// <param name="Url">来源 URL，最多 2048 个字符；界面没有展示时为 null，不推测、不补全。</param>
/// <param name="List">来源所在的列表（例如 cited）：小写字母开头的 1–20 个小写字母、数字或下划线；界面只有一个列表时可以为 null。</param>
public sealed record AppResultCitationRequest(string? Title, string? Site = null, string? Url = null, string? List = null);

/// <summary>App 界面上可见的搜索状态；采集器只读取，不操作。</summary>
/// <param name="WebSearch">联网搜索：on、off 或 unknown。</param>
/// <param name="DeepThinking">深度思考：on、off 或 unknown。</param>
/// <param name="SearchQueries">界面上展示的搜索词，最多 32 条，每条 1–500 个字符；为 null 表示没有读取。</param>
/// <param name="QueryAvailability">搜索词读取证据，available、empty、not_exposed、unreadable 或 unknown；旧节点省略。</param>
public sealed record AppResultSearchStateRequest(string? WebSearch, string? DeepThinking, IReadOnlyList<string>? SearchQueries = null,
    string? QueryAvailability = null);

/// <summary>采集时的设备信息。样本上的设备标识取自租约的绑定；这里的 deviceId 只保留在原始提交里。</summary>
/// <param name="DeviceId">设备标识（AVD 名称），1–128 个字符。</param>
/// <param name="AndroidVersion">Android 版本，1–32 个字符。</param>
/// <param name="Abi">设备的 ABI，最多 32 个字符；可以为 null。</param>
public sealed record AppResultDeviceRequest(string? DeviceId, string? AndroidVersion, string? Abi = null);

/// <summary>采集时的 App 信息。</summary>
/// <param name="Package">App 包名，1–255 个字符。</param>
/// <param name="Version">采集时的 App 版本，1–64 个字符。</param>
public sealed record AppResultAppRequest(string? Package, string? Version);

/// <summary>App 采集结果的处理结果。</summary>
/// <param name="Disposition">accepted（首次接受并入库）、duplicate（相同幂等键与内容已处理过）或 stale（只保留审计记录：租约已不是当前租约，或引用不合格，后者带 reason）。</param>
/// <param name="SampleId">样本（检测）标识；stale 时为 null，duplicate 时只有首次提交被接受过才有值。</param>
/// <param name="Reason">没有入库的原因：citation_unqualified（没有引用来源，或可用来源不足要求的比例）；其他情况不出现。</param>
/// <param name="Citations">引用不合格时判定所用的来源计数；其他情况不出现。</param>
public sealed record AppResultResponse(CollectorResultDisposition Disposition, Guid? SampleId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppCitationCounts? Citations = null);
