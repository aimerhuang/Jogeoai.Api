using System.Text;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 锁定分析两步领取（第二批 W2）的 SQL 文本：领取资格只写一处（AnalysisStore.ClaimEligibilitySql），
/// 与改动前单条领取语句里的条件逐字节相同；候选扫描与按主键加锁复核都嵌入这一段。不连数据库。
/// </summary>
public sealed class AnalysisClaimSqlTextTests
{
    // Verbatim copy of the single claim statement in AnalysisStore.ClaimAsync before the two-step claim (2026-12-09).
    // AnalysisClaimSqlTests runs it to measure the old lock footprint.
    internal const string LegacyClaimSql = """
        SELECT BIN_TO_UUID(w.release_id), BIN_TO_UUID(w.check_id), BIN_TO_UUID(w.tenant_id),
               BIN_TO_UUID(w.site_id), r.version, r.subject_config_version, r.subject_snapshot,
               COALESCE(c.answer, ''), r.detail_version, r.url_normalization_version, w.lease_version
        FROM analysis_check_work w JOIN analysis_releases r ON r.id = w.release_id
        JOIN visibility_checks c ON c.id = w.check_id
        WHERE r.status IN ('published','building')
          AND ((w.status = 'pending') OR (w.status = 'failed' AND w.attempt_count < 5
                AND w.updated_at < UTC_TIMESTAMP(6) - INTERVAL 5 SECOND)
               OR (w.status = 'processing' AND w.lease_until < UTC_TIMESTAMP(6)))
        ORDER BY w.created_at, w.check_id LIMIT 1 FOR UPDATE SKIP LOCKED;
        """;

    // Verbatim copy of the eligibility part of LegacyClaimSql (the text between "WHERE " and the ORDER BY line).
    private const string EligibilityBeforeExtraction = """
        r.status IN ('published','building')
          AND ((w.status = 'pending') OR (w.status = 'failed' AND w.attempt_count < 5
                AND w.updated_at < UTC_TIMESTAMP(6) - INTERVAL 5 SECOND)
               OR (w.status = 'processing' AND w.lease_until < UTC_TIMESTAMP(6)))
        """;

    [Fact]
    public void EligibilityIsByteIdenticalToTheLegacyClaimCondition()
    {
        Assert.Contains("\nWHERE " + EligibilityBeforeExtraction + "\nORDER BY w.created_at, w.check_id LIMIT 1 FOR UPDATE SKIP LOCKED;",
            LegacyClaimSql, StringComparison.Ordinal);
        Assert.Equal(EligibilityBeforeExtraction, AnalysisStore.ClaimEligibilitySql);
        Assert.Equal(Encoding.UTF8.GetBytes(EligibilityBeforeExtraction), Encoding.UTF8.GetBytes(AnalysisStore.ClaimEligibilitySql));
    }

    [Fact]
    public void CandidateScanUsesTheEligibilityWithoutLockingOrReadingTheAnswer()
    {
        var scan = AnalysisStore.ClaimCandidatesSql;
        Assert.Contains("\nWHERE " + AnalysisStore.ClaimEligibilitySql + "\nORDER BY w.created_at, w.check_id LIMIT @limit;",
            scan, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR UPDATE", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR SHARE", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("visibility_checks", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("answer", scan, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaimLocksOneWorkItemByPrimaryKeyAndRechecksTheEligibility()
    {
        var claim = AnalysisStore.ClaimLockSql;
        Assert.Contains(AnalysisStore.ClaimEligibilitySql, claim, StringComparison.Ordinal);
        Assert.Contains("WHERE w.release_id = UUID_TO_BIN(@release) AND w.check_id = UUID_TO_BIN(@check)", claim, StringComparison.Ordinal);
        Assert.EndsWith("FOR UPDATE OF w SKIP LOCKED;", claim, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY", claim, StringComparison.Ordinal);
        // The same eleven columns as the legacy statement, in the same order.
        var columns = LegacyClaimSql[..LegacyClaimSql.IndexOf("\nWHERE ", StringComparison.Ordinal)];
        Assert.StartsWith(columns + "\nWHERE ", claim, StringComparison.Ordinal);
    }
}
