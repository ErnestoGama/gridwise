"""Baseline rules v1 (AC-05.1 to AC-05.6)."""

from __future__ import annotations

import unittest
from datetime import datetime, timedelta, timezone
from decimal import Decimal
from zoneinfo import ZoneInfo

from gridwise_worker.baselines import (
    MIN_SAMPLES,
    BaselineInputError,
    Reading,
    compute_baseline,
    median,
    nearest_rank,
    window_for,
)

UTC = timezone.utc
MADRID = ZoneInfo("Europe/Madrid")
METER = "0193a1b2-0000-7000-8000-000000000001"


def utc(*args: int) -> datetime:
    return datetime(*args, tzinfo=UTC)


def d(value: str) -> Decimal:
    return Decimal(value)


def baseline(readings, *, tz="UTC", interval=60, start=None, end=None, spikes=()):
    start = start or utc(2026, 6, 1)
    end = end or start + timedelta(days=28)
    return compute_baseline(
        meter_id=METER, time_zone=tz, interval_minutes=interval,
        window_start=start, window_end=end, readings=readings, spike_starts=spikes,
    )


def slot(result, day_type, minute):
    return next(s for s in result.slots if s.day_type == day_type and s.slot_minute == minute)


class WindowTests(unittest.TestCase):
    def test_window_ends_at_as_of_and_spans_whole_days(self):
        start, end = window_for(datetime(2026, 12, 1, 1, 0, tzinfo=timezone(timedelta(hours=1))), 28)
        self.assertEqual(end, utc(2026, 12, 1, 0, 0))
        self.assertEqual(start, utc(2026, 11, 3, 0, 0))

    def test_window_rejects_naive_off_hour_and_out_of_range_inputs(self):
        for as_of, days in [
            (datetime(2026, 12, 1), 28),
            (utc(2026, 12, 1, 0, 15), 28),
            (utc(2026, 12, 1), 6),
            (utc(2026, 12, 1), 91),
        ]:
            with self.subTest(as_of=as_of, days=days), self.assertRaises(BaselineInputError):
                window_for(as_of, days)


class StatisticsTests(unittest.TestCase):
    def test_median_of_odd_and_even_counts_is_exact(self):
        self.assertEqual(median([d("3.000"), d("1.000"), d("2.000")]), d("2.000"))
        self.assertEqual(median([d("1.001"), d("1.002")]), d("1.0015"))

    def test_nearest_rank_returns_stored_values(self):
        values = [d(str(v)) for v in range(1, 11)]  # 1..10
        self.assertEqual(nearest_rank(values, 10), d("1"))
        self.assertEqual(nearest_rank(values, 90), d("9"))
        self.assertEqual(nearest_rank([d("5")], 90), d("5"))


class BaselineTests(unittest.TestCase):
    def test_every_slot_of_both_day_types_is_returned(self):
        result = baseline([], interval=15)
        self.assertEqual(len(result.slots), 2 * 96)
        self.assertEqual(result.expected_readings, 28 * 96)
        self.assertTrue(all(s.sample_count == 0 and s.median_kwh is None for s in result.slots))

    def test_slots_split_weekdays_from_weekends(self):
        # 1 June 2026 is a Monday: four full weeks give 20 weekdays and 8 weekend days.
        readings = []
        for day in range(28):
            start = utc(2026, 6, 1) + timedelta(days=day, hours=9)
            weekend = start.weekday() >= 5
            readings.append(Reading(start, d("2.000") if weekend else d("10.000")))
        result = baseline(readings)
        weekday, weekend = slot(result, "weekday", 540), slot(result, "weekend", 540)
        self.assertEqual((weekday.sample_count, weekday.median_kwh), (20, d("10.000")))
        self.assertEqual((weekend.sample_count, weekend.median_kwh), (8, d("2.000")))
        self.assertEqual(result.used_readings, 28)

    def test_slots_follow_the_building_wall_clock_across_dst(self):
        # Madrid: 07:00 local is 06:00 UTC in winter and 05:00 UTC in summer (clocks change 29 March 2026).
        start, end = utc(2026, 3, 16), utc(2026, 4, 13)
        readings = []
        for day in range(28):
            local_seven = datetime(2026, 3, 16, 7) + timedelta(days=day)
            moment = local_seven.replace(tzinfo=MADRID).astimezone(UTC)
            readings.append(Reading(moment, d("4.000")))
        result = baseline(readings, tz="Europe/Madrid", start=start, end=end)
        seven = slot(result, "weekday", 420)
        self.assertEqual(seven.sample_count, 20)
        self.assertEqual(slot(result, "weekday", 360).sample_count, 0)
        self.assertEqual(slot(result, "weekday", 480).sample_count, 0)

    def test_repeated_hour_adds_two_samples_and_skipped_hour_none(self):
        # Madrid, 25 October 2026 (Sunday): 02:00-03:00 local happens twice.
        start, end = utc(2026, 10, 19), utc(2026, 10, 26, 23)
        hourly = [Reading(start + timedelta(hours=h), d("1.000")) for h in range(int((end - start).total_seconds() // 3600))]
        result = baseline(hourly, tz="Europe/Madrid", start=start, end=end)
        # Weekend 02:00: Saturday once + Sunday twice.
        self.assertEqual(slot(result, "weekend", 120).sample_count, 3)
        self.assertEqual(slot(result, "weekend", 60).sample_count, 2)

        # 29 March 2026 (Sunday): 02:00-03:00 local does not exist.
        start, end = utc(2026, 3, 27, 23), utc(2026, 3, 29, 22)
        hourly = [Reading(start + timedelta(hours=h), d("1.000")) for h in range(int((end - start).total_seconds() // 3600))]
        result = baseline(hourly, tz="Europe/Madrid", start=start, end=end)
        self.assertEqual(slot(result, "weekend", 120).sample_count, 1)  # Saturday only
        self.assertEqual(slot(result, "weekend", 180).sample_count, 2)

    def test_missing_readings_leave_slots_unknown_not_zero(self):
        readings = [Reading(utc(2026, 6, 1 + day, 9), d("5.000")) for day in range(MIN_SAMPLES - 1)]
        result = baseline(readings)
        nine = slot(result, "weekday", 540)
        self.assertEqual(nine.sample_count, MIN_SAMPLES - 1)
        self.assertIsNone(nine.median_kwh)
        self.assertIsNone(nine.p10_kwh)
        self.assertIsNone(nine.p90_kwh)
        self.assertEqual(result.slots_with_statistics, 0)

    def test_spike_flagged_readings_are_excluded_and_counted(self):
        readings = [Reading(utc(2026, 6, 1 + day, 9), d("5.000")) for day in range(4)]
        readings.append(Reading(utc(2026, 6, 5, 9), d("90.000")))
        result = baseline(readings, spikes=[utc(2026, 6, 5, 9)])
        nine = slot(result, "weekday", 540)
        self.assertEqual((nine.sample_count, nine.median_kwh, nine.p90_kwh), (4, d("5.000"), d("5.000")))
        self.assertEqual((result.used_readings, result.excluded_readings), (4, 1))

    def test_readings_outside_the_window_and_repeats_are_ignored(self):
        start = utc(2026, 6, 1)
        readings = [
            Reading(start - timedelta(hours=1), d("1.000")),
            Reading(start, d("1.000")),
            Reading(start, d("1.000")),
            Reading(start + timedelta(days=28), d("1.000")),
        ]
        self.assertEqual(baseline(readings).used_readings, 1)

    def test_percentiles_bracket_the_median(self):
        values = ["1.000", "2.000", "3.000", "4.000", "5.000", "6.000", "7.000", "8.000", "9.000", "10.000"]
        readings = [Reading(utc(2026, 6, 1) + timedelta(days=7 * (i // 5) + i % 5, hours=9), d(v)) for i, v in enumerate(values)]
        nine = slot(baseline(readings), "weekday", 540)
        self.assertEqual((nine.p10_kwh, nine.median_kwh, nine.p90_kwh), (d("1.000"), d("5.5000"), d("9.000")))

    def test_digest_is_stable_and_changes_with_the_data(self):
        readings = [Reading(utc(2026, 6, 1 + day, 9), d("5.000")) for day in range(5)]
        first = baseline(readings).source_digest
        self.assertRegex(first, r"^[0-9a-f]{64}$")
        self.assertEqual(baseline(list(reversed(readings))).source_digest, first)
        self.assertEqual(baseline([Reading(r.start, d("5")) for r in readings]).source_digest, first)
        self.assertNotEqual(baseline(readings[:-1]).source_digest, first)
        self.assertNotEqual(baseline(readings, spikes=[readings[0].start]).source_digest, first)
        self.assertNotEqual(baseline(readings, tz="Europe/Madrid").source_digest, first)

    def test_unsupported_interval_and_empty_window_are_rejected(self):
        with self.assertRaises(BaselineInputError):
            baseline([], interval=7)
        with self.assertRaises(BaselineInputError):
            baseline([], start=utc(2026, 6, 1), end=utc(2026, 6, 1))


if __name__ == "__main__":
    unittest.main()
