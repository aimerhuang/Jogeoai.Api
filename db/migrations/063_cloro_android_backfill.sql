-- 只在 062、新 API/Worker/前端、两个引擎真实冒烟和积分通知完成后执行。应用账号，utf8mb4。
-- 完成标记与三类写入同事务提交。重放不会恢复用户后来取消的团队单元格或自定义范围。
CREATE TABLE IF NOT EXISTS cloro_android_rollout (
    id TINYINT NOT NULL PRIMARY KEY,
    applied_at DATETIME(6) NOT NULL,
    CONSTRAINT ck_cloro_android_rollout_single CHECK (id=1)
) ENGINE=InnoDB;

DELIMITER //
DROP PROCEDURE IF EXISTS jogeoai_063_android_backfill//
CREATE PROCEDURE jogeoai_063_android_backfill()
backfill: BEGIN
    DECLARE inserted_targets, inserted_cells, inserted_scopes INT DEFAULT 0;
    DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END;
    IF NOT EXISTS (SELECT 1 FROM collection_channel_switches WHERE channel='cloro_android') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='063 requires completed migration 062';
    END IF;
    START TRANSACTION;
    INSERT IGNORE INTO cloro_android_rollout VALUES (1,UTC_TIMESTAMP(6));
    IF ROW_COUNT()=0 THEN
        COMMIT;
        SELECT 0 AS inserted_targets, 0 AS inserted_cells, 0 AS inserted_scopes;
        LEAVE backfill;
    END IF;
    IF EXISTS (SELECT 1 FROM site_targets WHERE provider='cloro' AND engine IN ('google-ai-mode','google-ai-overview')
               AND answer_mode IS NOT NULL)
       OR EXISTS (SELECT 1 FROM tenant_monitoring_default_cells WHERE provider='cloro'
                  AND engine IN ('google-ai-mode','google-ai-overview') AND answer_mode <> '') THEN
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='063 unexpected explicit answer mode for a Google target';
    END IF;

    DROP TEMPORARY TABLE IF EXISTS tmp063_targets, tmp063_cells, tmp063_scopes;
    CREATE TEMPORARY TABLE tmp063_targets AS
        SELECT d.*, LOWER(SHA2(CONCAT('cloro|', d.engine, '|scraped|', d.country, '|', d.locale, '|device=android'),256)) AS android_key
        FROM site_targets d WHERE d.provider='cloro' AND d.engine IN ('google-ai-mode','google-ai-overview')
            AND d.device IS NULL;
    UPDATE site_brand_settings b SET b.target_config_version=b.target_config_version+1, b.updated_at=UTC_TIMESTAMP(6)
    WHERE EXISTS (SELECT 1 FROM tmp063_targets d WHERE d.enabled=TRUE AND d.site_id=b.site_id AND NOT EXISTS
        (SELECT 1 FROM site_targets a WHERE a.site_id=d.site_id AND a.target_key=d.android_key));

    INSERT INTO site_targets (id, tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,
        monitoring_enabled_at,answer_mode,frequency,frequency_anchor,device,created_at,updated_at)
    SELECT UUID_TO_BIN(UUID()),d.tenant_id,d.site_id,d.provider,d.engine,d.capture_mode,d.country,d.locale,d.android_key,TRUE,
        UTC_TIMESTAMP(6),d.answer_mode,d.frequency,d.frequency_anchor,'android',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
    FROM tmp063_targets d WHERE d.enabled=TRUE AND NOT EXISTS (SELECT 1 FROM site_targets a WHERE a.site_id=d.site_id AND a.target_key=d.android_key);
    SET inserted_targets=ROW_COUNT();

    CREATE TEMPORARY TABLE tmp063_cells AS
        SELECT d.tenant_id,d.provider,d.engine,d.answer_mode,d.frequency FROM tenant_monitoring_default_cells d
        WHERE d.provider='cloro' AND d.engine IN ('google-ai-mode','google-ai-overview') AND d.device=''
          AND NOT EXISTS (SELECT 1 FROM tenant_monitoring_default_cells a WHERE a.tenant_id=d.tenant_id
              AND a.provider=d.provider AND a.engine=d.engine AND a.answer_mode=d.answer_mode AND a.device='android');
    INSERT INTO tenant_monitoring_default_cells (tenant_id,provider,engine,answer_mode,frequency,device)
        SELECT tenant_id,provider,engine,answer_mode,frequency,'android' FROM tmp063_cells;
    SET inserted_cells=ROW_COUNT();
    UPDATE tenant_monitoring_defaults SET config_version=config_version+1, updated_at=UTC_TIMESTAMP(6)
        WHERE tenant_id IN (SELECT tenant_id FROM tmp063_cells);

    -- 范围独立于当前启用状态。只改发生扩展的提问，每个版本递增一次以阻止旧编辑器覆盖。
    CREATE TEMPORARY TABLE tmp063_scopes AS
        SELECT s.tenant_id,s.site_id,s.prompt_id,d.android_key
        FROM prompt_target_scopes s JOIN tmp063_targets d ON d.site_id=s.site_id AND d.target_key=s.target_key
        JOIN prompts p ON p.id=s.prompt_id AND p.target_scope='custom'
        WHERE NOT EXISTS (SELECT 1 FROM prompt_target_scopes a WHERE a.prompt_id=s.prompt_id AND a.target_key=d.android_key);
    UPDATE prompts SET config_version=config_version+1, updated_at=UTC_TIMESTAMP(6)
        WHERE id IN (SELECT prompt_id FROM tmp063_scopes);
    INSERT INTO prompt_target_scopes (tenant_id,site_id,prompt_id,target_key,created_at)
        SELECT tenant_id,site_id,prompt_id,android_key,UTC_TIMESTAMP(6) FROM tmp063_scopes;
    SET inserted_scopes=ROW_COUNT();
    DROP TEMPORARY TABLE tmp063_targets, tmp063_cells, tmp063_scopes;
    COMMIT;
    SELECT inserted_targets, inserted_cells, inserted_scopes;
END//
DELIMITER ;
CALL jogeoai_063_android_backfill();
DROP PROCEDURE jogeoai_063_android_backfill;
