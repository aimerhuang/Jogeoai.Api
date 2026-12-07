-- 应用回退优先关闭路由。本脚本仅用于从未创建安卓任务的目标库。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_066_android_web_routing_rollback//
CREATE PROCEDURE jogeoai_066_android_web_routing_rollback()
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE()
        AND table_name='collector_tasks' AND column_name='required_web_executor') THEN
        IF EXISTS (SELECT 1 FROM collector_tasks WHERE required_web_executor IS NOT NULL) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Android web history exists; disable routes and retain the schema';
        END IF;
        ALTER TABLE collector_tasks DROP CHECK ck_android_web_executor, DROP INDEX ix_android_web_pending,
            DROP required_web_executor, DROP web_queue_deadline_at, DROP web_estimated_start_at,
            DROP web_estimated_finish_at, DROP web_candidate_devices;
    END IF;
    DROP TABLE IF EXISTS collector_android_web_routes;
END//
DELIMITER ;
CALL jogeoai_066_android_web_routing_rollback();
DROP PROCEDURE jogeoai_066_android_web_routing_rollback;
