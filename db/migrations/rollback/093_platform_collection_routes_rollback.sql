-- rollback/093_platform_collection_routes_rollback.sql
-- 回滚 093_platform_collection_routes.sql：删除主备设置、切换设置、网页端平台暂停、转备用记录、旧配置转换用的六张表（共 10 张），
--   以及 collector_tasks 的 7 列 2 个索引、collector_app_device_attempts 的 4 列 1 个索引。
-- 平时不需要执行：093 的表和列对旧版没有影响，回退代码时可以保留；只在彻底移除本功能时执行。
-- 拒绝执行的情况（不自动处理任何数据）：
--   1. 旧配置仍处于已转换状态（platform_conversion_state.status = 'converted'）：先执行 094 的回滚，否则转换前的原值会丢失。
--   2. 还有在途的国内平台任务：collector_tasks.route_version 非空，状态为 pending / leased / collecting / retryable_failed。
-- 丢失且无法重建的内容：管理员改过的主备设置与切换时刻、网页端平台暂停、转备用记录、各次采集的引用判定、清单确认与转换前原值。
--   回答、检测、积分流水与审计日志不受影响。执行前请备份这些表并取得确认。
-- 执行顺序：停新 API / Worker → 094 回滚 → 启动回滚版本 → 确认没有在途的国内平台任务 → 执行本脚本。
-- 执行前只读核对：
--   SELECT status, converted_at, rolled_back_at FROM platform_conversion_state;
--   SELECT status, COUNT(*) FROM collector_tasks WHERE route_version IS NOT NULL GROUP BY status;
--   SELECT COUNT(*) FROM collector_task_transfers;
--   SELECT platform_code, MAX(version) FROM platform_collection_routes GROUP BY platform_code;
-- 手动执行，应用账号即可，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_093_platform_collection_routes_rollback//
CREATE PROCEDURE jogeoai_093_platform_collection_routes_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '093 rollback requires a selected database';
    END IF;

    -- 前提检查：通过后才做任何修改。
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'platform_conversion_state') THEN
        IF EXISTS (SELECT 1 FROM platform_conversion_state WHERE status = 'converted') THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '093 rollback refused: the configuration is converted, run the 094 rollback first';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND column_name = 'route_version') THEN
        IF EXISTS (SELECT 1 FROM collector_tasks WHERE route_version IS NOT NULL
                AND status IN ('pending', 'leased', 'collecting', 'retryable_failed') LIMIT 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '093 rollback refused: in-flight domestic platform tasks exist';
        END IF;
    END IF;

    -- 与执行顺序相反：先索引和列，后表。
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_leased') THEN
        ALTER TABLE collector_app_device_attempts DROP INDEX ix_app_device_binding_leased;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'citations_displayed') THEN
        ALTER TABLE collector_app_device_attempts
            DROP COLUMN citations_displayed, DROP COLUMN citations_usable, DROP COLUMN citation_verdict, DROP COLUMN citation_basis;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND index_name = 'ix_collector_tasks_switch') THEN
        ALTER TABLE collector_tasks DROP INDEX ix_collector_tasks_switch, DROP INDEX ix_collector_tasks_tenant_deadline;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND column_name = 'route_version') THEN
        ALTER TABLE collector_tasks
            DROP COLUMN route_version, DROP COLUMN route_primary, DROP COLUMN route_backup, DROP COLUMN route_role,
            DROP COLUMN route_reason, DROP COLUMN switch_at, DROP COLUMN citation_rule;
    END IF;

    DROP TABLE IF EXISTS platform_conversion_schedules, platform_conversion_team_cells, platform_conversion_prompt_scopes,
        platform_conversion_targets, platform_conversion_confirmations, platform_conversion_state,
        collector_task_transfers, collector_web_platform_states, platform_collection_settings, platform_collection_routes;
END//
DELIMITER ;
CALL jogeoai_093_platform_collection_routes_rollback();
DROP PROCEDURE jogeoai_093_platform_collection_routes_rollback;
