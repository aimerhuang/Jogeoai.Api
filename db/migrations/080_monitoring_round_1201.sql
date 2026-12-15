-- 080_monitoring_round_1201.sql
-- 每日监控轮次改 12:01（Trellis 12-14-monitoring-round-1201）：每日监控主计划 09:01 → 12:01，App 计划 09:11 → 12:01，两个渠道同时开始。
-- 只改两个系统计划的时刻，不加表、不加列：
--   主计划 jogeoai:auto-prompt-monitoring:v1        local_time '09:01:00' → '12:01:00'，next_slot_at 顺延 180 分钟；
--   App 计划 jogeoai:auto-prompt-monitoring:app:v1   local_time '09:11:00' → '12:01:00'，next_slot_at 顺延 170 分钟。
-- 凌晨计划（00:05）、App 晚间计划（21:11）和用户自建计划不变。
-- 为什么一起顺延 next_slot_at（同 047）：时隙键带时分（yyyyMMddTHHmm），只改 local_time 并按当前时间重算 next_slot_at 的话，
--   在本地 09:01–12:01 之间执行迁移时，当天已展开的 T0901 之后还会再展开一个 T1201，多出一轮（App 同理）。
--   顺延后：当天还没跑的计划当天只在 12:01 跑；当天已跑过的计划 next_slot_at 已是次日 09:01 / 09:11，顺延为次日 12:01。
--   next_slot_at 存 UTC；同一天 09:01 与 12:01 之间不会遇到夏令时切换，按分钟顺延与按当地时刻重算结果相同。
--   next_slot_at 为 NULL（已停用）的计划只改时刻，重新启用时由 API 按新时刻计算。
-- 可重放：条件带旧时刻（local_time = '09:01:00' / '09:11:00'），第二次执行不再顺延；用户自行改过时刻的计划不受影响。
-- 应用账号即可执行（不需要 root）；手动执行于 001–079 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移，再**同时**发布 API 与 Worker（新代码按 12:01 计算新建计划、采集完成度与 App 周期；
--   旧 Worker 读到 12:01 的计划也会照常在 12:01 执行，只是没有合并积分检查与 App 整轮预留）。最后发布前端（文案）。
-- 切换当天：迁移前已跑过 09:01 主时隙的品牌，当天采集完成度按 12:01 查找主时隙，显示为未生成；次日恢复。
-- 回滚：见 db/migrations/rollback/080_monitoring_round_1201_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_080_monitoring_round_1201//
CREATE PROCEDURE jogeoai_080_monitoring_round_1201()
BEGIN
    IF DATABASE() IS NULL
        OR NOT EXISTS (SELECT 1 FROM information_schema.tables
            WHERE table_schema = DATABASE() AND table_name = 'collection_schedules') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '080 requires a selected database and migration 005';
    END IF;

    UPDATE collection_schedules
       SET local_time = '12:01:00',
           next_slot_at = CASE WHEN next_slot_at IS NULL THEN NULL ELSE DATE_ADD(next_slot_at, INTERVAL 180 MINUTE) END,
           version = version + 1,
           updated_at = UTC_TIMESTAMP(6)
     WHERE name = 'jogeoai:auto-prompt-monitoring:v1' AND local_time = '09:01:00';

    UPDATE collection_schedules
       SET local_time = '12:01:00',
           next_slot_at = CASE WHEN next_slot_at IS NULL THEN NULL ELSE DATE_ADD(next_slot_at, INTERVAL 170 MINUTE) END,
           version = version + 1,
           updated_at = UTC_TIMESTAMP(6)
     WHERE name = 'jogeoai:auto-prompt-monitoring:app:v1' AND local_time = '09:11:00';
END//
DELIMITER ;
CALL jogeoai_080_monitoring_round_1201();
DROP PROCEDURE jogeoai_080_monitoring_round_1201;
