-- Disable creation and withdraw the reporting API before rollback.
-- Brand, run, check, answer and credit history remain under the system tenant.
DROP TABLE IF EXISTS free_checks;
