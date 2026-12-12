-- rollback/075_app_answer_mode_control_rollback.sql
-- 回滚 075_app_answer_mode_control.sql：删除 collector_app_platform_states.answer_mode_control、
-- collector_app_bindings.answer_mode_control、collector_tasks.required_answer_mode 及其 CHECK
-- ck_collector_tasks_required_answer_mode。
-- 回滚顺序：关掉全部平台开关 → 取消所有深度勾选（或等在途的带模式任务结束）→ 回退前端 → 同时回退 API 与 Worker 到不含
--   App 深度思考的版本 → 最后执行本脚本。（新版 API / Worker 的结构探测只缓存「已迁移」，删列前必须先回退或停掉它们。）
-- 执行前提（脚本会检查，全部通过后才做任何修改；不满足时 SIGNAL 中止且不做任何修改）：
--   1. 没有带要求模式的在途任务（required_answer_mode IS NOT NULL 且状态不是 succeeded / terminal_failed）。列明对象：
--        SELECT BIN_TO_UUID(id), platform_code, status, required_answer_mode, deadline_at FROM collector_tasks
--         WHERE required_answer_mode IS NOT NULL AND status NOT IN ('succeeded', 'terminal_failed');
--      等它们结束或到期；不要手工把列置空（旧版采集会按不确认模式发题，回答的模式标签就不可信了）。
--   2. 没有深度的 App 站点目标（启用与否都算：旧版保存不会改写这一列，残留的 'deep' 会在重新升级后悄悄生效）。列明对象：
--        SELECT BIN_TO_UUID(id), BIN_TO_UUID(site_id), engine, enabled, answer_mode FROM site_targets
--         WHERE provider = 'app_collector' AND answer_mode = 'deep';
--      最好在回退 API 之前通过新版产品取消勾选「开启深度思考」。
--   3. 没有深度的 App 团队默认单元格。列明对象：
--        SELECT BIN_TO_UUID(tenant_id), engine, answer_mode, frequency FROM tenant_monitoring_default_cells
--         WHERE provider = 'app_collector' AND answer_mode = 'deep';
--   4. 没有打开的平台开关。列明对象：
--        SELECT platform_code FROM collector_app_platform_states WHERE answer_mode_control = 1;
--   5. collector_attempts 没有 error_code = 'answer_mode_unconfirmed' 的失败记录（049 的 CHECK 不允许这个取值，恢复约束会失败；
--      这些是只追加的审计行，脚本不删除它们）。列明对象：
--        SELECT BIN_TO_UUID(id), BIN_TO_UUID(collector_task_id), lease_version, node_id, created_at FROM collector_attempts
--         WHERE error_code = 'answer_mode_unconfirmed';
--      出现这样的行说明功能已经真实使用过，应改为向前修复而不是回滚。
-- 前提通过后：删除三列及 ck_collector_tasks_required_answer_mode，并把 ck_collector_attempts_failure_code 恢复为 049 的定义
--   （同一条 ALTER 先删后加，COPY 算法重建 collector_attempts 一次；已是 049 的定义时跳过）。
-- 注意：已结束任务上的 required_answer_mode 与绑定上报的能力会随回滚丢失；visibility_checks.answer_mode（回答的模式标签）不受影响。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_075_app_answer_mode_control_rollback//
CREATE PROCEDURE jogeoai_075_app_answer_mode_control_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback requires a selected database';
    END IF;

    -- 前提检查：全部通过后才做任何修改。
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'required_answer_mode') THEN
        IF EXISTS (SELECT 1 FROM collector_tasks
            WHERE required_answer_mode IS NOT NULL AND status NOT IN ('succeeded', 'terminal_failed') LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: open collector tasks with a required answer mode exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'site_targets' AND column_name = 'answer_mode') THEN
        IF EXISTS (SELECT 1 FROM site_targets WHERE provider = 'app_collector' AND answer_mode = 'deep' LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: App site targets with deep answer mode exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'tenant_monitoring_default_cells') THEN
        IF EXISTS (SELECT 1 FROM tenant_monitoring_default_cells
            WHERE provider = 'app_collector' AND answer_mode = 'deep' LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: App team default cells with deep answer mode exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_platform_states' AND column_name = 'answer_mode_control') THEN
        IF EXISTS (SELECT 1 FROM collector_app_platform_states WHERE answer_mode_control = 1 LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: an App platform still has answer mode control switched on';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_attempts') THEN
        IF EXISTS (SELECT 1 FROM collector_attempts WHERE error_code = 'answer_mode_unconfirmed' LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 rollback refused: collector attempts with failure code answer_mode_unconfirmed exist';
        END IF;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND constraint_name = 'ck_collector_tasks_required_answer_mode') THEN
        ALTER TABLE collector_tasks DROP CHECK ck_collector_tasks_required_answer_mode;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'required_answer_mode') THEN
        ALTER TABLE collector_tasks DROP COLUMN required_answer_mode;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_bindings' AND column_name = 'answer_mode_control') THEN
        ALTER TABLE collector_app_bindings DROP COLUMN answer_mode_control;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_platform_states' AND column_name = 'answer_mode_control') THEN
        ALTER TABLE collector_app_platform_states DROP COLUMN answer_mode_control;
    END IF;
    -- 049 的失败码 CHECK，逐字恢复；只在它仍是 075 放宽后的定义时执行（可重放）。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%') THEN
        ALTER TABLE collector_attempts
            DROP CHECK ck_collector_attempts_failure_code,
            ADD CONSTRAINT ck_collector_attempts_failure_code CHECK (
                (event_kind = 'failed') = (error_code IS NOT NULL)
                AND (error_code IS NULL OR error_code IN ('login_required', 'region_restricted', 'challenge_required', 'rate_limited',
                    'page_contract_changed', 'page_contract_unverified', 'collection_timeout', 'browser_failed', 'operator_archived',
                    'emulator_rejected', 'contract_changed', 'contract_unverified', 'version_mismatch', 'device_offline', 'app_crashed')));
    END IF;
END//
DELIMITER ;
CALL jogeoai_075_app_answer_mode_control_rollback();
DROP PROCEDURE jogeoai_075_app_answer_mode_control_rollback;
