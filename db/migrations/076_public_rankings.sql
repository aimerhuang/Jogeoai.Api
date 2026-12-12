-- 076_public_rankings.sql
-- 免登录公开的 GEO 行业品牌榜（Trellis 12-12-public-geo-brand-ranking，design.md 第 3 节）。只做加法，不修改任何已有业务数据。
--   1. 五张新表（都只属于榜单，不引用客户租户的任何行）：
--      public_rankings            榜单定义：地址段 slug、公开名称 / 行业 / 简介、采集用品牌行 site_id、参与采集的 provider 清单
--                                 platforms_json、状态 draft / active / paused、乐观并发 row_version。
--      public_ranking_brands      品牌名单：公开显示的文字名 display_name、状态 active / removed。
--      public_ranking_terms       匹配词：kind = name / alias 属于某个品牌（brand_id 非空），kind = exclusion 是排除词（brand_id 为空）。
--                                 唯一键（ranking_id, normalized_key）保证同一张榜单内一个词只属于一个品牌，且不与排除词相同；
--                                 被移出品牌的词仍占用这个键，恢复品牌时原样生效。
--      public_ranking_questions   问题集：prompt_id 指向榜单租户里的 prompts 行、分类 category、公开示例标记 is_example、状态 active / disabled。
--                                 修改问题文本 = 停用旧的 prompts 行、插入新行并改指向，不改写已被采集引用的提问。
--      public_ranking_editions    各期：week_start 是采集周的周一（CHECK 兜底）；唯一键（ranking_id, week_start）保证同一张榜单同一周只有一期；
--                                 status = collecting / ready / published / withdrawn / failed / discarded；run_id 是本期当前的采集轮次；
--                                 result_json 是不可变的结果快照（公开页面只读它），quality_json 是后台的质量提示；
--                                 questions_json 是建采集成功时冻结的问题快照，计算按它取分类与示例（采集后改问题不影响这一期）。
--      site_id / prompt_id / run_id / published_by / withdrawn_by 都不建外键（指向榜单租户的 sites / prompts / visibility_runs 与 auth_users）：
--      回滚脚本只删这五张表，榜单租户的采集记录原样保留。
--   2. 榜单租户（系统租户，没有成员、订阅、引导）：tenants 一行、credit_accounts（100,000,000）与一条 public-ranking:seed 赠送流水。
--      做法同 059：全部 INSERT IGNORE，流水的 (tenant_id, external_reference) 唯一，重放不会把已经花掉的余额加回去。
--   3. 采集用的品牌行（榜单租户下的占位品牌，只用来承载提问与采集轮次；榜单自己的品牌名单在 public_ranking_brands）：
--      sites（host 为空）、site_brand_settings（CN / zh-CN / Asia/Shanghai，主体配置第 1 版）、subject_terms（品牌名一个词）、
--      subject_config_revisions 第 1 版。快照字段与 ManagementStore.BumpRevision 写出的一致（brandStatus、competitors、terms 齐全），
--      占位名不会出现在回答里，因此分析侧记「未提及」、口碑判定不调用模型。
--   4. public_rankings 的 smartphone 行（draft，6 个国内 API provider）。问题、品牌、词不由迁移写入，由管理员在后台录入。
--   5. admin_audit_events 的 CHECK ck_admin_audit_events_target_type 先删再加，白名单增加 'public_ranking'（榜单管理写操作的审计目标类型）。
-- 固定标识（与 Jogeoai.Domain.PublicRankingDefinition 保持一致；命名规律同 059 / 071）：
--   榜单租户           e01a0760-0000-4000-8000-000000000076
--   采集用品牌行       e01a0760-0000-4000-8000-000000000077
--   smartphone 榜单    e01a0760-0000-4000-8000-000000000078
--   占位品牌的名称词   e01a0760-0000-4000-8000-000000000079
--
-- 本文件含中文种子，必须用 --default-character-set=utf8mb4 执行（Compose 内 mysql 客户端默认 latin1）；
--   用其他字符集执行时在写入任何内容之前报错退出。
-- 前置：002（tenants、sites）、005（site_brand_settings、subject_terms、subject_config_revisions）、008（sites.report_title）、
--   014（credit_accounts、credit_ledger）、032（sites.host 可空）、072（admin_audit_events）、074（审计白名单已含 collector）。
--   缺少时拒绝执行，不建任何表（mysql 客户端在报错处停止，辅助存储过程 jogeoai_076_public_rankings 会留在库里；补齐前置后重放时先被删除）。
-- 执行账号：应用账号即可（不建触发器，不需要 root）。手动执行于 001–075 之后；API / Worker 启动不会执行本文件。
-- 可重放：建表用 CREATE TABLE IF NOT EXISTS，种子全部 INSERT IGNORE（不覆盖已被后台修改的榜单定义与余额），
--   审计白名单按 information_schema 判断后再改；约束已删、尚未加回时中断的，重放会补上。
-- 预检（只读）：
--   SELECT COUNT(*) FROM tenants WHERE id = UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076');
--   SELECT check_clause FROM information_schema.check_constraints
--    WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_admin_audit_events_target_type';
-- 发布顺序：先执行本迁移 → 同时发布 API 与 Worker → 网关加 /rankings 规则 → 配置申诉邮箱 → 发布前端 → 录入内容并启用榜单。
-- 未执行本迁移时：公开页面 404，后台榜单接口 503 PUBLIC_RANKING_SCHEMA_NOT_MIGRATED，Worker 的榜单任务停用并记一条警告；其他功能不受影响。
-- 回滚：db/migrations/rollback/076_public_rankings_rollback.sql（只删五张表并改回审计白名单；榜单租户、品牌行、提问、采集与积分记录保留）。
--   需要同时回滚 074 时先回滚本迁移：074 的回滚脚本会把审计白名单改回 072 的形态。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_076_public_rankings//
CREATE PROCEDURE jogeoai_076_public_rankings()
BEGIN
    DECLARE v_tenant BINARY(16) DEFAULT UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076');
    DECLARE v_site BINARY(16) DEFAULT UUID_TO_BIN('e01a0760-0000-4000-8000-000000000077');
    DECLARE v_ranking BINARY(16) DEFAULT UUID_TO_BIN('e01a0760-0000-4000-8000-000000000078');
    DECLARE v_term BINARY(16) DEFAULT UUID_TO_BIN('e01a0760-0000-4000-8000-000000000079');
    -- 占位品牌名：不会出现在任何回答里。名称词的 normalized_key 与 ManagementStore.NormalizeText 的结果一致（NFKC、小写，全角括号变半角）。
    DECLARE v_brand VARCHAR(200) DEFAULT '榜单采集占位品牌（系统）';
    DECLARE v_brand_key VARCHAR(253) DEFAULT '榜单采集占位品牌(系统)';

    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 requires a selected database';
    END IF;
    IF @@character_set_client NOT IN ('utf8mb4', 'utf8mb3', 'utf8') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 has Chinese seeds: run the mysql client with --default-character-set=utf8mb4';
    END IF;
    IF (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name IN ('tenants', 'sites', 'site_brand_settings', 'subject_terms', 'subject_config_revisions')) <> 5
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'sites' AND column_name = 'report_title')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'sites' AND column_name = 'host' AND is_nullable = 'YES') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 requires migrations 002, 005, 008 and 032';
    END IF;
    IF (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name IN ('credit_accounts', 'credit_ledger')) <> 2 THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 requires migration 014 (credit_accounts, credit_ledger)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
        AND table_name = 'admin_audit_events') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 requires migration 072 (admin_audit_events)';
    END IF;
    -- 约束存在但没有 collector：074 还没执行。约束不存在：本迁移上一次在「已删、未加回」之间中断，下面第 5 步补上。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause NOT LIKE '%collector%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 requires migration 074 (audit target type collector)';
    END IF;

    -- 1. 五张新表。
    CREATE TABLE IF NOT EXISTS public_rankings (
        id BINARY(16) NOT NULL PRIMARY KEY,
        slug VARCHAR(64) COLLATE utf8mb4_0900_bin NOT NULL COMMENT '公开地址段，如 smartphone',
        name VARCHAR(100) NOT NULL COMMENT '公开显示的榜单名称',
        industry VARCHAR(60) NOT NULL COMMENT '公开显示的行业名',
        summary VARCHAR(500) NOT NULL DEFAULT '' COMMENT '公开显示的简介',
        site_id BINARY(16) NOT NULL COMMENT '榜单租户里用于采集的品牌行',
        platforms_json JSON NOT NULL COMMENT '参与采集的 provider 清单',
        status VARCHAR(16) NOT NULL DEFAULT 'draft',
        row_version INT UNSIGNED NOT NULL DEFAULT 1,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_public_rankings_slug (slug),
        CONSTRAINT ck_public_rankings_status CHECK (status IN ('draft', 'active', 'paused')),
        CONSTRAINT ck_public_rankings_slug CHECK (REGEXP_LIKE(slug, '^[a-z0-9]+(-[a-z0-9]+)*$', 'c')),
        CONSTRAINT ck_public_rankings_platforms CHECK (JSON_TYPE(platforms_json) = 'ARRAY'
            AND JSON_STORAGE_SIZE(platforms_json) <= 4096)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    CREATE TABLE IF NOT EXISTS public_ranking_brands (
        id BINARY(16) NOT NULL PRIMARY KEY,
        ranking_id BINARY(16) NOT NULL,
        display_name VARCHAR(60) NOT NULL COMMENT '公开显示的文字名',
        status VARCHAR(16) NOT NULL DEFAULT 'active',
        row_version INT UNSIGNED NOT NULL DEFAULT 1,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_public_ranking_brands_ranking_id (ranking_id, id),
        KEY ix_public_ranking_brands_status (ranking_id, status, created_at),
        CONSTRAINT fk_public_ranking_brands_ranking FOREIGN KEY (ranking_id) REFERENCES public_rankings (id),
        CONSTRAINT ck_public_ranking_brands_status CHECK (status IN ('active', 'removed'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    CREATE TABLE IF NOT EXISTS public_ranking_terms (
        id BINARY(16) NOT NULL PRIMARY KEY,
        ranking_id BINARY(16) NOT NULL,
        brand_id BINARY(16) NULL COMMENT '为空表示排除词',
        kind VARCHAR(16) NOT NULL,
        display_value VARCHAR(100) NOT NULL,
        normalized_key VARCHAR(100) COLLATE utf8mb4_0900_bin NOT NULL COMMENT '规范化后的匹配词（NFKC、合并空白、小写）',
        created_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_public_ranking_terms_key (ranking_id, normalized_key),
        KEY ix_public_ranking_terms_brand (ranking_id, brand_id),
        CONSTRAINT fk_public_ranking_terms_ranking FOREIGN KEY (ranking_id) REFERENCES public_rankings (id),
        CONSTRAINT fk_public_ranking_terms_brand FOREIGN KEY (ranking_id, brand_id)
            REFERENCES public_ranking_brands (ranking_id, id),
        CONSTRAINT ck_public_ranking_terms_kind CHECK (kind IN ('name', 'alias', 'exclusion')
            AND (kind = 'exclusion') = (brand_id IS NULL))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    CREATE TABLE IF NOT EXISTS public_ranking_questions (
        id BINARY(16) NOT NULL PRIMARY KEY,
        ranking_id BINARY(16) NOT NULL,
        prompt_id BINARY(16) NOT NULL COMMENT '榜单租户里对应的 prompts 行',
        category VARCHAR(32) NOT NULL COMMENT '分类名（公开）',
        is_example BOOLEAN NOT NULL DEFAULT FALSE COMMENT '是否作为公开示例',
        status VARCHAR(16) NOT NULL DEFAULT 'active',
        row_version INT UNSIGNED NOT NULL DEFAULT 1,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_public_ranking_questions_prompt (ranking_id, prompt_id),
        KEY ix_public_ranking_questions_status (ranking_id, status, created_at),
        CONSTRAINT fk_public_ranking_questions_ranking FOREIGN KEY (ranking_id) REFERENCES public_rankings (id),
        CONSTRAINT ck_public_ranking_questions_status CHECK (status IN ('active', 'disabled'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    CREATE TABLE IF NOT EXISTS public_ranking_editions (
        id BINARY(16) NOT NULL PRIMARY KEY,
        ranking_id BINARY(16) NOT NULL,
        week_start DATE NOT NULL COMMENT '采集周的周一（按配置时区）',
        status VARCHAR(16) NOT NULL DEFAULT 'collecting',
        collect_attempt INT UNSIGNED NOT NULL DEFAULT 1 COMMENT '重新采集时加 1，进入采集轮次的幂等键',
        run_id BINARY(16) NULL COMMENT '本期当前的采集轮次（visibility_runs.id）',
        planned_checks INT UNSIGNED NULL COMMENT '计划回答数',
        failure_code VARCHAR(64) NULL,
        failure_message VARCHAR(500) NULL,
        collect_started_at DATETIME(6) NULL,
        computed_at DATETIME(6) NULL,
        calc_version VARCHAR(32) NULL,
        mention_version VARCHAR(32) NULL,
        result_json JSON NULL COMMENT '结果快照；公开页面只读这一份',
        quality_json JSON NULL COMMENT '质量提示；只在后台显示',
        questions_json JSON NULL COMMENT '建采集成功时冻结的问题快照（promptId、文本、分类、是否示例）；计算按它取分类与示例',
        published_at DATETIME(6) NULL,
        published_by BINARY(16) NULL,
        withdrawn_at DATETIME(6) NULL,
        withdrawn_by BINARY(16) NULL,
        withdraw_reason VARCHAR(500) NULL,
        row_version INT UNSIGNED NOT NULL DEFAULT 1,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_public_ranking_editions_week (ranking_id, week_start),
        KEY ix_public_ranking_editions_status (ranking_id, status, week_start),
        CONSTRAINT fk_public_ranking_editions_ranking FOREIGN KEY (ranking_id) REFERENCES public_rankings (id),
        CONSTRAINT ck_public_ranking_editions_status CHECK (status IN
            ('collecting', 'ready', 'published', 'withdrawn', 'failed', 'discarded')),
        CONSTRAINT ck_public_ranking_editions_week CHECK (WEEKDAY(week_start) = 0),
        CONSTRAINT ck_public_ranking_editions_published CHECK (status <> 'published'
            OR (result_json IS NOT NULL AND published_at IS NOT NULL)),
        CONSTRAINT ck_public_ranking_editions_result_size CHECK (JSON_STORAGE_SIZE(result_json) <= 1048576),
        CONSTRAINT ck_public_ranking_editions_quality_size CHECK (JSON_STORAGE_SIZE(quality_json) <= 262144),
        CONSTRAINT ck_public_ranking_editions_questions_size CHECK (JSON_STORAGE_SIZE(questions_json) <= 1048576)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 早先按没有 questions_json 的版本建过表的库（只有隔离测试库）：补列与大小约束。
    -- 问题快照上限是 1MB（启用问题最多 200 个、每个最多 500 字，与 PublicRankingAdminLimits 一致）；
    -- 早先按 256KB 加过约束的库先删掉旧约束，再按新值加回。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'public_ranking_editions' AND column_name = 'questions_json') THEN
        ALTER TABLE public_ranking_editions
            ADD COLUMN questions_json JSON NULL
                COMMENT '建采集成功时冻结的问题快照（promptId、文本、分类、是否示例）；计算按它取分类与示例'
                AFTER quality_json;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_public_ranking_editions_questions_size' AND check_clause NOT LIKE '%1048576%') THEN
        ALTER TABLE public_ranking_editions DROP CHECK ck_public_ranking_editions_questions_size;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'public_ranking_editions' AND constraint_name = 'ck_public_ranking_editions_questions_size') THEN
        ALTER TABLE public_ranking_editions ADD CONSTRAINT ck_public_ranking_editions_questions_size
            CHECK (JSON_STORAGE_SIZE(questions_json) <= 1048576);
    END IF;

    -- 2–4. 种子：榜单租户与积分、采集用品牌行与主体配置第 1 版、smartphone 榜单。
    START TRANSACTION;
    INSERT IGNORE INTO tenants (id, name, status, created_at, updated_at)
    VALUES (v_tenant, 'Jogeo Public Ranking (system)', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
    INSERT IGNORE INTO credit_accounts (tenant_id, available_credits, lifetime_granted, updated_at)
    VALUES (v_tenant, 100000000, 100000000, UTC_TIMESTAMP(6));
    INSERT IGNORE INTO credit_ledger (id, tenant_id, entry_type, amount, balance_after, external_reference, reason, created_at)
    VALUES (UUID_TO_BIN(UUID()), v_tenant, 'grant', 100000000, 100000000, 'public-ranking:seed',
            'Public brand rankings', UTC_TIMESTAMP(6));

    INSERT IGNORE INTO sites (id, tenant_id, host, display_name, report_title, status, created_at, updated_at)
    VALUES (v_site, v_tenant, NULL, v_brand, v_brand, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
    INSERT IGNORE INTO site_brand_settings (site_id, tenant_id, default_country, default_locale, time_zone,
        subject_config_version, created_at, updated_at)
    VALUES (v_site, v_tenant, 'CN', 'zh-CN', 'Asia/Shanghai', 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
    INSERT IGNORE INTO subject_terms (id, tenant_id, site_id, subject_type, subject_id, term_type, namespace_key,
        normalized_key, display_value, created_at)
    VALUES (v_term, v_tenant, v_site, 'brand', v_site, 'name', 'text', v_brand_key, v_brand, UTC_TIMESTAMP(6));
    INSERT IGNORE INTO subject_config_revisions (site_id, tenant_id, version, snapshot, created_at)
    VALUES (v_site, v_tenant, 1,
            JSON_OBJECT('brandId', BIN_TO_UUID(v_site), 'name', v_brand, 'primaryDomain', NULL, 'reportTitle', v_brand,
                'includeSubdomains', CAST('false' AS JSON), 'brandStatus', 'active', 'competitors', JSON_ARRAY(),
                'terms', JSON_ARRAY(JSON_OBJECT('subjectType', 'brand', 'subjectId', BIN_TO_UUID(v_site),
                    'termType', 'name', 'key', v_brand_key))),
            UTC_TIMESTAMP(6));

    INSERT IGNORE INTO public_rankings (id, slug, name, industry, summary, site_id, platforms_json, status,
        row_version, created_at, updated_at)
    VALUES (v_ranking, 'smartphone', '智能手机品牌 AI 提及榜', '智能手机',
            '每周一期，用同一组中立的选购问题询问豆包、DeepSeek、千问、元宝、智谱清言、Kimi 六个平台。', v_site,
            JSON_ARRAY('doubao_api', 'deepseek_api', 'packy_qwen', 'packy_yuanbao', 'packy_glm', 'packy_kimi'),
            'draft', 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
    COMMIT;

    -- INSERT IGNORE 会把外键等错误降成警告：种子不完整时在这里报错，不带着半套数据继续。
    IF NOT EXISTS (SELECT 1 FROM public_rankings r
            JOIN sites s ON s.id = r.site_id
            JOIN site_brand_settings b ON b.site_id = s.id AND b.tenant_id = s.tenant_id
            JOIN subject_config_revisions v ON v.site_id = s.id AND v.version = b.subject_config_version
            JOIN credit_accounts a ON a.tenant_id = s.tenant_id
            WHERE r.slug = 'smartphone' AND s.tenant_id = v_tenant) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 seed is incomplete: check the ranking tenant, its brand row and the smartphone ranking';
    END IF;

    -- 5. 审计目标类型白名单加上 public_ranking。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%public_ranking%') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'admin_audit_events' AND constraint_name = 'ck_admin_audit_events_target_type') THEN
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
        END IF;
        ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
            ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
             'collector', 'public_ranking'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_076_public_rankings();
DROP PROCEDURE jogeoai_076_public_rankings;
