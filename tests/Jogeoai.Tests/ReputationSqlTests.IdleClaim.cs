using System.Globalization;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using MySqlConnector;

namespace Jogeoai.Tests;

/// <summary>口碑领取的空队列检查（第二批 W3）：没有可领工作项时不开领取事务；有工作项时领取结果与租约字段不变。</summary>
public sealed partial class ReputationSqlTests
{
    private const int IdleClaimMaxAttempts = 3;

    [ReputationMySqlFact]
    public async Task IdleClaimOpensNoTransactionAndOneItemIsClaimedInOne()
    {
        var connectionString = ConnectionString();
        var database = new MySqlDatabase(connectionString);
        var management = new ManagementStore(database);
        var analyzer = new AnalysisStore(database);
        var store = new ReputationStore(database);
        // 领取是全局的：本库专用、每个用例结束时清理，库内不应留有可领工作项。
        Assert.False(await ReputationClaimableAsync(connectionString, includeMentioned: true),
            "口碑测试库内留有可领取的工作项（可能是中断运行的残留），空队列断言失去意义。");

        Assert.Null(await store.ClaimAsync("reputation-idle-test", true, TimeSpan.FromMinutes(1), IdleClaimMaxAttempts));
        Assert.Null(await store.ClaimAsync("reputation-idle-test", false, TimeSpan.FromMinutes(1), IdleClaimMaxAttempts));
        Assert.Equal(0L, store.ClaimTransactionsOpened);

        var fixture = await CreateFixtureAsync(connectionString, management);
        try
        {
            var check = await SeedCheckAsync(connectionString, fixture, fixture.PromptA, 1, "Acme is excellent.", "cloro",
                "chatgpt", "scraped", DateTimeOffset.UtcNow.AddMinutes(-5));
            for (var i = 0; i < 3; i++) await analyzer.ProcessPendingAsync("reputation-test", 100);
            await store.CreateJobAsync(fixture.Tenant, fixture.Site, "idle-claim-1", new ReputationJobRequest());

            // 这条回答提及了品牌：只领未提及回答时，检查用同一段拼出的筛选条件，结果为否，仍不开事务。
            Assert.Null(await store.ClaimAsync("reputation-idle-test", false, TimeSpan.FromMinutes(1), IdleClaimMaxAttempts));
            Assert.Equal(0L, store.ClaimTransactionsOpened);

            var lease = await store.ClaimAsync("reputation-idle-test", true, TimeSpan.FromMinutes(1), IdleClaimMaxAttempts);
            Assert.NotNull(lease);
            Assert.Equal(1L, store.ClaimTransactionsOpened);
            Assert.Equal((check, fixture.Tenant, fixture.Site, 1, 1, true),
                (lease.CheckId, lease.TenantId, lease.SiteId, lease.LeaseVersion, lease.AttemptCount, lease.BrandMentioned));
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new MySqlCommand("""
                SELECT status, lease_owner, lease_version, attempt_count, lease_until > UTC_TIMESTAMP(6), error_code IS NULL
                FROM reputation_check_work WHERE release_id = UUID_TO_BIN(@release) AND check_id = UUID_TO_BIN(@check);
                """, connection);
            command.Parameters.AddWithValue("@release", lease.ReleaseId.ToString());
            command.Parameters.AddWithValue("@check", check.ToString());
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("processing", "reputation-idle-test", 1L, 1L, 1L, 1L),
                (reader.GetString(0), reader.GetString(1), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture)));
        }
        finally
        {
            await CleanupFixtureAsync(connectionString, fixture);
        }
    }

    // Read-only: the store's own probe text, so the precondition checks exactly what an idle claim would see.
    private static async Task<bool> ReputationClaimableAsync(string connectionString, bool includeMentioned)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(ReputationStore.ClaimProbeSql(includeMentioned), connection);
        command.Parameters.AddWithValue("@max", IdleClaimMaxAttempts);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) != 0;
    }
}
