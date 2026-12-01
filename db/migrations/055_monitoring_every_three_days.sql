-- 055_monitoring_every_three_days.sql
-- 新增监控采集频率「3天1次」（every_three_days）（Trellis 11-30-monitoring-unified-frequency，design.md §3）。
-- 只放宽两个 CHECK，不改任何数据：
--   site_targets.ck_site_targets_frequency                    （047）
--   tenant_monitoring_default_cells.ck_tmdc_frequency          （048）
--   取值由 'twice_daily','daily','every_other_day','weekly' 扩为
--   'twice_daily','daily','every_other_day','every_three_days','weekly'。
-- 每个 CHECK 用一条 ALTER 同时 DROP CHECK 与 ADD CONSTRAINT（同名），单条 ALTER 是原子的：中断不会留下没有 CHECK 的表。
-- 依赖 047（site_targets.frequency）与 048（tenant_monitoring_default_cells）；手动执行于 001–054 之后，
-- 须用 root，mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：CHECK 的 check_clause 已含 every_three_days 时跳过；CHECK 不存在时只 ADD。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（旧 Worker 不认识 every_three_days，会把该目标读成 daily）→ 最后发布前端。
-- 未执行本迁移时：新 API 写入 every_three_days 的保存，以及给手机 App 目标 / App 单元格写入 weekly 以外频率的保存（品牌目标、团队默认配置）
-- 返回 503 FREQUENCY_SCHEMA_NOT_MIGRATED（本迁移同时是能执行 App 非每周频率的 API / Worker 批次的标志），其余读写不受影响。
-- 回滚：见 db/migrations/rollback/055_monitoring_every_three_days_rollback.sql（存在 every_three_days 的行时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_055_monitoring_every_three_days//
CREATE PROCEDURE jogeoai_055_monitoring_every_three_days()
BEGIN
    IF DATABASE() IS NULL
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'site_targets' AND column_name = 'frequency')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'tenant_monitoring_default_cells') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '055 requires a selected database and migrations 047 and 048';
    END IF;

    -- 1. site_targets
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'site_targets' AND constraint_name = 'ck_site_targets_frequency') THEN
        ALTER TABLE site_targets ADD CONSTRAINT ck_site_targets_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    ELSEIF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_site_targets_frequency' AND check_clause LIKE '%every\_three\_days%') THEN
        ALTER TABLE site_targets DROP CHECK ck_site_targets_frequency,
            ADD CONSTRAINT ck_site_targets_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    END IF;

    -- 2. tenant_monitoring_default_cells
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'tenant_monitoring_default_cells' AND constraint_name = 'ck_tmdc_frequency') THEN
        ALTER TABLE tenant_monitoring_default_cells ADD CONSTRAINT ck_tmdc_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    ELSEIF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%every\_three\_days%') THEN
        ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_frequency,
            ADD CONSTRAINT ck_tmdc_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_055_monitoring_every_three_days();
DROP PROCEDURE jogeoai_055_monitoring_every_three_days;
