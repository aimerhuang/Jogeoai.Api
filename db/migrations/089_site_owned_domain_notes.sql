-- 089_site_owned_domain_notes.sql
-- 信源管理「自有域名」的备注（Trellis 12-18-source-management-api，父任务 12-18-source-management；design.md §3.3）。只做加法，
-- 不修改 subject_terms、sites、content_publication_links 或任何已有数据。
--   1. site_owned_domain_notes：品牌自有域名（主域名 sites.host 与附加域名 subject_terms.additional_domain）的团队备注，
--      一个品牌的一个域名最多一行，唯一键 (site_id, domain)。
--        site_id / tenant_id：所属品牌与租户（外键 (tenant_id, site_id) → sites (tenant_id, id)，与其他品牌范围表一致）；
--        domain：规范化后的域名（与品牌配置写入时的 NormalizeDomain 结果相同：IDN 转 ASCII、小写、去末尾点）；
--        note：备注，1–100 字（清空备注时删除该行）；created_at / updated_at：UTC 时间。
--      域名本身仍只存在品牌配置（subject_terms / sites.host）里；本表只存备注，品牌配置里已不存在的域名的备注行读取时忽略，
--      删除附加域名时 API 在同一事务内删除它的备注行。
-- 前置：002（sites 及其唯一键 uq_sites_tenant_id_id (tenant_id, id)）。缺少时拒绝执行。
--   （mysql 客户端在报错处停止，辅助存储过程 jogeoai_089_site_owned_domain_notes 会留在库里；补齐前置后重放时先被删除。）
-- 执行账号：应用账号即可（不建触发器）。手动执行于 001–088 之后，mysql 客户端加 --default-character-set=utf8mb4；
--   API / Worker 启动不会执行本文件。
-- 可重放：建表用 IF NOT EXISTS（CHECK 写在建表语句里，随表一次建好），已完成的步骤跳过。
-- 预检（只读，执行前后各查一次）：
--   SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'site_owned_domain_notes';
-- 发布顺序：先执行本迁移 → 同时发布 API / Worker → 重新生成前端类型并发布前端。
-- 未执行本迁移时：自有域名列表的备注字段返回 null，修改备注（PATCH /sites/{siteId}/owned-domains/{domain}）返回 503
--   OWNED_DOMAIN_NOTES_SCHEMA_NOT_MIGRATED；添加域名时忽略备注，添加 / 删除域名与统计不受影响。
-- 回滚：db/migrations/rollback/089_site_owned_domain_notes_rollback.sql（执行前先做只读统计，见回滚脚本说明）。

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_089_site_owned_domain_notes//
CREATE PROCEDURE jogeoai_089_site_owned_domain_notes()
BEGIN
    IF DATABASE() IS NULL THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '089 requires a selected database';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.statistics WHERE table_schema = DATABASE()
            AND table_name = 'sites' AND index_name = 'uq_sites_tenant_id_id' AND non_unique = 0) THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration 089 requires migration 002 (sites.uq_sites_tenant_id_id)';
    END IF;

    -- 1. 自有域名备注。这是本迁移的唯一一步。
    CREATE TABLE IF NOT EXISTS site_owned_domain_notes (
        site_id BINARY(16) NOT NULL,
        tenant_id BINARY(16) NOT NULL,
        domain VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
        note VARCHAR(100) NOT NULL,
        created_at DATETIME(6) NOT NULL,
        updated_at DATETIME(6) NOT NULL,
        PRIMARY KEY (site_id, domain),
        KEY ix_site_owned_domain_notes_tenant_site (tenant_id, site_id),
        CONSTRAINT fk_site_owned_domain_notes_site FOREIGN KEY (tenant_id, site_id) REFERENCES sites (tenant_id, id),
        CONSTRAINT ck_site_owned_domain_notes_domain CHECK (CHAR_LENGTH(domain) BETWEEN 1 AND 253),
        CONSTRAINT ck_site_owned_domain_notes_note CHECK (CHAR_LENGTH(note) BETWEEN 1 AND 100)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
END//
DELIMITER ;
CALL jogeoai_089_site_owned_domain_notes();
DROP PROCEDURE jogeoai_089_site_owned_domain_notes;
