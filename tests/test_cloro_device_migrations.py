"""Verify 062/063 against the dedicated Compose database after migrations 001–061."""
import os
from pathlib import Path
import subprocess
import unittest
import uuid

ROOT = Path(__file__).resolve().parents[1]
DATABASE = "jogeoai_cloro_device_migration_test"
MIGRATIONS = ROOT / "db" / "migrations"


def sql(statement, *, succeeds=True):
    result = subprocess.run(
        ["docker", "compose", "exec", "-T", "mysql", "sh", "-c",
         'MYSQL_PWD="$MYSQL_PASSWORD" exec mysql --default-character-set=utf8mb4 -N -B -u"$MYSQL_USER" "$1"',
         "mysql", DATABASE],
        cwd=ROOT, input=statement, capture_output=True, text=True,
    )
    if succeeds and result.returncode:
        raise AssertionError(result.stderr)
    if not succeeds:
        if not result.returncode:
            raise AssertionError("Expected migration refusal")
        return result.stderr
    return result.stdout.strip()


@unittest.skipUnless(os.getenv("JOGEOAI_TEST_CLORO_MIGRATIONS") == "1", "requires dedicated pre-062 database")
class CloroDeviceMigrationTests(unittest.TestCase):
    def test_backfill_and_rollback(self):
        self.assertEqual(sql("SELECT DATABASE()"), DATABASE)
        self.assertEqual(sql("""SELECT COUNT(*) FROM information_schema.columns WHERE table_schema=DATABASE()
                                AND table_name='site_targets' AND column_name='device'"""), "0")
        up = (MIGRATIONS / "062_cloro_device.sql").read_text()
        fill = (MIGRATIONS / "063_cloro_android_backfill.sql").read_text()
        undo_fill = (MIGRATIONS / "rollback/063_cloro_android_backfill_rollback.sql").read_text()
        undo_schema = (MIGRATIONS / "rollback/062_cloro_device_rollback.sql").read_text()
        sql(up)
        sql(up)
        sql(undo_schema)
        sql(up)
        fixture = (ROOT / "tests/fixtures/cloro-device-backfill.sql").read_text()
        host = f"cloro-{uuid.uuid4().hex}.test"
        sql(fixture.replace("cloro-063-fixture.test", host))
        site = f"(SELECT id FROM sites WHERE host='{host}')"
        tenant = f"(SELECT tenant_id FROM sites WHERE host='{host}')"
        mobile = f"site_id={site} AND device='android'"
        scope_count = f"SELECT COUNT(*) FROM prompt_target_scopes WHERE site_id={site}"
        prompt_version = f"SELECT config_version FROM prompts WHERE site_id={site}"
        old_version = int(sql(prompt_version))
        sql(fill)
        self.assertEqual(sql(f"""SELECT engine,target_key,frequency,frequency_anchor FROM site_targets WHERE {mobile}"""),
                         "google-ai-overview\tbbf1bf978cceba3ecc272d9467af87b53ae7b83d4f960b03a723684f07262725\tevery_three_days\t2026-12-01")
        self.assertEqual(sql(f"SELECT engine,frequency FROM tenant_monitoring_default_cells WHERE tenant_id={tenant} AND device='android'"),
                         "google-ai-mode\tweekly")
        self.assertEqual(sql(f"SELECT config_version FROM tenant_monitoring_defaults WHERE tenant_id={tenant}"), "2")
        self.assertEqual(sql(scope_count), "4")  # enabled and disabled desktop selections both expand
        self.assertEqual(int(sql(prompt_version)), old_version + 1)
        self.assertIn("062 rollback refused", sql(undo_schema, succeeds=False))
        sql(f"UPDATE site_targets SET enabled=0 WHERE {mobile}")
        sql(f"DELETE FROM tenant_monitoring_default_cells WHERE tenant_id={tenant} AND device='android'")
        sql(f"DELETE FROM prompt_target_scopes WHERE site_id={site} AND target_key IN (SELECT target_key FROM site_targets WHERE {mobile})")
        self.assertEqual(sql(fill), "0\t0\t0")
        self.assertEqual(sql(f"SELECT enabled FROM site_targets WHERE {mobile}"), "0")
        self.assertEqual(sql(f"SELECT COUNT(*) FROM tenant_monitoring_default_cells WHERE tenant_id={tenant} AND device='android'"), "0")
        self.assertEqual(sql(scope_count), "3")
        sql(undo_fill)
        self.assertEqual(sql(scope_count), "2")
        self.assertEqual(int(sql(prompt_version)), old_version + 2)
        sql(undo_schema)


if __name__ == "__main__":
    unittest.main()
