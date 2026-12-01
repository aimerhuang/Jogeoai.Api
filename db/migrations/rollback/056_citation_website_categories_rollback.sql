-- 先回退 API。回滚会移除 056 的细分类别，请先备份目标库。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_056_citation_categories_rollback//
CREATE PROCEDURE jogeoai_056_citation_categories_rollback()
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'citation_domain_types' AND column_name = 'website_category') THEN
        -- 正向迁移在加列前检查三个主键必须为空。只删除仍符合本迁移完整种子形态的记录。
        DELETE FROM citation_domain_types WHERE domain IN ('baidu.com','bing.com','google.com')
            AND site_type = 'other' AND include_subdomains = 0 AND website_category = 'other'
            AND source = 'ai_reviewed' AND platform_key IS NULL AND platform_name IS NULL AND publish_url IS NULL;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints
        WHERE constraint_schema = DATABASE() AND table_name = 'citation_domain_types'
          AND constraint_name = 'ck_citation_domain_types_website_category') THEN
        ALTER TABLE citation_domain_types DROP CHECK ck_citation_domain_types_website_category;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns
        WHERE table_schema = DATABASE() AND table_name = 'citation_domain_types' AND column_name = 'website_category') THEN
        ALTER TABLE citation_domain_types DROP COLUMN website_category;
    END IF;
END//
DELIMITER ;
CALL jogeoai_056_citation_categories_rollback();
DROP PROCEDURE jogeoai_056_citation_categories_rollback;
