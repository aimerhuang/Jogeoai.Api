-- 080_monitoring_round_1201_rollback.sql
-- 撤销 080：主计划 12:01 → 09:01（next_slot_at 提前 180 分钟），App 计划 12:01 → 09:11（next_slot_at 提前 170 分钟）。
-- 先回退 API / Worker 到 080 之前的代码，再执行本文件（新代码在 12:01 的合并积分检查与 App 整轮预留随代码一起回退；
--   已按整轮预留的 App 计费项照常在结算或截止时释放，不需要处理）。
-- 在本地 09:01–12:01 之间执行时：当天的 12:01 时隙还没跑，提前后 next_slot_at 落在已过去的 09:01，Worker 下一轮会立即展开
--   当天的 T0901（与迁移前的行为一致，不会多出一轮）；当天已跑过 12:01 的计划 next_slot_at 是次日 12:01，提前为次日 09:01。
-- 可重放：条件带新时刻（local_time = '12:01:00'），第二次执行不再提前；用户自行改过时刻的计划不受影响。
-- 应用账号即可执行；mysql 客户端须加 --default-character-set=utf8mb4。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_080_monitoring_round_1201_rollback//
CREATE PROCEDURE jogeoai_080_monitoring_round_1201_rollback()
BEGIN
    IF DATABASE() IS NULL
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables
            WHERE table_schema = DATABASE() AND table_name = 'collection_schedules') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '080 rollback requires a selected database and migration 005';
    END IF;

    UPDATE collection_schedules
       SET local_time = '09:01:00',
           next_slot_at = CASE WHEN next_slot_at IS NULL THEN NULL ELSE DATE_SUB(next_slot_at, INTERVAL 180 MINUTE) END,
           version = version + 1,
           updated_at = UTC_TIMESTAMP(6)
     WHERE name = 'jogeoai:auto-prompt-monitoring:v1' AND local_time = '12:01:00';

    UPDATE collection_schedules
       SET local_time = '09:11:00',
           next_slot_at = CASE WHEN next_slot_at IS NULL THEN NULL ELSE DATE_SUB(next_slot_at, INTERVAL 170 MINUTE) END,
           version = version + 1,
           updated_at = UTC_TIMESTAMP(6)
     WHERE name = 'jogeoai:auto-prompt-monitoring:app:v1' AND local_time = '12:01:00';
END//
DELIMITER ;
CALL jogeoai_080_monitoring_round_1201_rollback();
DROP PROCEDURE jogeoai_080_monitoring_round_1201_rollback;
