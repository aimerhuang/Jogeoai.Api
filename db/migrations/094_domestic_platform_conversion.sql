-- 094_domestic_platform_conversion.sql
-- 国内平台旧配置转换（Trellis 12-23-domestic-channel-unify，PRD 第 7 节、design.md §11）：App、网页端、官方接口合并成每个平台一份配置。只改数据，不改结构。
--   site_targets                     每个品牌每个平台一行 domestic_platform：仍开启的渠道里任一启用即启用，频率取最高，锚点取提供该频率的行；旧国内行停用保留。
--   prompt_target_scopes             指向任一渠道（含 |fast、|deep）的键换成平台键并去重；国外的键与无法识别的键不动。
--   tenant_monitoring_default_cells  国内单元格合并为平台单元格，规则相同；只剩网页端单元格的平台须确认才保留。
--   collection_schedules             App、网页计划停用；每个品牌一个国内平台计划，启停、时区、时刻与下次时隙依次取自主计划、App 计划、网页计划。
--                                    自定义采集计划去掉国内目标；去掉后为空的停用（选择保留原样，供查看）。
--   schedule_slots                   App、网页计划的待处理时隙记为 skipped / PLAN_RETIRED。
--   深度思考不带入（以后一律快速回答，10 积分）；旧桌面网页（domestic_collector）、国外平台、系统租户（免费体检、网页采集验证、公开榜单）不动；
--   历史回答、积分流水、在途任务不动。改写前的原值写入 platform_conversion_{targets,prompt_scopes,team_cells,schedules}。
-- 前置：093；发布前清单（scripts/domestic-platform-conversion-preview.sql）里需要确认的每一项都已写入 platform_conversion_confirmations。
-- 拒绝执行（SIGNAL，不作任何修改）：缺 093；主计划或自定义计划还有待处理的时隙；有未确认的项、确认后配置又变了或新出现「停采」的项，或只能停用却确认为启用的项。
-- 执行账号：应用账号即可（需要建存储过程与临时表的权限；不建触发器）；mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 执行顺序：备份 → 093 → 清单与用户确认 → 停旧 API → 等旧 Worker 处理完待处理时隙后停 Worker → 再运行一次清单 → 本迁移 → 同时启动新 API / Worker。
--   执行期间不能有旧版或新版的 API / Worker 在运行；避开每日监控时刻前后 30 分钟。
-- 可重放：已是 converted 时直接结束，不改动任何内容。全部改动在一个事务里，中途失败整体回滚。没有业务数据的新环境直接进入 converted。
--   执行 094 回滚后可以再次执行：原值表清空重写，已有的国内平台计划按当时的计划重新对齐；需要确认的项重新核对。
-- 回滚：db/migrations/rollback/094_domestic_platform_conversion_rollback.sql，之后只能运行带「跨渠道覆盖补丁」的旧版（design §12）。
--
-- 执行后只读核对：
--   SELECT status, converted_at FROM platform_conversion_state;
--   SELECT provider, enabled, COUNT(*) FROM site_targets GROUP BY provider, enabled ORDER BY provider, enabled;
--   SELECT name, enabled, COUNT(*), MIN(next_slot_at) FROM collection_schedules GROUP BY name, enabled ORDER BY name;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_094_domestic_platform_conversion//
CREATE PROCEDURE jogeoai_094_domestic_platform_conversion()
main: BEGIN
    DECLARE now_utc DATETIME(6) DEFAULT UTC_TIMESTAMP(6);
    DECLARE refused INT DEFAULT 0;
    DECLARE problem VARCHAR(128);
    DECLARE previous_length BIGINT UNSIGNED DEFAULT @@SESSION.group_concat_max_len;
    DECLARE plan_id BINARY(16);
    DECLARE plan_selection JSON;
    DECLARE position INT;
    DECLARE finished BOOLEAN DEFAULT FALSE;
    DECLARE trimmed CURSOR FOR SELECT scope_id FROM jogeoai_094_items WHERE scope = 'schedule' AND kind = 'trimmed';
    DECLARE CONTINUE HANDLER FOR NOT FOUND SET finished = TRUE;
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        ROLLBACK;
        SET SESSION group_concat_max_len = previous_length;
        RESIGNAL;
    END;

    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '094 requires a selected database';
    END IF;
    -- 093 的最后一步是这个索引，有它就说明 093 已完整执行。
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_leased') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 094 requires migration 093 (platform collection routes)';
    END IF;

    SET SESSION group_concat_max_len = 16777216;
    -- 临时表只在本连接可见；建临时表不会提交事务，先建好再开始。
    DROP TEMPORARY TABLE IF EXISTS jogeoai_094_items, jogeoai_094_scopes, jogeoai_094_plans;
    CREATE TEMPORARY TABLE jogeoai_094_items (
        scope VARCHAR(16) NOT NULL, scope_id BINARY(16) NOT NULL, tenant_id BINARY(16) NOT NULL, platform_code VARCHAR(64) NOT NULL, kind VARCHAR(16) NOT NULL,
        enabled BOOLEAN NOT NULL, frequency VARCHAR(16) NULL, frequency_anchor DATE NULL, monitoring_enabled_at DATETIME(6) NULL,
        category VARCHAR(32) NOT NULL, only_disable BOOLEAN NOT NULL, fingerprint CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        PRIMARY KEY (scope, scope_id, platform_code)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TEMPORARY TABLE jogeoai_094_scopes (
        prompt_id BINARY(16) NOT NULL, target_key CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL, tenant_id BINARY(16) NOT NULL, site_id BINARY(16) NOT NULL,
        engine VARCHAR(64) NOT NULL, created_at DATETIME(6) NOT NULL,
        PRIMARY KEY (prompt_id, target_key)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TEMPORARY TABLE jogeoai_094_plans (
        site_id BINARY(16) NOT NULL PRIMARY KEY, tenant_id BINARY(16) NOT NULL, enabled BOOLEAN NOT NULL, local_time TIME NOT NULL, time_zone VARCHAR(100) NOT NULL,
        next_slot_at DATETIME(6) NULL) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    START TRANSACTION;
    IF (SELECT status FROM platform_conversion_state WHERE id = 1 FOR UPDATE) = 'converted' THEN
        ROLLBACK;
        SET SESSION group_concat_max_len = previous_length;
        LEAVE main;
    END IF;

    -- 1. 待处理的时隙：里面冻结的选择可能含官方接口目标，转换后整个时隙会被跳过，同一时隙的国外平台也不采。
    SELECT COUNT(*) INTO refused FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
    WHERE s.status = 'pending' AND s.run_id IS NULL
      AND p.name NOT IN ('jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1',
                         'jogeoai:auto-prompt-monitoring:web:v1', 'jogeoai:auto-prompt-monitoring:domestic:v1')
      AND p.tenant_id NOT IN (UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059'), UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071'),
                              UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076'));
    IF refused > 0 THEN
        SET problem = CONCAT('094 refused: ', refused, ' pending slots of main or custom schedules, let the old Worker finish them first');
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = problem;
    END IF;

    -- 2. 重新计算，与清单用同一段 SQL。
    INSERT INTO jogeoai_094_items (scope, scope_id, tenant_id, platform_code, kind, enabled, frequency, frequency_anchor, monitoring_enabled_at, category, only_disable, fingerprint)
-- >>> 共用计算（scripts/domestic-platform-conversion-preview.sql 与 db/migrations/094_domestic_platform_conversion.sql 逐字相同，改一处必须同时改另一处）
WITH platforms AS (
    -- 7 个国内平台与各自的官方接口 Provider（文心没有）。
    SELECT 'doubao' COLLATE utf8mb4_0900_ai_ci AS engine, '豆包' COLLATE utf8mb4_0900_ai_ci AS label, 'doubao_api' COLLATE utf8mb4_0900_ai_ci AS api_provider, 1 AS sort_no
    UNION ALL SELECT 'deepseek', 'DeepSeek', 'deepseek_api', 2
    UNION ALL SELECT 'qwen', '千问', 'packy_qwen', 3
    UNION ALL SELECT 'zhipu_qingyan', '智谱清言', 'packy_glm', 4
    UNION ALL SELECT 'kimi', 'Kimi', 'packy_kimi', 5
    UNION ALL SELECT 'tencent_yuanbao', '腾讯元宝', 'packy_yuanbao', 6
    UNION ALL SELECT 'ernie', '文心一言', NULL, 7
), system_tenants AS (
    -- 首页免费体检、网页采集验证、公开行业榜单：不转换。
    SELECT UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059') AS id
    UNION ALL SELECT UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071')
    UNION ALL SELECT UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076')
), switches AS (
    -- 采集方式开关；缺行时与代码一致：国内 API 与网页采集按关闭，App 按开启。
    SELECT 'api' COLLATE utf8mb4_0900_ai_ci AS channel, '官方接口' COLLATE utf8mb4_0900_ai_ci AS label, COALESCE((SELECT MAX(enabled) FROM collection_channel_switches WHERE channel = 'api'), 0) AS is_on
    UNION ALL SELECT 'app', 'App', COALESCE((SELECT MAX(enabled) FROM collection_channel_switches WHERE channel = 'app'), 1)
    UNION ALL SELECT 'web', '网页端', COALESCE((SELECT MAX(enabled) FROM collection_channel_switches WHERE channel = 'web'), 0)
), channel_states AS (
    -- App / 网页端此刻的状态。已启用的账号与 PlatformRouteRules.IsEnabledAccount 相同：已批准、节点启用、未停止或停止原因会自动解除。
    SELECT p.engine, s.channel, s.is_on,
           EXISTS (SELECT 1 FROM collector_platform_entries e WHERE e.platform_code = p.engine AND e.region = 'cn' AND e.enabled = TRUE
                     AND e.channel = IF(s.channel = 'app', 'consumer_app', 'consumer_web')) AS entry_on,
           NOT EXISTS (SELECT 1 FROM collector_app_platform_states a WHERE s.channel = 'app' AND a.platform_code = p.engine AND a.paused_at IS NOT NULL)
             AND NOT EXISTS (SELECT 1 FROM collector_web_platform_states w WHERE s.channel = 'web' AND w.platform_code = p.engine AND w.paused_at IS NOT NULL) AS running,
           EXISTS (SELECT 1 FROM collector_app_bindings b JOIN collector_app_nodes n ON n.node_id = b.node_id
                   WHERE b.platform_code = p.engine AND CONVERT(b.channel USING utf8mb4) = s.channel AND b.approved_at IS NOT NULL AND n.status = 'active'
                     AND (b.status = 'active' OR b.stop_reason IN ('device_offline', 'version_mismatch', 'contract_unverified', 'contract_changed'))) AS has_account
    FROM platforms p CROSS JOIN switches s WHERE s.channel <> 'api'
), routes AS (
    -- 当前的主备设置，以及转换后此刻会用哪个渠道（NULL = 主备都不可用）。
    SELECT r.platform_code AS engine, r.primary_channel, r.backup_channel,
           (SELECT c.channel FROM channel_states c
            WHERE c.engine = r.platform_code AND c.channel IN (r.primary_channel, r.backup_channel) AND c.is_on AND c.entry_on AND c.running AND c.has_account
            ORDER BY c.channel = r.primary_channel DESC LIMIT 1) AS usable_channel
    FROM platform_collection_routes r
    WHERE r.version = (SELECT MAX(x.version) FROM platform_collection_routes x WHERE x.platform_code = r.platform_code)
), system_plans AS (
    -- 品牌现有的系统计划，按「主计划、App 计划、网页计划」取第一个作为依据。
    SELECT s.*, ROW_NUMBER() OVER (PARTITION BY s.site_id ORDER BY s.name = 'jogeoai:auto-prompt-monitoring:v1' DESC,
               s.name = 'jogeoai:auto-prompt-monitoring:app:v1' DESC, s.created_at, s.id) AS pick
    FROM collection_schedules s
    WHERE s.name IN ('jogeoai:auto-prompt-monitoring:v1', 'jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:web:v1')
), brands AS (
    -- 归档的品牌与已删除的团队照常转换，但不进入需要确认的清单（live = 0）。
    SELECT s.id AS site_id, s.tenant_id, t.name AS tenant_name, s.display_name AS site_name, s.status = 'active' AND t.deleted_at IS NULL AS live,
           l.enabled AS plan_enabled, l.name AS lead_plan,
           DATE(COALESCE(CONVERT_TZ(UTC_TIMESTAMP(6), '+00:00', COALESCE(l.time_zone, b.time_zone)), UTC_TIMESTAMP(6) + INTERVAL 8 HOUR)) AS today
    FROM sites s JOIN tenants t ON t.id = s.tenant_id
    LEFT JOIN site_brand_settings b ON b.site_id = s.id
    LEFT JOIN system_plans l ON l.site_id = s.id AND l.pick = 1
    WHERE s.tenant_id NOT IN (SELECT id FROM system_tenants)
), target_rows AS (
    -- 现有的国内目标行。旧桌面网页（domestic_collector）不参与。collecting = 现在真的会被采集（不看账号与平台暂停）：
    --   官方接口只由主计划采集；App 由主计划或 App 计划带动；网页端由任一系统计划带动。还没有系统计划的品牌按开始监控以后计算。
    --   App 与网页端的行没有锚点时从不到期（MonitoringFrequencyRules.IsDue）。
    SELECT t.id, t.site_id, t.tenant_id, t.engine, t.target_key, t.enabled, t.frequency, t.frequency_anchor, t.monitoring_enabled_at, s.channel, s.is_on, s.channel = 'api' OR c.entry_on AS entry_on,
           t.enabled AND s.is_on AND (s.channel = 'api' OR c.entry_on AND t.frequency_anchor IS NOT NULL)
             AND (b.lead_plan IS NULL OR b.lead_plan = 'jogeoai:auto-prompt-monitoring:v1' OR s.channel = 'web'
                  OR s.channel = 'app' AND b.lead_plan = 'jogeoai:auto-prompt-monitoring:app:v1') AS collecting,
           CASE t.frequency WHEN 'daily' THEN 1 WHEN 'every_three_days' THEN 2 ELSE 3 END AS frequency_rank,
           CASE t.frequency WHEN 'daily' THEN 7.0 WHEN 'every_three_days' THEN 7.0 / 3 ELSE 1.0 END
             * IF(s.channel = 'app' AND t.answer_mode = 'deep', 15, 10) AS weekly_credits
    FROM site_targets t
    JOIN brands b ON b.site_id = t.site_id
    JOIN platforms p ON p.engine = t.engine
    JOIN switches s ON s.channel = CASE t.provider WHEN 'app_collector' THEN 'app' WHEN 'web_collector' THEN 'web' WHEN p.api_provider THEN 'api' END
    LEFT JOIN channel_states c ON c.engine = t.engine AND c.channel = s.channel
), site_platforms AS (
    -- merged：仍开启的渠道里有启用的行 → 启用。closed_only：只有已关闭渠道的配置 → 确认后才启用。
    -- closed_ignored：仍开启的渠道都已停用，启用的只在已关闭的渠道 → 保持停用。disabled：本来就没有启用。
    SELECT site_id, tenant_id, engine, MAX(collecting) AS collecting,
           CASE WHEN MAX(enabled AND is_on) THEN 'merged' WHEN MAX(enabled) = 0 THEN 'disabled' WHEN MAX(is_on) THEN 'closed_ignored' ELSE 'closed_only' END AS kind,
           GROUP_CONCAT(CONCAT_WS(',', channel, target_key, enabled, frequency, COALESCE(frequency_anchor, '-'), COALESCE(collecting, 0)) ORDER BY channel, target_key SEPARATOR ';') AS row_text
    FROM target_rows GROUP BY site_id, tenant_id, engine
), site_choices AS (
    -- 频率取最高的一行；并列时先取有锚点的，再取主渠道、备用渠道的。
    SELECT r.site_id, r.engine, g.kind, r.frequency, r.frequency_rank, r.frequency_anchor, r.monitoring_enabled_at,
           ROW_NUMBER() OVER (PARTITION BY r.site_id, r.engine ORDER BY r.frequency_rank, r.frequency_anchor IS NULL,
               r.channel = u.primary_channel DESC, r.channel <=> u.backup_channel DESC, r.id) AS pick
    FROM target_rows r
    JOIN site_platforms g ON g.site_id = r.site_id AND g.engine = r.engine
    JOIN routes u ON u.engine = r.engine
    WHERE CASE g.kind WHEN 'merged' THEN r.enabled AND r.is_on WHEN 'closed_only' THEN r.enabled ELSE TRUE END
), prompt_rows AS (
    -- 启用中的提问。eligible 与 AppPromptRules 相同：不超过 200 个 UTF-16 字符，不含换行、控制字符和网址。
    SELECT q.*, CHAR_LENGTH(q.body) > 0 AND LENGTH(CONVERT(q.body USING utf16)) / 2 <= 200
             AND NOT REGEXP_LIKE(q.body, '[\\p{Cc}\\x{2028}\\x{2029}]') AND NOT REGEXP_LIKE(q.body, 'https?://|(^|[^a-z0-9])www\\.[a-z0-9]', 'i') AS eligible,
           EXISTS (SELECT 1 FROM prompt_app_exclusions x WHERE x.active_prompt_id = q.prompt_id) AS excluded
    FROM (SELECT p.id AS prompt_id, p.site_id, p.target_scope = 'custom' AS is_custom,
                 REGEXP_REPLACE(p.content, '^\\p{White_Space}+|\\p{White_Space}+$', '') AS body
          FROM prompts p JOIN brands b ON b.site_id = p.site_id WHERE p.enabled = TRUE AND p.archived_at IS NULL) q
), domestic_keys AS (
    -- 目标键 → 平台的固定写法（含历史的 |fast、|deep 段）。
    SELECT f.engine, SHA2(CONCAT(f.head, m.tail), 256) COLLATE utf8mb4_0900_bin AS target_key
    FROM (SELECT engine, CONCAT('app_collector|', engine, '|app|CN|zh-CN') AS head FROM platforms
          UNION ALL SELECT engine, CONCAT('web_collector|', engine, '|consumer_web|CN|zh-CN') FROM platforms
          UNION ALL SELECT engine, CONCAT(api_provider, '|', engine, '|api|CN|zh-CN') FROM platforms WHERE api_provider IS NOT NULL) f
    JOIN (SELECT '' AS tail UNION ALL SELECT '|fast' UNION ALL SELECT '|deep') m
), prompt_scopes AS (
    -- 先按固定写法识别，再看品牌自己的国内目标行。两者分开关联：所有品牌的键都相同，合在一起按键关联时，耗时随品牌数平方增长。
    SELECT x.site_id, x.prompt_id, x.target_key, COALESCE(k.engine, r.engine) AS engine
    FROM prompt_target_scopes x JOIN brands b ON b.site_id = x.site_id
    LEFT JOIN domestic_keys k ON k.target_key = x.target_key
    LEFT JOIN target_rows r ON r.site_id = x.site_id AND r.target_key = x.target_key
), prompt_effects AS (
    -- 逐提问、逐平台比较转换前后：before_rank / after_rank 为频率（1 最高），NULL = 不采集。
    SELECT site_id, engine, prompt_id, MIN(before_rank) AS before_rank, SUM(before_credits) AS before_credits, MIN(after_rank) AS after_rank
    FROM (
        SELECT r.site_id, r.engine, q.prompt_id, r.frequency_rank AS before_rank, r.weekly_credits AS before_credits, NULL AS after_rank
        FROM target_rows r JOIN prompt_rows q ON q.site_id = r.site_id
        WHERE r.collecting AND (r.channel = 'api' OR q.eligible) AND NOT (r.channel = 'app' AND q.excluded)
          AND (NOT q.is_custom OR EXISTS (SELECT 1 FROM prompt_target_scopes x WHERE x.prompt_id = q.prompt_id AND x.target_key = r.target_key))
        UNION ALL
        SELECT h.site_id, h.engine, q.prompt_id, NULL, 0, h.frequency_rank
        FROM site_choices h JOIN prompt_rows q ON q.site_id = h.site_id
        WHERE h.pick = 1 AND h.kind IN ('merged', 'closed_only') AND q.eligible AND NOT q.excluded
          AND (NOT q.is_custom OR EXISTS (SELECT 1 FROM prompt_scopes x WHERE x.prompt_id = q.prompt_id AND x.engine = h.engine))
    ) e GROUP BY site_id, engine, prompt_id
), site_effects AS (
    SELECT site_id, engine, COUNT(before_rank) AS before_prompts, COUNT(after_rank) AS after_prompts, SUM(before_credits) AS before_credits,
           SUM(COALESCE(after_rank < before_rank, 0)) AS raised, SUM(before_rank IS NULL) AS widened, SUM(after_rank IS NULL) AS dropped,
           GROUP_CONCAT(IF(COALESCE(after_rank < before_rank, before_rank IS NULL), HEX(prompt_id), NULL) ORDER BY prompt_id) AS changed_prompts
    FROM prompt_effects GROUP BY site_id, engine
), site_items AS (
    SELECT g.site_id, g.tenant_id, g.engine, g.kind, b.live, b.plan_enabled, g.row_text,
           -- 归档品牌里只有已关闭渠道的配置没有机会确认，保持停用。
           g.kind = 'merged' OR g.kind = 'closed_only' AND b.live AS can_enable,
           h.frequency, h.frequency_rank, COALESCE(h.frequency_anchor, b.today) AS frequency_anchor, IF(g.kind = 'merged', h.monitoring_enabled_at, NULL) AS monitoring_enabled_at,
           COALESCE(e.before_prompts, 0) AS before_prompts, COALESCE(e.after_prompts, 0) AS after_prompts, COALESCE(e.before_credits, 0) AS before_credits,
           COALESCE(e.dropped, 0) AS dropped, u.primary_channel, u.backup_channel, u.usable_channel,
           IF(b.live, CONCAT_WS('、',
               IF(g.kind IN ('merged', 'closed_only') AND NOT g.collecting, '恢复采集', NULL),
               IF(e.raised > 0, '频率提高', NULL),
               IF(g.kind = 'merged' AND g.collecting AND e.widened > 0, '范围扩大', NULL),
               IF(g.kind = 'closed_ignored' OR g.kind = 'merged' AND g.collecting AND (u.usable_channel IS NULL OR e.before_prompts > 0 AND e.after_prompts = 0), '停采', NULL)), '') AS category,
           -- 指纹：参与计算的目标行、三个开关、主备设置，以及频率提高或范围扩大的提问。不含账号、暂停和提问总数，它们变化不影响已确认的决定。
           SHA2(CONCAT_WS('#', 'site', HEX(g.site_id), g.engine, g.kind, h.frequency, g.row_text, (SELECT GROUP_CONCAT(channel, is_on ORDER BY channel) FROM switches),
               u.primary_channel, COALESCE(u.backup_channel, '-'), IF(g.kind = 'merged' AND g.collecting, COALESCE(e.changed_prompts, ''), '')), 256) AS fingerprint
    FROM site_platforms g
    JOIN brands b ON b.site_id = g.site_id
    JOIN routes u ON u.engine = g.engine
    JOIN site_choices h ON h.site_id = g.site_id AND h.engine = g.engine AND h.pick = 1
    LEFT JOIN site_effects e ON e.site_id = g.site_id AND e.engine = g.engine
), team_rows AS (
    -- 团队默认的国内单元格（存在即启用）。offered = 现在会带给新品牌：渠道开着，App / 网页端的入口也启用。
    SELECT c.tenant_id, c.engine, s.channel, s.is_on, s.is_on AND (s.channel = 'api' OR n.entry_on) AS offered, c.answer_mode, c.frequency,
           CASE c.frequency WHEN 'daily' THEN 1 WHEN 'every_three_days' THEN 2 ELSE 3 END AS frequency_rank
    FROM tenant_monitoring_default_cells c
    JOIN platforms p ON p.engine = c.engine
    JOIN switches s ON s.channel = CASE c.provider WHEN 'app_collector' THEN 'app' WHEN 'web_collector' THEN 'web' WHEN p.api_provider THEN 'api' END
    LEFT JOIN channel_states n ON n.engine = c.engine AND n.channel = s.channel
    WHERE c.tenant_id NOT IN (SELECT id FROM system_tenants)
), team_platforms AS (
    -- 091 自动补入的网页端单元格没有标记，所以有效的单元格只剩网页端时一律确认后才启用，不管开关是否打开。
    SELECT tenant_id, engine, IF(MAX(offered AND channel <> 'web'), 'merged', 'closed_only') AS kind,
           MIN(IF(offered, frequency_rank, NULL)) AS open_rank, MIN(frequency_rank) AS any_rank,
           GROUP_CONCAT(CONCAT_WS(',', channel, answer_mode, frequency, offered) ORDER BY channel, answer_mode SEPARATOR ';') AS row_text
    FROM team_rows GROUP BY tenant_id, engine
), team_items AS (
    SELECT g.tenant_id, g.engine, g.kind, t.name AS tenant_name, t.deleted_at IS NULL AS live, g.row_text, g.kind = 'merged' OR t.deleted_at IS NULL AS can_enable,
           ELT(IF(g.kind = 'merged', g.open_rank, g.any_rank), 'daily', 'every_three_days', 'weekly') AS frequency,
           IF(g.kind = 'closed_only' AND t.deleted_at IS NULL, '恢复采集', '') AS category,
           SHA2(CONCAT_WS('#', 'team', HEX(g.tenant_id), g.engine, g.kind, g.row_text, (SELECT GROUP_CONCAT(channel, is_on ORDER BY channel) FROM switches)), 256) AS fingerprint
    FROM team_platforms g JOIN tenants t ON t.id = g.tenant_id
), schedule_items AS (
    -- 含国内目标的自定义采集计划。all_domestic = 去掉国内目标后为空。
    SELECT c.*, IF(c.enabled AND c.domestic = c.total AND b.live, '停采', '') AS category, b.tenant_name, b.site_name, b.live,
           SHA2(CONCAT_WS('#', 'schedule', HEX(c.id), c.enabled, c.targets), 256) AS fingerprint
    FROM (SELECT s.id, s.tenant_id, s.site_id, s.name, s.enabled, CAST(JSON_EXTRACT(s.selection_snapshot, '$.targets') AS CHAR) AS targets, COUNT(*) AS total,
                 SUM(j.provider IN ('app_collector', 'web_collector') OR EXISTS (SELECT 1 FROM platforms p WHERE p.api_provider = j.provider)) AS domestic
          FROM collection_schedules s
          JOIN JSON_TABLE(s.selection_snapshot, '$.targets[*]' COLUMNS (provider VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci PATH '$.provider')) j
          WHERE s.name NOT IN ('jogeoai:auto-prompt-monitoring:v1', 'jogeoai:auto-prompt-monitoring:night:v1', 'jogeoai:auto-prompt-monitoring:app:v1',
                               'jogeoai:auto-prompt-monitoring:app-evening:v1', 'jogeoai:auto-prompt-monitoring:web:v1', 'jogeoai:auto-prompt-monitoring:domestic:v1')
          GROUP BY s.id, s.tenant_id, s.site_id, s.name, s.enabled, targets) c
    JOIN brands b ON b.site_id = c.site_id
    WHERE c.domestic > 0
), items AS (
    -- only_disable = 决定只能是 keep_disabled。
    SELECT 'site' AS scope, site_id AS scope_id, tenant_id, engine AS platform_code, kind, can_enable, frequency, frequency_anchor, monitoring_enabled_at, category,
           kind = 'closed_ignored' AS only_disable, fingerprint FROM site_items
    UNION ALL SELECT 'team', tenant_id, tenant_id, engine, kind, can_enable, frequency, NULL, NULL, category, FALSE, fingerprint FROM team_items
    UNION ALL SELECT 'schedule', id, tenant_id, '', IF(domestic = total, 'emptied', 'trimmed'), FALSE, NULL, NULL, NULL, category, TRUE, fingerprint FROM schedule_items
)
-- <<< 共用计算
    SELECT scope, scope_id, tenant_id, platform_code, kind, can_enable, frequency, frequency_anchor, monitoring_enabled_at, category, only_disable, fingerprint FROM items;

    -- 3. 核对用户确认。指纹不含账号与平台暂停，所以确认启用之后才出现的「停采」单独核对。
    SELECT COUNT(*) INTO refused FROM jogeoai_094_items i
    LEFT JOIN platform_conversion_confirmations c ON c.scope = i.scope AND c.scope_id = i.scope_id AND c.platform_code = i.platform_code
    WHERE i.category <> '' AND (c.fingerprint IS NULL OR c.fingerprint <> i.fingerprint OR i.only_disable AND c.decision <> 'keep_disabled'
        OR c.decision = 'enable' AND i.category LIKE '%停采%' AND c.category NOT LIKE '%停采%');
    IF refused > 0 THEN
        SET problem = CONCAT('094 refused: ', refused, ' items are unconfirmed or changed, run the preview script and confirm them');
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = problem;
    END IF;
    UPDATE jogeoai_094_items i
    JOIN platform_conversion_confirmations c ON c.scope = i.scope AND c.scope_id = i.scope_id AND c.platform_code = i.platform_code
    SET i.enabled = FALSE WHERE i.category <> '' AND c.decision = 'keep_disabled';

    -- 4. 原值。
    DELETE FROM platform_conversion_targets;
    DELETE FROM platform_conversion_prompt_scopes;
    DELETE FROM platform_conversion_team_cells;
    DELETE FROM platform_conversion_schedules;
    INSERT INTO platform_conversion_targets (target_id, tenant_id, site_id, provider, engine, target_key, enabled, answer_mode, frequency, frequency_anchor, monitoring_enabled_at, captured_at)
    SELECT t.id, t.tenant_id, t.site_id, t.provider, t.engine, t.target_key, t.enabled, t.answer_mode, t.frequency, t.frequency_anchor, t.monitoring_enabled_at, now_utc
    FROM site_targets t JOIN jogeoai_094_items i ON i.scope = 'site' AND i.scope_id = t.site_id AND i.platform_code = t.engine
    WHERE t.provider IN ('app_collector', 'web_collector', 'doubao_api', 'deepseek_api', 'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao');
    INSERT INTO platform_conversion_team_cells (tenant_id, provider, engine, answer_mode, device, frequency, captured_at)
    SELECT c.tenant_id, c.provider, c.engine, c.answer_mode, c.device, c.frequency, now_utc
    FROM tenant_monitoring_default_cells c JOIN jogeoai_094_items i ON i.scope = 'team' AND i.scope_id = c.tenant_id AND i.platform_code = c.engine
    WHERE c.provider IN ('app_collector', 'web_collector', 'doubao_api', 'deepseek_api', 'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao');
    INSERT INTO platform_conversion_schedules (schedule_id, tenant_id, site_id, selection_snapshot, enabled, next_slot_at, converted_version, captured_at)
    SELECT s.id, s.tenant_id, s.site_id, s.selection_snapshot, s.enabled, s.next_slot_at, s.version + 1, now_utc
    FROM collection_schedules s JOIN jogeoai_094_items i ON i.scope = 'schedule' AND i.scope_id = s.id
    WHERE i.kind = 'trimmed' OR s.enabled = TRUE;
    -- 平台键的来源：固定写法，加上品牌自己的国内目标行（与清单的 domestic_keys 相同）。
    INSERT IGNORE INTO jogeoai_094_scopes (prompt_id, target_key, tenant_id, site_id, engine, created_at)
    SELECT x.prompt_id, x.target_key, x.tenant_id, x.site_id, k.engine, x.created_at
    FROM prompt_target_scopes x JOIN (
        SELECT e.engine, SHA2(CONCAT(e.provider, '|', e.engine, e.tail, m.tail), 256) COLLATE utf8mb4_0900_bin AS target_key
        FROM (SELECT p.engine, h.provider, h.tail
              FROM (SELECT 'doubao' AS engine UNION ALL SELECT 'deepseek' UNION ALL SELECT 'qwen' UNION ALL SELECT 'zhipu_qingyan'
                    UNION ALL SELECT 'kimi' UNION ALL SELECT 'tencent_yuanbao' UNION ALL SELECT 'ernie') p
              JOIN (SELECT 'app_collector' AS provider, '|app|CN|zh-CN' AS tail UNION ALL SELECT 'web_collector', '|consumer_web|CN|zh-CN') h
              UNION ALL SELECT 'doubao', 'doubao_api', '|api|CN|zh-CN' UNION ALL SELECT 'deepseek', 'deepseek_api', '|api|CN|zh-CN'
              UNION ALL SELECT 'qwen', 'packy_qwen', '|api|CN|zh-CN' UNION ALL SELECT 'zhipu_qingyan', 'packy_glm', '|api|CN|zh-CN'
              UNION ALL SELECT 'kimi', 'packy_kimi', '|api|CN|zh-CN' UNION ALL SELECT 'tencent_yuanbao', 'packy_yuanbao', '|api|CN|zh-CN') e
        JOIN (SELECT '' AS tail UNION ALL SELECT '|fast' UNION ALL SELECT '|deep') m) k ON k.target_key = x.target_key
    WHERE x.tenant_id NOT IN (UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059'), UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071'),
                              UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076'));
    INSERT IGNORE INTO jogeoai_094_scopes (prompt_id, target_key, tenant_id, site_id, engine, created_at)
    SELECT x.prompt_id, x.target_key, x.tenant_id, x.site_id, t.engine, x.created_at
    FROM prompt_target_scopes x JOIN platform_conversion_targets t ON t.site_id = x.site_id AND t.target_key = x.target_key;
    INSERT INTO platform_conversion_prompt_scopes (prompt_id, target_key, tenant_id, site_id, created_at, captured_at)
    SELECT prompt_id, target_key, tenant_id, site_id, created_at, now_utc FROM jogeoai_094_scopes;

    -- 5. 品牌目标：旧行停用，每个平台一行新目标（没有启用的平台也写一行停用的，保留频率）。
    UPDATE site_targets t JOIN platform_conversion_targets c ON c.target_id = t.id SET t.enabled = FALSE, t.updated_at = now_utc WHERE t.enabled = TRUE;
    INSERT INTO site_targets (id, tenant_id, site_id, provider, engine, capture_mode, country, locale, target_key, enabled, monitoring_enabled_at,
                              answer_mode, frequency, frequency_anchor, device, created_at, updated_at)
    SELECT UUID_TO_BIN(UUID()), i.tenant_id, i.scope_id, 'domestic_platform', i.platform_code, 'platform', 'CN', 'zh-CN',
           SHA2(CONCAT('domestic_platform|', i.platform_code, '|platform|CN|zh-CN'), 256), i.enabled, IF(i.enabled, COALESCE(i.monitoring_enabled_at, now_utc), NULL),
           NULL, i.frequency, IF(i.enabled, i.frequency_anchor, NULL), NULL, now_utc, now_utc
    FROM jogeoai_094_items i WHERE i.scope = 'site';

    -- 6. 提问的平台范围。
    INSERT IGNORE INTO prompt_target_scopes (tenant_id, site_id, prompt_id, target_key, created_at)
    SELECT tenant_id, site_id, prompt_id, SHA2(CONCAT('domestic_platform|', engine, '|platform|CN|zh-CN'), 256), MIN(created_at)
    FROM jogeoai_094_scopes GROUP BY tenant_id, site_id, prompt_id, engine;
    DELETE x FROM prompt_target_scopes x JOIN jogeoai_094_scopes o ON o.prompt_id = x.prompt_id AND o.target_key = x.target_key;

    -- 7. 团队默认。
    DELETE c FROM tenant_monitoring_default_cells c JOIN platform_conversion_team_cells o
        ON o.tenant_id = c.tenant_id AND o.provider = c.provider AND o.engine = c.engine AND o.answer_mode = c.answer_mode AND o.device = c.device;
    INSERT INTO tenant_monitoring_default_cells (tenant_id, provider, engine, answer_mode, frequency, device)
    SELECT scope_id, 'domestic_platform', platform_code, '', frequency, '' FROM jogeoai_094_items WHERE scope = 'team' AND enabled = TRUE;

    -- 8. 配置版本。
    UPDATE site_brand_settings b SET b.target_config_version = b.target_config_version + 1, b.updated_at = now_utc
    WHERE EXISTS (SELECT 1 FROM platform_conversion_targets t WHERE t.site_id = b.site_id) OR EXISTS (SELECT 1 FROM platform_conversion_prompt_scopes x WHERE x.site_id = b.site_id);
    UPDATE tenant_monitoring_defaults d SET d.config_version = d.config_version + 1, d.updated_at = now_utc
    WHERE EXISTS (SELECT 1 FROM platform_conversion_team_cells c WHERE c.tenant_id = d.tenant_id);

    -- 9. 自定义采集计划：从后往前去掉国内目标；没有国外目标的停用，选择不改。
    UPDATE collection_schedules s JOIN jogeoai_094_items i ON i.scope = 'schedule' AND i.scope_id = s.id AND i.kind = 'emptied'
    SET s.enabled = FALSE, s.next_slot_at = NULL, s.version = s.version + 1, s.updated_at = now_utc WHERE s.enabled = TRUE;
    SET finished = FALSE;
    OPEN trimmed;
    trim_plans: LOOP
        FETCH trimmed INTO plan_id;
        IF finished THEN LEAVE trim_plans; END IF;
        SELECT selection_snapshot INTO plan_selection FROM collection_schedules WHERE id = plan_id;
        SET position = JSON_LENGTH(plan_selection, '$.targets') - 1;
        WHILE position >= 0 DO
            IF JSON_UNQUOTE(JSON_EXTRACT(plan_selection, CONCAT('$.targets[', position, '].provider')))
                IN ('app_collector', 'web_collector', 'doubao_api', 'deepseek_api', 'packy_qwen', 'packy_glm', 'packy_kimi', 'packy_yuanbao') THEN
                SET plan_selection = JSON_REMOVE(plan_selection, CONCAT('$.targets[', position, ']'));
            END IF;
            SET position = position - 1;
        END WHILE;
        UPDATE collection_schedules SET selection_snapshot = plan_selection, version = version + 1, updated_at = now_utc WHERE id = plan_id;
    END LOOP;
    CLOSE trimmed;

    -- 10. 系统计划。原来有 App 或网页计划的品牌即使没有启用的平台也保留一个国内平台计划：没有主计划时，之后启用平台要靠它才会采集。
    INSERT INTO jogeoai_094_plans (site_id, tenant_id, enabled, local_time, time_zone, next_slot_at)
    SELECT site_id, tenant_id, enabled, local_time, time_zone, IF(enabled, COALESCE(next_slot_at, any_next), NULL)
    FROM (SELECT s.site_id, s.tenant_id, s.enabled, s.local_time, s.time_zone, s.next_slot_at,
                 MIN(s.next_slot_at) OVER (PARTITION BY s.site_id) AS any_next,
                 MAX(s.name <> 'jogeoai:auto-prompt-monitoring:v1') OVER (PARTITION BY s.site_id) AS has_channel_plan,
                 ROW_NUMBER() OVER (PARTITION BY s.site_id ORDER BY s.name = 'jogeoai:auto-prompt-monitoring:v1' DESC,
                     s.name = 'jogeoai:auto-prompt-monitoring:app:v1' DESC, s.created_at, s.id) AS pick
          FROM collection_schedules s
          WHERE s.name IN ('jogeoai:auto-prompt-monitoring:v1', 'jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:web:v1')
            AND s.tenant_id NOT IN (UUID_TO_BIN('e01a0590-0000-4000-8000-000000000059'), UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071'),
                                    UUID_TO_BIN('e01a0760-0000-4000-8000-000000000076'))) l
    WHERE pick = 1 AND (has_channel_plan OR EXISTS (SELECT 1 FROM jogeoai_094_items i WHERE i.scope = 'site' AND i.scope_id = l.site_id AND i.enabled));
    UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id JOIN jogeoai_094_plans n ON n.site_id = p.site_id
    SET s.status = 'skipped', s.skip_code = 'PLAN_RETIRED', s.skip_message = '该计划已停用，国内平台由统一的采集计划采集，本时隙未提交，也未预留积分。'
    WHERE p.name IN ('jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1', 'jogeoai:auto-prompt-monitoring:web:v1')
      AND s.status = 'pending' AND s.run_id IS NULL;
    UPDATE collection_schedules p JOIN jogeoai_094_plans n ON n.site_id = p.site_id
    SET p.enabled = FALSE, p.next_slot_at = NULL, p.version = p.version + 1, p.updated_at = now_utc
    WHERE p.name IN ('jogeoai:auto-prompt-monitoring:app:v1', 'jogeoai:auto-prompt-monitoring:app-evening:v1', 'jogeoai:auto-prompt-monitoring:web:v1')
      AND (p.enabled = TRUE OR p.next_slot_at IS NOT NULL);
    UPDATE collection_schedules p JOIN jogeoai_094_plans n ON n.site_id = p.site_id
    SET p.enabled = n.enabled, p.local_time = n.local_time, p.time_zone = n.time_zone, p.next_slot_at = n.next_slot_at, p.version = p.version + 1, p.updated_at = now_utc
    WHERE p.name = 'jogeoai:auto-prompt-monitoring:domestic:v1';
    INSERT INTO collection_schedules (id, tenant_id, site_id, name, cadence, day_of_week, local_time, time_zone, selection_snapshot, enabled, next_slot_at, missed_slots, created_at, updated_at)
    SELECT UUID_TO_BIN(UUID()), n.tenant_id, n.site_id, 'jogeoai:auto-prompt-monitoring:domestic:v1', 'daily', NULL, n.local_time, n.time_zone,
           JSON_OBJECT('promptIds', JSON_ARRAY(), 'targets', JSON_ARRAY(), 'sampleCount', 1), n.enabled, n.next_slot_at, 0, now_utc, now_utc
    FROM jogeoai_094_plans n
    WHERE NOT EXISTS (SELECT 1 FROM collection_schedules p WHERE p.site_id = n.site_id AND p.name = 'jogeoai:auto-prompt-monitoring:domestic:v1');

    -- 11. 状态。
    INSERT INTO platform_conversion_state (id, status, converted_at, rolled_back_at) VALUES (1, 'converted', now_utc, NULL)
    ON DUPLICATE KEY UPDATE status = 'converted', converted_at = now_utc, rolled_back_at = NULL;
    COMMIT;
    SET SESSION group_concat_max_len = previous_length;
    DROP TEMPORARY TABLE IF EXISTS jogeoai_094_items, jogeoai_094_scopes, jogeoai_094_plans;
END//
DELIMITER ;
CALL jogeoai_094_domestic_platform_conversion();
DROP PROCEDURE jogeoai_094_domestic_platform_conversion;
