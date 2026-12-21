using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Providers.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>计划、当地时隙和可恢复 Run 关联的 MySQL 实现。</summary>
/// <param name="database">业务数据库。</param>
/// <param name="keyPool">可选 Cloro key 池；提供时，含 Cloro 目标且池耗尽的时隙在预留积分前跳过。</param>
/// <param name="providerSettings">可选 API 回答 Provider 设置店；提供时，只剔除未配置的 Provider 目标。</param>
/// <param name="appChannel">可选的 App 渠道开放范围（Collector:AppTenantIds 名单，或 AppChannel:OpenToAllTenants 对全部租户开放）；不提供时 App 渠道不对任何租户开放，App 计划的时隙按 APP_CHANNEL_NOT_OPEN 跳过。</param>
/// <param name="scheduleOptions">可选的计划参数（Collection:Schedules）；不提供时每个站点最多 20 个自定义计划。</param>
/// <param name="logger">记录时隙跳过与目标裁剪的结构化日志。</param>
public sealed class CollectionScheduleStore(MySqlDatabase database, ICloroKeyPool? keyPool = null,
    IAnswerProviderSettingsStore? providerSettings = null, IOptions<AppChannelOptions>? appChannel = null,
    IOptions<CollectionScheduleOptions>? scheduleOptions = null, ILogger<CollectionScheduleStore>? logger = null) : ICollectionScheduleStore
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    // Same switch as ManagementStore: closed for everyone unless the tenant is listed in Collector:AppTenantIds or AppChannel:OpenToAllTenants is on.
    private bool AppOpen(Guid tenantId) => appChannel?.Value.IsOpen(tenantId) == true;

    // Collection:Schedules:MaxCustomPerSite; a negative value is read as 0 (no custom plan can be created).
    private int MaxCustomPerSite => Math.Max(0, scheduleOptions?.Value.MaxCustomPerSite ?? CollectionScheduleOptions.DefaultMaxCustomPerSite);

    /// <inheritdoc />
    public Task<CollectionScheduleView> CreateAsync(CreateCollectionScheduleCommand command, CancellationToken cancellationToken = default)
        => CreateCoreAsync(command, automatic: false, cancellationToken);

    /// <inheritdoc />
    public Task<CollectionScheduleView> CreateAutomaticPlanAsync(CreateCollectionScheduleCommand command, CancellationToken cancellationToken = default)
    {
        // A programming error, not a client error: this entry point exists only for the reserved monitoring names.
        if (!PromptMonitoringIdentity.IsAutomaticSchedule(command.Name?.Trim()))
            throw new ArgumentException("CreateAutomaticPlanAsync 只能创建每日监控主计划。", nameof(command));
        return CreateCoreAsync(command, automatic: true, cancellationToken);
    }

    // automatic=false is the public path (collection-schedules API): reserved names are refused and the per-site cap on
    // custom plans applies. automatic=true is reached only through CreateAutomaticPlanAsync (PromptMonitoringService).
    private async Task<CollectionScheduleView> CreateCoreAsync(CreateCollectionScheduleCommand command, bool automatic,
        CancellationToken cancellationToken)
    {
        if (command.TenantId == Guid.Empty || command.SiteId == Guid.Empty) throw Bad("INVALID_SCHEDULE", "租户和站点不能为空。");
        var definition = Normalize(command.Name, command.Cadence, command.DayOfWeek, command.LocalTime,
            command.TimeZone, command.Selection, command.Enabled);
        // The exact App plan name was already refused by Normalize (400 INVALID_SCHEDULE_NAME, unchanged). This is the
        // cheap first pass over the spellings the name column's case- and accent-insensitive collation treats as a
        // reserved name; it is an approximation in C#. The authoritative comparison is made by MySQL on the inserted row
        // (HasReservedNameAsync below), before the transaction commits.
        if (!automatic && PromptMonitoringIdentity.IsReservedScheduleName(definition.Name)) throw NameReserved();
        var now = DateTimeOffset.UtcNow;
        var next = definition.Enabled ? Next(definition, now) : (DateTimeOffset?)null;
        var id = Guid.NewGuid();
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (PromptMonitoringIdentity.IsAutomaticSchedule(definition.Name))
            await GeminiResultSchema.RequireAsync(connection, null, cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await LockActiveSiteAsync(connection, tx, command.TenantId, command.SiteId, cancellationToken))
            throw new CollectorStoreException("RESOURCE_NOT_FOUND", "租户或站点不存在或未启用。", 404);
        // The system monitoring plan (main) always takes the current round time (12-16-monitoring-round-time-api), read with a
        // shared lock before the insert so that a concurrent save of the setting either aligns this plan or is seen by it.
        if (PromptMonitoringIdentity.IsAutomaticSchedule(definition.Name)
            && (await MonitoringRoundSettingsStore.ReadAsync(connection, tx, cancellationToken, forShare: true)).For(definition.Name) is { } roundTime)
        {
            definition = definition with { LocalTime = MonitoringRoundTimes.Format(roundTime) };
            next = definition.Enabled ? Next(definition, now) : null;
        }
        // Counted in the transaction that holds the site row lock taken above. That lock is shared (FOR SHARE), so it
        // keeps the site from being archived but does not serialize two concurrent creates of the same site.
        if (!automatic)
        {
            var limit = MaxCustomPerSite;
            if (await CountCustomSchedulesAsync(connection, tx, command.TenantId, command.SiteId, cancellationToken) >= limit)
                // There is no delete endpoint for plans, so the message must not suggest deleting one.
                throw new CollectorStoreException("SCHEDULE_LIMIT_REACHED", $"每个品牌最多 {limit} 个自定义采集计划，请修改并复用已有计划。", 409);
        }
        if (!automatic)
            await ValidateNewAndroidTargetsAsync(connection, tx, definition.Selection.Targets, [], cancellationToken);
        await EnsureSelectionOwnerAsync(connection, tx, command.TenantId, command.SiteId, definition.Selection, cancellationToken);
        if (!await AreTargetsEnabledAsync(connection, tx, command.TenantId, command.SiteId,
                definition.Selection.Targets, cancellationToken))
            throw new CollectorStoreException("TARGET_NOT_ENABLED", "所选 Target 不存在、未启用或不属于当前站点。", 404);
        await using (var sql = Command(connection, tx, """
            INSERT INTO collection_schedules
                (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone,
                 selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
            VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, @cadence, @day,
                    @local, @zone, @selection, @enabled, @next, 0, @now, @now);
            """))
        {
            sql.Parameters.AddWithValue("@id", id.ToString());
            sql.Parameters.AddWithValue("@tenant", command.TenantId.ToString());
            sql.Parameters.AddWithValue("@site", command.SiteId.ToString());
            BindDefinition(sql, definition, next);
            sql.Parameters.AddWithValue("@now", now.UtcDateTime);
            await sql.ExecuteNonQueryAsync(cancellationToken);
        }
        // Leaving without a commit rolls the insert back.
        if (!automatic && await HasReservedNameAsync(connection, tx, command.TenantId, command.SiteId, id, cancellationToken))
            throw NameReserved();
        await tx.CommitAsync(cancellationToken);
        return new CollectionScheduleView(id, command.SiteId, definition.Name, definition.Cadence,
            definition.DayOfWeek, definition.LocalTime, definition.TimeZone, definition.Selection,
            definition.Enabled, next, 0, 1, now, now);
    }

    /// <inheritdoc />
    public async Task<CursorPage<CollectionScheduleView>> ListAsync(Guid tenantId, Guid siteId,
        string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw Bad("INVALID_LIMIT", "limit 必须在 1 到 100 之间。");
        var position = DecodeCursor(cursor, tenantId, siteId);
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await EnsureSiteAsync(connection, null, tenantId, siteId, cancellationToken);
        var query = """
            SELECT BIN_TO_UUID(id), name, cadence, day_of_week, TIME_FORMAT(local_time, '%H:%i'), time_zone,
                   selection_snapshot, enabled, next_slot_at, missed_slots, version, created_at, updated_at
            FROM collection_schedules
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
            """;
        if (position is not null)
            query += " AND (created_at > @created OR (created_at = @created AND id > UUID_TO_BIN(@id)))";
        query += " ORDER BY created_at, id LIMIT @limit;";
        await using var sql = Command(connection, null, query);
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        sql.Parameters.AddWithValue("@limit", limit + 1);
        if (position is not null)
        {
            sql.Parameters.AddWithValue("@created", position.CreatedAt.UtcDateTime);
            sql.Parameters.AddWithValue("@id", position.Id.ToString());
        }
        var items = new List<CollectionScheduleView>();
        await using var reader = await sql.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(ReadView(reader, siteId));
        if (items.Count <= limit) return new CursorPage<CollectionScheduleView>(items, null);
        var last = items[limit - 1];
        var next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new ScheduleCursor(last.CreatedAt, last.Id, tenantId, siteId)));
        return new CursorPage<CollectionScheduleView>(items.Take(limit).ToArray(), next);
    }

    /// <inheritdoc />
    public async Task<CollectionScheduleView?> UpdateAsync(UpdateCollectionScheduleCommand command, CancellationToken cancellationToken = default)
    {
        if (command.TenantId == Guid.Empty || command.SiteId == Guid.Empty || command.ScheduleId == Guid.Empty)
            throw Bad("INVALID_SCHEDULE", "租户、站点和计划标识不能为空。");
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await LockActiveSiteAsync(connection, tx, command.TenantId, command.SiteId, cancellationToken)) return null;
        CollectionScheduleView? old;
        await using (var query = Command(connection, tx, """
            SELECT BIN_TO_UUID(id), name, cadence, day_of_week, TIME_FORMAT(local_time, '%H:%i'), time_zone,
                   selection_snapshot, enabled, next_slot_at, missed_slots, version, created_at, updated_at
            FROM collection_schedules WHERE id = UUID_TO_BIN(@id) AND tenant_id = UUID_TO_BIN(@tenant)
              AND site_id = UUID_TO_BIN(@site) FOR UPDATE;
            """))
        {
            query.Parameters.AddWithValue("@id", command.ScheduleId.ToString());
            query.Parameters.AddWithValue("@tenant", command.TenantId.ToString());
            query.Parameters.AddWithValue("@site", command.SiteId.ToString());
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            old = await reader.ReadAsync(cancellationToken) ? ReadView(reader, command.SiteId) : null;
        }
        if (old is null) return null;
        if (command.ExpectedVersion <= 0) throw Bad("INVALID_SCHEDULE_VERSION", "expectedVersion 必须是正整数。");
        if (command.ExpectedVersion != old.Version)
            throw new CollectorStoreException("SCHEDULE_VERSION_CONFLICT", "计划版本已变化，请刷新后重试。", 409);
        // The retired night and App evening plans (12-16-monitoring-three-rounds) are never enabled or edited again: re-enabling one
        // would only have the Worker disable it at its next slot, and renaming one would turn its row into a custom plan.
        if (PromptMonitoringIdentity.IsRetiredSchedule(old.Name))
            throw Bad("INVALID_SCHEDULE", "该系统计划已停用（每天只有一轮监控），不能修改。");
        // App plan (design 4.1): its snapshot holds App targets, which Normalize below refuses. Only its pause switch is editable.
        if (PromptMonitoringIdentity.IsAppSchedule(old.Name))
            return await UpdateAppPlanAsync(connection, tx, command, old, cancellationToken);
        // The web plan (12-21-web-channel-monitoring): the same rule, it follows the main plan, or the App plan without one.
        if (PromptMonitoringIdentity.IsWebSchedule(old.Name))
            return await UpdateWebPlanAsync(connection, tx, command, old, cancellationToken);
        // The name decides which plan is the system-maintained monitoring plan (reconciliation, same-day guard, per-prompt
        // scopes), so a monitoring plan keeps its name and a custom plan cannot take one. Charging does not depend on it.
        var automatic = PromptMonitoringIdentity.IsAutomaticSchedule(old.Name);
        if (automatic && command.Name is not null && command.Name.Trim() != old.Name)
            throw new CollectorStoreException("SCHEDULE_NAME_LOCKED", "每日监控计划由系统维护，不能改名。", 409);
        // D6: the main plan runs at the system round time (admin system settings); re-sending the current time is no change.
        if (automatic && command.LocalTime is not null
            && CollectionScheduleCalendar.ParseLocalTime(command.LocalTime.Trim()).ToString("HH:mm", CultureInfo.InvariantCulture) != old.LocalTime)
            throw Bad(MonitoringRoundTimes.ScheduleTimeLockedCode, "系统监控计划的时刻由后台系统设置决定，不能在这里修改。");
        var cadence = command.Cadence?.Trim().ToLowerInvariant();
        var definition = Normalize(command.Name ?? old.Name, command.Cadence ?? old.Cadence,
            cadence == "daily" ? null : command.DayOfWeek ?? old.DayOfWeek,
            command.LocalTime ?? old.LocalTime, command.TimeZone ?? old.TimeZone,
            command.Selection ?? old.Selection, command.Enabled ?? old.Enabled);
        // A custom plan cannot take a reserved name (the exact App plan name was refused by Normalize above, unchanged).
        // Only a rename is checked, so a plan that already carries such a name can still be paused or edited. As in
        // CreateCoreAsync this is the first pass in C#; MySQL compares the updated row itself before the commit below.
        var renamed = !automatic && command.Name is not null && definition.Name != old.Name;
        if (renamed && PromptMonitoringIdentity.IsReservedScheduleName(definition.Name)) throw NameReserved();
        // Android targets already in the plan are kept, also when a paused plan resumes (as with closed api / app channels,
        // the slot trims them at run time through CollectionChannelRules.Trim); only newly selected ones are refused.
        if (!automatic && command.Selection is not null)
            await ValidateNewAndroidTargetsAsync(connection, tx, definition.Selection.Targets, old.Selection.Targets, cancellationToken);
        // A stale Prompt or Target must not prevent an operator from pausing a plan.
        if (definition.Enabled || command.Selection is not null)
        {
            await EnsureSelectionOwnerAsync(connection, tx, command.TenantId, command.SiteId, definition.Selection, cancellationToken);
            if (!await AreTargetsEnabledAsync(connection, tx, command.TenantId, command.SiteId,
                    definition.Selection.Targets, cancellationToken))
                throw new CollectorStoreException("TARGET_NOT_ENABLED", "所选 Target 不存在、未启用或不属于当前站点。", 404);
        }
        var now = DateTimeOffset.UtcNow;
        var timingChanged = definition.Cadence != old.Cadence || definition.DayOfWeek != old.DayOfWeek
            || definition.LocalTime != old.LocalTime || definition.TimeZone != old.TimeZone;
        var next = !definition.Enabled ? null : !old.Enabled || timingChanged ? Next(definition, now) : old.NextSlotAt;
        await using (var sql = Command(connection, tx, """
            UPDATE collection_schedules SET name=@name, cadence=@cadence, day_of_week=@day,
                local_time=@local, time_zone=@zone, selection_snapshot=@selection, enabled=@enabled,
                next_slot_at=@next, version=version+1, updated_at=@now
            WHERE id=UUID_TO_BIN(@id) AND tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND version=@expected;
            """))
        {
            BindDefinition(sql, definition, next);
            sql.Parameters.AddWithValue("@now", now.UtcDateTime);
            sql.Parameters.AddWithValue("@id", command.ScheduleId.ToString());
            sql.Parameters.AddWithValue("@tenant", command.TenantId.ToString());
            sql.Parameters.AddWithValue("@site", command.SiteId.ToString());
            sql.Parameters.AddWithValue("@expected", command.ExpectedVersion);
            if (await sql.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new CollectorStoreException("SCHEDULE_VERSION_CONFLICT", "计划版本已变化，请刷新后重试。", 409);
        }
        // Leaving without a commit rolls the rename back.
        if (renamed && await HasReservedNameAsync(connection, tx, command.TenantId, command.SiteId, command.ScheduleId, cancellationToken))
            throw NameReserved();
        await tx.CommitAsync(cancellationToken);
        return new CollectionScheduleView(old.Id, old.SiteId, definition.Name, definition.Cadence,
            definition.DayOfWeek, definition.LocalTime, definition.TimeZone, definition.Selection,
            definition.Enabled, next, old.MissedSlots, old.Version + 1, old.CreatedAt, now);
    }

    /// <inheritdoc />
    public async Task<int> MaterializeDueSlotsAsync(DateTimeOffset nowUtc, int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var materialized = 0;
        for (var i = 0; i < limit; i++)
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await GeminiResultSchema.RequireAsync(connection, null, cancellationToken);
            // Coordinate legacy activation before taking any Schedule lock.
            // A later concurrent configuration is re-read atomically below.
            Guid? autoTenant = null, autoSite = null;
            await using (var candidate = Command(connection, null, """
                SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(site_id) FROM collection_schedules
                WHERE enabled=TRUE AND next_slot_at <= @now AND name = @name ORDER BY next_slot_at,id LIMIT 1;
                """))
            {
                candidate.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                candidate.Parameters.AddWithValue("@name", PromptMonitoringIdentity.ScheduleName);
                await using var reader = await candidate.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                { autoTenant = Guid.Parse(reader.GetString(0)); autoSite = Guid.Parse(reader.GetString(1)); }
            }
            if (autoTenant is { } tenant && autoSite is { } site)
            {
                await AutomaticMonitoringSelection.ReconcileAsync(database, tenant, site, cancellationToken);
                // The App plan follows at the same lazy moment (snapshot, pause mirroring, missing plan). Best effort and a
                // no-op for a tenant the App channel is not open for: it must never hold up a main slot.
                if (AppOpen(tenant))
                    try { await AppMonitoringPlan.ReconcileAsync(database, tenant, site, true, false, cancellationToken); }
                    catch (Exception exception) when (exception is CollectorStoreException or DbException) { }
                // The web plan too (12-21-web-channel-monitoring): open to every tenant, never behind the App open check.
                try { await WebMonitoringPlan.ReconcileAsync(database, tenant, site, false, cancellationToken); }
                catch (Exception exception) when (exception is CollectorStoreException or DbException) { }
            }
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            DueSchedule? due;
            await using (var query = Command(connection, tx, """
                SELECT BIN_TO_UUID(id), BIN_TO_UUID(tenant_id), BIN_TO_UUID(site_id), cadence, day_of_week,
                       TIME_FORMAT(local_time, '%H:%i'), time_zone, selection_snapshot, next_slot_at, name
                FROM collection_schedules WHERE enabled=TRUE AND next_slot_at <= @now
                ORDER BY next_slot_at, id LIMIT 1 FOR UPDATE SKIP LOCKED;
                """))
            {
                query.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                await using var reader = await query.ExecuteReaderAsync(cancellationToken);
                due = await reader.ReadAsync(cancellationToken) ? new DueSchedule(
                    Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), reader.GetString(3),
                    reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture), reader.GetString(5), reader.GetString(6),
                    reader.GetString(7), Utc(reader.GetDateTime(8)), reader.GetString(9)) : null;
            }
            if (due is null) return materialized;
            // A retired plan (night / App evening, 12-16-monitoring-three-rounds) that is still enabled and due is disabled and makes no
            // slot. Without this its name, which no longer has a slot kind, would fall into the custom-plan path below. Its slots made
            // before it was retired are untouched and end on their own path (ProcessSlotAsync).
            if (PromptMonitoringIdentity.IsRetiredSchedule(due.Name))
            {
                await using var retire = Command(connection, tx,
                    "UPDATE collection_schedules SET enabled=FALSE, next_slot_at=NULL, version=version+1, updated_at=@now WHERE id=UUID_TO_BIN(@id);");
                retire.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                retire.Parameters.AddWithValue("@id", due.Id.ToString());
                await retire.ExecuteNonQueryAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                logger?.LogInformation("已停用的系统计划到期，已停用且未建时隙。租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleName}", due.TenantId, due.SiteId, due.Name);
                continue;
            }
            // Three states (tenant freeze, design 6.1): an active brand of an active tenant is planned as before; a frozen
            // tenant leaves one skipped slot per due nominal time and the plan stays enabled, so it resumes by itself after the
            // tenant is restored; anything else (archived brand, disabled or deleted tenant) still disables the plan for good.
            var gate = await ReadSiteGateAsync(connection, tx, due.TenantId, due.SiteId, cancellationToken);
            if (gate == SiteGate.Inactive)
            {
                await using var disable = Command(connection, tx,
                    "UPDATE collection_schedules SET enabled=FALSE, next_slot_at=NULL, version=version+1, updated_at=@now WHERE id=UUID_TO_BIN(@id);");
                disable.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                disable.Parameters.AddWithValue("@id", due.Id.ToString());
                await disable.ExecuteNonQueryAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                continue;
            }
            var window = CollectionScheduleCalendar.DueWindow(due.Cadence, due.DayOfWeek,
                CollectionScheduleCalendar.ParseLocalTime(due.LocalTime),
                CollectionScheduleCalendar.ParseTimeZone(due.TimeZone), due.NextSlotAt, nowUtc);
            var slotId = Guid.NewGuid();
            var slotContext = new SlotContext(slotId, due.Id, due.Name, due.TenantId, due.SiteId, window.LocalSlotKey);
            var unmatchedPrompts = 0;
            var slotSelection = due.SelectionJson;
            var planSelection = due.SelectionJson;
            string? skip = null;
            string? slotMessage = null;
            // A frozen tenant's slot is never planned: no selection is computed, the plan snapshot and version stay as they are
            // (slotSelection / planSelection keep the stored snapshot), and only next_slot_at moves on below.
            var frozen = gate == SiteGate.TenantFrozen;
            if (frozen)
            {
                skip = TenantFreeze.Code;
                slotMessage = TenantFreeze.SlotMessage;
            }
            if (!frozen && PromptMonitoringIdentity.SlotKind(due.Name) is { } kind)
            {
                var reference = ReadSelection(due.SelectionJson);
                var targets = await AutomaticMonitoringSelection.Targets(connection, tx, due.TenantId, due.SiteId, false, cancellationToken);
                var prompts = await AutomaticMonitoringSelection.Prompts(connection, tx, due.TenantId, due.SiteId, cancellationToken);
                // Frequency is decided by the slot's original local date (brand time zone), not by the materialization time.
                var slotDate = AutomaticMonitoringSelection.SlotLocalDate(window.LocalSlotKey);
                var exclusion = targets.Any(t => CloroDeviceRules.IsAndroid(t.Value.Device))
                    ? await ModelVisibilityStore.ReadExclusionAsync(connection, tx, cancellationToken) : null;
                var plan = AutomaticMonitoringSelection.PlanSlot(kind, reference, prompts, targets, slotDate, window.LatestDueAt, exclusion);
                unmatchedPrompts = AutomaticMonitoringSelection.UnmatchedCustomCount(prompts, plan.Selected);
                skip = plan.SkipCode;
                slotMessage = plan.ChannelMessage;
                planSelection = JsonSerializer.Serialize(plan.Current, SnapshotJson);
                var selected = plan.Selected;
                // Main slot: prompt × cell pairs already instantly collected on the slot's local day (pending, running or
                // succeeded checks) are removed from this slot's frozen request. Without such pairs the selection object is
                // returned unchanged, so the frozen snapshot stays byte-identical. The plan snapshot (Current) is untouched.
                if (kind == MonitoringSlotKind.Main && skip is null)
                {
                    var collected = await AutomaticMonitoringSelection.CollectedPairsAsync(connection, tx, due.TenantId, due.SiteId,
                        [PromptMonitoringIdentity.InstantRequestedBy(due.SiteId)], slotDate,
                        CollectionScheduleCalendar.ParseTimeZone(due.TimeZone), cancellationToken);
                    if (collected.Count > 0)
                    {
                        var remaining = MonitoringMatrix.Without(selected, collected);
                        if (MonitoringMatrix.CountChecks(remaining) == 0)
                        {
                            skip = AutomaticMonitoringSelection.AlreadyCollectedCode;
                            slotMessage = null;
                        }
                        else selected = remaining;
                    }
                }
                var before = plan.BeforeChannelTrim ?? plan.Selected;
                var removed = SlotRemovalCounts.Between(before, selected);
                if (skip is null && removed != default)
                {
                    // Keep diagnostics alongside the frozen request, outside the selection and run hashes. Workers reading
                    // older snapshots see zero here. A pending skip_message remains reserved for the existing channel note.
                    var snapshot = JsonSerializer.SerializeToNode(selected, SnapshotJson)!;
                    snapshot["removedAtMaterialization"] = JsonSerializer.SerializeToNode(removed, SnapshotJson);
                    slotSelection = snapshot.ToJsonString(SnapshotJson);
                }
                else slotSelection = JsonSerializer.Serialize(selected, SnapshotJson);
            }
            // App plan slot (design 4.1): planned by its own rules and never by the main branch above. A skipped slot is final; a due slot stays pending for ProcessSlotAsync, which never builds an API run for it.
            if (!frozen && PromptMonitoringIdentity.AppSlotKind(due.Name) is { } appKind)
            {
                (slotSelection, skip, unmatchedPrompts) = await AppMonitoringPlan.PlanSlotAsync(connection, tx, due.TenantId, due.SiteId,
                    AppOpen(due.TenantId), due.SelectionJson, window.LocalSlotKey, cancellationToken, appKind);
                slotMessage = skip is null ? null : AppMonitoringPlan.SkipMessage(skip);
            }
            // Web plan slot (12-21-web-channel-monitoring): planned like an App slot over the web targets, for every tenant; its
            // pause follows the main plan (the App plan without one). A due slot stays pending for ProcessSlotAsync's web branch.
            if (!frozen && PromptMonitoringIdentity.IsWebSchedule(due.Name))
            {
                (slotSelection, skip, unmatchedPrompts) = await AppMonitoringPlan.PlanSlotAsync(connection, tx, due.TenantId, due.SiteId,
                    true, due.SelectionJson, window.LocalSlotKey, cancellationToken, MonitoringSlotKind.App, CycleChannel.Web);
                slotMessage = skip is null ? null : AppMonitoringPlan.SkipMessage(skip, CycleChannel.Web);
            }
            await using (var insert = Command(connection, tx, """
                INSERT INTO schedule_slots
                    (id, schedule_id, local_slot_key, selection_snapshot, run_id, missed_slots, created_at, status, skip_code, skip_message)
                VALUES (UUID_TO_BIN(@id), UUID_TO_BIN(@schedule), @key, @selection, NULL, @missed, @now,
                    IF(@skip IS NULL, 'pending', 'skipped'), @skip, @message);
                """))
            {
                insert.Parameters.AddWithValue("@id", slotId.ToString());
                insert.Parameters.AddWithValue("@schedule", due.Id.ToString());
                insert.Parameters.AddWithValue("@key", window.LocalSlotKey);
                insert.Parameters.AddWithValue("@selection", slotSelection);
                insert.Parameters.AddWithValue("@skip", skip);
                insert.Parameters.AddWithValue("@message", slotMessage ?? skip switch
                {
                    null => null,
                    AutomaticMonitoringSelection.NotDueCode => "本时隙没有按采集频率到期的监控目标，未提交，也未预留积分。",
                    AutomaticMonitoringSelection.AlreadyCollectedCode => "本时隙的提问与模型当天已立即采集，未重复提交，也未预留积分。",
                    _ => "自动监控选择为空、超限或启用边界待同步，本时隙未提交。",
                });
                insert.Parameters.AddWithValue("@missed", window.MissedSlots);
                insert.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await using (var update = Command(connection, tx, """
                UPDATE collection_schedules SET next_slot_at=@next, missed_slots=missed_slots+@missed,
                    selection_snapshot=@selection, version=version+@changed, updated_at=@now WHERE id=UUID_TO_BIN(@id);
                """))
            {
                update.Parameters.AddWithValue("@next", window.NextSlotAt.UtcDateTime);
                update.Parameters.AddWithValue("@missed", window.MissedSlots);
                update.Parameters.AddWithValue("@now", nowUtc.UtcDateTime);
                update.Parameters.AddWithValue("@id", due.Id.ToString());
                update.Parameters.AddWithValue("@selection", planSelection);
                update.Parameters.AddWithValue("@changed", JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(planSelection),
                    JsonSerializer.Deserialize<JsonElement>(due.SelectionJson)) ? 0 : 1);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
            if (skip is not null) LogSlot(logger, slotContext, "skipped", skip);
            if (unmatchedPrompts > 0)
                LogSlot(logger, slotContext, "materialized", "PROMPT_SCOPE_NO_MATCH", new(0, unmatchedPrompts, 0));
            materialized++;
        }
        return materialized;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingCollectionSlot>> GetPendingSlotsAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Web plan slots come after every other pending slot (12-21-web-channel-monitoring): a regular web slot waits (returns false,
        // nothing written) while its brand's main or App slot of the round is pending, and the Worker takes the oldest pending slots
        // first. Listed in creation order with the others, enough waiting web slots at the head would fill every batch and keep the
        // very siblings they wait for (and every other tenant's slots) from ever being processed. The order among the other slots is
        // unchanged.
        await using var sql = Command(connection, null, """
            SELECT BIN_TO_UUID(slot.id), BIN_TO_UUID(slot.schedule_id), BIN_TO_UUID(plan.tenant_id),
                   BIN_TO_UUID(plan.site_id), slot.local_slot_key, slot.selection_snapshot, slot.missed_slots, plan.name
            FROM schedule_slots slot JOIN collection_schedules plan ON plan.id=slot.schedule_id
            WHERE slot.status='pending' AND slot.run_id IS NULL ORDER BY plan.name = @web, slot.created_at, slot.id LIMIT @limit;
            """);
        sql.Parameters.AddWithValue("@web", PromptMonitoringIdentity.WebScheduleName);
        sql.Parameters.AddWithValue("@limit", limit);
        var result = new List<PendingCollectionSlot>();
        await using var reader = await sql.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = Guid.Parse(reader.GetString(0));
            var scheduleId = Guid.Parse(reader.GetString(1));
            var tenantId = Guid.Parse(reader.GetString(2));
            var siteId = Guid.Parse(reader.GetString(3));
            var localKey = reader.GetString(4);
            CollectionScheduleSelection selection;
            var snapshot = reader.GetString(5);
            try
            {
                selection = ReadSelection(snapshot);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                logger?.LogWarning("Skipping unreadable pending slot {SlotId}, schedule {ScheduleId} {ScheduleName}, tenant {TenantId}, site {SiteId}, local slot {LocalSlotKey}: {ReasonCode}.",
                    id, scheduleId, reader.GetString(7), tenantId, siteId, localKey, "INVALID_SLOT_SNAPSHOT");
                continue;
            }
            result.Add(new PendingCollectionSlot(id, scheduleId, tenantId, siteId, localKey, selection,
                Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture)));
        }
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> ProcessSlotAsync(PendingCollectionSlot slot, ICloroVisibilityStore runs, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Acquire Site before Schedule so ordered activation reconciliation cannot deadlock
        // with slot execution. Archived sites still need reconciliation of a committed Run.
        await using (var siteLock = Command(connection, tx, """
            SELECT s.id FROM sites s JOIN collection_schedules p ON p.site_id=s.id
            WHERE p.id=UUID_TO_BIN(@schedule) AND s.tenant_id=p.tenant_id FOR SHARE OF s;
            """))
        {
            siteLock.Parameters.AddWithValue("@schedule", slot.ScheduleId.ToString());
            await siteLock.ExecuteScalarAsync(cancellationToken);
        }
        Guid scheduleId;
        string keyPart;
        CollectionScheduleSelection selection;
        string? plannedChannelMessage;
        SlotRemovalCounts materializedRemoval;
        bool requeueCancelled;
        await using (var lockSlot = Command(connection, tx, """
            SELECT BIN_TO_UUID(schedule_id), local_slot_key, selection_snapshot, skip_message,
                   JSON_EXTRACT(selection_snapshot, '$.removedAtMaterialization'),
                   JSON_EXTRACT(selection_snapshot, '$.backfill.requeueCancelled')
            FROM schedule_slots WHERE id=UUID_TO_BIN(@slot) AND status='pending' AND run_id IS NULL
            FOR UPDATE SKIP LOCKED;
            """))
        {
            lockSlot.Parameters.AddWithValue("@slot", slot.Id.ToString());
            await using var reader = await lockSlot.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return false;
            scheduleId = Guid.Parse(reader.GetString(0));
            keyPart = reader.GetString(1);
            selection = ReadSelection(reader.GetString(2));
            // A pending main/night slot can carry the channel note from freezing its Android-free selection.
            plannedChannelMessage = reader.IsDBNull(3) ? null : reader.GetString(3);
            materializedRemoval = reader.IsDBNull(4) ? default : JsonSerializer.Deserialize<SlotRemovalCounts>(reader.GetString(4), SnapshotJson);
            // App backfill slot marker (AppMonitoringPlan.InsertBackfillSlotAsync); only the JSON literal true turns it on.
            requeueCancelled = !reader.IsDBNull(5) && string.Equals(reader.GetString(5), "true", StringComparison.Ordinal);
        }
        Guid tenantId;
        Guid siteId;
        string scheduleName;
        string timeZone;
        bool enabled;
        await using (var lockSchedule = Command(connection, tx, """
            SELECT BIN_TO_UUID(tenant_id), BIN_TO_UUID(site_id), name, time_zone, enabled
            FROM collection_schedules WHERE id=UUID_TO_BIN(@schedule) FOR SHARE;
            """))
        {
            lockSchedule.Parameters.AddWithValue("@schedule", scheduleId.ToString());
            await using var reader = await lockSchedule.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("计划时隙失去计划。");
            tenantId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            scheduleName = reader.GetString(2);
            timeZone = reader.GetString(3);
            enabled = reader.GetBoolean(4);
        }
        var context = new SlotContext(slot.Id, scheduleId, scheduleName, tenantId, siteId, keyPart);
        async Task FinishAsync(string status, Guid? runId, string? code, string? message,
            SlotRemovalCounts removed = default, string? providers = null)
        {
            if (status == "completed")
            {
                if (materializedRemoval != default)
                {
                    removed = new(removed.Targets + materializedRemoval.Targets, removed.Prompts + materializedRemoval.Prompts,
                        removed.Checks + materializedRemoval.Checks);
                    code ??= "MONITORING_PAIRS_SKIPPED";
                    message ??= "冻结时已剔除当天采集过的组合。";
                }
                if (code is not null) message = removed.AppendTo(message);
            }
            await FinishSlotAsync(connection, tx, slot.Id, status, runId, cancellationToken, code, message);
            await tx.CommitAsync(cancellationToken);
            if (code is not null) LogSlot(logger, context, status, code, removed, providers);
        }

        // App plan slot (design 4.1 / 4.2 / 4.4), or a slot of the retired App evening plan made before it was disabled (it ends on
        // this same path): it never reaches SlotRunCommand, CreateRunAsync or Normalize below — no API run, no provider task, no
        // reservation. The cycle run (checks + consumer_app collector tasks) is created in this transaction, so the run and the
        // completed slot commit together.
        if (PromptMonitoringIdentity.IsAppChannelPlan(scheduleName))
        {
            // Two App slots of one brand (a regular slot of either App plan and an instant slot) both read which prompt × platform
            // pairs are already covered; one brand-level App lock, shared by both App plans, keeps them from expanding
            // concurrently and queueing a pair twice. It is not the prompt-monitor lock, so a large App expansion never makes
            // Ensure or the API instant collection busy.
            var appLock = AppCycleLockName(siteId);
            if (!await TryAcquireNamedLockAsync(connection, tx, appLock, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return false;
            }
            bool created;
            try
            {
                // Tenant freeze (design 6.3): the App cycle run is created in this transaction and never goes through
                // CloroVisibilityStore.CreateRunAsync, so the tenant is read here. A shared lock is enough: the freeze takes the
                // row exclusively, so either it committed first and this slot is skipped, or it waits for this slot. It is the
                // last row lock of the slot transaction, where inserting the run already takes the tenant row through its foreign key.
                if (await IsTenantFrozenForSlotAsync(connection, tx, tenantId, cancellationToken))
                {
                    await FinishAsync("skipped", null, TenantFreeze.Code, TenantFreeze.SlotMessage);
                    created = false;
                }
                else
                {
                    var cycleSlot = new AppCollectionStore.CycleSlot(tenantId, siteId, scheduleId, keyPart, timeZone, selection,
                        requeueCancelled && PromptMonitoringIdentity.IsAppSchedule(scheduleName) && AppCycleRules.IsInstantSlotKey(keyPart));
                    // The main round (12-14-monitoring-round-1201; its time is the setting of 12-16-monitoring-round-time-api): the App
                    // plan's regular slot and the main plan's slot of the same local date run only when the balance covers both. A main slot already skipped for credits skips
                    // this one too; a main slot not yet run adds its estimate to what this slot must find available.
                    var round = PromptMonitoringIdentity.IsAppSchedule(scheduleName) && AppCollectionStore.ReservesUpfront(cycleSlot)
                        ? await RoundSiblingAsync(connection, tx, tenantId, siteId, PromptMonitoringIdentity.ScheduleName, keyPart, cancellationToken)
                        : null;
                    if (round is { CreditSkipped: true })
                    {
                        await FinishAsync("skipped", null, AppCollectionStore.CreditInsufficientCode, RoundSkippedMessage("每日监控", "App", keyPart));
                        created = false;
                    }
                    else
                    {
                        if (round is { Pending: true })
                            cycleSlot = cycleSlot with { SiblingCredits = await MainSlotCreditsAsync(connection, tx, tenantId, siteId, round, cancellationToken) };
                        var cycle = await AppCollectionStore.CreateCycleRunAsync(connection, tx, cycleSlot, AppOpen(tenantId),
                            enabled && await IsSiteActiveForSlotAsync(connection, tx, siteId, cancellationToken), cancellationToken);
                        await FinishAsync(cycle.RunId is null ? "skipped" : "completed", cycle.RunId, cycle.SkipCode, cycle.SkipMessage, cycle.Removed);
                        created = cycle.RunId is not null;
                    }
                }
            }
            finally
            {
                await ReleaseNamedLockAsync(connection, tx, appLock);
            }
            // Changes saved while this slot was pending (or its regular slot was due) were not given an instant slot; look again
            // now that it is done (11-27-app-first-cycle-now). Best effort: the next lazy reconcile repeats it.
            if (AppOpen(tenantId))
                try { await AppMonitoringPlan.ReconcileAsync(database, tenantId, siteId, true, false, cancellationToken); }
                catch (Exception exception) when (exception is CollectorStoreException or DbException) { }
            return created;
        }
        // Web plan slot (12-21-web-channel-monitoring): the same path as an App slot, for the web channel (ProcessWebSlotAsync).
        if (PromptMonitoringIdentity.IsWebSchedule(scheduleName))
        {
            var webSlot = new AppCollectionStore.CycleSlot(tenantId, siteId, scheduleId, keyPart, timeZone, selection,
                requeueCancelled && AppCycleRules.IsInstantSlotKey(keyPart), Channel: CycleChannel.Web);
            return await ProcessWebSlotAsync(connection, tx, webSlot, enabled, FinishAsync, cancellationToken);
        }
        // The main plan, and a slot of the retired night plan made before it was disabled (same lock and per-prompt scopes as before).
        var automatic = PromptMonitoringIdentity.IsMonitoringRunPlan(scheduleName);
        var monitoringLock = automatic
            ? await TryAcquireMonitoringLockAsync(connection, tx, siteId, cancellationToken)
            : false;
        if (automatic && !monitoringLock)
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }
        var command = SlotRunCommand(tenantId, siteId, scheduleId, scheduleName, keyPart, selection);
        try
        {
            // 057 / 060: models disabled system-wide and closed collection channels, read in this transaction without the process
            // cache (plain consistent reads: no lock, so the site → slot → schedule lock order is unchanged). Every reservation
            // below follows this read. The tenant's plan is folded in (a 体验版 tenant's foreign models leave like disabled ones).
            var exclusion = await ModelVisibilityStore.ReadTenantExclusionAsync(connection, tx, tenantId, cancellationToken);
            // A committed Run is linked even if the plan, site, or tenant was disabled after a crash.
            var existing = await FindSlotRunAsync(runs, command, selection,
                () => ReadRunTargetKeysAsync(connection, tx, tenantId, command.IdempotencyKey, cancellationToken), cancellationToken);
            if (existing is { } recovered)
            {
                var removed = SlotRemovalCounts.Between(selection, recovered.Selection);
                var providers = DroppedProviders(selection, recovered.Selection);
                var code = plannedChannelMessage is null ? null : CollectionChannelRules.TargetsSkippedCode;
                var message = plannedChannelMessage;
                if (removed.Targets > 0)
                {
                    code ??= "RECOVERED_TARGETS_SKIPPED";
                    message += $"按已提交的运行恢复，未采集目标所属 Provider：{providers}。";
                }
                await FinishAsync("completed", recovered.RunId, code, message, removed, providers);
                return true;
            }
            var activeTargets = CollectionChannelRules.WithoutExcluded(selection, exclusion.CloroAndroidOnly).Targets;
            if (!enabled || !await IsSiteActiveForSlotAsync(connection, tx, siteId, cancellationToken)
                || activeTargets.Count > 0 && !await AreTargetsEnabledAsync(connection, tx, tenantId, siteId, activeTargets, cancellationToken))
            {
                await FinishAsync("skipped", null,
                    "SCHEDULE_DISABLED", "监控计划、品牌或目标已停用。");
                return false;
            }
            // The first prompt-monitoring run is charged for the local day in
            // which the plan is created. If the regular main slot for that
            // same local day was materialized before or after the first run,
            // consume the slot without creating a second billable Run.
            // Main plan only: a leftover slot of the retired night plan is never an
            // initial run, and a night run does not count here
            // (HasMonitoringRunForLocalSlotAsync only looks at the initial run and
            // this main plan's own runs).
            if (scheduleName == PromptMonitoringIdentity.ScheduleName
                && await HasMonitoringRunForLocalSlotAsync(connection, tx, tenantId, siteId, scheduleId,
                    keyPart, timeZone, cancellationToken))
            {
                await FinishAsync("skipped", null,
                    "INITIAL_RUN_ALREADY_EXECUTED", "本地日期已执行首轮监控，本时隙不重复执行。");
                return false;
            }
            // 057 / 060: targets of models disabled system-wide, then targets of closed channels (including Cloro Android), leave the frozen selection first, before the provider availability
            // check below, so an excluded target whose connection is off never skips the whole slot as TARGET_UNAVAILABLE. The
            // rest runs normally (completed with the MODEL_TARGETS_SKIPPED / CHANNEL_TARGETS_SKIPPED note); nothing left skips as
            // MONITORING_SELECTION_EMPTY.
            var visibility = CollectionChannelRules.Trim(selection, exclusion);
            if (visibility.SkipCode is { } emptyCode)
            {
                await FinishAsync("skipped", null, emptyCode, visibility.SkipMessage);
                return false;
            }
            // Pre-flight before CreateRunAsync so nothing unavailable reserves user credits: an exhausted Cloro pool drops only the
            // Cloro targets (the slot is skipped only when nothing else is left); an unconfigured settings-backed provider
            // (Doubao, DeepSeek, Packy) likewise drops only its own targets.
            var preflight = await PreflightAsync(visibility.Selection, keyPool, providerSettings, cancellationToken);
            if (preflight.Skip is { } unavailable)
            {
                await FinishAsync("skipped", null, unavailable.Code, unavailable.Message, SlotRemovalCounts.Between(selection, preflight.Selection), preflight.Providers);
                return false;
            }
            if (!ReferenceEquals(preflight.Selection, selection))
                command = SlotRunCommand(tenantId, siteId, scheduleId, scheduleName, keyPart, preflight.Selection);
            // The main round (12-14-monitoring-round-1201): the main slot and the App plan's regular slot of the same
            // local date run only when the balance covers both. An App slot already skipped for credits skips this one too; an App
            // slot not yet run adds its estimate. The balance is a plain read: CreateRunAsync below locks the account and reserves
            // this channel's own credits (still 402 → skipped when they are short by then).
            if (scheduleName == PromptMonitoringIdentity.ScheduleName && AppOpen(tenantId)
                && await RoundSiblingAsync(connection, tx, tenantId, siteId, PromptMonitoringIdentity.AppScheduleName, keyPart,
                    cancellationToken) is { } appRound)
            {
                if (appRound.CreditSkipped)
                {
                    await FinishAsync("skipped", null, AppCollectionStore.CreditInsufficientCode, RoundSkippedMessage("App 采集", "每日监控", keyPart));
                    return false;
                }
                var appCredits = appRound is { Pending: true, Enabled: true }
                    ? await AppCollectionStore.CycleCreditsAsync(connection, tx, new AppCollectionStore.CycleSlot(tenantId, siteId,
                        appRound.ScheduleId, appRound.Key, appRound.TimeZone, ReadSelection(appRound.SelectionJson)), cancellationToken)
                    : 0m;
                var own = PromptMonitoringPricing.Estimate(MonitoringMatrix.CountChecks(preflight.Selection));
                if (appCredits > 0 && await AvailableCreditsAsync(connection, tx, tenantId, cancellationToken) is var available
                    && available < own + appCredits)
                {
                    await FinishAsync("skipped", null, AppCollectionStore.CreditInsufficientCode, string.Create(CultureInfo.InvariantCulture,
                        $"本轮（每日监控 + App）预计需要 {own + appCredits:0.###} 积分（每日监控 {own:0.###}、App {appCredits:0.###}），当前可用 {available:0.###} 积分，两个渠道本轮都不执行，也未预留积分。"));
                    return false;
                }
            }
            // The slot lock serializes workers; Run creation is separately tenant-idempotent.
            // If either transaction is interrupted, the pending slot retries its frozen request (FindSlotRunAsync accepts the
            // Run using its persisted target keys).
            var run = await runs.CreateRunAsync(command, cancellationToken);
            // A completed slot keeps a note code when disabled models, closed channels or Cloro targets were dropped; only 'skipped'
            // slots are read as skips.
            var note = SlotNote(visibility, preflight.Note, plannedChannelMessage);
            await FinishAsync("completed", run.RunId, note?.Code, note?.Message,
                SlotRemovalCounts.Between(selection, preflight.Selection), DroppedProviders(selection, preflight.Selection));
            return true;
        }
        catch (CollectorStoreException exception) when (exception.StatusCode is 400 or 402 or 404 or 409
            || exception.Code == TenantFreeze.Code)
        {
            // The recorded skip is terminal. Returning normally lets the worker clear any earlier retry state.
            // A frozen tenant (403 from CreateRunAsync, which reserved nothing) keeps the slot wording, not the write-rejection one.
            await FinishAsync("skipped", null, exception.Code,
                exception.Code == TenantFreeze.Code ? TenantFreeze.SlotMessage : exception.Message);
            return false;
        }
        finally
        {
            if (monitoringLock) await ReleaseMonitoringLockAsync(connection, tx, siteId);
        }
    }

    /// <summary>
    /// A web plan slot (12-21-web-channel-monitoring, design §4 / §5). One brand-level web lock (<c>web-cycle:{site}</c>, not the App
    /// lock: App and web expansions of a brand never wait for each other) keeps two web slots of a brand from covering the same pair
    /// twice. Tenant freeze as for App: skipped as TENANT_FROZEN, the plan stays enabled. Credits (C1): every web slot reserves its whole
    /// run in <see cref="AppCollectionStore.CreateCycleRunAsync"/>; the balance is judged for the web slot alone, but it yields to the
    /// same round: what the brand's main plan and App plan slots of the same local date have not reserved yet is left to them
    /// (<see cref="WebYieldCreditsAsync"/>). The main + App joint judgement does not look at the web channel.
    /// A regular web slot also waits for them (review #4b): while the brand's main plan or App plan is due for this round and its
    /// regular slot has not run yet (<see cref="RoundSiblingsOutstandingAsync"/>), the transaction is rolled back and false returned,
    /// so the slot is tried again at the next Worker pass. Instant and backfill web slots never wait.
    /// After the slot, the web plan is reconciled again (best effort), like the App plan.
    /// </summary>
    private async Task<bool> ProcessWebSlotAsync(MySqlConnection connection, MySqlTransaction tx, AppCollectionStore.CycleSlot slot,
        bool enabled, Func<string, Guid?, string?, string?, SlotRemovalCounts, string?, Task> finish, CancellationToken ct)
    {
        var (tenantId, siteId) = (slot.TenantId, slot.SiteId);
        var webLock = CycleChannel.Web.CycleLockName(siteId);
        if (!await TryAcquireNamedLockAsync(connection, tx, webLock, ct))
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        bool created;
        try
        {
            if (await IsTenantFrozenForSlotAsync(connection, tx, tenantId, ct))
            {
                await finish("skipped", null, TenantFreeze.Code, TenantFreeze.SlotMessage, default, null);
                created = false;
            }
            else if (!AppCycleRules.IsInstantSlotKey(slot.LocalSlotKey) && await RoundSiblingsOutstandingAsync(connection, tx, slot, ct))
            {
                // Nothing was written; the slot row lock goes with the rollback and the named lock in finally.
                await tx.RollbackAsync(ct);
                return false;
            }
            else
            {
                var yielded = await WebYieldCreditsAsync(connection, tx, slot, ct);
                var cycle = await AppCollectionStore.CreateCycleRunAsync(connection, tx, slot with { SiblingCredits = yielded }, true,
                    enabled && await IsSiteActiveForSlotAsync(connection, tx, siteId, ct), ct);
                await finish(cycle.RunId is null ? "skipped" : "completed", cycle.RunId, cycle.SkipCode, cycle.SkipMessage, cycle.Removed, null);
                created = cycle.RunId is not null;
            }
        }
        finally
        {
            await ReleaseNamedLockAsync(connection, tx, webLock);
        }
        try { await WebMonitoringPlan.ReconcileAsync(database, tenantId, siteId, false, ct); }
        catch (Exception exception) when (exception is CollectorStoreException or DbException) { }
        return created;
    }

    /// <summary>
    /// Whether a regular web slot must wait for its round (review #4b): the brand's main plan or App plan is enabled and due at or
    /// before the web slot's nominal time (not materialized yet), or has a pending regular slot (13-character key) on the same local
    /// date that has not run. Plain reads.
    /// </summary>
    private static async Task<bool> RoundSiblingsOutstandingAsync(MySqlConnection connection, MySqlTransaction tx,
        AppCollectionStore.CycleSlot slot, CancellationToken ct)
    {
        await using var query = Command(connection, tx, """
            SELECT EXISTS (SELECT 1 FROM collection_schedules plan
                           WHERE plan.tenant_id = UUID_TO_BIN(@tenant) AND plan.site_id = UUID_TO_BIN(@site) AND plan.name IN (@main, @app)
                             AND plan.enabled = TRUE AND plan.next_slot_at <= @nominal)
                OR EXISTS (SELECT 1 FROM collection_schedules plan JOIN schedule_slots slot ON slot.schedule_id = plan.id
                           WHERE plan.tenant_id = UUID_TO_BIN(@tenant) AND plan.site_id = UUID_TO_BIN(@site) AND plan.name IN (@main, @app)
                             AND slot.status = 'pending' AND slot.run_id IS NULL
                             AND slot.local_slot_key LIKE @prefix AND CHAR_LENGTH(slot.local_slot_key) = 13);
            """);
        query.Parameters.AddWithValue("@tenant", slot.TenantId.ToString());
        query.Parameters.AddWithValue("@site", slot.SiteId.ToString());
        query.Parameters.AddWithValue("@main", PromptMonitoringIdentity.ScheduleName);
        query.Parameters.AddWithValue("@app", PromptMonitoringIdentity.AppScheduleName);
        query.Parameters.AddWithValue("@nominal", AppCycleRules.NominalUtc(slot.LocalSlotKey,
            CollectionScheduleCalendar.ParseTimeZone(slot.TimeZone)).UtcDateTime);
        query.Parameters.AddWithValue("@prefix", RegularKeyPrefix(slot.LocalSlotKey));
        return Convert.ToInt32(await query.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>
    /// What a web slot leaves to the same round (design §5): the estimate of the brand's main plan slot and App plan regular slot of the
    /// same local date that have not run yet (<see cref="RoundSiblingAsync"/>, <see cref="MainSlotCreditsAsync"/>,
    /// <see cref="AppCollectionStore.CycleCreditsAsync"/>). A sibling that already ran has reserved its own credits (0 here). Read only.
    /// </summary>
    private async Task<decimal> WebYieldCreditsAsync(MySqlConnection connection, MySqlTransaction tx, AppCollectionStore.CycleSlot slot,
        CancellationToken ct)
    {
        var yielded = 0m;
        if (await RoundSiblingAsync(connection, tx, slot.TenantId, slot.SiteId, PromptMonitoringIdentity.ScheduleName, slot.LocalSlotKey, ct)
                is { Pending: true } main)
            yielded += await MainSlotCreditsAsync(connection, tx, slot.TenantId, slot.SiteId, main, ct);
        if (AppOpen(slot.TenantId)
            && await RoundSiblingAsync(connection, tx, slot.TenantId, slot.SiteId, PromptMonitoringIdentity.AppScheduleName, slot.LocalSlotKey, ct)
                is { Pending: true, Enabled: true } app)
            yielded += await AppCollectionStore.CycleCreditsAsync(connection, tx, new AppCollectionStore.CycleSlot(slot.TenantId, slot.SiteId,
                app.ScheduleId, app.Key, app.TimeZone, ReadSelection(app.SelectionJson)), ct);
        return yielded;
    }

    /// <summary>
    /// The other channel's slot of a main round (12-14-monitoring-round-1201): the same brand's <paramref name="planName"/> regular
    /// slot (13-character key) on the local date of <paramref name="localSlotKey"/>, whatever round time it was made at — a plan has
    /// at most one regular slot per local date, also across a change of the round times (12-16-monitoring-round-time-api).
    /// <see cref="Pending"/>: it has not run yet; <see cref="CreditSkipped"/>: it was skipped as CREDIT_INSUFFICIENT.
    /// </summary>
    private sealed record RoundSibling(Guid ScheduleId, string Key, string TimeZone, bool Enabled, bool Pending, bool CreditSkipped,
        string SelectionJson);

    // Plain read (no lock): the sibling's own transaction decides what it does; this slot only needs its committed state.
    private static async Task<RoundSibling?> RoundSiblingAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenantId,
        Guid siteId, string planName, string localSlotKey, CancellationToken ct)
    {
        await using var query = Command(connection, tx, """
            SELECT BIN_TO_UUID(plan.id), plan.time_zone, plan.enabled, slot.status, slot.skip_code, slot.run_id IS NULL, slot.selection_snapshot,
                   slot.local_slot_key
            FROM collection_schedules plan JOIN schedule_slots slot ON slot.schedule_id = plan.id
            WHERE plan.tenant_id = UUID_TO_BIN(@tenant) AND plan.site_id = UUID_TO_BIN(@site) AND plan.name = @name
              AND slot.local_slot_key LIKE @prefix AND CHAR_LENGTH(slot.local_slot_key) = 13
            ORDER BY slot.created_at DESC, slot.id DESC LIMIT 1;
            """);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@name", planName);
        query.Parameters.AddWithValue("@prefix", RegularKeyPrefix(localSlotKey));
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var status = reader.GetString(3);
        return new(Guid.Parse(reader.GetString(0)), reader.GetString(7), reader.GetString(1), reader.GetBoolean(2),
            status == "pending" && reader.GetBoolean(5),
            status == "skipped" && !reader.IsDBNull(4) && reader.GetString(4) == AppCollectionStore.CreditInsufficientCode,
            reader.GetString(6));
    }

    /// <summary>The LIKE pattern of the regular slot keys on the local date of <paramref name="localSlotKey"/> (<c>yyyyMMddT%</c>).</summary>
    internal static string RegularKeyPrefix(string localSlotKey) => $"{localSlotKey[..8]}T%";

    // The round's time is the slot key's own time (HH:mm), i.e. the round time the plans were aligned to when the slot was made.
    private static string RoundSkippedMessage(string sibling, string self, string localSlotKey)
        => $"同一轮（{AppCycleRules.SlotLocal(localSlotKey):HH:mm}）的{sibling}因积分不足未执行，{self}本轮也不执行，未预留积分。";

    private static async Task<decimal> AvailableCreditsAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenantId, CancellationToken ct)
    {
        await using var query = Command(connection, tx, "SELECT available_credits FROM credit_accounts WHERE tenant_id = UUID_TO_BIN(@tenant);");
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        return await query.ExecuteScalarAsync(ct) is { } value and not DBNull ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : 0m;
    }

    /// <summary>
    /// The credits a pending main-plan slot would reserve if it ran now (the App plan's regular slot of the same main round checks
    /// the balance against both). Same trimming as <see cref="ProcessSlotAsync"/> on that slot: 0 when the plan is paused or the
    /// local day already had its first run; models disabled system-wide and closed channels (057 / 060) and unavailable providers
    /// (Cloro key pool, unconfigured domestic providers) leave first; the rest costs checks × 10.
    /// </summary>
    private async Task<decimal> MainSlotCreditsAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenantId, Guid siteId,
        RoundSibling main, CancellationToken ct)
    {
        if (!main.Enabled || await HasMonitoringRunForLocalSlotAsync(connection, tx, tenantId, siteId, main.ScheduleId, main.Key,
                main.TimeZone, ct))
            return 0;
        var visibility = CollectionChannelRules.Trim(ReadSelection(main.SelectionJson),
            await ModelVisibilityStore.ReadTenantExclusionAsync(connection, tx, tenantId, ct));
        if (visibility.SkipCode is not null) return 0;
        var preflight = await PreflightAsync(visibility.Selection, keyPool, providerSettings, ct);
        return preflight.Skip is not null ? 0 : PromptMonitoringPricing.Estimate(MonitoringMatrix.CountChecks(preflight.Selection));
    }

    // The App plan is maintained by AppMonitoringPlan; through this API only its enabled flag can change, and only for a
    // brand without a main plan (with one, pause is the main plan's switch and the App plan follows it at the next reconcile).
    private static async Task<CollectionScheduleView> UpdateAppPlanAsync(MySqlConnection connection, MySqlTransaction tx,
        UpdateCollectionScheduleCommand command, CollectionScheduleView old, CancellationToken ct)
    {
        if (command.Name is not null || command.Cadence is not null || command.DayOfWeek is not null || command.LocalTime is not null
            || command.TimeZone is not null || command.Selection is not null)
            throw Bad("INVALID_SCHEDULE", "App 采集计划由系统维护，只能修改启用状态（enabled）。");
        var enabled = command.Enabled ?? old.Enabled;
        if (enabled != old.Enabled && await MainPlanSelectionAsync(connection, tx, command.TenantId, command.SiteId, ct) is not null)
            throw new CollectorStoreException("APP_SCHEDULE_FOLLOWS_MAIN", "品牌已有每日监控计划，App 采集计划的启停跟随每日监控计划，请暂停或恢复每日监控计划。", 409);
        var now = DateTimeOffset.UtcNow;
        var next = !enabled ? null : !old.Enabled
            ? CollectionScheduleCalendar.NextAfter(old.Cadence, old.DayOfWeek, CollectionScheduleCalendar.ParseLocalTime(old.LocalTime),
                CollectionScheduleCalendar.ParseTimeZone(old.TimeZone), now)
            : old.NextSlotAt;
        await using (var sql = Command(connection, tx, """
            UPDATE collection_schedules SET enabled=@enabled, next_slot_at=@next, version=version+1, updated_at=@now
            WHERE id=UUID_TO_BIN(@id) AND tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND version=@expected;
            """))
        {
            sql.Parameters.AddWithValue("@enabled", enabled);
            sql.Parameters.AddWithValue("@next", next is null ? DBNull.Value : next.Value.UtcDateTime);
            sql.Parameters.AddWithValue("@now", now.UtcDateTime);
            sql.Parameters.AddWithValue("@id", command.ScheduleId.ToString());
            sql.Parameters.AddWithValue("@tenant", command.TenantId.ToString());
            sql.Parameters.AddWithValue("@site", command.SiteId.ToString());
            sql.Parameters.AddWithValue("@expected", command.ExpectedVersion);
            if (await sql.ExecuteNonQueryAsync(ct) != 1)
                throw new CollectorStoreException("SCHEDULE_VERSION_CONFLICT", "计划版本已变化，请刷新后重试。", 409);
        }
        // Without a main plan the web plan follows the App plan (12-21-web-channel-monitoring, review #7): same transaction, lock order
        // site → App plan → web plan (the web reconcile takes site → web plan).
        if (enabled != old.Enabled) await MirrorWebPlanAsync(connection, tx, command.TenantId, command.SiteId, enabled, now, ct);
        await tx.CommitAsync(ct);
        return old with { Enabled = enabled, NextSlotAt = next, Version = old.Version + 1, UpdatedAt = now };
    }

    /// <summary>
    /// The web plan is maintained by AppMonitoringPlan (web channel); through this API only its enabled flag can change, and only for a
    /// brand without a main plan and without an App plan (with one of them, pause is that plan's switch and the web plan follows it).
    /// </summary>
    private static async Task<CollectionScheduleView> UpdateWebPlanAsync(MySqlConnection connection, MySqlTransaction tx,
        UpdateCollectionScheduleCommand command, CollectionScheduleView old, CancellationToken ct)
    {
        if (command.Name is not null || command.Cadence is not null || command.DayOfWeek is not null || command.LocalTime is not null
            || command.TimeZone is not null || command.Selection is not null)
            throw Bad("INVALID_SCHEDULE", "网页端采集计划由系统维护，只能修改启用状态（enabled）。");
        var enabled = command.Enabled ?? old.Enabled;
        if (enabled != old.Enabled && (await MainPlanSelectionAsync(connection, tx, command.TenantId, command.SiteId, ct) is not null
                || await PlanEnabledAsync(connection, tx, command.TenantId, command.SiteId, PromptMonitoringIdentity.AppScheduleName, ct) is not null))
            throw new CollectorStoreException("WEB_SCHEDULE_FOLLOWS_MAIN", "品牌已有每日监控计划或 App 采集计划，网页端采集计划的启停跟随它们，请暂停或恢复每日监控计划（或 App 采集计划）。", 409);
        var now = DateTimeOffset.UtcNow;
        var next = !enabled ? null : !old.Enabled
            ? CollectionScheduleCalendar.NextAfter(old.Cadence, old.DayOfWeek, CollectionScheduleCalendar.ParseLocalTime(old.LocalTime),
                CollectionScheduleCalendar.ParseTimeZone(old.TimeZone), now)
            : old.NextSlotAt;
        await using (var sql = Command(connection, tx, """
            UPDATE collection_schedules SET enabled=@enabled, next_slot_at=@next, version=version+1, updated_at=@now
            WHERE id=UUID_TO_BIN(@id) AND tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND version=@expected;
            """))
        {
            sql.Parameters.AddWithValue("@enabled", enabled);
            sql.Parameters.AddWithValue("@next", next is null ? DBNull.Value : next.Value.UtcDateTime);
            sql.Parameters.AddWithValue("@now", now.UtcDateTime);
            sql.Parameters.AddWithValue("@id", command.ScheduleId.ToString());
            sql.Parameters.AddWithValue("@tenant", command.TenantId.ToString());
            sql.Parameters.AddWithValue("@site", command.SiteId.ToString());
            sql.Parameters.AddWithValue("@expected", command.ExpectedVersion);
            if (await sql.ExecuteNonQueryAsync(ct) != 1)
                throw new CollectorStoreException("SCHEDULE_VERSION_CONFLICT", "计划版本已变化，请刷新后重试。", 409);
        }
        await tx.CommitAsync(ct);
        return old with { Enabled = enabled, NextSlotAt = next, Version = old.Version + 1, UpdatedAt = now };
    }

    // The enabled flag of the brand's plan with this name; null without one. Plain read.
    private static async Task<bool?> PlanEnabledAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenantId, Guid siteId,
        string name, CancellationToken ct)
    {
        await using var query = Command(connection, tx, """
            SELECT enabled FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name ORDER BY created_at, id LIMIT 1;
            """);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@name", name);
        return await query.ExecuteScalarAsync(ct) is { } value and not DBNull ? Convert.ToBoolean(value, CultureInfo.InvariantCulture) : null;
    }

    // Pauses or resumes the brand's web plan with its lead plan (same next-slot rule as a schedule update: none while paused, the
    // next slot at the row's own time when resumed). Nothing without a web plan, or when it already has that flag.
    private static async Task MirrorWebPlanAsync(MySqlConnection connection, MySqlTransaction tx, Guid tenantId, Guid siteId, bool enabled,
        DateTimeOffset now, CancellationToken ct)
    {
        string id, zone, localTime;
        await using (var query = Command(connection, tx, """
            SELECT BIN_TO_UUID(id), time_zone, TIME_FORMAT(local_time, '%H:%i') FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name AND enabled<>@enabled
            ORDER BY created_at, id LIMIT 1 FOR UPDATE;
            """))
        {
            query.Parameters.AddWithValue("@tenant", tenantId.ToString());
            query.Parameters.AddWithValue("@site", siteId.ToString());
            query.Parameters.AddWithValue("@name", PromptMonitoringIdentity.WebScheduleName);
            query.Parameters.AddWithValue("@enabled", enabled);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return;
            (id, zone, localTime) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
        await using var update = Command(connection, tx, """
            UPDATE collection_schedules SET enabled=@enabled, next_slot_at=@next, version=version+1, updated_at=@now WHERE id=UUID_TO_BIN(@id);
            """);
        update.Parameters.AddWithValue("@enabled", enabled);
        update.Parameters.AddWithValue("@next", enabled
            ? CollectionScheduleCalendar.NextAfter("daily", null, CollectionScheduleCalendar.ParseLocalTime(localTime),
                CollectionScheduleCalendar.ParseTimeZone(zone), now).UtcDateTime
            : DBNull.Value);
        update.Parameters.AddWithValue("@now", now.UtcDateTime);
        update.Parameters.AddWithValue("@id", id);
        await update.ExecuteNonQueryAsync(ct);
    }

    // The frozen slot request. Every plan's slot run reserves credits: charging never depends on the plan name.
    // Only automatic monitoring passes its per-prompt targets so the Run expands the allowed pairs; custom plans have no
    // per-prompt scope and stay a full cartesian product.
    internal static CreateCloroVisibilityRunCommand SlotRunCommand(Guid tenantId, Guid siteId, Guid scheduleId, string scheduleName,
        string localSlotKey, CollectionScheduleSelection selection)
    {
        var monitoring = PromptMonitoringIdentity.IsMonitoringRunPlan(scheduleName);
        return new CreateCloroVisibilityRunCommand(tenantId, siteId, selection.PromptIds, selection.Targets,
            $"schedule:{scheduleId:N}:{localSlotKey}", $"schedule:{scheduleId:N}", selection.SampleCount, RequireEnabledTargets: true,
            ChargeMonitoringCredits: true, PromptTargetKeys: monitoring && selection.PromptTargets is { Count: > 0 } ? selection.PromptTargets : null);
    }

    /// <summary>Cloro 积分池耗尽而裁剪部分目标时的完成说明码。</summary>
    internal const string CloroTargetsSkippedCode = "CLORO_TARGETS_SKIPPED";
    internal const string ProviderTargetsSkippedCode = "PROVIDER_TARGETS_SKIPPED";

    internal sealed record SlotPreflight(CollectionScheduleSelection Selection, (string Code, string Message)? Skip,
        (string Code, string Message)? Note, string? Providers = null);

    internal static async Task<SlotPreflight> PreflightAsync(CollectionScheduleSelection selection, ICloroKeyPool? keyPool,
        IAnswerProviderSettingsStore? providerSettings, CancellationToken ct, string subject = "本时隙")
    {
        var requested = selection;
        var droppedCloro = selection.Targets.Any(IsCloroTarget) && await IsKeyPoolExhaustedAsync(keyPool, ct);
        var message = droppedCloro ? "Cloro 积分池已耗尽。" : "";
        if (droppedCloro) selection = MonitoringMatrix.WithoutTargets(selection, IsCloroTarget);
        var unavailable = new List<string>();
        foreach (var provider in AnswerProviderDefinition.All.Where(d => d.NotConfiguredCode is not null))
        {
            if (!selection.Targets.Any(t => string.Equals(t.Provider, provider.Provider, StringComparison.OrdinalIgnoreCase))
                || await IsApiProviderConfiguredAsync(providerSettings, provider.Provider, ct)) continue;
            unavailable.Add(provider.DisplayName);
            selection = MonitoringMatrix.WithoutProvider(selection, provider.Provider);
        }
        if (!droppedCloro && unavailable.Count == 0) return new(selection, null, null);
        if (unavailable.Count > 0) message += $"{string.Join("、", unavailable)}服务尚未配置或未启用。";
        var providers = DroppedProviders(requested, selection);
        if (MonitoringMatrix.CountChecks(selection) == 0)
            return new(selection, (unavailable.Count > 0 ? "TARGET_UNAVAILABLE" : "CLORO_KEY_POOL_EXHAUSTED",
                $"{message.TrimEnd('。')}，{subject}未提交，也未预留积分。"), null, providers);
        return new(selection, null, (droppedCloro ? CloroTargetsSkippedCode : ProviderTargetsSkippedCode,
            $"{message}{subject}跳过这些目标（未提交、未预留其积分），其余模型照常采集。"), providers);
    }

    private static string DroppedProviders(CollectionScheduleSelection requested, CollectionScheduleSelection effective)
    {
        var kept = effective.Targets.Select(CollectionIdentity.TargetKey).ToHashSet(StringComparer.Ordinal);
        return string.Join(",", requested.Targets.Where(t => !kept.Contains(CollectionIdentity.TargetKey(t)))
            .Select(t => t.Provider).Distinct().Order(StringComparer.Ordinal));
    }

    internal static bool IsCloroTarget(CloroVisibilityTarget target)
        => string.Equals(target.Provider, AnswerProviderDefinition.Cloro.Provider, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The note left on a completed slot: the exclusion note (<see cref="ModelVisibilityRules.TargetsSkippedCode"/>, or
    /// <see cref="CollectionChannelRules.TargetsSkippedCode"/> when a closed channel was dropped, see <see cref="CollectionChannelRules.Trim"/>),
    /// the Cloro note (<see cref="CloroTargetsSkippedCode"/>), or both messages under the Cloro code when both trimmed the selection.
    /// </summary>
    internal static (string Code, string Message)? SlotNote(ModelSelectionTrim visibility, (string Code, string Message)? preflightNote,
        string? plannedChannelMessage = null)
    {
        var code = preflightNote?.Code ?? (plannedChannelMessage is null ? visibility.NoteCode : CollectionChannelRules.TargetsSkippedCode);
        return code is null ? null : (code, visibility.NoteMessage + plannedChannelMessage + preflightNote?.Message);
    }

    // A retry uses the original run's target keys. Only the full request hash can confirm the recovered candidate.
    internal static async Task<(Guid RunId, CollectionScheduleSelection Selection)?> FindSlotRunAsync(ICloroVisibilityStore runs,
        CreateCloroVisibilityRunCommand command, CollectionScheduleSelection selection, Func<Task<HashSet<string>>> readKeys,
        CancellationToken ct)
    {
        try
        {
            var id = await runs.GetExistingRunByKeyAsync(command, ct);
            return id is null ? null : (id.Value, selection);
        }
        catch (CollectorStoreException exception) when (exception.Code == "RUN_IDEMPOTENCY_CONFLICT")
        {
            var keys = await readKeys();
            var trimmed = MonitoringMatrix.WithoutTargets(selection, t => !keys.Contains(CollectionIdentity.TargetKey(t)));
            if (ReferenceEquals(trimmed, selection) || MonitoringMatrix.CountChecks(trimmed) == 0) throw;
            var candidate = command with { PromptIds = trimmed.PromptIds, Targets = trimmed.Targets,
                PromptTargetKeys = command.PromptTargetKeys is null ? null : trimmed.PromptTargets };
            var id = await runs.GetExistingRunByKeyAsync(candidate, ct);
            return id is null ? null : (id.Value, trimmed);
        }
    }

    private static async Task<HashSet<string>> ReadRunTargetKeysAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, string key, CancellationToken ct)
    {
        await using var sql = Command(connection, tx, """
            SELECT e.target_key FROM visibility_runs r JOIN run_engines e ON e.run_id=r.id
            WHERE r.tenant_id=UUID_TO_BIN(@tenant) AND r.idempotency_key=@key;
            """);
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        sql.Parameters.AddWithValue("@key", key);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await sql.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) keys.Add(reader.GetString(0));
        return keys;
    }

    // A missing settings store is advisory only (like a missing key pool); an unmigrated or unconfigured row is not configured.
    internal static async Task<bool> IsApiProviderConfiguredAsync(IAnswerProviderSettingsStore? providerSettings, string provider, CancellationToken ct)
    {
        if (providerSettings is null) return true;
        try { return await providerSettings.GetConfigurationAsync(provider, ct) is not null; }
        catch (CollectorStoreException exception) when (exception.Code == AnswerProviderSchema.NotMigratedCode) { return false; }
    }

    internal static async Task<bool> IsKeyPoolExhaustedAsync(ICloroKeyPool? keyPool, CancellationToken ct)
    {
        if (keyPool is null) return false;
        try
        {
            var availability = await keyPool.GetAvailabilityAsync(ct);
            return availability.CreditsExhausted;
        }
        catch (Exception exception) when (exception is CollectorStoreException or DbException) { return false; }
    }

    // Serializes the expansion of a brand's App slots (regular and instant) across workers.
    private static string AppCycleLockName(Guid siteId) => CycleChannel.App.CycleLockName(siteId);

    // GET_LOCK without waiting, like TryAcquireMonitoringLockAsync; session-scoped, released by ReleaseNamedLockAsync.
    private static async Task<bool> TryAcquireNamedLockAsync(MySqlConnection connection, MySqlTransaction tx, string name, CancellationToken ct)
    {
        await using var acquire = Command(connection, tx, "SELECT GET_LOCK(@name, 0);");
        acquire.Parameters.AddWithValue("@name", name);
        return Convert.ToInt32(await acquire.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task ReleaseNamedLockAsync(MySqlConnection connection, MySqlTransaction tx, string name)
    {
        await using var release = Command(connection, tx.Connection is null ? null : tx, "SELECT RELEASE_LOCK(@name);");
        release.Parameters.AddWithValue("@name", name);
        await release.ExecuteScalarAsync(CancellationToken.None);
    }

    private static async Task<bool> TryAcquireMonitoringLockAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid siteId, CancellationToken ct)
    {
        // Ensure holds this named lock before reconciling Site/Target/Schedule.
        // Never wait while holding our Site/Slot/Schedule locks: yield the pending
        // slot so initialization can finish, then retry on a later worker pass.
        // GET_LOCK is session-scoped and survives rollback; tx is passed only
        // because MySqlConnector requires commands to carry the active transaction.
        await using var acquire = Command(connection, tx, "SELECT GET_LOCK(@name, 0);");
        acquire.Parameters.AddWithValue("@name", $"prompt-monitor:{siteId:N}");
        return Convert.ToInt32(await acquire.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task ReleaseMonitoringLockAsync(MySqlConnection connection, MySqlTransaction tx, Guid siteId)
    {
        // Normal paths release after commit (tx.Connection is null); failure paths
        // release while tx is still active. Never cancel, or the session keeps the lock.
        await using var release = Command(connection, tx.Connection is null ? null : tx, "SELECT RELEASE_LOCK(@name);");
        release.Parameters.AddWithValue("@name", $"prompt-monitor:{siteId:N}");
        await release.ExecuteScalarAsync(CancellationToken.None);
    }

    internal sealed record SlotContext(Guid Id, Guid PlanId, string PlanName, Guid TenantId, Guid SiteId, string LocalKey);

    internal static void LogSlot(ILogger? log, SlotContext slot, string status, string code, SlotRemovalCounts removed = default,
        string? providers = null)
    {
        var level = status != "skipped" || code is AutomaticMonitoringSelection.NotDueCode
            or AutomaticMonitoringSelection.AlreadyCollectedCode or "MONITORING_ACTIVATION_PENDING"
            or "INITIAL_RUN_ALREADY_EXECUTED" or "SCHEDULE_DISABLED" or TenantFreeze.Code ? LogLevel.Information : LogLevel.Warning;
        log?.Log(level, "采集时隙 {SlotId} {LocalSlotKey}，租户 {TenantId} 品牌 {SiteId} 计划 {ScheduleId} {ScheduleName}，状态 {Status} 原因 {ReasonCode}，剔除目标 {RemovedTargets} 提问 {RemovedPrompts} 检测 {RemovedChecks}，Provider {Providers}",
            slot.Id, slot.LocalKey, slot.TenantId, slot.SiteId, slot.PlanId, slot.PlanName, status, code,
            removed.Targets, removed.Prompts, removed.Checks, providers);
    }

    internal const int MaxSlotMessageLength = 1000;
    internal static string BoundedMessage(string message, int limit = MaxSlotMessageLength)
    {
        if (message.Length <= limit) return message;
        return message[..(char.IsHighSurrogate(message[limit - 1]) ? limit - 1 : limit)];
    }

    private static async Task FinishSlotAsync(MySqlConnection connection, MySqlTransaction tx, Guid slotId,
        string status, Guid? runId, CancellationToken ct, string? skipCode = null, string? skipMessage = null)
    {
        await using var finish = Command(connection, tx, """
            UPDATE schedule_slots SET status=@status,
                run_id=CASE WHEN @run IS NULL THEN NULL ELSE UUID_TO_BIN(@run) END,
                skip_code=@skip_code, skip_message=@skip_message
            WHERE id=UUID_TO_BIN(@slot) AND status='pending';
            """);
        finish.Parameters.AddWithValue("@status", status);
        finish.Parameters.AddWithValue("@run", runId is null ? DBNull.Value : runId.Value.ToString());
        finish.Parameters.AddWithValue("@skip_code", skipCode ?? (object)DBNull.Value);
        finish.Parameters.AddWithValue("@skip_message", skipMessage is null ? DBNull.Value : BoundedMessage(skipMessage));
        finish.Parameters.AddWithValue("@slot", slotId.ToString());
        if (await finish.ExecuteNonQueryAsync(ct) != 1)
            throw new CollectorStoreException("SCHEDULE_SLOT_CONFLICT", "时隙已由其他 Worker 处理。", 409);
    }

    private static async Task<CollectionScheduleSelection?> MainPlanSelectionAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var query = Command(connection, tx, """
            SELECT selection_snapshot FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name=@name LIMIT 1;
            """);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@name", PromptMonitoringIdentity.ScheduleName);
        return await query.ExecuteScalarAsync(ct) is string json ? ReadSelection(json) : null;
    }

    private static async Task<bool> HasMonitoringRunForLocalSlotAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, Guid scheduleId, string localSlotKey, string timeZone, CancellationToken ct)
    {
        if (localSlotKey.Length < 8 || !DateOnly.TryParseExact(localSlotKey[..8], "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDate))
            return false;

        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        await using var query = Command(connection, tx, """
            SELECT created_at FROM visibility_runs
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND requested_by IN (@initial, @scheduled)
            ORDER BY created_at DESC LIMIT 32;
            """);
        query.Parameters.AddWithValue("@tenant", tenantId.ToString());
        query.Parameters.AddWithValue("@site", siteId.ToString());
        query.Parameters.AddWithValue("@initial", $"prompt-monitor:{siteId:N}");
        query.Parameters.AddWithValue("@scheduled", $"schedule:{scheduleId:N}");
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var createdUtc = Utc(reader.GetDateTime(0));
            if (TimeZoneInfo.ConvertTime(createdUtc, zone).Date == localDate.ToDateTime(TimeOnly.MinValue).Date)
                return true;
        }
        return false;
    }

    private static ScheduleDefinition Normalize(string name, string cadence, int? dayOfWeek, string localTime,
        string timeZone, CollectionScheduleSelection selection, bool enabled)
    {
        name = name?.Trim() ?? "";
        if (name.Length is < 1 or > 200) throw Bad("INVALID_SCHEDULE_NAME", "计划名称长度必须在 1 到 200 之间。");
        // The App plans (the App plan and the retired App evening plan) are created and maintained by AppMonitoringPlan only; no plan
        // can be created as, or renamed to, their names.
        if (PromptMonitoringIdentity.IsAppChannelPlan(name)) throw Bad("INVALID_SCHEDULE_NAME", "该计划名称为 App 采集计划保留，不能使用。");
        // The web plan (12-21-web-channel-monitoring) likewise: maintained by AppMonitoringPlan (web channel) only.
        if (PromptMonitoringIdentity.IsWebSchedule(name)) throw Bad("INVALID_SCHEDULE_NAME", "该计划名称为网页端采集计划保留，不能使用。");
        cadence = cadence?.Trim().ToLowerInvariant() ?? "";
        var time = CollectionScheduleCalendar.ParseLocalTime(localTime ?? "");
        var zone = CollectionScheduleCalendar.ParseTimeZone(timeZone ?? "");
        _ = CollectionScheduleCalendar.NextAfter(cadence, dayOfWeek, time, zone, DateTimeOffset.UtcNow);
        if (selection is null) throw Bad("INVALID_SCHEDULE_SELECTION", "计划选择不能为空。");
        var monitoring = PromptMonitoringIdentity.IsAutomaticSchedule(name);
        // Per-prompt targets belong to the automatic monitoring plan (main) only; custom plans stay a full cartesian product.
        var scoped = monitoring && selection.PromptTargets is { Count: > 0 };
        var validate = !(monitoring && !enabled);
        if (validate
            && (selection.PromptIds is not { Count: > 0 and <= 200 }
            || selection.Targets is not { Count: > 0 and <= 20 } || selection.SampleCount is < 1 or > 10
            || selection.PromptIds.Any(id => id == Guid.Empty)
            || selection.PromptIds.Distinct().Count() != selection.PromptIds.Count
            || !scoped && (long)selection.PromptIds.Count * selection.Targets.Count * selection.SampleCount > 1000))
            throw Bad("INVALID_SCHEDULE_SELECTION", "计划必须选择有效 Prompt、目标和 1–10 个样本，且最多 1000 个 Check。");
        var targets = new List<CloroVisibilityTarget>();
        foreach (var target in selection.Targets)
        {
            if (target is null || AnswerProviderDefinition.TryGet(target.Provider) is not { } definition)
                throw Bad("TARGET_NOT_ALLOWED", "计划只支持已注册的 API 回答 Provider（cloro、doubao_api、deepseek_api）目标。");
            var engine = target.Engine?.Trim().ToLowerInvariant() ?? "";
            if (!definition.SupportsEngine(engine))
                throw Bad("UNSUPPORTED_ENGINE", definition.Provider == "cloro"
                    ? "Cloro 引擎不受支持。" : $"{definition.DisplayName}只支持 {string.Join(" / ", definition.Engines)} 引擎。");
            var country = (target.Country ?? definition.DefaultCountry).Trim().ToUpperInvariant();
            try
            {
                if (country.Length != 2 || new RegionInfo(country).TwoLetterISORegionName != country) throw new ArgumentException();
            }
            catch (ArgumentException) { throw Bad("INVALID_COUNTRY", "country 必须为两位 ISO 国家代码。"); }
            string? locale = null;
            if (target.Locale is not null)
            {
                try { locale = CultureInfo.GetCultureInfo(target.Locale.Trim()).Name; }
                catch (CultureNotFoundException) { throw Bad("INVALID_LOCALE", "locale 无效。"); }
                if (string.IsNullOrWhiteSpace(locale) || locale.Length > 16) throw Bad("INVALID_LOCALE", "locale 无效。");
            }
            if (definition.PinnedSurface)
            {
                locale ??= definition.DefaultLocale;
                if (country != definition.DefaultCountry || !string.Equals(locale, definition.DefaultLocale, StringComparison.Ordinal))
                    throw Bad("TARGET_NOT_ALLOWED", $"{definition.DisplayName}目标仅支持 {definition.DefaultCountry}/{definition.DefaultLocale}。");
            }
            if (target.OptionsJson is not null)
            {
                try
                {
                    using var options = JsonDocument.Parse(target.OptionsJson);
                    if (options.RootElement.ValueKind != JsonValueKind.Object || options.RootElement.EnumerateObject().Any()) throw new JsonException();
                }
                catch (JsonException) { throw Bad("INVALID_OPTIONS", "本期 options 只允许空对象。"); }
            }
            // Keep the answer mode (default folded to null, unsupported → 400 ANSWER_MODE_UNSUPPORTED); fast and deep of
            // one engine are two targets with different keys.
            targets.Add(AnswerModeRules.Normalize(new CloroVisibilityTarget(definition.Provider, engine, locale, country, "{}", target.AnswerMode,
                CloroDeviceRules.Normalize(definition.Provider, engine, target.Device))));
        }
        if (targets.Select(CollectionIdentity.TargetKey).Distinct(StringComparer.Ordinal).Count() != targets.Count)
            throw Bad("DUPLICATE_TARGET", "同一目标不可重复选择。");
        // The mode is the last sort key, so selections with default modes only keep their historical order and hash.
        var normalizedSelection = new CollectionScheduleSelection(selection.PromptIds.Order().ToArray(),
            targets.OrderBy(t => t.Provider, StringComparer.Ordinal).ThenBy(t => t.Engine, StringComparer.Ordinal)
                .ThenBy(t => t.Country, StringComparer.Ordinal).ThenBy(t => t.Locale, StringComparer.Ordinal)
                .ThenBy(t => t.AnswerMode ?? "", StringComparer.Ordinal).ThenBy(t => t.Device, StringComparer.Ordinal).ToArray(), selection.SampleCount);
        if (scoped)
        {
            if (!MonitoringMatrix.TryNormalizePromptTargets(selection.PromptTargets, normalizedSelection.PromptIds,
                    normalizedSelection.Targets, out var promptTargets))
                throw Bad("INVALID_SCHEDULE_SELECTION", "自定义平台范围必须属于计划中的 Prompt 与目标。");
            normalizedSelection = normalizedSelection with { PromptTargets = promptTargets };
            if (validate && MonitoringMatrix.CountChecks(normalizedSelection) > MonitoringMatrix.MaxChecks)
                throw Bad("INVALID_SCHEDULE_SELECTION", "计划必须选择有效 Prompt、目标和 1–10 个样本，且最多 1000 个 Check。");
        }
        return new ScheduleDefinition(name, cadence, dayOfWeek, time.ToString("HH:mm", CultureInfo.InvariantCulture),
            zone.Id, normalizedSelection, enabled);
    }

    private static DateTimeOffset Next(ScheduleDefinition definition, DateTimeOffset afterUtc) =>
        CollectionScheduleCalendar.NextAfter(definition.Cadence, definition.DayOfWeek,
            CollectionScheduleCalendar.ParseLocalTime(definition.LocalTime),
            CollectionScheduleCalendar.ParseTimeZone(definition.TimeZone), afterUtc);

    private static void BindDefinition(MySqlCommand command, ScheduleDefinition definition, DateTimeOffset? next)
    {
        command.Parameters.AddWithValue("@name", definition.Name);
        command.Parameters.AddWithValue("@cadence", definition.Cadence);
        command.Parameters.AddWithValue("@day", (object?)definition.DayOfWeek ?? DBNull.Value);
        command.Parameters.AddWithValue("@local", definition.LocalTime);
        command.Parameters.AddWithValue("@zone", definition.TimeZone);
        command.Parameters.AddWithValue("@selection", JsonSerializer.Serialize(definition.Selection, SnapshotJson));
        command.Parameters.AddWithValue("@enabled", definition.Enabled);
        command.Parameters.AddWithValue("@next", next is null ? DBNull.Value : next.Value.UtcDateTime);
    }

    private static async Task EnsureSelectionOwnerAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, CollectionScheduleSelection selection, CancellationToken ct)
    {
        await EnsureSiteAsync(connection, tx, tenantId, siteId, ct);
        await using var sql = Command(connection, tx, $"""
            SELECT COUNT(*) FROM prompts WHERE site_id=UUID_TO_BIN(@site) AND archived_at IS NULL AND enabled=TRUE
              AND id IN ({string.Join(',', selection.PromptIds.Select((_, index) => $"UUID_TO_BIN(@p{index})"))});
            """);
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        for (var i = 0; i < selection.PromptIds.Count; i++) sql.Parameters.AddWithValue($"@p{i}", selection.PromptIds[i].ToString());
        if (Convert.ToInt32(await sql.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != selection.PromptIds.Count)
            throw new CollectorStoreException("RESOURCE_NOT_FOUND", "所选 Prompt 不存在、未启用或不属于当前站点。", 404);
    }

    // Existing selections stay editable, and a paused plan stays resumable, while the switch is closed: Android targets
    // already in the plan are kept (the slot trims them), only Android targets new to the plan are refused.
    private static async Task ValidateNewAndroidTargetsAsync(MySqlConnection connection, MySqlTransaction tx,
        IReadOnlyList<CloroVisibilityTarget> targets, IReadOnlyList<CloroVisibilityTarget> previous, CancellationToken ct)
    {
        var added = NewAndroidTargets(targets, previous);
        if (added.Length == 0) return;
        var exclusion = await ModelVisibilityStore.ReadExclusionAsync(connection, tx, ct);
        if (exclusion.CloroAndroidDisabled)
            throw CollectionChannelRules.NewlyEnabledError(added.Select(t => ((string?)t.Engine, (string?)t.Provider, t.Device)),
                exclusion)!;
    }

    /// <summary>Android targets of <paramref name="targets"/> whose target key is not already in <paramref name="previous"/>.</summary>
    internal static CloroVisibilityTarget[] NewAndroidTargets(IReadOnlyList<CloroVisibilityTarget> targets,
        IReadOnlyList<CloroVisibilityTarget> previous)
        => targets.Where(t => CloroDeviceRules.IsAndroid(t.Device))
            .ExceptBy(previous.Select(CollectionIdentity.TargetKey), CollectionIdentity.TargetKey).ToArray();

    private static async Task<bool> AreTargetsEnabledAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, IReadOnlyList<CloroVisibilityTarget> targets, CancellationToken ct)
    {
        if (targets.Any(t => CloroDeviceRules.IsAndroid(t.Device)))
            await DeviceSchema.RequireAsync(connection, tx, ct);
        var keys = targets.Select(CollectionIdentity.TargetKey).ToArray();
        await using var sql = Command(connection, tx, $"""
            SELECT target_key FROM site_targets
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND enabled=TRUE
              AND target_key IN ({string.Join(',', keys.Select((_, index) => $"@key{index}"))}) FOR SHARE;
            """);
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        for (var i = 0; i < keys.Length; i++) sql.Parameters.AddWithValue($"@key{i}", keys[i]);
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await sql.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) found.Add(reader.GetString(0));
        return keys.All(found.Contains);
    }

    // Read gate (plan list, selection ownership): a frozen tenant stays readable. The write paths that reach this through
    // EnsureSelectionOwnerAsync have already taken LockActiveSiteAsync, which accepts an active tenant only.
    private static async Task EnsureSiteAsync(MySqlConnection connection, MySqlTransaction? tx, Guid tenantId, Guid siteId, CancellationToken ct)
    {
        if (!await IsSiteReadableAsync(connection, tx, tenantId, siteId, ct))
            throw new CollectorStoreException("RESOURCE_NOT_FOUND", "租户或站点不存在或未启用。", 404);
    }

    // The authoritative reserved-name check for a custom plan. The row written in this transaction is compared by MySQL
    // in the name column's own collation, which is exactly the comparison every `name = @name` plan lookup makes
    // (reconciliation, main plan ids). PromptMonitoringIdentity.IsReservedScheduleName only approximates that
    // collation: letters without a Unicode decomposition that it weighs like a base letter (such as "ø" and "o"), or
    // characters it ignores, would pass the C# check. The caller throws without committing, so nothing is kept.
    private static async Task<bool> HasReservedNameAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, Guid scheduleId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx, $"""
            SELECT COUNT(*) FROM collection_schedules
            WHERE id=UUID_TO_BIN(@id) AND tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site)
              AND name IN ({ReservedNameParameters});
            """);
        sql.Parameters.AddWithValue("@id", scheduleId.ToString());
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        AddReservedNameParameters(sql);
        return Convert.ToInt32(await sql.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
    }

    // Custom plans of the site: every plan whose name is not one of the system-reserved names (retired ones included), enabled or not.
    private static async Task<int> CountCustomSchedulesAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx, $"""
            SELECT COUNT(*) FROM collection_schedules
            WHERE tenant_id=UUID_TO_BIN(@tenant) AND site_id=UUID_TO_BIN(@site) AND name NOT IN ({ReservedNameParameters});
            """);
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        AddReservedNameParameters(sql);
        return Convert.ToInt32(await sql.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // The placeholders of PromptMonitoringIdentity.ReservedScheduleNames (@reserved0, @reserved1, …), generated, never hard-coded.
    private static string ReservedNameParameters
        => string.Join(", ", PromptMonitoringIdentity.ReservedScheduleNames.Select((_, i) => $"@reserved{i}"));

    private static void AddReservedNameParameters(MySqlCommand sql)
    {
        for (var i = 0; i < PromptMonitoringIdentity.ReservedScheduleNames.Count; i++)
            sql.Parameters.AddWithValue($"@reserved{i}", PromptMonitoringIdentity.ReservedScheduleNames[i]);
    }

    private static async Task<bool> LockActiveSiteAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        // Take the site lock before a schedule row lock. Brand archive takes those locks in that order.
        await using var sql = Command(connection, tx, """
            SELECT 1 FROM sites s JOIN tenants t ON t.id=s.tenant_id
            WHERE s.id=UUID_TO_BIN(@site) AND s.tenant_id=UUID_TO_BIN(@tenant)
              AND s.status='active' AND t.status='active' AND t.deleted_at IS NULL
            LIMIT 1 FOR SHARE;
            """);
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        return await sql.ExecuteScalarAsync(ct) is not null;
    }

    private enum SiteGate { Active, TenantFrozen, Inactive }

    // Materialization only (plain read, no lock): an active brand of an active tenant continues; an active brand of a frozen
    // tenant gets a skipped TENANT_FROZEN slot and keeps its plan; anything else (archived or missing brand, any other tenant
    // status, deleted tenant) disables the plan for good, as before the tenant freeze. Reads use IsSiteReadableAsync instead.
    private static async Task<SiteGate> ReadSiteGateAsync(MySqlConnection connection, MySqlTransaction? tx,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx, """
            SELECT t.status FROM sites s JOIN tenants t ON t.id=s.tenant_id
            WHERE s.id=UUID_TO_BIN(@site) AND s.tenant_id=UUID_TO_BIN(@tenant)
              AND s.status='active' AND t.deleted_at IS NULL LIMIT 1;
            """);
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        var status = (string?)await sql.ExecuteScalarAsync(ct);
        if (string.Equals(status, TenantStatuses.Active, StringComparison.Ordinal)) return SiteGate.Active;
        return TenantStatuses.IsFrozen(status) ? SiteGate.TenantFrozen : SiteGate.Inactive;
    }

    // Read paths: an active brand whose tenant is active or frozen (a frozen tenant keeps every read).
    private static async Task<bool> IsSiteReadableAsync(MySqlConnection connection, MySqlTransaction? tx,
        Guid tenantId, Guid siteId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx, """
            SELECT 1 FROM sites s JOIN tenants t ON t.id=s.tenant_id
            WHERE s.id=UUID_TO_BIN(@site) AND s.tenant_id=UUID_TO_BIN(@tenant)
              AND s.status='active' AND t.status IN ('active','frozen') AND t.deleted_at IS NULL LIMIT 1;
            """);
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        return await sql.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> IsSiteActiveForSlotAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid siteId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx,
            "SELECT status FROM sites WHERE id=UUID_TO_BIN(@site) FOR SHARE;");
        sql.Parameters.AddWithValue("@site", siteId.ToString());
        return string.Equals((string?)await sql.ExecuteScalarAsync(ct), "active", StringComparison.Ordinal);
    }

    // App slot only: shared lock on the tenant row, taken after the site, slot and schedule locks of the slot transaction.
    // Only 'frozen' answers true; any other status (and a missing row) keeps the slot on its existing path.
    private static async Task<bool> IsTenantFrozenForSlotAsync(MySqlConnection connection, MySqlTransaction tx,
        Guid tenantId, CancellationToken ct)
    {
        await using var sql = Command(connection, tx,
            "SELECT status FROM tenants WHERE id=UUID_TO_BIN(@tenant) FOR SHARE;");
        sql.Parameters.AddWithValue("@tenant", tenantId.ToString());
        return TenantStatuses.IsFrozen((string?)await sql.ExecuteScalarAsync(ct));
    }

    private static CollectionScheduleView ReadView(MySqlDataReader reader, Guid siteId) => new(
        Guid.Parse(reader.GetString(0)), siteId, reader.GetString(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture), reader.GetString(4), reader.GetString(5),
        ReadSelection(reader.GetString(6)), reader.GetBoolean(7),
        reader.IsDBNull(8) ? null : Utc(reader.GetDateTime(8)),
        Convert.ToInt32(reader.GetValue(9), CultureInfo.InvariantCulture),
        Convert.ToInt32(reader.GetValue(10), CultureInfo.InvariantCulture),
        Utc(reader.GetDateTime(11)), Utc(reader.GetDateTime(12)));

    private static CollectionScheduleSelection ReadSelection(string json) =>
        JsonSerializer.Deserialize<CollectionScheduleSelection>(json, SnapshotJson)
        ?? throw new InvalidOperationException("计划选择快照为空。");

    private static ScheduleCursor? DecodeCursor(string? value, Guid tenantId, Guid siteId)
    {
        if (value is null) return null;
        try
        {
            if (value.Length > 2048) throw new FormatException();
            var decoded = JsonSerializer.Deserialize<ScheduleCursor>(Convert.FromBase64String(value));
            if (decoded is null || decoded.TenantId != tenantId || decoded.SiteId != siteId
                || decoded.Id == Guid.Empty || decoded.CreatedAt.Year < 1000)
                throw new FormatException();
            return decoded;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
        {
            throw Bad("INVALID_CURSOR", "游标无效或不属于当前租户和站点。");
        }
    }

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? tx, string sql) => new(sql, connection, tx);
    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static CollectorStoreException Bad(string code, string message) => new(code, message, 400);
    private static CollectorStoreException NameReserved() =>
        new("SCHEDULE_NAME_RESERVED", "该计划名称为系统维护的监控计划保留，不能使用。", 409);

    private sealed record ScheduleDefinition(string Name, string Cadence, int? DayOfWeek, string LocalTime,
        string TimeZone, CollectionScheduleSelection Selection, bool Enabled);
    private sealed record DueSchedule(Guid Id, Guid TenantId, Guid SiteId, string Cadence, int? DayOfWeek,
        string LocalTime, string TimeZone, string SelectionJson, DateTimeOffset NextSlotAt, string Name);
    private sealed record ScheduleCursor(DateTimeOffset CreatedAt, Guid Id, Guid TenantId, Guid SiteId);
}

internal readonly record struct SlotRemovalCounts(int Targets, int Prompts, long Checks)
{
    internal static SlotRemovalCounts Between(CollectionScheduleSelection frozen, CollectionScheduleSelection effective)
        => new(frozen.Targets.Count - effective.Targets.Count, frozen.PromptIds.Count - effective.PromptIds.Count,
            MonitoringMatrix.CountChecks(frozen) - MonitoringMatrix.CountChecks(effective));

    internal string AppendTo(string? message)
    {
        var counts = $"剔除目标 {Targets} 个、提问 {Prompts} 个、检测 {Checks} 次。";
        return CollectionScheduleStore.BoundedMessage(message ?? "", CollectionScheduleStore.MaxSlotMessageLength - counts.Length) + counts;
    }
}
