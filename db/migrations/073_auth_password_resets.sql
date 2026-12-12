-- 073_auth_password_resets.sql
-- 管理员触发的密码重置链接（Trellis 12-10-admin-user-management，design.md §2、§7）：系统管理员在后台向用户的注册邮箱发送一次性重置链接，
-- 用户凭链接设置新密码（POST /api/v1/auth/password-reset/confirm）。
-- 只做加法：新建 auth_password_resets 一张表；不修改任何已有表或数据。
--   auth_password_resets（每次触发一行）
--     id：主键（BINARY(16)）；
--     user_id：auth_users.id，不建外键（与 045、072 一致，应用账号不需要 REFERENCES 权限；源码中没有删除用户的路径，不会产生孤儿行）；
--     token_hash：令牌（32 字节随机数的 base64url）的 SHA-256 小写 hex，唯一；令牌明文与重置链接都不入库，也不进入响应、审计与日志；
--     created_at：发起时间（UTC，应用写入）；expires_at：created_at + 30 分钟；
--     delivered_at：邮件发送成功的时间；先登记、发送成功后才标记，为空的行不可用；
--     consumed_at：用户设置新密码的时间；
--     voided_at：被新链接取代、邮件发送失败或账号被禁用时作废的时间。
--   一行可用的条件：delivered_at IS NOT NULL AND consumed_at IS NULL AND voided_at IS NULL AND expires_at > 当前时间（应用时钟）。
-- 前置：008（auth_users）；缺少时拒绝执行，不建表。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_073_auth_password_resets 会留在库里；补齐 008 后重放时先被删除。）
-- 应用账号即可执行（不需要 root）；手动执行于 001–072 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。可重放：CREATE TABLE IF NOT EXISTS；已存在时不做任何修改。
-- 预检：SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'auth_password_resets';
-- 发布顺序：先执行本迁移 → 为各环境配置 Auth__PasswordReset__SiteUrl（该环境自己的前端地址，没有默认值）→ 发布 API
--   （Worker 不读写这张表，不需要发布）→ 最后重新生成前端类型。
-- 未执行本迁移时：POST /api/v1/admin/users/{userId}/password-reset 与 POST /api/v1/auth/password-reset/confirm 返回
--   503 PASSWORD_RESET_SCHEMA_NOT_MIGRATED；用户详情中的「最近一次密码重置请求」为空；禁用账号照常完成，只跳过「作废重置链接」一步；
--   其余用户管理接口不受影响。
-- 可选清理（不自动执行）：
--   DELETE FROM auth_password_resets WHERE expires_at < UTC_TIMESTAMP(6) - INTERVAL 30 DAY;
-- 回滚：db/migrations/rollback/073_auth_password_resets_rollback.sql（删表，未使用的链接随之失效；执行前必须先备份）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_073_auth_password_resets//
CREATE PROCEDURE jogeoai_073_auth_password_resets()
BEGIN
    IF DATABASE() IS NULL OR NOT EXISTS (SELECT 1 FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name = 'auth_users') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '073 requires a selected database and migration 008';
    END IF;
END//
DELIMITER ;
CALL jogeoai_073_auth_password_resets();
DROP PROCEDURE jogeoai_073_auth_password_resets;

CREATE TABLE IF NOT EXISTS auth_password_resets (
    id BINARY(16) NOT NULL PRIMARY KEY,
    user_id BINARY(16) NOT NULL,
    token_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
    created_at DATETIME(6) NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    delivered_at DATETIME(6) NULL,
    consumed_at DATETIME(6) NULL,
    voided_at DATETIME(6) NULL,
    UNIQUE KEY uq_auth_password_resets_token_hash (token_hash),
    KEY ix_auth_password_resets_user_created (user_id, created_at),
    KEY ix_auth_password_resets_expiry (expires_at),
    CONSTRAINT ck_auth_password_resets_token_hash CHECK (CHAR_LENGTH(token_hash) = 64),
    CONSTRAINT ck_auth_password_resets_dates CHECK (expires_at > created_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
