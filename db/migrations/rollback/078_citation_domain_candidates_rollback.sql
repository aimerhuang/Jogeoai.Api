-- 回滚 078_citation_domain_candidates.sql。先把 CitationDomains__Classifier__Enabled 设为 false 并回退 API / Worker 代码，再执行本文件。
--   1. 删除 citation_domain_candidates 与 citation_domain_classifier_runs：识别建议、证据、审核记录与运行记录一并丢失。
--      执行前必须先备份并列明对象、取得确认：
--        SELECT status, COUNT(*) FROM citation_domain_candidates GROUP BY status;
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名>
--          citation_domain_candidates citation_domain_classifier_runs > citation_domain_candidates_backup.sql
--   2. citation_domain_types 的来源 CHECK 恢复为 034 的形态（去掉 daily_review）。已审核写入的规则保留、不删除：
--      存在 source = 'daily_review' 的行时拒绝回退这一步（输出提示，CHECK 保留新形态，旧代码只读不写该列，不受影响）。
--      需要撤销这些规则时另行列明并确认：SELECT domain, site_type, website_category FROM citation_domain_types WHERE source = 'daily_review';
--   3. admin_audit_events 的目标类型白名单去掉 citation_domain。审计只追加、不能删除：已有该类型记录时拒绝回退这一步。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：每一步先查 information_schema 或用 IF EXISTS。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_078_citation_domain_candidates_rollback//
CREATE PROCEDURE jogeoai_078_citation_domain_candidates_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '078 rollback requires a selected database';
    END IF;

    -- 1. 两张新表。
    DROP TABLE IF EXISTS citation_domain_candidates;
    DROP TABLE IF EXISTS citation_domain_classifier_runs;

    -- 2. 字典来源 CHECK。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_citation_domain_types_source' AND check_clause LIKE '%daily_review%') THEN
        IF EXISTS (SELECT 1 FROM citation_domain_types WHERE source = 'daily_review') THEN
            SELECT 'citation_domain_types has daily_review rows; ck_citation_domain_types_source keeps the 078 form' AS notice;
        ELSE
            ALTER TABLE citation_domain_types DROP CHECK ck_citation_domain_types_source;
            ALTER TABLE citation_domain_types ADD CONSTRAINT ck_citation_domain_types_source
                CHECK (source IN ('ai_reviewed', 'manual'));
        END IF;
    END IF;

    -- 3. 审计目标类型白名单。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%citation_domain%') THEN
        IF EXISTS (SELECT 1 FROM admin_audit_events WHERE target_type = 'citation_domain') THEN
            SELECT 'admin_audit_events has citation_domain rows; ck_admin_audit_events_target_type keeps the 078 whitelist' AS notice;
        ELSE
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
            ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
                ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
                 'collector', 'public_ranking'));
        END IF;
    END IF;
END//
DELIMITER ;
CALL jogeoai_078_citation_domain_candidates_rollback();
DROP PROCEDURE jogeoai_078_citation_domain_candidates_rollback;
