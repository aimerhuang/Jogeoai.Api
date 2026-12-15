-- 079_app_collector_wait.sql
-- App 采集终端等待模式（Trellis 12-12-app-collector-wait-api）：失败细因、失败阶段、终端清单摘要与两个新失败码。只做加法，不修改任何已有数据。
--   collector_app_device_attempts.failure_detail VARCHAR(48) NULL
--     失败上报的可选细因（受限枚举，接口校验，未知值 400）；旧采集端不发，保持 NULL。
--   collector_app_device_attempts.failure_phase VARCHAR(16) NULL
--     失败上报的阶段（pre_send / post_send）。重试预算（AppChannel:RetryPolicy）用它区分「发题前」的契约异常；
--     本迁移之前的失败记录保持 NULL，不计入任何预算。
--   collector_app_device_attempts 索引 ix_app_device_binding_failed (binding_id, failed_at)
--     按绑定读取最近的失败（连续契约异常判定、同平台聚合告警）。
--   collector_app_nodes.inventory_revision CHAR(16) NULL
--     终端最近一次绑定上报的清单摘要（规则见任务 design.md「实现偏差」），终端轻心跳据此判断是否需要重新上报。
--   collector_attempts 的 CHECK ck_collector_attempts_failure_code（075 定义）放宽：在原有取值之外增加
--     'citation_incomplete'、'recording_failed'（处置同 collection_timeout）。约束名、配对条件和原有取值不变。
-- 新行为全部默认关闭（AppChannel:CandidateWait:Enabled、AppChannel:RetryPolicy:Enabled 默认 false）：执行本迁移后，
--   除绑定上报响应多出 capabilities: ["failure-detail-v1"] 之外，API / Worker 行为与之前相同。
-- 前置：049、051、075（collector_app_device_attempts、collector_app_nodes、075 放宽后的失败码 CHECK）；缺少时拒绝执行，不加任何列。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_079_app_collector_wait 会留在库里；补齐前置后重放时先被删除。）
-- 应用账号即可执行（不需要 root）；手动执行于 001–078 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 可重放：列、索引与 CHECK 按 information_schema 判断后再 ALTER。
-- 大表提示：collector_attempts 的 CHECK 在一条 ALTER 里先删后加（COPY 算法，重建该表一次）；已放宽（check_clause 含
--   recording_failed）时跳过，重放不再重建。collector_app_device_attempts 的两列与索引在一条 ALTER 里添加。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker → 最后升级采集端（采集端只有协商到能力才启用新协议）。
-- 未执行本迁移时：绑定上报不返回 failure-detail-v1；failureDetail 被忽略；新失败码在 collector_attempts 里记为 collection_timeout；
--   重试预算即使打开也按关闭处理；轻心跳的 resync 只比较 runId。
-- 回滚：见 db/migrations/rollback/079_app_collector_wait_rollback.sql（collector_attempts 已有新失败码的记录时拒绝执行）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_079_app_collector_wait//
CREATE PROCEDURE jogeoai_079_app_collector_wait()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '079 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts')
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_nodes')
        OR NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
            AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%answer_mode_unconfirmed%') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 079 requires migrations 049, 051 and 075';
    END IF;

    -- 1. 设备尝试：失败细因、失败阶段与按绑定读取失败的索引。三者同一条 ALTER；中途失败后重放时逐项补齐。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_detail')
        AND NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_phase')
        AND NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_failed') THEN
        ALTER TABLE collector_app_device_attempts
            ADD COLUMN failure_detail VARCHAR(48) NULL,
            ADD COLUMN failure_phase VARCHAR(16) NULL,
            ADD KEY ix_app_device_binding_failed (binding_id, failed_at);
    ELSE
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_detail') THEN
            ALTER TABLE collector_app_device_attempts ADD COLUMN failure_detail VARCHAR(48) NULL;
        END IF;
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND column_name = 'failure_phase') THEN
            ALTER TABLE collector_app_device_attempts ADD COLUMN failure_phase VARCHAR(16) NULL;
        END IF;
        IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'collector_app_device_attempts' AND index_name = 'ix_app_device_binding_failed') THEN
            ALTER TABLE collector_app_device_attempts ADD KEY ix_app_device_binding_failed (binding_id, failed_at);
        END IF;
    END IF;

    -- 2. 终端清单摘要。
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'collector_app_nodes' AND column_name = 'inventory_revision') THEN
        ALTER TABLE collector_app_nodes ADD COLUMN inventory_revision CHAR(16) NULL;
    END IF;

    -- 3. 失败码：collector_attempts.error_code 增加 citation_incomplete、recording_failed。与 075 相同的写法（同一条 ALTER 先删后加），
    --    原有取值与配对条件逐字保留；已含新取值时跳过（可重放）。这是本迁移的最后一步，也是它的完成标记。
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_collector_attempts_failure_code' AND check_clause LIKE '%recording_failed%') THEN
        ALTER TABLE collector_attempts
            DROP CHECK ck_collector_attempts_failure_code,
            ADD CONSTRAINT ck_collector_attempts_failure_code CHECK (
                (event_kind = 'failed') = (error_code IS NOT NULL)
                AND (error_code IS NULL OR error_code IN ('login_required', 'region_restricted', 'challenge_required', 'rate_limited',
                    'page_contract_changed', 'page_contract_unverified', 'collection_timeout', 'browser_failed', 'operator_archived',
                    'emulator_rejected', 'contract_changed', 'contract_unverified', 'version_mismatch', 'device_offline', 'app_crashed',
                    'answer_mode_unconfirmed', 'citation_incomplete', 'recording_failed')));
    END IF;
END//
DELIMITER ;
CALL jogeoai_079_app_collector_wait();
DROP PROCEDURE jogeoai_079_app_collector_wait;
