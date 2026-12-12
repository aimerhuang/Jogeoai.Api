-- rollback/077_admin_view_sessions_rollback.sql
-- 回滚 077_admin_view_sessions.sql：删除 admin_view_sessions 表。全部视图会话记录一并丢失且无法恢复；正在进行的只读视角随之失效。
-- 审计记录（admin_audit_events 里 target_type = 'impersonation' 的行）保留，不受影响。
-- 执行前必须先备份并列明对象、取得确认：
--   SELECT COUNT(*) AS sessions, MIN(created_at) AS first_at, MAX(created_at) AS last_at,
--          SUM(ended_at IS NULL AND expires_at > UTC_TIMESTAMP(6)) AS usable
--   FROM admin_view_sessions;
--   备份示例（应用账号即可）：mysqldump --default-character-set=utf8mb4 --single-transaction <库名> admin_view_sessions > admin_view_sessions_backup.sql
-- 回滚后新版 API 自动退回未迁移行为：两个视图会话接口与到达读库一步的只读视角请求返回 503 ADMIN_VIEW_SCHEMA_NOT_MIGRATED，
--   不带 X-Admin-View-Tenant-Id 的请求不受影响。因此可以先回滚数据库、再回退代码；旧版代码不读写这张表。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DROP TABLE IF EXISTS admin_view_sessions;
