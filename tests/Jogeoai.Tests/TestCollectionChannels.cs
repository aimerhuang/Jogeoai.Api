using System.Collections.Concurrent;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>
/// SQL 测试的采集渠道开关准备。自 2026-12-15 起，新建隔离库执行 060 后「国内 API 提问」为关闭（种子 api = FALSE，缺行也按关闭），
/// 依赖国内 API 目标可见、可采集或计入指标的 SQL 测试类在取连接串时经 <see cref="WithApiOpen"/> 打开它。
/// 执行 091 后「网页采集」同样为关闭（种子 web = FALSE，缺行也按关闭），依赖网页端目标的测试类经 <see cref="WithWebOpen"/> 打开它；
/// 两者可以串联：<c>TestCollectionChannels.WithWebOpen(TestCollectionChannels.WithApiOpen(cs))</c>。
/// </summary>
internal static class TestCollectionChannels
{
    private static readonly ConcurrentDictionary<string, bool> Opened = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> WebOpened = new(StringComparer.Ordinal);

    /// <summary>
    /// 打开隔离库的 api 渠道后原样返回连接串（每个进程每个连接串只执行一次）：缺行时插入开启行；只改仍是种子状态（updated_by 为空）
    /// 的行，不覆盖用例经管理接口关闭的开关（那些写入都带 updated_by）。表不存在（未迁移或已回滚 060）时不做任何事。
    /// 随后让本进程的排除缓存失效。只用同步 API，可在同步的连接串访问器里调用。
    /// </summary>
    /// <param name="connectionString">隔离库连接串。</param>
    internal static string WithApiOpen(string connectionString)
    {
        if (Opened.ContainsKey(connectionString)) return connectionString;
        using (var connection = new MySqlConnection(connectionString))
        {
            connection.Open();
            using var command = new MySqlCommand("""
                SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collection_channel_switches';
                """, connection);
            if (Convert.ToInt64(command.ExecuteScalar()) > 0)
            {
                command.CommandText = """
                    INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at)
                    VALUES ('api', TRUE, NULL, UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE
                        updated_at = IF(updated_by IS NULL AND enabled = FALSE, VALUES(updated_at), updated_at),
                        enabled = IF(updated_by IS NULL, TRUE, enabled);
                    """;
                command.ExecuteNonQuery();
            }
        }
        ModelVisibilityStore.Invalidate(new MySqlDatabase(connectionString));
        Opened[connectionString] = true;
        return connectionString;
    }

    /// <summary>
    /// 打开隔离库的 web（网页采集，091）渠道后原样返回连接串（每个进程每个连接串只执行一次），规则同 <see cref="WithApiOpen"/>：
    /// 缺行时插入开启行；只改仍是种子状态（updated_by 为空）的行，不覆盖用例经管理接口关闭的开关。开关表不存在或 091 未执行
    /// （约束还不允许 web）时不做任何事。随后让本进程的排除缓存失效。只用同步 API。
    /// </summary>
    /// <param name="connectionString">隔离库连接串。</param>
    internal static string WithWebOpen(string connectionString)
    {
        if (WebOpened.ContainsKey(connectionString)) return connectionString;
        using (var connection = new MySqlConnection(connectionString))
        {
            connection.Open();
            using var command = new MySqlCommand("""
                SELECT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                    AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%');
                """, connection);
            if (Convert.ToBoolean(command.ExecuteScalar()))
            {
                command.CommandText = """
                    INSERT INTO collection_channel_switches (channel, enabled, updated_by, updated_at)
                    VALUES ('web', TRUE, NULL, UTC_TIMESTAMP(6))
                    ON DUPLICATE KEY UPDATE
                        updated_at = IF(updated_by IS NULL AND enabled = FALSE, VALUES(updated_at), updated_at),
                        enabled = IF(updated_by IS NULL, TRUE, enabled);
                    """;
                command.ExecuteNonQuery();
            }
        }
        ModelVisibilityStore.Invalidate(new MySqlDatabase(connectionString));
        WebOpened[connectionString] = true;
        return connectionString;
    }
}
