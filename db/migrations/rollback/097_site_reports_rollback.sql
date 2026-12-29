-- rollback/097_site_reports_rollback.sql
-- 回滚 097_site_reports.sql：删除 credit_ledger.site_report_id（外键、索引、列）、site_reports 与 site_check_snapshots。
-- 执行前提（脚本会检查，不满足时 SIGNAL 中止且不做任何修改）：
--   1. 已回退 API 到不含官网诊断报告的版本，且回退前生成中的报告都已结束（否则预占的积分没有人退回）；
--   2. 没有预占中（held）或已收费（captured）的报告，账本里没有关联报告的流水（含已退回的）：有积分流水时须由负责人先确认对账处理。
-- 没有收费的首页报告和快照会一起删除，执行前请列明并取得确认。DROP 不可逆。
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。通常不需要回滚：097 可以保留。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_097_site_reports_rollback//
CREATE PROCEDURE jogeoai_097_site_reports_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '097 rollback requires a selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'site_reports') THEN
        IF EXISTS (SELECT 1 FROM site_reports WHERE charge_status IN ('held', 'captured') LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '097 rollback refused: held or charged site reports exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND column_name = 'site_report_id') THEN
        IF EXISTS (SELECT 1 FROM credit_ledger WHERE site_report_id IS NOT NULL LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '097 rollback refused: ledger entries of site reports exist';
        END IF;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND constraint_name = 'fk_credit_ledger_site_report') THEN
        ALTER TABLE credit_ledger DROP FOREIGN KEY fk_credit_ledger_site_report;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND index_name = 'ix_credit_ledger_site_report') THEN
        ALTER TABLE credit_ledger DROP INDEX ix_credit_ledger_site_report;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND column_name = 'site_report_id') THEN
        ALTER TABLE credit_ledger DROP COLUMN site_report_id;
    END IF;

    DROP TABLE IF EXISTS site_reports;
    DROP TABLE IF EXISTS site_check_snapshots;
END//
DELIMITER ;
CALL jogeoai_097_site_reports_rollback();
DROP PROCEDURE jogeoai_097_site_reports_rollback;
