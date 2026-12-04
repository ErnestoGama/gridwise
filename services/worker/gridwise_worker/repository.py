"""PostgreSQL access for baseline runs (psycopg 3).

The worker reads meters, readings and spike flags written by the API and
writes ``meter_baselines`` / ``meter_baseline_slots``. The schema belongs to
the API's EF Core migrations (``AddMeterBaselines``); this module never
creates or alters tables.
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

from .baselines import Baseline, Reading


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
