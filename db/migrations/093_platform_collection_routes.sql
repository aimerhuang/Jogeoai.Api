-- 093_platform_collection_routes.sql
-- 国内平台主备渠道（Trellis 12-23-domestic-channel-unify-api，design.md §2.1、§3）。只加结构与主备设置的初始数据，不修改任何已有数据；
-- 旧版 API / Worker 不读这些对象，可在线执行，执行后旧版继续正常运行。
--   platform_collection_routes      每个国内平台的主渠道 / 备用渠道（app | web），只追加版本，不改旧行；读取时按 changed_at 取生效版本。
--   platform_collection_settings    切换时刻（主渠道任务生成后 N 小时，1–12），同样只追加。
--   collector_web_platform_states   网页端的平台暂停状态；没有行表示未暂停。App 仍用 collector_app_platform_states。
--   collector_task_transfers        主渠道任务转备用的记录；主键是任务，所以每个任务最多转一次。
--   platform_conversion_state       旧配置转换（094）的状态，单行；没有行表示还没有转换。本迁移不写入。
--   platform_conversion_confirmations  发布前清单里用户确认过的决定与指纹，094 执行时核对。
--   platform_conversion_{targets,prompt_scopes,team_cells,schedules}  094 改写前的原值，供 094 回滚使用。
--   collector_tasks                 增加 7 列（生成时的主备记录、当前角色与原因、切换时刻、引用规则版本）与 2 个索引。
--   collector_app_device_attempts   增加 4 列（引用判定的条数、结论与依据）与 1 个索引。
-- 初始主备设置（version = 1，切换 6 小时，changed_at = 2000-01-01）与 PRD 5.1 一致，所有环境相同：不看渠道开关，也不看有没有账号。
--   DeepSeek、豆包、智谱清言、腾讯元宝：App 主 / 网页端备，试运行；千问、Kimi：网页端主 / App 备；文心一言：网页端主，没有备用。
-- 新增列不加 CHECK（避免重建大表），取值由代码保证。
-- 前置：052（绑定审批）、060、062、075、079、088、090、091；缺少任何一项时 SIGNAL，不作任何修改。
-- 执行账号：应用账号即可（不建触发器）；mysql 客户端须加 --default-character-set=utf8mb4；手动执行于 001–092 之后，API / Worker 启动不会执行本文件。
-- 可重放：新表用 CREATE TABLE IF NOT EXISTS；初始数据用 INSERT IGNORE，不覆盖管理员之后的修改；列与索引先查 information_schema。
-- 大表提示：collector_tasks 与 collector_app_device_attempts 加列指定 ALGORITHM=INSTANT（不重建表，做不到时报错停止），
--   加索引指定 ALGORITHM=INPLACE, LOCK=NONE（期间可以读写）。两者分开执行：写在同一条 ALTER 里会重建整张表。
-- 发布顺序：本迁移 → 发布前清单与用户确认 → 停旧 API / Worker → 094 → 同时启动新 API / Worker。
-- 未执行本迁移时：新版读取主备设置返回 503 PLATFORM_ROUTE_SCHEMA_NOT_MIGRATED。
-- 回滚：db/migrations/rollback/093_platform_collection_routes_rollback.sql（094 未回滚、或有在途的国内平台任务时拒绝执行）。
--
-- 执行后只读核对：
--   SELECT platform_code, version, primary_channel, backup_channel, trial FROM platform_collection_routes ORDER BY platform_code, version;
--   SELECT version, switch_after_hours, changed_at FROM platform_collection_settings ORDER BY version;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_093_platform_collection_routes//
CREATE PROCEDURE jogeoai_093_platform_collection_routes()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '093 requires a selected database';
    END IF;

    -- 前置检查：全部通过后才做任何修改。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collector_app_nodes_max_devices') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migration 052 (App binding approval)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND column_name = 'required_answer_mode') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migration 075 (App answer mode control)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%recording\_failed%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migration 079 (failure code citation_incomplete)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%every\_three\_days%')
        OR EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_tmdc_frequency' AND check_clause LIKE '%twice\_daily%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migration 088 (three frequencies)';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_android_web_executor' AND check_clause LIKE '%web\_node%')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings' AND column_name = 'channel') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migration 090 (web node channel)';
    END IF;
    -- 091 放宽的是 060 建表、062 改名后的约束，所以它同时说明 060 与 062 已执行。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collection_channel_switches_device_channel' AND check_clause LIKE '%web%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 093 requires migrations 060, 062 and 091 (web channel switch)';
    END IF;

    -- 1. 主备设置与切换时刻（只追加）。
    CREATE TABLE IF NOT EXISTS platform_collection_routes (
        platform_code VARCHAR(64) NOT NULL,
        version INT UNSIGNED NOT NULL,
        primary_channel VARCHAR(8) NOT NULL COMMENT 'app | web',
        backup_channel VARCHAR(8) NULL COMMENT 'app | web；NULL=没有备用',
        trial BOOLEAN NOT NULL COMMENT '1=试运行',
        changed_by BINARY(16) NULL COMMENT 'NULL=初始设置',
        changed_at DATETIME(6) NOT NULL,
        PRIMARY KEY (platform_code, version),
        CONSTRAINT ck_pcr_channels CHECK (primary_channel IN ('app','web') AND
            (backup_channel IS NULL OR (backup_channel IN ('app','web') AND backup_channel <> primary_channel)))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_collection_settings (
        version INT UNSIGNED NOT NULL PRIMARY KEY,
        switch_after_hours TINYINT UNSIGNED NOT NULL COMMENT '主渠道任务生成后多少小时仍未采到就转备用',
        changed_by BINARY(16) NULL COMMENT 'NULL=初始设置',
        changed_at DATETIME(6) NOT NULL,
        CONSTRAINT ck_pcs_switch_hours CHECK (switch_after_hours BETWEEN 1 AND 12)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 2. 网页端平台暂停、转备用记录。
    CREATE TABLE IF NOT EXISTS collector_web_platform_states (
        platform_code VARCHAR(64) NOT NULL PRIMARY KEY,
        paused_at DATETIME(6) NULL,
        pause_reason VARCHAR(64) NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        CONSTRAINT ck_cwps_pause CHECK ((paused_at IS NULL) = (pause_reason IS NULL))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS collector_task_transfers (
        task_id BINARY(16) NOT NULL PRIMARY KEY,
        tenant_id BINARY(16) NOT NULL,
        platform_code VARCHAR(64) NOT NULL,
        from_channel VARCHAR(8) NOT NULL,
        to_channel VARCHAR(8) NOT NULL,
        reason VARCHAR(32) NOT NULL,
        from_lease_version INT UNSIGNED NOT NULL,
        from_attempt_count INT UNSIGNED NOT NULL,
        from_failure_count INT UNSIGNED NOT NULL,
        from_error_code VARCHAR(64) NULL,
        transferred_at DATETIME(6) NOT NULL,
        KEY ix_ctt_platform_time (platform_code, transferred_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 3. 旧配置转换（094）：状态、用户确认与改写前的原值。
    CREATE TABLE IF NOT EXISTS platform_conversion_state (
        id TINYINT UNSIGNED NOT NULL PRIMARY KEY,
        status VARCHAR(16) NOT NULL COMMENT 'converted | rolled_back',
        converted_at DATETIME(6) NOT NULL,
        rolled_back_at DATETIME(6) NULL,
        CONSTRAINT ck_pcst_single CHECK (id = 1),
        CONSTRAINT ck_pcst_status CHECK (status IN ('converted','rolled_back') AND (status = 'rolled_back') = (rolled_back_at IS NOT NULL))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_conversion_confirmations (
        scope VARCHAR(16) NOT NULL COMMENT 'site=品牌 | team=团队默认 | schedule=自定义采集计划',
        scope_id BINARY(16) NOT NULL COMMENT '品牌、租户或计划标识',
        platform_code VARCHAR(64) NOT NULL DEFAULT '' COMMENT '自定义采集计划为空串',
        category VARCHAR(32) NOT NULL COMMENT '清单类别',
        decision VARCHAR(16) NOT NULL COMMENT 'enable=按转换结果启用 | keep_disabled=保持停用',
        fingerprint CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL COMMENT '确认时清单行的指纹',
        confirmed_at DATETIME(6) NOT NULL,
        PRIMARY KEY (scope, scope_id, platform_code),
        CONSTRAINT ck_pcc_scope CHECK (scope IN ('site','team','schedule')),
        CONSTRAINT ck_pcc_decision CHECK (decision IN ('enable','keep_disabled')),
        CONSTRAINT ck_pcc_fingerprint CHECK (CHAR_LENGTH(fingerprint) = 64)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_conversion_targets (
        target_id BINARY(16) NOT NULL PRIMARY KEY,
        tenant_id BINARY(16) NOT NULL,
        site_id BINARY(16) NOT NULL,
        provider VARCHAR(64) NOT NULL,
        engine VARCHAR(64) NOT NULL,
        target_key CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        enabled BOOLEAN NOT NULL,
        answer_mode VARCHAR(16) NULL,
        frequency VARCHAR(16) NOT NULL,
        frequency_anchor DATE NULL,
        monitoring_enabled_at DATETIME(6) NULL,
        captured_at DATETIME(6) NOT NULL,
        KEY ix_pct_site (site_id, engine)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_conversion_prompt_scopes (
        prompt_id BINARY(16) NOT NULL,
        target_key CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        tenant_id BINARY(16) NOT NULL,
        site_id BINARY(16) NOT NULL,
        created_at DATETIME(6) NOT NULL,
        captured_at DATETIME(6) NOT NULL,
        PRIMARY KEY (prompt_id, target_key),
        KEY ix_pcps_site (site_id)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_conversion_team_cells (
        tenant_id BINARY(16) NOT NULL,
        provider VARCHAR(64) NOT NULL,
        engine VARCHAR(64) NOT NULL,
        answer_mode VARCHAR(16) NOT NULL,
        device VARCHAR(16) NOT NULL,
        frequency VARCHAR(16) NOT NULL,
        captured_at DATETIME(6) NOT NULL,
        PRIMARY KEY (tenant_id, provider, engine, answer_mode, device)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
    CREATE TABLE IF NOT EXISTS platform_conversion_schedules (
        schedule_id BINARY(16) NOT NULL PRIMARY KEY,
        tenant_id BINARY(16) NOT NULL,
        site_id BINARY(16) NOT NULL,
        selection_snapshot JSON NOT NULL,
        enabled BOOLEAN NOT NULL,
        next_slot_at DATETIME(6) NULL,
        converted_version INT UNSIGNED NOT NULL COMMENT '094 改写后的计划版本；回滚时版本不同说明之后又改过，不恢复',
        captured_at DATETIME(6) NOT NULL
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 4. 初始设置（PRD 5.1）；已有版本 1 时忽略。
    INSERT IGNORE INTO platform_collection_routes (platform_code, version, primary_channel, backup_channel, trial, changed_by, changed_at) VALUES
        ('deepseek', 1, 'app', 'web', TRUE, NULL, '2000-01-01 00:00:00'),
        ('doubao', 1, 'app', 'web', TRUE, NULL, '2000-01-01 00:00:00'),
        ('zhipu_qingyan', 1, 'app', 'web', TRUE, NULL, '2000-01-01 00:00:00'),
        ('tencent_yuanbao', 1, 'app', 'web', TRUE, NULL, '2000-01-01 00:00:00'),
        ('qwen', 1, 'web', 'app', FALSE, NULL, '2000-01-01 00:00:00'),
        ('kimi', 1, 'web', 'app', FALSE, NULL, '2000-01-01 00:00:00'),
        ('ernie', 1, 'web', NULL, FALSE, NULL, '2000-01-01 00:00:00');
    INSERT IGNORE INTO platform_collection_settings (version, switch_after_hours, changed_by, changed_at)
        VALUES (1, 6, NULL, '2000-01-01 00:00:00');

    -- 5. 采集任务。一条 ALTER 是原子的，所以只需查其中一列 / 一个索引。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND column_name = 'route_version') THEN
        ALTER TABLE collector_tasks
            ADD COLUMN route_version INT UNSIGNED NULL COMMENT '生成任务时的主备设置版本；NULL=不按主备采集（旧任务、免费体检、测试运行）',
            ADD COLUMN route_primary VARCHAR(8) NULL COMMENT '生成时的主渠道 app | web',
            ADD COLUMN route_backup VARCHAR(8) NULL COMMENT '生成时的备用渠道；NULL=没有或不再允许转备用',
            ADD COLUMN route_role VARCHAR(8) NULL COMMENT '当前渠道的角色 primary | backup',
            ADD COLUMN route_reason VARCHAR(32) NULL COMMENT '使用备用渠道的原因',
            ADD COLUMN switch_at DATETIME(6) NULL COMMENT '到点仍未采到就转备用；NULL=不按时间转',
            ADD COLUMN citation_rule TINYINT UNSIGNED NULL COMMENT '1=引用要求（无引用或可用不足 80% 算失败）；NULL=旧规则',
            ALGORITHM=INSTANT;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks' AND index_name = 'ix_collector_tasks_switch') THEN
        ALTER TABLE collector_tasks
            ADD KEY ix_collector_tasks_switch (switch_at, status, platform_code),
            ADD KEY ix_collector_tasks_tenant_deadline (tenant_id, deadline_at),
            ALGORITHM=INPLACE, LOCK=NONE;
    END IF;

    -- 6. 设备尝试：引用判定。索引是本迁移的最后一步。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'citations_displayed') THEN
        ALTER TABLE collector_app_device_attempts
            ADD COLUMN citations_displayed INT UNSIGNED NULL COMMENT '平台展示的来源总数',
            ADD COLUMN citations_usable INT UNSIGNED NULL COMMENT '能拿到可用网址的来源数',
            ADD COLUMN citation_verdict VARCHAR(16) NULL COMMENT 'qualified | none | below_minimum',
            ADD COLUMN citation_basis VARCHAR(20) NULL COMMENT 'reported | submitted | submitted_partial | collector',
            ALGORITHM=INSTANT;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_leased') THEN
        ALTER TABLE collector_app_device_attempts
            ADD KEY ix_app_device_binding_leased (binding_id, leased_at), ALGORITHM=INPLACE, LOCK=NONE;
    END IF;
END//
DELIMITER ;
CALL jogeoai_093_platform_collection_routes();
DROP PROCEDURE jogeoai_093_platform_collection_routes;
