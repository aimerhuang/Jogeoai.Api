-- Apply after 058. The system tenant has no members, onboarding or subscription.
-- The ledger reference is unique per tenant; replay never resets a spent balance.
SET @free_check_tenant = UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059');
START TRANSACTION;
INSERT IGNORE INTO tenants (id, name, status, created_at, updated_at)
VALUES (@free_check_tenant, 'Jogeo Free Check (system)', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
INSERT IGNORE INTO credit_accounts (tenant_id, available_credits, lifetime_granted, updated_at)
VALUES (@free_check_tenant, 100000000, 100000000, UTC_TIMESTAMP(6));
INSERT IGNORE INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, external_reference, reason, created_at)
VALUES (UUID_TO_BIN(UUID()), @free_check_tenant, 'grant', 100000000, 100000000, 'free-check:seed',
        'Free visibility checks', UTC_TIMESTAMP(6));
COMMIT;

-- Written last so the table also marks completion of the initial grant transaction.
CREATE TABLE IF NOT EXISTS free_checks (
    id BINARY(16) NOT NULL PRIMARY KEY,
    token_hash CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    brand_name VARCHAR(60) NOT NULL,
    category VARCHAR(60) NOT NULL,
    competitor_name VARCHAR(60) NOT NULL,
    prompt_template_version VARCHAR(32) NOT NULL,
    client_key CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    local_date DATE NOT NULL,
    site_id BINARY(16) NOT NULL,
    run_id BINARY(16) NOT NULL,
    total_checks INT UNSIGNED NOT NULL,
    collect_deadline_at DATETIME(6) NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    report_json JSON NULL,
    report_basis CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    report_built_at DATETIME(6) NULL,
    collected_at DATETIME(6) NULL,
    ready_at DATETIME(6) NULL,
    claimed_user_id BINARY(16) NULL,
    claimed_at DATETIME(6) NULL,
    site_archived_at DATETIME(6) NULL,
    created_at DATETIME(6) NOT NULL,
    UNIQUE KEY uq_free_checks_token (token_hash),
    KEY ix_free_checks_quota (local_date, client_key),
    KEY ix_free_checks_archive (expires_at, site_archived_at),
    CONSTRAINT ck_free_checks_report_size CHECK (JSON_STORAGE_SIZE(report_json) <= 1048576)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
