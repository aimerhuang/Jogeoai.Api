using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// App 结果入库（implement 6.3，contract.md 9.6，results.md 8.1）。加锁顺序：租约的绑定 → 任务 → 租户的积分账户 →
/// 检测与分析状态 → Run。绑定行先于任务行加锁，与领取、失败上报的顺序一致；绑定取自任务的租约，不采信请求。
/// </summary>
public sealed partial class AppCollectorPoolStore
{
    // chk_visibility_result_metadata_size allows 16384 bytes of the stored JSON text; the rest is headroom.
    private const int ResultMetadataBudgetBytes = 16_000;

    // ck_collector_submissions_citations_size.
    private const int SubmissionCitationsBytes = 262_144;

    // The collector stops adding sources before the one that would pass SubmissionCitationsBytes. One source is smaller than this: title,
    // site and URL have at most 2,815 characters (about 8.4 KB when all of them are Chinese), plus escapes.
    private const int SubmissionCitationMaxBytes = 16_384;

    // ck_visibility_checks_search_size.
    private const int SearchQueriesBytes = 65_536;

    /// <summary>result_metadata.app.sourcesWithoutUrl 的条数上限（results.md 8.1）。</summary>
    internal const int MaxSourcesWithoutUrl = 100;

    // Non-ASCII text is written as it is, like MySQL's own JSON text, so that byte counts can be estimated before the write.
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record LeaseBinding(Guid Id, string NodeId, string DeviceId, string AccountLabel);

    /// <inheritdoc />
    public async Task<CollectorResultResponse> SubmitResultAsync(AppResultCommand command, CancellationToken cancellationToken = default)
    {
        command = AppResultRules.Validate(command);
        var hash = AppResultRules.PayloadHash(command.AnswerText, command.Citations);
        var citations = JsonSerializer.Serialize(command.Citations, Stored);
        if (StoredJsonBytes(citations) > SubmissionCitationsBytes)
            throw new CollectorStoreException(AppResultRules.InvalidCode, "citations 的总大小超过上限。", 400);
        var queries = command.SearchQueries is null ? null : JsonSerializer.Serialize(command.SearchQueries, Stored);
        if (queries is not null && StoredJsonBytes(queries) > SearchQueriesBytes)
            throw new CollectorStoreException(AppResultRules.InvalidCode, "searchQueries 的总大小超过上限。", 400);
        // The binding is locked before the task, so it is read from the task first without a lock; if the lease moved to
        // another binding in between, the transaction starts over (a lease that keeps moving is not the submitter's).
        for (var attempt = 1; ; attempt++)
        {
            var response = await InTransactionAsync(async (c, t, ct)
                => Done(await SubmitAsync(c, t, command, hash, citations, queries, lastAttempt: attempt >= 3, ct)), cancellationToken);
            if (response is not null) return Pulsed(response);
        }
    }

    private async Task<CollectorResultResponse?> SubmitAsync(MySqlConnection c, MySqlTransaction t, AppResultCommand command, string hash,
        string citations, string? queries, bool lastAttempt, CancellationToken ct)
    {
        await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
        var task = ("@task", (object)command.TaskId.ToString());
        var glance = await QuerySingleAsync(c, t,
            "SELECT BIN_TO_UUID(lease_app_binding_id), channel, required_web_executor FROM collector_tasks WHERE id = UUID_TO_BIN(@task);", ct, task);
        // A task of the old desktop web path is not a node task: the node route does not say whether it exists.
        // 090: web_node tasks are node tasks too; they are accepted only from the web binding that holds the lease (checked below).
        var webTask = glance is not null && IsWebNodeTask(glance[1], glance[2].Length == 0 ? null : glance[2]);
        if (glance is null || (glance[1] != AppChannel && !webTask)) throw new CollectorStoreException("TASK_NOT_FOUND", "采集任务不存在。", 404);
        LeaseBinding? binding = null;
        if (glance[0].Length > 0)
        {
            var bindingChannel = await HasWebNodeAsync(c, t, ct) ? "channel" : $"'{AppBindingChannel}'";
            var owner = await QuerySingleAsync(c, t, $"""
                SELECT node_id, device_id, account_label, {bindingChannel} FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id) FOR UPDATE;
                """, ct, ("@id", glance[0]));
            if (owner is not null && TaskMatchesBinding(owner[3], glance[1], glance[2].Length == 0 ? null : glance[2]))
                binding = new LeaseBinding(Guid.Parse(glance[0]), owner[0], owner[1], owner[2]);
        }
        // From 075 the task's required answer mode is read as well (before it no task has one and the column is not referenced).
        var answerModes = await AppChannelSchema.HasAnswerModeControlAsync(c, t, ct);
        // Likewise the citation rule from 093: before it, and for the tasks created before it, an answer needs no sources.
        var citationRules = await PlatformRouteSchema.IsMigratedAsync(c, t, ct);
        var row = await QuerySingleAsync(c, t, $"""
            SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(run_id), BIN_TO_UUID(check_id), status, lease_owner, lease_version,
                   (lease_until IS NOT NULL AND lease_until > UTC_TIMESTAMP(6)), BIN_TO_UUID(lease_app_binding_id), question_snapshot,
                   COALESCE(prompt_rule_version, 0), region, DATE_FORMAT(UTC_TIMESTAMP(6), '%Y-%m-%dT%H:%i:%s.%fZ'),
                   {(answerModes ? "required_answer_mode" : "NULL")}, platform_code, {(citationRules ? "citation_rule" : "NULL")}
            FROM collector_tasks WHERE id = UUID_TO_BIN(@task) FOR UPDATE;
            """, ct, task) ?? throw new CollectorStoreException("TASK_NOT_FOUND", "采集任务不存在。", 404);
        var moved = !string.Equals(row[7], glance[0], StringComparison.OrdinalIgnoreCase);
        if (moved && !lastAttempt) return null;
        var (tenantId, runId, checkId) = (Guid.Parse(row[0]), Guid.Parse(row[1]), Guid.Parse(row[2]));

        // The same comparison the collector makes locally: an answer that is the question is not a sample.
        if (AppResultRules.IsEcho(command.AnswerText, row[8]))
            throw new CollectorStoreException(AppResultRules.EchoCode, "回答与提问原文相同（回显），不是有效样本。", 400);

        var key = ("@key", (object)command.IdempotencyKey);
        var prior = await QuerySingleAsync(c, t, """
            SELECT disposition, payload_hash, JSON_VALUE(provider_metadata, '$.citationQuality.verdict'),
                   JSON_VALUE(provider_metadata, '$.citationQuality.displayed'), JSON_VALUE(provider_metadata, '$.citationQuality.usable')
            FROM collector_result_submissions
            WHERE collector_task_id = UUID_TO_BIN(@task) AND idempotency_key = @key LIMIT 1;
            """, ct, task, key);
        if (prior is not null)
        {
            if (!string.Equals(prior[1], hash, StringComparison.Ordinal))
                throw new CollectorStoreException(AppResultRules.IdempotencyConflictCode, "该幂等键已用于内容不同的结果。", 409);
            await InsertResultAttemptAsync(c, t, command, row, "duplicate", null, null, ct);
            // The sample exists only if the first submission was accepted. One refused for its sources says so again: the first verdict stands.
            var response = new CollectorResultResponse(CollectorResultDisposition.Duplicate, prior[0] == "accepted" ? checkId : null);
            return prior[0] != "accepted" && prior[2].Length > 0
                ? CitationsRefused(response, prior[3].Length == 0 ? null : Int(prior[3]), Int(prior[4]))
                : response;
        }

        // The node must hold the current lease: its own node, a binding of that node, the same version, not expired; and
        // the check must still be open (every App writer of a check holds its task lock, so this read is stable).
        var check = await QuerySingleAsync(c, t, """
            SELECT status, COALESCE(OCTET_LENGTH(result_metadata), 0), provider FROM visibility_checks
            WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant);
            """, ct, ("@check", checkId.ToString()), ("@tenant", tenantId.ToString()));
        var live = !moved && binding is not null && string.Equals(binding.NodeId, command.NodeId, StringComparison.Ordinal)
            && string.Equals(binding.DeviceId, command.DeviceId, StringComparison.Ordinal)
            && (row[3] is "leased" or "collecting") && string.Equals(row[4], command.NodeId, StringComparison.Ordinal)
            && Int(row[5]) == command.LeaseVersion && Flag(row[6]) && check is not null && (check[0] is "pending" or "running");

        // design 2.5: a task with a required answer mode takes only a result whose confirmed mode is that mode. Like an echo the
        // result is refused as a whole: nothing is written, nothing is settled (the check keeps its held reservation), and the
        // lease running out counts as that attempt's failure, which puts the task back in the queue for another device.
        // Only a live lease is checked: a late or repeated result (whose task may ask for another mode by now) gets its audit row instead.
        // A task without a required mode ignores the field. It should never happen: the collector does not send otherwise.
        if (live && AnswerModeRules.TryParse(row[12], out var required) && command.ConfirmedAnswerMode != required)
            throw new CollectorStoreException(AppResultRules.AnswerModeMismatchCode,
                $"任务要求以{(required == AnswerMode.Deep ? "深度思考" : "快速回答")}模式采集，结果{(command.ConfirmedAnswerMode is null ? "没有确认回答模式" : "确认的回答模式与之不同")}，不入库。", 400);

        // PRD 4.4: the sources decide whether the answer counts. Only a live result is judged; the excluded lists stay in the raw submission.
        var platform = row[13];
        var quality = live && row[14] == "1"
            ? CitationQualityRules.Judge(command, platform, webTask, command.Citations.Count >= AppResultRules.MaxCitations
                || StoredJsonBytes(citations) > SubmissionCitationsBytes - SubmissionCitationMaxBytes)
            : null;
        // What the task is now says nothing about an old lease: the audit row names the channel of the lease it was submitted under.
        var auditWeb = live ? webTask : await LeaseWasWebAsync(c, t, command, ct) ?? webTask;

        // An expired submission is audit-only. It retains the client times as reported metadata and its server receipt time.
        DateTimeOffset? sampleSentAt = null;
        var sampleCompletedAt = ParseIso(row[11]);
        if (live)
        {
            var send = await RecordSendAsync(c, t, new AppSentCommand(command.NodeId, binding!.Id, command.TaskId, command.LeaseVersion,
                command.SentAt), true, ct);
            if (send.Disposition == "stale")
                throw new CollectorStoreException("ATTEMPT_NOT_FOUND", "无法核实设备尝试，必须先处理旧租约。", 409);
            (sampleSentAt, sampleCompletedAt) = SampleTimes(send.LeasedAt, send.PreviouslySentAt, send.ReceivedAt,
                command.CompletedAt - command.SentAt);
        }

        await ExecuteAsync(c, t, """
            INSERT INTO collector_result_submissions
                (id, tenant_id, collector_task_id, lease_version, node_id, region, idempotency_key, payload_hash, disposition,
                 answer_text, citations, egress_country, collector_build_revision, provider_metadata, completed_at, received_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@task), @version, @node, @region, @key, @hash, @disposition,
                 @answer, @citations, 'CN', @revision, @metadata, @completed, UTC_TIMESTAMP(6));
            """, ct, task, key, ("@id", Guid.NewGuid().ToString()), ("@tenant", tenantId.ToString()), ("@version", command.LeaseVersion),
            ("@node", command.NodeId), ("@region", row[10]), ("@hash", hash), ("@disposition", live && quality is not { Qualified: false } ? "accepted" : "stale"),
            ("@answer", command.AnswerText), ("@citations", citations), ("@revision", command.CollectorBuildRevision),
            ("@metadata", JsonSerializer.Serialize(new
            {
                channel = auditWeb ? WebNodeTaskChannel : AppChannel, executor = auditWeb ? WebNodeExecutor : null, sentAt = sampleSentAt?.UtcDateTime, reportedSentAt = command.SentAt.UtcDateTime,
                reportedCompletedAt = command.CompletedAt.UtcDateTime, citationsStatus = AppContractNames.ToStorage(command.CitationsStatus),
                citationsIssue = command.CitationsIssue, citationsPartial = command.CitationsPartial,
                searchState = new
                {
                    webSearch = AppContractNames.ToStorage(command.WebSearch), deepThinking = AppContractNames.ToStorage(command.DeepThinking),
                    searchQueries = command.SearchQueries, queryAvailability = command.QueryAvailability,
                },
                device = new { deviceId = command.DeviceId, androidVersion = command.AndroidVersion, abi = command.Abi },
                app = new { package = command.AppPackage, version = command.AppVersion },
                screenshotSha256 = command.ScreenshotSha256,
                // excludedList names the list that is no citation, so that readers of the raw submission leave it out too.
                citationQuality = quality is null ? null : new
                {
                    displayed = quality.Displayed, usable = quality.Usable, verdict = AppContractNames.ToStorage(quality.Verdict),
                    basis = AppContractNames.ToStorage(quality.Basis), minUsablePercent = CitationQualityRules.MinUsablePercent,
                    excludedList = CitationQualityRules.ExcludesSearchResults(platform, webTask) ? CitationQualityRules.SearchResultsList : null,
                },
            }, Stored)), ("@completed", sampleCompletedAt.UtcDateTime));
        if (!live)
        {
            await InsertResultAttemptAsync(c, t, command, row, "stale", hash, null, ct);
            return new CollectorResultResponse(CollectorResultDisposition.Stale, null);
        }

        var lease = binding!;
        if (quality is not null)
        {
            await ExecuteAsync(c, t, """
                UPDATE collector_app_device_attempts
                SET citations_displayed = @displayed, citations_usable = @usable, citation_verdict = @verdict, citation_basis = @basis
                WHERE task_id = UUID_TO_BIN(@task) AND lease_version = @version;
                """, ct, task, ("@version", command.LeaseVersion), ("@displayed", quality.Displayed), ("@usable", quality.Usable),
                ("@verdict", AppContractNames.ToStorage(quality.Verdict)), ("@basis", AppContractNames.ToStorage(quality.Basis)));
            if (!quality.Qualified)
            {
                await RejectCitationsAsync(c, t, command, row, lease, quality, hash, ct);
                return CitationsRefused(new CollectorResultResponse(CollectorResultDisposition.Stale, null), quality.Displayed, quality.Usable);
            }
            // The sample carries only the sources that count.
            command = command with { Citations = CitationQualityRules.Counted(command.Citations, platform, webTask) };
        }

        // Credits first (the account row), then the check, the analysis state and the run. A check without a held
        // reservation (it should not exist) is still a valid sample: it is recorded and nothing is charged.
        // Web node test runs are created by a system administrator and are not charged (090, check provider domestic_collector):
        // nothing is held, nothing is captured. Web monitoring checks (web_collector, 12-21-web-channel-monitoring) were reserved when
        // their slot was expanded and are captured here like App checks.
        var webMonitoring = webTask && MonitoringProviders.IsWeb(check![2]);
        if ((!webTask || webMonitoring) && !await AppCreditReservations.CaptureAsync(c, t, tenantId, checkId, ct))
            await InsertEventAsync(c, t, new AppEvent("result_without_reservation", NodeActor(command.NodeId), command.NodeId, lease.Id,
                TaskId: command.TaskId, Detail: new { checkId, leaseVersion = command.LeaseVersion }), ct);

        var (withUrl, metadata) = AppMetadata(command, lease, Int(row[9]), ResultMetadataBudgetBytes - Int(check![1]), quality);
        // result_metadata keeps whatever else is stored on the row; only its "app" member is written.
        await ExecuteAsync(c, t, """
            UPDATE visibility_checks
            SET status = 'succeeded', answer = @answer, answer_present = TRUE, capture_mode = @capture, evidence_class = @evidence,
                search_queries = COALESCE(CAST(@queries AS JSON), search_queries),
                query_availability = COALESCE(@availability, query_availability),
                collector_task_id = UUID_TO_BIN(@task), collector_node_id = @node, collector_region = @region,
                collector_build_revision = @revision, captured_at = @completed, result_hash = @hash,
                app_binding_id = UUID_TO_BIN(@binding),
                result_metadata = JSON_SET(COALESCE(result_metadata, JSON_OBJECT()), '$.app', CAST(@app AS JSON)),
                error_code = NULL, error_message = NULL, updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@check) AND tenant_id = UUID_TO_BIN(@tenant);
            """, ct, task, ("@answer", command.AnswerText), ("@capture", webTask ? WebNodeCaptureMode : AppChannelDefinition.CaptureMode),
            ("@evidence", AppChannelDefinition.EvidenceClass), ("@queries", queries),
            ("@availability", command.QueryAvailability == "unreadable" ? "unknown"
                : command.QueryAvailability ?? (command.SearchQueries is null ? null : command.SearchQueries.Count > 0 ? "available" : "empty")),
            ("@node", command.NodeId), ("@region", row[10]), ("@revision", command.CollectorBuildRevision),
            ("@completed", sampleCompletedAt.UtcDateTime), ("@hash", hash), ("@binding", lease.Id.ToString()), ("@app", metadata),
            ("@check", checkId.ToString()), ("@tenant", tenantId.ToString()));
        // Only sources with a usable URL enter the citation table, numbered in the order they were shown (as the web intake does).
        for (var i = 0; i < withUrl.Count; i++)
            await ExecuteAsync(c, t, """
                INSERT INTO citations (id, check_id, normalized_url, title, source_domain, position, created_at)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@check), @url, @title, @domain, @position, UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE title = COALESCE(VALUES(title), title);
                """, ct, ("@id", Guid.NewGuid().ToString()), ("@check", checkId.ToString()), ("@url", withUrl[i].Url),
                ("@title", withUrl[i].Title), ("@domain", withUrl[i].Domain), ("@position", i + 1));
        await ExecuteAsync(c, t, $"""
            UPDATE collector_tasks SET status = 'succeeded', lease_owner = NULL, lease_until = NULL,{(citationRules ? " switch_at = NULL," : "")}
                completed_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@task);
            UPDATE collector_app_bindings SET last_success_at = UTC_TIMESTAMP(6), last_seen_at = UTC_TIMESTAMP(6), updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@binding);
            """, ct, task, ("@binding", lease.Id.ToString()));
        await InsertResultAttemptAsync(c, t, command, row, "accepted", hash, lease.Id, ct);
        await AnalysisEnqueue.QueueAsync(c, t, checkId, ct);
        await AppCollectionStore.UpdateRunStatusAsync(c, t, runId, ct);
        return new CollectorResultResponse(CollectorResultDisposition.Accepted, checkId);
    }

    private static CollectorResultResponse CitationsRefused(CollectorResultResponse response, int? displayed, int usable)
        => response with
        {
            Reason = CitationQualityRules.UnqualifiedReason,
            Citations = new AppCitationCounts(displayed, usable, CitationQualityRules.MinUsablePercent),
        };

    // Whether the lease a submission names was held by a web binding; null when there was no such lease.
    private static async Task<bool?> LeaseWasWebAsync(MySqlConnection c, MySqlTransaction t, AppResultCommand command, CancellationToken ct)
    {
        if (!await HasWebNodeAsync(c, t, ct)) return null;
        var row = await QuerySingleAsync(c, t, """
            SELECT b.channel FROM collector_app_device_attempts a JOIN collector_app_bindings b ON b.id = a.binding_id
            WHERE a.task_id = UUID_TO_BIN(@task) AND a.lease_version = @version;
            """, ct, ("@task", command.TaskId.ToString()), ("@version", command.LeaseVersion));
        return row is null ? null : row[0] == WebBindingChannel;
    }

    /// <summary>
    /// 引用不合格的结果（PRD 4.4）：这次尝试与任务记为 citation_incomplete；国内平台的主渠道任务转备用渠道重新采集，预留沿用
    /// （<see cref="PlatformTaskTransfer"/>）；没有备用、备用不可用或已经在备用渠道时，检测记为未采集并退回预留的积分。不写回答与引用，不结算，
    /// 也不影响绑定的状态与最近成功时间。原始提交与判定已写入 collector_result_submissions 和设备尝试行。同一渠道不再重新提问。
    /// </summary>
    private async Task RejectCitationsAsync(MySqlConnection c, MySqlTransaction t, AppResultCommand command, string[] taskRow,
        LeaseBinding lease, CitationQuality quality, string hash, CancellationToken ct)
    {
        var code = AppContractNames.ToStorage(AppFailureCode.CitationIncomplete);
        var task = ("@task", (object)command.TaskId.ToString());
        await ExecuteAsync(c, t, """
            UPDATE collector_app_device_attempts
            SET failed_at = UTC_TIMESTAMP(6), failure_code = @code, send_state = 'sent', failure_phase = @phase, failure_detail = @detail
            WHERE task_id = UUID_TO_BIN(@task) AND lease_version = @version;
            UPDATE collector_tasks SET status = 'terminal_failed', lease_owner = NULL, lease_until = NULL, failure_count = failure_count + 1,
                last_error_code = @code, last_error_message = @message, updated_at = UTC_TIMESTAMP(6)
            WHERE id = UUID_TO_BIN(@task);
            """, ct, task, ("@version", command.LeaseVersion), ("@code", code), ("@phase", AppContractNames.ToStorage(CollectorPhase.PostSend)),
            ("@detail", quality.Verdict == CitationVerdict.None ? AppContractNames.ToStorage(AppFailureDetail.NoCitations) : null),
            ("@message", "The answer does not have enough usable sources"));
        await InsertResultAttemptAsync(c, t, command, taskRow, "failed", hash, lease.Id, ct, code);
        await InsertEventAsync(c, t, new AppEvent("citation_rejected", NodeActor(command.NodeId), command.NodeId, lease.Id, taskRow[13], command.TaskId,
            new
            {
                leaseVersion = command.LeaseVersion, displayed = quality.Displayed, usable = quality.Usable,
                verdict = AppContractNames.ToStorage(quality.Verdict), basis = AppContractNames.ToStorage(quality.Basis),
            }), ct);
        if (!await PlatformTaskTransfer.TryTransferAsync(c, t, command.TaskId, PlatformRouteRules.CitationUnqualified, OpenTenants(),
                new(NodeActor(command.NodeId), command.NodeId, lease.Id), ct))
            await AppCollectionStore.MarkNotCollectedAsync(c, t, command.TaskId, Guid.Parse(taskRow[0]), Guid.Parse(taskRow[2]),
                AppNotCollectedCodes.Citations, ct);
        await AppCollectionStore.UpdateRunStatusAsync(c, t, Guid.Parse(taskRow[1]), ct);
    }

    // Bound the duration before arithmetic: even the full representable range of client timestamps cannot overflow server time.
    internal static (DateTimeOffset SentAt, DateTimeOffset CompletedAt) SampleTimes(DateTimeOffset leasedAt, DateTimeOffset? priorReceipt,
        DateTimeOffset receivedAt, TimeSpan reportedDuration)
    {
        var duration = reportedDuration > TimeSpan.Zero ? reportedDuration : TimeSpan.Zero;
        if (priorReceipt is { } sentAt)
            return (sentAt, receivedAt - sentAt <= duration ? receivedAt : sentAt + duration);
        return (receivedAt - leasedAt <= duration ? leasedAt : receivedAt - duration, receivedAt);
    }

    /// <summary>
    /// 把引用分成两部分并生成 result_metadata 的 app 块（results.md 8.1）：URL 可用（与网页结果入库相同的规范化规则）的进入引用表；
    /// 其余的只保留标题、站点名和列表名，放进 sourcesWithoutUrl。该列表最多 <see cref="MaxSourcesWithoutUrl"/> 条，
    /// 并且整个块不超过 <paramref name="budgetBytes"/>（列上有 16384 字节的约束）：放不下时从末尾去掉，
    /// citationsTotal 与 citationsWithUrl 仍是完整的计数，完整的引用列表在 collector_result_submissions 里。
    /// 块里的 sourcesWithoutUrlTruncated 明确写出这份列表是否被截断（保留的条数少于没有 URL 的引用总数时为 true），
    /// 读取方不必再从条数差推断。
    /// </summary>
    internal static (List<(string Url, string Domain, string? Title)> WithUrl, string Metadata) AppMetadata(AppResultCommand command,
        string deviceId, string accountLabel, int promptRuleVersion, int budgetBytes, CitationQuality? quality = null)
    {
        var withUrl = new List<(string Url, string Domain, string? Title)>();
        var without = new List<object>();
        foreach (var citation in command.Citations)
        {
            if (citation.Url is { } url && AppResultRules.NormalizeCitationUrl(url) is { } normalized) withUrl.Add((normalized.Url, normalized.Domain, citation.Title));
            else if (without.Count < MaxSourcesWithoutUrl) without.Add(new { title = citation.Title, site = citation.Site, list = citation.List });
        }
        // Every source that is not a citation, whether or not it is kept below.
        var withoutTotal = command.Citations.Count - withUrl.Count;
        while (true)
        {
            var json = JsonSerializer.Serialize(new
            {
                deviceId, androidVersion = command.AndroidVersion, appPackage = command.AppPackage, appVersion = command.AppVersion, accountLabel,
                webSearch = AppContractNames.ToStorage(command.WebSearch), deepThinking = AppContractNames.ToStorage(command.DeepThinking),
                citationsStatus = AppContractNames.ToStorage(command.CitationsStatus), citationsIssue = command.CitationsIssue,
                queryAvailability = command.QueryAvailability, citationsPartial = command.CitationsPartial,
                citationsTotal = command.Citations.Count, citationsWithUrl = withUrl.Count, sourcesWithoutUrl = without,
                // The judged counts (PRD 4.4), for the customer's citation summary; an answer that was not judged has none, and a partial
                // list nobody gave a total for leaves the total out.
                citationsDisplayed = quality is { Basis: CitationBasis.SubmittedPartial } ? null : quality?.Displayed, citationsUsable = quality?.Usable,
                // The member name is AppAnswerMetadataCodec.TruncatedMember, which the answer detail reads.
                sourcesWithoutUrlTruncated = without.Count < withoutTotal,
                screenshotSha256 = command.ScreenshotSha256, promptRuleVersion,
            }, Stored);
            if (without.Count == 0 || StoredJsonBytes(json) + "{\"app\": }".Length <= budgetBytes) return (withUrl, json);
            without.RemoveAt(without.Count - 1);
        }
    }

    private static (List<(string Url, string Domain, string? Title)> WithUrl, string Metadata) AppMetadata(AppResultCommand command,
        LeaseBinding binding, int promptRuleVersion, int budgetBytes, CitationQuality? quality)
        => AppMetadata(command, binding.DeviceId, binding.AccountLabel, promptRuleVersion, budgetBytes, quality);

    /// <summary>
    /// JSON 文本写进 MySQL 的 JSON 列之后的字节数上界：MySQL 在每个逗号和冒号后面多写一个空格，非 ASCII 字符按 UTF-8 原样输出。
    /// 字符串内部的逗号和冒号也被算进去，所以只会高估。
    /// </summary>
    internal static int StoredJsonBytes(string json) => Encoding.UTF8.GetByteCount(json) + json.Count(character => character is ',' or ':');

    // The attempt carries the binding only when the result was judged (accepted, or failed for its sources): a stale or repeated submission names no binding.
    private static Task<int> InsertResultAttemptAsync(MySqlConnection c, MySqlTransaction t, AppResultCommand command, string[] taskRow,
        string eventKind, string? hash, Guid? bindingId, CancellationToken ct, string? errorCode = null)
        => ExecuteAsync(c, t, """
            INSERT INTO collector_attempts (id, tenant_id, collector_task_id, lease_version, node_id, region, event_kind, idempotency_key,
                payload_hash, app_binding_id, error_code, created_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@task), @version, @node, @region, @event, @key, @hash,
                UUID_TO_BIN(@binding), @error, UTC_TIMESTAMP(6));
            """, ct, ("@id", Guid.NewGuid().ToString()), ("@tenant", taskRow[0]), ("@task", command.TaskId.ToString()),
            ("@version", command.LeaseVersion), ("@node", command.NodeId), ("@region", taskRow[10]), ("@event", eventKind),
            ("@key", command.IdempotencyKey), ("@hash", hash), ("@binding", bindingId?.ToString()), ("@error", errorCode));
}
