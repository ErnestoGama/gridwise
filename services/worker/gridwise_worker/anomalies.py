"""Deterministic anomaly rules, version 1.

One evaluation covers one meter and one local day of its building. Each
stored reading of that day is compared with the slot of the meter's baseline
for the same local day type and slot start (see ``baselines.py``).

Rules:

* A reading is **high** when it is at least 1.25 × the slot's p90 *and* at
  least 1 kW above the slot's median on average over its interval
  (``(energy − median) × 60 ≥ interval_minutes``). The absolute floor stops
  meters that idle near zero from firing on a few watt-hours.
* An **anomaly** is a run of at least 2 consecutive high readings covering at
  least 30 minutes. Consecutive means the next reading starts exactly one
  interval later: a missing reading ends the run, it is never assumed.
* A reading whose slot has no statistics (too few baseline samples) is
  **unknown**: counted, never treated as normal or high, and it ends a run.
  Readings flagged as spikes are left out and also end a run.
* **Kind:** ``overnight_load`` when the run starts between 00:00 and 05:00 on
  the building's wall clock, ``high_consumption`` otherwise. Runs are cut at
  local midnight, so a run from 23:00 to 01:00 is two anomalies.
* **Severity** compares the run's energy with the sum of the slot medians:
  ``high`` from 3×, ``medium`` from 2×, ``low`` below. All arithmetic is exact
  ``Decimal``; ratios are compared by multiplication, never division.
* The source digest covers the rules, meter settings, local day, the baseline
  and its digest, and every reading and spike flag of the day, so an
  unchanged day evaluates to the same digest.

An anomaly says a meter drew more than usual for that time; it does not
prove an equipment fault. This module does no I/O.
"""

from __future__ import annotations

import hashlib
from dataclasses import dataclass
from datetime import date, datetime, time, timedelta, timezone
from decimal import Decimal
from typing import Iterable, Mapping
from zoneinfo import ZoneInfo

from .baselines import INTERVAL_MINUTES, Reading, day_type

RULE_VERSION = 1
HIGH_P90_FACTOR = Decimal("1.25")
MIN_EXCESS_KW = 1
MIN_READINGS = 2
MIN_DURATION_MINUTES = 30
NIGHT_END_MINUTE = 5 * 60
MEDIUM_FACTOR = 2
HIGH_FACTOR = 3
MAX_DAYS = 31

KINDS = ("overnight_load", "high_consumption")
SEVERITIES = ("low", "medium", "high")


class AnomalyInputError(ValueError):
    """The day or meter settings cannot be evaluated."""


@dataclass(frozen=True)
class SlotStats:
    median_kwh: Decimal
    p90_kwh: Decimal


@dataclass(frozen=True)
class BaselineRef:
    """The stored baseline a day is compared with.

    ``slots`` maps ``(day_type, slot_minute)`` to the statistics; slots
    without statistics are simply absent.
    """

    id: str
    source_digest: str
    interval_minutes: int
    slots: Mapping[tuple[str, int], SlotStats]


@dataclass(frozen=True)
class Anomaly:
    kind: str
    severity: str
    starts_at: datetime
    ends_at: datetime
    reading_count: int
    observed_kwh: Decimal
    expected_kwh: Decimal
    upper_kwh: Decimal

    @property
    def excess_kwh(self) -> Decimal:
        return self.observed_kwh - self.expected_kwh


@dataclass(frozen=True)
class Evaluation:
    meter_id: str
    time_zone: str
    interval_minutes: int
    local_date: date
    day_start: datetime
    day_end: datetime
    rule_version: int
    baseline_id: str
    expected_readings: int
    compared_readings: int
    unknown_readings: int
    excluded_readings: int
    source_digest: str
    anomalies: tuple[Anomaly, ...]


def local_day(local_date: date, time_zone: str) -> tuple[datetime, datetime]:
    """Return the UTC instants ``[start, end)`` of a local date.

    A day can last 23, 24 or 25 hours. Where clocks skip midnight, the day
    starts at the first instant that carries its date (``fold=0`` gives the
    pre-transition offset, which lands exactly on the transition).
    """
    zone = ZoneInfo(time_zone)
    start = datetime.combine(local_date, time(0), zone).astimezone(timezone.utc)
    end = datetime.combine(local_date + timedelta(days=1), time(0), zone).astimezone(timezone.utc)
    return start, end


def is_high(energy_kwh: Decimal, stats: SlotStats, interval_minutes: int) -> bool:
    return (
        energy_kwh >= stats.p90_kwh * HIGH_P90_FACTOR
        and (energy_kwh - stats.median_kwh) * 60 >= MIN_EXCESS_KW * interval_minutes
    )


def severity(observed_kwh: Decimal, expected_kwh: Decimal) -> str:
    if observed_kwh >= expected_kwh * HIGH_FACTOR:
        return "high"
    if observed_kwh >= expected_kwh * MEDIUM_FACTOR:
        return "medium"
    return "low"


def evaluate_day(
    *,
    meter_id: str,
    time_zone: str,
    interval_minutes: int,
    local_date: date,
    baseline: BaselineRef,
    readings: Iterable[Reading],
    spike_starts: Iterable[datetime] = (),
) -> Evaluation:
    """Compare one local day of a meter with its baseline.

    Readings outside the local day are ignored, so callers may pass a
    superset. Duplicate starts count once (the first wins).
    """
    if interval_minutes not in INTERVAL_MINUTES:
        raise AnomalyInputError(f"unsupported interval: {interval_minutes} minutes")
    if baseline.interval_minutes != interval_minutes:
        raise AnomalyInputError("baseline was computed for another interval")
    zone = ZoneInfo(time_zone)
    day_start, day_end = local_day(local_date, time_zone)
    expected = int((day_end - day_start).total_seconds() // 60) // interval_minutes
    kind_of_day = day_type(datetime.combine(local_date, time(12)))
    step = timedelta(minutes=interval_minutes)

    spikes = {s.astimezone(timezone.utc) for s in spike_starts}
    seen: set[datetime] = set()
    used: list[Reading] = []
    compared = unknown = excluded = 0
    anomalies: list[Anomaly] = []
    run: list[tuple[datetime, Decimal, SlotStats, int]] = []

    def close() -> None:
        if len(run) >= MIN_READINGS and len(run) * interval_minutes >= MIN_DURATION_MINUTES:
            anomalies.append(_anomaly(run, step))
        run.clear()

    for reading in sorted(readings, key=lambda r: r.start):
        start = reading.start.astimezone(timezone.utc)
        if not day_start <= start < day_end or start in seen:
            continue
        seen.add(start)
        used.append(reading)
        if start in spikes:
            excluded += 1
            close()
            continue
        local = start.astimezone(zone)
        minute = local.hour * 60 + local.minute
        minute -= minute % interval_minutes
        stats = baseline.slots.get((kind_of_day, minute))
        if stats is None:
            unknown += 1
            close()
            continue
        compared += 1
        if not is_high(reading.energy_kwh, stats, interval_minutes):
            close()
            continue
        if run and run[-1][0] + step != start:
            close()
        run.append((start, reading.energy_kwh, stats, minute))
    close()

    digest = source_digest(
        meter_id=meter_id,
        time_zone=time_zone,
        interval_minutes=interval_minutes,
        local_date=local_date,
        baseline=baseline,
        readings=used,
        spikes=sorted(s for s in spikes if day_start <= s < day_end),
    )
    return Evaluation(
        meter_id=meter_id,
        time_zone=time_zone,
        interval_minutes=interval_minutes,
        local_date=local_date,
        day_start=day_start,
        day_end=day_end,
        rule_version=RULE_VERSION,
        baseline_id=baseline.id,
        expected_readings=expected,
        compared_readings=compared,
        unknown_readings=unknown,
        excluded_readings=excluded,
        source_digest=digest,
        anomalies=tuple(anomalies),
    )


def _anomaly(run: list[tuple[datetime, Decimal, SlotStats, int]], step: timedelta) -> Anomaly:
    observed = sum((energy for _, energy, _, _ in run), Decimal(0))
    expected = sum((stats.median_kwh for _, _, stats, _ in run), Decimal(0))
    upper = sum((stats.p90_kwh for _, _, stats, _ in run), Decimal(0))
    first_minute = run[0][3]
    return Anomaly(
        kind="overnight_load" if first_minute < NIGHT_END_MINUTE else "high_consumption",
        severity=severity(observed, expected),
        starts_at=run[0][0],
        ends_at=run[-1][0] + step,
        reading_count=len(run),
        observed_kwh=observed,
        expected_kwh=expected,
        upper_kwh=upper,
    )


def source_digest(
    *,
    meter_id: str,
    time_zone: str,
    interval_minutes: int,
    local_date: date,
    baseline: BaselineRef,
    readings: Iterable[Reading],
    spikes: Iterable[datetime],
) -> str:
    h = hashlib.sha256()
    header = (
        f"gridwise-anomalies\nrules={RULE_VERSION}\nmeter={meter_id.lower()}\n"
        f"tz={time_zone}\ninterval={interval_minutes}\ndate={local_date.isoformat()}\n"
        f"baseline={baseline.id.lower()}:{baseline.source_digest}\n"
    )
    h.update(header.encode())
    for reading in readings:
        h.update(f"r {_iso(reading.start)} {_kwh(reading.energy_kwh)}\n".encode())
    for spike in spikes:
        h.update(f"s {_iso(spike)}\n".encode())
    return h.hexdigest()


def _iso(value: datetime) -> str:
    return value.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _kwh(value: Decimal) -> str:
    return f"{value.quantize(Decimal('0.001')):f}"
