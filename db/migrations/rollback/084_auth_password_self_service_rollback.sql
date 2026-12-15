-- rollback/084_auth_password_self_service_rollback.sql
-- 回滚 084_auth_password_self_service.sql：删除 auth_password_resets.origin 列、CHECK ck_auth_password_resets_origin 与索引
-- ix_auth_password_resets_user_origin_created，并把 ck_auth_login_throttle_scope 恢复为 045 的定义 scope IN ('account')。
-- 回滚顺序：先回退 API 到不含本功能的版本（新版 API 的结构探测只永久缓存「已迁移」，删列前必须先回退或停掉它），再执行本脚本。
--   旧版代码不读 origin 列、不写 pwd_change 行，所以也可以只回退代码、不回滚迁移。
-- 执行前列明对象（执行前必须先备份 auth_password_resets 与 auth_login_throttle）：
--   SELECT origin, COUNT(*) FROM auth_password_resets GROUP BY origin;
--   SELECT COUNT(*) FROM auth_login_throttle WHERE scope = 'pwd_change';
-- 本脚本会删除 scope = 'pwd_change' 的全部行（修改密码的连续失败计数与锁定），否则 045 的 CHECK 无法恢复；
--   登录计数（scope = 'account'）不受影响。
-- 回滚后：自助申请发出的、尚未使用的链接仍然可以使用（它们与管理员发出的链接只差来源标记，来源信息随列删除而丢失）；
--   新版 API 退回未迁移行为（两个新接口 503，管理员重置与确认不变）。
-- 应用账号即可执行；手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：对象不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_084_auth_password_self_service_rollback//
CREATE PROCEDURE jogeoai_084_auth_password_self_service_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '084 rollback requires a selected database';
    END IF;

    -- 1. 登录频控 scope：先删 pwd_change 行，再逐字恢复 045 的 CHECK；只在它仍是 084 放宽后的定义时执行（可重放）。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_auth_login_throttle_scope' AND check_clause LIKE '%pwd_change%') THEN
        DELETE FROM auth_login_throttle WHERE scope = 'pwd_change';
        ALTER TABLE auth_login_throttle
            DROP CHECK ck_auth_login_throttle_scope,
            ADD CONSTRAINT ck_auth_login_throttle_scope CHECK (scope IN ('account'));
    END IF;

    -- 2. 重置记录的来源：索引 → CHECK → 列。
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'auth_password_resets' AND index_name = 'ix_auth_password_resets_user_origin_created') THEN
        ALTER TABLE auth_password_resets DROP INDEX ix_auth_password_resets_user_origin_created;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_auth_password_resets_origin') THEN
        ALTER TABLE auth_password_resets DROP CHECK ck_auth_password_resets_origin;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'auth_password_resets' AND column_name = 'origin') THEN
        ALTER TABLE auth_password_resets DROP COLUMN origin;
    END IF;
END//
DELIMITER ;
CALL jogeoai_084_auth_password_self_service_rollback();
DROP PROCEDURE jogeoai_084_auth_password_self_service_rollback;
