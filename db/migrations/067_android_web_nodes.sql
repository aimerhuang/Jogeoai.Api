-- 安卓网页绑定仅可由管理员预置。借用已有终端身份和设备主键，独立于原生 App 的绑定授权。
CREATE TABLE IF NOT EXISTS collector_android_web_bindings (
    id BINARY(16) PRIMARY KEY,
    tenant_id BINARY(16) NOT NULL,
    site_id BINARY(16) NOT NULL,
    node_id VARCHAR(128) NOT NULL,
    device_id VARCHAR(128) NOT NULL,
    platform_code VARCHAR(64) NOT NULL,
    browser_package VARCHAR(160) NOT NULL,
    account_id BINARY(16) NOT NULL,
    enabled BOOLEAN NOT NULL DEFAULT FALSE,
    session_state VARCHAR(32) NOT NULL DEFAULT 'unverified',
    browser_version VARCHAR(128) NULL,
    contract_version VARCHAR(128) NOT NULL,
    contract_reviewed_at DATETIME(6) NULL,
    qualified_at DATETIME(6) NULL,
    validation_since DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    qualified_short_check_id BINARY(16) NULL,
    qualified_business_check_id BINARY(16) NULL,
    observed_at DATETIME(6) NULL,
    cooldown_until DATETIME(6) NULL,
    last_success_at DATETIME(6) NULL,
    last_challenge_at DATETIME(6) NULL,
    UNIQUE KEY uq_android_web_scope (site_id,node_id,device_id,platform_code),
    KEY ix_android_web_health (platform_code,last_challenge_at),
    FOREIGN KEY (node_id,device_id) REFERENCES collector_app_devices(node_id,device_id),
    FOREIGN KEY (account_id) REFERENCES collector_session_profiles(id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS collector_android_web_attempts (
    task_id BINARY(16) NOT NULL, lease_version INT NOT NULL,
    binding_id BINARY(16) NOT NULL, node_id VARCHAR(128) NOT NULL, device_id VARCHAR(128) NOT NULL,
    account_id BINARY(16) NOT NULL, contract_version VARCHAR(128) NOT NULL,
    lease_started_at DATETIME(6) NOT NULL, execution_deadline_at DATETIME(6) NOT NULL,
    send_state VARCHAR(32) NOT NULL DEFAULT 'unreported',
    intent_at DATETIME(6) NULL, click_observed_at DATETIME(6) NULL, sent_at DATETIME(6) NULL, ended_at DATETIME(6) NULL,
    failure_phase VARCHAR(32) NULL, failure_code VARCHAR(64) NULL,
    source_status VARCHAR(32) NULL, result_disposition VARCHAR(16) NULL,
    PRIMARY KEY (task_id,lease_version),
    KEY ix_android_web_occupancy (node_id,device_id,ended_at,execution_deadline_at),
    KEY ix_android_web_binding (binding_id,ended_at),
    KEY ix_android_web_account (account_id,ended_at),
    FOREIGN KEY (task_id) REFERENCES collector_tasks(id),
    FOREIGN KEY (binding_id) REFERENCES collector_android_web_bindings(id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS collector_android_web_circuits (
    platform_code VARCHAR(64) PRIMARY KEY,
    paused_at DATETIME(6) NULL, last_reset_at DATETIME(6) NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
INSERT INTO collector_android_web_circuits(platform_code) VALUES
 ('doubao'),('ernie'),('deepseek'),('qwen'),('zhipu_qingyan'),('kimi'),('tencent_yuanbao')
ON DUPLICATE KEY UPDATE platform_code=collector_android_web_circuits.platform_code;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_067_click_observation//
CREATE PROCEDURE jogeoai_067_click_observation()
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
        AND table_name='collector_android_web_attempts' AND column_name='click_observed_at') THEN
        ALTER TABLE collector_android_web_attempts ADD click_observed_at DATETIME(6) NULL AFTER intent_at;
    END IF;
END//
DELIMITER ;
CALL jogeoai_067_click_observation();
DROP PROCEDURE jogeoai_067_click_observation;
