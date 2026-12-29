-- 097_site_reports.sql
-- 官网诊断报告：首页快照与团队报告（Trellis 12-28-site-report-management，design.md「数据」）。
--   1. 新建 site_check_snapshots：首页完整诊断的快照，id 就是公开接口的检测编号。没有主人，expires_at（7 天）之后由 API 后台删除。
--      只有公开网页的诊断内容，不含访客 IP。
--   2. 新建 site_reports：团队的报告，一份一行，内容是保存时的样子，不随官网或快照变化。
--      source：homepage 从首页快照领取（每个团队一份免费，由 free_slot 的唯一键保证）/ console 在报告管理里生成。
--      status：generating 正在生成（lease_until 之后视为中断）→ ready / failed。active_slot 只在生成中为 1，唯一键保证同一品牌同时只生成一份。
--      charge_status：none 没有收费 → held 已预占 → captured 已结算 / released 已退回；首页带来的报告付费时由 none 直接到 captured。
--      host 是诊断的主机名（生成时用来核对幂等请求），url 是最终打开的地址；snapshot_id 不建外键，快照会先被删除。
--   3. credit_ledger 新增可空 site_report_id 及外键（做法同 041 的 refine_operation_id，entry_type 不新增）。capture 行 amount 为 0，用量金额取 site_reports.credits。
-- site_report_id 最后创建，列存在即表示 097 已全部执行。
-- 前置：014（credit_accounts / credit_ledger）与 041（refine_operation_id，计量查询）；缺少时拒绝执行。不依赖 093–096。只新增，不改已有数据。
-- 执行账号：应用账号即可。手动执行，mysql 客户端加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS，加列、索引、外键前先查 information_schema。
-- 发布顺序：先执行本迁移，再发布 API（Worker 不受影响），最后重新生成前端类型并发布前端。
-- 未执行时：报告接口返回 503 SITE_REPORT_SCHEMA_NOT_MIGRATED，首页诊断结果不锁定，引导与积分用量照常。
-- 回滚：db/migrations/rollback/097_site_reports_rollback.sql（存在预占或已收费的报告时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_097_requirements//
CREATE PROCEDURE jogeoai_097_requirements()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '097 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'credit_accounts')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'credit_ledger' AND column_name = 'refine_operation_id') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '097 requires migrations 014 and 041';
    END IF;
END//
DELIMITER ;
CALL jogeoai_097_requirements();
DROP PROCEDURE jogeoai_097_requirements;

-- 1. 首页快照。
CREATE TABLE IF NOT EXISTS site_check_snapshots (
    id BINARY(16) NOT NULL PRIMARY KEY,
    url VARCHAR(2048) COLLATE utf8mb4_0900_bin NOT NULL,
    host VARCHAR(253) COLLATE utf8mb4_0900_bin NOT NULL,
    schema_version INT UNSIGNED NOT NULL,
    result_json JSON NOT NULL,
    diagnosis_json JSON NOT NULL,
    created_at DATETIME(6) NOT NULL,
    expires_at DATETIME(6) NOT NULL,
    KEY ix_site_check_snapshots_expires (expires_at),
    CONSTRAINT ck_site_check_snapshots_result CHECK (OCTET_LENGTH(result_json) <= 1048576),
    CONSTRAINT ck_site_check_snapshots_diagnosis CHECK (OCTET_LENGTH(diagnosis_json) <= 1048576)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- 2. 团队报告。
CREATE TABLE IF NOT EXISTS site_reports (
    id BINARY(16) NOT NULL PRIMARY KEY,
    tenant_id BINARY(16) NOT NULL,
    -- 引导完成前领取的报告还没有品牌。
    site_id BINARY(16) NULL,
    source VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    snapshot_id BINARY(16) NULL,
    free_slot TINYINT UNSIGNED NULL,
    status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    active_slot TINYINT UNSIGNED NULL,
    lease_until DATETIME(6) NULL,
    brand_name VARCHAR(200) NULL,
    host VARCHAR(253) COLLATE utf8mb4_0900_bin NOT NULL,
    url VARCHAR(2048) COLLATE utf8mb4_0900_bin NOT NULL,
    schema_version INT UNSIGNED NOT NULL,
    result_json JSON NULL,
    diagnosis_json JSON NULL,
    charge_status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'none',
    credits DECIMAL(18,3) NOT NULL DEFAULT 0,
    idempotency_key VARCHAR(191) COLLATE utf8mb4_0900_bin NULL,
    requested_by BINARY(16) NOT NULL,
    error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    created_at DATETIME(6) NOT NULL,
    completed_at DATETIME(6) NULL,
    charged_at DATETIME(6) NULL,
    UNIQUE KEY uq_site_reports_tenant_id (tenant_id, id),
    UNIQUE KEY uq_site_reports_snapshot (tenant_id, snapshot_id),
    UNIQUE KEY uq_site_reports_free (tenant_id, free_slot),
    UNIQUE KEY uq_site_reports_active (tenant_id, site_id, active_slot),
    UNIQUE KEY uq_site_reports_key (tenant_id, idempotency_key),
    KEY ix_site_reports_site (tenant_id, site_id, created_at),
    KEY ix_site_reports_lease (status, lease_until),
    CONSTRAINT fk_site_reports_account FOREIGN KEY (tenant_id) REFERENCES credit_accounts (tenant_id),
    CONSTRAINT fk_site_reports_site FOREIGN KEY (tenant_id, site_id) REFERENCES sites (tenant_id, id),
    CONSTRAINT fk_site_reports_user FOREIGN KEY (requested_by) REFERENCES auth_users (id),
    CONSTRAINT ck_site_reports_source CHECK ((source = 'homepage' AND snapshot_id IS NOT NULL AND free_slot IS NOT NULL AND free_slot = 1 AND status = 'ready')
        OR (source = 'console' AND snapshot_id IS NULL AND free_slot IS NULL AND site_id IS NOT NULL AND idempotency_key IS NOT NULL)),
    CONSTRAINT ck_site_reports_status CHECK (
        (status = 'generating' AND active_slot IS NOT NULL AND active_slot = 1 AND lease_until IS NOT NULL AND charge_status = 'held')
        OR (status = 'ready' AND active_slot IS NULL AND result_json IS NOT NULL AND diagnosis_json IS NOT NULL AND charge_status IN ('none','captured'))
        OR (status = 'failed' AND active_slot IS NULL AND charge_status = 'released')),
    CONSTRAINT ck_site_reports_charge CHECK (charge_status IN ('none','held','captured','released')
        AND ((charge_status = 'none' AND credits = 0) OR (charge_status <> 'none' AND credits > 0))
        AND (charge_status <> 'captured' OR charged_at IS NOT NULL)),
    CONSTRAINT ck_site_reports_result CHECK (result_json IS NULL OR OCTET_LENGTH(result_json) <= 1048576),
    CONSTRAINT ck_site_reports_diagnosis CHECK (diagnosis_json IS NULL OR OCTET_LENGTH(diagnosis_json) <= 1048576)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- 3. 账本关联报告。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_097_ledger//
CREATE PROCEDURE jogeoai_097_ledger()
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND column_name = 'site_report_id') THEN
        ALTER TABLE credit_ledger ADD COLUMN site_report_id BINARY(16) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND index_name = 'ix_credit_ledger_site_report') THEN
        ALTER TABLE credit_ledger ADD KEY ix_credit_ledger_site_report (tenant_id, site_report_id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'credit_ledger' AND constraint_name = 'fk_credit_ledger_site_report') THEN
        ALTER TABLE credit_ledger ADD CONSTRAINT fk_credit_ledger_site_report
            FOREIGN KEY (tenant_id, site_report_id) REFERENCES site_reports (tenant_id, id);
    END IF;
END//
DELIMITER ;
CALL jogeoai_097_ledger();
DROP PROCEDURE jogeoai_097_ledger;
