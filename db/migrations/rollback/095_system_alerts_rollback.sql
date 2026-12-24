-- 回滚 095_system_alerts.sql。先回退前端与 API / Worker，再执行本文件；不回滚也不影响旧版本运行。
--   1. 删除 system_alerts：告警与处理说明一并丢失。执行前先备份并取得确认：
--        SELECT status, COUNT(*) FROM system_alerts GROUP BY status;
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名> system_alerts > system_alerts_backup.sql
--   2. admin_audit_events 的目标类型白名单去掉 system_alert。审计只追加、不能删除：已有该类型记录时保留新白名单并输出提示。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_095_system_alerts_rollback//
CREATE PROCEDURE jogeoai_095_system_alerts_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '095 rollback requires a selected database';
    END IF;

    DROP TABLE IF EXISTS system_alerts;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%system\_alert%') THEN
        IF EXISTS (SELECT 1 FROM admin_audit_events WHERE target_type = 'system_alert') THEN
            SELECT 'admin_audit_events has system_alert rows; ck_admin_audit_events_target_type keeps the 095 whitelist' AS notice;
        ELSE
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
            ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
                ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
                 'collector', 'public_ranking', 'citation_domain'));
        END IF;
    END IF;
END//
DELIMITER ;
CALL jogeoai_095_system_alerts_rollback();
DROP PROCEDURE jogeoai_095_system_alerts_rollback;
