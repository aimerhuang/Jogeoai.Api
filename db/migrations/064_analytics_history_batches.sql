-- 064_analytics_history_batches.sql
-- 全渠道统计历史补算的批次持久化（Trellis 12-03-all-channel-analytics，design.md「审计修复」）。
-- 只做加法：新建 analytics_history_batches 与 analytics_history_batch_items，不修改任何已有表与数据。
--   analytics_history_batches：一个「租户 + 品牌 + 批次键」一行。保存 UTC 窗口、证据截止水位、扫描游标、各类计数、
--     发起时的已发布版本、实际重建范围，以及对应的分析作业与 release。
--     status：scanning 分段扫描中；rebuilding 已建重建作业、分析进行中；awaiting_reputation 分析完成、等待本版本口碑终态；
--     published 补算版本已发布；completed 无需重建（只补登记）；failed 重建失败。
--   analytics_history_batch_items：批次内逐条回答的处理记录。kind：queue 补登记到达 / 分析工作；rebuild 需重建；
--     reputation 补登记口碑工作。outcome：pending / done / unrecoverable（附 reason_code，例如 ANALYSIS_RETRY_EXHAUSTED）。
-- 补算不写采集任务、账单或积分；本表只记录运维进度，删除不影响已发布的分析与口碑事实。
-- 应用账号即可执行（不需要 root）；手动执行于 001–063 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。可重放：表已存在时跳过。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker → 最后发布前端。
-- 未执行本迁移时：Worker 的 --AnalyticsHistory audit 照常可用，repair / status / publish 拒绝并提示先迁移；其余功能不受影响。
-- 回滚：rollback/064_analytics_history_batches_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_064_analytics_history_batches//
CREATE PROCEDURE jogeoai_064_analytics_history_batches()
BEGIN
    IF DATABASE() IS NULL OR NOT EXISTS (SELECT 1 FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name = 'sites') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '064 requires a selected database with sites';
    END IF;
END//
DELIMITER ;
CALL jogeoai_064_analytics_history_batches();
DROP PROCEDURE jogeoai_064_analytics_history_batches;

CREATE TABLE IF NOT EXISTS analytics_history_batches (
    id BINARY(16) NOT NULL PRIMARY KEY,
    tenant_id BINARY(16) NOT NULL,
    site_id BINARY(16) NOT NULL,
    batch_key VARCHAR(128) COLLATE utf8mb4_0900_bin NOT NULL,
    window_from DATETIME(6) NOT NULL,
    window_to DATETIME(6) NOT NULL,
    -- 原始提交证据的截止时间：续跑沿用同一水位，保证分段结果可复现。
    evidence_as_of DATETIME(6) NOT NULL,
    status VARCHAR(32) NOT NULL,
    -- 键集游标：上一段最后一条回答的 COALESCE(captured_at, created_at) 与 id；为空表示从窗口起点开始。
    cursor_at DATETIME(6) NULL,
    cursor_check_id BINARY(16) NULL,
    scanned_checks INT UNSIGNED NOT NULL DEFAULT 0,
    ready_checks INT UNSIGNED NOT NULL DEFAULT 0,
    queued_checks INT UNSIGNED NOT NULL DEFAULT 0,
    rebuild_checks INT UNSIGNED NOT NULL DEFAULT 0,
    reputation_checks INT UNSIGNED NOT NULL DEFAULT 0,
    unrecoverable_checks INT UNSIGNED NOT NULL DEFAULT 0,
    previous_release_id BINARY(16) NULL,
    effective_scope VARCHAR(64) NULL,
    analysis_job_id BINARY(16) NULL,
    release_id BINARY(16) NULL,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    UNIQUE KEY uq_history_batches_key (tenant_id, site_id, batch_key),
    KEY ix_history_batches_release (release_id),
    CONSTRAINT fk_history_batches_site FOREIGN KEY (tenant_id, site_id) REFERENCES sites (tenant_id, id),
    CONSTRAINT ck_history_batches_status CHECK (status IN
        ('scanning','rebuilding','awaiting_reputation','published','completed','failed')),
    CONSTRAINT ck_history_batches_window CHECK (window_from < window_to),
    CONSTRAINT ck_history_batches_cursor CHECK ((cursor_at IS NULL) = (cursor_check_id IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS analytics_history_batch_items (
    batch_id BINARY(16) NOT NULL,
    check_id BINARY(16) NOT NULL,
    kind VARCHAR(16) NOT NULL,
    outcome VARCHAR(16) NOT NULL DEFAULT 'pending',
    reason_code VARCHAR(64) NULL,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (batch_id, check_id, kind),
    KEY ix_history_items_outcome (batch_id, kind, outcome),
    CONSTRAINT fk_history_items_batch FOREIGN KEY (batch_id) REFERENCES analytics_history_batches (id) ON DELETE CASCADE,
    CONSTRAINT ck_history_items_kind CHECK (kind IN ('queue','rebuild','reputation')),
    CONSTRAINT ck_history_items_outcome CHECK (outcome IN ('pending','done','unrecoverable'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
