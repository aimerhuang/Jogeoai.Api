using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class ManagementStore
{
    /// <summary>为单份体检创建专用品牌、竞品与提问，调用方持有内部租户行锁。</summary>
    internal static async Task<IReadOnlyList<Guid>> CreateFreeCheckSubjectsAsync(MySqlConnection c, MySqlTransaction t,
        Guid siteId, FreeCheckInput input, IReadOnlyList<string> questions, CancellationToken ct)
    {
        var tenant = FreeCheckDefinition.TenantId;
        var competitor = Guid.NewGuid();
        await Exec(c, t, """
            INSERT INTO sites (id, tenant_id, host, display_name, report_title, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), NULL, @brand, @brand, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO site_brand_settings (site_id, tenant_id, default_country, default_locale, time_zone,
                subject_config_version, created_at, updated_at)
            VALUES (UUID_TO_BIN(@site), UUID_TO_BIN(@tenant), 'CN', 'zh-CN', 'Asia/Shanghai', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            INSERT INTO competitors (id, tenant_id, site_id, name, status, created_at, updated_at)
            VALUES (UUID_TO_BIN(@competitor), UUID_TO_BIN(@tenant), UUID_TO_BIN(@site), @name, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            """, ct, ("@site", siteId.ToString()), ("@tenant", tenant.ToString()), ("@brand", input.BrandName),
            ("@competitor", competitor.ToString()), ("@name", input.CompetitorName));
        await ReplaceTerms(c, t, tenant, siteId, "brand", siteId, BrandTerms(input.BrandName, null, [], []), ct);
        await ReplaceTerms(c, t, tenant, siteId, "competitor", competitor, CompetitorTerms(input.CompetitorName, [], []), ct);
        // Publish version 1 with both subjects before snapshotting the questions and their classification.
        await BumpRevision(c, t, tenant, siteId, ct);
        var ids = new List<Guid>(questions.Count);
        foreach (var question in questions)
            ids.Add(await InsertPrompt(c, t, tenant, siteId, new PromptWrite(question, AppChannelDefinition.Locale), ct));
        return ids;
    }
}
