-- 070 的表结构回滚。先回退 API / Worker 代码并执行 070_android_web_shared_bindings_rollback_data.sql，再执行本文件。
-- 只在以下条件都满足时动手，否则报错退出、不改任何东西：
--   没有终端上报的绑定（source = 'node'）、没有共享绑定（shared 或 tenant_id / site_id 为空）；
--   每条绑定的账号在桌面账号池（collector_session_profiles）里仍有原行；
--   没有定向到绑定的任务（collector_tasks.web_target_binding_id 非空）；
--   路由里没有 on（先执行数据回滚脚本）。
-- 有尝试记录引用的绑定不删：本脚本不删除任何绑定行，只把表结构恢复为 067 的形态。
-- 070 之后写入新账号表的状态、配额、冷却与限流连击数不会写回桌面账号池；旧代码按桌面账号池里的原值运行。
-- 被 070 合并掉的重复绑定不会恢复（其尝试记录已改指保留行）。
-- 预检：
--   SELECT source, shared, tenant_id IS NULL, COUNT(*) FROM collector_android_web_bindings GROUP BY 1, 2, 3;
--   SELECT COUNT(*) FROM collector_tasks WHERE web_target_binding_id IS NOT NULL;
--   SELECT mode, COUNT(*) FROM collector_android_web_routes GROUP BY mode;
-- 执行账号：应用账号即可。可重放：每一步先查 information_schema。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_070_android_web_shared_bindings_rollback//
CREATE PROCEDURE jogeoai_070_android_web_shared_bindings_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '070 rollback requires a selected database';
    END IF;

    -- 先检查，全部通过后才改表结构。
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND column_name = 'shared') THEN
        IF EXISTS (SELECT 1 FROM collector_android_web_bindings
                   WHERE source = 'node' OR shared OR tenant_id IS NULL OR site_id IS NULL) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Node-reported or shared Android web bindings exist; keep the 070 schema';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM collector_android_web_bindings b
               WHERE NOT EXISTS (SELECT 1 FROM collector_session_profiles p WHERE p.id = b.account_id)) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Android web bindings use accounts outside the desktop pool; keep the 070 schema';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'web_target_binding_id') THEN
        IF EXISTS (SELECT 1 FROM collector_tasks WHERE web_target_binding_id IS NOT NULL) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Targeted Android web verification tasks exist; keep the 070 schema';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM collector_android_web_routes WHERE mode = 'on') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Routes in mode on exist; run the 070 data rollback first';
    END IF;

    -- 账号外键改回桌面账号池。
    IF EXISTS (SELECT 1 FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND constraint_name = 'fk_android_web_binding_account') THEN
        ALTER TABLE collector_android_web_bindings DROP FOREIGN KEY fk_android_web_binding_account;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.key_column_usage WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND column_name = 'account_id'
        AND referenced_table_name = 'collector_session_profiles') THEN
        ALTER TABLE collector_android_web_bindings
            ADD CONSTRAINT fk_android_web_binding_profile FOREIGN KEY (account_id) REFERENCES collector_session_profiles (id);
    END IF;

    -- 唯一键改回按品牌。070 的新唯一键以 (node_id, device_id) 开头，MySQL 因此删掉了设备外键原先隐式建立的索引 node_id，
    -- 删新唯一键之前先把它补回来，否则设备外键没有可用索引（错误 1553）。
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND index_name = 'uq_android_web_device_platform') THEN
        IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_android_web_bindings' AND index_name = 'node_id') THEN
            ALTER TABLE collector_android_web_bindings ADD KEY node_id (node_id, device_id);
        END IF;
        ALTER TABLE collector_android_web_bindings
            ADD UNIQUE KEY uq_android_web_scope (site_id, node_id, device_id, platform_code),
            DROP INDEX uq_android_web_device_platform;
    END IF;

    -- 绑定的新增列。
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND constraint_name = 'ck_android_web_binding_owner') THEN
        ALTER TABLE collector_android_web_bindings DROP CHECK ck_android_web_binding_owner;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND constraint_name = 'ck_android_web_binding_source') THEN
        ALTER TABLE collector_android_web_bindings DROP CHECK ck_android_web_binding_source;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND column_name = 'shared') THEN
        ALTER TABLE collector_android_web_bindings
            DROP COLUMN shared, DROP COLUMN source, DROP COLUMN approved_at, DROP COLUMN declared_at, DROP COLUMN undeclared_at,
            DROP COLUMN last_session_loss_at, DROP COLUMN verify_attempts, DROP COLUMN verify_next_at, DROP COLUMN verify_failed_at,
            DROP COLUMN verify_failed_stage, DROP COLUMN verify_source_status,
            MODIFY tenant_id BINARY(16) NOT NULL,
            MODIFY site_id BINARY(16) NOT NULL;
    END IF;

    -- 路由 CHECK 恢复为三种模式。
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_routes' AND constraint_name = 'ck_android_web_route_mode_on') THEN
        ALTER TABLE collector_android_web_routes DROP CHECK ck_android_web_route_mode_on;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_routes' AND constraint_name = 'ck_android_web_route_mode') THEN
        ALTER TABLE collector_android_web_routes
            ADD CONSTRAINT ck_android_web_route_mode CHECK (mode IN ('off', 'qualification', 'pilot'));
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'web_target_binding_id') THEN
        ALTER TABLE collector_tasks DROP COLUMN web_target_binding_id;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND constraint_name = 'ck_android_web_circuit_cooldown') THEN
        ALTER TABLE collector_android_web_circuits DROP CHECK ck_android_web_circuit_cooldown;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND column_name = 'rate_limit_cooldown_base_seconds') THEN
        ALTER TABLE collector_android_web_circuits
            DROP COLUMN rate_limit_cooldown_base_seconds, DROP COLUMN rate_limit_cooldown_max_seconds;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND constraint_name = 'ck_collector_app_nodes_web_report') THEN
        ALTER TABLE collector_app_nodes DROP CHECK ck_collector_app_nodes_web_report;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'web_report_summary') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN web_report_summary;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'web_protocol') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN web_protocol;
    END IF;

    DROP TABLE IF EXISTS collector_android_web_accounts;
END//
DELIMITER ;
CALL jogeoai_070_android_web_shared_bindings_rollback();
DROP PROCEDURE jogeoai_070_android_web_shared_bindings_rollback;
