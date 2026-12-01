-- 054 终端和模拟器运行状态。先应用迁移再发布 API；回滚须先退回旧 API。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_054_app_device_status//
CREATE PROCEDURE jogeoai_054_app_device_status()
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_devices') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 054 requires migration 053';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'process_run_id') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN process_run_id VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'process_started_at') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN process_started_at DATETIME(6) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'device_detail_supported') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN device_detail_supported BOOLEAN NOT NULL DEFAULT FALSE;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_devices' AND column_name = 'detail_state') THEN
        ALTER TABLE collector_app_devices ADD COLUMN detail_state VARCHAR(32) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_devices' AND column_name = 'detail_changed_at') THEN
        ALTER TABLE collector_app_devices ADD COLUMN detail_changed_at DATETIME(6) NULL;
    END IF;
END//
DELIMITER ;
CALL jogeoai_054_app_device_status();
DROP PROCEDURE jogeoai_054_app_device_status;
