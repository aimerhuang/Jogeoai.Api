-- 075_app_answer_mode_control.sql
-- App 采集支持深度思考（Trellis 12-12-app-answer-mode-deep，design.md §2.1）：三个新列，只做加法，不修改任何已有数据。
--   collector_app_platform_states.answer_mode_control TINYINT(1) NOT NULL DEFAULT 0
--     平台开关。0（默认）：该平台不下发回答模式，目录只返回快速，前端不显示「开启深度思考」；
--     1：该平台的 App 任务都带要求的模式（fast / deep），采集端发题前必须把 App 切到该模式并在界面上确认。
--     由运营在真机探测确认「能可靠切换、能确认开 / 关两种状态」后逐平台打开。
--   collector_app_bindings.answer_mode_control TINYINT(1) NOT NULL DEFAULT 0
--     绑定最近一次上报的能力：该设备上该平台的合约是否声明了模式切换。旧采集端不上报，保持 0。
--   collector_tasks.required_answer_mode VARCHAR(8) NULL（CHECK ck_collector_tasks_required_answer_mode：NULL / 'fast' / 'deep'）
--     任务要求的回答模式。NULL：不控制模式（本迁移之前的全部任务，以及平台开关为 0 时的快速任务）；
--     'fast' / 'deep'：发题前必须确认，确认不了不发题、不扣积分。网页采集任务（consumer_web）恒为 NULL。
--     生成规则：目标为深度 → 'deep'（不看平台开关，深度从不降级）；目标为快速且平台开关为 1 → 'fast'；其余 NULL。
--   collector_attempts 的 CHECK ck_collector_attempts_failure_code（049 定义）放宽：在原有取值之外增加 'answer_mode_unconfirmed'
--     （采集端没能把 App 切到或确认任务要求的回答模式，只在发题前上报）。约束名、event_kind / error_code 的配对条件和原有取值不变。
-- 目标上的「开启深度思考」不需要新列：沿用 047 的 site_targets.answer_mode 与 048 的 tenant_monitoring_default_cells.answer_mode
--   （App 目标：NULL / 空串 = 快速，'deep' = 深度；App 目标键不带模式段，同一平台仍只有一个目标）。
-- 平台开关默认全为 0：此时目录、任务生成、派单与计费和本迁移之前逐字节一致。
-- 前置：003（collector_tasks）与 049（collector_app_platform_states、collector_app_bindings）；缺少时拒绝执行，不加任何列。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_075_app_answer_mode_control 会留在库里；补齐前置后重放时先被删除。）
-- 应用账号即可执行（不需要 root）；手动执行于 001–074 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 可重放：列与 CHECK 按 information_schema 判断后再 ALTER；重放不会改动任何平台开关或绑定能力。
-- 大表提示：collector_tasks 的列与 CHECK 在同一条 ALTER 里添加（ADD CHECK 只支持 COPY 算法，会重建该表一次），
--   数据量大的库上执行前先评估耗时。collector_attempts 的 CHECK 同样在一条 ALTER 里先删后加（COPY 算法，重建该表一次）；
--   已放宽（check_clause 含 answer_mode_unconfirmed）时跳过，重放不再重建。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（旧 Worker 按写死的快速生成任务，发布完成前不得打开任何平台开关）
--   → 发布前端 → 升级采集端并写入真实合约 → 逐平台打开平台开关。
-- 未执行本迁移时：读取按「平台开关全关」处理（目录只有快速），快速采集照常；保存 App 深度返回 503 ANSWER_MODE_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/075_app_answer_mode_control_rollback.sql
--   （存在带要求模式的在途任务、深度的 App 目标或团队默认单元格、任一平台开关为 1、或 collector_attempts 已有
--   answer_mode_unconfirmed 的失败记录时拒绝执行；通过后把 CHECK 恢复为 049 的定义）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_075_app_answer_mode_control//
CREATE PROCEDURE jogeoai_075_app_answer_mode_control()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '075 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_tasks')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_platform_states')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_bindings') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 075 requires migrations 003 and 049';
    END IF;

    -- 1. 平台开关：默认 0（不下发模式）。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_platform_states' AND column_name = 'answer_mode_control') THEN
        ALTER TABLE collector_app_platform_states ADD COLUMN answer_mode_control TINYINT(1) NOT NULL DEFAULT 0;
    END IF;

    -- 2. 绑定能力：默认 0（未声明模式切换）。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_bindings' AND column_name = 'answer_mode_control') THEN
        ALTER TABLE collector_app_bindings ADD COLUMN answer_mode_control TINYINT(1) NOT NULL DEFAULT 0;
    END IF;

    -- 3. 任务要求的模式：既有任务保持 NULL。列与 CHECK 同一条 ALTER，只重建一次表；列已在而 CHECK 缺失（中途失败）时单独补上。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND column_name = 'required_answer_mode') THEN
        ALTER TABLE collector_tasks
            ADD COLUMN required_answer_mode VARCHAR(8) NULL COMMENT 'NULL=不控制回答模式',
            ADD CONSTRAINT ck_collector_tasks_required_answer_mode
                CHECK (required_answer_mode IS NULL OR required_answer_mode IN ('fast','deep'));
    ELSEIF NOT EXISTS (SELECT 1 FROM information_schema.table_constraints WHERE table_schema = DATABASE()
        AND table_name = 'collector_tasks' AND constraint_name = 'ck_collector_tasks_required_answer_mode') THEN
        ALTER TABLE collector_tasks ADD CONSTRAINT ck_collector_tasks_required_answer_mode
            CHECK (required_answer_mode IS NULL OR required_answer_mode IN ('fast','deep'));
    END IF;

    -- 4. 失败码：collector_attempts.error_code 增加 answer_mode_unconfirmed。与 049 相同的写法（同一条 ALTER 先删后加），
    --    原有取值与配对条件逐字保留；已含新取值时跳过（可重放）。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%') THEN
        ALTER TABLE collector_attempts
            DROP CHECK ck_collector_attempts_failure_code,
            ADD CONSTRAINT ck_collector_attempts_failure_code CHECK (
                (event_kind = 'failed') = (error_code IS NOT NULL)
                AND (error_code IS NULL OR error_code IN ('login_required', 'region_restricted', 'challenge_required', 'rate_limited',
                    'page_contract_changed', 'page_contract_unverified', 'collection_timeout', 'browser_failed', 'operator_archived',
                    'emulator_rejected', 'contract_changed', 'contract_unverified', 'version_mismatch', 'device_offline', 'app_crashed',
                    'answer_mode_unconfirmed')));
    END IF;
END//
DELIMITER ;
CALL jogeoai_075_app_answer_mode_control();
DROP PROCEDURE jogeoai_075_app_answer_mode_control;
