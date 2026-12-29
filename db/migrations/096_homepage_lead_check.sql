-- 096_homepage_lead_check.sql
-- 首页引流：免费体检改版第一批（Trellis 12-25-homepage-lead-check-p1-api，design.md §2）。
--   1. free_checks 增加 first_viewed_at：报告就绪后第一次被访客或用户打开的时间，只写一次；后台为发信读取报告时不写。
--   2. onboarding_progress 增加 monitoring_frequency：用户在引导里确认的首轮采集频率（daily / every_three_days / weekly）；
--      为空表示没有选择，按 1天1次 处理（与本迁移之前相同）。
--   3. 新建 free_check_insights：一份体检一行，保存模型整理、程序核对过的「解读」及其生成状态。
--      status：running 正在生成或等待第二次尝试（lease_until 之前别的实例不会接手）→ ready 已有（insight 是接口返回的内容）/ none 不会有（reason_code 是原因）。
--      insight 里只有概括、建议和少量回答原话，没有邮箱；体检行被删除时一起删除（目前没有代码删除体检，到期只归档）。
--   4. 新建 free_check_emails：一份体检一行，保存报告邮件的收件邮箱与发送状态。
--      email：发送成功、最终失败或体检过期后清空；勾选「愿意让顾问联系我」（contact_consent）的保留 180 天后清空。
--      email_masked：打码形式（如 z***@163.com），等待页与报告页显示用；体检过期后清空。
--      email_key：SHA-256(当地日期|规范化邮箱)，只用于「每个邮箱每日 1 份」的判断，两天后清空。可以被穷举还原，不能当作匿名数据。
--      report_token：报告令牌原文，只在待发送期间保存（邮件里要放报告链接），终态时清空；free_checks 里仍然只有哈希。
--      status：waiting 等待发送（含等待报告生成与失败后等待重试）→ sending 正在发送（lease_until 为租约）→ sent / failed。
--      sending 的租约过期说明进程在发信途中退出，无法确认是否已发出：直接记 failed，不重发。
-- free_check_emails 最后创建，表存在即表示 096 已全部执行。
-- 前置：008（onboarding_progress）与 059（free_checks）；缺少时拒绝执行。不依赖 093 / 094 / 095。
-- 执行账号：应用账号即可。手动执行，mysql 客户端加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：加列、加 CHECK 前先查 information_schema，建表用 IF NOT EXISTS。
-- 发布顺序：关闭体检入口（FreeCheck__Enabled=false）→ 先执行本迁移 → 再发布 API 与 Worker → 重新生成前端类型并发布前端 → 重新打开入口。
-- 未执行本迁移时：体检入口不可用（FREE_CHECK_SCHEMA_NOT_MIGRATED），已有报告照常可读；引导不带频率时与之前相同，带 1天1次 以外的频率返回 503。
-- 回滚：db/migrations/rollback/096_homepage_lead_check_rollback.sql（仍有未发完的报告邮件时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_096_homepage_lead_check//
CREATE PROCEDURE jogeoai_096_homepage_lead_check()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '096 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'free_checks')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'onboarding_progress') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '096 requires migrations 008 and 059';
    END IF;

    -- 1. 报告第一次被打开的时间。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'free_checks' AND column_name = 'first_viewed_at') THEN
        ALTER TABLE free_checks ADD COLUMN first_viewed_at DATETIME(6) NULL AFTER ready_at;
    END IF;

    -- 2. 引导里确认的采集频率。取值与 site_targets.frequency（088）相同。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'onboarding_progress' AND column_name = 'monitoring_frequency') THEN
        ALTER TABLE onboarding_progress ADD COLUMN monitoring_frequency VARCHAR(32) NULL AFTER selected_prompt_limit;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'onboarding_progress' AND constraint_name = 'ck_onboarding_progress_frequency') THEN
        ALTER TABLE onboarding_progress ADD CONSTRAINT ck_onboarding_progress_frequency
            CHECK (monitoring_frequency IS NULL OR monitoring_frequency IN ('daily', 'every_three_days', 'weekly'));
    END IF;

    -- 3. 体检解读。
    CREATE TABLE IF NOT EXISTS free_check_insights (
        check_id BINARY(16) NOT NULL PRIMARY KEY,
        status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        insight JSON NULL,
        reason_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
        attempt_count INT UNSIGNED NOT NULL DEFAULT 0,
        lease_until DATETIME(6) NULL,
        model_version VARCHAR(128) NULL,
        prompt_version VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        CONSTRAINT fk_free_check_insights_check FOREIGN KEY (check_id) REFERENCES free_checks (id) ON DELETE CASCADE,
        CONSTRAINT ck_free_check_insights_status CHECK (status IN ('running', 'ready', 'none')),
        CONSTRAINT ck_free_check_insights_ready CHECK ((status = 'ready') = (insight IS NOT NULL)),
        CONSTRAINT ck_free_check_insights_none CHECK ((status = 'none') = (reason_code IS NOT NULL)),
        CONSTRAINT ck_free_check_insights_lease CHECK ((status = 'running') = (lease_until IS NOT NULL))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 4. 报告邮件。email 的长度与 auth_users.email 的规范化上限（320）一致。
    CREATE TABLE IF NOT EXISTS free_check_emails (
        check_id BINARY(16) NOT NULL PRIMARY KEY,
        email VARCHAR(320) CHARACTER SET ascii COLLATE ascii_bin NULL,
        email_masked VARCHAR(330) CHARACTER SET ascii COLLATE ascii_bin NULL,
        email_key CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
        local_date DATE NOT NULL,
        report_token CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
        contact_consent BOOLEAN NOT NULL DEFAULT FALSE,
        status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'waiting',
        attempt_count INT UNSIGNED NOT NULL DEFAULT 0,
        next_attempt_at DATETIME(6) NOT NULL,
        lease_until DATETIME(6) NULL,
        last_error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
        sent_at DATETIME(6) NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        KEY ix_free_check_emails_due (status, next_attempt_at),
        KEY ix_free_check_emails_quota (local_date, email_key),
        CONSTRAINT fk_free_check_emails_check FOREIGN KEY (check_id) REFERENCES free_checks (id) ON DELETE CASCADE,
        CONSTRAINT ck_free_check_emails_status CHECK (status IN ('waiting', 'sending', 'sent', 'failed')),
        CONSTRAINT ck_free_check_emails_open CHECK (status NOT IN ('waiting', 'sending') OR (email IS NOT NULL AND report_token IS NOT NULL)),
        CONSTRAINT ck_free_check_emails_done CHECK (status IN ('waiting', 'sending') OR report_token IS NULL),
        CONSTRAINT ck_free_check_emails_lease CHECK ((status = 'sending') = (lease_until IS NOT NULL)),
        CONSTRAINT ck_free_check_emails_sent CHECK ((status = 'sent') = (sent_at IS NOT NULL))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
END//
DELIMITER ;
CALL jogeoai_096_homepage_lead_check();
DROP PROCEDURE jogeoai_096_homepage_lead_check;
