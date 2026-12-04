-- 官网文章分类、SEO 配置及视频。应用账号执行，mysql --default-character-set=utf8mb4。
-- 先在目标库执行 061、065，再发布 API。仅有 061 时后台返回 503，公开内容仍可读取。
-- 可重放，保留 061 的数据和正文快照。回滚见 rollback/065_blog_articles_cms_rollback.sql。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_065_blog_articles_cms//
CREATE PROCEDURE jogeoai_065_blog_articles_cms()
BEGIN
    IF DATABASE() IS NULL OR (SELECT COUNT(*) FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name IN ('blog_articles', 'blog_images')) <> 2 THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '065 requires migration 061 in the selected database';
    END IF;
    IF EXISTS (SELECT 1 FROM blog_articles WHERE slug IN ('category', 'videos')) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '065 conflicts with existing article slug category or videos';
    END IF;

    CREATE TABLE IF NOT EXISTS blog_categories (
        id BINARY(16) NOT NULL PRIMARY KEY,
        slug VARCHAR(80) COLLATE utf8mb4_0900_bin NOT NULL,
        name VARCHAR(30) NOT NULL,
        description VARCHAR(160) NOT NULL DEFAULT '',
        seo_title VARCHAR(80) NULL,
        sort_order INT NOT NULL DEFAULT 0,
        is_visible BOOLEAN NOT NULL DEFAULT TRUE,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        created_by BINARY(16) NOT NULL,
        updated_by BINARY(16) NOT NULL,
        UNIQUE KEY uq_blog_categories_slug (slug),
        UNIQUE KEY uq_blog_categories_name (name),
        KEY ix_blog_categories_order (sort_order, name),
        CONSTRAINT ck_blog_categories_slug CHECK (REGEXP_LIKE(slug, '^[a-z0-9-]{3,80}$', 'c'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    CREATE TABLE IF NOT EXISTS blog_videos (
        id BINARY(16) NOT NULL PRIMARY KEY,
        storage_key VARCHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        content_type VARCHAR(32) COLLATE utf8mb4_0900_bin NOT NULL,
        byte_size BIGINT NOT NULL,
        width INT NULL,
        height INT NULL,
        duration_seconds INT NULL,
        created_by BINARY(16) NOT NULL,
        created_at DATETIME(6) NOT NULL,
        CONSTRAINT ck_blog_videos_type CHECK (content_type IN ('video/mp4', 'video/webm')),
        CONSTRAINT ck_blog_videos_size CHECK (byte_size BETWEEN 1 AND 104857600)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'keywords') THEN
        ALTER TABLE blog_articles ADD COLUMN keywords JSON NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'category_id') THEN
        ALTER TABLE blog_articles ADD COLUMN category_id BINARY(16) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'cover_alt') THEN
        ALTER TABLE blog_articles ADD COLUMN cover_alt VARCHAR(120) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND column_name = 'author_name') THEN
        ALTER TABLE blog_articles ADD COLUMN author_name VARCHAR(40) NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'blog_articles' AND index_name = 'ix_blog_articles_category_published') THEN
        ALTER TABLE blog_articles ADD KEY ix_blog_articles_category_published (category_id, status, published_at, id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE constraint_schema = DATABASE()
            AND table_name = 'blog_articles' AND constraint_name = 'fk_blog_articles_category') THEN
        ALTER TABLE blog_articles ADD CONSTRAINT fk_blog_articles_category FOREIGN KEY (category_id) REFERENCES blog_categories(id);
    END IF;
END//
DELIMITER ;
CALL jogeoai_065_blog_articles_cms();
DROP PROCEDURE jogeoai_065_blog_articles_cms;
