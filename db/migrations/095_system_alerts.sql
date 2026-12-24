-- 095_system_alerts.sql
-- 后台「系统告警」（Trellis 12-24-admin-system-alerts，design.md）：系统故障类告警只给系统管理员看，不再显示给普通用户。
--   1. 新建 system_alerts：同类告警（来源 + 请求方法 + 路由模板 + 状态码 + 错误码）只有一行，重复发生累加 occurrences。
--      fingerprint：上述五项的 SHA-256；seq：自增，与 last_seen_at 一起作为分页游标；
--      route：路由模板，不含真实标识与查询参数；message：固定文案（最多 300 字）；exception_type：未捕获异常的类型名，不存异常消息；
--      last_tenant_id / last_site_id：最近一次受影响的团队与品牌，不建外键（删除团队不影响告警）；
--      resolved_*：最近一次处理；已处理的告警在处理之后再次发生时 status 自动改回 open。
--   2. admin_audit_events 的 CHECK ck_admin_audit_events_target_type 先删再加，增加 'system_alert'（保留 078 的全部现有值）。
-- 前置：072（审计表）。缺少时拒绝执行。不依赖 093 / 094。
-- 执行账号：应用账号即可。手动执行，mysql 客户端加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS，CHECK 先查 information_schema。
-- 发布顺序：先执行本迁移 → 再发布 API 与 Worker（两者先后不限）→ 重新生成前端类型并发布前端。
-- 未执行本迁移时：后台告警接口返回 503 SYSTEM_ALERT_SCHEMA_NOT_MIGRATED；告警不落库，只记一条警告日志；其他功能不受影响。
-- 回滚：db/migrations/rollback/095_system_alerts_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_095_system_alerts//
CREATE PROCEDURE jogeoai_095_system_alerts()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '095 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'admin_audit_events') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '095 requires migration 072';
    END IF;

    -- 1. 告警表。
    CREATE TABLE IF NOT EXISTS system_alerts (
        seq BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
        id BINARY(16) NOT NULL,
        fingerprint BINARY(32) NOT NULL,
        source VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        severity VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'open',
        code VARCHAR(80) NOT NULL,
        message VARCHAR(300) NULL,
        http_method VARCHAR(10) NULL,
        route VARCHAR(255) NULL,
        http_status SMALLINT UNSIGNED NULL,
        exception_type VARCHAR(160) NULL,
        occurrences BIGINT UNSIGNED NOT NULL,
        first_seen_at DATETIME(6) NOT NULL,
        last_seen_at DATETIME(6) NOT NULL,
        last_tenant_id BINARY(16) NULL,
        last_site_id BINARY(16) NULL,
        resolved_at DATETIME(6) NULL,
        resolved_by BINARY(16) NULL,
        resolution_note VARCHAR(500) NULL,
        UNIQUE KEY ux_system_alerts_id (id),
        UNIQUE KEY ux_system_alerts_fingerprint (fingerprint),
        KEY ix_system_alerts_status (status, last_seen_at, seq),
        KEY ix_system_alerts_last_seen (last_seen_at, seq),
        CONSTRAINT ck_system_alerts_source CHECK (source IN ('api', 'analysis')),
        CONSTRAINT ck_system_alerts_severity CHECK (severity IN ('error', 'warning')),
        CONSTRAINT ck_system_alerts_status CHECK (status IN ('open', 'resolved')),
        CONSTRAINT ck_system_alerts_occurrences CHECK (occurrences > 0),
        CONSTRAINT ck_system_alerts_seen CHECK (first_seen_at <= last_seen_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 2. 审计目标类型白名单。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%system\_alert%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'admin_audit_events' AND constraint_name = 'ck_admin_audit_events_target_type') THEN
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
        END IF;
        ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
            ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
             'collector', 'public_ranking', 'citation_domain', 'system_alert'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_095_system_alerts();
DROP PROCEDURE jogeoai_095_system_alerts;
