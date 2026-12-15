-- rollback/082_referral_invites_rollback.sql
-- 回滚 082_referral_invites.sql：删除 tenant_referrals、tenant_referral_codes 两张表、subscription_plans.referral_credits 列
-- 与 auth_sessions.ix_auth_sessions_created_ip 索引。
-- 已发放的邀请奖励账本行（credit_ledger，external_reference LIKE 'referral:%'）与对应余额保留，不回收积分。
-- 回滚顺序：先回滚前端，再回滚 API 到不读这些表的版本，最后执行本脚本（新版 API 在回滚后会让「我的邀请」返回 503，注册照常）。
-- 执行前列明对象并取得确认（邀请记录会随表删除，需要留档的先导出）：
--   SELECT COUNT(*) FROM tenant_referral_codes;
--   SELECT status, reason, COUNT(*), SUM(credits) FROM tenant_referrals GROUP BY status, reason;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表 / 列 / 约束不存在时跳过。

DROP TABLE IF EXISTS tenant_referrals;
DROP TABLE IF EXISTS tenant_referral_codes;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_082_referral_invites_rollback//
CREATE PROCEDURE jogeoai_082_referral_invites_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '082 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_subscription_plans_referral_credits') THEN
        ALTER TABLE subscription_plans DROP CHECK ck_subscription_plans_referral_credits;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'referral_credits') THEN
        ALTER TABLE subscription_plans DROP COLUMN referral_credits;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'auth_sessions' AND index_name = 'ix_auth_sessions_created_ip') THEN
        ALTER TABLE auth_sessions DROP INDEX ix_auth_sessions_created_ip;
    END IF;
END//
DELIMITER ;
CALL jogeoai_082_referral_invites_rollback();
DROP PROCEDURE jogeoai_082_referral_invites_rollback;
