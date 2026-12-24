using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

/// <summary>App 回答长截图存证的读取（迁移 086）：回答详情的 screenshot 块与图片读取接口。只读，不需要列表快照。</summary>
public sealed partial class AnalyticsQueryStore
{
    /// <inheritdoc />
    public async Task<AppScreenshotRecord?> AppScreenshotAsync(Guid tenantId, Guid siteId, Guid checkId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await AppScreenshotSchema.RequireAsync(connection, null, cancellationToken);
        try
        {
            // The check must belong to this tenant and brand and be an App answer or a web channel answer of the monitoring
            // (web_collector). The administrator's web node test runs (domestic_collector) are not customer answers, and old desktop
            // web answers never have a screenshot row; the row's own tenant is checked as well.
            await using var owned = new MySqlCommand("""
                SELECT 1 FROM visibility_checks c
                WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site) AND c.id = UUID_TO_BIN(@check)
                  AND c.provider IN (@provider, @web_monitoring_provider);
                """, connection);
            owned.Parameters.AddWithValue("@tenant", tenantId.ToString());
            owned.Parameters.AddWithValue("@site", siteId.ToString());
            owned.Parameters.AddWithValue("@check", checkId.ToString());
            owned.Parameters.AddWithValue("@provider", AppChannelDefinition.Provider);
            owned.Parameters.AddWithValue("@web_monitoring_provider", WebChannelDefinition.Provider);
            if (await owned.ExecuteScalarAsync(cancellationToken) is null) return null;
            var row = await AppScreenshotSchema.ReadAsync(connection, null, tenantId, checkId, cancellationToken);
            return row is not null && AppScreenshotKeys.IsValid(row.StorageKey) ? row : null;
        }
        catch (MySqlException exception) when (AppScreenshotSchema.IsMissingTable(exception))
        {
            AppScreenshotSchema.Forget(connection);
            throw AppScreenshotRules.NotMigrated();
        }
    }

    /// <summary>
    /// 回答详情的 screenshot 块：只给 App 回答（<paramref name="app"/> 不为空）；086 未执行时为 null，详情其余内容不受影响。
    /// </summary>
    private async Task<AppScreenshotView?> DetailScreenshotAsync(Guid tenantId, Guid siteId, Guid checkId, string provider, AppAnswerView? app,
        CancellationToken cancellationToken)
    {
        // Web channel answers (web_collector) carry the same app metadata block.
        if (app is null || !MonitoringProviders.IsPlatformChannel(provider)) return null;
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await AppScreenshotSchema.IsMigratedAsync(connection, null, cancellationToken)) return null;
        try
        {
            return AppScreenshotRules.View(siteId, checkId, app,
                await AppScreenshotSchema.ReadAsync(connection, null, tenantId, checkId, cancellationToken));
        }
        catch (MySqlException exception) when (AppScreenshotSchema.IsMissingTable(exception))
        {
            AppScreenshotSchema.Forget(connection);
            return null;
        }
    }
}
