-- rollback/094_domestic_platform_conversion_rollback.sql
-- 回滚 094_domestic_platform_conversion.sql：把平台配置反写成旧的按渠道配置（design.md §12）。按平台「当前」的启停、频率、锚点反写，不是恢复转换前的原值：
--   site_targets     每个启用的平台只写一个渠道（App 或网页端）并启用，回答模式为快速；发布后关闭的平台保持关闭。删除 domestic_platform 行，其余旧国内行一律停用。
--   选哪个渠道       先取开关与入口都打开的，再取本周期实际采到的（采到更多的一个），再取此刻有可用账号且未暂停的，再取当前主渠道。官方接口不会被启用。
--                    旧版不会自动换渠道：只按主渠道写，没有网页账号的平台（新版一直由 App 备用采集）回滚后会静默停采。
--   prompt_target_scopes、tenant_monitoring_default_cells  平台键与平台单元格换成同一个渠道的。
--   collection_schedules  国内平台计划只停用，不删除（旧版修改每日监控时刻时靠它找到新版留下的任务），待处理时隙记为 skipped；App、网页计划恢复并沿用下次时隙。
--                    没有主计划的品牌一定有 App 计划，启停与品牌一致，即使没有用 App 采集的平台：旧版的网页计划跟随它。
--   自定义采集计划   不自动恢复。旧版要求计划里的目标全部启用，而官方接口目标反写后都是停用的；恢复原选择会让整个时隙被跳过，国外平台也不采。
--                    脚本结束时列出 094 改过的计划，原选择在 platform_conversion_schedules.selection_snapshot，由运营人工处理。
--   原值表与用户确认保留，供核对；不动历史回答、积分流水和在途任务。
-- 回滚后只能运行带「跨渠道覆盖补丁」的旧版（design §12）；直接用旧镜像会把另一渠道本周期采到的组合再采一遍、再扣一次积分。
-- 执行顺序：备份 → 执行过 096 的库先关闭免费体检入口、等 free_check_emails 没有 waiting / sending 的行（只有新 API 会发这些邮件） → 停新 API → 等新 Worker 处理完待处理时隙后停 Worker → 本脚本 → 同时启动回滚镜像 → 回退前端。093 可以保留。
--   避开每日监控时刻前后 30 分钟。还有待处理时隙时也能执行：国内平台的时隙记为 skipped，当轮要等有人打开该品牌的提问监控，或管理员「补采今日」才会采集。
-- 执行账号：应用账号即可；mysql 客户端须加 --default-character-set=utf8mb4。可重放：不是 converted 状态时直接结束，不改动任何内容。全部改动在一个事务里。
-- 执行后只读核对（第二条应没有结果：同一平台启用了两个渠道）：
--   SELECT status, rolled_back_at FROM platform_conversion_state;
--   SELECT BIN_TO_UUID(site_id), engine, COUNT(*) FROM site_targets WHERE enabled = TRUE AND provider IN ('app_collector', 'web_collector', 'doubao_api', 'deepseek_api',
--     'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao') AND tenant_id <> UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076') GROUP BY site_id, engine HAVING COUNT(*) > 1;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_094_domestic_platform_conversion_rollback//
CREATE PROCEDURE jogeoai_094_domestic_platform_conversion_rollback()
main: BEGIN
    DECLARE now_utc DATETIME(6) DEFAULT UTC_TIMESTAMP(6);
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        ROLLBACK;
        RESIGNAL;
    END;

    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '094 rollback requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'platform_conversion_state') THEN
        LEAVE main;
    END IF;

    DROP TEMPORARY TABLE IF EXISTS jogeoai_094r_channels, jogeoai_094r_platforms, jogeoai_094r_plans;
    -- 每个平台两个渠道各一行：is_open = 开关与入口都打开；is_usable = 另外还有已启用的账号且平台未暂停（与 094 的 channel_states 相同）。
    CREATE TEMPORARY TABLE jogeoai_094r_channels (
        engine VARCHAR(64) NOT NULL, channel VARCHAR(8) NOT NULL, is_open BOOLEAN NOT NULL, is_usable BOOLEAN NOT NULL, is_primary BOOLEAN NOT NULL,
        PRIMARY KEY (engine, channel)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TEMPORARY TABLE jogeoai_094r_platforms (
        owner_id BINARY(16) NOT NULL, engine VARCHAR(64) NOT NULL, channel VARCHAR(8) NOT NULL,
        PRIMARY KEY (owner_id, engine)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TEMPORARY TABLE jogeoai_094r_plans (
        site_id BINARY(16) NOT NULL PRIMARY KEY, tenant_id BINARY(16) NOT NULL, enabled BOOLEAN NOT NULL, local_time TIME NOT NULL, time_zone VARCHAR(100) NOT NULL,
        next_slot_at DATETIME(6) NULL, needs_app BOOLEAN NOT NULL, needs_web BOOLEAN NOT NULL) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    START TRANSACTION;
    IF COALESCE((SELECT status FROM platform_conversion_state WHERE id = 1 FOR UPDATE), '') <> 'converted' THEN
        ROLLBACK;
        LEAVE main;
    END IF;

    -- 1. 选渠道。
    INSERT INTO jogeoai_094r_channels (engine, channel, is_open, is_usable, is_primary)
    SELECT r.platform_code, c.channel,
           COALESCE((SELECT s.enabled FROM collection_channel_switches s WHERE s.channel = c.channel), c.channel = 'app')
             AND EXISTS (SELECT 1 FROM collector_platform_entries e WHERE e.platform_code = r.platform_code AND e.region = 'cn' AND e.enabled = TRUE AND e.channel = c.entry_channel),
           NOT EXISTS (SELECT 1 FROM collector_app_platform_states a WHERE c.channel = 'app' AND a.platform_code = r.platform_code AND a.paused_at IS NOT NULL)
             AND NOT EXISTS (SELECT 1 FROM collector_web_platform_states w WHERE c.channel = 'web' AND w.platform_code = r.platform_code AND w.paused_at IS NOT NULL)
             AND EXISTS (SELECT 1 FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                         WHERE b.platform_code = r.platform_code AND CONVERT(b.channel USING utf8mb4) = c.channel AND b.approved_at IS NOT NULL AND n.status = 'active'
                           AND (b.status = 'active' OR b.stop_reason IN ('device_offline', 'version_mismatch', 'contract_unverified', 'contract_changed'))),
           r.primary_channel = c.channel
    FROM platform_collection_routes r JOIN (SELECT 'app' AS channel, 'consumer_app' AS entry_channel UNION ALL SELECT 'web', 'consumer_web') c
    WHERE r.version = (SELECT MAX(x.version) FROM platform_collection_routes x WHERE x.platform_code = r.platform_code);
    INSERT INTO jogeoai_094r_platforms (owner_id, engine, channel)
    WITH collected AS (
        -- 本周期采到的：截止时间还没到、检测已成功的国内平台任务。按团队与截止时间的索引取（093 建立），不扫描全部历史回答。
        SELECT k.site_id, t.platform_code AS engine, IF(t.channel = 'consumer_app', 'app', 'web') AS channel, COUNT(*) AS answers
        FROM tenants n STRAIGHT_JOIN collector_tasks t FORCE INDEX (ix_collector_tasks_tenant_deadline) ON t.tenant_id = n.id AND t.deadline_at > now_utc
        STRAIGHT_JOIN visibility_checks k ON k.id = t.check_id
        WHERE t.route_version IS NOT NULL AND k.status = 'succeeded'
        GROUP BY k.site_id, t.platform_code, IF(t.channel = 'consumer_app', 'app', 'web')
    ), wanted AS (
        SELECT DISTINCT site_id AS owner_id, engine FROM site_targets WHERE provider = 'domestic_platform'
        UNION
        SELECT DISTINCT x.site_id, r.platform_code FROM prompt_target_scopes x JOIN platform_collection_routes r
            ON x.target_key = SHA2(CONCAT('domestic_platform|', r.platform_code, '|platform|CN|zh-CN'), 256) COLLATE utf8mb4_0900_bin
        UNION
        SELECT DISTINCT tenant_id, engine FROM tenant_monitoring_default_cells WHERE provider = 'domestic_platform'
    )
    SELECT owner_id, engine, channel
    FROM (SELECT w.owner_id, w.engine, c.channel,
                 ROW_NUMBER() OVER (PARTITION BY w.owner_id, w.engine ORDER BY c.is_open DESC, COALESCE(g.answers, 0) DESC, c.is_usable DESC, c.is_primary DESC, c.channel) AS pick
          FROM wanted w JOIN jogeoai_094r_channels c ON c.engine = w.engine
          LEFT JOIN collected g ON g.site_id = w.owner_id AND g.engine = w.engine AND g.channel = c.channel) o
    WHERE pick = 1;

    -- 2. 品牌目标：先把旧国内行全部停用，再写每个启用平台选中的一行。
    UPDATE site_targets t SET t.enabled = FALSE, t.updated_at = now_utc
    WHERE t.enabled = TRUE AND t.provider IN ('app_collector', 'web_collector', 'doubao_api', 'deepseek_api', 'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao')
      AND t.tenant_id NOT IN (UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059'), UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071'),
                              UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076'));
    INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, monitoring_enabled_at,
                              answer_mode, frequency, frequency_anchor, device, created_at, updated_at)
    SELECT UUID_TO_BIN(UUID()), t.tenant_id, t.site_id, IF(p.channel = 'app', 'app_collector', 'web_collector'), t.engine, IF(p.channel = 'app', 'app', 'consumer_web'), 'CN', 'zh-CN',
           SHA2(CONCAT(IF(p.channel = 'app', 'app_collector|', 'web_collector|'), t.engine, IF(p.channel = 'app', '|app', '|consumer_web'), '|CN|zh-CN'), 256),
           TRUE, t.monitoring_enabled_at, NULL, t.frequency, t.frequency_anchor, NULL, now_utc, now_utc
    FROM (SELECT * FROM site_targets WHERE provider = 'domestic_platform' AND enabled = TRUE) t
    JOIN jogeoai_094r_platforms p ON p.owner_id = t.site_id AND p.engine = t.engine
    ON DUPLICATE KEY UPDATE enabled = TRUE, monitoring_enabled_at = VALUES(monitoring_enabled_at), answer_mode = NULL, frequency = VALUES(frequency),
        frequency_anchor = VALUES(frequency_anchor), updated_at = now_utc;

    -- 3. 提问的平台范围、团队默认。
    INSERT IGNORE INTO prompt_target_scopes (tenant_id, site_id, prompt_id, target_key, created_at)
    SELECT x.tenant_id, x.site_id, x.prompt_id,
           SHA2(CONCAT(IF(p.channel = 'app', 'app_collector|', 'web_collector|'), p.engine, IF(p.channel = 'app', '|app', '|consumer_web'), '|CN|zh-CN'), 256), x.created_at
    FROM (SELECT * FROM prompt_target_scopes) x JOIN jogeoai_094r_platforms p ON p.owner_id = x.site_id
        AND x.target_key = SHA2(CONCAT('domestic_platform|', p.engine, '|platform|CN|zh-CN'), 256) COLLATE utf8mb4_0900_bin;
    UPDATE site_brand_settings b SET b.target_config_version = b.target_config_version + 1, b.updated_at = now_utc
    WHERE EXISTS (SELECT 1 FROM jogeoai_094r_platforms p WHERE p.owner_id = b.site_id);
    DELETE x FROM prompt_target_scopes x JOIN jogeoai_094r_channels c
        ON x.target_key = SHA2(CONCAT('domestic_platform|', c.engine, '|platform|CN|zh-CN'), 256) COLLATE utf8mb4_0900_bin WHERE c.is_primary;
    UPDATE tenant_monitoring_defaults d SET d.config_version = d.config_version + 1, d.updated_at = now_utc
    WHERE EXISTS (SELECT 1 FROM tenant_monitoring_default_cells c WHERE c.tenant_id = d.tenant_id AND c.provider = 'domestic_platform');
    INSERT IGNORE INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency, device)
    SELECT c.tenant_id, IF(p.channel = 'app', 'app_collector', 'web_collector'), c.engine, '', c.frequency, ''
    FROM (SELECT * FROM tenant_monitoring_default_cells WHERE provider = 'domestic_platform') c JOIN jogeoai_094r_platforms p ON p.owner_id = c.tenant_id AND p.engine = c.engine;
    DELETE FROM tenant_monitoring_default_cells WHERE provider = 'domestic_platform';

    -- 4. 计划。启停、时区跟随主计划；没有主计划时跟随国内平台计划。
    INSERT INTO jogeoai_094r_plans (site_id, tenant_id, enabled, local_time, time_zone, next_slot_at, needs_app, needs_web)
    SELECT d.site_id, d.tenant_id, COALESCE(m.enabled, d.enabled), d.local_time, COALESCE(m.time_zone, d.time_zone),
           IF(COALESCE(m.enabled, d.enabled), COALESCE(d.next_slot_at, m.next_slot_at), NULL),
           m.id IS NULL OR EXISTS (SELECT 1 FROM site_targets t WHERE t.site_id = d.site_id AND t.provider = 'app_collector' AND t.enabled = TRUE),
           EXISTS (SELECT 1 FROM site_targets t WHERE t.site_id = d.site_id AND t.provider = 'web_collector' AND t.enabled = TRUE)
    FROM (SELECT s.*, ROW_NUMBER() OVER (PARTITION BY s.site_id ORDER BY s.created_at, s.id) AS pick FROM collection_schedules s WHERE s.name = 'jogeoai:auto-prompt-monitoring:domestic:v1') d
    LEFT JOIN (SELECT s.*, ROW_NUMBER() OVER (PARTITION BY s.site_id ORDER BY s.created_at, s.id) AS pick FROM collection_schedules s WHERE s.name = 'jogeoai:auto-prompt-monitoring:v1') m
        ON m.site_id = d.site_id AND m.pick = 1
    WHERE d.pick = 1;
    UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
    SET s.status = 'skipped', s.skip_code = 'SCHEDULE_DISABLED', s.skip_message = '采集计划已停用，本时隙未提交，也未预留积分。'
    WHERE p.name = 'jogeoai:auto-prompt-monitoring:domestic:v1' AND s.status = 'pending' AND s.run_id IS NULL;
    UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL, version = version + 1, updated_at = now_utc
    WHERE name = 'jogeoai:auto-prompt-monitoring:domestic:v1' AND (enabled = TRUE OR next_slot_at IS NOT NULL);
    UPDATE collection_schedules p JOIN jogeoai_094r_plans n ON n.site_id = p.site_id
    SET p.enabled = n.enabled, p.local_time = n.local_time, p.time_zone = n.time_zone, p.next_slot_at = n.next_slot_at, p.version = p.version + 1, p.updated_at = now_utc
    WHERE p.name IN ('jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:web:v1');
    INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone, selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
    SELECT UUID_TO_BIN(UUID()), n.tenant_id, n.site_id, k.name, 'daily', NULL, n.local_time, n.time_zone,
           JSON_OBJECT('promptIds', JSON_ARRAY(), 'targets', JSON_ARRAY(), 'sampleCount', 1), n.enabled, n.next_slot_at, 0, now_utc, now_utc
    FROM jogeoai_094r_plans n
    JOIN (SELECT 'jogeoai:auto-prompt-monitoring:app:v1' AS name, TRUE AS is_app UNION ALL SELECT 'jogeoai:auto-prompt-monitoring:web:v1', FALSE) k ON IF(k.is_app, n.needs_app, n.needs_web)
    WHERE NOT EXISTS (SELECT 1 FROM (SELECT site_id, name FROM collection_schedules) p WHERE p.site_id = n.site_id AND p.name = k.name);

    -- 5. 平台行与状态。
    DELETE FROM site_targets WHERE provider = 'domestic_platform';
    UPDATE platform_conversion_state SET status = 'rolled_back', rolled_back_at = now_utc WHERE id = 1;
    COMMIT;
    DROP TEMPORARY TABLE IF EXISTS jogeoai_094r_channels, jogeoai_094r_platforms, jogeoai_094r_plans;

    SELECT BIN_TO_UUID(o.schedule_id) AS `需人工处理的自定义计划`, s.name AS `名称`, t.name AS `团队`, b.display_name AS `品牌`, IF(o.enabled, '启用', '停用') AS `转换前`, IF(s.enabled, '启用', '停用') AS `现在`,
           IF(s.version = o.converted_version, '否', '是') AS `转换后又改过`
    FROM platform_conversion_schedules o JOIN collection_schedules s ON s.id = o.schedule_id JOIN sites b ON b.id = o.site_id JOIN tenants t ON t.id = o.tenant_id
    ORDER BY t.name, b.display_name, s.name;
END//
DELIMITER ;
CALL jogeoai_094_domestic_platform_conversion_rollback();
DROP PROCEDURE jogeoai_094_domestic_platform_conversion_rollback;
