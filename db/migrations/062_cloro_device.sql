-- Cloro 的网页设备维度。应用账号，utf8mb4；先执行 062，再同时发布 API/Worker，最后发布前端。
-- 默认设备保留原键。062 仅开放能力；已启用品牌与提问的自动扩展在冒烟和通知后的 063 中执行。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_062_cloro_device//
CREATE PROCEDURE jogeoai_062_cloro_device()
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
                   AND table_name='site_targets' AND column_name='device') THEN
        ALTER TABLE site_targets ADD COLUMN device VARCHAR(16) NULL,
            ADD CONSTRAINT ck_site_targets_device CHECK (device IS NULL OR device='android');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
                   AND table_name='visibility_checks' AND column_name='device') THEN
        ALTER TABLE visibility_checks ADD COLUMN device VARCHAR(16) NULL,
            ADD CONSTRAINT ck_visibility_checks_device CHECK (device IS NULL OR device='android');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
                   AND table_name='tenant_monitoring_default_cells' AND column_name='device') THEN
        ALTER TABLE tenant_monitoring_default_cells ADD COLUMN device VARCHAR(16) NOT NULL DEFAULT '',
            ADD CONSTRAINT ck_tmdc_device CHECK (device IN ('','android')),
            DROP PRIMARY KEY, ADD PRIMARY KEY (tenant_id,provider,engine,answer_mode,device);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema=DATABASE()
                   AND constraint_name='ck_collection_channel_switches_device_channel') THEN
        ALTER TABLE collection_channel_switches DROP CHECK ck_collection_channel_switches_channel,
            ADD CONSTRAINT ck_collection_channel_switches_device_channel CHECK (channel IN ('api','app','cloro_android'));
        -- 用新约束名识别已执行的原子 ALTER。
    END IF;
    INSERT IGNORE INTO collection_channel_switches (channel, enabled, updated_at) VALUES ('cloro_android', TRUE, UTC_TIMESTAMP(6));
END//
DELIMITER ;
CALL jogeoai_062_cloro_device();
DROP PROCEDURE jogeoai_062_cloro_device;
