-- 061_blog_articles.sql
-- 官网文章（Jogeoai.web docs/superpowers/specs/2026-12-02-home-effects-and-blog-design.md §6）：系统管理员在后台维护，
-- 后端直接输出 /blog、/blog/{slug}、/sitemap.xml 与 /robots.txt。只做加法：新建两张全局表，不修改任何已有表与数据。
--
-- blog_articles：一行一篇文章，不属于任何租户。
--   slug：地址段，只允许小写字母、数字和连字符，3–80 字符，全局唯一（_bin 排序，区分大小写）；首次发布后不可修改。
--   title ≤ 80 字；summary ≤ 160 字（列表与默认 description）；seo_title / seo_description 可空，留空时回退到标题与摘要。
--   cover_image_url：可空，只允许本表配套的 /blog/images/{imageId}.{ext}。
--   body_markdown：Markdown 原文；body_html：保存时由后端渲染（禁用原始 HTML、只放行安全链接与 /blog/images 图片），页面直接输出。
--   status：draft（草稿）/ published（已发布）/ unpublished（已下线）。草稿可物理删除；已发布只能下线，下线后 /blog/{slug} 返回 404。
--   published_at：首次发布时写入，再次发布不变；updated_at：最后一次保存、发布或下线时间（文章页 dateModified）。
--   created_by / updated_by：系统管理员 auth_users.id，不建外键。
-- blog_images：正文图片与封面。对象本体放在平台对象存储的 blog/images/{imageId:N} 前缀（与租户的 content-images/ 隔离），
--   由 GET /blog/images/{imageId}.{ext} 匿名读取并长缓存。
--
-- 应用账号即可执行（不需要 root）；手动执行于 001–060 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。发布顺序：先执行本迁移 → 发布 API（Worker 不涉及）→ 发布前端 → 按设计 §6.8 配置 nginx 转发。
-- 未执行本迁移时：/blog 显示空列表、/blog/{slug} 404、sitemap 只含首页与 /blog、首页公开接口返回空列表；
--   后台管理接口 /api/v1/admin/blog-articles 返回 503 BLOG_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/061_blog_articles_rollback.sql（存在已发布文章时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_061_blog_articles//
CREATE PROCEDURE jogeoai_061_blog_articles()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '061 requires a selected database';
    END IF;
END//
DELIMITER ;
CALL jogeoai_061_blog_articles();
DROP PROCEDURE jogeoai_061_blog_articles;

CREATE TABLE IF NOT EXISTS blog_articles (
    id BINARY(16) NOT NULL,
    slug VARCHAR(80) COLLATE utf8mb4_0900_bin NOT NULL,
    title VARCHAR(80) NOT NULL,
    summary VARCHAR(160) NOT NULL DEFAULT '',
    seo_title VARCHAR(80) NULL,
    seo_description VARCHAR(160) NULL,
    cover_image_url VARCHAR(256) NULL,
    body_markdown MEDIUMTEXT NOT NULL,
    body_html MEDIUMTEXT NOT NULL,
    status VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL DEFAULT 'draft',
    published_at DATETIME(6) NULL,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    created_by BINARY(16) NOT NULL,
    updated_by BINARY(16) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY uq_blog_articles_slug (slug),
    KEY ix_blog_articles_status_published (status, published_at, id),
    KEY ix_blog_articles_updated (updated_at, id),
    CONSTRAINT ck_blog_articles_status CHECK (status IN ('draft', 'published', 'unpublished')),
    CONSTRAINT ck_blog_articles_slug CHECK (REGEXP_LIKE(slug, '^[a-z0-9-]{3,80}$', 'c')),
    CONSTRAINT ck_blog_articles_published_at CHECK (status = 'draft' OR published_at IS NOT NULL)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS blog_images (
    id BINARY(16) NOT NULL,
    storage_key VARCHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
    content_type VARCHAR(32) COLLATE utf8mb4_0900_bin NOT NULL,
    byte_size BIGINT NOT NULL,
    width INT NULL,
    height INT NULL,
    created_by BINARY(16) NOT NULL,
    created_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    CONSTRAINT ck_blog_images_type CHECK (content_type IN ('image/png', 'image/jpeg', 'image/webp', 'image/gif'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
