-- 084_auth_password_self_service.sql
-- 自助找回密码与修改密码（Trellis 12-15-password-selfservice，design.md §2）。只做加法，不修改任何已有数据。
--   auth_password_resets.origin VARCHAR(16) NOT NULL DEFAULT 'admin' + CHECK ck_auth_password_resets_origin (origin IN ('admin','self'))
--     一条重置记录的来源：admin（管理员在后台发起）或 self（用户在登录页自助申请）。已有行取默认值，视为管理员发起。
--     管理员发起的插入语句不写这一列（走默认值），所以新版 API 在本迁移执行前，管理员重置与确认接口的行为不变。
--   auth_password_resets 索引 ix_auth_password_resets_user_origin_created (user_id, origin, created_at)
--     供「同一账号滚动 24 小时内已送达的自助重置邮件数」（每天最多 5 封）查询使用。
--   auth_login_throttle 的 CHECK ck_auth_login_throttle_scope 放宽为 scope IN ('account','pwd_change')
--     pwd_change：已登录用户修改密码时「当前密码错误」的连续失败计数（subject_hash = 用户标识 N 格式的 SHA-256），与登录计数互不影响。
--     与 024 / 079 相同的写法：按 information_schema.check_constraints 判断，缺少 pwd_change 时在一条 ALTER 里先删后加。
-- 前置：045（auth_login_throttle 及其 scope CHECK）、073（auth_password_resets）；缺少时拒绝执行，不做任何修改。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_084_auth_password_self_service 会留在库里；补齐前置后重放时先被删除。）
-- 应用账号即可执行（不需要 root）；手动执行于 001–083 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 可重放：列、CHECK、索引都先按 information_schema 判断再 ALTER；已全部存在时不做任何修改。
-- 预检（执行前后各查一次）：
--   SELECT column_name, column_type, column_default FROM information_schema.columns
--    WHERE table_schema = DATABASE() AND table_name = 'auth_password_resets' AND column_name = 'origin';
--   SELECT constraint_name, check_clause FROM information_schema.check_constraints
--    WHERE constraint_schema = DATABASE() AND constraint_name IN ('ck_auth_password_resets_origin', 'ck_auth_login_throttle_scope');
--   SELECT DISTINCT index_name FROM information_schema.statistics
--    WHERE table_schema = DATABASE() AND table_name = 'auth_password_resets' AND index_name = 'ix_auth_password_resets_user_origin_created';
-- 大表提示：auth_password_resets 的列与索引在一条 ALTER 里添加；auth_login_throttle 的 CHECK 先删后加会重建该表一次（COPY），
--   这张表只有登录失败计数，行数很少。
-- 发布顺序：先执行本迁移 → 确认 Auth__PasswordReset__SiteUrl 已配置 → 发布 API（Worker 不读写这两张表的新内容，不需要发布）
--   → 重新生成前端类型并发布前端。
-- 未执行本迁移时：POST /api/v1/auth/password-reset/request 与 POST /api/v1/auth/password/change 返回
--   503 PASSWORD_SELF_SERVICE_SCHEMA_NOT_MIGRATED；管理员重置、确认重置与登录行为不变；用户详情的 passwordReset.origin 为空。
-- 回滚：db/migrations/rollback/084_auth_password_self_service_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_084_auth_password_self_service//
CREATE PROCEDURE jogeoai_084_auth_password_self_service()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '084 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'auth_login_throttle')
        OR NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_auth_login_throttle_scope') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 084 requires migrations 045 and 073';
    END IF;

    -- 1. 重置记录的来源列、CHECK 与索引。三者同一条 ALTER；中途失败后重放时逐项补齐。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets' AND column_name = 'origin')
        AND NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_auth_password_resets_origin')
        AND NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets' AND index_name = 'ix_auth_password_resets_user_origin_created') THEN
        ALTER TABLE auth_password_resets
            ADD COLUMN origin VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL DEFAULT 'admin',
            ADD CONSTRAINT ck_auth_password_resets_origin CHECK (origin IN ('admin','self')),
            ADD KEY ix_auth_password_resets_user_origin_created (user_id, origin, created_at);
    ELSE
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets' AND column_name = 'origin') THEN
            ALTER TABLE auth_password_resets ADD COLUMN origin VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL DEFAULT 'admin';
        END IF;
        IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_auth_password_resets_origin') THEN
            ALTER TABLE auth_password_resets ADD CONSTRAINT ck_auth_password_resets_origin CHECK (origin IN ('admin','self'));
        END IF;
        IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets' AND index_name = 'ix_auth_password_resets_user_origin_created') THEN
            ALTER TABLE auth_password_resets ADD KEY ix_auth_password_resets_user_origin_created (user_id, origin, created_at);
        END IF;
    END IF;

    -- 2. 登录频控 scope 增加 pwd_change。原有取值逐字保留；已含 pwd_change 时跳过（可重放）。这是本迁移的最后一步，也是它的完成标记
    --    （API 的结构探测同时检查 origin 列与这一子句）。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_auth_login_throttle_scope' AND check_clause LIKE '%pwd_change%') THEN
        ALTER TABLE auth_login_throttle
            DROP CHECK ck_auth_login_throttle_scope,
            ADD CONSTRAINT ck_auth_login_throttle_scope CHECK (scope IN ('account','pwd_change'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_084_auth_password_self_service();
DROP PROCEDURE jogeoai_084_auth_password_self_service;
