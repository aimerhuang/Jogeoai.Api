-- 086_app_answer_screenshots.sql
-- App 回答长截图存证（Trellis 12-16-app-screenshot-api，父任务 12-16-app-answer-long-screenshot；design.md §3）。只做加法，
-- 不修改 visibility_checks、collector_result_submissions 或任何已有数据。
--   1. app_answer_screenshots：一条 App 回答（visibility_checks 一行）最多一张长截图存证，主键 check_id。
--        tenant_id：检测所属租户（读取时与 visibility_checks.tenant_id 一起核对）；
--        collector_task_id / lease_version / node_id：被接受的那次结果提交（上传按它定位，节点即上传节点）；
--        sha256：文件的 SHA-256（小写十六进制），必然等于 visibility_checks.result_metadata.$.app.screenshotSha256；
--        content_type：按文件头判定的格式（image/png、image/jpeg、image/webp）；byte_size：字节数（1–20 MiB）；
--        width / height：像素宽高（宽 1–4096、高 1–30000）；storage_key：对象键 app-screenshots/{tenantId:N}/{checkId:N}；
--        stored_at：写入时间（UTC）。
--      状态不落库：检测的 app.screenshotSha256 为空是 none，有哈希没有本表的行是 pending，有行是 stored。历史回答不回填。
--      外键 check_id → visibility_checks (id)（BINARY(16) 主键，见 002）。不建指向 collector_tasks 的外键：只做定位记录。
-- 前置：002（visibility_checks）、003（collector_result_submissions）、049（App 采集渠道）。缺少时拒绝执行。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_086_app_answer_screenshots 会留在库里；补齐前置后重放时先被删除。）
-- 执行账号：应用账号即可（不建触发器）。手动执行于 001–085 之后，mysql 客户端加 --default-character-set=utf8mb4；
--   API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS（CHECK 写在建表语句里，随表一次建好），已完成的步骤跳过。
-- 预检（只读，执行前后各查一次）：
--   SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'app_answer_screenshots';
--   SELECT column_type, column_key FROM information_schema.columns WHERE table_schema = DATABASE()
--     AND table_name = 'visibility_checks' AND column_name = 'id';   -- 期望 binary(16) / PRI
-- 发布顺序：先执行本迁移 → 发布 API（Worker 不读写本表，不需要发布）→ 核对网关对
--   PUT /internal/collector/app/results/{taskId}/screenshot 的请求体上限 ≥ 21 MiB → 升级采集端 → 重新生成前端类型并发布前端。
--   对象文件写入现有对象存储（Knowledge:Storage，本地目录或 S3 桶），永久保留；按「每条 App 回答约 1–5 MiB × 每日回答量」评估容量。
-- 未执行本迁移时：上传接口与截图读取接口返回 503 APP_SCREENSHOT_SCHEMA_NOT_MIGRATED；回答详情的 screenshot 为 null，
--   其余字段、结果入库（results）、积分结算与统计不受影响。
-- 回滚：db/migrations/rollback/086_app_answer_screenshots_rollback.sql（执行前先做只读统计，见回滚脚本说明）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_086_app_answer_screenshots//
CREATE PROCEDURE jogeoai_086_app_answer_screenshots()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '086 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'visibility_checks' AND column_name = 'id' AND column_type = 'binary(16)' AND column_key = 'PRI')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_result_submissions')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_nodes')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'visibility_checks' AND column_name = 'app_binding_id') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 086 requires migrations 002, 003 and 049';
    END IF;

    -- 1. 长截图存证。这是本迁移的唯一一步。
    CREATE TABLE IF NOT EXISTS app_answer_screenshots (
        check_id BINARY(16) NOT NULL PRIMARY KEY,
        tenant_id BINARY(16) NOT NULL,
        collector_task_id BINARY(16) NOT NULL,
        lease_version INT NOT NULL,
        node_id VARCHAR(128) NOT NULL,
        sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        content_type VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        byte_size INT UNSIGNED NOT NULL,
        width INT UNSIGNED NOT NULL,
        height INT UNSIGNED NOT NULL,
        storage_key VARCHAR(96) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        stored_at DATETIME(6) NOT NULL,
        KEY ix_app_answer_screenshots_tenant (tenant_id, stored_at),
        CONSTRAINT fk_app_answer_screenshots_check FOREIGN KEY (check_id) REFERENCES visibility_checks (id),
        CONSTRAINT ck_app_answer_screenshots_type CHECK (content_type IN ('image/png', 'image/jpeg', 'image/webp')),
        CONSTRAINT ck_app_answer_screenshots_size CHECK (byte_size BETWEEN 1 AND 20971520),
        CONSTRAINT ck_app_answer_screenshots_dims CHECK (width BETWEEN 1 AND 4096 AND height BETWEEN 1 AND 30000),
        CONSTRAINT ck_app_answer_screenshots_sha CHECK (sha256 REGEXP '^[0-9a-f]{64}$')
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
END//
DELIMITER ;
CALL jogeoai_086_app_answer_screenshots();
DROP PROCEDURE jogeoai_086_app_answer_screenshots;
