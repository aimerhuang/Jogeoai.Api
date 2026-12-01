-- 先回退 API 和 Worker。执行前确认并导出授权记录、设备状态、终端信息和发题原值：
-- SELECT * FROM collector_app_enrollment_codes; SELECT * FROM collector_app_devices;
-- SELECT node_id, display_name, hostname, installation_id, activated_at, credential_revoked_at, last_seen_ip, clock_skew_ms, clock_skew_at FROM collector_app_nodes;
-- SELECT task_id, lease_version, reported_sent_at FROM collector_app_device_attempts WHERE reported_sent_at IS NOT NULL;
-- 无凭证的终端获得不可用于鉴权的随机摘要。仍可通过旧轮换接口重新签发令牌。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_053_app_node_enrollment_rollback//
CREATE PROCEDURE jogeoai_053_app_node_enrollment_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '053 rollback requires a selected database';
    END IF;
    DROP TABLE IF EXISTS collector_app_devices, collector_app_enrollment_codes;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name='collector_app_nodes' AND column_name='display_name') THEN
        UPDATE collector_app_nodes SET token_hash = SHA2(RANDOM_BYTES(32), 256) WHERE token_hash IS NULL;
        ALTER TABLE collector_app_nodes MODIFY token_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
            DROP INDEX uq_collector_app_nodes_name, DROP COLUMN display_name, DROP COLUMN hostname,
            DROP COLUMN installation_id, DROP COLUMN activated_at, DROP COLUMN credential_revoked_at,
            DROP COLUMN active_enrollment_code_id, DROP COLUMN last_seen_ip, DROP COLUMN clock_skew_ms, DROP COLUMN clock_skew_at;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name='collector_app_device_attempts' AND column_name='reported_sent_at') THEN
        ALTER TABLE collector_app_device_attempts DROP COLUMN reported_sent_at;
    END IF;
END//
DELIMITER ;
CALL jogeoai_053_app_node_enrollment_rollback();
DROP PROCEDURE jogeoai_053_app_node_enrollment_rollback;
