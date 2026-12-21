-- rollback/091_web_channel_monitoring_pre_rollback.sql
-- 091 回滚前置脚本（design §10、§11，评审 #10c）：**回退 API / Worker 代码之前**执行。
-- 旧代码不认识网页计划 jogeoai:auto-prompt-monitoring:web:v1，会把它当作租户自建计划：每天物化出被跳过的时隙，并计入自建计划数。
-- 所以先在新代码仍在运行时停用它们：
--   1. 仍启用的网页计划：enabled = FALSE、next_slot_at = NULL、version + 1（计划行、历史时隙、历史运行全部保留）。
--   2. 网页计划仍待执行（status = 'pending' 且还没有运行）的时隙：记为 skipped，skip_code = 'SCHEDULE_DISABLED'
--      （后台任务监控「正常跳过」名单内的同一个码），说明「网页采集已回滚，网页监控计划已停用」。
-- 不动已展开的网页运行与任务：在途任务按现有流程（截止扫尾、结果提交）结束；091 回滚脚本在仍有在途网页任务时拒绝执行。
-- 新代码在网页开关关闭时不会重新启用这些计划；如果之后放弃回滚，品牌重新开启监控或保存网页端行时由代码重新对齐计划。
-- 回滚顺序：在后台关闭「网页采集」→ 回退前端 → 执行本脚本 → 同时回退 API / Worker → 需要时执行 091 回滚脚本。
-- 手动执行，应用账号即可，mysql 客户端加 --default-character-set=utf8mb4。可重放：只命中仍启用的计划与仍待执行的时隙。
-- 执行前后的只读核对：
--   SELECT enabled, COUNT(*) AS plans, MIN(next_slot_at), MAX(next_slot_at) FROM collection_schedules
--     WHERE name = 'jogeoai:auto-prompt-monitoring:web:v1' GROUP BY enabled;
--   SELECT s.status, COUNT(*) FROM schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
--     WHERE p.name = 'jogeoai:auto-prompt-monitoring:web:v1' GROUP BY s.status;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring_pre_rollback//
CREATE PROCEDURE jogeoai_091_web_channel_monitoring_pre_rollback()
BEGIN
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        ROLLBACK;
        RESIGNAL;
    END;
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '091 pre-rollback requires a selected database';
    END IF;

    START TRANSACTION;
    -- Plans first, then their slots (the same order the Worker locks a plan and materializes / processes its slots).
    UPDATE collection_schedules SET enabled = FALSE, next_slot_at = NULL, version = version + 1, updated_at = UTC_TIMESTAMP(6)
    WHERE name = 'jogeoai:auto-prompt-monitoring:web:v1' AND (enabled = TRUE OR next_slot_at IS NOT NULL);

    UPDATE schedule_slots s JOIN collection_schedules p ON p.id = s.schedule_id
    SET s.status = 'skipped', s.skip_code = 'SCHEDULE_DISABLED',
        s.skip_message = '网页采集已回滚，网页监控计划已停用，本时隙未采集，也未预留积分。'
    WHERE p.name = 'jogeoai:auto-prompt-monitoring:web:v1' AND s.status = 'pending' AND s.run_id IS NULL;
    COMMIT;
END//
DELIMITER ;

CALL jogeoai_091_web_channel_monitoring_pre_rollback();
DROP PROCEDURE IF EXISTS jogeoai_091_web_channel_monitoring_pre_rollback;
