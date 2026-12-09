-- 068_collector_runtime_settings.sql
-- 采集端运行参数（Trellis 12-09-zero-touch-heartbeat-interval，design.md §2）：心跳间隔与网页探测间隔由系统管理员在后台设置。
-- 只做加法：新建全局单行表 collector_runtime_settings，给 collector_app_nodes 加两个可空列；不修改任何已有数据。
--   collector_runtime_settings（固定一行，id = 1）
--     heartbeat_interval_seconds：心跳间隔（秒），默认 60，范围 15–300。作用于 App 终端的全量上报、网页终端的在线心跳与读取绑定；
--     web_probe_interval_seconds：网页探测间隔（秒），默认 120，范围 60–300，不随心跳间隔变化；
--     updated_by：最后修改的系统管理员（auth_users.id），不建外键；种子行为 NULL；
--     updated_at：最后修改时间（UTC）。
--   collector_app_nodes
--     reported_heartbeat_seconds / reported_web_probe_seconds：终端自报正在使用的两个间隔；旧采集端不上报，保持 NULL。
-- 服务端的新鲜度阈值由这两个值推算（见 Jogeoai.Domain.CollectorRuntimeSettings）：两个值都是默认值时，安卓网页侧的阈值与本迁移之前相同；
--   终端失联阈值是 max(AppChannel:TerminalStaleSeconds, 180)，配置值不低于 180（默认 180）时与之前相同，低于 180 时为 180。
-- 每次修改另记一条 collector_app_events（event_kind = 'runtime_settings_changed'，detail 含旧值与新值）；该表没有事件种类白名单，不需要改约束。
-- 种子：一行默认值。INSERT IGNORE：可重放，不覆盖管理员的修改。两个 ALTER 由 information_schema 判断，已存在时跳过。
-- 前置：049（collector_app_nodes、collector_app_events）；缺少时拒绝执行，不建表、不加列。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_068_collector_runtime_settings 会留在库里；补齐 049 后重放时先被删除。）
-- 应用账号即可执行（不需要 root）；手动执行于 001–067 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（两个进程都读取这两个值；此时仍是默认值：安卓网页侧的设备与探测
--   新鲜度仍是 300 秒；终端失联阈值是 max(AppChannel:TerminalStaleSeconds, 180)，只有配置值低于 180 的环境会从配置值变为 180）
--   → 发布前端 → 最后升级采集端。
-- 未执行本迁移时：所有读取按默认值 60 / 120 运行（阈值同上：网页侧 300 秒，终端失联 max(配置值, 180)），采集接口照常工作；
--   只有管理接口 GET / PUT /api/v1/admin/collector-runtime-settings 返回 503 COLLECTOR_RUNTIME_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/068_collector_runtime_settings_rollback.sql（删表、删两列；回滚后等价于两个默认值）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_068_collector_runtime_settings//
CREATE PROCEDURE jogeoai_068_collector_runtime_settings()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '068 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 068 requires migration 049';
    END IF;

    CREATE TABLE IF NOT EXISTS collector_runtime_settings (
        id TINYINT NOT NULL,
        heartbeat_interval_seconds INT NOT NULL DEFAULT 60,
        web_probe_interval_seconds INT NOT NULL DEFAULT 120,
        updated_by BINARY(16) NULL,
        updated_at DATETIME(6) NOT NULL,
        PRIMARY KEY (id),
        CONSTRAINT ck_collector_runtime_settings_singleton CHECK (id = 1),
        CONSTRAINT ck_collector_runtime_settings_heartbeat CHECK (heartbeat_interval_seconds BETWEEN 15 AND 300),
        CONSTRAINT ck_collector_runtime_settings_web_probe CHECK (web_probe_interval_seconds BETWEEN 60 AND 300)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    INSERT IGNORE INTO collector_runtime_settings (id, updated_by, updated_at) VALUES (1, NULL, UTC_TIMESTAMP(6));

    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'reported_heartbeat_seconds') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN reported_heartbeat_seconds INT NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'reported_web_probe_seconds') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN reported_web_probe_seconds INT NULL;
    END IF;
END//
DELIMITER ;
CALL jogeoai_068_collector_runtime_settings();
DROP PROCEDURE jogeoai_068_collector_runtime_settings;
