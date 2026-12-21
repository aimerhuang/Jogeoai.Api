using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// collector_app_bindings 按渠道过滤（Trellis 12-21-web-channel-monitoring，design 8）。迁移 090 起绑定表有 channel 列（app / web），
/// 同一张表里的网页账号不能被算进 App 的容量、候选、熔断、告警和运营统计；网页产能只看 channel = 'web'。
/// 090 之前没有这一列，所有绑定都是 App：App 过滤返回空串（查询文本与原来相同），网页过滤返回恒假。
/// </summary>
internal static class AppBindingChannelSql
{
    /// <summary>只保留 App 绑定的条件（以 <c> AND </c> 开头）；<paramref name="alias"/> 为表别名，可为空。090 之前为空串。</summary>
    internal static async Task<string> AppOnlyAsync(MySqlConnection c, MySqlTransaction? t, string alias, CancellationToken ct)
        => await AppCollectorPoolStore.HasWebNodeAsync(c, t, ct) ? $" AND {Column(alias)} = '{AppCollectorPoolStore.AppBindingChannel}'" : "";

    /// <summary>只保留网页绑定的条件（以 <c> AND </c> 开头）；090 之前没有网页绑定，为恒假。</summary>
    internal static async Task<string> WebOnlyAsync(MySqlConnection c, MySqlTransaction? t, string alias, CancellationToken ct)
        => await AppCollectorPoolStore.HasWebNodeAsync(c, t, ct) ? $" AND {Column(alias)} = '{AppCollectorPoolStore.WebBindingChannel}'" : " AND FALSE";

    /// <summary>绑定渠道的取值表达式：090 之后为 channel 列，之前为常量 'app'。</summary>
    internal static async Task<string> ChannelColumnAsync(MySqlConnection c, MySqlTransaction? t, string alias, CancellationToken ct)
        => await AppCollectorPoolStore.HasWebNodeAsync(c, t, ct) ? Column(alias) : $"'{AppCollectorPoolStore.AppBindingChannel}'";

    private static string Column(string alias) => alias.Length == 0 ? "channel" : $"{alias}.channel";
}
