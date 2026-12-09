-- rollback/068_collector_runtime_settings_rollback.sql
-- 回滚 068_collector_runtime_settings.sql：删除 collector_runtime_settings 表，以及 collector_app_nodes 的
-- reported_heartbeat_seconds / reported_web_probe_seconds 两列。无拒绝条件：回滚后所有读取等价于默认值 60 / 120，
-- 新鲜度阈值回到 068 之前的数值；collector_app_events 里已有的 runtime_settings_changed 审计事件保留，不删除。
-- 回滚顺序：先回退采集端和前端，再同时回退 API 与 Worker 到不含运行参数的版本，最后执行本脚本。
-- （新版 API / Worker 的读取在表删除后按默认值运行，管理接口返回 503 COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED；
--   但向节点行写自报间隔的新版代码须先回退或重启，结构探测只缓存「已迁移」。）
-- 只想恢复原行为而不删结构时不需要本脚本：把两个值改回 60 / 120 即可。
-- 执行前列明对象并取得确认（回滚后当前设置丢失，间隔大于默认值时在线判定会重新收紧）：
--   SELECT heartbeat_interval_seconds, web_probe_interval_seconds, BIN_TO_UUID(updated_by), updated_at FROM collector_runtime_settings;
--   SELECT COUNT(*) AS reporting_nodes FROM collector_app_nodes
--     WHERE reported_heartbeat_seconds IS NOT NULL OR reported_web_probe_seconds IS NOT NULL;
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_068_collector_runtime_settings_rollback//
CREATE PROCEDURE jogeoai_068_collector_runtime_settings_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '068 rollback requires a selected database';
    END IF;

    DROP TABLE IF EXISTS collector_runtime_settings;

    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'reported_heartbeat_seconds') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN reported_heartbeat_seconds;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'reported_web_probe_seconds') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN reported_web_probe_seconds;
    END IF;
END//
DELIMITER ;
CALL jogeoai_068_collector_runtime_settings_rollback();
DROP PROCEDURE jogeoai_068_collector_runtime_settings_rollback;
