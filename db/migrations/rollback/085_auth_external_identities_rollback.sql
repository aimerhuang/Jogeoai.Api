-- 回滚 085_auth_external_identities.sql。先在后台关闭谷歌登录并回退（或重启为旧版）API，再执行本文件。
--   1. 删除 auth_external_identities、auth_oauth_flows、auth_provider_settings：已有的谷歌绑定、进行中的授权流程和后台保存的
--      登录方式配置一并丢失。已经绑定的账号失去谷歌登录；只用谷歌注册的账号（password_hash = '!external-only'）只能通过
--      「忘记密码」设置密码后登录。执行前必须先做只读统计、备份并取得确认：
--        SELECT COUNT(*) AS linked_accounts FROM auth_external_identities;
--        SELECT COUNT(*) AS google_only_accounts FROM auth_users WHERE password_hash NOT LIKE 'pbkdf2-sha256$%';
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名>
--          auth_external_identities auth_provider_settings > auth_external_identities_backup.sql
--   085 不修改 admin_audit_events；已写入的审计（目标类型 feature_flag、target_id = auth_provider.google）保留，不删除。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：每一步先查 information_schema 或用 IF EXISTS。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_085_auth_external_identities_rollback//
CREATE PROCEDURE jogeoai_085_auth_external_identities_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '085 rollback requires a selected database';
    END IF;

    -- 1. 三张新表。
    DROP TABLE IF EXISTS auth_external_identities;
    DROP TABLE IF EXISTS auth_oauth_flows;
    DROP TABLE IF EXISTS auth_provider_settings;
END//
DELIMITER ;
CALL jogeoai_085_auth_external_identities_rollback();
DROP PROCEDURE jogeoai_085_auth_external_identities_rollback;
