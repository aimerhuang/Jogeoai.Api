-- 先关闭安卓并回滚 063、回退前端与 API/Worker。存在安卓历史检测时保留 062 结构，避免丢失来源信息。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_062_device_rollback//
CREATE PROCEDURE jogeoai_062_device_rollback()
BEGIN
    IF EXISTS (SELECT 1 FROM site_targets WHERE device='android')
        OR EXISTS (SELECT 1 FROM visibility_checks WHERE device='android')
        OR EXISTS (SELECT 1 FROM tenant_monitoring_default_cells WHERE device='android') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='062 rollback refused: Android targets, defaults or historical checks exist';
    END IF;
    DELETE FROM collection_channel_switches WHERE channel='cloro_android';
    ALTER TABLE collection_channel_switches DROP CHECK ck_collection_channel_switches_device_channel,
        ADD CONSTRAINT ck_collection_channel_switches_channel CHECK (channel IN ('api','app'));
    ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_device, DROP PRIMARY KEY, DROP COLUMN device,
        ADD PRIMARY KEY (tenant_id,provider,engine,answer_mode);
    ALTER TABLE visibility_checks DROP CHECK ck_visibility_checks_device, DROP COLUMN device;
    ALTER TABLE site_targets DROP CHECK ck_site_targets_device, DROP COLUMN device;
    DROP TABLE IF EXISTS cloro_android_rollout;
END//
DELIMITER ;
CALL jogeoai_062_device_rollback();
DROP PROCEDURE jogeoai_062_device_rollback;
