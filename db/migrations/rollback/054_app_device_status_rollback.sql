-- 054 终端和模拟器运行状态。先应用迁移再发布 API；回滚须先退回旧 API。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_054_app_device_status_rollback//
CREATE PROCEDURE jogeoai_054_app_device_status_rollback()
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'process_run_id') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN process_run_id;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'process_started_at') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN process_started_at;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'device_detail_supported') THEN
        ALTER TABLE collector_app_nodes DROP COLUMN device_detail_supported;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_devices' AND column_name = 'detail_state') THEN
        ALTER TABLE collector_app_devices DROP COLUMN detail_state;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_devices' AND column_name = 'detail_changed_at') THEN
        ALTER TABLE collector_app_devices DROP COLUMN detail_changed_at;
    END IF;
END//
DELIMITER ;
CALL jogeoai_054_app_device_status_rollback();
DROP PROCEDURE jogeoai_054_app_device_status_rollback;
