using System.Globalization;
using Jogeoai.Application;
using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 国内平台主备设置与切换时刻的后台读写（Trellis 12-23-domestic-channel-unify-api，design §10）。两张设置表只追加：修改时锁住该平台（或切换时刻）的第 1 版，
/// 把当前最大版本与 expectedVersion 比对后插入下一版，审计写在同一事务里；两个管理员同时修改时，后到的一方版本不符，或撞上主键，都按冲突返回。
/// 采集一侧按时刻取生效版本（<see cref="PlatformRouteResolver"/>），所以修改从下一轮起生效；这里没有缓存需要失效。
/// </summary>
/// <param name="database">业务数据库。</param>
/// <param name="audit">后台审计写入。</param>
public sealed class PlatformRouteStore(MySqlDatabase database, AdminAuditWriter audit) : IPlatformRouteStore
{
    /// <summary>切换时刻的审计目标 ID。</summary>
    internal const string SettingsTargetId = "collection_route_settings";

    private static readonly CycleChannel[] Channels = [CycleChannel.App, CycleChannel.Web];

    /// <inheritdoc />
    public async Task<PlatformRouteListView> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(cancellationToken);
        await PlatformRouteSchema.RequireAsync(c, null, cancellationToken);
        return new(await ReadSettingsAsync(c, cancellationToken), await ReadViewsAsync(c, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<PlatformRouteView> UpdateAsync(string platformKey, PlatformRouteUpdateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var platform = AppChannelDefinition.TryGetPlatform(platformKey)?.Code ?? throw NotFound();
        if (request is null) throw Invalid("请提供新的主备设置。");
        var (expected, trial) = (request.ExpectedVersion, request.Trial);
        var primary = Cycle(request.PrimaryChannel);
        var backup = request.BackupChannel is { } backupChannel ? Cycle(backupChannel) : (CycleChannel?)null;
        if (backup == primary) throw new CollectorStoreException(PlatformRouteRules.ChannelSameCode, "主渠道与备用渠道不能相同。", 400);
        await RequireSchemaAsync(cancellationToken);
        await UserAccountSql.InTransactionAsync(database, async (c, t) =>
        {
            // The first version is the lock of the platform (it is never deleted): a record lock by primary key. Locking "the latest" instead would also
            // lock the gap the next version goes into, and administrators saving at once would deadlock. The latest is read under that lock.
            await QuerySingleAsync(c, t, "SELECT 1 FROM platform_collection_routes WHERE platform_code = @platform AND version = 1 FOR UPDATE;",
                cancellationToken, ("@platform", platform));
            var row = await QuerySingleAsync(c, t, """
                    SELECT version, primary_channel, backup_channel, trial FROM platform_collection_routes
                    WHERE platform_code = @platform ORDER BY version DESC LIMIT 1;
                    """, cancellationToken, ("@platform", platform))
                ?? throw new InvalidOperationException($"平台 {platform} 没有主备设置。");
            var before = new PlatformRouteAuditSummary(AppAdminSql.Int(row[0]), row[1], AppAdminSql.Text(row[2]), AppAdminSql.Flag(row[3]));
            if (before.Version != expected) throw Conflict();
            var after = new PlatformRouteAuditSummary(expected + 1, PlatformRouteRules.ChannelCode(primary),
                backup is { } value ? PlatformRouteRules.ChannelCode(value) : null, trial);
            // Re-sending the current setting writes nothing: no version, no audit.
            if (before with { Version = after.Version } == after) return true;
            var states = await PlatformRouteResolver.ReadChannelStatesAsync(c, t, cancellationToken);
            if (after.PrimaryChannel != before.PrimaryChannel) RequireSelectable(states[(platform, primary)], primary);
            if (backup is { } next && after.BackupChannel != before.BackupChannel) RequireSelectable(states[(platform, next)], next);
            await AppendAsync(() => ExecuteAsync(c, t, """
                INSERT INTO platform_collection_routes (platform_code, version, primary_channel, backup_channel, trial, changed_by, changed_at)
                VALUES (@platform, @version, @primary, @backup, @trial, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6));
                """, cancellationToken, ("@platform", platform), ("@version", after.Version), ("@primary", after.PrimaryChannel),
                ("@backup", after.BackupChannel), ("@trial", trial), ("@actor", actor.UserId.ToString())));
            await audit.AppendAsync(c, t, new AdminAuditEntry(actor, AdminAuditActions.PlatformRouteSet, AdminAuditTargetTypes.FeatureFlag, platform,
                null, null, before, after), cancellationToken);
            return true;
        }, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return (await ReadViewsAsync(connection, cancellationToken)).Single(view => view.PlatformKey == platform);
    }

    /// <inheritdoc />
    public async Task<PlatformRouteSettingsView> UpdateSettingsAsync(PlatformRouteSettingsUpdateRequest request, AdminActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (request is null) throw Invalid("请提供新的切换时刻。");
        var (expected, hours) = (request.ExpectedVersion, request.SwitchAfterHours);
        if (hours is < PlatformRouteRules.MinSwitchHours or > PlatformRouteRules.MaxSwitchHours)
            throw new CollectorStoreException(PlatformRouteRules.InvalidSwitchHoursCode,
                $"切换时刻须为 {PlatformRouteRules.MinSwitchHours}–{PlatformRouteRules.MaxSwitchHours} 之间的整数小时。", 400);
        await RequireSchemaAsync(cancellationToken);
        await UserAccountSql.InTransactionAsync(database, async (c, t) =>
        {
            // As above: the first version is the lock.
            await QuerySingleAsync(c, t, "SELECT 1 FROM platform_collection_settings WHERE version = 1 FOR UPDATE;", cancellationToken);
            var row = await QuerySingleAsync(c, t,
                    "SELECT version, switch_after_hours FROM platform_collection_settings ORDER BY version DESC LIMIT 1;", cancellationToken)
                ?? throw new InvalidOperationException("没有切换时刻的设置。");
            var before = new PlatformRouteSettingsAuditSummary(AppAdminSql.Int(row[0]), AppAdminSql.Int(row[1]));
            if (before.Version != expected) throw Conflict();
            if (before.SwitchAfterHours == hours) return true;
            var after = new PlatformRouteSettingsAuditSummary(expected + 1, hours);
            await AppendAsync(() => ExecuteAsync(c, t, """
                INSERT INTO platform_collection_settings (version, switch_after_hours, changed_by, changed_at)
                VALUES (@version, @hours, UUID_TO_BIN(@actor), UTC_TIMESTAMP(6));
                """, cancellationToken, ("@version", after.Version), ("@hours", hours), ("@actor", actor.UserId.ToString())));
            await audit.AppendAsync(c, t, new AdminAuditEntry(actor, AdminAuditActions.PlatformRouteSettingsSet, AdminAuditTargetTypes.FeatureFlag,
                SettingsTargetId, null, null, before, after), cancellationToken);
            return true;
        }, cancellationToken);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadSettingsAsync(connection, cancellationToken);
    }

    private async Task RequireSchemaAsync(CancellationToken ct)
    {
        await using var c = database.CreateConnection();
        await c.OpenAsync(ct);
        await PlatformRouteSchema.RequireAsync(c, null, ct);
    }

    // The last guard, should a version appear without that lock (a manual correction): the primary key refuses the second one.
    private static async Task AppendAsync(Func<Task> insert)
    {
        try { await insert(); }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { throw Conflict(); }
    }

    // A paused platform or one without an account can still be chosen (PRD 5.2: nothing but a closed entry or switch is refused).
    private static void RequireSelectable(PlatformChannelState state, CycleChannel channel)
    {
        var name = channel == CycleChannel.Web ? "网页端" : "App";
        if (!state.EntryEnabled)
            throw new CollectorStoreException(PlatformRouteRules.EntryDisabledCode, $"该平台的{name}入口已停用，不能设为主渠道或备用渠道。", 400);
        if (!state.SwitchOn)
            throw new CollectorStoreException(PlatformRouteRules.ChannelSwitchOffCode, $"「{name}」的采集方式开关已关闭，不能设为主渠道或备用渠道。", 400);
    }

    private const string EditorColumns = "BIN_TO_UUID(v.changed_by), COALESCE(NULLIF(TRIM(u.display_name), ''), u.email)";

    private static PlatformRouteEditor? Editor(string id, string name) => id.Length == 0 ? null : new(Guid.Parse(id), AppAdminSql.Text(name));

    private static async Task<PlatformRouteSettingsView> ReadSettingsAsync(MySqlConnection c, CancellationToken ct)
    {
        var row = await QuerySingleAsync(c, null, $"""
                SELECT v.version, v.switch_after_hours, {AppAdminSql.Iso("v.changed_at")}, {EditorColumns}
                FROM platform_collection_settings v LEFT JOIN auth_users u ON u.id = v.changed_by ORDER BY v.version DESC LIMIT 1;
                """, ct) ?? throw new InvalidOperationException("没有切换时刻的设置。");
        return new(AppAdminSql.Int(row[0]), AppAdminSql.Int(row[1]), AppAdminSql.ParseIso(row[2]), Editor(row[3], row[4]));
    }

    private static async Task<IReadOnlyList<PlatformRouteView>> ReadViewsAsync(MySqlConnection c, CancellationToken ct)
    {
        var routes = (await QueryRowsAsync(c, null, $"""
                SELECT v.platform_code, v.version, v.trial, v.primary_channel, v.backup_channel, {AppAdminSql.Iso("v.changed_at")}, {EditorColumns}
                FROM platform_collection_routes v
                JOIN (SELECT platform_code, MAX(version) AS version FROM platform_collection_routes GROUP BY platform_code) latest
                  ON latest.platform_code = v.platform_code AND latest.version = v.version
                LEFT JOIN auth_users u ON u.id = v.changed_by;
                """, ct)).ToDictionary(row => row[0], StringComparer.Ordinal);
        var states = await PlatformRouteResolver.ReadChannelStatesAsync(c, null, ct);
        var entries = (await QueryRowsAsync(c, null, """
                SELECT platform_code, channel, enabled, COALESCE(unavailable_reason, '') FROM collector_platform_entries
                WHERE channel IN ('consumer_app', 'consumer_web') AND region = 'cn' ORDER BY platform_code, version DESC;
                """, ct)).ToLookup(row => (row[0], row[1]), row => new[] { row[0], row[2], row[3] });
        return AppChannelDefinition.Platforms.Select(platform =>
        {
            var row = routes.GetValueOrDefault(platform.Code) ?? throw new InvalidOperationException($"平台 {platform.Code} 没有主备设置。");
            return new PlatformRouteView(platform.Code, platform.DisplayName, AppAdminSql.Int(row[1]), AppAdminSql.Flag(row[2]), Parse(row[3]),
                row[4].Length == 0 ? null : Parse(row[4]), AppAdminSql.ParseIso(row[5]), Editor(row[6], row[7]),
                Channels.Select(channel =>
                {
                    var state = states[(platform.Code, channel)];
                    var detail = state.EntryEnabled ? null
                        : AppCollectorPoolStore.EntryState([.. entries[(platform.Code, channel.TaskChannel())]]).Reason;
                    return new PlatformRouteChannelView(View(channel), state.Available, state.UnavailableReason, detail, state.EnabledAccounts);
                }).ToArray());
        }).ToArray();
    }

    internal static PlatformRouteChannel View(CycleChannel channel) => channel == CycleChannel.Web ? PlatformRouteChannel.Web : PlatformRouteChannel.App;

    /// <summary>渠道的存储代码（app / web）对应的接口取值。</summary>
    internal static PlatformRouteChannel Parse(string code)
        => PlatformRouteRules.TryParseChannel(code, out var channel) ? View(channel)
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"未知的采集渠道：{code}"));

    private static CycleChannel Cycle(PlatformRouteChannel channel) => channel switch
    {
        PlatformRouteChannel.App => CycleChannel.App,
        PlatformRouteChannel.Web => CycleChannel.Web,
        _ => throw Invalid("渠道只能是 app 或 web。"),
    };

    internal static CollectorStoreException NotFound() => new(PlatformRouteRules.PlatformNotFoundCode, "国内平台不存在。", 404);

    private static CollectorStoreException Invalid(string message) => new("INVALID_REQUEST", message, 400);

    private static CollectorStoreException Conflict() => new(PlatformRouteRules.ConflictCode, "设置已被其他管理员修改，请刷新后重试。", 409);
}
