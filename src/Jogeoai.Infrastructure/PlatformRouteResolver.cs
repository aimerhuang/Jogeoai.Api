using System.Globalization;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>一个时隙（或一次即时采集、补采、预估）里全部国内平台的主备解析结果。</summary>
/// <param name="Settings">生效的切换设置。</param>
/// <param name="Platforms">平台代码 → 解析结果，含主备都不可用的平台。</param>
internal sealed record PlatformRoutePlan(PlatformRouteSettings Settings, IReadOnlyDictionary<string, PlatformRouteDecision> Platforms);

/// <summary>
/// 国内平台的主备解析（Trellis 12-23-domestic-channel-unify-api，design §3）。任务展开、补采、预估与每轮余额判断都只经过这里。
/// 全部是调用方事务内的普通读：不加锁，也不走模型与渠道开关的 30 秒缓存。
/// </summary>
internal static class PlatformRouteResolver
{
    /// <summary>
    /// 解析全部国内平台。未执行 093 时返回 503。同一时隙只调用一次，全部提问共用结果。
    /// </summary>
    /// <param name="c">数据库连接。</param>
    /// <param name="t">调用方事务。</param>
    /// <param name="asOf">取设置版本的时刻：常规时隙为名义时刻，即时采集与补采为品牌最近一次轮次时刻（<see cref="PlatformRouteRules.LatestRoundAt"/>）。</param>
    /// <param name="appOpen">App 渠道是否对该租户开放。</param>
    /// <param name="ct">取消令牌。</param>
    internal static async Task<PlatformRoutePlan> ResolveAsync(MySqlConnection c, MySqlTransaction? t, DateTimeOffset asOf, bool appOpen,
        CancellationToken ct)
    {
        await PlatformRouteSchema.RequireAsync(c, t, ct);
        var settings = PlatformRouteRules.EffectiveSettings(await ReadSettingsAsync(c, t, ct), asOf)
            ?? throw new InvalidOperationException("platform_collection_settings 没有在该时刻生效的版本。");
        var routes = (await ReadRoutesAsync(c, t, ct)).ToLookup(route => route.Platform, StringComparer.Ordinal);
        var states = await ReadChannelStatesAsync(c, t, ct);
        return new(settings, AppChannelDefinition.Engines
            .Select(platform => PlatformRouteRules.EffectiveRoute(routes[platform], asOf)
                ?? throw new InvalidOperationException($"平台 {platform} 没有在该时刻生效的主备设置。"))
            .ToDictionary(route => route.Platform,
                route => PlatformRouteRules.Resolve(route, channel => states[(route.Platform, channel)], appOpen), StringComparer.Ordinal));
    }

    /// <summary>
    /// 现在可以采集的国内平台：旧配置已转换（094），且当前主备设置中至少有一个渠道可用。未执行 093 或尚未转换时为空。
    /// 用于目录与预估；任务展开按自己的时隙解析。
    /// </summary>
    internal static async Task<IReadOnlySet<string>> AvailableAsync(MySqlConnection c, MySqlTransaction? t, bool appOpen, CancellationToken ct)
        => (await CurrentAsync(c, t, appOpen, ct)).Where(item => item.Value.Channel is not null).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>按现在生效的主备设置解析全部国内平台；未执行 093 或尚未转换（094）时为空。</summary>
    internal static async Task<IReadOnlyDictionary<string, PlatformRouteDecision>> CurrentAsync(MySqlConnection c, MySqlTransaction? t, bool appOpen,
        CancellationToken ct)
        => await PlatformRouteSchema.IsConvertedAsync(c, t, ct) ? (await ResolveAsync(c, t, DateTimeOffset.UtcNow, appOpen, ct)).Platforms
            : new Dictionary<string, PlatformRouteDecision>(StringComparer.Ordinal);

    /// <summary>
    /// 每个国内平台的两个渠道此刻的状态：入口、采集方式开关、平台暂停与已启用的账号数。
    /// 不含租户是否开放 App。解析、转备用、切换扫描、目录与后台都用这一个读取。
    /// </summary>
    internal static async Task<IReadOnlyDictionary<(string Platform, CycleChannel Channel), PlatformChannelState>> ReadChannelStatesAsync(
        MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
    {
        await PlatformRouteSchema.RequireAsync(c, t, ct);
        var closed = await CollectionChannelStore.ReadDisabledChannelsAsync(c, t, ct);
        var paused = (await QueryRowsAsync(c, t, """
            SELECT 'app', platform_code FROM collector_app_platform_states WHERE paused_at IS NOT NULL
            UNION ALL
            SELECT 'web', platform_code FROM collector_web_platform_states WHERE paused_at IS NOT NULL;
            """, ct)).Select(row => (row[0], row[1])).ToHashSet();
        var accounts = new Dictionary<(string Platform, string Channel), int>();
        foreach (var row in await QueryRowsAsync(c, t, """
            SELECT b.platform_code, b.channel, b.approved_at IS NOT NULL, n.status = 'active', b.status, COALESCE(b.stop_reason, ''), COUNT(*)
            FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
            GROUP BY 1, 2, 3, 4, 5, 6;
            """, ct))
        {
            // A stop reason this build does not know is treated as one that needs an operator.
            AppBindingStopReason? reason = row[4] == "active" ? null
                : AppContractNames.TryParse<AppBindingStopReason>(row[5], out var parsed) ? parsed : AppBindingStopReason.DisabledByOperator;
            if (PlatformRouteRules.IsEnabledAccount(row[2] == "1", row[3] == "1", reason))
                accounts[(row[0], row[1])] = accounts.GetValueOrDefault((row[0], row[1])) + int.Parse(row[6], CultureInfo.InvariantCulture);
        }
        var states = new Dictionary<(string, CycleChannel), PlatformChannelState>();
        foreach (var channel in new[] { CycleChannel.App, CycleChannel.Web })
        {
            var entries = await AppCollectionStore.EnabledEntriesAsync(c, t, ct, channel);
            var switchOn = !closed.Contains(channel == CycleChannel.Web ? CollectionChannelSwitch.Web : CollectionChannelSwitch.App);
            var code = PlatformRouteRules.ChannelCode(channel);
            foreach (var platform in AppChannelDefinition.Engines)
                states[(platform, channel)] = new(entries.ContainsKey(platform), switchOn, paused.Contains((code, platform)),
                    accounts.GetValueOrDefault((platform, code)));
        }
        return states;
    }

    /// <summary>全部平台的全部主备设置版本。</summary>
    internal static async Task<IReadOnlyList<PlatformRoute>> ReadRoutesAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
        => (await QueryRowsAsync(c, t, """
                SELECT platform_code, version, primary_channel, backup_channel, trial, CAST(changed_at AS CHAR)
                FROM platform_collection_routes ORDER BY platform_code, version;
                """, ct))
            .Select(row => new PlatformRoute(row[0], int.Parse(row[1], CultureInfo.InvariantCulture), Channel(row[2]),
                row[3].Length == 0 ? null : Channel(row[3]), row[4] is "1" or "True", AppAdminSql.ParseIso(row[5])))
            .ToArray();

    /// <summary>全部切换设置版本。</summary>
    internal static async Task<IReadOnlyList<PlatformRouteSettings>> ReadSettingsAsync(MySqlConnection c, MySqlTransaction? t, CancellationToken ct)
        => (await QueryRowsAsync(c, t,
                "SELECT version, switch_after_hours, CAST(changed_at AS CHAR) FROM platform_collection_settings ORDER BY version;", ct))
            .Select(row => new PlatformRouteSettings(int.Parse(row[0], CultureInfo.InvariantCulture),
                int.Parse(row[1], CultureInfo.InvariantCulture), AppAdminSql.ParseIso(row[2])))
            .ToArray();

    private static CycleChannel Channel(string code)
        => PlatformRouteRules.TryParseChannel(code, out var channel) ? channel : throw new InvalidOperationException($"未知的采集渠道：{code}");
}
