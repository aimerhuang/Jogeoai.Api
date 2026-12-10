using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebNodeStore
{
    // Current: this node still owns the attempt before its execution limit, whatever the short heartbeat lease says.
    // LeaseLive additionally tells whether the short lease is current.
    private sealed record Attempt(Guid Tenant, Guid Check, string State, bool Intent, bool Current, bool LeaseLive,
        bool Ended, bool BeforeQueueDeadline, string Phase, string Failure);

    // 上线前的口径要求任务在绑定的原租户和原品牌内、尝试的账号等于绑定当前账号；
    // 共享口径（迁移 070，design 第 6.2 节）改为「任务当前租给这条绑定」：只按尝试记录的绑定、终端和设备判断，任务可以属于任何品牌。
    private static async Task<Attempt> OwnedAttempt(MySqlConnection c, MySqlTransaction t, Binding b, Guid task, int version, CancellationToken ct)
    {
        var r = await QuerySingleAsync(c, t, b.SharedMode ? """
            SELECT BIN_TO_UUID(q.tenant_id),BIN_TO_UUID(q.check_id),a.send_state,a.intent_at IS NOT NULL,
              (q.lease_version=a.lease_version AND q.lease_owner=@n AND q.status IN ('leased','collecting') AND
               a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6)) IS TRUE,
              (q.lease_until>UTC_TIMESTAMP(6)) IS TRUE,a.ended_at IS NOT NULL,q.web_queue_deadline_at>UTC_TIMESTAMP(6),
              a.failure_phase,a.failure_code
            FROM collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=@v
            WHERE q.id=UUID_TO_BIN(@id) AND q.required_web_executor='android_browser'
             AND a.binding_id=UUID_TO_BIN(@b) AND a.node_id=@n AND a.device_id=@d FOR UPDATE;
            """ : """
            SELECT BIN_TO_UUID(q.tenant_id),BIN_TO_UUID(q.check_id),a.send_state,a.intent_at IS NOT NULL,
              (q.lease_version=a.lease_version AND q.lease_owner=@n AND q.status IN ('leased','collecting') AND
               a.ended_at IS NULL AND a.execution_deadline_at>UTC_TIMESTAMP(6)) IS TRUE,
              (q.lease_until>UTC_TIMESTAMP(6)) IS TRUE,a.ended_at IS NOT NULL,q.web_queue_deadline_at>UTC_TIMESTAMP(6),
              a.failure_phase,a.failure_code
            FROM collector_tasks q JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=@v
            JOIN visibility_runs r ON r.id=q.run_id AND r.site_id=UUID_TO_BIN(@site)
            WHERE q.id=UUID_TO_BIN(@id) AND q.tenant_id=UUID_TO_BIN(@tenant) AND q.required_web_executor='android_browser'
             AND a.binding_id=UUID_TO_BIN(@b) AND a.node_id=@n AND a.device_id=@d AND a.account_id=UUID_TO_BIN(@account) FOR UPDATE;
            """, ct, ("@id", task.ToString()), ("@v", version), ("@b", b.Id.ToString()), ("@n", b.Node), ("@d", b.Device),
            ("@tenant", b.Tenant.ToString()), ("@site", b.Site.ToString()), ("@account", b.Account.ToString()));
        if (r is null) throw Forbidden();
        return new(Uuid(r[0]), Uuid(r[1]), r[2], Flag(r[3]), Flag(r[4]), Flag(r[5]), Flag(r[6]), Flag(r[7]), r[8], r[9]);
    }
    private static bool Flag(string value) => CollectorSessionDispatch.ParseBool(value);

    /// <inheritdoc/>
    public Task<AndroidWebReceipt> AdvanceAsync(string node, Guid task, AndroidWebAction req, string action, CancellationToken ct)
        => Transaction(async (c, t, token) =>
        {
            var b = await GetBinding(c, t, node, req.BindingId, req.DeviceId, token);
            var a = await OwnedAttempt(c, t, b, task, req.LeaseVersion, token);
            if (action == "fail" && req.Code == "receipt_unverified" && req.Phase == "upload" && req.SendState == "sent" && a.Ended)
            {
                var updated = await ExecuteAsync(c, t, """
                    UPDATE collector_android_web_attempts SET result_disposition='review_required',failure_phase='upload',failure_code='receipt_unverified'
                    WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v AND result_disposition IN ('accepted','review_required');
                    """, token, ("@id", task.ToString()), ("@v", req.LeaseVersion));
                if (updated == 0 && a.Failure != "receipt_unverified") throw Stale();
                return new AndroidWebReceipt(a.Failure == "receipt_unverified" ? "duplicate" : "accepted",
                    AttemptEnded: true, ResultDisposition: "review_required");
            }
            if (action == "fail" && a.Failure.Length > 0 && a.Failure == req.Code && a.Phase == req.Phase && a.State == req.SendState)
                return new AndroidWebReceipt("duplicate", AttemptEnded: a.Ended);
            // 原尝试已登记意图时，短租约失效后仍可报告其结果或失败，直到执行截止。
            // A failure for a registered send is judged like a result: the node may report it after the short lease lapsed,
            // for example a rejected upload. Heartbeat, intent and sent still need a current short lease.
            if (!a.Current || !a.LeaseLive && !(action == "fail" && a.Intent)) throw Stale();
            object[] args = [("@id", task.ToString()), ("@v", req.LeaseVersion)];
            if (req.ClickObserved)
            {
                if (!a.Intent || req.SendState == "not_sent") throw Invalid("点击观测必须属于已登记意图的尝试。");
                await ExecuteAsync(c, t, """
                    UPDATE collector_android_web_attempts SET click_observed_at=COALESCE(click_observed_at,UTC_TIMESTAMP(6))
                    WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v
                    """, token, args);
            }
            switch (action)
            {
                case "heartbeat":
                    if (req.LeaseSeconds is < 5 or > 900) throw Invalid("续租范围为 5–900 秒。");
                    await Extend(c, t, task.ToString(), req.LeaseSeconds, token);
                    var until = await QuerySingleAsync(c, t, "SELECT DATE_FORMAT(lease_until,'%Y-%m-%dT%H:%i:%s.%fZ') FROM collector_tasks WHERE id=UUID_TO_BIN(@id);", token, args);
                    return new AndroidWebReceipt("accepted", Time(until![0]));
                case "intent":
                    if (a.Intent) return new AndroidWebReceipt("duplicate");
                    if (!b.Ready || !b.Enabled) throw Forbidden();
                    await ExecuteAsync(c, t, "UPDATE collector_android_web_attempts SET intent_at=UTC_TIMESTAMP(6),send_state='intent' WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v;", token, args);
                    break;
                case "sent":
                    if (!a.Intent) throw Invalid("需先登记发送意图。");
                    if (a.State == "sent") return new AndroidWebReceipt("duplicate");
                    await ExecuteAsync(c, t, "UPDATE collector_android_web_attempts SET sent_at=UTC_TIMESTAMP(6),send_state='sent' WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v;", token, args);
                    break;
                case "fail":
                    return await Failure(c, t, b, a, task, req, token);
                default: throw Invalid("不支持的任务操作。");
            }
            await ExecuteAsync(c, t, "UPDATE collector_tasks SET status='collecting',updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);", token, args);
            return new AndroidWebReceipt("accepted");
        }, ct);

    private static async Task<AndroidWebReceipt> Failure(MySqlConnection c, MySqlTransaction t, Binding b, Attempt a,
        Guid task, AndroidWebAction req, CancellationToken ct)
    {
        if (req.Phase is not ("open" or "input" or "send" or "read" or "upload") ||
           req.SendState is not ("not_sent" or "unknown" or "sent") || string.IsNullOrEmpty(req.Code) ||
           !System.Text.RegularExpressions.Regex.IsMatch(req.Code, @"\A[a-z][a-z0-9_]{0,62}\z"))
            throw Invalid("失败阶段、原因或发送状态有误。");
        if (a.Intent && req.SendState == "not_sent" || !a.Intent && req.SendState != "not_sent" || a.State == "sent" && req.SendState != "sent")
            throw Invalid("发送状态与持久化意图不一致。");
        // 任务执行中报来的会话失败按 design 4.3 计入熔断（不论绑定此前是否已验证）。
        if (Health.Contains(req.Code) && req.Code != "ready") await ReportHealth(c, t, b, req.Code, true, ct);
        if (req.Code == "result_rejected" && (req.Phase != "upload" || req.SendState != "sent"))
            throw Invalid("结果拒收必须属于已发送尝试的回传阶段。");
        // A transient control-plane failure is no evidence about the page. The original device keeps the attempt until its execution limit.
        bool recover = a.Intent && (req.SendState == "unknown" || req.Code is "send_unknown" or "device_offline" or "upload_failed" or "node_request_failed");
        object[] args = [("@id", task.ToString()), ("@v", req.LeaseVersion), ("@s", req.SendState), ("@p", req.Phase), ("@code", req.Code), ("@recover", recover)];
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_attempts SET send_state=@s,failure_phase=@p,failure_code=@code,
              sent_at=IF(@s='sent',COALESCE(sent_at,UTC_TIMESTAMP(6)),sent_at),ended_at=IF(@recover,NULL,UTC_TIMESTAMP(6))
            WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v;
            """, ct, args);
        if (recover)
            await ExecuteAsync(c, t, "UPDATE collector_tasks SET status='collecting',lease_until=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);", ct, args);
        else if (!a.Intent && req.Code is ("device_offline" or "device_busy" or "browser_unavailable") && a.BeforeQueueDeadline)
            await Requeue(c, t, task, true, ct);
        else
            await Terminal(c, t, task, a.Tenant, a.Check, "WEB_ANDROID_FAILED", ct);
        return new("accepted", AttemptEnded: !recover);
    }
    private static Task<int> Requeue(MySqlConnection c, MySqlTransaction t, Guid id, bool notSent, CancellationToken ct)
        => ExecuteAsync(c, t, """
            UPDATE collector_tasks SET status='retryable_failed',lease_owner=NULL,lease_until=NULL,
              attempt_count=IF(@notSent AND attempt_count>0,attempt_count-1,attempt_count),
              next_attempt_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
            """, ct, ("@id", id.ToString()), ("@notSent", notSent));

    private static async Task Terminal(MySqlConnection c, MySqlTransaction t, Guid task, Guid tenant, Guid check, string code, CancellationToken ct)
    {
        object[] args = [("@id", task.ToString()), ("@t", tenant.ToString()), ("@ch", check.ToString()), ("@code", code)];
        await ExecuteAsync(c, t, """
            UPDATE collector_tasks SET status='terminal_failed',lease_owner=NULL,lease_until=NULL,last_error_code=@code,
              completed_at=UTC_TIMESTAMP(6),updated_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@id);
            """, ct, args);
        var changed = await ExecuteAsync(c, t, """
            UPDATE visibility_checks SET status='failed',error_code=@code,captured_at=COALESCE(captured_at,UTC_TIMESTAMP(6)),updated_at=UTC_TIMESTAMP(6)
            WHERE id=UUID_TO_BIN(@ch) AND tenant_id=UUID_TO_BIN(@t) AND status IN ('pending','running');
            """, ct, args);
        if (changed > 0) await AnalysisEnqueue.QueueAsync(c, t, check, ct);
        await UpdateRunStatusAsync(c, t, tenant, task, ct, true);
    }

    /// <inheritdoc/>
    public Task<CollectorResultResponse> ResultAsync(string node, Guid task, AndroidWebResult req, CancellationToken ct)
        => Transaction(async (c, t, token) =>
        {
            var b = await GetBinding(c, t, node, req.BindingId, req.DeviceId, token);
            var a = await OwnedAttempt(c, t, b, task, req.LeaseVersion, token);
            if (!a.Intent) throw Invalid("没有发送意图的尝试不能提交回答。");
            if (req.Citations is null || req.Citations.Any(v => v is null) || req.SourceStatus is not ("complete" or "empty" or "not_exposed" or "partial" or "unreadable"))
                throw Invalid("来源列表或读取状态无效。");
            if (req.SourceStatus is "empty" or "not_exposed" && req.Citations.Count > 0)
                throw Invalid("已确认无来源或未公开时不能附上引用。");
            if (req.SourceStatus == "complete")
            {
                var urls = req.Citations.Select(item => NormalizeUrl(item.Url)?.Url).ToArray();
                if (urls.Length == 0 || urls.Any(url => url is null) || req.ReportedCitationCount is { } expected && expected != urls.Distinct(StringComparer.Ordinal).Count())
                    throw Invalid("已完整读取的来源应有可保存的真实链接，且与页面标示的来源总数相符。");
            }
            // The node's capture time is used only inside this attempt's window. An implausible value is audited and replaced by
            // the receive time rather than rejected, so a clock fault never turns a complete answer into a stuck upload.
            var received = DateTimeOffset.UtcNow;
            var reported = req.CompletedAt?.ToUniversalTime();
            var plausible = reported is { } at && Flag((await QuerySingleAsync(c, t, """
                SELECT (@at>=lease_started_at AND @at<=UTC_TIMESTAMP(6)+INTERVAL 5 SECOND) IS TRUE
                FROM collector_android_web_attempts WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v;
                """, token, ("@at", at.UtcDateTime), ("@id", task.ToString()), ("@v", req.LeaseVersion)))![0]);
            var result = await SubmitWebResultAsync(c, t, new CollectorResultCommand(a.Tenant, task, node, CollectorRegion.Cn,
                req.LeaseVersion, req.IdempotencyKey, "CN", req.CollectorBuildRevision ?? "android-browser", req.AnswerText, req.Citations,
                plausible ? reported!.Value : received, null, req.SearchQueries, req.QueryAvailability, req.ReportedCitationCount, req.SourceStatus), a.Current, token);
            if (result.Disposition == CollectorResultDisposition.Accepted)
            {
                await ExecuteAsync(c, t, """
                    UPDATE visibility_checks SET result_metadata=IF(@rejected IS NULL,
                      JSON_SET(result_metadata,'$.webEvidence.capturedAtSource',@source),
                      JSON_SET(result_metadata,'$.webEvidence.capturedAtSource',@source,'$.webEvidence.rejectedCompletedAt',@rejected))
                    WHERE id=UUID_TO_BIN(@ch) AND tenant_id=UUID_TO_BIN(@t);
                    """, token, ("@source", plausible ? "node" : "received"), ("@ch", a.Check.ToString()), ("@t", a.Tenant.ToString()),
                    ("@rejected", reported is { } bad && !plausible ? bad.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture) : null));
                object[] args = [("@id", task.ToString()), ("@v", req.LeaseVersion), ("@s", req.SourceStatus), ("@b", b.Id.ToString())];
                await ExecuteAsync(c, t, """
                    UPDATE collector_android_web_attempts SET send_state='sent',sent_at=COALESCE(sent_at,UTC_TIMESTAMP(6)),
                      ended_at=UTC_TIMESTAMP(6),source_status=@s,result_disposition='accepted'
                    WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v;
                    """, token, args);
                await ExecuteAsync(c, t, "UPDATE collector_android_web_bindings SET last_success_at=UTC_TIMESTAMP(6) WHERE id=UUID_TO_BIN(@b);", token, args);
                if (b.Migrated) await AndroidWebAccounts.AcceptedAsync(c, t, task, req.LeaseVersion, token);
                // 定向到本绑定的验证题：入库即判定是否通过（design 5.3）。
                if (b.SharedMode)
                    await AndroidWebVerificationStore.JudgeAsync(c, t, node, b.Id, b.Platform, task, req.LeaseVersion, req.SourceStatus, token);
            }
            return result with { OriginalDisposition = result.OriginalDisposition ?? result.Disposition };
        }, ct);
}
