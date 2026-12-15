-- 085_auth_external_identities.sql
-- 谷歌账号登录（Trellis 12-15-google-login，design.md §3 / §8）。只做加法，不修改 auth_users 或任何已有数据。
--   1. auth_external_identities：外部身份绑定。一个提供方账号（provider + subject）只绑一个用户，一个用户每个提供方只绑一个账号。
--        provider：提供方，目前只有 google（CHECK）；subject：提供方的账号标识（谷歌 sub），二进制排序、区分大小写；
--        email：绑定时提供方返回的邮箱，只用于显示（接口返回前脱敏）；linked_at / last_login_at：绑定时间、最近一次用它登录的时间。
--        user_id 外键指向 auth_users(id)。没有密码的账号（只用谷歌注册）的 password_hash 存占位值 '!external-only'，不改列定义。
--   2. auth_oauth_flows：一次授权流程，10 分钟有效，只能使用一次（consumed_at 条件更新）。
--        state_hash / nonce_hash：state 与 nonce 的 SHA-256（明文只出现在跳转地址里）；browser_hash：浏览器绑定 Cookie 值的 SHA-256；
--        intent：login（登录或注册）/ link（已登录用户绑定）；user_id：intent = link 时为发起绑定的用户（不建外键，流程行是临时数据）；
--        code_verifier：PKCE 明文，兑换令牌时要用，10 分钟后无用；redirect_uri：发起时实际使用的回调地址，兑换令牌必须用同一个值；
--        return_to / invite_code：回跳路径与邀请码；client_ip：发起时的 IP，只用于日志对照。
--        清理：发起授权时顺手删除过期超过 1 天的行（每次最多 200 行），没有定时任务。
--   3. auth_provider_settings：后台「登录方式」页面保存的配置，一个提供方一行；不插入种子行（没有行时全部取配置文件 Auth:Google:*）。
--        credential：客户端密钥明文（与 answer_provider_settings 相同做法），接口与审计都不返回；credential_hint：'****' + 末 4 位。
--   不修改 admin_audit_events：后台保存谷歌登录配置的审计沿用 072 起就合法的目标类型 feature_flag（target_id = auth_provider.google），
--   因此不依赖 074 / 076 / 078 对审计目标类型白名单的扩展。
-- 前置：008（auth_users）、084（自助找回密码：只用谷歌注册的账号靠它设置密码）。缺少时拒绝执行。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_085_auth_external_identities 会留在库里；补齐前置后重放时先被删除。）
-- 执行账号：应用账号即可（不建触发器）。手动执行于 001–084 之后，mysql 客户端加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS，CHECK 先查 information_schema，已完成的步骤跳过。
-- 预检（只读，执行前后各查一次）：
--   SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE()
--     AND table_name IN ('auth_external_identities', 'auth_oauth_flows', 'auth_provider_settings');
-- 发布顺序：先执行本迁移 → 发布 API（Worker 不读写这三张表，不需要发布）→ 重新生成前端类型并发布前端 →
--   在后台「登录方式」页面填写客户端 ID、密钥和回调地址并打开开关（也可以用配置文件 Auth:Google:*）。
-- 未执行本迁移时：发起谷歌登录回到 /login?authError=GOOGLE_LOGIN_UNAVAILABLE；绑定与解绑、后台登录方式接口返回
--   503 EXTERNAL_IDENTITY_SCHEMA_NOT_MIGRATED；/auth/me 的 google.linked 为 false；密码登录、注册与其他接口不受影响；开关状态取配置文件。
-- 回滚：db/migrations/rollback/085_auth_external_identities_rollback.sql（执行前先做只读统计，见回滚脚本说明）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_085_auth_external_identities//
CREATE PROCEDURE jogeoai_085_auth_external_identities()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '085 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE()
            AND table_name = 'auth_users')
        OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
            AND table_name = 'auth_password_resets' AND column_name = 'origin') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 085 requires migrations 008 and 084';
    END IF;

    -- 1. 外部身份绑定。
    CREATE TABLE IF NOT EXISTS auth_external_identities (
        id BINARY(16) NOT NULL PRIMARY KEY,
        user_id BINARY(16) NOT NULL,
        provider VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL,
        subject VARCHAR(255) COLLATE utf8mb4_0900_bin NOT NULL,
        email VARCHAR(320) NULL,
        linked_at DATETIME(6) NOT NULL,
        last_login_at DATETIME(6) NULL,
        UNIQUE KEY ux_auth_external_identities_subject (provider, subject),
        UNIQUE KEY ux_auth_external_identities_user (user_id, provider),
        CONSTRAINT fk_auth_external_identities_user FOREIGN KEY (user_id) REFERENCES auth_users (id),
        CONSTRAINT ck_auth_external_identities_provider CHECK (provider IN ('google'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 2. 授权流程（一次性）。
    CREATE TABLE IF NOT EXISTS auth_oauth_flows (
        id BINARY(16) NOT NULL PRIMARY KEY,
        state_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        browser_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        provider VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL,
        intent VARCHAR(8) COLLATE utf8mb4_0900_bin NOT NULL,
        user_id BINARY(16) NULL,
        nonce_hash CHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
        code_verifier VARCHAR(128) COLLATE utf8mb4_0900_bin NOT NULL,
        redirect_uri VARCHAR(512) NOT NULL,
        return_to VARCHAR(512) NULL,
        invite_code VARCHAR(64) NULL,
        client_ip VARCHAR(64) NULL,
        created_at DATETIME(6) NOT NULL,
        expires_at DATETIME(6) NOT NULL,
        consumed_at DATETIME(6) NULL,
        UNIQUE KEY ux_auth_oauth_flows_state (state_hash),
        KEY ix_auth_oauth_flows_expires (expires_at),
        CONSTRAINT ck_auth_oauth_flows_provider CHECK (provider IN ('google')),
        CONSTRAINT ck_auth_oauth_flows_intent CHECK (intent IN ('login', 'link')),
        CONSTRAINT ck_auth_oauth_flows_link_user CHECK (intent <> 'link' OR user_id IS NOT NULL)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

    -- 3. 后台可配置的登录方式。这是本迁移的最后一步。
    CREATE TABLE IF NOT EXISTS auth_provider_settings (
        provider VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL PRIMARY KEY,
        enabled BOOLEAN NOT NULL DEFAULT FALSE,
        client_id VARCHAR(255) NULL,
        credential VARCHAR(512) NULL,
        credential_hint VARCHAR(16) NULL,
        redirect_uri VARCHAR(512) NULL,
        updated_at DATETIME(6) NOT NULL,
        updated_by_user_id BINARY(16) NULL,
        CONSTRAINT ck_auth_provider_settings_provider CHECK (provider IN ('google'))
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
END//
DELIMITER ;
CALL jogeoai_085_auth_external_identities();
DROP PROCEDURE jogeoai_085_auth_external_identities;
