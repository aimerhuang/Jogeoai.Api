using System.Data;
using Jogeoai.Application;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 过期分析快照的分批删除。每批一个 READ COMMITTED 事务：按过期时间索引取一批主键，先删 analytics_snapshot_projections 子行，
/// 再按主键删父行（仍要求早于截止时间）。按主键删除只锁被删的行，不加间隙锁，也不碰签发时加锁的 sites / site_analysis_state。
/// 所有读取都要求 expires_at 晚于当前时间，被删的行早已对任何请求返回 409；投影与派生快照只为未过期的父行写入，
/// 所以两次删除之间不会有新子行出现。多个 Worker 同时清理时，后删的一方删 0 行。
/// </summary>
public sealed class AnalyticsSnapshotCleanupStore(MySqlDatabase database) : IAnalyticsSnapshotCleanupStore
{
    /// <inheritdoc />
    public async Task<int> DeleteExpiredBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var hashes = new List<string>(batchSize);
        await using (var select = new MySqlCommand("""
            SELECT token_hash FROM analytics_snapshots
            WHERE expires_at < @cutoff ORDER BY expires_at LIMIT @batch;
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("@cutoff", cutoff);
            select.Parameters.AddWithValue("@batch", batchSize);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) hashes.Add(reader.GetString(0));
        }
        if (hashes.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return 0;
        }
        var keys = string.Join(", ", hashes.Select((_, index) => "@h" + index));
        await using (var children = HashCommand(connection, transaction,
                         $"DELETE FROM analytics_snapshot_projections WHERE token_hash IN ({keys});", hashes))
            await children.ExecuteNonQueryAsync(cancellationToken);
        int deleted;
        await using (var parents = HashCommand(connection, transaction,
                         $"DELETE FROM analytics_snapshots WHERE token_hash IN ({keys}) AND expires_at < @cutoff;", hashes))
        {
            parents.Parameters.AddWithValue("@cutoff", cutoff);
            deleted = await parents.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    private static MySqlCommand HashCommand(MySqlConnection connection, MySqlTransaction transaction, string sql,
        IReadOnlyList<string> hashes)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        for (var index = 0; index < hashes.Count; index++) command.Parameters.AddWithValue("@h" + index, hashes[index]);
        return command;
    }
}
