using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.CollectorSessionDispatch;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 失败上报的处理矩阵（implement 5.7，contract.md 第 9 节）与平台的恢复。任务的去向不取决于发送状态：当前租约的失败只结束这一次尝试，
/// 任务回到队列，可由另一台设备领取（同一设备不再领取它）；没有失败次数上限，任务只受“每台设备尝试一次”和截止时点约束。
/// App 任务只有需要人工验证、App 拒绝模拟器和频率受限使它终态并记为未采集；适用引用要求（迁移 093，citation_rule = 1）的任务
/// 上报引用不合格，同样终态。需要登录仍停止绑定，但任务照常回到队列。
/// 网页任务发题后的失败，以及上述三种账号自身的问题，换一个没有问过这道题的网页账号继续，换不了再转备用或结束（<see cref="WebAccountRotation"/>）。
/// 国内平台的主渠道任务（route_role = primary）在上述终态之前先尝试转备用渠道（<see cref="PlatformTaskTransfer"/>），转成时任务回到队列由备用渠道领取；
/// 重试预算用尽，或上报时已过切换时刻，同样转备用。
/// 租约已过期、任务已转走或已被删除（访客要求删除体检）时，迟到的上报只记事件，返回 stale，采集端据此不再重复上报。
/// 迁移 052 起，还没有被运营批准的绑定的上报不生效（不写事件、不改任何状态），验证熔断和“全部绑定都被拒”只统计已批准的绑定。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    private const string FailureMessage = "App collector reported a classified failure";

    private sealed record ReportedTaskRow(Guid Id, Guid TenantId, Guid RunId, Guid CheckId, string Status, int LeaseVersion, string LeaseOwner,
        Guid? LeaseBindingId, int FailureCount, string? LastBlockReason, bool CitationRule, bool SwitchDue);

    /// <inheritdoc />
    public Task<AppFailureResult> ReportFailureAsync(AppFailureCommand command, CancellationToken cancellationToken = default)
    {
        // answer_mode_unconfirmed: the App could not be put in (or shown to be in) the task's answer mode, so nothing was sent.
        if (AppFailureRules.PreSendOnly(command.FailureCode) && command.Phase != CollectorPhase.PreSend)
            throw new CollectorStoreException("INVALID_FAILURE", $"{AppContractNames.ToStorage(command.FailureCode)} 只能在发题前（pre_send）上报。", 400);
        return PulsedAsync(ReportFailureCoreAsync(command, cancellationToken));
    }

    private async Task<T> PulsedAsync<T>(Task<T> work) => Pulsed(await work);

    private Task<AppFailureResult> ReportFailureCoreAsync(AppFailureCommand command, CancellationToken cancellationToken)
        => InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            // Locks: binding → platform → task (→ credit account → check → run when the task becomes terminal).
            var binding = await LockBindingAsync(c, t, command.NodeId, command.BindingId, wholeDevice: false, ct);
            if (binding is null) return Reject<AppFailureResult>(await ForbidBindingAsync(c, t, command.NodeId, command.BindingId, "failures", ct));
            AppBindingStopReason? current = AppContractNames.TryParse<AppBindingStopReason>(binding.StopReason, out var held) ? held : null;
            // RF3. A binding the operator has not approved cannot affect anyone else: its report writes no event (so the
            // verification breaker never counts it), changes neither the binding nor a task nor the platform, and does not
            // even take the platform lock. The answer has the shape of a report for a lease that is no longer current, so the
            // collector sees nothing new: the binding as it is (stopped, disabled_by_operator) and, with a task, "stale".
            if (!binding.Approved)
            {
                var gate = await QuerySingleAsync(c, t,
                    "SELECT paused_at IS NOT NULL FROM collector_app_platform_states WHERE platform_code = @platform;", ct,
                    ("@platform", binding.PlatformCode));
                return Done(new AppFailureResult(binding.Status == "active" ? AppBindingStatus.Active : AppBindingStatus.Stopped, current,
                    command.Task is null ? null : CollectorTaskDisposition.Stale, gate is not null && Flag(gate[0]),
                    !await EntryEnabledAsync(c, t, binding.PlatformCode, ct), null));
            }
            var platform = await LockPlatformAsync(c, t, binding.PlatformCode, ct);
            ReportedTaskRow? task = null;
            if (command.Task is { } reported)
            {
                // A report that comes too late is only logged. The collector drops it on this answer and goes on.
                async Task<Outcome<AppFailureResult>> StaleAsync()
                {
                    await InsertEventAsync(c, t, new AppEvent("failure_stale", NodeActor(command.NodeId), command.NodeId, binding.Id,
                        binding.PlatformCode, reported.TaskId, new { reported.LeaseVersion, failureCode = AppContractNames.ToStorage(command.FailureCode) }), ct);
                    return Done(new AppFailureResult(current is null ? AppBindingStatus.Active : AppBindingStatus.Stopped, current,
                        CollectorTaskDisposition.Stale, platform.Paused, !await EntryEnabledAsync(c, t, binding.PlatformCode, ct), null));
                }
                // Before 093 no task has a citation rule or a switch time and the columns are not referenced.
                var routes = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
                var row = await QuerySingleAsync(c, t, $"""
                    SELECT BIN_TO_UUID(id), BIN_TO_UUID(tenant_id), BIN_TO_UUID(run_id), BIN_TO_UUID(check_id), status, lease_version,
                           lease_owner, BIN_TO_UUID(lease_app_binding_id), failure_count, last_block_reason, channel, platform_code,
                           lease_until > UTC_TIMESTAMP(6), required_web_executor,
                           {(routes ? "citation_rule, COALESCE(switch_at <= UTC_TIMESTAMP(6), FALSE)" : "NULL, FALSE")}
                    FROM collector_tasks WHERE id = UUID_TO_BIN(@id) FOR UPDATE;
                    """, ct, ("@id", reported.TaskId.ToString()));
                // The task is gone when a visitor had the free check deleted (scripts/free-check-delete.sql). On an error the collector would repeat the report
                // for good, and after a login, captcha or rate-limit stop this phone would take no more questions of the platform.
                if (row is null) return await StaleAsync();
                // A task of another channel (App vs web node, 090) or of another platform is never touched by this binding. A task that
                // left this channel for its backup is another matter: the late report of a lease this binding did hold is only stale.
                var foreign = !TaskMatchesBinding(binding.Channel, row[10], row[13].Length == 0 ? null : row[13]) || row[11] != binding.PlatformCode;
                if (foreign && await QuerySingleAsync(c, t, """
                        SELECT 1 FROM collector_app_device_attempts
                        WHERE task_id = UUID_TO_BIN(@id) AND lease_version = @version AND binding_id = UUID_TO_BIN(@binding);
                        """, ct, ("@id", reported.TaskId.ToString()), ("@version", reported.LeaseVersion), ("@binding", binding.Id.ToString())) is null)
                {
                    await InsertEventAsync(c, t, new AppEvent("binding_forbidden", NodeActor(command.NodeId), command.NodeId, binding.Id,
                        binding.PlatformCode, reported.TaskId, new { route = "failures", reason = "task_not_for_binding" }), ct);
                    return Reject<AppFailureResult>(new CollectorStoreException(BindingForbiddenCode, "该任务不属于这个绑定的平台或渠道。", 403));
                }
                task = new ReportedTaskRow(Guid.Parse(row[0]), Guid.Parse(row[1]), Guid.Parse(row[2]), Guid.Parse(row[3]), row[4], Int(row[5]),
                    row[6], row[7].Length == 0 ? null : Guid.Parse(row[7]), Int(row[8]), row[9].Length == 0 ? null : row[9], row[14] == "1",
                    Flag(row[15]));
                if (foreign || !(task.Status is "leased" or "collecting") || task.LeaseVersion != reported.LeaseVersion
                    || task.LeaseOwner != command.NodeId || task.LeaseBindingId != binding.Id || !Flag(row[12]))
                    return await StaleAsync();
            }
            var code = AppContractNames.ToStorage(command.FailureCode);
            var phase = AppContractNames.ToStorage(command.Phase);
            // 079: the failure detail and phase are kept on the device attempt; without it the detail is ignored and the two new
            // codes are recorded as collection_timeout in collector_attempts (its CHECK does not allow them yet).
            var waitSchema = await AppChannelSchema.HasCollectorWaitAsync(c, t, ct);
            var policy = await RetryPolicyAsync(c, t, ct);
            var attemptCode = waitSchema || command.FailureCode is not (AppFailureCode.CitationIncomplete or AppFailureCode.RecordingFailed)
                ? code
                : AppContractNames.ToStorage(AppFailureCode.CollectionTimeout);

            // Binding: stop (operator stops and stops that need an operator are kept), or cool down until the Beijing day ends.
            var safety = command.FailureCode is AppFailureCode.LoginRequired or AppFailureCode.ChallengeRequired
                or AppFailureCode.EmulatorRejected or AppFailureCode.RateLimited;
            var next = safety && AppFailureRules.BindingStopReason(command.FailureCode) is { } stop ? AppPoolRules.NextStopReason(current, stop) : current;
            var reason = next is { } value ? AppContractNames.ToStorage(value) : null;
            var cooling = command.FailureCode == AppFailureCode.RateLimited;
            if (safety) await ExecuteAsync(c, t, $"""
                UPDATE collector_app_bindings
                SET status = @status, stop_reason = @reason,
                    stopped_at = CASE WHEN @reason IS NULL THEN NULL ELSE COALESCE(stopped_at, UTC_TIMESTAMP(6)) END,
                    cooldown_until = CASE WHEN @cooling THEN {ShanghaiDayStartSql} + INTERVAL 1 DAY ELSE cooldown_until END,
                    last_seen_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
                WHERE id = UUID_TO_BIN(@id);
                """, ct, ("@status", next is null ? "active" : "stopped"), ("@reason", reason), ("@cooling", cooling), ("@id", binding.Id.ToString()));

            // A current failure ends just this attempt and the task goes back to the queue for another device, whatever the send
            // state (not sent, sent, unknown) and also after a login screen. Only a verification screen, an App that refuses the
            // emulator and a rate limit close the task: the question is not asked again elsewhere. (A web task goes to another account
            // instead; an answer that fails the task's citation rule is the end on either channel. See below.)
            CollectorTaskDisposition? disposition = null;
            if (task is not null && command.Task is { } reportedTask)
            {
                // The send state is validated and kept on the attempt row: it drives the device cooldown and the audit trail,
                // not the task's fate. A report without one (an old node) is recorded as unknown; answer_mode_unconfirmed is
                // pre-send by definition (only a node that knows it sends it), so without one it is recorded as not sent. Whatever the
                // state, the same device may take the task again AppPoolRules.SameTaskRetrySeconds later (AppDispatchSql.DeviceMayTake).
                var state = command.SendState ?? (AppFailureRules.PreSendOnly(command.FailureCode) ? "not_sent" : "unknown");
                if (state is not ("not_sent" or "sent" or "unknown") || (state == "sent") != command.SentAt.HasValue
                    || state == "not_sent" && command.Phase != CollectorPhase.PreSend
                    || command.SendState is "sent" or "unknown" && command.Phase != CollectorPhase.PostSend)
                    throw new CollectorStoreException("INVALID_FAILURE", "发送状态、阶段和发送时间不一致。", 400);
                if (command.SentAt is { } sent && (await RecordSendAsync(c, t,
                    new AppSentCommand(command.NodeId, binding.Id, task.Id, reportedTask.LeaseVersion, sent), true, ct)).Disposition == "stale")
                    throw new CollectorStoreException("ATTEMPT_NOT_FOUND", "没有对应的设备尝试。", 409);
                // PRD 4.4: under the citation rule an answer without enough sources is final for this channel, whoever judged it.
                var unqualified = task.CitationRule && command.FailureCode == AppFailureCode.CitationIncomplete;
                var updated = await ExecuteAsync(c, t, $"""
                    UPDATE collector_app_device_attempts SET failed_at = UTC_TIMESTAMP(6), failure_code = @code, send_state = @state
                        {(waitSchema ? ", failure_detail = @detail, failure_phase = @phase" : "")}
                        {(unqualified ? ", citations_displayed = @displayed, citations_usable = @usable, citation_verdict = @verdict, citation_basis = @basis" : "")}
                    WHERE task_id = UUID_TO_BIN(@id) AND lease_version = @version AND binding_id = UUID_TO_BIN(@binding)
                      AND failed_at IS NULL AND (@state <> 'not_sent' OR sent_at IS NULL);
                    """, ct, ("@id", task.Id.ToString()), ("@version", reportedTask.LeaseVersion), ("@binding", binding.Id.ToString()),
                    ("@code", code), ("@state", state), ("@phase", phase),
                    ("@detail", command.Detail is { } detail ? AppContractNames.ToStorage(detail) : null),
                    ("@displayed", command.CitationsDisplayed), ("@usable", command.CitationsUsable),
                    ("@verdict", AppContractNames.ToStorage(CitationQualityRules.FailureVerdict(command.CitationsDisplayed, command.Detail))),
                    ("@basis", AppContractNames.ToStorage(CitationBasis.Collector)));
                if (updated == 0) throw new CollectorStoreException("ATTEMPT_CONFLICT", "设备尝试不存在或与已发送事实不符。", 409);
                var web = binding.Channel == WebBindingChannel;
                var refused = command.FailureCode is AppFailureCode.ChallengeRequired or AppFailureCode.EmulatorRejected or AppFailureCode.RateLimited;
                // A web task whose question may have been sent, or whose account cannot go on, is the next account's: this one is kept away from the
                // question for its three days, and no task is asked by more than three (WebAccountRotationRules). A plain not-sent failure is requeued.
                // An answer without enough sources is not another account's, also on a task without the citation rule.
                var sourceless = web && command.FailureCode == AppFailureCode.CitationIncomplete && state != "not_sent";
                var rotate = web && !unqualified && !sourceless && (refused || state != "not_sent");
                var terminal = unqualified || sourceless || refused && !web;
                await ExecuteAsync(c, t, $"""
                    UPDATE collector_tasks SET status = @status, lease_owner = NULL, lease_until = NULL,
                        next_attempt_at = IF(@status = 'retryable_failed' AND NOT @rotate, UTC_TIMESTAMP(6) + INTERVAL ({AppDispatchSql.RetryMinutes}) MINUTE, UTC_TIMESTAMP(6)),
                        failure_count = failure_count + 1, last_error_code = @code, last_error_message = @message, updated_at = UTC_TIMESTAMP(6)
                    WHERE id = UUID_TO_BIN(@id);
                    """, ct, ("@status", terminal ? "terminal_failed" : "retryable_failed"), ("@rotate", rotate), ("@code", code),
                    ("@message", FailureMessage), ("@id", task.Id.ToString()));
                // The backup channel is tried before the task is written off: once its credits are released they cannot be held again.
                Task<bool> TransferAsync(string transferReason) => PlatformTaskTransfer.TryTransferAsync(c, t, task.Id, transferReason,
                    OpenTenants(), new(NodeActor(command.NodeId), command.NodeId, binding.Id), ct);
                var transferred = terminal && await TransferAsync(unqualified ? PlatformRouteRules.CitationUnqualified : PlatformRouteRules.TerminalFailure);
                if (rotate && !(await WebAccountRotation.ContinueAsync(c, t, task.Id, task.SwitchDue, PlatformRouteRules.TerminalFailure, TransferAsync, ct)).GoesOn)
                    terminal = true;
                if (terminal && !transferred)
                    await AppCollectionStore.MarkNotCollectedAsync(c, t, task.Id, task.TenantId, task.CheckId,
                        AppNotCollectedRules.Resolve(task.FailureCount + 1, task.LastBlockReason, code, task.CitationRule), ct);
                disposition = terminal && !transferred ? CollectorTaskDisposition.Failed : CollectorTaskDisposition.Requeued;
                // Every failure writes its collector_attempts row (the 24h activity and the daily report count them). The CHECK
                // ck_collector_attempts_failure_code allows answer_mode_unconfirmed from migration 075 on (its last step); on a database
                // without it (where no task ever carries a required mode, so a collector has no reason to send it) that one failure keeps
                // its record on the device attempt row, the task and the failure_reported event only.
                if (command.FailureCode != AppFailureCode.AnswerModeUnconfirmed || await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct))
                    await ExecuteAsync(c, t, """
                    INSERT INTO collector_attempts (id, tenant_id, collector_task_id, lease_version, node_id, region, event_kind,
                        error_code, app_binding_id, created_at)
                    SELECT UUID_TO_BIN(@attempt), tenant_id, id, @version, @node, region, 'failed', @code, UUID_TO_BIN(@binding), UTC_TIMESTAMP(6)
                    FROM collector_tasks WHERE id = UUID_TO_BIN(@id);
                    """, ct, ("@attempt", Guid.NewGuid().ToString()), ("@version", reportedTask.LeaseVersion), ("@node", command.NodeId),
                    ("@code", attemptCode), ("@binding", binding.Id.ToString()), ("@id", task.Id.ToString()));

                // AppChannel:RetryPolicy (from 079): a pre-send contract_changed counts towards the task's budget and the binding's streak.
                // App bindings only: the web node does not go through the retry budget (090).
                var retryPaused = false;
                if (policy.Enabled && !web && !terminal && command.FailureCode == AppFailureCode.ContractChanged && command.Phase == CollectorPhase.PreSend)
                {
                    retryPaused = await ApplyTaskContractBudgetAsync(c, t, command.NodeId, binding, task, policy, ct);
                    if (await ApplyBindingContractStreakAsync(c, t, command.NodeId, binding, policy, ct) is { } stoppedFor) next = stoppedFor;
                    await WarnPlatformContractChangesAsync(c, t, binding.PlatformCode, ct);
                }
                // An ordinary failure is retried on this channel, unless its budget is used up or the switch time has passed.
                if (!terminal && !rotate && (retryPaused || task.SwitchDue))
                    await TransferAsync(retryPaused ? PlatformRouteRules.RetryPaused : PlatformRouteRules.SwitchDue);
                // The run row is locked last (check → run).
                await AppCollectionStore.UpdateRunStatusAsync(c, t, task.RunId, ct);
            }
            await InsertEventAsync(c, t, new AppEvent("failure_reported", NodeActor(command.NodeId), command.NodeId, binding.Id, binding.PlatformCode,
                task?.Id, new
                {
                    failureCode = code, phase, leaseVersion = command.Task?.LeaseVersion, fromStopReason = binding.StopReason,
                    toStopReason = next is { } after ? AppContractNames.ToStorage(after) : null,
                    cooldown = cooling, taskDisposition = disposition is { } d ? AppContractNames.ToStorage(d) : null,
                }), ct);

            // Platform: the verification breaker, and an App that refuses the emulator.
            var paused = platform.Paused;
            // 090: the breaker and the emulator verdict act on the App platform (its pause and its consumer_app entry). A web
            // account's login or challenge screen says nothing about the App, so it neither trips nor counts towards them.
            var appBinding = binding.Channel != WebBindingChannel;
            if (appBinding && !paused && AppPoolRules.CountsTowardVerificationBreaker(command.FailureCode))
            {
                // Second line of defence for RF3: only bindings the operator approved are counted, whatever events exist. Only a resume of the App
                // side starts the count again (an event without a channel is from before the web side could be paused).
                var bindings = await QuerySingleAsync(c, t, $"""
                    SELECT COUNT(DISTINCT e.binding_id) FROM collector_app_events e
                    JOIN collector_app_bindings b ON b.id = e.binding_id AND b.approved_at IS NOT NULL{await AppBindingChannelSql.AppOnlyAsync(c, t, "b", ct)}
                    WHERE e.platform_code = @platform AND e.event_kind = 'failure_reported'
                      AND e.occurred_at > UTC_TIMESTAMP(6) - INTERVAL @window MINUTE
                      AND JSON_UNQUOTE(JSON_EXTRACT(e.detail, '$.failureCode')) IN ('login_required', 'challenge_required')
                      AND e.occurred_at > COALESCE((SELECT MAX(r.occurred_at) FROM collector_app_events r
                                                    WHERE r.platform_code = @platform AND r.event_kind = 'platform_resumed'
                                                      AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(r.detail, '$.channel')), 'app') = 'app'), '1000-01-01');
                    """, ct, ("@platform", binding.PlatformCode), ("@window", AppPoolRules.VerificationBreakerWindowMinutes));
                if (Int(bindings![0]) >= AppPoolRules.VerificationBreakerBindingThreshold)
                {
                    await ExecuteAsync(c, t, """
                        UPDATE collector_app_platform_states SET paused_at = UTC_TIMESTAMP(6), pause_reason = @reason, updated_at = UTC_TIMESTAMP(6)
                        WHERE platform_code = @platform;
                        """, ct, ("@reason", AppPoolRules.VerificationBreakerPauseReason), ("@platform", binding.PlatformCode));
                    await InsertEventAsync(c, t, new AppEvent("platform_paused", NodeActor(command.NodeId), command.NodeId, binding.Id,
                        binding.PlatformCode, Detail: new { reason = AppPoolRules.VerificationBreakerPauseReason }), ct);
                    paused = true;
                }
            }
            // implement 6.0b: one device's verdict does not stop the platform for everyone. The entry becomes unavailable only
            // when every approved binding of the platform that the operator has not disabled is stopped with emulator_rejected (a
            // platform with a single such binding qualifies on its one report). Reports of one platform are serialized by
            // the platform row lock, so the second of two concurrent reports sees the first one's binding.
            var unavailable = !await EntryEnabledAsync(c, t, binding.PlatformCode, ct);
            if (appBinding && !unavailable && command.FailureCode == AppFailureCode.EmulatorRejected
                && await AllBindingsRejectedAsync(c, t, binding.PlatformCode, ct))
            {
                await ExecuteAsync(c, t, $"""
                    UPDATE collector_platform_entries SET enabled = FALSE, unavailable_reason = @reason
                    WHERE platform_code = @platform AND channel = '{AppChannel}' AND region = 'cn' AND enabled = TRUE;
                    """, ct, ("@reason", AppUnavailableReasons.EmulatorRejected), ("@platform", binding.PlatformCode));
                await InsertEventAsync(c, t, new AppEvent("platform_unavailable", NodeActor(command.NodeId), command.NodeId, binding.Id,
                    binding.PlatformCode, Detail: new { reason = AppUnavailableReasons.EmulatorRejected }), ct);
                unavailable = true;
            }
            // implement 6.0a: the collector learns the end of a cooldown from this response (rate_limited, or one still running).
            var cooldown = await QuerySingleAsync(c, t, $"""
                SELECT {Iso("CASE WHEN cooldown_until > UTC_TIMESTAMP(6) THEN cooldown_until ELSE NULL END")}
                FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);
                """, ct, ("@id", binding.Id.ToString()));
            return Done(new AppFailureResult(next is null ? AppBindingStatus.Active : AppBindingStatus.Stopped, next, disposition, paused, unavailable,
                cooldown is null ? null : ParseIsoOrNull(cooldown[0])));
        }, cancellationToken);

    private static async Task<bool> AllBindingsRejectedAsync(MySqlConnection c, MySqlTransaction t, string platformCode, CancellationToken ct)
    {
        // App bindings only (090): the web accounts of the platform do not keep its App entry alive, nor are they rejected by it.
        var row = await QuerySingleAsync(c, t, $"""
            SELECT COUNT(*), COALESCE(SUM(status = 'stopped' AND stop_reason = @rejected), 0) FROM collector_app_bindings
            WHERE platform_code = @platform AND approved_at IS NOT NULL AND (stop_reason IS NULL OR stop_reason <> @operator){await AppBindingChannelSql.AppOnlyAsync(c, t, "", ct)};
            """, ct, ("@platform", platformCode), ("@rejected", AppContractNames.ToStorage(AppBindingStopReason.EmulatorRejected)),
            ("@operator", AppContractNames.ToStorage(AppBindingStopReason.DisabledByOperator)));
        return row is not null && Int(row[0]) > 0 && Int(row[0]) == Int(row[1]);
    }

    /// <inheritdoc />
    public Task<bool> ResumePlatformAsync(string platformCode, Guid? operatorUserId, CancellationToken cancellationToken = default,
        CycleChannel channel = CycleChannel.App)
    {
        var platform = AppChannelDefinition.TryGetPlatform(platformCode)
            ?? throw new CollectorStoreException("INVALID_PLATFORM", "platformCode 不是 App 渠道的平台。", 400);
        return PulsedAsync(InTransactionAsync(async (c, t, ct) =>
        {
            if (!(await LockPlatformAsync(c, t, platform.Code, ct, channel)).Paused) return Done(false);
            await ExecuteAsync(c, t, $"""
                UPDATE {PlatformStates(channel)} SET paused_at = NULL, pause_reason = NULL, updated_at = UTC_TIMESTAMP(6)
                WHERE platform_code = @platform;
                """, ct, ("@platform", platform.Code));
            await InsertEventAsync(c, t, new AppEvent("platform_resumed", Operator(operatorUserId), PlatformCode: platform.Code,
                Detail: new { channel = PlatformRouteRules.ChannelCode(channel) }), ct);
            return Done(true);
        }, cancellationToken));
    }
}
