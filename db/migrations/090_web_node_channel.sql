-- 090_web_node_channel.sql
-- 网页采集重做 T4（collector/docs/12-19-web-camoufox-cn/prd.md）：网页节点复用 App 渠道的节点、绑定、领取、结果与长截图链路。
-- 只做加法，不修改已有数据：
--   1. collector_tasks.required_web_executor 的 CHECK 增加 'web_node'（原只允许 'android_browser'，见 066）。
--      'web_node' 任务：channel='consumer_web'、provider domestic_collector，由网页节点（App 节点协议）领取；
--      旧桌面网页链路（/internal/collector/*）只领取 required_web_executor IS NULL 的任务，互不抢单。
--   2. collector_app_bindings.channel：'app'（默认，全部现有绑定）或 'web'（网页节点上的一个浏览器账号 × 平台）。
--   3. 账号唯一键 uq_collector_app_bindings_account 由 (platform_code, account_label) 改为
--      (channel, platform_code, account_label)：App 与网页账号别名互不冲突；同一渠道内规则不变。
--      先补普通索引 ix_collector_app_bindings_platform (platform_code)：旧唯一键同时承担 platform_code 外键的索引。
-- 前置：049（App 采集渠道）、066（required_web_executor）。缺少时拒绝执行。
-- 执行账号：应用账号即可（不建触发器）。按编号在 089 之后手动执行（090 只依赖 049、066，未执行 089 的库也可执行），mysql 客户端加 --default-character-set=utf8mb4；
--   API / Worker 启动不会执行本文件。
-- 可重放：每一步先查 information_schema，已完成则跳过。
-- 预检（只读，执行前后各查一次）：
--   SELECT check_clause FROM information_schema.check_constraints
--     WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_android_web_executor';
--   SELECT column_name, column_default FROM information_schema.columns
--     WHERE table_schema = DATABASE() AND table_name = 'collector_app_bindings' AND column_name = 'channel';
-- 发布顺序：先执行本迁移 → 同时发布 API / Worker → 启用网页节点（采集端 collector:web:serve）。
-- 未执行本迁移时：新代码把网页绑定上报与网页运行发起拒绝为 503 WEB_NODE_SCHEMA_NOT_MIGRATED，App 渠道不受影响。
-- 回滚：db/migrations/rollback/090_web_node_channel_rollback.sql（存在网页绑定或 web_node 任务时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_090_web_node_channel//
CREATE PROCEDURE jogeoai_090_web_node_channel()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '090 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND column_name = 'required_web_executor') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 090 requires migrations 049 and 066';
    END IF;

    -- 1. 允许 web_node 执行器。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_android_web_executor' AND check_clause LIKE '%web\_node%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
                AND constraint_name = 'ck_android_web_executor') THEN
            ALTER TABLE collector_tasks DROP CHECK ck_android_web_executor;
        END IF;
        ALTER TABLE collector_tasks ADD CONSTRAINT ck_android_web_executor
            CHECK (required_web_executor IS NULL OR required_web_executor IN ('android_browser', 'web_node'));
    END IF;

    -- 2. 绑定渠道。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND column_name = 'channel') THEN
        ALTER TABLE collector_app_bindings
            ADD channel VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'app' AFTER platform_code,
            ADD CONSTRAINT ck_collector_app_bindings_channel CHECK (channel IN ('app', 'web'));
    END IF;

    -- 3. 账号唯一键加入渠道。旧唯一键 (platform_code, account_label) 同时是外键 fk_collector_app_bindings_platform 所用的索引，
    --    新唯一键以 channel 开头不能替它，所以先补一个只含 platform_code 的普通索引，再替换唯一键。
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND index_name = 'ix_collector_app_bindings_platform') THEN
        ALTER TABLE collector_app_bindings ADD KEY ix_collector_app_bindings_platform (platform_code);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND index_name = 'uq_collector_app_bindings_account'
            AND column_name = 'channel') THEN
        IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
                AND table_name = 'collector_app_bindings' AND index_name = 'uq_collector_app_bindings_account') THEN
            ALTER TABLE collector_app_bindings DROP INDEX uq_collector_app_bindings_account,
                ADD UNIQUE KEY uq_collector_app_bindings_account (channel, platform_code, account_label);
        ELSE
            ALTER TABLE collector_app_bindings
                ADD UNIQUE KEY uq_collector_app_bindings_account (channel, platform_code, account_label);
        END IF;
    END IF;
END//
DELIMITER ;

CALL jogeoai_090_web_node_channel();
DROP PROCEDURE IF EXISTS jogeoai_090_web_node_channel;
