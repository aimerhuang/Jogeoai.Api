-- 058_article_model_settings.sql
-- 文章写作模型列表：多模型优先级与自动回退（Trellis 12-01-article-model-fallback，design.md §1）。
-- 只做加法：新建全局表 article_model_settings，不修改 research_provider_settings 或任何已有数据。
--   name：显示名称，全局唯一（utf8mb4_0900_ai_ci，大小写不敏感）；
--   api_url：OpenAI 兼容 Chat Completions 完整地址（/chat/completions），由应用校验为绝对 http/https、无账号信息 / 查询串 / 片段；
--   model：请求体中的模型名；
--   credential：API Key 明文（与 research_provider_settings 一致），只经运行侧配置读取流出，管理接口只返回 credential_hint；
--   credential_hint：****末4位；
--   priority：1–999，数字越小越先调用，同值按 created_at；
--   enabled：停用的模型不参与调用；disable_thinking：TRUE 时请求体发送 thinking: {type: disabled}，FALSE 时不发送该字段；
--   timeout_seconds：单个模型的调用超时 30–900 秒（应用新建缺省 300）；
--   created_by / updated_by：系统管理员 auth_users.id，不建外键；种子行为 NULL。
-- 最多 10 个模型由应用在事务内校验（SELECT COUNT(*) … FOR UPDATE）。生成版本只记录模型名文本，删除模型行不影响历史版本。
-- 种子：仅当本表为空且 research_provider_settings 有 provider = 'deepseek-article' 行时，复制该行为第一条：
--   name = 'DeepSeek（默认）'、model = 'deepseek-flash'（字面量，保持升级前代码固定的模型，不取该行 model 列）、
--   disable_thinking = TRUE、priority = 10；enabled / credential / credential_hint 沿用原行，timeout_seconds 沿用原行并钳到 30..900。
--   可重放：表非空时不再插入，不覆盖管理员的修改。
-- 不改 research_provider_settings：deepseek-article 行继续供文章创作阶段 4 联网搜索使用（后台显示为「文章联网搜索」），
--   也照旧被快速推荐、核心词拓展与品牌研究按 priority 读取（现状不变）。
-- 手动执行于 001–057 之后，应用账号即可执行；mysql 客户端须加 --default-character-set=utf8mb4（种子名称含中文），
--   API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker → 最后发布前端。
-- 未执行本迁移时：文章写作 / 结构提取 / 智能微调退回读取 deepseek-article 单一配置（行为同升级前）；只有后台管理接口
--   GET / POST / PUT / DELETE /api/v1/admin/article-models 返回 503 ARTICLE_MODEL_SCHEMA_NOT_MIGRATED。
-- 回滚：见 db/migrations/rollback/058_article_model_settings_rollback.sql（须先退回旧 API / Worker）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_058_article_model_settings//
CREATE PROCEDURE jogeoai_058_article_model_settings()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '058 requires a selected database';
    END IF;
END//
DELIMITER ;
CALL jogeoai_058_article_model_settings();
DROP PROCEDURE jogeoai_058_article_model_settings;

CREATE TABLE IF NOT EXISTS article_model_settings (
    id BINARY(16) NOT NULL,
    name VARCHAR(64) NOT NULL,
    api_url VARCHAR(2048) NOT NULL,
    model VARCHAR(128) NOT NULL,
    credential TEXT NULL,
    credential_hint VARCHAR(32) NULL,
    priority INT NOT NULL,
    enabled BOOLEAN NOT NULL DEFAULT TRUE,
    disable_thinking BOOLEAN NOT NULL DEFAULT FALSE,
    timeout_seconds INT NOT NULL DEFAULT 300,
    created_by BINARY(16) NULL,
    updated_by BINARY(16) NULL,
    created_at DATETIME(6) NOT NULL,
    updated_at DATETIME(6) NOT NULL,
    PRIMARY KEY (id),
    UNIQUE KEY uq_article_model_settings_name (name),
    KEY ix_article_model_settings_order (enabled, priority, created_at),
    CONSTRAINT ck_article_model_settings_name CHECK (CHAR_LENGTH(TRIM(name)) BETWEEN 1 AND 64),
    CONSTRAINT ck_article_model_settings_model CHECK (CHAR_LENGTH(TRIM(model)) BETWEEN 1 AND 128),
    CONSTRAINT ck_article_model_settings_priority CHECK (priority BETWEEN 1 AND 999),
    CONSTRAINT ck_article_model_settings_timeout CHECK (timeout_seconds BETWEEN 30 AND 900),
    CONSTRAINT ck_article_model_settings_credential_hint CHECK (credential_hint IS NULL OR CHAR_LENGTH(credential_hint) <= 32)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

INSERT INTO article_model_settings
    (id, name, api_url, model, credential, credential_hint, priority, enabled, disable_thinking, timeout_seconds,
     created_by, updated_by, created_at, updated_at)
SELECT UUID_TO_BIN(UUID()), 'DeepSeek（默认）', r.api_url, 'deepseek-flash', r.credential, r.credential_hint, 10, r.enabled, TRUE,
       LEAST(GREATEST(r.timeout_seconds, 30), 900), NULL, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
FROM research_provider_settings r
WHERE r.provider = 'deepseek-article'
  AND NOT EXISTS (SELECT 1 FROM article_model_settings);
