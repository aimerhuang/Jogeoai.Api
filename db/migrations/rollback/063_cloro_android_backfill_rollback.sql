-- 先关闭 cloro_android，核对并确认下面三类配置行的数量后执行。检测、回答和积分流水保留。
-- 回滚会撤销所有安卓配置，包含上线后手动添加的配置；先导出需要保留的数据。
START TRANSACTION;
UPDATE site_brand_settings b SET target_config_version=target_config_version+1,updated_at=UTC_TIMESTAMP(6)
WHERE EXISTS (SELECT 1 FROM site_targets a WHERE a.site_id=b.site_id AND a.device='android');
UPDATE tenant_monitoring_defaults d SET config_version=config_version+1,updated_at=UTC_TIMESTAMP(6)
WHERE EXISTS (SELECT 1 FROM tenant_monitoring_default_cells c WHERE c.tenant_id=d.tenant_id AND c.device='android');
-- 已停用的桌面目标可能仅有安卓范围键，未创建对应的安卓目标行。
DROP TEMPORARY TABLE IF EXISTS tmp063_rollback_scopes;
CREATE TEMPORARY TABLE tmp063_rollback_scopes AS
    SELECT s.prompt_id,s.target_key FROM prompt_target_scopes s
    JOIN (
        SELECT site_id,target_key FROM site_targets WHERE device='android'
        UNION
        SELECT site_id,LOWER(SHA2(CONCAT('cloro|',engine,'|scraped|',country,'|',locale,'|device=android'),256))
        FROM site_targets WHERE device IS NULL AND provider='cloro' AND engine IN ('google-ai-mode','google-ai-overview')
    ) a ON a.site_id=s.site_id AND a.target_key=s.target_key;
UPDATE prompts SET config_version=config_version+1, updated_at=UTC_TIMESTAMP(6)
    WHERE id IN (SELECT prompt_id FROM tmp063_rollback_scopes);
DELETE s FROM prompt_target_scopes s JOIN tmp063_rollback_scopes a ON a.prompt_id=s.prompt_id AND a.target_key=s.target_key;
DROP TEMPORARY TABLE tmp063_rollback_scopes;
DELETE FROM tenant_monitoring_default_cells WHERE device='android';
DELETE FROM site_targets WHERE device='android';
DELETE FROM cloro_android_rollout WHERE id=1;
COMMIT;
