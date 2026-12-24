using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;
using static Jogeoai.Tests.AppCreditSqlTests;
using static Jogeoai.Tests.AppCycleRunSqlTests;
using static Jogeoai.Tests.AppLeaseSqlTests;

namespace Jogeoai.Tests;

/// <summary>
/// 引用要求（迁移 093，PRD 4.4，design 5.3–5.6）：不合格的结果只留审计、检测记为未采集、退回积分；App 与网页端同一口径；重放、
/// 迟到的结果与旧采集端的各种组合。隔离库须已执行 001–093。
/// </summary>
public sealed partial class AppResultIntakeSqlTests
{
    internal static AppResultCitation[] Links(int count, string list = "cited")
        => [.. Enumerable.Range(1, count).Select(i => new AppResultCitation($"来源 {i}", "站点", $"https://source{i}.example.com/a", list))];

    private static CollectorResultResponse Unqualified(CollectorResultDisposition disposition, int? displayed, int usable)
        => new(disposition, null) { Reason = "citation_unqualified", Citations = new(displayed, usable, 80) };

    // displayed | usable | verdict | basis | failure code | failed | send state | detail | phase of the lease's device attempt.
    private static Task<string> AttemptAsync(Pool pool, AppLeasedTask task) => pool.RowAsync("""
        SELECT citations_displayed, citations_usable, citation_verdict, citation_basis, failure_code, failed_at IS NOT NULL, send_state, failure_detail, failure_phase
        FROM collector_app_device_attempts WHERE task_id = UUID_TO_BIN(@id) AND lease_version = @version;
        """, ("@id", task.Id.ToString()), ("@version", task.LeaseVersion));

    // check status | reason | answer written | rows in the citation table | credit item.
    internal static Task<string> OutcomeAsync(Pool pool, AppLeasedTask task) => pool.RowAsync("""
        SELECT c.status, c.error_code, c.answer IS NOT NULL, (SELECT COUNT(*) FROM citations WHERE check_id = c.id),
               (SELECT status FROM monitoring_credit_items WHERE check_id = c.id)
        FROM visibility_checks c WHERE c.id = UUID_TO_BIN(@id);
        """, ("@id", task.CheckId.ToString()));

    // disposition | channel | executor | verdict of one submission.
    internal static Task<string> SubmissionAsync(Pool pool, AppLeasedTask task, string key) => pool.RowAsync("""
        SELECT disposition, JSON_VALUE(provider_metadata, '$.channel'), JSON_VALUE(provider_metadata, '$.executor'),
               JSON_VALUE(provider_metadata, '$.citationQuality.verdict')
        FROM collector_result_submissions WHERE collector_task_id = UUID_TO_BIN(@id) AND idempotency_key = @key;
        """, ("@id", task.Id.ToString()), ("@key", key));

    [AppChannelMySqlFact]
    public Task AnAnswerWithoutEnoughSourcesIsAuditedNotCollectedAndNotCharged() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "引用要求", 3, "doubao");
        var binding = await pool.BindAsync(node, "AI_Apps_4KB", "doubao");
        async Task<AppLeasedTask> NextAsync()
        {
            await pool.AgePlatformAsync("doubao");
            await pool.AgeBindingAsync(binding);
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            Assert.Equal(new AppCitationRule(80), task.CitationRule);
            return task;
        }

        // No source at all.
        var none = await NextAsync();
        var bare = Result(node, none, "key-none") with { Citations = [], CitationsStatus = AppCitationsStatus.Absent };
        Assert.Equal(Unqualified(CollectorResultDisposition.Stale, 0, 0), await store.SubmitResultAsync(bare));
        Assert.Equal("0|0|none|submitted|citation_incomplete|1|sent|no_citations|post_send", await AttemptAsync(pool, none));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, none));
        Assert.Equal("未采集：未获取到足够的引用来源。", await pool.RowAsync("SELECT error_message FROM visibility_checks WHERE id = UUID_TO_BIN(@id);",
            ("@id", none.CheckId.ToString())));
        Assert.Equal("terminal_failed|1|citation_incomplete|1|1", await pool.RowAsync("""
            SELECT status, failure_count, last_error_code, completed_at IS NOT NULL, lease_until IS NULL FROM collector_tasks WHERE id = UUID_TO_BIN(@id);
            """, ("@id", none.Id.ToString())));
        Assert.Equal("stale|consumer_app|∅|none", await SubmissionAsync(pool, none, "key-none"));
        Assert.Equal($"failed|citation_incomplete|{binding}", await pool.RowAsync("""
            SELECT event_kind, error_code, BIN_TO_UUID(app_binding_id) FROM collector_attempts WHERE collector_task_id = UUID_TO_BIN(@id) AND event_kind <> 'leased';
            """, ("@id", none.Id.ToString())));
        var audit = await pool.LastEventAsync("citation_rejected", binding);
        Assert.Equal((0, 0, "none"), (audit.GetProperty("displayed").GetInt32(), audit.GetProperty("usable").GetInt32(), audit.GetProperty("verdict").GetString()));
        // The binding is neither stopped nor credited with a success.
        Assert.Equal("active|0", await pool.RowAsync("SELECT status, last_success_at IS NOT NULL FROM collector_app_bindings WHERE id = UUID_TO_BIN(@id);",
            ("@id", binding.ToString())));

        // 7 of 10 shown sources.
        var seven = await NextAsync();
        Assert.Equal(cycle.Prompts[1], seven.PromptId);
        var partial = Result(node, seven, "key-seven", citations: Links(7)) with { CitationsDisplayed = 10 };
        Assert.Equal(Unqualified(CollectorResultDisposition.Stale, 10, 7), await store.SubmitResultAsync(partial));
        Assert.Equal("10|7|below_minimum|reported|citation_incomplete|1|sent|∅|post_send", await AttemptAsync(pool, seven));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, seven));

        // 8 of 10.
        var eight = await NextAsync();
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Accepted, eight.CheckId),
            await store.SubmitResultAsync(Result(node, eight, "key-eight", citations: Links(8)) with { CitationsDisplayed = 10 }));
        Assert.Equal("10|8|qualified|reported|∅|0|sent|∅|∅", await AttemptAsync(pool, eight));
        Assert.Equal("succeeded|∅|1|8|captured", await OutcomeAsync(pool, eight));
        Assert.Equal("accepted|consumer_app|∅|qualified", await SubmissionAsync(pool, eight, "key-eight"));

        // One answer, one charge; the run is over and nothing is asked again.
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
        Assert.Equal("partial_failed|3|1|0|1|1", await RunAsync(pool.Cs, cycle.Run));
        await pool.AgePlatformAsync("doubao");
        await pool.AgeBindingAsync(binding);
        Assert.Equal(AppLeaseEmptyReason.NoTask, (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Reason);

        // A replay repeats the first verdict, with or without the counts; another result of the same lease is only late.
        Assert.Equal(Unqualified(CollectorResultDisposition.Duplicate, 0, 0), await store.SubmitResultAsync(bare));
        Assert.Equal(Unqualified(CollectorResultDisposition.Duplicate, 10, 7), await store.SubmitResultAsync(partial with { CitationsDisplayed = null }));
        var late = Result(node, seven, "key-seven-late", citations: Links(9));
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(late));
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Duplicate, null), await store.SubmitResultAsync(late));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, seven));
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
    });

    // PRD 4.4: the panels of DeepSeek and Kimi on the web are search results; every other panel, and everything an App submits, counts.
    [AppChannelMySqlFact]
    public Task SearchResultsAreNoCitationsOfDeepSeekOnTheWebButCountEverywhereElse() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("webcite");
        var cycle = await CycleAsync(rig, "网页引用", 2, "deepseek");
        var domestic = new DomesticCollectorStore(pool.Database);
        foreach (var platform in new[] { "deepseek", "qwen" })
        {
            await domestic.CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, cycle.Site, cycle.Prompts,
                [new CollectorPlatformSelection(platform, $"{platform}.consumer_web")], $"web-cite-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"));
            await WebBindAsync(pool, node, $"{platform}-01", platform, $"web-{platform}-{Guid.NewGuid():N}");
        }
        async Task<AppLeasedTask> WebAsync(string platform) => (await store.LeaseAsync(new AppLeaseCommand(node, Guid.Parse(await pool.RowAsync(
            "SELECT BIN_TO_UUID(id) FROM collector_app_bindings WHERE node_id = @node AND platform_code = @p AND channel = 'web';", ("@node", node), ("@p", platform))), 120))).Task!;
        AppResultCommand Web(AppLeasedTask task, params AppResultCitation[] citations)
            => Result(node, task, $"web-{task.Id:N}", citations: citations) with { DeviceId = $"{task.PlatformCode}-01" };

        // Only the panel: no citation, although every address is usable.
        var panel = await WebAsync("deepseek");
        Assert.Equal(new AppCitationRule(80), panel.CitationRule);
        Assert.Equal(Unqualified(CollectorResultDisposition.Stale, 0, 0), await store.SubmitResultAsync(Web(panel, Links(5, "search_results"))));
        Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|∅", await OutcomeAsync(pool, panel));
        Assert.Equal("stale|consumer_web|web_node|none", await SubmissionAsync(pool, panel, $"web-{panel.Id:N}"));

        // Inline citations decide; the panel is neither counted nor stored as citations, and stays in the raw submission.
        var inline = await WebAsync("deepseek");
        AppResultCitation cited = new("正文引用", "站点", "https://cited.example.com/1", "inline");
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Web(inline, [cited, .. Links(4, "search_results")]))).Disposition);
        Assert.Equal("1|1|qualified|submitted|∅|0|sent|∅|∅", await AttemptAsync(pool, inline));
        Assert.Equal("succeeded|∅|1|1|∅", await OutcomeAsync(pool, inline));
        Assert.Equal("1|1|5", await pool.RowAsync("""
            SELECT JSON_VALUE(c.result_metadata, '$.app.citationsTotal'), JSON_VALUE(c.result_metadata, '$.app.citationsWithUrl'), JSON_LENGTH(s.citations)
            FROM visibility_checks c JOIN collector_result_submissions s ON s.collector_task_id = c.collector_task_id WHERE c.id = UUID_TO_BIN(@id);
            """, ("@id", inline.CheckId.ToString())));
        // Reading the evidence back from the raw submission does not bring them in again.
        await using (var connection = new MySqlConnection(pool.Cs))
        {
            await connection.OpenAsync();
            var evidence = await CollectorEvidenceRecovery.ReadAsync(connection, null, rig.Tenant, cycle.Site, inline.CheckId, null, default);
            Assert.Equal("https://cited.example.com/1", Assert.Single(evidence!.LinkedSources).Url);
        }

        // The panel of the other platforms is the answer's references.
        var qwen = await WebAsync("qwen");
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Web(qwen, Links(5, "search_results")))).Disposition);
        Assert.Equal("succeeded|∅|1|5|∅", await OutcomeAsync(pool, qwen));
        // An old web node that could not read the panel says so, without a total.
        var unread = await WebAsync("qwen");
        Assert.Equal(Unqualified(CollectorResultDisposition.Stale, null, 0), await store.SubmitResultAsync(Web(unread) with
        {
            Citations = [], CitationsStatus = AppCitationsStatus.Unreadable, CitationsIssue = "sources_not_read",
        }));
        Assert.Equal("∅|0|below_minimum|submitted|citation_incomplete|1|sent|∅|post_send", await AttemptAsync(pool, unread));
        Assert.Equal(Unqualified(CollectorResultDisposition.Duplicate, null, 0), await store.SubmitResultAsync(Web(unread) with
        {
            Citations = [], CitationsStatus = AppCitationsStatus.Unreadable, CitationsIssue = "sources_not_read",
        }));

        // DeepSeek's App: whatever its list is called, its sources count.
        var app = (await store.LeaseAsync(new AppLeaseCommand(node, await pool.BindAsync(node, "AI_Apps_4KB", "deepseek"), 120))).Task!;
        Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, app, "key-deepseek-app",
            citations: Links(6, "search_results")) with { CitationsPartial = true })).Disposition);
        Assert.Equal("6|6|qualified|submitted_partial|∅|0|sent|∅|∅", await AttemptAsync(pool, app));
        Assert.Equal("succeeded|∅|1|6|captured", await OutcomeAsync(pool, app));
        // Test runs are free: only the App answer was charged.
        Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
    });

    // design 5.3: the key and the lease are looked at before the answer mode, so a late result always gets its audit row, under the
    // channel of its own lease even when the task has moved to the other one.
    [AppChannelMySqlFact]
    public Task ALateResultIsStaleWhateverModeOrChannelTheTaskHasByNow() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("late");
        var cycle = await CycleAsync(rig, "迟到结果", 1, "qwen");
        await new DomesticCollectorStore(pool.Database).CreateRunAsync(new CreateVisibilityRunCommand(rig.Tenant, cycle.Site, cycle.Prompts,
            [new CollectorPlatformSelection("qwen", "qwen.consumer_web")], $"web-late-{Guid.NewGuid():N}", RequiredWebExecutor: "web_node"));
        var web = await WebBindAsync(pool, node, "qwen-01", "qwen", $"web-qwen-{Guid.NewGuid():N}");
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, web, 120))).Task!;
        AppResultCommand Late(string key) => Result(node, task, key) with { DeviceId = "qwen-01" };
        await pool.ExecAsync("UPDATE collector_tasks SET required_answer_mode = 'fast' WHERE id = UUID_TO_BIN(@id);", ("@id", task.Id.ToString()));
        // The current lease still has to name the mode, and nothing is written when it does not.
        Assert.Equal((AppResultRules.AnswerModeMismatchCode, 400), Code(await Assert.ThrowsAsync<CollectorStoreException>(() => store.SubmitResultAsync(Late("key-live")))));

        // The task has moved to the App and waits there with the mode fast.
        await pool.ExecAsync("""
            UPDATE collector_tasks SET channel = 'consumer_app', required_web_executor = NULL, status = 'pending', lease_owner = NULL, lease_until = NULL,
                lease_app_binding_id = NULL, lease_version = lease_version + 1 WHERE id = UUID_TO_BIN(@id);
            """, ("@id", task.Id.ToString()));
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Stale, null), await store.SubmitResultAsync(Late("key-late")));
        Assert.Equal("stale|consumer_web|web_node|∅", await SubmissionAsync(pool, task, "key-late"));
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Duplicate, null), await store.SubmitResultAsync(Late("key-late")));
        Assert.Equal("pending|2|-|1|0|-|-", await TaskAsync(pool.Cs, task.Id));
        await pool.FinishAsync(task.Id);
    });

    // design 5.5: the collector judged the sources itself. Under the citation rule that is final on both channels.
    [AppChannelMySqlFact]
    public Task AReportedCitationFailureEndsTheTaskAndKeepsItsCounts() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        await CycleAsync(rig, "上报引用失败", 2, "doubao");
        async Task FailAsync(string device, AppFailureDetail detail, int? displayed, int? usable, string attempt)
        {
            var binding = await pool.BindAsync(node, device, "doubao");
            await pool.AgePlatformAsync("doubao");
            var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
            var command = new AppFailureCommand(node, binding, AppFailureCode.CitationIncomplete, CollectorPhase.PostSend, new(task.Id, task.LeaseVersion),
                "sent", DateTimeOffset.UtcNow, detail, displayed, usable);
            var response = await store.ReportFailureAsync(command);
            Assert.Equal((AppBindingStatus.Active, null, CollectorTaskDisposition.Failed), (response.BindingStatus, response.StopReason, response.TaskDisposition));
            Assert.Equal(attempt, await AttemptAsync(pool, task));
            Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, task));
            // The report again: the lease is over.
            Assert.Equal(CollectorTaskDisposition.Stale, (await store.ReportFailureAsync(command)).TaskDisposition);
        }
        await FailAsync("AVD_1", AppFailureDetail.NoCitations, 0, 0, "0|0|none|collector|citation_incomplete|1|sent|no_citations|post_send");
        // An old collector sends no counts.
        await FailAsync("AVD_2", AppFailureDetail.CitationListPartial, null, null,
            "∅|∅|below_minimum|collector|citation_incomplete|1|sent|citation_list_partial|post_send");
        Assert.Equal("1000.000|0.000|0.000", await AccountAsync(pool, rig.Tenant));
    });

    // Web monitoring checks are reserved when their slot is expanded: both ways of failing the rule give the credits back, once, also when
    // the same result arrives twice at the same time.
    [AppChannelMySqlFact]
    public Task WebMonitoringWithoutEnoughSourcesReleasesItsCreditsOnce() => PoolAsync(async (pool, seedTenant) =>
    {
        var restore = await OpenWebChannelAsync(pool.Cs);
        try
        {
            var rig = Build(pool.Cs, await seedTenant());
            var store = pool.Store(rig.Tenant);
            var (node, _) = await pool.NodeAsync("webmoncite");
            var (_, plan, _) = await WebBrandAsync(rig, "网页监控引用", 3, "kimi");
            var run = (await RunSlotAsync(rig, plan, 3)).RunId!.Value;
            await pool.ExecAsync("UPDATE collector_tasks SET deadline_at = UTC_TIMESTAMP(6) + INTERVAL 6 DAY WHERE run_id = UUID_TO_BIN(@run);", ("@run", run.ToString()));
            var binding = await WebBindAsync(pool, node, "kimi-01", "kimi", $"web-kimi-{Guid.NewGuid():N}");
            async Task<AppLeasedTask> NextAsync()
            {
                var task = (await store.LeaseAsync(new AppLeaseCommand(node, binding, 120))).Task!;
                Assert.Equal((run, AppCitationRule.Current), (task.RunId, task.CitationRule));
                return task;
            }
            Task<string> LedgerAsync(AppLeasedTask task) => pool.RowAsync("""
                SELECT COALESCE(SUM(entry_type = 'release'), 0), COALESCE(SUM(entry_type = 'capture'), 0) FROM credit_ledger WHERE monitoring_check_id = UUID_TO_BIN(@check);
                """, ("@check", task.CheckId.ToString()));
            Assert.Equal("970.000|30.000|0.000", await AccountAsync(pool, rig.Tenant));

            // Only Kimi's search results, submitted twice at once.
            var panel = await NextAsync();
            var result = Result(node, panel, "key-web-panel", citations: Links(5, "search_results")) with { DeviceId = "kimi-01" };
            var both = await Task.WhenAll(Task.Run(() => store.SubmitResultAsync(result)), Task.Run(() => store.SubmitResultAsync(result)));
            Assert.Equal([Unqualified(CollectorResultDisposition.Duplicate, 0, 0), Unqualified(CollectorResultDisposition.Stale, 0, 0)],
                both.OrderBy(response => response.Disposition.ToString(), StringComparer.Ordinal));
            Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, panel));
            Assert.Equal("1|0", await LedgerAsync(panel));
            Assert.Equal("980.000|20.000|0.000", await AccountAsync(pool, rig.Tenant));

            // The web node judged the answer itself.
            var reported = await NextAsync();
            Assert.Equal(CollectorTaskDisposition.Failed, (await store.ReportFailureAsync(new AppFailureCommand(node, binding, AppFailureCode.CitationIncomplete,
                CollectorPhase.PostSend, new(reported.Id, reported.LeaseVersion), "sent", DateTimeOffset.UtcNow, null, 10, 7))).TaskDisposition);
            Assert.Equal("10|7|below_minimum|collector|citation_incomplete|1|sent|∅|post_send", await AttemptAsync(pool, reported));
            Assert.Equal("cancelled|APP_NOT_COLLECTED_CITATIONS|0|0|released", await OutcomeAsync(pool, reported));
            Assert.Equal("1|0", await LedgerAsync(reported));
            Assert.Equal("990.000|10.000|0.000", await AccountAsync(pool, rig.Tenant));

            // 98 long sources fill the size limit, so the 40 left out for it count: 138 of 140 instead of 98.
            var full = await NextAsync();
            AppResultCitation[] large = [.. Enumerable.Range(1, 98).Select(i => new AppResultCitation(new string('题', 512), new string('站', 255),
                $"https://source{i:000}.example.com/{new string('a', 180)}", "inline"))];
            Assert.Equal(CollectorResultDisposition.Accepted, (await store.SubmitResultAsync(Result(node, full, "key-web-full", citations: large) with
            {
                DeviceId = "kimi-01", CitationsDisplayed = 140, CitationsOmitted = 40,
            })).Disposition);
            Assert.Equal("140|138|qualified|reported|∅|0|sent|∅|∅", await AttemptAsync(pool, full));
            Assert.Equal("succeeded|∅|1|98|captured", await OutcomeAsync(pool, full));
            Assert.Equal("990.000|0.000|10.000", await AccountAsync(pool, rig.Tenant));
        }
        finally { await restore(); }
    });

    // Tasks created before 093 keep the old rule on both paths: the answer counts without a source, and the attempt is not judged.
    [AppChannelMySqlFact]
    public Task ATaskWithoutTheRuleAcceptsAnAnswerWithoutSources() => PoolAsync(async (pool, seedTenant) =>
    {
        var rig = Build(pool.Cs, await seedTenant());
        var store = pool.Store(rig.Tenant);
        var (node, _) = await pool.NodeAsync("mac");
        var cycle = await CycleAsync(rig, "旧任务", 1, "deepseek");
        await WithoutCitationRuleAsync(pool, cycle.Run);
        var task = (await store.LeaseAsync(new AppLeaseCommand(node, await pool.BindAsync(node, "AI_Apps_4KB", "deepseek"), 120))).Task!;
        Assert.Null(task.CitationRule);
        Assert.Equal(new CollectorResultResponse(CollectorResultDisposition.Accepted, task.CheckId), await store.SubmitResultAsync(
            Result(node, task) with { Citations = [], CitationsStatus = AppCitationsStatus.Absent }));
        Assert.Equal("∅|∅|∅|∅|∅|0|sent|∅|∅", await AttemptAsync(pool, task));
        Assert.Equal("succeeded|∅|1|0|captured", await OutcomeAsync(pool, task));
    });
}
