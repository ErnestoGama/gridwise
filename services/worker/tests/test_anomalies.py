"""Anomaly rules v1 (AC-05.10 to AC-05.16)."""

from __future__ import annotations

import unittest
from dataclasses import replace
from datetime import date, datetime, timedelta, timezone
from decimal import Decimal

from gridwise_worker.anomalies import (
    AnomalyInputError,
    BaselineRef,
    SlotStats,
    evaluate_day,
    is_high,
    local_day,
    severity,
)
from gridwise_worker.baselines import Reading

UTC = timezone.utc
METER = "0193a1b2-0000-7000-8000-000000000002"
WEDNESDAY = date(2026, 7, 1)
SATURDAY = date(2026, 7, 4)


def utc(*args: int) -> datetime:
    return datetime(*args, tzinfo=UTC)


def d(value: str) -> Decimal:
    return Decimal(value)


def flat_baseline(interval=60, median="2", p90="2.4", weekend=None, missing=(), digest="a" * 64):
    slots = {}
    for kind in ("weekday", "weekend"):
        for minute in range(0, 1440, interval):
            if (kind, minute) in missing:
                continue
            m, p = (weekend if kind == "weekend" and weekend else (median, p90))
            slots[(kind, minute)] = SlotStats(d(m), d(p))
    return BaselineRef(id="0193a1b2-0000-7000-8000-0000000000b1", source_digest=digest,
                       interval_minutes=interval, slots=slots)


def day_readings(local_date, values, *, interval=60, default="2.000"):
    """Readings for a UTC day: ``values`` maps the minute of the day to kWh; others get ``default``."""
    start = datetime(local_date.year, local_date.month, local_date.day, tzinfo=UTC)
    out = []
    for i in range(1440 // interval):
        minute = i * interval
        value = values.get(minute, default)
        if value is not None:
            out.append(Reading(start + timedelta(minutes=minute), d(value)))
    return out


def evaluate(readings, *, local_date=WEDNESDAY, tz="UTC", interval=60, baseline=None, spikes=()):
    return evaluate_day(
        meter_id=METER, time_zone=tz, interval_minutes=interval, local_date=local_date,
        baseline=baseline or flat_baseline(interval), readings=readings, spike_starts=spikes,
    )


class HighReadingTests(unittest.TestCase):
    def test_both_limits_are_inclusive(self):
        stats = SlotStats(d("2"), d("2.4"))
        self.assertTrue(is_high(d("3.000"), stats, 60))   # 1.25 × p90 = 3.0 and exactly 1 kW above
        self.assertFalse(is_high(d("2.999"), stats, 60))

    def test_absolute_floor_keeps_idle_meters_quiet(self):
        stats = SlotStats(d("0.1"), d("0.2"))
        self.assertFalse(is_high(d("0.300"), stats, 60))  # 1.5 × p90, but only 0.2 kW above the median
        self.assertTrue(is_high(d("1.100"), stats, 60))

    def test_floor_scales_with_the_interval(self):
        stats = SlotStats(d("0.5"), d("0.6"))
        self.assertTrue(is_high(d("0.750"), stats, 15))   # 0.25 kWh in 15 minutes = 1 kW
        self.assertFalse(is_high(d("0.749"), stats, 15))

    def test_severity_bands(self):
        self.assertEqual(severity(d("6"), d("2")), "high")
        self.assertEqual(severity(d("5.999"), d("2")), "medium")
        self.assertEqual(severity(d("4"), d("2")), "medium")
        self.assertEqual(severity(d("3.999"), d("2")), "low")
        self.assertEqual(severity(d("1"), d("0")), "high")


class EvaluateDayTests(unittest.TestCase):
    def test_overnight_run_becomes_one_overnight_load(self):
        result = evaluate(day_readings(WEDNESDAY, {60: "8.000", 120: "8.000", 180: "8.000"}))
        (a,) = result.anomalies
        self.assertEqual(a.kind, "overnight_load")
        self.assertEqual((a.starts_at, a.ends_at), (utc(2026, 7, 1, 1), utc(2026, 7, 1, 4)))
        self.assertEqual((a.reading_count, a.observed_kwh, a.expected_kwh, a.upper_kwh),
                         (3, d("24.000"), d("6"), d("7.2")))
        self.assertEqual(a.severity, "high")
        self.assertEqual(a.excess_kwh, d("18.000"))
        self.assertEqual((result.expected_readings, result.compared_readings, result.unknown_readings), (24, 24, 0))

    def test_daytime_run_is_high_consumption(self):
        result = evaluate(day_readings(WEDNESDAY, {600: "4.500", 660: "4.500"}))
        (a,) = result.anomalies
        self.assertEqual((a.kind, a.severity), ("high_consumption", "medium"))

    def test_run_starting_at_night_keeps_the_overnight_kind_after_05_00(self):
        result = evaluate(day_readings(WEDNESDAY, {240: "8.000", 300: "8.000", 360: "8.000"}))
        (a,) = result.anomalies
        self.assertEqual((a.kind, a.reading_count), ("overnight_load", 3))

    def test_a_single_high_reading_is_not_an_anomaly(self):
        self.assertEqual(evaluate(day_readings(WEDNESDAY, {120: "50.000"})).anomalies, ())

    def test_missing_reading_ends_the_run(self):
        result = evaluate(day_readings(WEDNESDAY, {60: "8.000", 120: "8.000", 180: None, 240: "8.000"}))
        (a,) = result.anomalies
        self.assertEqual((a.starts_at, a.ends_at, a.reading_count), (utc(2026, 7, 1, 1), utc(2026, 7, 1, 3), 2))

    def test_unknown_slot_is_counted_and_ends_the_run(self):
        baseline = flat_baseline(missing={("weekday", 180)})
        result = evaluate(day_readings(WEDNESDAY, {60: "8.000", 120: "8.000", 180: "8.000", 240: "8.000"}),
                          baseline=baseline)
        self.assertEqual(result.unknown_readings, 1)
        self.assertEqual(result.compared_readings, 23)
        self.assertEqual([(a.starts_at.hour, a.reading_count) for a in result.anomalies], [(1, 2)])

    def test_spike_flagged_readings_are_excluded_and_end_the_run(self):
        readings = day_readings(WEDNESDAY, {60: "8.000", 120: "8.000", 180: "8.000"})
        result = evaluate(readings, spikes=[utc(2026, 7, 1, 2)])
        self.assertEqual(result.excluded_readings, 1)
        self.assertEqual(result.anomalies, ())

    def test_short_intervals_need_thirty_minutes(self):
        five = {m: "1.000" for m in range(60, 85, 5)}  # five readings, 25 minutes
        self.assertEqual(evaluate(day_readings(WEDNESDAY, five, interval=5, default="0.100"),
                                  interval=5, baseline=flat_baseline(5, "0.1", "0.2")).anomalies, ())
        six = {m: "1.000" for m in range(60, 90, 5)}
        (a,) = evaluate(day_readings(WEDNESDAY, six, interval=5, default="0.100"),
                        interval=5, baseline=flat_baseline(5, "0.1", "0.2")).anomalies
        self.assertEqual((a.reading_count, a.ends_at - a.starts_at), (6, timedelta(minutes=30)))

    def test_weekend_days_use_weekend_slots(self):
        baseline = flat_baseline(weekend=("6", "8"))
        readings = day_readings(SATURDAY, {60: "8.000", 120: "8.000"})
        self.assertEqual(evaluate(readings, local_date=SATURDAY, baseline=baseline).anomalies, ())
        weekday = day_readings(WEDNESDAY, {60: "8.000", 120: "8.000"})
        self.assertEqual(len(evaluate(weekday, baseline=baseline).anomalies), 1)

    def test_zero_median_with_load_is_high(self):
        (a,) = evaluate(day_readings(WEDNESDAY, {60: "2.000", 120: "2.000"}, default="0.000"),
                        baseline=flat_baseline(median="0", p90="0")).anomalies
        self.assertEqual((a.expected_kwh, a.severity), (d("0"), "high"))

    def test_interval_must_match_the_baseline(self):
        with self.assertRaises(AnomalyInputError):
            evaluate(day_readings(WEDNESDAY, {}), interval=15, baseline=flat_baseline(60))
        with self.assertRaises(AnomalyInputError):
            evaluate(day_readings(WEDNESDAY, {}, interval=7), interval=7, baseline=flat_baseline(60))


class LocalDayTests(unittest.TestCase):
    def test_local_days_last_23_24_or_25_hours(self):
        spring = local_day(date(2026, 3, 29), "Europe/Madrid")
        autumn = local_day(date(2026, 10, 25), "Europe/Madrid")
        summer = local_day(date(2026, 7, 1), "Europe/Madrid")
        self.assertEqual(spring, (utc(2026, 3, 28, 23), utc(2026, 3, 29, 22)))
        self.assertEqual(autumn, (utc(2026, 10, 24, 22), utc(2026, 10, 25, 23)))
        self.assertEqual(summer[1] - summer[0], timedelta(hours=24))

    def test_day_that_skips_midnight_starts_at_the_change(self):
        # Santiago moves clocks from 00:00 to 01:00 on 6 September 2026.
        start, end = local_day(date(2026, 9, 6), "America/Santiago")
        self.assertEqual(start, utc(2026, 9, 6, 4))
        self.assertEqual(end - start, timedelta(hours=23))

    def test_autumn_day_expects_25_readings_and_compares_the_repeated_hour_twice(self):
        start, _ = local_day(date(2026, 10, 25), "Europe/Madrid")
        readings = [Reading(start + timedelta(hours=h), d("2.000")) for h in range(25)]
        # 02:00 local happens twice (00:00 and 01:00 UTC): both high, consecutive in UTC.
        readings[2] = Reading(readings[2].start, d("8.000"))
        readings[3] = Reading(readings[3].start, d("8.000"))
        result = evaluate(readings, local_date=date(2026, 10, 25), tz="Europe/Madrid")
        self.assertEqual((result.expected_readings, result.compared_readings), (25, 25))
        (a,) = result.anomalies
        self.assertEqual((a.starts_at, a.ends_at, a.kind), (utc(2026, 10, 25, 0), utc(2026, 10, 25, 2), "overnight_load"))

    def test_runs_are_cut_at_local_midnight(self):
        tz = "Europe/Madrid"  # UTC+2 in July: local 22:00 on 30 June = 20:00 UTC
        readings = [Reading(utc(2026, 6, 30, 20) + timedelta(hours=h), d("8.000")) for h in range(4)]
        before = evaluate(readings, local_date=date(2026, 6, 30), tz=tz)
        after = evaluate(readings, local_date=WEDNESDAY, tz=tz)
        self.assertEqual([(a.kind, a.reading_count) for a in before.anomalies], [("high_consumption", 2)])
        self.assertEqual([(a.kind, a.reading_count) for a in after.anomalies], [("overnight_load", 2)])
        self.assertEqual(after.anomalies[0].starts_at, utc(2026, 6, 30, 22))


class DigestTests(unittest.TestCase):
    def test_digest_ignores_order_duplicates_and_trailing_zeros(self):
        readings = day_readings(WEDNESDAY, {60: "8.000"})
        base = evaluate(readings).source_digest
        shuffled = list(reversed(readings)) + [readings[0]]
        self.assertEqual(evaluate(shuffled).source_digest, base)
        trimmed = [Reading(r.start, r.energy_kwh.normalize()) for r in readings]
        self.assertEqual(evaluate(trimmed).source_digest, base)

    def test_digest_changes_with_readings_flags_and_baseline(self):
        readings = day_readings(WEDNESDAY, {60: "8.000"})
        base = evaluate(readings).source_digest
        self.assertNotEqual(evaluate(readings[:-1]).source_digest, base)
        self.assertNotEqual(evaluate(readings, spikes=[utc(2026, 7, 1, 1)]).source_digest, base)
        self.assertNotEqual(evaluate(readings, baseline=replace(flat_baseline(), source_digest="b" * 64)).source_digest, base)
        # A spike flag on another day does not belong to this day.
        self.assertEqual(evaluate(readings, spikes=[utc(2026, 7, 2, 1)]).source_digest, base)


if __name__ == "__main__":
    unittest.main()
