-- rollback/074_android_web_batch_admin_rollback.sql
-- 回滚 074_android_web_batch_admin.sql。先回退 API / Worker 代码，再执行本文件。
--   1. 删除 collector_android_web_circuits 的 CHECK ck_android_web_circuit_pause_source 与列 pause_source。
--      执行前先在后台恢复所有被管理员暂停的平台；否则这些平台在回滚后仍然 paused_at 非空，旧代码把它们当作熔断，
--      需要用「熔断恢复」解除。预检：SELECT platform_code, paused_at FROM collector_android_web_circuits WHERE pause_source = 'operator';
--   2. admin_audit_events 的目标类型白名单恢复为 072 的形态（去掉 collector）。审计只追加、不能删除：
--      已有 target_type = 'collector' 的记录时拒绝回退这一步（输出提示，CHECK 保留新白名单，旧代码不受影响），只完成第 1 步。
--      预检：SELECT COUNT(*) FROM admin_audit_events WHERE target_type = 'collector';
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：每一步先查 information_schema。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_074_android_web_batch_admin_rollback//
CREATE PROCEDURE jogeoai_074_android_web_batch_admin_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '074 rollback requires a selected database';
    END IF;

    -- 1. 平台暂停的来源。
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND constraint_name = 'ck_android_web_circuit_pause_source') THEN
        ALTER TABLE collector_android_web_circuits DROP CHECK ck_android_web_circuit_pause_source;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND column_name = 'pause_source') THEN
        ALTER TABLE collector_android_web_circuits DROP COLUMN pause_source;
    END IF;

    -- 2. 审计目标类型白名单。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%collector%') THEN
        IF EXISTS (SELECT 1 FROM admin_audit_events WHERE target_type = 'collector') THEN
            SELECT 'admin_audit_events has collector rows; ck_admin_audit_events_target_type keeps the 074 whitelist' AS notice;
        ELSE
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
            ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
                ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code'));
        END IF;
    END IF;
END//
DELIMITER ;
CALL jogeoai_074_android_web_batch_admin_rollback();
DROP PROCEDURE jogeoai_074_android_web_batch_admin_rollback;
