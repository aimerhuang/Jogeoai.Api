-- rollback/076_public_rankings_rollback.sql
-- 回滚 076_public_rankings.sql。先把 PublicRanking__Worker__Enabled 设为 false 并回退 API / Worker 代码，再执行本文件。
--   1. 删除五张榜单表：public_ranking_editions、public_ranking_questions、public_ranking_terms、public_ranking_brands、public_rankings。
--      榜单定义、品牌名单与别名、排除词、问题集的分类与示例标记、各期结果（含已发布的）一并丢失，且无法恢复。
--      执行前必须先备份并列明对象、取得确认：
--        SELECT status, COUNT(*) FROM public_ranking_editions GROUP BY status;
--        备份示例（应用账号即可）：mysqldump --default-character-set=utf8mb4 --single-transaction <库名>
--          public_rankings public_ranking_brands public_ranking_terms public_ranking_questions public_ranking_editions > public_rankings_backup.sql
--   2. admin_audit_events 的目标类型白名单恢复为 074 的形态（去掉 public_ranking）。审计只追加、不能删除：
--      已有 target_type = 'public_ranking' 的记录时拒绝回退这一步（输出提示，CHECK 保留新白名单，旧代码不受影响），只完成第 1 步。
--      预检：SELECT COUNT(*) FROM admin_audit_events WHERE target_type = 'public_ranking';
-- 保留不动（与 059 的回滚做法一致）：榜单租户 e01a0760-0000-4000-8000-000000000076 及其积分账户与流水、
--   采集用品牌行 e01a0760-0000-4000-8000-000000000077（sites、site_brand_settings、subject_terms、subject_config_revisions）、
--   它名下的提问、采集轮次、检测、回答与分析记录。重新执行 076 时这些行被 INSERT IGNORE 原样沿用。
-- 回滚后：公开页面 404，后台榜单接口 503 PUBLIC_RANKING_SCHEMA_NOT_MIGRATED；其他功能不受影响。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：每一步先查 information_schema 或用 IF EXISTS。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_076_public_rankings_rollback//
CREATE PROCEDURE jogeoai_076_public_rankings_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '076 rollback requires a selected database';
    END IF;

    -- 1. 五张榜单表，先删引用方。
    DROP TABLE IF EXISTS public_ranking_editions;
    DROP TABLE IF EXISTS public_ranking_questions;
    DROP TABLE IF EXISTS public_ranking_terms;
    DROP TABLE IF EXISTS public_ranking_brands;
    DROP TABLE IF EXISTS public_rankings;

    -- 2. 审计目标类型白名单。
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_admin_audit_events_target_type' AND check_clause LIKE '%public_ranking%') THEN
        IF EXISTS (SELECT 1 FROM admin_audit_events WHERE target_type = 'public_ranking') THEN
            SELECT 'admin_audit_events has public_ranking rows; ck_admin_audit_events_target_type keeps the 076 whitelist' AS notice;
        ELSE
            ALTER TABLE admin_audit_events DROP CHECK ck_admin_audit_events_target_type;
            ALTER TABLE admin_audit_events ADD CONSTRAINT ck_admin_audit_events_target_type CHECK (target_type IN
                ('user', 'tenant', 'site', 'credit', 'subscription', 'feature_flag', 'impersonation', 'plan', 'plan_code',
                 'collector'));
        END IF;
    END IF;
END//
DELIMITER ;
CALL jogeoai_076_public_rankings_rollback();
DROP PROCEDURE jogeoai_076_public_rankings_rollback;
