-- 077_admin_view_sessions.sql
-- 系统管理员的跨租户只读视角（Trellis 12-12-admin-view-backend，design.md §3）：管理员在后台创建一条 60 分钟的视图会话，
-- 之后带 X-Admin-View-Tenant-Id 请求头读取目标租户的放行接口；视图会话是只读查看权的唯一来源。
-- 只做加法：新建 admin_view_sessions 一张表；不修改任何已有表或数据。审计的 impersonation 目标类型在 072 的 CHECK 里已经合法，不改审计表。
--   admin_view_sessions（每次创建或续期一行）
--     id：主键（BINARY(16)），也是审计记录（impersonation.view_start / impersonation.view_end）的目标 ID；
--     admin_user_id：操作的系统管理员（auth_users.id）；tenant_id：被查看的租户（tenants.id）；
--     site_id：进入时所在的品牌（sites.id，可空，只记录入口，不限制可看的品牌）；
--       三列都不建外键（与 045、072、073 一致，应用账号不需要 REFERENCES 权限）；
--     reason：进入或续期时填写的原因（去掉首尾空白后 1–500 字符），审计行的 reason 列存同一个值；
--     created_at、expires_at：应用时钟写入的 UTC 时间，expires_at = created_at + 60 分钟，不随请求延长；
--     ended_at、end_reason：主动结束为 ended；被同一管理员对同一租户的新会话取代为 renewed；
--       过期后再次创建时顺手关闭为 expired。过期但没人再创建的行保持 ended_at 为空，靠 expires_at 判为无效；
--     open_key：生成列，未结束时等于 tenant_id、否则为空；唯一键 (admin_user_id, open_key) 保证同一管理员对同一租户最多一条
--       未结束的行（写法与 023 的 active_key 相同），每个带只读头的请求也按这个键查找。
--   一行有效的条件：ended_at IS NULL AND expires_at > 当前时间（应用时钟）。
-- 前置：无（不引用其他表；API 读取时与 tenants 联查，tenants 来自 001）。
-- 应用账号即可执行（不需要 root）；手动执行于 001–076 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。可重放：CREATE TABLE IF NOT EXISTS；已存在时不做任何修改。
-- 预检：SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'admin_view_sessions';
-- 发布顺序：先执行本迁移 → 发布 API（Worker 不读写这张表，不需要同时发布）→ 最后发布前端。
-- 未执行本迁移时：POST /api/v1/admin/view-sessions 与 POST /api/v1/admin/view-sessions/{viewSessionId}/end 返回
--   503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED；带 X-Admin-View-Tenant-Id 的请求先做不读库的判断（未登录 401、非系统管理员 403、
--   同时带 X-Tenant-Id 或请求头格式错误 400），到读库这一步才返回 503；不带这个请求头的请求不受影响。
-- 可选清理（不自动执行；审计记录不受影响）：
--   DELETE FROM admin_view_sessions WHERE created_at < UTC_TIMESTAMP(6) - INTERVAL 180 DAY;
-- 回滚：db/migrations/rollback/077_admin_view_sessions_rollback.sql（删表，视图会话记录随之丢失，审计记录保留；执行前必须先备份）。

CREATE TABLE IF NOT EXISTS admin_view_sessions (
    id BINARY(16) NOT NULL PRIMARY KEY,
    admin_user_id BINARY(16) NOT NULL,
    tenant_id BINARY(16) NOT NULL,
    site_id BINARY(16) NULL,
    reason VARCHAR(500) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    ended_at DATETIME(6) NULL,
    end_reason VARCHAR(16) NULL,
    open_key BINARY(16) GENERATED ALWAYS AS (CASE WHEN ended_at IS NULL THEN tenant_id ELSE NULL END) STORED,
    UNIQUE KEY uq_admin_view_sessions_open (admin_user_id, open_key),
    KEY ix_admin_view_sessions_tenant_created (tenant_id, created_at),
    KEY ix_admin_view_sessions_expiry (expires_at),
    CONSTRAINT ck_admin_view_sessions_dates CHECK (expires_at > created_at),
    CONSTRAINT ck_admin_view_sessions_reason CHECK (CHAR_LENGTH(TRIM(reason)) BETWEEN 1 AND 500),
    CONSTRAINT ck_admin_view_sessions_end CHECK ((ended_at IS NULL) = (end_reason IS NULL)),
    CONSTRAINT ck_admin_view_sessions_end_reason CHECK (end_reason IS NULL OR end_reason IN ('ended', 'renewed', 'expired'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
