-- 070_android_web_shared_bindings.sql
-- 安卓网页绑定跨品牌共享的表结构（Trellis 12-09-zero-touch-web-onboarding，design.md 第 2 节）。
-- 本迁移只加表、加列、放宽约束，并把存量数据搬到新结构；不建契约复核表（PRD D13：契约不按时间过期）。
--   1. 新表 collector_android_web_accounts：安卓网页账号从桌面账号池（collector_session_profiles，035）分出来，单独一张全局表，
--      不属于任何租户。存量里被网页绑定或网页尝试引用的账号按原 id 迁入（历史用量按 account_id 自然接上）；
--      同一平台的账号代号重复（原来按租户唯一）时，后建的一条改名为「代号前 119 字#id 前 8 位」。
--      桌面账号池的原行不删不改；状态 expired 迁入为 needs_verification；限流连击数按旧口径（035 健康事件）算好写入。
--   2. collector_android_web_bindings：tenant_id / site_id 改为可空（为空 = 终端上报的共享绑定）；新增 shared、source、approved_at、
--      declared_at、undeclared_at、last_session_loss_at 与自动验证进度五列；存量行 approved_at 回填为 COALESCE(qualified_at, validation_since)。
--      同一设备 × 网站在多个品牌各有一行时只保留一行（优先已验收，其次最近成功，再按 id），其余行的尝试记录改指保留行后删除。
--      唯一键 uq_android_web_scope (site_id,node_id,device_id,platform_code) 换成 uq_android_web_device_platform (node_id,device_id,platform_code)；
--      account_id 外键改指 collector_android_web_accounts。
--   3. collector_android_web_routes：CHECK 放宽为 mode IN ('off','qualification','pilot','on')，存量值不改。
--   4. collector_tasks.web_target_binding_id（可空，不加索引）：验证题定向到一条绑定。
--   5. collector_android_web_circuits：限流冷却的基数与上限两列，默认 1800 / 28800 秒（与 035 平台默认值相同）。
--   6. collector_app_nodes：web_protocol、web_report_summary 两列。
--
-- 执行前预检（只读，结果记入发布记录）：
--   SELECT COUNT(*) FROM collector_android_web_bindings;
--   SELECT COUNT(*) FROM collector_android_web_routes;
--   SELECT mode, COUNT(*) FROM collector_android_web_routes GROUP BY mode;
--   SELECT COUNT(DISTINCT account_id) FROM collector_android_web_bindings;
--   -- 同一设备 × 网站跨品牌的重复行（预计没有；有则执行后只保留一行，其余品牌失去该设备，直到终端升级并上报）：
--   SELECT node_id, device_id, platform_code, COUNT(*) FROM collector_android_web_bindings
--    GROUP BY node_id, device_id, platform_code HAVING COUNT(*) > 1;
--   -- 迁入后会被改名的账号代号：
--   SELECT p.platform_code, p.label, COUNT(*) FROM collector_session_profiles p
--    WHERE p.id IN (SELECT account_id FROM collector_android_web_bindings UNION SELECT account_id FROM collector_android_web_attempts)
--    GROUP BY p.platform_code, p.label HAVING COUNT(*) > 1;
--
-- 前置：035、049、067（缺少时拒绝执行；mysql 客户端在报错处停止，辅助存储过程会留在库里，补齐后重放时先被删除）。
--   在 068 之后执行；不依赖 069（069 属于另一个子任务）。
-- 执行账号：应用账号即可（不建触发器，不需要 root）。手动执行，API / Worker 启动不会执行本文件；
--   mysql 客户端请加 --default-character-set=utf8mb4。
-- 可重放：每一步都先查 information_schema 或数据现状；已完成的步骤跳过，存量回填只作用于尚未回填的行。
-- 发布顺序：执行预检 → 执行 070、071（071 必须 utf8mb4）→ 同时发布 API 与 Worker → 发布前端 → 升级采集端。
--   发布 API / Worker 之后、终端升级之前：存量绑定只接原品牌任务，行为与上线前相同；唯一的变化是没有路由行的品牌 × 平台视为开启。
-- 未执行本迁移时：新版 API / Worker 探测到缺列，按上线前的逻辑运行（账号读桌面账号池、没有路由行视为关闭）；
--   内部开关 AndroidWeb:SharedBindings:Enabled=false 时同样走旧逻辑。
-- 旧版 API / Worker 在本迁移之后的表结构上仍可运行：它看不到 tenant_id 为空的共享绑定，存量绑定照常工作；
--   回退代码前先执行 rollback/070_android_web_shared_bindings_rollback_data.sql（路由 on → pilot，旧代码不认识 on）。
-- 表结构回滚：rollback/070_android_web_shared_bindings_rollback.sql（先检查没有终端上报的绑定、没有定向任务再动手）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_070_android_web_shared_bindings//
CREATE PROCEDURE jogeoai_070_android_web_shared_bindings()
BEGIN
    DECLARE legacy_fk VARCHAR(64) DEFAULT NULL;

    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '070 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_android_web_bindings')
       OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_app_nodes')
       OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'collector_session_profiles') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 070 requires migrations 035, 049 and 067';
    END IF;

    -- 1. 全局账号表。
    CREATE TABLE IF NOT EXISTS collector_android_web_accounts (
        id BINARY(16) NOT NULL PRIMARY KEY,
        platform_code VARCHAR(64) NOT NULL,
        label VARCHAR(128) NOT NULL,
        status VARCHAR(32) NOT NULL DEFAULT 'active',
        status_changed_at DATETIME(6) NOT NULL,
        hourly_quota INT NOT NULL DEFAULT 4,
        daily_quota INT NOT NULL DEFAULT 30,
        min_interval_seconds INT NOT NULL DEFAULT 600,
        cooldown_until DATETIME(6) NULL,
        rate_limit_streak INT NOT NULL DEFAULT 0,
        last_leased_at DATETIME(6) NULL,
        created_by VARCHAR(64) NOT NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        UNIQUE KEY uq_android_web_account_label (platform_code, label),
        CONSTRAINT ck_android_web_account_status CHECK (status IN ('active', 'cooling', 'needs_verification', 'disabled')),
        CONSTRAINT ck_android_web_account_cooling CHECK (status <> 'cooling' OR cooldown_until IS NOT NULL),
        CONSTRAINT ck_android_web_account_label CHECK (CHAR_LENGTH(TRIM(label)) BETWEEN 1 AND 128),
        CONSTRAINT ck_android_web_account_quota CHECK (hourly_quota > 0 AND daily_quota > 0 AND min_interval_seconds >= 0
            AND rate_limit_streak >= 0)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 存量账号按原 id 迁入；已迁入的不再处理（重放时为空操作）。
    INSERT INTO collector_android_web_accounts (id, platform_code, label, status, status_changed_at, hourly_quota, daily_quota,
        min_interval_seconds, cooldown_until, rate_limit_streak, last_leased_at, created_by, created_at, updated_at)
    SELECT s.id, s.platform_code,
           IF(s.pos = 1 AND NOT EXISTS (SELECT 1 FROM collector_android_web_accounts x
                                        WHERE x.platform_code = s.platform_code AND x.label = s.label),
              s.label, CONCAT(LEFT(s.label, 119), '#', LOWER(LEFT(HEX(s.id), 8)))),
           CASE s.status WHEN 'expired' THEN 'needs_verification' ELSE s.status END,
           s.updated_at, s.hourly_quota, s.daily_quota, s.min_interval_seconds,
           IF(s.status = 'cooling', s.cooldown_until, NULL),
           (SELECT COUNT(*) FROM collector_session_health_events e
            WHERE e.tenant_id = s.tenant_id AND e.session_profile_id = s.id
              AND e.event_kind = 'failure_reported' AND e.failure_code = 'rate_limited'
              AND e.created_at > GREATEST(
                  COALESCE((SELECT MAX(a.created_at) FROM collector_attempts a WHERE a.tenant_id = s.tenant_id
                            AND a.session_profile_id = s.id AND a.event_kind = 'accepted'), '1000-01-01'),
                  COALESCE((SELECT MAX(v.created_at) FROM collector_session_health_events v WHERE v.tenant_id = s.tenant_id
                            AND v.session_profile_id = s.id AND v.event_kind = 'verified'), '1000-01-01'))),
           s.last_leased_at, 'migration-070', s.created_at, UTC_TIMESTAMP(6)
    FROM (
        SELECT p.*, ROW_NUMBER() OVER (PARTITION BY p.platform_code, p.label ORDER BY p.created_at, p.id) AS pos
        FROM collector_session_profiles p
        WHERE (p.id IN (SELECT account_id FROM collector_android_web_bindings)
               OR p.id IN (SELECT account_id FROM collector_android_web_attempts))
          AND NOT EXISTS (SELECT 1 FROM collector_android_web_accounts done WHERE done.id = p.id)
    ) s;

    -- 2. 绑定加列。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND column_name = 'shared') THEN
        ALTER TABLE collector_android_web_bindings
            MODIFY tenant_id BINARY(16) NULL,
            MODIFY site_id BINARY(16) NULL,
            ADD COLUMN shared BOOLEAN NOT NULL DEFAULT FALSE,
            ADD COLUMN source VARCHAR(16) NOT NULL DEFAULT 'operator',
            ADD COLUMN approved_at DATETIME(6) NULL,
            ADD COLUMN declared_at DATETIME(6) NULL,
            ADD COLUMN undeclared_at DATETIME(6) NULL,
            ADD COLUMN last_session_loss_at DATETIME(6) NULL,
            ADD COLUMN verify_attempts INT NOT NULL DEFAULT 0,
            ADD COLUMN verify_next_at DATETIME(6) NULL,
            ADD COLUMN verify_failed_at DATETIME(6) NULL,
            ADD COLUMN verify_failed_stage VARCHAR(32) NULL,
            ADD COLUMN verify_source_status VARCHAR(32) NULL,
            ADD CONSTRAINT ck_android_web_binding_source CHECK (source IN ('operator', 'node')),
            ADD CONSTRAINT ck_android_web_binding_owner CHECK (shared OR (tenant_id IS NOT NULL AND site_id IS NOT NULL));
    END IF;
    -- 存量行都是管理员登记的：视为已批准。只回填管理员来源、尚未回填的行，重放和终端上报的待批准行不受影响。
    UPDATE collector_android_web_bindings SET approved_at = COALESCE(qualified_at, validation_since)
    WHERE approved_at IS NULL AND source = 'operator';

    -- 3. 合并同一设备 × 网站的重复行（只在旧唯一键还在时可能出现）。
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND index_name = 'uq_android_web_scope') THEN
        DROP TEMPORARY TABLE IF EXISTS jogeoai_070_binding_merge;
        CREATE TEMPORARY TABLE jogeoai_070_binding_merge (drop_id BINARY(16) NOT NULL PRIMARY KEY, keep_id BINARY(16) NOT NULL);
        INSERT INTO jogeoai_070_binding_merge (drop_id, keep_id)
        SELECT ranked.id, kept.id
        FROM (SELECT id, node_id, device_id, platform_code,
                     ROW_NUMBER() OVER (PARTITION BY node_id, device_id, platform_code
                         ORDER BY qualified_at IS NULL, last_success_at IS NULL, last_success_at DESC, id) AS pos
              FROM collector_android_web_bindings) ranked
        JOIN (SELECT id, node_id, device_id, platform_code,
                     ROW_NUMBER() OVER (PARTITION BY node_id, device_id, platform_code
                         ORDER BY qualified_at IS NULL, last_success_at IS NULL, last_success_at DESC, id) AS pos
              FROM collector_android_web_bindings) kept
          ON kept.node_id = ranked.node_id AND kept.device_id = ranked.device_id
         AND kept.platform_code = ranked.platform_code AND kept.pos = 1
        WHERE ranked.pos > 1;
        UPDATE collector_android_web_attempts a JOIN jogeoai_070_binding_merge m ON m.drop_id = a.binding_id
        SET a.binding_id = m.keep_id;
        DELETE b FROM collector_android_web_bindings b JOIN jogeoai_070_binding_merge m ON m.drop_id = b.id;
        DROP TEMPORARY TABLE jogeoai_070_binding_merge;

        ALTER TABLE collector_android_web_bindings
            ADD UNIQUE KEY uq_android_web_device_platform (node_id, device_id, platform_code),
            DROP INDEX uq_android_web_scope;
    END IF;

    -- 4. 账号外键改指新表。
    SET legacy_fk = (SELECT constraint_name FROM information_schema.key_column_usage
        WHERE table_schema = DATABASE() AND table_name = 'collector_android_web_bindings' AND column_name = 'account_id'
          AND referenced_table_name = 'collector_session_profiles' LIMIT 1);
    IF legacy_fk IS NOT NULL THEN
        SET @jogeoai_070_sql = CONCAT('ALTER TABLE collector_android_web_bindings DROP FOREIGN KEY `', legacy_fk, '`');
        PREPARE jogeoai_070_stmt FROM @jogeoai_070_sql;
        EXECUTE jogeoai_070_stmt;
        DEALLOCATE PREPARE jogeoai_070_stmt;
        SET @jogeoai_070_sql = NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.referential_constraints WHERE constraint_schema = DATABASE()
        AND table_name = 'collector_android_web_bindings' AND constraint_name = 'fk_android_web_binding_account') THEN
        ALTER TABLE collector_android_web_bindings
            ADD CONSTRAINT fk_android_web_binding_account FOREIGN KEY (account_id) REFERENCES collector_android_web_accounts (id);
    END IF;

    -- 5. 路由 CHECK 放宽，存量值不改。
    IF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_routes' AND constraint_name = 'ck_android_web_route_mode_on') THEN
        IF EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
            AND table_name = 'collector_android_web_routes' AND constraint_name = 'ck_android_web_route_mode') THEN
            ALTER TABLE collector_android_web_routes DROP CHECK ck_android_web_route_mode;
        END IF;
        ALTER TABLE collector_android_web_routes
            ADD CONSTRAINT ck_android_web_route_mode_on CHECK (mode IN ('off', 'qualification', 'pilot', 'on'));
    END IF;

    -- 6. 验证题定向。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'web_target_binding_id') THEN
        ALTER TABLE collector_tasks ADD COLUMN web_target_binding_id BINARY(16) NULL;
    END IF;

    -- 7. 限流冷却参数改为按平台全局一份。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_android_web_circuits' AND column_name = 'rate_limit_cooldown_base_seconds') THEN
        ALTER TABLE collector_android_web_circuits
            ADD COLUMN rate_limit_cooldown_base_seconds INT NOT NULL DEFAULT 1800,
            ADD COLUMN rate_limit_cooldown_max_seconds INT NOT NULL DEFAULT 28800,
            ADD CONSTRAINT ck_android_web_circuit_cooldown CHECK (rate_limit_cooldown_base_seconds > 0
                AND rate_limit_cooldown_max_seconds >= rate_limit_cooldown_base_seconds);
    END IF;

    -- 8. 终端自报的网页协议与最近一次被拒清单。最后一步：服务端的结构探测以本步的列为完成标志之一。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'web_protocol') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN web_protocol INT NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'web_report_summary') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN web_report_summary JSON NULL,
            ADD CONSTRAINT ck_collector_app_nodes_web_report CHECK (web_report_summary IS NULL OR JSON_STORAGE_SIZE(web_report_summary) <= 65536);
    END IF;
END//
DELIMITER ;
CALL jogeoai_070_android_web_shared_bindings();
DROP PROCEDURE jogeoai_070_android_web_shared_bindings;
