-- 092_article_version_sources.sql
-- 文章版本保存「本文用到的来源」（Trellis 12-22-article-typed-generation-p1-api；父任务 12-22-article-typed-generation）。
-- 只做加法与放宽，不改写任何既有行：
--   content_article_versions 新增 sources_json JSON NULL：[{url,title,domain,kind}]，kind 为 citation / web_search，
--   标题与域名由服务端取自 article_generation_task_sources；既有版本、人工编辑与优化版本为 NULL；
--   ck_content_article_versions_json 增加 sources_json 不超过 65536 字节，原三项上限不变。
-- 依赖 014（content_article_versions）与 040（article_generation_task_sources）；应用账号可执行，手动执行于 001–091 之后，
-- mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：列与约束按 information_schema 判断后再 ALTER。重建 CHECK 会校验全表，请避开写作高峰。
-- 执行前只读核对：
--   SELECT COUNT(*) FROM content_article_versions;
--   SELECT check_clause FROM information_schema.check_constraints
--     WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_content_article_versions_json';
-- 发布顺序：先执行本迁移，再同时发布 API / Worker，最后重新生成前端类型并发布前端。
-- 未执行时：生成、保存与读取照常成功，只是不保存来源列表，版本接口的 sources 为 null。
-- 回滚：见 db/migrations/rollback/092_article_version_sources_rollback.sql（会丢失已保存的来源列表，正文不受影响）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_092_article_version_sources//
CREATE PROCEDURE jogeoai_092_article_version_sources()
BEGIN
    IF DATABASE() IS NULL OR NOT EXISTS (SELECT 1 FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name = 'content_article_versions') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '092 requires a selected database and migration 014';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name = 'article_generation_task_sources') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '092 requires migration 040 (article_generation_task_sources)';
    END IF;

    -- 1. 来源列表；NULL 表示该版本没有保存来源。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'content_article_versions' AND column_name = 'sources_json') THEN
        ALTER TABLE content_article_versions ADD COLUMN sources_json JSON NULL;
    END IF;

    -- 2. JSON 体积上限约束扩展到来源列表。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_content_article_versions_json' AND check_clause NOT LIKE '%sources_json%') THEN
        ALTER TABLE content_article_versions DROP CHECK ck_content_article_versions_json;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_content_article_versions_json') THEN
        ALTER TABLE content_article_versions ADD CONSTRAINT ck_content_article_versions_json CHECK (
            (keywords_json IS NULL OR OCTET_LENGTH(keywords_json) <= 65536) AND
            (evidence_ids_json IS NULL OR OCTET_LENGTH(evidence_ids_json) <= 65536) AND
            (uncertainties_json IS NULL OR OCTET_LENGTH(uncertainties_json) <= 65536) AND
            (sources_json IS NULL OR OCTET_LENGTH(sources_json) <= 65536));
    END IF;
END//
DELIMITER ;
CALL jogeoai_092_article_version_sources();
DROP PROCEDURE jogeoai_092_article_version_sources;
