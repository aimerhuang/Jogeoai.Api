using System.Data;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AnalyticsQueryStore
{
    /// <inheritdoc />
    public async Task<MonitoringTaskStatusView> MonitoringTaskStatusAsync(Guid tenantId, Guid siteId,
        AnalyticsFilterRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Only the source dimensions and the window take part; every other filter dimension (prompt, tag, status, snapshot …)
        // is dropped here so a direct store caller cannot silently narrow one half of the counts.
        var supported = new AnalyticsFilterRequest(request.From, request.To, request.TimeZone, request.Providers, request.Engines,
            CaptureModes: request.CaptureModes, EvidenceClasses: request.EvidenceClasses, Devices: request.Devices,
            CollectionScope: request.CollectionScope);
        // 057 / 060: the same process cache the metric snapshots read (30 s). An explicit collectionScope keeps the records-list
        // rule (no exclusion), so the numbers match the list the user opens from the bar.
        var exclusion = supported.CollectionScope is null
            ? await ModelVisibilityStore.ExclusionAsync(database, cancellationToken) : CollectionExclusion.None;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var deviceColumn = await DeviceSchema.IsMigratedAsync(connection, null, cancellationToken) ? "c.device" : "NULL";
        // 038 missing: the reputation half counts 0 (the table cannot be referenced at all).
        var reputationReady = await ReputationSchema.ExistsAsync(connection, cancellationToken);
        // One consistent read view for all three statements: a check moving from running to succeeded + queued for analysis
        // between two statements would otherwise be counted twice or not at all. Plain reads only, no locks; READ ONLY makes any
        // accidental write fail instead of committing.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true,
            cancellationToken);

        string defaultZone;
        Guid? releaseId;
        DateTimeOffset asOf;
        await using (var site = new MySqlCommand("""
            SELECT b.time_zone, BIN_TO_UUID(s.published_release_id), UTC_TIMESTAMP(6)
            FROM sites st JOIN site_brand_settings b ON b.site_id = st.id
            LEFT JOIN site_analysis_state s ON s.site_id = st.id AND s.tenant_id = st.tenant_id
            WHERE st.tenant_id = UUID_TO_BIN(@tenant) AND st.id = UUID_TO_BIN(@site);
            """, connection, transaction))
        {
            site.Parameters.AddWithValue("@tenant", tenantId.ToString());
            site.Parameters.AddWithValue("@site", siteId.ToString());
            await using var reader = await site.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw Error("RESOURCE_NOT_FOUND", "工作区不存在。", 404);
            defaultZone = reader.GetString(0);
            releaseId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1));
            asOf = Utc(reader.GetDateTime(2));
        }
        // Same window / time-zone / source validation and defaults as the records list (NormalizeFilter), then the same frozen
        // exclusion the metric snapshots apply (WithExclusion is a no-op when collectionScope is explicit).
        var filter = WithExclusion(NormalizeFilter(supported, defaultZone, asOf), exclusion);
        bool Included(MySqlDataReader reader, int offset)
        {
            var fact = new AnalyticsCheckFact(Guid.Empty, Guid.Empty, Guid.Empty, null, null, 0, null, "", false, "pending",
                false, false, false, [], NullString(reader, offset) ?? "unknown", reader.GetString(offset + 1),
                "unknown", "unknown", NullString(reader, offset + 2) ?? "unknown", NullString(reader, offset + 3) ?? "unknown",
                [], null, Device: NullString(reader, offset + 4));
            return MatchesFilter(fact, filter) && !IsExcluded(fact, filter);
        }

        // 1. Live collection: active runs drive the scan (ix_visibility_runs_site_created_at / ix_visibility_runs_status_created_at),
        //    then their open checks (ix_visibility_checks_run_status) and the collector task of each (uq_collector_tasks_check).
        var groups = new List<CollectionTaskLiveGroup>();
        await using (var live = new MySqlCommand($"""
            SELECT c.status, t.status, c.provider, c.engine, c.capture_mode, c.evidence_class, {deviceColumn} AS device_key, COUNT(*)
            FROM visibility_runs r
            JOIN visibility_checks c ON c.run_id = r.id
            LEFT JOIN collector_tasks t ON t.check_id = c.id AND t.tenant_id = c.tenant_id
            WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site) AND r.status IN ('queued', 'running')
              AND c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status IN ('pending', 'running')
              AND {TestRunSql.Exclude("c")}
            GROUP BY c.status, t.status, c.provider, c.engine, c.capture_mode, c.evidence_class, device_key;
            """, connection, transaction))
        {
            live.Parameters.AddWithValue("@tenant", tenantId.ToString());
            live.Parameters.AddWithValue("@site", siteId.ToString());
            await using var reader = await live.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (Included(reader, 2))
                    groups.Add(new CollectionTaskLiveGroup(reader.GetString(0), NullString(reader, 4), NullString(reader, 1),
                        reader.GetInt64(7)));
        }
        var (queued, running) = CollectionTaskStatusRules.Tally(groups);

        // 2. Live analysis: unfinished work of the published release only (a 064 history repair release is never the published
        //    one), one row per check across both stages, restricted to succeeded checks of this tenant and brand.
        long analyzing = 0, analyzingMentions = 0, analyzingReputation = 0;
        if (releaseId is not null)
        {
            var reputationBranch = reputationReady ? """
                UNION ALL
                SELECT rw.check_id, 0, 1 FROM reputation_check_work rw
                WHERE rw.site_id = UUID_TO_BIN(@site) AND rw.release_id = UUID_TO_BIN(@release)
                  AND rw.status IN ('pending', 'processing', 'retry') AND rw.tenant_id = UUID_TO_BIN(@tenant)
                """ : "";
            await using var work = new MySqlCommand($"""
                SELECT c.provider, c.engine, c.capture_mode, c.evidence_class, {deviceColumn} AS device_key,
                       COUNT(*), COALESCE(SUM(x.mentions), 0), COALESCE(SUM(x.reputation), 0)
                FROM (
                    SELECT u.check_id, MAX(u.mentions) AS mentions, MAX(u.reputation) AS reputation
                    FROM (
                        SELECT w.check_id, 1 AS mentions, 0 AS reputation FROM analysis_check_work w
                        WHERE w.site_id = UUID_TO_BIN(@site) AND w.release_id = UUID_TO_BIN(@release)
                          AND w.status IN ('pending', 'processing') AND w.tenant_id = UUID_TO_BIN(@tenant)
                        {reputationBranch}
                    ) u
                    GROUP BY u.check_id
                ) x
                JOIN visibility_checks c ON c.id = x.check_id
                WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status = 'succeeded'
                  AND {TestRunSql.Exclude("c")}
                GROUP BY c.provider, c.engine, c.capture_mode, c.evidence_class, device_key;
                """, connection, transaction);
            work.Parameters.AddWithValue("@tenant", tenantId.ToString());
            work.Parameters.AddWithValue("@site", siteId.ToString());
            work.Parameters.AddWithValue("@release", releaseId.Value.ToString());
            await using var reader = await work.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Included(reader, 0)) continue;
                analyzing += reader.GetInt64(5);
                analyzingMentions += Convert.ToInt64(reader.GetValue(6));
                analyzingReputation += Convert.ToInt64(reader.GetValue(7));
            }
        }

        // 3. Window: completed from the arrivals the records list reads (ix_analytics_arrivals_site_capture); failed / not collected
        //    from the brand's runs created around the window (ix_visibility_runs_site_created_at → ix_visibility_checks_run_status),
        //    placed exactly by COALESCE(captured_at, created_at).
        long completed = 0, failed = 0, notCollected = 0;
        var (runFrom, runTo) = CollectionTaskStatusRules.FailureRunRange(filter.From, filter.To);
        await using (var window = new MySqlCommand($"""
            SELECT STRAIGHT_JOIN 'succeeded' AS status_key, c.provider, c.engine, c.capture_mode, c.evidence_class, {deviceColumn} AS device_key, COUNT(*)
            FROM analytics_check_arrivals ar
            JOIN visibility_checks c ON c.id = ar.check_id
            WHERE ar.site_id = UUID_TO_BIN(@site) AND ar.captured_at >= @from AND ar.captured_at < @to
              AND ar.tenant_id = UUID_TO_BIN(@tenant)
              AND c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status = 'succeeded'
              AND c.captured_at >= @from AND c.captured_at < @to AND {TestRunSql.Exclude("c")}
            GROUP BY c.provider, c.engine, c.capture_mode, c.evidence_class, device_key
            UNION ALL
            SELECT c.status, c.provider, c.engine, c.capture_mode, c.evidence_class, {deviceColumn} AS device_key, COUNT(*)
            FROM visibility_runs r
            JOIN visibility_checks c ON c.run_id = r.id
            WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site)
              AND r.created_at >= @runFrom AND r.created_at < @runTo
              AND c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status IN ('failed', 'cancelled')
              AND COALESCE(c.captured_at, c.created_at) >= @from AND COALESCE(c.captured_at, c.created_at) < @to
              AND {TestRunSql.Exclude("c")}
            GROUP BY c.status, c.provider, c.engine, c.capture_mode, c.evidence_class, device_key;
            """, connection, transaction))
        {
            window.Parameters.AddWithValue("@tenant", tenantId.ToString());
            window.Parameters.AddWithValue("@site", siteId.ToString());
            window.Parameters.AddWithValue("@from", filter.From.UtcDateTime);
            window.Parameters.AddWithValue("@to", filter.To.UtcDateTime);
            window.Parameters.AddWithValue("@runFrom", runFrom.UtcDateTime);
            window.Parameters.AddWithValue("@runTo", runTo.UtcDateTime);
            await using var reader = await window.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!Included(reader, 1)) continue;
                var count = reader.GetInt64(6);
                switch (reader.GetString(0))
                {
                    case "succeeded": completed += count; break;
                    case "failed": failed += count; break;
                    case "cancelled": notCollected += count; break;
                }
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return CollectionTaskStatusRules.Compose(asOf, queued, running, analyzing, analyzingMentions, analyzingReputation,
            completed, failed, notCollected);
    }
}
