-- 071 的回滚：删除验证题的系统租户、品牌、品牌设置、主体配置快照与提问。
-- 系统租户下已有运行（验证题已经建过单）时报错退出、保留全部种子：运行、检查和回答引用这些行，历史留在系统租户下。
-- 先停用自动验证（AndroidWeb:Verification:Enabled=false）或回退代码，再执行。可重放：种子已删除时为空操作。
-- 预检：SELECT COUNT(*) FROM visibility_runs WHERE tenant_id = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');
-- 执行账号：应用账号即可。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_071_android_web_verification_tenant_rollback//
CREATE PROCEDURE jogeoai_071_android_web_verification_tenant_rollback()
BEGIN
    DECLARE v_tenant BINARY(16) DEFAULT UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');
    DECLARE v_site BINARY(16) DEFAULT UUID_TO_BIN('e01a0710-0000-4000-8000-000000000072');
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '071 rollback requires a selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM visibility_runs WHERE tenant_id = v_tenant) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Verification runs exist under the system tenant; keep the 071 seed';
    END IF;
    START TRANSACTION;
    UPDATE prompts SET current_version_id = NULL WHERE site_id = v_site;
    DELETE FROM prompt_versions WHERE site_id = v_site;
    DELETE FROM prompts WHERE site_id = v_site;
    DELETE FROM subject_config_revisions WHERE site_id = v_site;
    DELETE FROM site_brand_settings WHERE site_id = v_site;
    DELETE FROM sites WHERE id = v_site;
    DELETE FROM tenants WHERE id = v_tenant;
    COMMIT;
END//
DELIMITER ;
CALL jogeoai_071_android_web_verification_tenant_rollback();
DROP PROCEDURE jogeoai_071_android_web_verification_tenant_rollback;
