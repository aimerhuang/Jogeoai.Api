-- rollback/058_article_model_settings_rollback.sql
-- 回滚 058_article_model_settings.sql：删除 article_model_settings 表。research_provider_settings 的 deepseek-article 行从未被 058 修改，
-- 回滚后旧版 API / Worker 照常以 deepseek-article（deepseek-flash、关闭思考）生成文章。
-- 回滚顺序：先回滚前端，再同时回滚 API 与 Worker 到不含文章模型列表的版本，最后执行本脚本
-- （新版 API / Worker 在表删除后也会退回 deepseek-article 单一配置，后台列表接口返回 503 ARTICLE_MODEL_SCHEMA_NOT_MIGRATED）。
-- 执行前列明对象并取得确认（管理员新增的备用模型及其 API Key 会随表删除，不可恢复）：
--   SELECT BIN_TO_UUID(id), name, model, api_url, credential_hint, priority, enabled, disable_thinking, timeout_seconds, updated_at
--   FROM article_model_settings ORDER BY priority, created_at;
-- 历史生成版本与微调记录只保存模型名文本（content_article_versions.provider / model），不受影响。
-- 手动执行，应用账号即可，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_058_article_model_settings_rollback//
CREATE PROCEDURE jogeoai_058_article_model_settings_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '058 rollback requires a selected database';
    END IF;

    DROP TABLE IF EXISTS article_model_settings;
END//
DELIMITER ;
CALL jogeoai_058_article_model_settings_rollback();
DROP PROCEDURE jogeoai_058_article_model_settings_rollback;
