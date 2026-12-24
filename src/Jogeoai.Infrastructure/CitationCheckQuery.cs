using System.Globalization;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 引用判定明细（Trellis 12-23-domestic-channel-unify-api，design §10）：读 collector_app_device_attempts，一次租约一行，所以转备用后仍能看到主渠道那次。
/// 先取该平台（和渠道）的绑定，再按 ix_app_device_binding_leased 读时间范围内的尝试。不返回回答正文。只读，不加锁。
/// </summary>
/// <param name="database">业务数据库。</param>
public sealed class CitationCheckQuery(MySqlDatabase database) : ICitationCheckQuery
{
    /// <summary>省略时间时的默认范围。</summary>
    internal static readonly TimeSpan DefaultRange = TimeSpan.FromDays(7);

    /// <summary>时间范围的最大跨度。</summary>
    internal static readonly TimeSpan MaxRange = TimeSpan.FromDays(31);

    // Only tasks of the node protocol have attempts here; those whose check is a domestic_collector one are the administrators' web test runs, so the
    // mark on the run need not be read (TestRunSql has to, where the old desktop web's answers are listed too).
    private const string NotTestRunSql = $"COALESCE(chk.provider, '') <> '{MonitoringProviders.DomesticWebProvider}'";

    /// <inheritdoc />
    public async Task<CitationCheckPage> ListAsync(CitationCheckQueryOptions query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.PlatformKey)) throw AdminDirectorySql.InvalidQuery("platformKey 是必填项。");
        var platform = AppChannelDefinition.TryGetPlatform(query.PlatformKey)?.Code ?? throw PlatformRouteStore.NotFound();
        PlatformRouteChannel? channel = string.IsNullOrWhiteSpace(query.Channel) ? null
            : AppContractNames.TryParse<PlatformRouteChannel>(query.Channel, out var parsedChannel) ? parsedChannel
            : throw AdminDirectorySql.InvalidQuery("channel 只能是 app 或 web。");
        CitationVerdict[] verdicts = string.IsNullOrWhiteSpace(query.Verdict) ? [CitationVerdict.None, CitationVerdict.BelowMinimum]
            : AppContractNames.TryParse<CitationVerdict>(query.Verdict, out var verdict) ? [verdict]
            : throw AdminDirectorySql.InvalidQuery("verdict 只能是 qualified、none 或 below_minimum。");
        var to = query.To ?? DateTimeOffset.UtcNow;
        var from = query.From ?? to - DefaultRange;
        if (from >= to) throw AdminDirectorySql.InvalidQuery("from 必须早于 to。");
        if (to - from > MaxRange) throw AdminDirectorySql.InvalidQuery($"时间范围不能超过 {MaxRange.Days} 天。");
        var limit = AdminDirectorySql.Limit(query.Limit);
        var after = DecodeCursor(query.Cursor);

        await using var c = database.CreateConnection();
        await c.OpenAsync(cancellationToken);
        await PlatformRouteSchema.RequireAsync(c, null, cancellationToken);
        var bindings = (await DomesticCollectorStore.QueryRowsAsync(c, null, $"""
                SELECT BIN_TO_UUID(id) FROM collector_app_bindings WHERE platform_code = @platform{(channel is null ? "" : " AND channel = @channel")};
                """, cancellationToken, ("@platform", platform), ("@channel", channel is { } code ? AppContractNames.ToStorage(code) : null)))
            .Select(row => Guid.Parse(row[0])).ToArray();
        if (bindings.Length == 0) return new([], null);

        var parameters = new List<(string Name, object? Value)>
        {
            ("@from", UserAccountSql.Param(from)), ("@to", UserAccountSql.Param(to)), ("@take", limit + 1),
        };
        var sql = PageSql(AdminDirectorySql.IdList("@b", bindings, parameters),
            AdminMonitoringStore.ValueList("@v", [.. verdicts.Select(AppContractNames.ToStorage)], parameters), after is not null);
        if (after is { } position)
        {
            parameters.Add(("@c_at", position.LeasedAt));
            parameters.Add(("@c_task", position.TaskId.ToString()));
            parameters.Add(("@c_version", position.LeaseVersion));
        }
        var rows = new List<(CitationCheckItem Item, DateTime LeasedAt, uint LeaseVersion)>();
        await using (var command = UserAccountSql.Command(c, null, sql, [.. parameters]))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((new CitationCheckItem(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                    new(Guid.Parse(reader.GetString(2)), reader.GetString(3)), new(Guid.Parse(reader.GetString(4)), reader.GetString(5)),
                    Guid.Parse(reader.GetString(6)), reader.GetString(7), platform, PlatformRouteStore.Parse(reader.GetString(8)),
                    UserAccountSql.Utc(reader.GetDateTime(9)), Count(reader, 10), Count(reader, 11),
                    AppContractNames.TryParse<CitationVerdict>(reader.GetString(12), out var judged) ? judged
                        : throw new InvalidOperationException("无法识别引用判定结论。"),
                    AppContractNames.TryParse<CitationBasis>(reader.IsDBNull(13) ? null : reader.GetString(13), out var basis) ? basis : null,
                    Convert.ToInt64(reader.GetValue(14), CultureInfo.InvariantCulture) != 0, reader.GetString(15)),
                    reader.GetDateTime(9), Convert.ToUInt32(reader.GetValue(16), CultureInfo.InvariantCulture)));
        var next = rows.Count > limit ? EncodeCursor(rows[limit - 1].LeasedAt, rows[limit - 1].Item.TaskId, rows[limit - 1].LeaseVersion) : null;
        return new(rows.Take(limit).Select(row => row.Item).ToArray(), next);
    }

    /// <summary>一页的语句；供核对执行计划。</summary>
    internal static string PageSql(string bindings, string verdicts, bool after) => $"""
        SELECT BIN_TO_UUID(a.task_id), BIN_TO_UUID(chk.id), BIN_TO_UUID(t.id), t.name, BIN_TO_UUID(s.id), s.display_name, BIN_TO_UUID(chk.prompt_id),
               chk.prompt_snapshot, b.channel, a.leased_at, a.citations_displayed, a.citations_usable, a.citation_verdict, a.citation_basis,
               EXISTS (SELECT 1 FROM collector_task_transfers moved WHERE moved.task_id = a.task_id AND moved.from_lease_version >= a.lease_version),
               chk.status, a.lease_version
        FROM collector_app_device_attempts a FORCE INDEX (ix_app_device_binding_leased)
        JOIN collector_app_bindings b ON b.id = a.binding_id
        JOIN collector_tasks task ON task.id = a.task_id
        JOIN visibility_checks chk ON chk.id = task.check_id
        JOIN tenants t ON t.id = task.tenant_id
        JOIN sites s ON s.id = chk.site_id
        WHERE a.binding_id IN ({bindings}) AND a.leased_at >= @from AND a.leased_at < @to AND a.citation_verdict IN ({verdicts})
          AND {NotTestRunSql}
          {(after ? """
              AND (a.leased_at < @c_at OR (a.leased_at = @c_at AND (a.task_id < UUID_TO_BIN(@c_task)
                   OR (a.task_id = UUID_TO_BIN(@c_task) AND a.lease_version < @c_version))))
              """ : "")}
        ORDER BY a.leased_at DESC, a.task_id DESC, a.lease_version DESC
        LIMIT @take;
        """;

    private static int? Count(MySqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    // Two attempts of one task are two rows, so the cursor carries the lease version besides the time and the task.
    private static string EncodeCursor(DateTime leasedAt, Guid taskId, uint leaseVersion)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{leasedAt:yyyy-MM-dd HH:mm:ss.ffffff}|{taskId}|{leaseVersion}")));

    private static (DateTime LeasedAt, Guid TaskId, uint LeaseVersion)? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|');
            if (parts.Length == 3
                && DateTime.TryParseExact(parts[0], "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                && Guid.TryParse(parts[1], out var task) && uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                return (at, task, version);
        }
        catch (FormatException)
        {
        }
        throw new CollectorStoreException("INVALID_CURSOR", "列表游标无效。", 400);
    }
}
