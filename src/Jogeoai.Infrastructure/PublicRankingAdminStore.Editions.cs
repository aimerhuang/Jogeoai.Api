using System.Data;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.PublicRankingSql;

namespace Jogeoai.Infrastructure;

public sealed partial class PublicRankingAdminStore
{
    /// <inheritdoc />
    public Task<IReadOnlyList<PublicRankingEditionListItem>> ListEditionsAsync(Guid rankingId, CancellationToken cancellationToken = default)
        => GuardAsync(async () =>
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            if (await ReadRankingAsync(connection, null, rankingId, false, cancellationToken) is null) throw NotFound("榜单");
            var rows = await QueryAsync(connection, null, """
                SELECT BIN_TO_UUID(id), week_start, status, collect_attempt, planned_checks,
                       JSON_EXTRACT(result_json, '$.scopes[0].eligibleAnswers'), JSON_EXTRACT(result_json, '$.scopes[0].insufficient'),
                       failure_code, failure_message, collect_started_at, computed_at, published_at, withdrawn_at, row_version
                FROM public_ranking_editions WHERE ranking_id = UUID_TO_BIN(@ranking)
                ORDER BY week_start DESC;
                """, r => new PublicRankingEditionListItem(Guid.Parse(r.GetString(0)), DateOnly.FromDateTime(r.GetDateTime(1)), r.GetString(2),
                    Int(r, 3), r.IsDBNull(4) ? null : Int(r, 4), r.IsDBNull(5) ? null : long.Parse(r.GetString(5), System.Globalization.CultureInfo.InvariantCulture),
                    r.IsDBNull(6) ? null : r.GetString(6) == "true", NullableString(r, 7), NullableString(r, 8), NullableUtc(r, 9),
                    NullableUtc(r, 10), NullableUtc(r, 11), NullableUtc(r, 12), Int(r, 13)),
                cancellationToken, ("@ranking", rankingId.ToString()));
            return (IReadOnlyList<PublicRankingEditionListItem>)rows;
        });

    /// <inheritdoc />
    public Task<PublicRankingEdition?> GetEditionAsync(Guid editionId, CancellationToken cancellationToken = default) => GuardAsync(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadEditionAsync(connection, null, editionId, false, cancellationToken);
    });

    /// <inheritdoc />
    public Task<PublicRankingEdition> RecomputeAsync(Guid editionId, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteEditionAsync(editionId, expectedVersion, async (connection, transaction, edition) =>
        {
            EnsureState(edition, "重新计算", PublicRankingEditionStatuses.Ready, PublicRankingEditionStatuses.Withdrawn);
            var (result, quality) = await BuildAsync(connection, transaction, edition, options.Value, cancellationToken);
            var now = Now;
            if (!await WriteResultAsync(connection, transaction, edition, result, quality, now, cancellationToken))
                throw VersionConflict("这一期");
            await AuditAsync(connection, transaction, actor, AdminAuditActions.PublicRankingEditionRecompute, edition.Id,
                new PublicRankingRecomputeAuditSummary(edition.Status, edition.ComputedAt, edition.Result?.Scopes.FirstOrDefault()?.EligibleAnswers),
                new PublicRankingRecomputeAuditSummary(PublicRankingEditionStatuses.Ready, TruncateToMicroseconds(now),
                    result.Scopes[0].EligibleAnswers), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingEdition> PublishAsync(Guid editionId, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteEditionAsync(editionId, expectedVersion, async (connection, transaction, edition) =>
        {
            EnsureState(edition, "发布", PublicRankingEditionStatuses.Ready, PublicRankingEditionStatuses.Withdrawn);
            var all = edition.Result?.Scopes.FirstOrDefault(s => s.Platform is null)
                ?? throw InvalidState("这一期还没有计算结果，不能发布。");
            if (all.Insufficient)
                throw new CollectorStoreException(PublicRankingErrorCodes.SampleInsufficient,
                    $"「全部」范围只有 {all.EligibleAnswers} 条合格回答，低于样本量门槛，不能发布。", 409);
            if (!options.Value.HasContactEmail)
                throw new CollectorStoreException(PublicRankingErrorCodes.ContactMissing, "尚未配置申诉邮箱（PublicRanking:ContactEmail），不能发布。", 409);
            await UpdateEditionAsync(connection, transaction, edition, """
                status = 'published', published_at = @now, published_by = UUID_TO_BIN(@actor)
                """, cancellationToken, ("@actor", actor.UserId.ToString()));
            await AuditEditionAsync(connection, transaction, actor, AdminAuditActions.PublicRankingEditionPublish, edition,
                PublicRankingEditionStatuses.Published, edition.CollectAttempt, null, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingEdition> WithdrawAsync(Guid editionId, int expectedVersion, string? reason, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var normalized = AdminAuditReason.NormalizeRequired(reason);
        return WriteEditionAsync(editionId, expectedVersion, async (connection, transaction, edition) =>
        {
            EnsureState(edition, "下线", PublicRankingEditionStatuses.Published);
            await UpdateEditionAsync(connection, transaction, edition, """
                status = 'withdrawn', withdrawn_at = @now, withdrawn_by = UUID_TO_BIN(@actor), withdraw_reason = @reason
                """, cancellationToken, ("@actor", actor.UserId.ToString()), ("@reason", normalized));
            await AuditEditionAsync(connection, transaction, actor, AdminAuditActions.PublicRankingEditionWithdraw, edition,
                PublicRankingEditionStatuses.Withdrawn, edition.CollectAttempt, normalized, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingEdition> RecollectAsync(Guid editionId, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteEditionAsync(editionId, expectedVersion, async (connection, transaction, edition) =>
        {
            EnsureState(edition, "重新采集", PublicRankingEditionStatuses.Failed, PublicRankingEditionStatuses.Ready,
                PublicRankingEditionStatuses.Discarded);
            // 回到采集中、采集次数加 1（进入新的幂等键）；旧轮次、结果与失败原因清空。新一轮由 PublicRankingCollector 发起。
            await UpdateEditionAsync(connection, transaction, edition, """
                status = 'collecting', collect_attempt = collect_attempt + 1, run_id = NULL, planned_checks = NULL,
                failure_code = NULL, failure_message = NULL, collect_started_at = NULL, computed_at = NULL, calc_version = NULL,
                mention_version = NULL, result_json = NULL, quality_json = NULL, questions_json = NULL
                """, cancellationToken);
            await AuditEditionAsync(connection, transaction, actor, AdminAuditActions.PublicRankingEditionRecollect, edition,
                PublicRankingEditionStatuses.Collecting, edition.CollectAttempt + 1, null, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublicRankingEdition> DiscardAsync(Guid editionId, int expectedVersion, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteEditionAsync(editionId, expectedVersion, async (connection, transaction, edition) =>
        {
            // 允许 ready、failed，以及「采集中、还没有采集轮次」（建采集一直没成功、卡在采集中的期）。
            // 已有轮次的采集中的期不能放弃：那一轮已经预留了积分，放弃只会让它在后台照常跑完。
            if (edition is { Status: PublicRankingEditionStatuses.Collecting, RunId: not null })
                throw InvalidState("这一期正在采集（已建出采集轮次并预留积分），不能放弃；请等采集完成、计算出结果后再放弃。");
            if (edition.Status != PublicRankingEditionStatuses.Collecting)
                EnsureState(edition, "放弃", PublicRankingEditionStatuses.Ready, PublicRankingEditionStatuses.Failed);
            // 条件写进 WHERE：建采集写回 run_id 时同样先锁这一行（PublicRankingCollector），这里锁内读到的状态就是最终状态；
            // 条件只是兜底，不命中时按版本冲突处理。
            var updated = await ExecAsync(connection, transaction, """
                UPDATE public_ranking_editions SET status = 'discarded', row_version = row_version + 1, updated_at = @now
                WHERE id = UUID_TO_BIN(@id) AND row_version = @version
                  AND (status IN ('ready', 'failed') OR (status = 'collecting' AND run_id IS NULL));
                """, cancellationToken, ("@now", Now.UtcDateTime), ("@id", edition.Id.ToString()), ("@version", edition.RowVersion));
            if (updated != 1) throw VersionConflict("这一期");
            await AuditEditionAsync(connection, transaction, actor, AdminAuditActions.PublicRankingEditionDiscard, edition,
                PublicRankingEditionStatuses.Discarded, edition.CollectAttempt, null, cancellationToken);
            return true;
        }, cancellationToken);
    }

    private Task<PublicRankingEdition> WriteEditionAsync(Guid editionId, int expectedVersion,
        Func<MySqlConnection, MySqlTransaction, PublicRankingEdition, Task<bool>> body, CancellationToken ct) => GuardAsync(async () =>
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var edition = await ReadEditionAsync(connection, transaction, editionId, forUpdate: true, ct) ?? throw NotFound("这一期");
            EnsureVersion(edition.RowVersion, expectedVersion, "这一期");
            if (await body(connection, transaction, edition)) await transaction.CommitAsync(ct);
            else await transaction.RollbackAsync(ct);
        }
        return await ReadEditionAsync(connection, null, editionId, false, ct) ?? throw NotFound("这一期");
    });

    private async Task UpdateEditionAsync(MySqlConnection connection, MySqlTransaction transaction, PublicRankingEdition edition,
        string assignments, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        var all = new List<(string, object?)>(parameters) { ("@now", Now.UtcDateTime), ("@id", edition.Id.ToString()), ("@version", edition.RowVersion) };
        var updated = await ExecAsync(connection, transaction, $"""
            UPDATE public_ranking_editions SET {assignments}, row_version = row_version + 1, updated_at = @now
            WHERE id = UUID_TO_BIN(@id) AND row_version = @version;
            """, ct, all.ToArray());
        if (updated != 1) throw VersionConflict("这一期");
    }

    private Task AuditEditionAsync(MySqlConnection connection, MySqlTransaction transaction, AdminActor actor, string action,
        PublicRankingEdition edition, string status, int attempt, string? reason, CancellationToken ct)
        => AuditAsync(connection, transaction, actor, action, edition.Id,
            new PublicRankingEditionAuditSummary(edition.Status, edition.WeekStart, edition.CollectAttempt),
            new PublicRankingEditionAuditSummary(status, edition.WeekStart, attempt), ct, reason);

    private static void EnsureState(PublicRankingEdition edition, string action, params string[] allowed)
    {
        if (!allowed.Contains(edition.Status, StringComparer.Ordinal))
            throw InvalidState($"这一期当前的状态（{edition.Status}）不能{action}。");
    }

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) => new(value.UtcTicks / 10 * 10, TimeSpan.Zero);
}
