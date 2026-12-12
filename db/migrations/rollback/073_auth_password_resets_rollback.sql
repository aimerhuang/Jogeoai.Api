-- rollback/073_auth_password_resets_rollback.sql
-- 回滚 073_auth_password_resets.sql：删除 auth_password_resets 表。全部重置记录一并丢失且无法恢复；尚未使用的重置链接随之失效
-- （用户点开链接后确认接口返回 503，需要管理员在重新迁移后再次发送）。
-- 执行前必须先备份并列明对象、取得确认：
--   SELECT COUNT(*) AS resets, MIN(created_at) AS first_at, MAX(created_at) AS last_at,
--          SUM(delivered_at IS NOT NULL AND consumed_at IS NULL AND voided_at IS NULL AND expires_at > UTC_TIMESTAMP(6)) AS usable
--   FROM auth_password_resets;
--   备份示例（应用账号即可）：mysqldump --default-character-set=utf8mb4 --single-transaction <库名> auth_password_resets > auth_password_resets_backup.sql
-- 回滚后新版 API 自动退回未迁移行为：两个重置接口返回 503 PASSWORD_RESET_SCHEMA_NOT_MIGRATED，用户详情的重置信息为空，
--   禁用账号照常完成（跳过作废重置链接）。因此可以先回滚数据库、再回退代码；旧版代码不读写这张表。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DROP TABLE IF EXISTS auth_password_resets;
