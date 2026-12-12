using System.Collections.Concurrent;
using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 全平台任务大盘与计划时隙监控（Trellis 12-12-admin-monitoring-overview，design §3、§4、§7）的显式 SQL 实现。只读，不写审计，没有迁移。
/// <list type="bullet">
/// <item>所有口径只算未删除的租户；不开系统租户开关时排除 <see cref="SystemTenants.All"/>（列表接口显式指定租户时以租户为准，D5）。</item>
/// <item>排队中 / 执行中只调用 <see cref="CollectionTaskStatusRules.Classify"/>，执行结果、计划类型、「正常跳过」名单与 <see cref="AdminMonitoringRules"/>
/// 逐条对应；SQL 里的三个时隙片段（执行结果、计划类型、异常）各只有一份，列表、筛选、汇总共用。</item>
/// <item>概览的实时部分缓存 10 秒、窗口部分缓存 60 秒，时隙汇总缓存 30 秒；列表本身不缓存。缓存在本实例内（单例），多实例各自缓存。</item>
/// </list>
/// </summary>
public sealed partial class AdminMonitoringStore : IAdminMonitoringStore
{
    /// <summary>窗口部分每条语句的命令超时（秒）；超时抛出 <see cref="MySqlException"/>（CommandTimeoutExpired），由接口层按 500 返回。</summary>
    internal const int WindowCommandTimeoutSeconds = 15;

    private readonly MySqlDatabase database;
    private readonly TimeProvider timeProvider;
    private readonly Func<MySqlConnection, CancellationToken, Task<bool>> reputationProbe;
    private readonly AdminMonitoringCache cache;

    /// <summary>创建 Store。</summary>
    /// <param name="database">业务数据库。</param>
    /// <param name="timeProvider">应用时钟：窗口起止、15 分钟逾期阈值、缓存有效期都按它计算。</param>
    public AdminMonitoringStore(MySqlDatabase database, TimeProvider timeProvider) : this(database, timeProvider, null)
    {
    }

    /// <summary>测试用：可替换 038 口碑表的存在性探测（缺省为 <see cref="ReputationSchema.ExistsAsync(MySqlConnection, CancellationToken)"/>）。</summary>
    internal AdminMonitoringStore(MySqlDatabase database, TimeProvider timeProvider,
        Func<MySqlConnection, CancellationToken, Task<bool>>? reputationProbe)
    {
        this.database = database;
        this.timeProvider = timeProvider;
        this.reputationProbe = reputationProbe ?? ReputationSchema.ExistsAsync;
        cache = new AdminMonitoringCache(timeProvider);
    }

    private DateTimeOffset Now() => UserAccountSql.Db(timeProvider.GetUtcNow());

    /// <summary>
    /// 租户范围片段：<c>t.deleted_at IS NULL</c>，排除系统租户时再加 <c>t.id NOT IN (…)</c>（按 <see cref="SystemTenants.All"/> 展开参数，不写死个数），
    /// 指定租户 / 品牌时再加等值条件。外层必须把 <c>tenants</c> 命名为 <c>t</c>；<paramref name="siteColumn"/> 是品牌列的完整写法（如 <c>s.id</c>）。
    /// 返回以 <c>AND</c> 连接、不带前导 <c>AND</c> 的条件。
    /// </summary>
    internal static string TenantScopeSql(AdminMonitoringReadScope scope, string siteColumn, List<(string Name, object? Value)> parameters)
    {
        var parts = new List<string> { "t.deleted_at IS NULL" };
        if (scope.ExcludeSystemTenants)
        {
            var names = new List<string>();
            for (var index = 0; index < SystemTenants.All.Count; index++)
            {
                var name = $"@sys{index.ToString(CultureInfo.InvariantCulture)}";
                parameters.Add((name, SystemTenants.All[index].ToString()));
                names.Add($"UUID_TO_BIN({name})");
            }
            if (names.Count > 0) parts.Add($"t.id NOT IN ({string.Join(", ", names)})");
        }
        if (scope.TenantId is { } tenant)
        {
            parts.Add("t.id = UUID_TO_BIN(@scope_tenant)");
            parameters.Add(("@scope_tenant", tenant.ToString()));
        }
        if (scope.SiteId is { } site)
        {
            parts.Add($"{siteColumn} = UUID_TO_BIN(@scope_site)");
            parameters.Add(("@scope_site", site.ToString()));
        }
        return string.Join(" AND ", parts);
    }

    /// <summary>
    /// 倒序游标条件 <c>(created, id) &lt; (@c_at, @c_id)</c>；<paramref name="createdColumn"/>、<paramref name="idColumn"/> 是列的完整写法。
    /// </summary>
    internal static string DescendingCursorSql(string createdColumn, string idColumn, (DateTime CreatedAt, Guid Id) cursor,
        List<(string Name, object? Value)> parameters)
    {
        parameters.Add(("@c_at", cursor.CreatedAt));
        parameters.Add(("@c_id", cursor.Id.ToString()));
        return $"({createdColumn} < @c_at OR ({createdColumn} = @c_at AND {idColumn} < UUID_TO_BIN(@c_id)))";
    }

    /// <summary>把一组字符串写成 <c>@p0, @p1, …</c> 并登记参数；调用方保证列表非空。</summary>
    internal static string ValueList(string prefix, IReadOnlyList<string> values, List<(string Name, object? Value)> parameters)
    {
        var names = new string[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            names[index] = $"{prefix}{index.ToString(CultureInfo.InvariantCulture)}";
            parameters.Add((names[index], values[index]));
        }
        return string.Join(", ", names);
    }

    /// <summary>租户对象（是否系统租户按 <see cref="SystemTenants.IsSystem"/>）。</summary>
    internal static AdminMonitoringTenantRef Tenant(Guid id, string name, string status)
        => new(id, name, status, SystemTenants.IsSystem(id));

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql,
        List<(string Name, object? Value)> parameters, int? timeoutSeconds = null)
    {
        var command = UserAccountSql.Command(connection, transaction, sql, parameters.ToArray());
        if (timeoutSeconds is { } timeout) command.CommandTimeout = timeout;
        return command;
    }

    private static string? NullString(MySqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long Int64(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? 0 : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
}

/// <summary>读取范围：是否排除系统租户，以及（测试用）限定单个租户或品牌。</summary>
/// <param name="ExcludeSystemTenants">是否排除系统租户。</param>
/// <param name="TenantId">只看这个租户。</param>
/// <param name="SiteId">只看这个品牌。</param>
internal sealed record AdminMonitoringReadScope(bool ExcludeSystemTenants, Guid? TenantId = null, Guid? SiteId = null);

/// <summary>
/// 大盘的进程内缓存（design §7）：同一个键的并发请求共用一次查询；查询失败时移除该项，不缓存异常；有效期按注入的时钟计算，
/// 从开始查询时起算（所以命中时数据的年龄不超过有效期）。<paramref name="clock"/> 也用来清理过期项。
/// 键附带一个「戳」：戳不同视为未命中（today 窗口跨过北京时间 0 点时键不变、范围变）。
/// </summary>
/// <param name="clock">时钟。</param>
internal sealed class AdminMonitoringCache(TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed record Entry(DateTimeOffset ExpiresAt, string Stamp, Lazy<Task<object>> Value);

    /// <summary>当前缓存项个数（测试用）。</summary>
    internal int Count => entries.Count;

    /// <summary>
    /// 取缓存值；未命中、已过期或戳不同时调用 <paramref name="load"/>。共用的查询不随单个请求取消（取消令牌只结束本次等待），
    /// 由命令超时兜底。
    /// </summary>
    internal async Task<T> GetAsync<T>(string key, string stamp, TimeSpan duration, Func<Task<T>> load, CancellationToken cancellationToken)
        where T : class
    {
        while (true)
        {
            var now = clock.GetUtcNow();
            // 已失败的项视为未命中：唯一的等待者在查询失败前就取消了等待时，没有人移除它，下一位不能拿到旧异常。
            if (entries.TryGetValue(key, out var current) && current.ExpiresAt > now && current.Stamp == stamp && !Failed(current))
                return (T)await Await(key, current, cancellationToken);

            var created = new Entry(now + duration, stamp,
                new Lazy<Task<object>>(async () => await load().ConfigureAwait(false), LazyThreadSafetyMode.ExecutionAndPublication));
            var added = current is null ? entries.TryAdd(key, created) : entries.TryUpdate(key, created, current);
            if (!added) continue; // 另一个请求刚放进新项：回到开头取它。
            Sweep(now);
            return (T)await Await(key, created, cancellationToken);
        }
    }

    private static bool Failed(Entry entry)
        => entry.Value.IsValueCreated && (entry.Value.Value.IsFaulted || entry.Value.Value.IsCanceled);

    private async Task<object> Await(string key, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            return await entry.Value.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (entry.Value.Value.IsFaulted || entry.Value.Value.IsCanceled)
        {
            // 失败不缓存：只移除这一项本身（期间可能已被别的请求换成新项）。
            entries.TryRemove(KeyValuePair.Create(key, entry));
            throw;
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var pair in entries)
            if (pair.Value.ExpiresAt <= now) entries.TryRemove(pair);
    }
}
