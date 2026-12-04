"""Pairing of new anomalies with alerts resolved in the same save (AC-05.23)."""

from __future__ import annotations

import unittest
from datetime import datetime, timedelta, timezone

from gridwise_worker.alerts import Period, match_replacements, overlaps

T = datetime(2026, 7, 1, 0, tzinfo=timezone.utc)


def p(id_, start_h, end_h):
    return Period(id_, T + timedelta(hours=start_h), T + timedelta(hours=end_h))


class OverlapTests(unittest.TestCase):
    def test_periods_are_half_open(self):
        self.assertTrue(overlaps(p("a", 1, 3), p("b", 2, 4)))
        self.assertFalse(overlaps(p("a", 1, 3), p("b", 3, 4)))  # touching is not overlapping
        self.assertTrue(overlaps(p("a", 1, 5), p("b", 2, 3)))


class MatchReplacementTests(unittest.TestCase):
    def test_a_shorter_run_replaces_the_alert_of_the_longer_one(self):
        self.assertEqual(match_replacements([p("old", 1, 5)], [p("new", 1, 3)]), {"new": "old"})

    def test_a_run_split_in_two_replaces_once_and_the_second_part_is_new(self):
        pairs = match_replacements([p("old", 1, 5)], [p("late", 4, 5), p("early", 1, 3)])
        self.assertEqual(pairs, {"early": "old"})

    def test_two_runs_merged_into_one_replace_the_earliest(self):
        self.assertEqual(match_replacements([p("b", 3, 5), p("a", 1, 2)], [p("new", 1, 5)]), {"new": "a"})

    def test_unrelated_periods_are_not_paired(self):
        self.assertEqual(match_replacements([p("old", 1, 3)], [p("new", 10, 12)]), {})
        self.assertEqual(match_replacements([], [p("new", 1, 2)]), {})
        self.assertEqual(match_replacements([p("old", 1, 2)], []), {})

    def test_result_does_not_depend_on_input_order(self):
        resolved = [p("a", 1, 3), p("b", 2, 6), p("c", 8, 9)]
        fresh = [p("x", 2, 3), p("y", 5, 6), p("z", 8, 10)]
        expected = match_replacements(resolved, fresh)
        self.assertEqual(expected, {"x": "a", "y": "b", "z": "c"})
        self.assertEqual(match_replacements(list(reversed(resolved)), list(reversed(fresh))), expected)


if __name__ == "__main__":
    unittest.main()
