-- 087_monitoring_round_times.sql
-- 每日监控时刻可配置（Trellis 12-16-monitoring-round-time-api，父任务 12-16-monitoring-round-time-config；
-- 2026-12-16 按 12-16-monitoring-three-rounds 改为单轮：每天只有一轮监控，表里只保留一个时刻）。
-- 只做加法：新建系统级单行表 monitoring_round_settings，不修改 collection_schedules 或任何已有数据（现有主计划与 App 计划已是 12:01）。
--   monitoring_round_settings（固定一行，id = 1）
--     main_local_time：每日监控时刻（每日监控主计划与 App 计划共用），默认 12:01；
--     updated_at：最后修改时间（UTC）；updated_by：最后修改的系统管理员（auth_users.id），不建外键，种子行为 NULL。
--   时刻是整分钟，按各计划自己的时区解释。这里的 CHECK 只保证整分钟与 id = 1。
--   （本文件未发布前曾有 night_local_time / app_evening_local_time 两列；凌晨计划与 App 晚间计划已退役，两列已从定义中删除。
--    已按旧版本执行过 087 的库须先执行 087 回滚脚本（三个时刻须为默认值），再同时发布新版 API / Worker，最后执行本文件；
--    旧版代码按三列读表，不能在它仍运行时执行本文件（会报未知列错误）。）
-- 种子：一行默认值。INSERT IGNORE：可重放，不覆盖管理员的修改。
-- 前置：005（collection_schedules）；缺少时拒绝执行，不建表。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_087_monitoring_round_times 会留在库里；补齐前置后重放时先被删除。）
-- 执行账号：应用账号即可（不建触发器）。手动执行于 001–086 之后，mysql 客户端须加 --default-character-set=utf8mb4；
--   API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（两者都读这个时刻）→ 发布前端。只迁移、不修改时刻时，行为与迁移前相同。
--   发布前在目标库执行 docx/monitoring-round-times.md 的只读核对。
-- 未执行本迁移时：所有采集路径按 12:01 运行；后台 GET / PUT /api/v1/admin/system-settings/monitoring-round-times
--   返回 503 MONITORING_ROUND_TIMES_SCHEMA_NOT_MIGRATED；租户只读接口 GET /api/v1/monitoring/round-times 返回默认值。
-- 回滚：db/migrations/rollback/087_monitoring_round_times_rollback.sql。回滚前须先在后台把时刻改回 12:01
--   （保存会同时对齐系统计划与在途截止），再回退 API / Worker，最后执行回滚脚本。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_087_monitoring_round_times//
CREATE PROCEDURE jogeoai_087_monitoring_round_times()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '087 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'collection_schedules') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 087 requires migration 005';
    END IF;

    CREATE TABLE IF NOT EXISTS monitoring_round_settings (
        id TINYINT UNSIGNED NOT NULL,
        main_local_time TIME NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        updated_by BINARY(16) NULL,
        PRIMARY KEY (id),
        CONSTRAINT ck_monitoring_round_settings_single CHECK (id = 1),
        CONSTRAINT ck_monitoring_round_settings_minutes CHECK (SECOND(main_local_time) = 0)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    INSERT IGNORE INTO monitoring_round_settings (id, main_local_time, updated_at, updated_by)
    VALUES (1, '12:01:00', UTC_TIMESTAMP(6), NULL);
END//
DELIMITER ;
CALL jogeoai_087_monitoring_round_times();
DROP PROCEDURE jogeoai_087_monitoring_round_times;
