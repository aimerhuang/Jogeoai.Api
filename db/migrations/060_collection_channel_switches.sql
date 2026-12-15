-- 060_collection_channel_switches.sql
-- 采集渠道全局开关（Trellis 12-02-channel-collection-toggle，design.md §2）：「国内 API 提问」与「App 采集」分开开关。
-- 只做加法：新建全局表 collection_channel_switches（每个渠道一行），不修改任何已有表与数据。
--   channel：渠道代码，只允许 'api' / 'app'，_bin 排序；国内网页采集（web）不受开关控制，不入表；
--     api = 国内官方接口 Provider（豆包、DeepSeek、千问、智谱清言、Kimi、元宝）；经 Cloro 接入的 6 个国际模型
--           （ChatGPT、Perplexity、Copilot、Gemini、Google AI Mode、Google AI Overview）不受本开关影响；
--     app = App 渠道（app_collector）。
--   enabled：TRUE = 正常采集与显示；FALSE = 该渠道对用户隐藏、所有采集入口自动剔除（不建任务、不扣费）、指标不计
--     （回答记录列表与详情仍可见）；
--   updated_by：最后修改的系统管理员（auth_users.id），不建外键；种子行为 NULL；
--   updated_at：最后修改时间（UTC）。
-- 缺表（未执行本迁移或已回滚）视同所有渠道开启；表存在但缺行时按渠道判定（2026-12-15 起）：api 缺行按关闭，
--   app（以及 062 加入的 cloro_android）缺行按开启（代码规则 CollectionChannelRules.EnabledWhenMissing）。关闭不改动任何品牌的站点目标、团队默认单元格或提问平台范围，重新开启即恢复采集与扣费。
-- 与 057 模型开关、连接开关、Collector:AppTenantIds 叠加生效：模型启用 且 渠道开启 且（App 时）租户在名单内才可见、可采集。
-- 种子：api = FALSE、app = TRUE。2026-12-15 修改了种子语义（用户决定：国内 API 渠道在**新环境**默认不可用，
--   由系统管理员在后台「采集渠道」打开）；此前为两行都 TRUE。已执行过 060 的环境保留原有行，
--   INSERT IGNORE 重放不改变任何已有行，也不覆盖管理员的修改。
-- 应用账号即可执行（不需要 root）；手动执行于 001–059 之后，mysql 客户端须加 --default-character-set=utf8mb4；
-- API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（只发 API 时 Worker 仍会采集并扣费已关闭的渠道）→ 最后发布前端。
-- 未执行本迁移时：所有读取视同所有渠道都开启（行为与上线前一致）；只有管理接口
--   GET /api/v1/admin/collection-channels 与 PUT /api/v1/admin/collection-channels/{channel}
--   返回 503 COLLECTION_CHANNEL_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/060_collection_channel_switches_rollback.sql（DROP TABLE；回滚后等价所有渠道都开启）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_060_collection_channel_switches//
CREATE PROCEDURE jogeoai_060_collection_channel_switches()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '060 requires a selected database';
    END IF;
END//
DELIMITER ;
CALL jogeoai_060_collection_channel_switches();
DROP PROCEDURE jogeoai_060_collection_channel_switches;

CREATE TABLE IF NOT EXISTS collection_channel_switches (
    channel VARCHAR(16) COLLATE utf8mb4_0900_bin NOT NULL,
    enabled BOOLEAN NOT NULL DEFAULT TRUE,
    updated_by BINARY(16) NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (channel),
    CONSTRAINT ck_collection_channel_switches_channel CHECK (channel IN ('api', 'app'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT IGNORE INTO collection_channel_switches (channel, enabled, updated_by, updated_at) VALUES
    ('api', FALSE, NULL, UTC_TIMESTAMP(6)),
    ('app', TRUE, NULL, UTC_TIMESTAMP(6));
