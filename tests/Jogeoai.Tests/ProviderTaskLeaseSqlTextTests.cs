using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>锁定 API 采集任务加锁领取的 SQL 文本：提取共享筛选条件后，拼出的语句必须与改动前逐字节相同。</summary>
public sealed class ProviderTaskLeaseSqlTextTests
{
    // Verbatim copy of the claim literal in CloroVisibilityStore.LeaseTasksAsync before the shared filter was extracted (2026-12-08).
    private static string ClaimBeforeExtraction(bool answerModeMigrated, bool hasDevice) => $"""
        SELECT BIN_TO_UUID(t.id), BIN_TO_UUID(c.tenant_id), BIN_TO_UUID(t.run_id), BIN_TO_UUID(t.check_id),
               c.prompt_snapshot, c.engine, c.locale, c.country, t.state, t.external_task_id,
               t.attempt_count, t.lease_version, t.created_at, t.submitted_at, t.started_at,
               BIN_TO_UUID(t.cloro_key_id), t.credit_resubmit_count, t.pool_exhausted_since,
               {(answerModeMigrated ? "c.answer_mode" : "NULL")}, {(hasDevice ? "c.device" : "NULL")}
        FROM provider_tasks t JOIN visibility_checks c ON c.id = t.check_id AND c.run_id = t.run_id
        WHERE t.provider = @provider AND t.state IN ('pending','retryable_failed','queued','running')
          AND t.next_attempt_at <= UTC_TIMESTAMP(6) AND t.lease_owner IS NULL AND t.lease_until IS NULL
          AND c.status IN ('pending','running')
          AND (@scopeRun IS NULL OR (t.run_id = UUID_TO_BIN(@scopeRun) AND c.tenant_id = UUID_TO_BIN(@scopeTenant)))
        ORDER BY t.next_attempt_at, t.id LIMIT @limit FOR UPDATE SKIP LOCKED;
        """;

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ClaimSqlIsByteIdenticalToTheLiteralBeforeExtraction(bool answerModeMigrated, bool hasDevice)
    {
        var expected = ClaimBeforeExtraction(answerModeMigrated, hasDevice);
        var actual = CloroVisibilityStore.LeaseClaimSql(answerModeMigrated, hasDevice);
        Assert.Equal(expected, actual);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(actual));
    }

    [Fact]
    public void ProbeUsesTheSameFilterAsTheClaimWithoutLockingOrLimit()
    {
        Assert.Equal("SELECT EXISTS (SELECT 1 " + CloroVisibilityStore.LeaseCandidateSql + ");", CloroVisibilityStore.LeaseProbeSql);
        Assert.Contains(CloroVisibilityStore.LeaseCandidateSql, CloroVisibilityStore.LeaseClaimSql(true, true), StringComparison.Ordinal);
        Assert.Contains("@scopeRun", CloroVisibilityStore.LeaseCandidateSql, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR UPDATE", CloroVisibilityStore.LeaseProbeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("@limit", CloroVisibilityStore.LeaseProbeSql, StringComparison.Ordinal);
    }
}
