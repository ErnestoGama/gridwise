"""Baseline job: compute and store a baseline for every meter in scope."""

from __future__ import annotations

import logging
from collections import Counter
from dataclasses import dataclass, field
from datetime import datetime, timezone
from zoneinfo import ZoneInfoNotFoundError

import psycopg

from . import repository
from .baselines import RULE_VERSION, compute_baseline, window_for

log = logging.getLogger("gridwise_worker.baselines")


@dataclass
class BaselineRunResult:
    window_start: datetime
    window_end: datetime
    rule_version: int = RULE_VERSION
    meters: int = 0
    outcomes: Counter = field(default_factory=Counter)

    def as_dict(self) -> dict:
        return {
            "job": "baselines",
            "ruleVersion": self.rule_version,
            "windowStart": self.window_start.strftime("%Y-%m-%dT%H:%M:%SZ"),
            "windowEnd": self.window_end.strftime("%Y-%m-%dT%H:%M:%SZ"),
            "meters": self.meters,
            "created": self.outcomes["created"],
            "updated": self.outcomes["updated"],
            "unchanged": self.outcomes["unchanged"],
            "skippedNoReadings": self.outcomes["skipped_no_readings"],
            "skippedUnknownTimeZone": self.outcomes["skipped_unknown_time_zone"],
        }


def run_baselines(
    conn: psycopg.Connection,
    *,
    as_of: datetime,
    window_days: int,
    organization_id: str | None = None,
    now: datetime | None = None,
) -> BaselineRunResult:
    start, end = window_for(as_of, window_days)
    result = BaselineRunResult(window_start=start, window_end=end)
    meters = repository.list_meters(conn, organization_id)
    conn.commit()  # end the read transaction psycopg opened for the listing
    result.meters = len(meters)

    for meter in meters:
        readings = repository.load_readings(conn, meter, start, end)
        spikes = repository.load_spike_starts(conn, meter, start, end)
        conn.commit()
        if not readings:
            result.outcomes["skipped_no_readings"] += 1
            continue
        try:
            baseline = compute_baseline(
                meter_id=meter.id,
                time_zone=meter.time_zone,
                interval_minutes=meter.interval_minutes,
                window_start=start,
                window_end=end,
                readings=readings,
                spike_starts=spikes,
            )
        except ZoneInfoNotFoundError:
            # Only IDs, never building names, go to the log.
            log.warning("meter %s skipped: time zone not known to this worker", meter.id)
            result.outcomes["skipped_unknown_time_zone"] += 1
            continue
        stamp = now or datetime.now(timezone.utc)
        outcome = repository.save_baseline(conn, meter.organization_id, baseline, stamp)
        result.outcomes[outcome] += 1
        log.info(
            "meter %s baseline %s: %d used, %d excluded of %d expected, %d slots with statistics",
            meter.id, outcome, baseline.used_readings, baseline.excluded_readings,
            baseline.expected_readings, baseline.slots_with_statistics,
        )
    return result
