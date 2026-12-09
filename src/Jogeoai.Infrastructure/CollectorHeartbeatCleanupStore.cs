using System.Data;
using Jogeoai.Application;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// collector_attempts 过期心跳行的分批删除。表上没有以 event_kind 开头的索引，所以按索引
/// ix_collector_attempts_region_event (tenant_id, region, event_kind, created_at) 逐个租户与地区删除：
/// 先用该索引前缀的松散索引扫描列出 (tenant_id, region) 分区（读取量与分区数成正比，不加锁），
/// 再在每个分区里用一个 READ COMMITTED 事务按同一索引的范围删除最早的心跳行，直到本批额度用完。
/// READ COMMITTED 下只锁被删的行，不锁范围末尾的间隙；新心跳以当前时间插入，正好落在那个间隙里，不会被挡住。
/// 只删 event_kind = 'heartbeat' 的行；没有外键指向 collector_attempts，也没有触发器，读取方都不读心跳行。
/// 多个 Worker 同时清理时，后删的一方删 0 行。
/// </summary>
public sealed class CollectorHeartbeatCleanupStore(MySqlDatabase database) : ICollectorHeartbeatCleanupStore
{
    private const string PartitionSql = """
        SELECT BIN_TO_UUID(tenant_id), region FROM collector_attempts GROUP BY tenant_id, region;
        """;

    private const string DeleteSql = """
        DELETE FROM collector_attempts
        WHERE tenant_id = UUID_TO_BIN(@tenant) AND region = @region
          AND event_kind = 'heartbeat' AND created_at < @cutoff
        ORDER BY created_at
        LIMIT @remaining;
        """;

    /// <inheritdoc />
    public async Task<int> DeleteExpiredBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var partitions = new List<(string Tenant, string Region)>();
        await using (var select = new MySqlCommand(PartitionSql, connection))
        {
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) partitions.Add((reader.GetString(0), reader.GetString(1)));
        }
        var deleted = 0;
        foreach (var (tenant, region) in partitions)
        {
            if (deleted >= batchSize) break;
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await using (var delete = new MySqlCommand(DeleteSql, connection, transaction))
            {
                delete.Parameters.AddWithValue("@tenant", tenant);
                delete.Parameters.AddWithValue("@region", region);
                delete.Parameters.AddWithValue("@cutoff", cutoffUtc);
                delete.Parameters.AddWithValue("@remaining", batchSize - deleted);
                deleted += await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        return deleted;
    }
}
