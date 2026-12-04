-- 先回退 API，停止文章管理写入。回滚会删除 065 新增的 SEO 信息、分类和视频元数据。
-- 任一文章引用分类时拒绝。保留 061 文章/图片和对象存储的 blog/videos/ 文件。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_065_blog_articles_cms_rollback//
CREATE PROCEDURE jogeoai_065_blog_articles_cms_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '065 rollback requires a selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'category_id') THEN
        IF EXISTS (SELECT 1 FROM blog_articles WHERE category_id IS NOT NULL) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '065 rollback refused: articles still reference blog categories';
        END IF;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE constraint_schema = DATABASE()
            AND table_name = 'blog_articles' AND constraint_name = 'fk_blog_articles_category') THEN
        ALTER TABLE blog_articles DROP FOREIGN KEY fk_blog_articles_category;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND index_name = 'ix_blog_articles_category_published') THEN
        ALTER TABLE blog_articles DROP INDEX ix_blog_articles_category_published;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'category_id') THEN
        ALTER TABLE blog_articles DROP COLUMN category_id;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'keywords') THEN
        ALTER TABLE blog_articles DROP COLUMN keywords;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'cover_alt') THEN
        ALTER TABLE blog_articles DROP COLUMN cover_alt;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'author_name') THEN
        ALTER TABLE blog_articles DROP COLUMN author_name;
    END IF;
    DROP TABLE IF EXISTS blog_videos;
    DROP TABLE IF EXISTS blog_categories;
END//
DELIMITER ;
CALL jogeoai_065_blog_articles_cms_rollback();
DROP PROCEDURE jogeoai_065_blog_articles_cms_rollback;
