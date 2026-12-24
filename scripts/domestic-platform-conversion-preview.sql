-- domestic-platform-conversion-preview.sql
-- 国内平台配置转换（094）的发布前清单（Trellis 12-23-domestic-channel-unify，PRD 第 7 节、design.md §11.2）。只读：整个查询在只读事务里执行，不写任何表。
-- 前置：093 已执行，094 尚未执行。任何能查询业务库的账号都可以运行。
--
-- 怎么用
--   1. 导出（制表符分隔，可直接用表格软件打开；要在屏幕上看，把 --batch 换成 --table）：
--        mysql --default-character-set=utf8mb4 --batch -u <账号> -p <库名> < scripts/domestic-platform-conversion-preview.sql > 清单.tsv
--   2. 逐条看「分组」1–4，请用户决定。分组 5 不需要确认，只供核对。
--   3. 把该行「确认语句」里的 <填决定> 换成 enable 或 keep_disabled 后执行；没换就执行会被数据库拒绝。「可选决定」只有 keep_disabled 的行不能填 enable。例：
--        INSERT INTO platform_conversion_confirmations (scope, scope_id, platform_code, category, decision, fingerprint, confirmed_at)
--        VALUES ('site', UUID_TO_BIN('11111111-2222-3333-4444-555555555555'), 'doubao', '恢复采集', 'enable', '<该行的指纹，64 位>', UTC_TIMESTAMP(6))
--        ON DUPLICATE KEY UPDATE category = VALUES(category), decision = VALUES(decision), fingerprint = VALUES(fingerprint), confirmed_at = VALUES(confirmed_at);
--   4. 停止旧 API 后、执行 094 前再运行一次：「确认情况」全部是「已确认」或「不需要」才能执行，否则 094 拒绝执行，不作任何修改。
--
-- 四类（一行可能同时属于几类，按最靠前的一类分组，全部类别见「类别」）
--   1 恢复采集：现在不采集、不扣费，转换后会开始采集并扣积分。启用的行所在渠道虽然开着，但入口已停用或现有计划不采集它，也算。团队默认里只剩网页端、已关闭渠道或入口已停用的单元格也在这里，它影响以后新建的品牌。
--   2 频率提高：有提问会比现在采得更勤。
--   3 范围扩大：有自定义平台范围的提问，现在不采集这个平台，转换后开始采集。
--   4 停采：转换后没有可用渠道，或启用的配置只在已关闭的渠道而不被采用，或没有提问符合国内平台的要求；自定义采集计划去掉国内目标后为空也在这里。
-- 决定的含义
--   enable = 转换后该平台启用。keep_disabled = 转换后该平台停用；对现在正在采集的平台填它，等于停止采集。
-- 口径
--   渠道是否开启只看「采集方式」开关。假定 App 已对全部租户开放（AppChannel:OpenToAllTenants=true，发布的前提）。
--   每周积分 = 提问数 × 每周次数 × 单价（转换后一律 10 分；转换前 App 深度思考 15 分，同一平台启用几个渠道就算几份），按全部采到估算。
--   品牌「已暂停」或「未开启」监控时，积分是开始监控以后的数字。模型在全系统停用时不会采集，见「说明」。
--   指纹覆盖参与计算的目标、开关、主备设置，以及频率提高或范围扩大的提问；它们变化后要重新确认。账号状态和提问总数变化不影响已确认的决定；
--   只有一个例外：确认 enable 之后主备渠道变得都不可用（新出现「停采」），要重新确认。

SET SESSION group_concat_max_len = 16777216;
START TRANSACTION READ ONLY;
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
SELECT CASE v.group_no WHEN 1 THEN '1 恢复采集' WHEN 2 THEN '2 频率提高' WHEN 3 THEN '3 范围扩大' WHEN 4 THEN '4 停采' ELSE '5 无需确认' END AS `分组`,
       COUNT(*) OVER (PARTITION BY v.group_no) AS `本组条数`,
       v.category AS `类别`, v.kind_label AS `对象`, v.tenant_name AS `团队`, v.object_name AS `品牌或计划`, v.monitoring AS `监控状态`, v.platform AS `平台`,
       v.before_text AS `转换前`, v.after_text AS `转换后`,
       v.before_prompts AS `转换前提问数`, v.after_prompts AS `转换后提问数`, v.before_credits AS `转换前每周积分`, v.after_credits AS `转换后每周积分`,
       v.note AS `说明`,
       IF(v.category = '', '-', IF(v.only_disable, 'keep_disabled', 'enable / keep_disabled')) AS `可选决定`,
       CASE WHEN v.category = '' THEN '不需要' WHEN c.fingerprint IS NULL THEN '未确认' WHEN c.fingerprint <> v.fingerprint THEN '配置已变化，需重新确认'
            WHEN v.only_disable AND c.decision <> 'keep_disabled' THEN '决定无效，只能填 keep_disabled' 
            WHEN c.decision = 'enable' AND v.category LIKE '%停采%' AND c.category NOT LIKE '%停采%' THEN '新增停采，需重新确认' ELSE CONCAT('已确认：', c.decision) END AS `确认情况`,
       BIN_TO_UUID(v.scope_id) AS `对象标识`, v.platform_code AS `平台代码`, v.fingerprint AS `指纹`,
       IF(v.category = '', '-', CONCAT('INSERT INTO platform_conversion_confirmations (scope, scope_id, platform_code, category, decision, fingerprint, confirmed_at) VALUES (',
           QUOTE(v.scope), ', UUID_TO_BIN(', QUOTE(BIN_TO_UUID(v.scope_id)), '), ', QUOTE(v.platform_code), ', ', QUOTE(v.category), ', ',
           QUOTE(IF(v.only_disable, 'keep_disabled', '<填决定>')), ', ', QUOTE(v.fingerprint), ', UTC_TIMESTAMP(6)) ',
           'ON DUPLICATE KEY UPDATE category = VALUES(category), decision = VALUES(decision), fingerprint = VALUES(fingerprint), confirmed_at = VALUES(confirmed_at);')) AS `确认语句`
FROM (
    SELECT CASE WHEN i.category LIKE '%恢复采集%' THEN 1 WHEN i.category LIKE '%频率提高%' THEN 2 WHEN i.category LIKE '%范围扩大%' THEN 3 WHEN i.category LIKE '%停采%' THEN 4 ELSE 5 END AS group_no,
           i.scope, i.scope_id, i.platform_code, i.category, i.only_disable, i.fingerprint, d.kind_label, d.tenant_name, d.object_name, d.monitoring, d.platform, d.sort_no,
           d.before_text, d.after_text, d.before_prompts, d.after_prompts, d.before_credits, d.after_credits, d.note
    FROM items i JOIN (
        SELECT 'site' AS scope, x.site_id AS scope_id, x.engine AS platform_code, '品牌' AS kind_label, b.tenant_name, b.site_name AS object_name,
               IF(NOT b.live, '已归档', IF(x.plan_enabled IS NULL, '未开启', IF(x.plan_enabled, '监控中', '已暂停'))) AS monitoring, p.label AS platform, p.sort_no,
               (SELECT GROUP_CONCAT(s.label, '：', IF(r.enabled, '启用', '停用'), '，', ELT(r.frequency_rank, '1天1次', '3天1次', '1周1次'), CASE WHEN NOT s.is_on THEN '（渠道已关闭）' WHEN NOT r.entry_on THEN '（入口已停用）' WHEN r.enabled AND NOT r.collecting THEN '（现有计划不采集）' ELSE '' END ORDER BY s.channel, r.id SEPARATOR '；')
                FROM target_rows r JOIN switches s ON s.channel = r.channel WHERE r.site_id = x.site_id AND r.engine = x.engine) AS before_text,
               IF(x.can_enable, CONCAT('启用，', ELT(x.frequency_rank, '1天1次', '3天1次', '1周1次'), '，',
                   COALESCE((SELECT CONCAT('由', s.label, '采集') FROM switches s WHERE s.channel = x.usable_channel), '暂无可用渠道')), '停用') AS after_text,
               x.before_prompts, x.after_prompts, ROUND(x.before_credits, 1) AS before_credits,
               ROUND(x.after_prompts * CASE x.frequency_rank WHEN 1 THEN 7.0 WHEN 2 THEN 7.0 / 3 ELSE 1.0 END * 10, 1) AS after_credits,
               CONCAT_WS('；', IF(x.kind = 'closed_ignored', '仍开启的渠道都已停用，启用的配置只在已关闭的渠道，按规则保持停用', NULL),
                   IF(x.can_enable AND x.usable_channel IS NULL, '主备渠道现在都不可用（开关、入口、平台暂停或没有账号），恢复后才会采集', NULL),
                   IF(x.can_enable AND x.usable_channel IS NOT NULL AND EXISTS (SELECT 1 FROM target_rows r WHERE r.site_id = x.site_id AND r.engine = x.engine AND r.collecting)
                      AND NOT EXISTS (SELECT 1 FROM target_rows r LEFT JOIN channel_states n ON n.engine = r.engine AND n.channel = r.channel
                                      WHERE r.site_id = x.site_id AND r.engine = x.engine AND r.collecting AND (r.channel = 'api' OR n.running AND n.has_account)),
                      '现在启用的渠道没有可用账号或已暂停，实际采不到；转换后改由其他渠道采集，会开始扣积分', NULL),
                   IF(x.can_enable AND x.dropped > 0, CONCAT(x.dropped, ' 条提问转换后不再采集（被人工排除，或超过 200 字、含网址、换行、控制字符）'), NULL),
                   IF(EXISTS (SELECT 1 FROM model_visibility m WHERE m.engine = x.engine AND m.enabled = FALSE), '该模型已在全系统停用', NULL)) AS note
        FROM site_items x JOIN brands b ON b.site_id = x.site_id JOIN platforms p ON p.engine = x.engine
        UNION ALL
        SELECT 'team', x.tenant_id, x.engine, '团队默认', x.tenant_name, '-', IF(x.live, '-', '已删除'), p.label, p.sort_no,
               (SELECT GROUP_CONCAT(s.label, '：', ELT(r.frequency_rank, '1天1次', '3天1次', '1周1次'), CASE WHEN NOT s.is_on THEN '（渠道已关闭）' WHEN NOT r.offered THEN '（入口已停用）' ELSE '' END ORDER BY s.channel, r.answer_mode SEPARATOR '；')
                FROM team_rows r JOIN switches s ON s.channel = r.channel WHERE r.tenant_id = x.tenant_id AND r.engine = x.engine),
               IF(x.can_enable, CONCAT('启用，', ELT(FIELD(x.frequency, 'daily', 'every_three_days', 'weekly'), '1天1次', '3天1次', '1周1次')), '停用'),
               NULL, NULL, NULL, NULL,
               CONCAT_WS('；', IF(x.kind = 'closed_only', '只剩网页端、已关闭渠道或入口已停用的单元格，网页端的可能是 091 自动补入的；只影响以后开启监控的品牌', NULL),
                   IF(NOT EXISTS (SELECT 1 FROM team_platforms o WHERE o.tenant_id = x.tenant_id AND o.kind = 'merged')
                      AND NOT EXISTS (SELECT 1 FROM tenant_monitoring_default_cells f WHERE f.tenant_id = x.tenant_id AND f.provider = 'cloro'),
                      '该团队没有其他平台：如果全部保持停用，新品牌会改用系统基线（全部可用平台）', NULL))
        FROM team_items x JOIN platforms p ON p.engine = x.engine
        UNION ALL
        SELECT 'schedule', x.id, '', '自定义采集计划', x.tenant_name, CONCAT(x.site_name, ' / ', x.name), IF(x.enabled, '启用', '停用'), '-', 99,
               CONCAT(x.total, ' 个目标，其中国内 ', x.domestic, ' 个'), IF(x.domestic = x.total, '停用', CONCAT(IF(x.enabled, '启用', '停用'), '，保留 ', x.total - x.domestic, ' 个国外目标')),
               NULL, NULL, NULL, NULL, IF(x.domestic = x.total, '自定义计划不再采集国内平台，去掉后没有目标', '自定义计划不再采集国内平台，国外目标照常')
        FROM schedule_items x
    ) d ON d.scope = i.scope AND d.scope_id = i.scope_id AND d.platform_code = i.platform_code
    UNION ALL
    -- 无法识别的平台键：不属于任何国内平台，也不是该品牌的国外目标。
    SELECT 5, 'scope', x.site_id, '', '', FALSE, '-', '提问范围', b.tenant_name, b.site_name, IF(b.live, '-', '已归档'), '-', 100,
           CONCAT(COUNT(*), ' 个无法识别的平台键'), '原样保留', COUNT(DISTINCT x.prompt_id), COUNT(DISTINCT x.prompt_id), NULL, NULL, '这些键现在就不会采集（多为旧桌面网页），转换不处理'
    FROM prompt_scopes x JOIN brands b ON b.site_id = x.site_id
    WHERE x.engine IS NULL AND NOT EXISTS (SELECT 1 FROM site_targets t WHERE t.site_id = x.site_id AND t.target_key = x.target_key AND t.provider = 'cloro')
    GROUP BY x.site_id, b.tenant_name, b.site_name, b.live
) v LEFT JOIN platform_conversion_confirmations c ON c.scope = v.scope AND c.scope_id = v.scope_id AND c.platform_code = v.platform_code
ORDER BY v.group_no, v.tenant_name, v.object_name, v.sort_no, v.scope_id;
COMMIT;
