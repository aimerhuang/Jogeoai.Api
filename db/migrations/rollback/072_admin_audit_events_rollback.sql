-- rollback/072_admin_audit_events_rollback.sql
-- 回滚 072_admin_audit_events.sql：删除 admin_audit_events 表。表内全部审计记录一并丢失，且无法恢复。
-- 执行前必须先备份并列明对象、取得确认：
--   SELECT COUNT(*) AS events, MIN(created_at) AS first_at, MAX(created_at) AS last_at FROM admin_audit_events;
--   备份示例（应用账号即可）：mysqldump --default-character-set=utf8mb4 --single-transaction <库名> admin_audit_events > admin_audit_events_backup.sql
-- 回滚后新版 API 自动退回未迁移行为：7 个后台写操作照常成功、不写审计并记警告日志；查询接口返回 503 ADMIN_AUDIT_SCHEMA_NOT_MIGRATED。
-- 因此可以先回滚数据库、再回退代码；旧版代码不读写这张表。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DROP TABLE IF EXISTS admin_audit_events;
