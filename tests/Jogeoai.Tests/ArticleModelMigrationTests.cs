using System.Text.RegularExpressions;

namespace Jogeoai.Tests;

/// <summary>058 迁移只做加法、可重复执行，种子只在表为空时复制 deepseek-article；回滚脚本只删新表。只读 SQL 文本，不连接数据库。</summary>
public sealed class ArticleModelMigrationTests
{
    private static string Load(string relative)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../db/migrations", relative));
        Assert.True(File.Exists(path), $"找不到 migration：{path}");
        return File.ReadAllText(path);
    }

    private static string Code(string sql) => Regex.Replace(sql, @"--[^\r\n]*", "");

    [Fact]
    public void Migration058CreatesTheModelTableWithBoundsAndOrderIndex()
    {
        var sql = Load("058_article_model_settings.sql");
        Assert.Contains("CALL jogeoai_058_article_model_settings();", sql, StringComparison.Ordinal);
        Assert.Contains("DROP PROCEDURE IF EXISTS jogeoai_058_article_model_settings", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS article_model_settings", sql, StringComparison.Ordinal);
        foreach (var column in new[]
        {
            "id BINARY(16) NOT NULL", "name VARCHAR(64) NOT NULL", "api_url VARCHAR(2048) NOT NULL", "model VARCHAR(128) NOT NULL",
            "credential TEXT NULL", "credential_hint VARCHAR(32) NULL", "priority INT NOT NULL", "enabled BOOLEAN NOT NULL DEFAULT TRUE",
            "disable_thinking BOOLEAN NOT NULL DEFAULT FALSE", "timeout_seconds INT NOT NULL DEFAULT 300", "created_by BINARY(16) NULL",
            "updated_by BINARY(16) NULL", "created_at DATETIME(6) NOT NULL", "updated_at DATETIME(6) NOT NULL",
        })
            Assert.Contains(column, sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE KEY uq_article_model_settings_name (name)", sql, StringComparison.Ordinal);
        Assert.Contains("KEY ix_article_model_settings_order (enabled, priority, created_at)", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (priority BETWEEN 1 AND 999)", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (timeout_seconds BETWEEN 30 AND 900)", sql, StringComparison.Ordinal);
        Assert.Contains("ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci", sql, StringComparison.Ordinal);

        var code = Code(sql);
        Assert.DoesNotContain("DROP TABLE", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE research_provider_settings", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER TABLE", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ENUM(", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FOREIGN KEY", code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Migration058SeedCopiesDeepSeekArticleOnlyIntoAnEmptyTableWithTheLiteralLegacyModel()
    {
        var code = Code(Load("058_article_model_settings.sql"));
        var seed = code[code.IndexOf("INSERT INTO article_model_settings", StringComparison.Ordinal)..];
        Assert.Contains("FROM research_provider_settings r", seed, StringComparison.Ordinal);
        Assert.Contains("WHERE r.provider = 'deepseek-article'", seed, StringComparison.Ordinal);
        Assert.Contains("AND NOT EXISTS (SELECT 1 FROM article_model_settings)", seed, StringComparison.Ordinal);
        Assert.Contains("'DeepSeek（默认）'", seed, StringComparison.Ordinal);
        // The model is the literal the code used before 058, not the research row's (ignored) model column.
        Assert.Contains("r.api_url, 'deepseek-flash', r.credential, r.credential_hint, 10, r.enabled, TRUE,", seed, StringComparison.Ordinal);
        Assert.DoesNotContain("r.model", seed, StringComparison.Ordinal);
        Assert.Contains("LEAST(GREATEST(r.timeout_seconds, 30), 900)", seed, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(code, "INSERT INTO article_model_settings"));
        Assert.DoesNotContain("ON DUPLICATE KEY UPDATE", seed, StringComparison.Ordinal);
    }

    [Fact]
    public void Rollback058OnlyDropsTheNewTable()
    {
        var sql = Load("rollback/058_article_model_settings_rollback.sql");
        Assert.Contains("CALL jogeoai_058_article_model_settings_rollback();", sql, StringComparison.Ordinal);
        var code = Code(sql);
        Assert.Contains("DROP TABLE IF EXISTS article_model_settings;", code, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(code, "DROP TABLE"));
        Assert.DoesNotContain("research_provider_settings", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DELETE FROM", code, StringComparison.OrdinalIgnoreCase);
    }
}
