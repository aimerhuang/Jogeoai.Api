SET @tenant=UUID_TO_BIN(UUID()), @site=UUID_TO_BIN(UUID()), @prompt=UUID_TO_BIN(UUID());
INSERT INTO tenants (id,name,status,created_at,updated_at) VALUES (@tenant,'063-fixture','active',NOW(6),NOW(6));
INSERT INTO sites (id,tenant_id,host,display_name,status,created_at,updated_at)
VALUES (@site,@tenant,'cloro-063-fixture.test','063-fixture','active',NOW(6),NOW(6));
INSERT INTO site_brand_settings (site_id,tenant_id,created_at,updated_at) VALUES (@site,@tenant,NOW(6),NOW(6));
INSERT INTO prompts (id,site_id,content,locale,enabled,target_scope,created_at,updated_at)
VALUES (@prompt,@site,'fixture','en-US',1,'custom',NOW(6),NOW(6));
INSERT INTO site_targets (id,tenant_id,site_id,provider,engine,capture_mode,country,locale,target_key,enabled,frequency,frequency_anchor,created_at,updated_at)
SELECT UUID_TO_BIN(UUID()),@tenant,@site,'cloro',engine,'scraped','US','en-US',SHA2(CONCAT('cloro|',engine,'|scraped|US|en-US'),256),
       engine<>'google-ai-mode','every_three_days','2026-12-01',NOW(6),NOW(6)
FROM (SELECT 'google-ai-overview' engine UNION ALL SELECT 'google-ai-mode' UNION ALL SELECT 'chatgpt') e;
INSERT INTO prompt_target_scopes SELECT @tenant,@site,@prompt,target_key,NOW(6) FROM site_targets
WHERE site_id=@site AND engine IN ('google-ai-mode','google-ai-overview');
INSERT INTO tenant_monitoring_defaults(tenant_id,config_version,created_at,updated_at) VALUES (@tenant,1,NOW(6),NOW(6));
INSERT INTO tenant_monitoring_default_cells (tenant_id,provider,engine,answer_mode,frequency)
VALUES (@tenant,'cloro','google-ai-mode','','weekly'),(@tenant,'cloro','chatgpt','','daily');
