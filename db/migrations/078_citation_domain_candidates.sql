-- 078_citation_domain_candidates.sql
-- 引用来源未分类域名每日识别与后台审核（Trellis 12-12-citation-domain-daily-classify）。只做加法：
--   1. 新表 citation_domain_candidates：每个未分类的引用域名一行，保存 Worker 的识别建议、证据与审核结果。
--      status：queued（待识别）、pending_review（待审核）、unresolved（多次拿不到证据或模型输出无效，需人工定类）、
--              approved（已通过，规则写入字典）、rejected（已驳回，冷却期内不再入队）、superseded（已被其他规则覆盖）。
--      existing_rule_domain：命中的字典行没有有效细类（056 暂缓的 NULL 行）时为该行域名，审核通过只补 website_category。
--      version：乐观锁版本，每次写入 +1，后台写操作必须带 expectedVersion。
--   2. 新表 citation_domain_classifier_runs：每个本地日期一行，作为每日运行的互斥锁与运行记录。
--   3. citation_domain_types 的 CHECK ck_citation_domain_types_source 先删再加，增加 'daily_review'（经本流程审核写入的规则）。
--   4. admin_audit_events 的 CHECK ck_admin_audit_events_target_type 先删再加，增加 'citation_domain'。
-- 前置：034（字典表）、056（website_category 列）、072（审计表）。缺少时拒绝执行。
-- 执行账号：应用账号即可（不建触发器）。手动执行，mysql 客户端加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS，CHECK 先查 information_schema，已完成的步骤跳过。
-- 预检（只读）：
--   SELECT check_clause FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
--     AND constraint_name IN ('ck_citation_domain_types_source', 'ck_admin_audit_events_target_type');
-- 发布顺序：先执行本迁移 → 同时发布 API 与 Worker → 重新生成前端类型并发布前端。
-- 未执行本迁移时：后台审核接口返回 503 CITATION_DOMAIN_CANDIDATE_SCHEMA_NOT_MIGRATED；Worker 的每日识别跳过并记一条警告；其他功能不受影响。
-- 回滚：db/migrations/rollback/078_citation_domain_candidates_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_078_citation_domain_candidates//
CREATE PROCEDURE jogeoai_078_citation_domain_candidates()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '078 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'citation_domain_types' AND column_name = 'website_category') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '078 requires migrations 034 and 056';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'admin_audit_events') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '078 requires migration 072';
    END IF;

    -- 1. 候选表。
    CREATE TABLE IF NOT EXISTS citation_domain_candidates (
        domain VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        citation_answers INT UNSIGNED NOT NULL,
        first_seen_at DATETIME(6) NOT NULL,
        last_seen_at DATETIME(6) NOT NULL,
        attempts TINYINT UNSIGNED NOT NULL DEFAULT 0,
        last_attempt_at DATETIME(6) NULL,
        last_error_code VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NULL,
        existing_rule_domain VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NULL,
        suggested_rule_domain VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NULL,
        suggested_include_subdomains TINYINT(1) NULL,
        suggested_site_type VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NULL,
        suggested_category VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
        confidence DECIMAL(4, 3) NULL,
        reason VARCHAR(500) NULL,
        page_title VARCHAR(300) NULL,
        page_excerpt VARCHAR(600) NULL,
        fetch_error_code VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NULL,
        cited_titles JSON NULL,
        model VARCHAR(128) NULL,
        classified_at DATETIME(6) NULL,
        reviewed_by BINARY(16) NULL,
        reviewed_at DATETIME(6) NULL,
        review_note VARCHAR(500) NULL,
        final_rule_domain VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NULL,
        final_category VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
        superseded_by VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NULL,
        version INT UNSIGNED NOT NULL DEFAULT 1,
        updated_at DATETIME(6) NOT NULL,
        PRIMARY KEY (domain),
        KEY ix_citation_domain_candidates_status (status, citation_answers, domain),
        CONSTRAINT ck_citation_domain_candidates_status CHECK (status IN
            ('queued', 'pending_review', 'unresolved', 'approved', 'rejected', 'superseded')),
        CONSTRAINT ck_citation_domain_candidates_category CHECK (suggested_category IS NULL OR suggested_category IN
            ('corporate', 'news_media', 'community_forum', 'reference', 'government_nonprofit', 'blog_personal',
             'education', 'video', 'social_media', 'ecommerce', 'other')),
        CONSTRAINT ck_citation_domain_candidates_final CHECK (final_category IS NULL OR final_category IN
            ('corporate', 'news_media', 'community_forum', 'reference', 'government_nonprofit', 'blog_personal',
             'education', 'video', 'social_media', 'ecommerce', 'other')),
        CONSTRAINT ck_citation_domain_candidates_site_type CHECK (suggested_site_type IS NULL OR suggested_site_type IN
            ('brand_site', 'media_platform', 'ecommerce_b2b', 'other')),
        CONSTRAINT ck_citation_domain_candidates_subdomains CHECK (suggested_include_subdomains IS NULL
            OR suggested_include_subdomains IN (0, 1)),
        CONSTRAINT ck_citation_domain_candidates_confidence CHECK (confidence IS NULL OR confidence BETWEEN 0 AND 1)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 2. 每日运行记录。run_date 是 Worker 配置时区的本地日期，主键冲突即当天已运行或正在运行。
    CREATE TABLE IF NOT EXISTS citation_domain_classifier_runs (
        run_date DATE NOT NULL,
        status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        started_at DATETIME(6) NOT NULL,
        finished_at DATETIME(6) NULL,
        provider_configured TINYINT(1) NOT NULL DEFAULT 0,
        discovered INT UNSIGNED NOT NULL DEFAULT 0,
        newly_queued INT UNSIGNED NOT NULL DEFAULT 0,
        superseded INT UNSIGNED NOT NULL DEFAULT 0,
        classified INT UNSIGNED NOT NULL DEFAULT 0,
        failed INT UNSIGNED NOT NULL DEFAULT 0,
        unresolved INT UNSIGNED NOT NULL DEFAULT 0,
        error_code VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NULL,
        PRIMARY KEY (run_date),
        CONSTRAINT ck_citation_domain_classifier_runs_status CHECK (status IN ('running', 'completed', 'failed'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 3. 字典来源增加 daily_review。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_citation_domain_types_source' AND check_clause LIKE '%daily_review%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'citation_domain_types' AND constraint_name = 'ck_citation_domain_types_source') THEN
            ALTER TABLE citation_domain_types DROP CHECK ck_citation_domain_types_source;
        END IF;
        ALTER TABLE citation_domain_types ADD CONSTRAINT ck_citation_domain_types_source
            CHECK (source IN ('ai_reviewed', 'manual', 'daily_review'));
    END IF;

    -- 4. 审计目标类型白名单加上 citation_domain（保留 074 / 076 增加的值）。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%citation_domain%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'admin_audit_events' AND constraint_name = 'ck_admin_audit_events_target_type') THEN
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
        END IF;
        ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
            ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
             'collector', 'public_ranking', 'citation_domain'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_078_citation_domain_candidates();
DROP PROCEDURE jogeoai_078_citation_domain_candidates;
