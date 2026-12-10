using System.Data;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 安卓网页自动验证（design 第 5 节）。验证题是系统租户（迁移 071）下的一条普通安卓网页任务，定向到被验证的绑定
/// （collector_tasks.web_target_binding_id），走与正式任务相同的领取、发题、回传链路。
/// <list type="bullet">
/// <item>建单：已批准、启用、已声明、未验证、探测与设备新鲜、契约复核时间非空且不在未来、不在冷却、平台未熔断、账号可用、
/// 终端协议 2 及以上、没有在途验证题、退避已到的共享绑定，每轮最多 <see cref="AndroidWebVerificationOptions.BatchSize"/> 条；
/// 复用 <see cref="DomesticCollectorStore.CreateRunAsync"/>，幂等键见 <see cref="CollectorVerificationDefinition.IdempotencyKey"/>。</item>
/// <item>通过：回传入库时由 <see cref="JudgeAsync"/> 判定（结果被接受、任务成功、回答非空、尝试的账号和契约等于绑定当前值、
/// 领取不早于验证起点），写 qualified_at 与 web_binding_verified。来源没读全不拦截，记在 verify_source_status。</item>
/// <item>失败：当前验证题（幂等键与绑定当前值一致）已终结而绑定仍未通过时，记录失败阶段，失败次数加一，
/// 按 5 / 15 / 60 分钟退避，写 web_binding_verify_failed。声明值变化或重新验证时退避归零（由登记和探测负责）。</item>
/// </list>
/// 审计事件的 actor 为被验证绑定所在终端 node:{nodeId}。验证题不计费，分析入队对系统租户跳过（<see cref="AnalysisEnqueue"/>）。
/// </summary>
public sealed class AndroidWebVerificationStore(MySqlDatabase database, IOptions<AndroidWebQueueOptions> options) : IAndroidWebVerificationStore
{
    // 绑定当前验证题的幂等键，与 CollectorVerificationDefinition.IdempotencyKey 的格式一致；按幂等键列的二进制排序规则比较。
    private const string CurrentKeySql = """
        (CONCAT('web-verify:',BIN_TO_UUID(b.id),':',DATE_FORMAT(b.validation_since,'%Y-%m-%dT%H:%i:%s.%fZ'),':',b.verify_attempts)
         COLLATE utf8mb4_0900_bin)
        """;

    /// <inheritdoc/>
    public async Task<AndroidWebVerificationPass> RunOnceAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var verification = settings.Verification ?? new();
        if (!verification.Enabled) return AndroidWebVerificationPass.Idle;
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        if (!await AndroidWebSharedSchema.SharedModeAsync(settings, c, null, ct) || !await SeededAsync(c, ct))
            return AndroidWebVerificationPass.Idle;
        var failures = await RecordFailuresAsync(c, verification.BatchSize, ct);
        var (created, refused) = await CreateAsync(c, verification.BatchSize, ct);
        return new(failures, created, refused);
    }

    // 迁移 071 的系统租户、品牌与启用的验证提问都在。
    private static async Task<bool> SeededAsync(MySqlConnection c, CancellationToken ct)
        => await QuerySingleAsync(c, null, """
            SELECT 1 FROM prompts p JOIN sites s ON s.id=p.site_id
            WHERE p.id=UUID_TO_BIN(@prompt) AND s.id=UUID_TO_BIN(@site) AND s.tenant_id=UUID_TO_BIN(@tenant) AND s.status='active'
              AND p.enabled AND p.archived_at IS NULL AND p.current_version_id=UUID_TO_BIN(@version);
            """, ct, ("@prompt", CollectorVerificationDefinition.PromptId.ToString()), ("@site", CollectorVerificationDefinition.SiteId.ToString()),
            ("@tenant", CollectorVerificationDefinition.TenantId.ToString()),
            ("@version", CollectorVerificationDefinition.PromptVersionId.ToString())) is not null;

    private async Task<int> RecordFailuresAsync(MySqlConnection c, int limit, CancellationToken ct)
    {
        var rows = await QueryRowsAsync(c, null, $"""
            SELECT BIN_TO_UUID(b.id),b.node_id,b.platform_code,b.verify_attempts,BIN_TO_UUID(q.id),q.status,COALESCE(q.last_error_code,''),
              a.task_id IS NOT NULL,a.intent_at IS NOT NULL,COALESCE(a.failure_phase,''),COALESCE(a.failure_code,'')
            FROM collector_android_web_bindings b
            JOIN visibility_runs r ON r.tenant_id=UUID_TO_BIN(@tenant) AND r.idempotency_key={CurrentKeySql}
            JOIN collector_tasks q ON q.run_id=r.id AND q.web_target_binding_id=b.id
            LEFT JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
            WHERE b.qualified_at IS NULL AND q.status IN ('terminal_failed','cancelled','succeeded')
            ORDER BY b.id LIMIT {limit};
            """, ct, ("@tenant", CollectorVerificationDefinition.TenantId.ToString()));
        var recorded = 0;
        foreach (var row in rows)
        {
            var attempts = int.Parse(row[3], CultureInfo.InvariantCulture);
            var stage = CollectorVerificationDefinition.FailureStage(row[5] == "succeeded", row[6], Flag(row[7]), Flag(row[8]),
                row[9].Length == 0 ? null : row[9]);
            var next = attempts + 1;
            var backoff = (int)CollectorVerificationDefinition.Backoff(next).TotalSeconds;
            await using var t = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            // 锁住绑定后复核：并发的登记、探测或另一个 Worker 可能已经改了验证起点或次数。
            var current = await QuerySingleAsync(c, t, """
                SELECT verify_attempts,qualified_at IS NULL FROM collector_android_web_bindings WHERE id=UUID_TO_BIN(@b) FOR UPDATE;
                """, ct, ("@b", row[0]));
            if (current is null || current[0] != row[3] || !Flag(current[1]))
            {
                await t.RollbackAsync(ct);
                continue;
            }
            await ExecuteAsync(c, t, """
                UPDATE collector_android_web_bindings SET verify_attempts=verify_attempts+1,verify_failed_at=UTC_TIMESTAMP(6),
                  verify_failed_stage=@stage,verify_next_at=UTC_TIMESTAMP(6)+INTERVAL @seconds SECOND WHERE id=UUID_TO_BIN(@b);
                """, ct, ("@b", row[0]), ("@stage", stage), ("@seconds", backoff));
            await AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent("web_binding_verify_failed",
                AppCollectorPoolStore.NodeActor(row[1]), row[1], Guid.Parse(row[0]), row[2], Guid.Parse(row[4]),
                new { attempt = next, stage, failureCode = row[10].Length > 0 ? row[10] : row[6].Length > 0 ? row[6] : null, retryAfterSeconds = backoff }), ct);
            await t.CommitAsync(ct);
            recorded++;
        }
        return recorded;
    }

    private async Task<(int Created, int Refused)> CreateAsync(MySqlConnection c, int limit, CancellationToken ct)
    {
        var fresh = (await CollectorRuntimeSettingsStore.CurrentAsync(database, c, null, ct)).WebFreshness;
        var candidates = await QueryRowsAsync(c, null, $"""
            SELECT BIN_TO_UUID(b.id),b.platform_code,DATE_FORMAT(b.validation_since,'%Y-%m-%dT%H:%i:%s.%fZ'),b.verify_attempts
            FROM collector_android_web_bindings b
            JOIN collector_app_devices d ON d.node_id=b.node_id AND d.device_id=b.device_id
            JOIN collector_app_nodes n ON n.node_id=b.node_id
            JOIN collector_android_web_accounts w ON w.id=b.account_id
            JOIN collector_android_web_circuits ci ON ci.platform_code=b.platform_code
            WHERE b.shared AND b.enabled AND b.approved_at IS NOT NULL AND b.undeclared_at IS NULL AND b.qualified_at IS NULL
              AND b.session_state='ready' AND b.observed_at>=UTC_TIMESTAMP(6)-INTERVAL @probe_fresh SECOND
              AND d.online AND d.last_reported_at>=UTC_TIMESTAMP(6)-INTERVAL @device_fresh SECOND
              AND (d.detail_state IS NULL OR d.detail_state='ready')
              AND b.contract_reviewed_at<=UTC_TIMESTAMP(6)
              AND (b.cooldown_until IS NULL OR b.cooldown_until<=UTC_TIMESTAMP(6))
              AND n.status='active' AND n.web_protocol>=2 AND ci.paused_at IS NULL
              AND (w.status='active' OR (w.status='cooling' AND w.cooldown_until<=UTC_TIMESTAMP(6)))
              AND (b.verify_next_at IS NULL OR b.verify_next_at<=UTC_TIMESTAMP(6))
              AND NOT EXISTS (SELECT 1 FROM collector_tasks t WHERE t.required_web_executor='android_browser'
                    AND t.status IN ('pending','retryable_failed','leased','collecting') AND t.web_target_binding_id=b.id)
            ORDER BY COALESCE(b.verify_next_at,b.validation_since),b.id LIMIT {limit};
            """, ct, ("@probe_fresh", fresh.ProbeSeconds), ("@device_fresh", fresh.DeviceSeconds));
        var runs = new DomesticCollectorStore(database, options);
        var (created, refused) = (0, 0);
        foreach (var row in candidates)
        {
            var binding = Guid.Parse(row[0]);
            var platform = row[1];
            try
            {
                await runs.CreateRunAsync(new CreateVisibilityRunCommand(CollectorVerificationDefinition.TenantId, CollectorVerificationDefinition.SiteId,
                    [CollectorVerificationDefinition.PromptId], [new(platform, $"{platform}.consumer_web")],
                    CollectorVerificationDefinition.IdempotencyKey(binding, row[2], int.Parse(row[3], CultureInfo.InvariantCulture)),
                    CollectorVerificationDefinition.RequestedBy, RequiredWebExecutor: "android_browser", WebTargetBindingId: binding), ct);
                created++;
            }
            // 平台或模型已停用、入口关闭等：这一轮跳过，下一轮再试。
            catch (CollectorStoreException) { refused++; }
        }
        return (created, refused);
    }

    /// <summary>
    /// 回传入库后判定验证是否通过（在调用方的回传事务内，绑定行已锁）。任务必须是定向到本绑定的验证题；
    /// 通过后写 qualified_at、验证题检查号与来源读取状态，验证进度归零，写 web_binding_verified。返回是否通过。
    /// </summary>
    internal static async Task<bool> JudgeAsync(MySqlConnection c, MySqlTransaction t, string node, Guid binding, string platform, Guid task,
        int leaseVersion, string sourceStatus, CancellationToken ct)
    {
        var evidence = await QuerySingleAsync(c, t, """
            SELECT BIN_TO_UUID(q.check_id) FROM collector_android_web_bindings b
            JOIN collector_tasks q ON q.id=UUID_TO_BIN(@task) AND q.web_target_binding_id=b.id AND q.tenant_id=UUID_TO_BIN(@tenant)
              AND q.status='succeeded'
            JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=@v AND a.binding_id=b.id
            JOIN visibility_checks ch ON ch.id=q.check_id
            WHERE b.id=UUID_TO_BIN(@b) AND b.qualified_at IS NULL AND a.account_id=b.account_id AND a.contract_version=b.contract_version
              AND a.lease_started_at>=b.validation_since AND a.result_disposition='accepted'
              AND ch.answer IS NOT NULL AND CHAR_LENGTH(TRIM(ch.answer))>0;
            """, ct, ("@task", task.ToString()), ("@tenant", CollectorVerificationDefinition.TenantId.ToString()), ("@v", leaseVersion),
            ("@b", binding.ToString()));
        if (evidence is null) return false;
        await ExecuteAsync(c, t, """
            UPDATE collector_android_web_bindings SET qualified_at=UTC_TIMESTAMP(6),qualified_short_check_id=UUID_TO_BIN(@check),
              verify_source_status=@source,verify_attempts=0,verify_next_at=NULL,verify_failed_at=NULL,verify_failed_stage=NULL
            WHERE id=UUID_TO_BIN(@b);
            """, ct, ("@check", evidence[0]), ("@source", sourceStatus), ("@b", binding.ToString()));
        await AppCollectorPoolStore.InsertEventAsync(c, t, new AppCollectorPoolStore.AppEvent("web_binding_verified",
            AppCollectorPoolStore.NodeActor(node), node, binding, platform, task,
            new { checkId = Guid.Parse(evidence[0]), sourceStatus, sourcesComplete = sourceStatus == "complete" }), ct);
        return true;
    }

    private static bool Flag(string value) => CollectorSessionDispatch.ParseBool(value);
}
