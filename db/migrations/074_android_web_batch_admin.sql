-- 074_android_web_batch_admin.sql
-- 网页采集绑定的批量处理与平台暂停（Trellis 12-11-web-collection-binding-simplify，design.md 第 6–8 节）。只做加法：
--   1. collector_android_web_circuits.pause_source（VARCHAR(16) NULL）与 CHECK ck_android_web_circuit_pause_source
--      （pause_source IS NULL OR pause_source = 'operator'）：区分平台暂停的来源。
--      不变式：pause_source = 'operator' 只在 paused_at 非空时成立（管理员暂停）；熔断暂停的 pause_source 为 NULL。
--      熔断触发的 SQL 要求 paused_at IS NULL，此时 pause_source 必然为 NULL，因此不用改；熔断恢复会同时清空 pause_source。
--   2. admin_audit_events 的 CHECK ck_admin_audit_events_target_type 先删再加，白名单增加 'collector'
--      （批量绑定操作 web_binding.batch_*、平台暂停 web_platform.pause / resume 的审计目标类型）。
-- 两步都在存储过程里先查 information_schema（列、table_constraints、check_constraints），已完成的步骤跳过，可以重复执行。
-- 前置：067（熔断表）、072（审计表）。缺少时拒绝执行；mysql 客户端在报错处停止，辅助存储过程会留在库里，补齐后重放时先被删除。
-- 执行账号：应用账号即可（不建触发器，不需要 root）。手动执行，API / Worker 启动不会执行本文件；
--   文件里没有中文种子，仍按惯例给 mysql 客户端加 --default-character-set=utf8mb4。
-- 预检（只读）：
--   SELECT platform_code, paused_at FROM collector_android_web_circuits WHERE paused_at IS NOT NULL;
--   SELECT check_clause FROM information_schema.check_constraints
--    WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_admin_audit_events_target_type';
-- 发布顺序：先执行本迁移 → 同时发布 API 与 Worker（共用同一份 Infrastructure）→ 重新生成前端类型并发布前端 → 采集端可单独晚发。
-- 未执行本迁移时：POST /api/v1/admin/web-collection/bindings/batch 与 PUT /api/v1/admin/web-collection/platforms/{platform}/paused
--   返回 503 ANDROID_WEB_BATCH_SCHEMA_NOT_MIGRATED；其余功能（归类、待办、未声明原因、单条接口、熔断恢复）照常，
--   平台暂停一律视为熔断。
-- 回滚：db/migrations/rollback/074_android_web_batch_admin_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_074_android_web_batch_admin//
CREATE PROCEDURE jogeoai_074_android_web_batch_admin()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '074 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '074 requires migration 067 (collector_android_web_circuits)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'admin_audit_events') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '074 requires migration 072 (admin_audit_events)';
    END IF;

    -- 1. 平台暂停的来源。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND column_name = 'pause_source') THEN
        ALTER TABLE collector_android_web_circuits ADD COLUMN pause_source VARCHAR(16) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND constraint_name = 'ck_android_web_circuit_pause_source') THEN
        ALTER TABLE collector_android_web_circuits
            ADD CONSTRAINT ck_android_web_circuit_pause_source CHECK (pause_source IS NULL OR pause_source = 'operator');
    END IF;

    -- 2. 审计目标类型白名单加上 collector。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%collector%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'admin_audit_events' AND constraint_name = 'ck_admin_audit_events_target_type') THEN
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
        END IF;
        ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
            ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code', 'collector'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_074_android_web_batch_admin();
DROP PROCEDURE jogeoai_074_android_web_batch_admin;
