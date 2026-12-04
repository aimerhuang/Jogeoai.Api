-- rollback/061_blog_articles_rollback.sql
-- 回滚 061_blog_articles.sql：删除 blog_articles 与 blog_images 两张表。
-- 存在已发布（published）文章时拒绝执行：删除会让已被收录的 /blog/{slug} 全部变成 404。需要回滚时先在后台把它们下线并取得确认。
-- 对象存储中 blog/images/ 前缀下的图片不会被本脚本删除；确认不再需要后由运维手动清理。
-- 回滚顺序：先回滚前端与 nginx 的 /blog 转发规则，再回滚 API，最后执行本脚本
-- （新版 API 在表删除后视同没有文章，管理接口返回 503 BLOG_SCHEMA_NOT_MIGRATED）。
-- 执行前列明对象并取得确认：
--   SELECT BIN_TO_UUID(id), slug, title, status, published_at, updated_at FROM blog_articles ORDER BY updated_at DESC;
--   SELECT COUNT(*), SUM(byte_size) FROM blog_images;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_061_blog_articles_rollback//
CREATE PROCEDURE jogeoai_061_blog_articles_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '061 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'blog_articles') THEN
        IF EXISTS (SELECT 1 FROM blog_articles WHERE status = 'published') THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '061 rollback refused: published blog articles exist; unpublish them first';
        END IF;
    END IF;

    DROP TABLE IF EXISTS blog_articles;
    DROP TABLE IF EXISTS blog_images;
END//
DELIMITER ;
CALL jogeoai_061_blog_articles_rollback();
DROP PROCEDURE jogeoai_061_blog_articles_rollback;
