-- rollback/064_analytics_history_batches_rollback.sql
-- 回滚 064_analytics_history_batches.sql：删除补算批次与明细两张表。已发布的分析与口碑事实、analysis_jobs 和
-- analysis_releases 均不受影响；只丢失补算进度与「无法恢复」原因记录。
-- 回滚顺序：先停止正在执行的 --AnalyticsHistory repair，再回滚 API / Worker，最后执行本脚本。
-- 执行前列明对象并取得确认：
--   SELECT BIN_TO_UUID(site_id), batch_key, status, scanned_checks, rebuild_checks, unrecoverable_checks, updated_at
--   FROM analytics_history_batches ORDER BY updated_at;
-- 手动执行，mysql 客户端须加 --default-character-set=utf8mb4。可重放：表不存在时跳过。

DROP TABLE IF EXISTS analytics_history_batch_items;
DROP TABLE IF EXISTS analytics_history_batches;
