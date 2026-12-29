using System.Globalization;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>App 运营视图（implement 8.3 / 8.4）共用的 SQL 片段与解析。</summary>
internal static class AppAdminSql
{
    /// <summary>
    /// 每个节点的绑定汇总（别名 b）：绑定数、active 绑定数、绑定最近一次出现的时间。与节点表按 node_id 左连接。
    /// 只读绑定表（迁移 049），不含设备数：设备数见 <see cref="NodeRegisteredDevicesJoin"/>。
    /// </summary>
    internal const string NodeBindingsJoin = """
        LEFT JOIN (SELECT node_id, COUNT(*) AS total, COALESCE(SUM(status = 'active'), 0) AS active, MAX(last_seen_at) AS seen
                   FROM collector_app_bindings GROUP BY node_id) b ON b.node_id = n.node_id
        """;

    /// <summary>
    /// 终端已登记的不同模拟器（node_id、device_id）的唯一口径：App 绑定的设备与设备行（collector_app_devices，含没有任何绑定的旧设备）的并集，
    /// 同一终端的同一 device_id 只算一台；去重由 UNION 按列的排序规则进行，与两张表的唯一键一致。网页账号（迁移 090，channel = 'web'）
    /// 各用一个浏览器，不占模拟器配额，这里不算（Trellis 12-29-web-account-pool-rotation）；同一设备另有 App 绑定时照算。
    /// 设备配额判定、调低设备上限时的下限、终端视图的设备数都从这里计数。需要迁移 053 的设备表。
    /// </summary>
    /// <param name="webNode">是否已执行 090；之前没有 channel 列，所有绑定都是 App。</param>
    internal static string RegisteredDevices(bool webNode) => webNode
        ? """
            SELECT node_id, device_id FROM collector_app_bindings WHERE channel = 'app'
            UNION
            SELECT known.node_id, known.device_id FROM collector_app_devices known
            WHERE NOT EXISTS (SELECT 1 FROM collector_app_bindings web WHERE web.node_id = known.node_id AND web.device_id = known.device_id AND web.channel = 'web')
            """
        : """
            SELECT node_id, device_id FROM collector_app_bindings
            UNION
            SELECT node_id, device_id FROM collector_app_devices
            """;

    /// <summary>
    /// 每个节点已登记的不同模拟器数（别名 r，列 devices），口径见 <see cref="RegisteredDevices"/>。与节点表按 node_id 左连接；
    /// 没有登记任何设备的节点没有对应行，读取时按 0 处理。
    /// </summary>
    internal static string NodeRegisteredDevicesJoin(bool webNode) => $"""
        LEFT JOIN (SELECT node_id, COUNT(*) AS devices FROM ({RegisteredDevices(webNode)}) registered GROUP BY node_id) r ON r.node_id = n.node_id
        """;

    /// <summary>
    /// 节点最近一次出现的时间：节点自己的 last_seen_at（App 绑定上报和网页终端的在线心跳都会刷新）与它任一绑定的 last_seen_at
    /// （领取、失败上报、结果提交也会刷新）中较晚的一个。只看节点列会把一个只领取、暂时没有上报也没有心跳的节点误报为失联。
    /// </summary>
    internal const string NodeLastActivity =
        "(CASE WHEN n.last_seen_at IS NULL THEN b.seen WHEN b.seen IS NULL OR b.seen < n.last_seen_at THEN n.last_seen_at ELSE b.seen END)";

    /// <summary>终端和模拟器视图使用相同的终端状态与失联阈值。</summary>
    internal const string TerminalState = "CASE WHEN n.status = 'disabled' THEN 'disabled' "
        + "WHEN n.activated_at IS NULL AND n.token_hash IS NULL THEN 'pending_activation' "
        + "WHEN n.credential_revoked_at IS NOT NULL THEN 'revoked' "
        + "WHEN " + NodeLastActivity + " IS NULL OR " + NodeLastActivity + " < UTC_TIMESTAMP(6) - INTERVAL @stale SECOND THEN 'offline' "
        + "ELSE 'online' END";

    /// <summary>ISO 8601 UTC，毫秒精度，在 SQL 里生成：共用的行读取器把 DATETIME 转成只到秒的字符串。</summary>
    internal static string Iso(string column)
        => $"CASE WHEN {column} IS NULL THEN NULL ELSE CONCAT(DATE_FORMAT({column}, '%Y-%m-%dT%H:%i:%s.'), LPAD(FLOOR(MICROSECOND({column}) / 1000), 3, '0'), 'Z') END";

    internal static DateTimeOffset ParseIso(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    internal static DateTimeOffset? ParseIsoOrNull(string value) => value.Length == 0 ? null : ParseIso(value);

    internal static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    internal static int? IntOrNull(string value) => value.Length == 0 ? null : Int(value);

    internal static long Long(string value) => value.Length == 0 ? 0 : long.Parse(value, CultureInfo.InvariantCulture);

    internal static bool Flag(string value) => value is "1" or "True" or "true";

    internal static string? Text(string value) => value.Length == 0 ? null : value;

    /// <summary>平台在 <see cref="AppChannelDefinition.Platforms"/> 里的位置；未知平台排在最后。</summary>
    internal static int PlatformOrder(string code)
    {
        for (var i = 0; i < AppChannelDefinition.Engines.Count; i++)
            if (string.Equals(AppChannelDefinition.Engines[i], code, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }

    /// <summary>运营接口的 platformCode 参数：必须是 App 渠道已知的平台，返回规范的小写代码；否则 400 INVALID_PLATFORM。</summary>
    internal static string RequirePlatform(string? platformCode)
        => AppChannelDefinition.TryGetPlatform(platformCode)?.Code
           ?? throw new CollectorStoreException("INVALID_PLATFORM", "platformCode 不是 App 渠道的平台。", 400);
}
