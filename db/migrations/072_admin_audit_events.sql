-- 072_admin_audit_events.sql
-- 统一后台审计日志（Trellis 12-10-admin-audit-log，design.md §2）：系统管理员的后台写操作各追加一条记录，供 GET /api/v1/admin/audit-logs 查询。
-- 只做加法：新建只追加表 admin_audit_events；不修改任何已有表或数据。069 已被另一任务预留，因此编号为 072。
--   admin_audit_events
--     seq：自增序号，分页游标与排序依据（倒序翻页时新写入的记录不会出现在后续页）；
--     id：对外事件标识（BINARY(16)）；created_at：写入时间（UTC，DATETIME(6)）；
--     actor_user_id：操作的系统管理员（auth_users.id），不建外键：删除用户不影响审计；
--     action：动作码，如 credit.grant、plan_code.revoke、feature_flag.model_visibility.set；
--     target_type / target_id：目标类型（白名单见 CHECK）与目标标识（引擎名、套餐编码是字符串，因此 target_id 为 VARCHAR）；
--     tenant_id：关联租户，全局操作为 NULL；不建外键；
--     reason：操作原因（最多 500 字符）；client_ip / user_agent：客户端 IP 与 User-Agent（截断到 512）；
--     before_json / after_json：变更前后的白名单摘要（各 16KB 上限）。不得写入密码、会话 Token、卡密明文 / 哈希 / 末 4 位或 Provider 凭据。
-- 只追加只靠代码保证（AdminAuditWriter 只有 INSERT，AdminAuditStore 只有 SELECT）；不使用触发器或账号权限（需要 root）。
-- 应用账号即可执行（不需要 root）；手动执行，mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 前置：无（不引用其他表）。可重放：CREATE TABLE IF NOT EXISTS；已存在时不做任何修改。
-- 预检：SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_audit_events';
-- 发布顺序：先执行本迁移 → 再发布 API（7 个后台写操作从此写审计，查询接口可用）。Worker 不调用这些写方法，随下次发布带上
--   AdminAuditWriter 的 DI 注册即可，不必与 API 同时发布 → 最后重新生成前端类型。
-- 未执行本迁移时：7 个后台写操作照常成功，不写审计，每次记一条警告日志（只含动作码与目标）；
--   GET /api/v1/admin/audit-logs 返回 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
-- 回滚：db/migrations/rollback/072_admin_audit_events_rollback.sql（删表，审计数据一并丢失，执行前必须先备份）。

CREATE TABLE IF NOT EXISTS admin_audit_events (
    seq BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
    id BINARY(16) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    actor_user_id BINARY(16) NOT NULL,
    action VARCHAR(64) NOT NULL,
    target_type VARCHAR(32) NOT NULL,
    target_id VARCHAR(128) NOT NULL,
    tenant_id BINARY(16) NULL,
    reason VARCHAR(500) NULL,
    client_ip VARCHAR(45) NULL,
    user_agent VARCHAR(512) NULL,
    before_json JSON NULL,
    after_json JSON NULL,
    UNIQUE KEY ux_admin_audit_events_id (id),
    KEY ix_admin_audit_events_actor (actor_user_id, seq),
    KEY ix_admin_audit_events_tenant (tenant_id, seq),
    KEY ix_admin_audit_events_action (action, seq),
    KEY ix_admin_audit_events_target (target_type, target_id, seq),
    KEY ix_admin_audit_events_created (created_at),
    CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
        ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code')),
    CONSTRAINT ck_admin_audit_events_action CHECK (CHAR_LENGTH(TRIM(action)) BETWEEN 1 AND 64),
    CONSTRAINT ck_admin_audit_events_before_size CHECK (before_json IS NULL OR OCTET_LENGTH(before_json) <= 16384),
    CONSTRAINT ck_admin_audit_events_after_size CHECK (after_json IS NULL OR OCTET_LENGTH(after_json) <= 16384)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
