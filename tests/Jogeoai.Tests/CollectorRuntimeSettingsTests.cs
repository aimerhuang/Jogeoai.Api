using System.Text.RegularExpressions;
using Jogeoai.Domain;

namespace Jogeoai.Tests;

/// <summary>
/// 采集端运行参数（迁移 068）的纯逻辑：范围、阈值公式、默认值下的阈值（网页侧仍是 300 秒，终端失联是 max(配置值, 180)）；
/// 以及迁移与回滚脚本的文本约束、两个进程的注册。
/// 不连接数据库。
/// </summary>
public sealed class CollectorRuntimeSettingsTests
{
    private static string RepositoryFile(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([AppContext.BaseDirectory, "../../../../..", .. parts]));
        Assert.True(File.Exists(path), $"找不到文件：{path}");
        return File.ReadAllText(path);
    }

    private static string Code(string sql) => Regex.Replace(sql, @"--[^\r\n]*", "");

    [Fact]
    public void DefaultsKeepTheWebThresholdsAndRaiseTerminalStaleOnlyWhenConfiguredBelowThreeHeartbeats()
    {
        var settings = CollectorRuntimeSettings.Default;
        Assert.Equal((60, 120), (settings.HeartbeatIntervalSeconds, settings.WebProbeIntervalSeconds));
        // Terminal stale: a configured value of 180 or more (default 180, 660 on the local machine) is unchanged.
        Assert.Equal([180, 660, 3600], new[] { 180, 660, 3600 }.Select(settings.TerminalStaleSeconds));
        // Below 180 the threshold is three default heartbeats, not the configured value.
        Assert.Equal(180, settings.TerminalStaleSeconds(60));
        Assert.Equal([180, 180, 180], new[] { 1, 120, 179 }.Select(settings.TerminalStaleSeconds));
        // Android web: both freshness windows were the literal "INTERVAL 5 MINUTE".
        Assert.Equal(new AndroidWebFreshness(300, 300), settings.WebFreshness);
        Assert.Equal(new AndroidWebFreshness(300, 300), AndroidWebFreshness.Default);
    }

    [Theory]
    [InlineData(300, 60, 300)]
    [InlineData(300, 100, 300)]
    [InlineData(300, 101, 303)]
    [InlineData(180, 60, 180)]
    [InlineData(180, 61, 183)]
    [InlineData(180, 300, 900)]
    [InlineData(900, 300, 900)]
    [InlineData(3600, 300, 3600)]
    public void ThresholdIsTheLargerOfTheCurrentValueAndThreeIntervals(int current, int interval, int expected)
        => Assert.Equal(expected, CollectorRuntimeSettings.Freshness(current, interval));

    [Theory]
    // heartbeat, terminal stale (configured 180), web device freshness
    [InlineData(15, 180, 300)]
    [InlineData(30, 180, 300)]
    [InlineData(60, 180, 300)]
    [InlineData(100, 300, 300)]
    [InlineData(120, 360, 360)]
    [InlineData(300, 900, 900)]
    public void HeartbeatDrivesTerminalStaleAndWebDeviceFreshnessOnly(int heartbeat, int terminalStale, int deviceFreshness)
    {
        foreach (var probe in new[] { 60, 120, 300 })
        {
            var settings = new CollectorRuntimeSettings(heartbeat, probe);
            Assert.Equal(terminalStale, settings.TerminalStaleSeconds(180));
            Assert.Equal(deviceFreshness, settings.WebDeviceFreshnessSeconds);
            Assert.Equal(deviceFreshness, settings.WebFreshness.DeviceSeconds);
        }
        // A shorter interval never brings the threshold below the configured value.
        Assert.Equal(Math.Max(660, 3 * heartbeat), new CollectorRuntimeSettings(heartbeat, 120).TerminalStaleSeconds(660));
    }

    [Theory]
    // web probe interval, probe freshness
    [InlineData(60, 300)]
    [InlineData(100, 300)]
    [InlineData(120, 300)]
    [InlineData(121, 363)]
    [InlineData(200, 600)]
    [InlineData(300, 900)]
    public void WebProbeIntervalDrivesProbeFreshnessOnly(int probe, int probeFreshness)
    {
        foreach (var heartbeat in new[] { 15, 60, 300 })
        {
            var settings = new CollectorRuntimeSettings(heartbeat, probe);
            Assert.Equal(probeFreshness, settings.WebProbeFreshnessSeconds);
            Assert.Equal(probeFreshness, settings.WebFreshness.ProbeSeconds);
        }
    }

    [Theory]
    [InlineData(15, 60, true)]
    [InlineData(60, 120, true)]
    [InlineData(300, 300, true)]
    [InlineData(14, 120, false)]
    [InlineData(301, 120, false)]
    [InlineData(60, 59, false)]
    [InlineData(60, 301, false)]
    [InlineData(0, 0, false)]
    [InlineData(-60, 120, false)]
    public void RangeIs15To300ForHeartbeatAnd60To300ForWebProbe(int heartbeat, int probe, bool valid)
        => Assert.Equal(valid, CollectorRuntimeSettings.InRange(heartbeat, probe));

    [Fact]
    public void Migration068IsAdditiveReplayableAndMatchesTheDomainRanges()
    {
        var sql = RepositoryFile("db", "migrations", "068_collector_runtime_settings.sql");
        var code = Code(sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS collector_runtime_settings", code, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT ck_collector_runtime_settings_singleton CHECK (id = 1)", code, StringComparison.Ordinal);
        Assert.Contains($"heartbeat_interval_seconds INT NOT NULL DEFAULT {CollectorRuntimeSettings.DefaultHeartbeatIntervalSeconds},", code, StringComparison.Ordinal);
        Assert.Contains($"web_probe_interval_seconds INT NOT NULL DEFAULT {CollectorRuntimeSettings.DefaultWebProbeIntervalSeconds},", code, StringComparison.Ordinal);
        Assert.Contains("CHECK (heartbeat_interval_seconds BETWEEN "
            + $"{CollectorRuntimeSettings.MinHeartbeatIntervalSeconds} AND {CollectorRuntimeSettings.MaxHeartbeatIntervalSeconds})", code, StringComparison.Ordinal);
        Assert.Contains("CHECK (web_probe_interval_seconds BETWEEN "
            + $"{CollectorRuntimeSettings.MinWebProbeIntervalSeconds} AND {CollectorRuntimeSettings.MaxWebProbeIntervalSeconds})", code, StringComparison.Ordinal);
        Assert.Contains("ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci", code, StringComparison.Ordinal);
        // Replay keeps the administrator's values; both columns are guarded by information_schema.
        Assert.Contains("INSERT IGNORE INTO collector_runtime_settings (id, updated_by, updated_at) VALUES (1, NULL, UTC_TIMESTAMP(6));", code, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(code, @"IF NOT EXISTS \(SELECT 1 FROM information_schema\.columns[^;]*?column_name = 'reported_(heartbeat|web_probe)_seconds'\) THEN").Count);
        Assert.Contains("ADD COLUMN reported_heartbeat_seconds INT NULL;", code, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN reported_web_probe_seconds INT NULL;", code, StringComparison.Ordinal);
        Assert.Contains("'Migration 068 requires migration 049'", code, StringComparison.Ordinal);
        Assert.Contains("DROP PROCEDURE IF EXISTS jogeoai_068_collector_runtime_settings//", code, StringComparison.Ordinal);
        Assert.Contains("CALL jogeoai_068_collector_runtime_settings();", code, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "DROP TABLE", "DROP COLUMN", "UPDATE ", "DELETE ", "ENUM(", "FOREIGN KEY" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
        // The header states the account, the release order and the behaviour without the migration.
        Assert.Contains("应用账号即可执行", sql, StringComparison.Ordinal);
        Assert.Contains("--default-character-set=utf8mb4", sql, StringComparison.Ordinal);
        Assert.Contains("发布顺序", sql, StringComparison.Ordinal);
        Assert.Contains("未执行本迁移时", sql, StringComparison.Ordinal);
        Assert.Contains(CollectorRuntimeSettings.SchemaNotMigratedCode, sql, StringComparison.Ordinal);
        Assert.Contains(CollectorRuntimeSettings.ChangedEventKind, sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Rollback068DropsOnlyTheNewObjects()
    {
        var sql = RepositoryFile("db", "migrations", "rollback", "068_collector_runtime_settings_rollback.sql");
        var code = Code(sql);
        Assert.Contains("DROP TABLE IF EXISTS collector_runtime_settings;", code, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE collector_app_nodes DROP COLUMN reported_heartbeat_seconds;", code, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE collector_app_nodes DROP COLUMN reported_web_probe_seconds;", code, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(code, "DROP TABLE"));
        Assert.Equal(2, Regex.Matches(code, "DROP COLUMN").Count);
        Assert.Contains("CALL jogeoai_068_collector_runtime_settings_rollback();", code, StringComparison.Ordinal);
        // No refusal condition and the audit events stay.
        Assert.DoesNotContain("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration", code, StringComparison.Ordinal);
        Assert.DoesNotContain("collector_app_events", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DELETE ", code, StringComparison.OrdinalIgnoreCase);
        // The header lists the pre-rollback checks.
        Assert.Contains("FROM collector_runtime_settings;", sql, StringComparison.Ordinal);
        Assert.Contains("--default-character-set=utf8mb4", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Jogeoai.Api")]
    [InlineData("Jogeoai.Worker")]
    public void BothProcessesRegisterTheSettingsStore(string project)
        => Assert.Contains("builder.Services.AddSingleton<ICollectorRuntimeSettings, CollectorRuntimeSettingsStore>();",
            RepositoryFile("src", project, "Program.cs"), StringComparison.Ordinal);
}
