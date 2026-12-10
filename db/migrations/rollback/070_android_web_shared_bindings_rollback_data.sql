-- 070 的数据回滚：回退到 070 之前的 API / Worker 代码前执行（旧代码不认识路由模式 on）。
-- 只改数据，不改表结构；旧代码可以在 070 之后的表结构上运行。可重放。
-- 预检：SELECT mode, COUNT(*) FROM collector_android_web_routes GROUP BY mode;
-- 说明：on 改回 pilot 后，旧代码只给已验收的绑定派单；没有路由行的品牌 × 平台在旧代码下重新视为关闭。
-- 执行账号：应用账号即可。
UPDATE collector_android_web_routes SET mode = 'pilot', updated_at = UTC_TIMESTAMP(6) WHERE mode = 'on';
