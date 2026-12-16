-- rollback/088_monitoring_single_round_frequency_rollback.sql
-- 回滚 088_monitoring_single_round_frequency.sql：只把 ck_site_targets_frequency（site_targets）与 ck_tmdc_frequency
-- （tenant_monitoring_default_cells）放宽回 055 的五个取值 'twice_daily','daily','every_other_day','every_three_days','weekly'。
-- 不恢复数据：088 的改写（twice_daily → daily、every_other_day → every_three_days）是有损的，被改写的目标保持新频率；
--   需要原值时从执行 088 前的备份取（手工处理前先列明对象并取得确认）。两个已停用的系统计划（凌晨计划、App 晚间计划）保持停用：
--   回退后的旧代码只在有人重新保存「1天2次」时才会重新建或启用它们。
-- 回滚顺序：先执行本脚本（放宽 CHECK 对新代码无影响：新代码只写三个新值）→ 回滚前端 → 同时回滚 API 与 Worker
--   （旧代码能正常读取三档数据）→ 需要时再按 087 文档回滚 087（时刻须为默认值）。
--   不能先回滚 API 再执行本脚本：CHECK 仍是三值时，旧 API 保存 twice_daily / every_other_day 会因 CHECK 失败返回 500
--   （与发布时「先代码后 088」是同一个原因；2026-12-16 独立复核修正，design §8 原写法为先回滚代码）。
-- 执行前只读核对：
--   SELECT constraint_name, check_clause FROM information_schema.check_constraints
--     WHERE constraint_schema = DATABASE() AND constraint_name IN ('ck_site_targets_frequency', 'ck_tmdc_frequency');
-- 手动执行，须用 root，mysql 客户端须加 --default-character-set=utf8mb4。可重放：CHECK 已含 twice_daily（五个取值）时跳过。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_088_monitoring_single_round_frequency_rollback//
CREATE PROCEDURE jogeoai_088_monitoring_single_round_frequency_rollback()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '088 rollback requires a selected database';
    END IF;

    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_site_targets_frequency' AND check_clause NOT LIKE '%twice\_daily%') THEN
        ALTER TABLE site_targets DROP CHECK ck_site_targets_frequency,
            ADD CONSTRAINT ck_site_targets_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.check_constraints WHERE constraint_schema = DATABASE()
        AND constraint_name = 'ck_tmdc_frequency' AND check_clause NOT LIKE '%twice\_daily%') THEN
        ALTER TABLE tenant_monitoring_default_cells DROP CHECK ck_tmdc_frequency,
            ADD CONSTRAINT ck_tmdc_frequency
            CHECK (frequency IN ('twice_daily','daily','every_other_day','every_three_days','weekly'));
    END IF;
END//
DELIMITER ;
CALL jogeoai_088_monitoring_single_round_frequency_rollback();
DROP PROCEDURE jogeoai_088_monitoring_single_round_frequency_rollback;
