"""PostgreSQL access for baseline runs (psycopg 3).

The worker reads meters, readings and spike flags written by the API and
writes ``meter_baselines`` / ``meter_baseline_slots``,
``anomaly_evaluations`` / ``meter_anomalies`` and ``alerts``. The schema
belongs to the API's EF Core migrations (``AddMeterBaselines``,
``AddAnomalies``, ``AddAlerts``); this module never creates or alters tables.
"""

from __future__ import annotations

import os
import secrets
import time
import uuid
from dataclasses import dataclass
from datetime import datetime
from decimal import Decimal

import psycopg

from . import alerts
from .anomalies import Anomaly, BaselineRef, Evaluation, SlotStats
from .baselines import Baseline, Reading


@dataclass(frozen=True)
class SaveResult:
    """What one ``save_evaluation`` wrote."""

    outcome: str  # created, updated or unchanged
    raised: int = 0  # anomalies inserted
    superseded: int = 0  # anomalies marked superseded
    alerts_raised: int = 0
    alerts_resolved: int = 0
    alerts_replacing: int = 0  # raised alerts that replace a resolved one


@dataclass(frozen=True)
class MeterRow:
    id: str
    organization_id: str
    interval_minutes: int
    time_zone: str


def uuid7() -> uuid.UUID:
    """Time-ordered UUID (RFC 9562 version 7), like the API's ``Guid.CreateVersion7``."""
    millis = time.time_ns() // 1_000_000
    value = (millis & ((1 << 48) - 1)) << 80
    value |= 0x7 << 76
    value |= secrets.randbits(12) << 64
    value |= 0b10 << 62
    value |= secrets.randbits(62)
    return uuid.UUID(int=value)


def connect(url: str | None = None) -> psycopg.Connection:
    url = url or os.environ.get("GRIDWISE_DATABASE_URL")
    if not url:
        raise RuntimeError("GRIDWISE_DATABASE_URL is not set")
    return psycopg.connect(url, application_name="gridwise-worker")


def list_meters(conn: psycopg.Connection, organization_id: str | None = None) -> list[MeterRow]:
    sql = (
        "SELECT m.id::text, m.organization_id::text, m.interval_minutes, b.time_zone "
        "FROM meters m JOIN buildings b "
        "ON b.organization_id = m.organization_id AND b.id = m.building_id "
    )
    params: tuple = ()
    if organization_id is not None:
        sql += "WHERE m.organization_id = %s "
        params = (organization_id,)
    sql += "ORDER BY m.organization_id, m.id"
    with conn.cursor() as cur:
        cur.execute(sql, params)
        return [MeterRow(*row) for row in cur.fetchall()]


def load_readings(conn: psycopg.Connection, meter: MeterRow, start: datetime, end: datetime) -> list[Reading]:
    with conn.cursor() as cur:
        cur.execute(
            "SELECT reading_start, energy_kwh FROM meter_readings "
            "WHERE organization_id = %s AND meter_id = %s "
            "AND reading_start >= %s AND reading_start < %s ORDER BY reading_start",
            (meter.organization_id, meter.id, start, end),
        )
        return [Reading(row[0], Decimal(row[1])) for row in cur.fetchall()]


def load_spike_starts(conn: psycopg.Connection, meter: MeterRow, start: datetime, end: datetime) -> list[datetime]:
    with conn.cursor() as cur:
        cur.execute(
            "SELECT interval_start FROM reading_quality_flags "
            "WHERE organization_id = %s AND meter_id = %s AND kind = 'spike' "
            "AND interval_start >= %s AND interval_start < %s",
            (meter.organization_id, meter.id, start, end),
        )
        return [row[0] for row in cur.fetchall()]


def save_baseline(conn: psycopg.Connection, organization_id: str, baseline: Baseline, now: datetime) -> str:
    """Store a baseline; returns ``created``, ``updated`` or ``unchanged``.

    Runs in one transaction. The unique ``(meter_id, window_end,
    rule_version)`` index decides between concurrent workers: the loser of
    the insert locks the stored row and compares digests.
    """
    with conn.transaction(), conn.cursor() as cur:
        cur.execute(
            "INSERT INTO meter_baselines (id, organization_id, meter_id, time_zone, interval_minutes, "
            "window_start, window_end, rule_version, expected_readings, used_readings, excluded_readings, "
            "source_digest, computed_at, created_at, updated_at) "
            "VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s) "
            "ON CONFLICT (meter_id, window_end, rule_version) DO NOTHING RETURNING id",
            (
                uuid7(), organization_id, baseline.meter_id, baseline.time_zone, baseline.interval_minutes,
                baseline.window_start, baseline.window_end, baseline.rule_version, baseline.expected_readings,
                baseline.used_readings, baseline.excluded_readings, baseline.source_digest, now, now, now,
            ),
        )
        row = cur.fetchone()
        if row is not None:
            _insert_slots(cur, row[0], baseline)
            return "created"

        cur.execute(
            "SELECT id, source_digest FROM meter_baselines "
            "WHERE organization_id = %s AND meter_id = %s AND window_end = %s AND rule_version = %s FOR UPDATE",
            (organization_id, baseline.meter_id, baseline.window_end, baseline.rule_version),
        )
        baseline_id, digest = cur.fetchone()
        if digest == baseline.source_digest:
            return "unchanged"

        cur.execute(
            "UPDATE meter_baselines SET time_zone = %s, interval_minutes = %s, window_start = %s, "
            "expected_readings = %s, used_readings = %s, excluded_readings = %s, source_digest = %s, "
            "computed_at = %s, updated_at = %s WHERE id = %s",
            (
                baseline.time_zone, baseline.interval_minutes, baseline.window_start, baseline.expected_readings,
                baseline.used_readings, baseline.excluded_readings, baseline.source_digest, now, now, baseline_id,
            ),
        )
        cur.execute("DELETE FROM meter_baseline_slots WHERE baseline_id = %s", (baseline_id,))
        _insert_slots(cur, baseline_id, baseline)
        return "updated"


def _insert_slots(cur: psycopg.Cursor, baseline_id, baseline: Baseline) -> None:
    with cur.copy(
        "COPY meter_baseline_slots (baseline_id, day_type, slot_minute, sample_count, median_kwh, p10_kwh, p90_kwh) "
        "FROM STDIN"
    ) as copy:
        for slot in baseline.slots:
            copy.write_row(
                (baseline_id, slot.day_type, slot.slot_minute, slot.sample_count,
                 slot.median_kwh, slot.p10_kwh, slot.p90_kwh)
            )


def find_baseline(
    conn: psycopg.Connection, meter: MeterRow, before: datetime, rule_version: int
) -> BaselineRef | None:
    """Latest baseline of the meter's current interval whose window ended by ``before``.

    A day is never compared with a baseline that contains its own readings.
    """
    with conn.cursor() as cur:
        cur.execute(
            "SELECT id::text, source_digest, interval_minutes FROM meter_baselines "
            "WHERE organization_id = %s AND meter_id = %s AND rule_version = %s "
            "AND interval_minutes = %s AND window_end <= %s ORDER BY window_end DESC LIMIT 1",
            (meter.organization_id, meter.id, rule_version, meter.interval_minutes, before),
        )
        row = cur.fetchone()
        if row is None:
            return None
        baseline_id, digest, interval = row
        cur.execute(
            "SELECT day_type, slot_minute, median_kwh, p90_kwh FROM meter_baseline_slots "
            "WHERE baseline_id = %s AND median_kwh IS NOT NULL",
            (baseline_id,),
        )
        slots = {(r[0], r[1]): SlotStats(Decimal(r[2]), Decimal(r[3])) for r in cur.fetchall()}
    return BaselineRef(id=baseline_id, source_digest=digest.strip(), interval_minutes=interval, slots=slots)


def save_evaluation(
    conn: psycopg.Connection, organization_id: str, evaluation: Evaluation, now: datetime
) -> SaveResult:
    """Store an evaluation, its anomalies and their alerts.

    Runs in one transaction; the unique ``(meter_id, local_date,
    rule_version)`` index decides between concurrent workers. On a changed
    day, anomalies found again unchanged are kept as they are, the others are
    marked superseded (never deleted) and new ones are inserted. Every new
    anomaly raises an open alert; the open or acknowledged alert of a
    superseded anomaly is resolved as ``superseded`` (with an ``alert_events``
    row and the next version) and linked from the alert of an overlapping
    replacement (see ``alerts.py``). Alerts an operator already resolved are
    left alone.
    """
    with conn.transaction(), conn.cursor() as cur:
        cur.execute(
            "INSERT INTO anomaly_evaluations (id, organization_id, meter_id, local_date, rule_version, baseline_id, "
            "time_zone, day_start, day_end, expected_readings, compared_readings, unknown_readings, "
            "excluded_readings, anomaly_count, source_digest, evaluated_at, created_at, updated_at) "
            "VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s) "
            "ON CONFLICT (meter_id, local_date, rule_version) DO NOTHING RETURNING id",
            (
                uuid7(), organization_id, evaluation.meter_id, evaluation.local_date, evaluation.rule_version,
                evaluation.baseline_id, evaluation.time_zone, evaluation.day_start, evaluation.day_end,
                evaluation.expected_readings, evaluation.compared_readings, evaluation.unknown_readings,
                evaluation.excluded_readings, len(evaluation.anomalies), evaluation.source_digest, now, now, now,
            ),
        )
        row = cur.fetchone()
        if row is not None:
            for anomaly in evaluation.anomalies:
                anomaly_id = _insert_anomaly(cur, organization_id, row[0], evaluation, anomaly, now)
                _insert_alert(cur, organization_id, evaluation.meter_id, anomaly_id, None, now)
            count = len(evaluation.anomalies)
            return SaveResult("created", raised=count, alerts_raised=count)

        cur.execute(
            "SELECT id, source_digest FROM anomaly_evaluations "
            "WHERE organization_id = %s AND meter_id = %s AND local_date = %s AND rule_version = %s FOR UPDATE",
            (organization_id, evaluation.meter_id, evaluation.local_date, evaluation.rule_version),
        )
        evaluation_id, digest = cur.fetchone()
        if digest == evaluation.source_digest:
            return SaveResult("unchanged")

        cur.execute(
            "SELECT id, kind, severity, starts_at, ends_at, reading_count, observed_kwh, expected_kwh, upper_kwh "
            "FROM meter_anomalies WHERE organization_id = %s AND meter_id = %s AND evaluation_id = %s "
            "AND superseded_at IS NULL FOR UPDATE",
            (organization_id, evaluation.meter_id, evaluation_id),
        )
        current = {
            _anomaly_key(Anomaly(r[1], r[2], r[3], r[4], r[5], Decimal(r[6]), Decimal(r[7]), Decimal(r[8]))): r[0]
            for r in cur.fetchall()
        }
        wanted = {_anomaly_key(a): a for a in evaluation.anomalies}
        stale = [anomaly_id for key, anomaly_id in current.items() if key not in wanted]
        fresh = [a for key, a in wanted.items() if key not in current]
        resolved: list[alerts.Period] = []
        if stale:
            # Before the inserts: a replacement may start at the same instant.
            cur.execute(
                "UPDATE meter_anomalies SET superseded_at = %s, updated_at = %s WHERE id = ANY(%s)",
                (now, now, stale),
            )
            # Open and acknowledged alerts alike; an operator's resolution stays.
            # The version bump makes an operator change from an older read fail.
            # resolved_at never precedes the raise or an acknowledgment that
            # landed after this run took ``now``.
            cur.execute(
                "UPDATE alerts AS a SET status = %s, resolution = %s, "
                "resolved_at = GREATEST(%s, a.raised_at, COALESCE(a.acknowledged_at, a.raised_at)), "
                "version = a.version + 1, updated_at = %s "
                "FROM meter_anomalies AS m WHERE m.id = a.anomaly_id AND a.organization_id = %s "
                "AND a.meter_id = %s AND a.anomaly_id = ANY(%s) AND a.status = ANY(%s) "
                "RETURNING a.id, m.starts_at, m.ends_at, a.version, a.resolved_at",
                (alerts.RESOLVED, alerts.SUPERSEDED, now, now, organization_id, evaluation.meter_id, stale,
                 list(alerts.UNRESOLVED)),
            )
            rows = cur.fetchall()
            resolved = [alerts.Period(r[0], r[1], r[2]) for r in rows]
            for alert_id, _, _, version, resolved_at in rows:
                cur.execute(
                    "INSERT INTO alert_events (id, organization_id, meter_id, alert_id, version, type, resolution, "
                    "actor_user_id, note, occurred_at) VALUES (%s, %s, %s, %s, %s, %s, NULL, NULL, NULL, %s)",
                    (uuid7(), organization_id, evaluation.meter_id, alert_id, version, alerts.SUPERSEDED,
                     resolved_at),
                )
        inserted = [
            alerts.Period(_insert_anomaly(cur, organization_id, evaluation_id, evaluation, a, now), a.starts_at,
                          a.ends_at)
            for a in fresh
        ]
        replaces = alerts.match_replacements(resolved, inserted)
        for anomaly in inserted:
            _insert_alert(cur, organization_id, evaluation.meter_id, anomaly.id, replaces.get(anomaly.id), now)
        cur.execute(
            "UPDATE anomaly_evaluations SET baseline_id = %s, time_zone = %s, day_start = %s, day_end = %s, "
            "expected_readings = %s, compared_readings = %s, unknown_readings = %s, excluded_readings = %s, "
            "anomaly_count = %s, source_digest = %s, evaluated_at = %s, updated_at = %s WHERE id = %s",
            (
                evaluation.baseline_id, evaluation.time_zone, evaluation.day_start, evaluation.day_end,
                evaluation.expected_readings, evaluation.compared_readings, evaluation.unknown_readings,
                evaluation.excluded_readings, len(evaluation.anomalies), evaluation.source_digest, now, now,
                evaluation_id,
            ),
        )
        return SaveResult(
            "updated", raised=len(fresh), superseded=len(stale), alerts_raised=len(inserted),
            alerts_resolved=len(resolved), alerts_replacing=len(replaces),
        )


def _anomaly_key(a: Anomaly) -> tuple:
    return (
        a.kind, a.severity, a.starts_at, a.ends_at, a.reading_count,
        a.observed_kwh.normalize(), a.expected_kwh.normalize(), a.upper_kwh.normalize(),
    )


def _insert_anomaly(cur: psycopg.Cursor, organization_id: str, evaluation_id, evaluation: Evaluation,
                    anomaly: Anomaly, now: datetime) -> uuid.UUID:
    anomaly_id = uuid7()
    cur.execute(
        "INSERT INTO meter_anomalies (id, organization_id, meter_id, evaluation_id, kind, severity, rule_version, "
        "local_date, starts_at, ends_at, reading_count, observed_kwh, expected_kwh, upper_kwh, detected_at, "
        "superseded_at, created_at, updated_at) "
        "VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, NULL, %s, %s)",
        (
            anomaly_id, organization_id, evaluation.meter_id, evaluation_id, anomaly.kind, anomaly.severity,
            evaluation.rule_version, evaluation.local_date, anomaly.starts_at, anomaly.ends_at,
            anomaly.reading_count, anomaly.observed_kwh, anomaly.expected_kwh, anomaly.upper_kwh, now, now, now,
        ),
    )
    return anomaly_id


def _insert_alert(cur: psycopg.Cursor, organization_id: str, meter_id: str, anomaly_id, replaces_alert_id,
                  now: datetime) -> None:
    cur.execute(
        "INSERT INTO alerts (id, organization_id, meter_id, anomaly_id, status, resolution, raised_at, resolved_at, "
        "replaces_alert_id, version, created_at, updated_at) "
        "VALUES (%s, %s, %s, %s, %s, NULL, %s, NULL, %s, 1, %s, %s)",
        (uuid7(), organization_id, meter_id, anomaly_id, alerts.OPEN, now, replaces_alert_id, now, now),
    )
