using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AnalyticsQueryStore
{
    /// <inheritdoc />
    public async Task<PromptMatrixView> PromptMatrixAsync(Guid tenantId, Guid siteId,
        AnalyticsFilterRequest request, string? snapshotToken, CancellationToken cancellationToken = default)
    {
        var data = await PrepareAsync(tenantId, siteId, request, snapshotToken, cancellationToken);
        // 指标口径（与品牌概览相同的事实集合），再去掉回答记录列表不展示的采集失败 / 未采集，保证每个格子都能在回答记录中打开。
        var facts = FilterMonitoringRecords(data.Facts, null).ToArray();
        var stats = await LoadSubjectStatsAsync(data.Snapshot, cancellationToken);
        var targets = (await LoadTargetIdentitiesAsync(data.Snapshot, cancellationToken, alignCaptureModeWithAnswers: true))
            .Select(t => new PromptMatrixTarget(t.Provider, t.Engine, t.CaptureMode, t.Enabled)).ToArray();
        var live = await LoadMatrixLiveChecksAsync(data.Snapshot, facts, cancellationToken);
        var groups = await LoadPromptGroupMapAsync(data.Snapshot, cancellationToken);
        return PromptMatrixProjector.Build(data.Meta, facts, data.Configuration, stats, data.Zone, targets, live, groups);
    }

    // 此刻正在排队或执行的检测（与任务透视的实时口径相同：状态仍为 queued / running 的采集轮次下 pending / running 的检测），
    // 按监测问题与平台去重。来源维度与问题筛选按快照匹配；标签、品牌词等问题属性筛选只能在回答事实上判定，
    // 带这类筛选时只保留范围内已有回答的问题，避免把筛选外的问题带进矩阵。
    private async Task<IReadOnlyList<PromptMatrixLiveCheck>> LoadMatrixLiveChecksAsync(Snapshot snapshot,
        IReadOnlyList<AnalyticsCheckFact> facts, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        var deviceColumn = await DeviceSchema.IsMigratedAsync(connection, null, ct) ? "c.device" : "NULL";
        await using var command = new MySqlCommand($"""
            SELECT DISTINCT BIN_TO_UUID(c.prompt_id), c.provider, c.engine, c.capture_mode, c.evidence_class, {deviceColumn} AS device_key
            FROM visibility_runs r
            JOIN visibility_checks c ON c.run_id = r.id
            WHERE r.tenant_id = UUID_TO_BIN(@tenant) AND r.site_id = UUID_TO_BIN(@site) AND r.status IN ('queued', 'running')
              AND c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.status IN ('pending', 'running');
            """, connection);
        command.Parameters.AddWithValue("@tenant", snapshot.TenantId.ToString());
        command.Parameters.AddWithValue("@site", snapshot.SiteId.ToString());
        var filter = snapshot.Filter with
        {
            Countries = [], Locales = [], Tags = [], BrandedStatus = null, PromptVersionIds = [], Statuses = [],
            ModelVersions = [], ModelVersionUnavailable = null
        };
        var promptAttributesFiltered = snapshot.Filter.Tags.Count > 0 || snapshot.Filter.BrandedStatus is not null
            || snapshot.Filter.PromptVersionIds.Count > 0;
        var knownPrompts = facts.Select(f => f.PromptId).ToHashSet();
        var result = new HashSet<PromptMatrixLiveCheck>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;
            var promptId = Guid.Parse(reader.GetString(0));
            var provider = NullString(reader, 1) ?? "unknown";
            var engine = reader.GetString(2);
            var captureMode = AnswerCaptureMode(NullString(reader, 3) ?? "unknown");
            var fact = new AnalyticsCheckFact(Guid.Empty, Guid.Empty, promptId, null, null, 0, null, "running", false, "pending",
                false, false, false, [], provider, engine, "unknown", "unknown", captureMode, NullString(reader, 4) ?? "unknown",
                [], null, Device: NullString(reader, 5));
            if (!MatchesFilter(fact, filter) || IsExcluded(fact, snapshot.Filter)) continue;
            if (promptAttributesFiltered && !knownPrompts.Contains(promptId)) continue;
            result.Add(new PromptMatrixLiveCheck(promptId, PlatformIdentity.Key(provider, engine, captureMode)));
        }
        return result.ToArray();
    }
}
