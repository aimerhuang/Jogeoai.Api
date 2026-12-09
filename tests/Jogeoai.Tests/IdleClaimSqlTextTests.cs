using System.Text;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// 锁定 7 条后台领取路径（口碑、品牌研究、文章生成、知识入库、产品解析、知识条目同步、知识抽取）的加锁领取 SQL：
/// 提取共享筛选条件后，拼出的语句必须与改动前逐字节相同；空队列存在性检查复用同一段筛选条件，不加锁、不带排序和条数限制。
/// </summary>
public sealed class IdleClaimSqlTextTests
{
    private const string StudioColumns = ",t.pipeline,t.include_competitors,t.optimization_goal,BIN_TO_UUID(t.prompt_id)";

    // Verbatim copies of the claim literals before the shared filters were extracted (2026-12-09, batch two W3).
    // Each block was copied mechanically from the unchanged source (uniformly re-indented, which does not change a raw literal).

    // ReputationStore.ClaimAsync (lines 155-158, 160-173 before extraction).
    private static string ReputationClaimBefore(bool includeMentioned)
    {
        var mentionedFilter = includeMentioned ? "" : """
              AND NOT EXISTS (SELECT 1 FROM check_subject_presence p
                              WHERE p.release_id = w.release_id AND p.check_id = w.check_id AND p.subject_type = 'brand')
            """;
        return $"""
            SELECT BIN_TO_UUID(w.release_id), BIN_TO_UUID(w.check_id), BIN_TO_UUID(w.tenant_id), BIN_TO_UUID(w.site_id),
                   w.lease_version, w.attempt_count, r.subject_config_version, r.subject_snapshot, COALESCE(c.answer, ''),
                   EXISTS (SELECT 1 FROM check_subject_presence p
                           WHERE p.release_id = w.release_id AND p.check_id = w.check_id AND p.subject_type = 'brand')
            FROM reputation_check_work w
            JOIN analysis_releases r ON r.id = w.release_id AND r.site_id = w.site_id
            JOIN visibility_checks c ON c.id = w.check_id AND c.tenant_id = w.tenant_id AND c.site_id = w.site_id
            WHERE (w.status = 'pending'
                   OR (w.status = 'retry' AND w.attempt_count < @max AND w.updated_at < UTC_TIMESTAMP(6) - INTERVAL 30 SECOND)
                   OR (w.status = 'processing' AND w.lease_until < UTC_TIMESTAMP(6) AND w.attempt_count < @max))
            {mentionedFilter}
            ORDER BY w.created_at, w.check_id LIMIT 1 FOR UPDATE OF w SKIP LOCKED;
            """;
    }

    // ResearchStore.ClaimSql (lines 35-44 before extraction).
    private const string ResearchClaimBefore = """
        SELECT BIN_TO_UUID(j.id), BIN_TO_UUID(j.tenant_id), BIN_TO_UUID(j.site_id), BIN_TO_UUID(j.user_id),
               j.request_json, j.attempt_count, j.result_json
        FROM brand_research_jobs j
        WHERE (j.status = 'pending' AND j.next_attempt_at <= UTC_TIMESTAMP(6))
           OR (j.status = 'running' AND j.lease_until < UTC_TIMESTAMP(6))
        ORDER BY COALESCE((SELECT MAX(s.started_at) FROM brand_research_jobs s WHERE s.tenant_id = j.tenant_id), j.created_at),
                 j.created_at, j.id
        LIMIT 1 FOR UPDATE OF j SKIP LOCKED;
        """;

    // ContentStore.ClaimGenerationTaskAsync (lines 425-435 before extraction); studioColumns as computed at lines 421-423.
    private static string GenerationClaimBefore(string studioColumns) => $"""
        SELECT BIN_TO_UUID(t.id),BIN_TO_UUID(t.batch_id),BIN_TO_UUID(t.article_id),BIN_TO_UUID(t.tenant_id),BIN_TO_UUID(t.site_id),BIN_TO_UUID(b.requested_by),
               t.prompt_snapshot,t.target_snapshot,t.knowledge_selection_snapshot,t.context_snapshot,t.reference_snapshot,t.material_notes,t.language,t.strategy_key,t.length_profile,t.style,t.audience,t.keywords_json,t.extra_requirements,BIN_TO_UUID(t.context_id),t.context_snapshot_hash,t.without_rag,t.attempt_count,t.reservation_id
               ,r.amount{studioColumns}
        FROM article_generation_tasks t
        JOIN article_generation_batches b ON b.tenant_id=t.tenant_id AND b.id=t.batch_id
        JOIN credit_reservations r ON r.tenant_id=t.tenant_id AND r.id=t.reservation_id AND r.status='held'
        WHERE b.status IN ('queued','running')
          AND ((t.status='pending' AND t.next_attempt_at<=UTC_TIMESTAMP(6)) OR (t.status='running' AND t.lease_until<UTC_TIMESTAMP(6)))
        ORDER BY t.created_at,t.id LIMIT 1 FOR UPDATE SKIP LOCKED;
        """;

    // KnowledgeStore.ClaimIngestJobAsync (lines 618-629 before extraction).
    private const string IngestClaimBefore = """
        SELECT BIN_TO_UUID(j.id), BIN_TO_UUID(j.tenant_id), BIN_TO_UUID(j.document_id), BIN_TO_UUID(j.version_id),
               v.object_key, v.original_file_name, v.extension, j.attempt_count, j.status
        FROM knowledge_ingest_jobs j
        JOIN knowledge_document_versions v ON v.tenant_id=j.tenant_id AND v.id=j.version_id
        JOIN knowledge_documents d ON d.tenant_id=j.tenant_id AND d.id=j.document_id
        WHERE ((j.status='pending' AND j.next_attempt_at <= UTC_TIMESTAMP(6))
            OR (j.status='running' AND j.lease_until < UTC_TIMESTAMP(6)))
          AND d.status <> 'disabled'
        ORDER BY j.next_attempt_at, j.created_at, j.id
        LIMIT 1 FOR UPDATE SKIP LOCKED;
        """;

    // KnowledgeProductStore.ClaimParseJobAsync (lines 379-391 before extraction).
    private const string ParseClaimBefore = """
        SELECT BIN_TO_UUID(j.id), BIN_TO_UUID(j.tenant_id), BIN_TO_UUID(j.site_id), BIN_TO_UUID(j.product_id), j.job_kind,
               BIN_TO_UUID(j.source_document_id), BIN_TO_UUID(j.source_version_id), v.object_key, v.extension,
               BIN_TO_UUID(j.requested_by), j.attempt_count, j.status
        FROM knowledge_product_parse_jobs j
        JOIN knowledge_products p ON p.tenant_id=j.tenant_id AND p.id=j.product_id
        LEFT JOIN knowledge_document_versions v ON v.tenant_id=j.tenant_id AND v.id=j.source_version_id
        WHERE ((j.status='pending' AND j.next_attempt_at <= UTC_TIMESTAMP(6))
            OR (j.status='running' AND j.lease_until < UTC_TIMESTAMP(6)))
          AND p.status <> 'archived'
        ORDER BY j.next_attempt_at, j.created_at, j.id
        LIMIT 1 FOR UPDATE OF j SKIP LOCKED;
        """;

    // BrandKnowledgeItemStore.ClaimSyncAsync (lines 405-413 before extraction).
    private const string SyncClaimBefore = """
        SELECT BIN_TO_UUID(i.id), BIN_TO_UUID(i.tenant_id), BIN_TO_UUID(i.site_id), i.dimension, i.title, i.content, i.source_url,
               i.content_version, i.synced_version, BIN_TO_UUID(i.knowledge_document_id), i.deleted_at IS NOT NULL, i.sync_attempts
        FROM brand_knowledge_items i
        WHERE i.sync_status IN ('pending','failed') AND i.sync_next_at <= UTC_TIMESTAMP(6) AND i.sync_attempts < @max
          AND (i.sync_lease_until IS NULL OR i.sync_lease_until < UTC_TIMESTAMP(6))
        ORDER BY i.sync_next_at, i.id
        LIMIT 1 FOR UPDATE SKIP LOCKED;
        """;

    // KnowledgeExtractJobStore.ClaimAsync (lines 256-265 before extraction).
    private const string ExtractClaimBefore = """
        SELECT BIN_TO_UUID(j.id), BIN_TO_UUID(j.tenant_id), BIN_TO_UUID(j.site_id), s.display_name, BIN_TO_UUID(j.requested_by),
               j.url, j.dimensions_json, j.attempt_count, j.status, s.status = 'active'
        FROM brand_knowledge_extract_jobs j
        LEFT JOIN sites s ON s.tenant_id=j.tenant_id AND s.id=j.site_id
        WHERE (j.status='pending' AND j.next_attempt_at <= UTC_TIMESTAMP(6))
           OR (j.status='running' AND j.lease_until < UTC_TIMESTAMP(6))
        ORDER BY j.next_attempt_at, j.created_at, j.id
        LIMIT 1 FOR UPDATE OF j SKIP LOCKED;
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReputationClaimIsByteIdenticalAndTheProbeUsesTheSameComposedFilter(bool includeMentioned)
    {
        AssertSame(ReputationClaimBefore(includeMentioned), ReputationStore.ClaimSql(includeMentioned));
        AssertProbe(ReputationStore.ClaimCandidateSql(includeMentioned), ReputationStore.ClaimProbeSql(includeMentioned),
            ReputationStore.ClaimSql(includeMentioned));
        // 「是否包含已提及」改变的是筛选条件，所以检查也随之改变。
        Assert.Equal(!includeMentioned, ReputationStore.ClaimProbeSql(includeMentioned).Contains("NOT EXISTS", StringComparison.Ordinal));
    }

    [Fact]
    public void ResearchClaimKeepsItsNameAndTextAndTheProbeLeavesTheFairnessOrderOut()
    {
        AssertSame(ResearchClaimBefore, ResearchStore.ClaimSql);
        AssertProbe(ResearchStore.ClaimCandidateSql, ResearchStore.ClaimProbeSql, ResearchStore.ClaimSql);
        // 排序里的相关子查询（租户最近一次被服务的时间）只影响领取顺序，不进检查。
        Assert.DoesNotContain("MAX(s.started_at)", ResearchStore.ClaimProbeSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenerationClaimIsByteIdenticalAndTheProbeKeepsTheBatchAndReservationJoins(bool studioColumns)
    {
        AssertSame(GenerationClaimBefore(studioColumns ? StudioColumns : string.Empty), ContentStore.GenerationClaimSql(studioColumns));
        AssertProbe(ContentStore.GenerationClaimCandidateSql, ContentStore.GenerationClaimProbeSql, ContentStore.GenerationClaimSql(studioColumns));
        Assert.Contains("JOIN article_generation_batches b", ContentStore.GenerationClaimProbeSql, StringComparison.Ordinal);
        Assert.Contains("r.status='held'", ContentStore.GenerationClaimProbeSql, StringComparison.Ordinal);
        Assert.Contains("b.status IN ('queued','running')", ContentStore.GenerationClaimProbeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("t.pipeline", ContentStore.GenerationClaimProbeSql, StringComparison.Ordinal);
    }

    [Fact]
    public void IngestClaimIsByteIdenticalAndTheProbeKeepsExpiredRunningJobs()
    {
        AssertSame(IngestClaimBefore, KnowledgeStore.IngestClaimSql);
        AssertProbe(KnowledgeStore.IngestClaimCandidateSql, KnowledgeStore.IngestClaimProbeSql, KnowledgeStore.IngestClaimSql);
        // 过期且次数用尽的任务在领取事务里记为失败：检查必须包含它们，否则它们永远留在 running。
        Assert.Contains("j.status='running' AND j.lease_until < UTC_TIMESTAMP(6)", KnowledgeStore.IngestClaimProbeSql, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseClaimIsByteIdenticalAndTheProbeKeepsExpiredRunningJobs()
    {
        AssertSame(ParseClaimBefore, KnowledgeProductStore.ParseClaimSql);
        AssertProbe(KnowledgeProductStore.ParseClaimCandidateSql, KnowledgeProductStore.ParseClaimProbeSql, KnowledgeProductStore.ParseClaimSql);
        Assert.Contains("j.status='running' AND j.lease_until < UTC_TIMESTAMP(6)", KnowledgeProductStore.ParseClaimProbeSql, StringComparison.Ordinal);
    }

    [Fact]
    public void SyncClaimIsByteIdenticalAndTheProbeUsesTheAttemptCap()
    {
        AssertSame(SyncClaimBefore, BrandKnowledgeItemStore.SyncClaimSql);
        AssertProbe(BrandKnowledgeItemStore.SyncClaimCandidateSql, BrandKnowledgeItemStore.SyncClaimProbeSql, BrandKnowledgeItemStore.SyncClaimSql);
        Assert.Contains("@max", BrandKnowledgeItemStore.SyncClaimProbeSql, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractClaimIsByteIdenticalAndTheProbeKeepsJobsOfArchivedBrands()
    {
        AssertSame(ExtractClaimBefore, KnowledgeExtractJobStore.ClaimSql);
        AssertProbe(KnowledgeExtractJobStore.ClaimCandidateSql, KnowledgeExtractJobStore.ClaimProbeSql, KnowledgeExtractJobStore.ClaimSql);
        // 品牌已归档的任务也要被检查看到（LEFT JOIN、不按品牌状态筛选），才能在领取事务里记为失败。
        Assert.Contains("LEFT JOIN sites s", KnowledgeExtractJobStore.ClaimProbeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("s.status", KnowledgeExtractJobStore.ClaimProbeSql, StringComparison.Ordinal);
    }

    private static void AssertSame(string expected, string actual)
    {
        Assert.Equal(expected, actual);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
    }

    // The probe is "SELECT EXISTS (SELECT 1 <candidate>);": the same filter text as the locked claim, without locking,
    // ordering or a row limit.
    private static void AssertProbe(string candidate, string probe, string claim)
    {
        Assert.StartsWith("FROM ", candidate, StringComparison.Ordinal);
        Assert.Equal("SELECT EXISTS (SELECT 1 " + candidate + ");", probe);
        Assert.Contains("\n" + candidate + "\nORDER BY ", claim, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE", claim, StringComparison.Ordinal);
        Assert.DoesNotContain("FOR UPDATE", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT", probe, StringComparison.Ordinal);
    }
}
