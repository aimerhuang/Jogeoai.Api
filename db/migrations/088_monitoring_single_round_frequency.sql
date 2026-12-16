-- 088_monitoring_single_round_frequency.sql
-- 每日监控改为单轮、采集频率只留三档（Trellis 12-16-monitoring-three-rounds-api，父任务 12-16-monitoring-three-rounds；design.md §6）。
-- 每天只有一轮监控（每日监控时刻，默认 12:01）；频率只保留 'daily'（1天1次）/ 'every_three_days'（3天1次）/ 'weekly'（1周1次）。
--   1. 前置：ck_site_targets_frequency（site_targets，047）与 ck_tmdc_frequency（tenant_monitoring_default_cells，048）存在，
--      且含 every_three_days（即已执行 055）；否则 SIGNAL，不做任何修改。
--   2. 改写已保存的旧频率（S5，宁可少采，不在客户不知情时增加积分消耗）：
--        twice_daily     → daily
--        every_other_day → every_three_days（frequency_anchor 不动：下一次到期按 3 天周期从原锚点推算）
--      两张表都改（品牌目标与团队默认单元格），两边改法相同，「跟随团队默认」的标记（site_brand_settings.monitoring_follows_default）不动。
--   3. 两个已退役的系统计划（凌晨计划 jogeoai:auto-prompt-monitoring:night:v1、App 晚间计划
--      jogeoai:auto-prompt-monitoring:app-evening:v1）中仍启用的行：enabled = FALSE、next_slot_at = NULL（新代码在对账与 Worker
--      领取时也会这样做，这里再确保一次）。计划行、历史时隙、历史运行全部保留；名称继续保留，租户不能占用。
--   4. 两个 CHECK 各用一条 ALTER 同时 DROP CHECK 与 ADD CONSTRAINT（同名），收为三个取值；单条 ALTER 是原子的，中断不会留下没有
--      CHECK 的表。check_clause 已不含 twice_daily 时跳过（已是三值）。
-- 可重放：数据改写与停用只命中旧值 / 启用行；CHECK 已是三值时跳过。
-- 执行账号：须用 root（与 055 相同，ALTER 两张业务表）；mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 手动执行于 001–087 之后。
-- 发布顺序（design §8，新代码兼容旧值，所以先代码后数据）：
--   执行 087（尚未执行过的库）→ 同时发布 API 与 Worker → 执行本迁移 → 重新生成前端类型并发布前端。
--   不能先执行本迁移再发布 API：收紧 CHECK 后，旧 API 保存 twice_daily / every_other_day 会因 CHECK 失败返回 500。
-- 回滚：db/migrations/rollback/088_monitoring_single_round_frequency_rollback.sql 只把两个 CHECK 放宽回五个取值，不恢复数据
--   （改写是有损的；需要原值时从执行前的备份取）。回滚时先执行回滚脚本、再回退 API / Worker（顺序理由同上）。
--
-- 执行前的只读核对（列明结果并取得确认后再执行）：
--   SELECT frequency, COUNT(*) AS targets, COUNT(DISTINCT tenant_id) AS tenants, SUM(enabled) AS enabled_targets
--     FROM site_targets GROUP BY frequency;
--   SELECT BIN_TO_UUID(tenant_id) AS tenant, frequency, COUNT(*) AS targets, SUM(enabled) AS enabled_targets
--     FROM site_targets WHERE frequency IN ('twice_daily', 'every_other_day') GROUP BY tenant_id, frequency;
--   SELECT frequency, COUNT(*) AS cells, COUNT(DISTINCT tenant_id) AS tenants FROM tenant_monitoring_default_cells GROUP BY frequency;
--   SELECT BIN_TO_UUID(tenant_id) AS tenant, frequency, COUNT(*) AS cells
--     FROM tenant_monitoring_default_cells WHERE frequency IN ('twice_daily', 'every_other_day') GROUP BY tenant_id, frequency;
--   SELECT name, enabled, COUNT(*) AS plans, MIN(next_slot_at), MAX(next_slot_at) FROM collection_schedules
--     WHERE name IN ('jogeoai:auto-prompt-monitoring:night:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1') GROUP BY name, enabled;
--   SELECT p.name, s.status, COUNT(*) FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
--     WHERE p.name IN ('jogeoai:auto-prompt-monitoring:night:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1') AND s.status = 'pending'
--     GROUP BY p.name, s.status;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_088_monitoring_single_round_frequency//
CREATE PROCEDURE jogeoai_088_monitoring_single_round_frequency()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '088 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_site_targets_frequency' AND check_clause LIKE '%every\_three\_days%')
        OR NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%every\_three\_days%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '088 requires migration 055 (ck_site_targets_frequency and ck_tmdc_frequency with every_three_days)';
    END IF;

    -- 2. Rewrite the retired frequencies (anchors untouched).
    UPDATE site_targets SET frequency = 'daily', updated_at = UTC_TIMESTAMP(6) WHERE frequency = 'twice_daily';
    UPDATE site_targets SET frequency = 'every_three_days', updated_at = UTC_TIMESTAMP(6) WHERE frequency = 'every_other_day';
    UPDATE tenant_monitoring_default_cells SET frequency = 'daily' WHERE frequency = 'twice_daily';
    UPDATE tenant_monitoring_default_cells SET frequency = 'every_three_days' WHERE frequency = 'every_other_day';

    -- 3. Disable the retired system plans (night, App evening) that are still enabled.
    UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL, version = version + 1, updated_at = UTC_TIMESTAMP(6)
    WHERE name IN ('jogeoai:auto-prompt-monitoring:night:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1') AND enabled = TRUE;

    -- 4. Narrow both CHECKs to the three values (a row written in between fails the ALTER and leaves the table as it was).
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_site_targets_frequency' AND check_clause LIKE '%twice\_daily%') THEN
        ALTER TABLE site_targets DROP CHECK ck_site_targets_frequency,
            ADD CONSTRAINT ck_site_targets_frequency
            CHECK (frequency IN ('daily','every_three_days','weekly'));
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%twice\_daily%') THEN
        ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_frequency,
            ADD CONSTRAINT ck_tmdc_frequency
            CHECK (frequency IN ('daily','every_three_days','weekly'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_088_monitoring_single_round_frequency();
DROP PROCEDURE jogeoai_088_monitoring_single_round_frequency;
