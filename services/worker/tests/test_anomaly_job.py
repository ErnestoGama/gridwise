"""Anomaly job and alerts against PostgreSQL (AC-05.17 to AC-05.25, AC-05.33 to AC-05.35).

Needs a database migrated with the API's EF Core migrations; skipped unless
``GRIDWISE_TEST_DATABASE_URL`` is set. Each test creates its own
organizations and removes everything it wrote.
"""

from __future__ import annotations

import os
import threading
import unittest
import uuid
from datetime import date, datetime, timedelta, timezone
from decimal import Decimal

URL = os.environ.get("GRIDWISE_TEST_DATABASE_URL")

if URL:
    import psycopg

    from gridwise_worker.jobs import run_anomalies, run_baselines

UTC = timezone.utc
AS_OF = datetime(2026, 6, 30, 22, tzinfo=UTC)  # local midnight in Madrid that starts 1 July
DAY = date(2026, 7, 1)  # a Wednesday
DAY_START = AS_OF
T0 = datetime(2026, 7, 2, 6, tzinfo=UTC)


@unittest.skipUnless(URL, "GRIDWISE_TEST_DATABASE_URL not set")
class AnomalyJobTests(unittest.TestCase):
    def setUp(self):
        self.conn = psycopg.connect(URL)
        self.org = str(uuid.uuid4())
        self.other_org = str(uuid.uuid4())
        self.meter = str(uuid.uuid4())
        self.other_meter = str(uuid.uuid4())
        self.clock = T0
        self.user = str(uuid.uuid4())
        with self.conn.transaction(), self.conn.cursor() as cur:
            cur.execute(
                "INSERT INTO users (id, email, normalized_email, display_name, password_hash, failed_login_count, "
                "created_at, updated_at) VALUES (%s, %s, %s, 'Test Operator', '', 0, now(), now())",
                (self.user, f"op-{self.user[:8]}@example.test", f"OP-{self.user[:8].upper()}@EXAMPLE.TEST"),
            )
            for org, meter in ((self.org, self.meter), (self.other_org, self.other_meter)):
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
                cur.execute(
                    "INSERT INTO meters (id, organization_id, building_id, serial, kind, interval_minutes, created_at, updated_at) "
                    "VALUES (%s, %s, %s, %s, 'main', 60, now(), now())",
                    (meter, org, building, f"M-{meter[:8].upper()}"),
                )
            # 28 days of a flat 2 kWh per hour, then 1 July with 8 kWh from 01:00 to 05:00 local.
            rows = []
            start = AS_OF - timedelta(days=28)
            for h in range(29 * 24):
                moment = start + timedelta(hours=h)
                overnight = moment >= DAY_START and 1 <= (moment - DAY_START).total_seconds() / 3600 < 5
                for org, meter in ((self.org, self.meter), (self.other_org, self.other_meter)):
                    rows.append((org, meter, moment, h, Decimal("8.000") if overnight else Decimal("2.000")))
            cur.executemany(
                "INSERT INTO meter_readings (organization_id, meter_id, reading_start, sequence, energy_kwh) VALUES (%s, %s, %s, %s, %s)",
                rows,
            )
        run_baselines(self.conn, as_of=AS_OF, window_days=28, organization_id=self.org, now=T0)

    def tearDown(self):
        self.conn.rollback()
        with self.conn.transaction(), self.conn.cursor() as cur:
            # alert_events is append-only; skip its trigger to clean up.
            cur.execute("SET LOCAL session_replication_role = replica")
            for org in (self.org, self.other_org):
                cur.execute("DELETE FROM alert_events WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM alerts WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meter_anomalies WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM anomaly_evaluations WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meter_baselines WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM reading_quality_flags WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meter_readings WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM meters WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM buildings WHERE organization_id = %s", (org,))
                cur.execute("DELETE FROM organizations WHERE id = %s", (org,))
            cur.execute("DELETE FROM users WHERE id = %s", (self.user,))
        self.conn.close()

    def run_job(self, conn=None, first=DAY, days=1):
        self.clock += timedelta(minutes=1)
        return run_anomalies(conn or self.conn, first_date=first, days=days, organization_id=self.org,
                             now=self.clock).as_dict()

    def query(self, sql, *params):
        with self.conn.cursor() as cur:
            cur.execute(sql, params)
            rows = cur.fetchall()
        self.conn.commit()
        return rows

    def current(self):
        return self.query(
            "SELECT kind, severity, starts_at, ends_at, reading_count, observed_kwh, expected_kwh "
            "FROM meter_anomalies WHERE organization_id = %s AND superseded_at IS NULL ORDER BY starts_at",
            self.org,
        )

    def flag_spike(self, start):
        with self.conn.transaction(), self.conn.cursor() as cur:
            cur.execute(
                "INSERT INTO reading_quality_flags (id, organization_id, meter_id, kind, interval_start, interval_end, "
                "sequence, observed_kwh, baseline_kwh, rule_version, created_at, updated_at) "
                "VALUES (%s, %s, %s, 'spike', %s, %s, 1, 8.000, 2.000, 1, now(), now())",
                (str(uuid.uuid4()), self.org, self.meter, start, start + timedelta(hours=1)),
            )

    def alerts(self, org=None):
        return self.query(
            "SELECT a.id, a.status, a.resolution, a.raised_at, a.resolved_at, a.replaces_alert_id, "
            "m.starts_at, m.ends_at, m.superseded_at IS NULL FROM alerts a JOIN meter_anomalies m ON m.id = a.anomaly_id "
            "WHERE a.organization_id = %s ORDER BY a.raised_at, m.starts_at",
            org or self.org,
        )

    def events(self, alert_id):
        return self.query(
            "SELECT version, type, resolution, actor_user_id IS NULL, note, occurred_at FROM alert_events "
            "WHERE alert_id = %s ORDER BY version",
            alert_id,
        )

    def acknowledge(self, alert_id, at):
        """What the API does: status, who and when, next version, one event."""
        with self.conn.transaction(), self.conn.cursor() as cur:
            cur.execute(
                "UPDATE alerts SET status = 'acknowledged', acknowledged_at = %s, acknowledged_by_user_id = %s, "
                "version = version + 1 WHERE id = %s RETURNING version",
                (at, self.user, alert_id),
            )
            (version,) = cur.fetchone()
            cur.execute(
                "INSERT INTO alert_events (id, organization_id, meter_id, alert_id, version, type, actor_user_id, "
                "note, occurred_at) VALUES (gen_random_uuid(), %s, %s, %s, %s, 'acknowledged', %s, NULL, %s)",
                (self.org, self.meter, alert_id, version, self.user, at),
            )

    def test_overnight_load_is_stored_with_its_evaluation(self):
        result = self.run_job()
        self.assertEqual((result["created"], result["anomaliesRaised"]), (1, 1))

        ((kind, sev, starts, ends, count, observed, expected),) = self.current()
        self.assertEqual((kind, sev, count), ("overnight_load", "high", 4))
        self.assertEqual((starts, ends), (DAY_START + timedelta(hours=1), DAY_START + timedelta(hours=5)))
        self.assertEqual((observed, expected), (Decimal("32.000"), Decimal("8.0000")))

        ((expected_readings, compared, unknown, excluded, anomaly_count, local_date, baseline_ok),) = self.query(
            "SELECT e.expected_readings, e.compared_readings, e.unknown_readings, e.excluded_readings, e.anomaly_count, "
            "e.local_date, b.window_end = %s FROM anomaly_evaluations e JOIN meter_baselines b ON b.id = e.baseline_id "
            "WHERE e.organization_id = %s",
            AS_OF, self.org,
        )
        self.assertEqual((expected_readings, compared, unknown, excluded, anomaly_count), (24, 24, 0, 0, 1))
        self.assertEqual(local_date, DAY)
        self.assertTrue(baseline_ok)

    def test_rerun_over_unchanged_data_writes_nothing(self):
        self.run_job()
        before = self.query("SELECT * FROM anomaly_evaluations WHERE organization_id = %s", self.org)
        result = self.run_job()
        self.assertEqual((result["unchanged"], result["anomaliesRaised"]), (1, 0))
        self.assertEqual(self.query("SELECT * FROM anomaly_evaluations WHERE organization_id = %s", self.org), before)

    def test_changed_day_supersedes_instead_of_deleting(self):
        self.run_job()
        self.flag_spike(DAY_START + timedelta(hours=3))  # 03:00 local splits the run into 01-03 and a single 04:00
        result = self.run_job()
        self.assertEqual((result["updated"], result["anomaliesRaised"], result["anomaliesSuperseded"]), (1, 1, 1))
        ((_, _, starts, ends, count, _, _),) = self.current()
        self.assertEqual((ends - starts, count), (timedelta(hours=2), 2))
        rows = self.query(
            "SELECT count(*), count(superseded_at) FROM meter_anomalies WHERE organization_id = %s", self.org
        )
        self.assertEqual(rows, [(2, 1)])
        ((excluded, anomaly_count),) = self.query(
            "SELECT excluded_readings, anomaly_count FROM anomaly_evaluations WHERE organization_id = %s", self.org
        )
        self.assertEqual((excluded, anomaly_count), (1, 1))

    def test_days_without_an_earlier_baseline_or_readings_are_skipped(self):
        result = self.run_job(first=date(2026, 6, 20), days=1)  # the only baseline ends after this day starts
        self.assertEqual((result["skippedNoBaseline"], result["created"]), (1, 0))
        result = self.run_job(first=date(2026, 7, 3), days=1)
        self.assertEqual((result["skippedNoReadings"], result["created"]), (1, 0))

    def test_organization_scope_leaves_other_tenants_alone(self):
        self.run_job(days=2)
        self.assertEqual(
            self.query("SELECT count(*) FROM anomaly_evaluations WHERE organization_id = %s", self.other_org), [(0,)]
        )

    def test_concurrent_runs_store_one_evaluation(self):
        results, errors = [], []

        def work():
            try:
                with psycopg.connect(URL) as conn:
                    results.append(run_anomalies(conn, first_date=DAY, organization_id=self.org, now=T0).as_dict())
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
        self.assertEqual(len(self.current()), 1)

    def test_database_refuses_a_baseline_of_another_meter_and_a_second_current_anomaly(self):
        self.run_job()
        run_baselines(self.conn, as_of=AS_OF, window_days=28, organization_id=self.other_org, now=T0)
        ((other_baseline,),) = self.query("SELECT id FROM meter_baselines WHERE organization_id = %s", self.other_org)
        with self.assertRaises(psycopg.errors.ForeignKeyViolation):
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute("UPDATE anomaly_evaluations SET baseline_id = %s WHERE organization_id = %s",
                            (other_baseline, self.org))
        with self.assertRaises(psycopg.errors.UniqueViolation):
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute(
                    "INSERT INTO meter_anomalies SELECT gen_random_uuid(), organization_id, meter_id, evaluation_id, kind, "
                    "severity, rule_version, local_date, starts_at, ends_at, reading_count, observed_kwh, expected_kwh, "
                    "upper_kwh, detected_at, NULL, created_at, updated_at FROM meter_anomalies WHERE organization_id = %s",
                    (self.org,),
                )
        with self.assertRaises(psycopg.errors.CheckViolation):
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute("UPDATE meter_anomalies SET observed_kwh = expected_kwh WHERE organization_id = %s",
                            (self.org,))

    def test_each_new_anomaly_raises_one_open_alert(self):
        result = self.run_job()
        self.assertEqual((result["anomaliesRaised"], result["alertsRaised"], result["alertsResolved"]), (1, 1, 0))
        ((_, status, resolution, raised_at, resolved_at, replaces, starts, _, current),) = self.alerts()
        self.assertEqual((status, resolution, resolved_at, replaces, current), ("open", None, None, None, True))
        self.assertEqual(raised_at, self.clock)
        self.assertEqual(starts, DAY_START + timedelta(hours=1))
        self.assertEqual(self.alerts(self.other_org), [])

    def test_rerun_over_unchanged_data_raises_no_second_alert(self):
        self.run_job()
        before = self.alerts()
        result = self.run_job()
        self.assertEqual((result["alertsRaised"], result["alertsResolved"]), (0, 0))
        self.assertEqual(self.alerts(), before)

    def test_changed_day_resolves_the_old_alert_and_links_the_replacement(self):
        self.run_job()
        ((old_id, *_),) = self.alerts()
        self.flag_spike(DAY_START + timedelta(hours=3))
        result = self.run_job()
        self.assertEqual((result["alertsRaised"], result["alertsResolved"]), (1, 1))
        old, new = self.alerts()
        self.assertEqual(old[:3], (old_id, "resolved", "superseded"))
        self.assertEqual(old[4], self.clock)
        self.assertFalse(old[8])
        self.assertEqual((new[1], new[5], new[8]), ("open", old_id, True))
        self.assertEqual(new[7] - new[6], timedelta(hours=2))
        # The worker's change is recorded like an operator's, with the next version.
        self.assertEqual(self.events(old_id), [(2, "superseded", None, True, None, self.clock)])
        self.assertEqual(self.query("SELECT version FROM alerts WHERE id = %s", old_id), [(2,)])
        self.assertEqual(self.events(new[0]), [])

    def test_changed_day_resolves_an_acknowledged_alert_after_its_acknowledgment(self):
        self.run_job()
        ((alert_id, *_),) = self.alerts()
        # Acknowledged after the next run takes its clock: resolved_at must not precede it.
        acknowledged_at = self.clock + timedelta(minutes=5)
        self.acknowledge(alert_id, acknowledged_at)
        self.flag_spike(DAY_START + timedelta(hours=3))
        result = self.run_job()
        self.assertEqual((result["alertsRaised"], result["alertsResolved"]), (1, 1))
        old, new = self.alerts()
        self.assertEqual(old[:3], (alert_id, "resolved", "superseded"))
        self.assertEqual(old[4], acknowledged_at)
        self.assertEqual(
            self.query("SELECT version, acknowledged_by_user_id::text FROM alerts WHERE id = %s", alert_id),
            [(3, self.user)],
        )
        self.assertEqual(
            [(v, t) for v, t, *_ in self.events(alert_id)], [(2, "acknowledged"), (3, "superseded")]
        )
        self.assertEqual(new[5], alert_id)

    def test_alert_resolved_by_an_operator_is_left_alone_when_its_anomaly_is_superseded(self):
        self.run_job()
        ((alert_id, *_),) = self.alerts()
        with self.conn.transaction(), self.conn.cursor() as cur:
            cur.execute(
                "UPDATE alerts SET status = 'resolved', resolution = 'action_taken', resolved_at = %s, "
                "resolved_by_user_id = %s, resolution_note = 'Heating schedule fixed', version = 2 WHERE id = %s",
                (self.clock, self.user, alert_id),
            )
        self.flag_spike(DAY_START + timedelta(hours=3))
        result = self.run_job()
        self.assertEqual((result["alertsRaised"], result["alertsResolved"]), (1, 0))
        old, new = self.alerts()
        self.assertEqual(old[:3], (alert_id, "resolved", "action_taken"))
        self.assertEqual(self.query("SELECT version FROM alerts WHERE id = %s", alert_id), [(2,)])
        self.assertEqual(self.events(alert_id), [])
        # Only alerts resolved in the same save can be replaced.
        self.assertEqual((new[1], new[5]), ("open", None))

    def test_database_keeps_the_acknowledgment_workflow_consistent(self):
        self.run_job()
        ((alert_id, *_),) = self.alerts()
        for sql in (
            "UPDATE alerts SET status = 'acknowledged' WHERE id = %s",  # nobody acknowledged it
            "UPDATE alerts SET status = 'acknowledged', acknowledged_at = raised_at - interval '1 minute', "
            f"acknowledged_by_user_id = '{self.user}' WHERE id = %s",  # before it was raised
            "UPDATE alerts SET status = 'resolved', resolution = 'action_taken', resolved_at = raised_at "
            "WHERE id = %s",  # an operator resolution without operator or note
            "UPDATE alerts SET status = 'resolved', resolution = 'superseded', resolved_at = raised_at, "
            "resolution_note = 'x' WHERE id = %s",  # the worker never writes a note
            "UPDATE alerts SET version = 0 WHERE id = %s",
        ):
            with self.subTest(sql=sql), self.assertRaises(psycopg.errors.CheckViolation):
                with self.conn.transaction(), self.conn.cursor() as cur:
                    cur.execute(sql, (alert_id,))
        self.acknowledge(alert_id, self.clock)
        with self.assertRaises(psycopg.errors.UniqueViolation):  # one event per version
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute(
                    "INSERT INTO alert_events SELECT gen_random_uuid(), organization_id, meter_id, alert_id, version, "
                    "type, resolution, actor_user_id, note, occurred_at FROM alert_events WHERE alert_id = %s",
                    (alert_id,),
                )
        with self.assertRaises(psycopg.errors.CheckViolation):  # a resolution event needs a note
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute(
                    "INSERT INTO alert_events (id, organization_id, meter_id, alert_id, version, type, resolution, "
                    "actor_user_id, occurred_at) VALUES (gen_random_uuid(), %s, %s, %s, 3, 'resolved', "
                    "'expected_usage', %s, now())",
                    (self.org, self.meter, alert_id, self.user),
                )
        for sql in ("UPDATE alert_events SET note = 'changed' WHERE alert_id = %s",
                    "DELETE FROM alert_events WHERE alert_id = %s"):
            with self.subTest(sql=sql), self.assertRaises(psycopg.errors.RestrictViolation):
                with self.conn.transaction(), self.conn.cursor() as cur:
                    cur.execute(sql, (alert_id,))

    def test_concurrent_runs_raise_one_alert(self):
        errors = []

        def work():
            try:
                with psycopg.connect(URL) as conn:
                    run_anomalies(conn, first_date=DAY, organization_id=self.org, now=T0)
            except Exception as exc:  # pragma: no cover - reported below
                errors.append(exc)

        threads = [threading.Thread(target=work) for _ in range(6)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertEqual(errors, [])
        self.assertEqual(len(self.alerts()), 1)

    def test_database_refuses_inconsistent_alerts(self):
        self.run_job()
        ((alert_id, *_),) = self.alerts()
        ((anomaly_id,),) = self.query("SELECT anomaly_id FROM alerts WHERE id = %s", alert_id)
        self.run_job()  # nothing changes; the alert stays open
        with self.assertRaises(psycopg.errors.UniqueViolation):  # one alert per anomaly
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute(
                    "INSERT INTO alerts (id, organization_id, meter_id, anomaly_id, status, raised_at, created_at, "
                    "updated_at) VALUES (gen_random_uuid(), %s, %s, %s, 'open', now(), now(), now())",
                    (self.org, self.meter, anomaly_id),
                )
        with self.assertRaises(psycopg.errors.ForeignKeyViolation):  # an anomaly of another meter
            with self.conn.transaction(), self.conn.cursor() as cur:
                cur.execute("UPDATE alerts SET meter_id = %s WHERE id = %s", (self.other_meter, alert_id))
        for sql in (
            "UPDATE alerts SET status = 'resolved' WHERE id = %s",  # no resolution or time
            "UPDATE alerts SET resolution = 'superseded' WHERE id = %s",  # open with a resolution
            "UPDATE alerts SET status = 'resolved', resolution = 'superseded', resolved_at = raised_at - interval '1 second' WHERE id = %s",
            "UPDATE alerts SET status = 'closed' WHERE id = %s",
            "UPDATE alerts SET replaces_alert_id = id WHERE id = %s",
        ):
            with self.subTest(sql=sql), self.assertRaises(psycopg.errors.CheckViolation):
                with self.conn.transaction(), self.conn.cursor() as cur:
                    cur.execute(sql, (alert_id,))


if __name__ == "__main__":
    unittest.main()
