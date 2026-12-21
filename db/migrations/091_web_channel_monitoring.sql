-- 091_web_channel_monitoring.sql
-- 国内模型监控配置增加网页端采集（网页采集重做 T5；Trellis 12-21-web-channel-monitoring-api，design.md §2、§10）。
-- 网页端目标（provider web_collector，国内 7 个平台：豆包、DeepSeek、元宝、千问、Kimi、智谱清言、文心）进入每日监控，由网页节点领取。
-- 本迁移做三件事，不修改任何品牌的站点目标（site_targets）、提问平台范围或计划：
--   1. 采集渠道开关表的约束 ck_collection_channel_switches_device_channel（062 起的名字）增加 'web'：
--      check_clause 已含 web 时跳过，否则一条 ALTER 同时 DROP 并 ADD（单条 ALTER 是原子的，中断不会留下没有 CHECK 的表）。
--   2. 写入「网页采集」开关行 web = 关闭（enabled = FALSE、updated_by = NULL）。缺行时代码也按关闭（CollectionChannelRules.EnabledWhenMissing）；
--      发布完成、网页账号与产能就绪后，由系统管理员在后台「采集渠道」打开，打开后立即对全部租户生效。
--   3. 只在本次执行新写入了 web 行时（首次执行；评审 #10a），给已保存的团队默认配置补网页端单元格：
--      对每个在 tenant_monitoring_default_cells 里至少有 1 个单元格的租户，为 consumer_web 入口已启用
--      （collector_platform_entries.channel = 'consumer_web' AND enabled = TRUE）的上述 7 个平台各插入
--      (tenant_id, 'web_collector', engine, answer_mode = '', device = '')，answer_mode 空串 = 快速（网页端只有快速）；
--      frequency 取该租户现有单元格里占多数的频率，并列时取更高频（daily > every_three_days > weekly）；
--      有插入的租户 tenant_monitoring_defaults.config_version + 1（updated_by / updated_at 不变）。没有单元格的租户（未保存团队默认，
--      走系统基线）不补。团队默认只在新品牌首次开启监控时用到，已在运行的品牌不变。
--      第 2、3 步在同一个事务里：中途失败整体回滚（web 行也不写），重新执行即可从头补齐。
--      重放（web 行已存在）时第 3 步整步跳过：管理员之后删掉的网页单元格不会被补回，config_version 也不再增加。
-- 前置：060 / 062（开关表与新约束名、团队默认 device 列）、088（团队默认频率只剩三档）、090（web_node 执行器）；缺少时 SIGNAL，不做任何修改。
-- 网页领取 / 截止暂不加专用索引（沿用 ix_collector_tasks_app_claim 等现有索引），发布前按生产量核对执行计划，不够再补迁移。
-- 执行账号：应用账号即可（与 060 / 062 相同；不建触发器、不用临时表）；mysql 客户端须加 --default-character-set=utf8mb4；
--   手动执行于 001–090 之后；API / Worker 启动不会执行本文件。
-- 发布顺序：执行本迁移 → 同时发布 API / Worker（开关为关，行为不变）→ 重新生成前端类型并发布前端 → 账号与产能就绪后在后台打开「网页采集」。
-- 未执行本迁移时：开关表没有 web 行，按关闭处理，网页端行不显示、不排程；后台开关列表不返回「网页采集」，
--   PUT /api/v1/admin/collection-channels/web 返回 503 WEB_CHANNEL_SCHEMA_NOT_MIGRATED。
-- 回滚（design §11）：关闭「网页采集」→ 回退前端 → 执行 rollback/091_web_channel_monitoring_pre_rollback.sql（停用网页计划，
--   回退代码之前执行）→ 同时回退 API / Worker → 需要时执行 rollback/091_web_channel_monitoring_rollback.sql。
--
-- 执行前后的只读核对：
--   SELECT channel, enabled, updated_by IS NULL AS seed FROM collection_channel_switches ORDER BY channel;
--   SELECT check_clause FROM information_schema.check_constraints
--     WHERE constraint_schema = DATABASE() AND constraint_name = 'ck_collection_channel_switches_device_channel';
--   SELECT platform_code, enabled FROM collector_platform_entries WHERE channel = 'consumer_web' ORDER BY platform_code;
--   SELECT COUNT(DISTINCT tenant_id) AS tenants_with_cells FROM tenant_monitoring_default_cells;
--   SELECT provider, frequency, COUNT(*) AS cells, COUNT(DISTINCT tenant_id) AS tenants
--     FROM tenant_monitoring_default_cells GROUP BY provider, frequency;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring//
CREATE PROCEDURE jogeoai_091_web_channel_monitoring()
BEGIN
    DECLARE web_row_existed BOOLEAN DEFAULT FALSE;
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        ROLLBACK;
        RESIGNAL;
    END;

    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collection_channel_switches_device_channel')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'tenant_monitoring_default_cells' AND column_name = 'device') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 091 requires migrations 060 and 062';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%every\_three\_days%')
        OR EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%twice\_daily%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 091 requires migration 088 (three team default frequencies)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_android_web_executor' AND check_clause LIKE '%web\_node%')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_platform_entries') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 091 requires migrations 049 and 090';
    END IF;

    -- 1. Allow the web switch row (062 name kept).
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%') THEN
        ALTER TABLE collection_channel_switches DROP CHECK ck_collection_channel_switches_device_channel,
            ADD CONSTRAINT ck_collection_channel_switches_device_channel CHECK (channel IN ('api','app','cloro_android','web'));
    END IF;

    START TRANSACTION;
    -- 2. Read whether the web row already exists (locks the key, so two concurrent runs cannot both take the first-run branch).
    SELECT COUNT(*) > 0 INTO web_row_existed FROM collection_channel_switches WHERE channel = 'web' FOR UPDATE;

    -- 3. First run only: web cells for saved team defaults (versions first: same lock order as a team save, defaults then cells).
    IF NOT web_row_existed THEN
        UPDATE tenant_monitoring_defaults d SET d.config_version = d.config_version + 1
        WHERE EXISTS (SELECT 1 FROM tenant_monitoring_default_cells c WHERE c.tenant_id = d.tenant_id)
          AND EXISTS (SELECT 1
                FROM (SELECT 'doubao' AS engine UNION ALL SELECT 'deepseek' UNION ALL SELECT 'tencent_yuanbao' UNION ALL SELECT 'qwen'
                      UNION ALL SELECT 'kimi' UNION ALL SELECT 'zhipu_qingyan' UNION ALL SELECT 'ernie') p
                WHERE EXISTS (SELECT 1 FROM collector_platform_entries e
                              WHERE e.platform_code = p.engine AND e.channel = 'consumer_web' AND e.enabled = TRUE)
                  AND NOT EXISTS (SELECT 1 FROM tenant_monitoring_default_cells w
                                  WHERE w.tenant_id = d.tenant_id AND w.provider = 'web_collector' AND w.engine = p.engine
                                    AND w.answer_mode = '' AND w.device = ''));

        INSERT IGNORE INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency, device)
        WITH counted AS (
            SELECT tenant_id, frequency,
                   ROW_NUMBER() OVER (PARTITION BY tenant_id ORDER BY COUNT(*) DESC,
                       CASE frequency WHEN 'daily' THEN 1 WHEN 'every_three_days' THEN 2 ELSE 3 END) AS pick
            FROM tenant_monitoring_default_cells
            GROUP BY tenant_id, frequency
        )
        SELECT f.tenant_id, 'web_collector', p.engine, '', f.frequency, ''
        FROM counted f
        CROSS JOIN (SELECT 'doubao' AS engine UNION ALL SELECT 'deepseek' UNION ALL SELECT 'tencent_yuanbao' UNION ALL SELECT 'qwen'
                    UNION ALL SELECT 'kimi' UNION ALL SELECT 'zhipu_qingyan' UNION ALL SELECT 'ernie') p
        WHERE f.pick = 1
          AND EXISTS (SELECT 1 FROM collector_platform_entries e
                      WHERE e.platform_code = p.engine AND e.channel = 'consumer_web' AND e.enabled = TRUE);

        INSERT IGNORE INTO collection_channel_switches (channel, enabled, updated_by, updated_at)
        VALUES ('web', FALSE, NULL, UTC_TIMESTAMP(6));
    END IF;
    COMMIT;
END//
DELIMITER ;

CALL jogeoai_091_web_channel_monitoring();
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring;
