-- rollback/057_model_visibility_rollback.sql
-- 回滚 057_model_visibility.sql：删除 model_visibility 表。无拒绝条件：回滚后所有读取等价于 13 个模型全部启用，
-- 品牌的站点目标、团队默认单元格与提问平台范围从未因禁用而改动，因此不需要任何数据修复。
-- 回滚顺序：先回滚前端，再同时回滚 API 与 Worker 到不含模型可见性开关的版本，最后执行本脚本
-- （新版 API 在表删除后视同全部启用，管理接口返回 503 MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED）。
-- 执行前列明对象并取得确认（当前被禁用的模型在回滚后会重新显示并恢复采集与扣费）：
--   SELECT engine, enabled, BIN_TO_UUID(updated_by), updated_at FROM model_visibility ORDER BY engine;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_057_model_visibility_rollback//
CREATE PROCEDURE jogeoai_057_model_visibility_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '057 rollback requires a selected database';
    END IF;

    DROP TABLE IF EXISTS model_visibility;
END//
DELIMITER ;
CALL jogeoai_057_model_visibility_rollback();
DROP PROCEDURE jogeoai_057_model_visibility_rollback;
