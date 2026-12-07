-- 已有尝试的环境保留审计与历史回答，运维通过关闭试点路由回退。
DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_067_android_web_nodes_rollback//
CREATE PROCEDURE jogeoai_067_android_web_nodes_rollback()
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='collector_android_web_attempts') THEN
        IF EXISTS (SELECT 1 FROM collector_android_web_attempts) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Android web attempts exist; disable routes and retain the schema';
        END IF;
    END IF;
    DROP TABLE IF EXISTS collector_android_web_attempts;
    DROP TABLE IF EXISTS collector_android_web_bindings;
    DROP TABLE IF EXISTS collector_android_web_circuits;
END//
DELIMITER ;
CALL jogeoai_067_android_web_nodes_rollback();
DROP PROCEDURE jogeoai_067_android_web_nodes_rollback;
