using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>发布版本、幂等工作项和可重试分析的 MySQL 实现。</summary>
public sealed partial class AnalysisStore(MySqlDatabase database, ILogger<AnalysisStore>? logger = null, ISystemAlertRecorder? alerts = null)
    : IAnalysisStore
{
    private sealed record Lease(Guid ReleaseId, Guid CheckId, Guid TenantId, Guid SiteId, int Version,
        int ConfigVersion, string Snapshot, string Answer, string DetailVersion, string UrlVersion, int LeaseVersion);

    // Per building release in this process: when its progress was last fully counted and whether a count was skipped since.
    private sealed record ProgressState(Guid SiteId, long LastFullRefresh, bool Skipped);

    private readonly ConcurrentDictionary<Guid, ProgressState> progress = new();
    private long fullRefreshes;
    private long fullRefreshRows;

    // Minimum time between two full progress counts of one building release in this process; zero counts every time.
    internal TimeSpan ProgressRefreshInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    /// <remarks>Any building release whose count the throttle skipped; the next <see cref="ProcessPendingAsync"/> redoes it.</remarks>
    public bool HasDeferredProgressRefresh
    {
        get
        {
            foreach (var pair in progress)
                if (pair.Value.Skipped) return true;
            return false;
        }
    }

    // Full progress counts of ordinary releases, and the work rows they read (the sum of each count's total).
    internal long FullRefreshCount => Interlocked.Read(ref fullRefreshes);

    internal long FullRefreshRowsScanned => Interlocked.Read(ref fullRefreshRows);

    private long candidateScans;
    private long claimTransactionsOpened;

    // Unlocked candidate scans (step 1) and claim transactions (step 2) this instance has run. Tests read them to prove
    // that an empty queue opens no transaction and how often a rebuild scans the candidates.
    internal long CandidateScans => Interlocked.Read(ref candidateScans);

    internal long ClaimTransactionsOpened => Interlocked.Read(ref claimTransactionsOpened);

    // Claim eligibility, written once for the unlocked candidate scan and the locked claim, so the two cannot drift.
    // AnalysisClaimSqlTextTests locks it byte for byte to the condition of the single claim statement it replaced.
    internal const string ClaimEligibilitySql = """
        r.status IN ('published','building')
          AND ((w.status = 'pending') OR (w.status = 'failed' AND w.attempt_count < 5
                AND w.updated_at < UTC_TIMESTAMP(6) - INTERVAL 5 SECOND)
               OR (w.status = 'processing' AND w.lease_until < UTC_TIMESTAMP(6)))
        """;

    // Step 1: the first @limit eligible items in claim order, read without a transaction or locks. It does not join
    // visibility_checks (fk_analysis_work_check guarantees the row), so no answer text is read here.
    internal const string ClaimCandidatesSql = $"""
        SELECT BIN_TO_UUID(w.release_id), BIN_TO_UUID(w.check_id)
        FROM analysis_check_work w JOIN analysis_releases r ON r.id = w.release_id
        WHERE {ClaimEligibilitySql}
        ORDER BY w.created_at, w.check_id LIMIT @limit;
        """;

    // Step 2: lock one candidate by primary key, recheck the eligibility on the latest committed row and read what
    // processing needs. OF w leaves the release and Check rows unlocked; SKIP LOCKED returns nothing when another
    // claim holds the item.
    internal const string ClaimLockSql = $"""
        SELECT BIN_TO_UUID(w.release_id), BIN_TO_UUID(w.check_id), BIN_TO_UUID(w.tenant_id),
               BIN_TO_UUID(w.site_id), r.version, r.subject_config_version, r.subject_snapshot,
               COALESCE(c.answer, ''), r.detail_version, r.url_normalization_version, w.lease_version
        FROM analysis_check_work w JOIN analysis_releases r ON r.id = w.release_id
        JOIN visibility_checks c ON c.id = w.check_id
        WHERE w.release_id = UUID_TO_BIN(@release) AND w.check_id = UUID_TO_BIN(@check)
          AND {ClaimEligibilitySql}
        FOR UPDATE OF w SKIP LOCKED;
        """;

    /// <inheritdoc />
    /// <remarks>
    /// 两步领取（第二批 W2）：先不开事务、不加锁地取本轮的前 <paramref name="limit"/> 个候选，再按候选顺序逐个按主键加锁复核。
    /// 原来的单条领取语句每领一项都要取出全部候选并排序（排序没有索引可用），且 FOR UPDATE 会锁住排序前扫到的每一行候选，
    /// 直到领取事务提交；现在每轮只扫描一次候选，领取事务只锁领到的那一行工作项，不锁 release 和 Check 行。
    /// 一轮内按候选快照的顺序领取：本轮中途才变为可领、且更早的工作项，最迟在下一轮被领取。
    /// </remarks>
    public async Task<int> ProcessPendingAsync(string workerId, int limit = 10, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128 || limit is < 1 or > 100)
            throw new ArgumentException("分析 Worker 参数无效。");
        // Redo the progress counts the throttle skipped (see ProgressDueAsync) before claiming new work. The entry is
        // removed first: the refresh then counts in full, and a refresh that fails is not repeated on every call.
        foreach (var (releaseId, state) in progress)
            if (state.Skipped && Stopwatch.GetElapsedTime(state.LastFullRefresh) >= ProgressRefreshInterval
                && progress.TryRemove(new KeyValuePair<Guid, ProgressState>(releaseId, state)))
                await RefreshJobAsync(state.SiteId, releaseId, cancellationToken);
        var processed = 0;
        var candidates = await ScanCandidatesAsync(limit, cancellationToken);
        for (var rescanned = false; ; rescanned = true)
        {
            var claimed = false;
            foreach (var (releaseId, checkId) in candidates)
            {
                var lease = await ClaimAsync(workerId, releaseId, checkId, cancellationToken);
                if (lease is null) continue;
                claimed = true;
                try
                {
                    var config = SubjectConfiguration.Parse(lease.SiteId, lease.ConfigVersion, lease.Snapshot);
                    var matches = MentionMatcher.Match(lease.Answer, config);
                    await CompleteAsync(lease, workerId, !config.IsComplete, matches, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await FailAsync(lease, workerId, "ANALYSIS_ERROR", cancellationToken);
                }
                processed++;
                await RefreshJobAsync(lease.SiteId, lease.ReleaseId, cancellationToken);
            }
            // A full page of which nothing could be claimed was taken by other workers (or became ineligible) between
            // the two steps; those claims have committed by now, so one more scan can find the items behind them. A
            // short page already held every eligible item, and a single rescan bounds the work of one call.
            if (claimed || rescanned || candidates.Count < limit) return processed;
            candidates = await ScanCandidatesAsync(limit, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<(Guid ReleaseId, Guid CheckId)>> ScanCandidatesAsync(int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        Interlocked.Increment(ref candidateScans);
        await using var command = new MySqlCommand(ClaimCandidatesSql, connection);
        command.Parameters.AddWithValue("@limit", limit);
        var candidates = new List<(Guid, Guid)>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            candidates.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))));
        return candidates;
    }

    // Returns null when the candidate is locked by another claim or is no longer eligible; the transaction then rolls
    // back on dispose.
    private async Task<Lease?> ClaimAsync(string workerId, Guid releaseId, Guid checkId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        Interlocked.Increment(ref claimTransactionsOpened);
        await using var command = new MySqlCommand(ClaimLockSql, connection, transaction);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        command.Parameters.AddWithValue("@check", checkId.ToString());
        Lease? lease = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
                lease = new Lease(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                    Guid.Parse(reader.GetString(2)), Guid.Parse(reader.GetString(3)), reader.GetInt32(4),
                    reader.GetInt32(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                    reader.GetString(9), reader.GetInt32(10) + 1);
        }
        if (lease is null) return null;
        await using var update = new MySqlCommand("""
            UPDATE analysis_check_work SET status = 'processing', lease_owner = @worker,
                lease_version = @version, lease_until = UTC_TIMESTAMP(6) + INTERVAL 90 SECOND,
                attempt_count = attempt_count + 1, error_code = NULL, updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
            """, connection, transaction);
        update.Parameters.AddWithValue("@worker", workerId);
        update.Parameters.AddWithValue("@version", lease.LeaseVersion);
        update.Parameters.AddWithValue("@release", lease.ReleaseId.ToString());
        update.Parameters.AddWithValue("@check", lease.CheckId.ToString());
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return lease;
    }

    private async Task CompleteAsync(Lease lease, string workerId, bool configMissing,
        IReadOnlyList<MentionMatch> matches, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        CountWriteBack(2);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Snapshot creation, capture enqueueing, and analysis event allocation share this
        // row lock. An event with an ID below a snapshot watermark is therefore committed.
        await using (var fence = new MySqlCommand("SELECT site_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site) FOR UPDATE;", connection, transaction))
        {
            fence.Parameters.AddWithValue("@site", lease.SiteId.ToString());
            CountWriteBack();
            if (await fence.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("分析工作区不存在。");
        }
        await using var guard = new MySqlCommand("""
            SELECT lease_version, lease_owner, status FROM analysis_check_work
            WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check) FOR UPDATE;
            """, connection, transaction);
        guard.Parameters.AddWithValue("@release", lease.ReleaseId.ToString());
        guard.Parameters.AddWithValue("@check", lease.CheckId.ToString());
        CountWriteBack();
        await using (var reader = await guard.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || reader.GetInt32(0) != lease.LeaseVersion
                || reader.GetString(1) != workerId || reader.GetString(2) != "processing") return;
        }
        await using var eventCommand = new MySqlCommand("""
            INSERT INTO analysis_events (release_id, check_id, completed_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UTC_TIMESTAMP(6));
            """, connection, transaction);
        eventCommand.Parameters.AddWithValue("@release", lease.ReleaseId.ToString());
        eventCommand.Parameters.AddWithValue("@check", lease.CheckId.ToString());
        CountWriteBack();
        await eventCommand.ExecuteNonQueryAsync(cancellationToken);
        var eventId = eventCommand.LastInsertedId;
        await using var fact = new MySqlCommand("""
            INSERT INTO check_analysis (release_id, check_id, tenant_id, site_id, status,
                configuration_missing, completed_event_id, completed_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site),
                'completed', @missing, @event, UTC_TIMESTAMP(6));
            """, connection, transaction);
        AddIds(fact, lease);
        fact.Parameters.AddWithValue("@missing", configMissing);
        fact.Parameters.AddWithValue("@event", eventId);
        CountWriteBack();
        await fact.ExecuteNonQueryAsync(cancellationToken);
        // Presence and evidence rows: one multi-row INSERT per batch and table (AnalysisStore.WriteBack.cs).
        await WriteMentionFactsAsync(connection, transaction, lease, matches, cancellationToken);
        if (lease.DetailVersion is "detail-v1" or "detail-v2")
        {
            await WriteDetailedFactsAsync(connection, transaction, lease, configMissing, cancellationToken);
            // Facts, zero-event completion proof and the core completion event
            // share one transaction. A failed write must not publish a false zero.
            await using var detailDone = new MySqlCommand("""
                INSERT INTO check_detailed_completions (release_id, check_id, tenant_id, site_id,
                    completed_event_id, detail_version, url_normalization_version, completion_version, completed_at)
                VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@check), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site),
                    @event, @detailVersion, @urlVersion, 'detailed-completion-v1', UTC_TIMESTAMP(6));
                """, connection, transaction);
            AddIds(detailDone, lease);
            detailDone.Parameters.AddWithValue("@event", eventId);
            detailDone.Parameters.AddWithValue("@detailVersion", lease.DetailVersion);
            detailDone.Parameters.AddWithValue("@urlVersion", lease.UrlVersion);
            CountWriteBack();
            await detailDone.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var done = new MySqlCommand("""
            UPDATE analysis_check_work SET status = 'completed', lease_owner = NULL, lease_until = NULL,
                updated_at = UTC_TIMESTAMP(6) WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
            """, connection, transaction);
        AddIds(done, lease);
        CountWriteBack();
        await done.ExecuteNonQueryAsync(cancellationToken);
        CountWriteBack();
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task FailAsync(Lease lease, string workerId, string code, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE analysis_check_work SET status = 'failed', error_code = @code,
                lease_owner = NULL, lease_until = NULL, updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check)
              AND lease_owner = @worker AND lease_version = @version AND status = 'processing';
            """, connection);
        AddIds(command, lease);
        command.Parameters.AddWithValue("@worker", workerId);
        command.Parameters.AddWithValue("@version", lease.LeaseVersion);
        command.Parameters.AddWithValue("@code", code);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0 || alerts is null) return;
        // No attempts left (see ClaimEligibilitySql): nobody retries this answer and users are not told, so tell the administrators.
        await using var attempts = new MySqlCommand(
            "SELECT attempt_count FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);", connection);
        AddIds(attempts, lease);
        if (Convert.ToInt32(await attempts.ExecuteScalarAsync(cancellationToken)) >= 5)
            alerts.Record(new SystemAlertSignal(SystemAlertValues.SourceAnalysis, SystemAlertValues.SeverityError, code,
                "回答分析重试 5 次仍失败，该回答未计入指标。", TenantId: lease.TenantId, SiteId: lease.SiteId));
    }

    private async Task RefreshJobAsync(Guid siteId, Guid releaseId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (await IsSettledAsync(connection, releaseId, cancellationToken))
        {
            progress.TryRemove(releaseId, out _);
            return;
        }
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using var state = new MySqlCommand("SELECT published_release_id FROM site_analysis_state WHERE site_id = UUID_TO_BIN(@site) FOR UPDATE;", connection, transaction);
        state.Parameters.AddWithValue("@site", siteId.ToString());
        await state.ExecuteScalarAsync(cancellationToken);
        // 历史补算 release（064）：重试耗尽不使整批失败，口碑到终态后才发布；普通重算保持原规则。
        if (await HistoryPreviousReleaseAsync(connection, transaction, releaseId, cancellationToken) is { } previousRelease)
        {
            await RefreshHistoryJobAsync(connection, transaction, siteId, releaseId, previousRelease, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var (due, building) = await ProgressDueAsync(connection, transaction, siteId, releaseId, cancellationToken);
        if (!due)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await using var summary = new MySqlCommand("""
            SELECT COUNT(*), SUM(status = 'completed'), SUM(status = 'failed' AND attempt_count >= 5)
            FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release);
            """, connection, transaction);
        summary.Parameters.AddWithValue("@release", releaseId.ToString());
        int total, completed, failed;
        await using (var reader = await summary.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            total = reader.GetInt32(0);
            completed = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            failed = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
        }
        Interlocked.Increment(ref fullRefreshes);
        Interlocked.Add(ref fullRefreshRows, total);
        await using var job = new MySqlCommand("""
            UPDATE analysis_jobs SET total_checks = @total, completed_checks = @completed, failed_checks = @failed,
                status = CASE WHEN @failed > 0 THEN 'failed'
                              WHEN @total = @completed THEN 'completed' ELSE 'processing' END,
                error_summary = CASE WHEN @failed > 0 THEN '部分回答分析重试耗尽；旧发布版本保持可读。' ELSE NULL END,
                updated_at = UTC_TIMESTAMP(6)
            WHERE release_id = UUID_TO_BIN(@release) AND status NOT IN ('published','failed');
            """, connection, transaction);
        job.Parameters.AddWithValue("@total", total);
        job.Parameters.AddWithValue("@completed", completed);
        job.Parameters.AddWithValue("@failed", failed);
        job.Parameters.AddWithValue("@release", releaseId.ToString());
        await job.ExecuteNonQueryAsync(cancellationToken);
        if (failed > 0)
        {
            await using var failRelease = new MySqlCommand("UPDATE analysis_releases SET status = 'failed' WHERE id = UUID_TO_BIN(@release) AND status = 'building';", connection, transaction);
            failRelease.Parameters.AddWithValue("@release", releaseId.ToString());
            await failRelease.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (total == completed)
        {
            // The state row serializes publication with capture completion enqueueing.
            await using var publish = new MySqlCommand("""
                UPDATE site_analysis_state s JOIN analysis_releases r ON r.site_id = s.site_id
                SET s.published_release_id = r.id, s.updated_at = UTC_TIMESTAMP(6),
                    r.status = 'published', r.published_at = UTC_TIMESTAMP(6)
                WHERE s.site_id = UUID_TO_BIN(@site) AND r.id = UUID_TO_BIN(@release) AND r.status = 'building';
                UPDATE analysis_jobs SET status = 'published', published_at = UTC_TIMESTAMP(6),
                    updated_at = UTC_TIMESTAMP(6) WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed';
                """, connection, transaction);
            publish.Parameters.AddWithValue("@site", siteId.ToString());
            publish.Parameters.AddWithValue("@release", releaseId.ToString());
            await publish.ExecuteNonQueryAsync(cancellationToken);
        }
        // Still under the state row lock, so refreshes of one release update their entry in lock order.
        if (building && failed == 0 && total != completed)
            progress[releaseId] = new ProgressState(siteId, Stopwatch.GetTimestamp(), false);
        else
            progress.TryRemove(releaseId, out _);
        await transaction.CommitAsync(cancellationToken);
    }

    // Unlocked read. Published and failed are final, so refreshing such a release writes nothing: the history branch
    // returns for a release that is not building, the job update needs a job that is neither published nor failed, and
    // failure and publication both need 'building'. Without such a job, returning before the lock and the count is
    // equivalent. This is the path of every ordinary ingestion into the published release.
    private static async Task<bool> IsSettledAsync(MySqlConnection connection, Guid releaseId,
        CancellationToken cancellationToken)
    {
        // j.site_id = r.site_id is implied by fk_analysis_jobs_release and lets the lookup use its (site_id, release_id) index.
        await using var command = new MySqlCommand("""
            SELECT r.status, EXISTS (SELECT 1 FROM analysis_jobs j
                WHERE j.site_id = r.site_id AND j.release_id = r.id AND j.status NOT IN ('published','failed'))
            FROM analysis_releases r WHERE r.id = UUID_TO_BIN(@release);
            """, connection);
        command.Parameters.AddWithValue("@release", releaseId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && reader.GetString(0) is "published" or "failed"
            && Convert.ToInt32(reader.GetValue(1)) == 0;
    }

    // Called under the state row lock for an ordinary release; returns whether to count now and whether it is building.
    // Releases that are not building keep the old behaviour and count every time. A building release with nothing left
    // to process (no pending or processing item, no failed item below 5 attempts) counts at once, so publication or
    // failure is decided in this refresh; CompleteAsync and FailAsync commit before they refresh, and refreshes
    // serialize on the lock, so the last one sees every final item. Otherwise this process counts a release at most
    // once per ProgressRefreshInterval and marks a skipped count, which ProcessPendingAsync redoes before claiming.
    // AnalysisWorker calls that back to back while it has work and every 3 s when idle, so with the 2 s default the
    // job's progress lags by at most 2 s + 3 s.
    private async Task<(bool Due, bool Building)> ProgressDueAsync(MySqlConnection connection,
        MySqlTransaction transaction, Guid siteId, Guid releaseId, CancellationToken cancellationToken)
    {
        if (await ReleaseStatusAsync(connection, transaction, releaseId, cancellationToken) != "building")
            return (true, false);
        await using var remaining = new MySqlCommand("""
            SELECT EXISTS (SELECT 1 FROM analysis_check_work
                WHERE site_id = UUID_TO_BIN(@site) AND release_id = UUID_TO_BIN(@release)
                  AND (status IN ('pending','processing') OR (status = 'failed' AND attempt_count < 5)));
            """, connection, transaction);
        remaining.Parameters.AddWithValue("@site", siteId.ToString());
        remaining.Parameters.AddWithValue("@release", releaseId.ToString());
        if (Convert.ToInt32(await remaining.ExecuteScalarAsync(cancellationToken)) == 0) return (true, true);
        if (!progress.TryGetValue(releaseId, out var last)
            || Stopwatch.GetElapsedTime(last.LastFullRefresh) >= ProgressRefreshInterval) return (true, true);
        progress[releaseId] = last with { Skipped = true };
        return (false, true);
    }

    private static async Task QueueHistoryReputationAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, CancellationToken cancellationToken)
    {
        await using var job = new MySqlCommand("""
            SELECT scope_json FROM analysis_jobs WHERE release_id=UUID_TO_BIN(@release)
              AND status='completed' AND JSON_CONTAINS_PATH(scope_json, 'one', '$.repairCandidateCount');
            """, connection, transaction);
        job.Parameters.AddWithValue("@release", releaseId.ToString());
        if (await job.ExecuteScalarAsync(cancellationToken) is not string json) return;
        using var scope = JsonDocument.Parse(json);
        var previous = scope.RootElement.GetProperty("previousReleaseId").GetGuid();
        var window = scope.RootElement.GetProperty("requested").Deserialize<AnalysisJobRequest>()!;
        // Historical decisions, including impressions and evidence, must pass the normal
        // classifier/input-hash checks. Only new work identities are required here.
        await using var enqueue = new MySqlCommand($"""
            INSERT IGNORE INTO reputation_check_work (release_id,check_id,tenant_id,site_id,status,created_at,updated_at)
            SELECT a.release_id,a.check_id,a.tenant_id,a.site_id,'pending',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
            {ReputationStore.EligibleAnalysisSql}
              AND a.release_id=UUID_TO_BIN(@release)
              AND ((COALESCE(c.captured_at,c.created_at)>=@from AND COALESCE(c.captured_at,c.created_at)<@to)
                   OR EXISTS (SELECT 1 FROM reputation_check_work prior
                              WHERE prior.release_id=UUID_TO_BIN(@previous) AND prior.check_id=a.check_id));
            """, connection, transaction);
        enqueue.Parameters.AddWithValue("@previous", previous.ToString());
        enqueue.Parameters.AddWithValue("@release", releaseId.ToString());
        enqueue.Parameters.AddWithValue("@from", window.From!.Value.UtcDateTime);
        enqueue.Parameters.AddWithValue("@to", window.To!.Value.UtcDateTime);
        await enqueue.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<AnalysisJobView> CreateJobAsync(Guid tenantId, Guid siteId, string idempotencyKey,
        AnalysisJobRequest request, CancellationToken cancellationToken = default)
        => CreateJobCoreAsync(tenantId, siteId, idempotencyKey, request, null, null, cancellationToken);

    internal Task<AnalysisJobView> RepairHistoryAsync(Guid tenantId, Guid siteId, string key,
        AnalysisJobRequest request, IReadOnlyCollection<Guid> damaged, Guid published, CancellationToken cancellationToken)
        => CreateJobCoreAsync(tenantId, siteId, key, request, damaged, published, cancellationToken);

    private async Task<AnalysisJobView> CreateJobCoreAsync(Guid tenantId, Guid siteId, string idempotencyKey,
        AnalysisJobRequest request, IReadOnlyCollection<Guid>? damaged, Guid? expectedRelease, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 191)
            throw Error("IDEMPOTENCY_KEY_REQUIRED", "请提供长度不超过 191 的 Idempotency-Key。", 400);
        if (request.From >= request.To) throw Error("INVALID_TIME_RANGE", "from 必须早于 to。", 400);
        var promptIds = (request.PromptIds ?? []).Distinct().Order().ToArray();
        var normalized = JsonSerializer.Serialize(new
        {
            siteId,
            from = request.From?.ToUniversalTime(),
            to = request.To?.ToUniversalTime(),
            promptIds
        });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await AnalysisEnqueue.EnsureSiteStateAsync(connection, transaction, tenantId, siteId, cancellationToken);
        await using var state = new MySqlCommand("""
            SELECT BIN_TO_UUID(s.published_release_id), b.subject_config_version,
                   r.snapshot, a.subject_config_version, a.detail_version, a.url_normalization_version,
                   a.extractor_version
            FROM site_analysis_state s JOIN site_brand_settings b ON b.site_id = s.site_id
            JOIN subject_config_revisions r ON r.site_id = b.site_id AND r.version = b.subject_config_version
            JOIN analysis_releases a ON a.id = s.published_release_id
            WHERE s.tenant_id = UUID_TO_BIN(@tenant) AND s.site_id = UUID_TO_BIN(@site) FOR UPDATE;
            """, connection, transaction);
        state.Parameters.AddWithValue("@tenant", tenantId.ToString());
        state.Parameters.AddWithValue("@site", siteId.ToString());
        Guid publishedId;
        int configVersion;
        string snapshot;
        int oldConfigVersion;
        string oldDetailVersion;
        string oldUrlVersion;
        string oldExtractorVersion;
        await using (var reader = await state.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
            publishedId = Guid.Parse(reader.GetString(0));
            configVersion = reader.GetInt32(1);
            snapshot = reader.GetString(2);
            oldConfigVersion = reader.GetInt32(3);
            oldDetailVersion = reader.GetString(4);
            oldUrlVersion = reader.GetString(5);
            oldExtractorVersion = reader.GetString(6);
        }
        await using var prior = new MySqlCommand("""
            SELECT BIN_TO_UUID(id), request_hash FROM analysis_jobs
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND idempotency_key = @key;
            """, connection, transaction);
        prior.Parameters.AddWithValue("@tenant", tenantId.ToString());
        prior.Parameters.AddWithValue("@key", idempotencyKey);
        Guid? priorId = null;
        await using (var reader = await prior.ExecuteReaderAsync(cancellationToken))
            if (await reader.ReadAsync(cancellationToken))
            {
                priorId = Guid.Parse(reader.GetString(0));
                if (reader.GetString(1) != hash) throw Error("ANALYSIS_IDEMPOTENCY_CONFLICT", "幂等键已用于不同的重算请求。", 409);
            }
        if (priorId is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return (await GetJobAsync(tenantId, siteId, priorId.Value, cancellationToken))!;
        }
        if (expectedRelease is not null && expectedRelease != publishedId)
            throw Error("HISTORY_RELEASE_CHANGED", "盘点后的分析版本已切换，请重新执行本批次。", 409);
        foreach (var promptId in promptIds)
        {
            await using var owner = new MySqlCommand("""
                SELECT id FROM prompts WHERE site_id = UUID_TO_BIN(@site) AND id = UUID_TO_BIN(@prompt);
                """, connection, transaction);
            owner.Parameters.AddWithValue("@site", siteId.ToString());
            owner.Parameters.AddWithValue("@prompt", promptId.ToString());
            if (await owner.ExecuteScalarAsync(cancellationToken) is null)
                throw Error("RESOURCE_NOT_FOUND", "Prompt 不存在。", 404);
        }
        await using var current = new MySqlCommand("SELECT COUNT(*), COALESCE(MAX(version), 0) FROM analysis_releases WHERE site_id = UUID_TO_BIN(@site) AND status = 'building';", connection, transaction);
        current.Parameters.AddWithValue("@site", siteId.ToString());
        var building = Convert.ToInt32(await current.ExecuteScalarAsync(cancellationToken));
        if (building > 0) throw Error("ANALYSIS_VERSION_NOT_READY", "该工作区已有待发布重算。", 409);
        await using var nextVersion = new MySqlCommand("SELECT COALESCE(MAX(version), 0) + 1 FROM analysis_releases WHERE site_id = UUID_TO_BIN(@site);", connection, transaction);
        nextVersion.Parameters.AddWithValue("@site", siteId.ToString());
        var version = Convert.ToInt32(await nextVersion.ExecuteScalarAsync(cancellationToken));
        var releaseId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var hasScope = damaged is not null || request.From is not null || request.To is not null || promptIds.Length > 0;
        var effectiveScope = EffectiveScope(hasScope, configVersion, oldConfigVersion, oldUrlVersion, oldExtractorVersion);
        if (damaged is not null && effectiveScope == "requested_scope_with_reuse")
            effectiveScope = oldDetailVersion == "detail-v2" ? "historical_evidence_repair" : "detail_version_changed";
        await using var insert = new MySqlCommand("""
            INSERT INTO analysis_releases (id, tenant_id, site_id, version, subject_config_version,
                subject_snapshot, extractor_version, metric_version, detail_version, url_normalization_version, status, created_at)
            VALUES (UUID_TO_BIN(@release), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @version, @config,
                @snapshot, @extractor, 'mentions-v1', 'detail-v2', 'url-v2', 'building', UTC_TIMESTAMP(6));
            INSERT INTO analysis_jobs (id, tenant_id, site_id, release_id, idempotency_key, request_hash,
                scope_json, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@job), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), UUID_TO_BIN(@release),
                @key, @hash, @scope, 'pending', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT IGNORE INTO analysis_check_work (release_id, check_id, tenant_id, site_id, created_at, updated_at)
            SELECT UUID_TO_BIN(@release), c.id, c.tenant_id, c.site_id, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM visibility_checks c WHERE c.site_id = UUID_TO_BIN(@site) AND c.tenant_id = UUID_TO_BIN(@tenant)
              AND c.status = 'succeeded';
            UPDATE analysis_jobs SET total_checks = (SELECT COUNT(*) FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release))
            WHERE id = UUID_TO_BIN(@job);
            """, connection, transaction);
        insert.Parameters.AddWithValue("@release", releaseId.ToString());
        insert.Parameters.AddWithValue("@tenant", tenantId.ToString());
        insert.Parameters.AddWithValue("@site", siteId.ToString());
        insert.Parameters.AddWithValue("@version", version);
        insert.Parameters.AddWithValue("@config", configVersion);
        insert.Parameters.AddWithValue("@snapshot", snapshot);
        insert.Parameters.AddWithValue("@extractor", MentionMatcher.Version);
        insert.Parameters.AddWithValue("@job", jobId.ToString());
        insert.Parameters.AddWithValue("@key", idempotencyKey);
        insert.Parameters.AddWithValue("@hash", hash);
        var scope = damaged is null
            ? JsonSerializer.Serialize(new { requested = request, effective = effectiveScope, previousReleaseId = publishedId })
            : JsonSerializer.Serialize(new { requested = request, effective = effectiveScope, previousReleaseId = publishedId, repairCandidateCount = damaged.Count });
        insert.Parameters.AddWithValue("@scope", scope);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        if (CanReuseOutsideScope(hasScope, configVersion, oldConfigVersion, oldDetailVersion, oldUrlVersion,
                oldExtractorVersion))
            await CopyOutsideScopeAsync(connection, transaction, releaseId, publishedId,
                request.From, request.To, promptIds, damaged, cancellationToken);
        await using (var updateReuse = new MySqlCommand("""
            UPDATE analysis_jobs SET reused_checks = (SELECT COUNT(*) FROM analysis_check_work
                WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed'),
                completed_checks = (SELECT COUNT(*) FROM analysis_check_work
                WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed')
            WHERE id = UUID_TO_BIN(@job);
            """, connection, transaction))
        {
            updateReuse.Parameters.AddWithValue("@release", releaseId.ToString());
            updateReuse.Parameters.AddWithValue("@job", jobId.ToString());
            await updateReuse.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        await RefreshJobAsync(siteId, releaseId, cancellationToken);
        return (await GetJobAsync(tenantId, siteId, jobId, cancellationToken))!;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AnalysisRebuildCandidate>> FindSitesNeedingRebuildAsync(int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // 只读检测；是否已过合并等待时间由 AnalysisRebuildRules.Decide 判断。datetime(6) 列存 UTC。
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(s.site_id), BIN_TO_UUID(b.tenant_id), b.subject_config_version,
                   r.subject_config_version, r.extractor_version,
                   (SELECT MAX(v.created_at) FROM subject_config_revisions v WHERE v.site_id = s.site_id)
            FROM site_analysis_state s
            JOIN analysis_releases r ON r.id = s.published_release_id
            JOIN site_brand_settings b ON b.site_id = s.site_id
            WHERE (b.subject_config_version <> r.subject_config_version OR r.extractor_version <> @extractor)
              AND NOT EXISTS (SELECT 1 FROM analysis_releases x WHERE x.site_id = s.site_id AND x.status = 'building')
            -- 当前版本的自动作业已失败的站点排在最后（仍返回以便 Worker 记录一次告警），
            -- 避免失败站点累积后占满批次、其他站点永远轮不到。
            ORDER BY EXISTS (SELECT 1 FROM analysis_jobs j WHERE j.tenant_id = b.tenant_id AND j.site_id = s.site_id
                    AND j.status = 'failed'
                    AND j.idempotency_key = CONCAT('auto-rebuild:', BIN_TO_UUID(s.site_id), ':cfg',
                        b.subject_config_version, ':', @extractor)),
                s.site_id
            LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("@extractor", MentionMatcher.Version);
        command.Parameters.AddWithValue("@limit", limit);
        var candidates = new List<AnalysisRebuildCandidate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            candidates.Add(new AnalysisRebuildCandidate(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : Utc(reader.GetDateTime(5))));
        return candidates;
    }

    /// <summary>
    /// 新重算作业的实际范围：URL 规范化版本变化优先，其次识别器版本变化（如 mention-v1 → mention-v2），再次主体配置变化；
    /// 三者均未变化时，带范围的请求才会复用范围外的已发布事实。
    /// </summary>
    internal static string EffectiveScope(bool hasScope, int configVersion, int oldConfigVersion,
        string oldUrlVersion, string oldExtractorVersion)
        => oldUrlVersion != DetailedAnalyticsRules.UrlV2 ? "url_normalization_version_changed"
            : oldExtractorVersion != MentionMatcher.Version ? "extractor_version_changed"
            : configVersion != oldConfigVersion ? "site_config_changed"
            : hasScope ? "requested_scope_with_reuse" : "site";

    /// <summary>只有请求带范围且已发布版本的配置、明细、URL 与识别器版本都与当前一致时，才复制范围外的事实。</summary>
    internal static bool CanReuseOutsideScope(bool hasScope, int configVersion, int oldConfigVersion,
        string oldDetailVersion, string oldUrlVersion, string oldExtractorVersion)
        => hasScope && configVersion == oldConfigVersion && oldDetailVersion == "detail-v2"
            && oldUrlVersion == DetailedAnalyticsRules.UrlV2 && oldExtractorVersion == MentionMatcher.Version;

    private static async Task CopyOutsideScopeAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, Guid previousReleaseId, DateTimeOffset? from, DateTimeOffset? to,
        IReadOnlyList<Guid> promptIds, IReadOnlyCollection<Guid>? damaged, CancellationToken cancellationToken)
    {
        var parts = new List<string>();
        if (from is not null) parts.Add("c.captured_at >= @from");
        if (to is not null) parts.Add("c.captured_at < @to");
        if (promptIds.Count > 0)
            parts.Add("c.prompt_id IN (" + string.Join(',', promptIds.Select((_, i) => $"UUID_TO_BIN(@p{i})")) + ")");
        var inScope = string.Join(" AND ", parts);
        if (damaged is not null)
        {
            // Session-local set, never shared between two repair jobs. Reset on connection pool checkout.
            await using var prepare = new MySqlCommand("CREATE TEMPORARY TABLE history_repair_candidates (id BINARY(16) PRIMARY KEY)", connection, transaction);
            await prepare.ExecuteNonQueryAsync(cancellationToken);
            foreach (var chunk in damaged.Chunk(512))
            {
                await using var ids = new MySqlCommand("""
                    INSERT INTO history_repair_candidates (id)
                    SELECT UUID_TO_BIN(j.id) FROM JSON_TABLE(@ids, '$[*]' COLUMNS(id CHAR(36) PATH '$')) j
                    """, connection, transaction);
                ids.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(chunk));
                await ids.ExecuteNonQueryAsync(cancellationToken);
            }
            inScope = "EXISTS (SELECT 1 FROM history_repair_candidates h WHERE h.id = c.id)";
        }
        // Prior completed facts are immutable. A filtered rebuild copies only
        // out-of-scope facts; incomplete prior work is processed in the new release.
        await using (var mark = new MySqlCommand($"""
            UPDATE analysis_check_work w
            JOIN visibility_checks c ON c.id = w.check_id
            JOIN check_analysis old ON old.check_id = w.check_id AND old.release_id = UUID_TO_BIN(@old)
                AND old.status = 'completed'
            JOIN check_detailed_completions proof ON proof.release_id = old.release_id
                AND proof.check_id = old.check_id AND proof.tenant_id = old.tenant_id AND proof.site_id = old.site_id
                AND proof.completed_event_id = old.completed_event_id AND proof.detail_version = 'detail-v2'
                AND proof.url_normalization_version = 'url-v2' AND proof.completion_version = 'detailed-completion-v1'
            SET w.status = 'completed', w.updated_at = UTC_TIMESTAMP(6)
            WHERE w.release_id = UUID_TO_BIN(@release) AND NOT ({inScope});
            """, connection, transaction))
        {
            mark.Parameters.AddWithValue("@release", releaseId.ToString());
            mark.Parameters.AddWithValue("@old", previousReleaseId.ToString());
            if (from is not null) mark.Parameters.AddWithValue("@from", from.Value.UtcDateTime);
            if (to is not null) mark.Parameters.AddWithValue("@to", to.Value.UtcDateTime);
            for (var i = 0; i < promptIds.Count; i++) mark.Parameters.AddWithValue($"@p{i}", promptIds[i].ToString());
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }
        if (damaged is not null)
        {
            await using var cleanup = new MySqlCommand("DROP TEMPORARY TABLE history_repair_candidates", connection, transaction);
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }
        // At creation the only completed work items of the new release are the ones just marked as reused.
        await CopyFactsAsync(connection, transaction, releaseId, previousReleaseId, """
            SELECT check_id FROM analysis_check_work WHERE release_id = UUID_TO_BIN(@release) AND status = 'completed'
            """, copyReputation: damaged is not null, cancellationToken);
    }

    /// <summary>
    /// 把旧版本中一组回答的已完成事实原样复制到新版本：分析事件、提及、明细与完成凭据；
    /// <paramref name="copyReputation"/> 为真时（仅历史补算）同时复制已终态的口碑工作、判定与情感因子，
    /// 这些回答的提及事实与配置版本不变，判定可原样沿用，发布时不会退回待判定。
    /// <paramref name="selection"/> 是只读取 <c>@release</c> / <c>@old</c> 参数、返回 check_id 列的受信 SQL。
    /// </summary>
    private static async Task CopyFactsAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid releaseId, Guid previousReleaseId, string selection, bool copyReputation, CancellationToken cancellationToken)
    {
        // Session-local set; a temporary table is referenced at most once per statement.
        await using (var prepare = new MySqlCommand($"""
            CREATE TEMPORARY TABLE history_copy_set (id BINARY(16) PRIMARY KEY);
            INSERT INTO history_copy_set (id) {selection};
            """, connection, transaction))
        {
            prepare.Parameters.AddWithValue("@release", releaseId.ToString());
            prepare.Parameters.AddWithValue("@old", previousReleaseId.ToString());
            await prepare.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var copy = new MySqlCommand("""
            INSERT INTO analysis_events (release_id, check_id, completed_at)
            SELECT UUID_TO_BIN(@release), h.id, UTC_TIMESTAMP(6) FROM history_copy_set h;
            INSERT INTO check_analysis (release_id, check_id, tenant_id, site_id, status,
                configuration_missing, completed_event_id, completed_at)
            SELECT UUID_TO_BIN(@release), old.check_id, old.tenant_id, old.site_id, 'completed',
                   old.configuration_missing, event.id, UTC_TIMESTAMP(6)
            FROM history_copy_set h JOIN check_analysis old ON old.check_id = h.id
                AND old.release_id = UUID_TO_BIN(@old)
            JOIN analysis_events event ON event.release_id = UUID_TO_BIN(@release) AND event.check_id = h.id;
            INSERT INTO check_subject_presence (release_id, check_id, subject_id, subject_type, first_offset)
            SELECT UUID_TO_BIN(@release), p.check_id, p.subject_id, p.subject_type, p.first_offset
            FROM check_subject_presence p JOIN history_copy_set h ON h.id = p.check_id
            WHERE p.release_id = UUID_TO_BIN(@old);
            INSERT INTO mention_evidence (id, release_id, check_id, subject_id, subject_type,
                matched_text, snippet, match_basis, offset_start, offset_end, extractor_version,
                subject_config_version, created_at)
            SELECT UUID_TO_BIN(UUID()), UUID_TO_BIN(@release), e.check_id, e.subject_id, e.subject_type,
                   e.matched_text, e.snippet, e.match_basis, e.offset_start, e.offset_end,
                   e.extractor_version, e.subject_config_version, UTC_TIMESTAMP(6)
            FROM mention_evidence e JOIN history_copy_set h ON h.id = e.check_id
            WHERE e.release_id = UUID_TO_BIN(@old);
            INSERT INTO check_query_events (release_id, check_id, query_hash, query_key, original_query,
                first_position, included, exclusion_reason, normalization_version)
            SELECT UUID_TO_BIN(@release), q.check_id, q.query_hash, q.query_key, q.original_query,
                q.first_position, q.included, q.exclusion_reason, q.normalization_version
            FROM check_query_events q JOIN history_copy_set h ON h.id = q.check_id
            WHERE q.release_id = UUID_TO_BIN(@old);
            INSERT INTO query_term_facts (release_id, check_id, query_hash, term_hash, term, relation, tokenizer_version)
            SELECT UUID_TO_BIN(@release), t.check_id, t.query_hash, t.term_hash, t.term, t.relation,
                t.tokenizer_version FROM query_term_facts t JOIN history_copy_set h ON h.id = t.check_id
            WHERE t.release_id = UUID_TO_BIN(@old);
            INSERT INTO citation_events (release_id, check_id, url_hash, normalized_url, domain, title,
                first_position, url_version, normalization_status)
            SELECT UUID_TO_BIN(@release), e.check_id, e.url_hash, e.normalized_url, e.domain,
                e.title, e.first_position, e.url_version, e.normalization_status
            FROM citation_events e JOIN history_copy_set h ON h.id = e.check_id
            WHERE e.release_id = UUID_TO_BIN(@old);
            INSERT INTO citation_classifications (release_id, check_id, url_hash, source_category,
                page_type, ownership, subject_id, rule_version, rule_basis)
            SELECT UUID_TO_BIN(@release), c.check_id, c.url_hash, c.source_category,
                c.page_type, c.ownership, c.subject_id, c.rule_version, c.rule_basis
            FROM citation_classifications c JOIN history_copy_set h ON h.id = c.check_id
            WHERE c.release_id = UUID_TO_BIN(@old);
            INSERT INTO google_internal_events (release_id, check_id, url_hash, normalized_url,
                kind, search_query, product, availability, ownership, subject_id, first_position, rule_version)
            SELECT UUID_TO_BIN(@release), g.check_id, g.url_hash, g.normalized_url,
                g.kind, g.search_query, g.product, g.availability, g.ownership, g.subject_id,
                g.first_position, g.rule_version
            FROM google_internal_events g JOIN history_copy_set h ON h.id = g.check_id
            WHERE g.release_id = UUID_TO_BIN(@old);
            INSERT INTO check_detailed_completions (release_id, check_id, tenant_id, site_id,
                completed_event_id, detail_version, url_normalization_version, completion_version, completed_at)
            SELECT a.release_id, a.check_id, a.tenant_id, a.site_id, a.completed_event_id,
                   proof.detail_version, proof.url_normalization_version, proof.completion_version, UTC_TIMESTAMP(6)
            FROM history_copy_set h JOIN check_analysis a ON a.check_id = h.id AND a.release_id = UUID_TO_BIN(@release)
            JOIN check_detailed_completions proof ON proof.check_id = a.check_id
                AND proof.release_id = UUID_TO_BIN(@old) AND proof.tenant_id = a.tenant_id AND proof.site_id = a.site_id
            WHERE a.status = 'completed';
            """, connection, transaction);
        copy.Parameters.AddWithValue("@release", releaseId.ToString());
        copy.Parameters.AddWithValue("@old", previousReleaseId.ToString());
        await copy.ExecuteNonQueryAsync(cancellationToken);
        if (copyReputation) await CopyReputationAsync(connection, transaction, releaseId, previousReleaseId, cancellationToken);
        await using var drop = new MySqlCommand("DROP TEMPORARY TABLE history_copy_set", connection, transaction);
        await drop.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AnalysisJobView?> GetJobAsync(Guid tenantId, Guid siteId, Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(j.release_id), r.version, r.subject_config_version, j.status,
                   j.total_checks, j.completed_checks, j.failed_checks, j.error_summary,
                   j.created_at, j.published_at, j.scope_json, j.reused_checks
            FROM analysis_jobs j JOIN analysis_releases r ON r.id = j.release_id
            WHERE j.tenant_id = UUID_TO_BIN(@tenant) AND j.site_id = UUID_TO_BIN(@site) AND j.id = UUID_TO_BIN(@job);
            """, connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        command.Parameters.AddWithValue("@job", jobId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        using var scope = JsonDocument.Parse(reader.GetString(10));
        var requested = scope.RootElement.TryGetProperty("requested", out var requestedElement)
            ? requestedElement.Deserialize<AnalysisJobRequest>() : null;
        var effective = scope.RootElement.TryGetProperty("effective", out var effectiveElement)
            ? effectiveElement.GetString() ?? "site" : "site";
        return new AnalysisJobView(jobId, siteId, Guid.Parse(reader.GetString(0)), reader.GetInt32(1),
            reader.GetInt32(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5),
            reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetString(7),
            Utc(reader.GetDateTime(8)), reader.IsDBNull(9) ? null : Utc(reader.GetDateTime(9)),
            requested, effective, reader.GetInt32(11));
    }

    /// <inheritdoc />
    public async Task<CheckAnalysisView?> GetCheckAnalysisAsync(Guid tenantId, Guid checkId,
        Guid? releaseId = null, long? analysisWatermark = null, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT BIN_TO_UUID(c.site_id), BIN_TO_UUID(r.id), r.version, r.subject_config_version,
                   b.subject_config_version, w.status, a.configuration_missing, a.completed_event_id,
                   c.status, COALESCE(c.answer_present, c.answer IS NOT NULL AND TRIM(c.answer) <> '')
            FROM visibility_checks c JOIN site_analysis_state s ON s.site_id = c.site_id
            JOIN analysis_releases r ON r.id = COALESCE(UUID_TO_BIN(@release), s.published_release_id)
                AND r.site_id = c.site_id
            JOIN site_brand_settings b ON b.site_id = c.site_id
            LEFT JOIN analysis_check_work w ON w.release_id = r.id AND w.check_id = c.id
            LEFT JOIN check_analysis a ON a.release_id = r.id AND a.check_id = c.id
            WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.id = UUID_TO_BIN(@check);
            """, connection);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@check", checkId.ToString());
        command.Parameters.AddWithValue("@release", releaseId?.ToString());
        Guid actualRelease;
        int version, configVersion;
        bool outdated, missing;
        string status;
        long? completedEvent;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            actualRelease = Guid.Parse(reader.GetString(1));
            version = reader.GetInt32(2);
            configVersion = reader.GetInt32(3);
            outdated = configVersion < reader.GetInt32(4);
            status = reader.IsDBNull(5) ? "pending" : reader.GetString(5);
            if (reader.GetString(8) != "succeeded" || !reader.GetBoolean(9)) status = "not_applicable";
            missing = !reader.IsDBNull(6) && reader.GetBoolean(6);
            completedEvent = reader.IsDBNull(7) ? null : reader.GetInt64(7);
        }
        if (analysisWatermark is not null && completedEvent > analysisWatermark) status = "pending";
        var mentions = new List<MentionEvidenceView>();
        if (status == "completed")
        {
            await using var evidence = new MySqlCommand("""
                SELECT BIN_TO_UUID(subject_id), subject_type, matched_text, snippet, match_basis,
                       offset_start, offset_end, extractor_version, subject_config_version
                FROM mention_evidence WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check)
                ORDER BY offset_start, subject_id;
                """, connection);
            evidence.Parameters.AddWithValue("@release", actualRelease.ToString());
            evidence.Parameters.AddWithValue("@check", checkId.ToString());
            await using var reader = await evidence.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                mentions.Add(new MentionEvidenceView(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
                    reader.GetInt32(6), reader.GetString(7), reader.GetInt32(8)));
        }
        return new CheckAnalysisView(checkId, actualRelease, version, configVersion, status,
            outdated, missing, mentions);
    }

    private static void AddIds(MySqlCommand command, Lease lease)
    {
        command.Parameters.AddWithValue("@release", lease.ReleaseId.ToString());
        command.Parameters.AddWithValue("@check", lease.CheckId.ToString());
        if (command.CommandText.Contains("@tenant", StringComparison.Ordinal))
            command.Parameters.AddWithValue("@tenant", lease.TenantId.ToString());
        if (command.CommandText.Contains("@site", StringComparison.Ordinal))
            command.Parameters.AddWithValue("@site", lease.SiteId.ToString());
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static CollectorStoreException Error(string code, string message, int status) => new(code, message, status);
}
