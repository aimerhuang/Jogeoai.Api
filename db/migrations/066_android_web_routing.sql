-- 安卓网页路由默认关闭。先执行 066、067，再部署 API 和 Worker。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_066_android_web_routing//
CREATE PROCEDURE jogeoai_066_android_web_routing()
BEGIN
    CREATE TABLE IF NOT EXISTS collector_android_web_routes (
        tenant_id BINARY(16) NOT NULL,
        site_id BINARY(16) NOT NULL,
        platform_code VARCHAR(64) NOT NULL,
        mode VARCHAR(16) NOT NULL DEFAULT 'off',
        candidate_devices JSON NULL,
        updated_at DATETIME(6) NOT NULL,
        PRIMARY KEY (tenant_id, site_id, platform_code),
        CONSTRAINT fk_android_web_route_site FOREIGN KEY (tenant_id, site_id) REFERENCES sites (tenant_id, id),
        CONSTRAINT ck_android_web_route_mode CHECK (mode IN ('off', 'qualification', 'pilot')),
        CONSTRAINT ck_android_web_route_candidates CHECK (candidate_devices IS NULL OR JSON_TYPE(candidate_devices) = 'ARRAY')
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
        AND table_name='collector_tasks' AND column_name='required_web_executor') THEN
        ALTER TABLE collector_tasks
            ADD required_web_executor VARCHAR(32) NULL,
            ADD web_queue_deadline_at DATETIME(6) NULL,
            ADD web_estimated_start_at DATETIME(6) NULL,
            ADD web_estimated_finish_at DATETIME(6) NULL,
            ADD web_candidate_devices JSON NULL,
            ADD KEY ix_android_web_pending (required_web_executor,status,web_queue_deadline_at),
            ADD CONSTRAINT ck_android_web_executor CHECK (required_web_executor IS NULL OR required_web_executor='android_browser');
    END IF;
END//
DELIMITER ;
CALL jogeoai_066_android_web_routing();
DROP PROCEDURE jogeoai_066_android_web_routing;
