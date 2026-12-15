-- rollback/060_collection_channel_switches_rollback.sql
-- 回滚 060_collection_channel_switches.sql：删除 collection_channel_switches 表。无拒绝条件：回滚后所有读取等价于所有渠道都开启
-- （包括表存在时因缺行或种子而关闭的国内 API 渠道），
-- 品牌的站点目标、团队默认单元格与提问平台范围从未因关闭渠道而改动，因此不需要任何数据修复。
-- 回滚顺序：先回滚前端，再同时回滚 API 与 Worker 到不含采集渠道开关的版本，最后执行本脚本
-- （新版 API 在表删除后视同所有渠道都开启，管理接口返回 503 COLLECTION_CHANNEL_SCHEMA_NOT_MIGRATED）。
-- 执行前列明对象并取得确认（当前被关闭的渠道在回滚后会重新显示并恢复采集与扣费）：
--   SELECT channel, enabled, BIN_TO_UUID(updated_by), updated_at FROM collection_channel_switches ORDER BY channel;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_060_collection_channel_switches_rollback//
CREATE PROCEDURE jogeoai_060_collection_channel_switches_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '060 rollback requires a selected database';
    END IF;

    DROP TABLE IF EXISTS collection_channel_switches;
END//
DELIMITER ;
CALL jogeoai_060_collection_channel_switches_rollback();
DROP PROCEDURE jogeoai_060_collection_channel_switches_rollback;
