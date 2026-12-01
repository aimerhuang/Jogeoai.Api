-- 057_model_visibility.sql
-- 采集模型的全系统可见性开关（Trellis 12-01-model-visibility-toggle，design.md §2）。
-- 只做加法：新建全局表 model_visibility（每个模型 = 引擎代码一行），不修改任何已有表与数据。
--   engine：引擎代码（如 doubao、ernie、chatgpt），与 site_targets.engine / visibility_checks.engine 一致，_bin 排序；
--   enabled：TRUE = 在全系统显示并参与采集；FALSE = 对用户隐藏、所有采集入口自动剔除、指标不计（回答记录列表与详情仍可见）；
--   updated_by：最后修改的系统管理员（auth_users.id），不建外键（用户删除不影响开关）；种子行为 NULL；
--   updated_at：最后修改时间（UTC）。
-- 缺行视同启用：以后新增的模型无需先插行。禁用不改动任何品牌的站点目标、团队默认单元格或提问平台范围，重新启用即恢复。
-- 种子：13 个模型全部 enabled = TRUE（国内 doubao deepseek qwen zhipu_qingyan kimi tencent_yuanbao ernie，
--   国际 chatgpt perplexity copilot gemini google-ai-mode google-ai-overview）。INSERT IGNORE：可重放，不覆盖管理员的修改。
-- 手动执行于 001–056 之后，mysql 客户端须加 --default-character-set=utf8mb4；API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（只发 API 时 Worker 仍会采集已禁用的模型）→ 最后发布前端。
-- 未执行本迁移时：所有读取视同 13 个模型全部启用（行为与上线前一致）；只有管理接口
--   GET / PUT /api/v1/admin/model-visibility 返回 503 MODEL_VISIBILITY_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/057_model_visibility_rollback.sql（DROP TABLE；回滚后等价全部启用）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_057_model_visibility//
CREATE PROCEDURE jogeoai_057_model_visibility()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '057 requires a selected database';
    END IF;
END//
DELIMITER ;
CALL jogeoai_057_model_visibility();
DROP PROCEDURE jogeoai_057_model_visibility;

CREATE TABLE IF NOT EXISTS model_visibility (
    engine VARCHAR(64) COLLATE utf8mb4_0900_bin NOT NULL,
    enabled BOOLEAN NOT NULL DEFAULT TRUE,
    updated_by BINARY(16) NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (engine),
    CONSTRAINT ck_model_visibility_engine CHECK (CHAR_LENGTH(engine) BETWEEN 1 AND 64)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT IGNORE INTO model_visibility (engine, enabled, updated_by, updated_at) VALUES
    ('doubao', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('deepseek', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('qwen', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('zhipu_qingyan', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('kimi', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('tencent_yuanbao', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('ernie', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('chatgpt', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('perplexity', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('copilot', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('gemini', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('google-ai-mode', TRUE, NULL, UTC_TIMESTAMP(6)),
    ('google-ai-overview', TRUE, NULL, UTC_TIMESTAMP(6));
