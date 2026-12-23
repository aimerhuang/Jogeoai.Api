-- rollback/092_article_version_sources_rollback.sql
-- 回滚 092_article_version_sources.sql：把 ck_content_article_versions_json 恢复为 014 的三项上限，并删除
-- content_article_versions.sources_json。
-- 影响：已保存的来源列表会丢失且无法重建；文章正文、标题、关键词与待补充事项不受影响。
-- 执行顺序：先回退前端，等三种新文章类型的在途任务跑完后同时回退 API / Worker，最后执行本脚本。
-- 新代码仍在运行时不要执行：列存在性按进程缓存，删列后保存文章会失败。
-- 执行前只读核对并记录：
--   SELECT COUNT(*) FROM content_article_versions WHERE sources_json IS NOT NULL;
--   SELECT status, COUNT(*) FROM article_generation_tasks
--     WHERE strategy_key IN ('ranking_review','brand_comparison','explainer_guide') GROUP BY status;
-- 执行前用 mysqldump 备份 content_article_versions。
-- 手动执行，应用账号即可，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。
-- 注意：DROP COLUMN 不可逆，执行前请列明对象并取得确认。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_092_article_version_sources_rollback//
CREATE PROCEDURE jogeoai_092_article_version_sources_rollback()
BEGIN
    IF DATABASE() IS NULL OR NOT EXISTS (SELECT 1 FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name = 'content_article_versions') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '092 rollback requires a selected database and migration 014';
    END IF;

    -- 约束引用了待删除的列，必须先换回原约束再删列。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_content_article_versions_json' AND check_clause LIKE '%sources_json%') THEN
        ALTER TABLE content_article_versions DROP CHECK ck_content_article_versions_json;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_content_article_versions_json') THEN
        ALTER TABLE content_article_versions ADD CONSTRAINT ck_content_article_versions_json CHECK (
            (keywords_json IS NULL OR OCTET_LENGTH(keywords_json) <= 65536) AND
            (evidence_ids_json IS NULL OR OCTET_LENGTH(evidence_ids_json) <= 65536) AND
            (uncertainties_json IS NULL OR OCTET_LENGTH(uncertainties_json) <= 65536));
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'content_article_versions' AND column_name = 'sources_json') THEN
        ALTER TABLE content_article_versions DROP COLUMN sources_json;
    END IF;
END//
DELIMITER ;
CALL jogeoai_092_article_version_sources_rollback();
DROP PROCEDURE jogeoai_092_article_version_sources_rollback;
