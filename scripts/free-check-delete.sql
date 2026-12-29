-- free-check-delete.sql
-- 访客要求删除时，按报告链接删除一份免费体检的全部数据（Trellis 12-25-homepage-lead-check-p1-api，PRD R7）。删除后不能恢复。
-- 前置：迁移 049、051、053、059 已执行；其他迁移没有执行时，对应的表自动跳过。执行账号：应用账号即可（会建一个临时存储过程和几张临时表，用完就删）。
--
-- 怎么用：在仓库目录执行 ./scripts/free-check-delete.sh，按提示粘贴链接、核对、输入确认码。说明见 docx/free-visibility-check.md「按访客要求删除」。
--   数据库不在容器里时直接执行本文件，分两次。@link 只填链接里 /check/ 后面的 64 位字母和数字，
--   不要把来信里的链接整段粘进命令：链接后面可能夹带命令，粘进去就会执行。
--   第一次只列出这份体检和要删的内容，不改任何数据：
--     mysql --default-character-set=utf8mb4 --table -u <账号> -p --init-command="SET @link='<64 位>'" <库名> < scripts/free-check-delete.sql
--   核对品牌、竞品和提交时间，再带上它显示的确认码执行第二次，才会删除：
--     mysql --default-character-set=utf8mb4 --table -u <账号> -p --init-command="SET @link='<64 位>', @confirm='<确认码>'" <库名> < scripts/free-check-delete.sql
--
-- 会删：填写的名称、邮箱、提问、回答、来源、分析、情感判断、解读、报告、采集记录，为这份体检建的品牌和竞品，以及用谷歌登录时记下的报告链接。
-- 不删：
--   积分流水：金额和时间保留，只去掉与体检的关联，内部租户的余额不变。
--   设备事件（collector_app_events）和管理员的查看、操作记录：只有编号，没有名称、提问和回答。
--   登录打开过报告的账号，以及对方带进自己团队的品牌和提问。
-- 这份脚本删不到的副本（执行时会列出前三项在哪里，删除以后就查不到了）：
--   长截图文件；采集电脑证据目录里的记录；采集手机上 AI App 里的对话；已经发出的邮件；导出过的联系名单；访问日志、数据库日志与备份；
--   AI 平台、模型服务和邮件服务商那边的记录。
-- 会拒绝：还在采集、分析、判断情感、写解读或发信，积分没有结算完。等几分钟再执行。
-- 整个删除在一个事务里：任何一步出错都全部撤销，什么都不删。提示死锁（1213）、等待超时（1205）或外键错误（1451）时，再执行一次。
-- 再执行仍是 1451，说明后来新增了一张脚本不认识的表，把完整提示交给开发人员。
-- 当天删除会把当天的名额还回去；转化统计里也不再有这一份。

-- 上一次执行到一半被打断、会话还开着时，先撤销，免得下面的语句把删了一半的内容提交。
ROLLBACK;
SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED;
-- 别人占着要删的行，或正在改表结构时，等 10 秒就放弃（默认 50 秒和一年），什么都不删。
SET SESSION innodb_lock_wait_timeout = 10, SESSION lock_wait_timeout = 10;
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_free_check_delete//
CREATE PROCEDURE jogeoai_free_check_delete(IN p_link TEXT, IN p_confirm VARCHAR(255))
main: BEGIN
    DECLARE c_tenant BINARY(16) DEFAULT UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059');
    DECLARE v_link, v_error TEXT;
    DECLARE v_hash CHAR(64) CHARACTER SET ascii COLLATE ascii_bin;
    DECLARE v_check, v_site, v_run, v_lock BINARY(16);
    DECLARE v_token CHAR(64);
    DECLARE v_code, v_confirm VARCHAR(255);
    DECLARE v_busy, v_mail VARCHAR(200);
    DECLARE v_step, v_errno, v_found INT;
    DECLARE v_delete, v_has_mail, v_has_sentiment, v_has_shots, v_has_logins BOOLEAN DEFAULT FALSE;

    -- 出错时全部撤销，并把数据库的原话显示出来。
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        GET DIAGNOSTICS CONDITION 1 v_errno = MYSQL_ERRNO, v_error = MESSAGE_TEXT;
        ROLLBACK;
        SELECT '没有删除' AS `结果`, CONCAT('数据库报错 ', v_errno, '，已全部撤销：', v_error) AS `说明`;
    END;

    -- 1. 找到这份体检。库里只有令牌的 SHA-256。
    SET v_link = TRIM(COALESCE(p_link, ''));
    SET v_confirm = LOWER(TRIM(COALESCE(p_confirm, '')));
    IF NOT REGEXP_LIKE(v_link, '^(.*/check/)?[0-9a-f]{64}([/?#].*)?$', 'c') THEN
        SELECT '没有执行' AS `结果`, '@link 不是完整的报告链接：应是 /check/ 后面的 64 位小写字母和数字。' AS `说明`;
        LEAVE main;
    END IF;
    SET v_token = REGEXP_SUBSTR(v_link, '[0-9a-f]{64}(?=([/?#].*)?$)', 1, 1, 'c');
    SET v_hash = SHA2(v_token, 256);
    SELECT id, site_id, run_id INTO v_check, v_site, v_run FROM free_checks WHERE token_hash = v_hash;
    IF v_check IS NULL THEN
        SELECT '没有执行' AS `结果`, '没有找到这份体检。链接不对，或者已经删除过。' AS `说明`;
        LEAVE main;
    END IF;
    -- 每份体检都有自己的品牌，且只在内部租户里；不是这样就不动。
    SELECT COUNT(*) INTO v_found FROM sites s JOIN visibility_runs r ON r.id = v_run AND r.site_id = s.id AND r.tenant_id = s.tenant_id
    WHERE s.id = v_site AND s.tenant_id = c_tenant;
    IF v_found = 0 THEN
        SELECT '没有执行' AS `结果`, '这份体检的品牌或采集记录不在体检专用的内部租户里，请先查明原因。' AS `说明`;
        LEAVE main;
    END IF;
    SET v_code = LOWER(LEFT(HEX(v_check), 8));
    SET v_delete = v_confirm = v_code;
    IF v_confirm <> '' AND NOT v_delete THEN
        SELECT '没有执行' AS `结果`, '确认码与这份体检不符。请先不带 @confirm 执行一次，核对后再用它显示的确认码。' AS `说明`;
        LEAVE main;
    END IF;
    SELECT COUNT(CASE table_name WHEN 'free_check_emails' THEN 1 END) > 0, COUNT(CASE table_name WHEN 'reputation_check_work' THEN 1 END) > 0,
           COUNT(CASE table_name WHEN 'app_answer_screenshots' THEN 1 END) > 0, COUNT(CASE table_name WHEN 'auth_oauth_flows' THEN 1 END) > 0
    INTO v_has_mail, v_has_sentiment, v_has_shots, v_has_logins FROM information_schema.tables WHERE table_schema = DATABASE();
    SET @fcd_tenant = c_tenant, @fcd_check = v_check, @fcd_site = v_site, @fcd_return = CONCAT('/check/', v_token, '%');

    -- 2. 要删的表，按外键次序。t 是要删的表；大表都从这份体检自己的编号出发，用索引查找，不扫描别人的数据。
    --    以后新增的表如果有外键指向这里的表而没有写进来，删除会报外键错误并全部撤销，不会漏删一半。
    DROP TEMPORARY TABLE IF EXISTS free_check_delete_plan, free_check_delete_checks, free_check_delete_tasks, free_check_delete_work, free_check_delete_logins,
        free_check_delete_ledger, free_check_delete_copies;
    CREATE TEMPORARY TABLE free_check_delete_plan (
        step INT NOT NULL PRIMARY KEY AUTO_INCREMENT,
        content VARCHAR(40) NOT NULL,
        table_name VARCHAR(64) NOT NULL,
        source VARCHAR(400) NOT NULL,
        assignments VARCHAR(200) NULL,
        row_total BIGINT NOT NULL DEFAULT 0
    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    INSERT INTO free_check_delete_plan (content, table_name, source, assignments) VALUES
        ('情感判断', 'reputation_term_facts', 'reputation_term_facts t WHERE t.site_id = @fcd_site', NULL),
        ('情感判断', 'reputation_check_sentiments', 'reputation_check_sentiments t WHERE t.site_id = @fcd_site', NULL),
        ('情感判断', 'reputation_check_work', 'reputation_check_work t WHERE t.site_id = @fcd_site', NULL),
        ('情感判断', 'reputation_analysis_jobs', 'reputation_analysis_jobs t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'mention_evidence', 'free_check_delete_work w STRAIGHT_JOIN mention_evidence t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'check_subject_presence', 'free_check_delete_work w STRAIGHT_JOIN check_subject_presence t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'query_term_facts', 'free_check_delete_work w STRAIGHT_JOIN query_term_facts t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'check_query_events', 'free_check_delete_work w STRAIGHT_JOIN check_query_events t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'citation_classifications', 'free_check_delete_work w STRAIGHT_JOIN citation_classifications t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'citation_events', 'free_check_delete_work w STRAIGHT_JOIN citation_events t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'google_internal_events', 'free_check_delete_work w STRAIGHT_JOIN google_internal_events t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'check_detailed_completions', 'check_detailed_completions t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'check_analysis', 'check_analysis t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analysis_events', 'free_check_delete_work w STRAIGHT_JOIN analysis_events t ON t.release_id = w.release_id AND t.check_id = w.check_id', NULL),
        ('回答分析', 'analysis_check_work', 'analysis_check_work t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analytics_snapshot_projections', 'analytics_snapshot_projections t WHERE t.tenant_id = @fcd_tenant AND t.site_id = @fcd_site', NULL),
        ('回答分析', 'analytics_snapshots', 'analytics_snapshots t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analytics_history_batch_items', 'analytics_history_batches b STRAIGHT_JOIN analytics_history_batch_items t ON t.batch_id = b.id WHERE b.tenant_id = @fcd_tenant AND b.site_id = @fcd_site', NULL),
        ('回答分析', 'analytics_history_batches', 'analytics_history_batches t WHERE t.tenant_id = @fcd_tenant AND t.site_id = @fcd_site', NULL),
        ('回答分析', 'site_analysis_state', 'site_analysis_state t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analysis_jobs', 'analysis_jobs t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analysis_releases', 'analysis_releases t WHERE t.site_id = @fcd_site', NULL),
        ('回答分析', 'analytics_check_arrivals', 'analytics_check_arrivals t WHERE t.site_id = @fcd_site', NULL),
        ('回答与来源', 'mentions', 'free_check_delete_checks c STRAIGHT_JOIN mentions t ON t.check_id = c.id', NULL),
        ('回答与来源', 'citations', 'free_check_delete_checks c STRAIGHT_JOIN citations t ON t.check_id = c.id', NULL),
        ('回答与来源', 'app_answer_screenshots', 'free_check_delete_checks c STRAIGHT_JOIN app_answer_screenshots t ON t.check_id = c.id', NULL),
        ('采集记录', 'collector_task_transfers', 'free_check_delete_tasks k STRAIGHT_JOIN collector_task_transfers t ON t.task_id = k.id', NULL),
        ('采集记录', 'collector_app_device_attempts', 'free_check_delete_tasks k STRAIGHT_JOIN collector_app_device_attempts t ON t.task_id = k.id', NULL),
        ('采集记录', 'collector_attempts', 'free_check_delete_tasks k STRAIGHT_JOIN collector_attempts t ON t.collector_task_id = k.id', NULL),
        ('采集记录', 'collector_result_submissions', 'free_check_delete_tasks k STRAIGHT_JOIN collector_result_submissions t ON t.collector_task_id = k.id', NULL),
        ('采集记录', 'collector_tasks', 'free_check_delete_tasks k STRAIGHT_JOIN collector_tasks t ON t.id = k.id', NULL),
        ('积分流水（只去掉关联）', 'credit_ledger', 'free_check_delete_ledger g STRAIGHT_JOIN credit_ledger t ON t.id = g.id WHERE TRUE', 't.monitoring_reservation_id = NULL, t.monitoring_check_id = NULL'),
        ('采集记录', 'monitoring_credit_items', 'free_check_delete_checks c STRAIGHT_JOIN monitoring_credit_items t ON t.tenant_id = @fcd_tenant AND t.check_id = c.id', NULL),
        ('采集记录', 'monitoring_credit_reservations', 'monitoring_credit_reservations t WHERE t.tenant_id = @fcd_tenant AND t.site_id = @fcd_site', NULL),
        ('回答与来源', 'visibility_checks', 'free_check_delete_checks c STRAIGHT_JOIN visibility_checks t ON t.id = c.id', NULL),
        ('采集记录', 'run_engines', 'visibility_runs r STRAIGHT_JOIN run_engines t ON t.run_id = r.id WHERE r.site_id = @fcd_site', NULL),
        ('采集记录', 'visibility_runs', 'visibility_runs t WHERE t.site_id = @fcd_site', NULL),
        -- 内容为空的行只断开关联，不显示：提问和它的版本互相引用；告警里记着最近一次出错的品牌。
        ('', 'prompts', 'prompts t WHERE t.site_id = @fcd_site', 't.current_version_id = NULL'),
        ('品牌、竞品与提问', 'prompt_versions', 'prompt_versions t WHERE t.site_id = @fcd_site', NULL),
        ('品牌、竞品与提问', 'prompts', 'prompts t WHERE t.site_id = @fcd_site', NULL),
        ('品牌、竞品与提问', 'competitors', 'competitors t WHERE t.site_id = @fcd_site', NULL),
        ('品牌、竞品与提问', 'subject_terms', 'subject_terms t WHERE t.site_id = @fcd_site', NULL),
        ('品牌、竞品与提问', 'subject_config_revisions', 'subject_config_revisions t WHERE t.site_id = @fcd_site', NULL),
        ('品牌、竞品与提问', 'site_brand_settings', 'site_brand_settings t WHERE t.site_id = @fcd_site', NULL),
        ('解读', 'free_check_insights', 'free_check_insights t WHERE t.check_id = @fcd_check', NULL),
        ('报告邮件与邮箱', 'free_check_emails', 'free_check_emails t WHERE t.check_id = @fcd_check', NULL),
        ('登录时记下的报告链接', 'auth_oauth_flows', 'free_check_delete_logins l STRAIGHT_JOIN auth_oauth_flows t ON t.id = l.id', NULL),
        ('', 'system_alerts', 'system_alerts t WHERE t.last_site_id = @fcd_site', 't.last_site_id = NULL'),
        ('体检登记与报告', 'free_checks', 'free_checks t WHERE t.id = @fcd_check', NULL),
        ('品牌、竞品与提问', 'sites', 'sites t WHERE t.id = @fcd_site', NULL),
        -- 放在最后：流水说明里也有回答的编号，而改它会锁住内部租户的积分账户，采集设备领题和结算都要用这一行。
        ('', 'credit_ledger', 'free_check_delete_ledger g STRAIGHT_JOIN credit_ledger t ON t.id = g.id WHERE TRUE', 't.external_reference = CONCAT(''free-check:deleted:'', BIN_TO_UUID(t.id))');
    DELETE p FROM free_check_delete_plan p WHERE p.table_name NOT IN
        (SELECT i.table_name FROM information_schema.tables i WHERE i.table_schema = DATABASE());
    CREATE TEMPORARY TABLE free_check_delete_checks (id BINARY(16) NOT NULL PRIMARY KEY);
    CREATE TEMPORARY TABLE free_check_delete_tasks (id BINARY(16) NOT NULL PRIMARY KEY);
    CREATE TEMPORARY TABLE free_check_delete_work (release_id BINARY(16) NOT NULL, check_id BINARY(16) NOT NULL, PRIMARY KEY (release_id, check_id));
    CREATE TEMPORARY TABLE free_check_delete_logins (id BINARY(16) NOT NULL PRIMARY KEY);
    CREATE TEMPORARY TABLE free_check_delete_ledger (id BINARY(16) NOT NULL PRIMARY KEY);
    CREATE TEMPORARY TABLE free_check_delete_copies (place VARCHAR(300) NOT NULL, name VARCHAR(200) NOT NULL) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 3. 锁住，再判断能不能删。只锁这份体检自己的行：先品牌、再登记，与归档的次序相同；登记按令牌锁，与读取报告的写法相同，否则会互相死锁。
    --    不锁内部租户，免得新的提交和采集设备等在后面；它的积分账户只在提交前的最后一步锁一下。
    IF v_delete THEN
        START TRANSACTION;
        SELECT id INTO v_lock FROM sites WHERE id = v_site FOR UPDATE;
        SET v_lock = NULL;
        SELECT id INTO v_lock FROM free_checks WHERE token_hash = v_hash FOR UPDATE;
        IF v_lock IS NULL THEN
            ROLLBACK;
            SELECT '没有执行' AS `结果`, '这份体检刚刚已经被删除。' AS `说明`;
            LEAVE main;
        END IF;
        IF v_has_mail THEN
            SELECT check_id INTO v_lock FROM free_check_emails WHERE check_id = v_check FOR UPDATE;
        END IF;
    END IF;
    -- 邮件可能在列出清单之后才发出，所以两次都读，删除的结果里也写明。发信途中进程退出的，不知道邮件服务器收到没有（FreeCheckEmailStore.SweepAsync）。
    IF v_has_mail THEN
        SELECT CASE WHEN status = 'sent' THEN '已经发出，收不回来' WHEN status = 'sending' OR last_error_code = 'FREE_CHECK_EMAIL_UNCERTAIN' THEN '不确定，对方可能已经收到'
                    WHEN status = 'failed' THEN '发送失败，应该没有送达' ELSE '还没有发出，删除后不会再发' END
        INTO v_mail FROM free_check_emails WHERE check_id = v_check;
    END IF;
    -- 都用 SELECT … INTO 读，不加锁。写成 IF EXISTS (SELECT …) 会给经过的行加共享锁，按状态或租约找时会等别的租户正在处理的任务。
    SELECT '还在采集，等报告生成后再删。' INTO v_busy FROM visibility_checks WHERE site_id = v_site AND status NOT IN ('succeeded', 'failed', 'cancelled') LIMIT 1;
    IF v_busy IS NULL THEN
        SELECT '采集设备还没有释放任务，过几分钟再执行。' INTO v_busy FROM collector_tasks
        WHERE run_id = v_run AND status IN ('leased', 'collecting') AND lease_until > UTC_TIMESTAMP(6) LIMIT 1;
    END IF;
    IF v_busy IS NULL THEN
        SELECT '还有预留的积分没有结算，过几分钟再执行。' INTO v_busy FROM monitoring_credit_items WHERE tenant_id = c_tenant AND run_id = v_run AND status = 'held' LIMIT 1;
    END IF;
    IF v_busy IS NULL THEN
        SELECT '正在分析回答，过几分钟再执行。' INTO v_busy FROM analysis_check_work WHERE site_id = v_site AND status = 'processing' AND lease_until > UTC_TIMESTAMP(6) LIMIT 1;
    END IF;
    IF v_busy IS NULL AND v_has_sentiment THEN
        SELECT '正在判断回答的情感，过几分钟再执行。' INTO v_busy FROM reputation_check_work
        WHERE site_id = v_site AND status = 'processing' AND lease_until > UTC_TIMESTAMP(6) LIMIT 1;
    END IF;
    IF v_busy IS NULL AND v_has_mail THEN
        SELECT '正在写解读，过几分钟再执行。' INTO v_busy FROM free_check_insights WHERE check_id = v_check AND status = 'running' AND lease_until > UTC_TIMESTAMP(6);
    END IF;
    IF v_busy IS NULL AND v_has_mail THEN
        SELECT '正在发送报告邮件，过几分钟再执行。' INTO v_busy FROM free_check_emails WHERE check_id = v_check AND status = 'sending' AND lease_until > UTC_TIMESTAMP(6);
    END IF;
    IF v_delete AND v_busy IS NOT NULL THEN
        ROLLBACK;
        SELECT '没有删除' AS `结果`, v_busy AS `说明`;
        LEAVE main;
    END IF;

    -- 4. 这份体检自己的编号，以及数据库以外的副本；要在删除之前记下来。
    INSERT INTO free_check_delete_checks SELECT id FROM visibility_checks WHERE site_id = v_site;
    INSERT INTO free_check_delete_tasks SELECT k.id FROM visibility_runs r STRAIGHT_JOIN collector_tasks k ON k.run_id = r.id WHERE r.site_id = v_site;
    INSERT INTO free_check_delete_work SELECT release_id, check_id FROM analysis_check_work WHERE site_id = v_site;
    INSERT INTO free_check_delete_ledger SELECT l.id FROM monitoring_credit_reservations r STRAIGHT_JOIN credit_ledger l
        ON l.tenant_id = r.tenant_id AND l.monitoring_reservation_id = r.id WHERE r.tenant_id = c_tenant AND r.site_id = v_site;
    IF v_has_logins THEN
        INSERT INTO free_check_delete_logins SELECT id FROM auth_oauth_flows WHERE return_to LIKE @fcd_return;
    END IF;
    IF v_has_shots THEN
        INSERT INTO free_check_delete_copies SELECT '长截图文件', s.storage_key
        FROM free_check_delete_checks c STRAIGHT_JOIN app_answer_screenshots s ON s.check_id = c.id;
    END IF;
    -- 终端名称是「设备管理」里显示的那个；没有命名的用编号。没有发出去的题不会留在 App 的对话里。
    INSERT INTO free_check_delete_copies SELECT DISTINCT CONCAT('采集电脑「', COALESCE(n.display_name, a.node_id), '」的证据目录'), CONCAT('任务 ', BIN_TO_UUID(a.task_id))
    FROM free_check_delete_tasks k STRAIGHT_JOIN collector_app_device_attempts a ON a.task_id = k.id LEFT JOIN collector_app_nodes n ON n.node_id = a.node_id;
    INSERT INTO free_check_delete_copies SELECT DISTINCT CONCAT('采集电脑「', COALESCE(n.display_name, a.node_id), '」上的手机 ', a.device_id), CONCAT(COALESCE(p.display_name, t.platform_code), ' 里的对话')
    FROM free_check_delete_tasks k STRAIGHT_JOIN collector_app_device_attempts a ON a.task_id = k.id AND COALESCE(a.send_state, '') <> 'not_sent'
    STRAIGHT_JOIN collector_tasks t ON t.id = k.id LEFT JOIN collector_platforms p ON p.code = t.platform_code LEFT JOIN collector_app_nodes n ON n.node_id = a.node_id;

    -- 5. 没有确认码：显示这份体检。
    IF NOT v_delete THEN
        SELECT DATE_FORMAT(created_at + INTERVAL 8 HOUR, '%Y-%m-%d %H:%i') AS `提交时间（北京）`, brand_name AS `品牌`, competitor_name AS `竞品`, category AS `品类`,
               IF(claimed_at IS NULL, '否', '是') AS `有账号登录打开过`, DATE_FORMAT(expires_at + INTERVAL 8 HOUR, '%Y-%m-%d') AS `链接到期`
        FROM free_checks WHERE id = v_check;
        IF v_has_mail THEN
            -- 到期后打码邮箱已清空；同意联系的邮箱还留着，按同样的规则打码显示（FreeCheckEmailRules.Mask）。
            SELECT COALESCE(CONVERT(COALESCE(email_masked, CONCAT(LEFT(email, 1), '***', SUBSTRING(email, LOCATE('@', email)))) USING utf8mb4), '已清空') AS `收件邮箱`,
                   IF(contact_consent AND email IS NOT NULL, '是，会一起删除', '否') AS `还留着供联系的邮箱`,
                   v_mail AS `报告邮件`
            FROM free_check_emails WHERE check_id = v_check;
        END IF;
    END IF;

    -- 6. 逐表统计，或者删除。
    SET v_step = 0;
    steps: LOOP
        SET v_step = (SELECT MIN(step) FROM free_check_delete_plan WHERE step > v_step);
        IF v_step IS NULL THEN LEAVE steps; END IF;
        IF NOT v_delete THEN
            SELECT CONCAT('SELECT COUNT(*) INTO @fcd_rows FROM ', source) INTO @fcd_sql FROM free_check_delete_plan WHERE step = v_step;
        ELSE
            SELECT IF(assignments IS NULL, CONCAT('DELETE t FROM ', source),
                      CONCAT('UPDATE ', SUBSTRING_INDEX(source, ' WHERE ', 1), ' SET ', assignments, ' WHERE ', SUBSTRING_INDEX(source, ' WHERE ', -1)))
            INTO @fcd_sql FROM free_check_delete_plan WHERE step = v_step;
        END IF;
        PREPARE fcd_statement FROM @fcd_sql;
        EXECUTE fcd_statement;
        IF v_delete THEN SET @fcd_rows = ROW_COUNT(); END IF;
        DEALLOCATE PREPARE fcd_statement;
        UPDATE free_check_delete_plan SET row_total = @fcd_rows WHERE step = v_step;
    END LOOP;
    IF v_delete THEN
        IF (SELECT SUM(row_total) FROM free_check_delete_plan WHERE table_name IN ('free_checks', 'sites')) <> 2 THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '体检登记或品牌没有删到';
        END IF;
        COMMIT;
    END IF;

    -- 7. 结果。
    SELECT content AS `内容`, SUM(row_total) AS `行数`
    FROM free_check_delete_plan WHERE content <> '' AND row_total > 0 GROUP BY content ORDER BY MAX(step) DESC;
    SELECT COUNT(*) INTO v_found FROM free_check_delete_copies;
    IF v_found > 0 THEN
        SELECT place AS `数据库以外的副本，要另外删除`, name AS `文件或编号` FROM free_check_delete_copies ORDER BY place, name;
    END IF;
    IF v_delete THEN
        SELECT '已删除' AS `结果`, CONCAT('链接已经打不开。', COALESCE(CONCAT('报告邮件：', v_mail, '。'), ''),
            IF(v_found > 0, '上面列出的副本以后查不到了，还没存的话请存下来，再按说明处理。', '数据库日志、备份等其他副本，请按说明处理。')) AS `说明`;
    ELSEIF v_busy IS NOT NULL THEN
        SELECT '没有删除任何数据' AS `结果`, CONCAT('现在还不能删除：', v_busy) AS `说明`;
    ELSE
        SELECT '没有删除任何数据' AS `结果`, CONCAT('确认码：', v_code, '。核对无误后凭它删除，删除后不能恢复。') AS `说明`;
    END IF;
END//
DELIMITER ;
CALL jogeoai_free_check_delete(@link, @confirm);
-- 执行途中被打断（KILL，或在 mysql 里按 Ctrl-C）时，存储过程里的撤销不会执行，在这里补上；正常结束时没有可撤销的。
ROLLBACK;
DROP PROCEDURE jogeoai_free_check_delete;
DROP TEMPORARY TABLE IF EXISTS free_check_delete_plan, free_check_delete_checks, free_check_delete_tasks, free_check_delete_work, free_check_delete_logins,
    free_check_delete_ledger, free_check_delete_copies;
