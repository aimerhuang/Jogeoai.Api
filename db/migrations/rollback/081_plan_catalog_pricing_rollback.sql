-- rollback/081_plan_catalog_pricing_rollback.sql
-- 回滚 081_plan_catalog_pricing.sql：删除价格三列与约束，目录恢复为 024 种子 + 031 之后的默认值
-- （free_trial「免费体验版」1 品牌 / 20 提问；basic 3 品牌 / 不限提问；pro 20 品牌 / 不限提问；starter / standard 启用；
--   basic / pro 定位文案恢复种子文案）。不保存 081 执行前的现值：若执行 081 前目标库有自定义值，按执行前记录手工恢复。
-- 回滚顺序：先回滚前端，再同时回滚 API 与 Worker 到不读价格列的版本，最后执行本脚本。
-- 执行前列明对象并取得确认：
--   SELECT code, name, tagline, enabled, max_brands, max_prompts, monthly_price, quarterly_discount, yearly_discount
--   FROM subscription_plans ORDER BY sort_order;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：列 / 约束不存在时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_081_plan_catalog_pricing_rollback//
CREATE PROCEDURE jogeoai_081_plan_catalog_pricing_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '081 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_subscription_plans_pricing') THEN
        ALTER TABLE subscription_plans DROP CHECK ck_subscription_plans_pricing;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'yearly_discount') THEN
        ALTER TABLE subscription_plans DROP COLUMN yearly_discount;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'quarterly_discount') THEN
        ALTER TABLE subscription_plans DROP COLUMN quarterly_discount;
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'monthly_price') THEN
        ALTER TABLE subscription_plans DROP COLUMN monthly_price;
    END IF;

    UPDATE subscription_plans SET name = '免费体验版', max_brands = 1, max_prompts = 20, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'free_trial';
    UPDATE subscription_plans SET tagline = '渠道伙伴、代运营机构和多品牌团队', max_brands = 3, max_prompts = NULL, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'basic';
    UPDATE subscription_plans SET tagline = '大型企业和集团客户全维度 AI 营销', max_brands = 20, max_prompts = NULL, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'pro';
    UPDATE subscription_plans SET enabled = TRUE, updated_at = UTC_TIMESTAMP(6)
    WHERE code IN ('starter', 'standard');
END//
DELIMITER ;
CALL jogeoai_081_plan_catalog_pricing_rollback();
DROP PROCEDURE jogeoai_081_plan_catalog_pricing_rollback;
