-- rollback/055_monitoring_every_three_days_rollback.sql
-- 回滚 055_monitoring_every_three_days.sql：把 ck_site_targets_frequency（site_targets）与 ck_tmdc_frequency
-- （tenant_monitoring_default_cells）恢复为 047 / 048 的四个取值 'twice_daily','daily','every_other_day','weekly'。
-- 回滚顺序：先回滚前端，再同时回滚 API 与 Worker 到不含 every_three_days 的版本，最后执行本脚本。
-- 执行前提（脚本会检查，不满足时 SIGNAL 中止且不做任何修改）：没有 frequency = 'every_three_days' 的站点目标或团队默认单元格。
-- 最好在回滚 API 之前通过新版产品把这些单元格改为其他频率；手工处理前先列明对象并取得确认：
--   SELECT BIN_TO_UUID(id), BIN_TO_UUID(site_id), provider, engine, answer_mode, frequency, frequency_anchor, enabled
--     FROM site_targets WHERE frequency = 'every_three_days';
--   SELECT BIN_TO_UUID(tenant_id), provider, engine, answer_mode, frequency
--     FROM tenant_monitoring_default_cells WHERE frequency = 'every_three_days';
-- 手动执行，须用 root，mysql 客户端须加 --default-character-set=utf8mb4。可重放：CHECK 已是四个取值时跳过。
-- 本脚本不检查手机 App 目标的频率：回滚 API / Worker 之前先把 App 目标与 App 团队单元格改回 weekly。旧版本永远不会让非 weekly 的
-- App 目标到期（不采集、不扣费），旧版前端 / API 也不接受保存它们（400 FREQUENCY_INVALID）。回滚前列明对象：
--   SELECT BIN_TO_UUID(site_id), engine, frequency, enabled FROM site_targets WHERE provider = 'app_collector' AND frequency <> 'weekly';
--   SELECT BIN_TO_UUID(tenant_id), engine, frequency FROM tenant_monitoring_default_cells WHERE provider = 'app_collector' AND frequency <> 'weekly';

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_055_monitoring_every_three_days_rollback//
CREATE PROCEDURE jogeoai_055_monitoring_every_three_days_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '055 rollback requires a selected database';
    END IF;

    -- 前提检查：全部通过后才做任何修改。
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'site_targets' AND column_name = 'frequency') THEN
        IF EXISTS (SELECT 1 FROM site_targets WHERE frequency = 'every_three_days' LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '055 rollback refused: site targets with every_three_days frequency exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'tenant_monitoring_default_cells') THEN
        IF EXISTS (SELECT 1 FROM tenant_monitoring_default_cells WHERE frequency = 'every_three_days' LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '055 rollback refused: team default cells with every_three_days frequency exist';
        END IF;
    END IF;

    -- 单条 ALTER 同时 DROP 与 ADD：期间写入的 every_three_days 行会让 ALTER 以 CHECK 违例失败，表结构保持不变。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_site_targets_frequency' AND check_clause LIKE '%every\_three\_days%') THEN
        ALTER TABLE site_targets DROP CHECK ck_site_targets_frequency,
            ADD CONSTRAINT ck_site_targets_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','weekly'));
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%every\_three\_days%') THEN
        ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_frequency,
            ADD CONSTRAINT ck_tmdc_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','weekly'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_055_monitoring_every_three_days_rollback();
DROP PROCEDURE jogeoai_055_monitoring_every_three_days_rollback;
