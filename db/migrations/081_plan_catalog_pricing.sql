-- 081_plan_catalog_pricing.sql
-- 套餐目录调整为「体验版 / 基础版 / 专业版」三档，并新增展示用价格字段（2026-12-14 用户确认）。
-- 结构（只做加法，列已存在时跳过）：
--   monthly_price：月付价格（元），NULL = 未定价（前端不显示价格）；0 = 免费；
--   quarterly_discount / yearly_discount：季付 / 年付折扣（0.880 = 8.8 折），NULL = 不提供该付费周期。
--   价格只用于套餐页展示；本系统没有在线支付，开通仍走卡密兑换或管理员指派，卡密时长不受价格影响。
-- 目录（精确赋值，可重放；会覆盖管理员此前对下列字段的修改）：
--   free_trial：改名「体验版」，1 个品牌、10 个提问，一次性赠送 500 积分（不变），价格 0；
--   basic：1 个品牌、20 个提问，¥189/月，季付 8.8 折、年付 7.8 折；
--   pro：3 个品牌、60 个提问，价格未定（NULL），季付 8.8 折、年付 7.8 折；
--   starter / standard：停用（enabled = FALSE）。停用的套餐不能再指派或生成卡密，已订阅租户仍按原套餐生效到期；
--   编码不能删除（订阅、卡密与事件外键引用）。
--   成员数、竞品数、每月积分、展示属性和功能标记不改。
-- 存量超额：上限只拦截新增与重新启用，已超出新上限的品牌 / 提问保持原状继续运行（执行前用下方查询列出）。
-- 执行前记录目标库现值（回滚脚本按 024 / 031 后的默认值恢复，不保存现值）：
--   SELECT code, name, tagline, enabled, max_brands, max_prompts FROM subscription_plans ORDER BY sort_order;
--   SELECT plan_code, COUNT(*) FROM tenant_subscriptions GROUP BY plan_code;
-- 手动执行于 001–080 之后，mysql 客户端须加 --default-character-set=utf8mb4；应用账号即可。API / Worker 启动不会执行本文件。
-- 发布顺序：先执行本迁移 → 再同时发布 API 与 Worker（两者的套餐读取都会读新列，未迁移时套餐接口与周期结转报错；
--   旧版 API / Worker 在迁移后照常运行，只是不返回价格）→ 最后发布前端。
-- 回滚：见 db/migrations/rollback/081_plan_catalog_pricing_rollback.sql。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_081_plan_catalog_pricing//
CREATE PROCEDURE jogeoai_081_plan_catalog_pricing()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '081 requires a selected database';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'monthly_price') THEN
        ALTER TABLE subscription_plans ADD COLUMN monthly_price DECIMAL(12,2) NULL COMMENT '月付价格（元），NULL = 未定价' AFTER monthly_credits;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'quarterly_discount') THEN
        ALTER TABLE subscription_plans ADD COLUMN quarterly_discount DECIMAL(4,3) NULL COMMENT '季付折扣，0.880 = 8.8 折；NULL = 不提供' AFTER monthly_price;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = DATABASE()
        AND table_name = 'subscription_plans' AND column_name = 'yearly_discount') THEN
        ALTER TABLE subscription_plans ADD COLUMN yearly_discount DECIMAL(4,3) NULL COMMENT '年付折扣，0.780 = 7.8 折；NULL = 不提供' AFTER quarterly_discount;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_subscription_plans_pricing') THEN
        ALTER TABLE subscription_plans ADD CONSTRAINT ck_subscription_plans_pricing CHECK (
            (monthly_price IS NULL OR monthly_price >= 0)
            AND (quarterly_discount IS NULL OR (quarterly_discount > 0 AND quarterly_discount <= 1))
            AND (yearly_discount IS NULL OR (yearly_discount > 0 AND yearly_discount <= 1)));
    END IF;

    UPDATE subscription_plans
    SET name = '体验版', max_brands = 1, max_prompts = 10,
        monthly_price = 0, quarterly_discount = NULL, yearly_discount = NULL, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'free_trial';

    UPDATE subscription_plans
    SET tagline = '单品牌完整监测，覆盖当前支持的主流 AI 平台', enabled = TRUE, max_brands = 1, max_prompts = 20,
        monthly_price = 189, quarterly_discount = 0.880, yearly_discount = 0.780, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'basic';

    UPDATE subscription_plans
    SET tagline = '多品牌监测与团队协作', enabled = TRUE, max_brands = 3, max_prompts = 60,
        monthly_price = NULL, quarterly_discount = 0.880, yearly_discount = 0.780, updated_at = UTC_TIMESTAMP(6)
    WHERE code = 'pro';

    UPDATE subscription_plans
    SET enabled = FALSE, updated_at = UTC_TIMESTAMP(6)
    WHERE code IN ('starter', 'standard');
END//
DELIMITER ;
CALL jogeoai_081_plan_catalog_pricing();
DROP PROCEDURE jogeoai_081_plan_catalog_pricing;

-- 执行后核对（只读）：
--   SELECT code, name, enabled, max_brands, max_prompts, signup_credits, monthly_price, quarterly_discount, yearly_discount
--   FROM subscription_plans ORDER BY sort_order;
-- 已超出新上限的租户（只读；保持原状，仅供运营知悉）：
--   SELECT BIN_TO_UUID(s.tenant_id) AS tenant_id, s.plan_code,
--          (SELECT COUNT(*) FROM sites b WHERE b.tenant_id = s.tenant_id AND b.status = 'active') AS active_brands
--   FROM tenant_subscriptions s WHERE s.plan_code IN ('free_trial', 'basic', 'pro');
