-- rollback/083_plan_price_credits_rollback.sql
-- 回滚 083_plan_price_credits.sql：恢复 081 之后的基础版 / 专业版价格与每月积分
-- （basic ¥189、每月 42,000；pro 未定价、每月 1,250,000）。只改目录，不改订阅行：
-- 083 执行后已结转的周期保留当时发放的额度，下一个周期才按回滚后的额度发放。
-- 执行前列明对象并取得确认：
--   SELECT code, monthly_price, monthly_credits FROM subscription_plans WHERE code IN ('basic', 'pro');
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放。

UPDATE subscription_plans
SET monthly_price = 189, monthly_credits = 42000, updated_at = UTC_TIMESTAMP(6)
WHERE code = 'basic';

UPDATE subscription_plans
SET monthly_price = NULL, monthly_credits = 1250000, updated_at = UTC_TIMESTAMP(6)
WHERE code = 'pro';
