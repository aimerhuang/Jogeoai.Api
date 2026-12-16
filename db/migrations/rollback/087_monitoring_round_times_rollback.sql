-- rollback/087_monitoring_round_times_rollback.sql
-- 回滚 087_monitoring_round_times.sql：删除 monitoring_round_settings 表。删除后所有读取等价于默认值 12:01，
-- 后台设置接口返回 503 MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED。
-- 拒绝条件：每日监控时刻不是默认值 12:01 时拒绝执行。主计划与 App 计划的 local_time、在途 App 任务的截止是按设置对齐过的，
--   只删表不会把它们改回去；旧版代码按固定时刻识别 App 常规时隙，会把新时刻的常规时隙当成即时时隙。先在后台把时刻改回 12:01
--   （保存会在同一事务里对齐系统计划与在途截止），确认后再执行本脚本。
-- 兼容按旧版 087（三列：另有 night_local_time = 00:05、app_evening_local_time = 21:11）建的表：这两列存在时也要求是默认值，
--   用于先回滚旧版 087、再执行单列的新版 087（12-16-monitoring-three-rounds）。
-- 回滚顺序：后台改回默认时刻 → 回退前端 → 同时回退 API 与 Worker → 执行本脚本。
-- 执行前只读核对：
--   SELECT * FROM monitoring_round_settings;
--   SELECT name, local_time, COUNT(*) FROM collection_schedules WHERE name LIKE 'jogeoai:auto-prompt-monitoring:%' GROUP BY 1, 2;
-- 执行账号：应用账号即可；mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_087_monitoring_round_times_rollback//
CREATE PROCEDURE jogeoai_087_monitoring_round_times_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '087 rollback requires a selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'monitoring_round_settings') THEN
        IF EXISTS (SELECT 1 FROM monitoring_round_settings WHERE id = 1 AND main_local_time <> '12:01:00') THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '087 rollback refused: set the monitoring round time back to 12:01 first';
        END IF;
        -- Columns of the earlier three-time version of 087 (only referenced when they exist).
        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'monitoring_round_settings' AND column_name = 'night_local_time') THEN
            IF EXISTS (SELECT 1 FROM monitoring_round_settings WHERE id = 1 AND night_local_time <> '00:05:00') THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '087 rollback refused: set the night round time back to 00:05 first';
            END IF;
        END IF;
        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'monitoring_round_settings' AND column_name = 'app_evening_local_time') THEN
            IF EXISTS (SELECT 1 FROM monitoring_round_settings WHERE id = 1 AND app_evening_local_time <> '21:11:00') THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '087 rollback refused: set the App evening round time back to 21:11 first';
            END IF;
        END IF;
        DROP TABLE monitoring_round_settings;
    END IF;
END//
DELIMITER ;
CALL jogeoai_087_monitoring_round_times_rollback();
DROP PROCEDURE jogeoai_087_monitoring_round_times_rollback;
