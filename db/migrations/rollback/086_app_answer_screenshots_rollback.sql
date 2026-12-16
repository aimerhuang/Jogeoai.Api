-- 回滚 086_app_answer_screenshots.sql。先回退前端与采集端（可单独回退），再回退（或重启为旧版）API，最后执行本文件。
--   API 回退后上传接口不存在（采集端收到 404，不应无限重试）；回答详情不再返回 screenshot。
--   1. 删除 app_answer_screenshots：已保存的长截图存证记录一并丢失，回答详情无法再找到对应文件。
--      执行前必须先做只读统计、备份并取得确认：
--        SELECT COUNT(*) AS stored_screenshots, COALESCE(SUM(byte_size), 0) AS stored_bytes FROM app_answer_screenshots;
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名> app_answer_screenshots > app_answer_screenshots_backup.sql
--   不删除对象存储里的文件：app-screenshots/{tenantId:N}/{checkId:N} 下的对象原样保留（重新执行 086 并恢复备份的行后仍可读取）。
--      确需清理时另行确认，再手工删除整个前缀，例如：
--        本地存储（Knowledge:StorageRoot，默认 .data/knowledge）：删除 <根目录>/app-screenshots/ 目录；
--        S3（Knowledge:Storage:Bucket）：aws s3 rm s3://<桶名>/app-screenshots/ --recursive（兼容网关按其工具执行）。
--   visibility_checks.result_metadata.$.app.screenshotSha256 是 results 接口一直写入的值，回滚不改它。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放：用 IF EXISTS。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_086_app_answer_screenshots_rollback//
CREATE PROCEDURE jogeoai_086_app_answer_screenshots_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '086 rollback requires a selected database';
    END IF;

    -- 1. 新表。
    DROP TABLE IF EXISTS app_answer_screenshots;
END//
DELIMITER ;
CALL jogeoai_086_app_answer_screenshots_rollback();
DROP PROCEDURE jogeoai_086_app_answer_screenshots_rollback;
