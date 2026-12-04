"""Meter baselines, rules version 1.

A baseline describes typical consumption of one meter over a trailing window:
for every local day type (weekday or weekend) and every slot start in the
building's local day, the median, 10th and 90th percentile of the stored
readings that started there.

Rules:

* Readings are placed on the building's wall clock (``zoneinfo``), so a
  reading at 07:00 local time lands in the 07:00 slot in winter and summer.
  On the day clocks go back, the repeated hour adds two samples to its slots;
  on the day clocks go forward the skipped hour adds none.
* Missing intervals add nothing: a slot without enough samples has a count
  and no statistics (unknown), it is never treated as zero.
* Readings flagged as spikes are left out and counted as excluded.
* Statistics are exact decimals: the median of an even count is the mean of
  the two middle values (at most four decimals); p10/p90 use nearest rank, so
  they are always stored readings.
* The source digest covers the rule version, the meter settings, the window
  and every reading used or excluded, so recomputing over unchanged data
  gives the same digest and writes nothing.

This module does no I/O.
"""

from __future__ import annotations

import hashlib
import math
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from decimal import Decimal
from typing import Iterable, Sequence
from zoneinfo import ZoneInfo

RULE_VERSION = 1
MIN_SAMPLES = 3
DAY_TYPES = ("weekday", "weekend")
INTERVAL_MINUTES = (5, 10, 15, 30, 60)
MIN_WINDOW_DAYS = 7
MAX_WINDOW_DAYS = 90
DEFAULT_WINDOW_DAYS = 28
MINUTES_PER_DAY = 1440

_FOUR_PLACES = Decimal("0.0001")


class BaselineInputError(ValueError):
    """The window or meter settings cannot produce a baseline."""


@dataclass(frozen=True)
class Reading:
    start: datetime  # UTC, aware
    energy_kwh: Decimal


@dataclass(frozen=True)
class Slot:
    day_type: str
    slot_minute: int
    sample_count: int
    median_kwh: Decimal | None
    p10_kwh: Decimal | None
    p90_kwh: Decimal | None


@dataclass(frozen=True)
class Baseline:
    meter_id: str
    time_zone: str
    interval_minutes: int
    window_start: datetime
    window_end: datetime
    rule_version: int
    expected_readings: int
    used_readings: int
    excluded_readings: int
    source_digest: str
    slots: tuple[Slot, ...]

    @property
    def slots_with_statistics(self) -> int:
        return sum(1 for s in self.slots if s.median_kwh is not None)


def window_for(as_of: datetime, window_days: int) -> tuple[datetime, datetime]:
    """Return the UTC window ``[as_of - window_days, as_of)``.

    ``as_of`` must be timezone-aware and on a whole UTC hour, so the window
    holds a whole number of intervals for every supported meter.
    """
    if as_of.tzinfo is None or as_of.utcoffset() is None:
        raise BaselineInputError("as_of must include a UTC offset")
    if not MIN_WINDOW_DAYS <= window_days <= MAX_WINDOW_DAYS:
        raise BaselineInputError(
            f"window_days must be between {MIN_WINDOW_DAYS} and {MAX_WINDOW_DAYS}"
        )
    end = as_of.astimezone(timezone.utc)
    if end.minute or end.second or end.microsecond:
        raise BaselineInputError("as_of must be on a whole UTC hour")
    return end - timedelta(days=window_days), end


def day_type(local: datetime) -> str:
    return "weekend" if local.weekday() >= 5 else "weekday"


def median(values: Sequence[Decimal]) -> Decimal:
    ordered = sorted(values)
    n = len(ordered)
    mid = n // 2
    if n % 2:
        return ordered[mid]
    # Two three-decimal values: the mean is exact with four decimals.
    return ((ordered[mid - 1] + ordered[mid]) / 2).quantize(_FOUR_PLACES)


def nearest_rank(values: Sequence[Decimal], percent: int) -> Decimal:
    """Nearest-rank percentile: the smallest value with at least ``percent``% at or below it."""
    ordered = sorted(values)
    rank = max(1, math.ceil(percent * len(ordered) / 100))
    return ordered[rank - 1]


def compute_baseline(
    *,
    meter_id: str,
    time_zone: str,
    interval_minutes: int,
    window_start: datetime,
    window_end: datetime,
    readings: Iterable[Reading],
    spike_starts: Iterable[datetime] = (),
) -> Baseline:
    """Compute a meter's baseline from the readings stored in the window.

    Readings outside ``[window_start, window_end)`` are ignored, so callers may
    pass a superset. Every slot of both day types is returned, with or
    without statistics.
    """
    if interval_minutes not in INTERVAL_MINUTES:
        raise BaselineInputError(f"unsupported interval: {interval_minutes} minutes")
    if window_end <= window_start:
        raise BaselineInputError("window_end must be after window_start")
    zone = ZoneInfo(time_zone)

    window_minutes = int((window_end - window_start).total_seconds() // 60)
    expected = window_minutes // interval_minutes
    if expected <= 0:
        raise BaselineInputError("window is shorter than one interval")

    spikes = {s.astimezone(timezone.utc) for s in spike_starts}
    samples: dict[tuple[str, int], list[Decimal]] = {}
    used: list[Reading] = []
    excluded: list[Reading] = []
    seen: set[datetime] = set()
    for reading in sorted(readings, key=lambda r: r.start):
        start = reading.start.astimezone(timezone.utc)
        if not window_start <= start < window_end or start in seen:
            continue
        seen.add(start)
        if start in spikes:
            excluded.append(reading)
            continue
        used.append(reading)
        local = start.astimezone(zone)
        minute = local.hour * 60 + local.minute
        # Zones with odd offsets (e.g. +05:45) shift the local start off the
        # interval grid; such readings belong to the slot they fall in.
        minute -= minute % interval_minutes
        samples.setdefault((day_type(local), minute), []).append(reading.energy_kwh)

    slots = []
    for kind in DAY_TYPES:
        for minute in range(0, MINUTES_PER_DAY, interval_minutes):
            values = samples.get((kind, minute), [])
            if len(values) >= MIN_SAMPLES:
                slots.append(
                    Slot(kind, minute, len(values), median(values),
                         nearest_rank(values, 10), nearest_rank(values, 90))
                )
            else:
                slots.append(Slot(kind, minute, len(values), None, None, None))

    digest = source_digest(
        meter_id=meter_id,
        time_zone=time_zone,
        interval_minutes=interval_minutes,
        window_start=window_start,
        window_end=window_end,
        used=used,
        excluded=excluded,
    )
    return Baseline(
        meter_id=meter_id,
        time_zone=time_zone,
        interval_minutes=interval_minutes,
        window_start=window_start,
        window_end=window_end,
        rule_version=RULE_VERSION,
        expected_readings=expected,
        used_readings=len(used),
        excluded_readings=len(excluded),
        source_digest=digest,
        slots=tuple(slots),
    )


def source_digest(
    *,
    meter_id: str,
    time_zone: str,
    interval_minutes: int,
    window_start: datetime,
    window_end: datetime,
    used: Sequence[Reading],
    excluded: Sequence[Reading],
) -> str:
    h = hashlib.sha256()
    header = (
        f"gridwise-baseline\nrules={RULE_VERSION}\nmeter={meter_id.lower()}\n"
        f"tz={time_zone}\ninterval={interval_minutes}\n"
        f"window={_iso(window_start)}/{_iso(window_end)}\n"
    )
    h.update(header.encode())
    for reading in used:
        h.update(f"u {_iso(reading.start)} {_kwh(reading.energy_kwh)}\n".encode())
    for reading in excluded:
        h.update(f"x {_iso(reading.start)} {_kwh(reading.energy_kwh)}\n".encode())
    return h.hexdigest()


def _iso(value: datetime) -> str:
    return value.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _kwh(value: Decimal) -> str:
    # 1.5 and 1.500 are the same reading; normalize before hashing.
    return f"{value.quantize(Decimal('0.001')):f}"
