-- rollback/091_web_channel_monitoring_rollback.sql
-- 回滚 091_web_channel_monitoring.sql：删除团队默认里的网页端单元格（provider web_collector）与「网页采集」开关行，
--   开关表约束 ck_collection_channel_switches_device_channel 恢复为 062 的三个取值（'api','app','cloro_android'）。
-- 保留（旧代码不读，删了反而丢失品牌配置）：品牌站点目标里的 web_collector 行、提问平台范围里的网页目标键、网页计划行与历史时隙、
--   历史网页运行、检测、回答与积分流水。
-- 拒绝执行的情况（不自动处理任何数据）：
--   1. 还有在途的网页监控任务：collector_tasks.channel = 'consumer_web' AND required_web_executor = 'web_node'，
--      状态为 pending / leased / collecting / retryable_failed，且其检测的 provider 为 web_collector
--      （管理员发起的 web_node 测试运行 provider 为 domestic_collector，不在此列）。等截止扫尾或结果提交让它们结束后再执行。
--   2. 还有启用中的网页计划（jogeoai:auto-prompt-monitoring:web:v1）：先执行 091_web_channel_monitoring_pre_rollback.sql。
-- 回滚顺序：在后台关闭「网页采集」→ 回退前端 → 执行回滚前置脚本 → 同时回退 API / Worker → 执行本脚本。
-- 执行前只读核对：
--   SELECT t.status, COUNT(*) FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
--     WHERE t.channel = 'consumer_web' AND t.required_web_executor = 'web_node' AND c.provider = 'web_collector' GROUP BY t.status;
--   SELECT enabled, COUNT(*) FROM collection_schedules WHERE name = 'jogeoai:auto-prompt-monitoring:web:v1' GROUP BY enabled;
--   SELECT COUNT(*) AS cells, COUNT(DISTINCT tenant_id) AS tenants FROM tenant_monitoring_default_cells WHERE provider = 'web_collector';
--   SELECT channel, enabled FROM collection_channel_switches ORDER BY channel;
-- 删除团队默认网页单元格时，涉及的租户 config_version + 1（页面上未保存的旧版本会得到 409，需刷新）。
-- 手动执行，应用账号即可，mysql 客户端加 --default-character-set=utf8mb4。可重放：已回滚的步骤跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring_rollback//
CREATE PROCEDURE jogeoai_091_web_channel_monitoring_rollback()
BEGIN
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        ROLLBACK;
        RESIGNAL;
    END;
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 rollback requires a selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM collector_tasks t JOIN visibility_checks c ON c.id = t.check_id
               WHERE t.channel = 'consumer_web' AND t.required_web_executor = 'web_node' AND c.provider = 'web_collector'
                 AND t.status IN ('pending', 'leased', 'collecting', 'retryable_failed')) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 rollback refused: in-flight web monitoring tasks exist';
    END IF;
    IF EXISTS (SELECT 1 FROM collection_schedules WHERE name = 'jogeoai:auto-prompt-monitoring:web:v1' AND enabled = TRUE) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 rollback refused: enabled web plans exist, run 091_web_channel_monitoring_pre_rollback.sql first';
    END IF;

    START TRANSACTION;
    UPDATE tenant_monitoring_defaults d SET d.config_version = d.config_version + 1
    WHERE EXISTS (SELECT 1 FROM tenant_monitoring_default_cells c WHERE c.tenant_id = d.tenant_id AND c.provider = 'web_collector');
    DELETE FROM tenant_monitoring_default_cells WHERE provider = 'web_collector';
    DELETE FROM collection_channel_switches WHERE channel = 'web';
    COMMIT;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%') THEN
        ALTER TABLE collection_channel_switches DROP CHECK ck_collection_channel_switches_device_channel,
            ADD CONSTRAINT ck_collection_channel_switches_device_channel CHECK (channel IN ('api','app','cloro_android'));
    END IF;
END//
DELIMITER ;

CALL jogeoai_091_web_channel_monitoring_rollback();
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring_rollback;
