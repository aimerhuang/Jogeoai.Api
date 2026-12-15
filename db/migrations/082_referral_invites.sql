-- 082_referral_invites.sql
-- 体验版邀请注册奖励（2026-12-14 用户确认规则，Trellis 12-14-invite-referral-credits）。
-- 规则（2026-12-14 用户修订：前期以获客为主）：被邀请人通过邀请链接注册成功时（与注册同一事务）判定；
--   每个新用户都给邀请方团队发放奖励，不限次数、不限邀请方套餐；防刷只看新邮箱（注册本身拒绝已注册邮箱）与新 IP
--   （注册 IP 从未出现在任何账号的会话中，且未被另一条已发放邀请占用）；积分进入邀请方团队的 credit_accounts
--   （账本 grant，引用 referral:{inviteeUserId:N}）；被邀请人不额外奖励。
-- 结构（只做加法，已存在时跳过）：
--   subscription_plans.referral_credits：邀请奖励金额，列首次创建时 free_trial 设为 500，重放不覆盖；0 = 关闭奖励。
--   tenant_referral_codes：一团队一个邀请码（首次读取「我的邀请」时生成）。
--   tenant_referrals：一行 = 一个通过邀请码注册的新账号，记录是否发放与原因；已发放的行保存注册 IP（reward_ip，唯一），
--     防止同一新 IP 并发注册重复发放；不保存被邀请人邮箱。
--   auth_sessions 新增索引 ix_auth_sessions_created_ip，供「新 IP」判定（在线加索引，大表执行前评估时长）。
-- 手动执行于 001–081 之后（不依赖 081 的列），mysql 客户端须加 --default-character-set=utf8mb4；应用账号即可。
--   API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再发布 API（Worker 不读这些表）→ 最后发布前端。
--   未迁移时注册照常（邀请码被忽略），「我的邀请」两个接口返回 503 REFERRAL_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/082_referral_invites_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_082_referral_invites//
CREATE PROCEDURE jogeoai_082_referral_invites()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '082 requires a selected database';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'referral_credits') THEN
        ALTER TABLE subscription_plans ADD COLUMN referral_credits DECIMAL(18,3) NOT NULL DEFAULT 0
            COMMENT '邀请新用户注册奖励给邀请方团队的积分；0 = 关闭' AFTER signup_credits;
        UPDATE subscription_plans SET referral_credits = 500, updated_at = UTC_TIMESTAMP(6) WHERE code = 'free_trial';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_subscription_plans_referral_credits') THEN
        ALTER TABLE subscription_plans ADD CONSTRAINT ck_subscription_plans_referral_credits CHECK (referral_credits >= 0);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
        AND table_name = 'auth_sessions' AND index_name = 'ix_auth_sessions_created_ip') THEN
        ALTER TABLE auth_sessions ADD KEY ix_auth_sessions_created_ip (created_ip);
    END IF;
END//
DELIMITER ;
CALL jogeoai_082_referral_invites();
DROP PROCEDURE jogeoai_082_referral_invites;

CREATE TABLE IF NOT EXISTS tenant_referral_codes (
    tenant_id BINARY(16) NOT NULL PRIMARY KEY,
    code VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL,
    created_by_user_id BINARY(16) NULL,
    created_at DATETIME(6) NOT NULL,
    UNIQUE KEY uq_tenant_referral_codes_code (code),
    CONSTRAINT fk_tenant_referral_codes_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
    CONSTRAINT fk_tenant_referral_codes_creator FOREIGN KEY (created_by_user_id) REFERENCES auth_users (id),
    CONSTRAINT ck_tenant_referral_codes_code CHECK (CHAR_LENGTH(code) BETWEEN 6 AND 16)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci COMMENT='团队邀请码（082）';

CREATE TABLE IF NOT EXISTS tenant_referrals (
    id BINARY(16) NOT NULL PRIMARY KEY,
    referrer_tenant_id BINARY(16) NOT NULL,
    invitee_user_id BINARY(16) NOT NULL,
    invitee_tenant_id BINARY(16) NOT NULL,
    code VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL,
    status VARCHAR(16) NOT NULL,
    reason VARCHAR(32) NULL,
    credits DECIMAL(18,3) NOT NULL DEFAULT 0,
    ledger_entry_id BINARY(16) NULL,
    reward_ip VARCHAR(64) NULL,
    created_at DATETIME(6) NOT NULL,
    UNIQUE KEY uq_tenant_referrals_invitee (invitee_user_id),
    UNIQUE KEY uq_tenant_referrals_reward_ip (reward_ip),
    KEY ix_tenant_referrals_referrer_created (referrer_tenant_id, created_at, id),
    KEY ix_tenant_referrals_referrer_status (referrer_tenant_id, status),
    CONSTRAINT fk_tenant_referrals_referrer FOREIGN KEY (referrer_tenant_id) REFERENCES tenants (id),
    CONSTRAINT fk_tenant_referrals_invitee_user FOREIGN KEY (invitee_user_id) REFERENCES auth_users (id),
    CONSTRAINT fk_tenant_referrals_invitee_tenant FOREIGN KEY (invitee_tenant_id) REFERENCES tenants (id),
    CONSTRAINT fk_tenant_referrals_ledger FOREIGN KEY (ledger_entry_id) REFERENCES credit_ledger (id),
    CONSTRAINT ck_tenant_referrals_status CHECK (
        (status = 'rewarded' AND reason IS NULL AND credits > 0 AND ledger_entry_id IS NOT NULL AND reward_ip IS NOT NULL)
        OR (status = 'not_rewarded' AND reason IN ('ip_not_new', 'ip_unknown', 'reward_disabled')
            AND credits = 0 AND ledger_entry_id IS NULL AND reward_ip IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci COMMENT='邀请注册记录与奖励结果（082）';

-- 执行后核对（只读）：
--   SELECT code, signup_credits, referral_credits FROM subscription_plans ORDER BY sort_order;
--   SHOW CREATE TABLE tenant_referral_codes; SHOW CREATE TABLE tenant_referrals;
