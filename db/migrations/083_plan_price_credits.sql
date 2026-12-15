-- 083_plan_price_credits.sql
-- 调整基础版 / 专业版的月付价格与每月积分（2026-12-14 用户确认）：
--   basic：¥88/月，每月 6,400 积分；pro：¥189/月，每月 16,800 积分。季付 8.8 折、年付 7.8 折不变，其他字段不变。
-- 依赖 081（价格列）；与 082（邀请奖励）互不依赖，可先于或后于 082 执行。
-- 精确赋值，可重放；会覆盖管理员此前对这四个字段的修改。只改套餐目录，不改订阅行：
--   已开通的周期保留原 period_quota，下一个周期（Worker 结转时读目录）才按新额度发放；
--   新开通（兑换 / 指派）立即按新额度发放。不写积分账本、不改余额。
-- 执行前记录现值：
--   SELECT code, monthly_price, monthly_credits FROM subscription_plans WHERE code IN ('basic', 'pro');
--   SELECT BIN_TO_UUID(tenant_id), plan_code, period_ends_at, period_quota FROM tenant_subscriptions WHERE plan_code IN ('basic', 'pro');
-- 手动执行于 001–081 之后，mysql 客户端须加 --default-character-set=utf8mb4；应用账号即可。纯数据变更，API / Worker 不需要重新发布。
-- 回滚：见 db/migrations/rollback/083_plan_price_credits_rollback.sql（恢复 081 之后的值）。

UPDATE subscription_plans
SET monthly_price = 88, monthly_credits = 6400, updated_at = UTC_TIMESTAMP(6)
WHERE code = 'basic';

UPDATE subscription_plans
SET monthly_price = 189, monthly_credits = 16800, updated_at = UTC_TIMESTAMP(6)
WHERE code = 'pro';
