-- 回滚 096_homepage_lead_check.sql。
-- 顺序：关闭体检入口（FreeCheck__Enabled=false）→ 趁新 API 还在运行，等报告邮件发完（下面第一条查询为 0）→
--   按 docx/platform-collection-routes.md 第 10 节回滚 094 并同时启动回滚镜像（不能直接启动旧镜像，会重复采集、重复扣费）→ 再执行本文件。
-- 旧版本不读新增的列和表，可以先保留 096 不回滚；但旧版本也不做清理：愿意被联系的邮箱、打码后的邮箱和 email_key 不会到期清空，要手工处理（执行本文件会连表一起删除）。
-- free_checks.client_key（由日期和 IP 算出的哈希，059 的列）也不再清理，旧版本接受提交时还会继续写，本文件不处理它。
--   需要时手工执行下面这句：入口已关闭的，两天后（北京时间 8 点以后）再执行一次；旧版本还接受提交的，要每天执行。
--        UPDATE free_checks SET client_key = NULL WHERE local_date <= UTC_DATE() - INTERVAL 2 DAY;
--   执行前核对：
--        SELECT status, COUNT(*) FROM free_check_emails WHERE status IN ('waiting', 'sending') GROUP BY status;
--        SELECT COUNT(*) FROM free_check_emails WHERE contact_consent AND email IS NOT NULL;
--   1. 仍有 waiting / sending 的报告邮件时拒绝执行，避免丢掉还没发出的报告。
--   2. 删除 free_check_emails：发送记录与勾选了「愿意让顾问联系我」的邮箱一并丢失，需要时先备份：
--        mysqldump --default-character-set=utf8mb4 --single-transaction <库名> free_check_emails > free_check_emails_backup.sql
--   3. 删除 free_check_insights：已生成的解读丢失，报告其余部分不受影响。
--   4. 删除 onboarding_progress.monitoring_frequency：已写入品牌监控目标的频率不受影响；只选了频率、还没有启动监控的品牌以后按 1天1次 启动。
--   5. 删除 free_checks.first_viewed_at：报告查看时间丢失，报告本身不受影响。
-- 执行账号：应用账号即可；mysql 客户端加 --default-character-set=utf8mb4。可重放。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_096_homepage_lead_check_rollback//
CREATE PROCEDURE jogeoai_096_homepage_lead_check_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '096 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'free_check_emails') THEN
        IF EXISTS (SELECT 1 FROM free_check_emails WHERE status IN ('waiting', 'sending')) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '096 rollback refused: report emails are still waiting to be sent';
        END IF;
        DROP TABLE free_check_emails;
    END IF;
    DROP TABLE IF EXISTS free_check_insights;

    IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'onboarding_progress' AND constraint_name = 'ck_onboarding_progress_frequency') THEN
        ALTER TABLE onboarding_progress DROP CHECK ck_onboarding_progress_frequency;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'onboarding_progress' AND column_name = 'monitoring_frequency') THEN
        ALTER TABLE onboarding_progress DROP COLUMN monitoring_frequency;
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'free_checks' AND column_name = 'first_viewed_at') THEN
        ALTER TABLE free_checks DROP COLUMN first_viewed_at;
    END IF;
END//
DELIMITER ;
CALL jogeoai_096_homepage_lead_check_rollback();
DROP PROCEDURE jogeoai_096_homepage_lead_check_rollback;
