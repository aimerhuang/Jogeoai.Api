-- free-check-contacts.sql
-- 免费体检里勾选了「愿意让顾问联系我」的访客，供人工跟进（Trellis 12-25-homepage-lead-check-p1-api，PRD R4.4）。只读，不写任何表。
-- 前置：迁移 096 已执行。输出含邮箱，属于个人信息：只给负责跟进的人，不要贴进群聊、日志或工单，用完删除导出的文件。
-- 没有勾选的邮箱在报告发出后已经清除，不会出现在这里；勾选的从提交起保留 180 天，过期后也会清除。
--
-- 怎么用（日期按体检的当地日，默认北京时间；不给日期时列出保留期内的全部）：
--   mysql --default-character-set=utf8mb4 --table -u <账号> -p --init-command="SET @from='2026-12-25', @to='2027-01-07'" <库名> < scripts/free-check-contacts.sql

SET @from = COALESCE(@from, '2000-01-01'), @to = COALESCE(@to, '2999-12-31');

START TRANSACTION READ ONLY;

SELECT DATE_FORMAT(f.created_at + INTERVAL 8 HOUR, '%Y-%m-%d %H:%i') AS `提交时间（北京）`,
       e.email AS `邮箱`,
       f.brand_name AS `品牌`,
       f.category AS `核心品类`,
       f.competitor_name AS `对比竞品`,
       IF(f.claimed_at IS NULL, '否', '是') AS `已登录打开链接`,
       IF(f.first_viewed_at IS NULL, '否', '是') AS `已打开报告`
FROM free_check_emails e
JOIN free_checks f ON f.id = e.check_id
WHERE e.contact_consent AND e.email IS NOT NULL AND e.local_date BETWEEN @from AND @to
ORDER BY f.created_at DESC;

COMMIT;
