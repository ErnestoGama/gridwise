"""Baseline job against PostgreSQL (AC-05.7 to AC-05.9).

Needs a database migrated with the API's EF Core migrations; skipped unless
``GRIDWISE_TEST_DATABASE_URL`` is set. Each test creates its own
organization and removes everything it wrote.
"""

from __future__ import annotations

import os
import threading
import unittest
import uuid
from datetime import datetime, timedelta, timezone
from decimal import Decimal

URL = os.environ.get("GRIDWISE_TEST_DATABASE_URL")

if URL:
    import psycopg

    from gridwise_worker.jobs import run_baselines

UTC = timezone.utc
AS_OF = datetime(2026, 7, 1, tzinfo=UTC)  # window 3 June - 1 July 2026
NOW = datetime(2026, 7, 1, 0, 5, tzinfo=UTC)


@unittest.skipUnless(URL, "GRIDWISE_TEST_DATABASE_URL not set")
class BaselineJobTests(unittest.TestCase):
    def setUp(self):
        self.conn = psycopg.connect(URL)
        self.org = str(uuid.uuid4())
        self.other_org = str(uuid.uuid4())
        self.meter = str(uuid.uuid4())
        self.other_meter = str(uuid.uuid4())
        self.empty_meter = str(uuid.uuid4())
        with self.conn.transaction(), self.conn.cursor() as cur:
            for org in (self.org, self.other_org):
                building = str(uuid.uuid4())
                cur.execute(
                    "INSERT INTO organizations (id, name, slug, created_at, updated_at) VALUES (%s, 'Test', %s, now(), now())",
                    (org, "t-" + org[:8]),
                )
                cur.execute(
                    "INSERT INTO buildings (id, organization_id, name, time_zone, created_at, updated_at) "
                    "VALUES (%s, %s, 'Hall', 'Europe/Madrid', now(), now())",
                    (building, org),
                )
                meters = [self.meter, self.empty_meter] if org == self.org else [self.other_meter]
                for i, meter in enumerate(meters):
                    cur.execute(
                        "INSERT INTO meters (id, organization_id, building_id, serial, kind, interval_minutes, created_at, updated_at) "
                        "VALUES (%s, %s, %s, %s, 'main', 60, now(), now())",
                        (meter, org, building, f"M-{meter[:8].upper()}-{i}"),
                    )
            # Hourly readings for 28 days; 09:00 local (07:00 UTC in summer) uses 10 kWh, the rest 2 kWh.
            start = AS_OF - timedelta(days=28)
            rows = []
            for h in range(28 * 24):
                moment = start + timedelta(hours=h)
                rows.append((self.org, self.meter, moment, h, Decimal("10.000") if moment.hour == 7 else Decimal("2.000")))
                rows.append((self.other_org, self.other_meter, moment, h, Decimal("1.000")))
            cur.executemany(
                "INSERT INTO meter_readings (organization_id, meter_id, reading_start, sequence, energy_kwh) VALUES (%s, %s, %s, %s, %s)",
                rows,
            )
            self.spike = datetime(2026, 6, 10, 7, tzinfo=UTC)
            cur.execute(
                "INSERT INTO reading_quality_flags (id, organization_id, meter_id, kind, interval_start, interval_end, "
                "sequence, observed_kwh, baseline_kwh, rule_version, created_at, updated_at) "
                "VALUES (%s, %s, %s, 'spike', %s, %s, 1, 10.000, 2.000, 1, now(), now())",
                (str(uuid.uuid4()), self.org, self.meter, self.spike, self.spike + timedelta(hours=1)),
            )

    def tearDown(self):
        self.conn.rollback()
        with self.conn.transaction(), self.conn.cursor() as cur:
            for org in (self.org, self.other_org):
                cur.execute("DELETE FROM meter_baselines WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM reading_quality_flags WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meter_readings WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meters WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM buildings WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM organizations WHERE id = %s", (org,))
        self.conn.close()

    def run_job(self, conn=None):
        return run_baselines(conn or self.conn, as_of=AS_OF, window_days=28, organization_id=self.org, now=NOW)

    def stored(self):
        with self.conn.cursor() as cur:
            cur.execute(
                "SELECT id, meter_id::text, used_readings, excluded_readings, expected_readings, source_digest, "
                "computed_at, window_start FROM meter_baselines WHERE organization_id = %s",
                (self.org,),
            )
            rows = cur.fetchall()
        self.conn.commit()
        return rows

    def slot(self, baseline_id, day_type, minute):
        with self.conn.cursor() as cur:
            cur.execute(
                "SELECT sample_count, median_kwh, p10_kwh, p90_kwh FROM meter_baseline_slots "
                "WHERE baseline_id = %s AND day_type = %s AND slot_minute = %s",
                (baseline_id, day_type, minute),
            )
            row = cur.fetchone()
        self.conn.commit()
        return row

    def test_stores_one_baseline_per_meter_with_local_slots(self):
        result = self.run_job()
        self.assertEqual(result.as_dict()["created"], 1)
        self.assertEqual(result.as_dict()["skippedNoReadings"], 1)

        (row,) = self.stored()
        baseline_id, meter, used, excluded, expected, _, _, window_start = row
        self.assertEqual(meter, self.meter)
        self.assertEqual((used, excluded, expected), (28 * 24 - 1, 1, 28 * 24))
        self.assertEqual(window_start, datetime(2026, 6, 3, tzinfo=UTC))

        # 09:00 local in Madrid summer time: 20 weekdays, one of them flagged as a spike.
        count, med, p10, p90 = self.slot(baseline_id, "weekday", 540)
        self.assertEqual((count, med, p10, p90), (19, Decimal("10.0000"), Decimal("10.0000"), Decimal("10.0000")))
        self.assertEqual(self.slot(baseline_id, "weekend", 600)[:2], (8, Decimal("2.0000")))
        with self.conn.cursor() as cur:
            cur.execute("SELECT count(*) FROM meter_baseline_slots WHERE baseline_id = %s", (baseline_id,))
            self.assertEqual(cur.fetchone()[0], 48)
        self.conn.commit()

    def test_rerun_over_unchanged_data_writes_nothing(self):
        self.run_job()
        before = self.stored()
        result = self.run_job()
        self.assertEqual(result.as_dict()["unchanged"], 1)
        self.assertEqual(self.stored(), before)

    def test_late_readings_update_the_same_baseline(self):
        self.run_job()
        (before,) = self.stored()
        with self.conn.transaction(), self.conn.cursor() as cur:
            cur.execute("DELETE FROM reading_quality_flags WHERE organization_id = %s", (self.org,))
        result = self.run_job()
        self.assertEqual(result.as_dict()["updated"], 1)
        (after,) = self.stored()
        self.assertEqual(after[0], before[0])
        self.assertNotEqual(after[5], before[5])
        self.assertEqual((after[2], after[3]), (28 * 24, 0))
        self.assertEqual(self.slot(after[0], "weekday", 540)[0], 20)

    def test_organization_scope_leaves_other_tenants_alone(self):
        self.run_job()
        with self.conn.cursor() as cur:
            cur.execute("SELECT count(*) FROM meter_baselines WHERE organization_id = %s", (self.other_org,))
            self.assertEqual(cur.fetchone()[0], 0)
        self.conn.commit()

    def test_concurrent_runs_store_one_baseline(self):
        results, errors = [], []

        def work():
            try:
                with psycopg.connect(URL) as conn:
                    results.append(self.run_job(conn).as_dict())
            except Exception as exc:  # pragma: no cover - reported below
                errors.append(exc)

        threads = [threading.Thread(target=work) for _ in range(6)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertEqual(errors, [])
        self.assertEqual(sum(r["created"] for r in results), 1)
        self.assertEqual(sum(r["unchanged"] for r in results), 5)
        self.assertEqual(len(self.stored()), 1)

    def test_database_rejects_slots_with_partial_statistics(self):
        self.run_job()
        (row,) = self.stored()
        with self.assertRaises(psycopg.errors.CheckViolation):
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute(
                    "UPDATE meter_baseline_slots SET p90_kwh = NULL WHERE baseline_id = %s AND day_type = 'weekday' AND slot_minute = 540",
                    (row[0],),
                )


if __name__ == "__main__":
    unittest.main()
