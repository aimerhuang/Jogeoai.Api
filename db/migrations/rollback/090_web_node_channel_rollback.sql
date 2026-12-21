-- rollback/090_web_node_channel_rollback.sql
-- 回滚 090_web_node_channel.sql：账号唯一键恢复为 (platform_code, account_label)，删除 090 补的 ix_collector_app_bindings_platform
--   与 collector_app_bindings.channel，
--   ck_android_web_executor 恢复为只允许 'android_browser'。
-- 拒绝执行的情况（不自动删除任何数据）：存在 channel='web' 的绑定，或存在 required_web_executor='web_node' 的任务。
--   这些行须先按发布说明处理（列明对象、取得确认后再停用或清理），本脚本不代为处理。
-- 回滚顺序：先停用网页节点 → 同时回滚 API / Worker → 处理网页绑定与 web_node 任务 → 执行本脚本。
-- 执行前只读核对：
--   SELECT COUNT(*) FROM collector_app_bindings WHERE channel = 'web';
--   SELECT COUNT(*) FROM collector_tasks WHERE required_web_executor = 'web_node';
-- 手动执行，应用账号即可，mysql 客户端加 --default-character-set=utf8mb4。可重放：已回滚的步骤跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_090_web_node_channel_rollback//
CREATE PROCEDURE jogeoai_090_web_node_channel_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '090 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND column_name = 'channel') THEN
        IF EXISTS (SELECT 1 FROM collector_app_bindings WHERE channel = 'web') THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '090 rollback refused: web bindings exist';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM collector_tasks WHERE required_web_executor = 'web_node') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '090 rollback refused: web_node tasks exist';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND index_name = 'uq_collector_app_bindings_account'
            AND column_name = 'channel') THEN
        ALTER TABLE collector_app_bindings DROP INDEX uq_collector_app_bindings_account,
            ADD UNIQUE KEY uq_collector_app_bindings_account (platform_code, account_label);
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND index_name = 'ix_collector_app_bindings_platform') THEN
        ALTER TABLE collector_app_bindings DROP INDEX ix_collector_app_bindings_platform;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collector_app_bindings_channel') THEN
        ALTER TABLE collector_app_bindings DROP CHECK ck_collector_app_bindings_channel;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND column_name = 'channel') THEN
        ALTER TABLE collector_app_bindings DROP COLUMN channel;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_android_web_executor' AND check_clause LIKE '%web\_node%') THEN
        ALTER TABLE collector_tasks DROP CHECK ck_android_web_executor,
            ADD CONSTRAINT ck_android_web_executor
            CHECK (required_web_executor IS NULL OR required_web_executor = 'android_browser');
    END IF;
END//
DELIMITER ;

CALL jogeoai_090_web_node_channel_rollback();
DROP PROCEDURE IF EXISTS jogeoai_090_web_node_channel_rollback;
