-- 053：终端授权、模拟器状态和服务器发题时钟。依赖 051、052；应用账号执行。
-- 发布顺序：先迁移，再发布 API 和 Worker，之后更新后台页面与采集端。
-- 每个 ALTER 是原子的；最后一个 CREATE ... SELECT 一次完成设备表的建立和回填。
-- 设备表存在即完成，重放不会激活之后登记的待激活终端，也不会覆盖模拟器的上报状态。
-- 执行前后核对：SELECT COUNT(*) FROM collector_app_nodes;
-- SELECT COUNT(*) FROM collector_app_nodes WHERE activated_at IS NOT NULL;
-- SELECT COUNT(*) FROM collector_app_devices;
-- SELECT COUNT(DISTINCT node_id, device_id) FROM collector_app_bindings;
-- SELECT routine_name FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_name='jogeoai_053_app_node_enrollment';
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_053_app_node_enrollment//
CREATE PROCEDURE jogeoai_053_app_node_enrollment()
work: BEGIN
    IF DATABASE() IS NULL OR NOT EXISTS (SELECT 1 FROM information_schema.check_constraints
        WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_collector_app_nodes_max_devices')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_device_attempts') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '053 requires migrations 051 and 052';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_app_devices') THEN
        LEAVE work;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes' AND column_name = 'display_name') THEN
        ALTER TABLE collector_app_nodes
            MODIFY token_hash CHAR(64) COLLATE utf8mb4_0900_bin NULL,
            ADD display_name VARCHAR(64) NULL,
            ADD hostname VARCHAR(128) NULL,
            ADD installation_id VARCHAR(64) NULL,
            ADD activated_at DATETIME(6) NULL,
            ADD credential_revoked_at DATETIME(6) NULL,
            ADD active_enrollment_code_id BINARY(16) NULL,
            ADD last_seen_ip VARCHAR(45) NULL,
            ADD clock_skew_ms BIGINT NULL,
            ADD clock_skew_at DATETIME(6) NULL,
            ADD UNIQUE KEY uq_collector_app_nodes_name (display_name);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = 'collector_app_device_attempts' AND column_name = 'reported_sent_at') THEN
        ALTER TABLE collector_app_device_attempts ADD reported_sent_at DATETIME(6) NULL;
    END IF;
    CREATE TABLE IF NOT EXISTS collector_app_enrollment_codes (
        id BINARY(16) NOT NULL PRIMARY KEY,
        code_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        node_id VARCHAR(128) NOT NULL,
        purpose VARCHAR(16) NOT NULL,
        note VARCHAR(255) NULL,
        expires_at DATETIME(6) NOT NULL,
        created_by BINARY(16) NULL,
        created_at DATETIME(6) NOT NULL,
        consumed_at DATETIME(6) NULL,
        consumed_installation_id VARCHAR(64) COLLATE utf8mb4_0900_bin NULL,
        consumed_ip VARCHAR(45) NULL,
        revoked_at DATETIME(6) NULL,
        revoked_by BINARY(16) NULL,
        UNIQUE KEY uq_collector_app_enrollment_codes_hash (code_hash),
        KEY ix_collector_app_enrollment_codes_node (node_id, created_at),
        CONSTRAINT ck_collector_app_enrollment_codes_purpose CHECK (purpose IN ('enroll','reauthorize'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    UPDATE collector_app_nodes SET activated_at = created_at WHERE activated_at IS NULL AND token_hash IS NOT NULL;
    CREATE TABLE collector_app_devices (
        node_id VARCHAR(128) NOT NULL,
        device_id VARCHAR(128) NOT NULL,
        online BOOLEAN NOT NULL,
        status_changed_at DATETIME(6) NOT NULL,
        last_reported_at DATETIME(6) NOT NULL,
        android_version VARCHAR(32) NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        PRIMARY KEY (node_id, device_id)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci AS
        SELECT node_id, device_id, MAX(stop_reason <=> 'device_offline') = 0 AS online,
               MAX(updated_at) AS status_changed_at, MAX(COALESCE(last_seen_at, created_at)) AS last_reported_at,
               MAX(android_version) AS android_version, MIN(created_at) AS created_at, MAX(updated_at) AS updated_at
        FROM collector_app_bindings GROUP BY node_id, device_id;
END//
DELIMITER ;
CALL jogeoai_053_app_node_enrollment();
DROP PROCEDURE jogeoai_053_app_node_enrollment;
