using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using static Jogeoai.Infrastructure.SiteReports.SiteReportSql;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>site_check_snapshots（迁移 097）的读写。</summary>
/// <param name="database">应用数据库。</param>
public sealed class SiteCheckSnapshotStore(MySqlDatabase database) : ISiteCheckSnapshotStore
{
    private const int DeleteBatch = 200;

    /// <inheritdoc />
    public async Task<bool> SaveAsync(SiteCheckSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await SiteReportSchema.IsMigratedAsync(connection, null, cancellationToken)) return false;
        var url = snapshot.Result.FinalUrl ?? snapshot.Result.Url;
        await ExecAsync(connection, null, """
            INSERT INTO site_check_snapshots (id, url, host, schema_version, result_json, diagnosis_json, created_at, expires_at)
            VALUES (UUID_TO_BIN(@id), @url, @host, @version, @result, @diagnosis, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) + INTERVAL @lifetime SECOND);
            """, cancellationToken, ("@id", snapshot.CheckId), ("@url", url), ("@host", Host(url)), ("@version", SiteReportRules.SchemaVersion),
            ("@result", JsonSerializer.Serialize(snapshot.Result, Json)), ("@diagnosis", JsonSerializer.Serialize(snapshot.Diagnosis, Json)),
            ("@lifetime", (int)SiteReportRules.SnapshotLifetime.TotalSeconds));
        return true;
    }

    /// <inheritdoc />
    public async Task<SiteCheckSnapshot?> FindAsync(Guid checkId, CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await SiteReportSchema.IsMigratedAsync(connection, null, cancellationToken)) return null;
        return (await RowsAsync(connection, null, """
            SELECT result_json, diagnosis_json FROM site_check_snapshots WHERE id = UUID_TO_BIN(@id) AND expires_at > UTC_TIMESTAMP(6);
            """, reader => new SiteCheckSnapshot(checkId, Content<SiteCheckResult>(reader.GetString(0))!, Content<SiteDiagnosis>(reader.GetString(1))!),
            cancellationToken, ("@id", checkId))).FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (!await SiteReportSchema.IsMigratedAsync(connection, null, cancellationToken)) return 0;
        var total = 0;
        while (true)
        {
            var deleted = await ExecAsync(connection, null,
                $"DELETE FROM site_check_snapshots WHERE expires_at <= UTC_TIMESTAMP(6) ORDER BY expires_at LIMIT {DeleteBatch};", cancellationToken);
            total += deleted;
            if (deleted < DeleteBatch) return total;
        }
    }
}
