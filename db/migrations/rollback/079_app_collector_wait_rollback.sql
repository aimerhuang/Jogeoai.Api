-- rollback/079_app_collector_wait_rollback.sql
-- 回滚 079_app_collector_wait.sql：删除 collector_app_device_attempts.failure_detail、failure_phase 与索引 ix_app_device_binding_failed，
-- 删除 collector_app_nodes.inventory_revision，并把 ck_collector_attempts_failure_code 恢复为 075 的定义。
-- 回滚顺序：把 AppChannel:CandidateWait:Enabled 与 AppChannel:RetryPolicy:Enabled 设回 false（或保持默认）→ 采集端退回旧模式
--   → 同时回退 API 与 Worker 到不含本功能的版本 → 最后执行本脚本。（新版 API / Worker 的结构探测只缓存「已迁移」，删列前必须先回退或停掉它们。）
-- 执行前提（脚本会检查，通过后才做任何修改；不满足时 SIGNAL 中止且不做任何修改）：
--   collector_attempts 没有 error_code 为 citation_incomplete 或 recording_failed 的失败记录（075 的 CHECK 不允许这两个取值，
--   恢复约束会失败；这些是只追加的审计行，脚本不删除它们）。列明对象：
--     SELECT BIN_TO_UUID(id), BIN_TO_UUID(collector_task_id), lease_version, node_id, error_code, created_at FROM collector_attempts
--      WHERE error_code IN ('citation_incomplete', 'recording_failed');
--   出现这样的行说明功能已经真实使用过，应改为向前修复而不是回滚。
-- 注意：已记录的失败细因、失败阶段与终端清单摘要随回滚丢失；collector_app_device_attempts.failure_code 与
--   collector_tasks.last_error_code 里已写入的新失败码保留（这两列没有 CHECK），旧版按「其他失败」解读。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_079_app_collector_wait_rollback//
CREATE PROCEDURE jogeoai_079_app_collector_wait_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '079 rollback requires a selected database';
    END IF;

    -- 前提检查：通过后才做任何修改。
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_attempts') THEN
        IF EXISTS (SELECT 1 FROM collector_attempts WHERE error_code IN ('citation_incomplete', 'recording_failed') LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '079 rollback refused: collector attempts with failure code citation_incomplete or recording_failed exist';
        END IF;
    END IF;

    -- 075 的失败码 CHECK，逐字恢复；只在它仍是 079 放宽后的定义时执行（可重放）。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%recording_failed%') THEN
        ALTER TABLE collector_attempts
            DROP CHECK ck_collector_attempts_failure_code,
            ADD CONSTRAINT ck_collector_attempts_failure_code CHECK (
                (event_kind = 'failed') = (error_code IS NOT NULL)
                AND (error_code IS NULL OR error_code IN ('login_required', 'region_restricted', 'challenge_required', 'rate_limited',
                    'page_contract_changed', 'page_contract_unverified', 'collection_timeout', 'browser_failed', 'operator_archived',
                    'emulator_rejected', 'contract_changed', 'contract_unverified', 'version_mismatch', 'device_offline', 'app_crashed',
                    'answer_mode_unconfirmed')));
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'inventory_revision') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN inventory_revision;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_failed') THEN
        ALTER TABLE collector_app_device_attempts DROP INDEX ix_app_device_binding_failed;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_phase') THEN
        ALTER TABLE collector_app_device_attempts DROP COLUMN failure_phase;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_detail') THEN
        ALTER TABLE collector_app_device_attempts DROP COLUMN failure_detail;
    END IF;
END//
DELIMITER ;
CALL jogeoai_079_app_collector_wait_rollback();
DROP PROCEDURE jogeoai_079_app_collector_wait_rollback;
