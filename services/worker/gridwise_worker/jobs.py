"""Worker jobs: baselines per meter, then anomaly evaluations per meter and local day."""

from __future__ import annotations

import logging
from collections import Counter
from dataclasses import dataclass, field
from datetime import date, datetime, timedelta, timezone
from zoneinfo import ZoneInfoNotFoundError

import psycopg

from . import repository
from .anomalies import MAX_DAYS, AnomalyInputError, evaluate_day, local_day
from .anomalies import RULE_VERSION as ANOMALY_RULE_VERSION
from .baselines import RULE_VERSION, compute_baseline, window_for

log = logging.getLogger("gridwise_worker.baselines")
anomaly_log = logging.getLogger("gridwise_worker.anomalies")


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


@dataclass
class AnomalyRunResult:
    first_date: date
    last_date: date
    rule_version: int = ANOMALY_RULE_VERSION
    meters: int = 0
    outcomes: Counter = field(default_factory=Counter)

    def as_dict(self) -> dict:
        return {
            "job": "anomalies",
            "ruleVersion": self.rule_version,
            "firstDate": self.first_date.isoformat(),
            "lastDate": self.last_date.isoformat(),
            "meters": self.meters,
            "created": self.outcomes["created"],
            "updated": self.outcomes["updated"],
            "unchanged": self.outcomes["unchanged"],
            "anomaliesRaised": self.outcomes["raised"],
            "anomaliesSuperseded": self.outcomes["superseded"],
            "alertsRaised": self.outcomes["alerts_raised"],
            "alertsResolved": self.outcomes["alerts_resolved"],
            "skippedNoBaseline": self.outcomes["skipped_no_baseline"],
            "skippedNoReadings": self.outcomes["skipped_no_readings"],
            "skippedUnknownTimeZone": self.outcomes["skipped_unknown_time_zone"],
        }


def anomaly_dates(first: date, days: int) -> list[date]:
    if not 1 <= days <= MAX_DAYS:
        raise AnomalyInputError(f"days must be between 1 and {MAX_DAYS}")
    return [first + timedelta(days=i) for i in range(days)]


def run_anomalies(
    conn: psycopg.Connection,
    *,
    first_date: date,
    days: int = 1,
    organization_id: str | None = None,
    now: datetime | None = None,
) -> AnomalyRunResult:
    """Evaluate ``days`` local dates from ``first_date`` for every meter in scope.

    Dates are read on each building's wall clock, so one date covers
    different UTC instants in different buildings.
    """
    dates = anomaly_dates(first_date, days)
    result = AnomalyRunResult(first_date=dates[0], last_date=dates[-1])
    meters = repository.list_meters(conn, organization_id)
    conn.commit()
    result.meters = len(meters)

    for meter in meters:
        for local_date in dates:
            try:
                day_start, day_end = local_day(local_date, meter.time_zone)
            except ZoneInfoNotFoundError:
                anomaly_log.warning("meter %s skipped: time zone not known to this worker", meter.id)
                result.outcomes["skipped_unknown_time_zone"] += 1
                break
            baseline = repository.find_baseline(conn, meter, day_start, RULE_VERSION)
            if baseline is None:
                conn.commit()
                result.outcomes["skipped_no_baseline"] += 1
                continue
            readings = repository.load_readings(conn, meter, day_start, day_end)
            spikes = repository.load_spike_starts(conn, meter, day_start, day_end)
            conn.commit()
            if not readings:
                result.outcomes["skipped_no_readings"] += 1
                continue
            evaluation = evaluate_day(
                meter_id=meter.id,
                time_zone=meter.time_zone,
                interval_minutes=meter.interval_minutes,
                local_date=local_date,
                baseline=baseline,
                readings=readings,
                spike_starts=spikes,
            )
            stamp = now or datetime.now(timezone.utc)
            saved = repository.save_evaluation(conn, meter.organization_id, evaluation, stamp)
            result.outcomes[saved.outcome] += 1
            result.outcomes["raised"] += saved.raised
            result.outcomes["superseded"] += saved.superseded
            result.outcomes["alerts_raised"] += saved.alerts_raised
            result.outcomes["alerts_resolved"] += saved.alerts_resolved
            anomaly_log.info(
                "meter %s %s %s: %d compared, %d unknown, %d excluded of %d expected; %d anomalies, %d raised, "
                "%d superseded; alerts %d raised (%d replacing), %d resolved",
                meter.id, local_date.isoformat(), saved.outcome, evaluation.compared_readings,
                evaluation.unknown_readings, evaluation.excluded_readings, evaluation.expected_readings,
                len(evaluation.anomalies), saved.raised, saved.superseded, saved.alerts_raised,
                saved.alerts_replacing, saved.alerts_resolved,
            )
    return result
