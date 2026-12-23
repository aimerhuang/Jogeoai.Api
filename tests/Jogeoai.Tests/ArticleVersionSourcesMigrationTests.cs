using System.Text.RegularExpressions;

namespace Jogeoai.Tests;

/// <summary>092 迁移只加一列并放宽约束、可重复执行；回滚先恢复约束再删列。只读 SQL 文本，不连接数据库。</summary>
public sealed class ArticleVersionSourcesMigrationTests
{
    private const string OriginalLimits = """
        (keywords_json IS NULL OR OCTET_LENGTH(keywords_json) <= 65536) AND
                    (evidence_ids_json IS NULL OR OCTET_LENGTH(evidence_ids_json) <= 65536) AND
                    (uncertainties_json IS NULL OR OCTET_LENGTH(uncertainties_json) <= 65536)
        """;

    private static string Load(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return File.ReadAllText(path).ReplaceLineEndings("\n");
    }

    [Fact]
    public void MigrationAddsTheColumnBeforeTheWidenedCheckAndIsReplaySafe()
    {
        var sql = Load("092_article_version_sources.sql");
        Assert.Contains("DROP PROCEDURE IF EXISTS jogeoai_092_article_version_sources//", sql, StringComparison.Ordinal);
        Assert.Contains("CALL jogeoai_092_article_version_sources();", sql, StringComparison.Ordinal);
        Assert.Contains("column_name = 'sources_json'", sql, StringComparison.Ordinal);
        Assert.Contains("check_clause NOT LIKE '%sources_json%'", sql, StringComparison.Ordinal);
        Assert.Contains(OriginalLimits.ReplaceLineEndings("\n")
            + " AND\n            (sources_json IS NULL OR OCTET_LENGTH(sources_json) <= 65536));", sql, StringComparison.Ordinal);
        AssertOrder(sql, "SIGNAL SQLSTATE '45000'", "ADD COLUMN sources_json JSON NULL",
            "DROP CHECK ck_content_article_versions_json", "ADD CONSTRAINT ck_content_article_versions_json");

        var code = Regex.Replace(sql, @"--[^\r\n]*", "");
        foreach (var forbidden in new[] { "DROP TABLE", "DROP COLUMN", "DELETE FROM", "UPDATE content_article_versions" })
            Assert.DoesNotContain(forbidden, code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollbackRestoresTheOriginalCheckBeforeDroppingTheColumn()
    {
        var sql = Load("rollback/092_article_version_sources_rollback.sql");
        Assert.Contains("check_clause LIKE '%sources_json%'", sql, StringComparison.Ordinal);
        Assert.Contains(OriginalLimits.ReplaceLineEndings("\n") + ");", sql, StringComparison.Ordinal);
        Assert.Contains("mysqldump", sql, StringComparison.Ordinal);
        AssertOrder(sql, "SIGNAL SQLSTATE '45000'", "DROP CHECK ck_content_article_versions_json",
            "ADD CONSTRAINT ck_content_article_versions_json", "ALTER TABLE content_article_versions DROP COLUMN sources_json");
    }

    private static void AssertOrder(string sql, params string[] fragments)
    {
        var positions = fragments.Select(fragment => sql.IndexOf(fragment, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.Order(), positions);
    }
}
