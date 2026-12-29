-- free-check-funnel.sql
-- 首页免费体检的转化统计（Trellis 12-25-homepage-lead-check-p1-api，PRD R4.3）。只读：在只读事务里执行，不写任何表。
-- 前置：迁移 096 已执行。任何能查询业务库的账号都可以运行。输出不含邮箱、品牌名或报告令牌。
--
-- 怎么用（日期按体检的当地日，默认北京时间；不给日期时统计最近 30 天）：
--   mysql --default-character-set=utf8mb4 --table -u <账号> -p --init-command="SET @from='2026-12-25', @to='2027-01-07'" <库名> < scripts/free-check-funnel.sql
--
-- 口径
--   提交        建单成功的体检数。
--   出报告      已经生成报告的（ready_at 有值），包括一条回答都没有取得的。
--   有回答      至少取得一条回答的；「出报告」减去它，就是一条回答都没有的份数，不管邮件有没有发出。
--   有解读      报告里有模型整理的解读；「有回答」减去它，是只有一条回答、模型没有写成或还没写的。
--   被查看      报告就绪后，访客或用户至少打开过一次；后台为发信读取报告不算。
--   邮件送出    邮件服务器已接受。送出失败 = 不会再发送；等待中 = 报告还没好，或正在重试。
--   登录解锁    有人登录后打开了这份体检的链接（新注册或已有账号），取第一次；可能发生在报告出来之前。
--   分钟        从提交到出报告；P50 / P90 取最近秩（第 ⌈n×p⌉ 小的那一份）。
--   首页访问量不在库里，由网关日志提供。

SET @from = COALESCE(@from, DATE(UTC_TIMESTAMP() + INTERVAL 8 HOUR) - INTERVAL 29 DAY),
    @to = COALESCE(@to, DATE(UTC_TIMESTAMP() + INTERVAL 8 HOUR));

START TRANSACTION READ ONLY;

WITH checks AS (
    SELECT f.local_date, f.ready_at, f.first_viewed_at, f.claimed_at, e.status AS mail, COALESCE(i.status = 'ready', FALSE) AS interpreted,
           EXISTS (SELECT 1 FROM visibility_checks v WHERE v.run_id = f.run_id AND v.status = 'succeeded' AND v.answer_present) AS answered,
           TIMESTAMPDIFF(SECOND, f.created_at, f.ready_at) / 60 AS minutes
    FROM free_checks f LEFT JOIN free_check_emails e ON e.check_id = f.id LEFT JOIN free_check_insights i ON i.check_id = f.id
    WHERE f.local_date BETWEEN @from AND @to
), ranked AS (
    SELECT checks.*, GROUPING_KEY.total_row,
           ROW_NUMBER() OVER (PARTITION BY GROUPING_KEY.total_row, IF(GROUPING_KEY.total_row, NULL, local_date), minutes IS NULL ORDER BY minutes) AS position,
           COUNT(minutes) OVER (PARTITION BY GROUPING_KEY.total_row, IF(GROUPING_KEY.total_row, NULL, local_date)) AS finished
    FROM checks CROSS JOIN (SELECT FALSE AS total_row UNION ALL SELECT TRUE) AS GROUPING_KEY
)
SELECT IF(total_row, '合计', DATE_FORMAT(local_date, '%Y-%m-%d')) AS `日期`,
       COUNT(*) AS `提交`,
       SUM(ready_at IS NOT NULL) AS `出报告`,
       SUM(ready_at IS NOT NULL AND answered) AS `有回答`,
       SUM(interpreted) AS `有解读`,
       SUM(first_viewed_at IS NOT NULL) AS `被查看`,
       COALESCE(SUM(mail = 'sent'), 0) AS `邮件送出`,
       COALESCE(SUM(mail = 'failed'), 0) AS `送出失败`,
       COALESCE(SUM(mail IN ('waiting', 'sending')), 0) AS `等待中`,
       SUM(claimed_at IS NOT NULL) AS `登录解锁`,
       ROUND(MAX(CASE WHEN minutes IS NOT NULL AND position = CEIL(finished * 0.5) THEN minutes END), 1) AS `P50 分钟`,
       ROUND(MAX(CASE WHEN minutes IS NOT NULL AND position = CEIL(finished * 0.9) THEN minutes END), 1) AS `P90 分钟`
FROM ranked
GROUP BY total_row, IF(total_row, NULL, local_date), IF(total_row, '合计', DATE_FORMAT(local_date, '%Y-%m-%d'))
ORDER BY total_row, `日期`;

COMMIT;
