-- 回滚 089_site_owned_domain_notes.sql。先回退前端，再同时回退（或重启为旧版）API / Worker，最后执行本文件。
--   新版 API 在本表缺失时：自有域名列表的备注为 null，修改备注返回 503，其余功能照常（可以先执行本文件再回退 API，
--   但进程内已缓存「已迁移」的 API 实例在遇到表不存在时才会转回 503，建议仍按上面的顺序）。
--   1. 删除 site_owned_domain_notes：自有域名的备注一并丢失；域名本身在品牌配置（sites.host / subject_terms）里，不受影响。
--      执行前必须先做只读统计、备份并取得确认：
--        SELECT COUNT(*) AS notes, COUNT(DISTINCT site_id) AS sites FROM site_owned_domain_notes;
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名> site_owned_domain_notes > site_owned_domain_notes_backup.sql
--   content_publication_links.ownership_match 是新版 API 增删自有域名时按品牌域名重算的值，与旧版写入链接时的算法相同，
--   回滚不改它。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：用 IF EXISTS。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_089_site_owned_domain_notes_rollback//
CREATE PROCEDURE jogeoai_089_site_owned_domain_notes_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '089 rollback requires a selected database';
    END IF;

    -- 1. 新表。
    DROP TABLE IF EXISTS site_owned_domain_notes;
END//
DELIMITER ;
CALL jogeoai_089_site_owned_domain_notes_rollback();
DROP PROCEDURE jogeoai_089_site_owned_domain_notes_rollback;
