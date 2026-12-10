-- 071_android_web_verification_tenant.sql
-- 安卓网页自动验证题的载体（Trellis 12-09-zero-touch-web-onboarding，design.md 第 2.7、5.2 节）。
-- 仿 059 免费体检：一个没有成员的系统租户、一个系统品牌、品牌设置、主体配置快照第 1 版、一条启用的提问及其当前版本。
-- 不建积分账户：安卓网页采集不计费。系统租户没有成员，品牌侧的统计、回答记录和运行列表都按品牌读取，看不到验证题。
-- 固定标识（与 Jogeoai.Domain 中的验证题定义保持一致）：
--   租户   e01a0710-0000-4000-8000-000000000071
--   品牌   e01a0710-0000-4000-8000-000000000072
--   提问   e01a0710-0000-4000-8000-000000000073
--   版本   e01a0710-0000-4000-8000-000000000074
-- 提问文本（用户 2026-12-09 选定）：最近一周国内有哪些值得关注的科技新闻？请列出来源。
--
-- 本文件含中文种子，必须用 --default-character-set=utf8mb4 执行，否则写入乱码（Compose 内 mysql 客户端默认 latin1）。
-- 预检：SELECT COUNT(*) FROM tenants WHERE id = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');
-- 前置：002、005、008、032（sites.host 可空）。执行账号：应用账号即可。手动执行，API / Worker 启动不会执行本文件。
-- 可重放：全部 INSERT IGNORE；当前版本只在为空时写入，不覆盖已有内容。
-- 发布顺序：070 → 071 → 同时发布 API 与 Worker。本迁移之前的代码不读取这些行；未执行本迁移时自动验证不建单（第 7 步起生效）。
-- 回滚：rollback/071_android_web_verification_tenant_rollback.sql（系统租户下已有运行时保留种子）。

SET @verification_tenant = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000071');
SET @verification_site = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000072');
SET @verification_prompt = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000073');
SET @verification_version = UUID_TO_BIN('e01a0710-0000-4000-8000-000000000074');
SET @verification_question = '最近一周国内有哪些值得关注的科技新闻？请列出来源。';
SET @verification_brand = '网页采集验证（系统）';

START TRANSACTION;
INSERT IGNORE INTO tenants (id, name, status, created_at, updated_at)
VALUES (@verification_tenant, 'Jogeo Web Verification (system)', 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
INSERT IGNORE INTO sites (id, tenant_id, host, display_name, report_title, status, created_at, updated_at)
VALUES (@verification_site, @verification_tenant, NULL, @verification_brand, @verification_brand, 'active', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
INSERT IGNORE INTO site_brand_settings (site_id, tenant_id, default_country, default_locale, time_zone,
    subject_config_version, created_at, updated_at)
VALUES (@verification_site, @verification_tenant, 'CN', 'zh-CN', 'Asia/Shanghai', 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
INSERT IGNORE INTO subject_config_revisions (site_id, tenant_id, version, snapshot, created_at)
VALUES (@verification_site, @verification_tenant, 1,
        JSON_OBJECT('brandId', BIN_TO_UUID(@verification_site), 'name', @verification_brand, 'primaryDomain', NULL),
        UTC_TIMESTAMP(6));
INSERT IGNORE INTO prompts (id, site_id, content, locale, enabled, current_version_id, created_at, updated_at)
VALUES (@verification_prompt, @verification_site, @verification_question, 'zh-CN', TRUE, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
INSERT IGNORE INTO prompt_versions (id, site_id, prompt_id, version, content, locale, branded_status, branded_source, created_at)
VALUES (@verification_version, @verification_site, @verification_prompt, 1, @verification_question, 'zh-CN',
        'unbranded', 'system', UTC_TIMESTAMP(6));
UPDATE prompts SET current_version_id = @verification_version
WHERE id = @verification_prompt AND current_version_id IS NULL;
COMMIT;
